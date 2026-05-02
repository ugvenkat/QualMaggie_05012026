using FluentAssertions;
using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Models.Mappers;
using QualMaggie.Api.Models.Responses;
using Xunit;

namespace QualMaggie.Api.Tests.Models.Mappers;

/// <summary>
/// Unit tests for <see cref="TradeMapper"/> – PnLPct 0-1 → 0-100 conversion
/// and pass-through of other fields.
/// </summary>
public class TradeMapperTests
{
    private static Trade MakeTrade(decimal? pnl = null, decimal? pnlPct = null) => new()
    {
        TradeId          = 42,
        TickerId         = 7,
        Symbol           = "AAPL",
        EntryDate        = new DateOnly(2024, 3, 1),
        ExitDate         = new DateOnly(2024, 3, 15),
        EntryPrice       = 150m,
        ExitPrice        = 160m,
        Shares           = 100,
        InitialStopLoss  = 145m,
        PatternType      = "VCP",
        Sector           = "Technology",
        RiskAmount       = 500m,
        PnL              = pnl,
        PnLPct           = pnlPct,
        ExitReason       = "TrailingStop",
        IsLive           = true,
        BacktestRunId    = null,
    };

    [Fact]
    public void ToDto_PnLPct_StoredAs0to1_ConvertedTo0to100()
    {
        var trade = MakeTrade(pnl: 1000m, pnlPct: 0.075m);
        var dto = TradeMapper.ToDto(trade);
        dto.PnLPct.Should().BeApproximately(7.5m, 0.001m);
    }

    [Fact]
    public void ToDto_NegativePnLPct_PreservesSign()
    {
        var trade = MakeTrade(pnl: -500m, pnlPct: -0.033m);
        var dto = TradeMapper.ToDto(trade);
        dto.PnLPct.Should().BeApproximately(-3.3m, 0.001m);
    }

    [Fact]
    public void ToDto_NullPnLPct_RemainsNull()
    {
        var trade = MakeTrade(pnl: null, pnlPct: null);
        var dto = TradeMapper.ToDto(trade);
        dto.PnLPct.Should().BeNull();
        dto.PnL.Should().BeNull();
    }

    [Fact]
    public void ToDto_ScalarFieldsPassThrough()
    {
        var trade = MakeTrade(pnl: 300m, pnlPct: 0.02m);
        var dto = TradeMapper.ToDto(trade);

        dto.TradeId.Should().Be(42);
        dto.TickerId.Should().Be(7);
        dto.Symbol.Should().Be("AAPL");
        dto.EntryDate.Should().Be(new DateOnly(2024, 3, 1));
        dto.ExitDate.Should().Be(new DateOnly(2024, 3, 15));
        dto.EntryPrice.Should().Be(150m);
        dto.ExitPrice.Should().Be(160m);
        dto.Shares.Should().Be(100);
        dto.InitialStopLoss.Should().Be(145m);
        dto.PatternType.Should().Be("VCP");
        dto.Sector.Should().Be("Technology");
        dto.RiskAmount.Should().Be(500m);
        dto.ExitReason.Should().Be("TrailingStop");
        dto.IsLive.Should().BeTrue();
        dto.BacktestRunId.Should().BeNull();
    }

    [Fact]
    public void ToDto_PnLPct_RoundedTo2Decimals()
    {
        // 0.1234567 * 100 = 12.34567 → rounded to 12.35
        var trade = MakeTrade(pnl: 100m, pnlPct: 0.1234567m);
        var dto = TradeMapper.ToDto(trade);
        dto.PnLPct.Should().Be(12.35m);
    }
}

