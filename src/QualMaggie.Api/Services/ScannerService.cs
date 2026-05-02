using System.Data;
using Dapper;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// Daily scan orchestrator per spec §5.6. The pipeline is:
/// 1. Market filter -> unhealthy short-circuits with empty candidates.
/// 2. Load active tickers (live mode) or use the pre-loaded set (backtest mode).
/// 3. Per ticker: load bars, run universe-eligibility gate, run stock filters,
///    check earnings/macro, run VCP detection, compute risk fields.
/// 4. Compute candidates: failedFilters empty AND VCP detected AND quality >= 
///    <c>MinSetupQualityScore</c>.
/// 5. Compute RS rank as a percentile vs the full universe.
/// 6. Sort: breakout+preferred first, then quality desc, RS desc, distance asc.
///
/// <para>
/// Two callers, two data paths:
/// - Live <see cref="ScanDailyAsync"/> - pulls bars from SQL Server per ticker.
/// - Backtester <see cref="ScanDailyPreloadedAsync"/> - accepts a dictionary
///   of pre-loaded bars to avoid per-day DB reads in the simulation loop.
/// </para>
/// </summary>
public sealed class ScannerService
{
    /// <summary>
    /// Bars loaded per ticker in live mode. Must cover VcpDetector.PatternLookback
    /// plus PriorMoveLookbackDays plus a buffer - matches Python's <c>SCAN_LOOKBACK</c>.
    /// </summary>
    public const int ScanLookback = 260;

    /// <summary>
    /// Minimum bars a ticker must have to be scannable at all. Below this we
    /// can't compute a meaningful 20-bar Volume MA, let alone any pattern.
    /// </summary>
    private const int MinBarsForScan = 20;

    /// <summary>Used as <c>FailedFilters</c> entry for tickers below MinBarsForScan.</summary>
    public const string InsufficientData = "InsufficientData";

    /// <summary>FailedFilters entry when stop is too wide vs ADR (spec Bug #1 regression).</summary>
    public const string StopTooWide = "StopTooWide";

    /// <summary>FailedFilters entry when EarningsHardBlock is true and earnings is within warning window.</summary>
    public const string EarningsBlock = "EarningsBlock";

    /// <summary> FailedFilters entry when MinGain1mPct is enabled and the ticker is below threshold (or has null Gain1mPct).</summary>
    public const string BelowGain1mPct = "BelowGain1mPct";

    /// <summary> FailedFilters entry when MinGain3mPct is enabled and the ticker is below threshold (or has null Gain3mPct).</summary>
    public const string BelowGain3mPct = "BelowGain3mPct";

    /// <summary> FailedFilters entry when MinGain6mPct is enabled and the ticker is below threshold (or has null Gain6mPct).</summary>
    public const string BelowGain6mPct = "BelowGain6mPct";


    private readonly IDbConnection _conn;
    private readonly StockFilterService _stockFilter;
    private readonly MarketFilterService _marketFilter;
    private readonly VcpDetector _vcpDetector;
    private readonly EpDetector _epDetector;
    private readonly TradingSettings _settings;
    private readonly IErrorSink _errorSink;
    private readonly ILogger<ScannerService> _logger;

    public ScannerService(
        IDbConnection conn,
        StockFilterService stockFilter,
        MarketFilterService marketFilter,
        VcpDetector vcpDetector,
        EpDetector epDetector,
        IOptionsMonitor<TradingSettings> settings,
        IErrorSink errorSink,
        ILogger<ScannerService> logger)
    {
        _conn = conn;
        _stockFilter = stockFilter;
        _marketFilter = marketFilter;
        _vcpDetector = vcpDetector;
        _epDetector = epDetector;
        _settings = settings.CurrentValue;
        _errorSink = errorSink;
        _logger = logger;
    }

    // ===========================================================================
    // PUBLIC API
    // ===========================================================================

