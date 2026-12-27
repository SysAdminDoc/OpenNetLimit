using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Service.API;
using Xunit;

namespace OpenNetLimit.Tests;

public class RestApiServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private long _nowMs;

    private RestClientLimits ManualLimits() => new(() => _nowMs);

    private static (OpenNetLimit.Engine.Rules.RuleEngine Rules, RestApiRouter Router, RestApiOptions Options) CreateRouter()
    {
        var (_, rules, router) = RestApiRouterTests.CreateRouter(apiKey: "secret");
        return (rules, router, new RestApiOptions { ApiKey = "secret" });
    }

    /// <summary>A server on the test's clock, refilled only by <see cref="RestApiServer.RefillAll"/>.</summary>
    private (OpenNetLimit.Engine.Rules.RuleEngine Rules, RestApiServer Server) CreateServer(Func<RestClientLimits>? newLimits = null)
    {
        var (rules, router, options) = CreateRouter();
        return (rules, new RestApiServer(router, options, NullLogger<RestApiServer>.Instance,
            newLimits ?? ManualLimits, () => _nowMs, refillEvery: null));
    }

    private static Task<RestApiResponse> Send(RestApiServer server, string method, string path,
        string body = "", string? key = "secret", string client = "127.0.0.1", Func<Task<string>>? readBody = null) =>
        server.HandleAsync(client,
            new RestApiRequest(method, path, string.Empty, string.Empty, IPAddress.IsLoopback(IPAddress.Parse(client)), key),
            readBody ?? (() => Task.FromResult(body)), CancellationToken.None);

    private static Task<RestApiResponse> AddRule(RestApiServer server, int n, string? key = "secret",
        string client = "127.0.0.1", Func<Task<string>>? readBody = null) =>
        Send(server, "POST", "/api/v1/rules", $$"""{"processName":"app{{n}}"}""", key, client, readBody);

    private static Task<RestApiResponse> ReadStatus(RestApiServer server, string? key = null, string client = "127.0.0.1") =>
        Send(server, "GET", "/api/v1/status", key: key, client: client);

    private const string AnotherPC = "192.168.1.20";

    [Fact]
    public async Task FiftyRuleAddsInARow_AreAllTaken()
    {
        var (rules, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance);

        for (int i = 0; i < 50; i++)
            Assert.Equal(201, (await AddRule(server, i)).StatusCode);

        Assert.Equal(50, rules.GetAllRules().Count);
    }

    [Fact]
    public async Task TheServiceRefillsOnItsOwn_SoRequestsPastTheBurstAllGetThrough()
    {
        var (_, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance);

        // At 50 a second, the 20 past the burst take about 0.4 seconds.
        var reads = Enumerable.Range(0, RestClientLimits.RequestBurst + 20).Select(_ => ReadStatus(server)).ToList();

        var answers = await Task.WhenAll(reads).WaitAsync(Timeout);
        Assert.All(answers, a => Assert.Equal(200, a.StatusCode));
    }

    [Fact]
    public async Task ARequestPastTheBurst_WaitsForItsTurn_InsteadOfBeingRefused()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            Assert.Equal(200, (await ReadStatus(server)).StatusCode);

        var waiting = ReadStatus(server);
        Assert.False(waiting.IsCompleted);
        // A refill adds only what the time since the last one is worth.
        await Task.Delay(250);
        server.RefillAll();

        Assert.Equal(200, (await waiting.WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task ARequestPastTheWaitingLine_IsRefused()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await ReadStatus(server);
        var waiting = Enumerable.Range(0, RestClientLimits.RequestsWaiting).Select(_ => ReadStatus(server)).ToList();

        var refused = await ReadStatus(server).WaitAsync(Timeout);

        Assert.Equal(429, refused.StatusCode);
        Assert.Contains("waiting", refused.Body);
        Assert.Equal(1, refused.RetryAfterSeconds);
        Assert.DoesNotContain(waiting, w => w.IsCompleted);
    }

    [Fact]
    public async Task OneCallersSlowBodies_HoldOnlySixteenHandlers_AndTheNextWaitsForOne()
    {
        var (rules, server) = CreateServer();
        var slowBodies = Enumerable.Range(0, RestClientLimits.HandlersAtOnce)
            .Select(_ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)).ToList();
        var slow = slowBodies.Select((body, i) => AddRule(server, i, readBody: () => body.Task)).ToList();
        bool read = false;

        var next = AddRule(server, 100, readBody: () =>
        {
            read = true;
            return Task.FromResult("""{"processName":"next"}""");
        });

        Assert.False(next.IsCompleted);
        Assert.False(read);
        slowBodies[0].SetResult("""{"processName":"slow"}""");
        Assert.Equal(201, (await next.WaitAsync(Timeout)).StatusCode);
        Assert.Equal(201, (await slow[0].WaitAsync(Timeout)).StatusCode);
        Assert.Equal(["next", "slow"], rules.GetAllRules().Select(r => r.ProcessName).Order());
        Assert.DoesNotContain(slow.Skip(1), s => s.IsCompleted);
    }

    [Fact]
    public async Task OneCallersSlowBodies_DontHoldUpAnotherCaller()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();
        for (int i = 0; i < RestClientLimits.HandlersAtOnce; i++)
            _ = AddRule(server, i, client: "192.168.1.20", readBody: () => neverSent.Task);

        Assert.Equal(201, (await AddRule(server, 0, client: "192.168.1.30").WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task ARequestPastTheLineForAHandler_IsRefused()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();
        var held = Enumerable.Range(0, RestClientLimits.HandlersAtOnce)
            .Select(i => AddRule(server, i, readBody: () => neverSent.Task)).ToList();
        var waiting = new List<Task<RestApiResponse>>();
        for (int i = 0; i < RestClientLimits.RequestsWaiting; i++)
        {
            // The burst runs out partway, so a refill (worth the real time since the last one) lets the rest in.
            if (i == RestClientLimits.RequestBurst - RestClientLimits.HandlersAtOnce)
            {
                await Task.Delay(600);
                server.RefillAll();
            }
            waiting.Add(ReadStatus(server));
        }

        var refused = await ReadStatus(server).WaitAsync(Timeout);

        Assert.Equal(429, refused.StatusCode);
        Assert.Contains("at once", refused.Body);
        Assert.Equal(1, refused.RetryAfterSeconds);
        Assert.DoesNotContain(held.Concat(waiting), w => w.IsCompleted);
    }

    [Fact]
    public async Task AChangesBody_IsReadOnlyOnceItHasItsTurn()
    {
        var (rules, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await ReadStatus(server);
        bool read = false;

        var add = AddRule(server, 1, readBody: () =>
        {
            read = true;
            return Task.FromResult("""{"processName":"late"}""");
        });
        bool readBeforeItsTurn = read;
        await Task.Delay(250);
        server.RefillAll();

        Assert.Equal(201, (await add.WaitAsync(Timeout)).StatusCode);
        Assert.False(readBeforeItsTurn);
        Assert.Equal("late", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task AReadsBody_IsNeverWaitedFor()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();

        var read = Send(server, "GET", "/api/v1/status", key: null, readBody: () => neverSent.Task);

        Assert.Equal(200, (await read.WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task TenWrongKeysFromAnotherPC_ShutOutEvenTheRightOne_UntilATryComesBack()
    {
        var (rules, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess", client: AnotherPC)).StatusCode);

        var shutOut = await AddRule(server, 100, client: AnotherPC);
        _nowMs += (long)RestClientLimits.WrongKeyRefill.TotalMilliseconds;
        var back = await AddRule(server, 101, client: AnotherPC);

        Assert.Equal(429, shutOut.StatusCode);
        Assert.Contains("wrong api keys", shutOut.Body);
        Assert.Equal(6, shutOut.RetryAfterSeconds);
        Assert.Equal(201, back.StatusCode);
        Assert.Equal("app101", Assert.Single(rules.GetAllRules()).ProcessName);
    }

    [Fact]
    public async Task AHundredWrongKeysOnThisPC_DontKeepTheRightOneOut()
    {
        // Every program here counts as one client, so any of them could keep the owner's key from
        // working by sending wrong ones. Refilled as the service does it, 50 requests a second.
        var (rules, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance,
            ManualLimits, () => _nowMs, RestClientLimits.RefillPeriod);
        for (int i = 0; i < 100; i++)
        {
            var guess = await AddRule(server, i, key: "guess").WaitAsync(Timeout);
            Assert.Equal(i < RestClientLimits.WrongKeyBurst ? 401 : 429, guess.StatusCode);
        }

        var add = await AddRule(server, 100).WaitAsync(Timeout);
        var read = await ReadStatus(server, key: "secret").WaitAsync(Timeout);
        var guessAfter = await AddRule(server, 101, key: "guess").WaitAsync(Timeout);

        Assert.Equal(201, add.StatusCode);
        Assert.Equal(200, read.StatusCode);
        Assert.Equal("app100", Assert.Single(rules.GetAllRules()).ProcessName);
        Assert.Equal(429, guessAfter.StatusCode);
        Assert.Contains("wrong api keys", guessAfter.Body);
        Assert.Equal(6, guessAfter.RetryAfterSeconds);
    }

    [Fact]
    public async Task GuessesOnThisPC_AreAnsweredNoFasterThanAnyRequest_RightOrWrong()
    {
        // The right key gets through while wrong ones are refused, so the answer says which it was.
        // Only as many answers go out as there are turns, and both kinds wait in the same line.
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await AddRule(server, i, key: "guess");

        var wrong = AddRule(server, 100, key: "guess");
        var right = AddRule(server, 101);
        await Task.Delay(100);
        Assert.False(wrong.IsCompleted);
        Assert.False(right.IsCompleted);

        await Task.Delay(150);
        server.RefillAll();
        Assert.Equal(429, (await wrong.WaitAsync(Timeout)).StatusCode);
        Assert.Equal(201, (await right.WaitAsync(Timeout)).StatusCode);
    }

    [Fact]
    public async Task GuessesPastTheWaitingLineOnThisPC_AreRefusedWithoutSayingWhichWasRight()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.RequestBurst; i++)
            await AddRule(server, i, key: "guess");
        _ = Enumerable.Range(0, RestClientLimits.RequestsWaiting).Select(i => AddRule(server, i, key: "guess")).ToList();

        var wrong = await AddRule(server, 100, key: "guess").WaitAsync(Timeout);
        var right = await AddRule(server, 101).WaitAsync(Timeout);

        Assert.Equal(429, wrong.StatusCode);
        Assert.Contains("waiting", wrong.Body);
        Assert.Equal(wrong, right);
    }

    [Fact]
    public async Task WrongKeysSentAllAtOnceWithTheirBodiesHeldBack_StillGetOnlyTen()
    {
        var (_, server) = CreateServer();
        var neverSent = new TaskCompletionSource<string>();
        bool anyBodyRead = false;

        var guesses = Enumerable.Range(0, 2 * RestClientLimits.WrongKeyBurst)
            .Select(i => AddRule(server, i, key: $"guess{i}", readBody: () =>
            {
                anyBodyRead = true;
                return neverSent.Task;
            }))
            .ToList();
        var answers = await Task.WhenAll(guesses).WaitAsync(Timeout);

        Assert.Equal(RestClientLimits.WrongKeyBurst, answers.Count(a => a.StatusCode == 401));
        Assert.Equal(RestClientLimits.WrongKeyBurst, answers.Count(a => a.StatusCode == 429));
        Assert.False(anyBodyRead);
    }

    [Fact]
    public async Task AClientQuietForAWhile_StillHasOnlyTenTries()
    {
        var (_, server) = CreateServer();
        Assert.Equal(201, (await AddRule(server, 0)).StatusCode);
        _nowMs += (long)RestApiServer.IdleClient.TotalMilliseconds;

        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess")).StatusCode);
        Assert.Equal(429, (await AddRule(server, 0, key: "guess")).StatusCode);
    }

    [Fact]
    public async Task RightKeys_LeaveTheWrongKeyBudgetAlone()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < 30; i++)
            Assert.Equal(201, (await AddRule(server, i)).StatusCode);

        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess")).StatusCode);
        Assert.Equal(429, (await AddRule(server, 0, key: "guess")).StatusCode);
    }

    [Fact]
    public async Task MissingKeysFromAnotherPC_DontCostATry()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < 3 * RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: null, client: "192.168.1.20")).StatusCode);

        Assert.Equal(201, (await AddRule(server, 0, client: "192.168.1.20")).StatusCode);
    }

    [Fact]
    public async Task AClientShutOutForWrongKeys_CanStillReadWithoutOne()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
        {
            await AddRule(server, i, key: "guess");
            await AddRule(server, i, key: "guess", client: AnotherPC);
        }

        Assert.Equal(200, (await ReadStatus(server)).StatusCode);
        // The answer to a read from another PC needs the key, so its lockout covers that too.
        Assert.Equal(429, (await ReadStatus(server, key: "secret", client: AnotherPC)).StatusCode);
    }

    [Fact]
    public async Task WrongKeysFromOneAddress_DontShutOutAnother()
    {
        var (_, server) = CreateServer();
        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            await AddRule(server, i, key: "guess", client: "192.168.1.20");

        Assert.Equal(201, (await AddRule(server, 0, client: "192.168.1.30")).StatusCode);
        Assert.Equal(429, (await AddRule(server, 1, client: "192.168.1.20")).StatusCode);
    }

    [Fact]
    public async Task AClientQuietForTenMinutes_IsForgotten_AndABusyOneIsKept()
    {
        var made = new List<RestClientLimits>();
        var (_, server) = CreateServer(() =>
        {
            var limits = ManualLimits();
            made.Add(limits);
            return limits;
        });
        await AddRule(server, 0, client: "192.168.1.20");
        await AddRule(server, 1, client: "192.168.1.30");

        _nowMs += (long)RestApiServer.IdleClient.TotalMilliseconds - 1000;
        await AddRule(server, 2, client: "192.168.1.30");
        _nowMs += 1000;
        server.RefillAll();
        await AddRule(server, 3, client: "192.168.1.20");
        await AddRule(server, 4, client: "192.168.1.30");

        Assert.Equal(3, made.Count);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await made[0].WaitTurnAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AFullTableOfBusyClients_TurnsANewOneAway_InsteadOfForgettingAGuesser()
    {
        var (_, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance,
            ManualLimits, () => _nowMs, refillEvery: null) { MaxClients = 2 };

        for (int i = 0; i < RestClientLimits.WrongKeyBurst; i++)
            Assert.Equal(401, (await AddRule(server, i, key: "guess", client: "192.168.1.20")).StatusCode);
        _nowMs += 1000;
        Assert.Equal(201, (await AddRule(server, 0, client: "192.168.1.30")).StatusCode);
        _nowMs += 1000;

        var newcomer = await AddRule(server, 1, client: "192.168.1.40");
        Assert.Equal(429, newcomer.StatusCode);
        Assert.Contains("too many clients", newcomer.Body);
        // Forgetting the guesser to make room would have handed it a fresh set of tries.
        Assert.Equal(429, (await AddRule(server, 2, key: "guess", client: "192.168.1.20")).StatusCode);

        // Once the clients in the table have gone quiet, there's room again.
        _nowMs += (long)RestApiServer.IdleClient.TotalMilliseconds;
        Assert.Equal(201, (await AddRule(server, 3, client: "192.168.1.40")).StatusCode);
    }

    [Fact]
    public async Task AFullTable_StillLetsThisPCsOwnProgramsIn()
    {
        var (_, router, options) = CreateRouter();
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance,
            ManualLimits, () => _nowMs, refillEvery: null) { MaxClients = 1 };
        Assert.Equal(201, (await AddRule(server, 0, client: "192.168.1.20")).StatusCode);

        var local = await server.HandleAsync(RestApiServer.ClientKey(IPAddress.Loopback),
            new RestApiRequest("GET", "/api/v1/status", string.Empty, string.Empty, true, null),
            () => Task.FromResult(string.Empty), CancellationToken.None);

        Assert.Equal(200, local.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1", "loopback")]
    [InlineData("127.0.0.2", "loopback")]
    [InlineData("::1", "loopback")]
    [InlineData("::ffff:127.0.0.1", "loopback")]
    [InlineData("::ffff:192.168.1.5", "192.168.1.5")]
    [InlineData("192.168.1.5", "192.168.1.5")]
    [InlineData("2001:db8:1:2:aaaa::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:bbbb:cccc:dddd:2", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    public void ClientKey_GroupsTheAddressesOneMachineCanSendFrom(string address, string client)
    {
        Assert.Equal(client, RestApiServer.ClientKey(IPAddress.Parse(address)));
    }

    [Fact]
    public void PlainHttpWarning_NamesTheRemotePrefixesThatSendTheKeyInClearText()
    {
        var warning = RestApiServer.PlainHttpWarning([
            "http://127.0.0.1:47719/", "http://localhost:47719/", "http://[::1]:47719/",
            "https://+:47720/", "http://+:47719/", "http://192.168.1.5:47719/"]);

        Assert.NotNull(warning);
        Assert.Contains("http://+:47719/", warning);
        Assert.Contains("http://192.168.1.5:47719/", warning);
        Assert.DoesNotContain("127.0.0.1", warning);
        Assert.DoesNotContain("localhost", warning);
        Assert.DoesNotContain("[::1]", warning);
        Assert.DoesNotContain("https://+:47720/", warning);
        Assert.Contains("automation-api.md", warning);
    }

    [Fact]
    public void PlainHttpWarning_IsNothingForLoopbackOrHttps()
    {
        Assert.Null(RestApiServer.PlainHttpWarning(["http://127.0.0.1:47719/", "http://[::1]:47719/", "https://+:47720/"]));
    }

    [Fact]
    public void AnIPv6LoopbackPrefix_IsKeptWithoutRemoteMode()
    {
        // Uri.Host keeps the brackets, so [::1] never matched "::1" and was dropped as a remote bind.
        var options = RestApiOptions.Create("http://[::1]:47719/", apiKey: null, remoteRequested: false, disabled: false);

        Assert.Equal(["http://[::1]:47719/"], options.Urls);
    }

    [Theory]
    // Each loopback name, with the port the API listens on.
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", null, true, true)]
    [InlineData("http://127.0.0.1:47719/", "localhost:47719", null, true, true)]
    [InlineData("http://127.0.0.1:47719/", "LocalHost:47719", null, true, true)]
    [InlineData("http://127.0.0.1:47719/", "[::1]:47719", null, true, true)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "http://127.0.0.1:47719", true, true)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "http://localhost:47719", true, true)]
    // A name pointed at 127.0.0.1, a missing Host, another port, a page on another site.
    [InlineData("http://127.0.0.1:47719/", "rebound.example:47719", null, true, false)]
    [InlineData("http://127.0.0.1:47719/", "rebound.example:47719", "http://rebound.example:47719", true, false)]
    [InlineData("http://127.0.0.1:47719/", null, null, true, false)]
    [InlineData("http://127.0.0.1:47719/", "", null, true, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:8080", null, true, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1", null, true, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "https://site.example", true, false)]
    [InlineData("http://127.0.0.1:47719/", "127.0.0.1:47719", "null", true, false)]
    // A configured prefix's own host, with a port the scheme leaves out.
    [InlineData("http://127.0.0.1:47719/;https://my-pc:47720/", "my-pc:47720", null, false, true)]
    [InlineData("http://127.0.0.1:47719/;https://my-pc:47720/", "my-pc:47720", "https://my-pc:47720", false, true)]
    [InlineData("http://127.0.0.1:47719/;https://my-pc:47720/", "my-pc:47719", null, false, false)]
    [InlineData("https://my-pc/", "my-pc", null, false, true)]
    // Through a wildcard, another PC may name this one any way (it needs the key), this PC may not.
    [InlineData("https://+:47720/", "my-pc:47720", null, false, true)]
    [InlineData("https://+:47720/", "my-pc:47720", "https://my-pc:47720", false, true)]
    [InlineData("https://+:47720/", "my-pc:47720", "https://site.example", false, false)]
    [InlineData("https://+:47720/", "my-pc:47720", null, true, false)]
    [InlineData("https://+:47720/", "127.0.0.1:47720", null, true, true)]
    public void NamesThisApi_TakesOnlyItsOwnHostsAndOrigins(string urls, string? host, string? origin, bool loopback, bool named)
    {
        Assert.Equal(named, RestApiServer.NamesThisApi(urls.Split(';'), host, origin, loopback));
    }

    [Fact]
    public async Task ARequestForAnotherHost_Gets421WithNoBody_BeforeTheKeyOrTheRoute()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var prefix = $"http://127.0.0.1:{port}/";
        var (rules, router, _) = CreateRouter();
        var options = RestApiOptions.Create(prefix, apiKey: "secret", remoteRequested: false, disabled: false);
        using var server = new RestApiServer(router, options, NullLogger<RestApiServer>.Instance);
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        async Task<string> SendRaw(string head, string body = "")
        {
            var serving = Task.Run(async () => await server.HandleContextAsync(await listener.GetContextAsync(), CancellationToken.None));
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            using var stream = tcp.GetStream();
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head + "\r\n\r\n" + body));
            using var reader = new StreamReader(stream);
            var reply = await reader.ReadToEndAsync().WaitAsync(Timeout);
            await serving.WaitAsync(Timeout);
            return reply;
        }

        const string Rule = """{"processName":"app"}""";
        var rebound = await SendRaw($"POST /api/v1/rules HTTP/1.1\r\nHost: rebound.example:{port}\r\nX-OpenNetLimit-Key: secret\r\n"
            + $"Content-Type: application/json\r\nContent-Length: {Rule.Length}\r\nConnection: close", Rule);
        var noHost = await SendRaw("GET /api/v1/status HTTP/1.0");
        var fromAPage = await SendRaw($"GET /api/v1/status HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: https://site.example\r\nConnection: close");
        var own = await SendRaw($"GET /api/v1/status HTTP/1.1\r\nHost: localhost:{port}\r\nConnection: close");

        foreach (var refused in new[] { rebound, noHost, fromAPage })
        {
            Assert.Matches(@"^HTTP/1\.[01] 421 ", refused);
            Assert.EndsWith("\r\n\r\n", refused);
        }
        Assert.Empty(rules.GetAllRules());
        Assert.Matches(@"^HTTP/1\.[01] 200 ", own);
    }

    [Fact]
    public void IsLoopback_FailsClosedWhenRemoteAddressIsNull()
    {
        Assert.False(RestApiServer.IsLoopback((IPAddress?)null));
        Assert.True(RestApiServer.IsLoopback(IPAddress.Loopback));
        Assert.True(RestApiServer.IsLoopback(IPAddress.IPv6Loopback));
        Assert.False(RestApiServer.IsLoopback(IPAddress.Parse("192.168.1.10")));
    }
}
