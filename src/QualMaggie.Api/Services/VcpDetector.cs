using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Services;

/// <summary>
/// Volatility Contraction Pattern detector. Ports backend/core/pattern_detector.py
/// to C#, with the documented bug fixes from spec §8 applied:
///  - Fix 2: Prior-move check using <c>PriorMoveLookbackDays</c>.
///  - Fix 3: <c>MaxStopAsAdrFraction = 2.0</c> (Python had 0.67 which silently rejected ALL trades).
///  - Fix 4: Quality score gate at <c>MinSetupQualityScore</c>.
///  - Fix 5: Strict higher lows.
///  - RS quality thresholds use 1.10 / 1.0 (Python had 0.10 / 0.0 - wrong for ratio-based RS).
/// 
/// VCP detection works on the most recent 120 bars (PatternLookback). The full
/// price history must be supplied because Fix 2's prior-move check looks back
/// <c>PriorMoveLookbackDays</c> CALENDAR DAYS before the base start.
/// 
/// Returns null when:
///  - history is too short (< 60 bars), OR
///  - any of the 8 validation gates fail (counts, suffix monotonicity, higher
///    lows, tightness, base duration, prior move, distance from pivot, quality).
/// </summary>
public sealed class VcpDetector
{
    /// <summary>Bars of history used for VCP detection (matches Python _PATTERN_LOOKBACK).</summary>
    public const int PatternLookback = 120;

    /// <summary>Minimum bars required to attempt detection (matches Python _MIN_HISTORY).</summary>
    public const int MinHistory = 60;

    /// <summary>3% -- close must be within 3% below pivot (still in base).</summary>
    public const decimal MaxDistancePct = 0.03m;

    /// <summary>2% -- close within 2% above/below pivot is breakout-imminent.</summary>
    public const decimal BreakoutDistancePct = 0.02m;

    private readonly TradingSettings _settings;

    /// <summary>
    /// Live scanning constructor — called by DI. Reads CurrentValue once so
    /// a settings change mid-scan does not affect an in-flight detection.
    /// </summary>
    public VcpDetector(IOptionsMonitor<TradingSettings> settings)
    {
        _settings = settings.CurrentValue;
    }

