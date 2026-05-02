namespace QualMaggie.Api.Services;

/// <summary>
/// Warm-up eligibility gate per spec §14. A ticker is eligible for scanning
/// only when its latest bar has every required indicator populated. During
/// the SMA200/EMA20/etc. warm-up window, indicators are null — those tickers
/// are excluded from the scan with reason <c>WarmupIncomplete</c>.
/// 
/// <para>
/// This makes warm-up exclusions visible to the operator. Without it, the
/// effective universe silently shrinks during early backtest periods.
/// </para>
/// </summary>
public static class UniverseEligibilityFilter
{
    public const string WarmupIncomplete = "WarmupIncomplete";

    /// <summary>
    /// Returns true if all required indicators on the latest bar are non-null.
    /// Sets <paramref name="reason"/> to a non-null string when ineligible.
    /// </summary>
    public static bool IsEligible(PriceBar latest, out string? reason)
    {
        if (latest.Sma50     is null ||
            latest.Sma200    is null ||
            latest.Ema10     is null ||
            latest.Ema20     is null ||
            latest.Adr       is null ||
            latest.AtrPct    is null ||
            latest.RsScore   is null ||
            latest.VolumeMa20 is null)
        {
            reason = WarmupIncomplete;
            return false;
        }

        reason = null;
        return true;
    }
}