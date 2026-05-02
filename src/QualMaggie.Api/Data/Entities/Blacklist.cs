using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

    [Table("Blacklist")]
public class Blacklist
{
	[Key, Column("BlacklistID")]
	public int BlacklistId { get; set; }

	[Column("TickerID")]
	public int TickerId { get; set; }

	[Column("Symbol"), MaxLength(10), Required]
	public string Symbol { get; set; } = "";

	[Column("BlacklistDate")]
	public DateOnly BlacklistDate { get; set; }

	[Column("ExpiryDate")]
	public DateOnly ExpiryDate { get; set; }

	[Column("Reason"), MaxLength(50)]
	public string? Reason { get; set; }

	[Column("IsActive")]
	public bool IsActive { get; set; } = true;

	[Column("BacktestRunID")]
	public int? BacktestRunId { get; set; }

	[Column("CreatedAt")]
	public DateTime CreatedAt { get; set; }

	public Ticker Ticker { get; set; } = null!;
	public BacktestRun? BacktestRun { get; set; }

}

