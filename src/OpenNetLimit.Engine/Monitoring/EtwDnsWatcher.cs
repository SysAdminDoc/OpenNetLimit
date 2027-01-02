using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>Parsed Event 3006 payload from <c>Microsoft-Windows-DNS-Client</c> (DNS query initiated).</summary>
public readonly record struct EtwDnsQueryEvent(
    string QueryName,
    uint QueryType,
    ulong QueryOptions,
    string ServerList,
    uint IsNetworkQuery,
    uint NetworkQueryIndex,
    uint InterfaceIndex,
    uint IsAsyncQuery);

/// <summary>Parsed Event 3008 payload from <c>Microsoft-Windows-DNS-Client</c> (DNS query completed).</summary>
public readonly record struct EtwDnsCompletedEvent(
    string QueryName,
    uint QueryType,
    ulong QueryOptions,
    uint QueryStatus,
    string QueryResults);

/// <summary>
/// Parses <c>Microsoft-Windows-DNS-Client</c> ETW Events 3006 and 3008 binary payloads and
/// semicolon-delimited <c>QueryResults</c> strings into <see cref="DnsRecord"/> entries suitable
/// for <see cref="DnsDomainCache"/>. Because Windows emits these events from the OS DNS client
/// resolver regardless of transport (UDP/53, TCP/53, or Windows 11 DNS-over-HTTPS), this restores
/// domain attribution when port-53 packet sniffing is blinded by DoH.
/// </summary>
public static class EtwDnsParser
{
    public static readonly Guid DnsClientProviderId = new("1C95126E-7EEA-49A9-A3FE-A378B03DDB4D");
    public const ushort EventIdQueryInitiated = 3006;
    public const ushort EventIdQueryCompleted = 3008;

