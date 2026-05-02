namespace QualMaggie.Api.Services
{
    /// <summary>
    /// CODE_REVIEW.md §5.3 — sector momentum / sector breadth.
    ///
    /// Per the transcript (lines 714–732): <i>“When you have sector momentum
    /// if it's a leading sector and/or hot theme, the setup doesn’t have to be
    /// really really good. It’s okay if it’s three and a half star or four star
    /// setup, it still counts like a five-star setup.”</i>
    ///
    /// The metric is simple: for each sector, what fraction of the eligible
    /// tickers in that sector are currently above their SMA50? A sector with
    /// 70% above SMA50 is hot; one with 30% is cold. Sectors in the top
    /// quartile by strength get a configurable boost on candidate setup
    /// quality scores.
    ///
    /// <para>
    /// “Above SMA50” is the canonical “in an uptrend” test.
    /// <see cref="StockFilterService"/> already uses {filter #5}. Using the
    /// same metric here means the sector tally is consistent with the
    /// per-ticker filter when both are enabled.
    /// </para>
    ///
    /// <para>
    /// Pure: no DB, no DI, no IO. Trivially testable.
    /// </para>
    /// </summary>
    public static class SectorMomentumCalculator
    {
        /// <summary>One sector’s strength snapshot.</summary>
        public sealed record SectorStrength(
            string Sector,
            int TickersAboveSma50,
            int TotalTickers,
            decimal StrengthPct, // 0..100 = TickersAboveSma50 / TotalTickers * 100
            bool IsTopQuartile    // true if this sector is in the top 25% by strength
                                  // among sectors that meet the min-ticker threshold.
        );

        /// <summary>
        /// Compute per-sector strength and flag the top quartile.
        /// </summary>
        /// <para>
        /// Sectors with fewer than <paramref name="minTickersForRanking"/>
        /// tickers get a <see cref="SectorStrength"/> entry with
        /// <c>IsTopQuartile = false</c> regardless of their fraction. Without
        /// this floor, a one-ticker sector at 100% would always rank #1, which
        /// is a measurement artefact, not signal.
        /// </para>
        ///
        /// <para>
        /// Empty input returns an empty dictionary. Sectors with no tickers
        /// (impossible by construction here, but defensive) get
        /// <c>StrengthPct = 0</c> rather than NaN.
        /// </para>
        ///
        /// <para>
        /// Top-quartile cutoff: sectors are ranked by <see cref="SectorStrength.StrengthPct"/>
        /// descending. Ties at the boundary all get the boost (“everyone tied
        /// for the cutoff is in the top quartile”); this is friendlier to
        /// the operator than picking arbitrarily and matches the
        /// “leading sector” framing of the transcript. The cutoff size is
        /// <c>ceil(eligibleSectors / 4)</c>, with a floor of 1 so there’s
        /// always at least one top-quartile sector when any are eligible.
        /// </para>
        ///
        /// <para>
        /// Sectors below the min-ticker floor are excluded from the ranking
        /// entirely; they don’t push genuine sectors out of the top quartile,
        /// nor do they get the boost themselves.
        /// </para>
        /// <param name="tickerObservations">
        /// One entry per eligible ticker: (sector, isAboveSma50). Empty
        /// strings and whitespace sectors are normalised to "Unknown" so a
        /// ticker without a populated Sector column doesn't silently anchor
        /// its own group.
        /// </param>
        /// <param name="minTickersForRanking">
        /// Minimum tickers in a sector for it to be eligible for the top
        /// quartile. Sectors below this floor get an entry with
        /// <c>IsTopQuartile = false</c>.
        /// </param>
        public static IReadOnlyDictionary<string, SectorStrength> Compute(
            IEnumerable<(string Sector, bool IsAboveSma50)> tickerObservations,
            int minTickersForRanking)
        {
            if (minTickersForRanking < 1)
                throw new ArgumentOutOfRangeException(nameof(minTickersForRanking),
                    "min-ticker floor must be at least 1");

            // Tally: for each sector, (above, total).
            var tally = new Dictionary<string, (int above, int total)>(StringComparer.Ordinal);
            foreach (var (sector, isAbove) in tickerObservations)
            {
                var key = string.IsNullOrWhiteSpace(sector) ? "Unknown" : sector;
                tally.TryGetValue(key, out var counts);
                counts.total++;
                if (isAbove) counts.above++;
                tally[key] = counts;
            }

            if (tally.Count == 0)
                return new Dictionary<string, SectorStrength>(StringComparer.Ordinal);

            // First pass: build raw strengths.
            var rawStrengths = new Dictionary<string, decimal>(tally.Count, StringComparer.Ordinal);
            foreach (var (sector, (above, total)) in tally)
            {
                rawStrengths[sector] = total > 0
                    ? (decimal)above / total * 100m
                    : 0m;
            }

            // Determine the top-quartile cutoff among sectors that meet the
            // min-ticker floor. Sectors below the floor are never in the
            // quartile and don't influence its size.
            var eligibleSectors = tally
                .Where(kv => kv.Value.total >= minTickersForRanking)
                .Select(kv => kv.Key)
                .ToList();

            var topQuartile = new HashSet<string>(StringComparer.Ordinal);
            if (eligibleSectors.Count > 0)
            {
                // ceil(n / 4), floor 1
                int cutoffCount = Math.Max(1, (eligibleSectors.Count + 3) / 4);

                // Order by strength desc, then take the cutoff strength value
                // (lowest strength still inside the cutoff). Anyone tied at
                // that value is also in by explicit "ties all win" rule.
                var sortedDesc = eligibleSectors
                    .OrderByDescending(s => rawStrengths[s])
                    .ToList();

                decimal cutoffStrength = rawStrengths[sortedDesc[cutoffCount - 1]];
                foreach (var s in sortedDesc)
                    if (rawStrengths[s] >= cutoffStrength) topQuartile.Add(s);
            }

            // Second pass: build the public records.
            var result = new Dictionary<string, SectorStrength>(tally.Count, StringComparer.Ordinal);
            foreach (var (sector, (above, total)) in tally)
            {
                result[sector] = new SectorStrength(
                    Sector: sector,
                    TickersAboveSma50: above,
                    TotalTickers: total,
                    StrengthPct: Math.Round(rawStrengths[sector], 2, MidpointRounding.AwayFromZero),
                    IsTopQuartile: topQuartile.Contains(sector));
            }

            return result;
        }
    }
}
