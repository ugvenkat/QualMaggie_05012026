namespace QualMaggie.Api.Services;

/// <summary>
/// Pure performance-metrics computation for a finished backtest. Stateless,
/// static, fully unit-testable without a DB.
/// 
/// <para>
/// All inputs and outputs are <c>decimal</c> EXCEPT for the Sharpe ratio
/// computation, which crosses into <c>double</c> for <see cref="Math.Sqrt"/>
/// (no decimal overload exists). Per spec Critical Decimal Rule exception #1,
/// the result is cast back to decimal at storage. The "no double" rule is
/// about persistence, not about computation.
/// </para>
/// 
/// <para>
/// Storage caveats:
///  - <c>ProfitFactor</c> is capped at <see cref="ProfitFactorCap"/> before
///    storage (DECIMAL(8,4) overflow protection).
///  - <c>WinRate</c> is stored as 0-1 ratio (DECIMAL(6,4)).
///  - <c>AvgWinPct</c> / <c>AvgLossPct</c> are stored as 0-1 ratios
///    (mean of <c>Trade.PnLPct</c> which is <c>pnl / total_cost</c>).
///    <c>AvgLossPct</c> is signed (negative). The mapper multiplies by 100
///    at the API boundary per spec §19.4.
///  - <c>MaxDrawdownPct</c> is stored as 0-1 ratio per existing schema.
///  - <c>TotalReturnPct</c> is stored as 0-1 ratio per spec §19.4.
/// </para>
/// </summary>
public static class PerformanceReportCalculator
{
    /// <summary>
    /// Maximum stored value for <see cref="PerformanceMetrics.ProfitFactor"/>.
    /// Larger values are capped to prevent DECIMAL(8,4) overflow.
    /// </summary>
    public const decimal ProfitFactorCap = 9999.9999m;

    /// <summary>Trading days per year - Sharpe annualization factor.</summary>
    public const int TradingDaysPerYear = 252;

    /// <summary>
    /// Compute every metric needed to populate a <c>PerformanceReport</c>
    /// row. Produces zeros for any metric that's undefined on the inputs
    /// (e.g., zero trades -> win rate = 0, no losses -> profit factor = 0).
    /// </summary>
    /// <param name="closedTrades">All <c>Trade</c> rows with non-null
    /// <c>ExitDate</c> AND non-null <c>PnL</c> for this run. Pre-filter
    /// - this calculator does NOT validate.</param>
    /// <param name="snapshotTotalValues">Snapshot totalValue values, ordered
    /// chronologically. Used for drawdown + Sharpe.</param>
    /// <param name="initialCapital">Starting cash; denominator for
    /// <c>TotalReturnPct</c>.</param>
    /// <param name="finalCapital">Closing cash + open-position market value
    /// at end of backtest.</param>
    public static PerformanceMetrics Compute(
        IReadOnlyList<TradeOutcome> closedTrades,
        IReadOnlyList<decimal> snapshotTotalValues,
        decimal initialCapital,
        decimal finalCapital)
    {
        // ---------- Trade-based metrics ----------
        int total = closedTrades.Count;
        int wins = 0, losses = 0;
        decimal sumWinPct = 0m, sumLossPct = 0m;    // signed
        decimal sumWins = 0m, sumLosses = 0m;      // sumLosses kept negative

        for (int i = 0; i < closedTrades.Count; i++)
        {
            var t = closedTrades[i];
            if (t.PnL > 0m)
            {
                wins++;
                sumWinPct += t.PnLPct;
                sumWins += t.PnL;
            }
            else
            {
                losses++;
                sumLossPct += t.PnLPct;     // negative - kept as-is
                sumLosses += t.PnL;        // negative - kept as-is
            }
        }

        decimal winRate     = total > 0 ? (decimal)wins / total : 0m;
        decimal avgWinPct   = wins > 0 ? sumWinPct / wins   : 0m;
        decimal avgLossPct  = losses > 0 ? sumLossPct / losses : 0m;

        // Profit factor: wins / |losses|. Capped on the way out so DECIMAL(8,4) survives.
        decimal profitFactor;
        if (losses == 0 || sumLosses == 0m)
        {
            profitFactor = 0m;      // Python parity: undefined -> 0
        }
        else
        {
            profitFactor = sumWins / Math.Abs(sumLosses);
            if (profitFactor > ProfitFactorCap) profitFactor = ProfitFactorCap;
        }

        // ---------- Snapshot-based metrics ----------
        decimal maxDrawdownPct = ComputeMaxDrawdown(snapshotTotalValues);
        decimal? sharpeRatio = ComputeSharpe(snapshotTotalValues);

        // ---------- Capital metrics ----------
        decimal totalReturnPct = initialCapital > 0m
            ? (finalCapital - initialCapital) / initialCapital
            : 0m;

        return new PerformanceMetrics(
            TotalTrades:     total,
            WinningTrades:   wins,
            LosingTrades:    losses,
            WinRate:         Math.Round(winRate, 4),
            AvgWinPct:       Math.Round(avgWinPct, 4),
            AvgLossPct:      Math.Round(avgLossPct, 4),
            ProfitFactor:    Math.Round(profitFactor, 4),
            MaxDrawdownPct:  Math.Round(maxDrawdownPct, 4),
            SharpeRatio:     sharpeRatio.HasValue ? Math.Round(sharpeRatio.Value, 4) : null,
            TotalReturnPct:  Math.Round(totalReturnPct, 4));
    }

