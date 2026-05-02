namespace QualMaggie.Api.Models.Responses;

/// <summary>
/// GET /api/trades/{id} and items in /api/backtest/{id}/trades.
/// PnLPct is converted from the stored 0-1 ratio to the 0-100 percentage at
/// the API boundary (per spec §19.4).
/// </summary>
public sealed record TradeResponse(
    int TradeId,
    int TickerId,
    string Symbol,
    DateOnly EntryDate,
    DateOnly? ExitDate,
    decimal EntryPrice,
    decimal? ExitPrice,
    int Shares,
    decimal InitialStopLoss,
    DateOnly? PartialExitDate,
    decimal? PartialExitPrice,
    int? PartialShares,
    string PatternType,
    string Sector,
    decimal RiskAmount,
    decimal? PnL,
    decimal? PnLPct,            // 0-100, signed
    string? ExitReason,
    bool IsLive,
    int? BacktestRunId);

/// <summary>
/// Paginated response for /api/trades, /api/positions/history,
/// /api/backtest/{id}/trades. Total count is pre-pagination so the UI
/// can render a page count.
/// </summary>
public sealed record PaginatedTradeResponse(
    int Total, int Limit, int Offset, IReadOnlyList<TradeResponse> Items);

/// <summary>
/// GET /api/positions - open positions enriched with current price and
/// unrealized PnL. The current price is the most recent close from
/// PriceData; if missing, the unrealized fields are nullable.
/// </summary>
public sealed record OpenPositionResponse(
    int PositionId,
    int TickerId,
    string Symbol,
    DateOnly EntryDate,
    decimal EntryPrice,
    int Shares,
    decimal InitialStopLoss,
    decimal CurrentStop,
    int PartialSoldShares,
    decimal? PartialSoldPrice,
    DateOnly? PartialSoldDate,
    string PatternType,
    string Sector,
    decimal RiskAmount,
    bool IsLive,
    int? BacktestRunId,
    DateTime LastUpdated,
    decimal? CurrentPrice,
    decimal? UnrealizedPnL,
    decimal? UnrealizedPnLPct,     // 0-100, signed
    int DaysHeld);