using System.Data;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Data;
using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// Loads PriceData for a ticker, computes all indicators using
/// <see cref="IndicatorCalculator"/>, and bulk-updates via Dapper.
/// 
/// EF Core for the read (it has the navigation properties + TradeDate ordering),
/// Dapper for the write (5-10x faster on the bulk UPDATE per spec §10).
/// 
/// Thread-safety: not safe for concurrent calls on the same instance - the
/// scoped DbContext and IDbConnection are not thread-safe. This is fine because
/// indicator updates run sequentially within an import operation.
/// </summary>
public sealed class IndicatorService
{
    private readonly QualMaggieDbContext _db;
    private readonly IDbConnection _conn;
    private readonly TradingSettings _settings;
    private readonly IErrorSink _errorSink;
    private readonly ILogger<IndicatorService> _log;

    public IndicatorService(
        QualMaggieDbContext db,
        IDbConnection conn,
        IOptionsMonitor<TradingSettings> settings,
        IErrorSink errorSink,
        ILogger<IndicatorService> log)
    {
        _db = db;
        _conn = conn;
        _settings = settings.CurrentValue;
        _errorSink = errorSink;
        _log = log;
    }

    /// <summary>
    /// Recompute all indicators for a single ticker and persist them.
    /// Returns the number of rows updated.
    /// 
    /// Loads the FULL history for the ticker (all PriceData rows, ordered by
    /// TradeDate ascending) plus the corresponding market filter ticker history.
    /// Computes every indicator end-to-end and writes back via one bulk UPDATE.
    /// </summary>
    public async Task<int> UpdateForTickerAsync(int tickerId, CancellationToken ct)
    {
        // ---------- Load ticker bars ----------
        var bars = await _db.PriceData
            .AsNoTracking()
            .Where(p => p.TickerId == tickerId)
            .OrderBy(p => p.TradeDate)
            .ToListAsync(ct);

        if (bars.Count == 0)
        {
            _log.LogInformation("UpdateForTickerAsync: no PriceData for tickerId {TickerId}", tickerId);
            return 0;
        }

        // ---------- Load market filter ticker (SPY by default) ----------
        // Aligned by TradeDate so RS comparisons happen on the same days.
        var marketTickerSymbol = _settings.MarketFilterTicker;
        var marketBarsByDate = await LoadMarketBarsByDateAsync(marketTickerSymbol, ct);

        // ---------- Compute ----------
        IReadOnlyList<IndicatorRow> rows;
        try
        {
            rows = ComputeRows(bars, marketBarsByDate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var rec = ErrorRecordFactory.FromException(ex, Severity.Recoverable, nameof(IndicatorService));
            rec.Context["tickerId"] = tickerId;
            rec.Context["rowCount"] = bars.Count;
            await _errorSink.RecordAsync(rec, ct);
            throw new IndicatorCalculationException("INDICATOR_COMPUTE_FAILED",
                $"Failed to compute indicators for tickerID {tickerId}", ex)
                .WithContext("tickerId", tickerId);
        }

        // ---------- Bulk UPDATE via Dapper ----------
        return await BulkUpdateAsync(rows, ct);
    }

    /// <summary>
    /// Load all market-ticker bars and return them as a dictionary keyed by
    /// TradeDate. Used to align RS computations day-by-day.
    /// </summary>
    private async Task<IReadOnlyDictionary<DateOnly, decimal>> LoadMarketBarsByDateAsync(
        string marketSymbol, CancellationToken ct)
    {
        var marketTicker = await _db.Tickers
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Symbol == marketSymbol, ct);

        if (marketTicker is null)
        {
            // Not fatal - RS scores will be null but other indicators still compute.
            // Log once at Warning so the operator knows why RS is missing.
            await _errorSink.RecordAsync(
                new ErrorRecord(
                    DateTimeOffset.UtcNow, Severity.Warning, "MARKET_TICKER_NOT_FOUND",
                    nameof(IndicatorService),
                    $"Market filter ticker '{marketSymbol}' has no row in Tickers. " +
                    "RS scores will be null until it's loaded.",
                    StackTrace: null,
                    Context: new Dictionary<string, object?> { ["marketSymbol"] = marketSymbol },
                    CorrelationId: null),
                ct);

            return new Dictionary<DateOnly, decimal>();
        }

        var marketBars = await _db.PriceData
            .AsNoTracking()
            .Where(p => p.TickerId == marketTicker.TickerId)
            .Select(p => new { p.TradeDate, p.ClosePrice })
            .ToListAsync(ct);

        // Toxic-edge-case guard: if the same TradeDate appears twice (data bug),
        // last write wins. The unique index IX_PriceData_TickerId_TradeDate
        // should prevent this in practice.
        var dict = new Dictionary<DateOnly, decimal>(marketBars.Count);
        foreach (var b in marketBars)
            dict[b.TradeDate] = b.ClosePrice;

        return dict;
    }

