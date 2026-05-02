
using System.Data;
using Dapper;
using QualMaggie.Api.Infrastructure.ErrorSinks;

namespace QualMaggie.Api.Services
{
    /// <summary>
    /// Fundamentals refresher for CODE_REVIEW.md §6.6 parallel to
    /// <see cref="EarningsUpdaterService"/>
    /// <list type="bullet">
    /// <item>Skip ETFs (sharing the existing <see cref="EarningsUpdaterService.SymbolsWithoutEarnings"/>
    /// list; ETFs don't have meaningful EPS, growth, or institutional
    /// ownership numbers anyway).</item>
    /// <item>Per ticker: <c>MERGE</c> upsert by TickerID, replacing every
    /// non-PK column on each refresh.</item>
    /// <item>Per-ticker failures are recorded and don't abort the batch.</item>
    /// </list>
    /// <para>
    /// Upsert (rather than delete-then-insert as in <c>EarningsUpdaterService</c>)
    /// <c>TickerFundamentals</c> has a 1:1 relationship to
    /// <c>Tickers</c> and a missing fundamentals row is meaningfully
    /// different from an outdated one (the scanner uses both signals).
    /// Doing delete-then-insert would briefly leave the row absent in the
    /// middle of a refresh - upsert keeps the row continuously valid.
    /// </para>
    /// <para>
    /// LastUpdatedAt is bumped to <c>SYSUTCDATETIME()</c> on every successful
    /// upsert, including when every Yahoo field came back null - this is
    /// intentional: "we tried Yahoo and got nothing useful" is information
    /// the scanner can act on (the user's UI can warn that fundamentals
    /// coverage is missing for a symbol).
    /// </para>
    /// </summary>
    public sealed class FundamentalsUpdaterService
    {
        private readonly IDbConnection _conn;
        private readonly YahooFinanceClient _yahoo;
        private readonly IErrorSink _errorSink;
        private readonly ILogger<FundamentalsUpdaterService> _logger;

        public FundamentalsUpdaterService(
            IDbConnection conn,
            YahooFinanceClient yahoo,
            IErrorSink errorSink,
            ILogger<FundamentalsUpdaterService> logger)
        {
            _conn = conn;
            _yahoo = yahoo;
            _errorSink = errorSink;
            _logger = logger;
        }

        /// <summary>
        /// Refresh the fundamentals row for one ticker. Returns a result that
        /// distinguishes "stored", "skipped", "no-data" so the morning-routine
        /// summary can give an honest count.
        /// </summary>
        public async Task<FundamentalsUpdateResult> UpdateForSymbolAsync(string symbol, CancellationToken ct = default)
        {
            symbol = symbol.ToUpperInvariant();

            if (EarningsUpdaterService.SymbolsWithoutEarnings.Contains(symbol))
            {
                _logger.LogDebug("{Symbol}: skipped (ETF / no fundamentals)", symbol);
                return new FundamentalsUpdateResult(symbol, Stored: false, Skipped: true, SkipReason: "ETF");
            }

            await EnsureConnectionOpenAsync(ct);

            // Resolve TickerID once. If the symbol isn't in our universe at all,
            // we have nowhere to write; return a skipped result so the morning
            // routine doesn't treat it as an error.
            var tickerId = await _conn.ExecuteScalarAsync<int?>(
                "SELECT TickerID FROM Tickers WHERE Symbol = @Symbol",
                new { Symbol = symbol });

            if (tickerId is null)
            {
                _logger.LogWarning("{Symbol}: not in Tickers table; skipping fundamentals refresh", symbol);
                return new FundamentalsUpdateResult(symbol, Stored: false, Skipped: true, SkipReason: "NotInUniverse");
            }

            var json = await _yahoo.GetFundamentalsAsync(symbol, ct);
            var snapshot = YahooFundamentalsResponseParser.Parse(symbol, json);

            if (!snapshot.HasAnyData)
            {
                _logger.LogInformation("{Symbol}: Yahoo returned no fundamentals data", symbol);
                // still upsert with all-null values + bumped LastUpdatedAt so
                // the scanner can see "we tried, got nothing" vs "we never tried"
            }

            // SQL Server MERGE for idempotent upsert keyed on TickerID.
            // The 1:1 cardinality (TickerID is PK on TickerFundamentals) means
            // we won't ever match more than one row.
            const string upsertSql = @"
                MERGE INTO TickerFundamentals AS target
                USING (SELECT
                    @TickerId                   AS TickerID,
                    @Eps                        AS Eps,
                    @EpsEstimate                AS EpsEstimate,
                    @EpsGrowthPct               AS EpsGrowthPct,
                    @RevenueGrowthPct           AS RevenueGrowthPct,
                    @InstitutionalOwnershipPct  AS InstitutionalOwnershipPct
                ) AS src
                ON (target.TickerID = src.TickerID)
                WHEN MATCHED THEN UPDATE SET
                    Eps                         = src.Eps,
                    EpsEstimate                 = src.EpsEstimate,
                    EpsGrowthPct                = src.EpsGrowthPct,
                    RevenueGrowthPct            = src.RevenueGrowthPct,
                    InstitutionalOwnershipPct   = src.InstitutionalOwnershipPct,
                    LastUpdatedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (
                    TickerID, Eps, EpsEstimate, EpsGrowthPct, 
                    RevenueGrowthPct, InstitutionalOwnershipPct, LastUpdatedAt
                ) VALUES (
                    src.TickerID, src.Eps, src.EpsEstimate, src.EpsGrowthPct, 
                    src.RevenueGrowthPct, src.InstitutionalOwnershipPct, SYSUTCDATETIME()
                );";

            await _conn.ExecuteAsync(upsertSql, new
            {
                TickerId = tickerId.Value,
                Eps = snapshot.Eps,
                EpsEstimate = snapshot.EpsEstimate,
                EpsGrowthPct = snapshot.EpsGrowthPct,
                RevenueGrowthPct = snapshot.RevenueGrowthPct,
                InstitutionalOwnershipPct = snapshot.InstitutionalOwnershipPct,
            });

            _logger.LogInformation(
                "{Symbol}: fundamentals upserted (anyData={AnyData})",
                symbol, snapshot.HasAnyData);

            return new FundamentalsUpdateResult(symbol, Stored: true, Skipped: false, SkipReason: null);
        }

