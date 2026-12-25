using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

public class ProcessTrafficInfo
{
    public uint ProcessId { get; init; }
    public string ProcessName { get; set; } = string.Empty;
    public string? ProcessPath { get; set; }
    /// <summary>The first of <see cref="Services"/>, kept for clients that read one name.</summary>
    public string? ServiceName { get; set; }

    /// <summary>The Windows services running in the process, null when there are none or they aren't known yet.</summary>
    public string[]? Services { get; set; }

    /// <summary>
    /// Windows' own: no rule blocks or slows it. <see cref="NetworkingServices"/> says which of
    /// its services keep it that way, and is empty for a process like lsass that always is.
    /// </summary>
    public bool IsProtected { get; set; }

    /// <summary>The services in it that Windows networking needs (DNS, DHCP and the like), which no rule slows.</summary>
    public string[]? NetworkingServices { get; set; }

    public string? AppxPackage { get; set; }

    /// <summary>
    /// The program whose rule it follows because that one started it, or started what did. Null
    /// when it follows its own rules or none.
    /// </summary>
    public string? StartedBy { get; set; }

    /// <summary>The process <see cref="StartedBy"/> names.</summary>
    [JsonIgnore]
    public FamilyHead? Head { get; set; }

    /// <summary>What it had moved when it began to follow <see cref="Head"/>, which that one's data cap leaves out.</summary>
    [JsonIgnore]
    public long BytesBeforeHead { get; set; }

    /// <summary>The part of <see cref="BytesBeforeHead"/> that was on the local network.</summary>
    [JsonIgnore]
    public long LocalBytesBeforeHead { get; set; }

    private long _currentDownloadBytesPerSecond;
    public long CurrentDownloadBytesPerSecond
    {
        get => Volatile.Read(ref _currentDownloadBytesPerSecond);
        set => Volatile.Write(ref _currentDownloadBytesPerSecond, value);
    }

    private long _currentUploadBytesPerSecond;
    public long CurrentUploadBytesPerSecond
    {
        get => Volatile.Read(ref _currentUploadBytesPerSecond);
        set => Volatile.Write(ref _currentUploadBytesPerSecond, value);
    }

    private long _totalBytesReceived;
    public long TotalBytesReceived
    {
        get => Volatile.Read(ref _totalBytesReceived);
        set => Volatile.Write(ref _totalBytesReceived, value);
    }

    private long _totalBytesSent;
    public long TotalBytesSent
    {
        get => Volatile.Read(ref _totalBytesSent);
        set => Volatile.Write(ref _totalBytesSent, value);
    }

    private long _localBytesReceived;

    /// <summary>The part of <see cref="TotalBytesReceived"/> that came from the local network. The rest is internet traffic.</summary>
    public long LocalBytesReceived
    {
        get => Volatile.Read(ref _localBytesReceived);
        init => _localBytesReceived = value;
    }

    private long _localBytesSent;

    /// <summary>The part of <see cref="TotalBytesSent"/> that went to the local network. The rest is internet traffic.</summary>
    public long LocalBytesSent
    {
        get => Volatile.Read(ref _localBytesSent);
        init => _localBytesSent = value;
    }

    private long _repeatedBytesReceived;

    /// <summary>
    /// The part of <see cref="TotalBytesReceived"/> that crossed the network a second time, inside a
    /// VPN's tunnel or as its encrypted side, and counts for the PC there. The PC's total leaves it out.
    /// </summary>
    [JsonIgnore]
    public long RepeatedBytesReceived => Volatile.Read(ref _repeatedBytesReceived);

    private long _repeatedBytesSent;

    /// <summary><see cref="RepeatedBytesReceived"/> for uploads.</summary>
    [JsonIgnore]
    public long RepeatedBytesSent => Volatile.Read(ref _repeatedBytesSent);

    private long _repeatedLocalBytes;

    /// <summary>
    /// The repeated bytes, both ways, whose far end has a local address, a company's server inside
    /// the tunnel for one. Rules take that for the local network. None of it is in
    /// <see cref="LocalBytesReceived"/> and <see cref="LocalBytesSent"/>, since it went where the
    /// tunnel goes.
    /// </summary>
    [JsonIgnore]
    public long RepeatedLocalBytes
    {
        get => Volatile.Read(ref _repeatedLocalBytes);
        set => Volatile.Write(ref _repeatedLocalBytes, value);
    }

