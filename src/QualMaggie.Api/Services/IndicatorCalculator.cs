namespace QualMaggie.Api.Services;

/// <summary>
/// Pure indicator math. No DB, no DI, no async. Every method takes plain
/// IReadOnlyList inputs and returns IReadOnlyList outputs of the same length
/// (with leading nulls during warm-up).
/// 
/// SEPARATION RATIONALE: this is split out from IndicatorService specifically
/// so that 100% of the indicator logic is unit-testable without touching SQL.
/// IndicatorService loads/saves; IndicatorCalculator does the math.
/// 
/// All financial values are decimal (per Critical Decimal Rule). The two
/// permitted double exceptions (Math.Sqrt for Sharpe, Math.Log/Exp) do NOT
/// appear here - indicators don't need irrational-number math.
/// </summary>
public static class IndicatorCalculator
{
    // ---------- DECIMAL CAP CONSTANTS ----------

    /// <summary>
    /// Maximum value that fits in DECIMAL(10,6). Used to cap ATRPct and RSScore
    /// before storage so a runaway computation doesn't error the whole batch
    /// with "numeric value out of range" - the original Python pain point that
    /// motivated this port.
    /// </summary>
    public const decimal Decimal10x6Max = 9999.999999m;

    // ---------- SMA ----------

    /// <summary>
    /// Rolling n-bar simple moving average. Returns null for indices where
    /// there isn't yet a full window of <paramref name="period"/> bars.
    /// </summary>
    public static IReadOnlyList<decimal?> Sma(IReadOnlyList<decimal> values, int period)
    {
        if (period <= 0)
            throw new ArgumentOutOfRangeException(nameof(period), "period must be positive");

        var n = values.Count;
        var result = new decimal?[n];
        if (n == 0) return result;

        // Running sum optimization: O(n) instead of O(n*period).
        decimal windowSum = 0m;
        for (int i = 0; i < n; i++)
        {
            windowSum += values[i];
            if (i >= period) windowSum -= values[i - period];

            if (i >= period - 1)
                result[i] = windowSum / period;
        }
        return result;
    }

    // ---------- EMA ----------

    /// <summary>
    /// Exponential moving average. Smoothing factor k = 2 / (span + 1).
    /// Seeded with values[0] (matches pandas ewm(span, adjust=False)).
    /// 
    /// Returns one value per input index - null only if the input is empty.
    /// EMA never has a "warm-up null" period because it's seeded with the
    /// first value and immediately produces a result.
    /// </summary>
    public static IReadOnlyList<decimal?> Ema(IReadOnlyList<decimal> values, int span)
    {
        if (span <= 0)
            throw new ArgumentOutOfRangeException(nameof(span), "span must be positive");

        var n = values.Count;
        var result = new decimal?[n];
        if (n == 0) return result;

        // k as decimal - accept truncation at decimal's 28-29 sig figs.
        // Cumulative drift over 200 bars is in the 13th decimal place.
        decimal k = 2m / (span + 1m);
        decimal oneMinusK = 1m - k;

        decimal ema = values[0];
        result[0] = ema;
        for (int i = 1; i < n; i++)
        {
            ema = values[i] * k + ema * oneMinusK;
            result[i] = ema;
        }
        return result;
    }

    // ---------- True Range / ATR ----------

    /// <summary>
    /// True Range per bar. TR = max(High-Low, |High-PrevClose|, |Low-PrevClose|).
    /// First bar has no PrevClose so returns null at index 0.
    /// 
    /// Inputs MUST be parallel arrays of equal length. No defensive length check
    /// in hot-path code - caller is responsible.
    /// </summary>
    public static IReadOnlyList<decimal?> TrueRange(
        IReadOnlyList<decimal> highs,
        IReadOnlyList<decimal> lows,
        IReadOnlyList<decimal> closes)
    {
        var n = highs.Count;
        if (lows.Count != n || closes.Count != n)
            throw new ArgumentException("highs/lows/closes must be the same length");

        var result = new decimal?[n];
        if (n == 0) return result;

        // Bar 0: no previous close. Convention here is to leave it null so
        // the SMA-of-TR (ATR) doesn't include a phantom value.
        result[0] = null;

        for (int i = 1; i < n; i++)
        {
            var prevClose = closes[i - 1];
            var hl = highs[i] - lows[i];
            var hpc = Math.Abs(highs[i] - prevClose);
            var lpc = Math.Abs(lows[i] - prevClose);
            result[i] = Math.Max(hl, Math.Max(hpc, lpc));
        }
        return result;
    }

