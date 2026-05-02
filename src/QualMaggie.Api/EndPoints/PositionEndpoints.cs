using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data;
using QualMaggie.Api.Models.Mappers;
using QualMaggie.Api.Models.Responses;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// '/api/positions' and '/api/trades' - read-only views over the open
/// positions list and the closed-trades history. Both endpoints support
/// pagination on the history-style queries.
/// </summary>
public static class PositionEndpoints
{
    public static void MapPositionEndpoints(this WebApplication app)
    {
        // ------------------ GET /api/positions ------------------
        // Open LIVE positions, enriched with current price from PriceData and
        // computed unrealized Pnl.
        app.MapGet("/api/positions", async (QualMaggieDbContext db, CancellationToken ct) =>
        {
            var positions = await db.OpenPositions
                .AsNoTracking()
                .Where(p => p.IsLive && p.BacktestRunId == null)
                .OrderBy(p => p.EntryDate)
                .ToListAsync(ct);

            if (positions.Count == 0) return Results.Ok(Array.Empty<OpenPositionResponse>());

            // Latest close per ticker - single grouped query
            var tickerIds = positions.Select(p => p.TickerId).Distinct().ToList();
            var latestPrices = await db.PriceData
                .AsNoTracking()
                .Where(pd => tickerIds.Contains(pd.TickerId))
                .GroupBy(pd => pd.TickerId)
                .Select(g => g
                    .OrderByDescending(pd => pd.TradeDate)
                    .Select(pd => new { pd.TickerId, pd.TradeDate, pd.ClosePrice })
                    .First())
                .ToListAsync(ct);

            var byTicker = latestPrices.ToDictionary(p => p.TickerId);
            var asOfDate = latestPrices.Any()
                ? latestPrices.Max(p => p.TradeDate)
                : DateOnly.FromDateTime(DateTime.UtcNow);

            var dto = positions.Select(p =>
            {
                decimal? currentPrice = byTicker.TryGetValue(p.TickerId, out var lp) ? lp.ClosePrice : null;
                return OpenPositionMapper.ToDto(p, currentPrice, asOfDate);
            }).ToList();

            return Results.Ok(dto);
        })
        .WithName("OpenPositions");

        // ------------------ GET /api/positions/history?limit=&offset= ------------------
        // Closed BACKTEST trades (history of simulated trades, paginated).
        app.MapGet("/api/positions/history", async (
            QualMaggieDbContext db,
            CancellationToken ct,
            int limit = 50,
            int offset = 0) =>
        {
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            var query = db.Trades.AsNoTracking()
                .Where(t => !t.IsLive && t.ExitDate != null)
                .OrderByDescending(t => t.ExitDate)
                .ThenBy(t => t.TradeId);

            var total = await query.CountAsync(ct);
            var rows = await query.Skip(offset).Take(limit).ToListAsync(ct);
            var items = rows.Select(TradeMapper.ToDto).ToList();

            return Results.Ok(new PaginatedTradeResponse(total, limit, offset, items));
        })
        .WithName("PositionHistory");

        // ------------------ GET /api/trades?limit=&offset= ------------------
        // Closed LIVE trades, paginated.
        app.MapGet("/api/trades", async (
            QualMaggieDbContext db,
            CancellationToken ct,
            int limit = 50,
            int offset = 0) =>
        {
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            var query = db.Trades.AsNoTracking()
                .Where(t => t.IsLive && t.ExitDate != null)
                .OrderByDescending(t => t.ExitDate)
                .ThenBy(t => t.TradeId);

            var total = await query.CountAsync(ct);
            var rows = await query.Skip(offset).Take(limit).ToListAsync(ct);
            var items = rows.Select(TradeMapper.ToDto).ToList();

            return Results.Ok(new PaginatedTradeResponse(total, limit, offset, items));
        })
        .WithName("LiveTradesHistory");

        // ------------------ GET /api/trades/{tradeId:int} ------------------
        app.MapGet("/api/trades/{tradeId:int}", async (
            int tradeId, QualMaggieDbContext db, CancellationToken ct) =>
        {
            var trade = await db.Trades.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TradeId == tradeId, ct);

            return trade is null
                ? Results.NotFound(new { error = "TRADE_NOT_FOUND", tradeId })
                : Results.Ok(TradeMapper.ToDto(trade));
        })
        .WithName("TradeGet");
    }

    private static int NormalizeLimit(int limit) =>
        limit <= 0 ? 50 : (limit > 500 ? 500 : limit);

    private static int NormalizeOffset(int offset) => offset < 0 ? 0 : offset;
}