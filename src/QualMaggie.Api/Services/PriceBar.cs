namespace QualMaggie.Api.Services;

/// <summary>
/// One row of price + indicator data, as the scanner consumes it.
/// 
/// <para>
/// This is a flat POCO mirroring the subset of <c>PriceData</c> columns the
/// scanner needs. It exists separately from the EF entity so:
///  - The backtester can pre-load and pass these in without hauling EF
///    change-tracking proxies around.
///  - Tests can construct synthetic bars without touching the DB.
/// </para>
/// 
/// <para>
/// Indicator columns are nullable to represent the warm-up period - in
/// live scanning, the universe-eligibility filter rejects any ticker whose
/// latest bar has nulls (with reason <c>WarmupIncomplete</c>).
/// </para>
/// </summary>
public sealed record PriceBar(
    DateOnly TradeDate,
    decimal OpenPrice,
    decimal HighPrice,
    decimal LowPrice,
    decimal ClosePrice,
    long Volume,
    decimal? VolumeMa20,
    decimal? Sma50,
    decimal? Sma200,
    decimal? Ema10,
    decimal? Ema20,
    decimal? AtrPct,
    decimal? Adr,
    decimal? RsScore,
    decimal? Gain1mPct = null,
    decimal? Gain3mPct = null,
    decimal? Gain6mPct = null);