    /// <summary>
    /// ATR(period) = period-bar SMA of True Range.
    /// Per spec §5.1: "ATR = 14-bar SMA of True Range" - NOT Wilder's smoothing.
    /// 
    /// Because TR[0] is null, the first valid ATR is at index <period></period>
    /// (need <period></period> consecutive non-null TR values, which start at index 1
    /// and require <period></period> of them - so ATR[period] is the first valid).
    /// </summary>
    public static IReadOnlyList<decimal?> Atr(
        IReadOnlyList<decimal> highs,
        IReadOnlyList<decimal> lows,
        IReadOnlyList<decimal> closes,
        int period = 14)
    {
        var tr = TrueRange(highs, lows, closes);
        var n = tr.Count;
        var result = new decimal?[n];
        if (n == 0) return result;

        // SMA over the non-null suffix of TR. Manual loop because tr is decimal?.
        decimal windowSum = 0m;
        int countInWindow = 0;
        for (int i = 0; i < n; i++)
        {
            var addVal = tr[i];
            if (addVal.HasValue)
            {
                windowSum += addVal.Value;
                countInWindow++;
            }

            if (i >= period)
            {
                var dropVal = tr[i - period];
                if (dropVal.HasValue)
                {
                    windowSum -= dropVal.Value;
                    countInWindow--;
                }
            }

            // Need a full window of valid TR values to emit ATR
            if (countInWindow == period)
                result[i] = windowSum / period;
        }
        return result;
    }

    /// <summary>
    /// ATRPct = ATR / Close * 100. Capped at Decimal10x6Max for storage safety.
    /// Returns null wherever ATR is null or close is zero.
    /// </summary>
    public static IReadOnlyList<decimal?> AtrPct(
        IReadOnlyList<decimal?> atr,
        IReadOnlyList<decimal> closes)
    {
        var n = atr.Count;
        if (closes.Count != n)
            throw new ArgumentException("atr and closes must be the same length");

        var result = new decimal?[n];
        for (int i = 0; i < n; i++)
        {
            if (!atr[i].HasValue) continue;
            if (closes[i] == 0m) continue; // defensive, should not happen on real data
            var pct = atr[i]!.Value / closes[i] * 100m;
            result[i] = Math.Min(pct, Decimal10x6Max);
        }
        return result;
    }

    // ---------- ADR (Average Daily Range in dollars) ----------

    /// <summary>
    /// ADR(period) = period-bar SMA of (High - Low). Returns dollar amounts,
    /// not percentages.
    /// </summary>
    public static IReadOnlyList<decimal?> Adr(
        IReadOnlyList<decimal> highs,
        IReadOnlyList<decimal> lows,
        int period = 20)
    {
        var n = highs.Count;
        if (lows.Count != n)
            throw new ArgumentException("highs and lows must be the same length");

        // Build the daily range list, then SMA it.
        var range = new decimal[n];
        for (int i = 0; i < n; i++)
        {
            range[i] = highs[i] - lows[i];
        }
        return Sma(range, period);
    }

    // ---------- VolumeMA20 ----------

    /// <summary>
    /// 20-bar SMA of volume. Volume is long (BIGINT in DB) but the mean of
    /// 20 longs is fractional - return decimal.
    /// 
    /// Cast each long to decimal BEFORE summing (per spec NH5 fix). Casting
    /// after summing risks overflow on extreme tickers (1B shares x 20 bars
    /// would overflow long if tickers ever get that liquid).
    /// </summary>
    public static IReadOnlyList<decimal?> VolumeMa(IReadOnlyList<long> volumes, int period = 20)
    {
        if (period <= 0)
            throw new ArgumentOutOfRangeException(nameof(period), "period must be positive");

        var n = volumes.Count;
        var result = new decimal?[n];
        if (n == 0) return result;

        decimal windowSum = 0m;
        for (int i = 0; i < n; i++)
        {
            windowSum += (decimal)volumes[i];
            if (i >= period) windowSum -= (decimal)volumes[i - period];

            if (i >= period - 1)
                result[i] = windowSum / period;
        }
        return result;
    }

