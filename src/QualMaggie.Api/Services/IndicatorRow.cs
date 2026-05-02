namespace QualMaggie.Api.Services;

/// <summary>
/// One row of computed indicators ready for bulk UPDATE via Dapper.
/// Property names MUST match the @parameter names in the UPDATE SQL exactly.
/// 
/// Mutable POCO (not record) because Dapper can populate it via property
/// setters and the per-row construction is allocation-sensitive in batches
/// of thousands.
/// </summary>
public sealed class IndicatorRow
{
    public long PriceDataId { get; set; }
    public decimal? Sma50 { get; set; }
    public decimal? Sma200 { get; set; }
    public decimal? Ema10 { get; set; }
    public decimal? Ema20 { get; set; }
    public decimal? AtrPct { get; set; }
    public decimal? Adr { get; set; }
    public decimal? RsScore { get; set; }
    public decimal? VolumeMa20 { get; set; }
    public decimal? Gain1mPct { get; set; }
    public decimal? Gain3mPct { get; set; }
    public decimal? Gain6mPct { get; set; }


}