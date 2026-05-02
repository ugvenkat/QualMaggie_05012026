using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Data;
using QualMaggie.Api.Data.Entities;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// Historical backtester per spec §5.7. Two public methods:
/// <list type="bullet">
///     <item>
///         <see cref="CreateRunAsync"/> - fast: insert <c>BacktestRun</c> row,
///         return the assigned ID. Called from the API endpoint before the
///         background task starts.
///     </item>
///     <item>
///         <see cref="ExecuteBacktestAsync"/> - the simulation. Runs in a
///         background scope; honors the cancellation token; updates
///         <c>BacktestRun.Status</c> to a terminal value before returning.
///     </item>
/// </list>
///
/// <para>
/// Error-handling design (SQL Server-safe): no savepoints - overflow errors
/// can put the outer transaction into <c>XACT_STATE=-1</c>, making it
/// uncommittable even after a savepoint rollback. Instead each day is
/// committed individually. On day failure we roll back, reload positions
/// from DB, restore the in-memory cash snapshot, and continue.
/// </para>
/// </summary>
public sealed class BacktesterService
{
    private readonly QualMaggieDbContext _db;
    private readonly ScannerService _scanner;
    private readonly EarningsUpdaterService _earningsLoader;
    private readonly FundamentalsUpdaterService _fundamentalsLoader;

    private readonly TradingSettings _settings;
    private readonly IErrorSink _errorSink;
    private readonly ILogger<BacktesterService> _logger;

    public BacktesterService(
        QualMaggieDbContext db,
        ScannerService scanner,
        EarningsUpdaterService earningsLoader,
        FundamentalsUpdaterService fundamentalsLoader,
        IOptionsMonitor<TradingSettings> settingsMonitor,
        IErrorSink errorSink,
        ILogger<BacktesterService> logger)
    {
        _db = db;
        _scanner = scanner;
        _earningsLoader = earningsLoader;
        _fundamentalsLoader = fundamentalsLoader;
        _settings = settingsMonitor.CurrentValue;
        _errorSink = errorSink;
        _logger = logger;
    }

    // ========================================================================
    // PUBLIC SURFACE
    // ========================================================================

    /// <summary>
    /// Insert a <c>BacktestRun</c> row in <c>Running</c> state and return it.
    /// Captures a <c>SettingsJson</c> snapshot so a mid-flight settings change
    /// is invisible to this run.
    ///
    /// <para>
    /// This method completes in milliseconds. The actual simulation work is in
    /// <see cref="ExecuteBacktestAsync"/>.
    /// </para>
    /// </summary>
    public async Task<BacktestRun> CreateRunAsync(
        string runName, 
        DateOnly startDate, 
        DateOnly endDate, 
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(runName))
        {
            throw new BacktestException("BACKTEST_INVALID_NAME", "Run name is required.");
        }
        
        if (endDate < startDate)
        {
            throw new BacktestException("BACKTEST_INVALID_DATERANGE", 
                $"endDate {endDate} is before startDate {startDate}.");
        }

        // SettingsJson - strategy-affecting settings only, not infrastructure.
        var settingsJson = JsonSerializer.Serialize(
            _settings, 
            new JsonSerializerOptions { WriteIndented = false });

        var run = new BacktestRun
        {
            RunName = runName,
            StartDate = startDate,
            EndDate = endDate,
            InitialCapital = _settings.PortfolioSize,
            Status = BacktestStatus.Running,
            SettingsJson = settingsJson,
            CreatedAt = DateTime.UtcNow,
        };

        _db.BacktestRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        
        _logger.LogInformation(
            "CreateRunAsync: created BacktestRun {RunId} '{Name}' {Start}-{End}",
            run.BacktestRunId, 
            runName, 
            startDate, 
            endDate);
            
