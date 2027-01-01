using System.Net;
using System.Text.Json;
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
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class AutoPauseWatchlistTests
{
    [Fact]
    public void AutoPauseConfig_NormalizesDeduplicatesAndRejectsInvalidNames()
    {
        var parsed = AutoPauseConfig.ParseProcessList("VALORANT-Win64-Shipping.exe\r\ncod.EXE, valorant-win64-shipping, bad*name, C:\\evil\\a.exe, vgc");
        Assert.Equal(["VALORANT-Win64-Shipping", "cod", "vgc"], parsed);

        Assert.True(AutoPauseConfig.TryParseJson("""{"enabled":true,"processes":["cod.exe","COD"]}""", out var cfg, out var err));
        Assert.Null(err);
        Assert.NotNull(cfg);
        Assert.True(cfg.Enabled);
        Assert.Equal(["cod"], cfg.Processes);

        Assert.False(AutoPauseConfig.TryParseJson("[]", out _, out var arrErr));
        Assert.NotNull(arrErr);
        Assert.False(AutoPauseConfig.TryParseJson("""{"error":"busy"}""", out _, out var errObj));
        Assert.NotNull(errObj);
        Assert.False(AutoPauseConfig.TryParseJson("""{"Error":"busy","enabled":true}""", out _, out var errPascal));
        Assert.NotNull(errPascal);
        Assert.False(AutoPauseConfig.TryParseJson("{}", out _, out var emptyObj));
        Assert.NotNull(emptyObj);
        Assert.True(AutoPauseConfig.TryParseJson("""{"Enabled":true,"Processes":["vgc.exe"]}""", out var pascalCfg, out var pascalErr));
        Assert.Null(pascalErr);
        Assert.Equal(["vgc"], pascalCfg!.Processes);
        Assert.Equal(TimeSpan.FromSeconds(30), OpenNetLimit.CLI.LocalPipeTransport.ReplyTimeoutFor("SET_AUTO_PAUSE {}"));
        Assert.Equal(TimeSpan.FromSeconds(30), PipeClient.ReplyTimeoutFor("SET_AUTO_PAUSE {}"));
    }

    [Theory]
    [InlineData("""{"processes":["vgc"]}""", false, "vgc")]
    [InlineData("""{"enabled":true}""", true, "cod")]
    [InlineData("""{"Enabled":true,"Processes":[]}""", true, null)]
    [InlineData("""{"enabled":true,"processes":null}""", true, "cod")]
    public void AChange_LeavesWhatItDoesntNameAlone(string change, bool enabled, string? process)
    {
        var current = new AutoPauseConfig { Enabled = false, Processes = ["cod"] };

        Assert.True(AutoPauseConfig.TryApplyJson(change, current, out var next, out var error), error);

        Assert.Equal(enabled, next!.Enabled);
        Assert.Equal(process is null ? [] : [process], next.Processes);
    }

    [Fact]
    public void AChange_WithANameThatCantBeAProcess_NamesIt()
    {
        var current = new AutoPauseConfig { Processes = ["cod"] };

        Assert.False(AutoPauseConfig.TryApplyJson(
            """{"processes":["vgc","C:\\Games\\game.exe"," "]}""", current, out var next, out var error));

        Assert.Null(next);
        Assert.Contains(@"C:\Games\game.exe", error);
        Assert.Equal([@"C:\Games\game.exe"], AutoPauseConfig.InvalidNames("vgc\r\nC:\\Games\\game.exe\r\n"));
    }

    [Fact]
    public void AutoPauseWatcher_StateMachine_PausesUpdatesTriggerResumesAndRespectsManualAndStayPaused()
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watcher = new AutoPauseWatcher(() => running);
        watcher.SetConfig(new AutoPauseConfig { Enabled = true, Processes = ["valorant", "cod"] });

        // Nothing running -> None.
        Assert.Equal(AutoPauseDecision.None, watcher.Evaluate(false, false, false, null).Decision);

        // Listed process starts -> Pause with trigger name.
        running.Add("valorant");
        var eval1 = watcher.Evaluate(isPaused: false, isAutoPaused: false, isStayPaused: false, currentTrigger: null);
        Assert.Equal(AutoPauseDecision.Pause, eval1.Decision);
        Assert.Equal("valorant", eval1.TriggerProcess);

        // Second listed process also starts, first exits -> UpdateTrigger while staying paused.
        running.Remove("valorant");
        running.Add("cod");
        var eval2 = watcher.Evaluate(isPaused: true, isAutoPaused: true, isStayPaused: false, currentTrigger: "valorant");
        Assert.Equal(AutoPauseDecision.UpdateTrigger, eval2.Decision);
        Assert.Equal("cod", eval2.TriggerProcess);

        // Manual pause is never hijacked into auto-pause.
        Assert.Equal(AutoPauseDecision.None, watcher.Evaluate(isPaused: true, isAutoPaused: false, isStayPaused: false, currentTrigger: null).Decision);

        // All listed processes exit -> Resume when auto-paused and NOT Stay-paused.
        running.Clear();
        Assert.Equal(AutoPauseDecision.Resume, watcher.Evaluate(isPaused: true, isAutoPaused: true, isStayPaused: false, currentTrigger: "cod").Decision);

        // Stay-paused prevents auto-resume even when all processes exit.
        Assert.Equal(AutoPauseDecision.None, watcher.Evaluate(isPaused: true, isAutoPaused: true, isStayPaused: true, currentTrigger: "cod").Decision);

        // Disabling watchlist while auto-paused triggers Resume cleanly.
        running.Add("valorant");
        watcher.SetConfig(new AutoPauseConfig { Enabled = false, Processes = ["valorant"] });
        Assert.Equal(AutoPauseDecision.Resume, watcher.Evaluate(isPaused: true, isAutoPaused: true, isStayPaused: false, currentTrigger: "valorant").Decision);
    }

    [Fact]
    public async Task EngineWorker_AutoPausesUnloadsDriverAndResumesOnExit_RespectingStayPaused()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-ap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var boot = new BootSignal();
        try
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var interceptor = new FakeInterceptor();
            var driver = new FakeDriverService { State = DriverServiceState.Running };
            var unloader = new DriverUnloader(driver);
            var controlPlane = new ControlPlaneState();
            var monitor = new TrafficMonitor();
            var watcher = new AutoPauseWatcher(() => running);

            using var worker = new EngineWorker(
                interceptor,
                new RuleEngine(),
                new ProcessRateLimiter(),
                new FlowTracker(),
                monitor,
                boot.RunPipe,
                new BandwidthAlertTracker(monitor),
                new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
                controlPlane,
                NullLogger<EngineWorker>.Instance,
                dir,
                () => true,
                unloader,
                autoPauseWatcher: watcher);

            await worker.StartAsync(CancellationToken.None);
            await boot.WaitAsync();
            await interceptor.StartAsync(CancellationToken.None);

            // Configure watchlist and save to auto-pause.json.
            await worker.UpdateAutoPauseConfigAsync(new AutoPauseConfig { Enabled = true, Processes = ["vgc", "cod"] });
            Assert.True(File.Exists(Path.Combine(dir, "auto-pause.json")));
            Assert.True(interceptor.IsRunning);

            // Trigger process starts -> stops interceptor, unloads driver, reports AutoPausedByProcess.
            running.Add("cod");
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            var pausedDiag = worker.GetDiagnosticInfo();
            Assert.True(pausedDiag.Paused);
            Assert.False(pausedDiag.Running);
            Assert.Equal("cod", pausedDiag.AutoPausedByProcess);
            Assert.False(interceptor.IsRunning);
            Assert.Equal(DriverServiceState.Stopped, driver.State);

            // Trigger process exits -> resumes automatically.
            running.Clear();
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            var resumedDiag = worker.GetDiagnosticInfo();
            Assert.False(resumedDiag.Paused);
            Assert.True(resumedDiag.Running);
            Assert.Null(resumedDiag.AutoPausedByProcess);

            // Trigger starts again, then user chooses Stay-paused -> exiting process MUST NOT resume.
            running.Add("vgc");
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Equal("vgc", worker.GetDiagnosticInfo().AutoPausedByProcess);

            await worker.PauseAsync(stayPaused: true, CancellationToken.None);
            Assert.True(worker.GetDiagnosticInfo().StayPaused);
            Assert.Null(worker.GetDiagnosticInfo().AutoPausedByProcess);

            running.Clear();
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            var stillPaused = worker.GetDiagnosticInfo();
            Assert.True(stillPaused.Paused);
            Assert.True(stillPaused.StayPaused);
            Assert.False(stillPaused.Running);

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ALoopThatStoppedAnswering_IsReportedByName_AndTheEngineStartsAgainOnceItsBack_Once()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-stall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var boot = new BootSignal();
        try
        {
            var interceptor = new FakeInterceptor();
            var monitor = new TrafficMonitor();
            using var worker = new EngineWorker(
                interceptor,
                new RuleEngine(),
                new ProcessRateLimiter(),
                new FlowTracker(),
                monitor,
                boot.RunPipe,
                new BandwidthAlertTracker(monitor),
                new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
                new ControlPlaneState(),
                NullLogger<EngineWorker>.Instance,
                dir,
                () => true,
                new DriverUnloader(new FakeDriverService { State = DriverServiceState.Running }),
                autoPauseWatcher: new AutoPauseWatcher(() => new HashSet<string>()));
            await worker.StartAsync(CancellationToken.None);
            await boot.WaitAsync();
            Assert.True(interceptor.IsRunning);
            int starts = interceptor.StartCalls;

            // Still stuck: its traffic goes by unfiltered, and it's said which loop.
            interceptor.StalledLoop = "network loop";
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Contains("network loop", worker.GetDiagnosticInfo().EngineError);
            Assert.Contains("network loop", File.ReadAllText(Path.Combine(dir, "last-error.txt")));
            Assert.Equal(starts, interceptor.StartCalls);

            interceptor.StalledLoopReturned = true;
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Equal(starts + 1, interceptor.StartCalls);
            Assert.True(worker.GetDiagnosticInfo().Running);
            Assert.Null(worker.GetDiagnosticInfo().EngineError);

            // A second time, it stays off.
            interceptor.StalledLoop = "forward loop";
            interceptor.StalledLoopReturned = true;
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Equal(starts + 1, interceptor.StartCalls);
            var off = worker.GetDiagnosticInfo();
            Assert.False(off.Running);
            Assert.Contains("forward loop", off.EngineError);

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ALoopThatStallsAgainAfterAPauseAndResume_IsReportedAgain()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-stall-pause-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var boot = new BootSignal();
        try
        {
            var interceptor = new FakeInterceptor();
            var monitor = new TrafficMonitor();
            using var worker = new EngineWorker(
                interceptor,
                new RuleEngine(),
                new ProcessRateLimiter(),
                new FlowTracker(),
                monitor,
                boot.RunPipe,
                new BandwidthAlertTracker(monitor),
                new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
                new ControlPlaneState(),
                NullLogger<EngineWorker>.Instance,
                dir,
                () => true,
                new DriverUnloader(new FakeDriverService { State = DriverServiceState.Running }),
                autoPauseWatcher: new AutoPauseWatcher(() => new HashSet<string>()));
            await worker.StartAsync(CancellationToken.None);
            await boot.WaitAsync();

            interceptor.StalledLoop = "network loop";
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Contains("network loop", worker.GetDiagnosticInfo().EngineError);

            // Paused before the loop came back, which clears the error, then resumed.
            await worker.PauseAsync(stayPaused: false, CancellationToken.None);
            await worker.ResumeAsync(CancellationToken.None);
            Assert.True(interceptor.IsRunning);
            Assert.Null(worker.GetDiagnosticInfo().EngineError);

            interceptor.StalledLoop = "network loop";
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Contains("network loop", worker.GetDiagnosticInfo().EngineError);

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ATimedPause_ResumesByItself_UnlessResumedFirst_AndHandsAGameOverToAutoPause()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-tp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var boot = new BootSignal();
        try
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var interceptor = new FakeInterceptor();
            var controlPlane = new ControlPlaneState();
            var monitor = new TrafficMonitor();
            var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
            long tickMs = 0;
            void Wait(TimeSpan time)
            {
                now += time;
                tickMs += (long)time.TotalMilliseconds;
            }
            using var worker = new EngineWorker(
                interceptor,
                new RuleEngine(),
                new ProcessRateLimiter(),
                new FlowTracker(),
                monitor,
                boot.RunPipe,
                new BandwidthAlertTracker(monitor),
                new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
                controlPlane,
                NullLogger<EngineWorker>.Instance,
                dir,
                () => true,
                new DriverUnloader(new FakeDriverService { State = DriverServiceState.Running }),
                autoPauseWatcher: new AutoPauseWatcher(() => running)) { UtcNow = () => now, TickMs = () => tickMs };
            await worker.StartAsync(CancellationToken.None);
            await boot.WaitAsync();
            await interceptor.StartAsync(CancellationToken.None);
            await worker.UpdateAutoPauseConfigAsync(new AutoPauseConfig { Enabled = true, Processes = ["cod"] });

            // The handler the app, onl and the API all reach.
            var paused = await controlPlane.TimedPauseHandler!(TimeSpan.FromMinutes(15), CancellationToken.None);
            Assert.True(paused.Paused);
            Assert.False(paused.StayPaused);
            Assert.Equal(now.AddMinutes(15), paused.PausedUntil);
            Wait(TimeSpan.FromMinutes(14));
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.True(worker.GetDiagnosticInfo().Paused);
            // Setting the clock back an hour neither stretches the pause nor moves its end on the clock.
            now = now.AddHours(-1);
            Assert.Equal(now.AddMinutes(1), worker.GetDiagnosticInfo().PausedUntil);
            Wait(TimeSpan.FromMinutes(1));
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            var resumed = worker.GetDiagnosticInfo();
            Assert.True(resumed.Running);
            Assert.False(resumed.Paused);
            Assert.Null(resumed.PausedUntil);

            // Resume ends it early, so the pause after that lasts until resumed.
            await controlPlane.TimedPauseHandler!(TimeSpan.FromHours(1), CancellationToken.None);
            await worker.ResumeAsync(CancellationToken.None);
            await worker.PauseAsync(stayPaused: false, CancellationToken.None);
            Wait(TimeSpan.FromHours(2));
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.True(worker.GetDiagnosticInfo().Paused);
            Assert.Null(worker.GetDiagnosticInfo().PausedUntil);
            await worker.ResumeAsync(CancellationToken.None);

            // Running out while a game on the list is open goes over to auto-pause, so the driver
            // doesn't load under the game; it resumes once the game closes.
            await controlPlane.TimedPauseHandler!(TimeSpan.FromMinutes(15), CancellationToken.None);
            running.Add("cod");
            Wait(TimeSpan.FromMinutes(15));
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            var handedOver = worker.GetDiagnosticInfo();
            Assert.True(handedOver.Paused);
            Assert.Equal("cod", handedOver.AutoPausedByProcess);
            Assert.Null(handedOver.PausedUntil);
            Assert.False(interceptor.IsRunning);
            running.Clear();
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.True(worker.GetDiagnosticInfo().Running);

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EnginePause_NoticesAndDetail_NameTriggerProcessOnAutoPauseAndResume()
    {
        var running = new DiagnosticInfo { Running = true, Paused = false };
        var autoPaused = new DiagnosticInfo { Running = false, Paused = true, AutoPausedByProcess = "VALORANT-Win64-Shipping" };

        var detail = EnginePause.PausedDetail(autoPaused);
        Assert.NotNull(detail);
        Assert.Contains("VALORANT-Win64-Shipping", detail);

        var startedNotice = EnginePause.AfterPoll(running, autoPaused);
        Assert.NotNull(startedNotice);
        Assert.Contains("VALORANT-Win64-Shipping", startedNotice.ResolveBody());
        Assert.False(startedNotice.IsWarning);

        // No duplicate notice on subsequent polls while still paused for the same process.
        Assert.Null(EnginePause.AfterPoll(autoPaused, autoPaused));

        var resumedNotice = EnginePause.AfterPoll(autoPaused, running);
        Assert.NotNull(resumedNotice);
        Assert.Contains("VALORANT-Win64-Shipping", resumedNotice.ResolveBody());
    }

    [Fact]
    public async Task PipeAndRestAndCli_ExposeAutoPauseWatchlist()
    {
        var stored = new AutoPauseConfig { Enabled = true, Processes = ["cod"] };
        var controlPlane = new ControlPlaneState
        {
            AutoPauseProvider = () => stored,
            AutoPauseHandler = cfg => { stored = cfg.Normalized(); return Task.FromResult(stored); }
        };

        var monitor = new TrafficMonitor();
        var pipe = new PipeServer(
            monitor, new RuleEngine(), new BandwidthAlertTracker(monitor), controlPlane,
            new DummyVerifier(), new DummyGeoIp(), new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
            NullLogger<PipeServer>.Instance);

        var getPipe = await pipe.ProcessCommandAsync("AUTO_PAUSE", "", CancellationToken.None);
        Assert.Contains("\"cod\"", getPipe);

        var setPipe = await pipe.ProcessCommandAsync("SET_AUTO_PAUSE", """{"enabled":true,"processes":["vgc.exe","cod"]}""", CancellationToken.None);
        Assert.Contains("\"vgc\"", setPipe);
        Assert.Equal(["vgc", "cod"], stored.Processes);

        stored.Enabled = false;
        await pipe.ProcessCommandAsync("SET_AUTO_PAUSE", """{"processes":["vgc","cod"]}""", CancellationToken.None);
        Assert.False(stored.Enabled);

        // CLI argument helper
        var err = new StringWriter();
        var added = Cli.ApplyAutoPauseArgs(stored, ["add", "VALORANT-Win64-Shipping.exe"], err);
        Assert.NotNull(added);
        Assert.Contains("VALORANT-Win64-Shipping", added.Processes);

        var removed = Cli.ApplyAutoPauseArgs(added, ["remove", "vgc"], err);
        Assert.NotNull(removed);
        Assert.DoesNotContain("vgc", removed.Processes);

        var off = Cli.ApplyAutoPauseArgs(removed, ["off"], err);
        Assert.NotNull(off);
        Assert.False(off.Enabled);

        Assert.Null(Cli.ApplyAutoPauseArgs(off, ["add", "bad*name"], err));

        // LocalPipeTransport mapping
        Assert.Equal("AUTO_PAUSE", OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/auto-pause"));
        Assert.Equal("SET_AUTO_PAUSE {\"enabled\":false}",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Put, "/api/v1/auto-pause", "{\"enabled\": false}"));

        // Diagnostics privacy: autoPausedByProcess omitted unless --include-apps
        var diagJson = """{"paused":true,"autoPausedByProcess":"VALORANT-Win64-Shipping"}""";
        Assert.Contains("[OMITTED]", DiagnoseBundle.RedactJson(diagJson, includeApps: false));
        Assert.Contains("VALORANT-Win64-Shipping", DiagnoseBundle.RedactJson(diagJson, includeApps: true));

        // ChangesRefused blocks both Pipe SET_AUTO_PAUSE and REST PUT /api/v1/auto-pause
        controlPlane.ChangesRefused = "rules failed to load";
        var refusedPipe = await pipe.ProcessCommandAsync("SET_AUTO_PAUSE", """{"enabled":false,"processes":[]}""", CancellationToken.None);
        Assert.Contains("rules failed to load", refusedPipe);

        var router = new RestApiRouter(
            monitor, new RuleEngine(), new BandwidthAlertTracker(monitor), controlPlane,
            new RestApiOptions { ApiKey = "test-key" },
            new DummyVerifier(), new DummyGeoIp(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance));
        var refusedRest = await router.HandleAsync(new RestApiRequest(
            Method: "PUT",
            Path: "/api/v1/auto-pause",
            QueryString: string.Empty,
            Body: """{"enabled":false,"processes":[]}""",
            IsLoopback: true,
            ApiKey: "test-key"), CancellationToken.None);
        Assert.Equal(503, refusedRest.StatusCode);
    }

    [Fact]
    public async Task StartAtBoot_WhenTriggerAlreadyRunning_NeverLoadsDriver_AndFailedAutoResumeStopsRetrying()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-ap-boot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var boot = new BootSignal();
        try
        {
            // Seed auto-pause.json before worker boot so it loads during StartAsync.
            await File.WriteAllTextAsync(Path.Combine(dir, "auto-pause.json"), """{"enabled":true,"processes":["vgc"]}""");

            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "vgc" };
            var interceptor = new FakeInterceptor();
            var driver = new FakeDriverService { State = DriverServiceState.Stopped };
            var unloader = new DriverUnloader(driver);
            var controlPlane = new ControlPlaneState();
            var monitor = new TrafficMonitor();
            var watcher = new AutoPauseWatcher(() => running);

            using var worker = new EngineWorker(
                interceptor,
                new RuleEngine(),
                new ProcessRateLimiter(),
                new FlowTracker(),
                monitor,
                boot.RunPipe,
                new BandwidthAlertTracker(monitor),
                new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
                controlPlane,
                NullLogger<EngineWorker>.Instance,
                dir,
                () => true,
                unloader,
                autoPauseWatcher: watcher);

            await worker.StartAsync(CancellationToken.None);
            await boot.WaitAsync();

            var bootDiag = worker.GetDiagnosticInfo();
            Assert.True(bootDiag.Paused);
            Assert.Equal("vgc", bootDiag.AutoPausedByProcess);
            Assert.Equal(0, interceptor.StartCalls);

            // Simulate driver start failure when vgc exits: auto-resume fails ONCE and clears AutoPausedByProcess
            // so subsequent periodic ticks do not enter an infinite 2-second retry loop.
            interceptor.FailNextStart = true;
            running.Clear();
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);

            var afterFail = worker.GetDiagnosticInfo();
            Assert.True(afterFail.Paused);
            Assert.Null(afterFail.AutoPausedByProcess);
            Assert.NotNull(afterFail.EngineError);
            int callsAfterFail = interceptor.StartCalls;
            Assert.Equal(1, callsAfterFail);

            // Second tick must NOT retry StartAsync.
            await worker.EvaluateAutoPauseAsync(CancellationToken.None);
            Assert.Equal(callsAfterFail, interceptor.StartCalls);

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsDialog_DisplaysAutoPauseWatchlistAndRespectsReadOnlyMode()
    {
        WpfApp.Run(() =>
        {
            var cfg = new AutoPauseConfig { Enabled = true, Processes = ["VALORANT-Win64-Shipping", "cod"] };
            var readOnly = new SettingsDialog(new UiPreferencesData(), false, null, cfg, canEditAutoPause: false);
            try
            {
                Assert.False(readOnly.AutoPauseEnabledCheck.IsEnabled);
                Assert.False(readOnly.AutoPauseProcessesBox.IsEnabled);
                Assert.Contains("VALORANT-Win64-Shipping", readOnly.AutoPauseProcessesBox.Text);
            }
            finally
            {
                readOnly.Close();
            }

            var editable = new SettingsDialog(new UiPreferencesData(), false, new DiagnosticInfo { Running = true }, cfg, canEditAutoPause: true);
            try
            {
                Assert.True(editable.AutoPauseEnabledCheck.IsEnabled);
                Assert.True(editable.AutoPauseProcessesBox.IsEnabled);
                Assert.True(editable.AutoPauseEnabledCheck.IsChecked);
            }
            finally
            {
                editable.Close();
            }
        });
    }

    [Fact]
    public void SettingsDialog_WhenTheWatchlistIsntKnown_DoesntShowItAsOn() => WpfApp.Run(() =>
    {
        var unknown = new SettingsDialog(new UiPreferencesData(), false, null);
        var known = new SettingsDialog(new UiPreferencesData(), false, new DiagnosticInfo { Running = true },
            new AutoPauseConfig { Enabled = true }, canEditAutoPause: false);
        try
        {
            Assert.False(unknown.AutoPauseEnabledCheck.IsChecked);
            Assert.False(unknown.AutoPauseEnabledCheck.IsEnabled);
            Assert.True(known.AutoPauseEnabledCheck.IsChecked);
        }
        finally
        {
            unknown.Close();
            known.Close();
        }
    });

    [Fact]
    public void SettingsDialog_WithANameThatCantBeAProgram_StaysOpenAndSelectsIt() => WpfApp.Run(() =>
    {
        // The name was dropped without a word, so the game it was meant for never paused anything.
        var dialog = new SettingsDialog(new UiPreferencesData(), false, new DiagnosticInfo { Running = true },
            new AutoPauseConfig { Enabled = true }, canEditAutoPause: true);
        try
        {
            dialog.AutoPauseProcessesBox.Text = "cod\nC:\\Games\\valorant.exe";

            dialog.SaveButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            Assert.Null(dialog.ResultAutoPauseConfig);
            Assert.Equal(System.Windows.Visibility.Visible, dialog.ErrorText.Visibility);
            Assert.Contains("valorant.exe", dialog.ErrorText.Text);
            Assert.Contains("valorant.exe", dialog.AutoPauseProcessesBox.SelectedText);

            dialog.AutoPauseProcessesBox.Text = "cod\nvalorant.exe";
            Assert.Equal(System.Windows.Visibility.Collapsed, dialog.ErrorText.Visibility);
        }
        finally
        {
            dialog.Close();
        }
    });

    /// <summary>
    /// A control pipe that says when it starts. EngineWorker starts it only once the boot start is over,
    /// and the boot start runs on its own after StartAsync returns.
    /// </summary>
    private sealed class BootSignal
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunPipe(CancellationToken _)
        {
            _started.TrySetResult();
            return Task.CompletedTask;
        }

        public Task WaitAsync() => _started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class FakeInterceptor : IPacketInterceptor
    {
        public bool IsRunning { get; private set; }
        public int StartCalls { get; private set; }
        public bool FailNextStart { get; set; }
        public long TotalDelayed => 0;
        public long TotalDropped => 0;
        public long TotalSent => 0;
        public long TotalBlocked => 0;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCalls++;
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new InvalidOperationException("Simulated WinDivert start failure");
            }
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            IsRunning = false;
            StalledLoop = null;
            StalledLoopReturned = false;
            return Task.CompletedTask;
        }

        public string? StalledLoop { get; set; }
        public bool StalledLoopReturned { get; set; }

        public IReadOnlyList<object> GetRecentConnectionLog(int maxCount) => [];

        public void Dispose() => IsRunning = false;
    }

    private sealed class FakeDriverService : IDriverService
    {
        public DriverServiceState State { get; set; } = DriverServiceState.Running;
        public DriverServiceState QueryState() => State;
        public string? RegisteredImagePath() => null;
        public void DeleteRegistration() { }
        public void Stop() => State = DriverServiceState.Stopped;
    }

    private sealed class DummyVerifier : IProcessVerifier
    {
        public Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() => [];
    }

    private sealed class DummyGeoIp : IGeoIpResolver
    {
        public Task<GeoIpInfo> ResolveAsync(IPAddress ipAddress, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public GeoIpInfo? GetCached(IPAddress ipAddress) => null;
        public IReadOnlyList<GeoIpInfo> GetCachedResults() => [];
    }
}
