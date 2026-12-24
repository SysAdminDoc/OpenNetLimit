using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.API;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class VirusTotalKeySettingsTests : IDisposable
{
    private const string OldKey = "0ld0123456789abcdef0123456789abcdef0123456789abcdef0123456789abc";
    private const string NewKey = "4e30123456789abcdef0123456789abcdef0123456789abcdef0123456789abc";

    private readonly string _program = Path.Combine(Path.GetTempPath(), $"onl_vtkey_{Guid.NewGuid():N}.bin");

    public VirusTotalKeySettingsTests() => File.WriteAllText(_program, "a program");

    public void Dispose() => File.Delete(_program);

    [Fact]
    public async Task SetVirusTotalKey_SavesTheKey_AndTheNextLookupUsesIt()
    {
        var store = new FakeKeyStore();
        var options = Options(savedKey: null);
        var (server, log) = CreateServer(options, store);
        var (verifier, sentKeys) = CreateVerifier(options);
        Assert.Equal(ProcessVerificationStatus.NotConfigured, (await verifier.VerifyFileAsync(_program)).Status);

        var reply = await server.ProcessCommandAsync("SET_VIRUSTOTAL_KEY", $$"""{"key":"{{NewKey}}"}""", CancellationToken.None);
        var looked = await verifier.VerifyFileAsync(_program);

        Assert.Contains("\"ok\":true", reply);
        Assert.Contains("from now on", reply);
        Assert.Equal(NewKey, store.Saved);
        Assert.Equal(ProcessVerificationStatus.Unknown, looked.Status);
        Assert.Equal([NewKey], sentKeys);
        // The key never shows up in the reply, the service log or the answer to a lookup.
        Assert.DoesNotContain(NewKey, reply);
        Assert.DoesNotContain(log, message => message.Contains(NewKey));
        Assert.DoesNotContain(NewKey, JsonSerializer.Serialize(looked));
    }

    [Fact]
    public async Task ClearVirusTotalKey_RemovesTheSavedKey_AndLookupsStopRightAway()
    {
        var store = new FakeKeyStore { Saved = OldKey };
        var options = Options(savedKey: OldKey);
        var (server, _) = CreateServer(options, store);
        var (verifier, sentKeys) = CreateVerifier(options);

        var reply = await server.ProcessCommandAsync("CLEAR_VIRUSTOTAL_KEY", string.Empty, CancellationToken.None);
        var looked = await verifier.VerifyFileAsync(_program);

        Assert.Contains("\"ok\":true", reply);
        Assert.Null(store.Saved);
        Assert.Equal(ProcessVerificationStatus.NotConfigured, looked.Status);
        Assert.Contains("onl virustotal-key set", looked.Error);
        Assert.Empty(sentKeys);
    }

    [Fact]
    public async Task ClearVirusTotalKey_GoesBackToTheKeyInTheServiceEnvironment_AsTheNextStartWould()
    {
        var options = Options(savedKey: NewKey, environmentKey: OldKey);
        var (server, _) = CreateServer(options, new FakeKeyStore { Saved = NewKey });
        var (verifier, sentKeys) = CreateVerifier(options);

        var reply = await server.ProcessCommandAsync("CLEAR_VIRUSTOTAL_KEY", string.Empty, CancellationToken.None);
        await verifier.VerifyFileAsync(_program);

        Assert.Contains("every account on this PC can read it", reply);
        Assert.Equal([OldKey], sentKeys);
        Assert.DoesNotContain(OldKey, reply);
    }

    [Theory]
    [InlineData("""{"key":"has a space"}""", "no spaces")]
    [InlineData("""{"key":"line\r\nbreak"}""", "no spaces")]
    [InlineData("""{"key":" "}""", "give a key")]
    [InlineData("""{}""", "give a key")]
    [InlineData($$"""{"key":"{{NewKey}}""", "invalid JSON")]
    public async Task SetVirusTotalKey_TurnsDownAKeyThatWontDo_AndKeepsTheOneInUse(string payload, string why)
    {
        var store = new FakeKeyStore();
        var options = Options(savedKey: OldKey);
        var (server, _) = CreateServer(options, store);

        var reply = await server.ProcessCommandAsync("SET_VIRUSTOTAL_KEY", payload, CancellationToken.None);

        Assert.Contains(why, reply);
        Assert.Contains("\"error\"", reply);
        Assert.DoesNotContain(NewKey, reply);
        Assert.Null(store.Saved);
        Assert.Equal(OldKey, options.ApiKey);
    }

    [Fact]
    public async Task SetVirusTotalKey_ThatCouldntBeSaved_KeepsTheOneInUse()
    {
        var options = Options(savedKey: OldKey);
        var (server, _) = CreateServer(options, new FakeKeyStore { SaveFails = true });

        var reply = await server.ProcessCommandAsync("SET_VIRUSTOTAL_KEY", $$"""{"key":"{{NewKey}}"}""", CancellationToken.None);

        Assert.Contains("save the key: CredWrite failed", reply);
        Assert.Equal(OldKey, options.ApiKey);
    }

    [Fact]
    public async Task SetVirusTotalKey_WithLookupsTurnedOff_SaysTheKeyWaits()
    {
        var options = Options(savedKey: null, disabled: true);
        var (server, _) = CreateServer(options, new FakeKeyStore());
        var (verifier, sentKeys) = CreateVerifier(options);

        var reply = await server.ProcessCommandAsync("SET_VIRUSTOTAL_KEY", $$"""{"key":"{{NewKey}}"}""", CancellationToken.None);
        var looked = await verifier.VerifyFileAsync(_program);

        Assert.Contains("turned off (OPENNETLIMIT_VIRUSTOTAL_DISABLED)", reply);
        Assert.Equal(ProcessVerificationStatus.NotConfigured, looked.Status);
        Assert.Contains("OPENNETLIMIT_VIRUSTOTAL_DISABLED", looked.Error);
        Assert.Empty(sentKeys);
    }

    [Fact]
    public async Task SetAndClearVirusTotalKey_FromSomeoneWhoIsntAnAdministrator_AreRefused()
    {
        var store = new FakeKeyStore { Saved = OldKey };
        var options = Options(savedKey: OldKey);
        var pipeName = $"OpenNetLimit-test-{Guid.NewGuid():N}";
        var (server, _) = CreateServer(options, store, pipeName, identifyClient: _ => (@"PC\someone", false));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.StartAsync(cts.Token);

        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
        {
            await client.ConnectAsync(5000, cts.Token);
            using var reader = new StreamReader(client, Encoding.UTF8);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

            await writer.WriteLineAsync($$"""SET_VIRUSTOTAL_KEY {"key":"{{NewKey}}"}""");
            var setReply = await reader.ReadLineAsync(cts.Token);
            await writer.WriteLineAsync("CLEAR_VIRUSTOTAL_KEY");
            var clearReply = await reader.ReadLineAsync(cts.Token);

            Assert.Contains("admin required", setReply);
            Assert.Contains("admin required", clearReply);
        }

        Assert.Equal(OldKey, store.Saved);
        Assert.Equal(OldKey, options.ApiKey);
        cts.Cancel();
        await serving;
    }

    [Theory]
    [InlineData(NewKey, OldKey, NewKey, true, true)]
    [InlineData(NewKey, null, NewKey, true, false)]
    [InlineData(null, OldKey, OldKey, false, true)]
    [InlineData(null, "  ", null, false, false)]
    public async Task ASavedKeyWinsOverTheEnvironments_AndTheStatusSaysWhereItIs_NeverTheKey(
        string? savedKey, string? environmentKey, string? used, bool saved, bool inEnvironment)
    {
        var options = Options(savedKey, environmentKey);
        var (server, _) = CreateServer(options, new FakeKeyStore());

        var reply = await server.ProcessCommandAsync("STATUS", string.Empty, CancellationToken.None);

        Assert.Equal(used, options.ApiKey);
        using var status = JsonDocument.Parse(reply);
        Assert.Equal(used is not null, status.RootElement.GetProperty("virusTotalConfigured").GetBoolean());
        Assert.Equal(saved, status.RootElement.GetProperty("virusTotalKeySaved").GetBoolean());
        Assert.Equal(inEnvironment, status.RootElement.GetProperty("virusTotalKeyInEnvironment").GetBoolean());
        Assert.DoesNotContain(NewKey, reply);
        Assert.DoesNotContain(OldKey, reply);
    }

    [Theory]
    [InlineData(null, OldKey, "onl virustotal-key set")]
    [InlineData(NewKey, OldKey, "ignores this one")]
    [InlineData(NewKey, null, null)]
    [InlineData(null, null, null)]
    public void AKeyInTheServiceEnvironment_IsWarnedAboutAsTheServiceStarts(string? savedKey, string? environmentKey, string? says)
    {
        var log = new RecordingLogger<VirusTotalVerifier>();

        using var verifier = new VirusTotalVerifier(Options(savedKey, environmentKey), log);

        if (says is null)
        {
            Assert.Empty(log.Messages);
            return;
        }
        var warning = Assert.Single(log.Messages);
        Assert.Contains(says, warning);
        Assert.Contains("every account on this PC can read", warning);
        Assert.DoesNotContain(OldKey, warning);
    }

    [Fact]
    public async Task OnlVirusTotalKeySet_SendsAPipedKeyOverThePipe_AndNeverPrintsIt()
    {
        var terminal = FakeTerminal($"  {NewKey}\r\n");
        string? sent = null;

        var exit = await ApiKeyCommand.RunAsync(ApiKeyCommand.VirusTotal, ["set"], terminal, (command, _) =>
        {
            sent = command;
            return Task.FromResult((true, """{"ok":true,"message":"Saved the VirusTotal key."}"""));
        });

        Assert.Equal(0, exit);
        Assert.Equal($$"""SET_VIRUSTOTAL_KEY {"key":"{{NewKey}}"}""", sent);
        Assert.Equal("Saved the VirusTotal key.", terminal.Out.ToString()!.Trim());
        Assert.DoesNotContain(NewKey, terminal.Error.ToString());
    }

    [Fact]
    public async Task OnlVirusTotalKeyClear_AsksTheServiceToRemoveIt()
    {
        string? sent = null;

        var exit = await ApiKeyCommand.RunAsync(ApiKeyCommand.VirusTotal, ["clear"], FakeTerminal(string.Empty), (command, _) =>
        {
            sent = command;
            return Task.FromResult((true, """{"ok":true,"message":"Removed."}"""));
        });

        Assert.Equal(0, exit);
        Assert.Equal("CLEAR_VIRUSTOTAL_KEY", sent);
    }

    [Fact]
    public async Task OnlVirusTotalKey_FromSomeoneWhoIsntAnAdministrator_SaysToUseAnAdministratorTerminal()
    {
        var terminal = FakeTerminal(NewKey);

        var exit = await ApiKeyCommand.RunAsync(ApiKeyCommand.VirusTotal, ["set"], terminal,
            (_, _) => Task.FromResult((false, """{"error":"unauthorized: admin required"}""")));

        Assert.Equal(1, exit);
        Assert.Contains("VirusTotal key needs administrator rights", terminal.Error.ToString());
        Assert.Contains("Administrator terminal", terminal.Error.ToString());
    }

    [Theory]
    [InlineData("api-key", NewKey)]
    [InlineData("virustotal-key", NewKey)]
    // Only VirusTotal can make one of its keys.
    [InlineData("virustotal-key", "--generate")]
    public async Task AKeyOnTheCommandLine_IsTurnedDown_AndNotRepeated(string command, string argument)
    {
        var kind = command == "api-key" ? ApiKeyCommand.Rest : ApiKeyCommand.VirusTotal;
        var terminal = FakeTerminal(OldKey);
        bool sent = false;

        var exit = await ApiKeyCommand.RunAsync(kind, ["set", argument], terminal, (_, _) =>
        {
            sent = true;
            return Task.FromResult((true, "{}"));
        });

        Assert.Equal(1, exit);
        Assert.False(sent);
        Assert.Contains($"Usage: onl {command} set", terminal.Error.ToString());
        Assert.DoesNotContain(NewKey, terminal.Error.ToString());
    }

    private static VirusTotalOptions Options(string? savedKey, string? environmentKey = null, bool disabled = false) =>
        VirusTotalOptions.Create(savedKey, environmentKey, disabled, TimeSpan.FromHours(1));

    /// <summary>A verifier VirusTotal always tells it doesn't know the file, and the keys it was asked with.</summary>
    private static (VirusTotalVerifier Verifier, List<string> SentKeys) CreateVerifier(VirusTotalOptions options)
    {
        var sentKeys = new List<string>();
        var client = new HttpClient(new VirusTotalStub(sentKeys)) { BaseAddress = new Uri("https://www.virustotal.com/api/v3/") };
        return (new VirusTotalVerifier(options, NullLogger<VirusTotalVerifier>.Instance, client), sentKeys);
    }

    private static ApiKeyCommand.Terminal FakeTerminal(string input) => new()
    {
        Out = new StringWriter(),
        Error = new StringWriter(),
        InputRedirected = true,
        In = new StringReader(input),
        ReadHidden = _ => throw new InvalidOperationException("no prompt when the key is piped in")
    };

    private static (PipeServer Server, ConcurrentQueue<string> Log) CreateServer(VirusTotalOptions options, FakeKeyStore store,
        string pipeName = "unused", Func<NamedPipeServerStream, (string Identity, bool IsAdmin)>? identifyClient = null)
    {
        var logger = new RecordingLogger<PipeServer>();
        var monitor = new TrafficMonitor();
        var controlPlane = new ControlPlaneState
        {
            VirusTotalKeys = new VirusTotalKeySettings(options, store.Save, store.Delete),
            DiagnosticProvider = () => new DiagnosticInfo { Running = true },
            IntegrationStatusStamper = options.Describe
        };
        var server = new PipeServer(
            monitor,
            new RuleEngine(),
            new BandwidthAlertTracker(monitor),
            controlPlane,
            new RestApiRouterTests.StubVerifier(),
            new RestApiRouterTests.StubGeoIpResolver(),
            new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
            logger)
        {
            PipeName = pipeName,
            ClientIsElevated = _ => false,
            IdentifyClient = identifyClient ?? PipeServer.IdentifyByToken
        };
        return (server, logger.Messages);
    }

    private sealed class FakeKeyStore
    {
        public string? Saved { get; set; }
        public bool SaveFails { get; init; }

        public void Save(string key)
        {
            if (SaveFails)
                throw new InvalidOperationException("CredWrite failed: 5");
            Saved = key;
        }

        public void Delete() => Saved = null;
    }

    private sealed class VirusTotalStub(List<string> sentKeys) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sentKeys.AddRange(request.Headers.GetValues("x-apikey"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
