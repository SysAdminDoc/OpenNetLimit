using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

/// <summary>
/// How long the traffic history is kept: hour by hour, and as one total a day, which takes far
/// less room and can stay for good.
/// </summary>
public sealed record HistoryRetention
{
    public const int MinHourlyDays = 30;
    public const int MaxHourlyDays = 365;
    public const int MinDailyDays = 90;
    public const int MaxDailyDays = 3650;

    /// <summary>The <see cref="DailyDays"/> of daily totals that are never removed.</summary>
    public const int Keep = 0;

    /// <summary>What a PC nobody changed it on does: 90 days of both, as in every version before there was a choice.</summary>
    public static readonly HistoryRetention Default = new();

    /// <summary>The longest there is, for when the saved setting can't be read: a guess mustn't remove anything.</summary>
    public static readonly HistoryRetention Longest = new() { HourlyDays = MaxHourlyDays, DailyDays = Keep };

    public int HourlyDays { get; init; } = 90;

    /// <summary>Days a daily total is kept, or <see cref="Keep"/> for good.</summary>
    public int DailyDays { get; init; } = 90;

    /// <summary>Why it can't be used, or null when it can. <paramref name="forGood"/> is what the caller takes for <see cref="Keep"/>.</summary>
    public string? Problem(string forGood = "0") =>
        HourlyDays is < MinHourlyDays or > MaxHourlyDays
            ? $"Hourly history is kept for {MinHourlyDays} to {MaxHourlyDays} days, not {HourlyDays}."
        : DailyDays is not Keep and (< MinDailyDays or > MaxDailyDays)
            ? $"Daily totals are kept for {MinDailyDays} to {MaxDailyDays} days, or {forGood} to keep them for good, not {DailyDays}."
        : null;

    /// <summary>Whether hourly history goes sooner than it would with <paramref name="before"/>.</summary>
    public bool ShortensHourly(HistoryRetention before) => HourlyDays < before.HourlyDays;

    /// <summary>Whether daily totals go sooner than they would with <paramref name="before"/>.</summary>
    public bool ShortensDaily(HistoryRetention before) =>
        DailyDays != Keep && (before.DailyDays == Keep || DailyDays < before.DailyDays);
}

/// <summary>What the service answers: how long history is kept, and when what's older is removed.</summary>
public sealed record HistoryRetentionStatus
{
    public int HourlyDays { get; init; } = HistoryRetention.Default.HourlyDays;

    /// <summary>Days a daily total is kept, or <see cref="HistoryRetention.Keep"/> for good.</summary>
    public int DailyDays { get; init; } = HistoryRetention.Default.DailyDays;

    /// <summary>When older history is removed next, in UTC. Null while no history is being recorded.</summary>
    public DateTime? NextCleanupAt { get; init; }

    /// <summary>When older history was last removed, in UTC. Null while it hasn't been since the service started.</summary>
    public DateTime? LastCleanupAt { get; init; }

    /// <summary>In the answer to a change, what was set before it, so whoever sent it can say what goes and put it back.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HistoryRetention? Previous { get; init; }

    [JsonIgnore]
    public HistoryRetention Retention => new() { HourlyDays = HourlyDays, DailyDays = DailyDays };
}

/// <summary>A change to how long history is kept. A field left null keeps what's set.</summary>
public sealed record HistoryRetentionChange
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] Fields = ["hourlyDays", "dailyDays"];

    /// <summary>The rest of what a read answers. A script may send it all back with one number changed.</summary>
    private static readonly string[] ReadOnlyFields = ["nextCleanupAt", "lastCleanupAt"];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HourlyDays { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DailyDays { get; init; }

    [JsonIgnore]
    public bool IsEmpty => HourlyDays is null && DailyDays is null;

    /// <summary>What <paramref name="current"/> becomes with this change.</summary>
    public HistoryRetention ApplyTo(HistoryRetention current) => new()
    {
        HourlyDays = HourlyDays ?? current.HourlyDays,
        DailyDays = DailyDays ?? current.DailyDays
    };

    /// <summary>The change that turns <paramref name="from"/> into <paramref name="to"/>, with only what differs in it.</summary>
    public static HistoryRetentionChange Between(HistoryRetention from, HistoryRetention to) => new()
    {
        HourlyDays = to.HourlyDays == from.HourlyDays ? null : to.HourlyDays,
        DailyDays = to.DailyDays == from.DailyDays ? null : to.DailyDays
    };

    /// <summary>
    /// Reads a change a client sent or a file holds, or gives what's wrong with it in
    /// <paramref name="problem"/>. Field names can be in any case. A field it doesn't know, one
    /// given twice, one set to null or no field at all is a problem, so a misspelled one can't
    /// leave history going sooner than its owner thinks.
    /// </summary>
    public static HistoryRetentionChange? Parse(string? json, out string? problem)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? string.Empty);
            problem = ProblemIn(doc.RootElement);
            if (problem is not null)
                return null;
            var change = doc.RootElement.Deserialize<HistoryRetentionChange>(ReadOptions)!;
            problem = change.ApplyTo(HistoryRetention.Default).Problem();
            return problem is null ? change : null;
        }
        catch (JsonException ex)
        {
            problem = $"invalid JSON: {ex.Message}";
            return null;
        }
    }

    private static string? ProblemIn(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return "invalid history setting: send a JSON object like {\"hourlyDays\":90,\"dailyDays\":365}";
        var seen = new HashSet<string>();
        foreach (var field in root.EnumerateObject())
        {
            if (ReadOnlyFields.Contains(field.Name, StringComparer.OrdinalIgnoreCase))
                continue;
            var known = Array.Find(Fields, f => f.Equals(field.Name, StringComparison.OrdinalIgnoreCase));
            if (known is null)
                return $"invalid history setting: there's no field \"{field.Name}\". It takes hourlyDays and dailyDays";
            if (!seen.Add(known))
                return $"invalid history setting: {known} is in it more than once";
            if (field.Value.ValueKind == JsonValueKind.Null)
                return $"invalid history setting: {known} can't be null. Leave it out to keep it as it is";
        }
        return seen.Count == 0 ? "invalid history setting: give hourlyDays, dailyDays or both" : null;
    }
}
