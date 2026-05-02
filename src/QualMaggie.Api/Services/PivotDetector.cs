namespace QualMaggie.Api.Services;

/// <summary>
/// Pure static helpers for pivot detection and contraction building.
/// 
/// PIVOT BEHAVIOR PARITY WITH PYTHON (pattern_detector.py):
/// 
/// Python uses pandas <c>rolling(window=2*W+1, center=True, min_periods=W+1).max()</c>
/// to detect pivots. Two consequences worth knowing:
///  1. Bar i is a pivot HIGH if <c>high[i] == max(high[i-W .. i+W])</c>, where the
///     window is clipped at array edges.
///  2. Edges (first W and last W bars) ARE eligible to be pivots - pandas
///     uses asymmetric windows there once <c>min_periods</c> is satisfied (W+1 values).
/// 
/// The spec text in §5.4 claims edges are skipped, but the actual Python code
/// allows them. This C# port matches the Python CODE behavior, not the spec
/// description. Edge-case false pivots are accepted as a known property of the
/// algorithm - they tend to be filtered out by the suffix-search downstream.
/// 
/// All math here is decimal. Volumes are long inputs cast to decimal for the
/// avg-volume mean (matching the IndicatorCalculator.VolumeMa pattern).
/// </summary>
public static class PivotDetector
{
    /// <summary>Half-window for centered pivot detection. Hard-coded to 5 per Python.</summary>
    public const int PivotWindow = 5;

    /// <summary>
    /// Identify local pivot highs. Returns an array the same length as
    /// <paramref name="highs"/>; each entry is non-null at a pivot index and
    /// null elsewhere.
    /// </summary>
    /// <remarks>
    /// A pivot high at index <i>i</i> requires <c>highs[i]</c> to be strictly
    /// greater than every other bar in the window. This is the conventional
    /// "swing pivot" definition (Fidelity et al.) and crucially distinguishes
    /// it from <c>pandas.rolling.max()</c>: Python's rolling-max produces a
    /// pivot at every flat bar (since the bar equals the max), which yields
    /// huge numbers of spurious pivots in flat regions. We reject ties
    /// instead - a single bar must dominate its neighborhood. This is one of
    /// the cases where matching Python parity would propagate a real bug.
    /// </remarks>
    public static IReadOnlyList<decimal?> FindPivotHighs(IReadOnlyList<decimal> highs, int window = PivotWindow)
    {
        if (window <= 0)
            throw new ArgumentOutOfRangeException(nameof(window), "window must be positive");

        var n = highs.Count;
        var result = new decimal?[n];
        if (n == 0) return result;

        int minPeriods = window + 1;    // matches Python's min_periods = W+1

        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - window);
            int hi = Math.Min(n - 1, i + window);
            int count = hi - lo + 1;
            if (count < minPeriods) continue;

