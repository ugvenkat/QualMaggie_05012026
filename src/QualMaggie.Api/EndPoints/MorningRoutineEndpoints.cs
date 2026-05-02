using System.Collections.Concurrent;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using QualMaggie.Api.Infrastructure.ErrorSinks;
using QualMaggie.Api.Models.Responses;
using QualMaggie.Api.Services;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// '/api/morning-routine' - once-per-day housekeeping. Same background-task
/// pattern as 'POST /api/backtest/run' and 'POST /api/data/merge-csvs':
/// acquire mutex, register CTS, dispatch via Task.Run in a fresh DI
/// scope, release mutex in finally.
/// 
/// <para>
/// The full MorningRoutineReport is held in an in-memory
/// dictionary keyed by jobKey; the status endpoint reads it back. Reset on
/// server restart - sufficient for solo-developer use.
/// </para>
/// </summary>
public static class MorningRoutineEndpoints
{
    /// <summary>
    /// Static dictionary of in-flight + completed reports. Internal so tests
    /// can introspect or clear it between runs (xUnit ctor pattern).
    /// </summary>
    internal static readonly ConcurrentDictionary<string, MorningRoutineReport> _reports = new();

    public static void MapMorningRoutineEndpoints(this WebApplication app)
    {
        // ---------- POST /api/morning-routine ----------
        app.MapPost("/api/morning-routine", async (
            IServiceScopeFactory scopeFactory,
            BackgroundJobRegistry jobRegistry,
            IErrorSink errorSink,
            ILogger<Program> log,
            CancellationToken requestCt) =>
        {
            // Acquire the global op mutex up front. 409 if anything else is running.
            IDisposable mutexHandle;
            try
            {
                mutexHandle = await GlobalOperationLock.AcquireAsync("MorningRoutine", requestCt);
            }
            catch (OperationInProgressException ex)
            {
                return Results.Conflict(new
                {
                    error = "OPERATION_IN_PROGRESS",
                    currentOperation = ex.OperationName,
                    startedAt = ex.StartedAt,
                    message = ex.Message,
                });
            }

            var jobKey = $"morning-routine:{Guid.NewGuid():N}";
            CancellationTokenSource cts;
            try
            {
                cts = jobRegistry.Register(jobKey);
            }
            catch
            {
                mutexHandle.Dispose();
                throw;
            }

            var report = new MorningRoutineReport
            {
                JobKey = jobKey,
                StartedAt = DateTimeOffset.UtcNow,
                Status = "Running",
            };

            _reports[jobKey] = report;

            // Dispatch the routine. Reads from a fresh DI scope - request scope
            // is gone by the time the response returns.
            _ = Task.Run(async () =>
            {
                try
                {
                    using var bgScope = scopeFactory.CreateScope();
                    var svc = bgScope.ServiceProvider.GetRequiredService<MorningRoutineService>();
                    await svc.RunAsync(report, cts.Token);
                    
                    report.CompletedAt = DateTimeOffset.UtcNow;
                    report.Success = true;
                    report.Status = "Completed";
                }
                catch (OperationCanceledException)
                {
                    report.CompletedAt = DateTimeOffset.UtcNow;
                    report.Status = "Cancelled";
                    log.LogInformation("Morning routine {JobKey} cancelled", jobKey);
                }
                catch (Exception ex)
                {
                    report.CompletedAt = DateTimeOffset.UtcNow;
                    report.Success = false;
                    report.Status = "Failed";
                    report.ErrorMessage = ex.Message;
                    log.LogError(ex, "Morning routine {JobKey} failed", jobKey);
                    
                    try
                    {
                        var rec = ErrorRecordFactory.FromException(
                            ex, Severity.Fatal, nameof(MorningRoutineService));
                        rec.Context["JobKey"] = jobKey;
                        await errorSink.RecordAsync(rec);
                    }
                    catch { /* sink failure must not affect cleanup */ }
                }
                finally
                {
                    jobRegistry.Unregister(jobKey);
                    mutexHandle.Dispose();
                }
            });

            return Results.Accepted($"/api/morning-routine/status/{jobKey}",
                new MorningRoutineStartedResponse(jobKey, "Running"));
        })
        .WithName("MorningRoutineRun")
        .WithSummary("Run the once-per-day housekeeping routine. Returns 202 with jobKey.");

        // ---------- GET /api/morning-routine/status/{jobKey} ----------
        app.MapGet("/api/morning-routine/status/{jobKey}", (string jobKey) =>
        {
            return _reports.TryGetValue(jobKey, out var report)
                ? Results.Ok(report)
                : Results.NotFound(new { error = "MORNING_ROUTINE_NOT_FOUND", jobKey });
        })
        .WithName("MorningRoutineStatus");
    }
}