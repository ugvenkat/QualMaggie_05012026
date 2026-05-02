using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Data;
using QualMaggie.Api.Endpoints;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using QualMaggie.Api.Infrastructure.ErrorSinks;
using QualMaggie.Api.Services;
using Serilog;
using Serilog.Events;
using System.Data;

// ----------- Bootstrap logger -----------
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("QualMaggie.Api starting up");

    var builder = WebApplication.CreateBuilder(args);

    // ----------- Logging -----------
    builder.Host.UseSerilog((ctx, services, cfg) => cfg
        .ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithThreadId()
        .Enrich.WithProperty("App", "QualMaggie"),
        preserveStaticLogger: true);

    // ----------- Configuration & options -----------
    builder.Services.AddOptions<TradingSettings>()
        .Bind(builder.Configuration.GetSection("Trading"))
        .ValidateDataAnnotations()
        .ValidateOnStart();

    builder.Services.AddOptions<FoldersOptions>()
        .Bind(builder.Configuration.GetSection("Folders"))
        .ValidateOnStart();

    builder.Services.AddSingleton<IValidateOptions<FoldersOptions>, FoldersValidator>();

    builder.Services.AddOptions<ErrorHandlingOptions>()
        .Bind(builder.Configuration.GetSection("ErrorHandling"))
        .ValidateDataAnnotations()
        .ValidateOnStart();

    // ----------- Database -----------
    var connStr = builder.Configuration.GetConnectionString("QualMaggie")
        ?? throw new ConfigurationException("CONFIG_MISSING_CONNECTION",
            "ConnectionString:QualMaggie is required in appsettings");

    builder.Services.AddDbContext<QualMaggieDbContext>(opt => opt.UseSqlServer(
        connStr,
        sqlOpt => sqlOpt.EnableRetryOnFailure(
            maxRetryCount: 3,
            maxRetryDelay: TimeSpan.FromSeconds(10),
            errorNumbersToAdd: null)));

    builder.Services.AddScoped<IDbConnection>(_ => new SqlConnection(connStr));

    // ----------- Cross-cutting infrastructure -----------
    builder.Services.AddScoped<CsvImportLogger>();

    // ----------- Domain services -----------
    builder.Services.AddScoped<IndicatorService>();
    builder.Services.AddScoped<StockFilterService>();
    builder.Services.AddScoped<MarketFilterService>();
    builder.Services.AddScoped<VcpDetector>();
    builder.Services.AddScoped<EpDetector>();
    builder.Services.AddScoped<DataImporterService>();
    builder.Services.AddScoped<DataMergerService>();
    builder.Services.AddScoped<DataUpdaterService>();
    builder.Services.AddScoped<EarningsUpdaterService>();
    builder.Services.AddScoped<FundamentalsUpdaterService>();
    builder.Services.AddScoped<YahooFinanceClient>();
    builder.Services.AddScoped<ScannerService>();
    builder.Services.AddScoped<BacktesterService>();
    builder.Services.AddScoped<MorningRoutineService>();
    builder.Services.AddSingleton<BackgroundJobRegistry>();

    // ----------- Yahoo Finance HTTP client -----------
    builder.Services.AddHttpClient("YahooFinance", client =>
    {
        client.BaseAddress = new Uri("https://query1.finance.yahoo.com/");
        client.DefaultRequestHeaders.Add("User-Agent", "QualMaggie/1.0");
        client.Timeout = TimeSpan.FromSeconds(30);
    });

    // ----------- Error sink -----------
    builder.Services.AddSingleton<IErrorSink>(sp =>
    {
        var opts = sp.GetRequiredService<IOptions<ErrorHandlingOptions>>();
        var folders = sp.GetRequiredService<IOptions<FoldersOptions>>();
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();

        FlatFileErrorSink BuildFile() =>
            new(folders, opts, loggerFactory.CreateLogger<FlatFileErrorSink>());

        DatabaseErrorSink BuildDb() =>
            new(connStr!, opts, loggerFactory.CreateLogger<DatabaseErrorSink>());

        return opts.Value.Sink switch
        {
            "FlatFile" => BuildFile(),
            "Database" => BuildDb(),
            "Both" => new CompositeErrorSink(
                loggerFactory.CreateLogger<CompositeErrorSink>(),
                BuildFile(),
                BuildDb()),
            _ => throw new ConfigurationException(
                "CONFIG_INVALID_ERROR_SINK",
                $"ErrorHandling:Sink has invalid value '{opts.Value.Sink}'. Allowed: FlatFile | Database | Both.")
        };
    });

    // ----------- CORS -----------
    builder.Services.AddCors(options =>
        options.AddDefaultPolicy(policy =>
            policy.WithOrigins("http://localhost:3000")
                .AllowAnyHeader()
                .AllowAnyMethod()));

    // ----------- Swagger (NET 8 Swashbuckle) -----------
    builder.Services.AddControllers();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    var app = builder.Build();

    // ----------- Middleware pipeline -----------
    app.UseSerilogRequestLogging(opts =>
    {
        opts.MessageTemplate =
            "HTTP {RequestMethod} {RequestPath} -> {StatusCode} in {Elapsed:0}ms";
        opts.GetLevel = (httpCtx, elapsed, ex) =>
            ex != null ? LogEventLevel.Error :
            httpCtx.Response.StatusCode >= 500 ? LogEventLevel.Error :
            httpCtx.Response.StatusCode >= 400 ? LogEventLevel.Warning :
            elapsed > 5000 ? LogEventLevel.Warning :
            LogEventLevel.Information;
    });

    app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
    {
        var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
        var problem = ex switch
        {
            ValidationException ve => new ProblemDetails { Status = 400, Title = ve.ErrorCode, Detail = ve.Message },
            OperationInProgressException oe => new ProblemDetails { Status = 409, Title = "OPERATION_IN_PROGRESS", Detail = oe.Message },
            QualMaggieException qe => new ProblemDetails { Status = 500, Title = qe.ErrorCode, Detail = qe.Message },
            _ => new ProblemDetails { Status = 500, Title = "INTERNAL_ERROR", Detail = "An unexpected error occurred." }
        };

        if (ex != null)
        {
            Log.Error(ex, "Unhandled exception on {Method} {Path}",
                ctx.Request.Method, ctx.Request.Path);

            var severity = ex is ValidationException ? Severity.Warning : Severity.Fatal;
            try
            {
                var sink = ctx.RequestServices.GetRequiredService<IErrorSink>();
                var record = ErrorRecordFactory.FromHttpException(ex, ctx) with
                {
                    Severity = severity
                };
                await sink.RecordAsync(record, ctx.RequestAborted);
            }
            catch (Exception sinkEx)
            {
                Log.Warning(sinkEx, "Failed to record exception to IErrorSink");
            }
        }

        ctx.Response.StatusCode = problem.Status ?? 500;
        await ctx.Response.WriteAsJsonAsync(problem);
    }));

    app.UseCors();

    // ----------- Swagger UI (NET 8) -----------
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI(c =>
        {
            c.SwaggerEndpoint("/swagger/v1/swagger.json", "QualMaggie API V1");
            c.RoutePrefix = "swagger";
        });
    }

    // ----------- Endpoint mapping -----------
    app.MapControllers();

    app.MapHealthEndpoints();
    app.MapMarketEndpoints();
    app.MapScanEndpoints();
    app.MapBacktestEndpoints();
    app.MapPositionEndpoints();
    app.MapPerformanceEndpoints();
    app.MapDataEndpoints();
    app.MapSettingsEndpoints();
    app.MapMorningRoutineEndpoints();

    Log.Information("QualMaggie.Api startup complete; listening on configured ports");
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application startup failed");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program;
