using System.ComponentModel.DataAnnotations;

namespace QualMaggie.Api.Configuration;

/// <summary>
/// All strategy-affecting trading settings. Bound from the "Trading" section
/// of appsettings.json. This object is what gets serialized into
/// <c>BacktestSettingsJson</c> at the start of each run — see Section 5.7 of the spec.
/// </summary>
public sealed class TradingSettings
{
	// Portfolio sizing
	[Range(0.001, double.MaxValue)] public decimal PortfolioSize { get; set; } = 100000m;
	[Range(0, 100)] public decimal RiskPerTrade { get; set; } = 0.5m; // % of portfolio per trade       //Venkat check if this should 1 or 100.
	[Range(0, 100)] public int MaxOpenPositions { get; set; } = 20;
	[Range(0, 100)] public decimal MaxCapitalDeployedPct { get; set; } = 50m;
	[Range(0, 100)] public decimal MaxPositionPct { get; set; } = 25m; // per-position cap as % of portfolio

	// Position management
	[Range(0, 1)] public decimal PartialExitFraction { get; set; } = 0.5m;
	[Range(0, 100)] public decimal StopLossAdrMultiplier { get; set; } = 1.5m;
	[Range(0, 100)] public decimal MinStopPct { get; set; } = 4m;

	// Hold period
	[Range(0, 1000)] public int MaxHoldDays { get; set; } = 20;
	[Range(0, 1000)] public int MaxHoldExtendedDays { get; set; } = 60;
	[Range(0, 100)] public decimal MaxHoldBypassPct { get; set; } = 10m;
	[Range(0, 100)] public decimal MaxHoldExtendPct { get; set; } = 5m;

	// Trailing stops
	[Range(0, 100)] public decimal TrailActivationPct { get; set; } = 3m;
	[Range(0, 100)] public decimal PartialSellMinProfitPct { get; set; } = 3m;
	[Range(0, 100)] public decimal WideTrailActivationPct { get; set; } = 8m;
	
	[Range(0, 1000)] public int MinDaysBeforePartial { get; set; } = 3;
    [Range(0, 1000)] public int MaxDaysBeforePartial { get; set; } = 5;

    // Stock filters
    [Range(0.01, 1000000)] public decimal MinStockPrice { get; set; } = 20m;
	[Range(1, long.MaxValue)] public long MinAvgVolume { get; set; } = 2_000_000;
	[Range(0.01, 100)] public decimal MinAtrPct { get; set; } = 2m;
	[Range(0.01, 100)] public decimal MaxAtrPct { get; set; } = 20m;
	[Range(0.01, 100)] public decimal MinInstitutionalOwnershipPct { get; set; } = 30m;
	[Range(1, 100)] public int MaxPositionsPerSector { get; set; } = 2;

		// Earnings / macro
	public bool EarningsHardBlock { get; set; } = true;
	[Range(1, 365)] public int EarningsWarningDays { get; set; } = 21;
	[Range(1, 365)] public int MacroEventWarningDays { get; set; } = 5;
	[Range(1, 365)] public int BlacklistDays { get; set; } = 10;

		// Universe management
	[Range(1, 365)] public int StaleTickerDays { get; set; } = 60;
	[Range(1, 240)] public int StrandedMergeAlertHours { get; set; } = 24;
	public bool EnableSma50Filter { get; set; } = false; // Off by default - see Section 14.2

		// Market filter
	[Required, StringLength(10, MinimumLength = 1)]
	public string MarketFilterTicker { get; set; } = "QQQ";

    // RS / breakout
    public bool RequireSma50AboveSma200 { get; set; } = false;
    public bool RequireEma10SlopeUp { get; set; } = false;

    [Range(5, 1000)] public int RsLookbackDays { get; set; } = 126;
	[Range(0.5, 10)] public decimal BreakoutVolumeFactor { get; set; } = 1.5m;

    public const decimal GainerThresholdDisabled = -10000m;
	[Range(1, 1000)] public int Gain1mLookbackDays { get; set; } = 21;
    [Range(1, 1000)] public int Gain3mLookbackDays { get; set; } = 63;
    [Range(1, 1000)] public int Gain6mLookbackDays { get; set; } = 126;

    [Range(-10000, 100000)] public decimal MinGain1mPct { get; set; } = GainerThresholdDisabled;
    [Range(-10000, 100000)] public decimal MinGain3mPct { get; set; } = GainerThresholdDisabled;
    [Range(-10000, 100000)] public decimal MinGain6mPct { get; set; } = GainerThresholdDisabled;


    // VCP detection
    [Range(1, 20)] public int VcpMinContractions { get; set; } = 2;
	[Range(1, 20)] public int VcpPreferredContractions { get; set; } = 3;
	[Range(0.01, 100)] public decimal VcpTightnessFactorPct { get; set; } = 25m;
	[Range(0.01, 100)] public decimal VcpMaxDepthPct { get; set; } = 35m;
	[Range(1, 100)] public int VcpMinDaysInBase { get; set; } = 10;
	[Range(1, 100)] public int VcpMaxDaysInBase { get; set; } = 60;

		// Setup quality
	[Range(1, 1000)] public decimal MinPriorMovePct { get; set; } = 30m;
	[Range(1, 1000)] public int PriorMoveLookbackDays { get; set; } = 126;
	[Range(0.01, 10)] public decimal MaxStopAsAdrFraction { get; set; } = 2m; // fixes Python 0.67 bug
	[Range(0, 10)] public int MinSetupQualityScore { get; set; } = 6;

    [Range(20, 1000)] public int ChoppyEmaCrossLookbackDays { get; set; } = 252;
    [Range(0, 200)] public int ChoppyEmaCrossThreshold { get; set; } = 30;
    [Range(0, 10)] public int ChoppyEmaCrossPenalty { get; set; } = 0;

    [Range(0, 5)] public int SectorMomentumQuartileBoost { get; set; } = 0;
    [Range(1, 100)] public int SectorMomentumMinTickersForRanking { get; set; } = 5;


    // Corporate action defensive detection
    [Range(0.01, 100)] public decimal CorporateActionAlertPctThreshold { get; set; } = 25m;
	[Range(0.01, 1)]    public decimal CorporateActionAlertVolumeRatio { get; set; } = 0.5m;

}

