using System.ComponentModel;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>A limit the right-click menu sets in one click, the same both ways.</summary>
public sealed class LimitPreset : INotifyPropertyChanged
{
    private readonly string _bytesLabel;

    public LimitPreset(string bytesLabel, long bytesPerSecond)
    {
        _bytesLabel = bytesLabel;
        BytesPerSecond = bytesPerSecond;
    }

    public long BytesPerSecond { get; }

    public string Label => DisplayUnits.UseBitsPerSecond
        ? ByteFormatting.FormatRate(BytesPerSecond, RateDisplayUnit.BitsPerSecond)
        : _bytesLabel;

    internal void NotifyUnitChanged() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Decides whether the Set/Remove limit menu items work, and what to say when they don't.</summary>
public static class LimitMenu
{
    static LimitMenu()
    {
        DisplayUnits.UnitChanged += _ =>
        {
            foreach (var preset in Presets)
                preset.NotifyUnitChanged();
        };
    }

    /// <summary>The limits under Limit to in the right-click menu. Units follow the active display unit.</summary>
    public static IReadOnlyList<LimitPreset> Presets { get; } =
    [
        new("128 KB/s", 128 * 1024),
        new("512 KB/s", 512 * 1024),
        new("1 MB/s", 1024 * 1024),
        new("5 MB/s", 5 * 1024 * 1024)
    ];

    /// <summary>Returns the resource key explaining why the items are disabled, or null when they're usable.</summary>
    public static string? HintKey(bool isAdmin, bool hasSelection) =>
        !isAdmin ? "Menu_AdminRequired"
        : !hasSelection ? "Menu_SelectAppFirst"
        : null;

    /// <summary>
    /// Why no change can be made: the service turns changes away for
    /// <paramref name="changesRefused"/>, or the app isn't running as administrator. The refusal
    /// comes first since running as administrator wouldn't get past it. Null when changes go through.
    /// </summary>
    public static string? EditHint(bool isAdmin, string? changesRefused) =>
        changesRefused ?? (!isAdmin ? LocalizationManager.Text("Menu_AdminRequired") : null);

    /// <summary>
    /// The Limit rule Set limit changes: the first one on <paramref name="serviceName"/> when it
    /// names a service, otherwise the first of the program's own that reaches it. The service lists
    /// rules in the order it tries them, so that's the one in force, and a new rule after it would
    /// change nothing. A rule that's turned off, outside its hours or off its network isn't in
    /// force, so Set limit adds one rather than change numbers that wouldn't apply. Nor is one on a
    /// port or an address the program's limit: it covers only those connections.
    /// </summary>
    public static BandwidthRule? ExistingLimit(IEnumerable<BandwidthRule> rules, string processName, string? serviceName,
        string? processPath = null, DiagnosticInfo? status = null)
    {
        var program = ProcessNames.Normalize(processName) ?? processName;
        return rules.FirstOrDefault(r => r.Action == RuleAction.Limit && !r.HasConnectionFilters && InForce(r, status)
            && (serviceName is not null
                ? string.Equals(r.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)
                : IsProgramsOwn(r, program, processPath)));
    }

    /// <summary>
    /// A limit on the same target that was set for a while and has run out, for Set limit to use
    /// again. Only a plain one: hours, networks, a data cap, the whole limit for each process or the
    /// programs it starts would come back with it unasked.
    /// </summary>
    internal static BandwidthRule? RanOut(IEnumerable<BandwidthRule> rules, string processName, string? serviceName,
        string? processPath, DiagnosticInfo? status)
    {
        var program = ProcessNames.Normalize(processName) ?? processName;
        return rules.FirstOrDefault(r => r.Action == RuleAction.Limit && r.Enabled && r.IsExpired()
            && !r.HasConnectionFilters && string.IsNullOrWhiteSpace(r.PublisherFilter)
            && r.Schedule is null && r.Quota is null && !r.MeteredOnly && r.NetworkNames is not { Length: > 0 }
            && !r.LimitEachProcess && !r.IncludeChildren && r.AppliesInProfile(status?.ActiveProfile)
            && (serviceName is not null
                ? string.Equals(r.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)
                : IsProgramsOwn(r, program, processPath)));
    }

    /// <summary>
    /// A new Limit rule on the service when <paramref name="serviceName"/> names one, otherwise on
    /// the program, and on its path too when it's a svchost copy.
    /// </summary>
    public static BandwidthRule NewLimit(string processName, string? serviceName, long downloadBytesPerSecond,
        long uploadBytesPerSecond, string? processPath = null) => new()
    {
        ProcessName = serviceName is null ? processName : null,
        ProcessPath = serviceName is null ? SvchostCopyPath(processName, processPath) : null,
        ServiceName = serviceName,
        DownloadBytesPerSecond = downloadBytesPerSecond,
        UploadBytesPerSecond = uploadBytesPerSecond,
        Action = RuleAction.Limit
    };

