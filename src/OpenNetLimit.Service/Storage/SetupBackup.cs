using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;

namespace OpenNetLimit.Service.Storage;

/// <summary>
/// The whole setup in one file. Keys, webhook addresses and history have no place in it, so a
/// backup can be kept or passed on without giving those away. A section a file leaves out stays
/// as it is when the file is restored.
/// </summary>
internal sealed class SetupBackup
{
    public const int CurrentVersion = 1;

    private static readonly string[] Sections =
        ["rules", "alerts", "profiles", "pcLimit", "autoPause", "askMode", "meteredNetworks"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new EnumNameOrNumberConverter() }
    };

    public int Version => CurrentVersion;

    /// <summary>The rules as the engine exports them. It checks them itself when it takes them back.</summary>
    public JsonArray? Rules { get; init; }
    public List<BandwidthAlertRule>? Alerts { get; init; }

    /// <summary>The profiles, what switches them and the whole-PC limits of their own.</summary>
    public ProfilesState? Profiles { get; init; }
    public WholePcLimit? PcLimit { get; init; }
    public AutoPauseConfig? AutoPause { get; init; }
    public StateFileStore.AskModeFile? AskMode { get; init; }
    public MeteredNetworks? MeteredNetworks { get; init; }

    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, JsonOptions)!;

    /// <summary>What there is once this is restored over <paramref name="current"/>, which has every section.</summary>
    public SetupCounts CountsOver(SetupBackup current) => new(
        (Rules ?? current.Rules!).Count,
        (Alerts ?? current.Alerts!).Count,
        (Profiles ?? current.Profiles!).Profiles.Count,
        !(PcLimit ?? current.PcLimit!).IsOff,
        (AutoPause ?? current.AutoPause!).Processes.Count,
        (AskMode ?? current.AskMode!).Enabled,
        (MeteredNetworks ?? current.MeteredNetworks!).Names.Count);

    /// <summary>Reads a backup and checks everything in it but the rules, which the engine checks.</summary>
    /// <exception cref="ArgumentException">Something in it can't be used. The message says what.</exception>
    public static SetupBackup Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"invalid JSON: {ex.Message}");
        }
        if (root is JsonArray)
            throw new ArgumentException("This file holds rules and nothing else. Use Import on the Rules tab or `onl rules import` for it.");
        if (root is not JsonObject file || file["version"] is not JsonValue number || !number.TryGetValue(out int version) || version < 1)
            throw new ArgumentException("This isn't a backup of the setup. A backup says its version.");
        if (version > CurrentVersion)
            throw new ArgumentException("This backup comes from a newer version of OpenNetLimit. Update this one first.");
        if (file.Select(section => section.Key).FirstOrDefault(name => name != "version" && !Sections.Contains(name)) is { } unknown)
            throw new ArgumentException($"A backup has no section \"{unknown}\". It can have {string.Join(", ", Sections)}.");
        if (Sections.All(name => file[name] is null))
            throw new ArgumentException("There's nothing in this backup to restore.");

        return new SetupBackup
        {
            Rules = Section(file, "rules", section => JsonNode.Parse(section) as JsonArray ?? throw new ArgumentException("it isn't a list")),
            Alerts = Section(file, "alerts", ReadAlerts),
            Profiles = Section(file, "profiles", ReadProfiles),
            PcLimit = Section(file, "pcLimit", section => ReadPcLimit(section)),
            AutoPause = Section(file, "autoPause", section =>
                AutoPauseConfig.TryApplyJson(OnOrOff(section, "enabled", "processes"), new AutoPauseConfig(), out var config, out var error)
                    && config is not null
                    ? config
                    : throw new ArgumentException(error)),
            AskMode = Section(file, "askMode", section =>
                JsonSerializer.Deserialize<StateFileStore.AskModeFile>(OnOrOff(section, "enabled", "askWhenMetered"), JsonOptions)!),
            MeteredNetworks = Section(file, "meteredNetworks", Core.Models.MeteredNetworks.Parse)
        };
    }

    private static T? Section<T>(JsonObject file, string name, Func<string, T> read) where T : class
    {
        if (file[name] is not { } section)
            return null;
        try
        {
            return read(section.ToJsonString());
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            throw new ArgumentException($"Nothing was restored, because {name} in the backup can't be used: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Checks that a section says whether it's on and holds no key but <paramref name="keys"/>.
    /// Read without this, Ask mode went off for an <c>{}</c> or a misspelled key, and auto-pause,
    /// which is on by default, came on for one that left <c>enabled</c> out.
    /// </summary>
    private static string OnOrOff(string json, params string[] keys)
    {
        if (JsonNode.Parse(json) is not JsonObject section)
            throw new ArgumentException("it isn't an object");
        if (section.Select(field => field.Key).FirstOrDefault(key => !keys.Contains(key, StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new ArgumentException($"it has no \"{unknown}\". It can have {string.Join(", ", keys)}.");
        if (section.FirstOrDefault(field => field.Key.Equals("enabled", StringComparison.OrdinalIgnoreCase)).Value is not JsonValue enabled
            || enabled.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("it doesn't say whether it's on. Add \"enabled\": true or false.");
        return json;
    }

    private static List<BandwidthAlertRule> ReadAlerts(string json)
    {
        var alerts = new List<BandwidthAlertRule>();
        foreach (var alert in JsonSerializer.Deserialize<List<BandwidthAlertRule?>>(json, JsonOptions)!)
        {
            BandwidthAlertTracker.Validate(alert ?? throw new ArgumentException("an alert in the list is empty"), existing: null);
            alerts.Add(alert);
        }
        return alerts;
    }

    private static WholePcLimit ReadPcLimit(string json) =>
        WholePcLimit.Parse(json, out var problem) ?? throw new ArgumentException(problem);

    /// <summary>
    /// Reading the saved profiles drops what it can't use, so the rest still work. Here that would
    /// lose part of a backup without a word, so it's an error.
    /// </summary>
    private static ProfilesState ReadProfiles(string json)
    {
        var state = JsonSerializer.Deserialize<ProfilesState>(json, JsonOptions)!;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ProfilesState.DefaultProfileName };
        foreach (var raw in state.Profiles ?? [])
        {
            if (!ProfilesState.TryNormalizeName(raw, out var name, out var error))
                throw new ArgumentException(error);
            names.Add(name);
        }
        if (names.Count > ProfilesState.MaxProfiles)
            throw new ArgumentException($"there can't be more than {ProfilesState.MaxProfiles}");
        foreach (var name in (state.Triggers ?? []).Keys.Concat((state.PcLimits ?? []).Keys).Append(state.ActiveProfile))
        {
            if (!names.Contains(name ?? string.Empty))
                throw new ArgumentException($"there's no profile \"{name}\" in the list");
        }
        foreach (var triggers in (state.Triggers ?? []).Values)
            ProfileTriggers.Apply(JsonSerializer.Serialize(triggers, JsonOptions), new ProfileTriggers());
        foreach (var limit in (state.PcLimits ?? []).Values)
            ReadPcLimit(JsonSerializer.Serialize(limit, JsonOptions));
        return state.Normalized();
    }
}