    /// <summary>
    /// Live scan - loads everything from the DB. Returns <see cref="ScanResponse"/>
    /// with <c>MarketHealthy = false</c> and an empty candidate list when the
    /// market filter says unhealthy.
    /// </summary>
    public async Task<ScanResponse> ScanDailyAsync(
        DateOnly asOfDate,
        IReadOnlyList<DateOnly>? macroEventDates = null,
        IReadOnlyDictionary<string, IReadOnlyList<DateOnly>>? earningsBySymbol = null,
        IReadOnlyDictionary<int, FundamentalsSnapshot>? fundamentalsByTickerId = null,
        CancellationToken ct = default)
    {
        await EnsureConnectionOpenAsync(ct);

        // Step 1: Market filter
        var (marketHealthy, marketStatus, spyAbove50sma, spy10emaAbove20ema) =
            await LoadAndCheckMarketAsync(asOfDate, ct);

        if (!marketHealthy)
        {
            _logger.LogInformation("ScanDailyAsync({AsOf}): market unhealthy - skipping stock scan", asOfDate);
            return new ScanResponse(
                MarketHealthy: false,
                AsOfDate: asOfDate,
                Candidates: Array.Empty<ScanResult>(),
                AllResults: Array.Empty<ScanResult>(),
                MarketStatus: marketStatus,
                SpyAbove50sma: spyAbove50sma,
                Spy10emaAbove20ema: spy10emaAbove20ema);
        }

        // Step 2: Load active tickers
        var tickers = (await _conn.QueryAsync<TickerRow>(
            "SELECT TickerID, Symbol, Sector, Exchange, IndexMembership FROM Tickers WHERE IsActive = 1"))
            .ToList();

        // Step 3: Scan each ticker
        var allResults = new List<ScanResult>(tickers.Count);
        int warmupExcluded = 0;
        foreach (var ticker in tickers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var bars = await LoadBarsForTickerAsync(ticker.TickerID, asOfDate, ct);
                var result = ScanOneTicker(
                    ticker, bars, asOfDate, macroEventDates, earningsBySymbol,
                    fundamentalsByTickerId,
                    marketStatus, spyAbove50sma, spy10emaAbove20ema);

                if (result.FailedFilters.Contains(UniverseEligibilityFilter.WarmupIncomplete))
                    warmupExcluded++;

                allResults.Add(result);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _errorSink.RecordAsync(BuildErrorRecord(ticker.Symbol, ex), ct);
                _logger.LogWarning(ex, "ScanDailyAsync: error scanning {Symbol}", ticker.Symbol);
            }
        }

