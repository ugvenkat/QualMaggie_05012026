using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

[Table("PriceData")]
public class PriceData
{
    [Key, Column("PriceDataID")]
    public long PriceDataId { get; set; }

    [Column("TickerID")]
    public int TickerId { get; set; }

    [Column("TradeDate")]
    public DateOnly TradeDate { get; set; }

    [Column("OpenPrice"), Precision(18, 4)] public decimal OpenPrice { get; set; }
    [Column("HighPrice"), Precision(18, 4)] public decimal HighPrice { get; set; }
    [Column("LowPrice"), Precision(18, 4)] public decimal LowPrice { get; set; }
    [Column("ClosePrice"), Precision(18, 4)] public decimal ClosePrice { get; set; }

    [Column("Volume")]
    public long Volume { get; set; }

    /// <summary>
    /// Mean of integer volumes is fractional - DECIMAL(18,2), NOT BIGINT.
    /// New column added per spec Section 14.4.
    /// </summary>
    [Column("VolumeMA20"), Precision(18, 2)]
    public decimal? VolumeMa20 { get; set; }

    [Column("SMA50"), Precision(18, 4)] public decimal? Sma50 { get; set; }
    [Column("SMA200"), Precision(18, 4)] public decimal? Sma200 { get; set; }
    [Column("EMA10"), Precision(18, 4)] public decimal? Ema10 { get; set; }
    [Column("EMA20"), Precision(18, 4)] public decimal? Ema20 { get; set; }
    [Column("ATRPct"), Precision(10, 6)] public decimal? AtrPct { get; set; }
    [Column("ADR"), Precision(18, 4)] public decimal? Adr { get; set; }
    [Column("RSScore"), Precision(10, 6)] public decimal? RsScore { get; set; }

    [Column("Gain1mPct"), Precision(10, 6)] public decimal? Gain1mPct { get; set; }
    [Column("Gain3mPct"), Precision(10, 6)] public decimal? Gain3mPct { get; set; }
    [Column("Gain6mPct"), Precision(10, 6)] public decimal? Gain6mPct { get; set; }



    [Column("CreatedAt")]
    public DateTime CreatedAt { get; set; }

    public Ticker Ticker { get; set; } = null!;
}