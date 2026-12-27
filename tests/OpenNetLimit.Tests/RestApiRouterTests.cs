using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using OpenNetLimit.Service.Storage;
using Xunit;

namespace OpenNetLimit.Tests;

public class RestApiRouterTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task LocalRead_AllowsStatusWithoutApiKey()
    {
        var (_, _, router) = CreateRouter();

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/status",
            string.Empty,
            string.Empty,
            IsLoopback: true,
            ApiKey: null));

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("\"running\":true", response.Body);
    }

    [Theory]
    [InlineData("stay=true", true)]
    [InlineData("", false)]
    public async Task Pause_PassesTheStayChoiceAndReturnsTheStatus(string query, bool expectedStay)
    {
        bool? stay = null;
        var (_, _, router) = CreateRouter("secret", pause: (stayPaused, _) =>
        {
            stay = stayPaused;
            return Task.FromResult(new DiagnosticInfo { Paused = true, StayPaused = stayPaused, DriverLoadedReason = "held" });
        });

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", "/api/v1/engine/pause", query, string.Empty, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(expectedStay, stay);
        Assert.Contains("\"paused\":true", response.Body);
        Assert.Contains("\"driverLoadedReason\":\"held\"", response.Body);
    }

    [Theory]
    [InlineData("forMinutes=15", 15)]
    [InlineData("forMinutes=1440", 1440)]
    [InlineData("forMinutes=0", null)]
    [InlineData("forMinutes=1441", null)]
    [InlineData("forMinutes=soon", null)]
    [InlineData("forMinutes=15&stay=true", null)]
    public async Task ATimedPause_TakesOneMinuteToADay_AndNeverStaysAfterARestart(string query, int? minutes)
    {
        TimeSpan? asked = null;
        var (_, _, router) = CreateRouter("secret", configure: control => control.TimedPauseHandler = (wait, _) =>
        {
            asked = wait;
            return Task.FromResult(new DiagnosticInfo { Paused = true, PausedUntil = new DateTime(2026, 12, 27, 12, 15, 0, DateTimeKind.Utc) });
        });

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", "/api/v1/engine/pause", query, string.Empty, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(minutes is null ? 400 : 200, response.StatusCode);
        Assert.Equal(minutes is { } m ? TimeSpan.FromMinutes(m) : (TimeSpan?)null, asked);
        if (minutes is not null)
            Assert.Contains("\"pausedUntil\":\"2026-12-27T12:15:00Z\"", response.Body);
    }

    [Fact]
    public async Task Resume_ReturnsTheStatus()
    {
        var (_, _, router) = CreateRouter("secret",
            resume: _ => Task.FromResult(new DiagnosticInfo { Running = true }));

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", "/api/v1/engine/resume", string.Empty, string.Empty, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("\"running\":true", response.Body);
        Assert.Contains("\"paused\":false", response.Body);
    }

    [Theory]
    [InlineData("/api/v1/engine/pause")]
    [InlineData("/api/v1/engine/resume")]
    public async Task PauseAndResume_NeedTheApiKeyEvenLocally(string path)
    {
        bool called = false;
        var (_, _, router) = CreateRouter("secret",
            pause: (_, _) => { called = true; return Task.FromResult(new DiagnosticInfo()); },
            resume: _ => { called = true; return Task.FromResult(new DiagnosticInfo()); });

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", path, string.Empty, string.Empty, IsLoopback: true, ApiKey: null));

        Assert.Equal(401, response.StatusCode);
        Assert.False(called);
    }

    [Theory]
    [InlineData("/api/v1/engine/pause")]
    [InlineData("/api/v1/engine/resume")]
    public async Task PauseAndResume_BeforeTheEngineIsUp_Answer503(string path)
    {
        var (_, _, router) = CreateRouter("secret");

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", path, string.Empty, string.Empty, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(503, response.StatusCode);
        Assert.Contains("engine control unavailable", response.Body);
    }

    [Fact]
    public async Task RemoteRead_RequiresConfiguredApiKey()
    {
        var (_, _, router) = CreateRouter();

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/status",
            string.Empty,
            string.Empty,
            IsLoopback: false,
            ApiKey: null));

        Assert.Equal(403, response.StatusCode);
        Assert.Contains("api key not configured", response.Body);
    }

    [Fact]
    public async Task LocalMutation_RequiresApiKey()
    {
        var (_, _, router) = CreateRouter();
        var body = JsonSerializer.Serialize(new BandwidthRule { ProcessName = "chrome" }, JsonOptions);

        var response = await router.HandleAsync(new RestApiRequest(
            "POST",
            "/api/v1/rules",
            string.Empty,
            body,
            IsLoopback: true,
            ApiKey: null));

        Assert.Equal(403, response.StatusCode);
    }

    [Fact]
    public async Task MutationWithKey_AddsRule()
    {
        var (_, rules, router) = CreateRouter("secret");
        var body = JsonSerializer.Serialize(new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 100_000
        }, JsonOptions);

        var response = await router.HandleAsync(new RestApiRequest(
            "POST",
            "/api/v1/rules",
            string.Empty,
            body,
            IsLoopback: true,
            ApiKey: "secret"));

        Assert.Equal(201, response.StatusCode);
        Assert.Single(rules.GetAllRules());
        Assert.Equal("chrome", rules.GetAllRules()[0].ProcessName);
    }

    // A service that didn't load the rules took changes it then lost on the next save. Every
    // change route is refused, edits, deletes and a replacing import as well as adds, for
    // rules and alerts both.
    [Theory]
    [InlineData("POST", "/api/v1/rules", "", """{"processName":"steam"}""")]
    [InlineData("PUT", "/api/v1/rules/{rule}", "", """{"processName":"steam"}""")]
    [InlineData("DELETE", "/api/v1/rules/{rule}", "", "")]
    [InlineData("POST", "/api/v1/rules/import", "", """[{"processName":"steam"}]""")]
    [InlineData("POST", "/api/v1/rules/import", "?replace=true", """[{"processName":"steam"}]""")]
    [InlineData("POST", "/API/V1/ALERTS/RULES", "", """{"processName":"steam","thresholdBytesPerSecond":1024}""")]
    [InlineData("PUT", "/api/v1/alerts/rules/{alert}", "", """{"processName":"steam","thresholdBytesPerSecond":1024}""")]
    [InlineData("DELETE", "/api/v1/alerts/rules/{alert}", "", "")]
    public async Task Change_WhileChangesAreRefused_Answers503AndChangesNothing(string method, string path, string query, string body)
    {
        var alerts = new BandwidthAlertTracker(new TrafficMonitor());
        var (_, rules, router) = CreateRouter("secret", changesRefused: "not running as administrator", alerts: alerts);
        var rule = new BandwidthRule { ProcessName = "chrome" };
        rules.AddRule(rule);
        var alert = new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 };
        alerts.AddRule(alert);
        string State() => rules.ExportRules() + string.Join(",",
            alerts.GetRules().Select(a => $"{a.Id}:{a.ProcessName}:{a.ThresholdBytesPerSecond}"));
        var before = State();

        var response = await router.HandleAsync(new RestApiRequest(method,
            path.Replace("{rule}", rule.Id.ToString()).Replace("{alert}", alert.Id.ToString()),
            query, body, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(503, response.StatusCode);
        Assert.Contains("not running as administrator", response.Body);
        Assert.Equal(before, State());
    }

    [Fact]
    public async Task PutAlertRule_OfOneDeletedElsewhere_IsNotFound_AndDoesntBringItBack()
    {
        var alerts = new BandwidthAlertTracker(new TrafficMonitor());
        var (_, _, router) = CreateRouter("secret", alerts: alerts);

        var response = await router.HandleAsync(new RestApiRequest("PUT", $"/api/v1/alerts/rules/{Guid.NewGuid()}", string.Empty,
            """{"processName":"steam","thresholdBytesPerSecond":1024}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(404, response.StatusCode);
        Assert.Contains(IpcProtocol.AlertRuleNotFound, response.Body);
        Assert.Empty(alerts.GetRules());
    }

    [Theory]
    [InlineData("""{"processName":"steam"}""", "thresholdBytesPerSecond")]
    [InlineData("""{"processName":"steam","thresholdBytesPerSecond":1024,"direction":9}""", "direction")]
    public async Task AnAlertRuleThatCouldNeverGoOff_IsABadRequest(string body, string names)
    {
        var alerts = new BandwidthAlertTracker(new TrafficMonitor());
        var saved = new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 };
        alerts.AddRule(saved);
        var (_, _, router) = CreateRouter("secret", alerts: alerts);

        var added = await router.HandleAsync(new RestApiRequest("POST", "/api/v1/alerts/rules", string.Empty, body, IsLoopback: true, ApiKey: "secret"));
        var changed = await router.HandleAsync(new RestApiRequest("PUT", $"/api/v1/alerts/rules/{saved.Id}", string.Empty, body, IsLoopback: true, ApiKey: "secret"));

        Assert.All(new[] { added, changed }, response =>
        {
            Assert.Equal(400, response.StatusCode);
            Assert.Contains(names, response.Body);
        });
        Assert.Equal("Big download", Assert.Single(alerts.GetRules()).Name);
    }

    [Fact]
    public async Task RuleList_WhileChangesAreRefused_StillAnswers()
    {
        var (_, _, router) = CreateRouter("secret", changesRefused: "not running as administrator");

        var response = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/rules", string.Empty, string.Empty, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/v1/rules", """{"downloadBytesPerSecond":1024}""")]
    [InlineData("POST", "/api/v1/rules/import", """[{"action":1}]""")]
    public async Task RuleWithoutAProgram_IsABadRequest(string method, string path, string body)
    {
        var (_, rules, router) = CreateRouter("secret");

        var response = await router.HandleAsync(new RestApiRequest(method, path, string.Empty, body, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("ProcessName or ProcessPath", response.Body);
        Assert.Empty(rules.GetAllRules());
    }

    [Fact]
    public async Task AQuotasResetDay_IsTakenAndSentBack_AndOneNoMonthHasIsRefused()
    {
        var (_, rules, router) = CreateRouter("secret");
        Task<RestApiResponse> Send(string method, string quota) => router.HandleAsync(new RestApiRequest(method, "/api/v1/rules", string.Empty,
            $$"""{"processName":"steam","quota":{"limitBytes":1000,"period":"Monthly"{{quota}}} }""", IsLoopback: true, ApiKey: "secret"));

        var refused = await Send("POST", ",\"resetDay\":32");
        Assert.Equal(400, refused.StatusCode);
        Assert.Contains("from 1 to 31", refused.Body);
        Assert.Empty(rules.GetAllRules());

        var taken = await Send("POST", ",\"resetDay\":15");
        var without = await Send("POST", "");
        Assert.True(taken.StatusCode is 200 or 201, taken.Body);
        Assert.True(without.StatusCode is 200 or 201, without.Body);
        Assert.Equal([15, 1], rules.GetAllRules().Select(rule => rule.Quota!.ResetDay));
        Assert.Contains("\"resetDay\":15", (await Send("GET", "")).Body.Replace(" ", ""));
    }

    [Fact]
    public async Task ARulesPorts_AreTakenAsANumberOrText_AndSentBackTheSameWay()
    {
        var (_, rules, router) = CreateRouter("secret");
        Task<RestApiResponse> Send(string method, string ports) => router.HandleAsync(new RestApiRequest(method, "/api/v1/rules", string.Empty,
            $$"""{"processName":"steam","remotePortFilter":{{ports}}}""", IsLoopback: true, ApiKey: "secret"));

        foreach (var (ports, why) in new[]
        {
            ("\"8100-8000\"", "backwards"), ("\"80, 70000\"", "Port 70000 doesn't exist"), ("70000", "Port 70000 doesn't exist"),
            ("\"http\"", "isn't a port"), ("\"\"", "is empty"), ("true", "like 443")
        })
        {
            var refused = await Send("POST", ports);
            Assert.Equal(400, refused.StatusCode);
            Assert.Contains(why, System.Text.Json.JsonDocument.Parse(refused.Body).RootElement.GetProperty("error").GetString());
        }
        Assert.Empty(rules.GetAllRules());

        Assert.True((await Send("POST", "443")).StatusCode is 200 or 201);
        Assert.True((await Send("POST", "\"80,443,8000-8100\"")).StatusCode is 200 or 201);
        using var list = System.Text.Json.JsonDocument.Parse((await Send("GET", "0")).Body);
        Assert.Equal(["443", "\"80, 443, 8000-8100\""],
            list.RootElement.EnumerateArray().Select(rule => rule.GetProperty("remotePortFilter").GetRawText()));
    }

    [Fact]
    public async Task PutRule_ThatDropsItsProgram_IsABadRequest_AndChangesNothing()
    {
        var (_, rules, router) = CreateRouter("secret");
        var rule = new BandwidthRule { ProcessName = "chrome" };
        rules.AddRule(rule);

        var response = await router.HandleAsync(new RestApiRequest("PUT", $"/api/v1/rules/{rule.Id}", string.Empty,
            """{"processPath":""}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("ProcessName or ProcessPath", response.Body);
        Assert.Equal("chrome", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task PutRule_OfARuleDeletedElsewhere_IsNotFound_AndDoesntBringItBack()
    {
        var (_, rules, router) = CreateRouter("secret");
        var rule = new BandwidthRule { ProcessName = "chrome" };
        rules.AddRule(rule);
        rules.RemoveRule(rule.Id);

        var response = await router.HandleAsync(new RestApiRequest("PUT", $"/api/v1/rules/{rule.Id}", string.Empty,
            """{"processName":"chrome","enabled":false}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(404, response.StatusCode);
        Assert.Contains(OpenNetLimit.Core.IPC.IpcProtocol.RuleNotFound, response.Body);
        Assert.Empty(rules.GetAllRules());
    }

    [Fact]
    public async Task AddRule_NamedWithExe_MatchesTheApp()
    {
        var (_, rules, router) = CreateRouter("secret");

        var response = await router.HandleAsync(new RestApiRequest(
            "POST",
            "/api/v1/rules",
            string.Empty,
            """{"processName":"steam.exe","downloadBytesPerSecond":100000}""",
            IsLoopback: true,
            ApiKey: "secret"));

        Assert.Equal(201, response.StatusCode);
        Assert.NotNull(rules.FindMatchingRule("steam", @"C:\Games\Steam\steam.exe"));
    }

    [Fact]
    public async Task HourlyStats_ForANameWithExe_ReturnThatAppsHistory()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        using (var stats = new TrafficStatsDb(dbPath))
        {
            stats.RecordUsage(TrafficStatsDbTests.Usage(("steam", 4096, 0)));
            var (_, _, router) = CreateRouter(stats: stats);

            var response = await router.HandleAsync(new RestApiRequest(
                "GET",
                "/api/v1/stats/hourly",
                "processName=steam.exe&hours=1",
                string.Empty,
                IsLoopback: true,
                ApiKey: null));

            Assert.Equal(200, response.StatusCode);
            Assert.Contains("\"bytesReceived\":4096", response.Body);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            File.Delete(file);
    }

    [Theory]
    [InlineData("hourly", "Steam", "STEAM.exe")]
    [InlineData("daily", "Steam", "steam")]
    [InlineData("hourly", "Big & Tall Sync", "big & tall sync.exe")]
    [InlineData("daily", "Big & Tall Sync", "Big & Tall Sync")]
    public async Task CliStats_ForAnApp_FindItsHistoryWhateverTheCaseOrSpelling(string period, string recorded, string typed)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"onl_test_{Guid.NewGuid()}.db");
        using (var stats = new TrafficStatsDb(dbPath))
        {
            stats.RecordUsage(TrafficStatsDbTests.Usage((recorded, 4096, 0), ("other", 9999, 0)));
            var (_, _, router) = CreateRouter(stats: stats);
            var path = OpenNetLimit.CLI.Program.StatsPath([period, "--process", typed], TextWriter.Null)!;
            var question = path.IndexOf('?');

            var response = await router.HandleAsync(new RestApiRequest(
                "GET", path[..question], path[(question + 1)..], string.Empty, IsLoopback: true, ApiKey: null));

            Assert.Equal(200, response.StatusCode);
            Assert.Contains("\"bytesReceived\":4096", response.Body);
            Assert.DoesNotContain("9999", response.Body);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            File.Delete(file);
    }

    [Theory]
    [InlineData("Limit", RuleAction.Limit)]
    [InlineData("block", RuleAction.Block)]
    [InlineData("ALLOW", RuleAction.Allow)]
    public async Task AddRule_AcceptsTheActionNameTheCliSends(string action, RuleAction expected)
    {
        var (_, rules, router) = CreateRouter("secret");
        // The body `onl rules add --process curl --download 256 --action <name>` posts.
        var body = $$"""{"processName":"curl","downloadBytesPerSecond":262144,"action":"{{action}}","name":"curl limit"}""";

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", "/api/v1/rules", string.Empty, body, IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(201, response.StatusCode);
        var rule = Assert.Single(rules.GetAllRules());
        Assert.Equal(expected, rule.Action);
        Assert.Equal(262144, rule.DownloadBytesPerSecond);
    }

    [Fact]
    public async Task AddRule_UnknownActionName_SaysWhichNamesWork()
    {
        var (_, rules, router) = CreateRouter("secret");

        var response = await router.HandleAsync(new RestApiRequest(
            "POST", "/api/v1/rules", string.Empty, """{"processName":"curl","action":"Throttle"}""",
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("Limit, Block, Allow", response.Body);
        Assert.Empty(rules.GetAllRules());
    }

    [Fact]
    public async Task Rules_StillListActionsAsNumbers()
    {
        var (_, rules, router) = CreateRouter("secret");
        rules.AddRule(new BandwidthRule { ProcessName = "curl", Action = RuleAction.Block });

        var response = await router.HandleAsync(new RestApiRequest(
            "GET", "/api/v1/rules", string.Empty, string.Empty, IsLoopback: true, ApiKey: null));

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("\"action\":1", response.Body);
    }

    [Fact]
    public async Task PutRule_UsesPathId()
    {
        var (_, rules, router) = CreateRouter("secret");
        var id = Guid.NewGuid();
        rules.AddRule(new BandwidthRule { Id = id, ProcessName = "chrome" });
        var body = JsonSerializer.Serialize(new BandwidthRule
        {
            Id = Guid.NewGuid(),
            ProcessName = "firefox",
            UploadBytesPerSecond = 50_000
        }, JsonOptions);

        var response = await router.HandleAsync(new RestApiRequest(
            "PUT",
            $"/api/v1/rules/{id}",
            string.Empty,
            body,
            IsLoopback: true,
            ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        var rule = rules.GetRule(id);
        Assert.NotNull(rule);
        Assert.Equal("firefox", rule.ProcessName);
        Assert.Equal(50_000, rule.UploadBytesPerSecond);
    }

    [Fact]
    public async Task DeleteRule_RemovesRule()
    {
        var (_, rules, router) = CreateRouter("secret");
        var rule = new BandwidthRule { ProcessName = "chrome" };
        rules.AddRule(rule);

        var response = await router.HandleAsync(new RestApiRequest(
            "DELETE",
            $"/api/v1/rules/{rule.Id}",
            string.Empty,
            string.Empty,
            IsLoopback: true,
            ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Empty(rules.GetAllRules());
    }

    [Fact]
    public async Task StatsUnavailable_ReturnsServiceUnavailable()
    {
        var (_, _, router) = CreateRouter();

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/stats/top",
            string.Empty,
            string.Empty,
            IsLoopback: true,
            ApiKey: null));

        Assert.Equal(503, response.StatusCode);
    }

    [Fact]
    public async Task Verification_RequiresKeyEvenOnLoopback()
    {
        var (_, _, router) = CreateRouter();

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/verification",
            "?path=C%3A%5CTools%5Capp.exe",
            string.Empty,
            IsLoopback: true,
            ApiKey: null));

        Assert.Equal(403, response.StatusCode);
    }

    [Fact]
    public async Task Verification_WithKeyReturnsVerifierResult()
    {
        var verifier = new StubVerifier();
        var (_, _, router) = CreateRouter("secret", verifier);

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/verification",
            "?path=C%3A%5CTools%5Capp.exe",
            string.Empty,
            IsLoopback: true,
            ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(@"C:\Tools\app.exe", verifier.LastPath);
        Assert.Contains("\"status\":4", response.Body);
    }

    [Fact]
    public async Task GeoIp_RequiresKeyEvenOnLoopback()
    {
        var (_, _, router) = CreateRouter();

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/geoip",
            "?ip=8.8.8.8",
            string.Empty,
            IsLoopback: true,
            ApiKey: null));

        Assert.Equal(403, response.StatusCode);
    }

    [Fact]
    public async Task GeoIp_WithKeyReturnsResolverResult()
    {
        var geo = new StubGeoIpResolver();
        var (_, _, router) = CreateRouter("secret", geoIpResolver: geo);

        var response = await router.HandleAsync(new RestApiRequest(
            "GET",
            "/api/v1/geoip",
            "?ip=8.8.8.8",
            string.Empty,
            IsLoopback: true,
            ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("8.8.8.8", geo.LastIp);
        Assert.Contains("\"countryCode\":\"US\"", response.Body);
    }

    [Fact]
    public void FormatStatsCsv_QuotesFieldsWithCommasAndQuotes()
    {
        var csv = RestApiRouter.FormatStatsCsv(
        [
            new OpenNetLimit.Service.Storage.TrafficStatEntry
            {
                ProcessName = "app, \"beta\"",
                Period = "2026-12-18T10",
                BytesReceived = 1024,
                BytesSent = 512
            }
        ]);

        Assert.Contains("process_name,period,bytes_received,bytes_sent,internet_received,internet_sent,local_received,local_sent", csv);
        Assert.Contains("\"app, \"\"beta\"\"\",2026-12-18T10,1024,512,,,,", csv);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")", "\"'=HYPERLINK(\"\"http://x\"\")\"")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tapp", "'\tapp")]
    [InlineData("chrome", "chrome")]
    [InlineData("my-app", "my-app")]
    public void EscapeCsv_MakesAFieldThatStartsLikeAFormulaPlainText(string value, string expected)
    {
        // A process name is whatever its file is called, and the export opens in a spreadsheet.
        Assert.Equal(expected, RestApiRouter.EscapeCsv(value));
    }

    [Fact]
    public async Task PcLimit_PutThenGet_GivesTheSameLimit()
    {
        var current = WholePcLimit.Off;
        var (_, _, router) = CreateRouter("secret", pcLimit: () => current, setPcLimit: limit => current = limit);

        var put = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/pc-limit", string.Empty,
            """{"downloadBytesPerSecond":1048576,"uploadBytesPerSecond":262144}""", IsLoopback: true, ApiKey: "secret"));
        var get = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/pc-limit", string.Empty, string.Empty,
            IsLoopback: true, ApiKey: null));

        Assert.Equal(200, put.StatusCode);
        Assert.Equal(200, get.StatusCode);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 1_048_576, UploadBytesPerSecond = 262_144 }, current);
        Assert.Equal(put.Body, get.Body);
        Assert.DoesNotContain("isOff", get.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PcLimit_TakesFieldNamesInAnyCase()
    {
        var current = WholePcLimit.Off;
        var (_, _, router) = CreateRouter("secret", pcLimit: () => current, setPcLimit: limit => current = limit);

        var put = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/pc-limit", string.Empty,
            """{"DownloadBytesPerSecond":2048,"IncludeLan":true}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, put.StatusCode);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 2048, IncludeLan = true }, current);
    }

    [Fact]
    public async Task PcLimit_Delete_TurnsItOffAndKeepsTheLanChoice()
    {
        var current = new WholePcLimit { DownloadBytesPerSecond = 1024, UploadBytesPerSecond = 2048, IncludeLan = true };
        var (_, _, router) = CreateRouter("secret", pcLimit: () => current, setPcLimit: limit => current = limit);

        var response = await router.HandleAsync(new RestApiRequest("DELETE", "/api/v1/pc-limit", string.Empty, string.Empty,
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(new WholePcLimit { IncludeLan = true }, current);
    }

    [Fact]
    public async Task PcLimit_Delete_LeavesTheLanChoiceToWhateverItIsThen()
    {
        // It read the LAN choice, then set the whole limit, so a change to it that landed in
        // between was undone.
        WholePcLimitChange? sent = null;
        var (_, _, router) = CreateRouter("secret", changePcLimit: change => { sent = change; return WholePcLimit.Off; });

        await router.HandleAsync(new RestApiRequest("DELETE", "/api/v1/pc-limit", string.Empty, string.Empty,
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(new WholePcLimitChange { DownloadBytesPerSecond = 0, UploadBytesPerSecond = 0 }, sent);
    }

    [Fact]
    public async Task PcLimit_Patch_ChangesOnlyWhatItGives()
    {
        var current = new WholePcLimit { DownloadBytesPerSecond = 1024, UploadBytesPerSecond = 2048, IncludeLan = true };
        var (_, _, router) = CreateRouter("secret", pcLimit: () => current, setPcLimit: limit => current = limit);

        var response = await router.HandleAsync(new RestApiRequest("PATCH", "/api/v1/pc-limit", string.Empty,
            """{"UploadBytesPerSecond":0}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(new WholePcLimit { DownloadBytesPerSecond = 1024, IncludeLan = true }, current);
        Assert.Contains("\"downloadBytesPerSecond\":1024", response.Body);
    }

    [Theory]
    [InlineData("{}", "give downloadBytesPerSecond, uploadBytesPerSecond, includeLan or followLine")]
    [InlineData("""{"downloadBytesPerSecond":null}""", "be null. Leave it out")]
    [InlineData("""{"downloadBytesPerSecond":-5}""", "negative")]
    [InlineData("""{"DownloadBytes":1048576}""", "DownloadBytes")]
    public async Task PcLimit_PatchThatIsntAChange_IsABadRequest(string body, string why)
    {
        var applied = false;
        var (_, _, router) = CreateRouter("secret", changePcLimit: change => { applied = true; return WholePcLimit.Off; });

        var response = await router.HandleAsync(new RestApiRequest("PATCH", "/api/v1/pc-limit", string.Empty, body,
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(400, response.StatusCode);
        Assert.Contains(why, response.Body);
        Assert.False(applied);
    }

    [Theory]
    [InlineData("""{"uploadBytesPerSecond":-5}""", "negative")]
    [InlineData("""{"uploadBytesPerSecond":""", "invalid JSON")]
    [InlineData("null", "invalid whole-PC limit")]
    [InlineData("{}", "give downloadBytesPerSecond")]
    [InlineData("""{"includeLan":true}""", "give downloadBytesPerSecond")]
    [InlineData("""{"DownloadBytes":1048576}""", "DownloadBytes")]
    [InlineData("""{"downloadBytesPerSecond":"fast"}""", "invalid JSON")]
    public async Task PcLimit_ThatIsntALimit_IsABadRequest(string body, string why)
    {
        var applied = false;
        var (_, _, router) = CreateRouter("secret", setPcLimit: limit => { applied = true; return limit; });

        var response = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/pc-limit", string.Empty, body,
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(400, response.StatusCode);
        Assert.Contains(why, response.Body);
        Assert.False(applied);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task PcLimit_ChangeWithoutTheKey_IsRefusedEvenLocally(string method)
    {
        var applied = false;
        var (_, _, router) = CreateRouter("secret", setPcLimit: limit => { applied = true; return limit; });

        var response = await router.HandleAsync(new RestApiRequest(method, "/api/v1/pc-limit", string.Empty,
            """{"downloadBytesPerSecond":1024}""", IsLoopback: true, ApiKey: null));

        Assert.Equal(401, response.StatusCode);
        Assert.False(applied);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task PcLimit_WhileChangesAreRefused_Answers503ButStillReads(string method)
    {
        var applied = false;
        var (_, _, router) = CreateRouter("secret", changesRefused: "not running as administrator",
            pcLimit: () => new WholePcLimit { DownloadBytesPerSecond = 4096 },
            setPcLimit: limit => { applied = true; return limit; });

        var change = await router.HandleAsync(new RestApiRequest(method, "/api/v1/pc-limit", string.Empty,
            """{"downloadBytesPerSecond":1024}""", IsLoopback: true, ApiKey: "secret"));
        var read = await router.HandleAsync(new RestApiRequest("GET", "/api/v1/pc-limit", string.Empty, string.Empty,
            IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(503, change.StatusCode);
        Assert.Contains("not running as administrator", change.Body);
        Assert.False(applied);
        Assert.Equal(200, read.StatusCode);
        Assert.Contains("\"downloadBytesPerSecond\":4096", read.Body);
    }

    [Fact]
    public async Task PcLimit_BeforeTheEngineIsUp_Answers503()
    {
        var (_, _, router) = CreateRouter("secret");

        var response = await router.HandleAsync(new RestApiRequest("PUT", "/api/v1/pc-limit", string.Empty,
            """{"downloadBytesPerSecond":1024}""", IsLoopback: true, ApiKey: "secret"));

        Assert.Equal(503, response.StatusCode);
        Assert.Contains("engine control unavailable", response.Body);
    }

    [Fact]
    public void Options_RemoteModeKeepsWildcardListenerPrefix()
    {
        var options = RestApiOptions.Create(
            "http://+:47719/",
            apiKey: "secret",
            remoteRequested: true,
            disabled: false);

        Assert.True(options.RemoteEnabled);
        Assert.Contains("http://+:47719/", options.Urls);
    }

    [Fact]
    public void Options_WithoutRemoteKeyFallsBackToLoopback()
    {
        var options = RestApiOptions.Create(
            "http://+:47719/",
            apiKey: null,
            remoteRequested: true,
            disabled: false);

        Assert.False(options.RemoteEnabled);
        Assert.Equal(RestApiOptions.DefaultUrl, Assert.Single(options.Urls));
    }

    [Fact]
    public async Task AProfileNamedPcLimit_CanBeDeleted_AndItsOwnLimitAndAnothersCleared()
    {
        var calls = new List<string>();
        var (_, _, router) = CreateRouter("secret", configure: control =>
        {
            control.ProfileDeleteHandler = name => { calls.Add($"delete {name}"); return new ProfilesSnapshot(); };
            control.ProfilePcLimitHandler = (name, limit) => { calls.Add($"limit {name} {limit is null}"); return new ProfilesSnapshot(); };
        });
        Task<RestApiResponse> Delete(string path) =>
            router.HandleAsync(new RestApiRequest("DELETE", path, string.Empty, string.Empty, IsLoopback: true, ApiKey: "secret"));

        // It answered 500 here: the name between /profiles/ and /pc-limit was a reversed range.
        Assert.Equal(200, (await Delete("/api/v1/profiles/pc-limit")).StatusCode);
        Assert.Equal(200, (await Delete("/api/v1/profiles/x/pc-limit")).StatusCode);
        Assert.Equal(200, (await Delete("/api/v1/profiles/pc-limit/pc-limit")).StatusCode);

        Assert.Equal(["delete pc-limit", "limit x True", "limit pc-limit True"], calls);
        // onl's way when the API turns it down, over the pipe.
        Assert.Equal("""DELETE_PROFILE {"name":"pc-limit"}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/profiles/pc-limit"));
        Assert.Equal("""SET_PROFILE_PC_LIMIT {"name":"x","limit":null}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/profiles/x/pc-limit"));
        Assert.Equal("""SET_PROFILE_PC_LIMIT {"name":"pc-limit","limit":null}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/profiles/pc-limit/pc-limit"));
    }

    [Fact]
    public async Task TriggersWithoutAProfileName_AreNotFound_AndAProfilesTriggersStillSet()
    {
        var calls = new List<string>();
        var (_, _, router) = CreateRouter("secret", configure: control =>
            control.ProfileTriggersHandler = (name, _) => { calls.Add(name); return new ProfilesSnapshot(); });
        Task<RestApiResponse> Put(string path) =>
            router.HandleAsync(new RestApiRequest("PUT", path, string.Empty, "{}", IsLoopback: true, ApiKey: "secret"));

        // It answered 500 here: the name between /profiles/ and /triggers was a reversed range.
        Assert.Equal(404, (await Put("/api/v1/profiles/triggers")).StatusCode);
        Assert.Equal(200, (await Put("/api/v1/profiles/x/triggers")).StatusCode);
        Assert.Equal(["x"], calls);
        // The pipe mapping threw on the same path; now it has no command for it.
        Assert.Null(OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Put, "/api/v1/profiles/triggers", "{}"));
        Assert.Equal("""SET_PROFILE_TRIGGERS {"name":"x"}""",
            OpenNetLimit.CLI.LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Put, "/api/v1/profiles/x/triggers", "{}"));
    }

    internal static (ITrafficMonitor Monitor, RuleEngine Rules, RestApiRouter Router) CreateRouter(
        string? apiKey = null,
        IProcessVerifier? verifier = null,
        IGeoIpResolver? geoIpResolver = null,
        TrafficStatsDb? stats = null,
        Func<bool, CancellationToken, Task<DiagnosticInfo>>? pause = null,
        Func<CancellationToken, Task<DiagnosticInfo>>? resume = null,
        string? changesRefused = null,
        Func<WholePcLimit>? pcLimit = null,
        Func<WholePcLimit, WholePcLimit>? setPcLimit = null,
        BandwidthAlertTracker? alerts = null,
        Func<WholePcLimitChange, WholePcLimit>? changePcLimit = null,
        Action<ControlPlaneState>? configure = null)
    {
        // Like the service: a change applies to the limit in effect, then is set like a whole one.
        if (changePcLimit is null && setPcLimit is not null)
            changePcLimit = change => setPcLimit(change.ApplyTo(pcLimit?.Invoke() ?? WholePcLimit.Off));
        var monitor = new TrafficMonitor();
        var rules = new RuleEngine();
        var alertTracker = alerts ?? new BandwidthAlertTracker(monitor);
        var controlPlane = new ControlPlaneState
        {
            ChangesRefused = changesRefused,
            DiagnosticProvider = () => new DiagnosticInfo
            {
                Running = true,
                ActiveRules = rules.GetAllRules().Count,
                StartedAt = DateTime.UtcNow
            },
            StatsProvider = stats,
            PauseHandler = pause,
            ResumeHandler = resume,
            PcLimitProvider = pcLimit,
            PcLimitHandler = setPcLimit,
            PcLimitChangeHandler = changePcLimit
        };
        configure?.Invoke(controlPlane);
        var options = new RestApiOptions { ApiKey = apiKey };
        return (monitor, rules, new RestApiRouter(
            monitor,
            rules,
            alertTracker,
            controlPlane,
            options,
            verifier ?? new StubVerifier(),
            geoIpResolver ?? new StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance)));
    }

    internal sealed class StubVerifier : IProcessVerifier
    {
        public string? LastPath { get; private set; }

        public Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default)
        {
            LastPath = processPath;
            return Task.FromResult(new ProcessVerificationInfo
            {
                ProcessPath = processPath,
                Sha256 = "abc",
                Status = ProcessVerificationStatus.Clean,
                Harmless = 1
            });
        }

        public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() => [];
    }

    internal sealed class StubGeoIpResolver : IGeoIpResolver
    {
        public string? LastIp { get; private set; }

        public Task<GeoIpInfo> ResolveAsync(System.Net.IPAddress ipAddress, CancellationToken ct = default)
        {
            LastIp = ipAddress.ToString();
            return Task.FromResult(new GeoIpInfo
            {
                IpAddress = LastIp,
                Status = GeoIpStatus.Located,
                CountryName = "United States",
                CountryCode = "US",
                CityName = "Mountain View"
            });
        }

        public GeoIpInfo? GetCached(System.Net.IPAddress ipAddress) => null;

        public IReadOnlyList<GeoIpInfo> GetCachedResults() => [];
    }
}