    /// <summary>
    /// Counts bytes, <paramref name="local"/> of them from the local network. <paramref name="repeated"/>
    /// says they count for the PC elsewhere (<see cref="RepeatedBytesReceived"/>).
    /// </summary>
    public void AddBytesReceived(long count, long local = 0, bool repeated = false)
    {
        Interlocked.Add(ref _totalBytesReceived, count);
        if (repeated)
            Interlocked.Add(ref _repeatedBytesReceived, count);
        if (local != 0)
            Interlocked.Add(ref repeated ? ref _repeatedLocalBytes : ref _localBytesReceived, local);
    }

    /// <summary><see cref="AddBytesReceived"/> for uploads.</summary>
    public void AddBytesSent(long count, long local = 0, bool repeated = false)
    {
        Interlocked.Add(ref _totalBytesSent, count);
        if (repeated)
            Interlocked.Add(ref _repeatedBytesSent, count);
        if (local != 0)
            Interlocked.Add(ref repeated ? ref _repeatedLocalBytes : ref _localBytesSent, local);
    }

    public long? DownloadLimitBytesPerSecond { get; set; }
    public long? UploadLimitBytesPerSecond { get; set; }

    /// <summary>
    /// The rule on it gives each process of the program the whole limit, or the program runs other
    /// apps, so its limit isn't one it shares with the program's other processes.
    /// </summary>
    public bool HasOwnLimit { get; set; }

    /// <summary>
    /// The speed of everything under its download limit, set only once that has been well past the
    /// limit for 10 seconds and while it still is: the limit isn't holding.
    /// </summary>
    public long? DownloadOverLimitBytesPerSecond { get; set; }

    /// <summary><see cref="DownloadOverLimitBytesPerSecond"/> for uploads.</summary>
    public long? UploadOverLimitBytesPerSecond { get; set; }

    /// <summary>
    /// Every packet it sends or gets is dropped: a Block rule on it, or a used-up quota that blocks.
    /// A Block rule that only covers some of its connections doesn't count.
    /// </summary>
    public bool IsBlocked { get; set; }

    /// <summary>How it shares the whole-PC limit, from the rule in force on it.</summary>
    public TrafficPriority TrafficPriority { get; set; } = TrafficPriority.Normal;

    /// <summary>The rule in force on it leaves it out of the whole-PC limit.</summary>
    public bool SkipsPcLimit { get; set; }

    public int ActiveConnectionCount { get; set; }

    public DateTime FirstSeenAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// <see cref="FirstSeenAt"/> by <see cref="Environment.TickCount64"/>, when the monitor read
    /// it. Setting the clock doesn't move the tick count.
    /// </summary>
    [JsonIgnore]
    public long? FirstSeenAtTickMs { get; init; }

    /// <summary>A name's read, by the clock and by the tick count when that's known.</summary>
    private sealed record NameRead(DateTime Utc, long? TickMs);

    private NameRead? _namedSince;

    /// <summary>
    /// When the oldest name behind its bytes was read, null until bytes come with one, with the
    /// tick count it was read at when that came too. The two are from the same name. The ID may
    /// have been another process's then, so the one that has it now must have started first.
    /// </summary>
    [JsonIgnore]
    public (DateTime Utc, long? TickMs)? NamedSince =>
        Volatile.Read(ref _namedSince) is { } named ? (named.Utc, named.TickMs) : null;

    /// <summary>
    /// Notes bytes that came with a name read at <paramref name="namedAt"/>, and at
    /// <paramref name="namedAtTickMs"/> by the tick count when that's known. Names that both have
    /// one are told old from new by the tick count, so setting the clock can't reorder them.
    /// </summary>
    public void NamedBy(DateTime namedAt, long? namedAtTickMs = null)
    {
        NameRead? read = null;
        var seen = Volatile.Read(ref _namedSince);
        while (seen is null || IsOlder(namedAt, namedAtTickMs, seen))
        {
            read ??= new NameRead(namedAt, namedAtTickMs);
            var prior = Interlocked.CompareExchange(ref _namedSince, read, seen);
            if (ReferenceEquals(prior, seen))
                return;
            seen = prior;
        }
    }

    private static bool IsOlder(DateTime namedAt, long? namedAtTickMs, NameRead than) =>
        namedAtTickMs is { } ms && than.TickMs is { } thanMs ? ms < thanMs : namedAt < than.Utc;
    public DateTime LastActivityAt { get; set; } = DateTime.UtcNow;
}
