using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Infrastructure.ErrorSinks;

/// <summary>
/// Writes ErrorRecords as JSON Lines (one JSON object per line) to
/// <c>{ErrorLogs}/errors-yyyy-MM-dd.jsonl</c>.
/// 
/// JSONL is append-friendly, line-atomic on most filesystems, and trivial to
/// parse with command-line tools (jq, grep). Each day rotates to a new file
/// based on the record's OccurredAt date.
/// 
/// Concurrency: a SemaphoreSlim serializes writes from the same process. This
/// is fine at QualMaggie's scale (single-user, low error rate). If we ever run
/// multi-process, file locking via FileShare.Read would be needed.
/// 
/// MUST NOT throw - internal failures are logged via ILogger and swallowed
/// (per spec §1.3 contract: error sinks turning errors into TWO errors is bad).
/// </summary>
public sealed class FlatFileErrorSink : IErrorSink, IAsyncDisposable
{
    private readonly FoldersOptions _folders;
    private readonly ErrorHandlingOptions _opts;
    private readonly ILogger<FlatFileErrorSink> _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public FlatFileErrorSink(
        IOptions<FoldersOptions> folders,
        IOptions<ErrorHandlingOptions> opts,
        ILogger<FlatFileErrorSink> log)
    {
        _folders = folders.Value;
        _opts = opts.Value;
        _log = log;
    }

    public async Task RecordAsync(ErrorRecord record, CancellationToken ct = default)
    {
        if (!Severity.MeetsThreshold(record.Severity, _opts.MinimumSeverity))
            return;

        try
        {
            // Ensure error-logs folder exists. Cheap idempotent call.
            Directory.CreateDirectory(_folders.ErrorLogs);

            var fileName = _opts.FlatFile.RotateDaily
                ? $"errors-{record.OccurredAt:yyyy-MM-dd}.jsonl"
                : "errors.jsonl";

            var path = Path.Combine(_folders.ErrorLogs, fileName);

            var json = JsonSerializer.Serialize(record, ErrorSinkJson.Options);

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // FileShare.Read so other processes (operator tail-ing the log) can read while we write.
                await using var fs = new FileStream(
                    path, FileMode.Append, FileAccess.Write, FileShare.Read,
                    bufferSize: 4096, useAsync: true);

                await using var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (Exception ex)
        {
            // Last-resort: don't propagate. The caller is already handling some other error.
            _log.LogWarning(ex,
                "FlatFileErrorSink: failed to record error {ErrorCode} from {Source}. " +
                "Original message: {Message}",
                record.ErrorCode, record.Source, record.Message);
        }
    }

    public ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }
}