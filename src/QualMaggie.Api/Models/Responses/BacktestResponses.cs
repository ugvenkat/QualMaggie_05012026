namespace QualMaggie.Api.Models.Responses;

/// <summary>
/// GET /api/backtest/{runId} - single run + computed progress + embedded
/// performance report (when status is terminal).
/// </summary>
public sealed record BacktestRunResponse(
    int BacktestRunId,
    string RunName,
    DateOnly StartDate,
    DateOnly EndDate,
    decimal InitialCapital,
    decimal? FinalCapital,
    string Status,
    decimal Progress,            // 0.0-1.0
    DateTime CreatedAt,
    DateTime? CompletedAt,
    PerformanceReportResponse? Performance);

/// <summary>GET /api/backtest - minimal list-row shape.</summary>
public sealed record BacktestListItem(
    int BacktestRunId,
    string RunName,
    string Status,
    DateOnly StartDate,
    DateOnly EndDate,
    decimal? TotalReturnPct,     // 0-100, null if no perf report yet
    DateTime CreatedAt);

public sealed record BacktestListResponse(IReadOnlyList<BacktestListItem> Items);

/// <summary>
/// Response shape when starting a backtest. Returned with HTTP 202.
/// </summary>
public sealed record BacktestStartedResponse(int RunId, string Status);

/// <summary>Response shape when cancelling a backtest. HTTP 202 on success.</summary>
public sealed record BacktestCancelResponse(int RunId, string Status);

/// <summary>Response shape after deleting a backtest. HTTP 200.</summary>
public sealed record BacktestDeleteResponse(
    int BacktestRunId,
    string RunName,
    BacktestDeleteCounts Deleted);

public sealed record BacktestDeleteCounts(
    int Trades, int Positions, int Blacklist, int Snapshots, int Reports);