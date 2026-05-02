using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Services
{
    /// <summary>
    /// Episodic Pivot (EP) detector. Parallel to <see cref="VcpDetector"/> but
    /// for the second of the two long setups Qullamaggie trades — a gap-up day
    /// driven by an earnings beat, sector news, or other fundamental catalyst,
    /// in front of a clean base, with first-15-min volume confirmation.
    ///
    /// <para>
    /// Per the transcript (lines 515–688): 10% gap, big volume in first
    /// 15–30 min, gap above all key MAs and overhead resistance, into a base
    /// if not extended. Per CODE_REVIEW.md §5.1 lines 350–357, items 14 of
    /// the spec are achievable with the bar’s indicator data already
    /// collected; items 5 (beat-vs-estimate) became feasible in Phase 9 once
    /// <see cref="FundamentalsSnapshot.EpsEstimate"/> started flowing through
    /// the scanner.
    /// </para>
    ///
    /// <para>
    /// Hard-gate thresholds (return null when not met):
    /// <list type="bullet">
    /// <item>Today’s open vs prior close gap >= <c>MinGapPct</c>
    /// (default 5%, the bottom of “5%” in the transcript anchor cases).</item>
    /// <item>Today’s volume / 20-day volume MA >= <c>MinVolumeSurgeFactor</c>
    /// (default 3×).</item>
    /// <item>Today’s open above SMA50 AND above SMA200 AND above the
    /// max-high of the prior <c>BaseHighsLookback</c> bars.</item>
    /// <item>Computed quality score >= <c>MinSetupQualityScore</c> (the
    /// same threshold VCP uses; operators tune one knob).</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// Five quality dimensions, 0–2 pts each (max = 10):
    /// <list type="number">
    /// <item>Gap size: >=10% +2, >=5% +1.</item>
    /// <item>Volume surge: >=5× +2, >=3× +1.</item>
    /// <item>Above-all-MAs (SMA50, SMA200, base highs): all three +2,
    /// any two +1, otherwise 0.</item>
    /// <item>Beat-of-estimate magnitude: <c>(Eps - EpsEstimate) / |EpsEstimate|</c>
    /// &gt;=50% +2, &gt;=10% +1, otherwise 0. <c>null</c> EPS or estimate
    /// contributes 0 (gracefully degraded — no penalty for missing data,
    /// consistent with the §5.6 dormant-filter posture).</item>
    /// <item>Into a base if not extended: <c>(close - sma50) / sma50</c>
    /// &lt;= 0.25 +2, &lt;= 0.50 +1. Far-extended stocks score 0 here.</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// The detector is binary detection like VCP, NOT a scoring boost like
    /// §5.3 sector momentum, so there’s no “gated off by default” sentinel.
    /// EP candidates surface alongside VCP candidates in the scanner;
    /// downstream decision-management is what decides what to do with them
    /// (entry on the open of the gap day vs. on a pivot break — out of scope
    /// for §5.1).
    /// </para>
    /// </summary>
    public sealed class EpDetector
    {
        public const decimal MinGapPct = 0.05m;
        public const decimal MinVolumeSurgeFactor = 3m;
        public const int BaseHighsLookback = 20;
        public const int MinHistory = BaseHighsLookback + 1;

        private readonly TradingSettings _settings;

        public EpDetector(IOptionsMonitor<TradingSettings> settings)
        {
            _settings = settings.CurrentValue;
        }

        public EpDetector(TradingSettings settings)
        {
            _settings = settings;
        }

        public EpResult? Detect(EpInput input)
        {
            var n = input.Highs.Count;
            if (n < MinHistory) return null;
            if (input.Lows.Count != n || input.Closes.Count != n || input.Opens.Count != n 
                || input.Volumes.Count != n)
                return null;

            decimal prevClose = input.Closes[n - 2];
            decimal todayOpen = input.Opens[n - 1];
            if (prevClose <= 0m) return null;

            decimal gapPct = (todayOpen - prevClose) / prevClose;
            if (gapPct < MinGapPct) return null;

            if (!input.VolumeMa20.HasValue || input.VolumeMa20.Value <= 0m) return null;
            decimal volumeSurge = input.Volumes[n - 1] / input.VolumeMa20.Value;
            if (volumeSurge < MinVolumeSurgeFactor) return null;

            decimal baseHigh = 0m;
            int baseStart = n - 1 - BaseHighsLookback;
            for (int i = baseStart; i <= n - 2; i++)
            {
                if (input.Highs[i] > baseHigh) baseHigh = input.Highs[i];
            }

            bool aboveSma50 = input.Sma50.HasValue && todayOpen > input.Sma50.Value;
            bool aboveSma200 = input.Sma200.HasValue && todayOpen > input.Sma200.Value;
            bool aboveBaseHighs = baseHigh > 0m && todayOpen > baseHigh;

            if (!(aboveSma50 && aboveSma200 && aboveBaseHighs)) return null;

            decimal? beatPct = ComputeBeatPct(input.Eps, input.EpsEstimate);

            decimal todayClose = input.Closes[n - 1];
            int qualityScore = ComputeQualityScore(
                gapPct: gapPct,
                volumeSurge: volumeSurge,
                aboveSma50: aboveSma50,
                aboveSma200: aboveSma200,
                aboveBaseHighs: aboveBaseHighs,
                beatPct: beatPct,
                close: todayClose,
                sma50: input.Sma50);

            if (qualityScore < _settings.MinSetupQualityScore) return null;

            return new EpResult(
                Pattern: "EP",
                PivotPrice: Math.Round(todayOpen, 4, MidpointRounding.AwayFromZero),
                GapPct: Math.Round(gapPct, 4, MidpointRounding.AwayFromZero),
                VolumeSurgeFactor: Math.Round(volumeSurge, 4, MidpointRounding.AwayFromZero),
                BeatPct: beatPct.HasValue 
                            ? Math.Round(beatPct.Value, 4, MidpointRounding.AwayFromZero) 
                            : (decimal?)null,
                QualityScore: qualityScore,
                AboveSma50: aboveSma50,
                AboveSma200: aboveSma200,
                AboveBaseHighs: aboveBaseHighs);
        }

        internal static decimal? ComputeBeatPct(decimal? eps, decimal? epsEstimate)
        {
            if (!eps.HasValue || !epsEstimate.HasValue) return null;
            if (epsEstimate.Value == 0m) return null;
            return (eps.Value - epsEstimate.Value) / Math.Abs(epsEstimate.Value);
        }

        internal static int ComputeQualityScore(
            decimal gapPct,
            decimal volumeSurge,
            bool aboveSma50,
            bool aboveSma200,
            bool aboveBaseHighs,
            decimal? beatPct,
            decimal close,
            decimal? sma50)
        {
            int score = 0;

            if (gapPct >= 0.10m) score += 2;
            else if (gapPct >= 0.05m) score += 1;

            if (volumeSurge >= 5m) score += 2;
            else if (volumeSurge >= 3m) score += 1;

            int aboveCount = (aboveSma50 ? 1 : 0) + (aboveSma200 ? 1 : 0) + (aboveBaseHighs ? 1 : 0);
            if (aboveCount == 3) score += 2;
            else if (aboveCount == 2) score += 1;

            if (beatPct.HasValue)
            {
                if (beatPct.Value >= 0.50m) score += 2;
                else if (beatPct.Value >= 0.10m) score += 1;
            }

            if (sma50.HasValue && sma50.Value > 0m)
            {
                decimal extension = (close - sma50.Value) / sma50.Value;
                if (extension <= 0.25m) score += 2;
                else if (extension <= 0.50m) score += 1;
            }

            return score;
        }
    }

    /// <summary>
    /// Bundle of price + indicator + (optional) fundamentals data needed to
    /// detect an Episodic Pivot. The price arrays must be sorted oldest-first
    /// and all four price arrays plus <see cref="Volumes"/> must be the same
    /// length. The latest bar (index <c>n-1</c>) is the candidate “gap day”.
    ///
    /// <para>
    /// <see cref="VolumeMa20"/> is the latest bar’s 20-day volume moving
    /// average (already computed by IndicatorService) used for the volume
    /// surge factor. <see cref="Sma50"/> / <see cref="Sma200"/> are the latest
    /// bar’s moving averages, used for the “above all MAs” gate.
    /// </para>
    ///
    /// <para>
    /// <see cref="Eps"/> / <see cref="EpsEstimate"/> are last-reported EPS
    /// vs. the analyst consensus. Both nullable; the detector gracefully
    /// degrades when either is null (no quality bonus, no penalty) — parallels
    /// the dormant-filter pattern from §5.6.
    /// </para>
    /// </summary>
    public sealed record EpInput(
        IReadOnlyList<decimal> Opens,
        IReadOnlyList<decimal> Highs,
        IReadOnlyList<decimal> Lows,
        IReadOnlyList<decimal> Closes,
        IReadOnlyList<long> Volumes,
        decimal? VolumeMa20,
        decimal? Sma50,
        decimal? Sma200,
        decimal? Eps,
        decimal? EpsEstimate);

    /// <summary>
    /// EP detection result. Returned only when every hard gate passed AND the
    /// quality score is &gt; the configured minimum. Ratios (<see cref="GapPct"/>,
    /// <see cref="BeatPct"/>) are stored as 0–1 fractions; the API converts to
    /// 0–100 at the boundary (parallel to the VCP fields, see <see cref="ScanResult"/>).
    /// </summary>
    public sealed record EpResult(
        string Pattern,
        decimal PivotPrice,
        decimal GapPct,
        decimal VolumeSurgeFactor,
        decimal? BeatPct,
        int QualityScore,
        bool AboveSma50,
        bool AboveSma200,
        bool AboveBaseHighs);
}
