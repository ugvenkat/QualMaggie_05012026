using System.Data;
using Dapper;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services;

/// <summary>
/// Earnings-date fetcher per spec §5.10:
/// - Skip ETFs (SPY, QQQ, IWM, SOXL, TQQQ, SPXL - these never report).
/// - Per ticker: DELETE existing rows, then INSERT fresh dates from Yahoo.
/// - Per-ticker failures are recorded and don't abort the batch.
/// - Each ticker is committed independently - partial runs are preserved.
/// 
/// <para>
/// Replacement (delete-then-insert) is intentional: Yahoo updates upcoming
/// earnings dates as the company confirms them, so the table must be a
/// snapshot of "what Yahoo says today" rather than an append-only log.
/// </para>
/// </summary>
public sealed class EarningsUpdaterService
{
    /// <summary>
    /// Symbols that don't report earnings - ETFs and leveraged funds. Calls
    /// to Yahoo's quoteSummary endpoint for these return errors that would
    /// otherwise pollute the error sink.
    /// </summary>
    public static readonly IReadOnlySet<string> SymbolsWithoutEarnings =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SPY", "QQQ", "IWM", "SOXL", "TQQQ", "SPXL"
        };

    private readonly IDbConnection _conn;
    private readonly YahooFinanceClient _yahoo;
    private readonly IErrorSink _errorSink;
    private readonly TradingSettings _settings;
    private readonly ILogger<EarningsUpdaterService> _logger;

    public EarningsUpdaterService(
        IDbConnection conn,
        YahooFinanceClient yahoo,
        IErrorSink errorSink,
        IOptionsMonitor<TradingSettings> settings,
        ILogger<EarningsUpdaterService> logger)
    {
        _conn = conn;
        _yahoo = yahoo;
        _errorSink = errorSink;
        _settings = settings.CurrentValue;
        _logger = logger;
    }

    /// <summary>
    /// Replace stored earnings dates for one symbol with the current Yahoo
    /// snapshot. Returns the number of dates stored. Returns 0 (no-op) if
    /// the symbol is on the ETF skip list or Yahoo returned no dates.
    /// </summary>
    public async Task<EarningsUpdateResult> UpdateForSymbolAsync(string symbol, CancellationToken ct = default)
    {
        symbol = symbol.ToUpperInvariant();

        if (SymbolsWithoutEarnings.Contains(symbol))
        {
            _logger.LogDebug("{Symbol}: skipped (ETF / no earnings)", symbol);
            return new EarningsUpdateResult(symbol, DatesStored: 0, Skipped: true, SkipReason: "ETF");
        }

        await EnsureConnectionOpenAsync(ct);

        var json = await _yahoo.GetEarningsAsync(symbol, ct);
        var dates = YahooEarningsResponseParser.Parse(symbol, json);

        if (dates.Count == 0)
        {
            _logger.LogWarning("{Symbol}: no earnings dates returned by Yahoo", symbol);
            return new EarningsUpdateResult(symbol, DatesStored: 0, Skipped: false, SkipReason: null);
        }

        // Delete-then-insert. SQL Server doesn't have a native upsert for
        // arbitrary unique-key replacements, and the row count is small enough
        // (< 10 rows per symbol) that this is fine.
        const string deleteSql = "DELETE FROM EarningsDates WHERE Symbol = @Symbol";
        await _conn.ExecuteAsync(deleteSql, new { Symbol = symbol });

        const string insertSql = @"
            INSERT INTO EarningsDates (Symbol, EarningsDate, CreatedAt)
            VALUES (@Symbol, @EarningsDate, @CreatedAt)";

        var now = DateTime.UtcNow;
        var rows = dates.Select(d => new { Symbol = symbol, EarningsDate = d, CreatedAt = now }).ToList();
        var stored = await _conn.ExecuteAsync(insertSql, rows);

        _logger.LogInformation("{Symbol}: stored {Count} earnings dates", symbol, stored);
        return new EarningsUpdateResult(symbol, stored, Skipped: false, SkipReason: null);
    }

    /// <summary>
    /// Update earnings dates for every active ticker. Per-ticker failures
    /// are recorded and don't abort the batch. ETFs are skipped silently.
    /// </summary>
    public async Task<EarningsUpdateAllResult> UpdateAllAsync(CancellationToken ct = default)
    {
        await EnsureConnectionOpenAsync(ct);

        var symbols = (await _conn.QueryAsync<string>(
            "SELECT Symbol FROM Tickers WHERE IsActive = 1"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        _logger.LogInformation("EarningsUpdater.UpdateAllAsync: processing {Count} symbols", symbols.Length);

        var perSymbol = new List<EarningsUpdateResult>(symbols.Length);
        int succeeded = 0, skipped = 0, failed = 0;

        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await UpdateForSymbolAsync(symbol, ct);
                perSymbol.Add(result);
                if (result.Skipped) skipped++;
                else succeeded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                perSymbol.Add(new EarningsUpdateResult(symbol, 0, Skipped: true, SkipReason: "ERROR"));
                await _errorSink.RecordAsync(BuildErrorRecord(symbol, ex), ct);
                _logger.LogWarning(ex, "Failed to update earnings for {Symbol}", symbol);
            }
        }

        var totalDates = perSymbol.Sum(r => r.DatesStored);

        _logger.LogInformation(
            "EarningsUpdater.UpdateAllAsync complete: {Ok} succeeded, {Skipped} skipped, {Failed} failed, total dates: {Total}",
            succeeded, skipped, failed, totalDates);

        return new EarningsUpdateAllResult(succeeded, skipped, failed, totalDates, perSymbol);
    }

    /// <summary>
    /// Pre-load all earnings dates from DB into a per-symbol dictionary.
    /// Used by the backtester (Stage 9) to avoid per-day DB queries inside
    /// the simulation loop.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<DateOnly>>> LoadEarningsBySymbolAsync(
        CancellationToken ct = default)
    {
        await EnsureConnectionOpenAsync(ct);

        const string sql = @"
            SELECT Symbol, EarningsDate
            FROM EarningsDates
            ORDER BY Symbol, EarningsDate";

        var rows = await _conn.QueryAsync<EarningsRow>(sql);

        var working = new Dictionary<string, List<DateOnly>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!working.TryGetValue(row.Symbol, out var list))
            {
                list = new List<DateOnly>();
                working[row.Symbol] = list;
            }
            list.Add(row.EarningsDate);
        }

        // Build the IReadOnlyList-typed dictionary explicitly. Dictionary<,>
        // is NOT variant in its value type, so we have to copy.
        var result = new Dictionary<string, IReadOnlyList<DateOnly>>(StringComparer.Ordinal);
        foreach (var (symbol, list) in working)
        {
            result[symbol] = list;
        }
        return result;
    }

    private sealed class EarningsRow
    {
        public string Symbol { get; set; } = "";
        public DateOnly EarningsDate { get; set; }
    }

    // -------- Internals --------

    private async Task EnsureConnectionOpenAsync(CancellationToken ct)
    {
        if (_conn.State == ConnectionState.Open) return;
        if (_conn is System.Data.Common.DbConnection dbc)
            await dbc.OpenAsync(ct);
        else
            _conn.Open();
    }

    private static ErrorRecord BuildErrorRecord(string symbol, Exception ex)
    {
        var rec = ErrorRecordFactory.FromException(
            ex, Severity.Recoverable, nameof(EarningsUpdaterService));
        rec.Context["symbol"] = symbol;
        return rec;
    }
}

public sealed record EarningsUpdateResult(
    string Symbol,
    int DatesStored,
    bool Skipped,
    string? SkipReason);

public sealed record EarningsUpdateAllResult(
    int Succeeded,
    int Skipped,
    int Failed,
    int TotalDatesStored,
    IReadOnlyList<EarningsUpdateResult> PerSymbol);