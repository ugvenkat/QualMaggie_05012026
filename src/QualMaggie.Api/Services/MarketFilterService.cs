namespace QualMaggie.Api.Services;

/// <summary>
/// "Is the market healthy enough to take new long positions?" Per spec §5.3:
/// the answer is yes iff BOTH of these are true on the market filter ticker
/// (default SPY) at the as-of date:
///   1. <c>close > sma50</c>
///   2. <c>ema10 > ema20</c>
/// 
/// Returns false if any required indicator is null (warm-up incomplete).
/// 
/// This is a tiny pure function. It lives in its own service for clarity and
/// because the scanner injects it; mocking is trivial if a future test needs it.
/// </summary>
public sealed class MarketFilterService
{
    public bool IsMarketHealthy(MarketFilterInput input)
    {
        if (!input.Sma50.HasValue || !input.Ema10.HasValue || !input.Ema20.HasValue)
            return false;

        var aboveSma50 = input.Close > input.Sma50.Value;
        var emaTrendUp = input.Ema10.Value > input.Ema20.Value;

        if (!aboveSma50 || !emaTrendUp)
            return false;
        
        if (input.RequireSma50AboveSma200)
        {
            if (!input.Sma200.HasValue) return false;
            if (input.Sma50.Value <= input.Sma200.Value) return false;
        }

        if (input.RequireEma10SlopeUp)
        {
            if (!input.Ema10Previous.HasValue) return false;
            if (input.Ema10.Value <= input.Ema10Previous.Value) return false;
        }


        return true;
    }
}

public sealed record MarketFilterInput(
    decimal Close,
    decimal? Sma50,
    decimal? Ema10,
    decimal? Ema20,
    decimal? Sma200         = null,
    decimal? Ema10Previous  = null,
    bool RequireSma50AboveSma200 = false,
    bool RequireEma10SlopeUp = false
);