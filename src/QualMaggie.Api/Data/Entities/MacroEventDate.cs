using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;


[Table("MacroEventDates")]
public class MacroEventDate
{
    [Key, Column("ID")]
    public int Id { get; set; }

    [Column("EventDate")]
    public DateOnly EventDate { get; set; } 

    [Column("EventName"), MaxLength(50), Required]
    public string EventName { get; set; } = "";

    [Column("CreatedAt",TypeName = "datetime")]
    public DateTime CreatedAt { get; set; }

}

