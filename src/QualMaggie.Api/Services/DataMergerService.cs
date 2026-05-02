using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// Merges all individual Barchart CSVs in <c>Folders.DataInput</c> into a
/// single <c>1_merged_all.csv</c>. Per spec §5.11, the merged file is
/// structurally identical to a real Barchart export so the import code path
/// handles both cases without special-casing.
///
/// Behavior:
/// 1. Refuse to overwrite - fail with 409 if 1_merged_all.csv already exists.
/// 2. Read each source file (alphabetical), validate header, strip footer,
///    inject Symbol from filename if missing, append rows.
/// 3. A bad row inside a good file is logged + skipped; the rest of the
///    file is merged.
/// 4. A bad FILE (>10% bad rows or missing-header) is rejected, recorded
///    to error sink, and skipped from the merged output.
/// 5. Source files are NOT moved - they remain in <c>data/input</c> as the
///    safety net until the merged file has been imported.
/// </summary>
public sealed class DataMergerService
{
    private const string MergedFileName = "1_merged_all.csv";
    private const decimal BadRowThreshold = 0.10m; // >10% bad rows -> reject file

    private readonly FoldersOptions _folders;
    private readonly CsvImportLogger _csvLog;
    private readonly IErrorSink _errorSink;
    private readonly ILogger<DataMergerService> _logger;

    public DataMergerService(
        IOptions<FoldersOptions> folders,
        CsvImportLogger csvLog,
        IErrorSink errorSink,
        ILogger<DataMergerService> logger)
    {
        _folders = folders.Value;
        _csvLog = csvLog;
        _errorSink = errorSink;
        _logger = logger;
    }

    /// <summary>
    /// Merge all source CSVs in DataInput into 1_merged_all.csv. The merge
    /// keeps all 9 Barchart columns; the importer drops Change and %Change
    /// at parse time just like any other Barchart file.
    /// </summary>
    public async Task<MergeResult> MergeAsync(string jobId, CancellationToken ct = default)
    {
        var inputFolder = _folders.DataInput;
        var mergedPath = Path.Combine(inputFolder, MergedFileName);

        if (File.Exists(mergedPath))
        {
            throw new DataImportException("MERGE_FILE_EXISTS",
                $"Merged file {MergedFileName} already exists in {inputFolder}. " +
                "Delete or move it before re-running merge.")
                .WithContext("mergedPath", mergedPath);
        }

        var sourceFiles = Directory
            .GetFiles(inputFolder, "*.csv")
            .Where(f => !Path.GetFileName(f).Equals(MergedFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        _csvLog.MergeStart(inputFolder, sourceFiles.Count);
        var stats = new MergeResult { JobId = jobId };

        // Open the output stream BEFORE the loop. Each source file appends
        // here; if one file fails, we keep going with the others.
        await using (var output = new StreamWriter(mergedPath, append: false, Encoding.UTF8))
        {
            await output.WriteLineAsync("Symbol,Time,Open,High,Low,Latest,Change,%Change,Volume");

            foreach (var sourcePath in sourceFiles)
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(sourcePath);
                try
                {
                    var fileResult = await MergeSingleFileAsync(sourcePath, output, ct);
                    stats.FilesProcessed++;
                    stats.TotalRowsWritten += fileResult.RowsWritten;
                    stats.RowsBySymbol[fileResult.Symbol] = fileResult.RowsWritten;
                    _csvLog.MergeFile(fileName, fileResult.RowsWritten, fileResult.SymbolSource);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stats.FilesFailed++;
                    stats.FailedFiles.Add(fileName);
                    await _errorSink.RecordAsync(BuildMergeErrorRecord(fileName, ex), ct);
                    _logger.LogWarning(ex, "Merge skipped {File}: {Reason}", fileName, ex.Message);
                }
            }
        }

        _csvLog.MergeDone(MergedFileName, stats.TotalRowsWritten, stats.FilesProcessed, stats.FilesFailed);
        stats.MergedPath = mergedPath;
        return stats;
    }

    // ------------------ Per-file merge ------------------

    /// <summary>
    /// Validate the header, strip the footer, ensure each row has a Symbol
    /// (inject from filename if missing), and write the rows to
    /// <paramref name="output"/>.
    /// 
    /// ATOMIC PER-FILE: rows are buffered in memory until the >10% bad-row
    /// threshold check passes. If the file is rejected, ZERO rows are written
    /// to the output. This keeps the merged CSV consistent - a rejected file
    /// contributes nothing.
    /// 
    /// Throws <see cref="DataImportException"/> for FILE-level failures
    /// (missing header, no close column, no rows, >10% bad rows). Returns
    /// the count of rows written and the symbol used for this file.
    /// </summary>
    private async Task<MergeFileResult> MergeSingleFileAsync(
        string sourcePath, StreamWriter output, CancellationToken ct)
    {
        var fileName = Path.GetFileName(sourcePath);
        var inferredSymbol = Path.GetFileNameWithoutExtension(sourcePath).ToUpperInvariant();

        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            TrimOptions = TrimOptions.Trim,
            BadDataFound = null,
            MissingFieldFound = null,
        };

        using var reader = new StreamReader(sourcePath, Encoding.UTF8);
        using var csv = new CsvReader(reader, config);

        if (!csv.Read() || !csv.ReadHeader())
            throw new DataImportException("CSV_NO_HEADER",
                $"{fileName}: no header row found.");

        var headers = csv.HeaderRecord ?? Array.Empty<string>();
        var headerSet = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);

