using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using OpenNetLimit.Core.Diagnostics;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The events come from <see cref="RecordedCodeIntegrity"/>, so their shape is Windows' own.</summary>
public class DriverBlockEventsTests
{
    /// <summary>OpenNetLimit's driver on this PC. It isn't there, so only the path says where it would be.</summary>
    internal static readonly string OurDriver =
        Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, @"Users\Pat\OpenNetLimit\WinDivert64.sys");

    /// <summary>The same file as Windows logs it.</summary>
    private static readonly string DriverPath = DevicePath.FromAny(OurDriver)!;
    private static readonly string OtherDriver = DevicePath.FromAny(
        Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, @"Tools\OtherLimiter\WinDivert64.sys"))!;

    private const string WindowsDriverPolicy = "{8f9cb695-5d48-48d6-a329-7202b44607e3}";
    private const string WindowsDriverPolicyAudit = "{784c4414-79f4-4c32-a6a5-f0fb42a51d0d}";
    private const string Blocklist = "{d2bda982-ccf6-4344-ac5b-0b44427b6816}";
    private const string When = "2026-12-23T06:29:12.9682398Z";
    private const string CouldntMatch = "couldn't be matched to OpenNetLimit's copy";

    /// <summary>Event 3076 or 3077 about <paramref name="file"/>, our own driver unless it's given.</summary>
    internal static string PolicyEvent(int id, string policyGuid, string policyName, string? file = null, string time = When,
        string originalName = "WinDivert.sys")
    {
        file ??= DriverPath;
        return RecordedCodeIntegrity.Event(id, time, new()
        {
            ["FileNameLength"] = $"{file.Length}",
            ["File Name"] = file,
            ["ProcessNameLength"] = "6",
            ["Process Name"] = "System",
            ["Status"] = "0xc0e90002",
            ["PolicyNameLength"] = $"{policyName.Length}",
            ["PolicyName"] = policyName,
            ["OriginalFileNameLength"] = $"{originalName.Length}",
            ["OriginalFileName"] = originalName,
            ["ProductName"] = "WinDivert 2.2 driver",
            ["PolicyGUID"] = policyGuid,
            ["UserWriteable"] = "false"
        });
    }

    internal static string SignatureEvent(string? file = null, string time = When)
    {
        file ??= DriverPath;
        return RecordedCodeIntegrity.Event(3033, time, new()
        {
            ["FileNameLength"] = $"{file.Length}",
            ["FileNameBuffer"] = file,
            ["ProcessNameLength"] = "6",
            ["ProcessNameBuffer"] = "System",
            ["Status"] = "3221226536"
        });
    }

    internal static IReadOnlyList<DriverBlockEvent> Recorded(params string[] events) =>
        DriverBlockEvents.Parse($"<Events>\r\n{string.Join(string.Empty, events)}\r\n</Events>");

    /// <summary>The events after they've been compared with OpenNetLimit's driver.</summary>
    private static IReadOnlyList<DriverBlockEvent> Matched(params string[] events) =>
        DriverBlockEvents.Match(Recorded(events), OurDriver);

    [Fact]
    public void ParseAll_ReadsWhatARealPcLogged()
    {
        var events = DriverBlockEvents.ParseAll(RecordedCodeIntegrity.Log);

        Assert.Equal([3099, 3099, 3004], events.Select(e => e.EventId));
        Assert.Equal([new Guid(Blocklist), new Guid(WindowsDriverPolicyAudit), null], events.Select(e => e.PolicyId));
        Assert.Equal(new DateTime(2026, 12, 19, 5, 32, 36, DateTimeKind.Utc).AddTicks(2423526), events[0].TimeUtc);
        Assert.Equal(DateTimeKind.Utc, events[0].TimeUtc.Kind);
        Assert.Null(events[0].FilePath);
        Assert.Equal(@"\Device\HarddiskVolume5\ProgramData\Microsoft\Windows Defender\Platform\4.18.26080.4-0\DefenderSessionHelper.exe",
            events[2].FilePath);
        Assert.Empty(DriverBlockEvents.Parse(RecordedCodeIntegrity.Log));
    }

    [Fact]
    public void Explain_GoesByThePolicysId_NotByTheNameWindowsGivesIt()
    {
        // The recorded names mislead: the one called "Driver Policy" is the vulnerable driver blocklist.
        const string blocklistName = "Microsoft Windows Driver Policy";
        const string auditName = "Microsoft Windows Cross Certificates for Code Integrity Exceptions Audit Policy";

        Assert.StartsWith("Microsoft's vulnerable driver blocklist blocked", DriverBlockEvents.Explain(
            Matched(PolicyEvent(3077, RecordedCodeIntegrity.LoadedPolicies[blocklistName], blocklistName))));
        Assert.Contains("The Windows Driver Policy would block it too", DriverBlockEvents.Explain(
            Matched(PolicyEvent(3076, RecordedCodeIntegrity.LoadedPolicies[auditName], auditName))));
    }

    [Fact]
    public void DevicePath_IsTheNameTheKernelHasForTheFile()
    {
        // A library this process has loaded: the kernel says where it came from, no path involved.
        using var process = Process.GetCurrentProcess();
        var library = process.Modules.Cast<ProcessModule>()
            .First(module => module.ModuleName.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase));
        var name = new StringBuilder(1024);
        Assert.NotEqual(0u, GetMappedFileName(process.Handle, library.BaseAddress, name, (uint)name.Capacity));

        Assert.Contains(name.ToString(), DevicePath.Of(library.FileName), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(name.ToString(), DevicePath.FromAny(library.FileName), ignoreCase: true);
        Assert.Equal(name.ToString(), DevicePath.FromAny(@"\??\" + library.FileName), ignoreCase: true);
        Assert.Equal(name.ToString(), DevicePath.FromAny(@"\SystemRoot\System32\kernel32.dll"), ignoreCase: true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("WinDivert64.sys")]
    [InlineData(@"OpenNetLimit\WinDivert64.sys")]
    [InlineData(@"\??\GLOBALROOT\Device\HarddiskVolume3\WinDivert64.sys")]
    public void DevicePath_WithNoFolderToGoBy_IsUnknown(string? path) => Assert.Null(DevicePath.FromAny(path));

    [Fact]
    public void Match_TellsOurCopyFromAnotherPrograms()
    {
        var events = Matched(
            PolicyEvent(3077, Blocklist, "x"),
            PolicyEvent(3077, Blocklist, "x", DriverPath.ToUpperInvariant()),
            SignatureEvent(OtherDriver),
            PolicyEvent(3077, Blocklist, "x", @"\Device\HarddiskVolume999" + OurDriver[2..]),
            PolicyEvent(3077, Blocklist, "x", "WinDivert64.sys"),
            PolicyEvent(3077, Blocklist, "x", string.Empty));

        Assert.Equal([DriverCopy.Ours, DriverCopy.Ours, DriverCopy.Other, DriverCopy.Other, DriverCopy.Unknown, DriverCopy.Unknown],
            events.Select(e => e.Copy));
        Assert.All(DriverBlockEvents.Match(events), e => Assert.Equal(DriverCopy.Unknown, e.Copy));
    }

    [Fact]
    public void Match_FollowsALinkToWhereTheDriverReallyIs()
    {
        var root = Directory.CreateTempSubdirectory("onl-driver-link").FullName;
        var link = Path.Combine(root, "link");
        try
        {
            var real = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "real")).FullName, "WinDivert64.sys");
            File.WriteAllBytes(real, [1]);
            DataFolderAccessTests.CreateJunction(link, Path.GetDirectoryName(real)!);

            var logged = Recorded(PolicyEvent(3077, Blocklist, "x", DevicePath.FromAny(real)!));

            Assert.Equal(DriverCopy.Ours, Assert.Single(DriverBlockEvents.Match(logged, Path.Combine(link, "WinDivert64.sys"))).Copy);
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Parse_ReadsEveryShape_AndOnlyTheDriver()
    {
        var events = Recorded(
            PolicyEvent(3077, WindowsDriverPolicy, "Microsoft Windows Cross Certificates for Code Integrity Exceptions Policy"),
            SignatureEvent(DriverPath.ToUpperInvariant()),
            SignatureEvent(@"\Device\HarddiskVolume3\Windows\System32\taskkill.exe"),
            PolicyEvent(3077, Blocklist, "Microsoft Windows Driver Policy", @"\Device\HarddiskVolume3\WinDivert64.sys\other.sys"),
            PolicyEvent(3076, Blocklist, "x", file: string.Empty),
            PolicyEvent(3076, Blocklist, "x", file: string.Empty, originalName: "taskkill.exe"));

        Assert.Equal([3077, 3033, 3076], events.Select(e => e.EventId));
        Assert.Equal(new DriverBlockEvent(new DateTime(2026, 12, 23, 6, 29, 12, DateTimeKind.Utc).AddTicks(9682398), 3077,
            "Microsoft Windows Cross Certificates for Code Integrity Exceptions Policy", new Guid(WindowsDriverPolicy), DriverPath), events[0]);
        Assert.Equal(DateTimeKind.Utc, events[0].TimeUtc.Kind);
        Assert.Equal(3033, events[1].EventId);
        Assert.Null(events[1].PolicyName);
        Assert.Null(events[1].PolicyId);
        Assert.Equal(DriverPath.ToUpperInvariant(), events[1].FilePath);
        Assert.Null(events[2].FilePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<Events>\r\n</Events>")]
    public void Parse_EmptyLog_IsNoEvents(string xml) => Assert.Empty(DriverBlockEvents.Parse(xml));

    [Theory]
    [InlineData(WindowsDriverPolicy, "The Windows Driver Policy blocked")]
    [InlineData(Blocklist, "Microsoft's vulnerable driver blocklist blocked")]
    [InlineData("{0283ac0f-fff1-49ae-ada1-8a933130cad6}", "Smart App Control blocked")]
    public void Explain_NamesWindowsOwnPolicies(string policy, string expected)
    {
        var text = DriverBlockEvents.Explain(Matched(PolicyEvent(3077, policy, "whatever Windows calls it")));

        Assert.StartsWith(expected, text);
        Assert.Contains("3077", text);
        Assert.Contains("enterprise-driver-deployment.md", text);
        Assert.DoesNotContain("manages this PC", text);
    }

    [Fact]
    public void Explain_NamesACompanysPolicy_AndWhoCanChangeIt()
    {
        var text = DriverBlockEvents.Explain(Matched(
            PolicyEvent(3077, "{11111111-2222-3333-4444-555555555555}", "Contoso Baseline")));

        Assert.StartsWith("The App Control policy \"Contoso Baseline\" blocked", text);
        Assert.Contains("Whoever manages this PC", text);
    }

    [Fact]
    public void Explain_PolicyWithoutANameOrId_IsStillAnAppControlPolicy() =>
        Assert.StartsWith("An App Control policy blocked", DriverBlockEvents.Explain(Matched(PolicyEvent(3077, "", ""))));

    [Fact]
    public void Explain_PrefersTheEventThatNamesThePolicy_WhateverTheOrder()
    {
        var text = DriverBlockEvents.Explain(Matched(
            PolicyEvent(3076, WindowsDriverPolicyAudit, "audit"),
            SignatureEvent(),
            PolicyEvent(3077, Blocklist, "Microsoft Windows Driver Policy")));

        Assert.StartsWith("Microsoft's vulnerable driver blocklist blocked", text);
    }

    [Fact]
    public void Explain_SignatureRefused_SaysNoPolicyWasNamed()
    {
        var text = DriverBlockEvents.Explain(Matched(SignatureEvent()));

        Assert.Contains("3033", text);
        Assert.Contains("named no policy", text);
    }

    [Fact]
    public void Explain_PolicyThatOnlyWatches_IsntBlamed()
    {
        var text = DriverBlockEvents.Explain(Matched(PolicyEvent(3076, WindowsDriverPolicyAudit, "audit")));

        Assert.Contains("no event says what did it", text);
        Assert.Contains("The Windows Driver Policy would block it too", text);
        Assert.Contains("only watching", text);
    }

    [Fact]
    public void Explain_NothingLogged_SaysSo()
    {
        var text = DriverBlockEvents.Explain([]);

        Assert.Contains("has no event about it from the last two minutes", text);
        Assert.Contains("antivirus", text);
    }

    [Fact]
    public void Explain_AnotherProgramsCopy_IsNeverTheReason()
    {
        var theirs = PolicyEvent(3077, Blocklist, "x", OtherDriver);

        Assert.Contains("has no event about it", DriverBlockEvents.Explain(Matched(theirs)));

        var text = DriverBlockEvents.Explain(Matched(theirs, SignatureEvent()));
        Assert.Contains("refused the signature", text);
        Assert.DoesNotContain("blocklist", text);
        Assert.DoesNotContain(CouldntMatch, text);
    }

    [Theory]
    [InlineData(3077, "vulnerable driver blocklist blocked")]
    [InlineData(3076, "vulnerable driver blocklist would block it too")]
    public void Explain_AnEventThatDoesntSayWhoseFile_IsUsedOnlyWhenNothingIsBetter(int id, string expected)
    {
        var unsure = PolicyEvent(id, Blocklist, "x", "WinDivert64.sys");

        var alone = DriverBlockEvents.Explain(Matched(unsure, PolicyEvent(3077, WindowsDriverPolicy, "x", OtherDriver)));
        Assert.Contains(expected, alone);
        Assert.Contains(CouldntMatch, alone);

        var withOurs = DriverBlockEvents.Explain(Matched(unsure, PolicyEvent(3076, WindowsDriverPolicyAudit, "x")));
        Assert.Contains("The Windows Driver Policy would block it too", withOurs);
        Assert.DoesNotContain(CouldntMatch, withOurs);
        Assert.DoesNotContain("blocklist", withOurs);
    }

    [Fact]
    public void Explain_ASignatureEventThatDoesntSayWhoseFile_SaysSo() =>
        Assert.Contains(CouldntMatch, DriverBlockEvents.Explain(Matched(SignatureEvent("WinDivert64.sys"))));

    [Fact]
    public void Describe_ListsEachEvent_WithoutTheFolder()
    {
        var text = DriverBlockEvents.Describe(Matched(
            PolicyEvent(3077, WindowsDriverPolicy, "x"),
            PolicyEvent(3076, "{11111111-2222-3333-4444-555555555555}", "Contoso Baseline", OtherDriver),
            SignatureEvent("WinDivert64.sys")));

        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal($"2026-12-23 06:29:12 UTC  event 3077  WinDivert64.sys blocked  by: The Windows Driver Policy {WindowsDriverPolicy}  file: OpenNetLimit's", lines[0]);
        Assert.Contains("would be blocked, but was allowed", lines[1]);
        Assert.Contains("Contoso Baseline", lines[1]);
        Assert.EndsWith("file: at another path", lines[1]);
        Assert.EndsWith("signature refused  file: couldn't be matched", lines[2]);
        Assert.DoesNotContain("Pat", text);
        Assert.DoesNotContain("OtherLimiter", text);
        Assert.Contains("no events 3033, 3076 or 3077", DriverBlockEvents.Describe([]));
    }

    [Fact]
    public void PlannedBlock_IsTheNewestWarningOfTheWindowsDriverPolicy_AboutOurDriver()
    {
        var events = Matched(
            PolicyEvent(3076, WindowsDriverPolicyAudit, "x", time: "2026-12-20T08:00:00.0000000Z"),
            PolicyEvent(3076, WindowsDriverPolicyAudit, "x", time: "2026-12-22T08:00:00.0000000Z"),
            PolicyEvent(3076, WindowsDriverPolicyAudit, "x", time: "2026-12-21T08:00:00.0000000Z"));

        Assert.Equal(new DateTime(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc), DriverBlockEvents.PlannedBlock(events));
        Assert.StartsWith(DriverBlockEvents.PlannedBlockText, DriverBlockEvents.Describe(events));
    }

    [Theory]
    [InlineData("2026-12-21T08:00:00.0000000Z", false)]
    [InlineData("2026-12-19T08:00:00.0000000Z", true)]
    public void PlannedBlock_OnceWindowsHasBlockedTheDriver_IsNoLongerPlanned(string blockedAt, bool planned)
    {
        var events = Matched(
            PolicyEvent(3076, WindowsDriverPolicyAudit, "x", time: "2026-12-20T08:00:00.0000000Z"),
            PolicyEvent(3077, WindowsDriverPolicy, "x", time: blockedAt));

        Assert.Equal(planned, DriverBlockEvents.PlannedBlock(events) is not null);
    }

    [Fact]
    public void PlannedBlock_AnythingElse_IsNoWarning()
    {
        string[] others =
        [
            PolicyEvent(3076, WindowsDriverPolicyAudit, "x", OtherDriver),
            PolicyEvent(3076, WindowsDriverPolicyAudit, "x", "WinDivert64.sys"),
            PolicyEvent(3076, "{11111111-2222-3333-4444-555555555555}", "Contoso Baseline"),
            PolicyEvent(3076, Blocklist, "Microsoft Windows Driver Policy"),
            PolicyEvent(3077, WindowsDriverPolicy, "x"),
            SignatureEvent()
        ];

        // One at a time, since a real block in the same list would hide the others.
        Assert.All(others, other =>
        {
            var logged = Assert.Single(Matched(other));
            Assert.Null(DriverBlockEvents.PlannedBlock([logged]));
            Assert.DoesNotContain(DriverBlockEvents.PlannedBlockText, DriverBlockEvents.Describe([logged]));
        });
        Assert.Null(DriverBlockEvents.PlannedBlock([]));
    }

    [Fact]
    public async Task ReadAsync_AsksThisPcsLog_WithAndWithoutATimeLimit()
    {
        // What the log holds differs between PCs. The query itself has to be one Windows accepts.
        var all = await DriverBlockEvents.ReadAsync(null, TimeSpan.FromSeconds(60), CancellationToken.None);
        var recent = await DriverBlockEvents.ReadAsync(DriverBlockEvents.Recent, TimeSpan.FromSeconds(60), CancellationToken.None);

        var planned = await DriverBlockEvents.ReadAsync(DriverBlockEvents.PlannedBlockWindow, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.All(all.Concat(planned), e => Assert.Contains(e.EventId, new[] { 3033, 3076, 3077 }));
        Assert.True(recent.Count <= all.Count + 1);
    }

    [DllImport("psapi.dll", EntryPoint = "GetMappedFileNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetMappedFileName(IntPtr process, IntPtr address, StringBuilder name, uint size);
}
