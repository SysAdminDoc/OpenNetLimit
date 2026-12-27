using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>Which driver file an event is about. Other programs ship one too.</summary>
public enum DriverCopy
{
    /// <summary>The event has no usable path, or Windows couldn't tell where the file it's compared with is.</summary>
    Unknown,

    /// <summary>The file it was compared with.</summary>
    Ours,

    /// <summary>A file somewhere else.</summary>
    Other
}

/// <summary>One entry Windows' Code Integrity log holds about a WinDivert driver.</summary>
/// <param name="PolicyId">The policy that was broken, when the event names one. Event 3033 never does.</param>
/// <param name="FilePath">The driver file as the event names it, usually \Device\HarddiskVolume3\...</param>
/// <param name="Copy">Whose file that is, once <see cref="DriverBlockEvents.Match"/> has compared it.</param>
public sealed record DriverBlockEvent(DateTime TimeUtc, int EventId, string? PolicyName = null, Guid? PolicyId = null,
    string? FilePath = null, DriverCopy Copy = DriverCopy.Unknown);

/// <summary>
/// What Windows wrote down when it refused to load the WinDivert driver. Errors 577 and 1275 only say
/// that it did. The Code Integrity log says which policy it was.
/// </summary>
public static class DriverBlockEvents
{
    /// <summary>A policy that only watches would have blocked the file. It loaded anyway.</summary>
    public const int Audited = 3076;

    /// <summary>A policy blocked the file.</summary>
    public const int Blocked = 3077;

    /// <summary>The file's signature wasn't good enough, often because it was revoked. Names no policy.</summary>
    public const int SignatureRefused = 3033;

    /// <summary>How far back a failed start looks.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How far back a running engine looks for a warning that Windows would block the driver. It logs
    /// one each time the driver loads, so an older one is about a driver or a policy that has changed since.
    /// </summary>
    public static readonly TimeSpan PlannedBlockWindow = TimeSpan.FromDays(30);

    /// <summary>
    /// What such a warning means and what to do about it, for the command line and the logs.
    /// The numbers are from Microsoft's page, as is that the countdown starts over.
    /// </summary>
    public const string PlannedBlockText =
        "Windows recorded that its driver policy would block the WinDivert driver OpenNetLimit uses. Limits keep working while " +
        "it only records, and its countdown to blocking starts over each time it sees the driver load. Only a PC that gets " +
        "through the whole countdown (30 days and 250 hours of use) without the driver, or one that already blocks, can refuse it. " +
        "What to do: " + PlannedBlockGuide;

    /// <summary>The driver guide's section about it.</summary>
    public const string PlannedBlockGuide =
        "https://github.com/SysAdminDoc/OpenNetLimit/blob/main/docs/enterprise-driver-deployment.md#windows-plans-to-block-the-driver";

    private const string Log = "Microsoft-Windows-CodeIntegrity/Operational";
    private static string DriverFile => WinDivertDriverFile.Name;

    /// <summary>What the driver's own version information calls it, on x64 too.</summary>
    private const string DriverOriginalName = "WinDivert.sys";

    private const string Guide = "See docs/enterprise-driver-deployment.md.";

    /// <summary>The log is 1 MB unless someone made it bigger, which is fewer entries than this.</summary>
    private const int MostRead = 4000;

    private const string DriverPolicy = "The Windows Driver Policy";

    // The names and IDs are in Microsoft's lists:
    // https://learn.microsoft.com/windows/security/application-security/application-control/app-control-for-business/operations/inbox-appcontrol-policies
    // https://support.microsoft.com/windows/hardware/drivers/the-windows-driver-policy
    private static readonly Dictionary<Guid, string> WindowsPolicies = new()
    {
        [new Guid("8F9CB695-5D48-48D6-A329-7202B44607E3")] = DriverPolicy,
        [new Guid("784C4414-79F4-4C32-A6A5-F0FB42A51D0D")] = DriverPolicy,
        [new Guid("D2BDA982-CCF6-4344-AC5B-0B44427B6816")] = "Microsoft's vulnerable driver blocklist",
        [new Guid("0283AC0F-FFF1-49AE-ADA1-8A933130CAD6")] = "Smart App Control",
        [new Guid("1283AC0F-FFF1-49AE-ADA1-8A933130CAD6")] = "Smart App Control"
    };

