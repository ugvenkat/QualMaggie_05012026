namespace QualMaggie.Api.Infrastructure.ErrorSinks;

/// <summary>
/// Centralized error capture per spec Section 1.3. Every service records errors
/// to this sink - flat file, database, or both, chosen by configuration.
/// 
/// CRITICAL: implementations MUST NOT throw. An error sink that throws turns
/// every error into TWO errors and can take down the process. If recording fails
/// (disk full, DB down), implementations should swallow internally and best-effort
/// log to ILogger as fallback.
/// </summary>
public interface IErrorSink
{
    Task RecordAsync(ErrorRecord record, CancellationToken ct = default);
}

/// <summary>
/// One error event. Persistent shape - do NOT change field order/names without
/// migrating existing JSONL files and ErrorLog rows.
/// </summary>
public sealed record ErrorRecord(
    DateTimeOffset OccurredAt,
    string Severity,           // "Fatal" | "Recoverable" | "Warning"
    string ErrorCode,
    string Source,             // class/service that recorded this
    string Message,
    string? StackTrace,
    Dictionary<string, object?> Context,
    string? CorrelationId
);