using System.Globalization;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>The editor field an error is about, so the dialog can put the cursor there.</summary>
public enum DraftField { None, Target, Service, Download, Upload, Start, End, MoreHours, Quota, Throttle, RemoteAddress, RemotePort, Domain, Country }

/// <summary>Preset duration choices offered in SetLimitDialog, RuleEditorDialog, and AskPromptWindow.</summary>
public enum RuleDurationPreset
{
    KeepExisting,
    Forever,
    Minutes15,
    Hours1,
    Hours4,
    Hours24
}

public static class RuleDurationPresets
{
    public static TimeSpan? ToTimeSpan(RuleDurationPreset preset) => preset switch
    {
        RuleDurationPreset.Minutes15 => TimeSpan.FromMinutes(15),
        RuleDurationPreset.Hours1 => TimeSpan.FromHours(1),
        RuleDurationPreset.Hours4 => TimeSpan.FromHours(4),
        RuleDurationPreset.Hours24 => TimeSpan.FromHours(24),
        _ => null
    };

    public static DateTime? ResolveActiveUntil(RuleDurationPreset preset, DateTime? existingActiveUntil, DateTime? utcNow = null) =>
        preset switch
        {
            RuleDurationPreset.KeepExisting => existingActiveUntil,
            RuleDurationPreset.Forever => null,
            _ => ToTimeSpan(preset) is { } span ? RuleDuration.ActiveUntilFrom(span, utcNow) : null
        };
}

/// <summary>
/// The unit a data cap is typed and shown in. MB and GB count in thousands, as phone plans bill:
/// 10 GB is 10,000,000,000 bytes. MiB and GiB count in 1,024s, as Windows shows file sizes.
/// </summary>
public enum CapUnit { Megabytes, Gigabytes, Mebibytes, Gibibytes }

public static class CapUnits
{
    /// <summary>In the order the editor offers them.</summary>
    public static IReadOnlyList<CapUnit> All { get; } = [CapUnit.Megabytes, CapUnit.Gigabytes, CapUnit.Mebibytes, CapUnit.Gibibytes];

    public static long Bytes(CapUnit unit) => unit switch
    {
        CapUnit.Megabytes => 1_000_000,
        CapUnit.Gigabytes => 1_000_000_000,
        CapUnit.Mebibytes => 1L << 20,
        _ => 1L << 30
    };

    public static string Label(CapUnit unit) => unit switch
    {
        CapUnit.Megabytes => "MB",
        CapUnit.Gigabytes => "GB",
        CapUnit.Mebibytes => "MiB",
        _ => "GiB"
    };

    /// <summary>
    /// The largest unit that holds a cap in whole numbers, so it reopens as it was typed, or null
    /// for one set in bytes through the API that none holds.
    /// </summary>
    public static CapUnit? Exact(long bytes)
    {
        foreach (var unit in (CapUnit[])[CapUnit.Gigabytes, CapUnit.Gibibytes, CapUnit.Megabytes, CapUnit.Mebibytes])
        {
            if (bytes > 0 && bytes % Bytes(unit) == 0)
                return unit;
        }
        return null;
    }

    /// <summary>The unit the editor shows a cap in: <see cref="Exact"/>, else MiB, the megabytes it took before.</summary>
    public static CapUnit Of(long bytes) => Exact(bytes) ?? CapUnit.Mebibytes;

    /// <summary>An amount in <paramref name="unit"/>, decimals as the app's language writes them: "4,21 GB".</summary>
    public static string Format(long bytes, CapUnit unit) =>
        string.Create(ByteFormatting.Numbers, $"{(decimal)bytes / Bytes(unit):0.##} {Label(unit)}");
}

/// <summary>
/// A rule built from the editor, or the resource key that says what to fix and where. A key whose
/// text has a {0} in it gets <paramref name="ErrorDetail"/> there: the part of the field that's wrong.
/// </summary>
public sealed record RuleDraftResult(BandwidthRule? Rule, string? ErrorKey, DraftField Field = DraftField.None, string? ErrorDetail = null)
{
    /// <summary>What to fix, in the current language, or null when there's a rule.</summary>
    public string? ErrorText => ErrorKey is null ? null
        : ErrorDetail is null ? LocalizationManager.Text(ErrorKey) : LocalizationManager.Format(ErrorKey, ErrorDetail);
}

