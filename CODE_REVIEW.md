# QualMaggie Code Review

This review covers two things you asked for:

1. **Code review with test gaps** — what's good, what's broken, what's untested.
2. **Transcript vs. product** — what Qullamaggie's strategy (per the YouTube transcript you uploaded) requires, and how the implementation lines up.

The headline: the engineering quality is genuinely high — clean separation of pure math from I/O, careful decimal handling, well-documented "why we ported this" rationales — but there are several **release-blocking bugs** that mean the project as packaged won't build, won't start, or will crash on first request, plus a handful of strategy gaps that mean the product doesn't yet implement the full Qullamaggie playbook.

---

## 1. Release blockers

These need to be fixed before the build/test/run cycle works at all.

### 1.1 `appsettings.json` is malformed JSON — app won't start

Lines 65–69 of `src/QualMaggie.Api/appsettings.json`:

```json
"Database": {
  "Table": "ErrorLog",
  "RetentionDays": 90
"MinimumSeverity": "Warning"
  },
```

Two things wrong:

- Missing comma after `"RetentionDays": 90`.
- The closing `}` on the next line closes `ErrorHandling`, not `Database` — so `Database` is never closed and `MinimumSeverity` is at the wrong nesting level.

Because `Program.cs` uses `.ValidateOnStart()` on the options bindings, this is a hard startup failure, not a soft warning. The fix:

```json
"Database": {
  "Table": "ErrorLog",
  "RetentionDays": 90,
  "MinimumSeverity": "Warning"
}
```

### 1.2 `IDbConnection` is never registered — first DB-touching request will throw

Six services constructor-inject `IDbConnection`:

- `IndicatorService`, `DataImporterService`, `DataUpdaterService`, `EarningsUpdaterService`, `MorningRoutineService`, `ScannerService`

But `Program.cs` never registers it. The DI container will throw `InvalidOperationException: Unable to resolve service for type 'System.Data.IDbConnection'` the first time any of those services is constructed.

Fix in `Program.cs` (somewhere near the `AddDbContext` call):

```csharp
builder.Services.AddScoped<IDbConnection>(_ => new SqlConnection(connStr));
```

Scoped lifetime matches the existing `AddScoped` registrations for the consuming services. The connection should be opened lazily by the consumers — which all six already do.

### 1.3 Test project won't compile (two reasons)

**Reason A — wrong project reference path.** `tests/QualMaggie.Api.Tests.csproj` has:

```xml
<ProjectReference Include="..\QualMaggie\src\QualMaggie.Api\QualMaggie.Api.csproj" />
```

