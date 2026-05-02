using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;

    [Table("EarningsDates")]
public class EarningsDate
{
	[Key, Column("ID")]
	public int Id { get; set; }

	[Column("Symbol"), MaxLength(10), Required]
	public string Symbol { get; set; } = "";

	[Column("EarningsDate")]
	public DateOnly Date { get; set; }

	[Column("CreatedAt",TypeName = "dateTime")]
	public DateTime CreatedAt { get; set; }
}

