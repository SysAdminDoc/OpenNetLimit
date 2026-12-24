using OpenNetLimit.Core.Diagnostics;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The events are in the shape Windows 11 writes them: 3077 and 3076 in version 5 of their
/// template, 3033 in its only version, as <c>wevtutil qe /f:xml /e:Events</c> prints them.
/// </summary>
public class DriverBlockEventsTests
{
    private const string DriverPath = @"\Device\HarddiskVolume3\Users\Pat\OpenNetLimit\WinDivert64.sys";
    private const string WindowsDriverPolicy = "{8f9cb695-5d48-48d6-a329-7202b44607e3}";
    private const string WindowsDriverPolicyAudit = "{784c4414-79f4-4c32-a6a5-f0fb42a51d0d}";
    private const string Blocklist = "{d2bda982-ccf6-4344-ac5b-0b44427b6816}";

    internal static string PolicyEvent(int id, string policyGuid, string policyName, string file = DriverPath,
        string time = "2026-12-23T06:29:12.9682398Z") => $"""
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-CodeIntegrity' Guid='{"{4ee76bd8-3cf4-44a0-a0ac-3937643e37a3}"}'/><EventID>{id}</EventID><Version>5</Version><Level>2</Level><Task>18</Task><Opcode>111</Opcode><Keywords>0x8000000000000000</Keywords><TimeCreated SystemTime='{time}'/><EventRecordID>20229</EventRecordID><Correlation ActivityID='{"{dbf4acdf-92a6-000b-e8af-f4dba692dd01}"}'/><Execution ProcessID='4' ThreadID='5336'/><Channel>Microsoft-Windows-CodeIntegrity/Operational</Channel><Computer>PC</Computer><Security UserID='S-1-5-18'/></System><EventData><Data Name='FileNameLength'>{file.Length}</Data><Data Name='File Name'>{file}</Data><Data Name='ProcessNameLength'>6</Data><Data Name='Process Name'>System</Data><Data Name='Requested Signing Level'>8</Data><Data Name='Validated Signing Level'>1</Data><Data Name='Status'>0xc0e90002</Data><Data Name='SI Signing Scenario'>0</Data><Data Name='PolicyNameLength'>{policyName.Length}</Data><Data Name='PolicyName'>{policyName}</Data><Data Name='PolicyIDLength'>10</Data><Data Name='PolicyID'>10.0.27950</Data><Data Name='ProductName'>WinDivert</Data><Data Name='FileVersion'>2.2.2.0</Data><Data Name='PolicyGUID'>{policyGuid}</Data><Data Name='UserWriteable'>false</Data></EventData></Event>
        """;

    internal static string SignatureEvent(string file = DriverPath, string time = "2026-12-23T06:29:12.9682398Z") => $"""
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-CodeIntegrity' Guid='{"{4ee76bd8-3cf4-44a0-a0ac-3937643e37a3}"}'/><EventID>3033</EventID><Version>0</Version><Level>2</Level><Task>1</Task><Opcode>111</Opcode><Keywords>0x8000000000000000</Keywords><TimeCreated SystemTime='{time}'/><EventRecordID>20228</EventRecordID><Execution ProcessID='1812' ThreadID='5336'/><Channel>Microsoft-Windows-CodeIntegrity/Operational</Channel><Computer>PC</Computer><Security UserID='S-1-5-18'/></System><EventData><Data Name='FileNameLength'>{file.Length}</Data><Data Name='FileNameBuffer'>{file}</Data><Data Name='ProcessNameLength'>6</Data><Data Name='ProcessNameBuffer'>System</Data><Data Name='RequestedPolicy'>7</Data><Data Name='ValidatedPolicy'>1</Data><Data Name='Status'>3221226536</Data></EventData></Event>
        """;

    internal static IReadOnlyList<DriverBlockEvent> Recorded(params string[] events) =>
        DriverBlockEvents.Parse($"<Events>\r\n{string.Join("\r\n", events)}\r\n</Events>");

