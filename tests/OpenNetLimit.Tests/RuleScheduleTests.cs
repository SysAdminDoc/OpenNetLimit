using OpenNetLimit.Core.Models;
using Xunit;

namespace OpenNetLimit.Tests;

public class RuleScheduleTests
{
    // All tests pass fixed local-time DateTime values to IsActiveAt,
    // avoiding fragility near midnight or timezone-dependent UTC conversions.

    [Fact]
    public void IsActiveAt_NoSchedule_AlwaysActive()
    {
        var schedule = new RuleSchedule();
        Assert.True(schedule.IsActiveAt(DateTime.UtcNow));
    }

    [Fact]
    public void IsActiveAt_DaytimeWindow_ActiveDuringDay()
    {
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(17, 0)
        };

        // Pass a fixed local-time value that is unambiguously within the window
        var noon = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Local);
        Assert.True(schedule.IsActiveAt(noon));
    }

    [Fact]
    public void IsActiveAt_DaytimeWindow_InactiveAtNight()
    {
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(17, 0)
        };

        var earlyMorning = new DateTime(2025, 6, 15, 3, 0, 0, DateTimeKind.Local);
        Assert.False(schedule.IsActiveAt(earlyMorning));
    }

    [Fact]
    public void IsActiveAt_OvernightWindow_ActiveAtNight()
    {
        // 22:00 → 06:00 wraps midnight
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(22, 0),
            EndTime = new TimeOnly(6, 0)
        };

        var late = new DateTime(2025, 6, 15, 23, 0, 0, DateTimeKind.Local);
        Assert.True(schedule.IsActiveAt(late));

        var earlyMorning = new DateTime(2025, 6, 15, 2, 0, 0, DateTimeKind.Local);
        Assert.True(schedule.IsActiveAt(earlyMorning));
    }

    [Fact]
    public void IsActiveAt_OvernightWindow_InactiveDuringDay()
    {
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(22, 0),
            EndTime = new TimeOnly(6, 0)
        };

        var noon = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Local);
        Assert.False(schedule.IsActiveAt(noon));
    }

    [Fact]
    public void IsActiveAt_DayFilter_MatchingDay()
    {
        // Use a fixed date (Sunday June 15 2025) to avoid runtime day-of-week fragility
        var sunday = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Local);
        var schedule = new RuleSchedule
        {
            ActiveDays = [DayOfWeek.Sunday]
        };

        Assert.True(schedule.IsActiveAt(sunday));
    }

    [Fact]
    public void IsActiveAt_DayFilter_NonMatchingDay()
    {
        var sunday = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Local);
        var schedule = new RuleSchedule
        {
            ActiveDays = [DayOfWeek.Monday]
        };

        Assert.False(schedule.IsActiveAt(sunday));
    }

    // June 13 2025 is a Friday.
    [Theory]
    [InlineData(13, 2, false)]
    [InlineData(13, 12, false)]
    [InlineData(13, 23, true)]
    [InlineData(14, 2, true)]
    [InlineData(14, 23, false)]
    [InlineData(15, 2, false)]
    public void IsActiveAt_HoursPastMidnight_BelongToTheDayTheyStartedOn(int day, int hour, bool expected)
    {
        var friday = new RuleSchedule
        {
            StartTime = new TimeOnly(22, 0),
            EndTime = new TimeOnly(6, 0),
            ActiveDays = [DayOfWeek.Friday]
        };

        Assert.Equal(expected, friday.IsActiveAt(new DateTime(2025, 6, day, hour, 0, 0, DateTimeKind.Local)));
    }

    [Theory]
    [InlineData("2026-12-22T20:00:00-05:00")]
    [InlineData("2026-12-23T01:00:00Z")]
    [InlineData("2026-12-23T01:00:00")]
    public void RuleDates_AreReadInTheOffsetTheyCameWith(string json)
    {
        var rule = System.Text.Json.JsonSerializer.Deserialize<BandwidthRule>(
            $$"""{"activeFrom":"{{json}}","activeUntil":"{{json}}"}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase })!;

        var utc = new DateTime(2026, 12, 23, 1, 0, 0, DateTimeKind.Utc);
        Assert.Equal((utc, DateTimeKind.Utc), (rule.ActiveFrom!.Value, rule.ActiveFrom.Value.Kind));
        Assert.Equal((utc, DateTimeKind.Utc), (rule.ActiveUntil!.Value, rule.ActiveUntil.Value.Kind));
        Assert.False(rule.IsExpired(utc));
        Assert.True(rule.IsExpired(utc.AddSeconds(1)));
    }

    [Fact]
    public void MoreHours_HoldInEveryStretchAndNotBetween_AndSurviveTheRulesFile()
    {
        // What onl sends for it, saved the way the service saves it.
        var body = OpenNetLimit.CLI.Program.BuildAddRuleBody(
            ["--process", "steam", "--download", "100", "--hours", "8:00-12:00", "--hours", "13:00-17:00", "--hours", "22:00-02:00", "--days", "Mon,friday"],
            TextWriter.Null);
        var engine = new OpenNetLimit.Engine.Rules.RuleEngine();
        engine.ImportRules($"[{System.Text.Json.JsonSerializer.Serialize(body)}]");
        var again = new OpenNetLimit.Engine.Rules.RuleEngine();
        again.ImportRules(engine.ExportRules());
        var schedule = Assert.Single(again.GetAllRules()).Clone().Schedule!;

        // 2025-06-16 was a Monday.
        bool On(int day, int hour, int minute = 0) => schedule.IsActiveAt(new DateTime(2025, 6, day, hour, minute, 0, DateTimeKind.Local));
        Assert.True(On(16, 9));
        Assert.False(On(16, 12, 30));
        Assert.True(On(16, 14));
        Assert.False(On(16, 18));
        Assert.True(On(16, 23));
        Assert.True(On(17, 1));
        Assert.False(On(17, 9));
        Assert.Equal(new DateTime(2025, 6, 16, 13, 0, 0), schedule.NextStart(new DateTime(2025, 6, 16, 12, 30, 0)));

        var noEnd = Assert.Throws<ArgumentException>(() => engine.ImportRules(
            """[{"processName":"steam","downloadBytesPerSecond":1024,"schedule":{"startTime":"08:00:00","endTime":"12:00:00","moreHours":[{"startTime":"13:00:00"}]}}]"""));
        Assert.Contains("moreHours", noEnd.Message);
    }

    [Fact]
    public void IsActiveAt_BoundaryExactStart()
    {
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(10, 0),
            EndTime = new TimeOnly(18, 0)
        };

        var atStart = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Local);
        Assert.True(schedule.IsActiveAt(atStart));
    }

    [Fact]
    public void IsActiveAt_BoundaryExactEnd()
    {
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(10, 0),
            EndTime = new TimeOnly(18, 0)
        };

        var atEnd = new DateTime(2025, 6, 15, 18, 0, 0, DateTimeKind.Local);
        Assert.True(schedule.IsActiveAt(atEnd));
    }
}
