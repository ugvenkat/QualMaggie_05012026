using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

    [Table("BacktestRuns")]
public class BacktestRun
{
	[Key, Column("BacktestRunID")]
	public int BacktestRunId { get; set; }

	[Column("RunName"), MaxLength(100), Required]
	public string RunName { get; set; } = "";

	[Column("StartDate")]
	public DateOnly StartDate { get; set; }

	[Column("EndDate")]
	public DateOnly EndDate { get; set; }

	[Column("InitialCapital"), Precision(18, 2)]
	public decimal InitialCapital { get; set; }

	[Column("FinalCapital"), Precision(18, 2)]
	public decimal? FinalCapital { get; set; }

	[Column("Status"), MaxLength(25)]
	public string Status { get; set; } = "Running";
	// Running | Completed | CompletedWithErrors | Partial | Cancelled

	[Column("SettingsJson", TypeName = "NVARCHAR(MAX)")]
	public string SettingsJson { get; set; } = "";

	[Column("CreatedAt")]
	public DateTime CreatedAt { get; set; }

	[Column("CompletedAt")]
	public DateTime? CompletedAt { get; set; }
	
	public ICollection<Trade> Trades { get; set; } = new List<Trade>();
	public ICollection<OpenPosition> OpenPositions { get; set; } = new List<OpenPosition>();
	public ICollection<PortfolioSnapshot> Snapshots { get; set; } = new List<PortfolioSnapshot>();
	
}

