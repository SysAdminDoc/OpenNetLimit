using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.Service.API;

public sealed class RestApiServer : BackgroundService
{
    private const long MaxBodyBytes = 1024 * 1024;
    private const string LoopbackClient = "loopback";
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long Windows waits for a request's headers before dropping the connection.</summary>
    private static readonly TimeSpan HeaderWait = TimeSpan.FromSeconds(30);

    /// <summary>How often a full client table is searched for quiet clients, at most.</summary>
    private static readonly TimeSpan FullTableScanEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A client quiet this long is forgotten. Its wrong-key budget has filled back up long before,
    /// so forgetting it gives back nothing it hadn't earned.
    /// </summary>
    internal static readonly TimeSpan IdleClient = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(1);

    private readonly RestApiRouter _router;
    private readonly RestApiOptions _options;
    private readonly RestApiSwitch _switch;
    private readonly ILogger<RestApiServer> _logger;
    private readonly Func<RestClientLimits> _newClientLimits;
    private readonly Func<long> _tickMs;
    private readonly TimeSpan? _refillEvery;
    private readonly object _clientsLock = new();
    private readonly Dictionary<string, RestClientLimits> _clients = [];
    private Timer? _refillTimer;
    private long _lastPruneMs;
    private long _nextFullTableScanMs;
    private bool _disposed;

    /// <summary>
    /// The most clients tracked at once. Past it a new one is turned away until a tracked one
    /// goes quiet, the PC's own programs excepted. Forgetting a busy client to make room handed
    /// it a fresh wrong-key budget, so a guesser cycling addresses never ran out of tries.
    /// </summary>
    internal int MaxClients { get; init; } = 4096;

    public RestApiServer(RestApiRouter router, RestApiOptions options, ILogger<RestApiServer> logger, RestApiSwitch? apiSwitch = null)
        : this(router, options, logger, () => new RestClientLimits(), () => Environment.TickCount64,
            RestClientLimits.RefillPeriod, apiSwitch)
    {
    }

