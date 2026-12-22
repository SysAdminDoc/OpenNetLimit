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
