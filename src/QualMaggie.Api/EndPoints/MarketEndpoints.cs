using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Data;
using QualMaggie.Api.Models.Responses;
using QualMaggie.Api.Services;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// /api/market/status - current market filter snapshot. Pulls the latest
/// PriceData row for the configured market-filter ticker (default SPY) and
/// computes the four boolean health flags using
/// <see cref="MarketFilterService"/>.
/// </summary>
public static class MarketEndpoints
{
    public static void MapMarketEndpoints(this WebApplication app)
    {
        app.MapGet("/api/market/status", async (
            QualMaggieDbContext db,
            MarketFilterService marketFilter,
            IOptionsMonitor<TradingSettings> settingsMonitor) =>
        {
            var settings = settingsMonitor.CurrentValue;
            var symbol = settings.MarketFilterTicker.ToUpperInvariant();

            var rows = await db.PriceData
                .AsNoTracking()
                .Join(db.Tickers, p => p.TickerId, t => t.TickerId, (p, t) => new { p, t })
                .Where(x => x.t.Symbol == symbol)
                .OrderByDescending(x => x.p.TradeDate)
                .Select(x => new
                {
                    x.p.TradeDate,
                    x.p.ClosePrice,
                    x.p.Sma50,
                    x.p.Sma200,
                    x.p.Ema10,
                    x.p.Ema20,
                })
                .Take(2)
                .ToListAsync();

            var latest = rows.FirstOrDefault();
            var previous = rows.Count > 1 ? rows[1] : null;

            if (latest is null)
            {
                return Results.NotFound(new
                {
                    error = "MARKET_TICKER_NO_DATA",
                    message = $"No PriceData rows for market filter ticker '{symbol}'."
                });
            }

            var input = new MarketFilterInput(
                Close:                      latest.ClosePrice, 
                Sma50:                      latest.Sma50, 
                Ema10:                      latest.Ema10, 
                Ema20:                      latest.Ema20,
                Sma200:                     latest.Sma200,
                Ema10Previous:              previous?.Ema10,
                RequireSma50AboveSma200:    settings.RequireSma50AboveSma200,
                RequireEma10SlopeUp:        settings.RequireEma10SlopeUp);
            
            var healthy = marketFilter.IsMarketHealthy(input);

            var response = new MarketStatusResponse(
                AsOfDate:           latest.TradeDate,
                MarketFilterTicker: symbol,
                Close:              latest.ClosePrice,
                Sma50:              latest.Sma50,
                Ema10:              latest.Ema10,
                Ema20:              latest.Ema20,
                IsHealthy:          healthy,
                CloseAboveSma50:    latest.Sma50.HasValue && latest.ClosePrice > latest.Sma50.Value,
                Ema10AboveEma20:    latest.Ema10.HasValue && latest.Ema20.HasValue 
                                    && latest.Ema10.Value > latest.Ema20.Value
            );

            return Results.Ok(response);
        })
        .WithName("MarketStatus")
        .WithSummary("Current market filter status - drives the global Healthy/Unhealthy flag.");
    }
}