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
    /// How the app shares the whole-PC limit with other apps when traffic fills it. Applies to
    /// Limit and Allow rules. <see cref="Priority"/> is something else: the order rules match in.
    /// </summary>
    public TrafficPriority TrafficPriority { get; set; } = TrafficPriority.Normal;

    public string? RemoteAddressFilter { get; set; }
    public int? RemotePortFilter { get; set; }
    public string? ProtocolFilter { get; set; }
    public string[]? CountryFilter { get; set; }
    public string? DnsDomainFilter { get; set; }

    public DateTime? ActiveFrom { get; set; }
    public DateTime? ActiveUntil { get; set; }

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
        if (network is null || (MeteredOnly && !network.Metered))
            return false;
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

    public int Priority { get; set; }

    public bool MatchesProcess(string processName, string? processPath) =>
        MatchesProcess(processName, processPath, services: null);

    /// <param name="services">The services running in the process, null when there are none or they aren't known.</param>
    public bool MatchesProcess(string processName, string? processPath, IReadOnlyList<string>? services)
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
                return WildcardMatcher.IsMatch(processPath, ProcessPath);
            return processPath.Equals(ProcessPath, StringComparison.OrdinalIgnoreCase);
        }

        if (ProcessName is not null)
            return processName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase);

        return false;
    }

    public bool MatchesConnection(IPAddress? remoteAddress, int? remotePort, string? protocol)
    {
        if (ProtocolFilter is not null && protocol is not null &&
            !ProtocolFilter.Equals(protocol, StringComparison.OrdinalIgnoreCase))
            return false;

        if (RemotePortFilter.HasValue && remotePort.HasValue && RemotePortFilter.Value != remotePort.Value)
            return false;

        if (RemoteAddressFilter is not null && remoteAddress is not null)
        {
            if (RemoteAddressFilter.Contains('/'))
            {
                if (!MatchesCidr(remoteAddress, RemoteAddressFilter))
                    return false;
            }
            else
            {
                // Trimmed, as IsValidRemoteAddressFilter reads it: "1.2.3.4 " passed the check and
                // then never matched, so a Block rule on it blocked nothing.
                if (!IPAddress.TryParse(RemoteAddressFilter.AsSpan().Trim(), out var filterIp) ||
                    !filterIp.Equals(remoteAddress))
                    return false;
            }
        }

        return true;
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
        RemoteAddressFilter is not null || RemotePortFilter.HasValue ||
        ProtocolFilter is not null || CountryFilter is { Length: > 0 } ||
        DnsDomainFilter is not null;

    public bool MatchesDomain(string? resolvedDomain)
    {
        if (DnsDomainFilter is null)
            return true;
        if (resolvedDomain is null)
            return false;

        if (DnsDomainFilter.StartsWith("*."))
        {
            var suffix = DnsDomainFilter[1..]; // ".example.com"
            return resolvedDomain.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                   resolvedDomain.Equals(DnsDomainFilter[2..], StringComparison.OrdinalIgnoreCase);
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
        return CountryFilter.Any(c => c.Equals(countryCode, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesCidr(IPAddress address, string cidr)
    {
        var span = cidr.AsSpan().Trim();
        int slash = span.IndexOf('/');
        if (slash <= 0 || slash == span.Length - 1)
            return false;
        if (!IPAddress.TryParse(span[..slash], out var network) ||
            !int.TryParse(span[(slash + 1)..], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var prefixLen))
            return false;

        Span<byte> networkBytes = stackalloc byte[16];
        Span<byte> addressBytes = stackalloc byte[16];
        if (!network.TryWriteBytes(networkBytes, out int netLen) ||
            !address.TryWriteBytes(addressBytes, out int addrLen) ||
            netLen != addrLen)
            return false;

        int maxBits = netLen * 8;
        if (prefixLen < 0 || prefixLen > maxBits)
            return false;

        var fullBytes = prefixLen / 8;
        var remainingBits = prefixLen % 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (networkBytes[i] != addressBytes[i])
                return false;
        }

        if (remainingBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            if ((networkBytes[fullBytes] & mask) != (addressBytes[fullBytes] & mask))
                return false;
        }

        return true;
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
        TrafficPriority = TrafficPriority,
        RemoteAddressFilter = RemoteAddressFilter,
        RemotePortFilter = RemotePortFilter,
        ProtocolFilter = ProtocolFilter,
        CountryFilter = CountryFilter?.ToArray(),
        DnsDomainFilter = DnsDomainFilter,
        ActiveFrom = ActiveFrom,
        ActiveUntil = ActiveUntil,
        Schedule = Schedule is null ? null : new RuleSchedule
        {
            StartTime = Schedule.StartTime,
            EndTime = Schedule.EndTime,
            ActiveDays = Schedule.ActiveDays?.ToArray()
        },
        MeteredOnly = MeteredOnly,
        NetworkNames = NetworkNames?.ToArray(),
        Quota = Quota is null ? null : new QuotaConfig
        {
            LimitBytes = Quota.LimitBytes,
            Period = Quota.Period,
            OnExceeded = Quota.OnExceeded,
            ThrottleBytesPerSecond = Quota.ThrottleBytesPerSecond,
            WarningPercent = Quota.WarningPercent
        },
        ProfileName = ProfileName,
        GroupName = GroupName,
        Priority = Priority
    };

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
    /// <see cref="IsActiveNow()"/>, and its network condition holds on <paramref name="network"/>.
    /// A rule whose condition doesn't hold is passed over like one that's off, with
    /// <see cref="Enabled"/> left as it is.
    /// </summary>
    public bool IsActiveNow(NetworkState? network) => IsActiveNow() && AppliesOn(network);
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
    public QuotaAction OnExceeded { get; set; } = QuotaAction.Throttle;
    public long ThrottleBytesPerSecond { get; set; } = 10 * 1024;
    public int WarningPercent { get; set; } = 80;
}

public class RuleSchedule
{
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    public DayOfWeek[]? ActiveDays { get; set; }

    public bool IsActiveAt(DateTime utcNow)
    {
        var localNow = utcNow.Kind == DateTimeKind.Utc ? utcNow.ToLocalTime() : utcNow;

        if (ActiveDays is { Length: > 0 } && !ActiveDays.Contains(localNow.DayOfWeek))
            return false;

        if (StartTime.HasValue && EndTime.HasValue)
        {
            var timeNow = TimeOnly.FromDateTime(localNow);
            if (StartTime.Value <= EndTime.Value)
                return timeNow >= StartTime.Value && timeNow <= EndTime.Value;
            return timeNow >= StartTime.Value || timeNow <= EndTime.Value;
        }

        return true;
    }
}
