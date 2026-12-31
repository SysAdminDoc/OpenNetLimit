using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Storage;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>Which rule decides for a program, and why each other one doesn't. These resolve text, so they stay out of a language switch.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class RuleStandingTests
{
    private const string ChromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    private static readonly NetworkState Home = new() { NetworkNames = ["Home WiFi"] };
    private static readonly NetworkState Hotspot = new() { Metered = true, NetworkNames = ["Phone"] };

    /// <summary>Wednesday, December 16, 2026, at 8:00 PM on this PC's clock.</summary>
    private static readonly DateTime WednesdayEvening = new(2026, 12, 16, 20, 0, 0, DateTimeKind.Local);

    private static RuleMoment At(DateTime local, NetworkState? network = null, string profile = "Default") =>
        new(local.ToUniversalTime(), network, profile, new HashSet<Guid>());

    private static BandwidthRule Limit(string? process = "chrome", string? path = null, string name = "") =>
        new() { Name = name, ProcessName = process, ProcessPath = path, DownloadBytesPerSecond = 65_536 };

    private static RuleSchedule Hours(int start, int end, params DayOfWeek[] days) =>
        new() { StartTime = new TimeOnly(start, 0), EndTime = new TimeOnly(end, 0), ActiveDays = days };

    [Fact]
    public void ARule_SaysTheFirstThingInItThatKeepsItFromApplying()
    {
        var now = WednesdayEvening.ToUniversalTime();
        RuleState State(Action<BandwidthRule> change, NetworkState? network = null)
        {
            var rule = Limit();
            change(rule);
            return rule.StateAt(now, network, "Default");
        }

        Assert.Equal(RuleState.Applies, State(_ => { }));
        Assert.Equal(RuleState.Off, State(r => { r.Enabled = false; r.ActiveUntil = now.AddHours(-1); }));
        Assert.Equal(RuleState.Expired, State(r => { r.ActiveUntil = now.AddHours(-1); r.ProfileName = "Gaming"; }));
        Assert.Equal(RuleState.OtherProfile, State(r => { r.ProfileName = "Gaming"; r.Schedule = Hours(1, 2); }));
        Assert.Equal(RuleState.Waiting, State(r => { r.Schedule = Hours(22, 6); r.MeteredOnly = true; }, Home));
        Assert.Equal(RuleState.Waiting, State(r => r.ActiveFrom = now.AddHours(1)));
        Assert.Equal(RuleState.NetworkUnknown, State(r => r.MeteredOnly = true));
        Assert.Equal(RuleState.NetworkUnknown, State(r => r.NetworkNames = ["Home WiFi"]));
        Assert.Equal(RuleState.NotMetered, State(r => r.MeteredOnly = true, Home));
        Assert.Equal(RuleState.NotMetered, State(r => { r.MeteredOnly = true; r.NetworkNames = ["Home WiFi"]; }, Home));
        Assert.Equal(RuleState.OtherNetwork, State(r => { r.MeteredOnly = true; r.NetworkNames = ["Office"]; }, Home));
        Assert.Equal(RuleState.OtherNetwork, State(r => r.NetworkNames = ["Office"], Hotspot));
        Assert.Equal(RuleState.Applies, State(r => { r.MeteredOnly = true; r.NetworkNames = ["phone"]; }, Hotspot));
    }

    [Fact]
    public void AWaitingRule_NamesTheNextTimeItsHoursBegin()
    {
        static DateTime Dec(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, DateTimeKind.Local);
        var workdays = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
        (RuleSchedule Schedule, DateTime Now, DateTime Starts)[] cases =
        [
            // The 16th is a Wednesday.
            (Hours(22, 6), Dec(16, 20), Dec(16, 22)),
            (Hours(22, 6), Dec(16, 6, 1), Dec(16, 22)),
            (Hours(9, 17), Dec(16, 20), Dec(17, 9)),
            (Hours(9, 17, workdays), Dec(18, 18), Dec(21, 9)),
            // The night that starts on Friday runs into Saturday, so the next one is a week off.
            (Hours(22, 6, DayOfWeek.Friday), Dec(19, 7), Dec(25, 22)),
            (Hours(9, 17, DayOfWeek.Wednesday), Dec(16, 20), Dec(23, 9)),
            (new RuleSchedule { ActiveDays = [DayOfWeek.Saturday] }, Dec(16, 20), Dec(19, 0)),
            // One time without the other doesn't count as hours, so the day decides.
            (new RuleSchedule { StartTime = new TimeOnly(9, 0), ActiveDays = [DayOfWeek.Saturday] }, Dec(16, 20), Dec(19, 0))
        ];

        foreach (var (schedule, now, starts) in cases)
        {
            var rule = Limit();
            rule.Schedule = schedule;

            var standing = Assert.Single(RuleStandings.Of([rule], At(now)));

            Assert.Equal(RuleState.Waiting, standing.State);
            Assert.Equal(starts, standing.StartsAt);
            // The engine agrees: off until then, on from then.
            Assert.False(schedule.IsActiveAt(starts.AddMinutes(-1).ToUniversalTime()));
            Assert.True(schedule.IsActiveAt(starts.ToUniversalTime()));
        }
    }

    [Fact]
    public void AWaitingRule_CountsItsFirstAndLastDay()
    {
        var firstDay = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Local);
        var later = Limit();
        later.ActiveFrom = firstDay.ToUniversalTime();
        var laterAtNight = Limit("steam");
        laterAtNight.ActiveFrom = firstDay.ToUniversalTime();
        laterAtNight.Schedule = Hours(22, 6);
        var endsFirst = Limit("obs");
        endsFirst.Schedule = Hours(22, 6);
        endsFirst.ActiveUntil = WednesdayEvening.AddHours(1).ToUniversalTime();

        var standings = RuleStandings.Of([later, laterAtNight, endsFirst], At(WednesdayEvening));

        Assert.All(standings, s => Assert.Equal(RuleState.Waiting, s.State));
        Assert.Equal(firstDay, standings[0].StartsAt);
        Assert.Equal(firstDay.AddHours(10), standings[1].StartsAt);
        // It runs out at 9 PM, before the 10 PM it waits for.
        Assert.Null(standings[2].StartsAt);
    }

    [Fact]
    public void AnEarlierRuleOverridesALater_OnlyWhenItTakesInAllOfIt()
    {
        bool Overrides(Action<BandwidthRule> earlier, Action<BandwidthRule> later)
        {
            var (first, second) = (new BandwidthRule(), new BandwidthRule());
            earlier(first);
            later(second);
            var standing = RuleStandings.Of([first, second], At(WednesdayEvening))[1];
            Assert.Equal(standing.State == RuleState.Overridden ? first.Id : null, standing.OverriddenBy);
            return standing.State == RuleState.Overridden;
        }

        Assert.True(Overrides(a => a.ProcessName = "chrome", b => b.ProcessName = "Chrome"));
        Assert.False(Overrides(a => a.ProcessName = "chrome", b => b.ProcessName = "steam"));
        // A name reaches the file by that name anywhere. One path is only one of them.
        Assert.True(Overrides(a => a.ProcessName = "chrome", b => b.ProcessPath = ChromePath));
        Assert.False(Overrides(a => a.ProcessPath = ChromePath, b => b.ProcessName = "chrome"));
        Assert.True(Overrides(a => a.ProcessPath = @"C:\Program Files\Google\*", b => b.ProcessPath = ChromePath));
        Assert.False(Overrides(a => a.ProcessPath = @"C:\Games\*", b => b.ProcessPath = ChromePath));
        Assert.False(Overrides(a => a.ProcessPath = ChromePath, b => b.ProcessPath = @"C:\Program Files\Google\*"));
        Assert.True(Overrides(a => a.ServiceName = "DoSvc", b => b.ServiceName = "dosvc"));
        Assert.False(Overrides(a => a.ServiceName = "DoSvc", b => b.ServiceName = "BITS"));
        Assert.False(Overrides(a => a.ProcessName = "DoSvc", b => b.ServiceName = "DoSvc"));

        // One port of the app leaves the rest to the later rule, and the other way round it's covered.
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.RemotePortFilter = 443; }, b => b.ProcessName = "chrome"));
        Assert.True(Overrides(a => a.ProcessName = "chrome", b => { b.ProcessName = "chrome"; b.RemotePortFilter = 443; }));
        Assert.True(Overrides(a => { a.ProcessName = "chrome"; a.ProtocolFilter = "Tcp"; },
            b => { b.ProcessName = "chrome"; b.ProtocolFilter = "tcp"; b.RemotePortFilter = 443; }));
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.RemotePortFilter = 443; },
            b => { b.ProcessName = "chrome"; b.RemotePortFilter = 80; }));
        Assert.True(Overrides(a => { a.ProcessName = "chrome"; a.RemotePortFilter = PortFilter.Parse("80, 400-500"); },
            b => { b.ProcessName = "chrome"; b.RemotePortFilter = PortFilter.Parse("443, 450-460"); }));
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.RemotePortFilter = PortFilter.Parse("80, 400-500"); },
            b => { b.ProcessName = "chrome"; b.RemotePortFilter = PortFilter.Parse("80, 500-501"); }));
        Assert.True(Overrides(a => { a.ProcessName = "chrome"; a.CountryFilter = ["US", "DE"]; },
            b => { b.ProcessName = "chrome"; b.CountryFilter = ["de"]; }));
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.CountryFilter = ["DE"]; },
            b => { b.ProcessName = "chrome"; b.CountryFilter = ["US", "DE"]; }));

        // An earlier rule that isn't in force, or only reaches signed copies, decides nothing here.
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.Enabled = false; }, b => b.ProcessName = "chrome"));
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.Schedule = Hours(1, 2); }, b => b.ProcessName = "chrome"));
        Assert.False(Overrides(a => { a.ProcessName = "chrome"; a.PublisherFilter = "Google LLC"; }, b => b.ProcessName = "chrome"));
        Assert.True(Overrides(a => a.ProcessName = "chrome", b => { b.ProcessName = "chrome"; b.PublisherFilter = "Google LLC"; }));
    }

    [Fact]
    public void AnOldRuleOnSvchostItself_SaysItNeedsAService()
    {
        var standings = RuleStandings.Of([Limit("svchost"), Limit("svchost")], At(WednesdayEvening));

        Assert.All(standings, s => Assert.Equal(RuleState.NeedsServiceName, s.State));
    }

    [Fact]
    public void Explain_NamesTheDecidingRuleAndWhyEachOtherOneDoesNot()
    {
        var web = Limit(name: "Web");
        web.RemotePortFilter = 443;
        var night = Limit(name: "Night");
        night.Schedule = Hours(22, 6);
        var oldCopy = Limit(null, @"C:\Old\chrome.exe", "Old copy");
        var signed = Limit(name: "Signed");
        signed.PublisherFilter = "Someone Else";
        var decides = Limit(null, @"C:\Program Files\*", "Programs");
        var later = Limit(name: "Later");
        var steam = Limit("steam", name: "Steam");

        var answer = RuleStandings.Explain([web, night, oldCopy, signed, decides, later, steam], At(WednesdayEvening),
            "chrome", ChromePath, publisherResolver: _ => "Google LLC");

        Assert.Equal(decides.Id, answer.DecidingRule);
        Assert.Equal(
            new[] { RuleState.Applies, RuleState.Waiting, RuleState.OtherProgram, RuleState.PublisherRenameUnconfirmed,
             RuleState.Applies, RuleState.Overridden, RuleState.OtherProgram },
            answer.Rules.Select(s => s.State));
        Assert.Equal(decides.Id, answer.Rules[5].OverriddenBy);
        Assert.Equal(WednesdayEvening.AddHours(2), answer.Rules[1].StartsAt);
    }

    [Theory]
    [InlineData("Microsoft Corporation", RuleState.PublisherRenamed)]
    [InlineData("Another company", RuleState.OtherPublisher)]
    [InlineData(null, RuleState.PublisherRenameUnconfirmed)]
    public void ANewSignerName_NeverMatchesAndOnlyTheSameOrganizationConfirmsTheChange(string? organization, RuleState expected)
    {
        const string path = @"C:\Defender\MsMpEng.exe";
        var signer = new VerifiedSigner("Microsoft Windows", "Microsoft Corporation");
        var rule = Limit(null, path);
        rule.PublisherFilter = "Microsoft Windows Publisher";
        rule.PublisherOrganization = organization;
        var engine = new RuleEngine();
        engine.AddRule(rule);
        var backup = SetupBackup.Parse($$"""{"version":1,"rules":{{engine.ExportRules()}}}""");
        var restored = new RuleEngine { PublisherResolver = _ => signer.Name };
        restored.ImportRules(backup.Rules!.ToJsonString());
        var rules = restored.GetAllRules();
        Assert.Equal(organization, Assert.Single(rules).PublisherOrganization);

        var answer = RuleStandings.Explain(rules, At(WednesdayEvening), "MsMpEng", path, signerResolver: _ => signer);
        var standing = Assert.Single(answer.Rules);
        Assert.Equal(expected, standing.State);
        Assert.Equal(expected == RuleState.OtherPublisher ? null : signer, standing.NewPublisher);
        Assert.Null(answer.DecidingRule);
        Assert.Null(restored.FindMatchingRule("MsMpEng", path));
        var text = RuleExplanationText.OfReply(JsonSerializer.Serialize(new[] { answer }, RestApiRouter.JsonOptions));
        if (expected == RuleState.OtherPublisher)
            Assert.DoesNotContain("Now signed as", text);
        else
            Assert.Contains("Now signed as Microsoft Windows", text);
    }

    [Fact]
    public void ARuleThatsOff_SaysSoOverItsNewPublisher_AndAnotherPublisherDropsTheOldOrganization()
    {
        var signer = new VerifiedSigner("Microsoft Windows", "Microsoft Corporation");
        var on = Limit(null, @"C:\Defender\MsMpEng.exe");
        on.PublisherFilter = "Microsoft Windows Publisher";
        on.PublisherOrganization = "Microsoft Corporation";
        var off = on.Clone();
        off.Id = Guid.NewGuid();
        off.Enabled = false;

        var standings = RuleStandings.Of([on, off], At(WednesdayEvening), _ => signer);
        Assert.Equal([RuleState.PublisherRenamed, RuleState.Off], standings.Select(s => s.State));
        Assert.Null(standings[1].NewPublisher);

        // The file isn't there, so nothing verifies the organization of the publisher typed in.
        using var monitor = new TrafficMonitor();
        var edited = on.Clone();
        edited.ProcessPath = Path.Combine(Path.GetTempPath(), $"onl-gone-{Guid.NewGuid():N}.exe");
        edited.PublisherFilter = "Someone else";
        ProgramRules.RememberPublisher(edited, on, monitor, new AuthenticodeSignerCache(_ => "Someone else"));
        Assert.Null(edited.PublisherOrganization);
        var kept = on.Clone();
        ProgramRules.RememberPublisher(kept, on, monitor, new AuthenticodeSignerCache(_ => null));
        Assert.Equal("Microsoft Corporation", kept.PublisherOrganization);
    }

    [Fact]
    public async Task UpdatingThePublisher_SavesTheNewNameAndOrganizationOnlyWhenAsked()
    {
        var rule = Limit();
        rule.PublisherFilter = "Old name";
        var signer = new VerifiedSigner("New name", "Example, Inc.");
        var options = RestApiRouter.JsonOptions;
        var reply = JsonSerializer.Serialize(new[] { rule }, options);
        BandwidthRule? saved = null;
        var vm = new RulesViewModel(command =>
        {
            if (command.StartsWith("UPDATE_RULE ", StringComparison.Ordinal))
            {
                saved = JsonSerializer.Deserialize<BandwidthRule>(command["UPDATE_RULE ".Length..], options);
                reply = JsonSerializer.Serialize(new[] { saved }, options);
                return Task.FromResult<string?>("""{"ok":true}""");
            }
            return Task.FromResult<string?>(command == "RULES" ? reply : "[]");
        }) { CanEdit = true };
        await vm.RefreshAsync();
        Assert.False(Assert.Single(vm.Rules).CanUpdatePublisher);
        reply = JsonSerializer.Serialize(new[] { new { rule.Id, rule.ProcessName, rule.PublisherFilter, currentSigner = signer } }, options);
        await vm.PollPublishersAsync();
        var row = Assert.Single(vm.Rules);
        Assert.Equal(LocalizationManager.Format("Rules_PublisherUnconfirmed", signer.Name), row.StateDisplay);
        Assert.True(row.CanUpdatePublisher);
        Assert.Null(saved);
        vm.SelectedRule = row;
        await vm.UpdatePublisherAsync();

        Assert.NotNull(saved);
        Assert.Equal(rule.Id, saved.Id);
        Assert.Equal(signer.Name, saved.PublisherFilter);
        Assert.Equal(signer.Organization, saved.PublisherOrganization);
        Assert.False(Assert.Single(vm.Rules).CanUpdatePublisher);
    }

    /// <summary>
    /// What the answer says, checked against the engine that really decides: random rules, then
    /// every kind of connection for every program.
    /// </summary>
    [Fact]
    public void TheAnswer_AgreesWithWhatTheEngineDoes()
    {
        var random = new Random(20261223);
        T Pick<T>(params T[] choices) => choices[random.Next(choices.Length)];
        string? Publisher(string path) => path == ChromePath ? "Google LLC" : null;
        (string Name, string? Path, string[]? Services)[] programs =
        [
            ("chrome", ChromePath, null), ("chrome", @"C:\Old\chrome.exe", null), ("chrome", null, null),
            ("steam", @"C:\Program Files\Steam\steam.exe", null), ("svchost", @"C:\Windows\System32\svchost.exe", ["DoSvc", "BITS"])
        ];
        int overridden = 0, deciding = 0;

        for (int round = 0; round < 400; round++)
        {
            var network = Pick(null, Home, Hotspot);
            var engine = new RuleEngine { Network = network, ActiveProfile = Pick("Default", "Gaming"), PublisherResolver = Publisher };
            for (int i = 0; i < 6; i++)
            {
                var rule = new BandwidthRule
                {
                    Enabled = random.Next(6) > 0,
                    Priority = random.Next(3),
                    DownloadBytesPerSecond = 65_536,
                    ProfileName = Pick(null, null, null, "Gaming"),
                    MeteredOnly = random.Next(6) == 0,
                    NetworkNames = Pick(null, null, null, new[] { "Home WiFi" }),
                    RemotePortFilter = Pick<PortFilter?>(null, null, null, 443, PortFilter.Parse("80, 400-500")),
                    ProtocolFilter = Pick(null, null, null, null, "Tcp"),
                    RemoteAddressFilter = Pick(null, null, null, null, "10.0.0.0/8"),
                    CountryFilter = Pick(null, null, null, null, new[] { "US" }),
                    DnsDomainFilter = Pick(null, null, null, null, "*.example.com"),
                    PublisherFilter = Pick(null, null, null, null, "Google LLC")
                };
                switch (random.Next(6))
                {
                    case 0: rule.ProcessPath = ChromePath; break;
                    case 1: rule.ProcessPath = @"C:\Program Files\*"; break;
                    case 2: rule.ServiceName = Pick("DoSvc", "BITS"); break;
                    case 3: rule.ProcessName = "steam"; break;
                    default: rule.ProcessName = "chrome"; break;
                }
                engine.AddRule(rule);
            }
            var all = engine.GetAllRules();
            var now = new RuleMoment(DateTime.UtcNow, network, engine.ActiveProfile, new HashSet<Guid>());
            var listed = RuleStandings.Of(all, now);
            var saidOverridden = listed.Where(s => s.State == RuleState.Overridden).Select(s => s.Rule.Id).ToHashSet();
            var saidIdle = listed.Where(s => s.State != RuleState.Applies).Select(s => s.Rule.Id).ToHashSet();
            overridden += saidOverridden.Count;

            foreach (var (name, path, services) in programs)
            {
                // The rule every connection follows when none of the filters say otherwise.
                var answer = RuleStandings.Explain(all, now, name, path, services, publisherResolver: Publisher);
                Assert.Equal(engine.FindProcessWideRule(name, path, services)?.Id, answer.DecidingRule);
                deciding += answer.DecidingRule is null ? 0 : 1;
                var applies = answer.Rules.Where(s => s.State == RuleState.Applies).Select(s => s.Rule.Id).ToHashSet();

                foreach (var address in new[] { "10.1.2.3", "93.184.216.34" })
                foreach (var port in new[] { 80, 443 })
                foreach (var protocol in new[] { "Tcp", "Udp" })
                foreach (var country in new[] { null, "US", "DE" })
                foreach (var domain in new[] { null, "www.example.com", "other.net" })
                {
                    var used = engine.FindMatchingRule(name, path, IPAddress.Parse(address), port, protocol, country, domain, services);
                    if (used is null)
                        continue;
                    Assert.Contains(used.Id, applies);
                    Assert.DoesNotContain(used.Id, saidIdle);
                }
            }
        }

        // The rounds did reach both answers.
        Assert.True(overridden > 50, $"only {overridden} rules were overridden");
        Assert.True(deciding > 200, $"only {deciding} programs had a deciding rule");
    }

    [Fact]
    public void WhenText_GivesTheDayOrTheDateOnlyWhenItsNeeded()
    {
        var culture = CultureInfo.GetCultureInfo("en-US");
        string When(int day, int hour) => RuleStandings.WhenText(new DateTime(2026, 12, day, hour, 0, 0), WednesdayEvening, culture)
            .Replace('\u202F', ' ');

        Assert.Equal("10:00 PM", When(16, 22));
        Assert.Equal("Thu 9:00 AM", When(17, 9));
        Assert.Equal("Wed 9:00 AM", When(23, 9));
        Assert.Equal("12/24/2026 9:00 AM", When(24, 9));
    }

    private static async Task<RulesViewModel> ShowAsync(params BandwidthRule[] rules)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var vm = new RulesViewModel(command => Task.FromResult<string?>(command == "RULES" ? JsonSerializer.Serialize(rules, options) : "[]"))
        {
            // Chrome and Steam needn't be on this PC.
            IsProgramGone = _ => false
        };
        await vm.RefreshAsync();
        return vm;
    }

    private static string StateOf(RulesViewModel vm, BandwidthRule rule) => vm.Rules.Single(r => r.Rule.Id == rule.Id).StateDisplay;

    [Fact]
    public async Task TheStateColumn_SaysWhyARuleIsNotApplying()
    {
        var soon = DateTime.Now.AddMinutes(90);
        var waiting = Limit("obs");
        waiting.ActiveFrom = soon.ToUniversalTime();
        var tooLate = Limit("zoom");
        tooLate.ActiveFrom = soon.ToUniversalTime();
        tooLate.ActiveUntil = DateTime.UtcNow.AddMinutes(30);
        var office = Limit("teams");
        office.NetworkNames = ["Office"];
        var metered = Limit("onedrive");
        metered.MeteredOnly = true;
        var first = Limit(path: ChromePath, process: null);
        first.Name = "Browsers";
        var second = Limit(null, ChromePath);
        var unnamed = Limit("steam");
        var third = Limit(null, @"C:\Steam\steam.exe");
        var host = Limit("svchost");
        var vm = await ShowAsync(waiting, tooLate, office, metered, first, second, unnamed, third, host);

        Assert.Equal(LocalizationManager.Text("Rules_NetworkUnknown"), StateOf(vm, office));
        vm.Network = Home;
        vm.ShowRulesThatRanOut();

        var when = RuleStandings.WhenText(soon, DateTime.Now, CultureInfo.CurrentCulture);
        Assert.Equal(LocalizationManager.Format("Rules_WaitingFor", when), StateOf(vm, waiting));
        Assert.Equal(LocalizationManager.Text("Rules_OutsideHours"), StateOf(vm, tooLate));
        Assert.Equal(LocalizationManager.Text("Rules_OtherNetwork"), StateOf(vm, office));
        Assert.Equal(LocalizationManager.Text("Rules_NotMetered"), StateOf(vm, metered));
        Assert.Equal(LocalizationManager.Text("Rules_On"), StateOf(vm, first));
        Assert.Equal(LocalizationManager.Format("Rules_OverriddenBy", "Browsers"), StateOf(vm, second));
        Assert.Equal(LocalizationManager.Format("Rules_OverriddenBy", "steam"), StateOf(vm, third));
        Assert.Equal(LocalizationManager.Text("Rules_NeedsServiceName"), StateOf(vm, host));
        // Only a rule that's off or ran out is one that Turn on brings back.
        Assert.All(vm.Rules, row => Assert.False(row.IsOff));
    }

    [Fact]
    public async Task TheStateColumn_FollowsTheClockAndTheNetwork()
    {
        var office = Limit("teams");
        office.NetworkNames = ["Office"];
        var early = Limit();
        early.ActiveFrom = DateTime.UtcNow.AddHours(1);
        var other = Limit(name: "Other");
        var vm = await ShowAsync(early, other, office);
        vm.Network = Home;
        vm.ShowRulesThatRanOut();
        Assert.Equal(LocalizationManager.Text("Rules_OtherNetwork"), StateOf(vm, office));
        Assert.Equal(LocalizationManager.Text("Rules_On"), StateOf(vm, other));

        // Nothing changed, so the rows stay the ones on screen.
        var rows = vm.Rules.ToList();
        vm.ShowRulesThatRanOut();
        Assert.Equal(rows, vm.Rules);

        vm.Network = new NetworkState { NetworkNames = ["Office"] };
        vm.Rules.Single(r => r.Rule.Id == early.Id).Rule.ActiveFrom = DateTime.UtcNow.AddMinutes(-1);
        vm.ShowRulesThatRanOut();

        Assert.Equal(LocalizationManager.Text("Rules_On"), StateOf(vm, office));
        Assert.Equal(LocalizationManager.Text("Rules_On"), StateOf(vm, early));
        Assert.Equal(LocalizationManager.Format("Rules_OverriddenBy", "chrome"), StateOf(vm, other));
    }

    [Fact]
    public async Task TheApiThePipeAndTheCommandLine_GiveTheSameAnswer()
    {
        var (monitor, rules, router) = RestApiRouterTests.CreateRouter();
        rules.Network = Home;
        var decides = Limit(name: "Browsers");
        var office = Limit(name: "Work");
        office.NetworkNames = ["Office"];
        office.Priority = 5;
        foreach (var rule in new[] { decides, office, Limit(name: "Again"), Limit(null, @"C:\Old\chrome.exe"), Limit("steam"), Limit("obs") })
            rules.AddRule(rule);
        monitor.RecordBytes(100, "chrome", 1_000, false, ChromePath);
        monitor.RecordBytes(101, "chrome", 1_000, false, ChromePath);
        monitor.RecordBytes(102, "chrome", 1_000, false, @"C:\Old\chrome.exe");

        var reply = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/rules/explain", "?process=Chrome.exe", string.Empty, IsLoopback: true, ApiKey: null));
        var server = new PipeServer(monitor, rules, new BandwidthAlertTracker(monitor), new ControlPlaneState(),
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
        var piped = await server.ProcessCommandAsync("EXPLAIN_RULES", "Chrome.exe", CancellationToken.None);

        Assert.Equal(200, reply.StatusCode);
        Assert.Equal(reply.Body, piped);
        using var json = JsonDocument.Parse(reply.Body);
        // Two processes of one copy get one answer, and the other copy its own.
        Assert.Equal(2, json.RootElement.GetArrayLength());
        Assert.Contains("\"state\":\"OtherNetwork\"", reply.Body);

        var text = RuleExplanationText.OfReply(reply.Body);
        var newCopy = text.Split(Environment.NewLine + Environment.NewLine).Single(t => t.Contains(ChromePath));
        Assert.Equal(
            new[]
            {
                $"chrome  {ChromePath}",
                "  Decided by \"Browsers\" (limit)",
                "  \"Work\" (limit): Other network (only on Office)",
                "  \"Again\" (limit): Overridden by \"Browsers\" (limit)",
                "  \"C:\\Old\\chrome.exe\" (limit): For another copy, C:\\Old\\chrome.exe",
                "  2 rules are for other programs"
            },
            newCopy.TrimEnd().Split(Environment.NewLine));
    }

    [Fact]
    public async Task WhileTheEngineIsPaused_NothingIsLimited_AndTheRuleThatWouldDecideIsStillNamed()
    {
        var monitor = new TrafficMonitor();
        var rules = new RuleEngine();
        rules.AddRule(Limit(name: "Browsers"));
        var status = new DiagnosticInfo { Paused = true };
        var controlPlane = new ControlPlaneState { DiagnosticProvider = () => status };
        var server = new PipeServer(monitor, rules, new BandwidthAlertTracker(monitor), controlPlane,
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
        var vm = new MainViewModel();

        var paused = await server.ProcessCommandAsync("EXPLAIN_RULES", "chrome", CancellationToken.None);
        vm.ApplyEngineStatus(status, announceUnload: false);

        Assert.Contains("\"isEnginePaused\":true", paused);
        var text = RuleExplanationText.OfReply(paused);
        Assert.StartsWith("The engine is paused, so nothing is limited or blocked until it resumes.", text);
        Assert.Contains("  Would be decided by \"Browsers\" (limit)", text);
        Assert.Equal(LocalizationManager.Text("Rules_EnginePaused"), vm.RulesViewModel.EnginePausedText);

        status = new DiagnosticInfo { Running = true };
        vm.ApplyEngineStatus(status, announceUnload: false);

        Assert.Contains("  Decided by \"Browsers\" (limit)",
            RuleExplanationText.OfReply(await server.ProcessCommandAsync("EXPLAIN_RULES", "chrome", CancellationToken.None)));
        Assert.Null(vm.RulesViewModel.EnginePausedText);
    }

    [Fact]
    public async Task Explain_AnswersForAProgramThatIsNotRunning_AndAsksForAName()
    {
        var (_, rules, router) = RestApiRouterTests.CreateRouter();
        rules.AddRule(Limit(null, ChromePath, "By path"));
        async Task<RestApiResponse> Ask(string query) =>
            await router.HandleAsync(new RestApiRequest("GET", "/api/v1/rules/explain", query, string.Empty, IsLoopback: true, ApiKey: null));

        var byPath = RuleExplanationText.OfReply((await Ask("?process=" + Uri.EscapeDataString(ChromePath))).Body);
        var byName = RuleExplanationText.OfReply((await Ask("?process=chrome")).Body);

        Assert.Contains("Decided by \"By path\"", byPath);
        Assert.Contains("No rule covers all of its traffic", byName);
        Assert.Contains("For another copy", byName);
        Assert.Equal(400, (await Ask(string.Empty)).StatusCode);
        Assert.Equal(400, (await Ask("?process=%20")).StatusCode);
    }
}
