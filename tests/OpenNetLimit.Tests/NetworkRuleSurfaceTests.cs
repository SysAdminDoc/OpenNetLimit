using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

/// <summary>Rules that follow the network, through the API, the pipe, onl and the diagnostics bundle.</summary>
public sealed class NetworkRuleSurfaceTests
{
    private static readonly NetworkState Hotspot = new() { Metered = true, NetworkNames = ["Phone hotspot"] };

    [Fact]
    public async Task TheApi_AddsListsUpdatesAndExportsTheCondition()
    {
        var (_, rules, router) = RestApiRouterTests.CreateRouter("secret");

        var added = await Send(router, "POST", "/api/v1/rules",
            """{"processName":"steam","downloadBytesPerSecond":65536,"meteredOnly":true,"networkNames":["Phone hotspot"]}""");
        var rule = Assert.Single(rules.GetAllRules());
        var updated = await Send(router, "PUT", $"/api/v1/rules/{rule.Id}",
            $$"""{"id":"{{rule.Id}}","processName":"steam","downloadBytesPerSecond":65536,"networkNames":["Office","Home WiFi"]}""");
        var listed = await Send(router, "GET", "/api/v1/rules", string.Empty);

        Assert.InRange(added.StatusCode, 200, 201);
        Assert.Equal(200, updated.StatusCode);
        using var list = JsonDocument.Parse(listed.Body);
        var only = Assert.Single(list.RootElement.EnumerateArray());
        Assert.False(only.GetProperty("meteredOnly").GetBoolean());
        Assert.Equal(new[] { "Office", "Home WiFi" },
            only.GetProperty("networkNames").EnumerateArray().Select(n => n.GetString()).ToArray());

        var (_, other, otherRouter) = RestApiRouterTests.CreateRouter("secret");
        var imported = await Send(otherRouter, "POST", "/api/v1/rules/import", listed.Body);
        Assert.Equal(200, imported.StatusCode);
        Assert.Equal(new[] { "Office", "Home WiFi" }, Assert.Single(other.GetAllRules()).NetworkNames);
    }

    [Fact]
    public async Task TheApi_RefusesAnEmptyNetworkNameAndSaysWhy()
    {
        var (_, rules, router) = RestApiRouterTests.CreateRouter("secret");

        var response = await Send(router, "POST", "/api/v1/rules", """{"processName":"steam","networkNames":["  "]}""");

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("network name", response.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rules.GetAllRules());
    }

    [Fact]
    public async Task TheStatus_ShowsTheNetworkAndWhetherItsMetered()
    {
        var (_, _, router) = RestApiRouterTests.CreateRouter(configure: plane =>
            plane.DiagnosticProvider = () => new DiagnosticInfo { Running = true, Network = Hotspot });

        var response = await Send(router, "GET", "/api/v1/status", string.Empty, key: null);

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("\"network\":{\"metered\":true,\"networkNames\":[\"Phone hotspot\"]}", response.Body);
    }

    [Theory]
    [InlineData(true, "\"driverBlockWarnedAt\":\"2026-12-20T08:00:00Z\"")]
    [InlineData(false, "\"driverBlockWarnedAt\":null")]
    public async Task TheStatus_SaysWhenWindowsWarnedItWillBlockTheDriver(bool warned, string expected)
    {
        var (_, _, router) = RestApiRouterTests.CreateRouter(configure: plane => plane.DiagnosticProvider = () => new DiagnosticInfo
        {
            Running = true,
            DriverBlockWarnedAt = warned ? new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc) : null
        });

        var response = await Send(router, "GET", "/api/v1/status", string.Empty, key: null);

