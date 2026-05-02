using FluentAssertions;
using QualMaggie.Api.Services;
using Xunit;

namespace QualMaggie.Api.Tests.Services;

/// <summary>
/// Unit tests for <see cref="MarketFilterService"/> – the two-condition
/// market-health gate (close > SMA50 AND EMA10 > EMA20).
/// </summary>
public class MarketFilterServiceTests
{
    private readonly MarketFilterService _sut = new();

    [Fact]
    public void IsMarketHealthy_BothConditionsMet_ReturnsTrue()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: 500m,
            Ema10: 508m,
            Ema20: 505m);
        _sut.IsMarketHealthy(input).Should().BeTrue();
    }

    [Fact]
    public void IsMarketHealthy_CloseAtSma50_ReturnsFalse()
    {
        // close == sma50 is NOT above it, so the condition fails.
        var input = new MarketFilterInput(
            Close: 500m,
            Sma50: 500m,
            Ema10: 498m,
            Ema20: 495m);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_CloseBelowSma50_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 490m,
            Sma50: 500m,
            Ema10: 498m,
            Ema20: 495m);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_Ema10BelowEma20_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: 500m,
            Ema10: 494m,
            Ema20: 495m);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_Ema10EqualsEma20_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: 500m,
            Ema10: 495m,
            Ema20: 495m);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_NullSma50_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: null,
            Ema10: 508m,
            Ema20: 505m);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_NullEma10_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: 500m,
            Ema10: null,
            Ema20: 505m);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_NullEma20_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: 500m,
            Ema10: 508m,
            Ema20: null);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }

    [Fact]
    public void IsMarketHealthy_AllNullIndicators_ReturnsFalse()
    {
        var input = new MarketFilterInput(
            Close: 510m,
            Sma50: null,
            Ema10: null,
            Ema20: null);
        _sut.IsMarketHealthy(input).Should().BeFalse();
    }
}

/// <summary>
/// Unit tests for <see cref="UniverseEligibilityFilter"/>.
/// </summary>
public class UniverseEligibilityFilterTests
{
    private static PriceBar FullBar() => new(
        TradeDate:  new DateOnly(2024, 1, 15),
        OpenPrice:  100m,
        HighPrice:  102m,
        LowPrice:   99m,
        ClosePrice: 101m,
        Volume:     2_000_000L,
        VolumeMa20: 1_800_000m,
        Sma50:      98m,
        Sma200:     90m,
        Ema10:      100m,
        Ema20:      97m,
        AtrPct:     2.5m,
        Adr:        2m,
        RsScore:    1.05m);

    [Fact]
    public void IsEligible_AllIndicatorsPopulated_ReturnsTrue()
    {
        UniverseEligibilityFilter.IsEligible(FullBar(), out var reason).Should().BeTrue();
        reason.Should().BeNull();
    }

    [Theory]
    [InlineData("Sma50")]
    [InlineData("Sma200")]
    [InlineData("Ema10")]
    [InlineData("Ema20")]
    [InlineData("Adr")]
    [InlineData("AtrPct")]
    [InlineData("RsScore")]
    [InlineData("VolumeMa20")]
    public void IsEligible_MissingIndicator_ReturnsFalseWithWarmupReason(string nullField)
    {
        var bar = FullBar();

        // Build a version of the bar with the target field nulled out.
        var modified = nullField switch
        {
            "Sma50"     => bar with { Sma50     = null },
            "Sma200"    => bar with { Sma200    = null },
            "Ema10"     => bar with { Ema10     = null },
            "Ema20"     => bar with { Ema20     = null },
            "Adr"       => bar with { Adr       = null },
            "AtrPct"    => bar with { AtrPct    = null },
            "RsScore"   => bar with { RsScore   = null },
            "VolumeMa20"=> bar with { VolumeMa20= null },
            _           => throw new InvalidOperationException()
        };

        var eligible = UniverseEligibilityFilter.IsEligible(modified, out var reason);
        eligible.Should().BeFalse($"field {nullField} is null");
        reason.Should().Be(UniverseEligibilityFilter.WarmupIncomplete);
    }

    [Fact]
    public void WarmupIncomplete_ConstantValue_IsExpected()
    {
        UniverseEligibilityFilter.WarmupIncomplete.Should().Be("WarmupIncomplete");
    }
}