    private static readonly TimeSpan DefaultEtwTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Parses a raw <c>Microsoft-Windows-DNS-Client</c> Event 3006 <c>EVENT_RECORD.UserData</c> buffer:
    /// <c>QueryName (UTF-16Z), QueryType (UInt32), QueryOptions (UInt64), ServerList (UTF-16Z),
    /// IsNetworkQuery (UInt32), NetworkQueryIndex (UInt32), InterfaceIndex (UInt32), IsAsyncQuery (UInt32)</c>.
    /// </summary>
    public static bool TryParseEvent3006(ReadOnlySpan<byte> userData, out EtwDnsQueryEvent result)
    {
        result = default;
        int offset = 0;
        if (!TryReadUtf16Z(userData, ref offset, out var queryName))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var queryType))
            return false;
        if (!TryReadUInt64(userData, ref offset, out var queryOptions))
            return false;
        if (!TryReadUtf16Z(userData, ref offset, out var serverList))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var isNetworkQuery))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var networkQueryIndex))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var interfaceIndex))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var isAsyncQuery))
            return false;

        result = new EtwDnsQueryEvent(
            NormalizeDomain(queryName),
            queryType,
            queryOptions,
            serverList.Trim(),
            isNetworkQuery,
            networkQueryIndex,
            interfaceIndex,
            isAsyncQuery);
        return true;
    }

    /// <summary>
    /// Parses a raw <c>Microsoft-Windows-DNS-Client</c> Event 3008 <c>EVENT_RECORD.UserData</c> buffer:
    /// <c>QueryName (UTF-16Z), QueryType (UInt32), QueryOptions (UInt64), QueryStatus (UInt32), QueryResults (UTF-16Z)</c>.
    /// </summary>
    public static bool TryParseEvent3008(ReadOnlySpan<byte> userData, out EtwDnsCompletedEvent result)
    {
        result = default;
        int offset = 0;
        if (!TryReadUtf16Z(userData, ref offset, out var queryName))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var queryType))
            return false;
        if (!TryReadUInt64(userData, ref offset, out var queryOptions))
            return false;
        if (!TryReadUInt32(userData, ref offset, out var queryStatus))
            return false;
        if (!TryReadUtf16Z(userData, ref offset, out var queryResults))
            return false;

        result = new EtwDnsCompletedEvent(
            NormalizeDomain(queryName),
            queryType,
            queryOptions,
            queryStatus,
            queryResults);
        return true;
    }

    /// <summary>
    /// Converts Event 3008 <paramref name="queryName"/> and semicolon-separated
    /// <paramref name="queryResults"/> (including bare IPv4/IPv6, IPv4-mapped IPv6
    /// <c>::ffff:a.b.c.d</c>, <c>type: 1</c>/<c>type: 28</c> address records, and
    /// <c>type: 5</c> CNAME aliases) into <see cref="DnsRecord"/> entries for <see cref="DnsDomainCache"/>.
    /// </summary>
    public static IReadOnlyList<DnsRecord> ParseQueryResults(string? queryName, string? queryResults, TimeSpan? ttl = null)
    {
        var domain = NormalizeDomain(queryName);
        if (domain.Length == 0 || IPAddress.TryParse(domain, out _) || string.IsNullOrWhiteSpace(queryResults))
            return [];

        var addresses = new List<IPAddress>();
        var seenAddresses = new HashSet<IPAddress>();
        var aliases = new List<string>();
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { domain };

        var effectiveTtl = ttl ?? DefaultEtwTtl;
        var span = queryResults.AsSpan();
        while (!span.IsEmpty)
        {
            int semi = span.IndexOf(';');
            ReadOnlySpan<char> token;
            if (semi < 0)
            {
                token = span.Trim();
                span = ReadOnlySpan<char>.Empty;
            }
            else
            {
                token = span[..semi].Trim();
                span = span[(semi + 1)..];
            }

            if (token.IsEmpty)
                continue;

            if (token.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
            {
                ParseTypedToken(token[5..].Trim(), addresses, seenAddresses, aliases, seenAliases);
                continue;
            }

            if (TryParseAddress(token, out var ip) && seenAddresses.Add(ip))
                addresses.Add(ip);
        }

        if (addresses.Count == 0)
            return [];

        var records = new List<DnsRecord>(addresses.Count * (1 + aliases.Count));
        foreach (var ip in addresses)
        {
            // Emit the requested domain as primary so LookupDomain(ip) shows the hostname the app queried.
            records.Add(new DnsRecord(domain, ip, effectiveTtl, IsAlias: false));
            foreach (var alias in aliases)
                records.Add(new DnsRecord(alias, ip, effectiveTtl, IsAlias: true));
        }

        return records;
    }

    private static void ParseTypedToken(
        ReadOnlySpan<char> rest,
        List<IPAddress> addresses,
        HashSet<IPAddress> seenAddresses,
        List<string> aliases,
        HashSet<string> seenAliases)
    {
        if (rest.IsEmpty)
            return;

        int sep = 0;
        while (sep < rest.Length && !char.IsWhiteSpace(rest[sep]))
            sep++;

        if (!int.TryParse(rest[..sep], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int recordType))
            return;

        var value = rest[sep..].Trim();
        if (value.IsEmpty)
            return;

        switch (recordType)
        {
            case 1:  // A
            case 28: // AAAA
                if (TryParseAddress(value, out var ip) && seenAddresses.Add(ip))
                    addresses.Add(ip);
                break;
            case 5:  // CNAME
                if (aliases.Count < DnsDomainCache.MaxNamesPerAddress - 1)
                {
                    var cname = NormalizeDomain(value.ToString());
                    if (cname.Length > 0 && !IPAddress.TryParse(cname, out _) && seenAliases.Add(cname))
                        aliases.Add(cname);
                }
                break;
        }
    }

    private static bool TryParseAddress(ReadOnlySpan<char> text, out IPAddress address)
    {
        address = IPAddress.None;
        // Reject bare integers ("42") and shorthand IPv4 ("10.1") that IPAddress.TryParse accepts.
        if (text.IndexOf(':') < 0 && CountChar(text, '.') != 3)
            return false;

        if (!IPAddress.TryParse(text, out var parsed))
            return false;

        // Windows DNS-Client Event 3008 frequently encodes IPv4 answers as ::ffff:a.b.c.d.
        // Unwrap to IPv4 so lookups from IPv4 network packets match the cached domain.
        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        if (parsed.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return false;

        // Strip IPv6 zone/scope IDs (e.g. fe80::1%12) because packet headers carry ScopeId == 0.
        if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.ScopeId != 0)
            parsed = new IPAddress(parsed.GetAddressBytes());

        if (IPAddress.Any.Equals(parsed) || IPAddress.IPv6Any.Equals(parsed))
            return false;

        address = parsed;
        return true;
    }

    private static int CountChar(ReadOnlySpan<char> span, char ch)
    {
        int count = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == ch)
                count++;
        }
        return count;
    }

    internal static string NormalizeDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var trimmed = raw.Trim().TrimEnd('.');
        if (trimmed.Length == 0 || trimmed.Length > 255)
            return string.Empty;
        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
                return string.Empty;
        }
        return trimmed;
    }

    private static bool TryReadUtf16Z(ReadOnlySpan<byte> data, ref int offset, out string value)
    {
        value = string.Empty;
        if (offset < 0 || offset + 2 > data.Length)
            return false;

        int start = offset;
        for (int pos = start; pos + 1 < data.Length; pos += 2)
        {
            if (data[pos] == 0 && data[pos + 1] == 0)
            {
                value = pos == start ? string.Empty : Encoding.Unicode.GetString(data[start..pos]);
                offset = pos + 2;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadUInt32(ReadOnlySpan<byte> data, ref int offset, out uint value)
    {
        value = 0;
        if (offset < 0 || offset + 4 > data.Length)
            return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return true;
    }

    private static bool TryReadUInt64(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        if (offset < 0 || offset + 8 > data.Length)
            return false;
        value = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        return true;
    }
}

/// <summary>Result of starting a real-time ETW trace session.</summary>
internal readonly record struct EtwSessionStartResult(bool Started, uint ErrorCode, string? DegradedReason)
{
    public static EtwSessionStartResult Ok() => new(true, 0, null);
    public static EtwSessionStartResult Failed(uint errorCode, string? reason = null) => new(false, errorCode, reason);
}

/// <param name="version">Which of the event's layouts <paramref name="userData"/> has.</param>
/// <param name="processId">The process that raised the event. A DNS Client lookup's is the program that asked.</param>
internal delegate void EtwRawEventHandler(ushort eventId, byte version, uint processId, ReadOnlySpan<byte> userData);

/// <summary>What a session listens to.</summary>
/// <param name="Keyword">The kinds of event the provider sends, 0 for all of them.</param>
/// <param name="EventIds">The events passed on. The rest are dropped.</param>
internal sealed record EtwProvider(string SessionName, Guid Id, ulong Keyword, params ushort[] EventIds);

/// <summary>Abstraction over the native Windows ETW real-time trace session for deterministic unit testing.</summary>
internal interface IEtwSession : IDisposable
{
    EtwSessionStartResult Start(EtwRawEventHandler onEvent);
    void Stop();
}

/// <summary>
/// Consumes <c>Microsoft-Windows-DNS-Client</c> ETW Events 3006 and 3008 in real time and feeds
/// resolved IP-to-domain (and CNAME alias) mappings into <see cref="DnsDomainCache"/> alongside
/// port-53 packet sniffing. Degrades cleanly when ETW session limits or permissions prevent
/// starting a trace session, and can be disabled with <c>OPENNETLIMIT_ETW_DNS=0</c>.
/// </summary>
public sealed class EtwDnsWatcher : IDisposable
{
    public const string EnableEnvVar = "OPENNETLIMIT_ETW_DNS";
    private static readonly EtwProvider DnsClient = new("OpenNetLimit-DnsClient", EtwDnsParser.DnsClientProviderId, Keyword: 0,
        EtwDnsParser.EventIdQueryInitiated, EtwDnsParser.EventIdQueryCompleted);

    private readonly DnsDomainCache _dnsCache;
    private readonly Func<IEtwSession> _sessionFactory;
    private readonly bool _enabled;
    private readonly object _gate = new();

    private IEtwSession? _session;
    private volatile bool _isRunning;
    private volatile string? _degradedReason;
    private long _queriesObserved;
    private long _mappingsRecorded;
    private bool _disposed;

    public bool IsRunning => _isRunning;
    public string? DegradedReason => _degradedReason;
    public long QueriesObserved => Volatile.Read(ref _queriesObserved);
    public long MappingsRecorded => Volatile.Read(ref _mappingsRecorded);

    public EtwDnsWatcher(DnsDomainCache dnsCache)
        : this(dnsCache, () => new WindowsEtwSession(DnsClient), IsEnabledFromEnvironment())
    {
    }

    internal EtwDnsWatcher(DnsDomainCache dnsCache, Func<IEtwSession> sessionFactory, bool enabled = true)
    {
        _dnsCache = dnsCache;
        _sessionFactory = sessionFactory;
        _enabled = enabled;
    }

    internal static bool IsEnabledFromEnvironment(string? rawValue = null)
    {
        var value = (rawValue ?? Environment.GetEnvironmentVariable(EnableEnvVar))?.Trim();
        if (string.IsNullOrEmpty(value))
            return true;
        return !(value.Equals("0", StringComparison.OrdinalIgnoreCase)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("off", StringComparison.OrdinalIgnoreCase)
            || value.Equals("no", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Starts the ETW session if enabled. Never throws on ETW session limits or access denials.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_isRunning)
                return true;

            if (!_enabled)
            {
                _degradedReason = $"Disabled via {EnableEnvVar}";
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                _degradedReason = "ETW DNS attribution is only supported on Windows";
                return false;
            }

            IEtwSession? session = null;
            try
            {
                session = _sessionFactory();
                var result = session.Start((eventId, _, processId, userData) => HandleEvent(eventId, userData, processId));
                if (result.Started)
                {
                    _session = session;
                    _isRunning = true;
                    _degradedReason = null;
                    return true;
                }

                _degradedReason = result.DegradedReason ?? DescribeEtwError(result.ErrorCode);
                Trace.TraceWarning($"ETW DNS attribution unavailable ({_degradedReason}); continuing with port-53 DNS parsing.");
                session.Dispose();
                return false;
            }
            catch (Exception ex)
            {
                _degradedReason = $"ETW DNS session error: {ex.Message}";
                Trace.TraceWarning($"ETW DNS attribution failed to start ({ex.Message}); continuing with port-53 DNS parsing.");
                session?.Dispose();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            var toStop = _session;
            _session = null;
            _isRunning = false;

            if (toStop is not null)
            {
                try
                {
                    toStop.Stop();
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"Stopping ETW DNS session failed: {ex.Message}");
                }
                finally
                {
                    toStop.Dispose();
                }
            }
        }
    }

    /// <param name="processId">The program that made the lookup, or 0 when that isn't known.</param>
    internal void HandleEvent(ushort eventId, ReadOnlySpan<byte> userData, uint processId = 0)
    {
        if (eventId == EtwDnsParser.EventIdQueryInitiated)
        {
            if (EtwDnsParser.TryParseEvent3006(userData, out var query) && query.QueryName.Length > 0)
                Interlocked.Increment(ref _queriesObserved);
            return;
        }

        if (eventId == EtwDnsParser.EventIdQueryCompleted)
        {
            if (!EtwDnsParser.TryParseEvent3008(userData, out var completed) || completed.QueryStatus != 0)
                return;

            var records = EtwDnsParser.ParseQueryResults(completed.QueryName, completed.QueryResults);
            if (records.Count == 0)
                return;

            _dnsCache.RecordResponse(records, processId);
            Interlocked.Add(ref _mappingsRecorded, records.Count);
        }
    }

    internal static string DescribeEtwError(uint errorCode) => errorCode switch
    {
        WindowsEtwNative.ErrorNoSystemResources =>
            "Windows ETW session limit reached (error 1450); falling back to port-53 DNS sniffing",
        WindowsEtwNative.ErrorAccessDenied =>
            "Administrator privileges required for ETW DNS tracing (error 5); falling back to port-53 DNS sniffing",
        WindowsEtwNative.ErrorAlreadyExists =>
            "ETW DNS session name is already in use (error 183); falling back to port-53 DNS sniffing",
        _ => $"ETW DNS session failed with Windows error {errorCode}; falling back to port-53 DNS sniffing"
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Stop();
    }
}

/// <summary>Native real-time Windows ETW consumer for one provider's events.</summary>
internal sealed class WindowsEtwSession : IEtwSession
{
    private const int LoggerNameBufferChars = 128;

    private readonly EtwProvider _provider;
    private readonly string _sessionName;
    private ulong _sessionHandle;
    private ulong _traceHandle = WindowsEtwNative.InvalidProcessedTraceHandle;
    private IntPtr _loggerNamePtr = IntPtr.Zero;
    private Thread? _consumerThread;
    private bool _consumerStarted;
    private int _nativeResourcesReleased;
    private volatile bool _stopping;
    private EtwRawEventHandler? _onEvent;

    // Pinned delegate references kept alive for the entire duration of ProcessTrace.
    private WindowsEtwNative.EventRecordCallback? _eventCallback;
    private WindowsEtwNative.EventTraceBufferCallback? _bufferCallback;

    public WindowsEtwSession(EtwProvider provider)
    {
        _provider = provider;
        _sessionName = provider.SessionName;
    }

    public EtwSessionStartResult Start(EtwRawEventHandler onEvent)
    {
        _onEvent = onEvent;
        _stopping = false;

        uint status = StartRealTimeSession(out ulong sessionHandle);
        if (status == WindowsEtwNative.ErrorAlreadyExists)
        {
            // Clean up any orphaned real-time session left behind after an abrupt process crash.
            StopSessionByName(_sessionName);
            status = StartRealTimeSession(out sessionHandle);
        }

        if (status != 0)
            return EtwSessionStartResult.Failed(status);

        _sessionHandle = sessionHandle;

        var providerId = _provider.Id;
        status = WindowsEtwNative.EnableTraceEx2(
            _sessionHandle,
            ref providerId,
            WindowsEtwNative.EventControlCodeEnableProvider,
            WindowsEtwNative.TraceLevelInformation,
            matchAnyKeyword: _provider.Keyword,
            matchAllKeyword: 0,
            timeout: 0,
            enableParameters: IntPtr.Zero);

        if (status != 0)
        {
            Stop();
            return EtwSessionStartResult.Failed(status);
        }

        _eventCallback = OnEventRecord;
        _bufferCallback = OnBufferCallback;
        _loggerNamePtr = Marshal.StringToCoTaskMemUni(_sessionName);

        var logfile = new WindowsEtwNative.EVENT_TRACE_LOGFILEW
        {
            LoggerName = _loggerNamePtr,
            ProcessTraceMode = WindowsEtwNative.ProcessTraceModeRealTime | WindowsEtwNative.ProcessTraceModeEventRecord,
            BufferCallback = Marshal.GetFunctionPointerForDelegate(_bufferCallback),
            EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_eventCallback)
        };

        ulong traceHandle = WindowsEtwNative.OpenTraceW(ref logfile);
        if (traceHandle == WindowsEtwNative.InvalidProcessedTraceHandle)
        {
            uint openErr = (uint)Marshal.GetLastWin32Error();
            Stop();
            return EtwSessionStartResult.Failed(openErr);
        }

        _traceHandle = traceHandle;
        _consumerThread = new Thread(RunConsumerLoop)
        {
            IsBackground = true,
            Name = _sessionName
        };
        _consumerThread.Start();
        _consumerStarted = true;
        return EtwSessionStartResult.Ok();
    }

    private void RunConsumerLoop()
    {
        ulong handle = _traceHandle;
        try
        {
            if (handle == WindowsEtwNative.InvalidProcessedTraceHandle)
                return;

            ulong[] handles = [handle];
            _ = WindowsEtwNative.ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"The {_sessionName} ETW consumer loop exited with error: {ex.Message}");
        }
        finally
        {
            // Release native memory and callback GC roots only after ProcessTrace has returned.
            ReleaseNativeResources();
        }
    }

    private unsafe void OnEventRecord(IntPtr eventRecordPtr)
    {
        if (_stopping || eventRecordPtr == IntPtr.Zero)
            return;

        try
        {
            var record = *(WindowsEtwNative.EVENT_RECORD*)eventRecordPtr;
            if (record.EventHeader.ProviderId != _provider.Id)
                return;

            var described = record.EventHeader.EventDescriptor;
            if (!_provider.EventIds.AsSpan().Contains(described.Id))
                return;

            if (record.UserData == IntPtr.Zero || record.UserDataLength == 0)
                return;

            var data = new ReadOnlySpan<byte>((void*)record.UserData, record.UserDataLength);
            _onEvent?.Invoke(described.Id, described.Version, record.EventHeader.ProcessId, data);
        }
        catch
        {
            // Never let a malformed ETW payload terminate the native ProcessTrace callback thread.
        }
    }

    private uint OnBufferCallback(IntPtr _) => _stopping ? 0u : 1u;

    public void Stop()
    {
        _stopping = true;

        if (_sessionHandle != 0)
        {
            StopSessionByHandle(_sessionHandle, _sessionName);
            _sessionHandle = 0;
        }

        if (_traceHandle != WindowsEtwNative.InvalidProcessedTraceHandle)
        {
            _ = WindowsEtwNative.CloseTrace(_traceHandle);
            _traceHandle = WindowsEtwNative.InvalidProcessedTraceHandle;
        }

        if (_consumerThread is { IsAlive: true } thread && thread != Thread.CurrentThread)
        {
            _ = thread.Join(TimeSpan.FromSeconds(1.5));
        }
        _consumerThread = null;

        // If the consumer thread was started, its finally block owns freeing _loggerNamePtr and
        // releasing the pinned delegates once ProcessTrace returns (avoiding use-after-free if Join timed out).
        if (!_consumerStarted)
            ReleaseNativeResources();
    }

    private void ReleaseNativeResources()
    {
        if (Interlocked.Exchange(ref _nativeResourcesReleased, 1) != 0)
            return;

        if (_loggerNamePtr != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_loggerNamePtr);
            _loggerNamePtr = IntPtr.Zero;
        }

        _eventCallback = null;
        _bufferCallback = null;
    }

    public void Dispose() => Stop();

    private uint StartRealTimeSession(out ulong sessionHandle)
    {
        int propsSize = Marshal.SizeOf<WindowsEtwNative.EVENT_TRACE_PROPERTIES>();
        int totalSize = propsSize + (LoggerNameBufferChars * sizeof(char));
        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            ZeroMemory(buffer, totalSize);
            var props = new WindowsEtwNative.EVENT_TRACE_PROPERTIES
            {
                Wnode = new WindowsEtwNative.WNODE_HEADER
                {
                    BufferSize = (uint)totalSize,
                    Flags = WindowsEtwNative.WnodeFlagTracedGuid,
                    ClientContext = 1 // QPC clock
                },
                BufferSize = 64,
                MinimumBuffers = 2,
                MaximumBuffers = 16,
                LogFileMode = WindowsEtwNative.EventTraceRealTimeMode,
                FlushTimer = 1,
                LoggerNameOffset = (uint)propsSize
            };
            Marshal.StructureToPtr(props, buffer, fDeleteOld: false);
            return WindowsEtwNative.StartTraceW(out sessionHandle, _sessionName, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void StopSessionByName(string sessionName)
    {
        StopSessionInternal(0, sessionName);
    }

    private static void StopSessionByHandle(ulong handle, string sessionName)
    {
        StopSessionInternal(handle, sessionName);
    }

    private static void StopSessionInternal(ulong handle, string sessionName)
    {
        int propsSize = Marshal.SizeOf<WindowsEtwNative.EVENT_TRACE_PROPERTIES>();
        int totalSize = propsSize + (LoggerNameBufferChars * sizeof(char));
        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            ZeroMemory(buffer, totalSize);
            var props = new WindowsEtwNative.EVENT_TRACE_PROPERTIES
            {
                Wnode = new WindowsEtwNative.WNODE_HEADER
                {
                    BufferSize = (uint)totalSize,
                    Flags = WindowsEtwNative.WnodeFlagTracedGuid
                },
                LoggerNameOffset = (uint)propsSize
            };
            Marshal.StructureToPtr(props, buffer, fDeleteOld: false);
            _ = WindowsEtwNative.ControlTraceW(handle, sessionName, buffer, WindowsEtwNative.EventTraceControlStop);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static unsafe void ZeroMemory(IntPtr ptr, int length)
    {
        new Span<byte>((void*)ptr, length).Clear();
    }
}

internal static class WindowsEtwNative
{
    internal const uint ErrorAccessDenied = 5;
    internal const uint ErrorAlreadyExists = 183;
    internal const uint ErrorNoSystemResources = 1450;

    internal const uint WnodeFlagTracedGuid = 0x00020000;
    internal const uint EventTraceRealTimeMode = 0x00000100;
    internal const uint EventTraceControlStop = 1;
    internal const uint EventControlCodeEnableProvider = 1;
    internal const byte TraceLevelInformation = 4;

    internal const uint ProcessTraceModeRealTime = 0x00000100;
    internal const uint ProcessTraceModeEventRecord = 0x10000000;
    internal const ulong InvalidProcessedTraceHandle = unchecked((ulong)-1);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void EventRecordCallback(IntPtr eventRecord);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate uint EventTraceBufferCallback(IntPtr logfile);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    internal static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    internal static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    internal static extern uint ProcessTrace(
        [In] ulong[] handleArray,
        uint handleCount,
        IntPtr startTime,
        IntPtr endTime);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    internal static extern uint CloseTrace(ulong traceHandle);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SYSTEMTIME
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        public fixed char StandardName[32];
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        public fixed char DaylightName[32];
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EVENT_TRACE_LOGFILEW
    {
        public IntPtr LogFileName;
        public IntPtr LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }
}
