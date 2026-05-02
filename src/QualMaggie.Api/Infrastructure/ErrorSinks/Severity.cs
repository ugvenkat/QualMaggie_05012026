namespace QualMaggie.Api.Infrastructure.ErrorSinks;

/// <summary>
/// Severity comparison helpers. Configuration's MinimumSeverity gates what
/// reaches the sinks — a Warning-floored config drops Info-level entries.
/// 
/// Order: Warning < Recoverable < Fatal.
/// </summary>
public static class Severity
{
    public const string Warning     = "Warning";
    public const string Recoverable = "Recoverable";
    public const string Fatal       = "Fatal";

    private static int Rank(string s) => s switch
    {
        Warning     => 0,
        Recoverable => 1,
        Fatal       => 2,
        _           => -1 // unknown - let it through (defensive)
    };

    /// <summary>
    /// Returns true if <paramref name="recordSeverity"/> meets or exceeds
    /// <paramref name="minimum"/>. Records with unknown severity strings pass
    /// (we'd rather log noise than swallow).
    /// </summary>
    public static bool MeetsThreshold(string recordSeverity, string minimum)
    {
        var r = Rank(recordSeverity);
        var m = Rank(minimum);
        if (r < 0) return true;
        if (m < 0) return true;
        return r >= m;
    }
}