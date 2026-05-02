using System.Text.Json;
using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Services
{
    /// <summary>
    /// One symbol's fundamentals snapshot, as parsed from Yahoo's
    /// <c>quoteSummary</c> response. Every field is nullable - Yahoo returns
    /// any subset of the requested data depending on the symbol's coverage,
    /// and the scanner downstream treats <c>null</c> as "data missing"
    /// (matching the existing <c>EarningsDataMissing</c> convention for
    /// <see cref="EarningsUpdaterService"/>).
    /// </summary>
    /// <para>
    /// Numeric ranges:
    /// <list type="bullet">
    /// <item><c>Eps</c>, <c>EpsEstimate</c>: dollars. Can be negative.</item>
    /// <item><c>EpsGrowthPct</c>, <c>RevenueGrowthPct</c>: PERCENTAGE
    /// (e.g. 25.5 for 25.5% growth). Yahoo reports growth as a fractional
    /// decimal (0.255), so the parser multiplies by 100 to match the
    /// percentage convention used elsewhere in the codebase. Can be negative.</item>
    /// <item><c>InstitutionalOwnershipPct</c>: 0..100 (e.g. 75.0 for 75%
    /// institutional ownership). Yahoo reports as 0..1 fractional; same
    /// 100 normalisation.</item>
    /// </list>
    /// </para>
    public sealed record FundamentalsSnapshot(
        decimal? Eps,
        decimal? EpsEstimate,
        decimal? EpsGrowthPct,
        decimal? RevenueGrowthPct,
        decimal? InstitutionalOwnershipPct)
    {
        /// <summary>Empty snapshot - all fields null. Returned when Yahoo's
        /// response is well-formed but contains no usable fundamentals
        /// (e.g. an ETF, a brand-new IPO without quarterly history).</summary>
        public static FundamentalsSnapshot Empty { get; } =
            new(null, null, null, null, null);

        /// <summary>True when at least one field is populated. Used by the
        /// updater service to decide whether to write a row at all.</summary>
        public bool HasAnyData =>
            Eps.HasValue || EpsEstimate.HasValue ||
            EpsGrowthPct.HasValue || RevenueGrowthPct.HasValue ||
            InstitutionalOwnershipPct.HasValue;
    }

    /// <summary>
    /// Parses the JSON body returned by Yahoo Finance v10/finance/quoteSummary
    /// (modules=defaultKeyStatistics,financialData) into a
    /// <see cref="FundamentalsSnapshot"/>.
    /// </summary>
    /// <para>
    /// Yahoo's quoteSummary response is undocumented and the field shape drifts.
    /// This parser is defensive: missing modules, missing fields, and unexpected
    /// value kinds all degrade to <c>null</c> on the corresponding output
    /// property rather than throwing. The only thrown exception is
    /// <see cref="ExternalDataException"/> for malformed JSON or a typed Yahoo
    /// API error - both signal a real upstream problem worth surfacing.
    /// </para>
    /// <para>
    /// Field sources (per Yahoo as of 2024):
    /// <list type="bullet">
    /// <item><c>defaultKeyStatistics.trailingEps.raw</c> -> <c>Eps</c></item>
    /// <item><c>defaultKeyStatistics.forwardEps.raw</c> -> <c>EpsEstimate</c></item>
    /// <item><c>defaultKeyStatistics.heldPercentInstitutions.raw</c> ->
    /// <c>InstitutionalOwnershipPct</c> *100 to convert from 0..1</item>
    /// <item><c>financialData.earningsGrowth.raw</c> -> <c>EpsGrowthPct</c> *100 to convert from 0..1</item>
    /// <item><c>financialData.revenueGrowth.raw</c> -> <c>RevenueGrowthPct</c> *100 to convert from 0..1</item>
    /// </list>
    /// </para>
    public static class YahooFundamentalsResponseParser
    {
        /// <summary>
        /// Extract a fundamentals snapshot from a quoteSummary response. Returns
        /// <see cref="FundamentalsSnapshot.Empty"/> when the response is
        /// well-formed but carries no fundamentals data (e.g. ETFs, new IPOs).
        /// </summary>
        /// <exception cref="ExternalDataException">Thrown for malformed JSON or
        /// a typed Yahoo error response. Missing fields do NOT throw.</exception>
        public static FundamentalsSnapshot Parse(string symbol, string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return FundamentalsSnapshot.Empty;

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
                    return FundamentalsSnapshot.Empty;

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
                    return FundamentalsSnapshot.Empty;
				}

                var first = result[0];

                decimal? eps = null;
                decimal? epsEstimate = null;
                decimal? instOwnershipPct = null;
                decimal? epsGrowthPct = null;
                decimal? revGrowthPct = null;

                if (first.TryGetProperty("defaultKeyStatistics", out var dks) &&
                    dks.ValueKind == JsonValueKind.Object)
                {
                    eps = TryReadRawDecimal(dks, "trailingEps");
                    epsEstimate = TryReadRawDecimal(dks, "forwardEps");
                    var instFraction = TryReadRawDecimal(dks, "heldPercentInstitutions");
                    if (instFraction.HasValue)
                        instOwnershipPct = instFraction.Value * 100m;
                }

                if (first.TryGetProperty("financialData", out var fd) &&
                    fd.ValueKind == JsonValueKind.Object)
                {
                    var earningsGrowthFraction = TryReadRawDecimal(fd, "earningsGrowth");
                    if (earningsGrowthFraction.HasValue)
                        epsGrowthPct = earningsGrowthFraction.Value * 100m;

                    var revenueGrowthFraction = TryReadRawDecimal(fd, "revenueGrowth");
                    if (revenueGrowthFraction.HasValue)
                        revGrowthPct = revenueGrowthFraction.Value * 100m;
                }

                return new FundamentalsSnapshot(
                    Eps: eps,
                    EpsEstimate: epsEstimate,
                    EpsGrowthPct: epsGrowthPct,
                    RevenueGrowthPct: revGrowthPct,
                    InstitutionalOwnershipPct: instOwnershipPct);
            }
        }

        /// <summary>
        /// Read <c>parent.{name}.raw</c> as a decimal, or null if absent or not a number.
        /// Yahoo's quoteSummary wraps every numeric field in an object with <c>{ raw, fmt }</c>.
        /// If Yahoo ever drops the wrapper and emits a bare number we also accept that to be safe.
        /// </summary>
        private static decimal? TryReadRawDecimal(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out var prop)) return null;

            switch (prop.ValueKind)
            {
                case JsonValueKind.Object:
                    if (prop.TryGetProperty("raw", out var raw) &&
                        raw.ValueKind == JsonValueKind.Number &&
                        raw.TryGetDecimal(out var rawValue))
                    {
                        return rawValue;
                    }
                    return null;

                case JsonValueKind.Number:
                    return prop.TryGetDecimal(out var bareValue) ? bareValue : null;

                default:
                    return null;
            }
        }
    }
}
