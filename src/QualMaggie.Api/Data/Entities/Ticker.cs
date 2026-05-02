using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace QualMaggie.Api.Data.Entities;

[Table("Tickers")]
public class Ticker
{
    [Key, Column("TickerID")]
    public int TickerId { get; set; }

    [Column("Symbol"), MaxLength(10), Required]
    public string Symbol { get; set; } = "";

    [Column("CompanyName"), MaxLength(200)]
    public string? CompanyName { get; set; }

    [Column("Sector"), MaxLength(50)]
    public string? Sector { get; set; }

    [Column("Exchange"), MaxLength(50)]
    public string? Exchange { get; set; }

    [Column("IndexMembership"), MaxLength(20)]
    public string? IndexMembership { get; set; }    // "SP500" | "Nasdaq100" | "Both"

    [Column("IsActive")]
    public bool IsActive { get; set; } = true;

    [Column("CreatedAt")]
    public DateTime CreatedAt { get; set; }

    public ICollection<PriceData> PriceData { get; set; } = new List<PriceData>();
}