    [Fact]
    public void Parse_ReadsBothShapes_AndOnlyTheDriver()
    {
        var events = Recorded(
            PolicyEvent(3077, WindowsDriverPolicy, "Microsoft Windows Cross Certificates for Code Integrity Exceptions Policy"),
            SignatureEvent(DriverPath.ToUpperInvariant()),
            SignatureEvent(@"\Device\HarddiskVolume3\Windows\System32\taskkill.exe"),
            PolicyEvent(3077, Blocklist, "Microsoft Windows Driver Policy", @"\Device\HarddiskVolume3\WinDivert64.sys\other.sys"));

        Assert.Equal(2, events.Count);
        Assert.Equal(new DriverBlockEvent(new DateTime(2026, 12, 23, 6, 29, 12, DateTimeKind.Utc).AddTicks(9682398), 3077,
            "Microsoft Windows Cross Certificates for Code Integrity Exceptions Policy", new Guid(WindowsDriverPolicy)), events[0]);
        Assert.Equal(DateTimeKind.Utc, events[0].TimeUtc.Kind);
        Assert.Equal(3033, events[1].EventId);
        Assert.Null(events[1].PolicyName);
        Assert.Null(events[1].PolicyId);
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
        var text = DriverBlockEvents.Explain(Recorded(PolicyEvent(3077, policy, "whatever Windows calls it")));

        Assert.StartsWith(expected, text);
        Assert.Contains("3077", text);
        Assert.Contains("enterprise-driver-deployment.md", text);
        Assert.DoesNotContain("manages this PC", text);
    }

    [Fact]
    public void Explain_NamesACompanysPolicy_AndWhoCanChangeIt()
    {
        var text = DriverBlockEvents.Explain(Recorded(
            PolicyEvent(3077, "{11111111-2222-3333-4444-555555555555}", "Contoso Baseline")));

        Assert.StartsWith("The App Control policy \"Contoso Baseline\" blocked", text);
        Assert.Contains("Whoever manages this PC", text);
    }

    [Fact]
    public void Explain_PolicyWithoutANameOrId_IsStillAnAppControlPolicy() =>
        Assert.StartsWith("An App Control policy blocked", DriverBlockEvents.Explain(Recorded(PolicyEvent(3077, "", ""))));

    [Fact]
    public void Explain_PrefersTheEventThatNamesThePolicy_WhateverTheOrder()
    {
        var text = DriverBlockEvents.Explain(Recorded(
            PolicyEvent(3076, WindowsDriverPolicyAudit, "audit"),
            SignatureEvent(),
            PolicyEvent(3077, Blocklist, "Microsoft Windows Driver Policy")));

        Assert.StartsWith("Microsoft's vulnerable driver blocklist blocked", text);
    }

    [Fact]
    public void Explain_SignatureRefused_SaysNoPolicyWasNamed()
    {
        var text = DriverBlockEvents.Explain(Recorded(SignatureEvent()));

        Assert.Contains("3033", text);
        Assert.Contains("named no policy", text);
    }

    [Fact]
    public void Explain_PolicyThatOnlyWatches_IsntBlamed()
    {
        var text = DriverBlockEvents.Explain(Recorded(PolicyEvent(3076, WindowsDriverPolicyAudit, "audit")));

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
    public void Describe_ListsEachEvent_WithoutTheFolder()
    {
        var text = DriverBlockEvents.Describe(Recorded(
            PolicyEvent(3077, WindowsDriverPolicy, "x"), PolicyEvent(3076, "{11111111-2222-3333-4444-555555555555}", "Contoso Baseline"), SignatureEvent()));

        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal($"2026-12-23 06:29:12 UTC  event 3077  WinDivert64.sys blocked  by: The Windows Driver Policy {WindowsDriverPolicy}", lines[0]);
        Assert.Contains("would be blocked, but was allowed", lines[1]);
        Assert.Contains("Contoso Baseline", lines[1]);
        Assert.EndsWith("signature refused", lines[2]);
        Assert.DoesNotContain("Pat", text);
        Assert.Contains("no events 3033, 3076 or 3077", DriverBlockEvents.Describe([]));
    }

    [Fact]
    public async Task ReadAsync_AsksThisPcsLog_WithAndWithoutATimeLimit()
    {
        // What the log holds differs between PCs. The query itself has to be one Windows accepts.
        var all = await DriverBlockEvents.ReadAsync(null, TimeSpan.FromSeconds(60), CancellationToken.None);
        var recent = await DriverBlockEvents.ReadAsync(DriverBlockEvents.Recent, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.All(all, e => Assert.Contains(e.EventId, new[] { 3033, 3076, 3077 }));
        Assert.True(recent.Count <= all.Count + 1);
    }
}
