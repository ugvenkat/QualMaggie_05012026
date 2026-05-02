using System.ComponentModel.DataAnnotations;

namespace QualMaggie.Api.Configuration
{
    public sealed class ErrorHandlingOptions
    {
        /// <summary>"FlatFile" | "Database" | "Both"</summary>
        [Required, RegularExpression("^(FlatFile|Database|Both)$")]
        public string Sink { get; set; } = "Both";

        public FlatFileErrorSinkOptions FlatFile { get; set; } = new();
        public DatabaseErrorSinkOptions Database { get; set; } = new();

        /// <summary>"Warning" | "Recoverable" | "Fatal"</summary>
        [Required, RegularExpression("^(Warning|Recoverable|Fatal)$")]
        public string MinimumSeverity { get; set; } = "Warning";
    }

    public sealed class FlatFileErrorSinkOptions
    {
        [Required] public string Folder { get; set; } = "logs/errors";
        public bool RotateDaily { get; set; } = true;
        [Required] public string Format { get; set; } = "Json";
    }

    public sealed class DatabaseErrorSinkOptions
    {
        [Required] public string Table { get; set; } = "ErrorLog";
        [Range(1, 3650)] public int RetentionDays { get; set; } = 90;
    }
}