    /// <summary>
    /// The log's entries about the driver, newest first, from the last <paramref name="within"/>
    /// or from the whole log. Any signed-in user can read it. Throws when Windows won't hand it over.
    /// </summary>
    public static async Task<IReadOnlyList<DriverBlockEvent>> ReadAsync(TimeSpan? within, TimeSpan timeout, CancellationToken ct)
    {
        var age = within is { } span
            ? $" and TimeCreated[timediff(@SystemTime) <= {span.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)}]"
            : string.Empty;
        return Parse(await DiagnoseSources.RunAsync(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
            ["qe", Log, $"/q:*[System[(EventID={Audited} or EventID={Blocked} or EventID={SignatureRefused}){age}]]",
             $"/c:{MostRead.ToString(CultureInfo.InvariantCulture)}", "/rd:true", "/f:xml", "/e:Events"],
            timeout, exitCodeFails: true, ct));
    }

    /// <summary>
    /// Says for each event whether it's about one of <paramref name="driverFiles"/>, which are
    /// ordinary paths. The log names files by volume, so both are compared that way.
    /// </summary>
    public static IReadOnlyList<DriverBlockEvent> Match(IReadOnlyList<DriverBlockEvent> events, params IReadOnlyList<string> driverFiles)
    {
        if (events.Count == 0)
            return events;

        var ours = driverFiles.SelectMany(DevicePath.Of).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return events.Select(entry => entry with
        {
            Copy = ours.Count == 0 || DevicePath.FromAny(entry.FilePath) is not { } file ? DriverCopy.Unknown
                : ours.Contains(file) ? DriverCopy.Ours : DriverCopy.Other
        }).ToList();
    }

    /// <summary>Reads what <c>wevtutil qe /f:xml /e:Events</c> prints, keeping only what's about a WinDivert driver.</summary>
    internal static IReadOnlyList<DriverBlockEvent> Parse(string xml) => ParseAll(xml, onlyDriver: true);