        return run;
    }

    /// <summary>
    /// Run the simulation for the given run. On normal completion: status ->
    /// <c>Completed</c> or <c>CompletedWithErrors</c>. On user cancel: throws
    /// <see cref="OperationCanceledException"/> AFTER setting status ->
    /// <c>Cancelled</c>. On unrecoverable failure: status -> <c>Partial</c>
    /// and the method returns normally (the caller's exception handler still
    /// records the original exception).
    /// </summary>
    public async Task ExecuteBacktestAsync(int runId, CancellationToken ct)
    {
        _logger.LogInformation("ExecuteBacktestAsync({RunId}): fetching run record", runId);

        var run = await _db.BacktestRuns.FindAsync(new object[] { runId }, ct);
        if (run == null)
        {
            throw new BacktestException("BACKTEST_NOT_FOUND", $"BacktestRun {runId} not found.")
                .WithContext("runId", runId);
        }

        await CleanupStaleRunsAsync(ct);

        var errorState = new ErrorCounters();
        var cash = run.InitialCapital;
        var portfolioValue = cash;
        var openPositions = new List<OpenPosition>();
        var snapshotValues = new List<decimal>();
        var lastDayIndex = -1;
        bool cancelled = false;

        try
        {
            _logger.LogInformation(
                "ExecuteBacktestAsync({RunId}): loading price data + earnings + fundamentals + macro events",
                runId);

            var (tickerBars, tickers) = await LoadAllPriceDataAsync(ct);
            var earnings = await _earningsLoader.LoadEarningsBySymbolAsync(ct);
            var fundamentals = await _fundamentalsLoader.LoadFundamentalsByTickerIdAsync(ct);


            var macroEvents = await _db.MacroEventDates
                .AsNoTracking()
                .OrderBy(m => m.EventDate)
                .Select(m => m.EventDate)
                .ToListAsync(ct);

            var symbolToTickerId = tickers.ToDictionary(
                t => t.Symbol, 
                t => t.TickerID, 
                StringComparer.Ordinal);
                
            var tickerById = tickers.ToDictionary(t => t.TickerID);

            // Trading dates: union of every bar's date in [startDate, endDate].
            var tradingDates = tickerBars
                .SelectMany(kv => kv.Value)
                .Where(b => b.TradeDate >= run.StartDate && b.TradeDate <= run.EndDate)
                .Select(b => b.TradeDate)
                .Distinct()
                .OrderBy(d => d)
                .ToList();

            _logger.LogInformation(
                "ExecuteBacktestAsync({RunId}): {Tickers} tickers, {Days} trading days",
                runId, 
                tickers.Count, 
                tradingDates.Count);

            // ---------------- Simulation loop ----------------
            for (int dayIdx = 0; dayIdx < tradingDates.Count; dayIdx++)
            {
                if (ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Backtest {RunId} cancelled at index {Idx}", runId, dayIdx);
                    cancelled = true;
                    break;
                }

                var tradeDate = tradingDates[dayIdx];

                // Snapshot in-memory state BEFORE the day, in case we need to roll back.
                var positionsBefore = openPositions.ToList();
                var cashBefore = cash;
                var portfolioBefore = portfolioValue;

                try
                {
                    (cash, portfolioValue) = await ProcessDayAsync(
                        runId, 
                        run, 
                        tradeDate, 
                        dayIdx, 
                        tradingDates,
                        tickerBars, 
                        tickerById, 
                        symbolToTickerId,
                        openPositions, 
                        cash, 
                        portfolioValue,
                        earnings, 
                        fundamentals,
                        macroEvents, 
                        errorState, 
                        ct);

                    // Capture the day's TotalValue for Sharpe/drawdown later
                    snapshotValues.Add(portfolioValue);

                    await _db.SaveChangesAsync(ct);
                    lastDayIndex = dayIdx;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    errorState.DaysWithErrors++;
                    _logger.LogError(ex,
                        "ExecuteBacktestAsync({RunId}): day {Date} FAILED - rolling back and continuing",
                        runId, 
                        tradeDate);

                    (cash, portfolioValue) = await RollbackAndRecoverAsync(
                        runId, 
                        openPositions, 
                        positionsBefore, 
                        cashBefore, 
                        portfolioBefore,
                        CancellationToken.None);

                    await _errorSink.RecordAsync(BuildDayErrorRecord(runId, tradeDate, ex), CancellationToken.None);
                    continue;
                }
            }

            if (cancelled)
            {
                await FinalizeCancelledAsync(run, portfolioValue, errorState, ct);
                ct.ThrowIfCancellationRequested();
                throw new OperationCanceledException(ct);
            }

            // ---------------- Close remaining positions at last trading day ----------------
            if (tradingDates.Count > 0)
            {
                var lastDate = tradingDates[tradingDates.Count - 1];
                _logger.LogInformation("Liquidating open positions on final day {Date}", lastDate);
                
                cash = await CloseAllRemainingAsync(
                    runId, 
                    openPositions, 
                    lastDate, 
                    tickerBars, 
                    cash, 
                    ct);
                    
                await _db.SaveChangesAsync(ct);
            }

            portfolioValue = cash; // all positions closed -> all value is cash

            // Add the final post-liquidation value so Sharpe/drawdown include the last day
            snapshotValues.Add(portfolioValue);

            // ---------------- Performance report ----------------
            await GeneratePerformanceReportAsync(run, snapshotValues, portfolioValue, ct);

            // ---------------- Finalize ----------------
            run.Status = errorState.DaysWithErrors == 0
                ? BacktestStatus.Completed
                : BacktestStatus.CompletedWithErrors;
                
            run.FinalCapital = Math.Round(portfolioValue, 2);
            run.CompletedAt = DateTime.UtcNow;
            
            EmbedErrorSummary(run, errorState, partial: false, crashedAtDayIdx: -1);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "ExecuteBacktestAsync({RunId}) {Status}: final=${Final} days_err={DErr} tickers_err={TErr}",
                runId, 
                run.Status, 
                run.FinalCapital, 
                errorState.DaysWithErrors, 
                errorState.TickersWithErrors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "ExecuteBacktestAsync({RunId}) CRASHED at day_idx={Idx} - saving Partial",
                runId, 
                lastDayIndex);
                
            await SavePartialAsync(run, portfolioValue, errorState, lastDayIndex, ex, ct);
        }
    }

    // ========================================================================
    // PRIVATE: SIMULATION LOOP HELPERS
    // ========================================================================

    private async Task<(decimal Cash, decimal PortfolioValue)> ProcessDayAsync(
        int runId,
        BacktestRun run,
        DateOnly tradeDate,
        int dayIdx,
        List<DateOnly> tradingDates,
        IReadOnlyDictionary<int, IReadOnlyList<PriceBar>> tickerBars,
        IReadOnlyDictionary<int, ScannerService.TickerRow> tickerById,
        IReadOnlyDictionary<string, int> symbolToTickerId,
        List<OpenPosition> openPositions,
        decimal cash,
        decimal portfolioValue,
        IReadOnlyDictionary<string, IReadOnlyList<DateOnly>> earnings,
        IReadOnlyDictionary<int, FundamentalsSnapshot> fundamentals,
        IReadOnlyList<DateOnly> macroEvents,
        ErrorCounters errorState,
        CancellationToken ct)
    {
        // -- A. Update existing positions --
        for (int i = openPositions.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var position = openPositions[i];
            try
            {
                if (!tickerBars.TryGetValue(position.TickerId, out var bars)) 
                {
                    continue;
                }
                
                var todayBar = bars.FirstOrDefault(b => b.TradeDate == tradeDate);
                if (todayBar is null) 
                {
                    continue;
                }

                cash = UpdateExistingPosition(
                    runId, 
                    position, 
                    todayBar, 
                    tradeDate, 
                    openPositions, 
                    cash);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorState.TickersWithErrors++;
                _logger.LogWarning(ex,
                    "Position update failed for {Symbol} on {Date}", 
                    position.Symbol, 
                    tradeDate);
            }
        }

        // -- B. Run scanner --
        var marketStatus = await ComputeMarketSnapshotAsync(tradeDate, symbolToTickerId, tickerBars, ct);
        
        var scanResp = _scanner.ScanDailyPreloaded(
            asOfDate:               tradeDate,
            tickers:                tickerById.Values.ToArray(),
            barsByTickerId:         tickerBars,
            marketStatus:           marketStatus,
            macroEventDates:        macroEvents,
            earningsBySymbol:       earnings,
            fundamentalsByTickerId: fundamentals,
            ct:                ct);

        // -- C. Open new positions: entry at NEXT day's open --
        if (scanResp.MarketHealthy)
        {
            cash = await OpenNewPositionsAsync(
                runId, 
                tradeDate, 
                dayIdx, 
                tradingDates,
                scanResp.Candidates, 
                openPositions, 
                tickerBars, 
                symbolToTickerId,
                cash, 
                portfolioValue, 
                errorState, 
                ct);
        }

        // -- D. Portfolio snapshot --
        decimal openValue = 0m;
        foreach (var p in openPositions)
        {
            if (!tickerBars.TryGetValue(p.TickerId, out var bars)) 
            {
                continue;
            }
            
            var bar = bars.FirstOrDefault(b => b.TradeDate == tradeDate);
            if (bar is null) 
            {
                continue;
            }
            
            int remainingShares = p.Shares - p.PartialSoldShares;
            openValue += remainingShares * bar.ClosePrice;
        }
        
        portfolioValue = cash + openValue;

        var snapshot = new PortfolioSnapshot
        {
            SnapshotDate       = tradeDate,
            TotalValue         = Math.Round(portfolioValue, 2),
            CashBalance        = Math.Round(cash, 2),
            OpenPositionsValue = Math.Round(openValue, 2),
            OpenPositionsCount = openPositions.Count,
            DailyPnL           = 0m,
            TotalPnL           = 0m,
            TotalPnLPct        = 0m,
            IsLive             = false,
            BacktestRunId      = runId,
            CreatedAt          = DateTime.UtcNow,
        };
        
        _db.PortfolioSnapshots.Add(snapshot);

        return (cash, portfolioValue);
    }

    private decimal UpdateExistingPosition(
        int runId,
        OpenPosition position,
        PriceBar todayBar,
        DateOnly tradeDate,
        List<OpenPosition> openPositions,
        decimal cash)
    {
        var currentClose = todayBar.ClosePrice;
        if (position.EntryPrice <= 0m) 
        {
            return cash;
        }

        var unrealizedPct = (currentClose - position.EntryPrice) / position.EntryPrice * 100m;
        var daysHeld = tradeDate.DayNumber - position.EntryDate.DayNumber;

        // Partial exit
        if (position.PartialSoldShares == 0 &&
            daysHeld >= _settings.MinDaysBeforePartial &&
            (daysHeld >= _settings.MaxDaysBeforePartial ||
            unrealizedPct >= _settings.PartialSellMinProfitPct))
        {
            var partial = PositionManager.CalculatePartialExit(
                position.Shares, 
                position.EntryPrice, 
                position.CurrentStop, 
                _settings);
                
            if (partial.SharesToSell > 0)
            {
                position.PartialSoldShares = partial.SharesToSell;
                position.PartialSoldPrice  = currentClose;
                position.PartialSoldDate   = tradeDate;
                position.CurrentStop       = partial.NewStop;
                position.LastUpdated       = DateTime.UtcNow;
                
                cash += partial.SharesToSell * currentClose;
            }
        }

        // Trailing-stop update
        decimal? activeTrailEma = null;
        if (position.PartialSoldShares > 0)
        {
            if (unrealizedPct >= _settings.WideTrailActivationPct && todayBar.Ema20.HasValue)
            {
                activeTrailEma = todayBar.Ema20.Value;
            }
            else if (unrealizedPct >= _settings.TrailActivationPct && todayBar.Ema10.HasValue)
            {
                activeTrailEma = todayBar.Ema10.Value;
            }
            position.LastUpdated = DateTime.UtcNow;
        }

        var reason = PositionManager.CheckExitConditions(
            currentClose,
            position.CurrentStop,
            position.EntryPrice,
            activeTrailEma,
            partialExitTaken: position.PartialSoldShares > 0,
            daysHeld: daysHeld,
            settings: _settings);

        if (reason is not null)
        {
            int remainingShares = position.Shares - position.PartialSoldShares;
            openPositions.Remove(position);
            
            var closeResult = ClosePositionToTrade(
                runId, 
                position, 
                tradeDate, 
                currentClose, 
                reason);
                
            cash += remainingShares * currentClose;

            if (reason == ExitReason.StopLoss)
            {
                AddBlacklist(runId, position.TickerId, position.Symbol, tradeDate);
            }

            _logger.LogDebug(
                "Closed {Symbol} on {Date}: {Reason} | exit={Exit} pnl={Pnl} pnlPct={Pct}",
                position.Symbol, 
                tradeDate, 
                reason, 
                currentClose, 
                closeResult.PnL, 
                closeResult.PnLPct);
        }

        return cash;
    }

    private ClosePositionResult ClosePositionToTrade(
        int runId, 
        OpenPosition position, 
        DateOnly exitDate, 
        decimal exitPrice, 
        string exitReason)
    {
        var pnl = PositionManager.ComputePnL(
            totalShares:   position.Shares,
            entryPrice:    position.EntryPrice,
            partialShares: position.PartialSoldShares,
            partialPrice:  position.PartialSoldPrice ?? 0m,
            exitPrice:     exitPrice);

        var trade = new Trade
        {
            TickerId           = position.TickerId,
            Symbol             = position.Symbol,
            EntryDate          = position.EntryDate,
            ExitDate           = exitDate,
            EntryPrice         = position.EntryPrice,
            ExitPrice          = exitPrice,
            Shares             = position.Shares,
            InitialStopLoss    = position.InitialStopLoss,
            PartialExitDate    = position.PartialSoldDate,
            PartialExitPrice   = position.PartialSoldPrice,
            PartialShares      = position.PartialSoldShares,
            PatternType        = position.PatternType,
            Sector             = position.Sector,
            RiskAmount         = position.RiskAmount,
            PnL                = pnl.PnL,
            PnLPct             = pnl.PnLPct,
            ExitReason         = exitReason,
            IsLive             = false,
            BacktestRunId      = runId,
            CreatedAt          = DateTime.UtcNow,
        };
        
        _db.Trades.Add(trade);
        _db.OpenPositions.Remove(position);
        
        return pnl;
    }

    private void AddBlacklist(int runId, int tickerId, string symbol, DateOnly blacklistDate)
    {
        var item = new Blacklist
        {
            TickerId      = tickerId,
            Symbol        = symbol,
            BlacklistDate = blacklistDate,
            ExpiryDate    = blacklistDate.AddDays(_settings.BlacklistDays),
            Reason        = ExitReason.StopLoss,
            IsActive      = true,
            BacktestRunId = runId,
            CreatedAt     = DateTime.UtcNow,
        };
        
        _db.Blacklist.Add(item);
    }

    private async Task<decimal> OpenNewPositionsAsync(
        int runId,
        DateOnly tradeDate,
        int dayIdx,
        List<DateOnly> tradingDates,
        IReadOnlyList<ScanResult> candidates,
        List<OpenPosition> openPositions,
        IReadOnlyDictionary<int, IReadOnlyList<PriceBar>> tickerBars,
        IReadOnlyDictionary<string, int> symbolToTickerId,
        decimal cash,
        decimal portfolioValue,
        ErrorCounters errorState,
        CancellationToken ct)
    {
        if (dayIdx >= tradingDates.Count - 1) 
        {
            return cash;
        }
        
        var nextTradeDate = tradingDates[dayIdx + 1];
        var openSymbols = new HashSet<string>(openPositions.Select(p => p.Symbol), StringComparer.Ordinal);

        var blacklistedSymbols = new HashSet<string>(
            await _db.Blacklist
                .Where(b => b.BacktestRunId == runId
                         && b.IsActive
                         && b.BlacklistDate <= tradeDate
                         && b.ExpiryDate > tradeDate)
                .Select(b => b.Symbol)
                .ToListAsync(ct),
            StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var symbol = candidate.Symbol;
                if (openSymbols.Contains(symbol)) continue;
                if (blacklistedSymbols.Contains(symbol)) continue;
                if (!symbolToTickerId.TryGetValue(symbol, out var tickerId)) continue;
                if (!tickerBars.TryGetValue(tickerId, out var bars)) continue;

                var nextBar = bars.FirstOrDefault(b => b.TradeDate == nextTradeDate);
                if (nextBar is null) continue;
                
                var signalBar = bars.FirstOrDefault(b => b.TradeDate == tradeDate);
                if (signalBar is null) continue;

                var entryPrice = nextBar.OpenPrice;
                if (entryPrice <= 0m) continue;

                var adr = signalBar.Adr ?? entryPrice * 0.02m;
                var stopLoss = PositionManager.CalculateInitialStop(entryPrice, adr, _settings);

                var stopDistance = (entryPrice - stopLoss) / entryPrice;
                var adrPct = adr / entryPrice;
                if (stopDistance > adrPct * _settings.MaxStopAsAdrFraction) 
                {
                    continue;
                }

                var alreadyDeployed = openPositions.Sum(p =>
                {
                    if (!tickerBars.TryGetValue(p.TickerId, out var pBars)) 
                        return (p.Shares - p.PartialSoldShares) * p.EntryPrice; // fallback to cost basis
                    var latestBar = pBars.LastOrDefault(b => b.TradeDate <= tradeDate);
                    var marketPrice = latestBar?.ClosePrice ?? p.EntryPrice;
                    return (p.Shares - p.PartialSoldShares) * marketPrice;
                });

                var shares = PositionManager.CalculatePositionSize(
                    entryPrice, 
                    stopLoss, 
                    portfolioValue,
                    alreadyDeployed, 
                    _settings);
                    
                if (shares <= 0) continue;

                int sectorCount = openPositions.Count(p => 
                    string.Equals(p.Sector, candidate.Sector, StringComparison.Ordinal));

                var canOpen = PositionManager.CanOpenPosition(
                    openPositionCount:   openPositions.Count,
                    sectorPositionCount: sectorCount,
                    currentDeployed:     alreadyDeployed,
                    shares:              shares,
                    entryPrice:          entryPrice,
                    portfolioValue:      portfolioValue,
                    settings:            _settings);

                if (!canOpen.Allowed) continue;

                var riskAmount = Math.Round(shares * (entryPrice - stopLoss), 2);
                
                var newPosition = new OpenPosition
                {
                    TickerId          = tickerId,
                    Symbol            = symbol,
                    EntryDate         = nextTradeDate,
                    EntryPrice        = entryPrice,
                    Shares            = shares,
                    InitialStopLoss   = stopLoss,
                    CurrentStop       = stopLoss,
                    PartialSoldShares = 0,
                    PatternType       = "VCP",
                    Sector            = candidate.Sector,
                    RiskAmount        = riskAmount,
                    IsLive            = false,
                    BacktestRunId     = runId,
                    LastUpdated       = DateTime.UtcNow,
                };

                _db.OpenPositions.Add(newPosition);
                openPositions.Add(newPosition);
                openSymbols.Add(symbol);
                
                cash -= shares * entryPrice;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorState.TickersWithErrors++;
                _logger.LogWarning(ex,
                    "Open-position failed for {Symbol} on {Date}", 
                    candidate.Symbol, 
                    tradeDate);
            }
        }

        return cash;
    }

    private Task<decimal> CloseAllRemainingAsync(
        int runId,
        List<OpenPosition> openPositions,
        DateOnly lastDate,
        IReadOnlyDictionary<int, IReadOnlyList<PriceBar>> tickerBars,
        decimal cash,
        CancellationToken ct)
    {
        for (int i = openPositions.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var position = openPositions[i];
            try
            {
                if (!tickerBars.TryGetValue(position.TickerId, out var bars)) 
                {
                    continue;
                }
                
                var lastBar = bars.LastOrDefault(b => b.TradeDate <= lastDate);
                if (lastBar is null) 
                {
                    continue;
                }

                int remainingShares = position.Shares - position.PartialSoldShares;
                
                ClosePositionToTrade(
                    runId, 
                    position, 
                    lastDate, 
                    lastBar.ClosePrice, 
                    ExitReason.EndOfBacktest);
                    
                cash += remainingShares * lastBar.ClosePrice;
                openPositions.RemoveAt(i);
            }
            catch (Exception ex)
            {
                 _logger.LogWarning(ex, "Failed to close remaining position for {Symbol}", position.Symbol);
            }
        }
        return Task.FromResult(cash);
    }

    private async Task GeneratePerformanceReportAsync(
        BacktestRun run, 
        IReadOnlyList<decimal> snapshotValues, 
        decimal finalCapital, 
        CancellationToken ct)
    {
        _logger.LogInformation("Generating performance report for Run {RunId}", run.BacktestRunId);

        var trades = await _db.Trades
            .Where(t => t.BacktestRunId == run.BacktestRunId && t.ExitDate != null)
            .Select(t => new TradeOutcome(t.PnL ?? 0m, t.PnLPct ?? 0m))
            .ToListAsync(ct);

        var metrics = PerformanceReportCalculator.Compute(
            trades, 
            snapshotValues, 
            run.InitialCapital, 
            finalCapital);

        var report = new PerformanceReport
        {
            TotalTrades      = metrics.TotalTrades,
            WinningTrades    = metrics.WinningTrades,
            LosingTrades     = metrics.LosingTrades,
            WinRate          = metrics.WinRate,
            AvgWinPct        = metrics.AvgWinPct,
            AvgLossPct       = metrics.AvgLossPct,
            ProfitFactor     = metrics.ProfitFactor,
            MaxDrawdownPct   = metrics.MaxDrawdownPct,
            SharpeRatio      = metrics.SharpeRatio,
            TotalReturnPct   = metrics.TotalReturnPct,
            BacktestRunId    = run.BacktestRunId,
            CreatedAt        = DateTime.UtcNow
        };

        _db.PerformanceReports.Add(report);
        await _db.SaveChangesAsync(ct);
    }

    private async Task<(decimal cash, decimal portfolioValue)> RollbackAndRecoverAsync(
        int runId, 
        List<OpenPosition> openPositions, 
        List<OpenPosition> positionsBefore, 
        decimal cashBefore, 
        decimal portfolioBefore, 
        CancellationToken ct)
    {
        _logger.LogInformation("Rolling back DB transaction for Run {RunId}", runId);
        
        _db.ChangeTracker.Clear();
        
        var fresh = await _db.OpenPositions
            .AsNoTracking()
            .Where(p => p.BacktestRunId == runId)
            .OrderBy(p => p.PositionId)
            .ToListAsync(ct);
            
        openPositions.Clear();
        foreach (var p in fresh) 
        { 
            _db.OpenPositions.Attach(p); 
            openPositions.Add(p); 
        }
        
        return (cashBefore, portfolioBefore);
    }

    private async Task CleanupStaleRunsAsync(CancellationToken ct)
    {
        try 
        {
            _logger.LogInformation("Cleaning up stale backtest run data");
            
            var staleStatuses = new[] { BacktestStatus.Partial, BacktestStatus.Running, BacktestStatus.Failed };
            
            var staleIds = await _db.BacktestRuns
                .Where(r => staleStatuses.Contains(r.Status))
                .Select(r => r.BacktestRunId)
                .ToListAsync(ct);
                
            if (staleIds.Count == 0) return;

            await _db.Trades
                .Where(t => t.BacktestRunId.HasValue && staleIds.Contains(t.BacktestRunId.Value))
                .ExecuteDeleteAsync(ct);

            await _db.Blacklist
                .Where(b => b.BacktestRunId.HasValue && staleIds.Contains(b.BacktestRunId.Value))
                .ExecuteDeleteAsync(ct);
                
            await _db.PortfolioSnapshots
                .Where(s => s.BacktestRunId.HasValue && staleIds.Contains(s.BacktestRunId.Value))
                .ExecuteDeleteAsync(ct);
                
            await _db.OpenPositions
                .Where(p => p.BacktestRunId.HasValue && staleIds.Contains(p.BacktestRunId.Value))
                .ExecuteDeleteAsync(ct);
        } 
        catch (Exception ex) 
        { 
            _logger.LogWarning(ex, "Stale-run cleanup failed."); 
        }
    }

    private Task<MarketStatusSnapshot> ComputeMarketSnapshotAsync(
        DateOnly tradeDate, 
        IReadOnlyDictionary<string, int> symbolToTickerId, 
        IReadOnlyDictionary<int, IReadOnlyList<PriceBar>> tickerBars, 
        CancellationToken ct)
    {
        var marketSymbol = _settings.MarketFilterTicker.ToUpperInvariant();
        
        if (!symbolToTickerId.TryGetValue(marketSymbol, out var marketId) || 
            !tickerBars.TryGetValue(marketId, out var bars))
        {
            return Task.FromResult(new MarketStatusSnapshot(false, "No Data", false, false));
        }

        var bar = bars.LastOrDefault(b => b.TradeDate <= tradeDate);
        if (bar == null) 
        {
            return Task.FromResult(new MarketStatusSnapshot(false, "No Bar", false, false));
        }

        bool aboveSma50 = bar.Sma50.HasValue && bar.ClosePrice > bar.Sma50.Value;
        bool emaTrendUp = bar.Ema10.HasValue && bar.Ema20.HasValue && bar.Ema10.Value > bar.Ema20.Value;
        
        bool healthy = aboveSma50 && emaTrendUp;
        string label = healthy ? "Healthy" : (aboveSma50 || emaTrendUp ? "Neutral" : "Weak");

        return Task.FromResult(new MarketStatusSnapshot(healthy, label, aboveSma50, emaTrendUp));
    }

    private async Task FinalizeCancelledAsync(
        BacktestRun run, 
        decimal portfolioValue, 
        ErrorCounters errorState, 
        CancellationToken ct)
    {
        _logger.LogInformation("Finalizing cancelled run {RunId}", run.BacktestRunId);
        
        run.Status = BacktestStatus.Cancelled;
        run.FinalCapital = Math.Round(portfolioValue, 2);
        run.CompletedAt = DateTime.UtcNow;
        
        EmbedErrorSummary(run, errorState, partial: false, crashedAtDayIdx: -1);
        
        try 
        { 
            await _db.SaveChangesAsync(CancellationToken.None); 
        } 
        catch (Exception ex) 
        { 
            _logger.LogError(ex, "Failed to save Cancelled status for Run {RunId}", run.BacktestRunId); 
        }
    }

    private async Task SavePartialAsync(
        BacktestRun run, 
        decimal portfolioValue, 
        ErrorCounters errorState, 
        int lastDayIdx, 
        Exception crashEx, 
        CancellationToken ct)
    {
        try 
        {
            _logger.LogWarning("Saving partial results for crashed run {RunId}", run.BacktestRunId);
            
            _db.ChangeTracker.Clear();
            var freshRun = await _db.BacktestRuns.FindAsync(new object[] { run.BacktestRunId }, ct);
            
            if (freshRun == null) return;
            
            freshRun.Status = BacktestStatus.Partial;
            freshRun.FinalCapital = Math.Round(portfolioValue, 2);
            freshRun.CompletedAt = DateTime.UtcNow;
            
            EmbedErrorSummary(freshRun, errorState, partial: true, crashedAtDayIdx: lastDayIdx);
            
            await _db.SaveChangesAsync(CancellationToken.None);
        } 
        catch (Exception ex) 
        { 
            _logger.LogError(ex, "SavePartialAsync failed for Run {RunId}", run.BacktestRunId); 
        }
    }

    private static void EmbedErrorSummary(BacktestRun run, ErrorCounters errors, bool partial, int crashedAtDayIdx)
    {
        if (errors.DaysWithErrors == 0 && errors.TickersWithErrors == 0 && !partial) return;
        
        try 
        {
            using var doc = JsonDocument.Parse(run.SettingsJson);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms)) 
            {
                writer.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject()) 
                {
                    if (prop.NameEquals("_error_summary")) continue;
                    prop.WriteTo(writer);
                }
                
                writer.WritePropertyName("_error_summary");
                writer.WriteStartObject();
                
                if (partial) 
                {
                    writer.WriteString("status", "Partial");
                    writer.WriteNumber("crashed_at_day_idx", crashedAtDayIdx);
                }
                
                writer.WriteNumber("days_with_errors", errors.DaysWithErrors);
                writer.WriteNumber("tickers_with_errors", errors.TickersWithErrors);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            run.SettingsJson = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        } 
        catch { /* Ignore serialization errors in summary embedding */ }
    }

    private async Task<(IReadOnlyDictionary<int, IReadOnlyList<PriceBar>> Bars, IReadOnlyList<ScannerService.TickerRow> Tickers)> LoadAllPriceDataAsync(CancellationToken ct)
    {
        _logger.LogInformation("Loading all active tickers and price bars from DB");
        
        var tickers = await _db.Tickers
            .AsNoTracking()
            .Where(t => t.IsActive)
            .Select(t => new ScannerService.TickerRow 
            {
                TickerID = t.TickerId, 
                Symbol = t.Symbol, 
                Sector = t.Sector, 
                Exchange = t.Exchange, 
                IndexMembership = t.IndexMembership
            })
            .ToListAsync(ct);

        var allBars = await _db.PriceData
            .AsNoTracking()
            .OrderBy(p => p.TickerId)
            .ThenBy(p => p.TradeDate)
            .ToListAsync(ct);
            
        var bars = new Dictionary<int, IReadOnlyList<PriceBar>>(tickers.Count);
        
        foreach (var byTicker in allBars.GroupBy(p => p.TickerId))
        {
            var list = byTicker.Select(p => new PriceBar(
                p.TradeDate,
                p.OpenPrice,
                p.HighPrice,
                p.LowPrice,
                p.ClosePrice,
                p.Volume,
                p.VolumeMa20,
                p.Sma50,
                p.Sma200,
                p.Ema10,
                p.Ema20,
                p.AtrPct,
                p.Adr,
                p.RsScore,
                p.Gain1mPct,
                p.Gain3mPct,
                p.Gain6mPct
            )).ToList();
            
            bars[byTicker.Key] = list;
        }
        
        return (bars, tickers);
    }

    private static ErrorRecord BuildDayErrorRecord(int runId, DateOnly tradeDate, Exception ex)
    {
        var rec = ErrorRecordFactory.FromException(ex, Severity.Recoverable, nameof(BacktesterService));
        rec.Context["runId"] = runId;
        rec.Context["tradeDate"] = tradeDate;
        return rec;
    }

    private sealed class ErrorCounters
    {
        public int DaysWithErrors { get; set; }
        public int TickersWithErrors { get; set; }
    }
}