    // ---------- RS Score ----------

    /// <summary>
    /// Relative Strength vs market over <paramref name="lookback"/> bars.
    /// RS = (stock[i] / stock[i-lookback]) / (market[i] / market[i-lookback]).
    /// 
    /// Per spec §5.1: RS > 1.0 = outperforming. Cap at Decimal10x6Max for
    /// DECIMAL(10,6) storage safety.
    /// 
    /// Returns null where:
    /// - i < lookback (insufficient history),
    /// - either historical close is zero (defensive - division by zero),
    /// - the stock or market arrays are empty.
    /// 
    /// The two arrays MUST already be aligned by TradeDate. This method does
    /// NOT do that alignment - caller must zip the price series first
    /// (IndicatorService.ComputeAllAsync handles it).
    /// </summary>
    public static IReadOnlyList<decimal?> RsScore(
        IReadOnlyList<decimal> stockCloses,
        IReadOnlyList<decimal> marketCloses,
        int lookback)
    {
        if (lookback <= 0)
            throw new ArgumentOutOfRangeException(nameof(lookback), "lookback must be positive");

        var n = stockCloses.Count;
        if (marketCloses.Count != n)
            throw new ArgumentException("stockCloses and marketCloses must be aligned (same length)");

        var result = new decimal?[n];
        for (int i = lookback; i < n; i++)
        {
            var stockBase = stockCloses[i - lookback];
            var marketBase = marketCloses[i - lookback];
            if (stockBase == 0m || marketBase == 0m) continue;

            var stockPerf = stockCloses[i] / stockBase;
            var marketPerf = marketCloses[i] / marketBase;
            if (marketPerf == 0m) continue;

            var rs = stockPerf / marketPerf;
            result[i] = Math.Min(rs, Decimal10x6Max);
        }
        return result;
    }

    // -------- Percent change (CODE_REVIEW.md §5.2 gainer scans) --------

    /// <summary>
    /// Per-bar percent change vs <paramref name="lookback"/> bars ago.
    /// <c>(closes[i] / closes[i - lookback] - 1) * 100</c>. Returns null for
    /// indices before the lookback window has filled.
    /// </summary>
    /// <para>
    /// Per CODE_REVIEW.md §5.2 transcript line 811-815: "I recommend you do
    /// three scans ... a one month gainer scan, a three month gainer scan, and
    /// a six month gainer scan." This helper computes the raw % change for one
    /// window; <see cref="IndicatorService.ComputeRows"/> calls it three times
    /// with the configured 1m / 3m / 6m lookback values to populate the three
    /// gainer columns on PriceData.
    /// </para>
    /// <para>
    /// Distinct from <see cref="RsScore"/>: that’s a stock-vs-market RATIO
    /// (relative strength); this is a stock-only RAW PERCENT CHANGE
    /// (absolute price action). A 6-month gainer of +80% means the stock is
    /// up 80% in 6 months regardless of what the market did.
    /// </para>
    /// <para>
    /// Capped at <see cref="Decimal10x6Max"/> for DECIMAL(10,6) storage
    /// safety. The cap of 9999.999999% means a 100x in the lookback window
    /// would saturate - in practice nothing legitimate ever hits this; it’s
    /// a defensive sentinel against runaway computation on malformed data
    /// (the same pattern used by <see cref="RsScore"/> and
    /// <see cref="AtrPct"/>). Negative values are NOT capped on the lower
    /// bound: a -100% theoretical floor is well within DECIMAL(10,6)’s
    /// negative range.
    /// </para>
    /// <para>
    /// Returns null where:
    /// <list type="bullet">
    /// <item>lookback (insufficient history),</item>
    /// <item>the historical close is zero (defensive - division by zero).</item>
    /// </list>
    /// </para>
    /// </summary>
    public static IReadOnlyList<decimal?> PercentChange(
        IReadOnlyList<decimal> closes,
        int lookback)
    {
        if (lookback <= 0)
            throw new ArgumentOutOfRangeException(nameof(lookback), "lookback must be positive");

        var n = closes.Count;
        var result = new decimal?[n];
        for (int i = lookback; i < n; i++)
        {
            var basePrice = closes[i - lookback];
            if (basePrice == 0m) continue;

            var pct = (closes[i] / basePrice - 1m) * 100m;
            // Cap on the upside only - negative values can legitimately reach
            // -100%, and DECIMAL(10,6) handles that fine. Math.Min on the
            // upside matches the defensive cap pattern used by RsScore/AtrPct.
            result[i] = pct > Decimal10x6Max ? Decimal10x6Max : pct;
        }
        return result;
    }

