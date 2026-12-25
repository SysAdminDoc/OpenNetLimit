using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

/// <summary>Summary of one configured rule profile returned by the service control plane.</summary>
public sealed class ProfileSummary
{
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsDefault { get; set; }
    public int RuleCount { get; set; }

    /// <summary>The programs that switch to it while they run.</summary>
    public List<string> Programs { get; set; } = [];

    /// <summary>The networks that switch to it while the PC is on them.</summary>
    public List<string> Networks { get; set; } = [];

    /// <summary>The whole-PC limit in force while it's active, or null when it goes by the one for every profile.</summary>
    public WholePcLimit? PcLimit { get; set; }
}

/// <summary>Snapshot of all configured profiles and the currently active profile.</summary>
public sealed class ProfilesSnapshot
{
    public string ActiveProfile { get; set; } = ProfilesState.DefaultProfileName;
    public List<ProfileSummary> Profiles { get; set; } = [];

    /// <summary>Programs and networks may switch the profile. False while one picked by hand stays.</summary>
    public bool Automatic { get; set; }

    /// <summary>What chose the active profile. Null from a service too old to say.</summary>
    public ProfileChoice? Choice { get; set; }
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

    /// <summary>
    /// The profile last picked by hand. A program or network that switches the profile doesn't
    /// change it, so it's the one that comes back when the last of them ends.
    /// </summary>
    public string ActiveProfile { get; set; } = DefaultProfileName;
    public List<string> Profiles { get; set; } = [DefaultProfileName];

    /// <summary>Whether programs and networks switch the profile. Null in a file from before they could.</summary>
    public bool? Automatic { get; set; }

    /// <summary>What switches to each profile, for the profiles that have anything listed.</summary>
    public Dictionary<string, ProfileTriggers> Triggers { get; set; } = [];

    /// <summary>
    /// The profiles with a whole-PC limit of their own, which takes the place of the one for every
    /// profile. One that's off means no limit while that profile is active.
    /// </summary>
    public Dictionary<string, WholePcLimit> PcLimits { get; set; } = [];

    /// <summary>A file from before this existed keeps the profile someone had picked, and Default is where nobody had.</summary>
    [JsonIgnore]
    public bool IsAutomatic => Automatic ?? IsDefaultName(ActiveProfile);

    public ProfileTriggers TriggersOf(string profile) =>
        Triggers.FirstOrDefault(t => t.Key.Equals(profile, StringComparison.OrdinalIgnoreCase)).Value ?? new ProfileTriggers();

    public WholePcLimit? PcLimitOf(string profile) =>
        PcLimits.FirstOrDefault(l => l.Key.Equals(profile, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>
    /// The profile a running program or a connected network switches to, or null when none does. A
    /// program wins over a network, and then the profile listed first.
    /// </summary>
    /// <param name="runningPrograms">Reads the running programs. Called only when a profile lists one.</param>
    public (string Profile, ProfileChoice Choice)? FindTriggered(Func<IReadOnlySet<string>> runningPrograms, NetworkState? network)
    {
        if (!IsAutomatic || Triggers.Count == 0)
            return null;
        var listed = Profiles.Select(profile => (Profile: profile, Triggers: TriggersOf(profile))).ToList();
        if (listed.Any(entry => entry.Triggers.Programs.Count > 0))
        {
            var running = runningPrograms();
            foreach (var (profile, triggers) in listed)
            {
                if (triggers.Programs.FirstOrDefault(running.Contains) is { } program)
                    return (profile, new ProfileChoice(ProfileChooser.Program, ProgramName: program));
            }
        }
        foreach (var (profile, triggers) in listed)
        {
            if (network is not null && triggers.Networks.FirstOrDefault(network.IsOn) is { } name)
                return (profile, new ProfileChoice(ProfileChooser.Network, NetworkName: name));
        }
        return null;
    }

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

        var triggers = new Dictionary<string, ProfileTriggers>(StringComparer.OrdinalIgnoreCase);
        foreach (var (profile, listed) in Triggers ?? [])
        {
            if (listed?.Normalized() is { IsEmpty: false } normalized
                && list.FirstOrDefault(p => p.Equals(profile.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name)
                triggers[name] = normalized;
        }

        var pcLimits = new Dictionary<string, WholePcLimit>(StringComparer.OrdinalIgnoreCase);
        foreach (var (profile, limit) in PcLimits ?? [])
        {
            if (limit is not null && limit.Problem() is null
                && list.FirstOrDefault(p => p.Equals(profile.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name)
                pcLimits[name] = limit;
        }

        return new ProfilesState
        {
            ActiveProfile = active,
            Profiles = list,
            Automatic = Automatic ?? IsDefaultName(active),
            Triggers = triggers,
            PcLimits = pcLimits
        };
    }

    public ProfilesState Clone() => new()
    {
        ActiveProfile = ActiveProfile,
        Profiles = [.. Profiles],
        Automatic = Automatic,
        Triggers = Triggers.ToDictionary(t => t.Key, t => t.Value.Normalized(), StringComparer.OrdinalIgnoreCase),
        PcLimits = new(PcLimits, StringComparer.OrdinalIgnoreCase)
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
