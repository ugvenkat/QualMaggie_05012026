using System.Data;
using System.Diagnostics;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Data;
using QualMaggie.Api.Infrastructure.ErrorSinks;
using QualMaggie.Api.Models.Responses;

namespace QualMaggie.Api.Services;

/// <summary>
/// Once-per-trading-day housekeeping. Six steps in order (spec §18.7):
/// <list type="number">
/// <item>Backup health check - query <code>msdb.dbo.backupset</code></item>
/// <item>Stale-ticker deactivation, with open-position guard</item>
/// <item>Stranded merge file detection (warning only)</item>
/// <item>Earnings dates refresh (skips ETFs)</item>
/// <item>Yahoo Finance gap-fill</item>
/// <item>Macro events check (next N days)</item>
/// </list>
/// 
/// <para>
/// Each step writes its result into a <see cref="MorningRoutineReport"/>
/// fields. Per-step exceptions are caught + logged + recorded to the error
/// sink - they don't abort the routine. The overall <code>Success</code> flag
/// reflects whether the orchestrator itself ran to completion.
/// </para>
/// 
/// <para>
/// The mutex is acquired by the endpoint, NOT this service - the endpoint's
/// background-task <code>finally</code> block disposes the handle. So inner
/// services (see <see cref="EarningsUpdaterService"/>, <see cref="DataUpdaterService"/>)
/// are called without an <code>alreadyLocked</code> flag.
/// </para>
/// </summary>
public sealed class MorningRoutineService
{
    private readonly QualMaggieDbContext _db;
    private readonly IDbConnection _conn;
    private readonly EarningsUpdaterService _earningsUpdater;
    private readonly FundamentalsUpdaterService _fundamentalsUpdater;
    private readonly DataUpdaterService _dataUpdater;
    private readonly TradingSettings _settings;
    private readonly FoldersOptions _folders;
    private readonly IErrorSink _errorSink;
    private readonly ILogger<MorningRoutineService> _logger;

    /// <summary>
    /// Stranded-merge filename. Constant because the rest of the system
    /// (DataMergerService, DataImporterService) all reference this exact
    /// name; changing it requires a coordinated update.
    /// </summary>
    public const string MergedFileName = "1_merged_all.csv";

    public MorningRoutineService(
        QualMaggieDbContext db,
        IDbConnection conn,
        EarningsUpdaterService earningsUpdater,
        FundamentalsUpdaterService fundamentalsUpdater,
        DataUpdaterService dataUpdater,
        IOptionsMonitor<TradingSettings> settingsMonitor,
        IOptionsMonitor<FoldersOptions> foldersMonitor,
        IErrorSink errorSink,
        ILogger<MorningRoutineService> logger)
    {
        _db = db;
        _conn = conn;
        _earningsUpdater = earningsUpdater;
        _fundamentalsUpdater = fundamentalsUpdater;
        _dataUpdater = dataUpdater;
        _settings = settingsMonitor.CurrentValue;
        _folders = foldersMonitor.CurrentValue;
        _errorSink = errorSink;
        _logger = logger;
    }

    /// <summary>Run the full 6-step routine and populate the report in place.</summary>
    public async Task RunAsync(MorningRoutineReport report, CancellationToken ct)
    {
        // Step 1 - backup health
        report.BackupStatus = await SafeStep(
            nameof(CheckBackupHealthAsync),
            async () => await CheckBackupHealthAsync(ct),
            ct);

        // Step 2 - stale-ticker deactivation
        report.StaleTickers = await SafeStep(
            nameof(DeactivateStaleTickersAsync),
            async () => await DeactivateStaleTickersAsync(ct),
            ct);

        // Step 3 - stranded merge file detection
        report.StrandedMerge = await SafeStep(
            nameof(DetectStrandedMergeFileAsync),
            async () => await DetectStrandedMergeFileAsync(ct),
            ct);

        // Step 4 - earnings refresh (timed)
        report.EarningsRefresh = await SafeStep(
            nameof(RunEarningsRefreshAsync),
            async () => await RunEarningsRefreshAsync(ct),
            ct);

        // Step 4b - Fundamental refresh (timed)
        report.FundamentalsRefresh = await SafeStep(
            nameof(RunFundamentalsRefreshAsync),
            async () => await RunFundamentalsRefreshAsync(ct),
            ct);



        // Step 5 - Yahoo Finance gap-fill (timed)
        report.PriceUpdate = await SafeStep(
            nameof(RunPriceUpdateAsync),
            async () => await RunPriceUpdateAsync(ct),
            ct);

        // Step 6 - upcoming macro events
        report.UpcomingMacroEvents = await SafeStep(
            nameof(GetUpcomingMacroEventsAsync),
            async () => await GetUpcomingMacroEventsAsync(ct),
            ct) ?? Array.Empty<UpcomingMacroEvent>();
    }

