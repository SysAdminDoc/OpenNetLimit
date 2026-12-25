using System.IO.Pipes;
using System.Net;
using System.Text;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.IPC;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class LocalPipeTransportTests
{
    private const string LocalUrl = "http://127.0.0.1:47719";

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(null, false)]
    public void IsKeyRefusal_IsTrueFor401And403(HttpStatusCode? status, bool expected)
    {
        Assert.Equal(expected, LocalPipeTransport.IsKeyRefusal(status));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task KeyRefusal_SendsTheRequestOverThePipe(HttpStatusCode status)
    {
        // 403 is what a default install says: the service has no API key configured at all.
        using var client = new HttpClient(new StubHandler(status, """{"error":"api key not configured"}"""));
        var sent = new List<string>();

        var reply = await LocalPipeTransport.SendAsync(
            client, LocalUrl, pipeAllowed: true, HttpMethod.Post, "/api/v1/rules", """{"processName":"steam"}""",
            (command, _) =>
            {
                sent.Add(command);
                return Task.FromResult((true, """{"id":"7d3c1c55-1f0e-4a43-9a32-2f3f1b0f5a10"}"""));
            });

        Assert.True(reply.Succeeded);
        Assert.Null(reply.Hint);
        Assert.Equal(["ADD_RULE {\"processName\":\"steam\"}"], sent);
    }

    [Fact]
    public async Task OtherRefusal_StaysOnRest()
    {
        using var client = new HttpClient(new StubHandler(HttpStatusCode.BadRequest, """{"error":"bad rule"}"""));
        var piped = false;

        var reply = await LocalPipeTransport.SendAsync(
            client, LocalUrl, pipeAllowed: true, HttpMethod.Post, "/api/v1/rules", "{}",
            (_, _) =>
            {
                piped = true;
                return Task.FromResult((true, "{}"));
            });

        Assert.False(reply.Succeeded);
        Assert.False(piped);
        Assert.Contains("bad rule", reply.Body);
    }

    [Fact]
    public async Task PipeAdminRefusal_SaysToUseAnAdministratorTerminal()
    {
        using var client = new HttpClient(new StubHandler(HttpStatusCode.Forbidden, """{"error":"api key not configured"}"""));

        var reply = await LocalPipeTransport.SendAsync(
            client, LocalUrl, pipeAllowed: true, HttpMethod.Delete, "/api/v1/rules/abc", null,
            (_, _) => Task.FromResult((false, """{"error":"unauthorized: admin required"}""")));

        Assert.False(reply.Succeeded);
        Assert.Equal(LocalPipeTransport.AdminHint, reply.Hint);
    }

    [Fact]
    public async Task KeyRefusal_WithNoPipeToTry_SaysWhichVariableToSet()
    {
        using var client = new HttpClient(new StubHandler(HttpStatusCode.Unauthorized, """{"error":"unauthorized"}"""));

        var reply = await LocalPipeTransport.SendAsync(
            client, LocalUrl, pipeAllowed: false, HttpMethod.Post, "/api/v1/rules", "{}",
            (_, _) => throw new InvalidOperationException("The pipe isn't allowed here."));

        Assert.False(reply.Succeeded);
        Assert.Contains("OPENNETLIMIT_API_KEY", reply.Hint);
    }

    [Fact]
    public async Task ServiceDownOnRestAndPipe_ThrowsTheRestError()
    {
        using var client = new HttpClient(new StubHandler(new HttpRequestException("No connection could be made")));

        await Assert.ThrowsAsync<HttpRequestException>(() => LocalPipeTransport.SendAsync(
            client, LocalUrl, pipeAllowed: true, HttpMethod.Get, "/api/v1/status", null,
            (_, _) => throw new IOException("The pipe isn't there.")));
    }

    [Fact]
    public async Task AProgramHoldingTheServicesPipeName_NeverSeesTheKeyGivenToApiKeySet()
    {
        const string key = "a-key-nobody-else-may-see";
        using var squatter = new PipeSquatter();
        var output = new StringWriter();
        var error = new StringWriter();
        var terminal = new ApiKeyCommand.Terminal
        {
            Out = output,
            Error = error,
            InputRedirected = true,
            In = new StringReader(key),
            ReadHidden = _ => throw new InvalidOperationException("The key was piped in.")
        };

        var exit = await ApiKeyCommand.RunAsync(["set"], terminal,
            (command, ct) => LocalPipeTransport.SendCommandAsync(command, squatter.Name, ct: ct));

        Assert.Equal(1, exit);
        Assert.Empty(await squatter.Received.WaitAsync(TimeSpan.FromSeconds(10)));
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Contains($"{self.ProcessName} (process {self.Id})", error.ToString());
        Assert.Contains("nothing was sent to it", error.ToString());
        Assert.DoesNotContain(key, error.ToString() + output);
    }

    [Fact]
    public async Task AnImpostorOnThePipe_IsWhatTheUserHearsAbout_WhateverRestSaid()
    {
        var impostor = new NotTheServiceException("squatter", 4321);
        using var refusing = new HttpClient(new StubHandler(HttpStatusCode.Forbidden, """{"error":"api key not configured"}"""));
        using var down = new HttpClient(new StubHandler(new HttpRequestException("No connection could be made")));

        var reply = await LocalPipeTransport.SendAsync(
            refusing, LocalUrl, pipeAllowed: true, HttpMethod.Post, "/api/v1/rules", "{}", (_, _) => throw impostor);
        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => LocalPipeTransport.SendAsync(
            down, LocalUrl, pipeAllowed: true, HttpMethod.Get, "/api/v1/status", null, (_, _) => throw impostor));

        Assert.False(reply.Succeeded);
        Assert.Equal(impostor.Message, reply.Hint);
        Assert.Contains("squatter (process 4321)", thrown.Message);
    }

    [Fact]
    public void TryMapToPipeCommand_LineBreakInAValue_StaysOffThePipe()
    {
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/groups/Games%0D%0AREMOVE_RULE%20x"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/rules/abc%0Adef"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/hourly?processName=steam%0ARESUME&hours=24"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/connections/open?pid=1%0D2"));
    }

    [Fact]
    public void TryMapToPipeCommand_StatsOverAnotherSpan_StayOnRest()
    {
        // The pipe's stats commands take no span, so only the default one maps.
        Assert.Equal("STATS_TOP", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/top?days=7&limit=20"));
        Assert.Equal("STATS_DAILY steam", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/daily?processName=steam&days=30"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/top?days=30&limit=20"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/top?days=7&limit=5"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/hourly?processName=steam&hours=48"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/daily?processName=steam&days=7"));
    }

    [Fact]
    public void ReplyTimeout_GivesPauseAndResumeLonger()
    {
        Assert.Equal(LocalPipeTransport.EngineReplyTimeout, LocalPipeTransport.ReplyTimeoutFor("PAUSE {\"stayPaused\":false}"));
        Assert.Equal(LocalPipeTransport.EngineReplyTimeout, LocalPipeTransport.ReplyTimeoutFor("RESUME"));
        Assert.Equal(LocalPipeTransport.DefaultReplyTimeout, LocalPipeTransport.ReplyTimeoutFor("STATUS"));
    }

    [Fact]
    public async Task SendCommandAsync_ReplyThatNeverComes_TimesOut()
    {
        var pipeName = $"OpenNetLimit-Test-Slow-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var stop = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
            _ = await reader.ReadLineAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException)
            {
                // The test is done waiting.
            }
        });

        await Assert.ThrowsAsync<TimeoutException>(() =>
            LocalPipeTransport.SendCommandAsync("STATUS", pipeName, replyTimeout: TimeSpan.FromMilliseconds(300),
                trusts: TestAccount.Trusts));

        stop.Cancel();
        await serverTask;
    }

    /// <summary>Answers every request with one status and body, or fails it with one exception.</summary>
    internal sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body = string.Empty;
        private readonly Exception? _error;

        public StubHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        public StubHandler(Exception error) => _error = error;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _error is not null
                ? Task.FromException<HttpResponseMessage>(_error)
                : Task.FromResult(new HttpResponseMessage(_status)
                {
                    Content = new StringContent(_body, Encoding.UTF8, "application/json")
                });
    }

    [Theory]
    [InlineData("http://127.0.0.1:47719", null, true)]
    [InlineData("http://localhost:47719", "", true)]
    [InlineData("http://[::1]:47719", null, true)]
    [InlineData("http://127.0.0.1:47719", "explicit-key", false)]
    [InlineData("http://192.168.1.10:47719", null, false)]
    [InlineData("not-a-url", null, false)]
    public void CanFallbackToLocalPipe_OnlyForLoopbackWithoutExplicitApiKey(string url, string? apiKey, bool expected)
    {
        Assert.Equal(expected, LocalPipeTransport.CanFallbackToLocalPipe(url, apiKey));
    }

    [Fact]
    public void TryMapToPipeCommand_MapsReadAndWriteEndpoints()
    {
        Assert.Equal("STATUS", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/status"));
        Assert.Equal("SNAPSHOT", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/snapshot"));
        Assert.Equal("RULES", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/rules"));
        Assert.Equal(@"EXPLAIN_RULES C:\Apps\My App.exe",
            LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/rules/explain?process=C%3A%5CApps%5CMy%20App.exe"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/rules/explain?process=a%0APAUSE"));
        Assert.Equal("CONNECTIONS 1234", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/connections/open?pid=1234"));
        Assert.Equal("CONNECTIONS", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/connections/open"));
        Assert.Equal("GROUP_RULES My Group", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/groups/My%20Group"));
        Assert.Equal("STATS_HOURLY steam", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/hourly?processName=steam&hours=24"));
        Assert.Equal("PAUSE {\"stayPaused\":true}", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/engine/pause?stay=True"));
        Assert.Equal("RESUME", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/engine/resume"));
        Assert.Equal("CLOSE_CONNECTION {\"processId\":7}",
            LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/connections/close", "{\"processId\":7}"));
        Assert.Equal("REMOVE_RULE abc-123", LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/rules/abc-123"));
        Assert.Equal("CHANGE_PC_LIMIT {\"downloadBytesPerSecond\":0,\"uploadBytesPerSecond\":0}",
            LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Delete, "/api/v1/pc-limit"));

        // Multiline JSON body is compacted to a single line for line-delimited pipe protocol.
        var addCmd = LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/rules", "{\n  \"processName\": \"steam\"\n}");
        Assert.Equal("ADD_RULE {\"processName\":\"steam\"}", addCmd);
        Assert.NotNull(addCmd);
        Assert.DoesNotContain('\n', addCmd);

        // Unsupported options stay on REST.
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Get, "/api/v1/stats/hourly?processName=&hours=24&format=csv"));
        Assert.Null(LocalPipeTransport.TryMapToPipeCommand(HttpMethod.Post, "/api/v1/rules/import?replace=True", "[]"));
    }

    [Fact]
    public async Task SendCommandAsync_RoundTripsOverRealNamedPipe()
    {
        var pipeName = $"OpenNetLimit-Test-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        string? received = null;

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var utf8 = new UTF8Encoding(false);
            using var reader = new StreamReader(server, utf8, leaveOpen: true);
            using var writer = new StreamWriter(server, utf8, leaveOpen: true) { AutoFlush = true };
            received = await reader.ReadLineAsync();
            await writer.WriteLineAsync("""{"running":true,"activeRules":3}""");
        });

        var (succeeded, body) = await LocalPipeTransport.SendCommandAsync("STATUS", pipeName, trusts: TestAccount.Trusts);
        await serverTask;

        Assert.Equal("STATUS", received);
        Assert.True(succeeded);
        Assert.Contains("\"running\":true", body);
    }

    [Fact]
    public async Task SendCommandAsync_FlagsJsonErrorPayloadAsFailure()
    {
        var pipeName = $"OpenNetLimit-Test-Err-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var utf8 = new UTF8Encoding(false);
            using var reader = new StreamReader(server, utf8, leaveOpen: true);
            using var writer = new StreamWriter(server, utf8, leaveOpen: true) { AutoFlush = true };
            _ = await reader.ReadLineAsync();
            await writer.WriteLineAsync("""{"error":"unauthorized: admin required"}""");
        });

        var (succeeded, body) = await LocalPipeTransport.SendCommandAsync("RESUME", pipeName, trusts: TestAccount.Trusts);
        await serverTask;

        Assert.False(succeeded);
        Assert.Contains("unauthorized", body);
    }

    [Fact]
    public async Task SendCommandAsync_LetsTheServiceIdentifyTheCaller_ButNotActAsIt()
    {
        // An elevated onl is worth impersonating to a program holding the pipe's name while the
        // service is stopped. Identification lets the other end read who it is and nothing more.
        var pipeName = $"OpenNetLimit-Test-Level-{Guid.NewGuid():N}";
        var serving = PipeClientTests.AnswerWithTheClientsImpersonationLevel(pipeName);

        var (succeeded, body) = await LocalPipeTransport.SendCommandAsync("STATUS", pipeName, replyTimeout: TimeSpan.FromSeconds(10),
            trusts: TestAccount.Trusts);
        await serving;

        Assert.True(succeeded);
        Assert.Equal(nameof(System.Security.Principal.TokenImpersonationLevel.Identification), body);
    }
}
