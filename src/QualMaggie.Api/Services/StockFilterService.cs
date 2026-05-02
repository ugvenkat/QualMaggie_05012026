using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Services;

/// <summary>
/// Per-ticker filter rules applied during scanning. Each rule is a separate
/// boolean check; failed rules are accumulated into the result so the operator
/// can see *why* a ticker was rejected.
/// 
/// Per spec §5.2: nine filters total. Filter 5 (close > sma50) is gated by
/// <c>EnableSma50Filter</c> (default false - see Section 14.2).
/// 
/// EPS and institutional ownership filters are placeholders today: the Tickers
/// schema doesn't carry that data yet. The rules return PASS when the value is
/// null, with a TODO comment per spec.
/// </summary>
public sealed class StockFilterService
{
    private readonly IOptionsMonitor<TradingSettings> _settings;

    public StockFilterService(IOptionsMonitor<TradingSettings> settings)
    {
        _settings = settings;
    }

    /// <summary>Apply all enabled filters to a ticker's latest snapshot of indicators.</summary>
    public StockFilterResult ApplyFilters(StockFilterInput input)
    {
        var s = _settings.CurrentValue;
        var failed = new List<string>();

        // 1. Minimum price
        if (!(input.Close > s.MinStockPrice))
            failed.Add("MinPrice");

        // 2. Average volume
        if (!input.VolumeMa20.HasValue || !(input.VolumeMa20.Value >= s.MinAvgVolume))
            failed.Add("MinVolume");

        // 3. ATR% in range
        if (!input.AtrPct.HasValue ||
            !(input.AtrPct.Value >= s.MinAtrPct && input.AtrPct.Value <= s.MaxAtrPct))
            failed.Add("AtrPctRange");

        // 4. Above SMA200
        if (!input.Sma200.HasValue || !(input.Close > input.Sma200.Value))
            failed.Add("BelowSma200");

        // 5. Above SMA50 (NEW in C# port - gated by config flag, off by default)
        if (s.EnableSma50Filter)
        {
            if (!input.Sma50.HasValue || !(input.Close > input.Sma50.Value))
                failed.Add("BelowSma50");
        }

        // 6. RS score above market
        if (!input.RsScore.HasValue || !(input.RsScore.Value > 1.0m))
            failed.Add("RsBelow1");

        // 7. Index membership
        if (!IsAcceptedIndex(input.IndexMembership))
            failed.Add("IndexMembership");

        // 8. EPS positive (TODO: requires fundamentals data source)
        if (input.Eps.HasValue && !(input.Eps.Value > 0m))
            failed.Add("EpsNotPositive");
        // else: pass when null - fundamentals data not yet available

        // 9. Institutional ownership minimum (TODO: requires fundamentals data source)
        if (input.InstitutionalOwnershipPct.HasValue &&
            !(input.InstitutionalOwnershipPct.Value >= s.MinInstitutionalOwnershipPct))
            failed.Add("InstOwnershipBelow");
        // else: pass when null - fundamentals data not yet available

        return new StockFilterResult(failed.Count == 0, failed);
    }

    private static bool IsAcceptedIndex(string? indexMembership) =>
        indexMembership is "SP500" or "Nasdaq100" or "Both";
}

/// <summary>
/// Input bundle for stock filtering. All indicator values are nullable because
/// during the indicator warm-up period they may not yet exist. The filter
/// service treats null as "fail this rule" for required indicators (price,
/// volume, ATR, SMA200, RS) and as "pass" only for fundamentals data (EPS,
/// institutional ownership) which we don't yet collect.
/// </summary>
public sealed record StockFilterInput(
    decimal Close,
    decimal? VolumeMa20,
    decimal? AtrPct,
    decimal? Sma50,
    decimal? Sma200,
    decimal? RsScore,
    string? IndexMembership,
    decimal? Eps,
    decimal? InstitutionalOwnershipPct
);

public sealed record StockFilterResult(bool Passed, IReadOnlyList<string> FailedFilters);