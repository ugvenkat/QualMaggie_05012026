using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using QualMaggie.Api.Configuration;
using QualMaggie.Api.Data;
using QualMaggie.Api.Data.Entities;

namespace QualMaggie.Api.Endpoints;

/// <summary>
/// "/api/settings" - GET returns the current <c>TradingSettings</c>; POST is
/// a partial-patch over <c>appsettings.json</c>'s <c>Trading</c> section,
/// validated against <see cref="TradingSettings"/>'s data annotations before
/// the file is written. Per spec §6, atomic file replacement preserves
/// indentation and unrelated sections; <see cref="IOptionsMonitor{T}"/>
/// picks up the change automatically.
/// </summary>
public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this WebApplication app)
    {
        // ----------------- GET /api/settings -----------------
        app.MapGet("/api/settings", (IOptionsMonitor<TradingSettings> settings) =>
        {
            return Results.Ok(settings.CurrentValue);
        })
        .WithName("SettingsGet");

        // ----------------- POST /api/settings (partial PATCH) -----------------
        // Accept a Dictionary<string, JsonElement> - keys may be a subset of
        // TradingSettings property names, values are JSON primitives.
        app.MapPost("/api/settings", async (
            Dictionary<string, JsonElement> patch,
            IOptionsMonitor<TradingSettings> settingsMonitor,
            QualMaggieDbContext db,
            IWebHostEnvironment env,
            ILogger<Program> log,
            CancellationToken ct) =>
        {
            if (patch is null || patch.Count == 0)
            {
                return Results.BadRequest(new
                {
                    error = "EMPTY_PATCH",
                    message = "Request body must be a JSON object with at least one Trading key."
                });
            }

            // Resolve appsettings.json path - content root with Development override.
            // Production patches should target appsettings.json itself; in dev we
            // patch the Development variant if it exists.
            var configPath = ResolveConfigPath(env);
            if (!File.Exists(configPath))
            {
                return Results.Problem(
                    statusCode: 500,
                    title: "CONFIG_MISSING",
                    detail: $"Settings file not found at '{configPath}'.");
            }

            // -- Step 1: parse current file into JsonNode --
            var raw = await File.ReadAllTextAsync(configPath, ct);
            // FIX CS8600: JsonNode.Parse returns JsonNode? — use nullable variable
            JsonNode? rootNode;
            try { rootNode = JsonNode.Parse(raw); }
            catch (JsonException ex)
            {
                return Results.Problem(
                    statusCode: 500,
                    title: "CONFIG_MALFORMED",
                    detail: $"Could not parse {Path.GetFileName(configPath)}: {ex.Message}");
            }

            if (rootNode is not JsonObject root)
                return Results.Problem(statusCode: 500, title: "CONFIG_NOT_OBJECT");

            JsonNode tradingNode;
            if (root["Trading"] is JsonObject existingTrading)
            {
                tradingNode = existingTrading;
            }
            else
            {
                tradingNode = new JsonObject();
                root["Trading"] = tradingNode;
            }

            // -- Step 2: build a candidate merged TradingSettings and validate --
            var current = settingsMonitor.CurrentValue;
            var candidate = CloneSettings(current);
            // FIX CS8619: tuple values must be nullable to match object? returned by reflection
            var changed = new Dictionary<string, (object? OldValue, object? NewValue)>(StringComparer.Ordinal);
            foreach (var (key, value) in patch)
            {
                var prop = typeof(TradingSettings).GetProperty(key);
                if (prop is null)
                {
                    return Results.BadRequest(new
                    {
                        error = "UNKNOWN_FIELD",
                        message = $"'{key}' is not a TradingSettings property.",
                        field = key,
                    });
                }

                if (!TryConvertJson(value, prop.PropertyType, out var typed, out var converterError))
                {
                    return Results.BadRequest(new
                    {
                        error = "INVALID_VALUE",
                        message = $"Could not convert {key}: {converterError}",
                        field = key,
                        rejectedValue = value.ToString(),
                    });
                }

                var oldValue = prop.GetValue(current);
                prop.SetValue(candidate, typed);
                changed[key] = (oldValue, typed);
            }

            // -- Step 3: data-annotation validation on the candidate --
            var ctx = new System.ComponentModel.DataAnnotations.ValidationContext(candidate);
            var errors = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
            if (!System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                candidate, ctx, errors, validateAllProperties: true))
            {
                var first = errors[0];
                var field = first.MemberNames.FirstOrDefault();
                return Results.BadRequest(new
                {
                    error = "VALIDATION_FAILED",
                    message = first.ErrorMessage,
                    field,
                    rejectedValue = field is not null && patch.ContainsKey(field)
                        ? patch[field].ToString() : null,
                });
            }

            // -- Step 4: mutate the JsonNode and atomically write back --
            foreach (var (key, value) in patch)
            {
                tradingNode[key] = JsonNode.Parse(value.GetRawText());
            }

            var tmpPath = configPath + ".tmp";
            var serialized = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(tmpPath, serialized, ct);
            File.Move(tmpPath, configPath, overwrite: true);
            log.LogInformation("Settings patched: {Keys}", string.Join(",", changed.Keys));

            // -- Step 5: log per-key into SettingsChangeLog --
            var changedAt = DateTime.UtcNow;
            foreach (var (key, (oldVal, newVal)) in changed)
            {
                db.SettingsChangeLog.Add(new SettingsChangeLogEntry
                {
                    ChangedAt = changedAt,
                    SettingKey = key,
                    OldValue = oldVal?.ToString(),
                    NewValue = newVal?.ToString() ?? "",
                });
            }

            await db.SaveChangesAsync(ct);

            // The IOptionsMonitor will pick up the change asynchronously via the
            // file-watcher infrastructure. For the response we return the merged
            // candidate - that's the state that's now durable on disk.
            return Results.Ok(candidate);
        })
        .WithName("SettingsPatch");
    }

    /// <summary>Get the path to the appsettings file we should patch.</summary>
    private static string ResolveConfigPath(IWebHostEnvironment env)
    {
        var devPath = Path.Combine(env.ContentRootPath, $"appsettings.{env.EnvironmentName}.json");
        if (File.Exists(devPath)) return devPath;
        return Path.Combine(env.ContentRootPath, "appsettings.json");
    }

    /// <summary>
    /// Reflection-based "MemberwiseClone" that copies public read/write
    /// properties of <see cref="TradingSettings"/>. Avoids requiring a
    /// hand-maintained Clone() method on the settings class itself.
    /// </summary>
    private static TradingSettings CloneSettings(TradingSettings src)
    {
        var dst = new TradingSettings();
        foreach (var prop in typeof(TradingSettings).GetProperties())
        {
            if (prop.CanRead && prop.CanWrite)
                prop.SetValue(dst, prop.GetValue(src));
        }
        return dst;
    }

    /// <summary>
    /// Convert a <see cref="JsonElement"/> to the target CLR type. Handles
    /// <c>decimal</c>, <c>int</c>, <c>long</c>, <c>bool</c>, <c>string</c>
    /// covers every property type on <see cref="TradingSettings"/>.
    /// </summary>
    // FIX CS8625 / CS8600: out parameters must be nullable since we assign null on failure paths
    private static bool TryConvertJson(
        JsonElement el, Type targetType, out object? result, out string? error)
    {
        try
        {
            // Unwrap Nullable<T> so 'decimal?' is treated as 'decimal'.
            var t = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (t == typeof(decimal)) { result = el.GetDecimal(); error = null; return true; }
            if (t == typeof(int))     { result = el.GetInt32();   error = null; return true; }
            if (t == typeof(long))    { result = el.GetInt64();   error = null; return true; }
            if (t == typeof(bool))    { result = el.GetBoolean(); error = null; return true; }
            if (t == typeof(string))  { result = el.GetString();  error = null; return true; }
            error = $"unsupported target type {t.Name}";
            result = null;
            return false;
        }
        catch (Exception ex)
        {
            result = null;
            error = ex.Message;
            return false;
        }
    }
}
