using System.Data;
using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// CSV import orchestrator. Per spec §5.8:
/// 1. Parse the file via <see cref="BarchartCsvParser"/>.
/// 2. Group rows by symbol.
/// 3. For each symbol: lookup or auto-create Ticker; fetch existing dates;
///    bulk-insert new rows via Dapper in batches of 1000.
/// 4. On full success: move the source file to <c>data/backup/</c>.
/// 5. On any failure: file stays in <c>data/input/</c> for operator review;
///    the error is recorded to <see cref="IErrorSink"/> AND re-thrown.
///
/// Auto-creation of tickers writes a <c>TICKER_AUTO_CREATED</c> warning to the
/// error sink. Auto-created rows have <c>IndexMembership = "None"</c> so they
/// fail StockFilter rule 7 by design - operators must explicitly vet them.
///
/// Indicator update is a separate step (Stage 3 IndicatorService); the
/// importer triggers it after insert via <see cref="IndicatorService"/>.
/// </summary>
public sealed class DataImporterService
{
    private const int BatchSize = 1000;

    private readonly FoldersOptions _folders;
    private readonly IDbConnection _conn;
    private readonly CsvImportLogger _csvLog;
    private readonly IErrorSink _errorSink;
    private readonly IndicatorService _indicators;
    private readonly ILogger<DataImporterService> _logger;

    public DataImporterService(
        IOptions<FoldersOptions> folders,
        IDbConnection conn,
        CsvImportLogger csvLog,
        IErrorSink errorSink,
        IndicatorService indicators,
        ILogger<DataImporterService> logger)
    {
        _folders = folders.Value;
        _conn = conn;
        _csvLog = csvLog;
        _errorSink = errorSink;
        _indicators = indicators;
        _logger = logger;
    }

