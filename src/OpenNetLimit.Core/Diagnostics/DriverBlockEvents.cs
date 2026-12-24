using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>One entry Windows' Code Integrity log holds about the WinDivert driver.</summary>
/// <param name="PolicyId">The policy that was broken, when the event names one. Event 3033 never does.</param>
public sealed record DriverBlockEvent(DateTime TimeUtc, int EventId, string? PolicyName = null, Guid? PolicyId = null);

/// <summary>
/// What Windows wrote down when it refused to load WinDivert64.sys. Errors 577 and 1275 only say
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

    private const string Log = "Microsoft-Windows-CodeIntegrity/Operational";
    private const string DriverFile = "WinDivert64.sys";
    private const string Guide = "See docs/enterprise-driver-deployment.md.";

    /// <summary>The log is 1 MB unless someone made it bigger, which is fewer entries than this.</summary>
    private const int MostRead = 4000;

    // The names and IDs are in Microsoft's lists:
    // https://learn.microsoft.com/windows/security/application-security/application-control/app-control-for-business/operations/inbox-appcontrol-policies
    // https://support.microsoft.com/windows/hardware/drivers/the-windows-driver-policy
    private static readonly Dictionary<Guid, string> WindowsPolicies = new()
    {
        [new Guid("8F9CB695-5D48-48D6-A329-7202B44607E3")] = "The Windows Driver Policy",
        [new Guid("784C4414-79F4-4C32-A6A5-F0FB42A51D0D")] = "The Windows Driver Policy",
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

    /// <summary>Reads what <c>wevtutil qe /f:xml /e:Events</c> prints, keeping only what's about the driver.</summary>
    internal static IReadOnlyList<DriverBlockEvent> Parse(string xml)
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
            if (!string.Equals(Path.GetFileName(file), DriverFile, StringComparison.OrdinalIgnoreCase))
                continue;

            var system = entry.Element(ns + "System");
            if (!int.TryParse(system?.Element(ns + "EventID")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !DateTime.TryParse((string?)system?.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                continue;

            var name = Field("PolicyName");
            found.Add(new DriverBlockEvent(time, id, string.IsNullOrEmpty(name) ? null : name,
                Guid.TryParse(Field("PolicyGUID"), out var policy) ? policy : null));
        }
        return found;
    }

    /// <summary>
    /// What stopped the driver, going by <paramref name="recent"/>: the policy an event names, or
    /// that there's no such event, which points at antivirus and Memory Integrity instead.
    /// </summary>
    public static string Explain(IReadOnlyList<DriverBlockEvent> recent)
    {
        if (recent.FirstOrDefault(e => e.EventId == Blocked) is { } blocked)
        {
            // Microsoft's own policies can't be edited. One the PC's owner or company set can.
            var next = KnownName(blocked) is null ? "Whoever manages this PC can allow the driver there. " : string.Empty;
            return $"{PolicyOf(blocked)} blocked {DriverFile} from loading (Code Integrity event {Blocked}). {next}{Guide}";
        }
        if (recent.Any(e => e.EventId == SignatureRefused))
        {
            return $"Windows refused the signature on {DriverFile} (Code Integrity event {SignatureRefused}) and named no policy. " +
                   $"That often means a certificate was revoked. {Guide}";
        }
        if (recent.FirstOrDefault(e => e.EventId == Audited) is { } audited)
        {
            return $"Windows blocked {DriverFile} from loading, and no event says what did it. {PolicyOf(audited)} would block it too, " +
                   $"but it's only watching for now (Code Integrity event {Audited}). Check your antivirus and Memory Integrity first. {Guide}";
        }
        return $"Windows blocked {DriverFile} from loading, and the Code Integrity log has no event about it from the last two minutes, " +
               $"so a Windows driver policy probably isn't the cause. Check your antivirus and Memory Integrity first. {Guide}";
    }

    /// <summary>One line an event for <c>onl diagnose</c>, with no folder names in it.</summary>
    public static string Describe(IReadOnlyList<DriverBlockEvent> events)
    {
        if (events.Count == 0)
            return $"The Code Integrity log has no events {SignatureRefused}, {Audited} or {Blocked} about {DriverFile}.";

        var text = new StringBuilder();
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
            text.AppendLine();
        }
        return text.ToString();
    }

    private static string? KnownName(DriverBlockEvent entry) =>
        entry.PolicyId is { } id ? WindowsPolicies.GetValueOrDefault(id) : null;

    private static string PolicyOf(DriverBlockEvent entry) =>
        KnownName(entry) ?? (entry.PolicyName is { } name ? $"The App Control policy \"{name}\"" : "An App Control policy");
}
