using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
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
using OpenNetLimit.UI.ViewModels;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class RuleProfilesTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public void ProfilesState_NormalizesValidatesAndRejectsUnsafeNames()
    {
        Assert.False(ProfilesState.TryNormalizeName("", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName("   ", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName(".", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName("..", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName("bad\nname", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName("bad/name", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName(@"bad\name", out _, out _));
        Assert.False(ProfilesState.TryNormalizeName(new string('a', ProfilesState.MaxProfileNameLength + 1), out _, out _));

        Assert.True(ProfilesState.TryNormalizeName("  default  ", out var canonicalDefault, out _));
        Assert.Equal(ProfilesState.DefaultProfileName, canonicalDefault);

        Assert.True(ProfilesState.TryNormalizeName(" Gaming ", out var gaming, out _));
        Assert.Equal("Gaming", gaming);

        var normalized = new ProfilesState
        {
            ActiveProfile = "work",
            Profiles = ["Gaming", "WORK", "gaming", "bad/name"]
        }.Normalized();

        Assert.Equal(["Default", "Gaming", "WORK"], normalized.Profiles);
        Assert.Equal("WORK", normalized.ActiveProfile);
    }

    [Fact]
    public void RuleEngineAndReconciler_ApplyGlobalAndActiveProfileRulesAndReconcileImmediately()
    {
        var engine = new RuleEngine();
        var limiter = new ProcessRateLimiter();
        var flows = new FlowTracker();
        var monitor = new TrafficMonitor();
        var quotas = new QuotaTracker(engine, monitor);
        var reconciler = new RuleReconciler(engine, limiter, flows, quotas);

        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Loopback, 50000, IPAddress.Parse("1.1.1.1"), 443),
            processId: 4242, processName: "steam", processPath: @"C:\Games\Steam\steam.exe");

        // Global rule (ProfileName = null) applies in all profiles.
        engine.AddRule(new BandwidthRule
        {
            Name = "Global Chrome",
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 200 * 1024
        });

        // Gaming-profile rule caps Steam to 512 KB/s only when Gaming profile is active.
        engine.AddRule(new BandwidthRule
        {
            Name = "Gaming Steam",
            ProcessName = "steam",
            ProfileName = "Gaming",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 512 * 1024
        });

        // Work-profile rule blocks Steam only when Work profile is active.
        engine.AddRule(new BandwidthRule
        {
            Name = "Work Steam Block",
            ProcessName = "steam",
            ProfileName = "Work",
            Action = RuleAction.Block
        });

        // Default profile: global rule matches, Gaming/Work rules do not.
        Assert.Equal("Default", engine.ActiveProfile);
        Assert.NotNull(engine.FindMatchingRule("chrome", null));
        Assert.Null(engine.FindMatchingRule("steam", null));
        Assert.False(engine.HasRuleFor("steam", null));
        reconciler.Reconcile();
        Assert.False(limiter.HasLimit(4242));

        // Switch to Gaming: Steam rule activates and reconciler applies 512 KB/s immediately.
        engine.ActiveProfile = "Gaming";
        Assert.Equal("Gaming Steam", engine.FindMatchingRule("steam", null)?.Name);
        Assert.True(engine.HasRuleFor("steam", null));
        Assert.True(reconciler.ReconcileIfChanged());
        Assert.True(limiter.TryGetLimit(4242, out var dl, out _));
        Assert.Equal(512 * 1024, dl);

        // Switch to Work: Steam limit is removed and Block rule matches.
        engine.ActiveProfile = "Work";
        Assert.Equal(RuleAction.Block, engine.FindMatchingRule("steam", null)?.Action);
        Assert.True(reconciler.ReconcileIfChanged());
        Assert.False(limiter.HasLimit(4242));

        // Switch back to Default: neither Steam rule applies.
        engine.ActiveProfile = "Default";
        Assert.Null(engine.FindMatchingRule("steam", null));
        Assert.True(reconciler.ReconcileIfChanged());
        Assert.False(limiter.HasLimit(4242));
    }

    [Fact]
    public async Task EngineWorker_CreatesSwitchesDeletesAndPersistsProfilesAcrossRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-profiles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var flows = new FlowTracker();
            flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, IPAddress.Loopback, 50100, IPAddress.Parse("8.8.8.8"), 443),
                processId: 7777, processName: "steam", processPath: @"C:\Games\Steam\steam.exe");
            var limiter = new ProcessRateLimiter();
            var rules = new RuleEngine();
            var monitor = new TrafficMonitor();
            var controlPlane = new ControlPlaneState();

            using (var worker = CreateWorker(dir, rules, limiter, flows, monitor, controlPlane))
            {
                await worker.StartAsync(CancellationToken.None);
                rules.AddRule(new BandwidthRule
                {
                    Name = "Gaming Steam",
                    ProcessName = "steam",
                    ProfileName = "Gaming",
                    Action = RuleAction.Limit,
                    DownloadBytesPerSecond = 256 * 1024
                });

                var initial = worker.GetProfilesSnapshot();
                Assert.Equal("Default", initial.ActiveProfile);
                Assert.Single(initial.Profiles);
                Assert.False(limiter.HasLimit(7777));

                var afterCreate = worker.CreateProfile("Gaming");
                Assert.Equal(["Default", "Gaming"], afterCreate.Profiles.Select(p => p.Name).ToArray());
                Assert.Equal(1, afterCreate.Profiles.Single(p => p.Name == "Gaming").RuleCount);

                // Duplicate creation fails cleanly.
                Assert.Throws<ArgumentException>(() => worker.CreateProfile("gaming"));

                // Switching to Gaming persists to profiles.json and reconciles active limits immediately.
                var afterSwitch = worker.SwitchProfile("Gaming");
                Assert.Equal("Gaming", afterSwitch.ActiveProfile);
                Assert.True(File.Exists(Path.Combine(dir, "profiles.json")));
                Assert.True(limiter.TryGetLimit(7777, out var dl, out _));
                Assert.Equal(256 * 1024, dl);
                Assert.Equal("Gaming", worker.GetDiagnosticInfo().ActiveProfile);
                Assert.Equal(1, worker.GetDiagnosticInfo().ActiveRules);

                // Deleting Default is rejected; switching to missing profile throws KeyNotFoundException.
                Assert.Throws<ArgumentException>(() => worker.DeleteProfile("Default"));
                Assert.Throws<KeyNotFoundException>(() => worker.SwitchProfile("Nonexistent"));
                await worker.StopAsync(CancellationToken.None);
            }

            // Simulate service restart against the same data directory: active profile persists.
            var restartedRules = new RuleEngine();
            var restartedLimiter = new ProcessRateLimiter();
            var restartedMonitor = new TrafficMonitor();
            var restartedControl = new ControlPlaneState();
            using (var worker2 = CreateWorker(dir, restartedRules, restartedLimiter, flows, restartedMonitor, restartedControl))
            {
                await worker2.StartAsync(CancellationToken.None);

                var restored = worker2.GetProfilesSnapshot();
                Assert.Equal("Gaming", restored.ActiveProfile);
                Assert.Equal(["Default", "Gaming"], restored.Profiles.Select(p => p.Name).ToArray());
                Assert.Equal("Gaming", restartedRules.ActiveProfile);
                Assert.True(restartedLimiter.TryGetLimit(7777, out var restoredDl, out _));
                Assert.Equal(256 * 1024, restoredDl);

                // Deleting the active profile resets ActiveProfile to Default and reconciles.
                var afterDelete = worker2.DeleteProfile("Gaming");
                Assert.Equal("Default", afterDelete.ActiveProfile);
                Assert.Equal(["Default"], afterDelete.Profiles.Select(p => p.Name).ToArray());
                Assert.False(restartedLimiter.HasLimit(7777));
                await worker2.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AProfileWithTriggers_IsOnWhileOneIs_AndAHandPickStaysUntilAutomatic()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-profile-triggers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var network = new FakeNetworkWatcher();
            var rules = new RuleEngine();
            var monitor = new TrafficMonitor();
            var control = new ControlPlaneState();
            using (var worker = CreateWorker(dir, rules, new ProcessRateLimiter(), new FlowTracker(), monitor, control,
                programs: new AutoPauseWatcher(() => running), network: network))
            {
                await worker.StartAsync(CancellationToken.None);
                worker.CreateProfile("Gaming");
                worker.CreateProfile("Work");
                // The way onl sends it: arguments, then the pipe command the request maps to.
                var pipe = new PipeServer(monitor, rules, new BandwidthAlertTracker(monitor), control, new NullVerifier(), new NullGeoIp(),
                    new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
                foreach (var args in new string[][] { ["Gaming", "--program", "Steam.exe"], ["Work", "--network", "Office"] })
                {
                    var (name, body) = Cli.ProfileTriggersBody(args, TextWriter.Null)!.Value;
                    var command = OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(
                        HttpMethod.Put, $"/api/v1/profiles/{name}/triggers", JsonSerializer.Serialize(body))!.Split(' ', 2);
                    Assert.DoesNotContain("\"error\"", await pipe.ProcessCommandAsync(command[0], command[1], CancellationToken.None));
                }

                network.Set(new NetworkState { NetworkNames = ["office"] });
                Assert.Equal("Work", rules.ActiveProfile);
                running.Add("steam");
                worker.EvaluateProfile();
                Assert.Equal("Gaming", rules.ActiveProfile);
                Assert.Equal(new ProfileChoice(ProfileChooser.Program, ProgramName: "Steam"), worker.GetDiagnosticInfo().ProfileChoice);
                running.Clear();
                worker.EvaluateProfile();
                Assert.Equal("Work", rules.ActiveProfile);
                network.Set(new NetworkState());
                Assert.Equal("Default", rules.ActiveProfile);

                worker.SwitchProfile("Work");
                running.Add("steam");
                worker.EvaluateProfile();
                Assert.Equal("Work", rules.ActiveProfile);
                Assert.Equal(ProfileChooser.Hand, worker.GetProfilesSnapshot().Choice?.By);
                await worker.StopAsync(CancellationToken.None);
            }

            // The hand pick and the lists are still there after a restart, and Automatic goes by what's running.
            var restarted = new RuleEngine();
            using (var worker = CreateWorker(dir, restarted, new ProcessRateLimiter(), new FlowTracker(), new TrafficMonitor(), new ControlPlaneState(),
                programs: new AutoPauseWatcher(() => running), network: network))
            {
                await worker.StartAsync(CancellationToken.None);
                Assert.Equal("Work", restarted.ActiveProfile);
                Assert.Equal("Gaming", worker.UseAutomaticProfile().ActiveProfile);
                running.Clear();
                worker.EvaluateProfile();
                Assert.Equal("Work", restarted.ActiveProfile);
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AProfilesOwnPcLimit_HoldsWhileItsActive_AndTheUsualOneComesBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-profile-pc-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var rules = new RuleEngine();
            var limiter = new ProcessRateLimiter();
            var monitor = new TrafficMonitor();
            var control = new ControlPlaneState();
            using (var worker = CreateWorker(dir, rules, limiter, new FlowTracker(), monitor, control))
            {
                await worker.StartAsync(CancellationToken.None);
                worker.CreateProfile("Gaming");
                var pipe = new PipeServer(monitor, rules, new BandwidthAlertTracker(monitor), control, new NullVerifier(), new NullGeoIp(),
                    new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);
                async Task Send(HttpMethod method, string path, object? body)
                {
                    var command = OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(
                        method, path, body is null ? null : JsonSerializer.Serialize(body))!.Split(' ', 2);
                    Assert.DoesNotContain("\"error\"", await pipe.ProcessCommandAsync(command[0], command[1], CancellationToken.None));
                }

                await Send(HttpMethod.Put, "/api/v1/pc-limit", new { downloadBytesPerSecond = 5_000_000 });
                var (name, limit) = Cli.ProfilePcLimit(["Gaming", "--download", "1024", "--include-lan"], TextWriter.Null)!.Value;
                await Send(HttpMethod.Put, $"/api/v1/profiles/{name}/pc-limit", limit);
                Assert.Equal(5_000_000, limiter.PcLimit?.DownloadBytesPerSecond);

                worker.SwitchProfile("Gaming");
                Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 1_048_576, IncludeLan = true }, limiter.PcLimit);
                // The usual one changes behind it, and comes back changed.
                await Send(HttpMethod.Put, "/api/v1/pc-limit", new { downloadBytesPerSecond = 3_000_000 });
                Assert.Equal(1_048_576, limiter.PcLimit?.DownloadBytesPerSecond);
                worker.SwitchProfile("Default");
                Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 3_000_000 }, limiter.PcLimit);
                worker.SwitchProfile("Gaming");
                await worker.StopAsync(CancellationToken.None);
            }

            var restarted = new ProcessRateLimiter();
            using (var worker = CreateWorker(dir, new RuleEngine(), restarted, new FlowTracker(), new TrafficMonitor(), new ControlPlaneState()))
            {
                await worker.StartAsync(CancellationToken.None);
                Assert.Equal(1_048_576, restarted.PcLimit?.DownloadBytesPerSecond);
                worker.SetProfilePcLimit("Gaming", null);
                Assert.Equal(3_000_000, restarted.PcLimit?.DownloadBytesPerSecond);
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestApiAndPipeServer_ExposeProfileCrudAndEnforceAuth()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-prof-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var rules = new RuleEngine();
            var limiter = new ProcessRateLimiter();
            var flows = new FlowTracker();
            var monitor = new TrafficMonitor();
            var controlPlane = new ControlPlaneState();
            var alerts = new BandwidthAlertTracker(monitor);
            var plugins = new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance);

            using var worker = CreateWorker(dir, rules, limiter, flows, monitor, controlPlane, alerts, plugins);
            await worker.StartAsync(CancellationToken.None);

            var router = new RestApiRouter(
                monitor, rules, alerts, controlPlane,
                new RestApiOptions { ApiKey = "secret-key" },
                new NullVerifier(), new NullGeoIp(), plugins);

            // GET /api/v1/profiles works on loopback without API key.
            var getRes = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/profiles", "", "", IsLoopback: true, ApiKey: null));
            Assert.Equal(200, getRes.StatusCode);

            // POST without API key is rejected (401).
            var unauth = await router.HandleAsync(new RestApiRequest("POST", "/api/v1/profiles", "", """{"name":"Work"}""", IsLoopback: true, ApiKey: null));
            Assert.Equal(401, unauth.StatusCode);

            // POST /api/v1/profiles creates profile.
            var postRes = await router.HandleAsync(new RestApiRequest("POST", "/api/v1/profiles", "", """{"name":"Work"}""", IsLoopback: true, ApiKey: "secret-key"));
            Assert.Equal(201, postRes.StatusCode);
            Assert.Contains("Work", postRes.Body);

            // PUT /api/v1/profiles/active switches profile.
            var putRes = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/profiles/active", "", """{"name":"Work"}""", IsLoopback: true, ApiKey: "secret-key"));
            Assert.Equal(200, putRes.StatusCode);
            Assert.Equal("Work", rules.ActiveProfile);

            // DELETE /api/v1/profiles/Work deletes and resets to Default.
            var delRes = await router.HandleAsync(new RestApiRequest("DELETE", "/api/v1/profiles/Work", "", "", IsLoopback: true, ApiKey: "secret-key"));
            Assert.Equal(200, delRes.StatusCode);
            Assert.Equal("Default", rules.ActiveProfile);

            // PipeServer commands + IpcProtocol admin flags.
            Assert.False(IpcProtocol.RequiresAdmin("PROFILES"));
            Assert.True(IpcProtocol.RequiresAdmin("ADD_PROFILE"));
            Assert.True(IpcProtocol.RequiresAdmin("USE_PROFILE"));
            Assert.True(IpcProtocol.RequiresAdmin("DELETE_PROFILE"));

            var pipe = new PipeServer(monitor, rules, alerts, controlPlane, new NullVerifier(), new NullGeoIp(), plugins, NullLogger<PipeServer>.Instance);
            var added = await pipe.ProcessCommandAsync("ADD_PROFILE", """{"name":"Travel"}""", CancellationToken.None);
            Assert.Contains("Travel", added);
            var switched = await pipe.ProcessCommandAsync("USE_PROFILE", """{"name":"Travel"}""", CancellationToken.None);
            Assert.Contains("\"activeProfile\":\"Travel\"", switched);
            var deleted = await pipe.ProcessCommandAsync("DELETE_PROFILE", """{"name":"Travel"}""", CancellationToken.None);
            Assert.Contains("\"activeProfile\":\"Default\"", deleted);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CliPipeMappingAndUiModels_SupportProfiles()
    {
        Assert.Equal("PROFILES", OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/profiles"));
        Assert.Equal("""ADD_PROFILE {"name":"Gaming"}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/profiles", """{"name":"Gaming"}"""));
        Assert.Equal("""USE_PROFILE {"name":"Gaming"}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Put, "/api/v1/profiles/active", """{"name":"Gaming"}"""));
        Assert.Equal("""DELETE_PROFILE {"name":"My Profile"}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/profiles/My%20Profile"));
        Assert.Equal("""PREVIEW_RESTORE {"version":1}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/restore?preview=True", """{"version":1}"""));
        Assert.Equal("""RESTORE {"version":1}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/restore?preview=False", """{"version":1}"""));

        var err = new StringWriter();
        var body = Cli.BuildAddRuleBody(["--process", "steam", "--download", "512", "--profile", "Gaming"], err);
        Assert.NotNull(body);
        Assert.Equal("Gaming", body!["profileName"]);

        var gamingRule = new BandwidthRule
        {
            ProcessName = "steam",
            ProfileName = "Gaming",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 512 * 1024
        };
        Assert.False(LimitMenu.InForce(gamingRule, new DiagnosticInfo { ActiveProfile = "Default" }));
        Assert.True(LimitMenu.InForce(gamingRule, new DiagnosticInfo { ActiveProfile = "Gaming" }));

        var draft = RuleDraft.From(gamingRule);
        Assert.Equal("Gaming", draft.ProfileName);
        draft.ProfileName = "Work";
        var rebuilt = draft.Build(gamingRule).Rule!;
        Assert.Equal("Work", rebuilt.ProfileName);

        WpfApp.Run(() =>
        {
            var dialog = new RuleEditorDialog(gamingRule, _ => Task.FromResult<string?>(null),
                availableProfiles: ["Default", "Gaming", "Work"]);
            try
            {
                Assert.True(dialog.ProfileCombo.Items.Count >= 4); // All profiles + Default + Gaming + Work
                Assert.Equal("Gaming", (dialog.ProfileCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void RuleRow_ShowsInactiveProfileState_WhenRuleBelongsToAnotherProfile()
    {
        var gamingRule = new BandwidthRule
        {
            ProcessName = "steam",
            ProfileName = "Gaming",
            Enabled = true,
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1024 * 1024
        };

        var underDefault = new RuleRow(gamingRule, quota: null, activeProfile: ProfilesState.DefaultProfileName);
        Assert.Equal(OpenNetLimit.UI.Services.LocalizationManager.Text("Rules_InactiveProfile"), underDefault.StateDisplay);

        var underGaming = new RuleRow(gamingRule, quota: null, activeProfile: "Gaming");
        Assert.Equal(OpenNetLimit.UI.Services.LocalizationManager.Text("Rules_On"), underGaming.StateDisplay);
    }

    /// <summary>One PC with its own data folder, driven through the REST API.</summary>
    /// <param name="savedFiles">Files in the data folder before the service starts, by name.</param>
    private static async Task OnAPcAsync(Func<Func<string, string, string, Task<RestApiResponse>>, RuleEngine, Task> use,
        params (string Name, string Text)[] savedFiles)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl-setup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        foreach (var (name, text) in savedFiles)
            File.WriteAllText(Path.Combine(dir, name), text);
        try
        {
            var rules = new RuleEngine();
            var monitor = new TrafficMonitor();
            var controlPlane = new ControlPlaneState();
            var alerts = new BandwidthAlertTracker(monitor);
            using var worker = CreateWorker(dir, rules, new ProcessRateLimiter(), new FlowTracker(), monitor, controlPlane, alerts,
                askGate: new AskGate());
            await worker.StartAsync(CancellationToken.None);
            var router = new RestApiRouter(monitor, rules, alerts, controlPlane, new RestApiOptions { ApiKey = "secret-key" },
                new NullVerifier(), new NullGeoIp(), new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance));
            await use((method, path, body) => router.HandleAsync(new RestApiRequest(
                method, path.Split('?')[0], path.Contains('?') ? "?" + path.Split('?')[1] : "", body, IsLoopback: true, ApiKey: "secret-key")), rules);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ABackup_PutsTheWholeSetupOnASecondPc()
    {
        var backup = "";
        await OnAPcAsync(async (send, rules) =>
        {
            rules.AddRule(new BandwidthRule { Name = "Slow Steam", ProcessName = "steam", ProfileName = "Gaming", DownloadBytesPerSecond = 512 * 1024 });
            rules.AddRule(new BandwidthRule { Name = "No sync", ProcessName = "onedrive", Action = RuleAction.Block, MeteredOnly = true });
            foreach (var (method, path, body) in new[]
            {
                ("POST", "/api/v1/alerts/rules", """{"name":"Busy","thresholdBytesPerSecond":1048576}"""),
                ("POST", "/api/v1/profiles", """{"name":"Gaming"}"""),
                ("PUT", "/api/v1/profiles/Gaming/triggers", """{"programs":["steam"],"networks":["Office"]}"""),
                ("PUT", "/api/v1/profiles/Gaming/pc-limit", """{"downloadBytesPerSecond":2097152,"uploadBytesPerSecond":0}"""),
                ("PUT", "/api/v1/profiles/active", """{"name":"Gaming"}"""),
                ("PUT", "/api/v1/pc-limit", """{"downloadBytesPerSecond":1048576,"uploadBytesPerSecond":262144,"includeLan":true}"""),
                ("PUT", "/api/v1/auto-pause", """{"enabled":true,"processes":["VALORANT-Win64-Shipping"]}"""),
                ("PUT", "/api/v1/ask", """{"enabled":true,"askWhenMetered":true}"""),
                ("PUT", "/api/v1/metered-networks", """{"names":["My phone"]}""")
            })
            {
                var reply = await send(method, path, body);
                Assert.True(reply.StatusCode is 200 or 201, $"{path}: {reply.Body}");
            }
            backup = (await send("GET", "/api/v1/backup", "")).Body;
        });

        // Nothing else has a place in it, so no key, webhook address or history can end up there.
        using (var file = JsonDocument.Parse(backup))
        {
            Assert.Equal(["version", "rules", "alerts", "profiles", "pcLimit", "autoPause", "askMode", "meteredNetworks"],
                file.RootElement.EnumerateObject().Select(section => section.Name));
        }

        await OnAPcAsync(async (send, rules) =>
        {
            rules.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
            var before = (await send("GET", "/api/v1/backup", "")).Body;

            var preview = await send("POST", "/api/v1/restore?preview=true", backup);
            Assert.Equal(200, preview.StatusCode);
            Assert.Equal(before, (await send("GET", "/api/v1/backup", "")).Body);

            var restored = await send("POST", "/api/v1/restore", backup);
            Assert.Equal(200, restored.StatusCode);
            Assert.Equal(new RestoreResult(false,
                    new SetupCounts(1, 0, 1, PcLimit: false, 0, AskMode: false, 0),
                    new SetupCounts(2, 1, 2, PcLimit: true, 1, AskMode: true, 1)),
                JsonSerializer.Deserialize<RestoreResult>(restored.Body, JsonOptions));
            Assert.Equal(backup, (await send("GET", "/api/v1/backup", "")).Body);
            Assert.Equal("Gaming", rules.ActiveProfile);
        });
    }

    [Theory]
    [InlineData("pc-limit.json", "PUT", "/api/v1/pc-limit", """{"downloadBytesPerSecond":1048576}""")]
    [InlineData("profiles.json", "POST", "/api/v1/profiles", """{"name":"Gaming"}""")]
    [InlineData("auto-pause.json", "PUT", "/api/v1/auto-pause", """{"enabled":false}""")]
    [InlineData("metered-networks.json", "PUT", "/api/v1/metered-networks", """{"names":[]}""")]
    [InlineData("ask-mode.json", "PUT", "/api/v1/ask", """{"enabled":false}""")]
    public async Task ASettingsFileThatDidntLoad_StopsABackupUntilItsSavedOver(string file, string method, string change, string body)
    {
        await OnAPcAsync(async (send, _) =>
        {
            // What's in force is a default, which would look like the real setup in a backup.
            var refused = await send("GET", "/api/v1/backup", "");
            Assert.Equal(503, refused.StatusCode);
            Assert.Contains(file, refused.Body);

            Assert.Equal(change == "/api/v1/profiles" ? 201 : 200, (await send(method, change, body)).StatusCode);
            Assert.Equal(200, (await send("GET", "/api/v1/backup", "")).StatusCode);
        }, (file, "not json"));
    }

    [Theory]
    [InlineData("""[{"processName":"steam","downloadBytesPerSecond":1024}]""", "onl rules import")]
    [InlineData("""{"version":2,"rules":[]}""", "newer version")]
    [InlineData("""{"version":1,"rules":[],"plugins":[]}""", "plugins")]
    [InlineData("""{"version":1,"rules":[],"alerts":[{"name":"Never","thresholdBytesPerSecond":0}]}""", "alerts")]
    [InlineData("""{"version":1,"rules":[],"profiles":{"activeProfile":"Work","profiles":["Default"]}}""", "Work")]
    [InlineData("""{"version":1,"meteredNetworks":{"names":["My phone"]},"rules":[{"processName":"steam","action":"Allow"},{"name":"Bad","processName":"zoom","networkNames":[" "]}]}""", "Bad")]
    // Read leniently, these turned Ask mode off or auto-pause on without a word.
    [InlineData("""{"version":1,"rules":[],"askMode":{}}""", "askMode in the backup can't be used: it doesn't say whether it's on")]
    [InlineData("""{"version":1,"rules":[],"askMode":{"enabeld":true}}""", "askMode in the backup can't be used: it has no \"enabeld\"")]
    [InlineData("""{"version":1,"rules":[],"askMode":{"enabled":true,"askWhenMetered":false,"pending":[]}}""", "askMode in the backup can't be used: it has no \"pending\"")]
    [InlineData("""{"version":1,"rules":[],"autoPause":{"processes":["VALORANT-Win64-Shipping"]}}""", "autoPause in the backup can't be used: it doesn't say whether it's on")]
    [InlineData("""{"version":1,"rules":[],"autoPause":{"enabled":"yes","processes":[]}}""", "autoPause in the backup can't be used: it doesn't say whether it's on")]
    [InlineData("""{"version":1,"rules":[],"autoPause":{"enabled":false,"proceses":[]}}""", "autoPause in the backup can't be used: it has no \"proceses\"")]
    public async Task ABackupThatCantBeUsed_ChangesNothing(string backup, string why)
    {
        await OnAPcAsync(async (send, rules) =>
        {
            rules.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
            var before = (await send("GET", "/api/v1/backup", "")).Body;

            var refused = await send("POST", "/api/v1/restore", backup);

            Assert.Equal(400, refused.StatusCode);
            // The error as sent, quotes and apostrophes decoded.
            Assert.Contains(why, JsonDocument.Parse(refused.Body).RootElement.GetProperty("error").GetString());
            Assert.Equal(before, (await send("GET", "/api/v1/backup", "")).Body);
            if (backup.StartsWith('['))
            {
                Assert.Equal(200, (await send("POST", "/api/v1/rules/import", backup)).StatusCode);
                Assert.Equal(2, rules.GetAllRules().Count);
            }
        });
    }

    private static EngineWorker CreateWorker(
        string dataDir,
        RuleEngine rules,
        ProcessRateLimiter limiter,
        FlowTracker flows,
        TrafficMonitor monitor,
        ControlPlaneState controlPlane,
        BandwidthAlertTracker? alerts = null,
        PluginManager? plugins = null,
        AutoPauseWatcher? programs = null,
        INetworkWatcher? network = null,
        AskGate? askGate = null) =>
        new(
            new FakeInterceptor(),
            rules,
            limiter,
            flows,
            monitor,
            _ => Task.CompletedTask,
            alerts ?? new BandwidthAlertTracker(monitor),
            plugins ?? new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
            controlPlane,
            NullLogger<EngineWorker>.Instance,
            dataDir,
            () => true,
            new DriverUnloader(new FakeDriverService()),
            askGate: askGate,
            network: network,
            autoPauseWatcher: programs);

    private sealed class FakeInterceptor : IPacketInterceptor
    {
        public bool IsRunning { get; private set; }
        public long TotalDelayed => 0;
        public long TotalDropped => 0;
        public long TotalSent => 0;
        public long TotalBlocked => 0;
        public Task StartAsync(CancellationToken ct = default) { IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public IReadOnlyList<object> GetRecentConnectionLog(int maxCount = 200) => [];
        public IReadOnlyList<OpenConnection> GetOpenConnections(uint? processId = null) => [];
        public void Dispose() { }
    }

    private sealed class FakeDriverService : IDriverService
    {
        public DriverServiceState QueryState() => DriverServiceState.Stopped;
        public string? RegisteredImagePath() => null;
        public void DeleteRegistration() { }
        public void Stop() { }
    }

    private sealed class NullVerifier : IProcessVerifier
    {
        public Task<ProcessVerificationInfo> VerifyFileAsync(string filePath, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() => [];
    }

    private sealed class NullGeoIp : IGeoIpResolver
    {
        public Task<GeoIpInfo> ResolveAsync(IPAddress address, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public GeoIpInfo? GetCached(IPAddress address) => null;
        public IReadOnlyList<GeoIpInfo> GetCachedResults() => [];
    }
}