    // -------------------------------------------------------------------------
    // STEP 1: BACKUP HEALTH
    // -------------------------------------------------------------------------

    /// <summary>
    /// Query <code>msdb.dbo.backupset</code> for the most recent backup of the
    /// QualMaggie database. Returns null on permission error or if the
    /// query yields no rows.
    /// </summary>
    public async Task<MorningBackupSummary> CheckBackupHealthAsync(CancellationToken ct)
    {
        await EnsureConnectionOpenAsync(ct);
        const string sql = """
            SELECT TOP 1
                backup_finish_date AS LastBackup,
                DATEDIFF(HOUR, backup_finish_date, GETDATE()) AS HoursAgo
            FROM msdb.dbo.backupset
            WHERE database_name = 'QualMaggie'
            ORDER BY backup_finish_date DESC;
            """;

        try
        {
            var row = await _conn.QueryFirstOrDefaultAsync<BackupRow>(sql);
            if (row is null) return new MorningBackupSummary(false, null, null);

            // Healthy if the most recent backup is less than 25 hours old (spec §17 + 18.7)
            return new MorningBackupSummary(row.HoursAgo < 25, row.HoursAgo, row.LastBackup);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backup-health query failed (msdb access?)");
            return new MorningBackupSummary(false, null, null);
        }
    }

    // -------------------------------------------------------------------------
    // STEP 2: STALE TICKER DEACTIVATION
    // -------------------------------------------------------------------------

    /// <summary>
    /// Deactivate tickers whose latest <code>PriceData</code> row is older than
    /// <code>StaleTickerDays</code> - EXCEPT those with a live open position. For
    /// each skipped ticker, write a Warning to the error sink so the operator
    /// sees it in the dashboard.
    /// </summary>
    public async Task<MorningStaleTickerSummary> DeactivateStaleTickersAsync(CancellationToken ct)
    {
        await EnsureConnectionOpenAsync(ct);
        var staleDays = _settings.StaleTickerDays;
        // Cutoff: any ticker whose MAX(TradeDate) < (today - StaleTickerDays) is stale
        var cutoff = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-staleDays);

        // Query the skipped-due-to-open-position list FIRST (we need it before the UPDATE)
        const string skippedSql = """
            SELECT t.Symbol, MAX(p.TradeDate) AS LastTradeDate
            FROM Tickers t
            INNER JOIN PriceData p ON p.TickerId = t.TickerId
            INNER JOIN OpenPositions op ON op.TickerId = t.TickerId
            WHERE t.IsActive = 1
              AND op.IsLive = 1
              AND op.BacktestRunId IS NULL
            GROUP BY t.Symbol
            HAVING MAX(p.TradeDate) < @Cutoff;
            """;

        var skipped = (await _conn.QueryAsync<SkippedRow>(skippedSql, new { Cutoff = cutoff }))
            .Select(r => new StaleSkippedTicker(r.Symbol, r.LastTradeDate))
            .ToList();

        // Record each skipped ticker as a Warning (spec §18.7 step 2)
        foreach (var s in skipped)
        {
            var rec = new ErrorRecord(
                OccurredAt:   DateTimeOffset.UtcNow,
                Severity:     Severity.Warning,
                ErrorCode:    "STALE_TICKER_HAS_OPEN_POSITION",
                Source:       nameof(MorningRoutineService),
                Message:      $"Ticker {s.Symbol} is stale (last trade {s.LastTradeDate}) but has " +
                              "an open live position - operator must decide.",
                StackTrace:   null,
                Context:      new Dictionary<string, object?>
                {
                    ["symbol"] = s.Symbol,
                    ["lastTradeDate"] = s.LastTradeDate,
                },
                CorrelationId: null);

            try { await _errorSink.RecordAsync(rec, ct); }
            catch (Exception sinkEx) { _logger.LogWarning(sinkEx, "ErrorSink failed recording stale-ticker {Symbol}", s.Symbol); }
        }

        // Deactivate stale tickers WITHOUT live open positions (single UPDATE).
        // Dapper here for symmetry with the rest of this service - the connection
        // is already open from EnsureConnectionOpenAsync above.
        const string updateSql = """
            UPDATE Tickers
            SET IsActive = 0
            WHERE TickerId IN (
                SELECT TickerId FROM PriceData
                GROUP BY TickerId
                HAVING MAX(TradeDate) < @Cutoff
            )
            AND TickerId NOT IN (
                SELECT TickerId FROM OpenPositions
                WHERE IsLive = 1 AND BacktestRunId IS NULL
            )
            AND IsActive = 1;
            """;

        var deactivated = await _conn.ExecuteAsync(updateSql, new { Cutoff = cutoff });

        _logger.LogInformation(
            "Stale-ticker deactivation: {Deactivated} deactivated, {Skipped} skipped (open positions)",
            deactivated, skipped.Count);