    /// <summary>
    /// The path of a program called svchost that runs outside Windows' folders, which is some
    /// other program's copy. A rule reaches it by that path, since a rule on the name svchost
    /// alone is one on Windows' svchost. Null for Windows' own svchost and every other program.
    /// </summary>
    private static string? SvchostCopyPath(string processName, string? processPath) =>
        !string.IsNullOrWhiteSpace(processPath) && ProcessRowText.IsServiceHost(processName)
            && !WindowsFolders.Contain(processPath)
            ? processPath
            : null;

    /// <summary>
    /// The rules Remove limit deletes for a row: limits and blocks of the program's own that reach
    /// it, and those on any service running in it, which is the only way a rule reaches Windows'
    /// svchost. An Allow rule limits nothing. It keeps a wider rule, like one on the program's
    /// folder, off this program, so deleting it could only add a limit.
    /// </summary>
    public static IEnumerable<BandwidthRule> RulesFor(IEnumerable<BandwidthRule> rules, string processName,
        IReadOnlyList<string>? services, string? processPath = null)
    {
        var program = ProcessNames.Normalize(processName) ?? processName;
        return rules.Where(r => r.Action != RuleAction.Allow && (r.ServiceName is { } service
            ? services?.Contains(service, StringComparer.OrdinalIgnoreCase) == true
            : IsProgramsOwn(r, program, processPath)));
    }

    /// <summary>
    /// The rule that decides what happens to all of the program's traffic: the first one in force
    /// that reaches it, skipping those that only cover some connections (a port, an address, a
    /// domain). The service lists rules in the order it tries them. Null when no rule does.
    /// </summary>
    public static BandwidthRule? Deciding(IEnumerable<BandwidthRule> rules, string processName, string? processPath,
        IReadOnlyList<string>? services = null, DiagnosticInfo? status = null)
    {
        var program = ProcessNames.Normalize(processName) ?? processName;
        return rules.FirstOrDefault(r => !r.HasConnectionFilters && InForce(r, status)
            && r.MatchesProcessIgnoringPublisher(program, processPath, services));
    }

    /// <summary>
    /// Whether the rule is in force now: turned on, inside its hours, and on its network by the
    /// service's last status. Before the app has a status, the network isn't looked at.
    /// </summary>
    internal static bool InForce(BandwidthRule rule, DiagnosticInfo? status) =>
        status is null ? rule.IsActiveNow() : rule.IsActiveNow(status.Network, status.ActiveProfile);

    /// <summary>
    /// A match order that puts a new rule ahead of every rule reaching the program. Rules with the
    /// same order match in the order they were added, which puts a new one last.
    /// </summary>
    public static int OrderAbove(IEnumerable<BandwidthRule> rules, string processName, string? processPath,
        IReadOnlyList<string>? services = null)
    {
        var program = ProcessNames.Normalize(processName) ?? processName;
        var reaching = rules.Where(r => r.MatchesProcessIgnoringPublisher(program, processPath, services)).ToList();
        return reaching.Count == 0 ? 0 : reaching.Max(r => r.Priority) + 1;
    }

    /// <summary>Whether the rule is the program's own: see <see cref="IsProgramsOwn(BandwidthRule, string, string?)"/>.</summary>
    public static bool IsOwn(BandwidthRule rule, string processName, string? processPath) =>
        IsProgramsOwn(rule, ProcessNames.Normalize(processName) ?? processName, processPath);

    /// <summary>
    /// A new rule on the program by name, and on its path too when it's a svchost copy, like
    /// <see cref="NewLimit"/> makes.
    /// </summary>
    public static BandwidthRule NewOwn(string processName, string? processPath, RuleAction action) => new()
    {
        ProcessName = processName,
        ProcessPath = SvchostCopyPath(processName, processPath),
        Action = action
    };

    /// <summary>
    /// The rule names the program, or has no name and sits on its exact path, and the service
    /// would match it to the row: by path once the row's is known, by name until then, and never
    /// to Windows' svchost. A rule on a folder or pattern with no name covers other programs too,
    /// so it isn't this one's to change or delete.
    /// </summary>
    private static bool IsProgramsOwn(BandwidthRule rule, string program, string? processPath) =>
        rule.ServiceName is null
        && (string.Equals(rule.ProcessName, program, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(rule.ProcessName) && processPath is not null
                && string.Equals(rule.ProcessPath, processPath, StringComparison.OrdinalIgnoreCase))
        && rule.MatchesProcessIgnoringPublisher(program, processPath);
}