            // bar i is a pivot high only if its value is strictly greater
            // than every OTHER bar in the window. Ties = not a pivot.
            bool isStrictMax = true;
            for (int j = lo; j <= hi; j++)
            {
                if (j == i) continue;
                if (highs[j] >= highs[i]) { isStrictMax = false; break; }
            }
            if (isStrictMax) result[i] = highs[i];
        }

        return result;
    }

    /// <summary>
    /// Identify local pivot lows (symmetric to pivot highs - strict minimum,
    /// see <see cref="FindPivotHighs"/> for the rationale on rejecting ties).
    /// </summary>
    public static IReadOnlyList<decimal?> FindPivotLows(IReadOnlyList<decimal> lows, int window = PivotWindow)
    {
        if (window <= 0)
            throw new ArgumentOutOfRangeException(nameof(window), "window must be positive");

        var n = lows.Count;
        var result = new decimal?[n];
        if (n == 0) return result;

        int minPeriods = window + 1;

        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - window);
            int hi = Math.Min(n - 1, i + window);
            int count = hi - lo + 1;
            if (count < minPeriods) continue;

            // Strict minimum: bar i must be strictly less than every other
            // bar in the window - no ties allowed.
            bool isStrictMin = true;
            for (int j = lo; j <= hi; j++)
            {
                if (j == i) continue;
                if (lows[j] <= lows[i]) { isStrictMin = false; break; }
            }
            if (isStrictMin) result[i] = lows[i];
        }

        return result;
    }

    /// <summary>
    /// Build contractions by pairing each pivot high with the next pivot low
    /// that comes after it.
    /// 
    /// Per Python pattern_detector._build_contractions: iterate pivot highs
    /// in order; for each, advance through pivot lows until we find one whose
    /// index strictly exceeds the high's index; pair them; advance past that
    /// low so the next high must come after it.
    /// 
    /// AVG VOLUME = mean of volumes for bars in [highIdx..lowIdx] inclusive.
    /// Cast to decimal before summing (long mean is fractional).
    /// </summary>
    public static IReadOnlyList<Contraction> BuildContractions(
        IReadOnlyList<decimal> highs,
        IReadOnlyList<decimal> lows,
        IReadOnlyList<long> volumes,
        IReadOnlyList<DateOnly> dates,
        int window = PivotWindow)
    {
        var n = highs.Count;
        if (lows.Count != n || volumes.Count != n || dates.Count != n)
            throw new ArgumentException(
                "highs/lows/volumes/dates must all be the same length");

        if (n == 0) return Array.Empty<Contraction>();

        var pivotHighs = FindPivotHighs(highs, window);
        var pivotLows = FindPivotLows(lows, window);

        // Indices where pivots exist
        var highIdxs = new List<int>();
        for (int i = 0; i < n; i++) if (pivotHighs[i].HasValue) highIdxs.Add(i);
        var lowIdxs = new List<int>();
        for (int i = 0; i < n; i++) if (pivotLows[i].HasValue) lowIdxs.Add(i);

        if (highIdxs.Count == 0 || lowIdxs.Count == 0)
            return Array.Empty<Contraction>();

        var contractions = new List<Contraction>();
        int usedLowPos = 0;

        foreach (var hIdx in highIdxs)
        {
            // Advance until we find a low strictly after this high
            while (usedLowPos < lowIdxs.Count && lowIdxs[usedLowPos] <= hIdx)
                usedLowPos++;

            if (usedLowPos >= lowIdxs.Count) break;

            int lIdx = lowIdxs[usedLowPos];
            decimal hPrice = highs[hIdx];
            decimal lPrice = lows[lIdx];

            if (hPrice <= 0m) continue;

            decimal rangePct = (hPrice - lPrice) / hPrice;

            // Average volume between hIdx and lIdx, inclusive
            decimal volSum = 0m;
            int volCount = lIdx - hIdx + 1;
            for (int j = hIdx; j <= lIdx; j++)
                volSum += (decimal)volumes[j];
            decimal avgVol = volCount > 0 ? volSum / volCount : 0m;

            contractions.Add(new Contraction(
                High:       hPrice,
                Low:        lPrice,
                RangePct:   Math.Round(rangePct, 4, MidpointRounding.AwayFromZero),
                AvgVolume:  Math.Round(avgVol, 0, MidpointRounding.AwayFromZero),
                HighIndex:  hIdx,
                LowIndex:   lIdx,
                HighDate:   dates[hIdx],
                LowDate:    dates[lIdx]));

            // Advance past the low we just used; the next high must come after it.
            usedLowPos++;
        }

        return contractions;
    }
}

/// <summary>
/// One high-low price contraction within a base.
/// 
/// <c>RangePct</c> is stored as 0-1 ratio (e.g. 0.08 means 8% range).
/// <c>AvgVolume</c> is rounded to 0 decimal places - matches Python's round(x, 0).
/// </summary>
public sealed record Contraction(
    decimal High,
    decimal Low,
    decimal RangePct,
    decimal AvgVolume,
    int HighIndex,
    int LowIndex,
    DateOnly HighDate,
    DateOnly LowDate);