    /// <param name="refillEvery">How often a timer refills every client, null for none (tests call <see cref="RefillAll"/>).</param>
    /// <param name="apiSwitch">Whether it's turned on; on for good when null.</param>
    internal RestApiServer(RestApiRouter router, RestApiOptions options, ILogger<RestApiServer> logger,
        Func<RestClientLimits> newClientLimits, Func<long> tickMs, TimeSpan? refillEvery, RestApiSwitch? apiSwitch = null)
    {
        _router = router;
        _options = options;
        _switch = apiSwitch ?? new RestApiSwitch(Path.Combine(Path.GetTempPath(), $"onl-api-on-{Guid.NewGuid():N}"), offByEnvironment: false);
        _logger = logger;
        _newClientLimits = newClientLimits;
        _tickMs = tickMs;
        _refillEvery = refillEvery;
        _lastPruneMs = tickMs();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (EnvironmentKeyWarning(_options) is { } environmentKey)
            _logger.LogWarning("{Warning}", environmentKey);

        if (!_options.Enabled)
        {
            _logger.LogInformation("REST API disabled by OPENNETLIMIT_API_DISABLED");
            return;
        }

        // Before listening, and kept while the service is stopped or the API is off, so nobody
        // else can listen there.
        ReserveAddresses();

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!_switch.On)
                _logger.LogInformation("REST API is off. onl api on turns it back on");
            try
            {
                await _switch.WhenOnAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            using var listening = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _switch.WhileOn);
            await ListenAsync(listening.Token);
            // One that couldn't start tries again once it's turned off and on.
            try
            {
                await Task.Delay(Timeout.Infinite, listening.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Answers requests until <paramref name="stoppingToken"/> is cancelled, or until the listener can't start.</summary>
    private async Task ListenAsync(CancellationToken stoppingToken)
    {
        using var listener = new HttpListener();
        foreach (var url in _options.Urls)
            listener.Prefixes.Add(url);

        try
        {
            listener.Start();
            SetTimeouts(listener);
            _logger.LogInformation("REST API listening on {Urls}", string.Join(", ", _options.Urls));
            if (_options.RemoteEnabled)
                _logger.LogWarning("Remote REST API is enabled; requests must include X-OpenNetLimit-Key");
            if (PlainHttpWarning(_options.Urls) is { } plainHttp)
                _logger.LogWarning("{Warning}", plainHttp);

            using var stopRegistration = stoppingToken.Register(() =>
            {
                try { listener.Stop(); } catch { }
            });

            while (!stoppingToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested
                    && (ex is HttpListenerException or ObjectDisposedException))
                {
                    break;
                }

                _ = Task.Run(() => HandleContextAsync(context, stoppingToken), CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "REST API server failed to start");
        }
    }

    /// <summary>
    /// Keeps the API's addresses for the service and administrators. Without that any program could
    /// listen on them while the service is stopped, or on a longer path under one while it runs,
    /// and be sent the API key. onl looks for the reservation and sends no key without it.
    /// </summary>
    private void ReserveAddresses()
    {
        foreach (var url in _options.Urls)
        {
            try
            {
                UrlReservations.Reserve(url);
            }
            catch (Win32Exception ex)
            {
                _logger.LogWarning("Couldn't reserve {Url} for the service ({Reason}), so onl won't send the API key there",
                    url, ex.Message);
            }
        }
    }

    /// <summary>
    /// Has Windows drop a connection whose headers or body trickle in. The request stream's
    /// reads don't stop for a cancellation token, so without these one slow sender held a
    /// handler, and its turn, for as long as it liked.
    /// </summary>
    private void SetTimeouts(HttpListener listener)
    {
        try
        {
            listener.TimeoutManager.EntityBody = BodyReadTimeout;
            listener.TimeoutManager.HeaderWait = HeaderWait;
        }
        catch (Exception ex) when (ex is HttpListenerException or PlatformNotSupportedException
            or ArgumentOutOfRangeException or ObjectDisposedException)
        {
            _logger.LogWarning(ex, "Couldn't set the REST API's request timeouts; slow requests are cut off by the service alone");
        }
    }

    internal async Task HandleContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        RestApiResponse result;
        try
        {
            var request = context.Request;
            // The raw header: request.Url and UserHostName fill a missing Host in with the address.
            if (!NamesThisApi(_options.Urls, request.Headers["Host"], request.Headers["Origin"], IsLoopback(context)))
            {
                result = Misdirected;
            }
            else
            {
                var head = new RestApiRequest(
                    request.HttpMethod,
                    request.Url?.AbsolutePath ?? "/",
                    request.Url?.Query ?? string.Empty,
                    string.Empty,
                    IsLoopback(context),
                    GetApiKey(request));
                result = await HandleAsync(ClientKey(request.RemoteEndPoint?.Address), head,
                    () => ReadBodyAsync(request, ct), ct);
            }
        }
        catch (BodyTooLargeException)
        {
            result = RestApiResponse.Error(413, "request body too large", RestApiRouter.JsonOptions);
        }
        catch (BodyReadTimeoutException)
        {
            // The body is still trickling in, or a read of it is still waiting. Dropping the
            // connection ends both; an answer would wait behind the rest of the body.
            try { context.Response.Abort(); } catch { }
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The service is stopping with this request still waiting. Let the caller go now
            // rather than leave it hanging until the listener closes.
            context.Response.Abort();
            return;
        }
        catch (OperationCanceledException ex)
        {
            // Something the request waited on gave up (a lookup's own timeout). That escaped
            // here before, so the request was never answered and the caller hung.
            _logger.LogWarning(ex, "REST API request timed out");
            result = RestApiResponse.Error(504, "timed out", RestApiRouter.JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "REST API request failed");
            result = RestApiResponse.Error(500, "internal server error", RestApiRouter.JsonOptions);
        }

        try
        {
            await WriteResponseAsync(context.Response, result, ct);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Client disconnected before the response finished writing.
            try { context.Response.Abort(); } catch { }
        }
    }

    /// <summary>
    /// Answers one request from <paramref name="client"/> within its limits. The key is checked from
    /// the headers first, so a wrong one costs its try before the request waits or sends anything
    /// more. The body is read last, and only for a change, which needs the right key to get there.
    /// <para>
    /// Once a client's tries are spent, one on another PC is refused with any key. This PC's programs
    /// all count as one client, so that would let any of them keep the right key out by sending wrong
    /// ones. Here the right key still works and only wrong ones are refused. That tells a guesser
    /// which keys are wrong, so every answer to a key waits for its turn, the right one's too:
    /// guesses get no further than <see cref="RestClientLimits.RequestsPerSecond"/> a second however
    /// many are sent, hopeless against a key of <see cref="ApiKeySettings.MinimumLength"/> characters.
    /// </para>
    /// </summary>
    internal async Task<RestApiResponse> HandleAsync(string client, RestApiRequest head,
        Func<Task<string>> readBody, CancellationToken ct)
    {
        if (LimitsFor(client) is not { } limits)
            return RestApiResponse.Error(429, "too many clients right now, try again in a minute",
                RestApiRouter.JsonOptions) with { RetryAfterSeconds = 60 };
        var refused = _router.Authorize(head);
        bool wrongKey = refused is { StatusCode: 401 };
        if (!string.IsNullOrWhiteSpace(head.ApiKey)
            && !(wrongKey ? limits.TrySpendWrongKey() : limits.CanTryAKey))
        {
            var seconds = (int)Math.Max(1, Math.Ceiling(limits.UntilNextTry.TotalSeconds));
            var tooManyWrong = RestApiResponse.Error(429,
                $"too many wrong api keys, try again in {seconds} seconds", RestApiRouter.JsonOptions)
                with { RetryAfterSeconds = seconds };
            if (!head.IsLoopback)
                return tooManyWrong;
            if (wrongKey)
                refused = tooManyWrong;
        }

        using var turn = await limits.WaitTurnAsync(ct);
        if (turn is null)
            return RestApiResponse.Error(429, "too many requests waiting, wait for some to finish",
                RestApiRouter.JsonOptions) with { RetryAfterSeconds = 1 };
        if (refused is not null)
            return refused;

        // Turns alone let one caller hold a handler for every request in its burst, each waiting
        // on a body sent a byte at a time.
        using var handler = await limits.WaitForHandlerAsync(ct);
        if (handler is null)
            return RestApiResponse.Error(429, "too many requests at once, wait for some to finish",
                RestApiRouter.JsonOptions) with { RetryAfterSeconds = 1 };

        var body = RestApiRouter.CarriesBody(head.Method) ? await readBody() : string.Empty;
        return await _router.HandleAsync(head with { Body = body }, ct);
    }

    /// <summary>The answer to a request for another host: 421 Misdirected Request, with no body.</summary>
    private static readonly RestApiResponse Misdirected = new(421, string.Empty, string.Empty);

    private static readonly string[] LoopbackNames = ["127.0.0.1", "localhost", "[::1]"];

    /// <summary>
    /// Whether a request names this API in its Host, and in its Origin when it sends one. Windows
    /// hands the API every request that reaches its address whatever the Host says, and loopback
    /// reads need no key, so a web page whose name was pointed at 127.0.0.1 could read them all.
    /// The names are the loopback ones and the host of each prefix, with that prefix's port.
    /// Through a wildcard prefix (<c>+</c> or <c>*</c>) a request from another PC may name the PC
    /// any way, since every such request needs the key.
    /// </summary>
    internal static bool NamesThisApi(IReadOnlyList<string> urls, string? host, string? origin, bool isLoopback)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls)
        {
            var named = url.Replace("://+:", "://localhost:", StringComparison.Ordinal)
                .Replace("://*:", "://localhost:", StringComparison.Ordinal);
            if (!Uri.TryCreate(named, UriKind.Absolute, out var uri))
                continue;
            bool wildcard = !named.Equals(url, StringComparison.Ordinal);
            var authorities = new List<string>();
            foreach (var name in wildcard ? LoopbackNames : [.. LoopbackNames, uri.Host])
            {
                authorities.Add($"{name}:{uri.Port}");
                // Browsers and HttpClient leave the scheme's own port out.
                if (uri.IsDefaultPort)
                    authorities.Add(name);
            }
            if (wildcard && !isLoopback)
                authorities.Add(host);
            foreach (var authority in authorities)
            {
                hosts.Add(authority);
                origins.Add($"{uri.Scheme}://{authority}");
            }
        }
        return hosts.Contains(host) && (origin is null || origins.Contains(origin));
    }

    /// <summary>
    /// What to warn about when the API listens on plain http beyond this PC, where the key and
    /// every reply cross the network unencrypted. Null when it doesn't.
    /// </summary>
    internal static string? PlainHttpWarning(IReadOnlyList<string> urls)
    {
        var plain = urls.Where(url => url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !RestApiOptions.IsLoopbackPrefix(url)).ToList();
        if (plain.Count == 0)
            return null;
        return $"The REST API listens on plain http beyond this PC ({string.Join(", ", plain)}), so the API key and every reply "
            + "cross the network unencrypted. Use an https:// prefix with a certificate bound through netsh, or keep the API on "
            + "this PC alone and reach it through an SSH tunnel. docs/automation-api.md shows both.";
    }

    /// <summary>
    /// What to warn about when OPENNETLIMIT_API_KEY sits in the service's environment, which every
    /// local user can read from its registry Environment value. That key makes changes over
    /// loopback that the named pipe takes only from administrators. Null when it isn't there.
    /// </summary>
    internal static string? EnvironmentKeyWarning(RestApiOptions options)
    {
        if (options.EnvironmentApiKey is null)
            return null;
        if (options.KeyFromEnvironment)
            return "The REST API key comes from OPENNETLIMIT_API_KEY in the service's Environment value "
                + @"(HKLM\SYSTEM\CurrentControlSet\Services\OpenNetLimit), which every local user can read, and the key makes "
                + "changes that otherwise need an administrator. Run `onl api-key set` in an Administrator terminal to keep it "
                + "where only the service can read it, then remove the variable and restart the service.";
        return "OPENNETLIMIT_API_KEY is still in the service's Environment value "
            + @"(HKLM\SYSTEM\CurrentControlSet\Services\OpenNetLimit), where every local user can read it. The service "
            + "uses the key saved with `onl api-key set` and ignores this one, so remove the variable.";
    }

    /// <summary>
    /// Who a request counts against. Every loopback address is one client, since a program on the
    /// PC can send from 127.0.0.2 as easily as from 127.0.0.1, and an IPv6 address counts by its
    /// /64, which one machine usually has to itself.
    /// </summary>
    internal static string ClientKey(IPAddress? address)
    {
        if (address is null)
            return "unknown";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return LoopbackClient;
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// The limits <paramref name="client"/> counts against, or null when the table is full of
    /// clients that aren't quiet yet. Only a quiet one is forgotten to make room (its wrong-key
    /// budget is full again by then), and the full table is searched at most once a second, so
    /// a flood of new addresses can't keep the lock busy. The PC's own programs always get in.
    /// </summary>
    private RestClientLimits? LimitsFor(string client)
    {
        lock (_clientsLock)
        {
            long now = _tickMs();
            if (!_clients.TryGetValue(client, out var limits))
            {
                if (_clients.Count >= MaxClients && client != LoopbackClient)
                {
                    if (now >= _nextFullTableScanMs)
                    {
                        _nextFullTableScanMs = now + (long)FullTableScanEvery.TotalMilliseconds;
                        foreach (var (idleKey, idle) in _clients.Where(c => now - c.Value.LastRequestMs >= IdleClient.TotalMilliseconds).ToList())
                        {
                            _clients.Remove(idleKey);
                            idle.Dispose();
                        }
                    }
                    if (_clients.Count >= MaxClients)
                        return null;
                }
                _clients[client] = limits = _newClientLimits();
            }
            limits.LastRequestMs = now;
            if (_refillEvery is { } every && !_disposed)
                _refillTimer ??= new Timer(_ => RefillAll(), null, every, every);
            return limits;
        }
    }

    /// <summary>
    /// Refills every client's requests, and forgets the ones that have been quiet a while. Both
    /// happen under the lock that hands clients out, so a request never gets one being forgotten.
    /// </summary>
    internal void RefillAll()
    {
        RestClientLimits[] clients;
        lock (_clientsLock)
        {
            long now = _tickMs();
            if (now - _lastPruneMs >= PruneEvery.TotalMilliseconds)
            {
                _lastPruneMs = now;
                foreach (var (client, idle) in _clients.Where(c => now - c.Value.LastRequestMs >= IdleClient.TotalMilliseconds).ToList())
                {
                    _clients.Remove(client);
                    idle.Dispose();
                }
            }
            clients = [.. _clients.Values];
        }
        foreach (var limits in clients)
            limits.RefillRequests();
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (!request.HasEntityBody)
            return string.Empty;

        if (request.ContentLength64 > MaxBodyBytes)
            throw new BodyTooLargeException();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(BodyReadTimeout);

        int initialCapacity = request.ContentLength64 is > 0 and <= MaxBodyBytes
            ? (int)request.ContentLength64
            : 4096;
        using var ms = new MemoryStream(initialCapacity);
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        // A read given up on may still write into the chunk later, so it never goes back to the pool.
        bool abandoned = false;
        try
        {
            long totalRead = 0;
            while (true)
            {
                int bytesRead;
                // The request stream checks the token only before a read starts, so a sender
                // that went quiet mid-body held this read forever. WaitAsync stops waiting.
                var read = request.InputStream.ReadAsync(chunk.AsMemory(0, chunk.Length), timeoutCts.Token).AsTask();
                try
                {
                    bytesRead = await read.WaitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!read.IsCompleted)
                {
                    abandoned = true;
                    // Its failure, once the connection drops, is seen here instead of going unobserved.
                    _ = read.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    if (ct.IsCancellationRequested)
                        throw;
                    throw new BodyReadTimeoutException();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new BodyReadTimeoutException();
                }

                if (bytesRead == 0)
                    break;

                totalRead += bytesRead;
                if (totalRead > MaxBodyBytes)
                    throw new BodyTooLargeException();

                ms.Write(chunk, 0, bytesRead);
            }
        }
        finally
        {
            if (!abandoned)
                ArrayPool<byte>.Shared.Return(chunk);
        }

        var encoding = request.ContentEncoding ?? Encoding.UTF8;
        return encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task WriteResponseAsync(HttpListenerResponse response, RestApiResponse result, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(result.Body);
        response.StatusCode = result.StatusCode;
        response.ContentType = result.ContentType;
        response.ContentEncoding = Encoding.UTF8;
        response.ContentLength64 = bytes.Length;
        if (result.RetryAfterSeconds is int retryAfter)
            response.AddHeader("Retry-After", retryAfter.ToString(CultureInfo.InvariantCulture));
        await response.OutputStream.WriteAsync(bytes, ct);
        response.Close();
    }

    internal static bool IsLoopback(IPAddress? address) =>
        address is not null && IPAddress.IsLoopback(address);

    private static bool IsLoopback(HttpListenerContext context) =>
        IsLoopback(context.Request.RemoteEndPoint?.Address);

    private static string? GetApiKey(HttpListenerRequest request)
    {
        var header = request.Headers["X-OpenNetLimit-Key"];
        if (!string.IsNullOrWhiteSpace(header))
            return header;

        var authorization = request.Headers["Authorization"];
        const string bearer = "Bearer ";
        if (authorization?.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) == true)
            return authorization[bearer.Length..];

        return null;
    }

    public override void Dispose()
    {
        lock (_clientsLock)
        {
            _disposed = true;
            _refillTimer?.Dispose();
            _refillTimer = null;
            foreach (var limits in _clients.Values)
                limits.Dispose();
            _clients.Clear();
        }
        base.Dispose();
    }

    private sealed class BodyTooLargeException : Exception;
    private sealed class BodyReadTimeoutException : Exception;
}