    /// <summary>
    /// Snapshot constructor — used by the backtester so VCP detection always
    /// uses the same settings snapshot that was captured at run creation time.
    /// </summary>
    public VcpDetector(TradingSettings settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// Run VCP detection on the supplied bars. Bars must be sorted oldest-first.
    /// 
    /// <paramref name="input"/> contains the FULL price history (not just the
    /// 120-bar window) so the prior-move lookback can reach further back.
    /// </summary>
    public VcpResult? Detect(VcpInput input)
    {
        var s = _settings;
        var n = input.Highs.Count;

        if (n < MinHistory) return null;

        // 120-bar detection window (oldest-first -> tail = most recent 120)
        int windowStart = Math.Max(0, n - PatternLookback);
        int windowLen = n - windowStart;

        var winHighs = SliceDecimal(input.Highs, windowStart, windowLen);
        var winLows = SliceDecimal(input.Lows, windowStart, windowLen);
        var winCloses = SliceDecimal(input.Closes, windowStart, windowLen);
        var winVols = SliceLong(input.Volumes, windowStart, windowLen);
        var winDates = SliceDate(input.Dates, windowStart, windowLen);

        // ------------ Build contractions ------------
        var allContractions = PivotDetector.BuildContractions(
            winHighs, winLows, winVols, winDates);

        if (allContractions.Count < s.VcpMinContractions) return null;

        // ------------ Find longest valid suffix ------------
        // Iterate oldest->newest; first start whose suffix passes all checks
        // produces the longest valid suffix.
        decimal maxDepth = s.VcpMaxDepthPct / 100m;
        IReadOnlyList<Contraction> contractions = Array.Empty<Contraction>();

        for (int start = 0; start < allContractions.Count; start++)
        {
            int suffixLen = allContractions.Count - start;
            if (suffixLen < s.VcpMinContractions) break; // can't produce a valid suffix anymore

            bool rangesOk = true;
            bool volumesOk = true;
            bool depthOk = true;

            for (int i = start; i < allContractions.Count - 1; i++)
            {
                if (!(allContractions[i].RangePct > allContractions[i + 1].RangePct))
                    rangesOk = false;
                if (!(allContractions[i].AvgVolume > allContractions[i + 1].AvgVolume))
                    volumesOk = false;
            }
            for (int i = start; i < allContractions.Count; i++)
            {
                if (allContractions[i].RangePct > maxDepth)
                {
                    depthOk = false;
                    break;
                }
            }

            if (rangesOk && volumesOk && depthOk)
            {
                var suffix = new Contraction[suffixLen];
                for (int i = 0; i < suffixLen; i++) suffix[i] = allContractions[start + i];
                contractions = suffix;
                break;
            }
        }

        if (contractions.Count < s.VcpMinContractions) return null;

        // ------------ Fix 5: Strict higher lows ------------
        bool hasHigherLows = HasStrictHigherLows(contractions);
        if (!hasHigherLows) return null;

        // ------------ Last contraction tightness ------------
        decimal lastRange = contractions[^1].RangePct;
        decimal maxLastRange = s.VcpTightnessFactorPct / 100m;
        if (lastRange > maxLastRange) return null;

        // ------------ Base duration ------------
        DateOnly firstHighDate = contractions[0].HighDate;
        DateOnly lastLowDate = contractions[^1].LowDate;
        int baseDays = lastLowDate.DayNumber - firstHighDate.DayNumber;
        if (baseDays < s.VcpMinDaysInBase || baseDays > s.VcpMaxDaysInBase)
            return null;

        // ------------ Fix 2: Prior move ------------
        decimal priorMovePct = ComputePriorMove(input, firstHighDate, s.PriorMoveLookbackDays);
        if (priorMovePct < s.MinPriorMovePct / 100m) return null;

        // ------------ Distance from pivot ------------
        decimal lastPivotHigh = contractions[^1].High;
        if (lastPivotHigh <= 0m) return null;

        decimal currentClose = winCloses[^1];
        decimal distance = (lastPivotHigh - currentClose) / lastPivotHigh;
        // distance > 0 = below pivot; < 0 = above pivot
        if (distance > MaxDistancePct) return null;         // too far below
        if (distance < -BreakoutDistancePct) return null;   // already broken out too far

        // ------------ Fix 4: Quality score ------------
        int qualityScore = ComputeQualityScore(
            contractions, priorMovePct, hasHigherLows, input.RsScore,
            input.ChoppyCrossCount, s.ChoppyEmaCrossThreshold, s.ChoppyEmaCrossPenalty);
        if (qualityScore < s.MinSetupQualityScore) return null;

        // ------------ Build result ------------
        bool isBreakoutCandidate = Math.Abs(distance) <= BreakoutDistancePct;
        bool preferredQuality = contractions.Count >= s.VcpPreferredContractions;

        return new VcpResult(
            Pattern:                "VCP",
            ContractionsCount:      contractions.Count,
            RangesPct:              contractions.Select(c => c.RangePct).ToArray(),
            Volumes:                contractions.Select(c => c.AvgVolume).ToArray(),
            PivotHigh:              Math.Round(lastPivotHigh, 4, MidpointRounding.AwayFromZero),
            CurrentClose:           Math.Round(currentClose, 4, MidpointRounding.AwayFromZero),
            DistanceFromHighPct:    Math.Round(distance, 4, MidpointRounding.AwayFromZero),
            IsBreakoutCandidate:    isBreakoutCandidate,
            TightestRangePct:       Math.Round(lastRange, 4, MidpointRounding.AwayFromZero),
            PreferredQuality:       preferredQuality,
            PriorMovePct:           Math.Round(priorMovePct, 4, MidpointRounding.AwayFromZero),
            HasHigherLows:          hasHigherLows,
            QualityScore:           qualityScore,
            BaseLengthDays:         baseDays);
    }

    /// <summary>
    /// Check Bug #1 (Fix 3) - reject the entry if the proposed stop distance
    /// is unreasonably wide vs the stock's average daily range.
    /// 
    /// Per spec §5.4: <c>stop_distance_pct > adr_pct * MaxStopAsAdrFraction</c> -> reject.
    /// 
    /// With <c>MaxStopAsAdrFraction = 2.0</c> and <c>StopLossAdrMultiplier = 1.5</c>,
    /// valid stops pass through. Python had <c>MaxStopAsAdrFraction = 0.67</c>
    /// which silently rejected ALL trades.
    /// </summary>
    public bool IsStopWithinAdrLimit(decimal entryPrice, decimal stopPrice, decimal adrPct)
    {
        if (entryPrice <= 0m) return false;
        if (stopPrice >= entryPrice) return false;

        var s = _settings;
        decimal stopDistancePct = (entryPrice - stopPrice) / entryPrice * 100m;
        return stopDistancePct <= adrPct * s.MaxStopAsAdrFraction;
    }

    // ------------ Internal helpers (exposed via InternalsVisibleTo for tests) ------------

    internal static bool HasStrictHigherLows(IReadOnlyList<Contraction> contractions)
    {
        for (int i = 1; i < contractions.Count; i++)
        {
            if (!(contractions[i].Low > contractions[i - 1].Low))
                return false;
        }
        return true;
    }

    internal static decimal ComputePriorMove(VcpInput input, DateOnly baseStartDate, int lookbackDays)
    {
        if (lookbackDays <= 0) return 0m;

        DateOnly priorStart = baseStartDate.AddDays(-lookbackDays);

        // bars where date >= priorStart && date < baseStart
        decimal? maxHighInPrior = null;
        for (int i = 0; i < input.Dates.Count; i++)
        {
            var d = input.Dates[i];
            if (d >= priorStart && d < baseStartDate)
            {
                var h = input.Highs[i];
                if (!maxHighInPrior.HasValue || h > maxHighInPrior.Value)
                    maxHighInPrior = h;
            }
        }
        if (!maxHighInPrior.HasValue) return 0m;

        // price at base start: close on or just before baseStartDate (latest)
        decimal? priceAtBaseStart = null;
        DateOnly bestDate = DateOnly.MinValue;
        for (int i = 0; i < input.Dates.Count; i++)
        {
            var d = input.Dates[i];
            if (d <= baseStartDate && d >= bestDate)
            {
                bestDate = d;
                priceAtBaseStart = input.Closes[i];
            }
        }

        if (!priceAtBaseStart.HasValue || priceAtBaseStart.Value <= 0m) return 0m;

        return Math.Round(maxHighInPrior.Value / priceAtBaseStart.Value - 1m, 4,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Quality score 0-10. Five dimensions, 0-2 pts each.
    /// 
    /// RS thresholds use 1.10 / 1.0 (NOT Python's 0.10 / 0.0, which assumed
    /// RS was a delta-from-1 instead of a ratio).
    /// </summary>
    internal static int ComputeQualityScore(
        IReadOnlyList<Contraction> contractions,
        decimal priorMovePct,
        bool hasHigherLows,
        decimal? rsScore,
        int? choppyCrossCount = null,
        int choppyThreshold = 30,
        int choppyPenalty = 0)
    {
        int score = 0;

        // 1. Prior move strength
        if (priorMovePct >= 0.50m) score += 2;
        else if (priorMovePct >= 0.30m) score += 1;

        // 2. Contractions count
        int count = contractions.Count;
        if (count >= 4) score += 2;
        else if (count >= 3) score += 1;

        // 3. Volume dry-up - last vs first contraction
        if (contractions.Count >= 2)
        {
            decimal firstVol = contractions[0].AvgVolume;
            decimal lastVol = contractions[^1].AvgVolume;
            if (firstVol > 0m)
            {
                decimal volRatio = lastVol / firstVol;
                if (volRatio < 0.40m) score += 2;
                else if (volRatio < 0.65m) score += 1;
            }
        }

        // 4. Higher lows
        if (hasHigherLows) score += 2;

        // 5. RS vs market - fixed thresholds for ratio-based RS
        if (rsScore.HasValue)
        {
            if (rsScore.Value > 1.10m) score += 2;
            else if (rsScore.Value > 1.0m) score += 1;
        }

        //6 Chopy-stock penalty 
        if (choppyPenalty > 0 && choppyCrossCount.HasValue 
            && choppyCrossCount.Value > choppyThreshold)
        {
            score -= choppyPenalty;
        }
        return score < 0 ? 0 : score;

    }

    private static decimal[] SliceDecimal(IReadOnlyList<decimal> src, int start, int len)
    {
        var arr = new decimal[len];
        for (int i = 0; i < len; i++) arr[i] = src[start + i];
        return arr;
    }

    private static long[] SliceLong(IReadOnlyList<long> src, int start, int len)
    {
        var arr = new long[len];
        for (int i = 0; i < len; i++) arr[i] = src[start + i];
        return arr;
    }

    private static DateOnly[] SliceDate(IReadOnlyList<DateOnly> src, int start, int len)
    {
        var arr = new DateOnly[len];
        for (int i = 0; i < len; i++) arr[i] = src[start + i];
        return arr;
    }
}

// ------------ Input / Output records ------------

/// <summary>
/// Bundle of price history needed to detect a VCP. All four arrays must be
/// the same length and sorted oldest-first by date.
/// <paramref name="RsScore"/> is the ticker's most recent RS score (already
/// computed by IndicatorService) - a ratio against the market filter ticker.
/// </summary>
public sealed record VcpInput(
    IReadOnlyList<decimal> Highs,
    IReadOnlyList<decimal> Lows,
    IReadOnlyList<decimal> Closes,
    IReadOnlyList<long> Volumes,
    IReadOnlyList<DateOnly> Dates,
    decimal? RsScore,
    int? ChoppyCrossCount = null);

/// <summary>
/// VCP detection result. Ratios (RangesPct, DistanceFromHighPct, TightestRangePct,
/// PriorMovePct) are stored as 0-1 fractions; the API converts to 0-100 at the
/// boundary per spec §19.4.
/// </summary>
public sealed record VcpResult(
    string Pattern,
    int ContractionsCount,
    IReadOnlyList<decimal> RangesPct,
    IReadOnlyList<decimal> Volumes,
    decimal PivotHigh,
    decimal CurrentClose,
    decimal DistanceFromHighPct,
    bool IsBreakoutCandidate,
    decimal TightestRangePct,
    bool PreferredQuality,
    decimal PriorMovePct,
    bool HasHigherLows,
    int QualityScore,
    int BaseLengthDays);