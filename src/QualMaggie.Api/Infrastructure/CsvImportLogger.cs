using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Infrastructure;

/// <summary>
/// Writes human-readable timing markers for CSV import and merge operations
/// to <c>(Logs)/csv_import_yyyy-MM-dd.log</c>. Per spec §2 - operators read this
/// directly, it is NOT a Serilog pipeline.
/// 
/// Concurrency: One CsvImportLogger instance can be safely shared across the
/// life of a SINGLE import or merge job. Cross-job state (current file, batch
/// timer) lives on the instance, so do NOT share one logger across two
/// concurrent imports. The operation mutex (Section 19.3) guarantees this for
/// us — only one importing op runs at a time.
/// 
/// Writes are line-flushed and use FileShare.Read so an operator can tail the
/// file in real time.
/// 
/// Day-rotation: the date is captured per write call, not at constructor time.
/// A batch import that crosses midnight writes the early lines to the previous
/// day's file and the later lines to the next day's file. Acceptable.
/// </summary>
public sealed class CsvImportLogger
{
    private readonly FoldersOptions _folders;
    private readonly ILogger<CsvImportLogger> _log;
    private readonly object _writeLock = new();

    // Per-job stateful fields - see "Concurrency" note above.
    private readonly Stopwatch _fileTimer = new();
    private readonly Stopwatch _batchTimer = new();
    private string? _currentFile;

    public CsvImportLogger(IOptions<FoldersOptions> folders, ILogger<CsvImportLogger> log)
    {
        _folders = folders.Value;
        _log = log;
    }

    //          BATCH

    public void BatchStart(string folder, int fileCount, long estimatedSizeMb)
    {
        _batchTimer.Restart();
        Write($"[BATCH START] folder: {folder} | files: {fileCount} | est size: {estimatedSizeMb} MB");
    }

    public void BatchDone(int success, int failed, int totalRows)
    {
        _batchTimer.Stop();
        Write($"[BATCH DONE] files: {success + failed} | success: {success} | failed: {failed} " +
              $"| total rows: {totalRows:N0} | elapsed: {FormatDuration(_batchTimer.Elapsed)}");
    }

    //          PER-FILE IMPORT

    public void FileStart(string fileName, long sizeBytes)
    {
        _currentFile = fileName;
        _fileTimer.Restart();
        var mb = sizeBytes / (1024.0 * 1024.0);
        Write($"[START]    File: {fileName} (size: {mb:F2} MB)");
    }

    public void Parsed(int rowCount, TimeSpan duration)
    {
        Write($"[PARSED]   File: {_currentFile} | rows: {rowCount} | parse: {duration.TotalSeconds:F2}s");
    }

    public void Inserted(int inserted, int skipped, TimeSpan duration)
    {
        Write($"[INSERT]   File: {_currentFile} | inserted: {inserted} | skipped: {skipped} " +
              $"| insert: {duration.TotalSeconds:F2}s");
    }

    public void IndicatorsUpdated(int rowsUpdated, TimeSpan duration)
    {
        Write($"[INDICAT]  File: {_currentFile} | rows updated: {rowsUpdated} " +
              $"| indicator: {duration.TotalSeconds:F2}s");
    }
	
	public void MovedToBackup(string sourcePath, string destPath)
    {
        Write($"[MOVED]    File: {Path.GetFileName(sourcePath)} | from: {sourcePath} -> {destPath}");
    }

    public void FileDone(bool success)
    {
        _fileTimer.Stop();
        var status = success ? "success" : "FAILED";
        Write($"[DONE]     File: {_currentFile} | total: {_fileTimer.Elapsed.TotalSeconds:F2}s | {status}");
        _currentFile = null;
    }

    //          MERGE OPERATIONS

    public void MergeStart(string folder, int sourceFileCount)
    {
        _batchTimer.Restart();
        Write($"[MERGE START] folder: {folder} | source files: {sourceFileCount}");
    }

    /// <param name="symbolSource">"filename" or "Symbol column" - see spec §2 example.</param>
    public void MergeFile(string fileName, int rowsWritten, string symbolSource)
    {
        var symbol = Path.GetFileNameWithoutExtension(fileName);
        Write($"[MERGE FILE] file: {fileName} | rows: {rowsWritten} | symbol: {symbol} (from {symbolSource})");
    }

    public void MergeDone(string outputFileName, int totalRows, int filesProcessed, int filesFailed)
    {
        _batchTimer.Stop();
        Write($"[MERGE DONE] output: {outputFileName} | total rows: {totalRows:N0} | files: {filesProcessed} " +
              $"| failed: {filesFailed} | elapsed: {FormatDuration(_batchTimer.Elapsed)}");
    }

    //          INTERNALS

    private void Write(string body)
    {
        var ts = DateTimeOffset.UtcNow.ToLocalTime();
        var line = $"{ts:yyyy-MM-dd HH:mm:ss.fff} {body}";
        var fileName = $"csv_import_{ts:yyyy-MM-dd}.log";

        try
        {
            // Ensure folder exists; idempotent.
            Directory.CreateDirectory(_folders.Logs);
            var path = Path.Combine(_folders.Logs, fileName);

            // Synchronous file append under a process-local lock. CsvImportLogger
            // calls are infrequent (per-file, not per-row), so the cost is fine.
            lock (_writeLock)
            {
                using var fs = new FileStream(
                    path, FileMode.Append, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(fs);
                writer.WriteLine(line);
                writer.Flush();
            }
        }
        catch (Exception ex)
        {
            // Diagnostic-only fallback. The batch keeps running.
            _log.LogWarning(ex, "CsvImportLogger: failed to write line to disk: {Line}", line);
        }
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s";
        if (ts.TotalMinutes >= 1)
            return $"{(int)ts.TotalMinutes}m {ts.Seconds}s";
        
        return $"{ts.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture)}s";
    }
}