    /// <summary>
    /// Pure compute step - separated so it's unit-testable directly without DB.
    /// Visible to tests via internals; keep signature minimal.
    /// </summary>
    internal IReadOnlyList<IndicatorRow> ComputeRows(
        IReadOnlyList<PriceData> bars,
        IReadOnlyDictionary<DateOnly, decimal> marketByDate)
    {
        var n = bars.Count;
        var closes = new decimal[n];
        var highs = new decimal[n];
        var lows = new decimal[n];
        var volumes = new long[n];
        var marketAligned = new decimal[n];    // 0m where market has no bar - we'll skip those in RS
        var hasMarket = new bool[n];

        for (int i = 0; i < n; i++)
        {
            closes[i] = bars[i].ClosePrice;
            highs[i] = bars[i].HighPrice;
            lows[i] = bars[i].LowPrice;
            volumes[i] = bars[i].Volume;
            if (marketByDate.TryGetValue(bars[i].TradeDate, out var mc))
            {
                marketAligned[i] = mc;
                hasMarket[i] = true;
            }
        }

        var sma50 = IndicatorCalculator.Sma(closes, 50);
        var sma200 = IndicatorCalculator.Sma(closes, 200);
        var ema10 = IndicatorCalculator.Ema(closes, 10);
        var ema20 = IndicatorCalculator.Ema(closes, 20);
        var atr = IndicatorCalculator.Atr(highs, lows, closes, 14);
        var atrPct = IndicatorCalculator.AtrPct(atr, closes);
        var adr = IndicatorCalculator.Adr(highs, lows, 20);
        var volMa = IndicatorCalculator.VolumeMa(volumes, 20);

        // RS requires market alignment. Where market is missing for a date,
        // we set marketCloses[i] = 0 which is treated as "no data" inside RsScore.
        var rs = IndicatorCalculator.RsScore(closes, marketAligned, _settings.RsLookbackDays);

        var gain1m = IndicatorCalculator.PercentChange(closes, _settings.Gain1mLookbackDays);
        var gain3m = IndicatorCalculator.PercentChange(closes, _settings.Gain3mLookbackDays);
        var gain6m = IndicatorCalculator.PercentChange(closes, _settings.Gain6mLookbackDays);

        // Stitch into IndicatorRow per bar. Suppress RS values where the market
        // date wasn't aligned (the calculator returns 0/0 = null already, but
        // we also null out cases where the LOOKBACK bar's market was missing).
        var rows = new IndicatorRow[n];
        for (int i = 0; i < n; i++)
        {
            decimal? rsValue = rs[i];
            // If the lookback bar didn't have a market value, treat RS as null
            // (the calculator would have produced NaN or skewed value otherwise
            // because it saw 0 there).
            if (rsValue.HasValue && i >= _settings.RsLookbackDays)
            {
                if (!hasMarket[i] || !hasMarket[i - _settings.RsLookbackDays])
                    rsValue = null;
            }

            rows[i] = new IndicatorRow
            {
                PriceDataId = bars[i].PriceDataId,
                Sma50 = sma50[i],
                Sma200 = sma200[i],
                Ema10 = ema10[i],
                Ema20 = ema20[i],
                AtrPct = atrPct[i],
                Adr = adr[i],
                RsScore = rsValue,
                VolumeMa20 = volMa[i],
                Gain1mPct = gain1m[i],
                Gain3mPct = gain3m[i],
                Gain6mPct = gain6m[i]
            };
        }

        return rows;
    }

    /// <summary>
    /// Bulk UPDATE via Dapper. Spec §5.1 - 5-10x faster than EF Core for
    /// per-row property updates because we skip change-tracking.
    /// </summary>
    private async Task<int> BulkUpdateAsync(IReadOnlyList<IndicatorRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;

        const string sql = @"
            UPDATE PriceData SET
                SMA50 = @Sma50,
                SMA200 = @Sma200,
                EMA10 = @Ema10,
                EMA20 = @Ema20,
                ATRPct = @AtrPct,
                ADR = @Adr,
                RSScore = @RsScore,
                VolumeMa20 = @VolumeMa20,
                Gain1mPct = @Gain1mPct,
                Gain3mPct = @Gain3mPct,
                Gain6mPct = @Gain6mPct
            WHERE PriceDataId = @PriceDataId";

        var cmd = new CommandDefinition(sql, rows, cancellationToken: ct);

        // Dapper handles opening implicitly, but we open explicitly here
        // because we want OpenAsync (the IDbConnection interface only exposes
        // sync Open). Cast is safe: SqlConnection IS-A DbConnection.
        if (_conn.State != ConnectionState.Open && _conn is System.Data.Common.DbConnection dbConn)
            await dbConn.OpenAsync(ct);

        return await _conn.ExecuteAsync(cmd);
    }
}