    /// <summary>
    /// Maximum peak-to-trough drawdown across the snapshot series. Returns
    /// 0 for series with no decline (or fewer than 2 points). Output is a
    /// 0-1 ratio (e.g. 0.15 = 15% drawdown).
    /// </summary>
    public static decimal ComputeMaxDrawdown(IReadOnlyList<decimal> values)
    {
        if (values.Count < 2) return 0m;

        decimal peak = values[0];
        decimal maxDd = 0m;
        for (int i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (v > peak) peak = v;
            if (peak > 0m)
            {
                var dd = (peak - v) / peak;
                if (dd > maxDd) maxDd = dd;
            }
        }
        return maxDd;
    }

    /// <summary>
    /// Sharpe ratio = mean(dailyReturns) / stddev(dailyReturns) * sqrt(252).
    /// 
    /// <para>
    /// Returns null when the series is too short (&lt; 2 values) or when the
    /// daily-returns sample has zero variance - both produce undefined ratios.
    /// </para>
    /// 
    /// <para>
    /// Implementation note: this is the ONE place in the C# port that crosses
    /// into <c>double</c> arithmetic. <see cref="Math.Sqrt"/> has no decimal
    /// overload. Per spec Critical Decimal Rule exception #1, the cast to
    /// <c>double</c> happens at the call site and the final value is cast
    /// back to <c>decimal</c> for storage.
    /// </para>
    /// </summary>
    public static decimal? ComputeSharpe(IReadOnlyList<decimal> values)
    {
        if (values.Count < 2) return null;

        // Daily returns: r[i] = (v[i+1] - v[i]) / v[i]
        int n = values.Count - 1;
        var returns = new double[n];
        for (int i = 0; i < n; i++)
        {
            var prev = values[i];
            if (prev == 0m) return null;    // can't compute return from zero base
            returns[i] = (double)((values[i + 1] - prev) / prev);
        }

        // Mean
        double mean = 0;
        for (int i = 0; i < n; i++) mean += returns[i];
        mean /= n;

        // Sample stddev (ddof=1 to match Python's np.std(..., ddof=1))
        if (n < 2) return null;
        double sumSq = 0;
        for (int i = 0; i < n; i++)
        {
            var d = returns[i] - mean;
            sumSq += d * d;
        }
        double variance = sumSq / (n - 1);
        double stddev = Math.Sqrt(variance);

        if (stddev <= 0) return null;

        // double here is OK - Math.Sqrt has no decimal overload.
        // Cast back to decimal at the storage boundary.
        var sharpe = mean / stddev * Math.Sqrt(TradingDaysPerYear);
        if (double.IsNaN(sharpe) || double.IsInfinity(sharpe)) return null;
        return (decimal)sharpe;
    }
}

/// <summary>
/// Trade outcome for performance-metrics input. Just the two fields the
/// calculator actually reads - keeps the calculator decoupled from the
/// EF entity.
/// </summary>
public sealed record TradeOutcome(decimal PnL, decimal PnLPct);

/// <summary>Computed metrics ready to populate a <c>PerformanceReport</c> row.</summary>
public sealed record PerformanceMetrics(
    int TotalTrades,
    int WinningTrades,
    int LosingTrades,
    decimal WinRate,
    decimal AvgWinPct,
    decimal AvgLossPct,
    decimal ProfitFactor,
    decimal MaxDrawdownPct,
    decimal? SharpeRatio,
    decimal TotalReturnPct);