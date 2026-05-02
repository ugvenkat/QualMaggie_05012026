namespace QualMaggie.Api.Models.Responses;

/// <summary>GET /api/data/backup-status - see spec §17.5.</summary>
public sealed record BackupStatusResponse(
    bool Healthy,
    int? HoursAgo,
    DateTime? LastBackup,
    string? BackupType,             // "Full" | "Differential" | "Log" | "Unknown"
    decimal? SizeMb,
    string? Message);               // Set when no backup row found or msdb access failed

/// <summary>Per-step backup-health summary inside the morning routine report.</summary>
public sealed record MorningBackupSummary(
    bool Healthy,
    int? HoursAgo,
    DateTime? LastBackup);

/// <summary>One stale ticker that was NOT deactivated because it has a live open position.</summary>
public sealed record StaleSkippedTicker(string Symbol, DateOnly LastTradeDate);

/// <summary>Stale-ticker step result inside the morning routine report.</summary>
public sealed record MorningStaleTickerSummary(
    int DeactivatedCount,
    int SkippedDueToOpenPositionCount,
    IReadOnlyList<StaleSkippedTicker> SkippedTickers);

/// <summary>
/// Stranded-merge step result. <c>FileAgeHours</c> is null when no merge file is present.
/// </summary>
public sealed record MorningStrandedMergeSummary(
    bool FilePresent,
    int? FileAgeHours);

/// <summary>Earnings-refresh step result.</summary>
public sealed record MorningEarningsSummary(int TickersUpdated, TimeSpan Elapsed);


/// <summary>Morning Fundaments Summary</summary>
public sealed record MorningFundamentalsSummary(
     int TickersUpdated,
    int Skipped,
    int Failed,
    TimeSpan Elapsed);


/// <summary>Yahoo Finance gap-fill step result.</summary>
public sealed record MorningPriceUpdateSummary(int TickersUpdated, int RowsInserted, TimeSpan Elapsed);

/// <summary>One upcoming macro event in the warning window.</summary>
public sealed record UpcomingMacroEvent(DateOnly EventDate, string EventName);

/// <summary>
/// Full morning-routine report. Fields are populated as each step completes;
/// step failures don't abort the routine - <see cref="Success"/> stays true
/// when every step's per-step exception handler ran cleanly.
/// </summary>
public sealed class MorningRoutineReport
{
    public required string JobKey { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; set; }
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string Status { get; set; } = "Running";  // Running | Completed | Failed | Cancelled

    public MorningBackupSummary? BackupStatus { get; set; }
    public MorningStaleTickerSummary? StaleTickers { get; set; }
    public MorningStrandedMergeSummary? StrandedMerge { get; set; }
    public MorningEarningsSummary? EarningsRefresh { get; set; }
    public MorningFundamentalsSummary? FundamentalsRefresh { get; set; }
    public MorningPriceUpdateSummary? PriceUpdate { get; set; }
    public IReadOnlyList<UpcomingMacroEvent>? UpcomingMacroEvents { get; set; }
}

/// <summary>Response shape when the morning routine starts (HTTP 202).</summary>
public sealed record MorningRoutineStartedResponse(string JobKey, string Status);