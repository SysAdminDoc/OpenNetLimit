using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

/// <summary>The programs and networks that switch to a profile while one of them is running or connected.</summary>
public sealed class ProfileTriggers
{
    public const int MaxEntries = AutoPauseConfig.MaxEntries;

    private static readonly JsonSerializerOptions AnyCase = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Program names as auto-pause takes them: no folder, and no .exe needed.</summary>
    public List<string> Programs { get; set; } = [];

    /// <summary>Network names as Windows shows them, matched whatever their case.</summary>
    public List<string> Networks { get; set; } = [];

    [JsonIgnore]
    public bool IsEmpty => Programs.Count == 0 && Networks.Count == 0;

    public ProfileTriggers Normalized() => new()
    {
        Programs = AutoPauseConfig.NormalizeProcessNames(Programs),
        Networks = NormalizeNetworks(Networks)
    };

    /// <summary>
    /// Reads a change to <paramref name="current"/>. A list that isn't sent stays as it is. A name
    /// that can't be a program is an error, since a dropped one would never switch anything.
    /// </summary>
    /// <exception cref="ArgumentException">The JSON doesn't make a change.</exception>
    public static ProfileTriggers Apply(string json, ProfileTriggers current)
    {
        Change? change;
        try
        {
            change = JsonSerializer.Deserialize<Change>(json, AnyCase);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"invalid JSON: {ex.Message}");
        }
        if (change is null or { Programs: null, Networks: null })
            throw new ArgumentException("send programs, networks or both: {\"programs\": [\"steam\"], \"networks\": [\"Office\"]}");
        if (change.Programs?.Count > MaxEntries || change.Networks?.Count > MaxEntries)
            throw new ArgumentException($"a profile can list up to {MaxEntries} programs and {MaxEntries} networks");
        if (change.Programs?.Where(name => AutoPauseConfig.NormalizeSingleName(name) is null).ToList() is { Count: > 0 } invalid)
            throw new ArgumentException($"not a program's name: {string.Join(", ", invalid)}");
        return new ProfileTriggers
        {
            Programs = change.Programs ?? current.Programs,
            Networks = change.Networks ?? current.Networks
        }.Normalized();
    }

    internal static List<string> NormalizeNetworks(IEnumerable<string>? names) =>
        [.. (names ?? []).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxEntries)];

    private sealed record Change(List<string>? Programs, List<string>? Networks);
}

/// <summary>What chose the active profile.</summary>
[JsonConverter(typeof(EnumNameOrNumberConverter))]
public enum ProfileChooser
{
    /// <summary>Someone picked it, and it stays until they pick Automatic.</summary>
    Hand,

    /// <summary>One of its programs is running.</summary>
    Program,

    /// <summary>The PC is on one of its networks.</summary>
    Network,

    /// <summary>Automatic, with no listed program running and no listed network connected.</summary>
    Nothing
}

/// <summary>What chose the active profile, with the program or network when one did.</summary>
public sealed record ProfileChoice(ProfileChooser By, string? ProgramName = null, string? NetworkName = null);
