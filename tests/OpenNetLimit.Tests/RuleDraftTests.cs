using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class RuleDraftTests
{
    private const long KB = RuleDraft.BytesPerKilobyte;
    private const long MB = RuleDraft.BytesPerMegabyte;

    [Fact]
    public void NewLimit_BuildsBothDirectionsInKilobytes()
    {
        var result = new RuleDraft { ProcessName = " chrome.exe ", DownloadKbps = "512", UploadKbps = "64" }.Build(null);

        var rule = Assert.IsType<BandwidthRule>(result.Rule);
        Assert.Null(result.ErrorKey);
        Assert.Equal("chrome", rule.ProcessName);
        Assert.Null(rule.ProcessPath);
        Assert.Equal(RuleAction.Limit, rule.Action);
        Assert.Equal(RuleDirection.Both, rule.Direction);
        Assert.Equal(512 * KB, rule.DownloadBytesPerSecond);
        Assert.Equal(64 * KB, rule.UploadBytesPerSecond);
        Assert.Null(rule.Schedule);
        Assert.Null(rule.Quota);
        Assert.True(rule.Enabled);
    }

    [Fact]
    public void PathCopiedFromExplorer_LosesItsQuotes()
    {
        var rule = new RuleDraft { ProcessPath = "  \"C:\\Games\\game.exe\" ", Action = RuleAction.Block }.Build(null).Rule;

        Assert.Equal(@"C:\Games\game.exe", rule!.ProcessPath);
        Assert.Null(rule.ProcessName);
    }

    [Theory]
    [InlineData("", "", "RuleEditor_NeedTarget")]
    [InlineData("chrome", "0", "RuleEditor_NeedLimit")]
    [InlineData("chrome", "12a", "RuleEditor_BadSpeed")]
    [InlineData("chrome", "-5", "RuleEditor_BadSpeed")]
    [InlineData("chrome", "99999999999999999999", "RuleEditor_BadSpeed")]
    public void BadFields_SayWhatToFix(string program, string download, string errorKey)
    {
        var result = new RuleDraft { ProcessName = program, DownloadKbps = download, UploadKbps = "" }.Build(null);

        Assert.Null(result.Rule);
        Assert.Equal(errorKey, result.ErrorKey);
    }

    [Theory]
    [InlineData(RuleAction.Limit, null, true)]
    // The box is hidden for these, so ticking it before picking the action leaves nothing behind.
    [InlineData(RuleAction.Allow, null, false)]
    [InlineData(RuleAction.Allow, RuleAction.Limit, false)]
    [InlineData(RuleAction.Block, RuleAction.Limit, false)]
    // Set through the API, and the rule was only renamed here, say.
    [InlineData(RuleAction.Allow, RuleAction.Allow, true)]
    public void EachProcess_StaysOnlyWhereTheFormShowsItOrTheRuleHadIt(RuleAction action, RuleAction? before, bool kept)
    {
        var original = before is { } was
            ? new BandwidthRule { ProcessName = "game", Action = was, DownloadBytesPerSecond = 1000, LimitEachProcess = true }
            : null;

        var result = new RuleDraft { ProcessName = "game", Action = action, DownloadKbps = "512", LimitEachProcess = true }.Build(original);

        Assert.Equal(kept, result.Rule!.LimitEachProcess);
    }

    [Fact]
    public void BlockRule_IgnoresTheSpeedBoxes()
    {
        var result = new RuleDraft { ProcessName = "game", Action = RuleAction.Block, DownloadKbps = "not a number" }.Build(null);

        Assert.Equal(RuleAction.Block, result.Rule!.Action);
    }

    [Theory]
    [InlineData("9:00", "17:30")]
    [InlineData("22:00", "06:00")]
    public void Hours_BecomeASchedule(string start, string end)
    {
        var rule = new RuleDraft { ProcessName = "steam", DownloadKbps = "100", ScheduleStart = start, ScheduleEnd = end }
            .Build(null).Rule!;

        Assert.Equal(TimeOnly.Parse(start), rule.Schedule!.StartTime);
        Assert.Equal(TimeOnly.Parse(end), rule.Schedule.EndTime);
        Assert.Null(rule.Schedule.ActiveDays);
    }

    [Theory]
    [InlineData("9:00", "", DraftField.End)]
    [InlineData("", "17:00", DraftField.Start)]
    [InlineData("25:00", "17:00", DraftField.Start)]
    [InlineData("9:00", "5pm", DraftField.End)]
    [InlineData("9am", "5pm", DraftField.Start)]
    public void HalfOrUnreadableHours_AreRefused(string start, string end, DraftField field)
    {
        var result = new RuleDraft { ProcessName = "steam", DownloadKbps = "100", ScheduleStart = start, ScheduleEnd = end }.Build(null);

        Assert.Equal("RuleEditor_BadTime", result.ErrorKey);
        Assert.Equal(field, result.Field);
    }

    [Fact]
    public void BadUploadNumber_PointsAtTheUploadBox()
    {
        var result = new RuleDraft { ProcessName = "chrome", DownloadKbps = "100", UploadKbps = "12a" }.Build(null);

        Assert.Equal("RuleEditor_BadSpeed", result.ErrorKey);
        Assert.Equal(DraftField.Upload, result.Field);
    }

    [Theory]
    [InlineData("https://example.com/files")]
    [InlineData("example com")]
    public void ADomainThatNoNameCouldMatch_PointsAtTheDomainBox(string domain)
    {
        var result = new RuleDraft { ProcessName = "chrome", DownloadKbps = "100", DnsDomainFilter = domain }.Build(null);

        Assert.Equal("RuleEditor_BadDomain", result.ErrorKey);
        Assert.Equal(DraftField.Domain, result.Field);
        // One saved before this was checked can still be edited around.
        var old = new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024, DnsDomainFilter = domain };
        Assert.Null(RuleDraft.From(old).Build(old).ErrorKey);
    }

    [Fact]
    public void CapWithNoSpeedLimit_IsAllowed()
    {
        var result = new RuleDraft
        {
            ProcessName = "onedrive", DownloadKbps = "0", UploadKbps = "",
            HasQuota = true, QuotaAmount = "500", QuotaUnit = CapUnit.Mebibytes, QuotaAction = QuotaAction.Block
        }.Build(null);

        var rule = Assert.IsType<BandwidthRule>(result.Rule);
        Assert.Equal(RuleAction.Limit, rule.Action);
        Assert.Equal(0, rule.DownloadBytesPerSecond);
        Assert.Equal(0, rule.UploadBytesPerSecond);
        Assert.Equal(500 * MB, rule.Quota!.LimitBytes);
    }

    [Theory]
    [InlineData(9, 0, 30, 0, "09:00:30")]
    [InlineData(9, 0, 0, 500, "09:00:00")]
    [InlineData(9, 0, 0, 0, "09:00")]
    public void Edit_KeepsTheExactHours(int hour, int minute, int second, int millisecond, string shown)
    {
        var start = new TimeOnly(hour, minute, second, millisecond);
        var original = new BandwidthRule
        {
            ProcessName = "steam", DownloadBytesPerSecond = 100 * KB,
            Schedule = new RuleSchedule { StartTime = start, EndTime = new TimeOnly(17, 0, 45) }
        };
        var draft = RuleDraft.From(original);

        var rule = draft.Build(original).Rule!;

        Assert.Equal(shown, draft.ScheduleStart);
        Assert.Equal("17:00:45", draft.ScheduleEnd);
        Assert.Equal(start, rule.Schedule!.StartTime);
        Assert.Equal(new TimeOnly(17, 0, 45), rule.Schedule.EndTime);
    }

    [Fact]
    public void TypedSeconds_AreRead()
    {
        var rule = new RuleDraft { ProcessName = "steam", DownloadKbps = "100", ScheduleStart = "9:00:30", ScheduleEnd = "17:00:00" }
            .Build(null).Rule!;

        Assert.Equal(new TimeOnly(9, 0, 30), rule.Schedule!.StartTime);
    }

    [Fact]
    public void Edit_OfARuleWithOnlyAStartTime_CanStillBeSaved()
    {
        var original = new BandwidthRule
        {
            ProcessName = "steam", DownloadBytesPerSecond = 100 * KB,
            Schedule = new RuleSchedule { StartTime = new TimeOnly(9, 0) }
        };
        var draft = RuleDraft.From(original);
        draft.Name = "Renamed";

        var rule = draft.Build(original).Rule;

        Assert.NotNull(rule);
        Assert.Equal("Renamed", rule.Name);
        Assert.Equal(new TimeOnly(9, 0), rule.Schedule!.StartTime);
        Assert.Null(rule.Schedule.EndTime);
    }

    [Fact]
    public void Edit_ThatChangesALoneStartTime_AsksForTheEnd()
    {
        var original = new BandwidthRule
        {
            ProcessName = "steam", DownloadBytesPerSecond = 100 * KB,
            Schedule = new RuleSchedule { StartTime = new TimeOnly(9, 0) }
        };
        var draft = RuleDraft.From(original);
        draft.ScheduleStart = "10:00";

        var result = draft.Build(original);

        Assert.Equal("RuleEditor_BadTime", result.ErrorKey);
        Assert.Equal(DraftField.End, result.Field);
    }

    [Fact]
    public void DaysWithoutHours_ApplyAllDayOnThoseDays()
    {
        var draft = new RuleDraft { ProcessName = "steam", DownloadKbps = "100" };
        draft.Days[(int)DayOfWeek.Saturday] = true;
        draft.Days[(int)DayOfWeek.Sunday] = true;

        var schedule = draft.Build(null).Rule!.Schedule!;

        Assert.Null(schedule.StartTime);
        Assert.Equal(new[] { DayOfWeek.Sunday, DayOfWeek.Saturday }, schedule.ActiveDays);
    }

    [Fact]
    public void Edit_KeepsWhatTheEditorDoesNotShowAndExactByteValues()
    {
        var original = new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 1000,
            UploadBytesPerSecond = 3 * KB,
            Priority = 7,
            ProfileName = "Work",
            RemotePortFilter = 443,
            ActiveUntil = new DateTime(2030, 1, 1)
        };

        var draft = RuleDraft.From(original);
        draft.UploadKbps = "4";
        var rule = draft.Build(original).Rule!;

        Assert.Equal("1", draft.DownloadKbps);
        Assert.Equal(original.Id, rule.Id);
        Assert.Equal(1000, rule.DownloadBytesPerSecond);
        Assert.Equal(4 * KB, rule.UploadBytesPerSecond);
        Assert.Equal(7, rule.Priority);
        Assert.Equal("Work", rule.ProfileName);
        Assert.Equal(443, rule.RemotePortFilter);
        Assert.Equal(new DateTime(2030, 1, 1), rule.ActiveUntil);
        Assert.Equal(1000, original.DownloadBytesPerSecond);
        Assert.Equal(3 * KB, original.UploadBytesPerSecond);
    }

    [Fact]
    public void Edit_OfAnUploadOnlyRule_ShowsDownloadAsUnlimited()
    {
        var original = new BandwidthRule
        {
            ProcessName = "obs64",
            Direction = RuleDirection.Upload,
            DownloadBytesPerSecond = 9 * KB,
            UploadBytesPerSecond = 2 * KB
        };

        var draft = RuleDraft.From(original);
        var rule = draft.Build(original).Rule!;

        Assert.Equal("0", draft.DownloadKbps);
        Assert.Equal(RuleDirection.Both, rule.Direction);
        Assert.Equal(0, rule.DownloadBytesPerSecond);
        Assert.Equal(2 * KB, rule.UploadBytesPerSecond);
    }

    [Fact]
    public void Edit_RoundTripsScheduleAndQuota()
    {
        var original = new BandwidthRule
        {
            ProcessName = "onedrive",
            UploadBytesPerSecond = 512 * KB,
            Schedule = new RuleSchedule { StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(17, 0), ActiveDays = [DayOfWeek.Monday] },
            Quota = new QuotaConfig
            {
                LimitBytes = 2 * 1024 * MB, Period = QuotaPeriod.Weekly, OnExceeded = QuotaAction.Block, WarningPercent = 90
            }
        };

        var draft = RuleDraft.From(original);
        var rule = draft.Build(original).Rule!;

        Assert.Equal("09:00", draft.ScheduleStart);
        Assert.True(draft.Days[(int)DayOfWeek.Monday]);
        Assert.Equal(("2", CapUnit.Gibibytes), (draft.QuotaAmount, draft.QuotaUnit));
        Assert.Equal(new TimeOnly(9, 0), rule.Schedule!.StartTime);
        Assert.Equal(new[] { DayOfWeek.Monday }, rule.Schedule.ActiveDays);
        Assert.Equal(2 * 1024 * MB, rule.Quota!.LimitBytes);
        Assert.Equal(QuotaPeriod.Weekly, rule.Quota.Period);
        Assert.Equal(QuotaAction.Block, rule.Quota.OnExceeded);
        Assert.Equal(90, rule.Quota.WarningPercent);
    }

    [Fact]
    public void Edit_KeepsTheDayAMonthlyCapResetsOn()
    {
        var original = new BandwidthRule
        {
            ProcessName = "onedrive",
            Quota = new QuotaConfig { LimitBytes = MB, Period = QuotaPeriod.Monthly, ResetDay = 15, OnExceeded = QuotaAction.Block }
        };

        var draft = RuleDraft.From(original);
        Assert.Equal(15, draft.QuotaResetDay);
        Assert.Equal(15, draft.Build(original).Rule!.Quota!.ResetDay);

        draft.QuotaResetDay = 31;
        Assert.Equal(31, draft.Build(original).Rule!.Quota!.ResetDay);
        Assert.Equal(1, new RuleDraft { ProcessName = "steam", HasQuota = true }.Build(null).Rule!.Quota!.ResetDay);
    }

    [Fact]
    public void ClearingTheHoursAndDays_RemovesTheSchedule()
    {
        var original = new BandwidthRule
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = KB,
            Schedule = new RuleSchedule { StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(17, 0) }
        };
        var draft = RuleDraft.From(original);
        draft.ScheduleStart = draft.ScheduleEnd = " ";

        Assert.Null(draft.Build(original).Rule!.Schedule);
    }

    [Fact]
    public void UncheckingTheCap_RemovesTheQuota()
    {
        var original = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = KB, Quota = new QuotaConfig { LimitBytes = MB } };
        var draft = RuleDraft.From(original);
        draft.HasQuota = false;

        Assert.Null(draft.Build(original).Rule!.Quota);
    }

    [Theory]
    [InlineData("0", QuotaAction.Throttle, "10", "RuleEditor_NeedQuota")]
    [InlineData("", QuotaAction.Block, "10", "RuleEditor_NeedQuota")]
    [InlineData("100", QuotaAction.Throttle, "0", "RuleEditor_NeedThrottle")]
    [InlineData("100", QuotaAction.Throttle, "", "RuleEditor_NeedThrottle")]
    public void BadQuotaFields_SayWhatToFix(string megabytes, QuotaAction action, string throttle, string errorKey)
    {
        var result = new RuleDraft
        {
            ProcessName = "steam", DownloadKbps = "100", HasQuota = true,
            QuotaAmount = megabytes, QuotaAction = action, ThrottleKbps = throttle
        }.Build(null);

        Assert.Equal(errorKey, result.ErrorKey);
    }

    [Fact]
    public void WarnOnlyCap_IgnoresTheThrottleBox()
    {
        var quota = new RuleDraft
        {
            ProcessName = "steam", DownloadKbps = "100", HasQuota = true,
            QuotaAmount = "500", QuotaUnit = CapUnit.Mebibytes, QuotaAction = QuotaAction.WarnOnly, ThrottleKbps = "nope"
        }.Build(null).Rule!.Quota!;

        Assert.Equal(500 * MB, quota.LimitBytes);
        Assert.Equal(QuotaAction.WarnOnly, quota.OnExceeded);
        Assert.Equal(80, quota.WarningPercent);
    }

    [Fact]
    public void ACapInGigabytes_IsWhatThePlanSays_AndEveryCapReopensToTheByte()
    {
        BandwidthRule Capped(string amount, CapUnit unit) => new RuleDraft
        {
            ProcessName = "steam", HasQuota = true, QuotaAmount = amount, QuotaUnit = unit, QuotaAction = QuotaAction.Block
        }.Build(null).Rule!;

        var plan = Capped("10", CapUnit.Gigabytes);
        // Decimals take a comma as well, as in Spanish.
        var comma = Capped("1,5", CapUnit.Gigabytes);
        var point = Capped("1.5", CapUnit.Gigabytes);
        var binary = Capped("10", CapUnit.Gibibytes);
        var reopened = RuleDraft.From(plan);
        // Saved before units, or set in bytes through the API.
        var old = new BandwidthRule { ProcessName = "steam", Quota = new QuotaConfig { LimitBytes = 10240 * MB } };
        var odd = new BandwidthRule { ProcessName = "steam", Quota = new QuotaConfig { LimitBytes = 123_456_789 } };

        Assert.Equal(10_000_000_000, plan.Quota!.LimitBytes);
        Assert.Equal(1_500_000_000, comma.Quota!.LimitBytes);
        Assert.Equal(1_500_000_000, point.Quota!.LimitBytes);
        Assert.Equal(10L * 1024 * MB, binary.Quota!.LimitBytes);
        Assert.Equal(("10", CapUnit.Gigabytes), (reopened.QuotaAmount, reopened.QuotaUnit));
        Assert.Equal(("10", CapUnit.Gibibytes), (RuleDraft.From(old).QuotaAmount, RuleDraft.From(old).QuotaUnit));
        Assert.Equal(("118", CapUnit.Mebibytes), (RuleDraft.From(odd).QuotaAmount, RuleDraft.From(odd).QuotaUnit));
        foreach (var rule in new[] { plan, comma, old, odd })
            Assert.Equal(rule.Quota!.LimitBytes, RuleDraft.From(rule).Build(rule).Rule!.Quota!.LimitBytes);
        // "1.500" is one and a half, or fifteen hundred.
        Assert.Equal("RuleEditor_NeedQuota", new RuleDraft
        {
            ProcessName = "steam", HasQuota = true, QuotaAmount = "1.500", QuotaAction = QuotaAction.Block
        }.Build(null).ErrorKey);
    }

    [Fact]
    public void ACapMovedToAnotherUnit_WithTheSameNumber_IsANewCap()
    {
        var plan = new BandwidthRule { ProcessName = "steam", Quota = new QuotaConfig { LimitBytes = 10_000_000_000 } };
        var draft = RuleDraft.From(plan);
        draft.QuotaUnit = CapUnit.Gibibytes;

        Assert.True(RuleDraft.TryCap("10", CapUnit.Gibibytes, 10_000_000_000, out var bytes));
        Assert.Equal(10_737_418_240, bytes);
        Assert.Equal(10_737_418_240, draft.Build(plan).Rule!.Quota!.LimitBytes);
        // And back to GB before saving, it's the cap it was.
        draft.QuotaUnit = CapUnit.Gigabytes;
        Assert.Equal(10_000_000_000, draft.Build(plan).Rule!.Quota!.LimitBytes);
    }
}

