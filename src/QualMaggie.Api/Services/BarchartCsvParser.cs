using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Services;

/// <summary>
/// Parses a Barchart-format CSV into typed rows. This is the C# replacement
/// for Python's <c>data_importer._parse_csv()</c>.
///
/// Behavior parity with Python:
///  - Accepts both <c>YYYY-MM-DD</c> and <c>M/D/YYYY</c> trade dates.
///  - Strips footer rows containing "Downloaded from Barchart".
///  - Drops <c>Change</c> and <c>%Change</c> columns at parse time.
///  - Accepts <c>Latest</c> OR <c>Last</c> as the close-price column.
///  - Volume strings may contain thousands commas - strip then long-parse.
///  - If <c>Symbol</c> column missing, infers symbol from filename stem.
///  - Rows newest-first in source -> reverse to oldest-first on return.
///
/// Critical difference from Python: <c>Open/High/Low/Close</c> are parsed as
/// <c>decimal</c> (not float64). This is the single most important reason
/// for the C# port - it removes the float-rounding errors that caused
/// pyodbc DECIMAL(18,4) overflow exceptions in the Python implementation.
///
/// Returns a <see cref="ParseResult"/> with valid rows + per-failure counters.
/// A row that fails any field-parse check is dropped (with a counter increment),
/// matching Python's <c>errors="coerce"</c> + <c>dropna</c> pattern.
/// </summary>
public static class BarchartCsvParser
{
    private const string FooterMarker = "Downloaded from Barchart";

    /// <summary>One parsed row from a Barchart CSV.</summary>
    public sealed record Row(
        string Symbol,
        DateOnly TradeDate,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        long Volume);

    /// <summary>
    /// Result of parsing one CSV file.
    ///
    /// <see cref="Rows"/> contains valid, oldest-first rows ready for insert.
    /// The counters describe rows that were SILENTLY DROPPED - these aren't
    /// errors that should fail the import; they're noise (footer, blanks,
    /// half-corrupt rows). The counters let the caller log them and surface
    /// them in metrics if needed.
    /// </summary>
    public sealed record ParseResult(
        IReadOnlyList<Row> Rows,
        int RowsRead,
        int FooterRowsDropped,
        int RowsDroppedBadDate,
        int RowsDroppedBadOhlc,
        int RowsDroppedBadVolume,
        IReadOnlyList<string> SymbolsFound);

    /// <summary>
    /// Parse the file at <paramref name="filePath"/>. Throws
    /// <see cref="DataImportException"/> only on structural failures (no
    /// header, missing required columns, no close-price column). Bad rows
    /// inside an otherwise-good file are silently dropped and counted.
    /// </summary>
    public static ParseResult Parse(string filePath)
    {
        var fileName = Path.GetFileName(filePath);

        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            TrimOptions = TrimOptions.Trim,
            BadDataFound = null,    // tolerate stray quotes etc.
            // Ignore quoted-string mismatches that some Barchart exports include
            MissingFieldFound = null,
        };

        using var reader = new StreamReader(filePath, Encoding.UTF8);
        using var csv = new CsvReader(reader, config);

        if (!csv.Read() || !csv.ReadHeader())
            throw new DataImportException("CSV_NO_HEADER",
                $"{fileName}: no header row found.")
                .WithContext("filePath", filePath);

