using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace QualMaggie.Api.Configuration
{
    public sealed class FoldersOptions
    {
        [Required] public string DataInput { get; set; } = "";
        [Required] public string DataBackup { get; set; } = "";
        [Required] public string DataExport { get; set; } = "";
        [Required] public string Logs { get; set; } = "";
        [Required] public string ErrorLogs { get; set; } = "";
        [Required] public string Backups { get; set; } = "";
    }

    /// <summary>
    /// Validates folder paths at startup. The application refuses to start if
    /// DataInput doesn't exist (it's the only one that must already be there –
    /// the rest are auto-created). This is fail-fast by design.
    /// </summary>
    public sealed class FoldersValidator : IValidateOptions<FoldersOptions>
    {
        public ValidateOptionsResult Validate(string? name, FoldersOptions opts)
        {
            if (string.IsNullOrWhiteSpace(opts.DataInput))
                return ValidateOptionsResult.Fail("Folders:DataInput is required.");

            if (!Directory.Exists(opts.DataInput))
                return ValidateOptionsResult.Fail(
                    $"Folders:DataInput does not exist: {opts.DataInput}. " +
                    "Create the folder or update appsettings.json before starting the app.");

            // Auto-create the writable output folders. These don't need to pre-exist.
            try
            {
                Directory.CreateDirectory(opts.DataBackup);
                Directory.CreateDirectory(opts.DataExport);
                Directory.CreateDirectory(opts.Logs);
                Directory.CreateDirectory(opts.ErrorLogs);
            }
            catch (Exception ex)
            {
                return ValidateOptionsResult.Fail(
                    $"Failed to create one of the output folders. " +
                    $"Check write permissions on the parent directory. Error: {ex.Message}");
			}

            return ValidateOptionsResult.Success;
        }
    }
}
	