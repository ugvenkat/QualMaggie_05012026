using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Models.Responses;

namespace QualMaggie.Api.Models.Mappers;

/// <summary>
/// <see cref="PortfolioSnapshot"/> -> <see cref="PortfolioSnapshotResponse"/>.
/// <c>TotalPnLPct</c> is stored as 0-1 ratio per spec §19.4 and multiplied
/// by 100 at the API boundary.
/// </summary>
public static class PortfolioSnapshotMapper
{
    public static PortfolioSnapshotResponse ToDto(PortfolioSnapshot e) => new(
        SnapshotId:          e.SnapshotId,
        SnapshotDate:        e.SnapshotDate,
        TotalValue:          e.TotalValue,
        CashBalance:         e.CashBalance,
        OpenPositionsValue:  e.OpenPositionsValue,
        OpenPositionsCount:  e.OpenPositionsCount,
        DailyPnL:            e.DailyPnL,
        TotalPnL:            e.TotalPnL,
        TotalPnLPct:         Math.Round(e.TotalPnLPct * 100m, 2),
        IsLive:              e.IsLive,
        BacktestRunId:       e.BacktestRunId,
        CreatedAt:           e.CreatedAt);
}

/// <summary>
/// <see cref="BacktestRun"/> -> <see cref="BacktestRunResponse"/>. Computes
/// <c>Progress</c> from the most recent snapshot (or 1.0 for terminal status,
/// 0.0 if no snapshot yet). Embeds the optional performance report.
/// </summary>
public static class BacktestRunMapper
{
    public static BacktestRunResponse ToDto(
        BacktestRun e,
        DateOnly? lastSnapshotDate,
        PerformanceReport? performance)
    {
        var progress = ComputeProgress(e, lastSnapshotDate);
        return new BacktestRunResponse(
            BacktestRunId:  e.BacktestRunId,
            RunName:        e.RunName,
            StartDate:      e.StartDate,
            EndDate:        e.EndDate,
            InitialCapital: e.InitialCapital,
            FinalCapital:   e.FinalCapital,
            Status:         e.Status,
            Progress:       progress,
            CreatedAt:      e.CreatedAt,
            CompletedAt:    e.CompletedAt,
            Performance:    performance is null ? null : PerformanceReportMapper.ToDto(performance));
    }

    /// <summary>
    /// Compute <c>progress</c> as 0-1 ratio. A terminal status (anything other
    /// than <c>"Running"</c>) is reported as 1.0; an in-flight run with no
    /// snapshots yet is reported as 0.0; otherwise progress is the fraction
    /// of the date range covered by the most recent snapshot.
    /// </summary>
    public static decimal ComputeProgress(BacktestRun run, DateOnly? lastSnapshotDate)
    {
        if (run.Status != Services.BacktestStatus.Running) return 1.0m;
        if (lastSnapshotDate is null) return 0m;

        var totalDays = run.EndDate.DayNumber - run.StartDate.DayNumber;
        if (totalDays <= 0) return 0m;

        var completedDays = lastSnapshotDate.Value.DayNumber - run.StartDate.DayNumber;
        if (completedDays < 0) completedDays = 0;
        if (completedDays > totalDays) completedDays = totalDays;

        return Math.Round((decimal)completedDays / totalDays, 4);
    }

    /// <summary>Minimal list-row projection for `GET /api/backtest`.</summary>
    public static BacktestListItem ToListItem(BacktestRun e, decimal? totalReturnPct) => new(
        BacktestRunId:  e.BacktestRunId,
        RunName:        e.RunName,
        Status:         e.Status,
        StartDate:      e.StartDate,
        EndDate:        e.EndDate,
        TotalReturnPct: totalReturnPct,
        CreatedAt:      e.CreatedAt);
}