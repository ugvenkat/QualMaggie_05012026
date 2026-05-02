using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// Yahoo Finance gap-fill orchestrator. Per spec §5.9:
/// 1. Find <c>MAX(TradeDate)</c> for each ticker.
/// 2. If no data: fetch <c>LookbackDays</c> (730) days back.
/// 3. If has data: fetch from <c>lastDate + 1 business day</c> forward.
/// 4. Parse OHLCV from the response (auto-adjusted for splits/dividends).
/// 5. Insert via Dapper batch (matches the importer's path).
/// 6. Trigger indicator update for each updated ticker.
/// 
/// <para>
/// Backfill mode (Bug fix from spec §14): an explicit <paramref name="startDate"/>
/// argument lets operators backfill historical data behind the existing
/// <c>MAX(TradeDate)</c>. The Python version was forward-only; this fixes that.
/// Existing rows are preserved - only NEW dates are inserted.
/// </para>
/// 
/// <para>
/// Error handling per spec §1.6:
/// - Per-ticker failures don't abort the batch - they're recorded to
/// <see cref="IErrorSink"/> and the loop continues.
/// - HTTP 429 / 5xx are handled with exponential backoff inside
/// <see cref="YahooFinanceClient"/>; if all retries are exhausted the
/// ticker is skipped (one error record per skipped ticker).
/// </para>
/// </summary>
public sealed class DataUpdaterService
{
    /// <summary>Days of history to fetch when a ticker has zero existing rows.</summary>
    public const int LookbackDays = 730;

    private const int BatchSize = 1000;

    private readonly IDbConnection _conn;
    private readonly YahooFinanceClient _yahoo;
    private readonly IndicatorService _indicators;
    private readonly IErrorSink _errorSink;
    private readonly TradingSettings _settings;
    private readonly ILogger<DataUpdaterService> _logger;

    public DataUpdaterService(
        IDbConnection conn,
        YahooFinanceClient yahoo,
        IndicatorService indicators,
        IErrorSink errorSink,
        IOptionsMonitor<TradingSettings> settings,
        ILogger<DataUpdaterService> logger)
    {
        _conn = conn;
        _yahoo = yahoo;
        _indicators = indicators;
        _errorSink = errorSink;
        _settings = settings.CurrentValue;
        _logger = logger;
    }

    /// <summary>
    /// Update one ticker. Returns <see cref="UpdateTickerResult.NoOp"/> with
    /// <c>RowsInserted=0</c> if the ticker is already up to date.
    /// </summary>
    /// <param name="symbol">Ticker symbol; case-insensitive.</param>
    /// <param name="startDate">
    /// Optional override. When supplied, fetch from this date forward (still
    /// only inserting MISSING rows). Use this to backfill historical gaps.
    /// </param>
    public async Task<UpdateTickerResult> UpdateForTickerAsync(
        string symbol,
        DateOnly? startDate = null,
        CancellationToken ct = default)
    {
        symbol = symbol.ToUpperInvariant();
        await EnsureConnectionOpenAsync(ct);

        // 1. Look up TickerID
        var tickerId = await _conn.QueryFirstOrDefaultAsync<int?>(
            "SELECT TickerID FROM Tickers WHERE Symbol = @Symbol",
            new { Symbol = symbol });

        if (!tickerId.HasValue)
            throw new DataImportException("TICKER_NOT_FOUND",
                $"Symbol '{symbol}' not found in Tickers table. " +
                "Run the seed SQL or insert the ticker first.")
                .WithContext("symbol", symbol);

        // 2. Find the last stored date
        var lastDate = await _conn.QueryFirstOrDefaultAsync<DateOnly?>(
            "SELECT MAX(TradeDate) FROM PriceData WHERE TickerID = @TickerID",
            new { TickerID = tickerId.Value });

        // 3. Compute fetch window
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        DateOnly fetchStart;
        if (startDate.HasValue)
        {
            fetchStart = startDate.Value;
        }
        else if (!lastDate.HasValue)
        {
            fetchStart = today.AddDays(-LookbackDays);
        }
        else
        {
            fetchStart = NextBusinessDay(lastDate.Value);
        }

        if (fetchStart >= today)
        {
            _logger.LogInformation("{Symbol}: already up to date", symbol);
            return new UpdateTickerResult(symbol, RowsInserted: 0, IndicatorRowsUpdated: 0, Skipped: false);
        }

        // 4. Download from Yahoo Finance
        var json = await _yahoo.GetChartAsync(symbol, fetchStart, today, ct);
        var bars = YahooChartResponseParser.Parse(symbol, json);
        if (bars.Count == 0)
        {
            _logger.LogInformation("{Symbol}: Yahoo returned no bars for {Start} -> {End}",
                symbol, fetchStart, today);
            return new UpdateTickerResult(symbol, RowsInserted: 0, IndicatorRowsUpdated: 0, Skipped: false);
        }

        // 5. Filter to NEW dates only (existing rows are untouched even in backfill)
        var existing = (await _conn.QueryAsync<DateOnly>(
            "SELECT TradeDate FROM PriceData WHERE TickerID = @TickerID",
            new { TickerID = tickerId.Value })).ToHashSet();

        var newBars = bars.Where(b => !existing.Contains(b.TradeDate)).ToList();
        if (newBars.Count == 0)
        {
            _logger.LogInformation("{Symbol}: all {Count} fetched bars already present", symbol, bars.Count);
            return new UpdateTickerResult(symbol, RowsInserted: 0, IndicatorRowsUpdated: 0, Skipped: false);
        }

        // 6. Insert via Dapper batches
        var inserted = await InsertBarsAsync(tickerId.Value, newBars, ct);

        // 7. Trigger indicator recompute
        var indicatorRows = await _indicators.UpdateForTickerAsync(tickerId.Value, ct);

        _logger.LogInformation("{Symbol}: inserted {Inserted} bars, indicator rows updated {IndRows}",
            symbol, inserted, indicatorRows);

        return new UpdateTickerResult(symbol, inserted, indicatorRows, Skipped: false);
    }