        /// <summary>
        /// Refresh fundamentals for every active ticker. Per-ticker failures
        /// are recorded and don’t abort the batch. ETFs are skipped silently.
        /// </summary>
        public async Task<FundamentalsUpdateAllResult> UpdateAllAsync(CancellationToken ct = default)
        {
            await EnsureConnectionOpenAsync(ct);

            var symbols = (await _conn.QueryAsync<string>(
                "SELECT Symbol FROM Tickers WHERE IsActive = 1"))
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            _logger.LogInformation("FundamentalsUpdater.UpdateAllAsync: processing {Count} symbols", symbols.Length);

            var perSymbol = new List<FundamentalsUpdateResult>(symbols.Length);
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
                    perSymbol.Add(new FundamentalsUpdateResult(symbol, Stored: false, Skipped: true, SkipReason: "ERROR"));
                    await _errorSink.RecordAsync(BuildErrorRecord(symbol, ex), ct);
                    _logger.LogWarning(ex, "Failed to update fundamentals for {Symbol}", symbol);
                }
            }

            _logger.LogInformation(
                "FundamentalsUpdater.UpdateAllAsync complete: {Ok} succeeded, {Skipped} skipped, {Failed} failed",
                succeeded, skipped, failed);

            return new FundamentalsUpdateAllResult(succeeded, skipped, failed, perSymbol);
        }

        /// <summary>
        /// Pre-load the entire <see cref="TickerFundamentals"/> table into a
        /// per-TickerID dictionary. Used by <see cref="ScannerService"/> so
        /// the per-ticker scan loop doesn’t issue an extra DB round-trip per
        /// ticker.
        /// </summary>
        public async Task<IReadOnlyDictionary<int, FundamentalsSnapshot>> LoadFundamentalsByTickerIdAsync(
            CancellationToken ct = default)
        {
            await EnsureConnectionOpenAsync(ct);

            const string sql = @"
                SELECT TickerID, Eps, EpsEstimate, EpsGrowthPct,
                       RevenueGrowthPct, InstitutionalOwnershipPct
                FROM TickerFundamentals";

            var rows = await _conn.QueryAsync<FundamentalsRow>(sql);

            var result = new Dictionary<int, FundamentalsSnapshot>();
            foreach (var row in rows)
            {
                result[row.TickerID] = new FundamentalsSnapshot(
                    Eps: row.Eps,
                    EpsEstimate: row.EpsEstimate,
                    EpsGrowthPct: row.EpsGrowthPct,
                    RevenueGrowthPct: row.RevenueGrowthPct,
                    InstitutionalOwnershipPct: row.InstitutionalOwnershipPct);
            }

            return result;
        }

        private sealed class FundamentalsRow
        {
            public int TickerID { get; set; }
            public decimal? Eps { get; set; }
            public decimal? EpsEstimate { get; set; }
            public decimal? EpsGrowthPct { get; set; }
            public decimal? RevenueGrowthPct { get; set; }
            public decimal? InstitutionalOwnershipPct { get; set; }
        }

        // ------- Internals -------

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
                ex, Severity.Recoverable, nameof(FundamentalsUpdaterService));
            rec.Context["symbol"] = symbol;
            return rec;
        }
    }
        /// <summary>One per-symbol fundamentals refresh result.</summary>
        public sealed record FundamentalsUpdateResult(
            string Symbol,
            bool Stored,
            bool Skipped,
            string? SkipReason);

        /// <summary>Roll-up of <see cref="FundamentalsUpdaterService.UpdateAllAsync"/>.</summary>
        public sealed record FundamentalsUpdateAllResult(
            int Succeeded,
            int Skipped,
            int Failed,
            IReadOnlyList<FundamentalsUpdateResult> PerSymbol);
    
}
