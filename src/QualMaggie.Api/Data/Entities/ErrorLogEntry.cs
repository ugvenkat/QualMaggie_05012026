using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace QualMaggie.Api.Data.Entities;


[Table("ErrorLog")]
public class ErrorLogEntry
{
    [Key, Column("ErrorLogID")]
    public long ErrorLogId { get; set; }

    [Column("OccurredAt")]
    public DateTime OccurredAt { get; set; }

    [Column("Severity"), MaxLength(20), Required]
    public string Severity { get; set; } = "";

    [Column("ErrorCode"), MaxLength(80), Required]
    public string ErrorCode { get; set; } = "";

    [Column("Source"), MaxLength(100), Required]
    public string Source { get; set; } = "";

    [Column("Message", TypeName = "NVARCHAR(2000)"), Required]
    public string Message { get; set; } = "";

    [Column("StackTrace", TypeName = "NVARCHAR(MAX)")]
    public string? StackTrace { get; set; }

    [Column("ContextJson", TypeName = "NVARCHAR(MAX)")]
    public string? ContextJson { get; set; }

    [Column("CorrelationId"), MaxLength(50)]
    public string? CorrelationId { get; set; }
}