/// <summary>
/// The rule editor's fields as the user typed them. <see cref="Build"/> checks them and turns
/// them into a rule. It starts from a copy of the rule being edited, so what the editor doesn't
/// show (connection filters, active dates, match order, profile) survives an edit, and a number the
/// user left alone keeps its exact byte value instead of being rounded to whole KB or MB.
/// </summary>
public sealed class RuleDraft
{
    public const long BytesPerKilobyte = 1024;
    public const long BytesPerMegabyte = 1024 * 1024;
    private const long DefaultThrottleBytesPerSecond = 10 * BytesPerKilobyte;
    private const int DefaultWarningPercent = 80;
    private static readonly string[] TimeFormats = ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"];

    public string Name { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessPath { get; set; } = string.Empty;

    /// <summary>A Windows service, which puts the rule on the svchost it runs in. Stands alone.</summary>
    public string ServiceName { get; set; } = string.Empty;

    public RuleAction Action { get; set; } = RuleAction.Limit;

    /// <summary>How the program shares the whole-PC limit. Not for a Block rule.</summary>
    public TrafficPriority TrafficPriority { get; set; } = TrafficPriority.Normal;

    /// <summary>The whole-PC limit leaves the program out. Not for a Block rule.</summary>
    public bool SkipPcLimit { get; set; }
    public RateDisplayUnit RateUnit { get; set; } = RateDisplayUnit.BytesPerSecond;
    public string DownloadKbps { get; set; } = "0";
    public string UploadKbps { get; set; } = "0";

    /// <summary>Every process of the program gets the speeds to itself instead of sharing them.</summary>
    public bool LimitEachProcess { get; set; }

    /// <summary>
    /// The program runs other apps (<see cref="HostPrograms"/>), so each of its processes gets the
    /// speeds to itself whatever <see cref="LimitEachProcess"/> says. A connection filter makes one
    /// limit for everything the rule matches, so not with one.
    /// </summary>
    internal bool AlwaysEachProcess =>
        HostPrograms.Contains(ProcessName, TypedPath)
        && TrafficScope == TrafficScope.All
        && new[] { RemoteAddressFilter, RemotePortFilter, ProtocolFilter, DnsDomainFilter, CountryFilter }.All(string.IsNullOrWhiteSpace);

    /// <summary>The programs it starts follow the rule with it.</summary>
    public bool IncludeChildren { get; set; }

    /// <summary>
    /// <see cref="BandwidthRule.CanIncludeChildren"/> for what's typed so far. Its box is hidden
    /// otherwise, and what was ticked in it counts again with another program.
    /// </summary>
    internal bool CanIncludeChildren =>
        string.IsNullOrWhiteSpace(ServiceName) && !ShellPrograms.Contains(ProcessName, TypedPath);

    private string? TypedPath => ProcessPath.Trim().Trim('"').Trim() is { Length: > 0 } path ? path : null;

    public string ScheduleStart { get; set; } = string.Empty;
    public string ScheduleEnd { get; set; } = string.Empty;

    /// <summary>More hours on the same days. A pair with nothing in it doesn't count.</summary>
    public List<(string Start, string End)> MoreHours { get; set; } = [];

    /// <summary>Checked days, indexed by <see cref="DayOfWeek"/>. None checked means every day.</summary>
    public bool[] Days { get; } = new bool[7];

    /// <summary>Apply only while Windows counts the PC's connection as metered.</summary>
    public bool MeteredOnly { get; set; }

    /// <summary>The networks the rule applies on, one name per line. Empty means any network.</summary>
    public string NetworkNames { get; set; } = string.Empty;

    public string GroupName { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public RuleDurationPreset Duration { get; set; } = RuleDurationPreset.Forever;
    public TrafficScope TrafficScope { get; set; } = TrafficScope.All;
    public string RemoteAddressFilter { get; set; } = string.Empty;
    public string RemotePortFilter { get; set; } = string.Empty;
    public string ProtocolFilter { get; set; } = string.Empty;
    public string DnsDomainFilter { get; set; } = string.Empty;
    public string CountryFilter { get; set; } = string.Empty;
    public string PublisherFilter { get; set; } = string.Empty;
    public bool HasQuota { get; set; }
    /// <summary>How much the data cap allows, in <see cref="QuotaUnit"/>.</summary>
    public string QuotaAmount { get; set; } = "1";
    public CapUnit QuotaUnit { get; set; } = CapUnit.Gigabytes;
    public QuotaPeriod QuotaPeriod { get; set; } = QuotaPeriod.Daily;

    /// <summary>The day of the month a monthly cap starts over on. The other periods keep it unused.</summary>
    public int QuotaResetDay { get; set; } = 1;
    public QuotaAction QuotaAction { get; set; } = QuotaAction.Throttle;
    public string ThrottleKbps { get; set; } = "10";

    public static RuleDraft ForNew(RateDisplayUnit rateUnit) => new()
    {
        RateUnit = rateUnit,
        ThrottleKbps = rateUnit == RateDisplayUnit.BitsPerSecond ? "80" : "10"
    };

    public static RuleDraft From(BandwidthRule rule, RateDisplayUnit rateUnit = RateDisplayUnit.BytesPerSecond)
    {
        var speedUnit = DisplayUnits.InputUnitBytes(rateUnit);
        var draft = new RuleDraft
        {
            Name = rule.Name,
            ProcessName = rule.ProcessName ?? string.Empty,
            ProcessPath = rule.ProcessPath ?? string.Empty,
            ServiceName = rule.ServiceName ?? string.Empty,
            Action = rule.Action,
            TrafficPriority = rule.TrafficPriority,
            SkipPcLimit = rule.SkipPcLimit,
            RateUnit = rateUnit,
            // Show what the engine applies: a direction the rule leaves out isn't limited.
            DownloadKbps = Units(rule.Direction is RuleDirection.Upload ? 0 : rule.DownloadBytesPerSecond, speedUnit),
            UploadKbps = Units(rule.Direction is RuleDirection.Download ? 0 : rule.UploadBytesPerSecond, speedUnit),
            LimitEachProcess = rule.LimitEachProcess,
            IncludeChildren = rule.IncludeChildren,
            ScheduleStart = rule.Schedule?.StartTime is { } start ? FormatTime(start) : string.Empty,
            ScheduleEnd = rule.Schedule?.EndTime is { } end ? FormatTime(end) : string.Empty,
            MoreHours = [.. (rule.Schedule?.MoreHours ?? []).Select(hours => (
                hours?.StartTime is { } from ? FormatTime(from) : string.Empty,
                hours?.EndTime is { } to ? FormatTime(to) : string.Empty))],
            MeteredOnly = rule.MeteredOnly,
            NetworkNames = string.Join(Environment.NewLine, rule.NetworkNames ?? []),
            GroupName = rule.GroupName ?? string.Empty,
            Note = rule.Note ?? string.Empty,
            ProfileName = rule.ProfileName ?? string.Empty,
            Enabled = rule.Enabled,
            Duration = rule.ActiveUntil.HasValue ? RuleDurationPreset.KeepExisting : RuleDurationPreset.Forever,
            TrafficScope = rule.TrafficScope,
            RemoteAddressFilter = rule.RemoteAddressFilter ?? string.Empty,
            RemotePortFilter = rule.RemotePortFilter?.Text ?? string.Empty,
            ProtocolFilter = rule.ProtocolFilter ?? string.Empty,
            DnsDomainFilter = rule.DnsDomainFilter ?? string.Empty,
            CountryFilter = rule.CountryFilter is { Length: > 0 } ? string.Join(", ", rule.CountryFilter) : string.Empty,
            PublisherFilter = rule.PublisherFilter ?? string.Empty,
            HasQuota = rule.Quota is not null,
            ThrottleKbps = rateUnit == RateDisplayUnit.BitsPerSecond ? "80" : "10"
        };
        foreach (var day in rule.Schedule?.ActiveDays ?? [])
            draft.Days[(int)day] = true;
        if (rule.Quota is { } quota)
        {
            draft.QuotaUnit = CapUnits.Of(quota.LimitBytes);
            draft.QuotaAmount = Units(quota.LimitBytes, CapUnits.Bytes(draft.QuotaUnit));
            draft.QuotaPeriod = quota.Period;
            draft.QuotaResetDay = quota.ResetDay;
            draft.QuotaAction = quota.OnExceeded;
            draft.ThrottleKbps = Units(quota.ThrottleBytesPerSecond, speedUnit);
        }
        return draft;
    }

    /// <summary>Checks the fields and builds the rule, starting from <paramref name="original"/> when editing.</summary>
    public RuleDraftResult Build(BandwidthRule? original, DateTime? utcNow = null)
    {
        var rule = original?.Clone() ?? new BandwidthRule();
        var processName = ProcessName.Trim();
        // Explorer's "Copy as path" wraps the path in quotes.
        var processPath = ProcessPath.Trim().Trim('"').Trim();
        var serviceName = ServiceName.Trim();
        if (processName.Length == 0 && processPath.Length == 0 && serviceName.Length == 0)
            return Fail("RuleEditor_NeedTarget", DraftField.Target);
        // The service decides which process the rule covers, so a name or path beside it would
        // only narrow it to nothing. The service turns such a rule away too.
        if (serviceName.Length > 0 && (processName.Length > 0 || processPath.Length > 0))
            return Fail("RuleEditor_ServiceAlone", DraftField.Service);

        rule.Name = Name.Trim();
        rule.ProcessName = processName.Length == 0 ? null : processName;
        rule.ProcessPath = processPath.Length == 0 ? null : processPath;
        rule.ServiceName = serviceName.Length == 0 ? null : serviceName;
        // A rule on svchost by name or path never matches, and the service won't add one. A rule
        // saved like that before service rules existed can still be edited and turned off.
        if (rule.TargetsServiceHost() && original?.TargetsServiceHost() != true)
            return Fail("RuleEditor_UseService", DraftField.Service);
        rule.Action = Action;
        rule.TrafficPriority = Action == RuleAction.Block ? TrafficPriority.Normal : TrafficPriority;
        rule.SkipPcLimit = SkipPcLimit && Action != RuleAction.Block;
        // Its box shows only for Limit. A rule added outside the app can have it with another action,
        // and keeps it as long as the action stays the same.
        rule.LimitEachProcess = LimitEachProcess && (Action == RuleAction.Limit || Action == original?.Action);
        rule.IncludeChildren = IncludeChildren && rule.CanIncludeChildren;
        rule.Enabled = Enabled;
        rule.GroupName = GroupName.Trim() is { Length: > 0 } group ? group : null;
        rule.Note = Note;
        rule.ProfileName = ProfileName.Trim() is { Length: > 0 } profile ? profile : null;
        rule.MeteredOnly = MeteredOnly;
        var networks = NetworkLines(NetworkNames);
        rule.NetworkNames = networks.Length == 0 ? null : networks;
        rule.ActiveUntil = RuleDurationPresets.ResolveActiveUntil(Duration, original?.ActiveUntil, utcNow);

        rule.TrafficScope = TrafficScope;
        var remoteAddress = RemoteAddressFilter.Trim();
        if (remoteAddress.Length > 0 && !BandwidthRule.IsValidRemoteAddressFilter(remoteAddress))
            return Fail("RuleEditor_BadAddress", DraftField.RemoteAddress);
        rule.RemoteAddressFilter = remoteAddress.Length == 0 ? null : remoteAddress;

        var ports = RemotePortFilter.Trim() is { Length: > 0 } portText ? PortFilter.Parse(portText) : null;
        if (ports is { Problem: not PortFilterProblem.None })
        {
            return new RuleDraftResult(null, ports.Problem switch
            {
                PortFilterProblem.Missing => "RuleEditor_PortMissing",
                PortFilterProblem.OutOfRange => "RuleEditor_PortOutOfRange",
                PortFilterProblem.Backwards => "RuleEditor_PortBackwards",
                _ => "RuleEditor_BadPort"
            }, DraftField.RemotePort, ports.WrongPart);
        }
        rule.RemotePortFilter = ports;

        var protocolText = ProtocolFilter.Trim();
        rule.ProtocolFilter = protocolText.Length == 0 ? null : protocolText;

        var domainText = DnsDomainFilter.Trim();
        if (domainText.Length > 0 && !BandwidthRule.IsValidDomainFilter(domainText)
            && !string.Equals(domainText, original?.DnsDomainFilter, StringComparison.Ordinal))
            return Fail("RuleEditor_BadDomain", DraftField.Domain);
        rule.DnsDomainFilter = domainText.Length == 0 ? null : domainText;

        if (!RuleDuration.TryParseCountryCodes(CountryFilter, out var countryCodes))
            return Fail("RuleEditor_BadCountry", DraftField.Country);
        rule.CountryFilter = countryCodes;

        var publisherText = PublisherFilter.Trim();
        if (publisherText.Length == 0 || !rule.MatchesPublisher(publisherText))
            rule.PublisherOrganization = null;
        rule.PublisherFilter = publisherText.Length == 0 ? null : publisherText;

        if (Action == RuleAction.Limit)
        {
            var originalDown = original is { Direction: not RuleDirection.Upload } ? original.DownloadBytesPerSecond : 0;
            var originalUp = original is { Direction: not RuleDirection.Download } ? original.UploadBytesPerSecond : 0;
            if (!TrySpeed(DownloadKbps, RateUnit, originalDown, out var down))
                return Fail("RuleEditor_BadSpeed", DraftField.Download);
            if (!TrySpeed(UploadKbps, RateUnit, originalUp, out var up))
                return Fail("RuleEditor_BadSpeed", DraftField.Upload);
            // With a data cap, no speed limit is fine: the rule only acts once the cap runs out.
            if (down == 0 && up == 0 && !HasQuota)
                return Fail("RuleEditor_NeedLimit", DraftField.Download);
            rule.Direction = RuleDirection.Both;
            rule.DownloadBytesPerSecond = down;
            rule.UploadBytesPerSecond = up;
        }

        var oldStart = original?.Schedule?.StartTime;
        var oldEnd = original?.Schedule?.EndTime;
        if (!ReadTime(ScheduleStart, oldStart, out var startTime))
            return Fail("RuleEditor_BadTime", DraftField.Start);
        if (!ReadTime(ScheduleEnd, oldEnd, out var endTime))
            return Fail("RuleEditor_BadTime", DraftField.End);
        var moreHours = new List<ScheduleHours>();
        foreach (var (start, end) in MoreHours.Where(hours => !IsBlank(hours)))
        {
            var kept = original?.Schedule?.MoreHours?.FirstOrDefault(hours => hours is { StartTime: { } from, EndTime: { } to }
                && FormatTime(from) == start.Trim() && FormatTime(to) == end.Trim());
            if (!ReadTime(start, kept?.StartTime, out var moreStart) || !ReadTime(end, kept?.EndTime, out var moreEnd)
                || moreStart is null || moreEnd is null)
                return Fail("RuleEditor_BadTime", DraftField.MoreHours);
            moreHours.Add(new ScheduleHours(moreStart, moreEnd));
        }
        // A time window needs both ends. A lone time the rule already had (set through the API,
        // where it does nothing) is left as it was, so the rest of the rule can still be edited.
        if (startTime.HasValue != endTime.HasValue && (startTime != oldStart || endTime != oldEnd || moreHours.Count > 0))
            return Fail("RuleEditor_BadTime", startTime is null ? DraftField.Start : DraftField.End);
        // The first hours were emptied, so the next ones take their place.
        if (startTime is null && moreHours.Count > 0)
        {
            (startTime, endTime) = moreHours[0];
            moreHours.RemoveAt(0);
        }
        var days = Enumerable.Range(0, 7).Where(i => Days[i]).Select(i => (DayOfWeek)i).ToArray();
        rule.Schedule = startTime is null && endTime is null && days.Length == 0
            ? null
            : new RuleSchedule
            {
                StartTime = startTime,
                EndTime = endTime,
                MoreHours = moreHours.Count > 0 ? [.. moreHours] : null,
                ActiveDays = days.Length > 0 ? days : null
            };

        if (!HasQuota)
        {
            rule.Quota = null;
            return new RuleDraftResult(rule, null);
        }

        var oldQuota = original?.Quota;
        if (!TryCap(QuotaAmount, QuotaUnit, oldQuota?.LimitBytes ?? 0, out var quotaBytes) || quotaBytes == 0)
            return Fail("RuleEditor_NeedQuota", DraftField.Quota);
        var originalThrottle = oldQuota?.ThrottleBytesPerSecond ?? 0;
        var throttle = oldQuota?.ThrottleBytesPerSecond ?? DefaultThrottleBytesPerSecond;
        if (QuotaAction == QuotaAction.Throttle &&
            (!TrySpeed(ThrottleKbps, RateUnit, originalThrottle, out throttle) || throttle == 0))
            return Fail(RateUnit == RateDisplayUnit.BitsPerSecond ? "RuleEditor_NeedThrottleBits" : "RuleEditor_NeedThrottle", DraftField.Throttle);
        rule.Quota = new QuotaConfig
        {
            LimitBytes = quotaBytes,
            Period = QuotaPeriod,
            ResetDay = QuotaResetDay,
            OnExceeded = QuotaAction,
            ThrottleBytesPerSecond = throttle,
            WarningPercent = oldQuota?.WarningPercent ?? DefaultWarningPercent
        };
        return new RuleDraftResult(rule, null);
    }

    private static RuleDraftResult Fail(string key, DraftField field) => new(null, key, field);

    /// <summary>The names in the networks box: one a line, trimmed, with blank lines and repeats left out.</summary>
    internal static string[] NetworkLines(string text) =>
        [.. text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The networks box with <paramref name="names"/> added under what's there, less the names it has.</summary>
    internal static string AddNetworks(string text, IEnumerable<string> names)
    {
        var lines = NetworkLines(text).ToList();
        foreach (var name in names.Select(n => n.Trim()))
        {
            if (name.Length > 0 && !lines.Contains(name, StringComparer.OrdinalIgnoreCase))
                lines.Add(name);
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Hours and minutes, plus the seconds when the time has any, so an edit doesn't drop them.</summary>
    internal static string FormatTime(TimeOnly time) =>
        time.ToString(time.Second == 0 && time.Millisecond == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Whole units, rounded up so a rule set in bytes never shows as 0.</summary>
    internal static long UnitsValue(long bytes, long unit) =>
        bytes <= 0 ? 0 : ((bytes - 1) / unit) + 1;

    /// <summary>Whole units, rounded up so a rule set in bytes never shows as 0.</summary>
    internal static string Units(long bytes, long unit) =>
        UnitsValue(bytes, unit).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a whole number of units. Text that still reads as <paramref name="originalBytes"/>
    /// keeps that exact value.
    /// </summary>
    internal static bool TryBytes(string text, long unit, long originalBytes, out long bytes)
    {
        bytes = 0;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return true;
        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            return false;
        if (originalBytes > 0 && trimmed == Units(originalBytes, unit))
        {
            bytes = originalBytes;
            return true;
        }
        if (value > long.MaxValue / unit)
            return false;
        bytes = value * unit;
        return true;
    }

    /// <summary>
    /// Reads a data cap in <paramref name="unit"/>, with a point or a comma for decimals ("1,5" GB).
    /// Text that still reads as <paramref name="originalBytes"/> in the unit the rule opened in
    /// keeps that exact value. "10" moved from GB to GiB is a new cap.
    /// </summary>
    internal static bool TryCap(string text, CapUnit unit, long originalBytes, out long bytes)
    {
        bytes = 0;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return true;
        var unitBytes = CapUnits.Bytes(unit);
        if (originalBytes > 0 && unit == CapUnits.Of(originalBytes) && trimmed == Units(originalBytes, unitBytes))
        {
            bytes = originalBytes;
            return true;
        }
        if (!SpeedText.TryDecimal(trimmed, out var value) || value > long.MaxValue / unitBytes)
            return false;
        bytes = (long)decimal.Floor(value * unitBytes);
        return true;
    }

    /// <summary>
    /// Reads a speed: a whole number of <paramref name="unit"/>'s KB/s or Kbps, or one that says
    /// its own unit. Text that still reads as <paramref name="originalBytes"/> keeps that exact
    /// value, and an empty box is 0.
    /// </summary>
    internal static bool TrySpeed(string text, RateDisplayUnit unit, long originalBytes, out long bytes)
    {
        bytes = 0;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return true;
        if (originalBytes > 0 && trimmed == Units(originalBytes, DisplayUnits.InputUnitBytes(unit)))
        {
            bytes = originalBytes;
            return true;
        }
        if (!SpeedText.TryParse(trimmed, unit, out var speed))
            return false;
        bytes = speed.BytesPerSecond;
        return true;
    }

    /// <summary>
    /// Reads a time, or none from an empty field. Text that still reads as
    /// <paramref name="original"/> keeps it exactly.
    /// </summary>
    private static bool ReadTime(string text, TimeOnly? original, out TimeOnly? time)
    {
        time = null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return true;
        if (original is { } kept && trimmed == FormatTime(kept))
        {
            time = kept;
            return true;
        }
        if (!TimeOnly.TryParseExact(trimmed, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        time = parsed;
        return true;
    }

    internal static bool IsTime(string text) => ReadTime(text, null, out var time) && time is not null;

    internal static bool IsBlank((string Start, string End) hours) => string.IsNullOrWhiteSpace(hours.Start + hours.End);
}

/// <summary>An alert built from the editor, or the resource key that says what to fix.</summary>
public sealed record AlertDraftResult(BandwidthAlertRule? Alert, string? ErrorKey);

/// <summary>The alert editor's fields as typed. An alert with no program watches every app.</summary>
public sealed class AlertDraft
{
    public string Name { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessPath { get; set; } = string.Empty;
    public RuleDirection Direction { get; set; } = RuleDirection.Both;
    public RateDisplayUnit RateUnit { get; set; } = RateDisplayUnit.BytesPerSecond;
    public string ThresholdKbps { get; set; } = "1024";
    public string CooldownMinutes { get; set; } = "5";
    public bool Enabled { get; set; } = true;

    public static AlertDraft ForNew(RateDisplayUnit rateUnit) => new()
    {
        RateUnit = rateUnit,
        ThresholdKbps = rateUnit == RateDisplayUnit.BitsPerSecond ? "8000" : "1024"
    };

    public static AlertDraft From(BandwidthAlertRule alert, RateDisplayUnit rateUnit = RateDisplayUnit.BytesPerSecond) => new()
    {
        Name = alert.Name,
        ProcessName = alert.ProcessName ?? string.Empty,
        ProcessPath = alert.ProcessPath ?? string.Empty,
        Direction = alert.Direction,
        RateUnit = rateUnit,
        ThresholdKbps = RuleDraft.Units(alert.ThresholdBytesPerSecond, DisplayUnits.InputUnitBytes(rateUnit)),
        CooldownMinutes = RuleDraft.Units(alert.CooldownSeconds, 60),
        Enabled = alert.Enabled
    };

    public AlertDraftResult Build(BandwidthAlertRule? original)
    {
        if (!RuleDraft.TrySpeed(ThresholdKbps, RateUnit, original?.ThresholdBytesPerSecond ?? 0, out var threshold) ||
            threshold == 0)
            return new AlertDraftResult(null, RateUnit == RateDisplayUnit.BitsPerSecond ? "AlertEditor_NeedThresholdBits" : "AlertEditor_NeedThreshold");
        if (!RuleDraft.TryBytes(CooldownMinutes, 60, original?.CooldownSeconds ?? 0, out var cooldown) || cooldown > int.MaxValue)
            return new AlertDraftResult(null, "RuleEditor_BadNumber");

        var processName = ProcessName.Trim();
        var processPath = ProcessPath.Trim().Trim('"').Trim();
        return new AlertDraftResult(new BandwidthAlertRule
        {
            Id = original?.Id ?? Guid.NewGuid(),
            Name = Name.Trim(),
            ProcessName = processName.Length == 0 ? null : processName,
            ProcessPath = processPath.Length == 0 ? null : processPath,
            Direction = Direction,
            ThresholdBytesPerSecond = threshold,
            CooldownSeconds = (int)cooldown,
            Enabled = Enabled
        }, null);
    }
}