        return BuildResponse(asOfDate, marketStatus, spyAbove50sma, spy10emaAbove20ema,
            allResults, warmupExcluded, tickers.Count);
    }

    /// <summary>
    /// Preloaded scan - for the backtester. Caller supplies bars per ticker;
    /// no DB reads happen inside the loop. The market-status snapshot must
    /// also be supplied (the backtester computes it once per day).
    /// </summary>
    public ScanResponse ScanDailyPreloaded(
        DateOnly asOfDate,
        IReadOnlyList<TickerRow> tickers,
        IReadOnlyDictionary<int, IReadOnlyList<PriceBar>> barsByTickerId,
        MarketStatusSnapshot marketStatus,
        IReadOnlyList<DateOnly>? macroEventDates,
        IReadOnlyDictionary<string, IReadOnlyList<DateOnly>>? earningsBySymbol,
        IReadOnlyDictionary<int, FundamentalsSnapshot>? fundamentalsByTickerId = null,
        CancellationToken ct = default)
    {
        if (!marketStatus.IsHealthy)
        {
            return new ScanResponse(
                MarketHealthy: false,
                AsOfDate: asOfDate,
                Candidates: Array.Empty<ScanResult>(),
                AllResults: Array.Empty<ScanResult>(),
                MarketStatus: marketStatus.Label,
                SpyAbove50sma: marketStatus.SpyAbove50sma,
                Spy10emaAbove20ema: marketStatus.Spy10emaAbove20ema);
        }

        var allResults = new List<ScanResult>(tickers.Count);
        int warmupExcluded = 0;
        foreach (var ticker in tickers)
        {
            ct.ThrowIfCancellationRequested();
            // Filter pre-loaded bars to <= asOfDate, take the most recent ScanLookback
            if (!barsByTickerId.TryGetValue(ticker.TickerID, out var fullSeries))
                continue;

            var bars = fullSeries
                .Where(b => b.TradeDate <= asOfDate)
                .TakeLast(ScanLookback)
                .ToArray();

            var result = ScanOneTicker(ticker, bars, asOfDate, macroEventDates, earningsBySymbol,
                fundamentalsByTickerId,
                marketStatus.Label, marketStatus.SpyAbove50sma, marketStatus.Spy10emaAbove20ema);

            if (result.FailedFilters.Contains(UniverseEligibilityFilter.WarmupIncomplete))
                warmupExcluded++;

            allResults.Add(result);
        }

        return BuildResponse(asOfDate, marketStatus.Label, marketStatus.SpyAbove50sma,
            marketStatus.Spy10emaAbove20ema, allResults, warmupExcluded, tickers.Count);
    }

    // ===========================================================================
    // CORE PER-TICKER LOGIC (internal so tests can drive it directly)
    // ===========================================================================

    /// <summary>
    /// Run the full per-ticker pipeline: eligibility gate + stock filters +
    /// earnings check + VCP detection + enhanced signal fields. Pure
    /// (no DB / no error sink) - exceptions propagate to the caller, which
    /// is responsible for catch-and-continue across tickers.
    /// </summary>
    internal ScanResult ScanOneTicker(
        TickerRow ticker,
        IReadOnlyList<PriceBar> bars,
        DateOnly asOfDate,
        IReadOnlyList<DateOnly>? macroEventDates,
        IReadOnlyDictionary<string, IReadOnlyList<DateOnly>>? earningsBySymbol,
        IReadOnlyDictionary<int, FundamentalsSnapshot>? fundamentalsByTickerId,  
        string marketStatus,
        bool spyAbove50sma,
        bool spy10emaAbove20ema)
    {
        var symbol = ticker.Symbol;
        var result = new ScanResult
        {
            Symbol = symbol,
            Sector = ticker.Sector ?? "",
            Exchange = ticker.Exchange ?? "",
            IndexMembership = ticker.IndexMembership ?? "",
            SignalDate = asOfDate,
            MaxStopAsAdrFraction = _settings.MaxStopAsAdrFraction,
            MarketStatus = marketStatus,
            SpyAbove50sma = spyAbove50sma,
            Spy10emaAbove20ema = spy10emaAbove20ema,
        };

        FundamentalsSnapshot? fundamentals = null;
        if (fundamentalsByTickerId is not null &&
            fundamentalsByTickerId.TryGetValue(ticker.TickerID, out var snap))
        {
            fundamentals = snap;
        }
        result.FundamentalsDataMissing = fundamentals is null; // spec §5.6 / §14

        // --- Step A: Insufficient-data and warmup gates ---
        if (bars.Count < MinBarsForScan)
        {
            result.FailedFilters.Add(InsufficientData);
            return result;
        }

        var latest = bars[bars.Count - 1];
        result.Close = latest.ClosePrice;

        if (!UniverseEligibilityFilter.IsEligible(latest, out var warmupReason))
        {
            result.FailedFilters.Add(warmupReason!);
            return result;
        }

        // After this point, indicator nulls are no longer expected - but we still
        // null-check for safety (the gate guarantees these specific fields).
        result.AtrPct     = latest.AtrPct;
        result.Adr        = latest.Adr;
        result.Sma50      = latest.Sma50;
        result.Sma200     = latest.Sma200;
        result.Ema10      = latest.Ema10;
        result.RsScore    = latest.RsScore;
        result.VolumeMa20 = latest.VolumeMa20!.Value;
        result.Gain1mPct = latest.Gain1mPct;    
        result.Gain3mPct = latest.Gain3mPct;
        result.Gain6mPct = latest.Gain6mPct;


        // --- Step B: Stock filters ---
        var filterInput = new StockFilterInput(
            Close: latest.ClosePrice,
            VolumeMa20: latest.VolumeMa20,
            AtrPct: latest.AtrPct,
            Sma50: latest.Sma50,
            Sma200: latest.Sma200,
            RsScore: latest.RsScore,
            IndexMembership: ticker.IndexMembership,
            Eps: fundamentals?.Eps,
            InstitutionalOwnershipPct: fundamentals ?.InstitutionalOwnershipPct);

        var filterResult = _stockFilter.ApplyFilters(filterInput);
        if (!filterResult.Passed)
            foreach (var f in filterResult.FailedFilters) result.FailedFilters.Add(f);
        
        ApplyGainerThresholds(result, latest);

        // --- Step C: Earnings warning + hard block ---
        var earningsList = earningsBySymbol is not null && earningsBySymbol.TryGetValue(symbol, out var ed)
            ? ed : null;

        result.EarningsDataMissing = earningsList is null; // spec §5.6 / §14

        bool hasEarn = false;
        if (earningsList is not null)
        {
            foreach (var earningsDate in earningsList)
            {
                int days = earningsDate.DayNumber - asOfDate.DayNumber;
                if (days >= 0 && days <= _settings.EarningsWarningDays) { hasEarn = true; break; }
            }

            // Next earnings date + days-to-earnings (only if we have data)
            DateOnly? nextEarnings = null;
            foreach (var earningsDate in earningsList)
            {
                if (earningsDate >= asOfDate && (nextEarnings is null || earningsDate < nextEarnings.Value))
                    nextEarnings = earningsDate;
            }
            if (nextEarnings.HasValue)
            {
                result.EarningsDate = nextEarnings.Value;
                result.DaysToEarnings = nextEarnings.Value.DayNumber - asOfDate.DayNumber;
            }
        }
        result.EarningsWarning = hasEarn;
        if (hasEarn && _settings.EarningsHardBlock)
            result.FailedFilters.Add(EarningsBlock);

        // --- Step D: Macro event warning ---
        result.MacroEventWarning = HasMacroWarning(macroEventDates, asOfDate);

        // --- Step E: VCP detection (always run; not gated on filter pass) ---
        var vcp = RunVcpDetection(bars, latest.RsScore);
        if (vcp is not null)
        {
            result.PivotPoint = vcp.PivotHigh;
            result.DistanceFromPivotPct = Math.Round(vcp.DistanceFromHighPct * 100m, 2);
            result.NumContractions = vcp.ContractionsCount;
            result.PreferredQuality = vcp.PreferredQuality;
            result.IsBreakoutCandidate = vcp.IsBreakoutCandidate;
            result.SetupQualityScore = vcp.QualityScore;
            result.PriorMovePct = Math.Round(vcp.PriorMovePct * 100m, 1);
            result.BaseLengthDays = vcp.BaseLengthDays;
            result.TightestContractionPct = Math.Round(vcp.TightestRangePct * 100m, 2);
            result.PatternDescription =
                $"VCP ({vcp.ContractionsCount} contraction{(vcp.ContractionsCount == 1 ? "" : "s")})";
            result.SignalStrength = vcp.IsBreakoutCandidate ? "Fresh" : "Extended";

            if (vcp.Volumes.Count >= 2 && vcp.Volumes[0] > 0m)
            {
                // Python parity: (1.0 - vols[-1] / vols[0]) * 100 -> parens matter
                var lastVol = vcp.Volumes[vcp.Volumes.Count - 1];
                var firstVol = vcp.Volumes[0];
                var dryUp = (1m - lastVol / firstVol) * 100m;
                result.VolumeDryUpPct = Math.Round(dryUp, 1);
            }
        }

        var ep = RunEpDetection(bars, fundamentals);
        if (ep is not null)
        {

            result.EpDetected = true;
            result.EpQualityScore = ep.QualityScore;
            result.EpGapPct = Math.Round(ep.GapPct * 100m, 2);
            result.EpVolumeSurge = ep.VolumeSurgeFactor;
            result.EpBeatPct = ep.BeatPct.HasValue
                ? Math.Round(ep.BeatPct.Value * 100m, 2)
                : (decimal?)null;
        }

        // --- Step F: Entry estimate, stop, position size, max-loss ---
        ComputeRiskFields(result, latest);

        // --- Step G: RS / 52w / 200sma offsets ---
        if (latest.RsScore is { } rs)
            result.RsVsSpy6m = Math.Round((rs - 1m) * 100m, 2);

        result.DistanceFrom52wHighPct = Compute52WeekHighDistance(bars, asOfDate, latest.ClosePrice);
        if (latest.Sma200 is { } sma && sma > 0m)
        {
            result.DistanceFrom200smaPct =
                Math.Round((latest.ClosePrice - sma) / sma * 100m, 2);
        }

        return result;
    }

    /// <summary>
    /// Build the <see cref="VcpInput"/> from a window of bars and run the
    /// detector. A null result means no VCP found.
    /// </summary>
    private VcpResult? RunVcpDetection(IReadOnlyList<PriceBar> bars, decimal? rsScore)
    {
        var n = bars.Count;
        var highs = new decimal[n];
        var lows = new decimal[n];
        var closes = new decimal[n];
        var volumes = new long[n];
        var dates = new DateOnly[n];
        var ema10 = new decimal?[n];
        for (int i = 0; i < n; i++)
        {
            highs[i]   = bars[i].HighPrice;
            lows[i]    = bars[i].LowPrice;
            closes[i]  = bars[i].ClosePrice;
            volumes[i] = bars[i].Volume;
            dates[i]   = bars[i].TradeDate;
            ema10[i]   = bars[i].Ema10;
        }

        int? choppyCount = IndicatorCalculator.EmaCrossCount(
            closes, ema10, _settings.ChoppyEmaCrossLookbackDays);

        return _vcpDetector.Detect(new VcpInput(
            highs, lows, closes, volumes, dates, rsScore,choppyCount));
    }


    /// <summary>
    /// Build the <see cref="EpInput"/> from a window of bars and run the
    /// EP detector. A null result means no EP found (gap too small, volume
    /// surge insufficient, open below MAs/base, or quality below threshold).
    /// </summary>
    private EpResult? RunEpDetection(IReadOnlyList<PriceBar> bars, FundamentalsSnapshot? fundamentals)
    {
        var n = bars.Count;
        if (n < EpDetector.MinHistory) return null;

        // EpDetector only looks at today + the last BaseHighsLookback bars,
        // so we don't need the full ScanLookback window. Slice the tail to
        // keep allocations small (matches RunVcpDetection's full-array
        // copy pattern but bounded).
        int windowLen = Math.Min(n, EpDetector.MinHistory + 5);
        int start = n - windowLen;

        var opens = new decimal[windowLen];
        var highs = new decimal[windowLen];
        var lows = new decimal[windowLen];
        var closes = new decimal[windowLen];
        var volumes = new long[windowLen];
        for (int i = 0; i < windowLen; i++)
        {
            var b = bars[start + i];
            opens[i] = b.OpenPrice;
            highs[i] = b.HighPrice;
            lows[i] = b.LowPrice;
            closes[i] = b.ClosePrice;
            volumes[i] = b.Volume;
        }

        var latest = bars[n - 1];
        return _epDetector.Detect(new EpInput(
            Opens: opens,
            Highs: highs,
            Lows: lows,
            Closes: closes,
            Volumes: volumes,
            VolumeMa20: latest.VolumeMa20,
            Sma50: latest.Sma50,
            Sma200: latest.Sma200,
            Eps: fundamentals?.Eps,
            EpsEstimate: fundamentals?.EpsEstimate));
    }




    /// <summary>
    /// Spec Bug #1 regression: an entry-price estimate of <c>close * 1.002</c>,
    /// CalculateInitialStop, then reject if the stop distance exceeds
    /// <c>MaxStopAsAdrFraction * ADR%</c>. Sets stop fields and adds StopTooWide
    /// to FailedFilters when rejected.
    /// </summary>
    private void ComputeRiskFields(ScanResult result, PriceBar latest)
    {
        var close = latest.ClosePrice;
        if (close <= 0m) return;

        var adr = latest.Adr;
        if (adr is null) return;

        var entry = Math.Round(close * 1.002m, 4);
        result.EntryPrice = entry;

        var stopPrice = PositionManager.CalculateInitialStop(entry, adr.Value, _settings);
        result.StopLossPrice = stopPrice;
        var stopPct = (entry - stopPrice) / entry * 100m;
        result.StopLossPct = Math.Round(stopPct, 2);

        // Spec Bug #1: reject if stop distance % > MaxStopAsAdrFraction * ADR%
        var stopDistFraction = (entry - stopPrice) / entry;
        var adrFractionOfEntry = adr.Value / entry;
        if (stopDistFraction > adrFractionOfEntry * _settings.MaxStopAsAdrFraction)
        {
            result.FailedFilters.Add(StopTooWide);
        }

        if (stopPrice < entry)
        {
            var shares = PositionManager.CalculatePositionSize(
                entry, stopPrice, _settings.PortfolioSize, alreadyDeployed: 0m, _settings);
            if (shares > 0)
            {
                result.RecommendedShares = shares;
                result.RecommendedPositionSizeUsd = Math.Round(shares * entry, 2);
                result.MaxLossUsd = Math.Round(shares * (entry - stopPrice), 2);
            }
        }
    }

    private static decimal? Compute52WeekHighDistance(
        IReadOnlyList<PriceBar> bars, DateOnly asOfDate, decimal close)
    {
        if (close <= 0m) return null;
        var cutoff = asOfDate.AddDays(-365);
        decimal high52w = 0m;
        for (int i = 0; i < bars.Count; i++)
        {
            if (bars[i].TradeDate >= cutoff && bars[i].HighPrice > high52w)
                high52w = bars[i].HighPrice;
        }
        if (high52w <= 0m) return null;
        return Math.Round((close - high52w) / high52w * 100m, 2);
    }

    private bool HasMacroWarning(IReadOnlyList<DateOnly>? macroEventDates, DateOnly asOfDate)
    {
        if (macroEventDates is null) return false;
        var window = _settings.MacroEventWarningDays;
        foreach (var ev in macroEventDates)
        {
            int days = Math.Abs(ev.DayNumber - asOfDate.DayNumber);
            if (days <= window) return true;
        }
        return false;
    }

    /// <summary>
    /// CODE_REVIEW.md §5.2 - gainer-threshold gating. For each of the three
    /// gainer windows (1m/3m/6m), if the operator has set a threshold
    /// above <see cref="TradingSettings.GainerThresholdDisabled"/>, the
    /// ticker's matching gainer must be non-null AND ≥ the threshold;
    /// otherwise <c>BelowGainWindowPct</c> is appended to
    /// <see cref="ScanResult.FailedFilters"/>.
    /// </summary>
    /// <para>
    /// see cref="ScanResult.GainerThresholdGated"/> to <c>true</c>
    /// at least one window's threshold is active (regardless of
    /// pass/fail), so consumers can tell whether the threshold pipeline
    /// even ran.
    /// </para>
    /// <para>
    /// Null-handling rule: a null gainer for an active threshold FAILS.
    /// This is the conservative choice - if an operator explicitly asked
    /// for "must be at least 30% over 6m", a ticker with insufficient
    /// 6mo history can't be evaluated, so it's safer to exclude it than
    /// to silently pass it through. Operators who want to include
    /// short-history tickers should leave the threshold disabled.
    /// </para>
    /// <para>
    /// Gated entirely off by default - all three thresholds default to
    /// <see cref="TradingSettings.GainerThresholdDisabled"/>, in which case
    /// this method is a no-op for failed-filter purposes (the per-result
    /// gainer values are still populated upstream for observability).
    /// </para>
    /// </summary>
    internal void ApplyGainerThresholds(ScanResult result, PriceBar latest)
    {
        bool g1mActive = _settings.MinGain1mPct > TradingSettings.GainerThresholdDisabled;
        bool g3mActive = _settings.MinGain3mPct > TradingSettings.GainerThresholdDisabled;
        bool g6mActive = _settings.MinGain6mPct > TradingSettings.GainerThresholdDisabled;

        if (!g1mActive && !g3mActive && !g6mActive) return;

        result.GainerThresholdGated = true;

        if (g1mActive && (!latest.Gain1mPct.HasValue || latest.Gain1mPct.Value < _settings.MinGain1mPct))
            result.FailedFilters.Add(BelowGain1mPct);
        if (g3mActive && (!latest.Gain3mPct.HasValue || latest.Gain3mPct.Value < _settings.MinGain3mPct))
            result.FailedFilters.Add(BelowGain3mPct);
        if (g6mActive && (!latest.Gain6mPct.HasValue || latest.Gain6mPct.Value < _settings.MinGain6mPct))
            result.FailedFilters.Add(BelowGain6mPct);
    }

    internal void ApplySectorMomentum(IReadOnlyList<ScanResult> allResults)
    {
        // Build the (sector, isAboveSma50) observation list from results that
        // cleared the warm-up gate. The eligibility filter guarantees Sma50
        // is non-null when those indicator fields were populated; we still
        // null-check defensively because a future change to the gate could
        // relax that guarantee.
        var observations = new List<(string Sector, bool IsAboveSma50)>(allResults.Count);

        foreach (var r in allResults)
        {
            if (r.Sma50 is null) continue;        // warm-up incomplete or other ineligibility
            if (r.Close <= 0m) continue;          // defensive - should not happen on real data
            observations.Add((r.Sector, r.Close > r.Sma50.Value));
        }

        if (observations.Count == 0) return;

        var strengths = SectorMomentumCalculator.Compute(
            observations,
            _settings.SectorMomentumMinTickersForRanking);

        int boost = _settings.SectorMomentumQuartileBoost;

        foreach (var r in allResults)
        {
            if (r.Sma50 is null) continue;
            // Match the same Unknown-normalisation the calculator uses so
            // a ticker with empty Sector picks up its tally.
            var key = string.IsNullOrWhiteSpace(r.Sector) ? "Unknown" : r.Sector;
            if (!strengths.TryGetValue(key, out var info)) continue;

            r.SectorStrengthPct = info.StrengthPct;

            if (boost > 0 && info.IsTopQuartile)
            {
                r.SectorMomentumBoost = true;
                // Clamp at the existing 10-point cap so the score range
                // stays consistent with VcpDetector.ComputeQualityScore.
                int newScore = r.SetupQualityScore + boost;
                r.SetupQualityScore = newScore > 10 ? 10 : newScore;
            }
        }
    }

    // ===========================================================================
    // RESPONSE SHAPING (candidates, ranking, RS rank)
    // ===========================================================================

            /// <summary>
            /// Filter to candidates, compute RS rank, sort by spec §5.6 rank order.
            /// Pure - testable directly with synthetic ScanResult lists.
            /// </summary>
    internal ScanResponse BuildResponse(
        DateOnly asOfDate,
        string marketStatus,
        bool spyAbove50sma,
        bool spy10emaAbove20ema,
        List<ScanResult> allResults,
        int warmupExcluded,
        int activeTickerCount)
    {
        // Compute RS rank percentile vs the FULL universe (all_results), not
        // just candidates. Tickers with null RsScore are skipped.
        var withRs = allResults
            .Where(r => r.RsScore.HasValue)
            .OrderBy(r => r.RsScore!.Value)
            .ToList();

        var rsRankBySymbol = new Dictionary<string, int>(withRs.Count, StringComparer.Ordinal);
        for (int i = 0; i < withRs.Count; i++)
        {
            // Percentile: 1..100. (i+1)/n * 100 with min-1 floor.
            var pct = Math.Round(((i + 1m) / withRs.Count * 100m));
            var rank = (int)Math.Max(1m, pct);
            rsRankBySymbol[withRs[i].Symbol] = rank;

        }

        ApplySectorMomentum(allResults);

        var minQuality = _settings.MinSetupQualityScore;
        var candidates = allResults
            .Where(r => 
                  r.FailedFilters.Count == 0 && 
                  ((r.NumContractions.HasValue && r.SetupQualityScore >= minQuality) || 
                  (r.EpDetected && r.EpQualityScore >= minQuality)))
            .ToList();

        foreach (var c in candidates)
        {
            if (rsRankBySymbol.TryGetValue(c.Symbol, out var rank))
                c.RsRank = rank;
        }

        // Rank: breakout+preferred -> quality desc -> RS desc -> distance asc
        candidates.Sort((a, b) =>
        {
            int aPts = (a.IsBreakoutCandidate && a.PreferredQuality) ? 2 :
                       (a.IsBreakoutCandidate || a.PreferredQuality) ? 1 : 0;
            int bPts = (b.IsBreakoutCandidate && b.PreferredQuality) ? 2 :
                       (b.IsBreakoutCandidate || b.PreferredQuality) ? 1 : 0;

            int cmp = bPts.CompareTo(aPts);
            if (cmp != 0) return cmp;

            int aQuality = Math.Max(a.SetupQualityScore, a.EpQualityScore);
            int bQuality = Math.Max(b.SetupQualityScore, b.EpQualityScore);
            cmp = bQuality.CompareTo(aQuality);

            if (cmp != 0) return cmp;

            decimal aRs = a.RsScore ?? 0m;
            decimal bRs = b.RsScore ?? 0m;
            cmp = bRs.CompareTo(aRs);
            if (cmp != 0) return cmp;

            decimal aDist = a.DistanceFromPivotPct ?? 100m;
            decimal bDist = b.DistanceFromPivotPct ?? 100m;
            return aDist.CompareTo(bDist);
        });

        _logger.LogInformation(
            "ScanDaily({AsOf}): {Active} active tickers - {Warmup} excluded (WarmupIncomplete) - " +
            "{Evaluated} evaluated -> {Candidates} candidates",
            asOfDate, activeTickerCount, warmupExcluded,
            allResults.Count - warmupExcluded, candidates.Count);

        return new ScanResponse(
            MarketHealthy: true,
            AsOfDate: asOfDate,
            Candidates: candidates,
            AllResults: allResults,
            MarketStatus: marketStatus,
            SpyAbove50sma: spyAbove50sma,
            Spy10emaAbove20ema: spy10emaAbove20ema);
    }

    // ===========================================================================
    // DB ACCESS (live mode only)
    // ===========================================================================

    private async Task<(bool Healthy, string Label, bool SpyAbove50, bool Ema10Above20)>
        LoadAndCheckMarketAsync(DateOnly asOfDate, CancellationToken ct)
    {
        var marketSymbol = _settings.MarketFilterTicker.ToUpperInvariant();

        const string sql = """
            SELECT TOP (2)
                p.ClosePrice, p.SMA50, p.SMA200, p.EMA10, p.EMA20
            FROM PriceData p
            INNER JOIN Tickers t ON t.TickerID = p.TickerID
            WHERE t.Symbol = @Symbol AND p.TradeDate <= @AsOf
            ORDER BY p.TradeDate DESC;
            """;

        var rows = (await _conn.QueryAsync<MarketRow>(sql,
            new { Symbol = marketSymbol, AsOf = asOfDate })).AsList();

        if (rows.Count == 0)
        {
            _logger.LogWarning(
                "Market filter ticker {Symbol} has no PriceData up to {AsOf} - defaulting to unhealthy",
                marketSymbol, asOfDate);
            return (false, "", false, false);
        }

        var row = rows[0];
        var prevEma10 = rows.Count > 1 ? rows[1].Ema10 : null;  


        var aboveSma50 = row.Sma50.HasValue && row.ClosePrice > row.Sma50.Value;
        var emaTrendUp = row.Ema10.HasValue && row.Ema20.HasValue && row.Ema10.Value > row.Ema20.Value;
        var healthy = _marketFilter.IsMarketHealthy(new MarketFilterInput(
            Close:                      row.ClosePrice, 
            Sma50:                      row.Sma50, 
            Ema10:                      row.Ema10, 
            Ema20:                      row.Ema20,
            Sma200:                     row.Sma200,
            Ema10Previous:              prevEma10,
            RequireSma50AboveSma200:    _settings.RequireSma50AboveSma200,
            RequireEma10SlopeUp:        _settings.RequireEma10SlopeUp));


        var label = aboveSma50 && emaTrendUp ? "Healthy"
                  : aboveSma50 || emaTrendUp ? "Neutral"
                  : "Weak";

        return (healthy, label, aboveSma50, emaTrendUp);
    }

    private async Task<IReadOnlyList<PriceBar>> LoadBarsForTickerAsync(
        int tickerId, DateOnly asOfDate, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP (@Top)
                TradeDate, OpenPrice, HighPrice, LowPrice, ClosePrice, Volume,
                VolumeMA20, SMA50, SMA200, EMA10, EMA20, ATRPct, ADR, RSScore,
                Gain1mPct, Gain3mPct, Gain6mPct
            FROM PriceData
            WHERE TickerID = @TickerID AND TradeDate <= @AsOf
            ORDER BY TradeDate DESC;
            """;

        var rows = (await _conn.QueryAsync<PriceBarRow>(sql, new
        {
            Top = ScanLookback,
            TickerID = tickerId,
            AsOf = asOfDate,
        })).ToArray();

        // SQL returns newest-first; flip to oldest-first for the scanner
        Array.Reverse(rows);

        var bars = new PriceBar[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            bars[i] = new PriceBar(
                r.TradeDate, r.OpenPrice, r.HighPrice, r.LowPrice, r.ClosePrice, r.Volume,
                r.VolumeMA20, r.SMA50, r.SMA200, r.EMA10, r.EMA20,
                r.ATRPct, r.ADR, r.RSScore,
                r.Gain1mPct, r.Gain3mPct, r.Gain6mPct);
        }
        return bars;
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
        var rec = ErrorRecordFactory.FromException(ex, Severity.Recoverable, nameof(ScannerService));
        rec.Context["symbol"] = symbol;
        return rec;
    }

    // ------------------- Internal Dapper row types -------------------

    /// <summary>Public so backtester (Stage 3) can pre-load and pass these in.</summary>
    public sealed class TickerRow
    {
        public int TickerID { get; set; }
        public string Symbol { get; set; } = "";
        public string? Sector { get; set; }
        public string? Exchange { get; set; }
        public string? IndexMembership { get; set; }
    }

    private sealed class MarketRow
    {
        public decimal ClosePrice { get; set; }
        public decimal? Sma50 { get; set; }
        public decimal? Sma200 { get; set; }
        public decimal? Ema10 { get; set; }
        public decimal? Ema20 { get; set; }
    }

    /// <summary>
    /// Dapper maps SQL columns to property names; keep these matching the
    /// SQL aliases EXACTLY (including case, since some Dapper configs are
    /// case-sensitive).
    /// </summary>
    private sealed class PriceBarRow
    {
        public DateOnly TradeDate { get; set; }
        public decimal OpenPrice { get; set; }
        public decimal HighPrice { get; set; }
        public decimal LowPrice { get; set; }
        public decimal ClosePrice { get; set; }
        public long Volume { get; set; }
        public decimal? VolumeMA20 { get; set; }
        public decimal? SMA50 { get; set; }
        public decimal? SMA200 { get; set; }
        public decimal? EMA10 { get; set; }
        public decimal? EMA20 { get; set; }
        public decimal? ATRPct { get; set; }
        public decimal? ADR { get; set; }
        public decimal? RSScore { get; set; }

        public decimal? Gain1mPct { get; set; }
        public decimal? Gain3mPct { get; set; }
        public decimal? Gain6mPct { get; set; }

    }
}

/// <summary>
/// Top-level scanner output. Includes both <c>Candidates</c> (the filtered,
/// ranked candidates the operator acts on) and <c>AllResults</c> (every
/// ticker, including warmup-excluded, used for the percentile RS rank and
/// for diagnostics).
/// </summary>
public sealed record ScanResponse(
    bool MarketHealthy,
    DateOnly AsOfDate,
    IReadOnlyList<ScanResult> Candidates,
    IReadOnlyList<ScanResult> AllResults,
    string MarketStatus,
    bool SpyAbove50sma,
    bool Spy10emaAbove20ema);

/// <summary>
/// Snapshot of market-filter state at a given <c>asOfDate</c>. Computed
/// once per day in backtest mode; the scanner never recomputes it during the
/// per-ticker loop.
/// </summary>
public sealed record MarketStatusSnapshot(
    bool IsHealthy,
    string Label, // "Healthy" | "Neutral" | "Weak"
    bool SpyAbove50sma,
    bool Spy10emaAbove20ema);