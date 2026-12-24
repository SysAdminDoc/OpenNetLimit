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
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using OpenNetLimit.Service.Storage;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

/// <summary>
/// How long history is kept, from the setting's own rules to the pipe, the REST API, onl and the
/// app. What the cleanup removes is in <see cref="PeriodicMaintenanceRunnerTests"/> and
/// <see cref="TrafficStatsDbTests"/>.
/// </summary>
public sealed class HistoryRetentionTests
{
    private static readonly DateTime Cleanup = new(2026, 12, 24, 14, 20, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("""{"hourlyDays":30}""", 30, null)]
    [InlineData("""{"hourlyDays":365,"dailyDays":0}""", 365, 0)]
    [InlineData("""{"HOURLYDAYS":31,"dailydays":90}""", 31, 90)]
    [InlineData("""{"dailyDays":3650}""", null, 3650)]
    // What a read answers, sent back with one number changed.
    [InlineData("""{"hourlyDays":60,"dailyDays":90,"nextCleanupAt":"2026-12-24T14:20:00Z","lastCleanupAt":null}""", 60, 90)]
    public void AChange_ReadsTheFieldsItHas(string json, int? hourly, int? daily)
    {
        var change = HistoryRetentionChange.Parse(json, out var problem);

        Assert.Null(problem);
        Assert.Equal(new HistoryRetentionChange { HourlyDays = hourly, DailyDays = daily }, change);
    }

    [Theory]
    [InlineData("""{"hourlyDays":29}""", "30 to 365")]
    [InlineData("""{"hourlyDays":366}""", "30 to 365")]
    [InlineData("""{"hourlyDays":0}""", "30 to 365")]
    [InlineData("""{"dailyDays":89}""", "90 to 3650 days, or 0 to keep them for good, not 89")]
    [InlineData("""{"dailyDays":-1}""", "90 to 3650")]
    [InlineData("""{"dailyDays":3651}""", "90 to 3650")]
    [InlineData("""{"dailyDays":null}""", "can't be null")]
    [InlineData("""{"dayliDays":365}""", "dayliDays")]
    [InlineData("""{"dailyDays":365,"DailyDays":90}""", "more than once")]
    [InlineData("""{"lastCleanupAt":null}""", "give hourlyDays")]
    [InlineData("{}", "give hourlyDays")]
    [InlineData("null", "send a JSON object")]
    [InlineData("""{"dailyDays":"keep"}""", "invalid JSON")]
    [InlineData("""{"dailyDays":""", "invalid JSON")]
    [InlineData("", "invalid JSON")]
    public void AChangeThatIsntOne_SaysWhy(string json, string why)
    {
        Assert.Null(HistoryRetentionChange.Parse(json, out var problem));
        Assert.Contains(why, problem);
    }

    [Fact]
    public void KeepingForGood_IsLongerThanAnyNumberOfDays()
    {
        var forGood = new HistoryRetention { DailyDays = HistoryRetention.Keep };
        var longest = new HistoryRetention { DailyDays = HistoryRetention.MaxDailyDays };

        Assert.True(longest.ShortensDaily(forGood));
        Assert.False(forGood.ShortensDaily(longest));
        Assert.False(forGood.ShortensDaily(forGood));
        Assert.False(longest.ShortensHourly(forGood));
    }

    [Fact]
    public async Task ThePipe_ChangesOnlyWhatsSent_AndAnyoneCanRead()
    {
        var kept = new HistoryRetention { HourlyDays = 60, DailyDays = 365 };
        var server = Pipe(ControlPlane(() => kept, saved => kept = saved));

        var set = await server.ProcessCommandAsync("SET_HISTORY", """{"dailyDays":0}""", CancellationToken.None);
        var read = await server.ProcessCommandAsync("HISTORY", string.Empty, CancellationToken.None);
        var refused = await server.ProcessCommandAsync("SET_HISTORY", """{"dailyDays":7}""", CancellationToken.None);

        Assert.Equal(new HistoryRetention { HourlyDays = 60, DailyDays = 0 }, kept);
        Assert.Equal("""{"hourlyDays":60,"dailyDays":0,"nextCleanupAt":"2026-12-24T14:20:00Z","lastCleanupAt":null}""", read);
        Assert.Contains("""
            "previous":{"hourlyDays":60,"dailyDays":365}
            """, set);
        Assert.Contains("90 to 3650 days", refused);
        Assert.True(IpcProtocol.IsValidCommand("HISTORY"));
        Assert.False(IpcProtocol.RequiresAdmin("HISTORY"));
        Assert.True(IpcProtocol.RequiresAdmin("SET_HISTORY"));
    }

