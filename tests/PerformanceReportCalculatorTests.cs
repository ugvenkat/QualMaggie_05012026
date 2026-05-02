using FluentAssertions;
using QualMaggie.Api.Services;
using Xunit;

namespace QualMaggie.Api.Tests.Services;

/// <summary>
/// Unit tests for <see cref="PerformanceReportCalculator"/> – pure metrics math,
/// no DB or DI required.
/// </summary>
public class PerformanceReportCalculatorTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static TradeOutcome Win(decimal pnl = 500m, decimal pct = 0.05m)   => new(pnl,  pct);
    private static TradeOutcome Loss(decimal pnl = -200m, decimal pct = -0.02m) => new(pnl, pct);

    // ─────────────────────────────────────────────────────────────────────────
    // Compute – basic trade metrics
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Compute_NoTrades_ReturnsZeroMetrics()
    {
        var metrics = PerformanceReportCalculator.Compute(
            Array.Empty<TradeOutcome>(),
            new decimal[] { 100_000m, 100_000m },
            100_000m,
            100_000m);

        metrics.TotalTrades.Should().Be(0);
        metrics.WinningTrades.Should().Be(0);
        metrics.LosingTrades.Should().Be(0);
        metrics.WinRate.Should().Be(0m);
        metrics.ProfitFactor.Should().Be(0m);
    }

    [Fact]
    public void Compute_AllWins_WinRateIs1()
    {
        var trades = new[] { Win(), Win(), Win() };
        var snapshots = new decimal[] { 100_000m, 100_500m, 101_000m, 101_500m };

        var metrics = PerformanceReportCalculator.Compute(trades, snapshots, 100_000m, 101_500m);
        metrics.WinRate.Should().Be(1m);
        metrics.WinningTrades.Should().Be(3);
        metrics.LosingTrades.Should().Be(0);
    }

    [Fact]
    public void Compute_AllLosses_WinRateIs0()
    {
        var trades = new[] { Loss(), Loss() };
        var snapshots = new decimal[] { 100_000m, 99_000m, 98_000m };

        var metrics = PerformanceReportCalculator.Compute(trades, snapshots, 100_000m, 98_000m);
        metrics.WinRate.Should().Be(0m);
        metrics.LosingTrades.Should().Be(2);
    }

    [Fact]
    public void Compute_MixedTrades_WinRateCorrect()
    {
        // 3 wins, 2 losses → WinRate = 0.6
        var trades = new[] { Win(), Win(), Win(), Loss(), Loss() };
        var snaps = new decimal[] { 100_000m, 101_000m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 101_000m);
        metrics.WinRate.Should().Be(0.6m);
    }

    [Fact]
    public void Compute_AvgWinPct_IsAverageOfWinPcts()
    {
        var trades = new[]
        {
            Win(pnl: 100m, pct: 0.04m),
            Win(pnl: 200m, pct: 0.06m),
        };
        var snaps = new decimal[] { 100_000m, 100_300m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 100_300m);
        metrics.AvgWinPct.Should().Be(0.05m);
    }

    [Fact]
    public void Compute_AvgLossPct_IsNegative()
    {
        var trades = new[] { Loss(pnl: -100m, pct: -0.04m) };
        var snaps = new decimal[] { 100_000m, 99_900m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 99_900m);
        metrics.AvgLossPct.Should().Be(-0.04m);
    }

    [Fact]
    public void Compute_ProfitFactor_WinsOverAbsLosses()
    {
        // sumWins=300, sumLosses=|–200| → PF = 1.5
        var trades = new[]
        {
            Win(pnl: 300m),
            Loss(pnl: -200m),
        };
        var snaps = new decimal[] { 100_000m, 100_100m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 100_100m);
        metrics.ProfitFactor.Should().BeApproximately(1.5m, 0.0001m);
    }

    [Fact]
    public void Compute_ProfitFactor_ZeroLosses_ReturnsZero()
    {
        // Per Python parity: undefined → 0
        var trades = new[] { Win() };
        var snaps = new decimal[] { 100_000m, 100_500m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 100_500m);
        metrics.ProfitFactor.Should().Be(0m);
    }

    [Fact]
    public void Compute_ProfitFactor_Capped()
    {
        // Huge win / tiny loss should be capped at ProfitFactorCap.
        var trades = new[]
        {
            Win(pnl: 10_000_000m),
            Loss(pnl: -0.01m),
        };
        var snaps = new decimal[] { 100_000m, 10_099_999.99m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 10_099_999.99m);
        metrics.ProfitFactor.Should().Be(PerformanceReportCalculator.ProfitFactorCap);
    }

    [Fact]
    public void Compute_TotalReturn_PositiveWhenCapitalGrew()
    {
        var trades = new[] { Win() };
        var snaps = new decimal[] { 100_000m, 110_000m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 110_000m);
        metrics.TotalReturnPct.Should().Be(0.1m);
    }

    [Fact]
    public void Compute_TotalReturn_NegativeWhenCapitalLost()
    {
        var trades = new[] { Loss() };
        var snaps = new decimal[] { 100_000m, 90_000m };
        var metrics = PerformanceReportCalculator.Compute(trades, snaps, 100_000m, 90_000m);
        metrics.TotalReturnPct.Should().Be(-0.1m);
    }

    [Fact]
    public void Compute_ZeroInitialCapital_TotalReturnIsZero()
    {
        var metrics = PerformanceReportCalculator.Compute(
            Array.Empty<TradeOutcome>(), new decimal[] { 0m }, 0m, 0m);
        metrics.TotalReturnPct.Should().Be(0m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ComputeMaxDrawdown
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ComputeMaxDrawdown_SingleValue_ReturnsZero()
    {
        PerformanceReportCalculator.ComputeMaxDrawdown(new decimal[] { 100m })
            .Should().Be(0m);
    }

    [Fact]
    public void ComputeMaxDrawdown_AlwaysRising_ReturnsZero()
    {
        var values = new decimal[] { 100m, 110m, 120m, 130m };
        PerformanceReportCalculator.ComputeMaxDrawdown(values).Should().Be(0m);
    }

    [Fact]
    public void ComputeMaxDrawdown_KnownDrawdown_CalculatedCorrectly()
    {
        // Peak=120 at index 1; valley=90 at index 2 → DD=(120-90)/120 = 0.25
        var values = new decimal[] { 100m, 120m, 90m, 95m };
        var result = PerformanceReportCalculator.ComputeMaxDrawdown(values);
        result.Should().BeApproximately(0.25m, 0.0001m);
    }

    [Fact]
    public void ComputeMaxDrawdown_MultiplePeaks_UsesDeepest()
    {
        // Two drawdown episodes: 10% and 30%. Should return 30%.
        var values = new decimal[] { 100m, 110m, 99m, 110m, 77m, 80m };
        // DD1: peak=110, trough=99 → (11/110)=10%
        // DD2: peak=110, trough=77 → (33/110)=30%
        var result = PerformanceReportCalculator.ComputeMaxDrawdown(values);
        result.Should().BeApproximately(0.30m, 0.001m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ComputeSharpe
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ComputeSharpe_TooFewValues_ReturnsNull()
    {
        PerformanceReportCalculator.ComputeSharpe(new decimal[] { 100m })
            .Should().BeNull();
    }

    [Fact]
    public void ComputeSharpe_ZeroVariance_ReturnsNull()
    {
        // All identical values → stddev=0 → undefined Sharpe.
        var values = Enumerable.Repeat(100m, 20).ToList();
        PerformanceReportCalculator.ComputeSharpe(values).Should().BeNull();
    }

    [Fact]
    public void ComputeSharpe_PositiveReturn_PositiveSharpe()
    {
        // Steadily rising series → mean > 0, stddev > 0, Sharpe > 0.
        var values = Enumerable.Range(100, 30).Select(i => (decimal)i).ToList();
        var sharpe = PerformanceReportCalculator.ComputeSharpe(values);
        sharpe.Should().NotBeNull();
        sharpe!.Value.Should().BeGreaterThan(0m);
    }

    [Fact]
    public void ComputeSharpe_ZeroBaseValue_ReturnsNull()
    {
        var values = new decimal[] { 0m, 100m, 110m };
        PerformanceReportCalculator.ComputeSharpe(values).Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Constants
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Constants_ProfitFactorCap_IsExpected()
    {
        PerformanceReportCalculator.ProfitFactorCap.Should().Be(9999.9999m);
    }

    [Fact]
    public void Constants_TradingDaysPerYear_Is252()
    {
        PerformanceReportCalculator.TradingDaysPerYear.Should().Be(252);
    }
}
