using System.Text.Json;

namespace OpenNetLimit.Core.Models;

/// <summary>
/// User-editable list of process names (e.g. anti-cheat games) that automatically pause WinDivert
/// interception while running and resume once all listed processes exit.
/// </summary>
public sealed class AutoPauseConfig
{
    public const int MaxEntries = 128;
    public const int MaxNameLength = 128;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public bool Enabled { get; set; } = true;
    public List<string> Processes { get; set; } = [];

    public AutoPauseConfig Normalized() => new()
    {
        Enabled = Enabled,
        Processes = NormalizeProcessNames(Processes)
    };

    public static List<string> NormalizeProcessNames(IEnumerable<string>? rawNames)
    {
        var result = new List<string>();
        if (rawNames is null)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawNames)
        {
            var normalized = NormalizeSingleName(raw);
            if (normalized is null || !seen.Add(normalized))
                continue;
            result.Add(normalized);
            if (result.Count >= MaxEntries)
                break;
        }
        return result;
    }

    public static string? NormalizeSingleName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var trimmed = raw.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4].Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
            return null;
        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || c is '*' or '?' or '/' or '\\' or ':')
                return null;
        }
        return trimmed;
    }

    public static List<string> ParseProcessList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var parts = text.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
        return NormalizeProcessNames(parts);
    }

    /// <summary>What's in <paramref name="text"/> that can't be a process name, so it can be pointed out instead of dropped.</summary>
    public static List<string> InvalidNames(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : InvalidNames(text.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries));

    private static List<string> InvalidNames(IEnumerable<string?> names) =>
        [.. names.Where(name => !string.IsNullOrWhiteSpace(name) && NormalizeSingleName(name) is null)
            .Select(name => name!.Trim())];

    /// <summary>
    /// Reads a change to <paramref name="current"/>. A field that isn't sent keeps its value: a
    /// list sent on its own doesn't turn auto-pause back on, and turning it off doesn't empty the
    /// list. A name that can't be a process is an error, since a dropped one would leave its game
    /// unwatched. Reading what's stored or shown stays with <see cref="TryParseJson"/>, which
    /// takes what it can.
    /// </summary>
    public static bool TryApplyJson(string? json, AutoPauseConfig current, out AutoPauseConfig? config, out string? error)
    {
        if (!TryParseJson(json, out config, out error) || config is null)
            return false;
        using var doc = JsonDocument.Parse(json!);
        bool hasEnabled = false;
        JsonElement? names = null;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                hasEnabled = prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            else if (prop.Name.Equals("processes", StringComparison.OrdinalIgnoreCase))
                names = prop.Value.ValueKind == JsonValueKind.Array ? prop.Value : null;
        }
        if (!hasEnabled)
            config.Enabled = current.Enabled;
        if (names is not { } list)
        {
            config.Processes = [.. current.Processes];
        }
        else if (InvalidNames(list.EnumerateArray().Select(name => name.GetString())) is { Count: > 0 } invalid)
        {
            config = null;
            error = $"not a process name: {string.Join(", ", invalid)}";
            return false;
        }
        return true;
    }

    public static string FormatProcessList(IEnumerable<string>? names) =>
        names is null ? string.Empty : string.Join(Environment.NewLine, NormalizeProcessNames(names));

    public static bool TryParseJson(string? json, out AutoPauseConfig? config, out string? error)
    {
        config = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "auto-pause configuration JSON is required";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "auto-pause configuration must be a JSON object";
                return false;
            }

            bool hasEnabled = false;
            bool hasProcesses = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("error", StringComparison.OrdinalIgnoreCase))
                {
                    error = "auto-pause payload is an error response";
                    return false;
                }
                if (prop.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    hasEnabled = true;
                else if (prop.Name.Equals("processes", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.Array)
                    hasProcesses = true;
            }
            if (!hasEnabled && !hasProcesses)
            {
                error = "auto-pause configuration must specify enabled or processes";
                return false;
            }

            var parsed = doc.RootElement.Deserialize<AutoPauseConfig>(JsonOptions);
            if (parsed is null)
            {
                error = "invalid auto-pause configuration";
                return false;
            }

            if (parsed.Processes is not null && parsed.Processes.Count > MaxEntries)
            {
                error = $"auto-pause watchlist cannot exceed {MaxEntries} entries";
                return false;
            }

            config = parsed.Normalized();
            return true;
        }
        catch (JsonException ex)
        {
            error = $"invalid JSON: {ex.Message}";
            return false;
        }
    }
}
