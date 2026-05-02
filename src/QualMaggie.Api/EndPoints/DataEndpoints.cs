using System.Collections.Concurrent;
using System.Data;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data;
using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using QualMaggie.Api.Models.Requests;
using QualMaggie.Api.Models.Responses;
using QualMaggie.Api.Services;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// /api/data/* - data ingestion + status endpoints. All write operations
/// acquire <see cref="GlobalOperationLock"/>; the status read does not.
/// </summary>
public static class DataEndpoints
{
    /// <summary>
    /// In-memory store of merge job statuses. The merge endpoint dispatches a
    /// background <see cref="DataMergerService"/> task and writes its result
    /// here keyed by jobId; the status endpoint reads from this dictionary.
    /// In-memory is sufficient for solo-developer use - server restart resets
    /// the registry and the operator can simply re-trigger.
    /// </summary>
    private static readonly ConcurrentDictionary<string, MergeJobState> _mergeJobs = new();

    public static void MapDataEndpoints(this WebApplication app)
    {
        // ---------- POST /api/data/import-csv (multipart) ----------
        app.MapPost("/api/data/import-csv", async (
            HttpRequest httpReq,
            DataImporterService importer,
            CancellationToken ct) =>
        {
            return await UnderMutex("ImportCsv", ct, async () =>
            {
                if (!httpReq.HasFormContentType)
                {
                    return Results.BadRequest(new { 
                        error = "INVALID_CONTENT_TYPE", 
                        message = "Expected multipart/form-data with a 'file' field." 
                    });
                }

                var form = await httpReq.ReadFormAsync(ct);
                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                    return Results.BadRequest(new { error = "NO_FILE_UPLOADED" });

                // Save to a temp file because DataImporterService is path-based
                var tempPath = Path.Combine(Path.GetTempPath(), 
                    $"qm-upload-{Guid.NewGuid():N}-{Path.GetFileName(file.FileName)}");
                
                try
                {
                    await using (var fs = File.Create(tempPath))
                    {
                        await file.CopyToAsync(fs, ct);
                    }
                    var result = await importer.ImportFileAsync(tempPath, ct);
                    return Results.Ok(result);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                    catch { /* swallow; temp cleanup is best-effort */ }
                }
            });
        })
        .DisableAntiforgery()
        .WithName("ImportCsv");

        // ---------- POST /api/data/import-folder ----------
        app.MapPost("/api/data/import-folder", async (
            DataImporterService importer, CancellationToken ct) =>
        {
            return await UnderMutex("ImportFolder", ct, async () =>
            {
                var result = await importer.ImportFolderAsync(ct);
                return Results.Ok(result);
            });
        })
        .WithName("ImportFolder");

        // ---------- POST /api/data/update ----------
        app.MapPost("/api/data/update", async (
            DataUpdaterService updater, CancellationToken ct) =>
        {
            return await UnderMutex("UpdatePrices", ct, async () =>
            {
                var result = await updater.UpdateAllAsync(startDate: null, ct);
                return Results.Ok(result);
            });
        })
        .WithName("DataUpdate");

        // ---------- POST /api/data/update-earnings ----------
        app.MapPost("/api/data/update-earnings", async (
            EarningsUpdaterService updater, CancellationToken ct) =>
        {
            return await UnderMutex("UpdateEarnings", ct, async () =>
            {
                var result = await updater.UpdateAllAsync(ct);
                return Results.Ok(result);
            });
        })
        .WithName("DataUpdateEarnings");

        // ---------- POST /api/data/backfill ----------
        app.MapPost("/api/data/backfill", async (
            BackfillRequest req,
            DataUpdaterService updater,
            CancellationToken ct) =>
        {
            return await UnderMutex("Backfill", ct, async () =>
            {
                // Symbols filter: spec allows null (all active tickers). When
                // provided, we still call UpdateAllAsync but with a startDate;
                // per-symbol restriction is a Stage-11 enhancement.
                var result = await updater.UpdateAllAsync(req.StartDate, ct);
                return Results.Ok(result);
            });
        })
        .WithName("DataBackfill");

        // ---------- POST /api/data/macro-events ----------
        // Single-row insert; not under the mutex (instant operation).
        app.MapPost("/api/data/macro-events", async (
            MacroEventRequest req,
            QualMaggieDbContext db,
            CancellationToken ct) =>
        {
            // Idempotent on (EventDate, EventName). If a row already exists, return it.
            var existing = await db.MacroEventDates
                .FirstOrDefaultAsync(m => m.EventDate == req.EventDate && m.EventName == req.EventName, ct);
            
            if (existing is not null) return Results.Ok(existing);

            var row = new MacroEventDate
            {
                EventDate = req.EventDate,
                EventName = req.EventName,
                CreatedAt = DateTime.UtcNow,
            };

            db.MacroEventDates.Add(row);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/data/macro-events/{row.Id}", row);
        })
        .WithName("MacroEventAdd");

        // ---------- GET /api/data/status ----------
        app.MapGet("/api/data/status", async (
            QualMaggieDbContext db,
            CancellationToken ct,
            bool detailed = false) =>
        {
            var tickerCount       = await db.Tickers.CountAsync(ct);
            var activeTickerCount = await db.Tickers.CountAsync(t => t.IsActive, ct);
            var priceDataRowCount = await db.PriceData.CountAsync(ct);
            var earningsCount     = await db.EarningsDates.CountAsync(ct);
            var macroCount        = await db.MacroEventDates.CountAsync(ct);

            DateOnly? earliestTradeDate = await db.PriceData
                .OrderBy(p => p.TradeDate)
                .Select(p => (DateOnly?)p.TradeDate)
                .FirstOrDefaultAsync(ct);

            DateOnly? latestTradeDate = await db.PriceData
                .OrderByDescending(p => p.TradeDate)
                .Select(p => (DateOnly?)p.TradeDate)
                .FirstOrDefaultAsync(ct);

            // "Tickers with gaps in last 30 days" - active tickers whose latest
            // trade date is more than 1 business day stale (~ 3+ calendar days).
            var asOf = DateTime.UtcNow;
            var staleCutoff = DateOnly.FromDateTime(asOf).AddDays(-3);
            var tickersWithGaps = 0;
            if (latestTradeDate.HasValue)
            {
                tickersWithGaps = await db.Tickers
                    .Where(t => t.IsActive)
                    .CountAsync(t => !db.PriceData.Any(
                        p => p.TickerId == t.TickerId && p.TradeDate > staleCutoff), ct);
            }

            IReadOnlyList<TickerStatusItem>? tickers = null;
            if (detailed)
            {
                var rows = await db.Tickers
                    .AsNoTracking()
                    .Select(t => new 
                    {
                        t.Symbol,
                        t.IsActive,
                        RowCount = db.PriceData.Count(p => p.TickerId == t.TickerId),
                        EarliestTradeDate = (DateOnly?)db.PriceData
                            .Where(p => p.TickerId == t.TickerId)
                            .OrderBy(p => p.TradeDate)
                            .Select(p => p.TradeDate).FirstOrDefault(),
                        LatestTradeDate = (DateOnly?)db.PriceData
                            .Where(p => p.TickerId == t.TickerId)
                            .OrderByDescending(p => p.TradeDate)
                            .Select(p => p.TradeDate).FirstOrDefault(),
                    })
                    .ToListAsync(ct);

                var today = DateOnly.FromDateTime(asOf);
                tickers = rows.Select(r => new TickerStatusItem(
                    r.Symbol, r.IsActive, r.RowCount,
                    r.EarliestTradeDate, r.LatestTradeDate,
                    r.LatestTradeDate.HasValue 
                        ? today.DayNumber - r.LatestTradeDate.Value.DayNumber 
                        : (int?)null)).ToList();
            }

            var dto = new DataStatusResponse(
                tickerCount,
                activeTickerCount,
                priceDataRowCount,
                earningsCount,
                macroCount,
                earliestTradeDate,
                latestTradeDate,
                tickersWithGaps,
                asOf,
                tickers);

            return Results.Ok(dto);
        })
        .WithName("DataStatus");

        // ---------- GET /api/data/backup-status ----------
        // Spec §17.5 - query msdb.dbo.backupset for the most recent QualMaggie backup.
        // Read-only; not under the global op mutex.
        app.MapGet("/api/data/backup-status", async (
            IDbConnection conn,
            CancellationToken ct) =>
        {
            const string sql = @"
                SELECT TOP 1 
                    backup_finish_date AS LastBackup,
                    DATEDIFF(HOUR, backup_finish_date, GETDATE()) AS HoursAgo,
                    type AS BackupType,
                    backup_size / 1024.0 / 1024.0 AS SizeMb
                FROM msdb.dbo.backupset
                WHERE database_name = 'QualMaggie'
                ORDER BY backup_finish_date DESC";

            // Open the connection if necessary (per-request scoped IDbConnection
            // is created by Stage 1 wiring; first call opens it).
            if (conn.State != ConnectionState.Open)
            {
                if (conn is System.Data.Common.DbConnection dbc)
                    await dbc.OpenAsync(ct);
                else
                    conn.Open();
            }

            try
            {
                var row = await conn.QueryFirstOrDefaultAsync<BackupRow>(sql);
                if (row is null)
                {
                    return Results.Ok(new BackupStatusResponse(
                        Healthy: false, HoursAgo: null, LastBackup: null, 
                        BackupType: null, SizeMb: null, 
                        Message: "No backup row found in msdb.dbo.backupset for QualMaggie."));
                }

                return Results.Ok(new BackupStatusResponse(
                    Healthy: row.HoursAgo < 25,
                    HoursAgo: row.HoursAgo,
                    LastBackup: row.LastBackup,
                    BackupType: MapBackupType(row.BackupType),
                    SizeMb: Math.Round(row.SizeMb, 2),
                    Message: null));
            }
            catch (Exception ex)
            {
                // Don't 500 - operator dashboard wants to see the unhealthy state.
                return Results.Ok(new BackupStatusResponse(
                    Healthy: false, HoursAgo: null, LastBackup: null, 
                    BackupType: null, SizeMb: null, 
                    Message: $"msdb query failed: {ex.Message}"));
            }
        })
        .WithName("BackupStatus");

        // ---------- POST /api/data/merge-csvs (background, returns 202) ----------
        app.MapPost("/api/data/merge-csvs", async (
            IServiceScopeFactory scopeFactory,
            BackgroundJobRegistry jobRegistry,
            ILogger<Program> log,
            CancellationToken requestCt) =>
        {
            // Mutex acquired up front so a second concurrent merge gets HTTP 409
            IDisposable mutexHandle;
            try
            {
                mutexHandle = await GlobalOperationLock.AcquireAsync("MergeCsvs", requestCt);
            }
            catch (OperationInProgressException ex)
            {
                return Results.Conflict(new {
                    error = "OPERATION_IN_PROGRESS",
                    currentOperation = ex.OperationName,
                    startedAt = ex.StartedAt,
                });
            }

            var jobId = $"merge-{Guid.NewGuid():N}";
            var jobKey = $"merge:{jobId}";
            CancellationTokenSource cts = new();
            try
            {
                cts = jobRegistry.Register(jobKey);
            }
            catch
            {
                mutexHandle.Dispose();
                throw;
            }

            _mergeJobs[jobId] = new MergeJobState { Status = "Running", StartedAt = DateTime.UtcNow };

            _ = Task.Run(async () =>
            {
                try
                {
                    using var bgScope = scopeFactory.CreateScope();
                    var merger = bgScope.ServiceProvider.GetRequiredService<DataMergerService>();
                    var result = await merger.MergeAsync(jobId, cts.Token);
                    
                    _mergeJobs[jobId] = new MergeJobState
                    {
                        Status          = "Completed",
                        StartedAt       = _mergeJobs[jobId].StartedAt,
                        CompletedAt     = DateTime.UtcNow,
                        FilesProcessed  = result.FilesProcessed,
                        FilesFailed     = result.FilesFailed,
                        TotalRowsWritten = result.TotalRowsWritten,
                        MergedPath      = result.MergedPath,
                    };
                }
                catch (OperationCanceledException)
                {
                    _mergeJobs[jobId] = _mergeJobs[jobId] with { Status = "Cancelled", CompletedAt = DateTime.UtcNow };
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Merge job {JobId} failed", jobId);
                    _mergeJobs[jobId] = _mergeJobs[jobId] with
                    {
                        Status = "Failed",
                        CompletedAt = DateTime.UtcNow,
                        Error = ex.Message,
                    };
                }
                finally
                {
                    jobRegistry.Unregister(jobKey);
                    mutexHandle.Dispose();
                }
            });

            return Results.Accepted($"/api/data/merge-status/{jobId}", 
                new { jobId, status = "Running" });
        })
        .WithName("MergeCsvs");

        // ---------- GET /api/data/merge-status/{jobId} ----------
        app.MapGet("/api/data/merge-status/{jobId}", (string jobId) =>
        {
            return _mergeJobs.TryGetValue(jobId, out var state)
                ? Results.Ok(state)
                : Results.NotFound(new { error = "MERGE_JOB_NOT_FOUND", jobId });
        })
        .WithName("MergeStatus");

        // ---------- POST /api/data/reset-backtests ----------
        // Stub: spec calls usp_SoftResetBacktests stored proc. With no proc
        // defined yet, we delete via EF and return counts.
        app.MapPost("/api/data/reset-backtests", async (
            QualMaggieDbContext db, ILogger<Program> log, CancellationToken ct) =>
        {
            return await UnderMutex("SoftReset", ct, async () =>
            {
                var trades      = await db.Trades.Where(t => t.BacktestRunId != null).ExecuteDeleteAsync(ct);
                var positions   = await db.OpenPositions.Where(p => p.BacktestRunId != null).ExecuteDeleteAsync(ct);
                var blacklist   = await db.Blacklist.Where(b => b.BacktestRunId != null).ExecuteDeleteAsync(ct);
                var snapshots   = await db.PortfolioSnapshots.Where(s => s.BacktestRunId != null).ExecuteDeleteAsync(ct);
                var reports     = await db.PerformanceReports.Where(r => r.BacktestRunId != null).ExecuteDeleteAsync(ct);
                var runs        = await db.BacktestRuns.ExecuteDeleteAsync(ct);

                log.LogInformation(
                    "Soft reset: runs:{R} trades:{T} positions:{P} blacklist:{B} snapshots:{S} reports:{Rep}",
                    runs, trades, positions, blacklist, snapshots, reports);

                return Results.Ok(new {
                    deleted = new { runs, trades, positions, blacklist, snapshots, reports }
                });
            });
        })
        .WithName("ResetBacktests");

        // ---------- POST /api/data/hard-reset ----------
        // Spec calls usp_HardReset with confirmation. Stub via EF for now.
        app.MapPost("/api/data/hard-reset", async (
            HardResetRequest req,
            QualMaggieDbContext db,
            ILogger<Program> log,
            CancellationToken ct) =>
        {
            return await UnderMutex("HardReset", ct, async () =>
            {
                if (req.Confirmation != "CONFIRM")
                {
                    return Results.BadRequest(new {
                        error = "CONFIRMATION_REQUIRED",
                        message = "confirmation field must be the literal string 'CONFIRM'."
                    });
                }

                // Order matters - clear children before parents
                await db.Trades.ExecuteDeleteAsync(ct);
                await db.OpenPositions.ExecuteDeleteAsync(ct);
                await db.Blacklist.ExecuteDeleteAsync(ct);
                await db.PortfolioSnapshots.ExecuteDeleteAsync(ct);
                await db.PerformanceReports.ExecuteDeleteAsync(ct);
                await db.BacktestRuns.ExecuteDeleteAsync(ct);
                await db.EarningsDates.ExecuteDeleteAsync(ct);
                await db.PriceData.ExecuteDeleteAsync(ct);
                
                // NOTE: Tickers and MacroEventDates are PRESERVED - operator-curated lists.
                log.LogWarning("Hard reset executed");
                return Results.Ok(new { reset = "ok" });
            });
        })
        .WithName("HardReset");
    }

