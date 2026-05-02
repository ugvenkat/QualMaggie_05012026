using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Models.Responses;

namespace QualMaggie.Api.Models.Mappers;

/// <summary>
/// <see cref="OpenPosition"/> -> <see cref="OpenPositionResponse"/>. The DTO
/// includes derived live fields (current price, unrealized PnL, days held)
/// that aren't on the entity, so the mapper takes a few extra parameters.
/// Pass <paramref name="currentPrice"/> as null when the join produces no
/// recent close (e.g., a delisted ticker) — the unrealized fields will also
/// come out null.
/// </summary>
public static class OpenPositionMapper
{
    public static OpenPositionResponse ToDto(
        OpenPosition e, decimal? currentPrice, DateOnly asOfDate)
    {
        decimal? unrealizedPnL = null;
        decimal? unrealizedPnLPct = null;

        if (currentPrice.HasValue && e.EntryPrice > 0m)
        {
            int remainingShares = e.Shares - e.PartialSoldShares;
            unrealizedPnL = remainingShares * (currentPrice.Value - e.EntryPrice);
            unrealizedPnL = Math.Round(unrealizedPnL.Value, 2);

            // 0-100 percentage at API boundary (spec §19.4).
            var ratio = (currentPrice.Value - e.EntryPrice) / e.EntryPrice;
            unrealizedPnLPct = Math.Round(ratio * 100m, 2);
        }

        int daysHeld = asOfDate.DayNumber - e.EntryDate.DayNumber;
        if (daysHeld < 0) daysHeld = 0;

        return new OpenPositionResponse(
            PositionId:       e.PositionId,
            TickerId:         e.TickerId,
            Symbol:           e.Symbol,
            EntryDate:        e.EntryDate,
            EntryPrice:       e.EntryPrice,
            Shares:           e.Shares,
            InitialStopLoss:  e.InitialStopLoss,
            CurrentStop:      e.CurrentStop,
            PartialSoldShares: e.PartialSoldShares,
            PartialSoldPrice:  e.PartialSoldPrice,
            PartialSoldDate:   e.PartialSoldDate,
            PatternType:      e.PatternType,
            Sector:           e.Sector,
            RiskAmount:       e.RiskAmount,
            IsLive:           e.IsLive,
            BacktestRunId:    e.BacktestRunId,
            LastUpdated:      e.LastUpdated,
            CurrentPrice:     currentPrice,
            UnrealizedPnL:    unrealizedPnL,
            UnrealizedPnLPct: unrealizedPnLPct,
            DaysHeld:         daysHeld);
    }
}