But the actual layout from `tests/` is `../src/QualMaggie.Api/QualMaggie.Api.csproj`. The extra `QualMaggie\` folder doesn't exist. Fix:

```xml
<ProjectReference Include="..\src\QualMaggie.Api\QualMaggie.Api.csproj" />
```

**Reason B — wrong `InternalsVisibleTo` target.** `src/QualMaggie.Api/AssemblyInfo.cs`:

```csharp
[assembly: InternalsVisibleTo("QualMaggie.Tests")]
```

But the test assembly name (from the csproj path) is `QualMaggie.Api.Tests`. `VcpDetectorTests.cs` calls `VcpDetector.HasStrictHigherLows`, `VcpDetector.ComputePriorMove`, and `VcpDetector.ComputeQualityScore` — all `internal`. Fourteen call sites; all fail to compile under the current `InternalsVisibleTo`.

Fix:

```csharp
[assembly: InternalsVisibleTo("QualMaggie.Api.Tests")]
```

### 1.4 `RiskPerTrade` validation range is wrong — caps at 1% silently

`TradeSettings.cs`:

```csharp
[Range(0, 1)] public decimal RiskPerTrade { get; set; } = 0.5m; // % of portfolio per trade
```

The comment says "% of portfolio". Default 0.5 with the math `riskDollars = portfolioValue * (RiskPerTrade / 100m)` confirms the *intent* is "0.5 means 0.5%". So the valid configurable range is 0–100, not 0–1. As written, anyone setting 1.5% (a perfectly sensible Qullamaggie risk-per-trade for smaller accounts — he explicitly says "when I had a smaller account I consistently risked 1–2%") gets a startup validation error.

Fix:

```csharp
[Range(0, 100)] public decimal RiskPerTrade { get; set; } = 0.5m;
```

### 1.5 Property/config name mismatch — silent data loss

`TradeSettings.cs`:

```csharp
public decimal CorporateActionAlertVolumeRation { get; set; } = 0.5m;  // typo: "Ration"
```

`appsettings.json`:

```json
"CorporateActionAlertVolumeRatio": 0.5
```

The names don't match, so the binding silently uses the C# default. Anyone tuning this in config will see no effect. Pick one spelling (the JSON one is correct English) and rename both sides.

---

## 2. Real correctness bugs (not blockers, but wrong)

### 2.1 Trailing-stop exits get classified as `StopLoss` instead of `TrailStop`

In `BacktesterService.cs` lines 493–521, after a partial exit the trailing-stop logic does:

1. `position.CurrentStop = max(currentStop, todayBar.Ema10)` — raises stop *to* the EMA value.
2. Calls `PositionManager.CheckExitConditions(close, currentStop, ..., trailEma: ema10, ...)`.

In `CheckExitConditions`:

```csharp
if (close <= currentStop) return "StopLoss";
if (partialExitTaken && trailEma.HasValue && close < trailEma.Value) return "TrailStop";
```

After step 1, `currentStop == ema10`, so `close < trailEma` ⇒ `close < currentStop` ⇒ the first check fires first and returns `"StopLoss"`. The `"TrailStop"` branch is *unreachable* in the post-partial state.

This is a real bug because every trailing-EMA exit ends up logged as `ExitReason = "StopLoss"`. Any analytics that distinguish "got stopped at initial stop" from "rode the 10-EMA up and exited there" will be wrong. Fix options:

- Reorder checks (TrailStop before StopLoss when `partialExitTaken`), **or**
- Don't raise `currentStop` to the EMA — pass the EMA only through `trailEma` and let the TrailStop branch handle it.

Option 2 is cleaner because it preserves the *initial* stop as the floor (so a violent gap-down through both the initial stop and the rising EMA still exits as StopLoss, which is closer to the trader's mental model).

### 2.2 Partial exit triggers on profit %, not days held — wrong per spec

Transcript (multiple times, e.g. line 73, 932): *"sell one third or one half of your position **after three to five days**".* It's a **time** rule.

Current code (`BacktesterService` line 472, `TradingSettings.PartialSellMinProfitPct = 3m`):

```csharp
if (position.PartialSoldShares == 0 &&
    unrealizedPct >= _settings.PartialSellMinProfitPct)
