using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

[Table("PerformanceReport")]
public class PerformanceReport
{
    [Key, Column("ReportID")]
    public int ReportId { get; set; }

    [Column("ReportDate")]
    public DateOnly ReportDate { get; set; }

    [Column("TotalTrades")]
    public int TotalTrades { get; set; }

    [Column("WinningTrades")]
    public int WinningTrades { get; set; }

    [Column("LosingTrades")]
    public int LosingTrades { get; set; }

    /// <summary>Stored as 0-1 ratio. DECIMAL(6,4) per existing schema.</summary>
    [Column("WinRate"), Precision(6, 4)]
    public decimal WinRate { get; set; }

    /// <summary>Stored as 0-100 percentage value. DECIMAL(8,4).</summary>
    [Column("AvgWinPct"), Precision(8, 4)]
    public decimal AvgWinPct { get; set; }

    /// <summary>Stored as 0-100 percentage value (signed). DECIMAL(8,4).</summary>
    [Column("AvgLossPct"), Precision(8, 4)]
    public decimal AvgLossPct { get; set; }

    /// <summary>Ratio (raw). Capped at 9999.9999m before storing - DECIMAL(8,4).</summary>
    [Column("ProfitFactor"), Precision(8, 4)]
    public decimal ProfitFactor { get; set; }

    /// <summary>Stored as 0-100 percentage value. DECIMAL(8,4).</summary>
    [Column("MaxDrawdownPct"), Precision(8, 4)]
    public decimal MaxDrawdownPct { get; set; }

    /// <summary>Ratio (raw). Computed via Math.Sqrt - see Critical Decimal Rule exception #1.</summary>
    [Column("SharpeRatio"), Precision(8, 4)]
    public decimal? SharpeRatio { get; set; }

    /// <summary>Stored as 0-1 ratio. API converts to 0-100 at boundary (Section 19.4).</summary>
    [Column("TotalReturnPct"), Precision(8, 4)]
    public decimal TotalReturnPct { get; set; }

    [Column("IsLive")]
    public bool IsLive { get; set; }

    [Column("BacktestRunID")]
    public int? BacktestRunId { get; set; }

    [Column("CreatedAt")]
    public DateTime CreatedAt { get; set; }

    public BacktestRun? BacktestRun { get; set; }
}