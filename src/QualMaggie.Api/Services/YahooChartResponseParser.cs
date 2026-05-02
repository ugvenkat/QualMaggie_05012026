using System.Text.Json;
using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Services;

/// <summary>
/// Parses the JSON body returned by Yahoo Finance v8/finance/chart into a
/// list of adjusted OHLCV bars. Per spec Appendix B:
/// 
/// <para>
/// Auto-adjust math: for each bar i, <c>ratio = adjclose[i] / close[i]</c>.
/// New OHLC = old * ratio (close becomes adjclose verbatim). New volume = 
/// old / ratio rounded to long. This matches yfinance's
/// <c>history(auto_adjust=True)</c> behavior.
/// </para>
/// 
/// <para>
/// All numeric values are read as <c>decimal</c> (not double) to preserve
/// precision end-to-end. The decimal-precision discipline is the whole reason
/// for the C# port — see <see cref="BarchartCsvParser"/>.
/// </para>
/// </summary>
public static class YahooChartResponseParser
{
    /// <summary>One adjusted daily bar parsed from the chart response.</summary>
    public sealed record Bar(
        DateOnly TradeDate,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        long Volume);

    /// <summary>
    /// Parse a chart-API response body. Throws
    /// <see cref="ExternalDataException"/> with a typed error code on:
    ///   - typed Yahoo error (chart.error != null)
    ///   - missing/invalid result structure
    ///   - inconsistent array lengths (timestamp vs OHLCV vs adjclose)
    ///
    /// Returns an empty list if the response is well-formed but contains
    /// no bars (legitimate case for a brand-new symbol or a too-narrow range).
    /// </summary>
    public static IReadOnlyList<Bar> Parse(string symbol, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ExternalDataException("YFINANCE_EMPTY_BODY",
                $"{symbol}: empty Yahoo Finance response body.");
        }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            throw new ExternalDataException("YFINANCE_INVALID_JSON",
                $"{symbol}: Yahoo Finance returned malformed JSON.", ex)
                .WithContext("symbol", symbol);
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("chart", out var chart))
            {
                throw new ExternalDataException("YFINANCE_INVALID_SHAPE",
                    $"{symbol}: response missing 'chart' property.")
                    .WithContext("symbol", symbol);
            }

            // Typed Yahoo error
            if (chart.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                var desc = err.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                if (string.Equals(code, "Not Found", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ExternalDataException("YFINANCE_SYMBOL_NOT_FOUND",
                        $"{symbol}: {desc}")
                        .WithContext("symbol", symbol);
                }

                throw new ExternalDataException("YFINANCE_API_ERROR",
                    $"{symbol}: Yahoo Finance returned error '{code}': {desc}")
                    .WithContext("symbol", symbol)
                    .WithContext("apiCode", code);
            }

            if (!chart.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array ||
                result.GetArrayLength() == 0)
            {
                // No data — legitimate empty response (new symbol, narrow range)
                return Array.Empty<Bar>();
            }

            var first = result[0];

            // Timestamps
            if (!first.TryGetProperty("timestamp", out var timestamps) ||
                timestamps.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<Bar>();
            }

            // indicators.quote[0]
            if (!first.TryGetProperty("indicators", out var indicators) ||
                !indicators.TryGetProperty("quote", out var quoteArr) ||
                quoteArr.ValueKind != JsonValueKind.Array ||
                quoteArr.GetArrayLength() == 0)
            {
                throw new ExternalDataException("YFINANCE_INCONSISTENT_RESPONSE",
                    $"{symbol}: response is missing indicators.quote[0].")
                    .WithContext("symbol", symbol);
            }

            var quote = quoteArr[0];

            // adjclose[0].adjclose
            JsonElement? adjcloseArr = null;
            if (indicators.TryGetProperty("adjclose", out var adjArr) &&
                adjArr.ValueKind == JsonValueKind.Array &&
                adjArr.GetArrayLength() > 0 &&
                adjArr[0].TryGetProperty("adjclose", out var adjArr2))
            {
                adjcloseArr = adjArr2;
            }

            var openArr = TryGet(quote, "open");
            var highArr = TryGet(quote, "high");
            var lowArr = TryGet(quote, "low");
            var closeArr = TryGet(quote, "close");
            var volArr = TryGet(quote, "volume");

            // Validate length consistency
            int n = timestamps.GetArrayLength();
            EnsureSameLength(symbol, "open", openArr, n);
            EnsureSameLength(symbol, "high", highArr, n);
            EnsureSameLength(symbol, "low", lowArr, n);
            EnsureSameLength(symbol, "close", closeArr, n);
            EnsureSameLength(symbol, "volume", volArr, n);
            if (adjcloseArr.HasValue)
            {
                EnsureSameLength(symbol, "adjclose", adjcloseArr.Value, n);
            }

            // Walk all arrays in lockstep
            var bars = new List<Bar>(n);
            for (int i = 0; i < n; i++)
            {
                var ts = timestamps[i];
                if (!TryReadDecimal(openArr, i, out var open) ||
                    !TryReadDecimal(highArr, i, out var high) ||
                    !TryReadDecimal(lowArr, i, out var low) ||
                    !TryReadDecimal(closeArr, i, out var close) ||
                    !TryReadDecimal(volArr, i, out var vol))
                {
                    // Null bar — skip silently. Caller decides whether to log.
                    continue;
                }

                if (close <= 0m)
                {
                    continue; // defensive — would divide-by-zero in adj math
                }

                // Convert timestamp -> UTC date (per spec Appendix B)
                var unixSeconds = ts.GetInt64();
                var tradeDate = DateOnly.FromDateTime(
                    DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime);

                decimal adjOpen = open, adjHigh = high, adjLow = low, adjClose = close;
                long adjVolume = (long)Math.Round(vol, MidpointRounding.AwayFromZero);

                // Apply auto-adjustment when adjclose is available for THIS bar.
                // If the adjclose array exists but element i is null (rare —
                // observed near halt or unusual corporate actions), fall back
                // to the unadjusted OHLCV. Skipping the row entirely would lose
                // valid trading data.
                if (adjcloseArr.HasValue && TryReadDecimal(adjcloseArr.Value, i, out var adjcloseVal))
                {
                    var ratio = adjcloseVal / close;
                    adjOpen = open * ratio;
                    adjHigh = high * ratio;
                    adjLow = low * ratio;
                    adjClose = adjcloseVal;
                    // Volume scales inversely (more shares pre-split -> fewer post-split)
                    if (ratio > 0m)
                    {
                        adjVolume = (long)Math.Round(vol / ratio, MidpointRounding.AwayFromZero);
                    }
                }

                bars.Add(new Bar(tradeDate, adjOpen, adjHigh, adjLow, adjClose, adjVolume));
            }

            return bars;
        }
    }

    private static JsonElement TryGet(JsonElement parent, string name)
    {
        if (parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            return v;
        // Return an undefined element — EnsureSameLength will throw with a specific code.
        return default;
    }

    private static void EnsureSameLength(string symbol, string name, JsonElement arr, int expected)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != expected)
        {
            throw new ExternalDataException("YFINANCE_INCONSISTENT_RESPONSE",
                $"{symbol}: '{name}' array length mismatch (expected {expected}).")
                .WithContext("symbol", symbol)
                .WithContext("arrayName", name);
        }
    }

    private static bool TryReadDecimal(JsonElement arr, int i, out decimal value)
    {
        value = 0m;
        var el = arr[i];
        if (el.ValueKind == JsonValueKind.Null || el.ValueKind == JsonValueKind.Undefined)
            return false;
        if (el.ValueKind != JsonValueKind.Number)
            return false;
        return el.TryGetDecimal(out value);
    }
}