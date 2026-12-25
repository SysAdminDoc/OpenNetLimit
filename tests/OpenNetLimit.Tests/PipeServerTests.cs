using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Storage;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using Xunit;

namespace OpenNetLimit.Tests;

public class PipeServerTests
{
    // The app and the CLI connect at Identification, so a program squatting the pipe name can't
    // act as them. A client at the default level (an older one) is still identified.
    [Theory]
    [InlineData(TokenImpersonationLevel.Identification)]
    [InlineData(TokenImpersonationLevel.Impersonation)]
    public async Task Client_IsIdentifiedAsTheUserItRunsAs(TokenImpersonationLevel level)
    {
        using var self = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator);
        var logger = new RecordingLogger();
        var rules = new RuleEngine();
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var server = CreateServer(rules, logger, pipeName);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None, level))
        {
            await client.ConnectAsync(5000, cts.Token);
            using var reader = new StreamReader(client, Encoding.UTF8);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

            await writer.WriteLineAsync("""ADD_RULE {"processName":"curl","downloadBytesPerSecond":262144}""");
            var reply = await reader.ReadLineAsync(cts.Token);

            var connected = Assert.Single(logger.Messages, message => message.StartsWith("IPC client connected:"));
            Assert.DoesNotContain("unknown", connected);
            Assert.Contains(Environment.UserName, connected, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith($"(admin={elevated})", connected);

            // An elevated client gets its rule; anyone else is told why not.
            if (elevated)
            {
                Assert.Contains("\"ok\":true", reply);
                Assert.Equal("curl", Assert.Single(rules.GetAllRules()).ProcessName);
            }
            else
            {
                Assert.Contains("admin required", reply);
                Assert.Empty(rules.GetAllRules());
            }
        }

        cts.Cancel();
        await serving;
    }

    [Theory]
    [InlineData("""{"stayPaused":true}""", true)]
    [InlineData("""{"stayPaused":false}""", false)]
    [InlineData("", false)]
    public async Task Pause_ReadsTheStayChoiceAndAnswersWithTheStatus(string payload, bool expectedStay)
    {
        bool? stay = null;
        var controlPlane = new ControlPlaneState
        {
            PauseHandler = (stayPaused, _) =>
            {
                stay = stayPaused;
                return Task.FromResult(new OpenNetLimit.Core.IPC.DiagnosticInfo { Paused = true, StayPaused = stayPaused });
            }
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("PAUSE", payload, CancellationToken.None);

        Assert.Equal(expectedStay, stay);
        Assert.Contains("\"paused\":true", reply);
    }

    [Fact]
    public async Task Pause_BadPayload_IsRefusedWithoutPausing()
    {
        bool called = false;
        var controlPlane = new ControlPlaneState
        {
            PauseHandler = (_, _) => { called = true; return Task.FromResult(new OpenNetLimit.Core.IPC.DiagnosticInfo()); }
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("PAUSE", "{not json", CancellationToken.None);

        Assert.Contains("invalid JSON", reply);
        Assert.False(called);
    }

    [Theory]
    [InlineData("PAUSE")]
    [InlineData("RESUME")]
    public async Task PauseAndResume_BeforeTheEngineIsUp_SayItIsUnavailable(string command)
    {
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused");

        var reply = await server.ProcessCommandAsync(command, string.Empty, CancellationToken.None);

        Assert.Contains("engine control unavailable", reply);
    }

    [Fact]
    public async Task ExportRules_FitsOnTheOneLineAClientReads()
    {
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
        rules.AddRule(new BandwidthRule { ProcessName = "steam", Action = RuleAction.Block });
        var server = CreateServer(rules, new RecordingLogger(), "unused");

        var reply = await server.ProcessCommandAsync("EXPORT_RULES", string.Empty, CancellationToken.None);

        Assert.DoesNotContain('\n', reply);
        var other = new RuleEngine();
        other.ImportRules(reply);
        Assert.Equal(new[] { "chrome", "steam" }, other.GetAllRules().Select(r => r.ProcessName).Order());
    }

    // An uncaught refusal from the rule engine used to drop the client's connection.
    [Theory]
    [InlineData("ADD_RULE", """{"downloadBytesPerSecond":1024}""")]
    [InlineData("UPDATE_RULE", """{"id":"{rule}","processName":" "}""")]
    [InlineData("IMPORT_RULES", """[{"processName":"chrome"},{"action":1}]""")]
    public async Task RuleWithoutAProgram_IsRefusedWithAReason(string command, string payload)
    {
        var rules = new RuleEngine();
        var steam = new BandwidthRule { ProcessName = "steam" };
        rules.AddRule(steam);
        var server = CreateServer(rules, new RecordingLogger(), "unused");

        var reply = await server.ProcessCommandAsync(command, payload.Replace("{rule}", steam.Id.ToString()), CancellationToken.None);

        Assert.Contains("\"error\"", reply);
        Assert.Contains("ProcessName or ProcessPath", reply);
        Assert.Equal("steam", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task UpdateOfARuleDeletedElsewhere_SaysItsGone_AndDoesntBringItBack()
    {
        // The app sends UPDATE_RULE from the row it last loaded. A rule the CLI deleted since
        // came back when the app turned it off or saved it.
        var rules = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 1024 };
        rules.AddRule(rule);
        var server = CreateServer(rules, new RecordingLogger(), "unused");
        rules.RemoveRule(rule.Id);

        var reply = await server.ProcessCommandAsync("UPDATE_RULE",
            $$"""{"id":"{{rule.Id}}","processName":"steam","downloadBytesPerSecond":1024,"enabled":false}""", CancellationToken.None);

        Assert.Contains(IpcProtocol.RuleNotFound, reply);
        Assert.Contains("\"error\"", reply);
        Assert.Empty(rules.GetAllRules());
    }

    [Fact]
    public async Task UpdateOfAnAlertDeletedElsewhere_SaysItsGone_AndDoesntBringItBack()
    {
        var alerts = new BandwidthAlertTracker(new TrafficMonitor());
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", alerts: alerts);

        var reply = await server.ProcessCommandAsync("UPDATE_ALERT_RULE",
            $$"""{"id":"{{Guid.NewGuid()}}","processName":"steam","thresholdBytesPerSecond":1024}""", CancellationToken.None);

        Assert.Contains(IpcProtocol.AlertRuleNotFound, reply);
        Assert.Empty(alerts.GetRules());
    }

    [Theory]
    [InlineData("ADD_ALERT_RULE")]
    [InlineData("UPDATE_ALERT_RULE")]
    public async Task AnAlertThatCouldNeverGoOff_SaysWhy(string command)
    {
        var alerts = new BandwidthAlertTracker(new TrafficMonitor());
        var saved = new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 };
        alerts.AddRule(saved);
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", alerts: alerts);

        var reply = await server.ProcessCommandAsync(command,
            $$"""{"id":"{{saved.Id}}","processName":"steam","thresholdBytesPerSecond":0}""", CancellationToken.None);

        Assert.Contains("thresholdBytesPerSecond above 0", reply);
        Assert.Equal(2048, Assert.Single(alerts.GetRules()).ThresholdBytesPerSecond);
    }

    [Fact]
    public async Task ImportOfARuleDeletedElsewhere_StillPutsItBack()
    {
        var rules = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 1024 };
        rules.AddRule(rule);
        var export = rules.ExportRules();
        var server = CreateServer(rules, new RecordingLogger(), "unused");
        rules.RemoveRule(rule.Id);

        var reply = await server.ProcessCommandAsync("IMPORT_RULES", export, CancellationToken.None);

        Assert.Contains("\"ok\":true", reply);
        Assert.Equal(rule.Id, Assert.Single(rules.GetAllRules()).Id);
    }

    [Fact]
    public async Task ImportWithANullRule_IsRefusedWithAReason()
    {
        // It threw a NullReferenceException, which dropped the client's connection.
        var rules = new RuleEngine();
        var server = CreateServer(rules, new RecordingLogger(), "unused");

        var reply = await server.ProcessCommandAsync("IMPORT_RULES", """[{"processName":"chrome"},null]""", CancellationToken.None);

        Assert.Contains("\"error\"", reply);
        Assert.Contains("empty", reply);
        Assert.Empty(rules.GetAllRules());
    }

    // A service that didn't load the rules took changes it then lost on the next save. Every
    // change is refused, edits and deletes of rules and alerts as well as adds.
    [Theory]
    [InlineData("ADD_RULE", """{"processName":"steam"}""")]
    [InlineData("UPDATE_RULE", """{"id":"{rule}","processName":"steam"}""")]
    [InlineData("REMOVE_RULE", "{rule}")]
    [InlineData("IMPORT_RULES", """[{"processName":"steam"}]""")]
    [InlineData("import_rules", """[{"processName":"steam"}]""")]
    [InlineData("ADD_ALERT_RULE", """{"processName":"steam","thresholdBytesPerSecond":1024}""")]
    [InlineData("UPDATE_ALERT_RULE", """{"id":"{alert}","processName":"steam","thresholdBytesPerSecond":1024}""")]
    [InlineData("REMOVE_ALERT_RULE", "{alert}")]
    public async Task Change_WhileChangesAreRefused_SaysWhyAndChangesNothing(string command, string payload)
    {
        var rules = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "chrome" };
        rules.AddRule(rule);
        var alerts = new BandwidthAlertTracker(new TrafficMonitor());
        var alert = new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 };
        alerts.AddRule(alert);
        string State() => rules.ExportRules() + string.Join(",",
            alerts.GetRules().Select(a => $"{a.Id}:{a.ProcessName}:{a.ThresholdBytesPerSecond}"));
        var before = State();
        var controlPlane = new ControlPlaneState { ChangesRefused = "not running as administrator" };
        var server = CreateServer(rules, new RecordingLogger(), "unused", controlPlane, alerts);

        var reply = await server.ProcessCommandAsync(command,
            payload.Replace("{rule}", rule.Id.ToString()).Replace("{alert}", alert.Id.ToString()), CancellationToken.None);

        Assert.Contains("\"error\"", reply);
        Assert.Contains("not running as administrator", reply);
        Assert.Equal(before, State());
    }

    [Fact]
    public async Task RuleList_WhileChangesAreRefused_StillAnswers()
    {
        var rules = new RuleEngine();
        rules.AddRule(new BandwidthRule { ProcessName = "chrome" });
        var controlPlane = new ControlPlaneState { ChangesRefused = "not running as administrator" };
        var server = CreateServer(rules, new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("RULES", string.Empty, CancellationToken.None);

        Assert.Contains("chrome", reply);
        Assert.DoesNotContain("\"error\"", reply);
    }

    [Fact]
    public async Task PcLimit_SetThenRead_GivesTheSameLimit()
    {
        var current = WholePcLimit.Off;
        var controlPlane = new ControlPlaneState
        {
            PcLimitProvider = () => current,
            PcLimitHandler = limit => current = limit
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var set = await server.ProcessCommandAsync("SET_PC_LIMIT",
            """{"downloadBytesPerSecond":1048576,"uploadBytesPerSecond":0,"includeLan":true}""", CancellationToken.None);
        var read = await server.ProcessCommandAsync("PC_LIMIT", string.Empty, CancellationToken.None);

        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 1_048_576, IncludeLan = true }, current);
        Assert.Equal(set, read);
        Assert.Contains("\"downloadBytesPerSecond\":1048576", read);
        Assert.DoesNotContain("isOff", read, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("STATS_HOURLY")]
    [InlineData("STATS_DAILY")]
    public async Task Stats_ForAnAppTypedWithExeOrOtherCase_FindItsHistory(string command)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        try
        {
            using var stats = new TrafficStatsDb(dbPath);
            stats.RecordUsage(TrafficStatsDbTests.Usage(("steam", 4096, 0)));
            var controlPlane = new ControlPlaneState { StatsProvider = stats };
            var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

            var reply = await server.ProcessCommandAsync(command, " Steam.exe ", CancellationToken.None);

            Assert.Contains("4096", reply);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task DailyStats_GoAsFarBackAsAsked()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        try
        {
            using var stats = new TrafficStatsDb(dbPath);
            foreach (var (daysAgo, bytes) in new[] { (0, 1111), (60, 2222), (300, 3333) })
            {
                stats.RecordUsage(new TrafficUsageDelta
                {
                    Timestamp = DateTime.UtcNow.AddDays(-daysAgo),
                    Processes = [new ProcessUsageDelta(1, "steam", bytes, 0), new ProcessUsageDelta(2, "{odd}", 7, 0)]
                });
            }
            var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", new ControlPlaneState { StatsProvider = stats });
            Task<string> Daily(string payload) => server.ProcessCommandAsync("STATS_DAILY", payload, CancellationToken.None);

            var plain = await Daily("steam");
            Assert.Contains("1111", plain);
            Assert.DoesNotContain("2222", plain);
            var ninety = await Daily("""{"process":"Steam.exe","days":90}""");
            Assert.Contains("2222", ninety);
            Assert.DoesNotContain("3333", ninety);
            Assert.Contains("3333", await Daily("""{"process":"steam","days":365}"""));
            // Every app, and a program that happens to be called {odd}.
            Assert.Contains("3340", await Daily("""{"process":null,"days":365}"""));
            Assert.Contains("\"bytesReceived\":7", await Daily("{odd}"));
            Assert.Contains("invalid days", await Daily("""{"days":0}"""));
            Assert.Contains("invalid JSON", await Daily("""{"days":"""));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData("""{"downloadBytesPerSecond":-1}""", "negative")]
    [InlineData("""{"downloadBytesPerSecond":""", "invalid JSON")]
    [InlineData("null", "invalid whole-PC limit")]
    [InlineData("{}", "give downloadBytesPerSecond")]
    [InlineData("""{"includeLan":true}""", "give downloadBytesPerSecond")]
    [InlineData("""{"DownloadBytes":1048576}""", "DownloadBytes")]
    [InlineData("""{"downloadBytesPerSecond":"fast"}""", "invalid JSON")]
    public async Task PcLimit_ThatIsntALimit_IsRefused(string payload, string why)
    {
        var applied = false;
        var controlPlane = new ControlPlaneState { PcLimitHandler = limit => { applied = true; return limit; } };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("SET_PC_LIMIT", payload, CancellationToken.None);

        Assert.Contains("\"error\"", reply);
        Assert.Contains(why, reply);
        Assert.False(applied);
    }

    [Fact]
    public async Task PcLimit_TakesFieldNamesInAnyCase()
    {
        WholePcLimit? applied = null;
        var controlPlane = new ControlPlaneState { PcLimitHandler = limit => applied = limit };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("SET_PC_LIMIT", """{"DownloadBytesPerSecond":2048}""", CancellationToken.None);

        Assert.DoesNotContain("\"error\"", reply);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2048 }, applied);
    }

    [Fact]
    public async Task PcLimit_BeforeTheEngineIsUp_SaysSo()
    {
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused");

        var reply = await server.ProcessCommandAsync("SET_PC_LIMIT", """{"uploadBytesPerSecond":1024}""", CancellationToken.None);
        var read = await server.ProcessCommandAsync("PC_LIMIT", string.Empty, CancellationToken.None);

        Assert.Contains("engine control unavailable", reply);
        Assert.Contains("\"downloadBytesPerSecond\":0", read);
    }

    [Fact]
    public async Task PcLimitChange_SetsOnlyWhatItGives()
    {
        // The app's dialog sends what was typed in. The rest is whatever is in effect when it
        // arrives, not what the dialog showed.
        var current = new WholePcLimit { DownloadBytesPerSecond = 2_097_152, IncludeLan = true };
        var controlPlane = new ControlPlaneState { PcLimitChangeHandler = change => current = change.ApplyTo(current) };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("CHANGE_PC_LIMIT", """{"uploadBytesPerSecond":524288}""", CancellationToken.None);

        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2_097_152, UploadBytesPerSecond = 524_288, IncludeLan = true }, current);
        Assert.Contains("\"downloadBytesPerSecond\":2097152", reply);
        Assert.True(IpcProtocol.RequiresAdmin("CHANGE_PC_LIMIT"));
    }

    [Theory]
    [InlineData("{}", "give downloadBytesPerSecond, uploadBytesPerSecond, includeLan or followLine")]
    [InlineData("""{"includeLan":null}""", "be null. Leave it out")]
    [InlineData("""{"uploadBytesPerSecond":-1}""", "negative")]
    [InlineData("""{"upload":1}""", "upload")]
    [InlineData("""{"includeLan":true,"IncludeLan":false}""", "more than once")]
    [InlineData("[]", "invalid whole-PC limit")]
    [InlineData("""{"includeLan":""", "invalid JSON")]
    public async Task PcLimitChange_ThatIsntOne_IsRefused(string payload, string why)
    {
        var applied = false;
        var controlPlane = new ControlPlaneState { PcLimitChangeHandler = change => { applied = true; return WholePcLimit.Off; } };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync("CHANGE_PC_LIMIT", payload, CancellationToken.None);

        Assert.Contains("\"error\"", reply);
        Assert.Contains(why, reply);
        Assert.False(applied);
    }

    // The limit is saved state too, so a service that couldn't load its state can't take it.
    [Theory]
    [InlineData("SET_PC_LIMIT")]
    [InlineData("CHANGE_PC_LIMIT")]
    public async Task PcLimit_WhileChangesAreRefused_SaysWhyButStillReads(string command)
    {
        var applied = false;
        var controlPlane = new ControlPlaneState
        {
            ChangesRefused = "not running as administrator",
            PcLimitProvider = () => new WholePcLimit { UploadBytesPerSecond = 2048 },
            PcLimitHandler = limit => { applied = true; return limit; },
            PcLimitChangeHandler = change => { applied = true; return WholePcLimit.Off; }
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var reply = await server.ProcessCommandAsync(command, """{"uploadBytesPerSecond":1024}""", CancellationToken.None);
        var read = await server.ProcessCommandAsync("PC_LIMIT", string.Empty, CancellationToken.None);

        Assert.Contains("not running as administrator", reply);
        Assert.False(applied);
        Assert.Contains("\"uploadBytesPerSecond\":2048", read);
    }

    [Fact]
    public async Task AskMode_ReadsForAnyone_ButOnlyAnAdminChangesOrAnswers()
    {
        Assert.False(IpcProtocol.RequiresAdmin("ASK"));
        Assert.False(IpcProtocol.RequiresAdmin("CONNECTIONS"));
        Assert.True(IpcProtocol.RequiresAdmin("SET_ASK_MODE"));
        Assert.True(IpcProtocol.RequiresAdmin("ASK_ANSWER"));

        bool enabled = false;
        AskAnswer? answered = null;
        var controlPlane = new ControlPlaneState
        {
            AskStatusProvider = () => new AskStatus { Enabled = enabled },
            AskModeHandler = on => new AskStatus { Enabled = enabled = on },
            AskAnswerHandler = answer => { answered = answer; return new AskStatus { Enabled = enabled }; }
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var on = await server.ProcessCommandAsync("SET_ASK_MODE", """{"enabled":true}""", CancellationToken.None);
        var read = await server.ProcessCommandAsync("ASK", string.Empty, CancellationToken.None);
        var id = Guid.NewGuid();
        await server.ProcessCommandAsync("ASK_ANSWER", $$"""{"id":"{{id}}","choice":"Block"}""", CancellationToken.None);
        var noId = await server.ProcessCommandAsync("ASK_ANSWER", """{"choice":"Block"}""", CancellationToken.None);
        var noSetting = await server.ProcessCommandAsync("SET_ASK_MODE", "{}", CancellationToken.None);

        Assert.True(enabled);
        Assert.Equal(on, read);
        Assert.Contains("\"enabled\":true", read);
        Assert.Equal(id, answered!.Id);
        Assert.Equal(AskChoice.Block, answered.Choice);
        Assert.Contains("\"error\"", noId);
        Assert.Contains("\"error\"", noSetting);
    }

    [Fact]
    public async Task Connections_OfOneProcessOrAll()
    {
        uint? asked = 0;
        var controlPlane = new ControlPlaneState
        {
            OpenConnectionsProvider = pid => { asked = pid; return [new OpenConnection { ProcessId = 7, RemotePort = 443 }]; }
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var one = await server.ProcessCommandAsync("CONNECTIONS", "7", CancellationToken.None);
        Assert.Equal(7u, asked);
        await server.ProcessCommandAsync("CONNECTIONS", string.Empty, CancellationToken.None);
        Assert.Null(asked);
        var bad = await server.ProcessCommandAsync("CONNECTIONS", "chrome", CancellationToken.None);

        Assert.Contains("\"remotePort\":443", one);
        Assert.Contains("\"error\"", bad);
    }

    [Fact]
    public async Task CloseConnection_TakesOneAsTheListGivesIt()
    {
        OpenConnection? closed = null;
        var controlPlane = new ControlPlaneState
        {
            OpenConnectionsProvider = _ => [new OpenConnection { ProcessId = 7, Protocol = "Tcp", LocalPort = 50123, RemotePort = 443 }],
            CloseConnectionHandler = connection => { closed = connection; return connection.LocalPort == 50123; }
        };
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), "unused", controlPlane);

        var listed = await server.ProcessCommandAsync("CONNECTIONS", "7", CancellationToken.None);
        var one = System.Text.Json.JsonDocument.Parse(listed).RootElement[0].GetRawText();
        var done = await server.ProcessCommandAsync("CLOSE_CONNECTION", one, CancellationToken.None);
        Assert.Equal((7u, 443), (closed!.ProcessId, closed.RemotePort));
        var gone = await server.ProcessCommandAsync("CLOSE_CONNECTION", one.Replace("50123", "50124"), CancellationToken.None);
        var udp = await server.ProcessCommandAsync("CLOSE_CONNECTION", one.Replace("Tcp", "Udp"), CancellationToken.None);

        Assert.DoesNotContain("\"error\"", done);
        Assert.Contains("isn\\u0027t open any more", gone);
        Assert.Contains("only a TCP connection", udp);
    }

    [Fact]
    public async Task AClientPastTheCap_IsToldBusy_AndTheNextOneGetsInOnceThereIsRoom()
    {
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), pipeName, maxClients: 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        var first = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        await first.ConnectAsync(5000, cts.Token);
        var firstReader = new StreamReader(first, Encoding.UTF8);
        var firstWriter = new StreamWriter(first, Encoding.UTF8) { AutoFlush = true };
        await firstWriter.WriteLineAsync("STATUS");
        Assert.DoesNotContain("busy", await firstReader.ReadLineAsync(cts.Token));

        // The one slot is taken, yet there's still an instance to connect to, and it says why.
        Assert.Contains("busy", await SendOnce(pipeName, "STATUS", cts.Token));

        firstWriter.Dispose();
        firstReader.Dispose();
        first.Dispose();

        // The first client's handler lets its slot go once it sees the hang-up.
        string? reply = null;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            reply = await SendOnce(pipeName, "STATUS", cts.Token);
            if (reply is not null && !reply.Contains("busy", StringComparison.Ordinal))
                break;
            await Task.Delay(100, cts.Token);
        }
        Assert.NotNull(reply);
        Assert.DoesNotContain("busy", reply);

        cts.Cancel();
        await serving;
    }

    [Fact]
    public async Task AClientThatSaysNothing_IsClosedAtTheDeadline_AndFreesItsSlot()
    {
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), pipeName, maxClients: 1,
            firstLineDeadline: TimeSpan.FromMilliseconds(300));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var silent = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
        {
            await silent.ConnectAsync(5000, cts.Token);
            using var reader = new StreamReader(silent, Encoding.UTF8);
            // The server hangs up: the read ends with nothing, or with the pipe broken.
            string? said;
            try
            {
                said = await reader.ReadLineAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (IOException)
            {
                said = null;
            }
            Assert.Null(said);
        }

        string? reply = null;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            reply = await SendOnce(pipeName, "STATUS", cts.Token);
            if (reply is not null && !reply.Contains("busy", StringComparison.Ordinal))
                break;
            await Task.Delay(100, cts.Token);
        }
        Assert.NotNull(reply);
        Assert.DoesNotContain("busy", reply);

        cts.Cancel();
        await serving;
    }

    [Fact]
    public async Task ASilentClientWithoutAdminRights_WaitsInTheSlotsLeftForEveryone()
    {
        // Who a client is was known only from its first line, so someone reconnecting in a loop
        // without ever sending one could hold every slot, the ones kept for administrators too.
        using var self = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator);
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), pipeName, maxClients: 3, maxNonAdminClients: 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var silent = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
        {
            await silent.ConnectAsync(5000, cts.Token);

            var reply = await SendOnce(pipeName, "STATUS", cts.Token);

            // Two slots are free, but they're kept for administrators.
            if (elevated)
                Assert.DoesNotContain("busy", reply);
            else
                Assert.Contains("busy", reply);
        }

        cts.Cancel();
        await serving;
    }

    [Fact]
    public async Task AnElevatedClient_GetsAKeptSlot_WhileSilentOnesFillTheRest()
    {
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        int connections = 0;
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), pipeName, maxClients: 3, maxNonAdminClients: 1,
            clientIsElevated: _ => Interlocked.Increment(ref connections) == 3,
            identifyClient: _ => (@"BUILTIN\Administrators", true));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var silent = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
        {
            await silent.ConnectAsync(5000, cts.Token);

            var notElevated = await SendOnce(pipeName, "STATUS", cts.Token);
            var elevatedReply = await SendOnce(pipeName, "STATUS", cts.Token);

            Assert.Contains("busy", notElevated);
            Assert.NotNull(elevatedReply);
            Assert.DoesNotContain("busy", elevatedReply);
        }

        cts.Cancel();
        await serving;
    }

    [Fact]
    public async Task TheClientsProcess_IsKnownAsSoonAsItConnects()
    {
        using var self = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator);
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        using var serverEnd = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connecting = serverEnd.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        await client.ConnectAsync(5000);
        await connecting;

        Assert.Equal((uint)Environment.ProcessId, PipeServer.ClientProcessId(serverEnd));
        Assert.Equal(elevated, PipeServer.IsClientElevated(serverEnd));
    }

    [Fact]
    public async Task AClientComingInOverTheNetwork_IsClosedWithoutAnAnswer()
    {
        // Windows offers a pipe to other PCs over file sharing, so anyone with an account on this one
        // could read from theirs which apps run here and where they connect.
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var logger = new RecordingLogger();
        var server = CreateServer(new RuleEngine(), logger, pipeName);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);
        try
        {
            using var remote = new NamedPipeClientStream("localhost", pipeName, PipeDirection.InOut);
            try
            {
                await remote.ConnectAsync(5000, cts.Token);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                return; // This PC doesn't share files, so nothing reaches the pipe that way.
            }
            string? answer = null;
            try
            {
                using var reader = new StreamReader(remote, Encoding.UTF8);
                using var writer = new StreamWriter(remote, Encoding.UTF8) { AutoFlush = true };
                await writer.WriteLineAsync("RULES");
                answer = await reader.ReadLineAsync(cts.Token);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Closed from the other side.
            }
            Assert.Null(answer);
            Assert.Contains(logger.Messages, m => m.Contains("another PC", StringComparison.Ordinal));

            // One from this PC is still served.
            Assert.Equal("[]", await SendOnce(pipeName, "RULES", cts.Token));
        }
        finally
        {
            await cts.CancelAsync();
            await serving;
        }
    }

    // Another program holds the name: with one instance and no room for more, or with room.
    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task NameTakenAtStart_IsSaidOnce_AndTheServiceTakesItAsSoonAsItsFree(int squattersInstances)
    {
        var squatter = new PipeSquatter(squattersInstances);
        var logger = new RecordingLogger();
        var server = CreateServer(new RuleEngine(), logger, squatter.Name, nameTakenRetry: TimeSpan.FromMilliseconds(50));
        var told = new ConcurrentQueue<string?>();
        server.NameTakenChanged = told.Enqueue;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        while (told.IsEmpty)
            await Task.Delay(10, cts.Token);
        // Several more tries, which have nothing new to say.
        await Task.Delay(300, cts.Token);
        Assert.False(serving.IsCompleted);
        Assert.Contains("already uses the pipe name", Assert.Single(told));
        Assert.Single(logger.Messages, m => m.Contains($"already uses the pipe name {squatter.Name}", StringComparison.Ordinal));

        squatter.Dispose();
        Assert.Equal("[]", await SendOnce(squatter.Name, "RULES", cts.Token));

        Assert.Equal(2, told.Count);
        Assert.Null(told.Last());
        await cts.CancelAsync();
        await serving;
    }

    [Fact]
    public async Task NameTakenAtStart_DoesntHoldUpAServiceStop()
    {
        using var squatter = new PipeSquatter();
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), squatter.Name, nameTakenRetry: TimeSpan.FromMinutes(5));
        var told = new TaskCompletionSource();
        server.NameTakenChanged = _ => told.TrySetResult();
        using var cts = new CancellationTokenSource();
        var serving = server.StartAsync(cts.Token);
        await told.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await cts.CancelAsync();

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ClientsThatHangUpAsTheyConnect_NeverLeaveTheNameFreeToTake()
    {
        // One program connects and hangs up in a loop while another tries to take the name. Between
        // closing one instance and opening the next the service held none, so it could.
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), pipeName, maxClients: 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = server.StartAsync(cts.Token);
        using (var up = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            await up.ConnectAsync(5000, cts.Token);
        using var done = new CancellationTokenSource();
        int taken = 0;
        var taker = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                try
                {
                    PipeServer.CreateSecurePipe(pipeName, firstInstance: true).Dispose();
                    Interlocked.Increment(ref taken);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Still the service's.
                }
            }
        }, cts.Token);

        for (int i = 0; i < 500; i++)
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            await client.ConnectAsync(5000, cts.Token);
        }
        await done.CancelAsync();
        await taker;

        Assert.Equal(0, taken);
        await cts.CancelAsync();
        await serving;
    }

    [Fact]
    public async Task TheRealServer_PassesTheClientsCheck_OnlyWhenItRunsAsAnAdministrator()
    {
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var server = CreateServer(new RuleEngine(), new RecordingLogger(), pipeName);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var app = new OpenNetLimit.UI.Services.PipeClient(pipeName))
            Assert.Equal(TestAccount.IsElevated, await app.ConnectAsync(cts.Token));
        // The other branch, with the account the server runs as standing in for the service's.
        using (var app = new OpenNetLimit.UI.Services.PipeClient(pipeName, TestAccount.Trusts))
        {
            Assert.True(await app.ConnectAsync(cts.Token), app.LastError);
            Assert.Equal("[]", await app.SendCommandAsync("RULES", TimeSpan.FromSeconds(10)));
        }
        var (succeeded, body) = await OpenNetLimit.CLI.LocalPipeTransport.SendCommandAsync("RULES", pipeName, ct: cts.Token,
            trusts: TestAccount.Trusts);
        Assert.True(succeeded);
        Assert.Equal("[]", body);

        await cts.CancelAsync();
        await serving;
    }

    /// <summary>Connects as the UI does, sends one line and reads one back. Null when the pipe closed first.</summary>
    private static async Task<string?> SendOnce(string pipeName, string line, CancellationToken ct)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        await client.ConnectAsync(5000, ct);
        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
        try
        {
            await writer.WriteLineAsync(line);
            return await reader.ReadLineAsync(ct);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static PipeServer CreateServer(RuleEngine rules, RecordingLogger logger, string pipeName,
        ControlPlaneState? controlPlane = null, BandwidthAlertTracker? alerts = null,
        int maxClients = 64, TimeSpan? firstLineDeadline = null, int maxNonAdminClients = 48,
        Func<NamedPipeServerStream, bool>? clientIsElevated = null,
        Func<NamedPipeServerStream, (string Identity, bool IsAdmin)>? identifyClient = null,
        TimeSpan? nameTakenRetry = null)
    {
        var monitor = new TrafficMonitor();
        return new PipeServer(
            monitor,
            rules,
            alerts ?? new BandwidthAlertTracker(monitor),
            controlPlane ?? new ControlPlaneState(),
            new UnusedVerifier(),
            new UnusedGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
            logger)
        {
            PipeName = pipeName,
            MaxClients = maxClients,
            MaxNonAdminClients = maxNonAdminClients,
            FirstLineDeadline = firstLineDeadline ?? TimeSpan.FromSeconds(10),
            ClientIsElevated = clientIsElevated ?? PipeServer.IsClientElevated,
            IdentifyClient = identifyClient ?? PipeServer.IdentifyByToken,
            NameTakenRetry = nameTakenRetry ?? TimeSpan.FromSeconds(5)
        };
    }

    /// <summary>
    /// Answers the Rules tab's commands the way the service's pipe does, past the administrator
    /// check, with <paramref name="rules"/> behind it.
    /// </summary>
    internal static Func<string, Task<string?>> ServeRules(RuleEngine rules)
    {
        var server = CreateServer(rules, new RecordingLogger(), "unused");
        return async command =>
        {
            var parts = command.Split(' ', 2);
            return await server.ProcessCommandAsync(parts[0], parts.Length > 1 ? parts[1] : string.Empty, CancellationToken.None);
        };
    }

    [Fact]
    public async Task RemoveRule_TakesSeveralIds_AndRemovesAllOfThemOrNone()
    {
        var rules = new RuleEngine();
        foreach (var name in new[] { "a", "b", "c" })
            rules.AddRule(new BandwidthRule { ProcessName = name });
        var ids = rules.GetAllRules().Select(r => r.Id).ToList();
        var send = ServeRules(rules);

        Assert.Contains("invalid guid", await send($"REMOVE_RULE {ids[0]} nonsense {ids[1]}"));
        Assert.Contains("invalid guid", await send("REMOVE_RULE  "));
        Assert.Equal(3, rules.GetAllRules().Count);

        Assert.Contains("\"ok\":true", await send($"REMOVE_RULE {ids[0]} {ids[2]}"));
        Assert.Equal("b", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task ReadLineBoundedAsync_RejectsOversizedInputWithoutBufferingEverything()
    {
        using var reader = new StringReader(new string('A', 200) + "\n");
        var (line, tooLong) = await PipeServer.ReadLineBoundedAsync(reader, 64, CancellationToken.None);

        Assert.True(tooLong);
        Assert.Null(line);
    }

    [Fact]
    public async Task ReadLineBoundedAsync_ReadsNormalAndExactLengthLines()
    {
        using var reader = new StringReader("STATUS\r\n" + new string('B', 16) + "\r\n");
        var first = await PipeServer.ReadLineBoundedAsync(reader, 16, CancellationToken.None);
        var second = await PipeServer.ReadLineBoundedAsync(reader, 16, CancellationToken.None);
        var eof = await PipeServer.ReadLineBoundedAsync(reader, 16, CancellationToken.None);

        Assert.Equal(("STATUS", false), first);
        Assert.Equal((new string('B', 16), false), second);
        Assert.Equal((null, false), eof);
    }

    private sealed class RecordingLogger : ILogger<PipeServer>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class UnusedVerifier : IProcessVerifier
    {
        public Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() => [];
    }

    private sealed class UnusedGeoIpResolver : IGeoIpResolver
    {
        public Task<GeoIpInfo> ResolveAsync(IPAddress ipAddress, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public GeoIpInfo? GetCached(IPAddress ipAddress) => null;

        public IReadOnlyList<GeoIpInfo> GetCachedResults() => [];
    }
}
