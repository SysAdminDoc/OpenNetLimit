using System.Globalization;
using System.Text.Json.Nodes;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>These resolve text, so they can't run while another test switches the language.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class RulesViewModelTests : IDisposable
{
    private readonly List<string> _sent = [];
    private readonly Dictionary<string, string?> _replies = new()
    {
        ["RULES"] = "[]",
        ["QUOTAS"] = "[]",
        ["ALERT_RULES"] = "[]"
    };
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "onl-rules-" + Guid.NewGuid().ToString("N"));

    public RulesViewModelTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // Replies by verb, like the service: anything not scripted is a plain success.
    private RulesViewModel Create() => new(command =>
    {
        _sent.Add(command);
        var verb = command.Split(' ', 2)[0];
        return Task.FromResult(_replies.TryGetValue(verb, out var reply) ? reply : """{"ok":true}""");
    });

    private IEnumerable<string> SentVerbs => _sent.Select(c => c.Split(' ', 2)[0]);

    [Fact]
    public void CapUse_ShowsInTheCapsUnit_WithTheLanguagesDecimals()
    {
        var before = OpenNetLimit.Core.ByteFormatting.Numbers;
        try
        {
            OpenNetLimit.Core.ByteFormatting.Numbers = CultureInfo.GetCultureInfo("es-ES");

            Assert.Equal("4,21 GB", CapUnits.Format(4_210_000_000, CapUnits.Of(10_000_000_000)));
            Assert.Equal("1,5 GiB", CapUnits.Format(3L * 512 * 1024 * 1024, CapUnits.Of(2L * 1024 * 1024 * 1024)));
        }
        finally
        {
            OpenNetLimit.Core.ByteFormatting.Numbers = before;
        }
    }

    [Theory]
    [InlineData("""{"error":5}""", "5")]
    [InlineData("""{"error":{"message":"x"}}""", """{"message":"x"}""")]
    [InlineData("""{"error":"no"}""", "no")]
    public void ErrorOf_AnErrorThatIsNotText_IsShownAsItCame(string reply, string shown)
    {
        // Reading it as text threw, and the change it answered crashed the app.
        Assert.Equal(LocalizationManager.Format("Rules_ServiceError", shown), RulesViewModel.ErrorOf(reply));
    }

    [Fact]
    public async Task Refresh_ShowsRulesSortedWithTheirQuotaUse()
    {
        var chromeId = Guid.NewGuid();
        _replies["RULES"] = $$"""
            [{"id":"{{Guid.NewGuid()}}","processName":"steam","action":1,"enabled":false},
             {"id":"{{chromeId}}","processName":"chrome","action":0,"direction":1,"downloadBytesPerSecond":1048576,"uploadBytesPerSecond":4096,
              "quota":{"limitBytes":2147483648,"period":0} }]
            """;
        _replies["QUOTAS"] = $$"""[{"ruleId":"{{chromeId}}","usedBytes":1073741824,"isExceeded":false,"periodStart":"2026-11-15T00:00:00Z"}]""";
        _replies["ALERT_RULES"] = """[{"name":"Big download","direction":"Download","thresholdBytesPerSecond":52428800,"cooldownSeconds":600}]""";
        var vm = Create();

        await vm.RefreshAsync();

        Assert.Equal(new[] { "chrome", "steam" }, vm.Rules.Select(r => r.Target));
        var chrome = vm.Rules[0];
        Assert.Equal("↓ " + ProcessViewModel.FormatBytes(1048576), chrome.LimitDisplay);
        Assert.Equal("↓ " + ProcessViewModel.FormatBytes(1048576) + "  ↑ " + ProcessViewModel.FormatBytes(4096),
            RuleRow.LimitOf(new BandwidthRule { DownloadBytesPerSecond = 1048576, UploadBytesPerSecond = 4096 }));
        // A 2 GiB cap (2,147,483,648 bytes) shows its use in GiB, the unit it was set in.
        Assert.Equal(LocalizationManager.Format("Rules_QuotaDaily", "1 GiB", "2 GiB"), chrome.QuotaDisplay);
        var steam = vm.Rules[1];
        Assert.Equal(LocalizationManager.Text("Rules_ActionBlock"), steam.ActionDisplay);
        Assert.Equal(string.Empty, steam.LimitDisplay);
        Assert.Equal(LocalizationManager.Text("Rules_Off"), steam.StateDisplay);

        var alert = Assert.Single(vm.Alerts);
        Assert.Equal(RuleDirection.Download, alert.Alert.Direction);
        Assert.Equal(LocalizationManager.Text("Alerts_EveryApp"), alert.Target);
        Assert.Equal(ProcessViewModel.FormatBytes(52428800), alert.ThresholdDisplay);
        Assert.Equal(LocalizationManager.Format("Alerts_CooldownMinutes", "10"), alert.CooldownDisplay);
        Assert.False(vm.HasNoRules);
        Assert.False(vm.MessageIsError);
    }

    [Fact]
    public void Filter_KeepsTheRulesThatMatch_ThroughARefresh()
    {
        _replies["RULES"] = """
            [{"id":"00000000-0000-0000-0000-000000000001","processName":"chrome","groupName":"Browsers"},
             {"id":"00000000-0000-0000-0000-000000000002","processName":"steam","profileName":"Gaming"},
             {"id":"00000000-0000-0000-0000-000000000003","processName":"backup","enabled":false}]
            """;
        WpfApp.RunAndWait(async () =>
        {
            var vm = Create();
            await vm.RefreshAsync();
            vm.SelectedRule = vm.Rules.Single(r => r.Target == "steam");
            string[] Shown() => vm.RulesView.Cast<RuleRow>().Select(r => r.Target).ToArray();
            Assert.Equal(["backup", "chrome", "steam"], Shown());
            Assert.Null(vm.RuleFilterCount);

            foreach (var (text, target) in new[] { ("CHROME", "chrome"), ("brow", "chrome"), ("gaming", "steam"), (LocalizationManager.Text("Rules_Off"), "backup") })
            {
                vm.RuleFilter = text;
                Assert.Equal([target], Shown());
            }
            Assert.Null(vm.SelectedRule);

            await vm.RefreshAsync();
            Assert.Equal(["backup"], Shown());
            Assert.Equal(LocalizationManager.Format("Rules_FilterCount", 1, 3), vm.RuleFilterCount);
            Assert.Null(vm.RulesEmptyText);

            vm.RuleFilter = "nothing like it";
            Assert.Empty(Shown());
            Assert.Equal(LocalizationManager.Text("Rules_FilterNone"), vm.RulesEmptyText);
        });
    }

    [Fact]
    public async Task UsedUpQuota_SaysSo()
    {
        var id = Guid.NewGuid();
        _replies["RULES"] = $$"""[{"id":"{{id}}","processName":"onedrive","uploadBytesPerSecond":1024,"quota":{"limitBytes":1024,"period":2} }]""";
        _replies["QUOTAS"] = $$"""[{"ruleId":"{{id}}","usedBytes":2048,"isExceeded":true}]""";
        var vm = Create();

        await vm.RefreshAsync();

        Assert.Equal(LocalizationManager.Format("Rules_QuotaMonthly",
                ProcessViewModel.FormatTotalBytes(2048), ProcessViewModel.FormatTotalBytes(1024)) +
            " " + LocalizationManager.Text("Rules_QuotaUsedUp"), vm.Rules[0].QuotaDisplay);
    }

    [Fact]
    public async Task AMonthlyCapWithItsOwnDay_SaysWhenItsPeriodBegan()
    {
        var id = Guid.NewGuid();
        int day = DateTime.Now.AddDays(1).Day;
        _replies["RULES"] = $$"""[{"id":"{{id}}","processName":"onedrive","quota":{"limitBytes":1024,"period":2,"resetDay":{{day}}} }]""";
        _replies["QUOTAS"] = $$"""[{"ruleId":"{{id}}","usedBytes":512}]""";
        var vm = Create();

        await vm.RefreshAsync();

        var began = QuotaConfig.PeriodStartOn(QuotaPeriod.Monthly, day, DateOnly.FromDateTime(DateTime.Now));
        var shown = vm.Rules[0].QuotaDisplay;
        Assert.Equal(day == 1
                ? LocalizationManager.Format("Rules_QuotaMonthly", ProcessViewModel.FormatTotalBytes(512), ProcessViewModel.FormatTotalBytes(1024))
                : LocalizationManager.Format("Rules_QuotaSince", ProcessViewModel.FormatTotalBytes(512), ProcessViewModel.FormatTotalBytes(1024),
                    RuleRow.ShortDate(began, CultureInfo.CurrentCulture)),
            shown);
    }

    [Fact]
    public async Task ADataCap_SaysWhenItWouldRunOut_OrThatItWillLast()
    {
        var (runsOut, lasts) = (Guid.NewGuid(), Guid.NewGuid());
        var on = DateTime.Today.AddDays(9);
        _replies["RULES"] = $$"""
            [{"id":"{{runsOut}}","processName":"a","quota":{"limitBytes":1024,"period":2} },
             {"id":"{{lasts}}","processName":"b","quota":{"limitBytes":1024,"period":2} }]
            """;
        _replies["QUOTAS"] = $$"""
            [{"ruleId":"{{runsOut}}","usedBytes":512,"willLast":false,"runsOutAt":"{{on.AddHours(12).ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}}"},
             {"ruleId":"{{lasts}}","usedBytes":512,"willLast":true,"runsOutAt":null}]
            """;
        var vm = Create();

        await vm.RefreshAsync();

        var used = LocalizationManager.Format("Rules_QuotaMonthly", ProcessViewModel.FormatTotalBytes(512), ProcessViewModel.FormatTotalBytes(1024));
        Assert.Equal(
            [
                LocalizationManager.Format("Rules_QuotaRunsOut", used, RuleRow.ShortDate(DateOnly.FromDateTime(on), CultureInfo.CurrentCulture)),
                LocalizationManager.Format("Rules_QuotaLasts", used)
            ], vm.Rules.Select(row => row.QuotaDisplay));
    }

    [Fact]
    public async Task EachRule_SaysHowManyConnectionsItMatched_AndWhenTheLastOneWas()
    {
        var on = DateTime.Today.AddDays(-3);
        _replies["RULES"] = $$"""
            [{"id":"{{Guid.NewGuid()}}","processName":"a","matchedConnections":1204,"lastMatchedAt":"{{on.AddHours(12).ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}}"},
             {"id":"{{Guid.NewGuid()}}","processName":"b","matchedConnections":0,"lastMatchedAt":null}]
            """;
        var vm = Create();

        await vm.RefreshAsync();

        Assert.Equal(
            [
                LocalizationManager.Format("Rules_Matched", 1204.ToString("N0", CultureInfo.CurrentCulture),
                    RuleRow.ShortDate(DateOnly.FromDateTime(on), CultureInfo.CurrentCulture)),
                LocalizationManager.Text("Rules_NotMatched")
            ], vm.Rules.Select(row => row.MatchedDisplay));
    }

    [Fact]
    public async Task ADomainRule_ThatNeverMatched_SaysWhenItsAppsConnectionsHadNoName()
    {
        string Rule(string app, int matched, int unnamed) => $$"""
            {"id":"{{Guid.NewGuid()}}","processName":"{{app}}","action":"Block","dnsDomainFilter":"*.example.com","matchedConnections":{{matched}},"unnamedConnections":{{unnamed}}}
            """;
        _replies["RULES"] = $"[{Rule("a", 0, 12)},{Rule("b", 3, 12)},{Rule("c", 0, 0)}]";
        var vm = Create();

        await vm.RefreshAsync();

        var on = LocalizationManager.Text("Rules_On");
        Assert.Equal([LocalizationManager.Text("Rules_NoNamesSeen"), on, on], vm.Rules.Select(row => row.StateDisplay));
    }

    [Theory]
    [InlineData("en-US", "Dec 15")]
    [InlineData("es-ES", "15 de dic")]
    [InlineData("zh-CN", "12月15日")]
    public void AShortDate_IsWrittenTheWayTheLanguageDoes(string culture, string shown) =>
        Assert.Equal(shown, RuleRow.ShortDate(new DateOnly(2026, 12, 15), CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void DaysInARow_ShowAsARange()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        string Day(DayOfWeek day) => culture.DateTimeFormat.GetAbbreviatedDayName(day);
        var week = RuleRow.WeekOrder(culture).ToArray();
        var schedule = new RuleSchedule { ActiveDays = [week[0], week[1], week[2], week[3], week[5], week[6]] };

        var text = RuleRow.ScheduleOf(schedule);

        Assert.Equal(LocalizationManager.Format("Rules_TimeRange", Day(week[0]), Day(week[3])) +
            $", {Day(week[5])}, {Day(week[6])}", text);
    }

    [Fact]
    public void ASchedule_InChinese_ListsDaysWithTheEnumerationComma()
    {
        var previous = LocalizationManager.CurrentCultureCode;
        try
        {
            LocalizationManager.SetCulture("zh-Hans", save: false);
            var culture = CultureInfo.CurrentCulture;
            var schedule = new RuleSchedule
            {
                StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(17, 0),
                ActiveDays = [DayOfWeek.Monday, DayOfWeek.Wednesday]
            };

            var text = RuleRow.ScheduleOf(schedule);

            var hours = LocalizationManager.Format("Rules_TimeRange",
                new TimeOnly(9, 0).ToString("t", culture), new TimeOnly(17, 0).ToString("t", culture));
            Assert.Equal($"{hours}，周一、周三", text);
        }
        finally
        {
            LocalizationManager.SetCulture(previous, save: false);
        }
    }

    [Fact]
    public async Task NoService_SaysSoInsteadOfShowingAnEmptyList()
    {
        _replies["RULES"] = null;
        var vm = Create();

        await vm.RefreshAsync();

        Assert.Equal(LocalizationManager.Text("Rules_NoService"), vm.Message);
        Assert.True(vm.MessageIsError);
        Assert.False(vm.HasNoRules);
        Assert.DoesNotContain("QUOTAS", SentVerbs);
    }

    [Fact]
    public async Task ServiceRefusal_ShowsItsReason()
    {
        _replies["RULES"] = """{"error":"Access denied"}""";
        var vm = Create();

        await vm.RefreshAsync();

        Assert.Equal(LocalizationManager.Format("Rules_ServiceError", "Access denied"), vm.Message);
        Assert.True(vm.MessageIsError);
    }

    [Fact]
    public async Task EmptyList_ShowsTheEmptyText()
    {
        var vm = Create();

        await vm.RefreshAsync();

        Assert.True(vm.HasNoRules);
        Assert.True(vm.HasNoAlerts);
    }

    [Fact]
    public async Task SaveRule_SendsEnumsAsNumbersAndReturnsTheServiceError()
    {
        _replies["ADD_RULE"] = """{"error":"Rule must specify at least ProcessName or ProcessPath."}""";
        var vm = Create();

        var error = await vm.SaveRuleAsync(new BandwidthRule { ProcessName = "game", Action = RuleAction.Block }, isNew: true);

        Assert.Equal(LocalizationManager.Format("Rules_ServiceError", "Rule must specify at least ProcessName or ProcessPath."), error);
        var command = Assert.Single(_sent);
        Assert.StartsWith("ADD_RULE {", command);
        Assert.Contains("\"action\":1", command);
        Assert.DoesNotContain('\n', command);
    }

    [Fact]
    public async Task SaveRule_RefreshesAndSaysWhatChanged()
    {
        var vm = Create();
        var rule = new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 };

        Assert.Null(await vm.SaveRuleAsync(rule, isNew: false));

        Assert.Equal(new[] { "UPDATE_RULE", "RULES", "QUOTAS", "ALERT_RULES" }, SentVerbs);
        Assert.Equal(LocalizationManager.Format("Rules_Saved", "chrome"), vm.Message);
        Assert.False(vm.MessageIsError);
    }

    [Fact]
    public async Task UnreadableWriteReply_CountsAsNoService()
    {
        _replies["UPDATE_RULE"] = "[";
        var vm = Create();

        var error = await vm.SaveRuleAsync(new BandwidthRule { ProcessName = "chrome" }, isNew: false);

        Assert.Equal(LocalizationManager.Text("Rules_NoService"), error);
    }

    [Fact]
    public async Task Toggle_SendsTheRuleWithOnlyEnabledChanged()
    {
        var id = Guid.NewGuid();
        _replies["RULES"] = $$"""[{"id":"{{id}}","processName":"steam","downloadBytesPerSecond":2048,"priority":4}]""";
        var vm = Create();
        await vm.RefreshAsync();
        var row = vm.Rules[0];
        _sent.Clear();

        await vm.SetEnabledAsync(row, enabled: false);

        var sent = JsonNode.Parse(_sent[0]["UPDATE_RULE ".Length..])!;
        Assert.Equal(id, sent["id"]!.GetValue<Guid>());
        Assert.False(sent["enabled"]!.GetValue<bool>());
        Assert.Equal(2048, sent["downloadBytesPerSecond"]!.GetValue<long>());
        Assert.Equal(4, sent["priority"]!.GetValue<int>());
        Assert.True(row.Rule.Enabled);
        Assert.Equal(LocalizationManager.Format("Rules_TurnedOff", "steam"), vm.Message);
    }

    [Fact]
    public async Task DeleteThenUndo_PutsTheSameRuleBack()
    {
        var id = Guid.NewGuid();
        _replies["RULES"] = $$"""[{"id":"{{id}}","processName":"steam","downloadBytesPerSecond":2048}]""";
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        var row = vm.Rules[0];
        _sent.Clear();

        await vm.DeleteRuleAsync(row);

        Assert.Equal($"REMOVE_RULE {id}", _sent[0]);
        Assert.True(vm.CanUndo);
        Assert.Equal(LocalizationManager.Format("Rules_Deleted", "steam"), vm.Message);
        _sent.Clear();

        await vm.UndoAsync();

        var restored = JsonNode.Parse(_sent[0]["ADD_RULE ".Length..])!;
        Assert.Equal(id, restored["id"]!.GetValue<Guid>());
        Assert.Equal(2048, restored["downloadBytesPerSecond"]!.GetValue<long>());
        Assert.False(vm.CanUndo);
        Assert.Equal(LocalizationManager.Format("Rules_Restored", "steam"), vm.Message);
    }

    private const string NotSaved = """
        {"ok":true,"notSaved":{"kind":"change","file":"C:\\ProgramData\\OpenNetLimit\\rules.json","reason":"Access to the path is denied.","message":"m"}}
        """;

    /// <summary>It said "Added a rule for chrome", and the rule was gone after the next restart.</summary>
    [Theory]
    [InlineData("add")]
    [InlineData("edit")]
    [InlineData("toggle")]
    [InlineData("delete")]
    [InlineData("import")]
    [InlineData("add alert")]
    [InlineData("delete alert")]
    public async Task AChangeTheServiceCouldntSave_SaysSoWhereTheConfirmationGoes(string change)
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam"}]""";
        _replies["ALERT_RULES"] = """[{"name":"Big download","thresholdBytesPerSecond":1024}]""";
        foreach (var verb in new[] { "ADD_RULE", "UPDATE_RULE", "REMOVE_RULE", "IMPORT_RULES", "ADD_ALERT_RULE", "REMOVE_ALERT_RULE" })
            _replies[verb] = NotSaved;
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        var notices = new List<Notice>();
        vm.NoticeRaised += notices.Add;
        var file = Path.Combine(_folder, "import.json");
        File.WriteAllText(file, """[{"processName":"zoom"}]""");
        async Task Change()
        {
            switch (change)
            {
                case "add": Assert.Null(await vm.SaveRuleAsync(new BandwidthRule { ProcessName = "chrome" }, isNew: true)); break;
                case "edit": Assert.Null(await vm.SaveRuleAsync(vm.Rules[0].Rule, isNew: false)); break;
                case "toggle": await vm.SetEnabledAsync(vm.Rules[0], enabled: false); break;
                case "delete": await vm.DeleteRuleAsync(vm.Rules[0]); break;
                case "import": await vm.ImportFromAsync(file); break;
                case "add alert": Assert.Null(await vm.SaveAlertAsync(new BandwidthAlertRule { Name = "a", ThresholdBytesPerSecond = 1 }, isNew: true)); break;
                case "delete alert": await vm.DeleteAlertAsync(vm.Alerts[0]); break;
            }
        }

        await Change();
        var notice = Assert.Single(notices);
        foreach (var verb in _replies.Keys.Where(v => _replies[v] == NotSaved).ToList())
            _replies[verb] = """{"ok":true}""";
        await Change();

        Assert.True(notice.IsError);
        Assert.True(notice.NotSaved);
        Assert.Equal(LocalizationManager.Format("Problem_NotSaved", @"C:\ProgramData\OpenNetLimit\rules.json", "Access to the path is denied."),
            notice.Text);
        // The rule is gone from the list either way, so it can still be put back.
        Assert.Equal(change.StartsWith("delete", StringComparison.Ordinal), notice.Action is not null);
        Assert.False(notices[^1].IsError);
        Assert.False(notices[^1].NotSaved);
    }

    [Fact]
    public async Task ARuleThatRanOut_SaysSo_AndTurningItOnClearsItsEnd()
    {
        // It said On, and turning it off and on again left it dead with the old end time.
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam","activeUntil":"2026-01-01T00:00:00Z"}]""";
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        var row = vm.Rules[0];
        vm.SelectedRule = row;

        Assert.Equal(LocalizationManager.Text("Rules_Expired"), row.StateDisplay);
        Assert.True(row.IsOff);
        Assert.Equal(LocalizationManager.Text("Rules_TurnOn"), vm.ToggleLabel);

        _sent.Clear();
        await vm.SetEnabledAsync(row, enabled: true);

        var sent = JsonNode.Parse(_sent[0]["UPDATE_RULE ".Length..])!;
        Assert.True(sent["enabled"]!.GetValue<bool>());
        Assert.Null(sent["activeUntil"]);
    }

    [Fact]
    public async Task ARuleThatRunsOutWhileItsOnScreen_ChangesOnTheNextPoll()
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam","activeUntil":"{{DateTime.UtcNow.AddHours(1):O}}"}]""";
        var vm = Create();
        await vm.RefreshAsync();
        vm.ShowRulesThatRanOut();
        Assert.Equal(LocalizationManager.Text("Rules_On"), vm.Rules[0].StateDisplay);

        vm.Rules[0].Rule.ActiveUntil = DateTime.UtcNow.AddSeconds(-1);
        vm.ShowRulesThatRanOut();

        Assert.Equal(LocalizationManager.Text("Rules_Expired"), vm.Rules[0].StateDisplay);
    }

    [Fact]
    public async Task ADeletedRulesUndo_StandsUntilItsUsedOrAnotherRuleChanges()
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam"},{"id":"{{Guid.NewGuid()}}","processName":"zoom"}]""";
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        var notices = new List<Notice>();
        vm.NoticeRaised += notices.Add;

        await vm.DeleteRuleAsync(vm.Rules[0]);
        var first = notices[^1];
        Assert.True(first.StillStands!());

        await vm.DeleteRuleAsync(vm.Rules[1]);
        var second = notices[^1];
        Assert.False(first.StillStands());
        Assert.True(second.StillStands!());

        await vm.UndoAsync();
        Assert.False(second.StillStands());
    }

    [Fact]
    public async Task Delete_WhenTheReloadFails_SaysItWasDeletedAndWhyTheListIsOld()
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam"}]""";
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        _replies["RULES"] = null;

        await vm.DeleteRuleAsync(vm.Rules[0]);

        Assert.Equal(LocalizationManager.Format("Rules_Deleted", "steam") + " " + LocalizationManager.Text("Rules_NoService"), vm.Message);
        Assert.True(vm.MessageIsError);
        Assert.True(vm.CanUndo);
    }

    [Fact]
    public async Task AlertsThatDontLoad_ShowTheErrorNotAnEmptyList()
    {
        _replies["ALERT_RULES"] = null;
        var vm = Create();

        await vm.RefreshAsync();

        Assert.False(vm.HasNoAlerts);
        Assert.True(vm.MessageIsError);
        Assert.Equal(LocalizationManager.Text("Rules_NoService"), vm.Message);
    }

    [Fact]
    public async Task AlertsThatStopLoading_KeepWhatTheyShowed()
    {
        _replies["ALERT_RULES"] = """[{"name":"Big download","thresholdBytesPerSecond":1024}]""";
        var vm = Create();
        await vm.RefreshAsync();
        _replies["ALERT_RULES"] = """{"error":"Access denied"}""";

        await vm.RefreshAsync();

        Assert.Equal("Big download", Assert.Single(vm.Alerts).Name);
        Assert.Equal(LocalizationManager.Format("Rules_ServiceError", "Access denied"), vm.Message);
    }

    [Fact]
    public async Task NoAlerts_ThenAFailedRead_StopsSayingThereAreNone()
    {
        _replies["ALERT_RULES"] = "[]";
        var vm = Create();
        await vm.RefreshAsync();
        Assert.True(vm.HasNoAlerts);
        _replies["ALERT_RULES"] = """{"error":"Access denied"}""";

        await vm.RefreshAsync();

        Assert.False(vm.HasNoAlerts);
        Assert.True(vm.MessageIsError);
    }

    // "No rules yet" offered to add the first one while the service turned every change away.
    [Fact]
    public async Task EmptyLists_WhileChangesAreRefused_SayWhyInstead()
    {
        var vm = Create();
        await vm.RefreshAsync();

        vm.ChangesRefused = "rules.json didn't load";

        Assert.False(vm.HasNoRules);
        Assert.False(vm.HasNoAlerts);
        Assert.True(vm.ShowsRulesRefused);
        Assert.True(vm.ShowsAlertsRefused);

        vm.ChangesRefused = null;

        Assert.True(vm.HasNoRules);
        Assert.False(vm.ShowsRulesRefused);
    }

    [Fact]
    public async Task ListsWithRules_WhileChangesAreRefused_ShowTheRules()
    {
        _replies["RULES"] = """[{"processName":"steam"}]""";
        var vm = Create();
        vm.ChangesRefused = "rules.json didn't load";

        await vm.RefreshAsync();

        Assert.Single(vm.Rules);
        Assert.False(vm.ShowsRulesRefused);
        Assert.True(vm.ShowsAlertsRefused);
    }

    [Fact]
    public async Task NoRules_ThenAFailedRead_StopsSayingThereAreNone()
    {
        _replies["RULES"] = "[]";
        _replies["ALERT_RULES"] = "[]";
        var vm = Create();
        await vm.RefreshAsync();
        Assert.True(vm.HasNoRules);
        Assert.True(vm.HasNoAlerts);
        _replies["RULES"] = null;

        await vm.RefreshAsync();

        Assert.False(vm.HasNoRules);
        Assert.False(vm.HasNoAlerts);
        Assert.True(vm.MessageIsError);
    }

    [Fact]
    public async Task QuotasThatDontLoad_ShowTheError()
    {
        _replies["QUOTAS"] = """{"error":"Access denied"}""";
        var vm = Create();

        await vm.RefreshAsync();

        Assert.True(vm.MessageIsError);
        Assert.Equal(LocalizationManager.Format("Rules_ServiceError", "Access denied"), vm.Message);
    }

    [Fact]
    public void LoneTime_ShowsAsAlways()
    {
        // The engine only uses a time window with both ends.
        var text = RuleRow.ScheduleOf(new RuleSchedule { StartTime = new TimeOnly(9, 0) });

        Assert.Equal(LocalizationManager.Text("Rules_Always"), text);
    }

    [Fact]
    public async Task Undo_IsOffForAUserWhoCannotEdit()
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam"}]""";
        var vm = Create();
        await vm.RefreshAsync();

        await vm.DeleteRuleAsync(vm.Rules[0]);

        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task SaveAlert_SendsTheAlertAndRefreshes()
    {
        var vm = Create();
        var alert = new BandwidthAlertRule { Name = "Upload spike", Direction = RuleDirection.Upload, ThresholdBytesPerSecond = 4096 };

        Assert.Null(await vm.SaveAlertAsync(alert, isNew: true));

        var sent = JsonNode.Parse(_sent[0]["ADD_ALERT_RULE ".Length..])!;
        Assert.Equal((int)RuleDirection.Upload, sent["direction"]!.GetValue<int>());
        Assert.Equal(4096, sent["thresholdBytesPerSecond"]!.GetValue<long>());
        Assert.Contains("ALERT_RULES", SentVerbs);
        Assert.Equal(LocalizationManager.Format("Alerts_Added", "Upload spike"), vm.Message);
    }

    [Fact]
    public async Task Export_WritesTheServiceListAsAnIndentedFile()
    {
        _replies["EXPORT_RULES"] = """[{"id":"8c0f8b0e-4a39-4f4e-9d55-4f7f6c7a0c11","processName":"chrome","action":1}]""";
        var vm = Create();
        var path = Path.Combine(_folder, "rules.json");

        await vm.ExportToAsync(path);

        var text = await File.ReadAllTextAsync(path);
        Assert.Contains('\n', text);
        var saved = Assert.IsType<JsonArray>(JsonNode.Parse(text));
        Assert.Equal("chrome", saved[0]!["processName"]!.GetValue<string>());
        Assert.Equal(LocalizationManager.Format("Rules_Exported", 1, "rules.json"), vm.Message);
    }

    [Fact]
    public async Task Export_WithoutTheService_WritesNothing()
    {
        _replies["EXPORT_RULES"] = null;
        var vm = Create();
        var path = Path.Combine(_folder, "rules.json");

        await vm.ExportToAsync(path);

        Assert.False(File.Exists(path));
        Assert.Equal(LocalizationManager.Text("Rules_NoService"), vm.Message);
    }

    [Fact]
    public async Task Import_SendsAnIndentedFileOnOneLine()
    {
        var path = Path.Combine(_folder, "rules.json");
        await File.WriteAllTextAsync(path, "[\r\n  {\r\n    \"processName\": \"steam\",\r\n    \"action\": \"Block\"\r\n  },\r\n  { \"processName\": \"chrome\" }\r\n]\r\n");
        var vm = Create();

        await vm.ImportFromAsync(path);

        var command = _sent[0];
        Assert.StartsWith("IMPORT_RULES [", command);
        Assert.DoesNotContain('\n', command);
        Assert.Equal(2, JsonNode.Parse(command["IMPORT_RULES ".Length..])!.AsArray().Count);
        Assert.Equal(LocalizationManager.Format("Rules_Imported", 2, "rules.json"), vm.Message);
    }

    [Fact]
    public async Task Import_TakesTheServiceRulesFileToo()
    {
        var path = Path.Combine(_folder, "saved.json");
        await File.WriteAllTextAsync(path, """{ "version": 1, "rules": [ { "processName": "steam" } ] }""");
        var vm = Create();

        await vm.ImportFromAsync(path);

        Assert.Equal("""IMPORT_RULES [{"processName":"steam"}]""", _sent[0]);
    }

    [Theory]
    [InlineData("""{ "processName": "steam" }""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("""[{ "processName": "steam" }, null]""")]
    [InlineData("[1, 2]")]
    [InlineData("""{ "version": 1, "rules": [null] }""")]
    public async Task Import_OfSomethingElse_SendsNothing(string content)
    {
        var path = Path.Combine(_folder, "other.json");
        await File.WriteAllTextAsync(path, content);
        var vm = Create();

        await vm.ImportFromAsync(path);

        Assert.Empty(_sent);
        Assert.Equal(LocalizationManager.Text("Rules_ImportNotList"), vm.Message);
        Assert.True(vm.MessageIsError);
    }

    [Fact]
    public async Task Import_TooBigForOneRequest_SendsNothing()
    {
        var path = Path.Combine(_folder, "big.json");
        var rules = new JsonArray();
        for (int i = 0; i < 2000; i++)
            rules.Add(new JsonObject { ["processName"] = $"app{i:D4}", ["downloadBytesPerSecond"] = 1024 });
        await File.WriteAllTextAsync(path, rules.ToJsonString());
        var vm = Create();

        await vm.ImportFromAsync(path);

        Assert.Empty(_sent);
        Assert.Equal(LocalizationManager.Text("Rules_ImportTooBig"), vm.Message);
    }

    [Fact]
    public async Task Import_OfAMissingFile_SaysWhy()
    {
        var vm = Create();

        await vm.ImportFromAsync(Path.Combine(_folder, "missing.json"));

        Assert.Empty(_sent);
        Assert.True(vm.MessageIsError);
        Assert.StartsWith(LocalizationManager.Format("Rules_FileError", string.Empty), vm.Message);
    }

    [Fact]
    public async Task ToggleOfARuleDeletedElsewhere_ReloadsAndSaysItsGone()
    {
        // Turn off sent the row the tab last loaded, and the service added it back.
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam","downloadBytesPerSecond":2048}]""";
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        _replies["UPDATE_RULE"] = $$"""{"error":"{{IpcProtocol.RuleNotFound}}"}""";
        _replies["RULES"] = "[]";
        _sent.Clear();

        await vm.SetEnabledAsync(vm.Rules[0], enabled: false);

        Assert.Equal(new[] { "UPDATE_RULE", "RULES", "QUOTAS", "ALERT_RULES" }, SentVerbs);
        Assert.Empty(vm.Rules);
        Assert.True(vm.HasNoRules);
        Assert.True(vm.MessageIsError);
        Assert.Equal(LocalizationManager.Format("Rules_Gone", "steam"), vm.Message);
    }

    [Fact]
    public async Task SaveOfARuleDeletedElsewhere_ReloadsAndSaysItsGone()
    {
        _replies["UPDATE_RULE"] = $$"""{"error":"{{IpcProtocol.RuleNotFound}}"}""";
        var vm = Create();

        var error = await vm.SaveRuleAsync(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 }, isNew: false);

        Assert.Equal(LocalizationManager.Format("Rules_Gone", "chrome"), error);
        Assert.Equal(new[] { "UPDATE_RULE", "RULES", "QUOTAS", "ALERT_RULES" }, SentVerbs);
        Assert.Equal(error, vm.Message);
        Assert.True(vm.MessageIsError);
    }

    [Fact]
    public async Task SaveOfAnAlertDeletedElsewhere_ReloadsAndSaysItsGone()
    {
        _replies["UPDATE_ALERT_RULE"] = $$"""{"error":"{{IpcProtocol.AlertRuleNotFound}}"}""";
        var vm = Create();

        var error = await vm.SaveAlertAsync(new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 }, isNew: false);

        Assert.Equal(LocalizationManager.Format("Alerts_Gone", "Big download"), error);
        Assert.Equal(new[] { "UPDATE_ALERT_RULE", "RULES", "QUOTAS", "ALERT_RULES" }, SentVerbs);
        Assert.Equal(error, vm.Message);
        Assert.True(vm.MessageIsError);
    }

    [Fact]
    public async Task EditingARuleThroughTheService_NeverBringsBackOneDeletedElsewhere()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 2048 });
        var vm = new RulesViewModel(PipeServerTests.ServeRules(engine)) { CanEdit = true };
        await vm.RefreshAsync();
        var row = vm.Rules[0];
        // The command line deletes it while the tab still shows it.
        engine.RemoveRule(row.Rule.Id);

        await vm.SetEnabledAsync(row, enabled: false);
        var saved = row.Rule.Clone();
        saved.DownloadBytesPerSecond = 4096;
        var error = await vm.SaveRuleAsync(saved, isNew: false);

        Assert.Empty(engine.GetAllRules());
        Assert.Equal(LocalizationManager.Format("Rules_Gone", "steam"), error);
        Assert.Empty(vm.Rules);
    }

    [Fact]
    public async Task DeleteThenUndo_OfAnOldRuleOnSvchostByPath_PutsItBack()
    {
        // A new rule on svchost is turned away, and undo adds the deleted one back the same way.
        const string svchost = @"C:\Windows\System32\svchost.exe";
        var engine = EngineFromRulesFile($$"""{"processPath":{{System.Text.Json.JsonSerializer.Serialize(svchost)}},"downloadBytesPerSecond":1024}""");
        var vm = new RulesViewModel(PipeServerTests.ServeRules(engine)) { CanEdit = true };
        await vm.RefreshAsync();
        var row = Assert.Single(vm.Rules);
        var id = row.Rule.Id;

        await vm.DeleteRuleAsync(row);
        Assert.Empty(engine.GetAllRules());
        await vm.UndoAsync();

        Assert.False(vm.MessageIsError, vm.Message);
        Assert.Equal(LocalizationManager.Format("Rules_Restored", svchost), vm.Message);
        Assert.Equal(id, Assert.Single(engine.GetAllRules()).Id);
    }

    private static (RuleEngine Engine, RulesViewModel Tab) WithPrograms(ISet<string> gone, params BandwidthRule[] rules)
    {
        var engine = new RuleEngine();
        foreach (var rule in rules)
            engine.AddRule(rule);
        var serve = PipeServerTests.ServeRules(engine);
        return (engine, new RulesViewModel(command =>
        {
            // The service hangs up on a longer one.
            Assert.InRange(command.Length, 1, RulesViewModel.MaxRequestLength);
            return serve(command);
        })
        {
            CanEdit = true, IsProgramGone = rule => gone.Contains(rule.ProcessPath!)
        });
    }

    [Fact]
    public async Task ARuleWhoseProgramIsGone_SaysSo_AndAnOffOneStillSaysOff()
    {
        var gone = new HashSet<string> { @"C:\Old\chat.exe", @"C:\Old\game.exe" };
        var (_, vm) = WithPrograms(gone,
            new BandwidthRule { ProcessPath = @"C:\Old\chat.exe" },
            new BandwidthRule { ProcessPath = @"C:\Old\game.exe", Enabled = false },
            new BandwidthRule { ProcessPath = @"C:\There\app.exe" },
            new BandwidthRule { ProcessName = "steam" });

        await vm.RefreshAsync();

        Assert.Equal(
            [LocalizationManager.Text("Rules_ProgramMissing"), LocalizationManager.Format("Rules_StateProgramMissing", LocalizationManager.Text("Rules_Off")),
                LocalizationManager.Text("Rules_On"), LocalizationManager.Text("Rules_On")],
            vm.Rules.Select(row => row.StateDisplay));
        Assert.True(vm.HasMissingPrograms);
        Assert.Equal(LocalizationManager.Format("Rules_MissingFound", 2), vm.MissingProgramsText);

        // The poll compares what's shown with what it would say, so the rows stay the same ones.
        var rows = vm.Rules.ToList();
        vm.ShowRulesThatRanOut();
        Assert.Equal(rows, vm.Rules);

        gone.Clear();
        await vm.RefreshAsync();
        Assert.False(vm.HasMissingPrograms);
        Assert.Equal(LocalizationManager.Text("Rules_On"), vm.Rules[0].StateDisplay);
    }

    [Fact]
    public async Task RemoveMissing_DeletesThemTogether_AndOneUndoBringsThemAllBack()
    {
        // Enough of them that adding them back takes more than one request.
        var rules = Enumerable.Range(0, 300).Select(i => new BandwidthRule
        {
            Name = $"rule {i}", ProcessPath = i % 3 == 0 ? @"C:\There\app.exe" : @"C:\Old\chat.exe", DownloadBytesPerSecond = 1024 + i
        }).ToArray();
        var (engine, vm) = WithPrograms(new HashSet<string> { @"C:\Old\chat.exe" }, rules);
        var before = engine.GetAllRules().Select(r => (r.Id, r.Name, r.DownloadBytesPerSecond)).ToList();
        var notices = new List<Notice>();
        vm.NoticeRaised += notices.Add;
        await vm.RefreshAsync();
        int changes = 0;
        engine.OnRulesChanged += () => changes++;

        await vm.RemoveMissingAsync();

        Assert.Equal(1, changes);
        Assert.Equal(100, engine.GetAllRules().Count);
        Assert.All(engine.GetAllRules(), rule => Assert.Equal(@"C:\There\app.exe", rule.ProcessPath));
        Assert.False(vm.HasMissingPrograms);
        Assert.Equal(LocalizationManager.Format("Rules_DeletedMissing", 200), Assert.Single(notices).Text);
        Assert.Equal(LocalizationManager.Text("Rules_Undo"), notices[0].ActionText);

        await vm.UndoAsync();

        Assert.Equal(before, engine.GetAllRules().Select(r => (r.Id, r.Name, r.DownloadBytesPerSecond)));
        Assert.Equal(LocalizationManager.Format("Rules_RestoredMany", 200), vm.Message);
        Assert.False(vm.MessageIsError);
        Assert.True(vm.HasMissingPrograms);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task RemoveMissing_KeepsARuleWhoseProgramIsBack_OrWasPointedAtAnotherOne()
    {
        var gone = new HashSet<string> { @"C:\Old\chat.exe", @"C:\Old\game.exe", @"C:\Old\tool.exe" };
        var (engine, vm) = WithPrograms(gone,
            new BandwidthRule { ProcessPath = @"C:\Old\chat.exe" }, new BandwidthRule { ProcessPath = @"C:\Old\game.exe" },
            new BandwidthRule { ProcessPath = @"C:\Old\tool.exe" });
        await vm.RefreshAsync();

        // Since the tab loaded, one was installed again and the command line moved another.
        gone.Remove(@"C:\Old\chat.exe");
        var moved = engine.GetAllRules()[1].Clone();
        moved.ProcessPath = @"C:\New\game.exe";
        engine.UpdateRule(moved);
        await vm.RemoveMissingAsync();

        Assert.Equal([@"C:\Old\chat.exe", @"C:\New\game.exe"], engine.GetAllRules().Select(r => r.ProcessPath));
        Assert.Equal(LocalizationManager.Format("Rules_Deleted", @"C:\Old\tool.exe"), vm.Message);
        await vm.UndoAsync();
        Assert.Equal(LocalizationManager.Format("Rules_Restored", @"C:\Old\tool.exe"), vm.Message);

        gone.Clear();
        await vm.RemoveMissingAsync();
        Assert.Equal(3, engine.GetAllRules().Count);
        Assert.Equal(LocalizationManager.Text("Rules_NoneMissing"), vm.Message);
        Assert.False(vm.MessageIsError);
    }

    [Fact]
    public async Task RemoveMissing_ThatTheServiceRefuses_DeletesNothingAndSaysWhy()
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processPath":"C:\\Old\\chat.exe"}]""";
        _replies["REMOVE_RULE"] = """{"error":"access denied"}""";
        var vm = new RulesViewModel(command => Task.FromResult(_replies.TryGetValue(command.Split(' ')[0], out var reply) ? reply : """{"ok":true}"""))
        {
            CanEdit = true, IsProgramGone = _ => true
        };
        await vm.RefreshAsync();

        await vm.RemoveMissingAsync();

        Assert.True(vm.MessageIsError);
        Assert.Contains("access denied", vm.Message);
        Assert.False(vm.CanUndo);
        Assert.Single(vm.Rules);

        vm.EditHint = "Run as administrator";
        Assert.Equal("Run as administrator", vm.RemoveMissingHint);
        vm.ServiceLost();
        Assert.False(vm.HasMissingPrograms);
    }

    [Fact]
    public async Task LimitingWindowsDownloads_IsOneGroup_ThatOneUndoTakesBack_AndGoesOffTogether()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ServiceName = "BITS", DownloadBytesPerSecond = 77 });
        var vm = new RulesViewModel(PipeServerTests.ServeRules(engine)) { CanEdit = true, IsServiceInstalled = service => service != "DoSvc" };
        await vm.RefreshAsync();

        await vm.LimitWindowsDownloadsAsync(1024, 2048);

        var group = LocalizationManager.Text("Quiet_Group");
        Assert.Equal(["wuauserv", "BITS", "WinStore.App", "OneDrive"], InGroup().Select(r => r.ServiceName ?? r.ProcessName));
        Assert.All(InGroup(), rule => Assert.Equal((1024, 2048, true), (rule.DownloadBytesPerSecond, rule.UploadBytesPerSecond, rule.Enabled)));
        Assert.EndsWith(LocalizationManager.Format("Quiet_Skipped", LocalizationManager.Text("Quiet_DeliveryOptimization")), vm.Message);
        Assert.Equal(1024, vm.WindowsDownloadsRule?.DownloadBytesPerSecond);

        vm.SelectedRule = vm.Rules.First(row => row.GroupDisplay == group);
        Assert.Equal(LocalizationManager.Text("Rules_TurnOffGroup"), vm.ToggleGroupLabel);
        await vm.ToggleGroupAsync();
        Assert.All(InGroup(), rule => Assert.False(rule.Enabled));
        Assert.Equal(LocalizationManager.Text("Rules_TurnOnGroup"), vm.ToggleGroupLabel);
        // The rule that was there before isn't in the group.
        Assert.True(Assert.Single(engine.GetAllRules(), rule => rule.GroupName is null).Enabled);

        // Again at another speed: the same four rules, on again, and undo puts them back as they were.
        await vm.LimitWindowsDownloadsAsync(4096, 0);
        Assert.Equal(4, InGroup().Count);
        Assert.All(InGroup(), rule => Assert.Equal((4096, 0, true), (rule.DownloadBytesPerSecond, rule.UploadBytesPerSecond, rule.Enabled)));
        await vm.UndoAsync();
        Assert.All(InGroup(), rule => Assert.Equal((1024, 2048, false), (rule.DownloadBytesPerSecond, rule.UploadBytesPerSecond, rule.Enabled)));

        engine.RemoveRules([.. InGroup().Select(rule => rule.Id)]);
        await vm.LimitWindowsDownloadsAsync(1024, 0);
        await vm.UndoAsync();
        Assert.Equal(77, Assert.Single(engine.GetAllRules()).DownloadBytesPerSecond);
        Assert.False(vm.MessageIsError, vm.Message);

        List<BandwidthRule> InGroup() => [.. engine.GetAllRules().Where(rule => rule.GroupName == group)];
    }

    // These services are kept out of every rule now, and only dev builds ever saved a rule on one.
    [Theory]
    [InlineData("SharedAccess")]
    [InlineData("icssvc")]
    [InlineData("hns")]
    public async Task AnOldRuleOnANetworkingService_CanStillBeTurnedOffEditedAndUndone(string service)
    {
        var engine = EngineFromRulesFile($$"""{"serviceName":"{{service}}","downloadBytesPerSecond":1024}""");
        var vm = new RulesViewModel(PipeServerTests.ServeRules(engine)) { CanEdit = true };
        await vm.RefreshAsync();

        await vm.SetEnabledAsync(vm.Rules[0], enabled: false);
        Assert.False(vm.MessageIsError, vm.Message);
        Assert.False(Assert.Single(engine.GetAllRules()).Enabled);

        // Edited the way the rule editor does it.
        var row = vm.Rules[0];
        var draft = RuleDraft.From(row.Rule);
        draft.Name = "Hotspot";
        var built = draft.Build(row.Rule);
        Assert.Null(built.ErrorKey);
        Assert.Null(await vm.SaveRuleAsync(built.Rule!, isNew: false));
        Assert.Equal(("Hotspot", 1024L), (engine.GetAllRules()[0].Name, engine.GetAllRules()[0].DownloadBytesPerSecond));

        await vm.DeleteRuleAsync(vm.Rules[0]);
        await vm.UndoAsync();
        Assert.False(vm.MessageIsError, vm.Message);
        Assert.Equal(service, Assert.Single(engine.GetAllRules()).ServiceName);

        // No rule can be moved onto another of them, or made anew on one.
        var moved = engine.GetAllRules()[0];
        moved.ServiceName = service == "hns" ? "icssvc" : "hns";
        Assert.NotNull(await vm.SaveRuleAsync(moved, isNew: false));
        Assert.NotNull(await vm.SaveRuleAsync(new BandwidthRule { ServiceName = service, DownloadBytesPerSecond = 1024 }, isNew: true));
        Assert.Equal(service, Assert.Single(engine.GetAllRules()).ServiceName);
    }

    /// <summary>A rule engine that loaded the service's own rules file, which takes rules no check has seen.</summary>
    private RuleEngine EngineFromRulesFile(string rule)
    {
        var path = Path.Combine(_folder, "rules.json");
        File.WriteAllText(path, $$"""{"version":1,"rules":[{{rule}}]}""");
        var engine = new RuleEngine();
        engine.LoadRules(path);
        return engine;
    }

    [Fact]
    public async Task UndoIsOfferedOnTheDeleteAndNotOnWhateverComesAfterIt()
    {
        _replies["RULES"] = $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam"},{"id":"{{Guid.NewGuid()}}","processName":"zoom"}]""";
        var vm = Create();
        vm.CanEdit = true;
        await vm.RefreshAsync();
        Notice? shown = null;
        vm.NoticeRaised += n => shown = n;

        await vm.DeleteRuleAsync(vm.Rules[0]);
        Assert.Equal(LocalizationManager.Text("Rules_Undo"), shown!.ActionText);
        Assert.NotNull(shown.Action);

        await vm.SetEnabledAsync(vm.Rules[1], enabled: false);
        Assert.Equal(LocalizationManager.Format("Rules_TurnedOff", "zoom"), shown.Text);
        Assert.Null(shown.Action);
    }

    [Fact]
    public async Task ALoadThatFailsOnAnEmptyList_IsSaidInTheListAndNotTwice()
    {
        _replies["RULES"] = _replies["ALERT_RULES"] = null;
        var vm = Create();
        var notices = new List<Notice>();
        vm.NoticeRaised += notices.Add;
        Assert.True(vm.IsLoadingRules);
        Assert.True(vm.IsLoadingAlerts);
        Assert.Null(vm.RulesEmptyText);

        await vm.RefreshAsync();

        Assert.False(vm.IsLoadingRules);
        Assert.False(vm.IsLoadingAlerts);
        Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), vm.RulesEmptyText);
        Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), vm.AlertsEmptyText);
        Assert.Empty(notices);

        _replies["RULES"] = """[{"processName":"steam"}]""";
        _replies["ALERT_RULES"] = "[]";
        await vm.RefreshAsync();
        Assert.Null(vm.RulesEmptyText);
        Assert.Equal(LocalizationManager.Text("Alerts_Empty"), vm.AlertsEmptyText);

        // With rows on screen, a failed reload means they may be old, so it's said out loud.
        _replies["RULES"] = null;
        await vm.RefreshAsync();
        Assert.True(Assert.Single(notices).IsError);
    }

    [Fact]
    public async Task WhenTheServiceGoesAway_ItsRulesGoToo()
    {
        _replies["RULES"] = """[{"processName":"steam"}]""";
        var vm = Create();
        await vm.RefreshAsync();

        vm.ServiceLost();

        Assert.Empty(vm.Rules);
        Assert.False(vm.IsLoadingRules);
        Assert.False(vm.HasNoRules);
        Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), vm.RulesEmptyText);
    }

    [Fact]
    public async Task OnlyColumnsSomeRuleFills_AreShown()
    {
        _replies["RULES"] = """[{"processName":"steam"},{"processName":"zoom","profileName":"Work","meteredOnly":true}]""";
        var vm = Create();
        await vm.RefreshAsync();
        Assert.Equal(new RuleColumns(Name: false, Network: true, Group: false, Profile: true, Quota: false), vm.UsedColumns);

        _replies["RULES"] = """[{"processName":"steam","name":"Evenings","groupName":"Games","quota":{"limitBytes":1024,"period":0}}]""";
        await vm.RefreshAsync();
        Assert.Equal(new RuleColumns(Name: true, Network: false, Group: true, Profile: false, Quota: true), vm.UsedColumns);
    }

    [Fact]
    public async Task ANote_HasItsOwnColumn_AndTheFilterFindsIt()
    {
        _replies["RULES"] = """[{"processName":"steam","note":"Kids' bedtime\nask Ana first"},{"processName":"zoom"}]""";
        var vm = Create();
        await vm.RefreshAsync();

        Assert.True(vm.UsedColumns.Note);
        Assert.Equal("Kids' bedtime ask Ana first", vm.Rules[0].NoteDisplay);

        vm.RuleFilter = "BEDTIME";

        Assert.Equal("steam", Assert.Single(vm.RulesView.Cast<RuleRow>()).Target);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Steam\steam.exe", "steam.exe")]
    [InlineData(@"C:\Program Files\Steam\*", @"C:\Program Files\Steam\*")]
    [InlineData(@"C:\Games\*.exe", @"C:\Games\*.exe")]
    [InlineData(@"C:\Program Files\Steam", @"C:\Program Files\Steam")]
    [InlineData("steam", "steam")]
    public void TheListNamesAProgramByItsFile(string target, string shown) =>
        Assert.Equal(shown, RulesViewModel.ShortTarget(target));
}
