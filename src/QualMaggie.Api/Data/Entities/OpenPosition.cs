using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data.Entities;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;


[Table("OpenPositions")]
public class OpenPosition
{
    [Key, Column("PositionID")]
    public int PositionId { get; set; }

    [Column("TickerID")]
    public int TickerId { get; set; }

    [Column("Symbol"), MaxLength(10), Required]
    public string Symbol { get; set; } = "";

    [Column("EntryDate")]
    public DateOnly EntryDate { get; set; }

    [Column("EntryPrice"), Precision(18, 4)]
    public decimal EntryPrice { get; set; }

    [Column("Shares")]
    public int Shares { get; set; }

    [Column("InitialStopLoss"), Precision(18, 4)]
    public decimal InitialStopLoss { get; set; }

    [Column("CurrentStop"), Precision(18, 4)]
    public decimal CurrentStop { get; set; }

    /// <summary>DEFAULT 0, NOT NULL - non-nullable in entity.</summary>
    [Column("PartialSoldShares")]
    public int PartialSoldShares { get; set; }

    [Column("PartialSoldPrice"), Precision(18, 4)]
    public decimal? PartialSoldPrice { get; set; }

    [Column("PartialSoldDate")]
    public DateOnly? PartialSoldDate { get; set; }

    [Column("PatternType"), MaxLength(30)]
    public string PatternType { get; set; } = "";

    [Column("Sector"), MaxLength(50)]
    public string Sector { get; set; } = "";

    [Column("RiskAmount"), Precision(18, 2)]
    public decimal RiskAmount { get; set; }

    [Column("IsLive")]
    public bool IsLive { get; set; }

    [Column("BacktestRunID")]
    public int? BacktestRunId { get; set; }

    [Column("LastUpdated")]
    public DateTime LastUpdated { get; set; }

    public Ticker Ticker { get; set; } = null!;
    public BacktestRun? BacktestRun { get; set; }
}