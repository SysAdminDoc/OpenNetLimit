using System.Text.Json;

namespace OpenNetLimit.Core.Models;

public class Profile
{
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public List<Guid> RuleIds { get; set; } = [];
}

/// <summary>Summary of one configured rule profile returned by the service control plane.</summary>
public sealed class ProfileSummary
{
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsDefault { get; set; }
    public int RuleCount { get; set; }
}

/// <summary>Snapshot of all configured profiles and the currently active profile.</summary>
public sealed class ProfilesSnapshot
{
    public string ActiveProfile { get; set; } = ProfilesState.DefaultProfileName;
    public List<ProfileSummary> Profiles { get; set; } = [];
}

/// <summary>Persisted set of named rule profiles and the active profile selection.</summary>
public sealed class ProfilesState
{
    public const string DefaultProfileName = "Default";
    public const int MaxProfiles = 32;
    public const int MaxProfileNameLength = 64;

    private static readonly JsonSerializerOptions ParseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string ActiveProfile { get; set; } = DefaultProfileName;
    public List<string> Profiles { get; set; } = [DefaultProfileName];

    public static bool IsDefaultName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Trim().Equals(DefaultProfileName, StringComparison.OrdinalIgnoreCase);

    public static bool TryNormalizeName(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Profile name cannot be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed is "." or "..")
        {
            error = "Profile name cannot be \".\" or \"..\".";
            return false;
        }
        if (trimmed.Length > MaxProfileNameLength)
        {
            error = $"Profile name cannot exceed {MaxProfileNameLength} characters.";
            return false;
        }

        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || c is '/' or '\\')
            {
                error = "Profile name cannot contain control characters or path separators.";
                return false;
            }
        }

        normalized = IsDefaultName(trimmed) ? DefaultProfileName : trimmed;
        return true;
    }

    public ProfilesState Normalized()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string> { DefaultProfileName };
        seen.Add(DefaultProfileName);

        if (Profiles is not null)
        {
            foreach (var raw in Profiles)
            {
                if (list.Count >= MaxProfiles)
                    break;
                if (TryNormalizeName(raw, out var name, out _) && seen.Add(name))
                    list.Add(name);
            }
        }

        string active = DefaultProfileName;
        if (TryNormalizeName(ActiveProfile, out var requestedActive, out _))
        {
            var match = list.FirstOrDefault(p => p.Equals(requestedActive, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                active = match;
        }

        return new ProfilesState
        {
            ActiveProfile = active,
            Profiles = list
        };
    }

    public ProfilesState Clone() => new()
    {
        ActiveProfile = ActiveProfile,
        Profiles = [.. Profiles]
    };

    public static bool TryParseJson(string? json, out ProfilesState? state, out string? error)
    {
        state = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Profile state payload is empty.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ProfilesState>(json, ParseJsonOptions);
            if (parsed is null)
            {
                error = "Invalid profiles payload.";
                return false;
            }
            state = parsed.Normalized();
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON: {ex.Message}";
            return false;
        }
    }
}