    [Fact]
    public async Task TheRestApi_ReadsWithoutAKey_AndChangesWithOne()
    {
        var kept = HistoryRetention.Default;
        var router = Rest(ControlPlane(() => kept, saved => kept = saved));

        Assert.Equal(401, (await Send(router, "PUT", """{"dailyDays":365}""", key: null)).StatusCode);
        Assert.Equal(400, (await Send(router, "PUT", """{"hourlyDays":7}""")).StatusCode);
        Assert.Equal(HistoryRetention.Default, kept);
        Assert.Equal(200, (await Send(router, "PUT", """{"dailyDays":365}""")).StatusCode);
        var read = await Send(router, "GET", key: null);

        Assert.Equal(new HistoryRetention { HourlyDays = 90, DailyDays = 365 }, kept);
        Assert.Contains("\"dailyDays\":365", read.Body);
        Assert.DoesNotContain("previous", read.Body);
    }

    // It's saved state like the rules are, so a service that can't save can't take it.
    [Fact]
    public async Task WhileChangesAreRefused_ItReadsButDoesntChange()
    {
        var kept = HistoryRetention.Default;
        var controlPlane = ControlPlane(() => kept, saved => kept = saved);
        controlPlane.ChangesRefused = "not running as administrator";

        var pipe = await Pipe(controlPlane).ProcessCommandAsync("SET_HISTORY", """{"dailyDays":365}""", CancellationToken.None);
        var rest = await Send(Rest(controlPlane), "PUT", """{"dailyDays":365}""");
        var read = await Pipe(controlPlane).ProcessCommandAsync("HISTORY", string.Empty, CancellationToken.None);

        Assert.Contains("not running as administrator", pipe);
        Assert.Equal(503, rest.StatusCode);
        Assert.Contains("\"dailyDays\":90", read);
        Assert.Equal(HistoryRetention.Default, kept);
    }

    [Fact]
    public void TheStatus_SaysHowLongBothAreKept()
    {
        var untouched = new ControlPlaneState().GetDiagnostics();
        var changed = ControlPlane(() => new HistoryRetention { HourlyDays = 30, DailyDays = HistoryRetention.Keep }, _ => { }).GetDiagnostics();

        Assert.Equal((90, 90), (untouched.StatsHourlyRetentionDays, untouched.StatsRetentionDays));
        Assert.Equal((30, 0), (changed.StatsHourlyRetentionDays, changed.StatsRetentionDays));
    }

