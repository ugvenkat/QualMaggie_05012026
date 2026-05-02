using System.Text.Json;
using System.Text.Json.Serialization;

namespace QualMaggie.Api.Infrastructure.ErrorSinks;

/// <summary>
/// System.Text.Json doesn't serialize DateOnly nicely as a Context-dictionary value.
/// This converter writes ISO-8601 dates ("2024-08-15") and parses the same.
/// Without it, Context["tradeDate"] = DateOnly.FromDateTime(...) silently breaks.
/// </summary>
public sealed class DateOnlyJsonConverter : JsonConverter<DateOnly>
{
    public override DateOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString();
        if (string.IsNullOrEmpty(s))
            return default;
        return DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, DateOnly value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Centralized JsonSerializerOptions for error-sink serialization.
/// Used by both FlatFileErrorSink (JSONL output) and DatabaseErrorSink (ContextJson column).
/// </summary>
internal static class ErrorSinkJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new DateOnlyJsonConverter(),
            new JsonStringEnumConverter()
        }
    };
}