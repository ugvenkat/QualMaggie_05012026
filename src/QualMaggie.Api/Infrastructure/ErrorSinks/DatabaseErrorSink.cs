using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Infrastructure.ErrorSinks;

/// <summary>
/// Writes ErrorRecords to the ErrorLog table via Dapper.
/// 
/// Uses a fresh SqlConnection per call (NOT a DI-injected scoped connection)
/// because this sink is a singleton - it can't share scoped lifetime. The
/// connection-string is captured at construction.
/// 
/// MUST NOT THROW - DB outages are exactly when error logging matters most,
/// AND exactly when DB writes might fail. Failures get swallowed and reported
/// via ILogger as a fallback.
/// </summary>
public sealed class DatabaseErrorSink : IErrorSink
{
    private readonly string _connectionString;
    private readonly ErrorHandlingOptions _opts;
    private readonly ILogger<DatabaseErrorSink> _log;

    public DatabaseErrorSink(
        string connectionString,
        IOptions<ErrorHandlingOptions> opts,
        ILogger<DatabaseErrorSink> log)
    {
        _connectionString = connectionString;
        _opts = opts.Value;
        _log = log;
    }

    public async Task RecordAsync(ErrorRecord record, CancellationToken ct = default)
    {
        if (!Severity.MeetsThreshold(record.Severity, _opts.MinimumSeverity))
            return;

        try
        {
            var contextJson = record.Context is { Count: > 0 }
                ? JsonSerializer.Serialize(record.Context, ErrorSinkJson.Options)
                : null;

            const string sql = @"
                INSERT INTO dbo.ErrorLog
                    (OccurredAt, Severity, ErrorCode, Source, Message, StackTrace, ContextJson, CorrelationId)
                VALUES
                    (@OccurredAt, @Severity, @ErrorCode, @Source, @Message, @StackTrace, @ContextJson, @CorrelationId);";

            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            // CommandDefinition gives us the cancellation token - Dapper's Execute overloads
            // accept it via this struct.
            var cmd = new CommandDefinition(sql, new
            {
                record.OccurredAt,
                record.Severity,
                record.ErrorCode,
                record.Source,
                record.Message,
                record.StackTrace,
                ContextJson = contextJson,
                record.CorrelationId
            }, cancellationToken: ct);

            await conn.ExecuteAsync(cmd).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "DatabaseErrorSink: failed to insert error {ErrorCode} from {Source}. " +
                "Original message: {Message}",
                record.ErrorCode, record.Source, record.Message);
        }
    }
}