using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data;
using QualMaggie.Api.Models.Mappers;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// '/api/performance' - live (non-backtest) performance views. Returns the
/// most recent <c>PerformanceReport</c> with <c>BacktestRunId IS NULL</c>,
/// and the live equity curve from <c>PortfolioSnapshot</c>.
/// </summary>
public static class PerformanceEndpoints
{
    public static void MapPerformanceEndpoints(this WebApplication app)
    {
        // ------------------ GET /api/performance ------------------
        app.MapGet("/api/performance", async (QualMaggieDbContext db, CancellationToken ct) =>
        {
            var latest = await db.PerformanceReports
                .AsNoTracking()
                .Where(r => r.IsLive && r.BacktestRunId == null)
                .OrderByDescending(r => r.ReportId)
                .FirstOrDefaultAsync(ct);

            if (latest is null)
            {
                return Results.NotFound(new
                {
                    error = "NO_LIVE_PERFORMANCE_REPORT",
                    message = "No live performance report exists yet."
                });
            }

            return Results.Ok(PerformanceReportMapper.ToDto(latest));
        })
        .WithName("PerformanceLatest");

        // ------------------ GET /api/performance/snapshots ------------------
        // Live equity curve. No pagination - typically a few hundred rows.
        app.MapGet("/api/performance/snapshots", async (
            QualMaggieDbContext db, CancellationToken ct) =>
        {
            var rows = await db.PortfolioSnapshots
                .AsNoTracking()
                .Where(s => s.IsLive && s.BacktestRunId == null)
                .OrderBy(s => s.SnapshotDate)
                .ToListAsync(ct);

            return Results.Ok(rows.Select(PortfolioSnapshotMapper.ToDto).ToList());
        })
        .WithName("PerformanceSnapshots");
    }
}