    internal static IReadOnlyList<DriverBlockEvent> ParseAll(string xml, bool onlyDriver = false)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return [];

        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        var found = new List<DriverBlockEvent>();
        foreach (var entry in XDocument.Parse(xml).Descendants(ns + "Event"))
        {
            string? Field(string name) => entry.Element(ns + "EventData")?.Elements(ns + "Data")
                .FirstOrDefault(data => (string?)data.Attribute("Name") == name)?.Value.Trim();

            // 3076 and 3077 call it "File Name", 3033 calls it "FileNameBuffer".
            var file = Field("File Name") ?? Field("FileNameBuffer");
            var isDriver = string.IsNullOrEmpty(file)
                ? string.Equals(Field("OriginalFileName"), DriverOriginalName, StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileName(file), DriverFile, StringComparison.OrdinalIgnoreCase);
            if (onlyDriver && !isDriver)
                continue;

            var system = entry.Element(ns + "System");
            if (!int.TryParse(system?.Element(ns + "EventID")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !DateTime.TryParse((string?)system?.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                continue;

            var name = Field("PolicyName");
            found.Add(new DriverBlockEvent(time, id, string.IsNullOrEmpty(name) ? null : name,
                Guid.TryParse(Field("PolicyGUID"), out var policy) ? policy : null, string.IsNullOrEmpty(file) ? null : file));
        }
        return found;
    }

    /// <summary>
    /// When the Windows Driver Policy last logged that it would have blocked our driver, or null
    /// when it hasn't, going by <paramref name="events"/> after <see cref="Match"/>. That policy
    /// can go from watching to blocking by itself. Any other that only watches stays that way until
    /// someone changes it, so it's no reason for a warning. Neither is one from before Windows
    /// blocked the driver for real.
    /// </summary>
    public static DateTime? PlannedBlock(IReadOnlyList<DriverBlockEvent> events)
    {
        var ours = events.Where(e => e.Copy == DriverCopy.Ours).ToList();
        var planned = ours.Where(e => e.EventId == Audited && KnownName(e) == DriverPolicy).Max(e => (DateTime?)e.TimeUtc);
        var blocked = ours.Where(e => e.EventId == Blocked).Max(e => (DateTime?)e.TimeUtc);
        return blocked >= planned ? null : planned;
    }

    /// <summary>
    /// What stopped the driver, going by <paramref name="recent"/> after <see cref="Match"/>: the
    /// policy an event names, or that there's no such event, which points at antivirus and Memory
    /// Integrity instead. Another program's file is never the reason. An event that doesn't say
    /// whose file it was is used only when there's none about ours, and the answer says so.
    /// </summary>
    public static string Explain(IReadOnlyList<DriverBlockEvent> recent)
    {
        var about = recent.Where(e => e.Copy == DriverCopy.Ours).ToList();
        var next = string.Empty;
        if (about.Count == 0)
        {
            about = recent.Where(e => e.Copy == DriverCopy.Unknown).ToList();
            next = "That event couldn't be matched to OpenNetLimit's copy of the file, so it may be about another program's. ";
        }

        if (about.FirstOrDefault(e => e.EventId == Blocked) is { } blocked)
        {
            // Microsoft's own policies can't be edited. One the PC's owner or company set can.
            if (KnownName(blocked) is null)
                next += "Whoever manages this PC can allow the driver there. ";
            return $"{PolicyOf(blocked)} blocked {DriverFile} from loading (Code Integrity event {Blocked}). {next}{Guide}";
        }
        if (about.Any(e => e.EventId == SignatureRefused))
        {
            return $"Windows refused the signature on {DriverFile} (Code Integrity event {SignatureRefused}) and named no policy. " +
                   $"That often means a certificate was revoked. {next}{Guide}";
        }
        if (about.FirstOrDefault(e => e.EventId == Audited) is { } audited)
        {
            return $"Windows blocked {DriverFile} from loading, and no event says what did it. {PolicyOf(audited)} would block it too, " +
                   $"but it's only watching for now (Code Integrity event {Audited}). {next}Check your antivirus and Memory Integrity first. {Guide}";
        }
        return $"Windows blocked {DriverFile} from loading, and the Code Integrity log has no event about it from the last two minutes, " +
               $"so a Windows driver policy probably isn't the cause. Check your antivirus and Memory Integrity first. {Guide}";
    }

    /// <summary>One line an event for <c>onl diagnose</c>, after <see cref="Match"/>, with no folder names in it.</summary>
    public static string Describe(IReadOnlyList<DriverBlockEvent> events)
    {
        if (events.Count == 0)
            return $"The Code Integrity log has no events {SignatureRefused}, {Audited} or {Blocked} about {DriverFile}.";

        var text = new StringBuilder();
        if (PlannedBlock(events) is not null)
            text.AppendLine(PlannedBlockText).AppendLine();
        foreach (var entry in events)
        {
            var what = entry.EventId switch
            {
                Blocked => "blocked",
                Audited => "would be blocked, but was allowed",
                _ => "signature refused"
            };
            text.Append(CultureInfo.InvariantCulture, $"{entry.TimeUtc:yyyy-MM-dd HH:mm:ss} UTC  event {entry.EventId}  {DriverFile} {what}");
            if (entry.EventId != SignatureRefused)
                text.Append($"  by: {PolicyOf(entry)}{(entry.PolicyId is { } id ? $" {id:B}" : string.Empty)}");
            text.AppendLine(entry.Copy switch
            {
                DriverCopy.Ours => "  file: OpenNetLimit's",
                DriverCopy.Other => "  file: at another path",
                _ => "  file: couldn't be matched"
            });
        }
        return text.ToString();
    }

    private static string? KnownName(DriverBlockEvent entry) =>
        entry.PolicyId is { } id ? WindowsPolicies.GetValueOrDefault(id) : null;

    private static string PolicyOf(DriverBlockEvent entry) =>
        KnownName(entry) ?? (entry.PolicyName is { } name ? $"The App Control policy \"{name}\"" : "An App Control policy");
}
