using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

[Table("Trades")]
public class Trade
{
    [Key, Column("TradeID")]
    public int TradeId { get; set; }

    [Column("TickerID")]
    public int TickerId { get; set; }

    [Column("Symbol"), MaxLength(10), Required]
    public string Symbol { get; set; } = "";

    [Column("EntryDate")]
    public DateOnly EntryDate { get; set; }

    [Column("ExitDate")]
    public DateOnly? ExitDate { get; set; }

    [Column("EntryPrice"), Precision(18, 4)]
    public decimal EntryPrice { get; set; }

    [Column("ExitPrice"), Precision(18, 4)]
    public decimal? ExitPrice { get; set; }

    [Column("Shares")]
    public int Shares { get; set; }

    [Column("InitialStopLoss"), Precision(18, 4)]
    public decimal InitialStopLoss { get; set; }

    [Column("PartialExitDate")]
    public DateOnly? PartialExitDate { get; set; }

    [Column("PartialExitPrice"), Precision(18, 4)]
    public decimal? PartialExitPrice { get; set; }

    [Column("PartialShares")]
    public int? PartialShares { get; set; }

    [Column("PatternType"), MaxLength(30)]
    public string PatternType { get; set; } = "";

    [Column("Sector"), MaxLength(50)]
    public string Sector { get; set; } = "";

    /// <summary>Dollar amount — DECIMAL(18,2), not 4dp.</summary>
    [Column("RiskAmount"), Precision(18, 2)]
    public decimal RiskAmount { get; set; }

    /// <summary>Dollar amount — DECIMAL(18,2).</summary>
    [Column("PnL"), Precision(18, 2)]
    public decimal? PnL { get; set; }

    /// <summary>Stored as 0-1 ratio per Section 19.4. API converts to 0-100 at boundary.</summary>
    [Column("PnLPct"), Precision(10, 6)]
    public decimal? PnLPct { get; set; }

    [Column("ExitReason"), MaxLength(30)]
    public string? ExitReason { get; set; }

    [Column("IsLive")]
    public bool IsLive { get; set; }

    [Column("BacktestRunID")]
    public int? BacktestRunId { get; set; }

    [Column("CreatedAt")]
    public DateTime CreatedAt { get; set; }

    public Ticker Ticker { get; set; } = null!;
    public BacktestRun? BacktestRun { get; set; }
}