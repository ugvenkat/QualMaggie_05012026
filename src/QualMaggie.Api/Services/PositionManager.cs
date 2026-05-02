using QualMaggie.Api.Configuration;

namespace QualMaggie.Api.Services;

/// <summary>
/// Pure static class for position-related calculations. No DB, no DI, no async.
/// 
/// SEPARATION RATIONALE: this is split out from any DB-aware "position update
/// service" so 100% of position math is unit-testable. Higher layers handle the
/// "load OpenPosition entity, mutate, save" plumbing.
/// 
/// All methods take settings as a parameter rather than capturing them - this
/// makes per-test parameterization trivial and avoids hidden dependencies.
/// 
/// All financial calculations are <c>decimal</c>. Prices round to 4dp using
/// <see cref="MidpointRounding.AwayFromZero"/> (standard arithmetic rounding,
/// NOT banker's rounding, so $123.45 stays $123.45 and never bankers-rounds
/// to $123.44).
/// </summary>
public static class PositionManager
{
    // ---------- Constants ----------

    private const int PriceDecimals = 4;
    private const MidpointRounding RoundingMode = MidpointRounding.AwayFromZero;

    // ---------- Stop loss ----------

    /// <summary>
    /// Compute the initial stop price below the entry. The greater of two distances:
    ///  - <c>adr * StoplossAdrMultiplier</c> (volatility-aware), or
    ///  - <c>entryPrice * MinStopPct/100</c> (percentage floor).
    /// 
    /// If <c>MinStopPct = 0</c>, only the ADR distance applies.
    /// 
    /// Per spec §5.5: configuration validation ensures we never get the
    /// pathological "all multipliers zero" state at runtime - startup refuses
    /// to start with such config. So no defensive 5% fallback here.
    /// </summary>
    public static decimal CalculateInitialStop(decimal entryPrice, decimal adr, TradingSettings settings)
    {
        var adrDistance = adr * settings.StopLossAdrMultiplier;
        var pctDistance = settings.MinStopPct > 0m
            ? entryPrice * (settings.MinStopPct / 100m)
            : 0m;

        var distance = Math.Max(adrDistance, pctDistance);
        return Math.Round(entryPrice - distance, PriceDecimals, RoundingMode);
    }

    // ---------- Position sizing ----------

    /// <summary>
    /// Compute the share count for a new position, respecting both:
    ///  - the per-trade risk budget: shares * (entryPrice - stopLoss) <= portfolio * RiskPerTrade/100, and
    ///  - the deployable-capital budget: shares * entryPrice <= portfolio * MaxCapitalDeployedPct/100 - alreadyDeployed.
    /// 
    /// Returns 0 when:
    ///  - <paramref name="stopLoss"/> >= <paramref name="entryPrice"/> (defensive - would imply infinite shares),
    ///  - <paramref name="entryPrice"/> <= 0 (defensive - division-by-zero / negative price),
    ///  - <paramref name="portfolioValue"/> <= 0,
    ///  - the deployable budget is already fully used (capping returns 0).
    /// </summary>
    public static int CalculatePositionSize(
        decimal entryPrice,
        decimal stopLoss,
        decimal portfolioValue,
        decimal alreadyDeployed,
        TradingSettings settings)
    {
        if (stopLoss >= entryPrice) return 0;
        if (entryPrice <= 0m) return 0;
        if (portfolioValue <= 0m) return 0;

        var riskPerShare = entryPrice - stopLoss;
        var riskDollars = portfolioValue * (settings.RiskPerTrade / 100m);
        var sharesByRisk = (int)Math.Floor(riskDollars / riskPerShare);

        var maxDeployable = portfolioValue * (settings.MaxCapitalDeployedPct / 100m) - alreadyDeployed;
        var sharesByCapital = (int)Math.Floor(maxDeployable / entryPrice);

        return Math.Max(0, Math.Min(sharesByRisk, sharesByCapital));
    }

    // ---------- Open-position checks ----------

    /// <summary>
    /// Check all four <c>CanOpenPosition</c> rules. Returns a structured result
    /// with the list of failed-rule names so the operator dashboard can display
    /// "blocked because: max-positions, sector-cap" or similar.
    /// 
    /// Per spec §5.5:
    ///  1. <c>openPositionCount < MaxOpenPositions</c>
    ///  2. <c>sectorPositionCount < MaxPositionsPerSector</c>
    ///  3. <c>currentDeployed + newCost <= portfolioValue * MaxCapitalDeployedPct/100</c>
    ///  4. <c>(shares * entryPrice) <= portfolioValue * MaxPositionPct/100</c> - per-position cap (NEW in C# port)
    /// 
    /// Returns Allowed=true only if ALL four pass.
    /// </summary>
    public static CanOpenPositionResult CanOpenPosition(
        int openPositionCount,
        int sectorPositionCount,
        decimal currentDeployed,
        int shares,
        decimal entryPrice,
        decimal portfolioValue,
        TradingSettings settings)
    {
        var failed = new List<string>();
        var newCost = shares * entryPrice;

        if (!(openPositionCount < settings.MaxOpenPositions))
            failed.Add("MaxOpenPositions");

        if (!(sectorPositionCount < settings.MaxPositionsPerSector))
            failed.Add("MaxPositionsPerSector");

        var capitalCap = portfolioValue * (settings.MaxCapitalDeployedPct / 100m);
        if (!(currentDeployed + newCost <= capitalCap))
            failed.Add("MaxCapitalDeployed");

        // Bug #9 from Python: no per-position cap. Now enforced.
        var positionCap = portfolioValue * (settings.MaxPositionPct / 100m);
        if (!(newCost <= positionCap))
            failed.Add("MaxPositionPct");

        return new CanOpenPositionResult(failed.Count == 0, failed);
    }