        return new MorningStaleTickerSummary(deactivated, skipped.Count, skipped);
    }

    // -------------------------------------------------------------------------
    // STEP 3: STRANDED MERGE FILE DETECTION
    // -------------------------------------------------------------------------

    /// <summary>
    /// Look for <code>1_merged_all.csv</code> in the data-input folder. If present
    /// and older than <code>StrandedMergeAlertHours</code>, log a Warning. Don't
    /// auto-delete - the operator decides.
    /// </summary>
    public async Task<MorningStrandedMergeSummary> DetectStrandedMergeFileAsync(CancellationToken ct)
    {
        var path = Path.Combine(_folders.DataInput, MergedFileName);
        if (!File.Exists(path)) return new MorningStrandedMergeSummary(false, null);

        var ageHours = (int)(DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalHours;
        if (ageHours >= _settings.StrandedMergeAlertHours)
        {
            var rec = new ErrorRecord(
                OccurredAt: DateTimeOffset.UtcNow,
                Severity:   Severity.Warning,
                ErrorCode:  "STRANDED_MERGED_FILE",
                Source:     nameof(MorningRoutineService),
                Message:    $"Stranded merge file {MergedFileName} is {ageHours}h old; operator should " +
                            "review and delete.",
                StackTrace: null,
                Context:    new Dictionary<string, object?>
                {
                    ["path"] = path,
                    ["ageHours"] = ageHours,
                },
                CorrelationId: null);

            try { await _errorSink.RecordAsync(rec, ct); }
            catch (Exception sinkEx) { _logger.LogWarning(sinkEx, "ErrorSink failed for stranded merge"); }
        }

        return new MorningStrandedMergeSummary(true, ageHours);
    }

    // -------------------------------------------------------------------------
    // STEPS 4-5: EARNINGS + PRICE UPDATE (timed)
    // -------------------------------------------------------------------------

    public async Task<MorningEarningsSummary> RunEarningsRefreshAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = await _earningsUpdater.UpdateAllAsync(ct);
        sw.Stop();
        return new MorningEarningsSummary(result.Succeeded, sw.Elapsed);
    }

    public async Task<MorningFundamentalsSummary> RunFundamentalsRefreshAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = await _fundamentalsUpdater.UpdateAllAsync(ct);
        sw.Stop();
        return new MorningFundamentalsSummary(result.Succeeded, result.Skipped, result.Failed, sw.Elapsed);
    }



    public async Task<MorningPriceUpdateSummary> RunPriceUpdateAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = await _dataUpdater.UpdateAllAsync(startDate: null, ct);
        sw.Stop();
        return new MorningPriceUpdateSummary(result.Succeeded, result.TotalRowsInserted, sw.Elapsed);
    }

    // -------------------------------------------------------------------------
    // STEP 6: UPCOMING MACRO EVENTS
    // -------------------------------------------------------------------------

    /// <summary>
    /// Return upcoming macro events within <code>MacroEventWarningDays</code> of today.
    /// Past events are excluded.
    /// </summary>
    public async Task<IReadOnlyList<UpcomingMacroEvent>> GetUpcomingMacroEventsAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var horizon = today.AddDays(_settings.MacroEventWarningDays);
        var events = await _db.MacroEventDates
            .AsNoTracking()
            .Where(m => m.EventDate >= today && m.EventDate <= horizon)
            .OrderBy(m => m.EventDate)
            .Select(m => new UpcomingMacroEvent(m.EventDate, m.EventName))
            .ToListAsync(ct);
        return events;
    }

    // -------------------------------------------------------------------------
    // INTERNALS
    // -------------------------------------------------------------------------

    /// <summary>
    /// Execute a step factory; on exception log + record + return null. The
    /// nullable return type lets the caller decide what shape to leave in the
    /// report. Keeps each step's exception isolation in one place.
    /// </summary>
    private async Task<T?> SafeStep<T>(string stepName, Func<Task<T>> factory, CancellationToken ct)
        where T : class
    {
        try { return await factory(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MorningRoutine step {Step} failed", stepName);
            try
            {
                var rec = ErrorRecordFactory.FromException(
                    ex, Severity.Recoverable, $"{nameof(MorningRoutineService)}.{stepName}");
                await _errorSink.RecordAsync(rec, ct);
            }
            catch { /* sink failures must not derail the routine */ }
            return null;
        }
    }

    private async Task EnsureConnectionOpenAsync(CancellationToken ct)
    {
        if (_conn.State == ConnectionState.Open) return;
        if (_conn is System.Data.Common.DbConnection dbConn)
            await dbConn.OpenAsync(ct);
        else
            _conn.Open();
    }

    // Internal Dapper row types
    private sealed class BackupRow
    {
        public DateTime LastBackup { get; set; }
        public int HoursAgo { get; set; }
    }

    private sealed class SkippedRow
    {
        public string Symbol { get; set; } = "";
        public DateOnly LastTradeDate { get; set; }
    }
}