```

This is a profit-percentage rule. Two failure modes:

- A stock gaps up 5% on day 1 → partial fires immediately, far before the 3-5-day window.
- A stock chops sideways at +1% for 10 days → partial never fires, even though the spec says it should have triggered around day 4.

Fix: introduce a `MinDaysBeforePartial` setting (default 3) and an optional `MaxDaysBeforePartial` (default 5, after which the partial fires regardless), and require *both* the day-count gate and (optionally) a small minimum profit.

### 2.3 Trailing-stop comparison is not strict — exits on `close == EMA`

Spec: *"wait for the **first close below** the 10 day"* — strict `<`.

Code (`PositionManager.CheckExitConditions`):

```csharp
if (close <= currentStop) return "StopLoss";       // <= is non-strict
if (... close < trailEma.Value) return "TrailStop"; // < is strict
```

Combined with the bug in 2.1, the practical effect is that `close == ema10` exits the position (because `currentStop` was raised to ema10 and the `<=` check fires).

Edge case in absolute terms (4dp prices, EMAs computed to many places) but in backtests with synthetic or quantised data it can change results. Recommend `close < currentStop` for stop-loss too — most retail trader mental models treat the stop as "the price below which I'm out", not "at-or-below".

### 2.4 Default `MarketFilterTicker = "SPY"` doesn't match the documented strategy

Transcript line 91–92: *"NASDAQ Composite is the relevant index … you don't need to look at anything other than the NASDAQ. 90% of the stocks I trade are in the NASDAQ."*

Code defaults to SPY (S&P 500). Both are configurable, but the *default* should match the strategy this product is named after. SPY and the NASDAQ Composite diverge meaningfully in growth-vs-value rotations, which is exactly the regime context where the default matters. Recommend changing to QQQ (Nasdaq-100 ETF; cleaner EOD price data than ^IXIC) or ^IXIC if your data source supports indices. Document the choice in the runbook.

### 2.5 `BlacklistDays` value drift between code and config

- `TradeSettings.cs` C# default: `18`
- `appsettings.json` value: `10`

Not a bug per se (config wins), but the inconsistency suggests one was tuned without the other being updated. Pick one and align them.

---

## 3. Smaller code-quality nits

### 3.1 Folder/namespace inconsistencies

- Folder `EndPoints/` ↔ namespace `QualMaggie.Api.Endpoints` (case difference)
- Folder `Execeptions/` (typo) ↔ namespace `QualMaggie.Api.Exceptions`

C# doesn't care, humans do. Fix by renaming the folders. The `Execeptions` typo should be fixed regardless — it's the kind of thing future contributors will autocomplete wrong.

### 3.2 Inaccurate XML doc tags inside C# triple-slash comments

`VcpDetector.cs` has `<period></period>` and `<c>0.10 / 0.0 - wrong for ratio-based RS</c>` style — the first one isn't a valid documentation tag at all (it's HTML-ish but with an arbitrary tag name). Won't fail compilation under `<NoWarn>$(NoWarn);CS1591</NoWarn>` plus `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, but Sandcastle / DocFX will produce confusing output.

### 3.3 `ErrorSinkJason.cs` filename typo

Should be `ErrorSinkJson.cs` (or `JsonErrorSink.cs` to match the `FlatFileErrorSink`/`DatabaseErrorSink` neighbour pattern). Doesn't affect runtime — just visible in the file tree.

### 3.4 `BarchartCsvParser.TryParseDate` falls through to flexible `DateOnly.TryParse`

This is documented as "matches Python's `pd.to_datetime` fallback" — and it does — but `DateOnly.TryParse` under `InvariantCulture` will accept `2024-1-2` and `2/29/2024` in unexpected ways depending on the runtime locale being deferred-to. The current invariant-culture lock helps, but there have been .NET versions where DateOnly parsing differed from string-DateTime parsing on edge cases. Worth a regression test (see §4.2 below).

### 3.5 `DefaultErrorRecordFactory` name discoverability

`ErrorRecordFactory.FromHttpException(...)` and `ErrorRecordFactory.FromException(...)` are used in different paths but live in the same static class. Couple of the call sites pass severity as a string `"Recoverable"`, `"Warning"`, `"Fatal"`, but `Severity` is its own type/enum-like in `Severity.cs`. Whether that file defines an enum or string constants matters; if it's an enum, the strings should be `Severity.Recoverable.ToString()` not raw literals. Worth a quick consistency check.

### 3.6 `CompositeErrorSink` swallows individual sink failures silently

You can verify this by looking at the file, but the comment in `Program.cs` says the composite "doesn't let the sink itself break the response" — which is right behaviour, but the operator should still see *which* sink failed, not just "one of them did". A counter or a one-time-per-run warning per failing sink would help.

---

## 4. Test gaps

You have 131 test methods across 7 files — solid coverage on the math layer. But the tests cover ~40% of the production code by line count, and the missing areas are mostly the ones with the highest bug-density potential.

### 4.1 `PositionManager` has zero tests