    // ---------- Partial exit (with breakeven stop fix) ----------

    /// <summary>
    /// Compute partial exit details: shares to sell and the new stop price.
    /// 
    /// Sells <c>floor(currentShares * PartialExitFraction)</c> shares.
    /// 
    /// FIX FROM PYTHON (Bug #2): after partial exit, raise the stop to
    /// breakeven if it's still below entry. This locks in no-loss on the
    /// remaining position. Python silently lacked this step.
    /// 
    /// Returns SharesToSell=0 when the calculation rounds down to zero
    /// (e.g., currentShares=1 with fraction=0.5 -> floor(0.5)=0). In that case
    /// the caller should NOT execute a partial exit - there's nothing to sell.
    /// </summary>
    public static PartialExitResult CalculatePartialExit(
        int currentShares,
        decimal entryPrice,
        decimal currentStop,
        TradingSettings settings)
    {
        if (currentShares <= 0)
            return new PartialExitResult(SharesToSell: 0, NewStop: currentStop);

        var sharesToSell = (int)Math.Floor(currentShares * settings.PartialExitFraction);
        if (sharesToSell < 0) sharesToSell = 0;
        if (sharesToSell > currentShares) sharesToSell = currentShares;

        // Breakeven stop: never lower the stop, but raise to entryPrice if below.
        var newStop = Math.Max(currentStop, entryPrice);
        newStop = Math.Round(newStop, PriceDecimals, RoundingMode);

        return new PartialExitResult(sharesToSell, newStop);
    }

    // ---------- Trailing stop ----------

    /// <summary>
    /// Update the trailing stop. Stops only move UP - never down.
    /// <c>newStop = max(currentStop, trailingValue)</c>, rounded to 4dp.
    /// </summary>
    public static decimal UpdateTrailingStop(decimal currentStop, decimal trailingValue)
    {
        var raw = Math.Max(currentStop, trailingValue);
        return Math.Round(raw, PriceDecimals, RoundingMode);
    }

    // ---------- Exit conditions ----------

    /// <summary>
    /// Apply exit rules in priority order:
    ///  1. Stop hit (<c>close <= currentStop</c>) -> "StopLoss"
    ///  2. Trailing-stop hit AFTER partial exit (<c>close < trailEma</c>) -> "TrailStop"
    ///  3. Tiered MaxHold: huge winners (>MaxHoldBypassPct) skip MaxHold;
    ///     modest winners (>MaxHoldExtendPct) use MaxHoldExtendedDays;
    ///     everything else uses MaxHoldDays
    /// 
    /// Returns null when no exit condition triggers.
    /// </summary>
    public static string? CheckExitConditions(
        decimal close,
        decimal currentStop,
        decimal entryPrice,
        decimal? trailEma,
        bool partialExitTaken,
        int daysHeld,
        TradingSettings settings)
    {
        // 1. Stop hit
        if (close < currentStop)
            return "StopLoss";

        // 2. Trailing-stop hit (only after partial exit)
        if (partialExitTaken && trailEma.HasValue && close < trailEma.Value)
            return "TrailStop";

        // 3. Tiered MaxHold
        if (entryPrice > 0m)
        {
            var unrealizedPct = (close - entryPrice) / entryPrice * 100m;

            if (unrealizedPct >= settings.MaxHoldBypassPct)
                return null;    // huge winner - skip MaxHold entirely

            if (unrealizedPct >= settings.MaxHoldExtendPct)
                return daysHeld >= settings.MaxHoldExtendedDays ? "MaxHold" : null;

            return daysHeld >= settings.MaxHoldDays ? "MaxHold" : null;
        }

        return null;
    }

    // ---------- PnL calculation (pure math part of ClosePosition) ----------

    /// <summary>
    /// Compute realized PnL and PnL percentage for a closed position.
    /// 
    /// Inputs allow for an optional partial exit - if no partial happened,
    /// pass <paramref name="partialShares"/>=0 and any value for partialPrice.
    /// 
    /// Returns:
    ///   PnL = partialProceeds + exitProceeds - totalCost  (dollar amount, 2dp)
    ///   PnLPct = PnL / totalCost                         (ratio 0-1, 6dp; per spec §19.4)
    /// 
    /// Returns (0, 0) on degenerate inputs (e.g., totalShares=0).
    /// </summary>
    public static ClosePositionResult ComputePnL(
        int totalShares,
        decimal entryPrice,
        int partialShares,
        decimal partialPrice,
        decimal exitPrice)
    {
        if (totalShares <= 0 || entryPrice <= 0m)
            return new ClosePositionResult(0m, 0m);

        if (partialShares < 0) partialShares = 0;
        if (partialShares > totalShares) partialShares = totalShares;

        var remainingShares = totalShares - partialShares;
        var partialProceeds = partialShares * partialPrice;
        var exitProceeds = remainingShares * exitPrice;
        var totalCost = totalShares * entryPrice;
        var pnl = partialProceeds + exitProceeds - totalCost;
        var pnlPct = pnl / totalCost;    // 0-1 ratio for storage; API converts to 0-100

        return new ClosePositionResult(
            PnL: Math.Round(pnl, 2, RoundingMode),
            PnLPct: Math.Round(pnlPct, 6, RoundingMode)
        );
    }
}

// ---------- Result records ----------

public sealed record CanOpenPositionResult(bool Allowed, IReadOnlyList<string> FailedRules);

public sealed record PartialExitResult(int SharesToSell, decimal NewStop);

public sealed record ClosePositionResult(decimal PnL, decimal PnLPct);