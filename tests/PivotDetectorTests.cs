using FluentAssertions;
using QualMaggie.Api.Services;
using Xunit;

namespace QualMaggie.Api.Tests.Services;

/// <summary>
/// Unit tests for <see cref="PivotDetector"/> – pivot high/low detection and
/// contraction building.
/// </summary>
public class PivotDetectorTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // FindPivotHighs
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FindPivotHighs_EmptyInput_ReturnsEmpty()
    {
        var result = PivotDetector.FindPivotHighs(Array.Empty<decimal>());
        result.Should().BeEmpty();
    }

    [Fact]
    public void FindPivotHighs_InvalidWindow_Throws()
    {
        var act = () => PivotDetector.FindPivotHighs(new decimal[] { 1m }, window: 0);
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("window");
    }

    [Fact]
    public void FindPivotHighs_ClearPeakInMiddle_IdentifiedCorrectly()
    {
        // Index 5 is clearly the highest in a 5-wide window.
        var highs = new decimal[] { 10, 11, 12, 13, 14, 20, 14, 13, 12, 11, 10 };
        var result = PivotDetector.FindPivotHighs(highs, window: 5);

        result[5].Should().Be(20m);
        // All others that fall within range must be null (not strictly dominant).
        for (int i = 0; i < result.Count; i++)
            if (i != 5) result[i].Should().BeNull($"index {i} should not be a pivot");
    }

    [Fact]
    public void FindPivotHighs_TieIsNotAPivot()
    {
        // Two consecutive equal values: neither should be a pivot.
        var highs = new decimal[] { 1, 2, 5, 5, 2, 1, 0, 0, 0, 0, 0 };
        var result = PivotDetector.FindPivotHighs(highs, window: 2);

        result[2].Should().BeNull();
        result[3].Should().BeNull();
    }

    [Fact]
    public void FindPivotHighs_OutputLength_MatchesInput()
    {
        var highs = Enumerable.Range(1, 30).Select(i => (decimal)i).ToList();
        var result = PivotDetector.FindPivotHighs(highs, window: 5);
        result.Count.Should().Be(30);
    }

    [Fact]
    public void FindPivotHighs_TooShortForMinPeriods_NoPivots()
    {
        // window=5 requires minPeriods=6. With only 5 bars every window is too small.
        var highs = new decimal[] { 5, 4, 3, 2, 1 };
        var result = PivotDetector.FindPivotHighs(highs, window: 5);
        result.Should().AllSatisfy(v => v.Should().BeNull());
    }

    // ─────────────────────────────────────────────────────────────────────────
    // FindPivotLows
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FindPivotLows_EmptyInput_ReturnsEmpty()
    {
        PivotDetector.FindPivotLows(Array.Empty<decimal>()).Should().BeEmpty();
    }

    [Fact]
    public void FindPivotLows_InvalidWindow_Throws()
    {
        var act = () => PivotDetector.FindPivotLows(new decimal[] { 1m }, window: 0);
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("window");
    }

    [Fact]
    public void FindPivotLows_ClearTroughInMiddle_IdentifiedCorrectly()
    {
        var lows = new decimal[] { 20, 19, 18, 17, 16, 5, 16, 17, 18, 19, 20 };
        var result = PivotDetector.FindPivotLows(lows, window: 5);

        result[5].Should().Be(5m);
        for (int i = 0; i < result.Count; i++)
            if (i != 5) result[i].Should().BeNull();
    }

    [Fact]
    public void FindPivotLows_TieIsNotAPivot()
    {
        var lows = new decimal[] { 10, 9, 5, 5, 9, 10, 10, 10, 10, 10, 10 };
        var result = PivotDetector.FindPivotLows(lows, window: 2);

        result[2].Should().BeNull();
        result[3].Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // BuildContractions
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BuildContractions_EmptyInput_ReturnsEmpty()
    {
        var result = PivotDetector.BuildContractions(
            Array.Empty<decimal>(), Array.Empty<decimal>(),
            Array.Empty<long>(), Array.Empty<DateOnly>());
        result.Should().BeEmpty();
    }

    [Fact]
    public void BuildContractions_MismatchedLengths_Throws()
    {
        var act = () => PivotDetector.BuildContractions(
            new decimal[] { 10m, 11m },
            new decimal[] { 9m },
            new long[]    { 1000L, 2000L },
            new DateOnly[] { DateOnly.FromDateTime(DateTime.Today) });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildContractions_SingleHighLowPair_OnePairedContraction()
    {
        // Craft a series with one clear pivot high followed by one clear pivot low.
        // window=2 for simplicity: need minPeriods=3.
        // Use 15 bars so edges don't interfere.
        int n = 15;
        var highs = Enumerable.Repeat(10m, n).ToArray();
        var lows  = Enumerable.Repeat(9m, n).ToArray();
        var vols  = Enumerable.Repeat(1000L, n).ToArray();
        var dates = Enumerable.Range(0, n)
                              .Select(i => new DateOnly(2024, 1, 1).AddDays(i))
                              .ToArray();

        // Place a pivot high at index 5 and a pivot low at index 9
        highs[5] = 20m;   // strict max in window
        lows[9]  = 2m;    // strict min in window

        var result = PivotDetector.BuildContractions(highs, lows, vols, dates, window: 2);

        result.Should().HaveCountGreaterThanOrEqualTo(1);
        var c = result.First();
        c.High.Should().Be(20m);
        c.Low.Should().Be(2m);
        c.HighIndex.Should().Be(5);
        c.LowIndex.Should().Be(9);
    }

    [Fact]
    public void BuildContractions_RangePctCalculatedCorrectly()
    {
        // Simple isolated pivot pair: high=100, low=80 → rangePct = 0.20
        int n = 15;
        var highs = Enumerable.Repeat(50m, n).ToArray();
        var lows  = Enumerable.Repeat(49m, n).ToArray();
        var vols  = Enumerable.Repeat(1000L, n).ToArray();
        var dates = Enumerable.Range(0, n)
                              .Select(i => new DateOnly(2024, 3, 1).AddDays(i))
                              .ToArray();

        highs[4] = 100m;
        lows[8]  = 80m;

        var result = PivotDetector.BuildContractions(highs, lows, vols, dates, window: 2);

        var first = result.FirstOrDefault(c => c.High == 100m && c.Low == 80m);
        first.Should().NotBeNull();
        first!.RangePct.Should().BeApproximately(0.20m, 0.0001m);
    }

    [Fact]
    public void BuildContractions_AvgVolume_IsAverageOfBarsBetweenHighAndLow()
    {
        // Pivot high at index 3, pivot low at index 7.
        // Volumes in [3..7]: 1000, 2000, 3000, 4000, 5000 => avg = 3000
        int n = 15;
        var highs = Enumerable.Repeat(50m, n).ToArray();
        var lows  = Enumerable.Repeat(49m, n).ToArray();
        var vols  = Enumerable.Repeat(1000L, n).ToArray();
        var dates = Enumerable.Range(0, n)
                              .Select(i => new DateOnly(2024, 4, 1).AddDays(i))
                              .ToArray();

        highs[3] = 100m;
        lows[7]  = 80m;

        vols[3] = 1000L;
        vols[4] = 2000L;
        vols[5] = 3000L;
        vols[6] = 4000L;
        vols[7] = 5000L;

        var result = PivotDetector.BuildContractions(highs, lows, vols, dates, window: 2);
        var c = result.FirstOrDefault(x => x.High == 100m);
        c.Should().NotBeNull();
        c!.AvgVolume.Should().Be(3000m);
    }
}