        // Determine close column
        string closeCol;
        if (headerSet.Contains("Latest")) closeCol = "Latest";
        else if (headerSet.Contains("Last")) closeCol = "Last";
        else throw new DataImportException("CSV_NO_CLOSE_COLUMN",
            $"{fileName}: no close-price column ('Latest' or 'Last') found.");

        var hasSymbol = headerSet.Contains("Symbol");
        var requiredOriginal = new[] { "Time", "Open", "High", "Low", closeCol, "Volume" };
        var missing = requiredOriginal.Where(c => !headerSet.Contains(c)).ToArray();
        if (missing.Length > 0)
            throw new DataImportException("CSV_MISSING_COLUMNS",
                $"{fileName}: missing required columns: {string.Join(", ", missing)}.");

        int rowsRead = 0, badRows = 0;
        string symbolUsed = inferredSymbol;
        var symbolSource = hasSymbol ? "Symbol column" : "filename";
        var buffered = new List<string>();    // formatted output lines for this file

        while (csv.Read())
        {
            ct.ThrowIfCancellationRequested();
            rowsRead++;

            var firstField = csv.GetField(0) ?? "";
            if (firstField.Contains("Downloaded from Barchart", StringComparison.OrdinalIgnoreCase))
                continue;    // footer - silent skip, not counted as bad

            var dateStr = csv.GetField("Time") ?? "";
            var openStr = csv.GetField("Open") ?? "";
            if (!BarchartCsvParser.TryParseDate(dateStr, out _) ||
                !BarchartCsvParser.TryParseDecimal(openStr, out _))
            {
                badRows++;
                continue;
            }

            string rowSymbol = inferredSymbol;
            if (hasSymbol)
            {
                var raw = (csv.GetField("Symbol") ?? "").Trim().ToUpperInvariant();
                if (!string.IsNullOrEmpty(raw)) rowSymbol = raw;
            }

            var time    = csv.GetField("Time") ?? "";
            var open    = csv.GetField("Open") ?? "";
            var high    = csv.GetField("High") ?? "";
            var low     = csv.GetField("Low") ?? "";
            var close   = csv.GetField(closeCol) ?? "";
            var change  = headerSet.Contains("Change") ? (csv.GetField("Change") ?? "") : "";
            var pctChg  = headerSet.Contains("%Change") ? (csv.GetField("%Change") ?? "") : "";
            var vol     = csv.GetField("Volume") ?? "";

            buffered.Add(string.Join(",", [
                EscapeCsvField(rowSymbol),
                EscapeCsvField(time),
                EscapeCsvField(open),
                EscapeCsvField(high),
                EscapeCsvField(low),
                EscapeCsvField(close),
                EscapeCsvField(change),
                EscapeCsvField(pctChg),
                EscapeCsvField(vol)
            ]));

            symbolUsed = rowSymbol;
        }

        if (rowsRead == 0)
            throw new DataImportException("CSV_EMPTY",
                $"{fileName}: no data rows.");

        // >10% bad rows -> reject the file
        if (rowsRead > 0 && (decimal)badRows / rowsRead > BadRowThreshold)
            throw new DataImportException("CSV_TOO_MANY_BAD_ROWS",
                $"{fileName}: {badRows} of {rowsRead} rows failed validation " +
                $"({(decimal)badRows / rowsRead:P1}); threshold is {BadRowThreshold:P0}.");

        // Atomic per-file write: only commit rows to the merged output AFTER
        // all validation passes. A rejected file contributes ZERO rows to the merge.
        foreach (var line in buffered)
            await output.WriteLineAsync(line);

        return new MergeFileResult(symbolUsed, buffered.Count, symbolSource);
    }

    /// <summary>
    /// Quote a CSV field if it contains a comma, quote, or newline.
    /// Cells that would round-trip cleanly are written as-is to keep the
    /// merged file byte-identical to the source where possible.
    /// </summary>
    internal static string EscapeCsvField(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        bool needsQuote = value.IndexOfAny([',', '"', '\n', '\r']) >= 0;
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static ErrorRecord BuildMergeErrorRecord(string fileName, Exception ex)
    {
        var rec = ErrorRecordFactory.FromException(
            ex, Severity.Recoverable, nameof(DataMergerService));
        rec.Context["fileName"] = fileName;
        return rec;
    }
}

// ------------------ Result records ------------------

/// <summary>
/// Aggregated result of a merge job. Mutable because callers may also use
/// it as a status object polled from <c>GET /api/data/merge-status/{jobId}</c>.
/// </summary>
public sealed class MergeResult
{
    public required string JobId { get; init; }
    public string? MergedPath { get; set; }
    public int FilesProcessed { get; set; }
    public int FilesFailed { get; set; }
    public int TotalRowsWritten { get; set; }
    public List<string> FailedFiles { get; set; } = new();
    public Dictionary<string, int> RowsBySymbol { get; set; } = new(StringComparer.Ordinal);
}

internal sealed record MergeFileResult(string Symbol, int RowsWritten, string SymbolSource);