        var headers = csv.HeaderRecord ?? Array.Empty<string>();
        var headerSet = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);

        // Determine which column holds the close price
        string closeCol;
        if (headerSet.Contains("Latest")) closeCol = "Latest";
        else if (headerSet.Contains("Last")) closeCol = "Last";
        else
            throw new DataImportException("CSV_NO_CLOSE_COLUMN",
                $"{fileName}: no close-price column ('Latest' or 'Last') found. " +
                $"Headers present: {string.Join(", ", headers)}")
                .WithContext("filePath", filePath);

        // Required columns (post-rename: Time -> TradeDate, Latest|Last -> Close)
        var hasSymbol = headerSet.Contains("Symbol");
        var requiredOriginal = new[] { "Time", "Open", "High", "Low", closeCol, "Volume" };
        var missing = requiredOriginal.Where(c => !headerSet.Contains(c)).ToArray();
        if (missing.Length > 0)
            throw new DataImportException("CSV_MISSING_COLUMNS",
                $"{fileName}: missing required columns: {string.Join(", ", missing)}. " +
                $"Headers present: {string.Join(", ", headers)}")
                .WithContext("filePath", filePath);

        // Symbol inference from filename stem if column is missing
        var inferredSymbol = Path.GetFileNameWithoutExtension(filePath).ToUpperInvariant();

        var rows = new List<Row>();
        var symbolsSeen = new SortedSet<string>(StringComparer.Ordinal);

        int rowsRead = 0, footerDropped = 0, badDate = 0, badOhlc = 0, badVolume = 0;

        while (csv.Read())
        {
            rowsRead++;

            // Footer detection - uses the FIRST field of the row, regardless
            // of header (Python checks first column).
            var firstField = csv.GetField(0) ?? "";
            if (firstField.Contains(FooterMarker, StringComparison.OrdinalIgnoreCase))
            {
                footerDropped++;
                continue;
            }

            // Symbol
            string symbol;
            if (hasSymbol)
            {
                var raw = csv.GetField("Symbol") ?? "";
                raw = raw.Trim().ToUpperInvariant();
                symbol = string.IsNullOrEmpty(raw) ? inferredSymbol : raw;
            }
            else
            {
                symbol = inferredSymbol;
            }

            // Trade date - try YYYY-MM-DD then M/D/YYYY
            var dateStr = csv.GetField("Time") ?? "";
            if (!TryParseDate(dateStr, out var tradeDate))
            {
                badDate++;
                continue;
            }

            // OHLC as decimals (the whole point of the port)
            if (!TryParseDecimal(csv.GetField("Open"), out var open) ||
                !TryParseDecimal(csv.GetField("High"), out var high) ||
                !TryParseDecimal(csv.GetField("Low"), out var low) ||
                !TryParseDecimal(csv.GetField(closeCol), out var close))
            {
                badOhlc++;
                continue;
            }

            // Volume - strip commas, then long-parse
            if (!TryParseVolume(csv.GetField("Volume"), out var volume))
            {
                badVolume++;
                continue;
            }

            rows.Add(new Row(symbol, tradeDate, open, high, low, close, volume));
            symbolsSeen.Add(symbol);
        }

        // Reverse to oldest-first (Barchart exports are newest-first)
        rows.Reverse();

        return new ParseResult(
            Rows:                   rows,
            RowsRead:               rowsRead,
            FooterRowsDropped:      footerDropped,
            RowsDroppedBadDate:     badDate,
            RowsDroppedBadOhlc:     badOhlc,
            RowsDroppedBadVolume:   badVolume,
            SymbolsFound:           symbolsSeen.ToArray());
    }

    // ---------------------- Field parsers (internal for unit tests) ----------------------

    internal static bool TryParseDate(string? s, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();

        // Accept YYYY-MM-DD (Python's preferred Barchart format)
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date))
            return true;

        // Accept M/D/YYYY (older Barchart exports)
        if (DateOnly.TryParseExact(s, ["M/d/yyyy", "MM/dd/yyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;

        // Last-resort flexible parse - same fallback Python's pd.to_datetime does
        if (DateOnly.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date))
            return true;

        return false;
    }

    internal static bool TryParseDecimal(string? s, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim().Replace(",", ""); // strip thousands separators
        return decimal.TryParse(s, NumberStyles.Number,
            CultureInfo.InvariantCulture, out value);
    }

    internal static bool TryParseVolume(string? s, out long value)
    {
        value = 0L;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim().Replace(",", "");
        // Volume sometimes appears as "1234567.0" - parse as decimal then
        // convert. Tolerates both integer and decimal-formatted volume strings.
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            // Reject negatives - volume can't be negative; if we see one,
            // the input is corrupt. Reset value to 0 and return false so
            // callers don't silently accept garbage.
            if (value < 0L)
            {
                value = 0L;
                return false;
            }
            return true;
        }
        if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
        {
            if (d < 0m) return false;
            value = (long)Math.Truncate(d);
            return true;
        }

        return false;
    }
}