    // -------- EMA cross count (choppy-stock personality, CODE_REVIEW.md §5.4) --------

    /// <summary>
    /// Count how many times the close crossed the EMA over the most recent
    /// <paramref name="lookback"/> bars. A "crossing" is defined as a sign-flip
    /// of <c>(close - ema)</c> between two consecutive bars; bar i-1 close was
    /// at-or-above the EMA and bar i close is below, OR vice versa.
    /// </summary>
    /// <para>
    /// Per the transcript (lines 609–713) and §5.4 of CODE_REVIEW.md: a stock
    /// that historically whips back and forth across the 10-EMA is a poor
    /// candidate for a 10-EMA-trail strategy because it gets stopped out
    /// repeatedly. Empirical guidance: a "clean trender" might cross 8±5
    /// times in 252 bars; a "choppy stock" 50± times.
    /// </para>
    /// <para>
    /// Boundary convention: <c>close == ema</c> is treated as "at-or-above"
    /// (i.e. NOT below). A stock that hovers exactly on the EMA therefore
    /// doesn't generate spurious crossings. If either side of a pair has a
    /// null EMA (warm-up), that pair is skipped — only pairs with two valid
    /// EMA values contribute. EMA never has a warm-up null period in practice
    /// (it's seeded with the first close), so this guard is defensive only.
    /// </para>
    /// <para>
    /// If <paramref name="lookback"/> exceeds the available bar count, the
    /// count uses whatever is available — the function returns an honest
    /// count of the data it has rather than a null sentinel. This is a
    /// "personality assessment" of the ticker, not a warm-up indicator.
    /// Returns 0 for empty input.
    /// </para>
    /// </summary>
    /// <param name="closes">Daily close prices, oldest-first.</param>
    /// <param name="ema">EMA values aligned to <paramref name="closes"/> (e.g. 10-EMA).</param>
    /// <param name="lookback">Most recent N bars to consider. Must be positive.</param>
    public static int EmaCrossCount(
        IReadOnlyList<decimal> closes,
        IReadOnlyList<decimal?> ema,
        int lookback)
    {
        if (lookback <= 0)
            throw new ArgumentOutOfRangeException(nameof(lookback), "lookback must be positive");

        var n = closes.Count;
        if (ema.Count != n)
            throw new ArgumentException("closes and ema must be the same length");
        if (n < 2) return 0;

        // Window: the most recent `lookback` bars, but clamped to the
        // available history. We need (lookback) BARS, which is (lookback - 1)
        // adjacent pairs from the tail.
        int windowStart = Math.Max(0, n - lookback);

        int crossings = 0;
        for (int i = windowStart + 1; i < n; i++)
        {
            var prevEma = ema[i - 1];
            var currEma = ema[i];
            if (!prevEma.HasValue || !currEma.HasValue) continue;

            // "Below" == strict <. Equality is treated as at-or-above so a
            // close that touches the EMA exactly is not a crossing.
            bool prevBelow = closes[i - 1] < prevEma.Value;
            bool currBelow = closes[i] < currEma.Value;
            if (prevBelow != currBelow) crossings++;
        }

        return crossings;
    }

}