using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using QualMaggie.Api.Infrastructure.ErrorSinks;
using QualMaggie.Api.Models.Mappers;
using QualMaggie.Api.Models.Requests;
using QualMaggie.Api.Models.Responses;
using QualMaggie.Api.Services;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// /api/backtest/* - backtest run lifecycle.
/// </summary>
public static class BacktestEndpoints
{
    public static void MapBacktestEndpoints(this WebApplication app)
    {
        // --- POST /api/backtest/run ---
        // Starts a backtest as a background task. Returns 202 with runId.
        app.MapPost("/api/backtest/run", async (
            BacktestRunRequest req,
            IServiceScopeFactory scopeFactory,
            BackgroundJobRegistry jobRegistry,
            IErrorSink errorSink,
            ILogger<Program> log,
            CancellationToken requestCt) =>
        {
            // Step 1: acquire mutex (fail-fast 409 if another op is running)
            IDisposable mutexHandle;
            try
            {
                mutexHandle = await GlobalOperationLock.AcquireAsync("Backtest", requestCt);
            }
            catch (OperationInProgressException ex)
            {
                return Results.Conflict(new
                {
                    error = "OPERATION_IN_PROGRESS",
                    currentOperation = ex.OperationName,
                    startedAt = ex.StartedAt,
                    message = ex.Message,
                });
            }

            // Step 2: create the run + register the CTS. 
            // If anything fails, release the mutex before bubbling the error.
            int runId;
            string jobKey;
            CancellationTokenSource cts;
            try
            {
                using var initScope = scopeFactory.CreateScope();
                var svc = initScope.ServiceProvider.GetRequiredService<BacktesterService>();
                var run = await svc.CreateRunAsync(req.RunName, req.StartDate, req.EndDate, requestCt);
                runId = run.BacktestRunId;
                jobKey = $"backtest:{runId}";
                cts = jobRegistry.Register(jobKey);
            }
            catch
            {
                mutexHandle.Dispose();
                throw;
            }

            // Step 3: dispatch the simulation in a fresh DI scope.
            // Mutex is released in the finally block when the simulation actually finishes.
            _ = Task.Run(async () =>
            {
                try
                {
                    using var bgScope = scopeFactory.CreateScope();
                    var svc = bgScope.ServiceProvider.GetRequiredService<BacktesterService>();
                    await svc.ExecuteBacktestAsync(runId, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected on user cancel - backtester saves Status=Cancelled before throwing
                    log.LogInformation("Backtest {RunId} cancelled by user.", runId);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Backtest {RunId} failed unexpectedly.", runId);
                    try
                    {
                        var record = ErrorRecordFactory.FromException(
                            ex, Severity.Fatal, "BacktesterService");
                        record.Context["backtestRunId"] = runId;
                        await errorSink.RecordAsync(record);
                    }
                    catch { /* sink failures must not affect cleanup */ }
                }
                finally
                {
                    jobRegistry.Unregister(jobKey);
                    mutexHandle.Dispose();
                }
            });

            return Results.Accepted($"/api/backtest/{runId}",
                new BacktestStartedResponse(runId, BacktestStatus.Running));
        })
        .WithName("BacktestRun")
        .WithSummary("Start a backtest as a background task. Returns 202 with runId.");

        // --- POST /api/backtest/{runId}/cancel ---
        // Signal cancellation to a running backtest.
        app.MapPost("/api/backtest/{runId:int}/cancel", (
            int runId,
            BackgroundJobRegistry jobRegistry) =>
        {
            if (jobRegistry.TryCancel($"backtest:{runId}"))
            {
                return Results.Accepted($"/api/backtest/{runId}",
                    new BacktestCancelResponse(runId, "CancelRequested"));
            }
            return Results.NotFound(new
            {
                error = "BACKTEST_NOT_RUNNING",
                message = $"No running backtest found for runId {runId}."
            });
        })
        .WithName("BacktestCancel")
        .WithSummary("Signal cancellation to a running backtest.");

        // --- GET /api/backtest ---
        // List all backtest runs.
        app.MapGet("/api/backtest", async (QualMaggieDbContext db, CancellationToken ct) =>
        {
            var rows = await db.BacktestRuns
                .AsNoTracking()
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => new
                {
                    Run = r,
                    TotalReturnPct = db.PerformanceReports
                        .Where(p => p.BacktestRunId == r.BacktestRunId)
                        .OrderByDescending(p => p.ReportId)
                        .Select(p => (decimal?)p.TotalReturnPct)
                        .FirstOrDefault(),
                })
                .ToListAsync(ct);

            var items = rows.Select(x => BacktestRunMapper.ToListItem(
                x.Run,
                x.TotalReturnPct.HasValue ? Math.Round(x.TotalReturnPct.Value * 100m, 2) : (decimal?)null
            )).ToList();

            return Results.Ok(new BacktestListResponse(items));
        })
        .WithName("BacktestList");

        // --- GET /api/backtest/{runId} ---
        // Get details of a specific backtest run.
        app.MapGet("/api/backtest/{runId:int}", async (
            int runId, QualMaggieDbContext db, CancellationToken ct) =>
        {
            var run = await db.BacktestRuns.AsNoTracking()
                .FirstOrDefaultAsync(r => r.BacktestRunId == runId, ct);

            if (run is null)
                return Results.NotFound(new { error = "BACKTEST_NOT_FOUND", runId });

            var lastSnapshotDate = await db.PortfolioSnapshots
                .Where(s => s.BacktestRunId == runId)
                .OrderByDescending(s => s.SnapshotDate)
                .Select(s => (DateOnly?)s.SnapshotDate)
                .FirstOrDefaultAsync(ct);

            var perfReport = await db.PerformanceReports
                .AsNoTracking()
                .Where(p => p.BacktestRunId == runId)
                .OrderByDescending(p => p.ReportId)
                .FirstOrDefaultAsync(ct);

            var dto = BacktestRunMapper.ToDto(run, lastSnapshotDate, perfReport);
            return Results.Ok(dto);
        })
        .WithName("BacktestGet");

        // --- GET /api/backtest/{runId}/trades ---
        app.MapGet("/api/backtest/{runId:int}/trades", async (
            int runId,
            QualMaggieDbContext db,
            CancellationToken ct,
            int limit = 50,
            int offset = 0) =>
        {
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            var query = db.Trades.AsNoTracking()
                .Where(t => t.BacktestRunId == runId)
                .OrderByDescending(t => t.ExitDate)
                .ThenBy(t => t.TradeId);

            var total = await query.CountAsync(ct);
            var rows = await query.Skip(offset).Take(limit).ToListAsync(ct);
            var items = rows.Select(TradeMapper.ToDto).ToList();

            return Results.Ok(new PaginatedTradeResponse(total, limit, offset, items));
        })
        .WithName("BacktestTrades");

        // --- GET /api/backtest/{runId}/snapshots ---
        app.MapGet("/api/backtest/{runId:int}/snapshots", async (
            int runId,
            QualMaggieDbContext db,
            CancellationToken ct) =>
        {
            var rows = await db.PortfolioSnapshots.AsNoTracking()
                .Where(s => s.BacktestRunId == runId)
                .OrderBy(s => s.SnapshotDate)
                .ToListAsync(ct);

            var dto = rows.Select(PortfolioSnapshotMapper.ToDto).ToList();
            return Results.Ok(dto);
        })
        .WithName("BacktestSnapshots");

        // --- DELETE /api/backtest/{runId} (cascade) ---
        app.MapDelete("/api/backtest/{runId:int}", async (
            int runId,
            QualMaggieDbContext db,
            ILogger<Program> log,
            CancellationToken ct) =>
        {
            var run = await db.BacktestRuns.FindAsync(new object[] { runId }, ct);
            if (run is null) return Results.NotFound(new { error = "BACKTEST_NOT_FOUND" });

            if (run.Status == BacktestStatus.Running)
            {
                return Results.Conflict(new
                {
                    error = "BACKTEST_RUNNING",
                    message = "Cannot delete a running backtest. Cancel first."
                });
            }

            using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var trades = await db.Trades.Where(t => t.BacktestRunId == runId).ExecuteDeleteAsync(ct);
                var positions = await db.OpenPositions.Where(p => p.BacktestRunId == runId).ExecuteDeleteAsync(ct);
                var blacklist = await db.Blacklist.Where(b => b.BacktestRunId == runId).ExecuteDeleteAsync(ct);
                var snapshots = await db.PortfolioSnapshots.Where(s => s.BacktestRunId == runId).ExecuteDeleteAsync(ct);
                var reports = await db.PerformanceReports.Where(r => r.BacktestRunId == runId).ExecuteDeleteAsync(ct);
                
                // Spec §4.2: delete the run row via ExecuteDeleteAsync too - don't mix tracked and untracked deletes
                await db.BacktestRuns.Where(r => r.BacktestRunId == runId).ExecuteDeleteAsync(ct);
                
                await tx.CommitAsync(ct);

                log.LogInformation(
                    "Deleted backtest {RunId} '{Name}' - trades:{T} positions:{P} blacklist:{B} snapshots:{S} reports:{R}",
                    runId, run.RunName, trades, positions, blacklist, snapshots, reports);

                return Results.Ok(new BacktestDeleteResponse(
                    runId, run.RunName,
                    new BacktestDeleteCounts(trades, positions, blacklist, snapshots, reports)));
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                throw new BacktestException("BACKTEST_DELETE_FAILED", 
                    $"Failed to delete backtest {runId}.", ex)
                    .WithContext("backtestRunId", runId);
            }
        })
        .WithName("BacktestDelete")
        .WithSummary("Delete a backtest run with cascade. Live data is never touched.");
    }

    private static int NormalizeLimit(int limit) =>
        limit <= 0 ? 50 : (limit > 500 ? 500 : limit);

    private static int NormalizeOffset(int offset) => offset < 0 ? 0 : offset;
}