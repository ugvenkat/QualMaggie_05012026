using System.Text.Json;
using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Services;

/// <summary>
/// Parses the JSON body returned by Yahoo Finance v10/finance/quoteSummary
/// (modules=earnings,calendarEvents) into a sorted, deduplicated list of
/// earnings dates.
/// 
/// <para>
/// Yahoo's quoteSummary response is undocumented and the shape changes
/// without notice. This parser is defensive: it tolerates missing modules,
/// missing fields, and unexpected nesting. If no usable dates are found, it
/// returns an empty list rather than throwing.
/// </para>
/// 
/// <para>
/// Two sources of dates per response:
/// <list type="bullet">
/// <item>
/// <c>earnings.earningsChart.quarterly[].date</c> - historical quarter
/// labels (e.g. "1Q2024"). Skipped - not a real calendar date.
/// </item>
/// <item>
/// <c>calendarEvents.earnings.earningsDate[]</c> - array of date
/// objects (Unix-seconds <c>raw</c> + ISO <c>fmt</c>). This is the
/// upcoming earnings event the trader cares about.
/// </item>
/// </list>
/// </para>
/// </summary>
public static class YahooEarningsResponseParser
{
    /// <summary>
    /// Extract earnings dates from a quoteSummary response. Returns dates
    /// sorted oldest-first with duplicates removed.
    /// </summary>
    public static IReadOnlyList<DateOnly> Parse(string symbol, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<DateOnly>();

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
            if (!doc.RootElement.TryGetProperty("quoteSummary", out var qs))
                return Array.Empty<DateOnly>();

            // Typed Yahoo error
            if (qs.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                var desc = err.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                throw new ExternalDataException("YFINANCE_API_ERROR",
                    $"{symbol}: Yahoo Finance returned error '{code}': {desc}")
                    .WithContext("symbol", symbol);
            }

            if (!qs.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array ||
                result.GetArrayLength() == 0)
            {
                return Array.Empty<DateOnly>();
            }

            var dates = new SortedSet<DateOnly>();
            var first = result[0];

            // calendarEvents.earnings.earningsDate[]
            if (first.TryGetProperty("calendarEvents", out var cal) &&
                cal.TryGetProperty("earnings", out var calEarnings) &&
                calEarnings.TryGetProperty("earningsDate", out var earningsDateArr) &&
                earningsDateArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in earningsDateArr.EnumerateArray())
                {
                    if (TryExtractDate(elem, out var d))
                        dates.Add(d);
                }
            }

            // earnings.earningsChart.earningsDate[] (sometimes present here too)
            if (first.TryGetProperty("earnings", out var earnings) &&
                earnings.TryGetProperty("earningsChart", out var chart) &&
                chart.TryGetProperty("earningsDate", out var chartEarningsDate) &&
                chartEarningsDate.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in chartEarningsDate.EnumerateArray())
                {
                    if (TryExtractDate(elem, out var d))
                        dates.Add(d);
                }
            }

            return dates.ToArray();
        }
    }

    /// <summary>
    /// Try to extract a date from one of two shapes:
    /// - { "raw": 1704412800, "fmt": "2024-01-04" }
    /// - "2024-01-04" (rare but observed)
    /// - 1704412800 (Unix seconds, very rare)
    /// </summary>
    private static bool TryExtractDate(JsonElement el, out DateOnly date)
    {
        date = default;

        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                // Prefer the formatted ISO string (most reliable across DST)
                if (el.TryGetProperty("fmt", out var fmt) &&
                    fmt.ValueKind == JsonValueKind.String &&
                    DateOnly.TryParse(fmt.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out date))
                {
                    return true;
                }
                if (el.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.Number &&
                    raw.TryGetInt64(out var unixSeconds))
                {
                    date = DateOnly.FromDateTime(
                        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime);
                    return true;
                }
                return false;

            case JsonValueKind.String:
                return DateOnly.TryParse(el.GetString(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out date);

            case JsonValueKind.Number:
                if (el.TryGetInt64(out var raw2))
                {
                    date = DateOnly.FromDateTime(
                        DateTimeOffset.FromUnixTimeSeconds(raw2).UtcDateTime);
                    return true;
                }
                return false;

            default:
                return false;
        }
    }
}