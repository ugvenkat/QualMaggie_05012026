namespace QualMaggie.Api.Services;

/// <summary>
/// One scanner result for one ticker on one <c>asOfDate</c>. Fields map 1:1
/// to the JSON shape in spec §7 (camelCase serialization happens at the API
/// boundary).
/// 
/// <para>
/// Mutable for ergonomic construction by <see cref="ScannerService" /> - the
/// scanner builds the result over many sequential steps (load data -> run
/// filters -> run VCP -> compute risk -> compute rs_rank). A frozen record
/// would force every step to copy. The result is meant to be one-shot: build
/// it, return it, the caller doesn't mutate.
/// </para>
/// 
/// <para>
/// Decimals are used for prices and ratios (the discipline established in
/// stages 3+ - never go through <c>double</c> for monetary or rate values).
/// </para>
/// </summary>
public sealed class ScanResult
{
    // ---------------- Identity ----------------
    public required string Symbol { get; set; }
    public required string Sector { get; set; }
    public required string Exchange { get; set; }
    public required string IndexMembership { get; set; }
    public DateOnly SignalDate { get; set; }

    // ---------------- Core price + indicator snapshot ----------------
    public decimal Close { get; set; }

    public decimal? Sma50 { get; set; }
    public decimal? Sma200 { get; set; }
    public decimal? Ema10 { get; set; }
    public decimal? AtrPct { get; set; }
    public decimal? Adr { get; set; }
    public decimal? RsScore { get; set; }
    public decimal VolumeMa20 { get; set; }

    // ---------------- VCP detection result ----------------
    public string PatternDescription { get; set; } = "";        // "VCP (3 contractions)" or ""
    public string SignalStrength { get; set; } = "";           // "Fresh" | "Extended" | ""
    public decimal? PivotPoint { get; set; }                   // alias of PivotHigh
    public decimal? DistanceFromPivotPct { get; set; }         // 0-100 (negative = below)
    public int? NumContractions { get; set; }
    public decimal? TightestContractionPct { get; set; }       // 0-100
    public decimal? VolumeDryUpPct { get; set; }               // 0-100
    public decimal? PriorMovePct { get; set; }                 // 0-100
    public int? BaseLengthDays { get; set; }
    public int SetupQualityScore { get; set; }                 // 0-10
    public bool PreferredQuality { get; set; }
    public bool IsBreakoutCandidate { get; set; }

    // ---------------- Entry / risk ----------------
    public decimal? EntryPrice { get; set; }
    public decimal? StopLossPrice { get; set; }
    public decimal? StopLossPct { get; set; }                  // 0-100
    public decimal MaxStopAsAdrFraction { get; set; }
    public decimal RiskRewardRatio { get; set; } = 3m;
    public int? RecommendedShares { get; set; }
    public decimal? RecommendedPositionSizeUsd { get; set; }
    public decimal? MaxLossUsd { get; set; }

    // ---------------- Relative strength ----------------
    public int? RsRank { get; set; }                           // percentile 1-100
    public decimal? RsVsSpy6m { get; set; }                    // 0-100, can be negative
    public decimal? DistanceFrom52wHighPct { get; set; }
    public decimal? DistanceFrom200smaPct { get; set; }

    // ---------------- Earnings + macro ----------------
    public DateOnly? EarningsDate { get; set; }
    public int? DaysToEarnings { get; set; }
    public bool EarningsWarning { get; set; }
    public bool EarningsDataMissing { get; set; }             // spec §5.6 - UI shows warning icon.
    public bool FundamentalsDataMissing { get; set; }           // Eps / institutional ownership - UI shows warning icon.
    public bool MacroEventWarning { get; set; }

    // ---------------- Market context ----------------
    public string MarketStatus { get; set; } = "";             // "Healthy" | "Neutral" | "Weak"
    public bool SpyAbove50sma { get; set; }
    public bool Spy10emaAbove20ema { get; set; }

    public decimal? SectorStrengthPct { get; set; }

    public bool SectorMomentumBoost { get; set; }

    public bool EpDetected { get; set; }

    public int EpQualityScore { get; set; }
    public decimal? EpGapPct { get; set; }

    public decimal? EpVolumeSurge { get; set; }

    public decimal? EpBeatPct { get; set; }

    public decimal? Gain1mPct { get; set; }

    public decimal? Gain3mPct { get; set; }
    public decimal? Gain6mPct { get; set; }

    public bool GainerThresholdGated { get; set; }



    // ---------------- Filter outcome ----------------
    public List<string> FailedFilters { get; set; } = new();
}