    /// <summary>
    /// Import a single CSV file. Idempotent: existing (TickerId, TradeDate)
    /// rows are silently skipped.
    ///
    /// Throws <see cref="DataImportException"/> on any failure; the file is
    /// LEFT IN PLACE (not moved to backup) so the operator can inspect/retry.
    /// </summary>
    public async Task<ImportFileResult> ImportFileAsync(string filePath, CancellationToken ct = default)
    {
        var fileName = Path.GetFileName(filePath);
        var fileSize = new FileInfo(filePath).Length;
        _csvLog.FileStart(fileName, fileSize);

        try
        {
            // ---------- Parse ----------
            var parseSw = Stopwatch.StartNew();
            var parsed = BarchartCsvParser.Parse(filePath);
            parseSw.Stop();
            _csvLog.Parsed(parsed.Rows.Count, parseSw.Elapsed);

            if (parsed.RowsDroppedBadDate + parsed.RowsDroppedBadOhlc + parsed.RowsDroppedBadVolume > 0)
            {
                _logger.LogWarning(
                    "{File}: dropped rows during parse - badDate={BadDate} badOhlc={BadOhlc} badVolume={BadVolume}",
                    fileName, parsed.RowsDroppedBadDate, parsed.RowsDroppedBadOhlc, parsed.RowsDroppedBadVolume);
            }

            // ---------- Insert ----------
            await EnsureConnectionOpenAsync(ct);

            var insertSw = Stopwatch.StartNew();
            var insertSummary = new InsertSummary();

            // Group by symbol - preserves original encounter order across symbols.
            var bySymbol = parsed.Rows.GroupBy(r => r.Symbol);
            var tickersInThisFile = new List<(string Symbol, int TickerId)>();
            foreach (var group in bySymbol)
            {
                ct.ThrowIfCancellationRequested();
                var symbol = group.Key;
                var rows = group.ToList();

                var ticker = await GetOrCreateTickerAsync(symbol, ct);
                if (ticker.WasCreated) insertSummary.SymbolsAutoCreated++;
                else insertSummary.SymbolsAlreadyExisted++;
                tickersInThisFile.Add((symbol, ticker.TickerId));

                var (inserted, skipped) = await InsertRowsAsync(ticker.TickerId, rows, ct);
                insertSummary.RowsBySymbol[symbol] = inserted;
                insertSummary.TotalInserted += inserted;
                insertSummary.TotalSkipped += skipped;
            }
            insertSw.Stop();
            _csvLog.Inserted(insertSummary.TotalInserted, insertSummary.TotalSkipped, insertSw.Elapsed);

            // ---------- Update indicators for affected tickers ----------
            // We've already resolved each ticker to its TickerID above; reuse
            // those instead of doing another symbol->id lookup.
            var indSw = Stopwatch.StartNew();
            int totalIndicatorRows = 0;
            foreach (var (symbol, tickerId) in tickersInThisFile)
            {
                ct.ThrowIfCancellationRequested();
                totalIndicatorRows += await _indicators.UpdateForTickerAsync(tickerId, ct);
            }
            indSw.Stop();
            _csvLog.IndicatorsUpdated(totalIndicatorRows, indSw.Elapsed);

            // ---------- Move on full success ----------
            var destPath = ResolveCollision(Path.Combine(_folders.DataBackup, fileName));
            File.Move(filePath, destPath);
            _csvLog.MovedToBackup(filePath, destPath);
            _logger.LogInformation("Imported {File} -> {Dest}", fileName, destPath);

            _csvLog.FileDone(success: true);
            return new ImportFileResult(
                FileName:               fileName,
                ParseResult:            parsed,
                InsertSummary:          insertSummary,
                IndicatorRowsUpdated:   totalIndicatorRows,
                BackupPath:             destPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _csvLog.FileDone(success: false);
            await _errorSink.RecordAsync(BuildImportErrorRecord(fileName, ex), ct);
            throw new DataImportException(
                "IMPORT_FAILED",
                $"Import of {fileName} failed; file left in DataInput for review.",
                ex)
                .WithContext("fileName", fileName)
                .WithContext("filePath", filePath);
        }
    }

    /// <summary>
    /// Import every CSV in <c>Folders.DataInput</c>. Uses the merged-file
    /// shortcut if <c>1_merged_all.csv</c> is present and fresh.
    /// </summary>
    public async Task<ImportFolderResult> ImportFolderAsync(CancellationToken ct = default)
    {
        var input = _folders.DataInput;
        var allCsvs = Directory.GetFiles(input, "*.csv");

        var mergedFile = allCsvs.FirstOrDefault(f => 
            string.Equals(Path.GetFileName(f), MergedFileName, StringComparison.OrdinalIgnoreCase));

        string[] filesToImport;
        if (mergedFile is not null)
        {
            EnforceMergedFileFreshness(mergedFile, allCsvs);
            filesToImport = [mergedFile];
        }
        else
        {
            filesToImport = allCsvs.OrderBy(f => f, StringComparer.Ordinal).ToArray();
        }

        var totalSize = filesToImport.Sum(f => new FileInfo(f).Length);
        _csvLog.BatchStart(input, filesToImport.Length, totalSize / (1024 * 1024));

        var perFile = new List<ImportFileResult>();
        int succeeded = 0, failed = 0;

        foreach (var filePath in filesToImport)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                perFile.Add(await ImportFileAsync(filePath, ct));
                succeeded++;
            }
            catch (DataImportException)
            {
                failed++;
                // Already logged + recorded by ImportFileAsync; folder import
                // continues with the next file.
            }
        }

        var totalRows = perFile.Sum(r => r.InsertSummary.TotalInserted);
        _csvLog.BatchDone(succeeded, failed, totalRows);

