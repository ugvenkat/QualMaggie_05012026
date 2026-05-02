using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Models.Responses;

namespace QualMaggie.Api.Models.Mappers;

/// <summary>
/// Entity -> API DTO converter for <see cref="PerformanceReport"/>. This
/// mapper is the ONLY place that knows about the spec §19.4 "0-1 in DB,
/// 0-100 in API" distinction. Endpoints call <see cref="ToDto"/>; the
/// mapper does the math; the DTO holds the API-facing percentage values.
/// 
/// <para>
/// Storage facts (verified against <see cref="QualMaggie.Api.Services.PerformanceReportCalculator"/>)
/// <list type="bullet">
/// <item><c>WinRate</c>: 0-1 ratio (<c>wins / total</c>).</item>
/// <item><c>AvgWinPct</c>: 0-1 ratio. The Calculator computes it as the mean
/// of <see cref="QualMaggie.Api.Data.Entities.Trade.PnLPct"/> across winners,
/// and <c>PnLPct = pnl / total_cost</c> is a ratio (DECIMAL(10,6)).</item>
/// <item><c>AvgLossPct</c>: 0-1 ratio, same path as <c>AvgWinPct</c>, sign preserved.</item>
/// <item><c>MaxDrawdownPct</c>: 0-1 ratio (<c>(peak - trough) / peak</c>).</item>
/// <item><c>TotalReturnPct</c>: 0-1 ratio (<c>(final - initial) / initial</c>).</item>
/// <item><c>ProfitFactor</c>: raw ratio (sum-of-wins / |sum-of-losses|),
/// NOT a percentage - round only, do not multiply.</item>
/// <item><c>SharpeRatio</c>: raw ratio, nullable on insufficient data.</item>
/// </list>
/// </para>
/// 
/// <para>
/// API contract (spec §19.4): every <c>*Pct</c> field on the response DTO is
/// a number in the range 0-100, two decimal places. So every ratio gets
/// multiplied by 100 here. The two raw-ratio fields (ProfitFactor,
/// SharpeRatio) get rounded only.
/// </para>
/// </summary>
public static class PerformanceReportMapper
{
    public static PerformanceReportResponse ToDto(PerformanceReport e) => new(
        ReportId:         e.ReportId,
        ReportDate:       e.ReportDate,
        TotalTrades:      e.TotalTrades,
        WinningTrades:    e.WinningTrades,
        LosingTrades:     e.LosingTrades,
        WinRatePct:       Math.Round(e.WinRate        * 100m, 2),
        AvgWinPct:        Math.Round(e.AvgWinPct      * 100m, 2),
        AvgLossPct:       Math.Round(e.AvgLossPct     * 100m, 2),
        ProfitFactor:     Math.Round(e.ProfitFactor,          4),
        MaxDrawdownPct:   Math.Round(e.MaxDrawdownPct * 100m, 2),
        SharpeRatio:      e.SharpeRatio.HasValue ? Math.Round(e.SharpeRatio.Value, 4) : (decimal?)null,
        TotalReturnPct:   Math.Round(e.TotalReturnPct * 100m, 2),
        IsLive:           e.IsLive,
        BacktestRunId:    e.BacktestRunId);
}