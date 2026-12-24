using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service.Plugins;

public sealed class PluginManager : IDisposable
{
    private readonly PluginOptions _options;
    private readonly ILogger<PluginManager> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly object _lock = new();
    private List<PluginManifest> _plugins = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public PluginManager(PluginOptions options, ILogger<PluginManager> logger)
        : this(options, logger, null)
    {
    }

    public PluginManager(PluginOptions options, ILogger<PluginManager> logger, HttpClient? httpClient)
    {
        _options = options;
        _logger = logger;
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CreateSafeHttpClient();
            _ownsHttpClient = true;
        }
    }

    /// <summary>
    /// Creates an HttpClient that blocks redirects and validates every DNS-resolved IP address
    /// at socket connect time, enabling real domain webhooks while preventing SSRF and DNS rebinding.
    /// </summary>
    internal static HttpClient CreateSafeHttpClient() =>
        new(CreateSafeHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

    /// <summary>
    /// No proxy: through one, the connect callback would see the proxy's address instead of the
    /// webhook's, and the proxy would reach whatever the webhook's name resolves to.
    /// </summary>
    internal static SocketsHttpHandler CreateSafeHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = (context, cancellationToken) =>
            ConnectSafelyAsync(context.DnsEndPoint, Dns.GetHostAddressesAsync, cancellationToken)
    };

    /// <summary>
    /// Resolves the webhook's host, refuses it when any address it has is local, private or
    /// reserved, and connects to one of the addresses it checked, so a second lookup can't swap in
    /// another (DNS rebinding).
    /// </summary>
    internal static async ValueTask<Stream> ConnectSafelyAsync(DnsEndPoint endPoint,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken cancellationToken)
    {
        var host = endPoint.Host;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            addresses = [literalIp];
        }
        else
        {
            addresses = await resolve(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
                throw new HttpRequestException($"Webhook host '{host}' did not resolve to any address.");
        }

        foreach (var ip in addresses)
        {
            if (IsDisallowedAddress(ip))
                throw new HttpRequestException($"Webhook host '{host}' resolved to disallowed address '{ip}'.");
        }

        Exception? lastError = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, endPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException($"Failed to connect to webhook host '{host}'.");
    }

    /// <summary>The loaded plugins, without their webhooks' full addresses, which never leave this class.</summary>
    public IReadOnlyList<PluginInfo> GetPlugins()
    {
        lock (_lock)
            return _plugins.Select(Describe).ToList();
    }

    public IReadOnlyList<PluginInfo> Reload()
    {
        if (!_options.Enabled)
        {
            lock (_lock)
                _plugins = [];
            return [];
        }

        Directory.CreateDirectory(_options.PluginDirectory);
        WarnIfOthersCanRead(_options.PluginDirectory);
        var loaded = new List<PluginManifest>();
        foreach (var path in Directory.EnumerateFiles(_options.PluginDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var json = File.ReadAllText(path);
                var manifest = JsonSerializer.Deserialize<PluginManifest>(json, JsonOptions);
                if (manifest is null)
                {
                    _logger.LogWarning("Ignoring plugin manifest {Path}: manifest is empty", path);
                    continue;
                }

                if (!IsValid(manifest, out var reason))
                {
                    _logger.LogWarning("Ignoring plugin manifest {Path}: {Reason}", path, reason);
                    continue;
                }

                loaded.Add(Normalize(manifest));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load plugin manifest {Path}", path);
            }
        }

        lock (_lock)
            _plugins = loaded;
        return GetPlugins();
    }

    /// <summary>
    /// The service keeps its own plugin folder from other accounts as it starts. One picked with
    /// OPENNETLIMIT_PLUGIN_DIR can hold other things too, so its rights are left to whoever picked it.
    /// </summary>
    private void WarnIfOthersCanRead(string folder)
    {
        try
        {
            if (DataFolderAccess.OthersCanReadIn(folder))
                _logger.LogWarning("Other accounts on this PC can read {Folder} or a manifest in it, and a webhook's address "
                    + "works like a password. Let only administrators and SYSTEM read it", folder);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _logger.LogWarning(ex, "Couldn't check who can read {Folder}, where the webhook addresses are", folder);
        }
    }

    public async Task DispatchAsync(string eventType, object payload, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return;

        List<PluginManifest> plugins;
        lock (_lock)
            plugins = _plugins.Select(Copy).ToList();

        foreach (var plugin in plugins.Where(p => p.Enabled && IsSubscribed(p, eventType)))
        {
            if (!Uri.TryCreate(plugin.WebhookUrl, UriKind.Absolute, out var webhookUri))
                continue;

            try
            {
                var envelope = new PluginDispatchEnvelope
                {
                    PluginId = plugin.Id,
                    EventType = eventType,
                    Payload = payload
                };
                using var content = new StringContent(JsonSerializer.Serialize(envelope, JsonOptions), Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(webhookUri, content, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    _logger.LogWarning("Plugin {PluginId} webhook returned {StatusCode}", plugin.Id, (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A webhook that times out (HttpClient's own cancellation) doesn't keep the
                // event from the plugins after it.
                _logger.LogWarning(ex, "Plugin {PluginId} dispatch failed for {EventType}", plugin.Id, eventType);
            }
        }
    }

    private static bool IsSubscribed(PluginManifest plugin, string eventType) =>
        plugin.EventSubscriptions.Any(s =>
            s.Equals("*", StringComparison.OrdinalIgnoreCase) ||
            s.Equals(eventType, StringComparison.OrdinalIgnoreCase));

    private static bool IsValid(PluginManifest manifest, out string reason)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            reason = "id is required";
            return false;
        }

        if (manifest.Id.Any(ch => !char.IsLetterOrDigit(ch) && ch is not '-' and not '_' and not '.'))
        {
            reason = "id contains unsupported characters";
            return false;
        }

        if (manifest.EventSubscriptions.Length == 0)
        {
            reason = "eventSubscriptions must not be empty";
            return false;
        }

        if (!Uri.TryCreate(manifest.WebhookUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            reason = "webhookUrl must be an https:// address";
            return false;
        }

        if (IsPrivateOrLoopback(uri.Host))
        {
            reason = "webhookUrl must not target loopback, private, or link-local addresses";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            reason = $"{SchemeAndHost(uri)} isn't encrypted, so anyone on the way there could read the webhook's address, "
                + "which works like a password. Use an https:// address";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>All of a webhook's address that's shown or logged.</summary>
    private static string SchemeAndHost(Uri webhook) => $"{webhook.Scheme}://{webhook.Host}";

    internal static bool IsPrivateOrLoopback(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        var trimmed = host.Trim().TrimEnd('.');
        if (trimmed.Length == 0)
            return true;

        if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("ip6-localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localdomain", StringComparison.OrdinalIgnoreCase))
            return true;

        if (IPAddress.TryParse(trimmed, out var ip))
            return IsDisallowedAddress(ip);

        // Domain hostnames are permitted statically and re-validated after DNS resolution in ConnectCallback.
        return false;
    }

    internal static bool IsDisallowedAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            return IsDisallowedAddress(ip.MapToIPv4());

        if (IPAddress.IsLoopback(ip))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            if (bytes[0] == 0) return true;                                  // 0.0.0.0/8 ("this" network)
            if (bytes[0] == 10) return true;                                 // 10.0.0.0/8 RFC1918
            if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true; // 100.64.0.0/10 CGNAT / Tailscale
            if (bytes[0] == 127) return true;                                // 127.0.0.0/8 loopback
            if (bytes[0] == 169 && bytes[1] == 254) return true;             // 169.254.0.0/16 link-local / IMDS
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true; // 172.16.0.0/12 RFC1918
            if (bytes[0] == 192 && bytes[1] == 168) return true;             // 192.168.0.0/16 RFC1918
            if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) return true; // 192.0.0.0/24 IETF protocol assignments
            if (bytes[0] == 198 && (bytes[1] & 0xFE) == 18) return true;     // 198.18.0.0/15 benchmarking
            if (bytes[0] >= 224) return true;                                // multicast / reserved
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None)) return true;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return true;
            if ((bytes[0] & 0xFE) == 0xFC) return true;                      // fc00::/7 ULA
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;  // fe80::/10 link-local
            if (bytes[0] == 0xFF) return true;                               // ff00::/8 multicast
            // 64:ff9b::/96 NAT64 well-known prefix (can embed private IPv4 addresses)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
                return true;
            // ::/96 IPv4-compatible and ::ffff:0:0/96 IPv4-translated (SIIT) both carry an IPv4
            // address in the last four bytes; 100::/64 is the discard prefix.
            bool zeroTo7 = bytes.AsSpan(0, 8).IndexOfAnyExcept((byte)0) < 0;
            if (zeroTo7 && bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0) return true;
            if (zeroTo7 && bytes[8] == 0xFF && bytes[9] == 0xFF && bytes[10] == 0 && bytes[11] == 0) return true;
            if (bytes[0] == 0x01 && bytes[1] == 0x00 && bytes.AsSpan(2, 6).IndexOfAnyExcept((byte)0) < 0) return true;
            // 2001::/32 Teredo hides the IPv4 address it reaches; 2002::/16 6to4 embeds it in bytes 2-5.
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) return true;
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
                return IsDisallowedAddress(new IPAddress(bytes.AsSpan(2, 4)));
            return false;
        }

        return true;
    }

    private static PluginManifest Normalize(PluginManifest manifest) =>
        new()
        {
            Id = manifest.Id.Trim(),
            Name = string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id.Trim() : manifest.Name.Trim(),
            Version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim(),
            Enabled = manifest.Enabled,
            EventSubscriptions = manifest.EventSubscriptions
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            WebhookUrl = manifest.WebhookUrl?.Trim()
        };

    private static PluginInfo Describe(PluginManifest plugin)
    {
        // Only addresses IsValid took are kept.
        var webhook = new Uri(plugin.WebhookUrl!);
        var shown = SchemeAndHost(webhook);
        return new PluginInfo
        {
            Id = plugin.Id,
            Name = plugin.Name,
            Version = plugin.Version,
            Enabled = plugin.Enabled,
            EventSubscriptions = plugin.EventSubscriptions.ToArray(),
            WebhookUrl = shown,
            WebhookPathHidden = webhook.AbsoluteUri.TrimEnd('/') != shown
        };
    }

    private static PluginManifest Copy(PluginManifest plugin) =>
        new()
        {
            Id = plugin.Id,
            Name = plugin.Name,
            Version = plugin.Version,
            Enabled = plugin.Enabled,
            EventSubscriptions = plugin.EventSubscriptions.ToArray(),
            WebhookUrl = plugin.WebhookUrl
        };

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
