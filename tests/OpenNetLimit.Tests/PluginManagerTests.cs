using System.Collections.Concurrent;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using Xunit;

namespace OpenNetLimit.Tests;

public class PluginManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"onl_plugins_{Guid.NewGuid()}");

    [Fact]
    public void Reload_WhenDisabled_ReturnsEmpty()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "plugin.json"), ValidManifest("hook"));
        var manager = new PluginManager(
            new PluginOptions { Enabled = false, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance);

        var plugins = manager.Reload();

        Assert.Empty(plugins);
    }

    [Fact]
    public void Reload_LoadsValidManifest()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "plugin.json"), ValidManifest("hook"));
        var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance);

        var plugin = Assert.Single(manager.Reload());

        Assert.Equal("hook", plugin.Id);
        Assert.Equal("Alert Hook", plugin.Name);
        Assert.Contains("alert.triggered", plugin.EventSubscriptions);
    }

    [Fact]
    public void Reload_IgnoresInvalidManifest()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "bad.json"), """{"id":"bad plugin","eventSubscriptions":[],"webhookUrl":"file:///tmp/x"}""");
        var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance);

        Assert.Empty(manager.Reload());
    }

    [Fact]
    public async Task DispatchAsync_PostsSubscribedEvent()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "plugin.json"), ValidManifest("hook"));
        string? posted = null;
        var http = new HttpClient(new StubHandler(request =>
        {
            posted = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance,
            http);
        manager.Reload();

        await manager.DispatchAsync("alert.triggered", new BandwidthAlertEvent { ProcessName = "chrome" });

        Assert.NotNull(posted);
        using var doc = System.Text.Json.JsonDocument.Parse(posted);
        Assert.Equal("hook", doc.RootElement.GetProperty("pluginId").GetString());
        Assert.Equal("alert.triggered", doc.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("chrome", doc.RootElement.GetProperty("payload").GetProperty("processName").GetString());
    }

    [Fact]
    public async Task DispatchAsync_SkipsUnsubscribedEvent()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "plugin.json"), ValidManifest("hook"));
        var calls = 0;
        var http = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance,
            http);
        manager.Reload();

        await manager.DispatchAsync("geoip.resolved", new { ip = "8.8.8.8" });

        Assert.Equal(0, calls);
    }

    [Fact]
    public void Reload_AllowsPublicDomainWebhookUrls()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "domain.json"), """
            {
              "id": "domain-hook",
              "name": "Domain Hook",
              "version": "1.0.0",
              "enabled": true,
              "eventSubscriptions": [ "alert.triggered" ],
              "webhookUrl": "https://hooks.example.com/opennetlimit"
            }
            """);
        using var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance);

        var plugin = Assert.Single(manager.Reload());
        Assert.Equal("https://hooks.example.com", plugin.WebhookUrl);
    }

    [Theory]
    [InlineData("https://hooks.example.com/services/T0/B0/s3cret?sig=s3cret", true)]
    [InlineData("https://hook:s3cret@hooks.example.com:8443", true)]
    [InlineData("https://hooks.example.com/#s3cret", true)]
    [InlineData("https://hooks.example.com/", false)]
    [InlineData("https://hooks.example.com", false)]
    public async Task TheRepliesShowOnlyTheSchemeAndHostOfAWebhook_AndEventsStillGoToTheWholeAddress(string address, bool hidden)
    {
        WriteManifest(address);
        Uri? postedTo = null;
        var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance,
            new HttpClient(new StubHandler(request =>
            {
                postedTo = request.RequestUri;
                return new HttpResponseMessage(HttpStatusCode.OK);
            })));
        var monitor = new TrafficMonitor();
        var pipe = new PipeServer(monitor, new RuleEngine(), new BandwidthAlertTracker(monitor), new ControlPlaneState(),
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(), manager, NullLogger<PipeServer>.Instance);
        const string key = "a-key-for-the-test-0123";
        var rest = new RestApiRouter(monitor, new RuleEngine(), new BandwidthAlertTracker(monitor), new ControlPlaneState(),
            RestApiOptions.Create(null, apiKey: key, remoteRequested: false, disabled: false),
            new RestApiRouterTests.StubVerifier(), new RestApiRouterTests.StubGeoIpResolver(), manager);

        string[] replies =
        [
            await pipe.ProcessCommandAsync("RELOAD_PLUGINS", string.Empty, CancellationToken.None),
            await pipe.ProcessCommandAsync("PLUGINS", string.Empty, CancellationToken.None),
            (await rest.HandleAsync(new RestApiRequest("POST", "/api/v1/plugins/reload", string.Empty, string.Empty, IsLoopback: true, ApiKey: key))).Body,
            (await rest.HandleAsync(new RestApiRequest("GET", "/api/v1/plugins", string.Empty, string.Empty, IsLoopback: true, ApiKey: null))).Body
        ];
        await manager.DispatchAsync("alert.triggered", new BandwidthAlertEvent { ProcessName = "chrome" });

        Assert.All(replies, reply =>
        {
            Assert.DoesNotContain("s3cret", reply);
            using var plugins = JsonDocument.Parse(reply);
            var plugin = Assert.Single(plugins.RootElement.EnumerateArray());
            Assert.Equal("https://hooks.example.com", plugin.GetProperty("webhookUrl").GetString());
            Assert.Equal(hidden, plugin.GetProperty("webhookPathHidden").GetBoolean());
        });
        Assert.Equal(new Uri(address), postedTo);
    }

    [Fact]
    public void AWebhookOnPlainHttp_IsRefused_WithAWarningThatNamesItAndNotItsSecret()
    {
        WriteManifest("http://hooks.example.com/services/s3cret");
        var log = new RecordingLogger();
        var manager = new PluginManager(new PluginOptions { Enabled = true, PluginDirectory = _dir }, log);

        Assert.Empty(manager.Reload());

        var warning = Assert.Single(log.Messages);
        Assert.Contains("hook.json", warning);
        Assert.Contains("http://hooks.example.com isn't encrypted", warning);
        Assert.Contains("https://", warning);
        Assert.DoesNotContain("s3cret", warning);
    }

    [Fact]
    public void AWebhookOnThisPc_IsStillRefused_WhateverItsScheme()
    {
        // The service runs as SYSTEM, so it never posts to what listens only on this PC.
        WriteManifest("http://127.0.0.1:8080/hook");
        var log = new RecordingLogger();
        var manager = new PluginManager(new PluginOptions { Enabled = true, PluginDirectory = _dir }, log);

        Assert.Empty(manager.Reload());
        Assert.Contains("must not target loopback", Assert.Single(log.Messages));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderOtherAccountsCanRead_IsWarnedAbout(bool aManifestOnly)
    {
        // Only the service's own plugin folder is locked. One picked with OPENNETLIMIT_PLUGIN_DIR isn't.
        WriteManifest("https://hooks.example.com/services/s3cret");
        var log = new RecordingLogger();
        var manager = new PluginManager(new PluginOptions { Enabled = true, PluginDirectory = _dir }, log);
        manager.Reload();
        Assert.Empty(log.Messages);

        var everyone = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read, AccessControlType.Allow);
        if (aManifestOnly)
        {
            var file = new FileInfo(Path.Combine(_dir, "hook.json"));
            var security = file.GetAccessControl();
            security.AddAccessRule(everyone);
            file.SetAccessControl(security);
        }
        else
        {
            var folder = new DirectoryInfo(_dir);
            var security = folder.GetAccessControl();
            security.AddAccessRule(everyone);
            folder.SetAccessControl(security);
        }

        Assert.Single(manager.Reload());
        var warning = Assert.Single(log.Messages);
        Assert.Contains(_dir, warning);
        Assert.Contains("Other accounts on this PC can read", warning);
    }

    private void WriteManifest(string address)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "hook.json"), JsonSerializer.Serialize(new
        {
            id = "hook",
            eventSubscriptions = new[] { "alert.triggered" },
            webhookUrl = address
        }));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("api.localhost")]
    [InlineData("printer.local")]
    [InlineData("metadata.internal")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("64:ff9b::10.0.0.1")]
    public void IsPrivateOrLoopback_RejectsLocalAndReservedTargets(string host)
    {
        Assert.True(PluginManager.IsPrivateOrLoopback(host));
    }

    [Theory]
    [InlineData("203.0.113.1")]
    [InlineData("hooks.slack.com")]
    [InlineData("2001:db8::1")]
    public void IsPrivateOrLoopback_AllowsPublicTargets(string host)
    {
        Assert.False(PluginManager.IsPrivateOrLoopback(host));
    }

    [Theory]
    [InlineData("192.0.0.8")]              // IETF protocol assignments
    [InlineData("198.18.0.1")]             // benchmarking
    [InlineData("198.19.255.1")]
    [InlineData("::10.0.0.1")]             // IPv4-compatible
    [InlineData("::ffff:0:10.0.0.1")]      // IPv4-translated (SIIT)
    [InlineData("100::1")]                 // discard
    [InlineData("2001:0:4136:e378::1")]    // Teredo
    [InlineData("2002:7f00:1::1")]         // 6to4 around 127.0.0.1
    [InlineData("2002:c0a8:101::1")]       // 6to4 around 192.168.1.1
    public void IsPrivateOrLoopback_RejectsAddressesThatHideOrReachLocalOnes(string host)
    {
        Assert.True(PluginManager.IsPrivateOrLoopback(host));
    }

    [Theory]
    [InlineData("198.20.0.1")]
    [InlineData("192.0.1.1")]
    [InlineData("2002:cb00:7101::1")]      // 6to4 around 203.0.113.1
    public void IsPrivateOrLoopback_AllowsPublicNeighborsOfTheReservedRanges(string host)
    {
        Assert.False(PluginManager.IsPrivateOrLoopback(host));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    public async Task ConnectSafelyAsync_RefusesANameWithAnyLocalAddress(string local)
    {
        // A public address beside it doesn't help: a second lookup could pick the local one.
        Task<IPAddress[]> Resolve(string host, CancellationToken ct) =>
            Task.FromResult(new[] { IPAddress.Parse("203.0.113.5"), IPAddress.Parse(local) });

        var refused = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await PluginManager.ConnectSafelyAsync(new DnsEndPoint("hooks.example.com", 443), Resolve, CancellationToken.None));
        Assert.Contains("disallowed", refused.Message);
    }

    [Fact]
    public async Task ConnectSafelyAsync_RefusesANameThatResolvesToNothing()
    {
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await PluginManager.ConnectSafelyAsync(new DnsEndPoint("hooks.example.com", 443),
                (_, _) => Task.FromResult(Array.Empty<IPAddress>()), CancellationToken.None));
    }

    [Fact]
    public async Task ConnectSafelyAsync_RefusesALocalLiteralWithoutALookup()
    {
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await PluginManager.ConnectSafelyAsync(new DnsEndPoint("127.0.0.1", 443),
                (_, _) => throw new InvalidOperationException("should not resolve"), CancellationToken.None));
    }

    [Fact]
    public void SafeHandler_UsesNoProxy_AndFollowsNoRedirects()
    {
        using var handler = PluginManager.CreateSafeHandler();

        // Through a proxy the connect check would see the proxy's address, not the webhook's.
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task DispatchAsync_AWebhookThatTimesOut_DoesntStopTheNextOne()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "a.json"), ValidManifest("first"));
        File.WriteAllText(Path.Combine(_dir, "b.json"), ValidManifest("second"));
        var calls = 0;
        var http = new HttpClient(new StubHandler(_ =>
        {
            // The first webhook runs into HttpClient's own timeout, not the caller cancelling.
            if (++calls == 1)
                throw new TaskCanceledException("timed out", new TimeoutException());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var manager = new PluginManager(
            new PluginOptions { Enabled = true, PluginDirectory = _dir },
            NullLogger<PluginManager>.Instance,
            http);
        manager.Reload();

        await manager.DispatchAsync("alert.triggered", new BandwidthAlertEvent { ProcessName = "chrome" });

        Assert.Equal(2, calls);
    }

    private static string ValidManifest(string id) => $$"""
        {
          "id": "{{id}}",
          "name": "Alert Hook",
          "version": "1.0.0",
          "enabled": true,
          "eventSubscriptions": [ "alert.triggered" ],
          "webhookUrl": "https://203.0.113.1/hook"
        }
        """;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class RecordingLogger : ILogger<PluginManager>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