    /// <summary>
    /// Update every active ticker plus the market-filter ticker. Per-ticker
    /// failures are recorded to the error sink and don't abort the batch.
    /// </summary>
    public async Task<UpdateAllResult> UpdateAllAsync(
        DateOnly? startDate = null,
        CancellationToken ct = default)
    {
        await EnsureConnectionOpenAsync(ct);

        var symbols = (await _conn.QueryAsync<string>(
            "SELECT Symbol FROM Tickers WHERE IsActive = 1")).ToHashSet(StringComparer.Ordinal);

        // Always include the market filter ticker even if not in the active set
        symbols.Add(_settings.MarketFilterTicker.ToUpperInvariant());

        var ordered = symbols.OrderBy(s => s, StringComparer.Ordinal).ToArray();
        _logger.LogInformation("UpdateAllAsync: processing {Count} symbols", ordered.Length);

        var perSymbol = new List<UpdateTickerResult>(ordered.Length);
        int succeeded = 0, failed = 0;

        foreach (var symbol in ordered)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await UpdateForTickerAsync(symbol, startDate, ct);
                perSymbol.Add(result);
                succeeded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                perSymbol.Add(new UpdateTickerResult(symbol, RowsInserted: 0, IndicatorRowsUpdated: 0, Skipped: true));
                await _errorSink.RecordAsync(BuildErrorRecord(symbol, ex), ct);
                _logger.LogWarning(ex, "Failed to update {Symbol} - recorded and skipping", symbol);
            }
        }

        var totalRows = perSymbol.Sum(r => r.RowsInserted);
        _logger.LogInformation(
            "UpdateAllAsync complete: {Ok} succeeded, {Failed} failed, {Total} total rows inserted",
            succeeded, failed, totalRows);

        return new UpdateAllResult(succeeded, failed, totalRows, perSymbol);
    }

    // -------- Internals --------

    internal async Task<int> InsertBarsAsync(
        int tickerId, IReadOnlyList<YahooChartResponseParser.Bar> bars, CancellationToken ct)
    {
        if (bars.Count == 0) return 0;

        const string insertSql = @"
            INSERT INTO PriceData
                (TickerID, TradeDate, OpenPrice, HighPrice, LowPrice, ClosePrice, Volume, CreatedAt)
            VALUES
                (@TickerID, @TradeDate, @OpenPrice, @HighPrice, @LowPrice, @ClosePrice, @Volume, @CreatedAt);";

        int inserted = 0;
        var now = DateTime.UtcNow;

        for (int start = 0; start < bars.Count; start += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = bars.Skip(start).Take(BatchSize).Select(b => new
            {
                TickerID = tickerId,
                b.TradeDate,
                OpenPrice = b.Open,
                HighPrice = b.High,
                LowPrice = b.Low,
                ClosePrice = b.Close,
                b.Volume,
                CreatedAt = now,
            }).ToList();

            try
            {
                inserted += await _conn.ExecuteAsync(insertSql, batch);
            }
            catch (SqlException ex) when (ex.Number is 2627 or 2601)
            {
                // Concurrent insert race - skip the batch, log warning
                _logger.LogWarning(ex,
                    "Unique-key violation on Yahoo gap-fill batch for TickerID={TickerId} starting at row {Start}",
                    tickerId, start);
            }
        }

        return inserted;
    }

    /// <summary>
    /// Next calendar day that is not Saturday or Sunday. US market holidays
    /// are NOT enumerated - Yahoo simply returns no data for those days,
    /// which the empty-result guard handles cleanly.
    /// </summary>
    internal static DateOnly NextBusinessDay(DateOnly d)
    {
        var next = d.AddDays(1);
        while (next.DayOfWeek == DayOfWeek.Saturday || next.DayOfWeek == DayOfWeek.Sunday)
        {
            next = next.AddDays(1);
        }
        return next;
    }

    private async Task EnsureConnectionOpenAsync(CancellationToken ct)
    {
        if (_conn.State == ConnectionState.Open) return;
        if (_conn is System.Data.Common.DbConnection dbc)
            await dbc.OpenAsync(ct);
        else
            _conn.Open();
    }

    private static ErrorRecord BuildErrorRecord(string symbol, Exception ex)
    {
        var rec = ErrorRecordFactory.FromException(
            ex, Severity.Recoverable, nameof(DataUpdaterService));
        rec.Context["symbol"] = symbol;
        return rec;
    }
}

/// <summary>Outcome of updating one ticker.</summary>
public sealed record UpdateTickerResult(
    string Symbol,
    int RowsInserted,
    int IndicatorRowsUpdated,
    bool Skipped);

/// <summary>Aggregated outcome of <see cref="DataUpdaterService.UpdateAllAsync"/>.</summary>
public sealed record UpdateAllResult(
    int Succeeded,
    int Failed,
    int TotalRowsInserted,
    IReadOnlyList<UpdateTickerResult> PerSymbol);