public sealed class AlertDraftTests
{
    [Fact]
    public void NewAlert_DefaultsToOneMegabyteAndFiveMinutes()
    {
        var alert = new AlertDraft { Name = " Big download ", Direction = RuleDirection.Download }.Build(null).Alert!;

        Assert.Equal("Big download", alert.Name);
        Assert.Null(alert.ProcessName);
        Assert.Equal(1024 * RuleDraft.BytesPerKilobyte, alert.ThresholdBytesPerSecond);
        Assert.Equal(300, alert.CooldownSeconds);
        Assert.Equal(RuleDirection.Download, alert.Direction);
        Assert.NotEqual(Guid.Empty, alert.Id);
    }

    [Theory]
    [InlineData("0", "5", "AlertEditor_NeedThreshold")]
    [InlineData("fast", "5", "AlertEditor_NeedThreshold")]
    [InlineData("100", "soon", "RuleEditor_BadNumber")]
    [InlineData("100", "99999999999", "RuleEditor_BadNumber")]
    public void BadFields_SayWhatToFix(string threshold, string cooldown, string errorKey)
    {
        var result = new AlertDraft { ThresholdKbps = threshold, CooldownMinutes = cooldown }.Build(null);

        Assert.Null(result.Alert);
        Assert.Equal(errorKey, result.ErrorKey);
    }

    [Fact]
    public void Edit_KeepsTheIdAndExactValues()
    {
        var original = new BandwidthAlertRule
        {
            ProcessPath = @"C:\Tools\obs64.exe", ThresholdBytesPerSecond = 1500, CooldownSeconds = 90, Enabled = false
        };

        var draft = AlertDraft.From(original);
        var alert = draft.Build(original).Alert!;

        Assert.Equal("2", draft.ThresholdKbps);
        Assert.Equal("2", draft.CooldownMinutes);
        Assert.Equal(original.Id, alert.Id);
        Assert.Equal(1500, alert.ThresholdBytesPerSecond);
        Assert.Equal(90, alert.CooldownSeconds);
        Assert.Equal(@"C:\Tools\obs64.exe", alert.ProcessPath);
        Assert.False(alert.Enabled);
    }
}
