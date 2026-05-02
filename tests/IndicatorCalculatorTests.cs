using FluentAssertions;
using QualMaggie.Api.Services;
using Xunit;

namespace QualMaggie.Api.Tests.Services;

/// <summary>
/// Unit tests for <see cref="IndicatorCalculator"/> – pure maths, no DB, no DI.
/// </summary>
public class IndicatorCalculatorTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // SMA
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Sma_EmptyInput_ReturnsEmptyArray()
    {
        var result = IndicatorCalculator.Sma(Array.Empty<decimal>(), 5);
        result.Should().BeEmpty();
    }

    [Fact]
    public void Sma_InvalidPeriod_ThrowsArgumentOutOfRange()
    {
        var act = () => IndicatorCalculator.Sma(new decimal[] { 1m, 2m, 3m }, 0);
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("period");
    }

    [Fact]
    public void Sma_NullForWarmupBars_ThenFilledAfter()
    {
        // period = 3, so indices 0 and 1 are null, index 2 onwards is filled.
        var values = new decimal[] { 1m, 2m, 3m, 4m, 5m };
        var result = IndicatorCalculator.Sma(values, 3);

        result[0].Should().BeNull();
        result[1].Should().BeNull();
        result[2].Should().Be(2m);   // (1+2+3)/3
        result[3].Should().Be(3m);   // (2+3+4)/3
        result[4].Should().Be(4m);   // (3+4+5)/3
    }

    [Fact]
    public void Sma_PeriodEqualToLength_SingleValueAtEnd()
    {
        var values = new decimal[] { 10m, 20m, 30m };
        var result = IndicatorCalculator.Sma(values, 3);

        result[0].Should().BeNull();
        result[1].Should().BeNull();
        result[2].Should().Be(20m);
    }

    [Fact]
    public void Sma_Period1_ReturnsSameValues()
    {
        var values = new decimal[] { 5m, 7m, 9m };
        var result = IndicatorCalculator.Sma(values, 1);

        result[0].Should().Be(5m);
        result[1].Should().Be(7m);
        result[2].Should().Be(9m);
    }

    [Fact]
    public void Sma_OutputLength_MatchesInput()
    {
        var values = Enumerable.Range(1, 50).Select(i => (decimal)i).ToList();
        var result = IndicatorCalculator.Sma(values, 10);
        result.Count.Should().Be(50);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // EMA
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ema_EmptyInput_ReturnsEmptyArray()
    {
        var result = IndicatorCalculator.Ema(Array.Empty<decimal>(), 5);
        result.Should().BeEmpty();
    }

    [Fact]
    public void Ema_InvalidSpan_ThrowsArgumentOutOfRange()
    {
        var act = () => IndicatorCalculator.Ema(new decimal[] { 1m }, 0);
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("span");
    }

    [Fact]
    public void Ema_FirstValueSeedsEma()
    {
        // EMA is seeded with values[0], so result[0] must equal values[0].
        var values = new decimal[] { 100m, 110m, 90m };
        var result = IndicatorCalculator.Ema(values, 2);
        result[0].Should().Be(100m);
    }

    [Fact]
    public void Ema_AllSameValues_EmaEqualsValue()
    {
        // If every bar is the same price, EMA must also equal that price.
        var values = Enumerable.Repeat(50m, 20).ToList();
        var result = IndicatorCalculator.Ema(values, 10);
        foreach (var v in result)
            v.Should().Be(50m);
    }

    [Fact]
    public void Ema_RisingPrices_EmaLagsClose()
    {
        // With strictly rising prices, EMA should always be below the current close.
        var values = Enumerable.Range(1, 30).Select(i => (decimal)(i * 10)).ToList();
        var result = IndicatorCalculator.Ema(values, 10);
        for (int i = 1; i < values.Count; i++)
            result[i].Should().BeLessThan(values[i]);
    }

    [Fact]
    public void Ema_NoNullsExceptEmptyInput()
    {
        var values = new decimal[] { 1m, 2m, 3m, 4m, 5m };
        var result = IndicatorCalculator.Ema(values, 3);
        result.Should().AllSatisfy(v => v.Should().NotBeNull());
    }

    // ─────────────────────────────────────────────────────────────────────────
    // TrueRange
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TrueRange_MismatchedLengths_Throws()
    {
        var act = () => IndicatorCalculator.TrueRange(
            new decimal[] { 10m },
            new decimal[] { 9m, 8m },
            new decimal[] { 9.5m });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TrueRange_FirstBarIsNull()
    {
        var highs  = new decimal[] { 110m, 120m };
        var lows   = new decimal[] { 100m, 105m };
        var closes = new decimal[] { 105m, 115m };

        var result = IndicatorCalculator.TrueRange(highs, lows, closes);
        result[0].Should().BeNull();
    }

    [Fact]
    public void TrueRange_UsesHighLowWhenItDominates()
    {
        // Bar 1: high=120, low=100, prevClose=100 -> HL=20, H-PC=20, L-PC=0 => TR=20
        var highs  = new decimal[] { 110m, 120m };
        var lows   = new decimal[] { 100m, 100m };
        var closes = new decimal[] { 100m, 115m };

        var result = IndicatorCalculator.TrueRange(highs, lows, closes);
        result[1].Should().Be(20m);
    }

    [Fact]
    public void TrueRange_GapUpUseHighMinusPrevClose()
    {
        // Bar 1: high=130, low=120, prevClose=100 -> HL=10, H-PC=30, L-PC=20 => TR=30
        var highs  = new decimal[] { 105m, 130m };
        var lows   = new decimal[] {  95m, 120m };
        var closes = new decimal[] { 100m, 125m };

        var result = IndicatorCalculator.TrueRange(highs, lows, closes);
        result[1].Should().Be(30m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ATR
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Atr_FirstValidAtPeriodIndex()
    {
        // With period=3 and TR[0]=null, the first ATR should be at index 3.
        int n = 20;
        var highs  = Enumerable.Range(1, n).Select(i => (decimal)(i + 1)).ToArray();
        var lows   = Enumerable.Range(1, n).Select(i => (decimal)(i - 1)).ToArray();
        var closes = Enumerable.Range(1, n).Select(i => (decimal)i).ToArray();

        var result = IndicatorCalculator.Atr(highs, lows, closes, period: 3);

        result[0].Should().BeNull();
        result[1].Should().BeNull();
        result[2].Should().BeNull();
        result[3].Should().NotBeNull();
    }

    [Fact]
    public void Atr_OutputLength_MatchesInput()
    {
        int n = 30;
        var h = Enumerable.Range(1, n).Select(i => (decimal)(i + 1)).ToArray();
        var l = Enumerable.Range(1, n).Select(i => (decimal)(i - 1)).ToArray();
        var c = Enumerable.Range(1, n).Select(i => (decimal)i).ToArray();

        var result = IndicatorCalculator.Atr(h, l, c);
        result.Count.Should().Be(n);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // AtrPct
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AtrPct_NullAtrProducesNullOutput()
    {
        var atr    = new decimal?[] { null, 2m };
        var closes = new decimal[]  { 100m, 100m };

        var result = IndicatorCalculator.AtrPct(atr, closes);
        result[0].Should().BeNull();
        result[1].Should().Be(2m); // 2/100 * 100
    }

    [Fact]
    public void AtrPct_ZeroCloseProducesNull()
    {
        var atr    = new decimal?[] { 1m };
        var closes = new decimal[]  { 0m };

        var result = IndicatorCalculator.AtrPct(atr, closes);
        result[0].Should().BeNull();
    }

    [Fact]
    public void AtrPct_CapsAtDecimal10x6Max()
    {
        // Extremely small close vs large ATR should cap at constant.
        var atr    = new decimal?[] { 1_000_000m };
        var closes = new decimal[]  { 1m };

        var result = IndicatorCalculator.AtrPct(atr, closes);
        result[0].Should().Be(IndicatorCalculator.Decimal10x6Max);
    }

    [Fact]
    public void AtrPct_MismatchedLengths_Throws()
    {
        var act = () => IndicatorCalculator.AtrPct(
            new decimal?[] { 1m, 2m },
            new decimal[]  { 10m });
        act.Should().Throw<ArgumentException>();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ADR
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Adr_ReturnsSmaPeriodOfHighMinusLow()
    {
        // highs - lows = constant 2 => ADR should be 2 once window is full.
        int n = 25;
        var highs = Enumerable.Range(1, n).Select(_ => 12m).ToArray();
        var lows  = Enumerable.Range(1, n).Select(_ => 10m).ToArray();

        var result = IndicatorCalculator.Adr(highs, lows, period: 5);
        // First valid at index 4 (period-1)
        result[4].Should().Be(2m);
        result[24].Should().Be(2m);
    }

    [Fact]
    public void Adr_MismatchedLengths_Throws()
    {
        var act = () => IndicatorCalculator.Adr(
            new decimal[] { 10m, 12m },
            new decimal[] { 9m });
        act.Should().Throw<ArgumentException>();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // VolumeMa
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void VolumeMa_InvalidPeriod_Throws()
    {
        var act = () => IndicatorCalculator.VolumeMa(new long[] { 1000L }, 0);
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("period");
    }

    [Fact]
    public void VolumeMa_ConstantVolume_EqualsMa()
    {
        var vols = Enumerable.Repeat(1_000_000L, 30).ToList();
        var result = IndicatorCalculator.VolumeMa(vols, 20);
        result[19].Should().Be(1_000_000m);
        result[29].Should().Be(1_000_000m);
    }

    [Fact]
    public void VolumeMa_LeadingNullsDuringWarmup()
    {
        var vols = Enumerable.Repeat(100L, 25).ToList();
        var result = IndicatorCalculator.VolumeMa(vols, 20);
        for (int i = 0; i < 19; i++)
            result[i].Should().BeNull($"index {i} should be null during warmup");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // RsScore
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void RsScore_InvalidLookback_Throws()
    {
        var act = () => IndicatorCalculator.RsScore(
            new decimal[] { 1m }, new decimal[] { 1m }, 0);
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("lookback");
    }

    [Fact]
    public void RsScore_MismatchedArrays_Throws()
    {
        var act = () => IndicatorCalculator.RsScore(
            new decimal[] { 1m, 2m },
            new decimal[] { 1m },
            1);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void RsScore_LeadingNullsBeforeLookback()
    {
        var prices = new decimal[] { 100m, 105m, 110m, 115m };
        var result = IndicatorCalculator.RsScore(prices, prices, lookback: 2);

        result[0].Should().BeNull();
        result[1].Should().BeNull();
    }

    [Fact]
    public void RsScore_SameStockAndMarket_Equals1()
    {
        // Stock and market move identically → RS ratio must be 1.
        var closes = new decimal[] { 100m, 110m, 121m, 133.1m };
        var result = IndicatorCalculator.RsScore(closes, closes, lookback: 2);

        result[2].Should().BeApproximately(1m, 0.0001m);
        result[3].Should().BeApproximately(1m, 0.0001m);
    }

    [Fact]
    public void RsScore_StockOutperforms_RsAbove1()
    {
        var stock  = new decimal[] { 100m, 120m };
        var market = new decimal[] { 100m, 110m };
        var result = IndicatorCalculator.RsScore(stock, market, lookback: 1);

        // stock perf = 1.20, market perf = 1.10 → RS ≈ 1.0909
        result[1].Should().BeGreaterThan(1m);
    }

    [Fact]
    public void RsScore_CapsAtDecimal10x6Max()
    {
        // Market base is near zero, stock is not → ratio would explode
        var stock  = new decimal[] { 0.0001m, 100m };
        var market = new decimal[] { 100m,    100m };
        var result = IndicatorCalculator.RsScore(stock, market, lookback: 1);

        // (100/0.0001) / (100/100) = 1_000_000 → should be capped
        result[1].Should().Be(IndicatorCalculator.Decimal10x6Max);
    }

    [Fact]
    public void RsScore_ZeroBasePrice_SkipsWithNull()
    {
        var stock  = new decimal[] { 0m, 100m };
        var market = new decimal[] { 0m, 100m };
        var result = IndicatorCalculator.RsScore(stock, market, lookback: 1);

        result[1].Should().BeNull();
    }
}