    /// <summary>
    /// Acquire the global op mutex, run the given factory, dispose the lock.
    /// On <see cref="OperationInProgressException"/> returns HTTP 409 with the
    /// in-flight op's name. On any other exception, the lock is still released
    /// (via <c>using</c>) before rethrowing.
    /// </summary>
    private static async Task<IResult> UnderMutex(
        string operationName,
        CancellationToken ct,
        Func<Task<IResult>> factory)
    {
        try
        {
            using var _ = await GlobalOperationLock.AcquireAsync(operationName, ct);
            return await factory();
        }
        catch (OperationInProgressException ex)
        {
            return Results.Conflict(new {
                error = "OPERATION_IN_PROGRESS",
                currentOperation = ex.OperationName,
                startedAt = ex.StartedAt,
                message = ex.Message,
            });
        }
    }

    /// <summary>
    /// In-memory state for a merge job. Stored in <see cref="_mergeJobs"/>
    /// keyed by <c>jobId</c>; reset on server restart.
    /// </summary>
    public sealed record MergeJobState
    {
        public required string Status { get; init; } // Running | Completed | Failed | Cancelled
        public DateTime StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
        public int FilesProcessed { get; init; }
        public int FilesFailed { get; init; }
        public int TotalRowsWritten { get; init; }
        public string? MergedPath { get; init; }
        public string? Error { get; init; }
    }

    /// <summary>
    /// Map SQL Server's single-character <c>backupset.type</c> to a readable
    /// label per <see href="https://learn.microsoft.com/en-us/sql/relational-databases/system-tables/backupset-transact-sql"/>.
    /// </summary>
    private static string MapBackupType(string code) => code switch
    {
        "D" => "Full",
        "I" => "Differential",
        "L" => "Log",
        "F" => "FileOrFilegroup",
        "G" => "DifferentialFileOrFilegroup",
        "P" => "Partial",
        "Q" => "DifferentialPartial",
        _   => "Unknown",
    };

    /// <summary>Internal Dapper row for the backup-status query.</summary>
    private sealed class BackupRow
    {
        public DateTime LastBackup { get; set; }
        public int HoursAgo { get; set; }
        public string BackupType { get; set; } = "";
        public decimal SizeMb { get; set; }
    }
}