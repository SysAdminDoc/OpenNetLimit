using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.Control;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>What the service couldn't save, as a reply to a change and the status carry it.</summary>
public sealed class SaveProblemsTests : IDisposable
{
    private const string Ok = """{"ok":true}""";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "onl-problems-" + Guid.NewGuid().ToString("N"));
    private readonly SaveProblems _problems = new();

    public SaveProblemsTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private static ServiceProblem Change(string file) => ServiceProblem.Of(ServiceProblemKinds.Change, file, "The disk is full.");

    [Fact]
    public void TheNewestOpenOne_IsTheOneShown_UntilItsFileIsSaved()
    {
        _problems.Failed("rules", Change("rules.json"));
        _problems.Failed("alerts", Change("alerts.json"));
        Assert.Equal("alerts.json", _problems.Newest?.File);

        _problems.Saved("alerts");
        Assert.Equal("rules.json", _problems.Newest?.File);

        _problems.Saved("rules");
        Assert.Null(_problems.Newest);
    }

    // On a full disk the history fails every few seconds. Shown as the newest, it would hide that
    // a rule is about to be lost.
    [Fact]
    public void AChange_IsShownBeforeTheServicesOwnWork()
    {
        _problems.Failed("rules", Change("rules.json"));
        _problems.Failed("history", ServiceProblem.Of(ServiceProblemKinds.History, "traffic.db", "The disk is full."));
        Assert.Equal("rules.json", _problems.Newest?.File);

        _problems.Saved("rules");
        Assert.Equal("traffic.db", _problems.Newest?.File);
    }

    [Fact]
    public async Task AReply_CarriesWhatItsOwnRequestRanInto_AndNobodyElses()
    {
        var bothStarted = new Barrier(2);
        async Task<string> Request(string source)
        {
            await Task.Yield();
            var saves = _problems.Track();
            bothStarted.SignalAndWait(TimeSpan.FromSeconds(10));
            _problems.Failed(source, Change(source + ".json"));
            bothStarted.SignalAndWait(TimeSpan.FromSeconds(10));
            return saves.AddTo(Ok, Json);
        }

        var replies = await Task.WhenAll(Task.Run(() => Request("rules")), Task.Run(() => Request("alerts")));
        var later = _problems.Track().AddTo(Ok, Json);

        Assert.Equal(["rules.json", "alerts.json"], replies.Select(r => ServiceProblem.NotSavedIn(r)?.File));
        Assert.All(replies, reply => Assert.True((bool?)JsonNode.Parse(reply)!["ok"]));
        Assert.Equal(Ok, later);
    }

    [Fact]
    public void AReply_SaysNothingOnceALaterSaveInTheSameRequestWorked()
    {
        var saves = _problems.Track();
        _problems.Failed("rules", Change("rules.json"));
        _problems.Saved("rules");

        Assert.Equal(Ok, saves.AddTo(Ok, Json));
    }

    // Quota use is written on every rule change, and a rule that was saved isn't lost with it.
    [Fact]
    public void TheServicesOwnWork_IsNeverInAReply()
    {
        var saves = _problems.Track();
        _problems.Failed("quotas", ServiceProblem.Of(ServiceProblemKinds.QuotaUse, "quotas.json", "The disk is full."));

        Assert.Equal(Ok, saves.AddTo(Ok, Json));
        Assert.Equal(ServiceProblemKinds.QuotaUse, _problems.Newest?.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("OK")]
    [InlineData("[]")]
    [InlineData(Ok)]
    [InlineData("""{"ok":true,"notSaved":null}""")]
    [InlineData("""{"ok":true,"notSaved":"yes"}""")]
    public void AReplyWithoutTheField_ReadsAsSaved(string? reply) => Assert.Null(ServiceProblem.NotSavedIn(reply));

    [Fact]
    public void AHistoryWriteThatFails_ShowsUntilOneWorks()
    {
        var database = Path.Combine(_folder, "traffic.db");
        var state = new ControlPlaneState();
        PeriodicMaintenanceRunner Runner(int bytes)
        {
            var monitor = new TrafficMonitor();
            if (bytes > 0)
                monitor.RecordBytes(1234, "steam", bytes, isUpload: false);
            return new PeriodicMaintenanceRunner(monitor, new FlowTracker(), new BandwidthAlertTracker(monitor), state, database,
                () => null, () => null, _ => { },
                new DriverBlockWatch(NullLogger.Instance, _ => Task.FromResult<IReadOnlyList<DriverBlockEvent>>([]), () => database),
                NullLogger.Instance);
        }

        var failing = Runner(bytes: 1000);
        failing.Start();
        using (var other = new SqliteConnection($"Data Source={database}"))
        {
            other.Open();
            using var drop = other.CreateCommand();
            drop.CommandText = "DROP TABLE traffic_hourly";
            drop.ExecuteNonQuery();
        }
        failing.FlushAndDisposeStatsDb();
        var whenItFailed = state.SaveProblems.Newest;

        // With no traffic there's nothing to write, which proves nothing about the file.
        var idle = Runner(bytes: 0);
        idle.Start();
        idle.FlushAndDisposeStatsDb();
        var afterAnIdleInterval = state.SaveProblems.Newest;
        var working = Runner(bytes: 1000);
        working.Start();
        working.FlushAndDisposeStatsDb();

        Assert.Equal(ServiceProblemKinds.History, whenItFailed?.Kind);
        Assert.Equal(database, whenItFailed?.File);
        Assert.Contains("traffic_hourly", whenItFailed?.Message);
        Assert.Equal(whenItFailed, afterAnIdleInterval);
        Assert.Null(state.SaveProblems.Newest);
    }
}
