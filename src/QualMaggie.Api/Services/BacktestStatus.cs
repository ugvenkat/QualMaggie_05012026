namespace QualMaggie.Api.Services;

/// <summary>
/// Terminal status values for <c>BacktestRun.Status</c>. Stored as strings
/// (the entity uses <c>VARCHAR(25)</c>) so operators can read them without
/// joining a lookup table.
/// </summary>
public static class BacktestStatus
{
    public const string Running              = "Running";
    public const string Completed            = "Completed";
    public const string CompletedWithErrors  = "CompletedWithErrors";
    public const string Partial              = "Partial";
    public const string Cancelled            = "Cancelled";
    /// <summary>
    /// Legacy / external status value retained for stale-run cleanup.
    /// Not written by this application but may exist in older DB rows.
    /// </summary>
    public const string Failed               = "Failed";
}

/// <summary>
/// <c>Trade.ExitReason</c> values. Strings, not an enum, so DB rows survive
/// future renames and operators see them in plain queries.
/// </summary>
public static class ExitReason
{
    public const string StopLoss             = "StopLoss";
    public const string TrailStop            = "TrailStop";
    public const string MaxHold              = "MaxHold";
    public const string EndOfBacktest        = "EndOfBacktest";
}