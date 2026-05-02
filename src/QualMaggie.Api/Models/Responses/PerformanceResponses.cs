namespace QualMaggie.Api.Models.Responses;

/// <summary>
/// 'GET /api/performance' and embedded in <see cref="BacktestRunResponse"/>.
/// All percentage fields are 0-100 at the API boundary (per spec §19.4) -
/// the underlying entity stores ratios for some, percentages for others;
/// the mapper handles the conversion.
/// </summary>
public sealed record PerformanceReportResponse(
    int ReportId,
    DateOnly ReportDate,
    int TotalTrades,
    int WinningTrades,
    int LosingTrades,
    decimal WinRatePct,          // 0-100
    decimal AvgWinPct,           // 0-100
    decimal AvgLossPct,          // 0-100, signed
    decimal ProfitFactor,        // raw ratio, 4dp
    decimal MaxDrawdownPct,      // 0-100
    decimal? SharpeRatio,        // raw ratio, 4dp
    decimal TotalReturnPct,      // 0-100
    bool IsLive,
    int? BacktestRunId);

/// <summary>
/// Item in `/api/performance/snapshots` and `/api/backtest/{id}/snapshots`.
/// </summary>
public sealed record PortfolioSnapshotResponse(
    int SnapshotId,
    DateOnly SnapshotDate,
    decimal TotalValue,
    decimal CashBalance,
    decimal OpenPositionsValue,
    int OpenPositionsCount,
    decimal DailyPnL,
    decimal TotalPnL,
    decimal TotalPnLPct,        // 0-100
    bool IsLive,
    int? BacktestRunId,
    DateTime CreatedAt);

/// <summary>`GET /api/market/status`.</summary>
public sealed record MarketStatusResponse(
    DateOnly AsOfDate,
    string MarketFilterTicker,
    decimal Close,
    decimal? Sma50,
    decimal? Ema10,
    decimal? Ema20,
    bool IsHealthy,
    bool CloseAboveSma50,
    bool Ema10AboveEma20);

/// <summary>
/// 'GET /api/data/status' - aggregate counts. <c>Tickers</c> is non-null only
/// when <c>?detailed=true</c>.
/// </summary>
public sealed record DataStatusResponse(
    int TickerCount,
    int ActiveTickerCount,
    int PriceDataRowCount,
    int EarningsDateRowCount,
    int MacroEventRowCount,
    DateOnly? EarliestTradeDate,
    DateOnly? LatestTradeDate,
    int TickersWithGapsLast30Days,
    DateTime AsOf,
    IReadOnlyList<TickerStatusItem>? Tickers = null);

public sealed record TickerStatusItem(
    string Symbol,
    bool IsActive,
    int RowCount,
    DateOnly? EarliestTradeDate,
    DateOnly? LatestTradeDate,
    int? LastSeenDaysAgo);