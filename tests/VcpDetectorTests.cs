using FluentAssertions;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Services;
using Xunit;

namespace QualMaggie.Api.Tests.Services;

/// <summary>
/// Unit tests for <see cref="VcpDetector"/> – detection logic, quality scoring,
/// stop-width validation and internal helpers.
/// </summary>
public class VcpDetectorTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static TradingSettings DefaultSettings() => new()
    {
        VcpMinContractions       = 2,
        VcpPreferredContractions = 3,
        VcpTightnessFactorPct    = 25m,
        VcpMaxDepthPct           = 35m,
        VcpMinDaysInBase         = 10,
        VcpMaxDaysInBase         = 60,
        MinPriorMovePct          = 30m,
        PriorMoveLookbackDays    = 126,
        MaxStopAsAdrFraction     = 2m,
        MinSetupQualityScore     = 0,   // disabled for most detect-tests
        StopLossAdrMultiplier    = 1.5m,
    };

    private static VcpDetector Make(TradingSettings? s = null) =>
        new(s ?? DefaultSettings());

    /// <summary>
    /// Build a minimal VcpInput with <paramref name="n"/> bars.
    /// All bars are flat (price=100, range=1) unless the caller overrides.
    /// </summary>
    private static VcpInput FlatInput(int n, decimal? rsScore = null)
    {
        var dates  = Enumerable.Range(0, n).Select(i => new DateOnly(2023, 1, 1).AddDays(i)).ToList();
        var closes = Enumerable.Repeat(100m, n).ToList();
        var highs  = Enumerable.Repeat(101m, n).ToList();
        var lows   = Enumerable.Repeat(99m, n).ToList();
        var vols   = Enumerable.Repeat(1_000_000L, n).ToList();
        return new VcpInput(highs, lows, closes, vols, dates, rsScore);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Detect – early-exit guards
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Detect_TooFewBars_ReturnsNull()
    {
        var input = FlatInput(VcpDetector.MinHistory - 1);
        Make().Detect(input).Should().BeNull();
    }

    [Fact]
    public void Detect_MinHistoryExactly_DoesNotThrow()
    {
        // Should not throw; may return null but not crash.
        var input = FlatInput(VcpDetector.MinHistory);
        var act = () => Make().Detect(input);
        act.Should().NotThrow();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // HasStrictHigherLows (internal)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void HasStrictHigherLows_SingleContraction_ReturnsTrue()
    {
        var c = new[] { MakeContraction(low: 10m) };
        VcpDetector.HasStrictHigherLows(c).Should().BeTrue();
    }

    [Fact]
    public void HasStrictHigherLows_Ascending_ReturnsTrue()
    {
        var contractions = new[]
        {
            MakeContraction(low: 10m),
            MakeContraction(low: 12m),
            MakeContraction(low: 15m),
        };
        VcpDetector.HasStrictHigherLows(contractions).Should().BeTrue();
    }

    [Fact]
    public void HasStrictHigherLows_FlatLow_ReturnsFalse()
    {
        var contractions = new[]
        {
            MakeContraction(low: 10m),
            MakeContraction(low: 10m),   // equal – not strictly higher
        };
        VcpDetector.HasStrictHigherLows(contractions).Should().BeFalse();
    }

    [Fact]
    public void HasStrictHigherLows_DecendingLow_ReturnsFalse()
    {
        var contractions = new[]
        {
            MakeContraction(low: 15m),
            MakeContraction(low: 10m),
        };
        VcpDetector.HasStrictHigherLows(contractions).Should().BeFalse();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ComputePriorMove (internal)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ComputePriorMove_ZeroLookback_ReturnsZero()
    {
        var input = FlatInput(100);
        var result = VcpDetector.ComputePriorMove(input, new DateOnly(2023, 4, 1), lookbackDays: 0);
        result.Should().Be(0m);
    }

    [Fact]
    public void ComputePriorMove_NoBarsInWindow_ReturnsZero()
    {
        // Base start date is before any bars in the input.
        var input = FlatInput(30);  // dates start 2023-01-01
        var baseStart = new DateOnly(2022, 1, 1);  // before any bar
        var result = VcpDetector.ComputePriorMove(input, baseStart, 126);
        result.Should().Be(0m);
    }

    [Fact]
    public void ComputePriorMove_StockRose50Pct_Returns05()
    {
        // Prior window: high=150, price at base start close=100 → 50% prior move
        int n = 60;
        var dates  = Enumerable.Range(0, n).Select(i => new DateOnly(2023, 1, 1).AddDays(i)).ToList();
        var closes = Enumerable.Repeat(100m, n).ToList();
        var highs  = Enumerable.Repeat(100m, n).ToList();
        var lows   = Enumerable.Repeat(99m, n).ToList();
        var vols   = Enumerable.Repeat(1_000_000L, n).ToList();

        // In the lookback window, there's a bar with high=150
        highs[20] = 150m;
        var input = new VcpInput(highs, lows, closes, vols, dates, null);

        var baseStart = new DateOnly(2023, 4, 1);  // after all bars
        var result = VcpDetector.ComputePriorMove(input, baseStart, 365);

        result.Should().BeApproximately(0.50m, 0.0001m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ComputeQualityScore (internal)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ComputeQualityScore_MaximumConditions_Returns10()
    {
        // priorMove>=50% (+2), count>=4 (+2), volRatio<0.40 (+2), higherLows (+2), RS>1.10 (+2) = 10
        var contractions = new[]
        {
            MakeContraction(low: 10m, vol: 10000m),
            MakeContraction(low: 12m, vol: 8000m),
            MakeContraction(low: 14m, vol: 6000m),
            MakeContraction(low: 16m, vol: 2000m),  // lastVol/firstVol = 2000/10000 = 0.2 < 0.4
        };
        var score = VcpDetector.ComputeQualityScore(
            contractions, priorMovePct: 0.55m, hasHigherLows: true, rsScore: 1.15m);
        score.Should().Be(10);
    }

    [Fact]
    public void ComputeQualityScore_MinimumConditions_Returns0()
    {
        var contractions = new[] { MakeContraction(low: 10m, vol: 1000m) };
        var score = VcpDetector.ComputeQualityScore(
            contractions, priorMovePct: 0.10m, hasHigherLows: false, rsScore: 0.9m);
        score.Should().Be(0);
    }

    [Fact]
    public void ComputeQualityScore_RsExactly1_Gets1Point()
    {
        // RS exactly 1.0 is NOT > 1.0, so 0 RS points.
        var c = new[] { MakeContraction(low: 10m, vol: 1000m) };
        var scoreAt1  = VcpDetector.ComputeQualityScore(c, 0m, false, 1.0m);
        var scoreAtP1 = VcpDetector.ComputeQualityScore(c, 0m, false, 1.05m);

        scoreAt1.Should().Be(0);
        scoreAtP1.Should().Be(1);
    }

    [Fact]
    public void ComputeQualityScore_RsAbove1_10_Gets2Points()
    {
        var c = new[] { MakeContraction(low: 10m, vol: 1000m) };
        var score = VcpDetector.ComputeQualityScore(c, 0m, false, 1.11m);
        // Only RS points here: 2
        score.Should().Be(2);
    }

    [Fact]
    public void ComputeQualityScore_NullRs_ZeroRsPoints()
    {
        var c = new[] { MakeContraction(low: 10m, vol: 1000m) };
        var withoutRs = VcpDetector.ComputeQualityScore(c, 0m, false, null);
        var withRs    = VcpDetector.ComputeQualityScore(c, 0m, false, 1.2m);
        (withRs - withoutRs).Should().Be(2);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // IsStopWithinAdrLimit
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void IsStopWithinAdrLimit_StopAboveEntry_ReturnsFalse()
    {
        Make().IsStopWithinAdrLimit(entryPrice: 100m, stopPrice: 105m, adrPct: 5m)
              .Should().BeFalse();
    }

    [Fact]
    public void IsStopWithinAdrLimit_ZeroEntryPrice_ReturnsFalse()
    {
        Make().IsStopWithinAdrLimit(entryPrice: 0m, stopPrice: 0m, adrPct: 5m)
              .Should().BeFalse();
    }

    [Fact]
    public void IsStopWithinAdrLimit_WithinLimit_ReturnsTrue()
    {
        // entry=100, stop=97 → stopDist=3%. adrPct=5, maxFraction=2 → limit=10%. 3<=10 → true.
        Make().IsStopWithinAdrLimit(entryPrice: 100m, stopPrice: 97m, adrPct: 5m)
              .Should().BeTrue();
    }

    [Fact]
    public void IsStopWithinAdrLimit_ExceedsLimit_ReturnsFalse()
    {
        // entry=100, stop=70 → stopDist=30%. adrPct=5, maxFraction=2 → limit=10%. 30>10 → false.
        Make().IsStopWithinAdrLimit(entryPrice: 100m, stopPrice: 70m, adrPct: 5m)
              .Should().BeFalse();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Constants
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Constants_Values_AreExpected()
    {
        VcpDetector.PatternLookback.Should().Be(120);
        VcpDetector.MinHistory.Should().Be(60);
        VcpDetector.MaxDistancePct.Should().Be(0.03m);
        VcpDetector.BreakoutDistancePct.Should().Be(0.02m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Private builder helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static Contraction MakeContraction(
        decimal high = 100m, decimal low = 90m, decimal vol = 5000m,
        int highIdx = 0, int lowIdx = 10)
    {
        decimal rangePct = high > 0 ? (high - low) / high : 0m;
        return new Contraction(
            High:      high,
            Low:       low,
            RangePct:  Math.Round(rangePct, 4),
            AvgVolume: vol,
            HighIndex: highIdx,
            LowIndex:  lowIdx,
            HighDate:  new DateOnly(2023, 1, 1),
            LowDate:   new DateOnly(2023, 1, 1).AddDays(lowIdx - highIdx));
    }
}