    [Theory]
    [InlineData("--hourly 30", 30, null)]
    [InlineData("--daily 365", null, 365)]
    [InlineData("--daily keep", null, 0)]
    [InlineData("--daily KEEP --hourly 365", 365, 0)]
    public void Onl_SetsWhatItsGiven(string commandLine, int? hourly, int? daily)
    {
        var error = new StringWriter();

        Assert.Equal(new HistoryRetentionChange { HourlyDays = hourly, DailyDays = daily }, Cli.HistoryChange(commandLine.Split(' '), error));
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("", "--hourly, --daily or both")]
    [InlineData("--hourly 7", "30 to 365 days, not 7")]
    [InlineData("--daily 30", "90 to 3650 days, or `keep` to keep them for good, not 30")]
    [InlineData("--daily 0", "use keep")]
    [InlineData("--daily forever", "use keep")]
    [InlineData("--hourly keep", "not a number of days")]
    [InlineData("--hourly 90d", "not a number of days")]
    [InlineData("--daily", "--daily")]
    [InlineData("365", "365")]
    public void Onl_SaysWhatsWrong(string commandLine, string why)
    {
        var error = new StringWriter();

        Assert.Null(Cli.HistoryChange(commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries), error));
        Assert.Contains(why, error.ToString());
    }

    [Fact]
    public void Onl_SaysWhatGoesAndHowToKeepIt()
    {
        var oneAhead = TimeZoneInfo.CreateCustomTimeZone("One ahead", TimeSpan.FromHours(1), "One ahead", "One ahead");
        string? Note(HistoryRetention before, HistoryRetention after) => Cli.HistoryRemovalNote(
            JsonSerializer.Serialize(Status(after) with { Previous = before }, RestApiRouter.JsonOptions), oneAhead);
        var forGood = new HistoryRetention { DailyDays = HistoryRetention.Keep };

        Assert.Equal("The next cleanup, after 2026-12-24 15:20, removes hourly history older than 30 days. "
            + "To keep it, run `onl history set --hourly 90` before then.",
            Note(HistoryRetention.Default, new HistoryRetention { HourlyDays = 30, DailyDays = 365 }));
        Assert.Equal("The next cleanup, after 2026-12-24 15:20, removes hourly history older than 30 days and daily totals older than 90 days. "
            + "To keep it, run `onl history set --hourly 90 --daily keep` before then.",
            Note(forGood, new HistoryRetention { HourlyDays = 30, DailyDays = 90 }));
        Assert.Null(Note(HistoryRetention.Default, forGood));
        Assert.Null(Cli.HistoryRemovalNote("""{"error":"no"}""", oneAhead));
    }

    [Fact]
    public void Onl_GoesOverThePipeWithoutAKey()
    {
        Assert.Equal("HISTORY", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/history"));
        Assert.Equal("SET_HISTORY {\"dailyDays\":0}",
            LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Put, "/api/v1/history", "{\n  \"dailyDays\": 0\n}"));
        Assert.Equal(2, Cli.WordsOfPlainCommand(["history", "show"]));
        Assert.Null(Cli.WordsOfPlainCommand(["history", "set", "--daily", "keep"]));
    }

    [Fact]
    public void KeepingLess_SaysWhatGoes_AndUndoPutsBackOnlyWhatChanged() => WpfApp.RunAndWait(async () =>
    {
        var service = new FakeService(new HistoryRetention { HourlyDays = 90, DailyDays = 365 });
        var notices = new NoticeViewModel();
        var editor = new HistoryRetentionEditor(service.Answer, notices);

        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 30 });

        Assert.Equal(30, service.Kept.HourlyDays);
        Assert.Equal(LocalizationManager.Format("History_RemovesHourly", 30, Cleanup.ToLocalTime().ToString("g")), notices.Text);
        Assert.Equal(LocalizationManager.Text("Rules_Undo"), notices.ActionText);
        Assert.False(notices.IsLeaving);

        // Changed with onl meanwhile, so it isn't this Undo's to put back.
        service.Kept = service.Kept with { DailyDays = 730 };
        await notices.ActAsync();

        Assert.Equal(new HistoryRetention { HourlyDays = 90, DailyDays = 730 }, service.Kept);
        Assert.Equal(LocalizationManager.Text("History_Restored"), notices.Text);
    });

    [Fact]
    public void AnUndoAfterTheCleanupRan_SaysSomeIsGone() => WpfApp.RunAndWait(async () =>
    {
        var service = new FakeService(HistoryRetention.Default);
        var notices = new NoticeViewModel();
        var editor = new HistoryRetentionEditor(service.Answer, notices);
        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 30 });

        service.LastCleanup = Cleanup;
        await notices.ActAsync();

        Assert.Equal(HistoryRetention.Default, service.Kept);
        Assert.Equal(LocalizationManager.Format("History_RestoredLate", Cleanup.ToLocalTime().ToString("g")), notices.Text);
    });

    [Fact]
    public void TheOfferToUndo_LeavesOnceTheCleanupHasRun() => WpfApp.RunAndWait(async () =>
    {
        var notices = new NoticeViewModel();
        var editor = new HistoryRetentionEditor(new FakeService(HistoryRetention.Longest).Answer, notices);
        await editor.SaveAsync(new HistoryRetentionChange { DailyDays = 90 });

        editor.WithdrawUndoIfLate(Cleanup.AddSeconds(-1));
        Assert.True(notices.HasAction);
        editor.WithdrawUndoIfLate(Cleanup);
        Assert.False(notices.IsVisible);

        // Only its own. Something else that took its place stays.
        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 30 });
        notices.Show(new Notice("Saved 3 rows."));
        editor.WithdrawUndoIfLate(Cleanup);
        Assert.Equal("Saved 3 rows.", notices.Text);
    });

    [Fact]
    public void ChangingItBack_TakesTheWarningAway() => WpfApp.RunAndWait(async () =>
    {
        var service = new FakeService(HistoryRetention.Default);
        var notices = new NoticeViewModel();
        var editor = new HistoryRetentionEditor(service.Answer, notices);

        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 30 });
        Assert.True(notices.HasAction);
        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 90 });
        Assert.False(notices.IsVisible);

        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 60 });
        await editor.SaveAsync(new HistoryRetentionChange { HourlyDays = 30 });
        Assert.Equal(LocalizationManager.Format("History_RemovesHourly", 30, Cleanup.ToLocalTime().ToString("g")), notices.Text);
        await notices.ActAsync();
        Assert.Equal(60, service.Kept.HourlyDays);
    });

    [Fact]
    public void KeepingMore_SaysNothing_AndAFailureSaysWhy() => WpfApp.RunAndWait(async () =>
    {
        var service = new FakeService(HistoryRetention.Default);
        var notices = new NoticeViewModel();
        var editor = new HistoryRetentionEditor(service.Answer, notices);

        await editor.SaveAsync(new HistoryRetentionChange { DailyDays = HistoryRetention.Keep });
        Assert.False(notices.IsVisible);
        Assert.Equal(HistoryRetention.Keep, (await editor.ReadAsync())!.DailyDays);

        service.Error = """{"error":"admin access required"}""";
        await editor.SaveAsync(new HistoryRetentionChange { DailyDays = 90 });
        Assert.True(notices.IsError);
        Assert.Contains("admin access required", notices.Text);
        // A service from before there was a choice knows no HISTORY either.
        Assert.Null(await editor.ReadAsync());
    });

    private static HistoryRetentionStatus Status(HistoryRetention kept) =>
        new() { HourlyDays = kept.HourlyDays, DailyDays = kept.DailyDays, NextCleanupAt = Cleanup };

    private static ControlPlaneState ControlPlane(Func<HistoryRetention> read, Action<HistoryRetention> save) => new()
    {
        HistoryRetentionProvider = () => Status(read()),
        HistoryRetentionHandler = change =>
        {
            var before = read();
            save(change.ApplyTo(before));
            return Status(read()) with { Previous = before };
        }
    };

    private static PipeServer Pipe(ControlPlaneState controlPlane)
    {
        var monitor = new TrafficMonitor();
        return new PipeServer(monitor, new RuleEngine(), new BandwidthAlertTracker(monitor), controlPlane, new NoVerifier(), new NoGeoIp(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
    }

    private static RestApiRouter Rest(ControlPlaneState controlPlane)
    {
        var monitor = new TrafficMonitor();
        return new RestApiRouter(monitor, new RuleEngine(), new BandwidthAlertTracker(monitor), controlPlane,
            new RestApiOptions { ApiKey = "test-key" }, new NoVerifier(), new NoGeoIp(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance));
    }

    private static Task<RestApiResponse> Send(RestApiRouter router, string method, string body = "", string? key = "test-key") =>
        router.HandleAsync(new RestApiRequest(method, "/api/v1/history", string.Empty, body, IsLoopback: true, ApiKey: key), CancellationToken.None);

    /// <summary>Answers HISTORY and SET_HISTORY the way the service does.</summary>
    private sealed class FakeService(HistoryRetention kept)
    {
        public HistoryRetention Kept { get; set; } = kept;
        public DateTime? LastCleanup { get; set; }
        public string? Error { get; set; }

        public async Task<string?> Answer(string command) => Error ?? await Pipe(new ControlPlaneState
        {
            HistoryRetentionProvider = () => Status(Kept) with { LastCleanupAt = LastCleanup },
            HistoryRetentionHandler = change =>
            {
                var before = Kept;
                Kept = change.ApplyTo(before);
                return Status(Kept) with { LastCleanupAt = LastCleanup, Previous = before };
            }
        }).ProcessCommandAsync(command.Split(' ')[0], command[command.Split(' ')[0].Length..].Trim(), CancellationToken.None);
    }

    private sealed class NoVerifier : IProcessVerifier
    {
        public Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default) => throw new NotSupportedException();
        public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() => [];
    }

    private sealed class NoGeoIp : IGeoIpResolver
    {
        public Task<GeoIpInfo> ResolveAsync(IPAddress ipAddress, CancellationToken ct = default) => throw new NotSupportedException();
        public GeoIpInfo? GetCached(IPAddress ipAddress) => null;
        public IReadOnlyList<GeoIpInfo> GetCachedResults() => [];
    }
}
