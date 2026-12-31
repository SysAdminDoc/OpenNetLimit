using System.Net;
using System.Text.Json.Serialization;
using OpenNetLimit.Core;

namespace OpenNetLimit.Core.Models;

public enum RuleAction
{
    Limit,
    Block,
    Allow
}

public enum RuleDirection
{
    Both,
    Download,
    Upload
}

public class BandwidthRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    private string? _processName;
    public string? ProcessName
    {
        get => _processName;
        set => _processName = ProcessNames.Normalize(value);
    }
    public string? ProcessPath { get; set; }

    /// <summary>The process Windows runs shared services in.</summary>
    public const string ServiceHostName = "svchost";

    /// <summary>
    /// The rule is on svchost itself, by name or by the file its path ends in, rather than on a
    /// service. Such a rule never matches, since a svchost is reached only through a service in
    /// it. A wildcard path that takes svchost in among other programs isn't one, and neither is
    /// a full path to a svchost.exe outside Windows' folders, which is some other program's copy
    /// whatever name the rule gives it.
    /// </summary>
    public bool TargetsServiceHost()
    {
        if (ServiceName is not null)
            return false;
        var onName = string.Equals(ProcessName, ServiceHostName, StringComparison.OrdinalIgnoreCase);
        var path = ProcessPath?.Trim().Trim('"');
        var file = string.IsNullOrEmpty(path) ? null : Path.GetFileName(path);
        if (file is null || file.IndexOfAny(['*', '?']) >= 0
            || !string.Equals(ProcessNames.Normalize(file), ServiceHostName, StringComparison.OrdinalIgnoreCase))
            return onName;
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || folder.IndexOfAny(['*', '?']) >= 0 || WindowsFolders.NamedIn(path))
            return true;
        // A copy. Rules match by path first, so a path a program can run from decides. One
        // written any other way never equals a program's, which leaves the name.
        return onName && !CouldBeAProgramsPath(ProcessPath!);
    }

    /// <summary>
    /// The path could be one Windows gives a running program: a drive, share or \Device\ path,
    /// with no quotes, spaces or variable around it and no "." or ".." folders, doubled
    /// backslashes or forward slashes left to resolve. The caller has already turned away a
    /// \\?\ one by its "?", and a \\.\ one has a "." folder.
    /// </summary>
    private static bool CouldBeAProgramsPath(string path) =>
        path == path.Trim() && path.IndexOfAny(['/', '\0']) < 0
        && path.IndexOf(@"\\", 1, StringComparison.Ordinal) < 0
        && (Path.IsPathFullyQualified(path) || path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        && !path.Split('\\').Any(folder => folder is "." or "..");

    /// <summary>
    /// The one file the rule is on, as written. Null for a rule by name, on a service or with a
    /// publisher, for a wildcard path, which covers whatever fits it, and for a path written in a
    /// way no running program's ever is.
    /// </summary>
    public string? OnlyProgramFile() =>
        ServiceName is null && string.IsNullOrWhiteSpace(PublisherFilter)
        && ProcessPath is { Length: > 0 } path && path.IndexOfAny(['*', '?']) < 0 && CouldBeAProgramsPath(path)
            ? path : null;

    /// <summary>
    /// Windows' own svchost: one by that name with no path to go on, or one in Windows' folders.
    /// A copy anywhere else is some other program under its name, which rules reach like any other.
    /// </summary>
    public static bool IsServiceHost(string processName, string? processPath) =>
        processName.Equals(ServiceHostName, StringComparison.OrdinalIgnoreCase)
        && (processPath is null || WindowsFolders.Contain(processPath));

    private string? _serviceName;

    /// <summary>
    /// A Windows service, by its short name ("DoSvc", "BITS"). The rule then covers the process
    /// the service runs in, which for most services is a svchost of their own.
    /// </summary>
    public string? ServiceName
    {
        get => _serviceName;
        set => _serviceName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public RuleAction Action { get; set; } = RuleAction.Limit;
    public RuleDirection Direction { get; set; } = RuleDirection.Both;

    public long DownloadBytesPerSecond { get; set; }
    public long UploadBytesPerSecond { get; set; }

    /// <summary>
    /// Every process of the program gets the rates, and a used-up data cap's slowdown, to itself.
    /// Off unless set: the program's processes share them, and one share of the whole-PC limit. A
    /// rule with a connection filter has one limit for all it matches, whatever this says, and the
    /// processes of a program that runs other apps (<see cref="HostPrograms"/>) never share.
    /// </summary>
    public bool LimitEachProcess { get; set; }

    /// <summary>
    /// The programs it starts follow the rule with it and share its limit for as long as they run,
    /// and so do the ones those start. One with a rule of its own follows that one. Off unless set.
    /// </summary>
    public bool IncludeChildren { get; set; }

    /// <summary>
    /// Whether <see cref="IncludeChildren"/> means something here. Not for a service, or for the
    /// parts of Windows that start everything else.
    /// </summary>
    [JsonIgnore]
    public bool CanIncludeChildren => ServiceName is null && !ShellPrograms.Contains(ProcessName, ProcessPath);

    /// <summary>
    /// How the app shares the whole-PC limit with other apps when traffic fills it. Applies to
    /// Limit and Allow rules. <see cref="Priority"/> is something else: the order rules match in.
    /// </summary>
    public TrafficPriority TrafficPriority { get; set; } = TrafficPriority.Normal;

    /// <summary>
    /// Leaves what the rule matches out of the whole-PC speed limit: it's never slowed by it and
    /// takes no share of it. The rule's own rates still hold, and the traffic still counts toward
    /// every data cap. Applies to Limit and Allow rules.
    /// </summary>
    public bool SkipPcLimit { get; set; }

    private string? _remoteAddressFilter;
    private ParsedRemoteFilter _parsedRemote;

    public string? RemoteAddressFilter
    {
        get => _remoteAddressFilter;
        set
        {
            _remoteAddressFilter = value;
            _parsedRemote = ParsedRemoteFilter.Parse(value);
        }
    }

    /// <summary>The rule covers only internet traffic or only the local network's. All unless set.</summary>
    public TrafficScope TrafficScope { get; set; } = TrafficScope.All;

    /// <summary>The remote ports the rule covers, or null for any. A plain number converts to one port.</summary>
    public PortFilter? RemotePortFilter { get; set; }
    private string? _protocolFilter;
    private string? _dnsDomainFilter;

    /// <summary>Tcp or Udp, without the spaces it may have come with, which would never match.</summary>
    public string? ProtocolFilter
    {
        get => _protocolFilter;
        set => _protocolFilter = value?.Trim();
    }

    public string[]? CountryFilter { get; set; }

    /// <summary>A host name, or *.example.com, without the spaces it may have come with.</summary>
    public string? DnsDomainFilter
    {
        get => _dnsDomainFilter;
        set => _dnsDomainFilter = value?.Trim();
    }

    /// <summary>
    /// Optional verified Authenticode publisher name (e.g. <c>Discord Inc.</c>) required when matching
    /// path rules so wildcard patterns cannot be abused by unsigned or third-party lookalikes.
    /// </summary>
    public string? PublisherFilter { get; set; }

    /// <summary>The verified signer's organization, for spotting name changes only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PublisherOrganization { get; set; }

    private DateTime? _activeFrom;
    private DateTime? _activeUntil;

    /// <summary>Kept in UTC, whatever offset it came with. One without an offset counts as UTC.</summary>
    public DateTime? ActiveFrom
    {
        get => _activeFrom;
        set => _activeFrom = ToUtc(value);
    }

    /// <summary>Kept in UTC, whatever offset it came with. One without an offset counts as UTC.</summary>
    public DateTime? ActiveUntil
    {
        get => _activeUntil;
        set => _activeUntil = ToUtc(value);
    }

    private static DateTime? ToUtc(DateTime? time) => time switch
    {
        null => null,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        { } other => DateTime.SpecifyKind(other, DateTimeKind.Utc)
    };

    public RuleSchedule? Schedule { get; set; }

    /// <summary>
    /// The rule applies only while Windows counts the PC's connection as metered. Off unless set,
    /// so a rule saved before this existed applies on any network, as it did.
    /// </summary>
    public bool MeteredOnly { get; set; }

    /// <summary>
    /// The rule applies only while the PC is on one of these networks, by the profile name Windows
    /// shows in Settings (a Wi-Fi network's name, or "Network 2" and the like for Ethernet). Names
    /// match whatever their case. Null or empty: any network.
    /// </summary>
    public string[]? NetworkNames { get; set; }

    /// <summary>The rule follows the network: metered only, or only on some networks, or both.</summary>
    [JsonIgnore]
    public bool HasNetworkCondition => MeteredOnly || NetworkNames is { Length: > 0 };

    /// <summary>
    /// Whether the rule's network condition holds on <paramref name="network"/>. A rule without
    /// one applies on any network. One with a condition doesn't while the network isn't known
    /// (null), since the PC may not be on the network it's for.
    /// </summary>
    public bool AppliesOn(NetworkState? network)
    {
        if (!HasNetworkCondition)
            return true;
        return network is not null && (!MeteredOnly || network.Metered) && IsOnItsNetwork(network);
    }

    /// <summary>The PC is on one of the rule's networks, or it names none.</summary>
    private bool IsOnItsNetwork(NetworkState network)
    {
        if (NetworkNames is not { Length: > 0 } names)
            return true;
        // A loop, not LINQ: the packet loop asks this for every packet a rule could match.
        foreach (var name in names)
        {
            if (network.IsOn(name))
                return true;
        }
        return false;
    }

    public QuotaConfig? Quota { get; set; }

    public string? ProfileName { get; set; }

    public string? GroupName { get; set; }

    public const int MaxNoteLength = 500;
    private string? _note;

    /// <summary>What the user wrote down about the rule, like why it's there. Nothing goes by it.</summary>
    public string? Note
    {
        get => _note;
        set => _note = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public int Priority { get; set; }

    /// <summary>
    /// Optional non-blocking cached Authenticode publisher lookup configured by the service host so
    /// 2/3-argument <see cref="MatchesProcess"/> callers (such as <c>TrafficMonitor.BlockedByRule</c>)
    /// evaluate <see cref="PublisherFilter"/> without disk I/O. Null by default (fail-closed).
    /// </summary>
    public static Func<string, string?>? DefaultPublisherResolver { get; set; }

    public bool MatchesProcess(string processName, string? processPath) =>
        MatchesProcess(processName, processPath, services: null, publisherResolver: DefaultPublisherResolver);

    /// <param name="services">The services running in the process, null when there are none or they aren't known.</param>
    public bool MatchesProcess(string processName, string? processPath, IReadOnlyList<string>? services) =>
        MatchesProcess(processName, processPath, services, publisherResolver: DefaultPublisherResolver);

    /// <summary>
    /// Matches process/path/service identity without evaluating <see cref="PublisherFilter"/>, for
    /// desktop UI rule-lookup helpers that do not verify Authenticode signatures locally.
    /// </summary>
    public bool MatchesProcessIgnoringPublisher(string processName, string? processPath, IReadOnlyList<string>? services = null) =>
        MatchesProcessIdentity(processName, processPath, services);

    /// <summary>
    /// Evaluates process/path/service identity plus any optional <see cref="PublisherFilter"/>.
    /// When <see cref="PublisherFilter"/> is set, matching fails closed unless
    /// <paramref name="verifiedPublisher"/> matches it case-insensitively.
    /// </summary>
    public bool MatchesProcess(string processName, string? processPath, IReadOnlyList<string>? services, string? verifiedPublisher)
    {
        if (!MatchesProcessIdentity(processName, processPath, services))
            return false;

        return MatchesPublisher(verifiedPublisher);
    }

    /// <summary>
    /// Evaluates process/path/service identity and resolves the verified Authenticode publisher
    /// lazily via <paramref name="publisherResolver"/> only when <see cref="PublisherFilter"/> is set.
    /// </summary>
    public bool MatchesProcess(string processName, string? processPath, IReadOnlyList<string>? services,
        Func<string, string?>? publisherResolver)
    {
        if (!MatchesProcessIdentity(processName, processPath, services))
            return false;

        if (string.IsNullOrWhiteSpace(PublisherFilter))
            return true;

        var verified = !string.IsNullOrWhiteSpace(processPath) ? publisherResolver?.Invoke(processPath) : null;
        return MatchesPublisher(verified);
    }

    /// <summary>
    /// Whether the rule covers the process: it matches it, or it includes the programs a program
    /// starts and matches <paramref name="head"/>.
    /// </summary>
    /// <param name="head">The process this one follows the rule of (<see cref="Interfaces.IProcessFamilies"/>), null when none.</param>
    public bool Covers(string processName, string? processPath, IReadOnlyList<string>? services, FamilyHead? head,
        Func<string, string?>? publisherResolver) =>
        MatchesProcess(processName, processPath, services, publisherResolver)
        || (head is not null && IncludeChildren && MatchesProcess(head.Name, head.Path, services: null, publisherResolver));

    public bool MatchesPublisher(string? verifiedPublisher)
    {
        if (string.IsNullOrWhiteSpace(PublisherFilter))
            return true;
        if (string.IsNullOrWhiteSpace(verifiedPublisher))
            return false;
        return verifiedPublisher.Trim().Equals(PublisherFilter.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private bool MatchesProcessIdentity(string processName, string? processPath, IReadOnlyList<string>? services)
    {
        if (ServiceName is not null)
        {
            if (services is null)
                return false;
            foreach (var service in services)
            {
                if (service.Equals(ServiceName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // A svchost runs Windows services, often several at once. Only a rule on one of them by
        // name covers it, so a rule on svchost or a path that takes it in can't slow them all.
        if (IsServiceHost(processName, processPath))
            return false;

        if (ProcessPath is not null && processPath is not null)
        {
            if (ProcessPath.Contains('*') || ProcessPath.Contains('?'))
                return WildcardMatcher.IsPathMatch(processPath, ProcessPath);
            return processPath.Equals(ProcessPath, StringComparison.OrdinalIgnoreCase);
        }

        if (ProcessName is not null)
            return processName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase);

        return false;
    }

    /// <param name="loopback">WinDivert says the packet never leaves the PC.</param>
    /// <param name="pastALink">It crossed a dial-up link or one of Windows' own VPNs; see <see cref="PcLimitScope"/>.</param>
    public bool MatchesConnection(IPAddress? remoteAddress, int? remotePort, string? protocol,
        bool loopback = false, bool pastALink = false)
    {
        if (TrafficScope != TrafficScope.All && remoteAddress is not null
            && PcLimitScope.ScopeOf(remoteAddress, loopback, pastALink) != TrafficScope)
            return false;

        if (ProtocolFilter is not null && protocol is not null &&
            !ProtocolFilter.Equals(protocol, StringComparison.OrdinalIgnoreCase))
            return false;

        if (RemotePortFilter is not null && remotePort.HasValue && !RemotePortFilter.Contains(remotePort.Value))
            return false;

        if (_remoteAddressFilter is not null && remoteAddress is not null)
        {
            if (!_parsedRemote.Matches(remoteAddress))
                return false;
        }

        return true;
    }

    /// <summary>Whether <paramref name="filter"/> is a protocol traffic is matched by: Tcp or Udp.</summary>
    public static bool IsValidProtocolFilter(string filter) =>
        filter.Trim() is { } protocol
        && (protocol.Equals("Tcp", StringComparison.OrdinalIgnoreCase) || protocol.Equals("Udp", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="filter"/> is a name a lookup can have: a host name, or one after
    /// "*." for every name under it. An address like https://example.com/ or a * anywhere else
    /// never matches one.
    /// </summary>
    public static bool IsValidDomainFilter(string filter)
    {
        var name = filter.Trim();
        if (name.StartsWith("*.", StringComparison.Ordinal))
            name = name[2..];
        return name.Length is > 0 and <= 253
            && name.Split('.').All(label => label.Length is > 0 and <= 63
                && label.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
    }

    /// <summary>Whether <paramref name="filter"/> is a valid IP address or IP/prefix CIDR.</summary>
    public static bool IsValidRemoteAddressFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return false;
        var span = filter.AsSpan().Trim();
        int slash = span.IndexOf('/');
        if (slash < 0)
            return IPAddress.TryParse(span, out _);
        if (span[(slash + 1)..].IndexOf('/') >= 0)
            return false;
        if (!IPAddress.TryParse(span[..slash], out var network) ||
            !int.TryParse(span[(slash + 1)..], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var prefixLen))
            return false;
        int maxBits = network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        return prefixLen >= 0 && prefixLen <= maxBits;
    }

    public bool HasConnectionFilters =>
        TrafficScope != TrafficScope.All ||
        RemoteAddressFilter is not null || RemotePortFilter is not null ||
        ProtocolFilter is not null || CountryFilter is { Length: > 0 } ||
        DnsDomainFilter is not null;

    public bool MatchesDomain(string? resolvedDomain)
    {
        if (DnsDomainFilter is null)
            return true;
        if (resolvedDomain is null)
            return false;

        if (DnsDomainFilter.StartsWith("*.", StringComparison.Ordinal))
        {
            var domainSpan = resolvedDomain.AsSpan();
            return domainSpan.EndsWith(DnsDomainFilter.AsSpan(1), StringComparison.OrdinalIgnoreCase) ||
                   domainSpan.Equals(DnsDomainFilter.AsSpan(2), StringComparison.OrdinalIgnoreCase);
        }

        return resolvedDomain.Equals(DnsDomainFilter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the domain filter takes in any name the address was looked up by: the name its
    /// address record has, or any alias (CNAME) that led to it. <paramref name="otherNames"/>
    /// null means only <paramref name="resolvedDomain"/> is known.
    /// </summary>
    public bool MatchesDomain(string? resolvedDomain, IReadOnlyList<string>? otherNames)
    {
        if (DnsDomainFilter is null || MatchesDomain(resolvedDomain))
            return true;
        if (otherNames is null)
            return false;
        foreach (var name in otherNames)
        {
            if (MatchesDomain(name))
                return true;
        }
        return false;
    }

    public bool MatchesCountry(string? countryCode)
    {
        if (CountryFilter is not { Length: > 0 })
            return true;
        if (countryCode is null)
            return false;
        for (int i = 0; i < CountryFilter.Length; i++)
        {
            if (CountryFilter[i] is { } code && code.Equals(countryCode, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private readonly struct ParsedRemoteFilter
    {
        private readonly bool _valid;
        private readonly int _length;
        private readonly int _prefixLen;
        private readonly ulong _hi;
        private readonly ulong _lo;

        private ParsedRemoteFilter(int length, int prefixLen, ulong hi, ulong lo)
        {
            _valid = true;
            _length = length;
            _prefixLen = prefixLen;
            _hi = hi;
            _lo = lo;
        }

        public static ParsedRemoteFilter Parse(string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return default;
            var span = filter.AsSpan().Trim();
            int slash = span.IndexOf('/');
            IPAddress? network;
            int prefixLen;
            if (slash < 0)
            {
                if (!IPAddress.TryParse(span, out network))
                    return default;
                prefixLen = network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
            }
            else
            {
                if (slash == 0 || slash == span.Length - 1 || span[(slash + 1)..].IndexOf('/') >= 0)
                    return default;
                if (!IPAddress.TryParse(span[..slash], out network) ||
                    !int.TryParse(span[(slash + 1)..], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out prefixLen))
                    return default;
            }

            Span<byte> bytes = stackalloc byte[16];
            bytes.Clear();
            if (!network.TryWriteBytes(bytes, out int len))
                return default;
            int maxBits = len * 8;
            if (prefixLen < 0 || prefixLen > maxBits)
                return default;

            ulong hi = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes);
            ulong lo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
            return new ParsedRemoteFilter(len, prefixLen, hi, lo);
        }

        public bool Matches(IPAddress address)
        {
            if (!_valid)
                return false;
            Span<byte> bytes = stackalloc byte[16];
            bytes.Clear();
            if (!address.TryWriteBytes(bytes, out int len))
                return false;

            ulong addrHi = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes);
            ulong addrLo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
            if (len != _length)
            {
                // Unwrap IPv4-mapped IPv6 (::ffff:a.b.c.d) against IPv4 filters without allocating.
                if (len == 16 && _length == 4 && addrHi == 0 && (addrLo >> 32) == 0xFFFFUL)
                {
                    addrHi = (addrLo & 0xFFFF_FFFFUL) << 32;
                    addrLo = 0;
                }
                else
                {
                    return false;
                }
            }
            if (_prefixLen == 0)
                return true;
            if (_prefixLen <= 64)
            {
                ulong mask = _prefixLen == 64 ? ulong.MaxValue : ~((1UL << (64 - _prefixLen)) - 1UL);
                return (addrHi & mask) == (_hi & mask);
            }
            if (addrHi != _hi)
                return false;
            int rem = _prefixLen - 64;
            ulong loMask = rem == 64 ? ulong.MaxValue : ~((1UL << (64 - rem)) - 1UL);
            return (addrLo & loMask) == (_lo & loMask);
        }
    }

    public BandwidthRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        ProcessName = ProcessName,
        ProcessPath = ProcessPath,
        ServiceName = ServiceName,
        Action = Action,
        Direction = Direction,
        DownloadBytesPerSecond = DownloadBytesPerSecond,
        UploadBytesPerSecond = UploadBytesPerSecond,
        LimitEachProcess = LimitEachProcess,
        IncludeChildren = IncludeChildren,
        TrafficPriority = TrafficPriority,
        SkipPcLimit = SkipPcLimit,
        TrafficScope = TrafficScope,
        RemoteAddressFilter = RemoteAddressFilter,
        RemotePortFilter = RemotePortFilter,
        ProtocolFilter = ProtocolFilter,
        CountryFilter = CountryFilter?.ToArray(),
        DnsDomainFilter = DnsDomainFilter,
        PublisherFilter = PublisherFilter,
        PublisherOrganization = PublisherOrganization,
        ActiveFrom = ActiveFrom,
        ActiveUntil = ActiveUntil,
        Schedule = Schedule is null ? null : new RuleSchedule
        {
            StartTime = Schedule.StartTime,
            EndTime = Schedule.EndTime,
            MoreHours = Schedule.MoreHours?.ToArray(),
            ActiveDays = Schedule.ActiveDays?.ToArray()
        },
        MeteredOnly = MeteredOnly,
        NetworkNames = NetworkNames?.ToArray(),
        Quota = Quota is null ? null : new QuotaConfig
        {
            LimitBytes = Quota.LimitBytes,
            Period = Quota.Period,
            ResetDay = Quota.ResetDay,
            OnExceeded = Quota.OnExceeded,
            ThrottleBytesPerSecond = Quota.ThrottleBytesPerSecond,
            WarningPercent = Quota.WarningPercent
        },
        ProfileName = ProfileName,
        GroupName = GroupName,
        Note = Note,
        Priority = Priority
    };

    /// <summary>Whether the rule has a temporary expiration (<see cref="ActiveUntil"/>) that has already passed.</summary>
    public bool IsExpired(DateTime? utcNow = null) =>
        ActiveUntil.HasValue && (utcNow ?? DateTime.UtcNow) > ActiveUntil.Value;

    /// <summary>
    /// Whether the rule is on and in its hours and dates. The network condition isn't looked at
    /// here: the service decides by <see cref="IsActiveNow(NetworkState?)"/>.
    /// </summary>
    public bool IsActiveNow()
    {
        if (!Enabled) return false;
        var now = DateTime.UtcNow;
        if (ActiveFrom.HasValue && now < ActiveFrom.Value) return false;
        if (ActiveUntil.HasValue && now > ActiveUntil.Value) return false;
        if (Schedule is not null && !Schedule.IsActiveAt(now)) return false;
        return true;
    }

    /// <summary>
    /// Optional active-profile provider configured by the service host so 1-argument
    /// <see cref="IsActiveNow(NetworkState?)"/> callers (such as <c>TrafficMonitor.BlockedByRule</c>)
    /// respect the active rule profile. Null by default.
    /// </summary>
    public static Func<string?>? DefaultActiveProfileProvider { get; set; }

    /// <summary>
    /// Whether this rule applies under <paramref name="activeProfile"/>. Rules without a
    /// <see cref="ProfileName"/> apply in every profile.
    /// </summary>
    public bool AppliesInProfile(string? activeProfile) =>
        string.IsNullOrWhiteSpace(ProfileName)
        || (!string.IsNullOrWhiteSpace(activeProfile)
            && ProfileName.Trim().Equals(activeProfile.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <see cref="IsActiveNow()"/>, and its network condition holds on <paramref name="network"/>.
    /// A rule whose condition doesn't hold is passed over like one that's off, with
    /// <see cref="Enabled"/> left as it is.
    /// </summary>
    public bool IsActiveNow(NetworkState? network) =>
        DefaultActiveProfileProvider is { } provider
            ? IsActiveNow(network, provider())
            : IsActiveNow() && AppliesOn(network);

    /// <summary>
    /// <see cref="IsActiveNow()"/>, its network condition holds on <paramref name="network"/>,
    /// and it applies under <paramref name="activeProfile"/>.
    /// </summary>
    public bool IsActiveNow(NetworkState? network, string? activeProfile) =>
        StateAt(DateTime.UtcNow, network, activeProfile) == RuleState.Applies;

    /// <summary>
    /// The first thing in the rule itself that keeps it from applying, or <see cref="RuleState.Applies"/>.
    /// It can't see what other rules do. The packet loop asks this, so it makes no garbage.
    /// </summary>
    public RuleState StateAt(DateTime utcNow, NetworkState? network, string? activeProfile)
    {
        if (!Enabled)
            return RuleState.Off;
        if (IsExpired(utcNow))
            return RuleState.Expired;
        if (!AppliesInProfile(activeProfile))
            return RuleState.OtherProfile;
        if (!IsInHoursAt(utcNow))
            return RuleState.Waiting;
        if (AppliesOn(network))
            return RuleState.Applies;
        if (network is null)
            return RuleState.NetworkUnknown;
        return IsOnItsNetwork(network) ? RuleState.NotMetered : RuleState.OtherNetwork;
    }

    /// <summary>Past its first day and inside its schedule. Its last day is <see cref="IsExpired"/>.</summary>
    private bool IsInHoursAt(DateTime utcNow) =>
        !(ActiveFrom > utcNow) && Schedule?.IsActiveAt(utcNow) != false;

    /// <summary>
    /// When the rule's dates and hours next let it apply, in local time, or null when it runs out
    /// before that.
    /// </summary>
    public DateTime? NextStart(DateTime utcNow)
    {
        var from = ActiveFrom is { } first && first > utcNow ? first : utcNow;
        var next = Schedule is null || Schedule.IsActiveAt(from)
            ? from.ToLocalTime()
            : Schedule.NextStart(from.ToLocalTime());
        return ActiveUntil is { } until && next?.ToUniversalTime() > until ? null : next;
    }

    /// <summary>
    /// Whether this rule reaches every program <paramref name="rule"/> can, going by what the two
    /// say. False when that can't be told without a program to look at, as with two different patterns.
    /// </summary>
    internal bool CoversProgramsOf(BandwidthRule rule)
    {
        if (!Includes(string.IsNullOrWhiteSpace(PublisherFilter) ? null : PublisherFilter, rule.PublisherFilter))
            return false;
        if (ServiceName is not null || rule.ServiceName is not null)
            return string.Equals(ServiceName, rule.ServiceName, StringComparison.OrdinalIgnoreCase);
        if (rule.ProcessPath is not { } path)
            return ProcessPath is null && ProcessName is not null
                && string.Equals(ProcessName, rule.ProcessName, StringComparison.OrdinalIgnoreCase);
        return path.IndexOfAny(['*', '?']) >= 0
            ? string.Equals(ProcessPath, path, StringComparison.OrdinalIgnoreCase)
            : MatchesProcessIgnoringPublisher(ProcessNames.Normalize(Path.GetFileName(path)) ?? string.Empty, path);
    }

    /// <summary>
    /// Whether some program could be under both rules, going by what the two say. True when that
    /// can't be told, as with a pattern or two services that may share a process.
    /// </summary>
    internal bool CouldShareAProgramWith(BandwidthRule rule)
    {
        if (ServiceName is not null || rule.ServiceName is not null)
            return ServiceName is not null && rule.ServiceName is not null;
        return FileNameOf(this) is not { } name || FileNameOf(rule) is not { } other
            || name.Equals(other, StringComparison.OrdinalIgnoreCase);

        static string? FileNameOf(BandwidthRule rule) =>
            rule.ProcessPath is not { } path ? rule.ProcessName
            : path.IndexOfAny(['*', '?']) >= 0 ? null
            : ProcessNames.Normalize(Path.GetFileName(path));
    }

    /// <summary>
    /// Whether this rule takes in every connection <paramref name="rule"/> does, for a program both
    /// reach: each filter here is left out, the same as there, or takes in more ports or countries.
    /// </summary>
    internal bool CoversConnectionsOf(BandwidthRule rule) =>
        (TrafficScope == TrafficScope.All || TrafficScope == rule.TrafficScope)
        && Includes(RemoteAddressFilter, rule.RemoteAddressFilter)
        && (RemotePortFilter is null || rule.RemotePortFilter is { } ports && RemotePortFilter.Covers(ports))
        && Includes(ProtocolFilter, rule.ProtocolFilter)
        && Includes(DnsDomainFilter, rule.DnsDomainFilter)
        && (CountryFilter is not { Length: > 0 } countries
            || rule.CountryFilter is { Length: > 0 } others
                && others.All(code => countries.Contains(code, StringComparer.OrdinalIgnoreCase)));

    /// <summary>
    /// Whether the rule could cover a program by this name, with nothing else known about it. The
    /// name doesn't say which folder it ran from, who signed it or which service was in it, so
    /// those count as fitting.
    /// </summary>
    public bool CouldCoverName(string processName)
    {
        if (ServiceName is not null || processName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase))
            return true;
        // A "*" at the end takes in every program in the folders below.
        return ProcessPath is { } path && (path.EndsWith('*')
            || WildcardMatcher.IsMatch(processName, ProcessNames.Normalize(Path.GetFileName(path)) ?? string.Empty));
    }

    private static bool Includes(string? filter, string? other) =>
        filter is null || string.Equals(filter.Trim(), other?.Trim(), StringComparison.OrdinalIgnoreCase);
}

public enum QuotaPeriod
{
    Daily,
    Weekly,
    Monthly
}

public enum QuotaAction
{
    Throttle,
    Block,
    WarnOnly
}

public class QuotaConfig
{
    public long LimitBytes { get; set; }
    public QuotaPeriod Period { get; set; } = QuotaPeriod.Daily;

    /// <summary>
    /// The day of the month a monthly quota starts over on, 1 to 31. A month without that day has
    /// it on its last. Daily and weekly quotas don't use it. The 1st unless set, as it was before
    /// this existed.
    /// </summary>
    public int ResetDay { get; set; } = 1;

    public QuotaAction OnExceeded { get; set; } = QuotaAction.Throttle;
    public long ThrottleBytesPerSecond { get; set; } = 10 * 1024;
    public int WarningPercent { get; set; } = 80;

    /// <summary>The first day of the quota's period that <paramref name="today"/> falls in.</summary>
    public DateOnly PeriodStartOn(DateOnly today) => PeriodStartOn(Period, ResetDay, today);

    /// <summary>
    /// The first day of the period <paramref name="today"/> falls in: that day, that week's Monday,
    /// or the last <paramref name="resetDay"/> of the month to come round. Periods start at midnight.
    /// </summary>
    public static DateOnly PeriodStartOn(QuotaPeriod period, int resetDay, DateOnly today)
    {
        switch (period)
        {
            case QuotaPeriod.Weekly:
                return today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            case QuotaPeriod.Monthly:
                var start = ResetDayIn(today, resetDay);
                return start <= today ? start : ResetDayIn(today.AddMonths(-1), resetDay);
            default:
                return today;
        }
    }

    /// <summary>The first day of the period after the one that began on <paramref name="start"/>.</summary>
    public static DateOnly NextPeriodStart(QuotaPeriod period, int resetDay, DateOnly start) => period switch
    {
        QuotaPeriod.Weekly => start.AddDays(7),
        QuotaPeriod.Monthly => ResetDayIn(start.AddMonths(1), resetDay),
        _ => start.AddDays(1)
    };

    /// <summary>The reset day in the month <paramref name="day"/> is in, or that month's last day when it hasn't got one.</summary>
    private static DateOnly ResetDayIn(DateOnly day, int resetDay) =>
        new(day.Year, day.Month, Math.Clamp(resetDay, 1, DateTime.DaysInMonth(day.Year, day.Month)));
}

public class RuleSchedule
{
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }

    /// <summary>More hours on the same days, beside <see cref="StartTime"/> to <see cref="EndTime"/>.</summary>
    public ScheduleHours[]? MoreHours { get; set; }

    public DayOfWeek[]? ActiveDays { get; set; }

    /// <summary>
    /// Whether <see cref="MoreHours"/> can't work: a time is missing in them, or there are no hours
    /// for them to stand beside and the rule would be on all day.
    /// </summary>
    public bool HasWrongMoreHours() => MoreHours is { Length: > 0 } more
        && (StartTime is null || EndTime is null || more.Any(hours => hours is not { StartTime: not null, EndTime: not null }));

    /// <summary>
    /// Whether the schedule is on. Hours that run past midnight belong to the day they started on:
    /// Friday 22:00 to 06:00 ends on Saturday morning.
    /// </summary>
    public bool IsActiveAt(DateTime utcNow)
    {
        var localNow = utcNow.Kind == DateTimeKind.Utc ? utcNow.ToLocalTime() : utcNow;

        if (StartTime is not { } start || EndTime is not { } end)
            return IsActiveDay(localNow.DayOfWeek);
        if (IsWithin(start, end, localNow))
            return true;
        foreach (var hours in MoreHours ?? [])
        {
            if (hours is { StartTime: { } from, EndTime: { } to } && IsWithin(from, to, localNow))
                return true;
        }
        return false;
    }

    private bool IsWithin(TimeOnly start, TimeOnly end, DateTime localNow)
    {
        var timeNow = TimeOnly.FromDateTime(localNow);
        if (start <= end)
            return timeNow >= start && timeNow <= end && IsActiveDay(localNow.DayOfWeek);
        if (timeNow >= start)
            return IsActiveDay(localNow.DayOfWeek);
        return timeNow <= end && IsActiveDay(localNow.AddDays(-1).DayOfWeek);
    }

    /// <summary>
    /// The next time the hours begin after <paramref name="localNow"/>, in local time, or null when
    /// they never do. With days and no hours that's the start of the next such day.
    /// </summary>
    public DateTime? NextStart(DateTime localNow)
    {
        TimeOnly[] starts = StartTime is { } first && EndTime is not null
            ? [.. (MoreHours ?? []).Where(h => h is { StartTime: not null, EndTime: not null }).Select(h => h.StartTime!.Value).Append(first).Order()]
            : [TimeOnly.MinValue];
        for (int day = 0; day <= 7; day++)
        {
            foreach (var start in starts)
            {
                var begins = localNow.Date.AddDays(day).Add(start.ToTimeSpan());
                if (begins > localNow && IsActiveDay(begins.DayOfWeek))
                    return begins;
            }
        }
        return null;
    }

    private bool IsActiveDay(DayOfWeek day) => ActiveDays is not { Length: > 0 } || ActiveDays.Contains(day);
}

/// <summary>One stretch of a day. An end before the start is on the next day.</summary>
public sealed record ScheduleHours(TimeOnly? StartTime, TimeOnly? EndTime);