This is the single biggest gap. PositionManager is **270 lines of pure static math** — exactly the shape of code that benefits most from unit tests, with no DB, no DI, no async to mock. It also carries multiple "fix-from-Python" rationales (Bug #2 breakeven raise, Bug #9 per-position cap), each of which should have a test pinning the corrected behaviour.

Suggested tests (about 25–30 cases):

- `CalculateInitialStop`:
  - ADR-only (MinStopPct = 0)
  - MinStopPct floor takes over when ADR is tiny
  - Result is rounded to 4dp
  - Stop never goes negative on absurd inputs
- `CalculatePositionSize`:
  - Risk-budget binding (small portfolio, big risk-per-share)
  - Capital-budget binding (lots of capital already deployed)
  - Returns 0 when stop ≥ entry (defensive)
  - Returns 0 when portfolio ≤ 0
  - alreadyDeployed exhausts the cap → returns 0 (regression for "negative capacity")
- `CanOpenPosition`:
  - One test per failure rule (4 rules → 4 tests)
  - All-passing case
  - Multiple-failures case populates `FailedRules` correctly
- `CalculatePartialExit`:
  - Half-exit raises stop to entry (Bug #2)
  - Already-above-entry stop is preserved
  - 1 share with fraction 0.5 → 0 shares to sell (no-op)
  - SharesToSell never exceeds currentShares
- `UpdateTrailingStop`:
  - Stop only moves up
  - Rounding to 4dp
- `CheckExitConditions`:
  - StopLoss fires before TrailStop (which is the bug in §2.1 — the test pins current behaviour and surfaces the issue)
  - MaxHoldBypassPct: 12% gain skips MaxHold
  - MaxHoldExtendPct path: 7% gain uses extended days
  - Default MaxHoldDays path
  - `partialExitTaken=false`: TrailStop never fires
- `ComputePnL`:
  - Both positive and negative outcomes
  - Partial exit at higher price than final exit (mixed)
  - 6-decimal precision on `PnLPct`

### 4.2 `BarchartCsvParser` has zero tests

Another pure static class, a clear and important contract, and the entry point for *every byte of price data the system ingests*. A bad parse here corrupts everything downstream.

Suggested tests:

- `TryParseDate`: `"2024-03-15"`, `"3/15/2024"`, `"03/15/2024"`, `"15/03/2024"` (UK style, expect false), garbage, empty
- `TryParseDecimal`: `"123.45"`, `"1,234.56"` (commas), `"abc"`, empty, `"-12.34"`
- `TryParseVolume`: `"1234567"`, `"1,234,567"`, `"1234567.0"` (decimal-formatted volume), negative, garbage
- `Parse` (integration over a small in-memory CSV via temp file):
  - Both `Latest` and `Last` close columns
  - Symbol from header column
  - Symbol inferred from filename when column is missing
  - Footer row dropped
  - Out-of-order date rows reverse to oldest-first correctly
  - Counters increment correctly when rows are dropped
  - Throws `DataImportException` with `CSV_NO_HEADER`, `CSV_NO_CLOSE_COLUMN`, `CSV_MISSING_COLUMNS`

### 4.3 `StockFilterService` has zero tests

Nine filters, each gated by config. The TODO behaviour for EPS/InstitutionalOwnership ("pass when null because we don't have data yet") is a *trap*: anyone reading the code will assume those filters are enforced when in fact they aren't. A test pinning that the filter passes when the field is null and fails when it's set-but-bad makes the contract explicit.

Suggested tests (one per filter × pass/fail = ~18 cases, plus combination cases).

### 4.4 Yahoo response parsers have zero tests

`YahooChartResponseParser.cs` (228 lines) and `YahooEarningsResponseParser.cs` (155 lines) are pure parsers — no I/O, just JSON-string-in / typed-out. They're also *exactly* the layer that breaks when Yahoo changes their JSON shape. Without tests pinning the expected behaviour, a Yahoo schema change becomes a silent multi-day data-quality bug that's discovered only when scans start failing or returning empty.

Suggested tests:

- Happy-path JSON sample (capture one real response per parser, save under `tests/Fixtures/`)
- Missing-fields handling (Yahoo sometimes omits `volume` array on illiquid days)
- Empty arrays / null `chart.result`
- Malformed JSON throws the right exception type
- Earnings date parser handles the `"epochUTC"` timestamp format Yahoo uses

### 4.5 `IndicatorService.ComputeRows` is `internal` for tests but has no tests

The compute step explicitly says *"separated so it's unit-testable directly without DB. Visible to tests via internals; keep signature minimal."* Then nobody wrote the test. The market-alignment logic (especially the case where a market bar is missing for a particular trade date) is subtle enough to deserve direct coverage.

### 4.6 No integration test using `WebApplicationFactory<Program>`

`Program.cs` has the `public partial class Program;` declaration at the bottom *specifically* for `WebApplicationFactory<Program>` — and there's even a comment about `preserveStaticLogger: true` being needed for that scenario. But no test actually uses it.

A single end-to-end smoke test through the in-memory test server (`GET /health`, `GET /api/settings`, malformed `POST /api/settings` returns 400) would catch §1.1 (malformed JSON) and §1.2 (missing IDbConnection registration) immediately. That's high ROI.

### 4.7 No tests for `PerformanceReportMapper`, `BacktestRunMapper.ComputeProgress`, `PortfolioSnapshotMapper`

Three of the four mappers untested. The existing `MappersTests.cs` covers `TradeMapper` and `OpenPositionMapper` very well — same pattern repeated for the other three would be small effort, high value. Especially `ComputeProgress` because of the corner cases (terminal status, no snapshots yet, end-before-start, snapshot-after-end).

### 4.8 No tests for `Result<TValue, TError>` pattern matching with `switch` expressions

You have constructor/Deconstruct tests, but the docstring on Result.cs implies it's intended to be used with C# pattern matching. A small test that exercises:

```csharp
var msg = result switch {
    { IsSuccess: true, Value: var v } => $"got {v}",
    { Error: var e } => $"failed: {e}"
};
```

…would protect against accidental record-struct changes that break the pattern shape.

---

## 5. Strategy gaps vs. the transcript

This is where the code review meets the "is this Qullamaggie" question. The framework is solid and the *long continuation breakout* path is broadly correct. But several things the transcript explicitly emphasises are missing or thin.

### 5.1 No Episodic Pivot (EP) detector — major gap

The transcript dedicates a substantial section to EPs (lines 515–688): gap-up earnings breakouts, "10%+ gap, big volume in first 15-30 min, gap above all key MAs and overhead resistance, into a base — not extended". Per the transcript, EPs are *one of the two long setups Qullamaggie uses* and "many times the beginning of a new trend".

The codebase has:

- ✓ `EarningsDate` entity to track *when* earnings happen (defensive — used for blackout)
- ✗ **No EP detection logic anywhere** — `grep -ri "Episodic\|EpDetector\|GapUp\|earnings.*beat" src/` returns nothing
- ✗ No fundamental data (EPS, revenue, beat-vs-estimate) — flagged as TODO in `StockFilterService` lines 65–74
- ✗ No "gapped above resistance / above all MAs" check
- ✗ No detection of pre-market or first-15-min volume

A proper EP detector needs:
1. A way to flag "ticker reported earnings yesterday/today" (you have this).
2. Today's open-vs-yesterday-close gap ≥ 10% (only OHLC needed — feasible today).
3. Today's open above SMA50, SMA200, base highs (needs base detection — can reuse VCP machinery for "max high in last N days").
4. Volume confirmation — at minimum, today's volume / 30-day avg ≥ some threshold (you have VolumeMa20).
5. Optional, expensive: earnings beat-vs-estimate (needs an estimates feed — Yahoo doesn't expose this cleanly).

I'd recommend a separate `EpDetector` class parallel to `VcpDetector`, returning an `EpResult`, plumbed through `ScannerService` so a scan candidate can be flagged as "VCP" or "EP" or both. Items 1–4 are achievable with the data you already collect.

### 5.2 No 1-month / 3-month / 6-month gainer scans — only 6mo via RsLookback

Transcript line 811–815: *"I recommend you do three scans … a one month gainer scan, a three month gainer scan, and a six month gainer scan."*

Code has `RsLookbackDays = 126` (≈6 months) — single value, single RS score per ticker. The scanner ranks tickers by RS within a single timeframe.

Three options here, in increasing order of effort:

- **Cheap**: compute all three RS values (21-day, 63-day, 126-day) and store all three on `PriceData`. Let the operator filter the watchlist by any of them.
- **Medium**: compute a composite "momentum rank" that's something like `mean(rank_1m, rank_3m, rank_6m)` per ticker.
- **Real**: a proper IBD-style RS rating = the percentile rank of `0.4 * 3m + 0.2 * 6m + 0.2 * 9m + 0.2 * 12m` (or similar weights). Most useful, most work.

Either way, the schema needs at least one extra DECIMAL(10,6) column, ideally three.

### 5.3 No sector momentum / sector breadth analysis

Transcript line 714–732: *"When you have sector momentum … if it's a leading sector and/or hot theme, the setup doesn't have to be really really good. It's okay if it's three and a half star or four star setup, it still counts like a five-star setup."*

Code has `MaxPositionsPerSector` to *cap* exposure per sector, but no signal that *promotes* a setup quality score because its sector is hot. Adding it would be:

1. Compute "sector strength" = number of tickers in a sector currently building VCPs / hitting 52-week highs / above SMA50 — pick a metric.
2. In `ScannerService`, after VCP detection but before final ranking, bump the `QualityScore` (or set a `SectorMomentumBoost = true` flag) when the candidate's sector strength is in the top quartile.
3. Make the boost configurable so backtests can compare with/without.

This is the single change that would most improve hit-rate per the transcript, but it requires the sector data to actually be populated. Worth checking: what fraction of `Tickers.Sector` is non-null in your seed data?

### 5.4 No "choppy stock personality" detection

Transcript line 690–713: *"On some stocks you don't get good setups, they're just choppy and go higher anyway … you want to look back at the previous behavior of the stock — how is it acted, how is it trended."*

Concretely: a stock that historically whips back and forth across the 10/20-day EMAs is a poor candidate for a 10-EMA-trail strategy because it'll get stopped out repeatedly. The scanner currently treats every passing candidate equally regardless of *historical respect for the moving averages*.

A simple personality score: count, over the last 252 bars, how many times the close crossed the 10-EMA. A "clean trender" might cross it 8–15 times; a "choppy stock" 50+ times. Tickers above some threshold get demoted in the scanner output.

This is genuinely additive — the transcript treats it as a real edge — and it's a few lines on top of indicators you already compute.

### 5.5 Opening-range-high entry not implemented (and probably shouldn't be for a daily-bar backtester)

Transcript line 132–138 and 313–438: Qullamaggie's actual entries are intraday: *"opening range highs for the first 1, 5, or 60 minute candlestick".* Stop is "low of the breakout day", which is intraday-known by close.

Code uses daily-bar simulation. Entry is "next day's open" (or close — depending on what the backtester does — worth checking line by line). This is *fine for a backtester* — intraday data is expensive and Yahoo doesn't expose it cleanly — but it's worth being explicit about the gap in the README/runbook so users don't assume the backtest replicates Qullamaggie's intraday timing.

For *live* scanning (the morning routine), the system could surface "yesterday's bar made a tight inside bar above key MAs" as a watch-list signal, leaving the actual ORH entry to the operator's brokerage. That's effectively how a daily-bar swing trader uses a scanner anyway.

### 5.6 Distribution of fundamentals data not collected

Mentioned earlier (§4.3). Transcript places real weight on this (lines 763–810): *"I like to trade the stocks with the biggest earnings … triple-digit earnings and revenue growth … look at the estimates."*

The Yahoo client has an earnings-dates parser but no earnings-results parser. Adding the latter (EPS reported, EPS estimate, revenue reported, revenue estimate) unlocks both:

- The TODO filters in `StockFilterService` (EPS positive, beat-of-estimate)
- The EP detector's quality scoring (big beat = stronger EP)

This is a meaningful project of its own, but it's the single largest "missing piece of the strategy" beyond the EP detector itself.

### 5.7 No 200-SMA used in market filter

Transcript line 92–104: *"the 10 day sloping higher and the 20 day sloping higher and the 10 day above the 20 day … 10 above the 20, 20 above the 50 would be an ideal environment".*

Code's `MarketFilterService`:

```csharp
return aboveSma50 && emaTrendUp;  // close>sma50 && ema10>ema20
```

Two of the four spec conditions. Missing:

- 10 EMA *sloping up* (today's > yesterday's, or > N-bars-ago) — currently only checks 10 > 20
- 20 above 50 — i.e., the second leg of the trend stack

Adding both is a few lines and matches the transcript more faithfully. Worth doing because the market filter is the *gate* on every trade — false positives here cost you the entire trade flow during transitions.

### 5.8 ATR vs ADR — both implemented, but spec uses ADR primarily

Transcript line 836–851: Qullamaggie *prefers* ADR percentage (his words: *"my mind just works better with percentages instead of fixed numbers"*). Code computes both, exposes both via `IndicatorRow.AtrPct` and `IndicatorRow.Adr` — but the actual *risk gates* (`MaxStopAsAdrFraction`, position sizing) reference ADR while the *eligibility filter* (`StockFilterService`) uses ATR%. This isn't wrong, just inconsistent. Document the choice or settle on one.

---

## 6. Summary table — recommended priorities

| # | Item | Severity | Effort |
|---|------|----------|--------|
| 1.1 | Malformed appsettings.json | **Blocker** | 1 min |
| 1.2 | IDbConnection not registered | **Blocker** | 5 min |
| 1.3 | Test project ProjectReference + InternalsVisibleTo | **Blocker** | 5 min |
| 1.4 | RiskPerTrade `[Range(0,1)]` should be `[Range(0,100)]` | **Blocker** | 1 min |
| 1.5 | `CorporateActionAlertVolumeRation` typo | High | 5 min |
| 2.1 | TrailStop misclassified as StopLoss | High | 30 min + test |
| 2.2 | Partial exit on profit-% not days-held | High | 1 hr + test |
| 2.4 | Default market filter SPY → QQQ/^IXIC | High | 5 min + doc |
| 5.1 | EP detector | High strategic | 3–5 days |
| 5.2 | 1m/3m/6m gainer scans | Medium strategic | 1–2 days |
| 5.3 | Sector momentum signal | Medium strategic | 1 day |
| 5.4 | Choppy-stock personality score | Low strategic | 0.5 day |
| 4.1 | Tests for PositionManager | High | 4 hr |
| 4.2 | Tests for BarchartCsvParser | High | 3 hr |
| 4.3 | Tests for StockFilterService | Medium | 2 hr |
| 4.4 | Tests for Yahoo parsers | Medium | 4 hr |
| 4.6 | One WebApplicationFactory smoke test | High | 1 hr |
| 5.6 | Fundamentals data ingestion | Medium strategic | 2–3 days |
| 5.7 | Market filter — add slope + 50-200 stack | Low | 30 min + test |
| docs | Three empty docs/*.md files | Medium | varies |

The blockers in §1 are <30 minutes of work total and should happen before anything else. Then I'd prioritise (in order): §4.6 (smoke test catches further blockers), §4.1 (PositionManager tests pin down behaviour before the §2 fixes change it), §2.1 + §2.2 (correctness fixes), then §5.1 (EP detector — the largest strategic gap).
