using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities
{
    /// <summary>
    /// Sibling row to <see cref="Ticker"/>, 1:1 by <see cref="TickerId"/>.
    /// Implements CODE_REVIEW.md §5.6 (fundamentals data ingestion).
    /// </summary>
    /// <para>
    /// Populated by <c>FundamentalsUpdaterService</c> from Yahoo's
    /// <c>quoteSummary</c> endpoint (modules: <c>defaultKeyStatistics</c>,
    /// <c>financialData</c>, <c>earnings</c>). Refresh cadence is quarterly
    /// per Yahoo's reporting cycle, separate from <see cref="Ticker"/>’s
    /// metadata refresh cadence.
    /// </para>
    /// <para>
    /// All numeric fields are nullable - Yahoo can return any subset, and the
    /// scanner treats <c>null</c> as “data missing” (same convention as the
    /// existing <c>EarningsDataMissing</c> flag for <see cref="EarningsDate"/>).
    /// </para>
    [Table("TickerFundamentals")]
    public class TickerFundamentals
    {
        [Key, Column("TickerID")]
        public int TickerId { get; set; }

        /// <summary>Last reported EPS (dollar amount, can be negative).
        /// Populates <c>StockFilterService</c> filter #8.</summary>
        [Column("Eps"), Precision(18, 4)] public decimal? Eps { get; set; }

        /// <summary>Analyst consensus EPS for the last reported quarter.
        /// Used by §5.1 EP detection quality scoring (beat-of-estimate signal).</summary>
        [Column("EpsEstimate"), Precision(18, 4)] public decimal? EpsEstimate { get; set; }

        /// <summary>Year-over-year EPS growth percent. NULL when prior-year
        /// EPS was zero or negative (growth undefined, dividing by zero or
        /// switching signs).</summary>
        [Column("EpsGrowthPct"), Precision(10, 6)] public decimal? EpsGrowthPct { get; set; }

        /// <summary>Year-over-year revenue growth percent. NULL when prior-year
        /// revenue was zero (growth undefined).</summary>
        [Column("RevenueGrowthPct"), Precision(10, 6)] public decimal? RevenueGrowthPct { get; set; }

        /// <summary>Percent of float held by institutions, 0..100.
        /// Populates <c>StockFilterService</c> filter #9.</summary>
        [Column("InstitutionalOwnershipPct"), Precision(10, 6)]
        public decimal? InstitutionalOwnershipPct { get; set; }

        [Column("LastUpdatedAt")]
        public DateTime LastUpdatedAt { get; set; }

        public Ticker Ticker { get; set; } = null!;
    }
}
