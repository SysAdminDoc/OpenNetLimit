using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class EngineWorkerTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"onl-engine-{Guid.NewGuid():N}");
    private readonly RuleEngine _rules = new();
    private readonly TrafficMonitor _monitor = new();
    private readonly BandwidthAlertTracker _alerts;
    private readonly ControlPlaneState _controlPlane = new();
    private IReadOnlyList<DriverBlockEvent> _driverBlocks = [];
    private readonly DriverPreflightTests.FakeDriverService _driver = new();
    private string[] _programsUsingWinDivert = [];

    /// <summary>
    /// The programs holding WinDivert by process ID and start time, for a test that tells one from
    /// a later one by the same name. Null lists them by <see cref="_programsUsingWinDivert"/> alone.
    /// </summary>
    private DriverHolder[]? _holders;

    /// <summary>The process IDs of listed programs that have closed since.</summary>
    private readonly HashSet<int> _closedHolders = [];

    /// <summary>Runs each time the driver unloader lists the programs that have WinDivert open.</summary>
    private Action? _whenListingPrograms;

    /// <summary>Runs on each wait while a pause watches the driver unload.</summary>
    private Action? _duringUnloadWait;

    /// <summary>Set once the worker's boot start is done and it serves the control pipe.</summary>
    private TaskCompletionSource _pipeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string RulesPath => Path.Combine(_dataDir, "rules.json");
    private string AlertsPath => Path.Combine(_dataDir, "alerts.json");
    private string StayPausedPath => Path.Combine(_dataDir, "paused");
    private string PcLimitPath => Path.Combine(_dataDir, "pc-limit.json");
    private string QuotasPath => Path.Combine(_dataDir, "quotas.json");
    private string AskModePath => Path.Combine(_dataDir, "ask-mode.json");

    /// <summary>The limiter the newest worker was given.</summary>
    private ProcessRateLimiter _limiter = new();

    /// <summary>The flows the newest worker was given.</summary>
    private FlowTracker _flows = new();

    public EngineWorkerTests() => _alerts = new BandwidthAlertTracker(_monitor);

    [Fact]
    public async Task AServiceStartingInASvchost_GetsItsRuleAtTheNextServiceRead()
    {
        // A rule on BITS set while BITS was stopped, then Windows started it in a new svchost.
        var hosts = new FakeServiceHosts();
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true, hosts);
        await StartAndWaitForBootAsync(worker);
        _rules.AddRule(new BandwidthRule { ServiceName = "BITS", DownloadBytesPerSecond = 65_536 });
        _flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, System.Net.IPAddress.Parse("192.168.1.100"), 50_000,
            System.Net.IPAddress.Parse("93.184.216.34"), 443), 200, "svchost", @"C:\Windows\System32\svchost.exe");
        Assert.False(_limiter.HasLimit(200));

        hosts.Set(200, "BITS");
        hosts.Refresh();
        bool limited = _limiter.HasLimit(200);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(limited);
    }

    [Fact]
    public async Task StatusCountsOpenConnections_OnlyWhileTheEngineRuns()
    {
        // A pause keeps the flows' names, and status went on counting connections nobody was watching.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        _flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, System.Net.IPAddress.Parse("192.168.1.100"), 50_000,
            System.Net.IPAddress.Parse("93.184.216.34"), 443), 4242, "game", null);

        var running = worker.GetDiagnosticInfo().ActiveFlows;
        interceptor.IsRunning = false;
        var stopped = worker.GetDiagnosticInfo().ActiveFlows;
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, running);
        Assert.Equal(0, stopped);
    }

    [Fact]
    public async Task ADriverWindowsIsGoingToBlock_ShowsInTheStatusOnceTheEngineRuns()
    {
        _driverBlocks = DriverBlockWatchTests.Planned();
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var pipe = CreatePipe();

        var deadline = DateTime.UtcNow + Timeout;
        while (_controlPlane.GetDiagnostics().DriverBlockWarnedAt is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        var status = await pipe.ProcessCommandAsync("STATUS", string.Empty, CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"driverBlockWarnedAt\":\"2026-12-20T08:00:00Z\"", status);
        Assert.Contains("\"running\":true", status);
    }

    [Fact]
    public async Task InterceptorFailure_StillServesTheControlPipeWithTheReason()
    {
        var interceptor = new FakeInterceptor(new WinDivertOpenException(
            WinDivert.Layer.Flow, WinDivert.Flag.Sniff, 87, "The parameter is incorrect."));
        using var worker = CreateWorker(interceptor, isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.False(status.Running);
        Assert.NotNull(status.EngineError);
        Assert.Contains(WinDivertOpenException.DescribeError(87), status.EngineError);
        Assert.Contains("87", status.EngineError);
    }

    [Fact]
    public async Task NotAdmin_StillServesTheControlPipeWithTheReason()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: false);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.False(interceptor.StartCalled);
        Assert.False(status.Running);
        Assert.Equal(WinDivertOpenException.DescribeError(5), status.EngineError);
    }

    [Fact]
    public async Task NotAdmin_LeavesSavedRulesAlone()
    {
        Directory.CreateDirectory(_dataDir);
        const string saved = """{"Version":1,"Rules":[{"ProcessName":"steam.exe","DownloadBytesPerSecond":500000}]}""";
        File.WriteAllText(RulesPath, saved);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: false);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(saved, File.ReadAllText(RulesPath));
    }

    [Fact]
    public async Task HealthyEngine_ReportsRunningWithNoError_AndSavesRulesOnStop()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam.exe", DownloadBytesPerSecond = 500_000 });
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(status.Running);
        Assert.Null(status.EngineError);
        Assert.Contains("\"steam\"", File.ReadAllText(RulesPath));
    }

    // A crash or power cut used to lose every change made since the service started.
    [Fact]
    public async Task RuleAdded_IsSavedRightAway()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);

        _rules.AddRule(new BandwidthRule { ProcessName = "steam.exe", DownloadBytesPerSecond = 500_000 });
        var saved = File.ReadAllText(RulesPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"steam\"", saved);
    }

    [Fact]
    public async Task AlertAdded_IsSavedRightAway()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);

        _alerts.AddRule(new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 1024 });
        var saved = File.ReadAllText(AlertsPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("Big download", saved);
    }

    [Fact]
    public async Task UnreadableRulesFile_IsKeptBeforeAChangeSavesOverIt()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);

        _rules.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(broken, File.ReadAllText(RulesPath + ".unreadable"));
        Assert.Contains("\"chrome\"", File.ReadAllText(RulesPath));
    }

    [Fact]
    public async Task UnreadableFiles_WithNoChange_AreLeftAsTheyWereAtStop()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        File.WriteAllText(AlertsPath, broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(broken, File.ReadAllText(RulesPath));
        Assert.Equal(broken, File.ReadAllText(AlertsPath));
    }

    [Fact]
    public async Task UnreadableRulesFile_ThatCantBeCopied_IsNotSavedOverUntilACopyIsKept()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        worker.CopyFile = (_, _) => throw new IOException("The process cannot access the file.");
        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);

        _rules.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
        var afterRefusedCopy = File.ReadAllText(RulesPath);
        worker.CopyFile = File.Copy;
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 1024 });
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(broken, afterRefusedCopy);
        Assert.Equal(broken, File.ReadAllText(RulesPath + ".unreadable"));
        Assert.Contains("\"chrome\"", File.ReadAllText(RulesPath));
    }

    [Fact]
    public async Task FilesAnotherAccountLeftInTheDataFolder_AreNeverUsed()
    {
        // One held open can't be set aside while the folder gets locked, so it's still there.
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(RulesPath, """{"version":1,"rules":[{"processName":"defender","action":"Block"}]}""");
        File.WriteAllText(StayPausedPath, "");
        var statistics = Path.Combine(_dataDir, "traffic.db");
        File.WriteAllText(statistics, "");
        _controlPlane.MayLoadStateFile = _ => false;
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);

        await StartAndWaitForBootAsync(worker);
        var status = worker.GetDiagnosticInfo();
        var lastError = File.ReadAllText(Path.Combine(_dataDir, "last-error.txt"));
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(_rules.GetAllRules());
        Assert.False(status.Paused);
        Assert.Contains("Another account", lastError);
        Assert.Null(_controlPlane.StatsProvider);
        Assert.Equal(0, new FileInfo(statistics).Length);
    }

    /// <summary>The change is live, so without a word the user finds it gone after the next restart.</summary>
    [Fact]
    public void AChangeThatCouldntBeSaved_IsReportedUntilOneIs()
    {
        Directory.CreateDirectory(_dataDir);
        var store = new StateFileStore(_dataDir, new ControlPlaneState(), NullLogger.Instance);
        string LastError() => File.Exists(store.LastErrorPath) ? File.ReadAllText(store.LastErrorPath) : string.Empty;

        store.SaveTracked(store.RulesFile, _ => throw new IOException("The disk is full."), "rules", atStop: false);
        var whenTheSaveFailed = LastError();
        store.SaveTracked(store.RulesFile, path => File.WriteAllText(path, "{}"), "rules", atStop: false);
        var onceSaved = LastError();
        store.RulesFile.LoadFailed = true;
        store.CopyFile = (_, _) => throw new IOException("The process cannot access the file.");
        store.SaveTracked(store.RulesFile, _ => Assert.Fail("saved over a file that wasn't kept"), "rules", atStop: false);

        Assert.Contains("The disk is full.", whenTheSaveFailed);
        Assert.Contains("restart will lose them", whenTheSaveFailed);
        Assert.Empty(onceSaved);
        Assert.Contains("no copy of it could be kept", LastError());
    }

    private RestApiRouter CreateRest() => new(
        _monitor,
        _rules,
        _alerts,
        _controlPlane,
        new RestApiOptions { ApiKey = "secret" },
        new RestApiRouterTests.StubVerifier(),
        new RestApiRouterTests.StubGeoIpResolver(),
        new PluginManager(new PluginOptions { Enabled = false, PluginDirectory = Path.Combine(_dataDir, "plugins") },
            NullLogger<PluginManager>.Instance));

    /// <summary>
    /// The rule works until the next restart and then it's gone, and the client got a plain ok.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARuleChange_WithRulesJsonReadOnly_SaysItWontLast(bool overRest)
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var pipe = CreatePipe();
        var rest = CreateRest();
        var rule = new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 };
        var json = JsonSerializer.Serialize(rule, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        async Task<string> Send(string command, string method, string path, string body)
        {
            if (!overRest)
                return await pipe.ProcessCommandAsync(command, command == "REMOVE_RULE" ? rule.Id.ToString() : body, CancellationToken.None);
            var response = await rest.HandleAsync(new RestApiRequest(method, path, string.Empty, body, IsLoopback: true, ApiKey: "secret"));
            Assert.InRange(response.StatusCode, 200, 201);
            return response.Body;
        }
        Task<string> Add() => Send("ADD_RULE", "POST", "/api/v1/rules", json);
        Task<string> Update() => Send("UPDATE_RULE", "PUT", $"/api/v1/rules/{rule.Id}", json);
        Task<string> Remove() => Send("REMOVE_RULE", "DELETE", $"/api/v1/rules/{rule.Id}", string.Empty);

        var saved = await Add();
        await Remove();
        File.SetAttributes(RulesPath, FileAttributes.ReadOnly);
        string[] unsaved;
        DiagnosticInfo status;
        try
        {
            unsaved = [await Add(), await Update(), await Remove()];
            status = worker.GetDiagnosticInfo();
        }
        finally
        {
            File.SetAttributes(RulesPath, FileAttributes.Normal);
        }
        var savedAgain = await Add();
        var statusAfter = worker.GetDiagnosticInfo();
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(ServiceProblem.NotSavedIn(saved));
        Assert.All(unsaved, reply =>
        {
            Assert.Contains("\"ok\":true", reply);
            var problem = ServiceProblem.NotSavedIn(reply);
            Assert.Equal(RulesPath, problem?.File);
            Assert.NotEmpty(problem!.Reason);
            Assert.Contains(RulesPath, problem.Message);
            Assert.Contains("a restart will lose it", problem.Message);
            Assert.Contains(problem.Reason, problem.Message);
        });
        Assert.Equal(RulesPath, status.Problem?.File);
        Assert.Equal(ServiceProblemKinds.Change, status.Problem?.Kind);
        Assert.Null(ServiceProblem.NotSavedIn(savedAgain));
        Assert.Null(statusAfter.Problem);
        Assert.Contains("chrome", File.ReadAllText(RulesPath));
    }

    /// <summary>Every file a change is saved to, not only the rules.</summary>
    [Theory]
    [InlineData("rules.json", "ADD_RULE", """{"processName":"chrome"}""", """{"processName":"steam"}""")]
    [InlineData("rules.json", "IMPORT_RULES", """[{"processName":"chrome"}]""", """[{"processName":"steam"}]""")]
    [InlineData("alerts.json", "ADD_ALERT_RULE", """{"name":"a","thresholdBytesPerSecond":1024}""", """{"name":"b","thresholdBytesPerSecond":1024}""")]
    [InlineData("pc-limit.json", "SET_PC_LIMIT", """{"downloadBytesPerSecond":1048576}""", """{"downloadBytesPerSecond":2097152}""")]
    [InlineData("pc-limit.json", "CHANGE_PC_LIMIT", """{"uploadBytesPerSecond":1048576}""", """{"uploadBytesPerSecond":2097152}""")]
    [InlineData("ask-mode.json", "SET_ASK_MODE", """{"enabled":true}""", """{"enabled":false}""")]
    [InlineData("ask-mode.json", "SET_ASK_MODE", """{"askWhenMetered":true}""", """{"askWhenMetered":false}""")]
    [InlineData("auto-pause.json", "SET_AUTO_PAUSE", """{"enabled":false,"processes":["game"]}""", """{"enabled":false,"processes":[]}""")]
    [InlineData("profiles.json", "ADD_PROFILE", """{"name":"Gaming"}""", """{"name":"Work"}""")]
    public async Task AChangeWhoseFileCantBeWritten_SaysItWontLast(string file, string command, string payload, string later)
    {
        var path = Path.Combine(_dataDir, file);
        using var worker = CreateWorker(new FakeInterceptor(), () => true, askGate: new AskGate());
        await StartAndWaitForBootAsync(worker);
        var pipe = CreatePipe();
        // A folder by that name, so no save can put the file there.
        Directory.CreateDirectory(path);

        var unsaved = await pipe.ProcessCommandAsync(command, payload, CancellationToken.None);
        var status = worker.GetDiagnosticInfo();
        Directory.Delete(path);
        var saved = await pipe.ProcessCommandAsync(command, later, CancellationToken.None);
        var statusAfter = worker.GetDiagnosticInfo();
        await worker.StopAsync(CancellationToken.None);

        Assert.DoesNotContain("\"error\"", unsaved);
        Assert.Equal(path, ServiceProblem.NotSavedIn(unsaved)?.File);
        Assert.Equal(path, status.Problem?.File);
        Assert.DoesNotContain("\"error\"", saved);
        Assert.Null(ServiceProblem.NotSavedIn(saved));
        Assert.Null(statusAfter.Problem);
    }

    // The rule itself is safe, so its reply says nothing. The count would go back after a restart.
    [Fact]
    public async Task QuotaUseThatCantBeWritten_IsInTheStatusAndNotInTheReply()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        Directory.CreateDirectory(QuotasPath);

        var reply = await CreatePipe().ProcessCommandAsync("ADD_RULE",
            """{"processName":"chrome","quota":{"limitBytes":1048576,"period":0}}""", CancellationToken.None);
        var status = worker.GetDiagnosticInfo();
        Directory.Delete(QuotasPath);
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 1024 });
        var statusAfter = worker.GetDiagnosticInfo();
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"ok\":true", reply);
        Assert.Null(ServiceProblem.NotSavedIn(reply));
        Assert.Equal(ServiceProblemKinds.QuotaUse, status.Problem?.Kind);
        Assert.Equal(QuotasPath, status.Problem?.File);
        Assert.Null(statusAfter.Problem);
    }

    // Only a trace line said so. Without a whole-PC limit nothing counts routed traffic anyway.
    [Fact]
    public async Task ForwardLayerThatDidntOpen_IsInTheStatusWhileThereIsAWholePcLimit()
    {
        var interceptor = new FakeInterceptor { ForwardLayerError = "The parameter is incorrect." };
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        var withoutALimit = worker.GetDiagnosticInfo();
        _controlPlane.PcLimitHandler!(new WholePcLimit { DownloadBytesPerSecond = 1_048_576 });
        var withALimit = worker.GetDiagnosticInfo();
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(withoutALimit.Problem);
        Assert.Equal(ServiceProblemKinds.RoutedTraffic, withALimit.Problem?.Kind);
        Assert.Contains("The parameter is incorrect.", withALimit.Problem?.Message);
    }

    [Fact]
    public async Task AnEarlierUnreadableCopy_IsNeverWrittenOver()
    {
        Directory.CreateDirectory(_dataDir);
        const string kept = """{"version":1,"rules":[{"processName":"discord"}""";
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath + ".unreadable", kept);
        File.WriteAllText(RulesPath, broken);

        // Twice, like two boots with the same bad file: it's kept once.
        for (var start = 0; start < 2; start++)
        {
            _pipeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
            await worker.StartAsync(CancellationToken.None);
            await _pipeStarted.Task.WaitAsync(Timeout);
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(kept, File.ReadAllText(RulesPath + ".unreadable"));
        Assert.Equal(broken, File.ReadAllText(RulesPath + ".unreadable-2"));
        Assert.False(File.Exists(RulesPath + ".unreadable-3"));
    }

    [Fact]
    public async Task AKeptCopy_PastAGapInTheNumbers_IsntCopiedAgain()
    {
        // The search for an earlier copy stopped at the first missing number, so a copy deleted
        // by hand had the same bad file copied again on every start.
        Directory.CreateDirectory(_dataDir);
        const string kept = """{"version":1,"rules":[{"processName":"discord"}""";
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath + ".unreadable", kept);
        File.WriteAllText(RulesPath + ".unreadable-3", broken);
        File.WriteAllText(RulesPath, broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.False(File.Exists(RulesPath + ".unreadable-2"));
        Assert.Equal(kept, File.ReadAllText(RulesPath + ".unreadable"));
        Assert.Null(_controlPlane.ChangesRefused);
    }

    // Any file starting with the name counted as a copy and was read whole, so a locked one
    // refused every change and a big one was loaded into memory.
    [Fact]
    public async Task AnotherFileNamedLikeACopy_ThatCantBeRead_DoesntStopTheCopy()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        File.WriteAllText(RulesPath + ".unreadable-notes.txt", "what I changed");
        using (new FileStream(RulesPath + ".unreadable-notes.txt", FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
            await worker.StartAsync(CancellationToken.None);
            await _pipeStarted.Task.WaitAsync(Timeout);
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(broken, File.ReadAllText(RulesPath + ".unreadable"));
        Assert.Null(_controlPlane.ChangesRefused);
    }

    [Fact]
    public async Task AFileWithTheSameContent_UnderAnotherName_IsntTakenForTheCopy()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        File.WriteAllText(RulesPath + ".unreadable.bak", broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(broken, File.ReadAllText(RulesPath + ".unreadable"));
    }

    [Theory]
    [InlineData("rules.json.unreadable", true)]
    [InlineData("RULES.JSON.UNREADABLE", true)]
    [InlineData("rules.json.unreadable-2", true)]
    [InlineData("rules.json.unreadable-17", true)]
    [InlineData("rules.json.unreadable-1", false)]
    [InlineData("rules.json.unreadable-0", false)]
    [InlineData("rules.json.unreadable-", false)]
    [InlineData("rules.json.unreadable-2x", false)]
    [InlineData("rules.json.unreadable-+2", false)]
    [InlineData("rules.json.unreadable-02", false)]
    [InlineData("rules.json.unreadable-0002", false)]
    [InlineData("rules.json.unreadable-notes.txt", false)]
    [InlineData("rules.json.unreadableX", false)]
    [InlineData("rules.json", false)]
    [InlineData("alerts.json.unreadable", false)]
    public void IsKeptCopy_KnowsTheNamesItGivesCopies(string candidate, bool expected)
    {
        Assert.Equal(expected, EngineWorker.IsKeptCopy(candidate, "rules.json"));
    }

    // It took changes it couldn't save, and said so only in the log.
    [Fact]
    public async Task UnreadableRulesFile_ThatCantBeCopied_RefusesChangesAndSaysWhy()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        worker.CopyFile = (_, _) => throw new IOException("The process cannot access the file.");

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        var refused = _controlPlane.ChangesRefused;
        var status = _controlPlane.GetDiagnostics();
        var reply = await CreatePipe().ProcessCommandAsync("ADD_RULE", """{"processName":"chrome"}""", CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(refused);
        Assert.Contains(RulesPath, refused);
        Assert.Contains("restart", refused);
        Assert.Equal(refused, status.ChangesRefused);
        Assert.Contains("\"error\"", reply);
        Assert.Empty(_rules.GetAllRules());
        Assert.Equal(broken, File.ReadAllText(RulesPath));
    }

    [Fact]
    public async Task UnreadableRulesAndAlerts_ThatCantBeCopied_NameBothFiles()
    {
        Directory.CreateDirectory(_dataDir);
        const string broken = """{"version":1,"rules":[{"processName":"steam.exe",""";
        File.WriteAllText(RulesPath, broken);
        File.WriteAllText(AlertsPath, broken);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        worker.CopyFile = (_, _) => throw new IOException("The process cannot access the file.");

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        var refused = _controlPlane.ChangesRefused;
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains(RulesPath, refused);
        Assert.Contains(AlertsPath, refused);
    }

    [Fact]
    public async Task NotAdmin_RefusesRuleChangesItCouldNotKeep()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: false);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        var refused = _controlPlane.ChangesRefused;
        var status = _controlPlane.GetDiagnostics();
        var reply = await CreatePipe().ProcessCommandAsync("ADD_RULE", """{"processName":"chrome"}""", CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("administrator", refused);
        Assert.Equal(refused, status.ChangesRefused);
        Assert.Contains("administrator", reply);
        Assert.Empty(_rules.GetAllRules());
        Assert.False(File.Exists(RulesPath));
    }

    [Fact]
    public async Task Admin_TakesRuleChanges()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        var refused = _controlPlane.ChangesRefused;
        var status = _controlPlane.GetDiagnostics();
        var reply = await CreatePipe().ProcessCommandAsync("ADD_RULE", """{"processName":"chrome"}""", CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(refused);
        Assert.Null(status.ChangesRefused);
        Assert.DoesNotContain("\"error\"", reply);
        Assert.Single(_rules.GetAllRules());
    }

    [Fact]
    public async Task EngineThatStopsOnItsOwn_ReportsWhy()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
        interceptor.IsRunning = false;
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.False(status.Running);
        Assert.Contains("stopped", status.EngineError);
    }

    [Fact]
    public async Task SavedRules_AreLoadedBeforeStartAsyncReturns()
    {
        // The host starts the REST API as soon as this worker's StartAsync returns. On .NET 10
        // ExecuteAsync runs on its own thread, so a slow startup used to leave the API serving
        // an empty rule set.
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(RulesPath, """{"version":1,"rules":[{"processName":"steam.exe","downloadBytesPerSecond":500000}]}""");
        using var worker = CreateWorker(new FakeInterceptor(), () => { Thread.Sleep(200); return true; });

        await worker.StartAsync(CancellationToken.None);
        var rulesWhenStarted = _rules.GetAllRules().Count;
        await _pipeStarted.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, rulesWhenStarted);
    }

    [Fact]
    public async Task QuotaAddedBeforeTheFirstQuotaCheck_CountsFromWhenItWasAdded()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await worker.StartAsync(CancellationToken.None);
        _monitor.RecordBytes(1, "chrome", 5000, false);
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };

        _rules.AddRule(rule);
        var state = _controlPlane.QuotaTracker!.GetQuotaState(rule.Id);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public async Task AQuotaUsedUpBeforeARestart_IsStillUsedUpAfterIt()
    {
        Directory.CreateDirectory(_dataDir);
        var id = Guid.NewGuid();
        var monthStart = new DateOnly(DateTime.Now.Year, DateTime.Now.Month, 1);
        File.WriteAllText(RulesPath, $$"""
            {"version":1,"rules":[{"id":"{{id}}","processName":"chrome",
             "quota":{"limitBytes":1000,"period":"Monthly","onExceeded":"Block"} }]}
            """);
        File.WriteAllText(QuotasPath, $$"""
            {"version":1,"quotas":[{"ruleId":"{{id}}","processName":"chrome","period":"Monthly",
             "periodStart":"{{monthStart:yyyy-MM-dd}}","usedBytes":1200,"isExceeded":true,
             "usedUpAtLimitBytes":1000,"warningNotified":true,"exceededNotified":true}]}
            """);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await StartAndWaitForBootAsync(worker);
        var state = _controlPlane.QuotaTracker!.GetQuotaState(id);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(state);
        Assert.True(state.IsExceeded);
        Assert.Equal(1200, state.UsedBytes);
    }

    [Fact]
    public async Task LockedQuotasFile_RetriesSharingViolation_AndKeepsWhatTheQuotaHadUsed()
    {
        // A quotas.json that didn't load is written over at the next save, and the quota starts over.
        Directory.CreateDirectory(_dataDir);
        var id = Guid.NewGuid();
        var monthStart = new DateOnly(DateTime.Now.Year, DateTime.Now.Month, 1);
        File.WriteAllText(RulesPath, $$"""
            {"version":1,"rules":[{"id":"{{id}}","processName":"chrome",
             "quota":{"limitBytes":1000,"period":"Monthly","onExceeded":"Block"} }]}
            """);
        File.WriteAllText(QuotasPath, $$"""
            {"version":1,"quotas":[{"ruleId":"{{id}}","processName":"chrome","period":"Monthly",
             "periodStart":"{{monthStart:yyyy-MM-dd}}","usedBytes":1200,"isExceeded":true,
             "usedUpAtLimitBytes":1000,"warningNotified":true,"exceededNotified":true}]}
            """);
        using var lockStream = new FileStream(QuotasPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        int sleeps = 0;
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        worker.RetrySleep = _ =>
        {
            sleeps++;
            if (sleeps == 2)
                lockStream.Dispose();
        };

        await StartAndWaitForBootAsync(worker);
        var state = _controlPlane.QuotaTracker!.GetQuotaState(id);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(2, sleeps);
        Assert.NotNull(state);
        Assert.True(state.IsExceeded);
        Assert.Equal(1200, state.UsedBytes);
    }

    [Fact]
    public async Task Stop_WritesTheLastTrafficToTheHistory()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        // Long before the history's first 10 second write, so only the stop can record it.
        _monitor.RecordBytes(1, "chrome", 4321, false);

        await worker.StopAsync(CancellationToken.None);

        using var stats = new TrafficStatsDb(Path.Combine(_dataDir, "traffic.db"));
        var hour = Assert.Single(stats.GetHourlyStats("chrome", 1));
        Assert.Equal(4321, hour.BytesReceived);
    }

    [Fact]
    public async Task MaintenanceLoop_KeepsTickingAfterATickThrows()
    {
        // A throw used to end the loop for the rest of the session, quota checks included.
        int runs = 0;
        var thirdRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var loop = PeriodicMaintenanceRunner.RunPeriodicAsync(TimeSpan.FromMilliseconds(10), () =>
        {
            if (Interlocked.Increment(ref runs) >= 3)
                thirdRun.TrySetResult();
            throw new InvalidOperationException("a tick that throws");
        }, NullLogger.Instance, stop.Token);

        await thirdRun.Task.WaitAsync(Timeout);
        await stop.CancelAsync();
        await loop.WaitAsync(Timeout);

        Assert.True(runs >= 3);
        Assert.True(loop.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Stop_SavesWhatEachQuotaHasUsed()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1_000_000, OnExceeded = QuotaAction.Block }
        };
        _rules.AddRule(rule);
        _monitor.RecordBytes(1, "chrome", 4321, false);

        await worker.StopAsync(CancellationToken.None);

        using var saved = JsonDocument.Parse(File.ReadAllText(QuotasPath));
        var quota = saved.RootElement.GetProperty("quotas").EnumerateArray().Single();
        Assert.Equal(rule.Id, quota.GetProperty("ruleId").GetGuid());
        Assert.Equal(4321, quota.GetProperty("usedBytes").GetInt64());
    }

    [Fact]
    public async Task AQuotaThatRunsOut_IsSavedRightAway()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        _rules.AddRule(rule);
        _monitor.RecordBytes(1, "chrome", 1500, false);

        // The rule edit saved it a moment ago, and a quota still counting waits a minute between saves.
        bool savedUsedUp = false;
        var deadline = DateTime.UtcNow + Timeout;
        while (!savedUsedUp && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            savedUsedUp = File.Exists(QuotasPath) && File.ReadAllText(QuotasPath).Contains("\"isExceeded\": true");
        }
        await worker.StopAsync(CancellationToken.None);

        Assert.True(savedUsedUp);
    }

    [Fact]
    public async Task RulesThatDidntLoad_LeaveTheSavedQuotasForWhenTheyDo()
    {
        Directory.CreateDirectory(_dataDir);
        var id = Guid.NewGuid();
        var monthStart = new DateOnly(DateTime.Now.Year, DateTime.Now.Month, 1);
        File.WriteAllText(RulesPath, "{\"version\":1,\"rules\":[");
        File.WriteAllText(QuotasPath, $$"""
            {"version":1,"quotas":[{"ruleId":"{{id}}","processName":"chrome","period":"Monthly",
             "periodStart":"{{monthStart:yyyy-MM-dd}}","usedBytes":1200,"isExceeded":true,
             "usedUpAtLimitBytes":1000,"warningNotified":true,"exceededNotified":true}]}
            """);
        using (var worker = CreateWorker(new FakeInterceptor(), isAdmin: true))
        {
            await StartAndWaitForBootAsync(worker);
            await worker.StopAsync(CancellationToken.None);
        }

        File.WriteAllText(RulesPath, $$"""
            {"version":1,"rules":[{"id":"{{id}}","processName":"chrome",
             "quota":{"limitBytes":1000,"period":"Monthly","onExceeded":"Block"} }]}
            """);
        using var restarted = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(restarted);
        var state = _controlPlane.QuotaTracker!.GetQuotaState(id);
        await restarted.StopAsync(CancellationToken.None);

        Assert.NotNull(state);
        Assert.True(state.IsExceeded);
        Assert.Equal(1200, state.UsedBytes);
    }

    [Fact]
    public async Task ARuleEditThatMovesAQuotaToAnotherPeriod_IsSavedRightAway()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1_000_000, Period = QuotaPeriod.Daily, OnExceeded = QuotaAction.Block }
        };
        _rules.AddRule(rule);
        var weekly = rule.Clone();
        weekly.Quota!.Period = QuotaPeriod.Weekly;

        _rules.UpdateRule(weekly);
        var saved = File.ReadAllText(QuotasPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"period\": \"Weekly\"", saved);
    }

    [Fact]
    public async Task ANewResetDay_CountsFromTheHistory_AndIsSavedRightAway()
    {
        // The cap has counted since a day that comes round tomorrow, so moving it to today's leaves
        // only what the history has from midnight on: the 600 bytes used since the service started.
        Directory.CreateDirectory(_dataDir);
        var id = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.Now);
        int tomorrow = today.AddDays(1).Day;
        var began = QuotaConfig.PeriodStartOn(QuotaPeriod.Monthly, tomorrow, today);
        File.WriteAllText(RulesPath, $$"""
            {"version":1,"rules":[{"id":"{{id}}","processName":"chrome",
             "quota":{"limitBytes":1000000,"period":"Monthly","resetDay":{{tomorrow}},"onExceeded":"Block"} }]}
            """);
        File.WriteAllText(QuotasPath, $$"""
            {"version":1,"quotas":[{"ruleId":"{{id}}","processName":"chrome","period":"Monthly",
             "periodStart":"{{began:yyyy-MM-dd}}","resetDay":{{tomorrow}},"usedBytes":5000}]}
            """);
        var statistics = Path.Combine(_dataDir, "traffic.db");
        using (new TrafficStatsDb(statistics)) { }
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={statistics};Pooling=False"))
        {
            raw.Open();
            using var insert = raw.CreateCommand();
            insert.CommandText = "INSERT INTO traffic_hourly (process_name, hour_utc, bytes_received, bytes_sent) VALUES ('chrome', @hour, 5000, 0);";
            insert.Parameters.AddWithValue("@hour", DateTime.UtcNow.AddDays(-3).ToString("yyyy-MM-dd'T'HH", System.Globalization.CultureInfo.InvariantCulture));
            insert.ExecuteNonQuery();
        }
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        _monitor.RecordBytes(1, "chrome", 600, false);
        _controlPlane.QuotaTracker!.Update();
        Assert.Equal(5600, _controlPlane.QuotaTracker.GetQuotaState(id)!.UsedBytes);

        var moved = _rules.GetRule(id)!;
        moved.Quota!.ResetDay = today.Day;
        _rules.UpdateRule(moved);
        var state = _controlPlane.QuotaTracker.GetQuotaState(id);
        var saved = File.ReadAllText(QuotasPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(600, state!.UsedBytes);
        Assert.Contains($"\"resetDay\": {today.Day}", saved);
        Assert.Contains($"\"periodStart\": \"{today:yyyy-MM-dd}\"", saved);
    }

    [Fact]
    public async Task AQuotaThatRunsOutAtAServiceChange_IsSavedRightAway()
    {
        var hosts = new FakeServiceHosts();
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true, hosts);
        await StartAndWaitForBootAsync(worker);
        _rules.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        });
        _monitor.RecordBytes(1, "chrome", 1500, false);

        hosts.Refresh();
        var saved = File.ReadAllText(QuotasPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"isExceeded\": true", saved);
    }

    [Fact]
    public async Task AQuotaSaveThatFailed_IsTriedAgainAtTheNextCheck()
    {
        var hosts = new FakeServiceHosts();
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true, hosts);
        await StartAndWaitForBootAsync(worker);
        _rules.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        });
        _monitor.RecordBytes(1, "chrome", 1500, false);
        // Something holds the temp file's name, so the save when the quota runs out fails.
        Directory.CreateDirectory(QuotasPath + ".tmp");
        hosts.Refresh();
        Directory.Delete(QuotasPath + ".tmp");

        hosts.Refresh();
        var saved = File.ReadAllText(QuotasPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"isExceeded\": true", saved);
    }

    [Fact]
    public async Task AQuotaFileThatCantBeRead_CountsQuotasFromNow_AndSaysSo()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(QuotasPath, "{\"quotas\":[{\"ruleId\":");
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await StartAndWaitForBootAsync(worker);
        var rule = new BandwidthRule { ProcessName = "chrome", Quota = new QuotaConfig { LimitBytes = 1000 } };
        _rules.AddRule(rule);
        var state = _controlPlane.QuotaTracker!.GetQuotaState(rule.Id);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(0, state!.UsedBytes);
        Assert.Contains("quotas had used", File.ReadAllText(Path.Combine(_dataDir, "last-error.txt")));
    }

    [Fact]
    public async Task WhatARuleMatched_CarriesOnAfterARestart_AndIsListedWithTheRule()
    {
        Directory.CreateDirectory(_dataDir);
        var (matched, never) = (Guid.NewGuid(), Guid.NewGuid());
        File.WriteAllText(RulesPath, $$"""
            {"version":1,"rules":[{"id":"{{matched}}","processName":"chrome","action":"Block"},{"id":"{{never}}","processName":"steam","action":"Block"}]}
            """);
        var path = Path.Combine(_dataDir, "rule-matches.json");
        File.WriteAllText(path, $$"""[{"ruleId":"{{matched}}","connections":41,"lastUtc":"2026-12-24T08:00:00Z"}]""");
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await StartAndWaitForBootAsync(worker);
        var listed = await CreatePipe().ProcessCommandAsync("RULES", string.Empty, CancellationToken.None);
        _rules.CountMatch(matched);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("\"matchedConnections\":41,\"lastMatchedAt\":\"2026-12-24T08:00:00Z\"", listed);
        Assert.Contains("\"matchedConnections\":0,\"lastMatchedAt\":null", listed);
        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        var kept = Assert.Single(saved.RootElement.EnumerateArray());
        Assert.Equal(matched, kept.GetProperty("ruleId").GetGuid());
        Assert.Equal(42, kept.GetProperty("connections").GetInt64());
        Assert.DoesNotContain("matchedConnections", File.ReadAllText(RulesPath));
    }

    [Fact]
    public async Task StopWhileTheEngineIsStillStarting_IsNotAnEngineError()
    {
        var interceptor = new FakeInterceptor { StartWaitsForStop = true };
        using var worker = CreateWorker(interceptor, isAdmin: true);

        await worker.StartAsync(CancellationToken.None);
        await interceptor.Started.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);
        var status = _controlPlane.GetDiagnostics();

        Assert.Null(status.EngineError);
        Assert.False(File.Exists(Path.Combine(_dataDir, "last-error.txt")));
    }

    [Fact]
    public async Task ActiveRuleCount_LeavesOutRulesThatAreOffOrOutOfTheirTime()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        _rules.AddRule(new BandwidthRule { ProcessName = "steam.exe", DownloadBytesPerSecond = 1024 });
        _rules.AddRule(new BandwidthRule { ProcessName = "chrome.exe", DownloadBytesPerSecond = 1024, Enabled = false });
        _rules.AddRule(new BandwidthRule
        {
            ProcessName = "onedrive.exe",
            DownloadBytesPerSecond = 1024,
            ActiveUntil = DateTime.UtcNow.AddHours(-1)
        });
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, status.ActiveRules);
    }

    [Fact]
    public async Task Status_SaysWhichVersionTheServiceRuns()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        // Every assembly takes its version from Directory.Build.props.
        Assert.Equal(typeof(DiagnosticInfo).Assembly.GetName().Version!.ToString(3), status.ServiceVersion);
    }

    [Fact]
    public async Task AServiceStop_UnloadsTheDriverTheEngineHadOpen()
    {
        // People stop the service before a game that won't run while WinDivert is loaded.
        _driver.Then(DriverServiceState.Running, DriverServiceState.Stopped);
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, _driver.StopRequests);
    }

    [Fact]
    public async Task AServiceStop_AfterALoopGaveUp_StillUnloadsTheDriver()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.Stopped);
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        // The engine no longer runs, and its handles stay open until the stop closes them.
        interceptor.DriverOpen = true;
        interceptor.IsRunning = false;

        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, _driver.StopRequests);
    }

    [Fact]
    public async Task AServiceStop_LeavesTheDriverLoaded_WhileAnotherProgramHasItOpen()
    {
        // The stop would stay pending and refuse every new open, the next start's too, until it closes.
        _driver.Then(DriverServiceState.Running, DriverServiceState.Stopped);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        _programsUsingWinDivert = ["netdump.exe"];

        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(0, _driver.StopRequests);
    }

    [Fact]
    public async Task Pause_StopsTheEngineAndUnloadsTheDriver_AndResumeStartsItAgain()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.Stopped);
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        var paused = await _controlPlane.PauseHandler!(false, CancellationToken.None);
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(paused.Paused);
        Assert.False(paused.Running);
        Assert.False(paused.StayPaused);
        Assert.Null(paused.EngineError);
        Assert.Null(paused.DriverLoadedReason);
        Assert.Equal(1, _driver.StopRequests);
        Assert.False(File.Exists(StayPausedPath));
        Assert.True(resumed.Running);
        Assert.False(resumed.Paused);
        Assert.Equal(2, interceptor.StartCount);
    }

    [Fact]
    public async Task Pause_DriverHeldByAnotherProgram_StaysPausedAndSaysWhyUntilItUnloads()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        var paused = await _controlPlane.PauseHandler!(false, CancellationToken.None);
        var stillHeld = _controlPlane.GetDiagnostics();
        _driver.Then(DriverServiceState.Stopped);
        var released = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(paused.Paused);
        Assert.Contains("wireguard.exe", paused.DriverLoadedReason);
        Assert.NotNull(stillHeld.DriverLoadedReason);
        Assert.True(released.Paused);
        Assert.Null(released.DriverLoadedReason);
        Assert.Null(released.EngineError);
    }

    [Fact]
    public async Task StayPaused_KeepsTheEngineStoppedAfterARestart_UntilResumed()
    {
        var first = new FakeInterceptor();
        using (var worker = CreateWorker(first, isAdmin: true))
        {
            await StartAndWaitForBootAsync(worker);
            var paused = await _controlPlane.PauseHandler!(true, CancellationToken.None);
            await worker.StopAsync(CancellationToken.None);
            Assert.True(paused.StayPaused);
        }
        bool keptAcrossTheRestart = File.Exists(StayPausedPath);

        var second = new FakeInterceptor();
        using var restarted = CreateWorker(second, isAdmin: true);
        await StartAndWaitForBootAsync(restarted);
        var afterRestart = _controlPlane.GetDiagnostics();
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await restarted.StopAsync(CancellationToken.None);

        Assert.True(keptAcrossTheRestart);
        Assert.True(afterRestart.Paused);
        Assert.True(afterRestart.StayPaused);
        Assert.False(afterRestart.Running);
        Assert.Null(afterRestart.EngineError);
        Assert.True(resumed.Running);
        Assert.Equal(1, second.StartCount);
        Assert.False(File.Exists(StayPausedPath));
    }

    [Fact]
    public async Task PauseNotKept_EngineStartsAgainAfterARestart()
    {
        using (var worker = CreateWorker(new FakeInterceptor(), isAdmin: true))
        {
            await StartAndWaitForBootAsync(worker);
            await _controlPlane.PauseHandler!(true, CancellationToken.None);
            // Pausing again without asking to stay paused takes the earlier choice back.
            await _controlPlane.PauseHandler!(false, CancellationToken.None);
            await worker.StopAsync(CancellationToken.None);
        }

        var second = new FakeInterceptor();
        using var restarted = CreateWorker(second, isAdmin: true);
        await StartAndWaitForBootAsync(restarted);
        var status = _controlPlane.GetDiagnostics();
        await restarted.StopAsync(CancellationToken.None);

        Assert.True(status.Running);
        Assert.False(status.Paused);
        Assert.Equal(1, second.StartCount);
    }

    [Fact]
    public async Task Resume_RetriesAnEngineThatFailedToStart()
    {
        var interceptor = new FakeInterceptor(new WinDivertOpenException(
            WinDivert.Layer.Flow, WinDivert.Flag.Sniff, 433, "A device which does not exist was specified."));
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var failed = _controlPlane.GetDiagnostics();
        var statsBeforeResume = _controlPlane.StatsProvider;

        interceptor.StartFailure = null;
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        var statsAfterResume = _controlPlane.StatsProvider;
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains(WinDivertOpenException.DescribeError(433), failed.EngineError);
        Assert.True(resumed.Running);
        Assert.Null(resumed.EngineError);
        Assert.Null(statsBeforeResume);
        Assert.NotNull(statsAfterResume);
    }

    [Fact]
    public async Task Resume_WhileAnotherProgramStillHoldsTheDriver_StaysPausedAndSaysWhy()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        await _controlPlane.PauseHandler!(true, CancellationToken.None);
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.Paused);
        Assert.True(resumed.StayPaused);
        Assert.False(resumed.Running);
        Assert.Contains("wireguard.exe", resumed.EngineError);
        Assert.Contains("wireguard.exe", resumed.DriverLoadedReason);
        Assert.True(File.Exists(StayPausedPath));
        // Opening while the stop is pending only waits out the preflight, then fails with 433.
        Assert.Equal(1, interceptor.StartCount);
    }

    [Fact]
    public async Task Resume_ThatFailsToStart_StaysPausedAndKeepsStayPaused()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(true, CancellationToken.None);

        interceptor.StartFailure = new WinDivertOpenException(
            WinDivert.Layer.Flow, WinDivert.Flag.Sniff, 433, "A device which does not exist was specified.");
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.Paused);
        Assert.True(resumed.StayPaused);
        Assert.False(resumed.Running);
        Assert.Contains(WinDivertOpenException.DescribeError(433), resumed.EngineError);
        Assert.True(File.Exists(StayPausedPath));
    }

    [Fact]
    public async Task RestartIntoStayPaused_WithTheDriverStillHeld_SaysWhy()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(StayPausedPath, "");
        _driver.Then(DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);

        await StartAndWaitForBootAsync(worker);
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(status.Paused);
        Assert.Contains("wireguard.exe", status.DriverLoadedReason);
    }

    [Fact]
    public async Task WhilePaused_AnotherProgramLoadingTheDriver_ShowsInTheStatus()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var paused = await _controlPlane.PauseHandler!(false, CancellationToken.None);

        _programsUsingWinDivert = ["wireguard.exe"];
        _driver.Then(DriverServiceState.Running);
        var loadedAgain = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(paused.DriverLoadedReason);
        Assert.Contains("wireguard.exe", loadedAgain.DriverLoadedReason);
    }

    [Fact]
    public async Task StatusRead_WhileAPauseIsUnloadingTheDriver_NeverSaysItIsUnloaded()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        var readsDuringUnload = new List<string?>();
        _duringUnloadWait = () => readsDuringUnload.Add(_controlPlane.GetDiagnostics().DriverLoadedReason);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        // The first pause has no reason yet; the second already knows one.
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(readsDuringUnload);
        Assert.All(readsDuringUnload, Assert.NotNull);
    }

    [Fact]
    public async Task ResumeBeforeTheBootStart_StartsTheEngineOnce()
    {
        // The REST API answers before the boot start runs. A resume that gets in first used to
        // be followed by a second start and a second set of background timers.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);

        var resumed = await ResumeBeforeTheBootStartAsync(worker);
        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.Running);
        Assert.True(status.Running);
        Assert.Equal(1, interceptor.StartCount);
    }

    [Fact]
    public async Task ResumeBeforeTheBootStart_WithAStayPausedMarkerThatWontGo_KeepsRunning()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(StayPausedPath, "");
        using var markerInUse = new FileStream(StayPausedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        // Loaded, so an unload the boot start shouldn't do would show up as a stop request.
        _driver.Then(DriverServiceState.Running);
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);

        await ResumeBeforeTheBootStartAsync(worker);
        var status = _controlPlane.GetDiagnostics();
        // Counted before the service stop, which unloads the driver of an engine that's running.
        int stopsByTheBootStart = _driver.StopRequests;
        await worker.StopAsync(CancellationToken.None);

        Assert.True(status.Running);
        Assert.False(status.Paused);
        Assert.True(status.StayPaused);
        Assert.Equal(1, interceptor.StartCount);
        Assert.Equal(0, stopsByTheBootStart);
    }

    [Fact]
    public async Task Resume_ThatCantRemoveTheStayPausedMarker_SaysItComesUpPausedAfterARestart()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(true, CancellationToken.None);

        DiagnosticInfo resumed;
        using (new FileStream(StayPausedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.Running);
        Assert.False(resumed.Paused);
        Assert.True(resumed.StayPaused);
    }

    [Fact]
    public async Task StayPausedMarker_ThatWouldntGoAtResume_GoesAtALaterStatusRead()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        worker.StayPausedRetryEvery = TimeSpan.Zero;
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(true, CancellationToken.None);

        DiagnosticInfo resumed;
        using (new FileStream(StayPausedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        var later = _controlPlane.GetDiagnostics();
        bool markerLeft = File.Exists(StayPausedPath);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.StayPaused);
        Assert.True(later.Running);
        Assert.False(later.StayPaused);
        Assert.False(markerLeft);
    }

    [Fact]
    public async Task StayPausedMarker_ThatWontGo_IsTriedAgainAtMostOncePerInterval()
    {
        // The app reads the status every second. A marker that never goes used to log a warning each time.
        var warnings = new WarningCounter("stays paused at");
        using var worker = CreateWorker(new FakeInterceptor(), () => true, logger: warnings);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(true, CancellationToken.None);

        int afterResume;
        var reads = new List<DiagnosticInfo>();
        using (new FileStream(StayPausedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _controlPlane.ResumeHandler!(CancellationToken.None);
            afterResume = warnings.Count;
            for (int i = 0; i < 10; i++)
                reads.Add(_controlPlane.GetDiagnostics());
        }
        int afterReads = warnings.Count;
        await worker.StopAsync(CancellationToken.None);

        Assert.True(afterResume >= 1);
        Assert.Equal(afterResume, afterReads);
        Assert.All(reads, read => Assert.True(read.StayPaused));
    }

    [Fact]
    public async Task Resume_ThatFailsAfterLoadingTheDriver_UnloadsItAgain()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);

        // The flow handle opened, which loads the driver, then the network handle failed.
        interceptor.WhenStarting = () => _driver.Then(DriverServiceState.Running, DriverServiceState.Stopped);
        interceptor.StartFailure = new WinDivertOpenException(
            WinDivert.Layer.Network, WinDivert.Flag.Sniff, 87, "The parameter is incorrect.");
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.Paused);
        Assert.False(resumed.Running);
        Assert.Null(resumed.DriverLoadedReason);
        Assert.Equal(1, _driver.StopRequests);
    }

    [Fact]
    public async Task RefusedResume_ItsErrorGoesOnceTheDriverUnloads()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);

        var refused = await _controlPlane.ResumeHandler!(CancellationToken.None);
        _driver.Then(DriverServiceState.Stopped);
        var released = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("wireguard.exe", refused.EngineError);
        Assert.True(released.Paused);
        Assert.Null(released.DriverLoadedReason);
        Assert.Null(released.EngineError);
    }

    [Fact]
    public async Task RefusedResume_GoesOnceTheProgramItNamedCloses_EvenIfItOpensTheDriverAgain()
    {
        var started = new DateTime(2026, 12, 18, 14, 0, 0, DateTimeKind.Utc);
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _holders = [new DriverHolder(4242, started, "wireguard.exe")];
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);

        var refused = await _controlPlane.ResumeHandler!(CancellationToken.None);
        var whileItRuns = _controlPlane.GetDiagnostics();
        // WireGuard closes and starts again between two status reads, so the driver never
        // unloads. The program holding it now is a new process by the same name.
        _closedHolders.Add(4242);
        _holders = [new DriverHolder(5150, started.AddMinutes(1), "wireguard.exe")];
        var afterItCloses = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("wireguard.exe", refused.EngineError);
        Assert.Equal(refused.EngineError, whileItRuns.EngineError);
        Assert.True(afterItCloses.Paused);
        Assert.Null(afterItCloses.EngineError);
        Assert.Contains("wireguard.exe", afterItCloses.DriverLoadedReason);
    }

    [Fact]
    public async Task StatusRead_WhileAPauseClosesOurOwnHandles_SaysUnloadingWithoutBlamingAnotherProgram()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.Running, DriverServiceState.Stopped);
        _programsUsingWinDivert = ["wireguard.exe"];
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        DiagnosticInfo? duringStop = null;
        interceptor.WhenStopping = () => duringStop ??= _controlPlane.GetDiagnostics();

        var paused = await _controlPlane.PauseHandler!(false, CancellationToken.None);
        interceptor.WhenStopping = null;
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(duringStop);
        Assert.True(duringStop.Paused);
        Assert.Equal(EngineWorker.UnloadingReason, duringStop.DriverLoadedReason);
        Assert.Null(paused.DriverLoadedReason);
    }

    [Fact]
    public async Task StatusRead_ThatAPauseOvertakes_IsNotAnEngineError()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        // The read has seen "not paused" already. The whole pause runs before it reads "not running".
        interceptor.WhenRunningRead = () =>
            Task.Run(() => _controlPlane.PauseHandler!(false, CancellationToken.None)).GetAwaiter().GetResult();

        var status = _controlPlane.GetDiagnostics();
        var after = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.False(status.Running);
        Assert.Null(status.EngineError);
        // Not paused, not running and no error is what the app shows as Failed to start.
        Assert.True(status.Paused);
        Assert.True(after.Paused);
    }

    [Fact]
    public async Task StatusRead_ThatAResumeOvertakes_KeepsSayingTheDriverIsLoading()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        using var starting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        interceptor.WhenStarting = () => { starting.Set(); release.Wait(Timeout); };
        Task<DiagnosticInfo>? resuming = null;
        // The read has decided to recheck the driver. The resume marks it as loading first, and
        // the recheck used to see it still unloaded and clear that.
        worker.WhenRecheckingDriver = () =>
        {
            resuming = Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None));
            starting.Wait(Timeout);
        };

        _controlPlane.GetDiagnostics();
        var whileLoading = _controlPlane.GetDiagnostics();
        release.Set();
        var resumed = await resuming!.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(whileLoading.Paused);
        Assert.Equal(EngineWorker.LoadingReason, whileLoading.DriverLoadedReason);
        Assert.True(resumed.Running);
    }

    [Fact]
    public async Task FailedResume_SaysUnloadingWhileItUnloadsTheDriverAgain()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        interceptor.WhenStarting = () =>
            _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending, DriverServiceState.Stopped);
        interceptor.StartFailure = new WinDivertOpenException(
            WinDivert.Layer.Network, WinDivert.Flag.Sniff, 87, "The parameter is incorrect.");
        DiagnosticInfo? duringUnload = null;
        _duringUnloadWait = () => duringUnload ??= _controlPlane.GetDiagnostics();

        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(duringUnload);
        Assert.Equal(EngineWorker.UnloadingReason, duringUnload.DriverLoadedReason);
        Assert.True(resumed.Paused);
        Assert.Null(resumed.DriverLoadedReason);
    }

    [Fact]
    public async Task Resume_CutShortByAServiceStop_LeavesTheDriverAlone()
    {
        // An unload there would be cancelled by the same stop and only slow it down.
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(StayPausedPath, "");
        var interceptor = new FakeInterceptor { StartWaitsForStop = true };
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        interceptor.WhenStarting = () => _driver.Then(DriverServiceState.Running);

        var resuming = _controlPlane.ResumeHandler!(CancellationToken.None);
        await interceptor.Started.Task.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);
        var resumed = await resuming.WaitAsync(Timeout);

        Assert.True(resumed.Paused);
        Assert.Equal(0, _driver.StopRequests);
    }

    [Fact]
    public async Task RefusedResume_AsTheDriverUnloads_LeavesNoErrorBehind()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        // The other program lets go while the resume lists it, and a poll sees that before the
        // refusal is written.
        _whenListingPrograms = () =>
        {
            _whenListingPrograms = null;
            _driver.Then(DriverServiceState.Stopped);
            _controlPlane.GetDiagnostics();
        };

        var refused = await _controlPlane.ResumeHandler!(CancellationToken.None);
        var after = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(after.Paused);
        Assert.Null(after.EngineError);
        Assert.Null(after.DriverLoadedReason);
        Assert.Null(refused.EngineError);
    }

    [Fact]
    public async Task StatusRead_WhileAResumeLoadsTheDriver_NeverSaysItIsUnloaded()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        DiagnosticInfo? duringStart = null;
        interceptor.WhenStarting = () => duringStart ??= _controlPlane.GetDiagnostics();

        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(duringStart);
        Assert.True(duringStart.Paused);
        Assert.Equal(EngineWorker.LoadingReason, duringStart.DriverLoadedReason);
        Assert.Null(duringStart.EngineError);
        Assert.True(resumed.Running);
    }

    [Fact]
    public async Task Resume_AfterTheProgramHoldingTheDriverCloses_SaysLoadingNotItsName()
    {
        _driver.Then(DriverServiceState.Running, DriverServiceState.StopPending);
        _programsUsingWinDivert = ["wireguard.exe"];
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var paused = await _controlPlane.PauseHandler!(false, CancellationToken.None);
        // The user closes wireguard, as the balloon said, and resumes before a poll sees it.
        _driver.Then(DriverServiceState.Stopped);
        _programsUsingWinDivert = [];
        DiagnosticInfo? duringStart = null;
        interceptor.WhenStarting = () => duringStart ??= _controlPlane.GetDiagnostics();

        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("wireguard.exe", paused.DriverLoadedReason);
        Assert.NotNull(duringStart);
        Assert.Equal(EngineWorker.LoadingReason, duringStart.DriverLoadedReason);
        Assert.True(resumed.Running);
    }

    [Fact]
    public async Task StatusRead_ThatAResumeFinishesUnder_BlamesNoOtherProgram()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        // Our own start loads the driver, and no other program has it.
        interceptor.WhenStarting = () => _driver.Then(DriverServiceState.Running);
        worker.WhenRecheckingDriver = () =>
            Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();

        var racing = _controlPlane.GetDiagnostics();
        _driver.Then(DriverServiceState.StopPending, DriverServiceState.Stopped);
        DiagnosticInfo? duringNextPause = null;
        _duringUnloadWait = () => duringNextPause ??= _controlPlane.GetDiagnostics();
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(racing.DriverLoadedReason);
        Assert.NotNull(duringNextPause);
        Assert.Equal(EngineWorker.UnloadingReason, duringNextPause.DriverLoadedReason);
    }

    [Fact]
    public async Task StatusRead_ThatAResumeFinishesUnder_SaysRunningNotPaused()
    {
        // The read saw the pause, a whole resume finished while it rechecked the driver, and it
        // reported the engine running and paused at once.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        interceptor.WhenStarting = () => _driver.Then(DriverServiceState.Running);
        worker.WhenRecheckingDriver = () =>
            Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();

        var racing = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(racing.Running);
        Assert.False(racing.Paused);
        Assert.Null(racing.DriverLoadedReason);
    }

    [Fact]
    public async Task StatusRead_WhileRetryingAnEngineThatStopped_StillSaysWhy()
    {
        // The retry cleared the reason before it started, so a read meanwhile was a failure
        // with no reason.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        interceptor.IsRunning = false;
        DiagnosticInfo? duringStart = null;
        interceptor.WhenStarting = () => duringStart ??= _controlPlane.GetDiagnostics();

        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(duringStart);
        Assert.False(duringStart.Running);
        Assert.False(duringStart.Paused);
        Assert.Contains("stopped after repeated errors", duringStart.EngineError);
        Assert.True(resumed.Running);
        Assert.Null(resumed.EngineError);
    }

    [Fact]
    public async Task StatusRead_WhileRetryingAFailedStart_StillSaysWhy()
    {
        var interceptor = new FakeInterceptor(new WinDivertOpenException(
            WinDivert.Layer.Flow, WinDivert.Flag.Sniff, 433, "A device which does not exist was specified."));
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        interceptor.StartFailure = null;
        DiagnosticInfo? duringStart = null;
        interceptor.WhenStarting = () => duringStart ??= _controlPlane.GetDiagnostics();

        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(duringStart);
        Assert.False(duringStart.Running);
        Assert.Contains(WinDivertOpenException.DescribeError(433), duringStart.EngineError);
        Assert.True(resumed.Running);
        Assert.Null(resumed.EngineError);
    }

    [Fact]
    public async Task StatusRead_ThatAWholePauseAndResumeOvertake_SaysRunning()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        // The read sees the engine stopped by a pause, then the pause and a resume both finish
        // before it looks at the pause flag.
        interceptor.WhenRunningRead = () =>
        {
            Task.Run(() => _controlPlane.PauseHandler!(false, CancellationToken.None)).GetAwaiter().GetResult();
            interceptor.AfterRunningRead = () =>
                Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();
        };

        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(status.Running);
        Assert.False(status.Paused);
        Assert.Null(status.EngineError);
    }

    [Fact]
    public async Task StatusRead_ThatAResumeOvertakes_DoesntKeepTheErrorItCleared()
    {
        // The read looked again at running and paused after a resume overtook it, but kept the
        // error it read before, so a working engine came back with the last failed start's reason.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        interceptor.IsRunning = false;
        interceptor.WhenRunningRead = () =>
        {
            interceptor.StartFailure = new WinDivertOpenException(
                WinDivert.Layer.Network, WinDivert.Flag.Sniff, 87, "The parameter is incorrect.");
            Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();
            interceptor.StartFailure = null;
            interceptor.WhenRunningRead = () =>
                Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();
        };

        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(status.Running);
        Assert.False(status.Paused);
        Assert.Null(status.EngineError);
    }

    [Fact]
    public async Task StatusRead_ThatARetryFinishesDuringItsSecondLook_SaysRunning()
    {
        // The second look read "not running", then the retry started the engine and cleared its
        // reason before the look reached the pause flag and the reason: a failure with no reason.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        interceptor.IsRunning = false;
        interceptor.WhenRunningRead = () =>
        {
            interceptor.StartFailure = new WinDivertOpenException(
                WinDivert.Layer.Network, WinDivert.Flag.Sniff, 87, "The parameter is incorrect.");
            Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();
            interceptor.StartFailure = null;
            interceptor.WhenRunningRead = () => interceptor.AfterRunningRead = () =>
                Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None)).GetAwaiter().GetResult();
        };

        var status = _controlPlane.GetDiagnostics();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(status.Running);
        Assert.False(status.Paused);
        Assert.Null(status.EngineError);
    }

    [Fact]
    public async Task StatusRead_WhileARetryStoresItsReason_StillSaysWhy()
    {
        // The retry marked itself in progress before it stored the reason, so a read between
        // the two had neither a settled state to add the reason to nor a reason to show.
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        interceptor.IsRunning = false;
        var reasonLock = typeof(EngineWorker)
            .GetField("_driverReasonLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(worker)!;
        using var pastItsCheck = new ManualResetEventSlim();
        DiagnosticInfo during;
        Task<DiagnosticInfo> retry;

        Monitor.Enter(reasonLock);
        try
        {
            interceptor.AfterRunningRead = pastItsCheck.Set;
            retry = Task.Run(() => _controlPlane.ResumeHandler!(CancellationToken.None));
            Assert.True(pastItsCheck.Wait(Timeout));
            // Long enough to reach the lock this test holds. It never gets past it.
            Thread.Sleep(200);
            during = _controlPlane.GetDiagnostics();
        }
        finally
        {
            Monitor.Exit(reasonLock);
        }
        var resumed = await retry.WaitAsync(Timeout);
        await worker.StopAsync(CancellationToken.None);

        Assert.False(during.Running);
        Assert.False(during.Paused);
        Assert.Contains("stopped after repeated errors", during.EngineError);
        Assert.True(resumed.Running);
    }

    [Fact]
    public async Task FailedResume_LeavesAnotherProgramsDriverLoaded()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        await _controlPlane.PauseHandler!(false, CancellationToken.None);
        int stopsAfterPause = _driver.StopRequests;

        // Another program loaded the driver while we were paused, then our start failed.
        _driver.Then(DriverServiceState.Running);
        _programsUsingWinDivert = ["wireguard.exe"];
        interceptor.StartFailure = new WinDivertOpenException(
            WinDivert.Layer.Network, WinDivert.Flag.Sniff, 87, "The parameter is incorrect.");
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(resumed.Paused);
        Assert.Equal(stopsAfterPause, _driver.StopRequests);
        Assert.Contains("wireguard.exe", resumed.DriverLoadedReason);
        Assert.NotNull(resumed.EngineError);
    }

    [Fact]
    public async Task NotAdmin_PauseAndResumeChangeNothing()
    {
        var interceptor = new FakeInterceptor();
        using var worker = CreateWorker(interceptor, isAdmin: false);
        await StartAndWaitForBootAsync(worker);

        var paused = await _controlPlane.PauseHandler!(true, CancellationToken.None);
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.False(paused.Paused);
        Assert.False(interceptor.StartCalled);
        Assert.Equal(0, _driver.StopRequests);
        Assert.False(File.Exists(StayPausedPath));
        Assert.Equal(WinDivertOpenException.DescribeError(5), resumed.EngineError);
    }

    [Fact]
    public void StartFailure_MissingDll_SaysWhatIsMissing()
    {
        var message = EngineWorker.DescribeStartFailure(new DllNotFoundException("Unable to load DLL 'WinDivert.dll'"));

        Assert.Contains("WinDivert.dll", message);
    }

    [Fact]
    public void StartFailure_UnknownException_KeepsItsMessage()
    {
        var message = EngineWorker.DescribeStartFailure(new InvalidOperationException("boom"));

        Assert.Equal("boom", message);
    }

    [Theory]
    [InlineData("2026-11-15T09:59:59.900", 350)]
    [InlineData("2026-11-15T10:00:00.000", 60_250)]
    [InlineData("2026-11-15T23:59:30.000", 30_250)]
    public void ScheduleTick_LandsJustAfterTheNextMinuteStarts(string now, int expectedMs)
    {
        // Schedules open and close on the minute, so that's when the rules get rechecked.
        var wait = EngineWorker.UntilNextMinute(DateTime.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), wait);
    }

    [Fact]
    public async Task AskMode_TurnedOn_IsOnAgainAfterARestart()
    {
        using (var first = CreateWorker(new FakeInterceptor(), () => true, askGate: new AskGate()))
        {
            await StartAndWaitForBootAsync(first);
            Assert.True(_controlPlane.AskModeHandler!(true).Enabled);
            await first.StopAsync(CancellationToken.None);
        }

        var gate = new AskGate();
        using var second = CreateWorker(new FakeInterceptor(), () => true, askGate: gate);
        await StartAndWaitForBootAsync(second);
        bool enabled = gate.Enabled;
        bool reported = _controlPlane.GetAskStatus().Enabled;
        await second.StopAsync(CancellationToken.None);

        Assert.True(enabled);
        Assert.True(reported);
    }

    [Fact]
    public async Task AskMode_WhenRulesJsonDidntLoad_StaysOffUntilARuleIsSaved()
    {
        // A copy of the bad file is kept, so changes aren't refused, but no rule names any app
        // and every one would be held.
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(RulesPath, "{ bad json");
        File.WriteAllText(AskModePath, """{"enabled":true}""");
        var gate = new AskGate();
        using var worker = CreateWorker(new FakeInterceptor(), () => true, askGate: gate);
        await StartAndWaitForBootAsync(worker);

        bool onAfterBoot = gate.Enabled;
        var changesRefused = _controlPlane.ChangesRefused;
        var refused = Assert.Throws<InvalidOperationException>(() => _controlPlane.AskModeHandler!(true));
        bool onAfterRefusal = gate.Enabled;
        // Saving a rule writes rules.json again, and then there's a rule to go by.
        _rules.AddRule(new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 131_072 });
        bool onAfterARule = _controlPlane.AskModeHandler!(true).Enabled;
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(changesRefused);
        Assert.False(onAfterBoot);
        Assert.Contains("rules.json", refused.Message);
        Assert.False(onAfterRefusal);
        Assert.True(onAfterARule);
    }

    [Fact]
    public async Task AskMode_WhenNotRunningAsAdmin_WontTurnOn()
    {
        // Every program would be held, since no rule names any of them.
        var gate = new AskGate();
        using var worker = CreateWorker(new FakeInterceptor(), () => false, askGate: gate);
        await StartAndWaitForBootAsync(worker);

        var ex = Assert.Throws<InvalidOperationException>(() => _controlPlane.AskModeHandler!(true));
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains("administrator", ex.Message);
        Assert.False(gate.Enabled);
    }

    [Fact]
    public async Task AskAnswer_Block_AddsASavedRule_AndTheProgramStopsWaiting()
    {
        var gate = new AskGate();
        using var worker = CreateWorker(new FakeInterceptor(), () => true, askGate: gate);
        await StartAndWaitForBootAsync(worker);
        _controlPlane.AskModeHandler!(true);
        gate.Check(300, "tool", @"C:\Tools\tool.exe", ProcessProtection.None, loopback: false,
            System.Net.IPAddress.Parse("93.184.216.34"), 443, "Tcp", null, () => _rules.HasRuleFor("tool", @"C:\Tools\tool.exe"));
        var prompt = Assert.Single(_controlPlane.GetAskStatus().Pending);

        var status = _controlPlane.AskAnswerHandler!(new AskAnswer { Id = prompt.Id, Choice = AskChoice.Block });
        var rule = Assert.Single(_rules.GetAllRules());
        var saved = File.ReadAllText(RulesPath);
        Assert.Throws<KeyNotFoundException>(() =>
            _controlPlane.AskAnswerHandler!(new AskAnswer { Id = prompt.Id, Choice = AskChoice.Allow }));
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(status.Pending);
        Assert.Equal(RuleAction.Block, rule.Action);
        Assert.Equal(@"C:\Tools\tool.exe", rule.ProcessPath);
        Assert.Contains("tool.exe", saved);
        Assert.Single(_rules.GetAllRules());
    }

    [Fact]
    public async Task AskAnswer_ForAWhile_TakesThePlaceOfTheOneThatRanOut()
    {
        // Allowing the same program for an hour each day left another dead rule in the list every time.
        var gate = new AskGate();
        using var worker = CreateWorker(new FakeInterceptor(), () => true, askGate: gate);
        await StartAndWaitForBootAsync(worker);
        _controlPlane.AskModeHandler!(true);
        for (int day = 0; day < 2; day++)
        {
            foreach (var rule in _rules.GetAllRules())
            {
                rule.ActiveUntil = DateTime.UtcNow.AddMinutes(-1);
                _rules.UpdateRule(rule);
            }
            gate.Check(300, "tool", @"C:\Tools\tool.exe", ProcessProtection.None, loopback: false,
                System.Net.IPAddress.Parse("93.184.216.34"), 443, "Tcp", null, () => _rules.HasRuleFor("tool", @"C:\Tools\tool.exe"));
            var prompt = Assert.Single(_controlPlane.GetAskStatus().Pending);
            _controlPlane.AskAnswerHandler!(new AskAnswer
            {
                Id = prompt.Id, Choice = AskChoice.Allow, ActiveUntil = DateTime.UtcNow.AddHours(1)
            });
        }
        await worker.StopAsync(CancellationToken.None);

        var left = Assert.Single(_rules.GetAllRules());
        Assert.False(left.IsExpired());
    }

    [Fact]
    public async Task AskAnswer_AllowOnce_AddsNoRule()
    {
        var gate = new AskGate();
        using var worker = CreateWorker(new FakeInterceptor(), () => true, askGate: gate);
        await StartAndWaitForBootAsync(worker);
        _controlPlane.AskModeHandler!(true);
        gate.Check(300, "tool", null, ProcessProtection.None, loopback: false,
            System.Net.IPAddress.Parse("93.184.216.34"), 443, "Tcp", null, () => false);
        var prompt = Assert.Single(_controlPlane.GetAskStatus().Pending);

        _controlPlane.AskAnswerHandler!(new AskAnswer { Id = prompt.Id, Choice = AskChoice.AllowOnce });
        var verdict = gate.Check(300, "tool", null, ProcessProtection.None, loopback: false,
            System.Net.IPAddress.Parse("93.184.216.34"), 443, "Tcp", null, () => false);
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(_rules.GetAllRules());
        Assert.Equal(AskGate.Verdict.Pass, verdict);
    }

    [Fact]
    public async Task AskAnswer_TwoAnswersAtOnce_AddOneRule()
    {
        var gate = new AskGate();
        using var worker = CreateWorker(new FakeInterceptor(), () => true, askGate: gate);
        await StartAndWaitForBootAsync(worker);
        _controlPlane.AskModeHandler!(true);
        gate.Check(300, "tool", @"C:\Tools\tool.exe", ProcessProtection.None, loopback: false,
            System.Net.IPAddress.Parse("93.184.216.34"), 443, "Tcp", null, () => false);
        var prompt = Assert.Single(_controlPlane.GetAskStatus().Pending);
        Task<AskStatus>? second = null;
        bool secondFinishedFirst = false;
        _rules.OnRulesChanged += () =>
        {
            if (second is not null)
                return;
            // Another client answers while the first answer's rule is going in. It used to find the
            // prompt still waiting and add a rule of its own.
            var answering = Task.Run(() =>
                _controlPlane.AskAnswerHandler!(new AskAnswer { Id = prompt.Id, Choice = AskChoice.Allow }));
            second = answering;
            secondFinishedFirst = SpinWait.SpinUntil(() => answering.IsCompleted, 200);
        };

        var first = _controlPlane.AskAnswerHandler!(new AskAnswer { Id = prompt.Id, Choice = AskChoice.Block });
        Assert.NotNull(second);
        Task<AskStatus> secondAnswer = second;
        await Assert.ThrowsAsync<KeyNotFoundException>(() => secondAnswer.WaitAsync(Timeout));
        var rules = _rules.GetAllRules();
        await worker.StopAsync(CancellationToken.None);

        Assert.False(secondFinishedFirst);
        Assert.Empty(first.Pending);
        Assert.Equal(RuleAction.Block, Assert.Single(rules).Action);
    }

    [Fact]
    public async Task HowLongHistoryIsKept_IsWhatItWas_UntilItsChanged_AndSurvivesARestart()
    {
        HistoryRetentionStatus untouched, changed;
        using (var first = CreateWorker(new FakeInterceptor(), isAdmin: true))
        {
            await StartAndWaitForBootAsync(first);
            untouched = _controlPlane.GetHistoryRetention();
            changed = _controlPlane.HistoryRetentionHandler!(new HistoryRetentionChange { DailyDays = HistoryRetention.Keep });
            _controlPlane.HistoryRetentionHandler!(new HistoryRetentionChange { HourlyDays = 30 });
            await first.StopAsync(CancellationToken.None);
        }

        using var second = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(second);
        var after = _controlPlane.GetHistoryRetention();
        var status = _controlPlane.GetDiagnostics();
        await second.StopAsync(CancellationToken.None);

        Assert.Equal(new HistoryRetention { HourlyDays = 90, DailyDays = 90 }, untouched.Retention);
        Assert.NotNull(untouched.NextCleanupAt);
        Assert.Equal(untouched.Retention, changed.Previous);
        Assert.Equal(new HistoryRetention { HourlyDays = 90, DailyDays = 0 }, changed.Retention);
        Assert.Equal(new HistoryRetention { HourlyDays = 30, DailyDays = 0 }, after.Retention);
        Assert.Equal((30, 0), (status.StatsHourlyRetentionDays, status.StatsRetentionDays));
    }

    [Theory]
    [InlineData("""{"hourlyDays":""")]
    [InlineData("""{"hourlyDays":30}""")]
    [InlineData("""{"hourlyDays":1,"dailyDays":1}""")]
    [InlineData("{}")]
    public async Task AHistorySettingThatCantBeRead_KeepsEverythingAndSaysWhy(string contents)
    {
        Directory.CreateDirectory(_dataDir);
        var path = Path.Combine(_dataDir, "history.json");
        File.WriteAllText(path, contents);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var kept = _controlPlane.GetHistoryRetention().Retention;
        var lastError = File.ReadAllText(Path.Combine(_dataDir, "last-error.txt"));
        _controlPlane.HistoryRetentionHandler!(new HistoryRetentionChange { HourlyDays = 30, DailyDays = 365 });
        var saved = File.ReadAllText(path);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(HistoryRetention.Longest, kept);
        Assert.Contains("how long to keep history", lastError);
        Assert.Equal(new HistoryRetentionChange { HourlyDays = 30, DailyDays = 365 }, HistoryRetentionChange.Parse(saved, out _));
    }

    // A whole-PC limit set before a reboot still holds after it.
    [Fact]
    public async Task PcLimit_IsSavedAndAppliedAgainAfterARestart()
    {
        var limit = new WholePcLimit { DownloadBytesPerSecond = 1_048_576, IncludeLan = true };
        using (var first = CreateWorker(new FakeInterceptor(), isAdmin: true))
        {
            await StartAndWaitForBootAsync(first);
            _controlPlane.PcLimitHandler!(limit);
            await first.StopAsync(CancellationToken.None);
        }

        using var second = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(second);
        var applied = _limiter.PcLimit;
        var reported = _controlPlane.GetPcLimit();
        await second.StopAsync(CancellationToken.None);

        Assert.Equal(limit, applied);
        Assert.Equal(limit, reported);
    }

    [Fact]
    public async Task PcLimit_TurnedOff_StaysOffAfterARestart()
    {
        using (var first = CreateWorker(new FakeInterceptor(), isAdmin: true))
        {
            await StartAndWaitForBootAsync(first);
            _controlPlane.PcLimitHandler!(new WholePcLimit { UploadBytesPerSecond = 65_536 });
            _controlPlane.PcLimitHandler!(new WholePcLimit { IncludeLan = true });
            await first.StopAsync(CancellationToken.None);
        }

        using var second = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(second);
        var applied = _limiter.PcLimit;
        var reported = _controlPlane.GetPcLimit();
        await second.StopAsync(CancellationToken.None);

        Assert.Null(applied);
        Assert.Equal(new WholePcLimit { IncludeLan = true }, reported);
    }

    [Theory]
    [InlineData("""{"downloadBytesPerSecond":""")]
    [InlineData("""{"downloadBytesPerSecond":-1}""")]
    // These loaded as off and said nothing.
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"download":1048576}""")]
    public async Task PcLimitFile_ThatCantBeUsed_StartsOffAndSaysWhy(string contents)
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(PcLimitPath, contents);
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var applied = _limiter.PcLimit;
        var reported = _controlPlane.GetPcLimit();
        var lastError = File.ReadAllText(Path.Combine(_dataDir, "last-error.txt"));
        await worker.StopAsync(CancellationToken.None);

        Assert.Null(applied);
        Assert.True(reported.IsOff);
        Assert.Contains("whole-PC limit", lastError);
        Assert.Equal(contents, File.ReadAllText(PcLimitPath));
    }

    [Fact]
    public async Task PcLimit_Negative_IsRefusedAndNotSaved()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        Assert.Throws<ArgumentException>(() => _controlPlane.PcLimitHandler!(new WholePcLimit { UploadBytesPerSecond = -1 }));
        var reported = _controlPlane.GetPcLimit();
        await worker.StopAsync(CancellationToken.None);

        Assert.True(reported.IsOff);
        Assert.False(File.Exists(PcLimitPath));
    }

    [Fact]
    public async Task PcLimitChange_AppliesToTheLimitSetSinceAndIsSaved()
    {
        // The app's dialog sends only what was typed in, so what the CLI set while it was open stays.
        using (var first = CreateWorker(new FakeInterceptor(), isAdmin: true))
        {
            await StartAndWaitForBootAsync(first);
            _controlPlane.PcLimitHandler!(new WholePcLimit { DownloadBytesPerSecond = 2_097_152, IncludeLan = true });
            var answered = _controlPlane.PcLimitChangeHandler!(new WholePcLimitChange { UploadBytesPerSecond = 524_288 });
            await first.StopAsync(CancellationToken.None);

            Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2_097_152, UploadBytesPerSecond = 524_288, IncludeLan = true }, answered);
        }

        using var second = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(second);
        var applied = _limiter.PcLimit;
        await second.StopAsync(CancellationToken.None);

        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2_097_152, UploadBytesPerSecond = 524_288, IncludeLan = true }, applied);
    }

    [Fact]
    public async Task PcLimitChange_Negative_IsRefusedAndChangesNothing()
    {
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);
        var limit = new WholePcLimit { DownloadBytesPerSecond = 1_048_576 };
        _controlPlane.PcLimitHandler!(limit);

        Assert.Throws<ArgumentException>(() => _controlPlane.PcLimitChangeHandler!(new WholePcLimitChange { UploadBytesPerSecond = -1 }));
        var reported = _controlPlane.GetPcLimit();
        var applied = _limiter.PcLimit;
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(limit, reported);
        Assert.Equal(limit, applied);
    }

    private EngineWorker CreateWorker(IPacketInterceptor interceptor, bool isAdmin, IServiceHosts? serviceHosts = null) =>
        CreateWorker(interceptor, () => isAdmin, serviceHosts);

    /// <summary>A control pipe on the worker's state, like the service's.</summary>
    private PipeServer CreatePipe() => new(
        _monitor,
        _rules,
        _alerts,
        _controlPlane,
        new RestApiRouterTests.StubVerifier(),
        new RestApiRouterTests.StubGeoIpResolver(),
        new PluginManager(new PluginOptions { Enabled = false, PluginDirectory = Path.Combine(_dataDir, "plugins") },
            NullLogger<PluginManager>.Instance),
        NullLogger<PipeServer>.Instance);

    private EngineWorker CreateWorker(IPacketInterceptor interceptor, Func<bool> isAdmin,
        IServiceHosts? serviceHosts = null, AskGate? askGate = null, ILogger<EngineWorker>? logger = null)
    {
        return new EngineWorker(
            interceptor,
            _rules,
            _limiter = new ProcessRateLimiter(),
            _flows = new FlowTracker(),
            _monitor,
            RunPipe,
            _alerts,
            new PluginManager(new PluginOptions { Enabled = false, PluginDirectory = Path.Combine(_dataDir, "plugins") },
                NullLogger<PluginManager>.Instance),
            _controlPlane,
            logger ?? NullLogger<EngineWorker>.Instance,
            _dataDir,
            isAdmin,
            new DriverUnloader(_driver, (_, _) => _duringUnloadWait?.Invoke(), () =>
            {
                _whenListingPrograms?.Invoke();
                return _programsUsingWinDivert;
            },
            holders: _holders is null ? null : (Func<IReadOnlyList<DriverHolder>>)(() =>
            {
                _whenListingPrograms?.Invoke();
                return _holders ?? [];
            }),
            isRunning: holder => !_closedHolders.Contains(holder.ProcessId)),
            serviceHosts,
            askGate,
            driverBlockWatch: DriverBlockWatchTests.Watch(() => _driverBlocks));
    }

    private async Task StartAndWaitForBootAsync(EngineWorker worker)
    {
        _pipeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await worker.StartAsync(CancellationToken.None);
        await _pipeStarted.Task.WaitAsync(Timeout);
    }

    /// <summary>Holds the boot start until a resume has finished, then lets it run.</summary>
    private async Task<DiagnosticInfo> ResumeBeforeTheBootStartAsync(EngineWorker worker)
    {
        var bootStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.BootStartHold = bootStart.Task;
        _pipeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await worker.StartAsync(CancellationToken.None);
        var resumed = await _controlPlane.ResumeHandler!(CancellationToken.None).WaitAsync(Timeout);
        bootStart.SetResult();
        await _pipeStarted.Task.WaitAsync(Timeout);
        return resumed;
    }

    private async Task RunPipe(CancellationToken ct)
    {
        _pipeStarted.TrySetResult();
        await Task.Delay(System.Threading.Timeout.Infinite, ct);
    }

    public void Dispose()
    {
        _monitor.Dispose();
        try
        {
            if (Directory.Exists(_dataDir))
                Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
            // SQLite can hold traffic.db for a moment after the worker stops.
        }
    }

    /// <summary>Counts the warnings logged with <paramref name="text"/> in them.</summary>
    private sealed class WarningCounter(string text) : ILogger<EngineWorker>
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception).Contains(text, StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
        }
    }

    private sealed class FakeInterceptor : IPacketInterceptor
    {
        public FakeInterceptor(Exception? startFailure = null) => StartFailure = startFailure;

        public Exception? StartFailure { get; set; }
        public string? ForwardLayerError { get; init; }
        public bool StartCalled => StartCount > 0;
        public int StartCount { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Like a start waiting on another program's driver load: it ends when the service stops.</summary>
        public bool StartWaitsForStop { get; init; }

        /// <summary>Runs as a start begins, before it can fail.</summary>
        public Action? WhenStarting { get; set; }

        /// <summary>Runs as a stop begins, while the handles are still open.</summary>
        public Action? WhenStopping { get; set; }

        /// <summary>Runs once, on the next read of IsRunning, before it answers.</summary>
        public Action? WhenRunningRead { get; set; }

        /// <summary>Runs once, on the next read of IsRunning, after it has its answer.</summary>
        public Action? AfterRunningRead { get; set; }

        private bool _isRunning;

        public bool IsRunning
        {
            get
            {
                var hook = WhenRunningRead;
                WhenRunningRead = null;
                hook?.Invoke();
                var answer = _isRunning;
                var after = AfterRunningRead;
                AfterRunningRead = null;
                after?.Invoke();
                return answer;
            }
            set => _isRunning = value;
        }

        /// <summary>Set, it says whether the handles are open apart from running, as after a loop gave up.</summary>
        public bool? DriverOpen { get; set; }
        public bool HasDriverOpen => DriverOpen ?? _isRunning;
        public long TotalBlocked => 0;
        public long TotalDelayed => 0;
        public long TotalDropped => 0;
        public long TotalSent => 0;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            Started.TrySetResult();
            WhenStarting?.Invoke();
            if (StartFailure is not null)
                throw StartFailure;
            if (StartWaitsForStop)
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            IsRunning = true;
        }

        public Task StopAsync()
        {
            WhenStopping?.Invoke();
            IsRunning = false;
            return Task.CompletedTask;
        }

        public IReadOnlyList<object> GetRecentConnectionLog(int maxCount) => Array.Empty<object>();

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task LastError_PreservesMultipleLoadErrorsAcrossPauseAndResume_AndClearsOnlyFixedSource()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(PcLimitPath, "{ bad json");
        File.WriteAllText(AlertsPath, "{ bad json");
        var lastErrorPath = Path.Combine(_dataDir, "last-error.txt");

        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        await StartAndWaitForBootAsync(worker);

        var initial = File.ReadAllText(lastErrorPath);
        Assert.Contains("[pc-limit]", initial);
        Assert.Contains("[alerts]", initial);

        await worker.PauseAsync(stayPaused: false, CancellationToken.None);
        await worker.ResumeAsync(CancellationToken.None);

        var afterResume = File.ReadAllText(lastErrorPath);
        Assert.Contains("[pc-limit]", afterResume);
        Assert.Contains("[alerts]", afterResume);

        // Fixing pc-limit clears only the pc-limit line; alerts load error stays visible.
        _controlPlane.PcLimitHandler!(new WholePcLimit { DownloadBytesPerSecond = 1_048_576 });
        var afterFix = File.ReadAllText(lastErrorPath);
        Assert.DoesNotContain("[pc-limit]", afterFix);
        Assert.Contains("[alerts]", afterFix);

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LockedRulesFile_RetriesSharingViolation_AndLoadsOnceReleased()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(RulesPath, """{"version":1,"rules":[{"processName":"steam","downloadBytesPerSecond":131072}]}""");

        using var lockStream = new FileStream(RulesPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        int sleeps = 0;
        using var worker = CreateWorker(new FakeInterceptor(), isAdmin: true);
        worker.RetrySleep = _ =>
        {
            sleeps++;
            if (sleeps == 2)
                lockStream.Dispose();
        };

        await StartAndWaitForBootAsync(worker);

        Assert.Equal(2, sleeps);
        Assert.Single(_rules.GetAllRules());
        await worker.StopAsync(CancellationToken.None);
    }
}
