using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace QualMaggie.Api.Data.Entities;

[Table("SettingsChangeLog")]
public class SettingsChangeLogEntry
{
    [Key, Column("ChangeID")]
    public long ChangeId { get; set; }

    [Column("ChangedAt")]
    public DateTime ChangedAt { get; set; }

    [Column("SettingKey"), MaxLength(100), Required]
    public string SettingKey { get; set; } = "";

    [Column("OldValue"), MaxLength(500)]
    public string? OldValue { get; set; }

    [Column("NewValue"), MaxLength(500), Required]
    public string NewValue { get; set; } = "";

    [Column("ChangedBy"), MaxLength(50)]
    public string? ChangedBy { get; set; }
}