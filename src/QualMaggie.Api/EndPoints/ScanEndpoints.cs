using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data;
using QualMaggie.Api.Models.Requests;
using QualMaggie.Api.Services;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// /api/scan/* - daily scanner endpoints. Read-only and not under the
/// global operation mutex (scanner reads from PriceData; doesn't mutate).
/// Returns the spec §7 ScanResultResponse JSON shape.
/// </summary>
public static class ScanEndpoints
{
    public static void MapScanEndpoints(this WebApplication app)
    {
        // POST /api/scan/run - body optional, can scope to a date
        app.MapPost("/api/scan/run", async (
            ScanRequest? req,
            ScannerService scanner,
            FundamentalsUpdaterService fundamentalsLoader,
            QualMaggieDbContext db,
            CancellationToken ct) =>
        {
            var asOfDate = await ResolveAsOfDate(req?.AsOfDate, db, ct);
            if (asOfDate == null)
            {
                return Results.NotFound(new
                {
                    error = "NO_PRICE_DATA",
                    message = "Cannot run scan - PriceData table is empty."
                });
            }

            var macroEvents = await db.MacroEventDates
                .OrderBy(m => m.EventDate)
                .Select(m => m.EventDate)
                .ToListAsync(ct);

            // Earnings is loaded separately by the EarningsUpdaterService so
            // the scanner can see EarningsDataMissing tickers correctly.
            var earnings = await LoadEarningsBySymbolAsync(db, ct);

            var fundamentals = await fundamentalsLoader.LoadFundamentalsByTickerIdAsync(ct);

            var response = await scanner.ScanDailyAsync(
                asOfDate.Value,
                macroEventDates: macroEvents,
                earningsBySymbol: earnings,
                fundamentalsByTickerId: fundamentals,
                ct: ct);

            return Results.Ok(response);
        })
        .WithName("ScanRun")
        .WithSummary("Run the daily scan and return ranked candidates.");

        // GET /api/scan/latest - same payload, no body
        app.MapGet("/api/scan/latest", async (
            ScannerService scanner,
            FundamentalsUpdaterService fundamentalsLoader,
            QualMaggieDbContext db,
            CancellationToken ct) =>
        {
            var asOfDate = await ResolveAsOfDate(null, db, ct);
            if (asOfDate == null)
                return Results.NotFound(new { error = "NO_PRICE_DATA" });

            var macroEvents = await db.MacroEventDates
                .OrderBy(m => m.EventDate)
                .Select(m => m.EventDate)
                .ToListAsync(ct);

            var earnings = await LoadEarningsBySymbolAsync(db, ct);
            var fundamentals = await fundamentalsLoader.LoadFundamentalsByTickerIdAsync(ct);

            var response = await scanner.ScanDailyAsync(
                asOfDate.Value,
                macroEventDates: macroEvents,
                earningsBySymbol: earnings,
                fundamentalsByTickerId: fundamentals,
                ct: ct);

            return Results.Ok(response);
        })
        .WithName("ScanLatest")
        .WithSummary("Same as POST /api/scan/run with no body - returns latest scan results.");
    }

    /// <summary>
    /// Resolve the as-of date: explicit value if passed, otherwise the most
    /// recent <c>PriceData.TradeDate</c>, Returns null when no data exists.
    /// </summary>
    private static async Task<DateOnly?> ResolveAsOfDate(
        DateOnly? requested, QualMaggieDbContext db, CancellationToken ct)
    {
        if (requested.HasValue) return requested;

        var latest = await db.PriceData
            .OrderByDescending(p => p.TradeDate)
            .Select(p => (DateOnly?)p.TradeDate)
            .FirstOrDefaultAsync(ct);

        return latest;
    }

    /// <summary>
    /// Build the symbol -> list-of-earnings-dates map directly from the DB.
    /// Mirrors <c>EarningsUpdaterService.LoadEarningsBySymbolAsync</c> but uses
    /// the EF context directly so this endpoint stays simple.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<DateOnly>>>
        LoadEarningsBySymbolAsync(QualMaggieDbContext db, CancellationToken ct)
    {
        // EarningsDate stores Symbol directly (not a TickerID FK) and the date
        // property is named 'Date' (column maps to 'EarningsDate'). Read those
        // columns straight, then group by symbol in memory.
        var rows = await db.EarningsDates
            .AsNoTracking()
            .Select(e => new { e.Symbol, e.Date })
            .OrderBy(x => x.Symbol).ThenBy(x => x.Date)
            .ToListAsync(ct);

        var result = new Dictionary<string, IReadOnlyList<DateOnly>>(StringComparer.Ordinal);
        foreach (var grp in rows.GroupBy(r => r.Symbol, StringComparer.Ordinal))
        {
            result[grp.Key] = grp.Select(r => r.Date).ToList();
        }

        return result;
    }
}