using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

[Table("PortfolioSnapshot")]
public class PortfolioSnapshot
{
    [Key, Column("SnapshotID")]
    public int SnapshotId { get; set; }

    [Column("SnapshotDate")]
    public DateOnly SnapshotDate { get; set; }

    [Column("TotalValue"), Precision(18, 2)]
    public decimal TotalValue { get; set; }

    [Column("CashBalance"), Precision(18, 2)]
    public decimal CashBalance { get; set; }

    [Column("OpenPositionsValue"), Precision(18, 2)]
    public decimal OpenPositionsValue { get; set; }

    [Column("OpenPositionsCount")]
    public int OpenPositionsCount { get; set; }

    [Column("DailyPnL"), Precision(18, 2)]
    public decimal DailyPnL { get; set; }

    [Column("TotalPnL"), Precision(18, 2)]
    public decimal TotalPnL { get; set; }

    /// <summary>Stored as 0-1 ratio. API converts to 0-100 at boundary (Section 19.4).</summary>
    [Column("TotalPnLPct"), Precision(10, 6)]
    public decimal TotalPnLPct { get; set; }

    [Column("IsLive")]
    public bool IsLive { get; set; }

    [Column("BacktestRunID")]
    public int? BacktestRunId { get; set; }

    [Column("CreatedAt")]
    public DateTime CreatedAt { get; set; }

    public BacktestRun? BacktestRun { get; set; }
}