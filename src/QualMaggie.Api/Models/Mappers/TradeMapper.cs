using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Models.Responses;

namespace QualMaggie.Api.Models.Mappers;

/// <summary>
/// <see cref="Trade"/> -> <see cref="TradeResponse"/>. <c>PnLPct</c> is stored
/// as a 0-1 ratio (DECIMAL(10,6)) per spec §19.4 and multiplied by 100 here
/// to produce the 0-100 API-boundary value. Other fields pass through
/// directly — prices stay at 4dp, dollar amounts at 2dp.
/// </summary>
public static class TradeMapper
{
    public static TradeResponse ToDto(Trade e) => new(
        TradeId:           e.TradeId,
        TickerId:          e.TickerId,
        Symbol:            e.Symbol,
        EntryDate:         e.EntryDate,
        ExitDate:          e.ExitDate,
        EntryPrice:        e.EntryPrice,
        ExitPrice:         e.ExitPrice,
        Shares:            e.Shares,
        InitialStopLoss:   e.InitialStopLoss,
        PartialExitDate:   e.PartialExitDate,
        PartialExitPrice:  e.PartialExitPrice,
        PartialShares:     e.PartialShares,
        PatternType:       e.PatternType,
        Sector:            e.Sector,
        RiskAmount:        e.RiskAmount,
        PnL:               e.PnL,
        PnLPct:            e.PnLPct.HasValue ? Math.Round(e.PnLPct.Value * 100m, 2) : (decimal?)null,
        ExitReason:        e.ExitReason,
        IsLive:            e.IsLive,
        BacktestRunId:     e.BacktestRunId);
}