/// <summary>
/// Unit tests for <see cref="OpenPositionMapper"/> – unrealized PnL calculation,
/// days-held logic and null-currentPrice handling.
/// </summary>
public class OpenPositionMapperTests
{
    private static OpenPosition MakePosition(
        decimal entryPrice = 100m,
        int shares = 50,
        int partialSold = 0) => new()
    {
        PositionId        = 1,
        TickerId          = 5,
        Symbol            = "TSLA",
        EntryDate         = new DateOnly(2024, 1, 1),
        EntryPrice        = entryPrice,
        Shares            = shares,
        InitialStopLoss   = entryPrice * 0.95m,
        CurrentStop       = entryPrice * 0.97m,
        PartialSoldShares = partialSold,
        PartialSoldPrice  = null,
        PartialSoldDate   = null,
        PatternType       = "VCP",
        Sector            = "Consumer Discretionary",
        RiskAmount        = 250m,
        IsLive            = true,
        BacktestRunId     = null,
        LastUpdated       = new DateTime(2024, 3, 15),
    };

    [Fact]
    public void ToDto_WithCurrentPrice_CalculatesUnrealizedPnL()
    {
        // 50 shares bought at 100, now at 110 → unrealized PnL = 50 * 10 = 500
        var pos = MakePosition(entryPrice: 100m, shares: 50);
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 110m, asOfDate: new DateOnly(2024, 2, 1));

        dto.UnrealizedPnL.Should().Be(500m);
    }

    [Fact]
    public void ToDto_WithCurrentPrice_CalculatesUnrealizedPnLPct()
    {
        // (110 - 100) / 100 * 100 = 10.00%
        var pos = MakePosition(entryPrice: 100m, shares: 50);
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 110m, asOfDate: new DateOnly(2024, 2, 1));

        dto.UnrealizedPnLPct.Should().BeApproximately(10m, 0.01m);
    }

    [Fact]
    public void ToDto_NullCurrentPrice_UnrealizedFieldsAreNull()
    {
        var pos = MakePosition();
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: null, asOfDate: new DateOnly(2024, 2, 1));

        dto.UnrealizedPnL.Should().BeNull();
        dto.UnrealizedPnLPct.Should().BeNull();
        dto.CurrentPrice.Should().BeNull();
    }

    [Fact]
    public void ToDto_ZeroEntryPrice_UnrealizedFieldsAreNull()
    {
        var pos = MakePosition(entryPrice: 0m);
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 50m, asOfDate: new DateOnly(2024, 2, 1));

        dto.UnrealizedPnL.Should().BeNull();
        dto.UnrealizedPnLPct.Should().BeNull();
    }

    [Fact]
    public void ToDto_PartialSoldShares_DeductedFromUnrealizedCalc()
    {
        // 50 total shares, 20 sold → remaining = 30, PnL = 30 * 10 = 300
        var pos = MakePosition(entryPrice: 100m, shares: 50, partialSold: 20);
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 110m, asOfDate: new DateOnly(2024, 2, 1));

        dto.UnrealizedPnL.Should().Be(300m);
    }

    [Fact]
    public void ToDto_DaysHeld_CalculatedFromEntryToAsOf()
    {
        var pos = MakePosition();
        // Entry 2024-01-01, asOf 2024-01-31 → 30 days
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 105m, asOfDate: new DateOnly(2024, 1, 31));
        dto.DaysHeld.Should().Be(30);
    }

    [Fact]
    public void ToDto_AsOfBeforeEntryDate_DaysHeldIsZero()
    {
        // Guard against negative days caused by bad data.
        var pos = MakePosition();
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 105m, asOfDate: new DateOnly(2023, 12, 1));
        dto.DaysHeld.Should().Be(0);
    }

    [Fact]
    public void ToDto_ScalarFieldsPassThrough()
    {
        var pos = MakePosition();
        var dto = OpenPositionMapper.ToDto(pos, currentPrice: 110m, asOfDate: new DateOnly(2024, 2, 1));

        dto.PositionId.Should().Be(1);
        dto.TickerId.Should().Be(5);
        dto.Symbol.Should().Be("TSLA");
        dto.PatternType.Should().Be("VCP");
        dto.Sector.Should().Be("Consumer Discretionary");
        dto.IsLive.Should().BeTrue();
        dto.BacktestRunId.Should().BeNull();
    }
}