        Assert.Contains(expected, response.Body);
    }

    [Fact]
    public async Task ThePipe_CarriesTheConditionAndTheNetwork()
    {
        var rules = new RuleEngine();
        var controlPlane = new ControlPlaneState
        {
            DiagnosticProvider = () => new DiagnosticInfo { Running = true, Network = Hotspot }
        };
        using var monitor = new TrafficMonitor();
        var server = new PipeServer(monitor, rules, new BandwidthAlertTracker(monitor), controlPlane,
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance), NullLogger<PipeServer>.Instance);

        await server.ProcessCommandAsync("ADD_RULE",
            """{"processName":"steam","meteredOnly":true,"networkNames":["Phone hotspot"]}""", CancellationToken.None);
        var refused = await server.ProcessCommandAsync("ADD_RULE",
            """{"processName":"chrome","networkNames":[""]}""", CancellationToken.None);
        var listed = await server.ProcessCommandAsync("RULES", string.Empty, CancellationToken.None);
        var exported = await server.ProcessCommandAsync("EXPORT_RULES", string.Empty, CancellationToken.None);
        var status = await server.ProcessCommandAsync("STATUS", string.Empty, CancellationToken.None);

        Assert.Contains("network name", refused, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"meteredOnly\":true", listed);
        Assert.Contains("\"networkNames\":[\"Phone hotspot\"]", listed);
        var other = new RuleEngine();
        other.ImportRules(exported);
        var imported = Assert.Single(other.GetAllRules());
        Assert.True(imported.MeteredOnly);
        Assert.Equal(new[] { "Phone hotspot" }, imported.NetworkNames);
        Assert.Contains("\"metered\":true", status);
        Assert.Contains("\"networkNames\":[\"Phone hotspot\"]", status);
    }

    [Fact]
    public void RulesAdd_TakesMeteredOnlyAndEachNetworkWhole()
    {
        var error = new StringWriter();
        var body = new Dictionary<string, object?>();

        bool ok = Cli.AddNetworkCondition(
            ["--process", "steam", "--metered-only", "--network", "Home WiFi", "--network", "Bob's WiFi, 5G"], body, error);

        Assert.True(ok);
        Assert.Equal(true, body["meteredOnly"]);
        Assert.Equal(new[] { "Home WiFi", "Bob's WiFi, 5G" }, Assert.IsAssignableFrom<IEnumerable<string>>(body["networkNames"]));
        Assert.Empty(error.ToString());
    }

    [Fact]
    public void RulesAdd_WithoutACondition_SendsNone()
    {
        var body = new Dictionary<string, object?>();

        Assert.True(Cli.AddNetworkCondition(["--process", "steam", "--download", "64"], body, new StringWriter()));
        Assert.Empty(body);
    }

    [Theory]
    [InlineData("--process", "steam", "--network", "")]
    [InlineData("--process", "steam", "--network", "  ")]
    [InlineData("--process", "steam", "--metered-only", "--network")]
    [InlineData("--process", "steam", "--network", "--metered-only")]
    public void RulesAdd_RefusesANetworkWithoutAName(params string[] args)
    {
        var error = new StringWriter();

        Assert.False(Cli.AddNetworkCondition(args, new Dictionary<string, object?>(), error));
        Assert.Contains("--network needs", error.ToString());
    }

    [Fact]
    public void TheDiagnosticsBundle_LeavesOutNetworkNamesButKeepsWhetherItsMetered()
    {
        var status = """{"running":true,"network":{"metered":true,"networkNames":["Smith Family WiFi","Network 2"],"inUseNames":["Smith Family WiFi"]}}""";
        var rules = """[{"processName":"steam","meteredOnly":true,"networkNames":["Smith Family WiFi"]}]""";

        var redactedStatus = DiagnoseBundle.RedactJson(status, includeApps: false);
        var redactedRules = DiagnoseBundle.RedactJson(rules, includeApps: true);
        using var summary = JsonDocument.Parse(DiagnoseBundle.SummarizeRules(rules));

        Assert.DoesNotContain("Smith", redactedStatus);
        Assert.DoesNotContain("Network 2", redactedStatus);
        Assert.Contains("\"metered\":true", redactedStatus.Replace(" ", string.Empty));
        Assert.DoesNotContain("Smith", redactedRules);
        Assert.Contains("meteredOnly", redactedRules);
        Assert.Equal(1, summary.RootElement.GetProperty("withNetworkCondition").GetInt32());
    }

    private static Task<RestApiResponse> Send(RestApiRouter router, string method, string path, string body, string? key = "secret") =>
        router.HandleAsync(new RestApiRequest(method, path, string.Empty, body, IsLoopback: true, ApiKey: key));
}