        return new ImportFolderResult(
            FilesImported:  succeeded,
            FilesFailed:    failed,
            PerFile:        perFile);
    }

    // ---------- Internals ----------

    private const string MergedFileName = "1_merged_all.csv";

    /// <summary>
    /// Refuse to import a stale merged file - protects against silent data
    /// loss when an operator drops a new ticker CSV after merge but before
    /// import.
    /// </summary>
    private static void EnforceMergedFileFreshness(string mergedFile, IEnumerable<string> allCsvs)
    {
        var mergedTime = File.GetLastWriteTimeUtc(mergedFile);
        var newer = allCsvs
            .Where(f => !string.Equals(f, mergedFile, StringComparison.OrdinalIgnoreCase))
            .Where(f => File.GetLastWriteTimeUtc(f) > mergedTime)
            .Select(f => (Name: Path.GetFileName(f), When: File.GetLastWriteTimeUtc(f)))
            .Take(3)
            .ToArray();

        if (newer.Length == 0) return;

        var detail = string.Join(", ", newer.Select(n => 
            $"{n.Name} modified {n.When:yyyy-MM-dd HH:mm} UTC"));
        throw new DataImportException("MERGE_FILE_STALE",
            $"Merged file is stale (last merged {mergedTime:yyyy-MM-dd HH:mm} UTC, " +
            $"but newer source files exist: {detail}). Re-run merge first.")
            .WithContext("mergedFile", mergedFile)
            .WithContext("newerFiles", string.Join(", ", newer.Select(n => n.Name)));
    }

    /// <summary>
    /// Look up the ticker by symbol; auto-create with placeholder values
    /// if not found. Auto-creation writes a TICKER_AUTO_CREATED warning
    /// to the error sink.
    /// </summary>
    internal async Task<TickerResolution> GetOrCreateTickerAsync(string symbol, CancellationToken ct)
    {
        const string lookupSql = "SELECT TickerID FROM Tickers WHERE Symbol = @Symbol";
        var existingId = await _conn.QueryFirstOrDefaultAsync<int?>(lookupSql, new { Symbol = symbol });
        if (existingId.HasValue)
            return new TickerResolution(existingId.Value, WasCreated: false);

        const string insertSql = """
            INSERT INTO Tickers (Symbol, CompanyName, Sector, Exchange, IndexMembership, IsActive, CreatedAt)
            OUTPUT INSERTED.TickerID
            VALUES (@Symbol, @CompanyName, @Sector, @Exchange, @IndexMembership, @IsActive, @CreatedAt);
            """;

        // Per spec §5.8: IndexMembership = "None" (NOT "SP500" as Python had).
        // Auto-created tickers fail StockFilter rule 7 by design - operators
        // must vet them before they appear in scan candidates.
        var newId = await _conn.QuerySingleAsync<int>(insertSql, new
        {
            Symbol          = symbol,
            CompanyName     = symbol,
            Sector          = "Unknown",
            Exchange        = "Unknown",
            IndexMembership = "None",
            IsActive        = true,
            CreatedAt       = DateTime.UtcNow,
        });

        await _errorSink.RecordAsync(new ErrorRecord(
            OccurredAt:     DateTimeOffset.UtcNow,
            Severity:       Severity.Warning,
            ErrorCode:      "TICKER_AUTO_CREATED",
            Source:         nameof(DataImporterService),
            Message:        $"Auto-created Ticker for '{symbol}' with placeholder values. " +
                            "Update IndexMembership/Sector/Exchange before this ticker can " +
                            "appear in scan candidates.",
            StackTrace:     null,
            Context:        new Dictionary<string, object?> { ["symbol"] = symbol },
            CorrelationId:  null), ct);

        _logger.LogWarning("Auto-created Ticker for '{Symbol}'.", symbol);
        return new TickerResolution(newId, WasCreated: true);
    }

    /// <summary>
    /// Bulk-insert rows for one symbol. Pre-filters out dates already present
    /// for that ticker; survivors are inserted in batches of 1000 via Dapper.
    /// On a SQL Server unique-key violation (concurrent insert race), the
    /// batch is silently dropped and the operation continues.
    /// </summary>
    internal async Task<(int Inserted, int Skipped)> InsertRowsAsync(
    int tickerId, IReadOnlyList<BarchartCsvParser.Row> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
            return (0, 0);

        // Fetch existing dates for this ticker
        const string existingSql = "SELECT TradeDate FROM PriceData WHERE TickerID = @TickerID";
        var existing = (await _conn.QueryAsync<DateOnly>(existingSql, new { TickerID = tickerId }))
            .ToHashSet();

        var newRows = rows.Where(r => !existing.Contains(r.TradeDate)).ToList();
        var skipped = rows.Count - newRows.Count;

        if (newRows.Count == 0)
            return (0, skipped);

        const string insertSql = """
        INSERT INTO PriceData
            (TickerID, TradeDate, OpenPrice, HighPrice, LowPrice, ClosePrice, Volume, CreatedAt)
        VALUES
            (@TickerID, @TradeDate, @OpenPrice, @HighPrice, @LowPrice, @ClosePrice, @Volume, @CreatedAt);
        """;

        int inserted = 0;
        var now = DateTime.UtcNow;

        for (int start = 0; start < newRows.Count; start += BatchSize)
        {
            ct.ThrowIfCancellationRequested();

            var batch = newRows
                .Skip(start)
                .Take(BatchSize)
                .Select(r => new
                {
                    TickerID = tickerId,

                    // ⭐ REQUIRED FIX — Dapper cannot bind DateOnly
                    TradeDate = r.TradeDate.ToDateTime(TimeOnly.MinValue),

                    OpenPrice = r.Open,
                    HighPrice = r.High,
                    LowPrice = r.Low,
                    ClosePrice = r.Close,
                    Volume = r.Volume,
                    CreatedAt = now
                })
                .ToList();

            try
            {
                inserted += await _conn.ExecuteAsync(insertSql, batch);
            }
            catch (SqlException ex) when (IsUniqueViolation(ex))
            {
                // Concurrent import or partial replay - skip the batch.
                _logger.LogWarning(ex,
                    "Unique-key violation on batch insert for TickerID={TickerId} starting at row {Start}; skipping batch.",
                    tickerId, start);
            }
        }

        return (inserted, skipped);
    }


    private async Task EnsureConnectionOpenAsync(CancellationToken ct)
    {
        if (_conn.State == ConnectionState.Open) return;
        // Cast for OpenAsync - IDbConnection only exposes sync Open
        if (_conn is System.Data.Common.DbConnection dbc)
            await dbc.OpenAsync(ct);
        else
            _conn.Open();
    }

    private static bool IsUniqueViolation(SqlException ex) =>
        ex.Number is 2627 or 2601;      // PK / unique-index violation

    /// <summary>
    /// Append a UTC timestamp before the extension if a file with the same
    /// name already exists at <paramref name="destPath"/>.
    /// </summary>
    private static string ResolveCollision(string destPath)
    {
        if (!File.Exists(destPath)) return destPath;
        var dir = Path.GetDirectoryName(destPath)!;
        var stem = Path.GetFileNameWithoutExtension(destPath);
        var ext = Path.GetExtension(destPath);
        var ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        return Path.Combine(dir, $"{stem}_{ts}{ext}");
    }

    private static ErrorRecord BuildImportErrorRecord(string fileName, Exception ex)
    {
        var rec = ErrorRecordFactory.FromException(
            ex, Severity.Recoverable, nameof(DataImporterService));
        rec.Context["fileName"] = fileName;
        return rec;
    }
}

// ---------- Result / DTO records ----------

/// <summary>Result of resolving a ticker: existing or just-created.</summary>
public sealed record TickerResolution(int TickerId, bool WasCreated);

/// <summary>Counters accumulated across all symbols in a single file import.</summary>
public sealed class InsertSummary
{
    public int SymbolsAutoCreated { get; set; }
    public int SymbolsAlreadyExisted { get; set; }
    public int TotalInserted { get; set; }
    public int TotalSkipped { get; set; }
    public Dictionary<string, int> RowsBySymbol { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ImportFileResult(
    string FileName,
    BarchartCsvParser.ParseResult ParseResult,
    InsertSummary InsertSummary,
    int IndicatorRowsUpdated,
    string BackupPath);

public sealed record ImportFolderResult(
    int FilesImported,
    int FilesFailed,
    IReadOnlyList<ImportFileResult> PerFile);