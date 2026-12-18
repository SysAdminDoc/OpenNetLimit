namespace OpenNetLimit.Engine.RateLimiting;

/// <summary>
/// Splits one direction of the whole-PC limit between the apps that use it. Each app gets a
/// bucket of its own, and every <see cref="PeriodMs"/> the rate is shared out again from what each
/// app asked for in the last one: an app that wants less than its share gets what it wants (and
/// a quarter more, so it can grow), and the rest is split by weight between the apps that want
/// more. Whatever nobody wants goes to everyone by weight, so an app alone gets the whole limit.
/// </summary>
/// <remarks>
/// A single bucket for everyone is first come, first served: a download from a nearby server
/// fills it before one from across the ocean gets a turn (measured 2026-11-15: 510 KB/s against
/// 46 KB/s under 1 MB/s). Shares make them even, or as uneven as their priorities say.
/// </remarks>
internal sealed class FairShare
{
    /// <summary>How often the shares are worked out again.</summary>
    internal const long PeriodMs = 250;

    /// <summary>An app that's had no traffic for this long gives up its share.</summary>
    internal const long IdleMs = 2000;

    /// <summary>What an app may grow by in one period over what it asked for in the last.</summary>
    internal const double Headroom = 1.25;

    /// <summary>No share goes below this, so a squeezed app still gets a packet out now and then.</summary>
    private const long MinimumRate = 1024;

    private readonly object _lock = new();
    private readonly Dictionary<uint, Member> _members = new();
    private readonly Func<long> _clockMs;
    private readonly Func<uint, int> _weightOf;
    private long _periodStartMs;

    public long Rate { get; }

    /// <param name="weightOf">An app's weight, read again each period so a priority change takes hold within one.</param>
    public FairShare(long bytesPerSecond, Func<long> clockMs, Func<uint, int> weightOf)
    {
        Rate = bytesPerSecond;
        _clockMs = clockMs;
        _weightOf = weightOf;
        _periodStartMs = clockMs();
    }

    /// <summary>
    /// Charges a packet to the app's share: it goes now, waits <paramref name="delay"/>, or (false)
    /// would wait past <paramref name="maxDelay"/>, which leaves the share uncharged.
    /// </summary>
    public bool TryReserve(uint processId, int byteCount, TimeSpan maxDelay, out TimeSpan delay)
    {
        lock (_lock)
        {
            long now = _clockMs();
            if (now - _periodStartMs >= PeriodMs)
                Share(now, measure: true);
            if (!_members.TryGetValue(processId, out var member))
            {
                member = new Member(new TokenBucket(Rate, _clockMs));
                _members[processId] = member;
                // A newcomer gets its share now, not a period from now.
                Share(now, measure: false);
            }
            else if (member.Quiet)
            {
                // Back from a pause shorter than IdleMs, during which its share went to the others.
                // Left at the floor it got a few packets through and dropped the rest of the burst
                // until the next period, so it's a newcomer again.
                member.Quiet = false;
                member.Wants = double.PositiveInfinity;
                Share(now, measure: false);
            }
            // Counted whether it goes or not: a dropped packet was still wanted.
            member.Asked += byteCount;
            member.LastSeenMs = now;
            return member.Bucket.TryReserve(byteCount, maxDelay, out delay);
        }
    }

    /// <summary>Gives back a packet's charge when another limit dropped it after all.</summary>
    public void Refund(uint processId, int byteCount)
    {
        lock (_lock)
        {
            if (_members.TryGetValue(processId, out var member))
                member.Bucket.Refund(byteCount);
        }
    }

    /// <summary>Drops a process that exited or lost its entry so a reused PID doesn't inherit its share.</summary>
    public void Remove(uint processId)
    {
        lock (_lock)
            _members.Remove(processId);
    }

    /// <summary>
    /// The same shares under another rate. Each app's bucket carries over the way
    /// <see cref="TokenBucket.WithRate"/> carries a bucket, debt included, so its next packet can't
    /// overtake the ones it queued before the change.
    /// </summary>
    public FairShare WithRate(long bytesPerSecond)
    {
        lock (_lock)
        {
            var next = new FairShare(bytesPerSecond, _clockMs, _weightOf) { _periodStartMs = _periodStartMs };
            foreach (var (processId, member) in _members)
            {
                next._members[processId] = new Member(member.Bucket)
                {
                    Asked = member.Asked,
                    Wants = member.Wants,
                    Quiet = member.Quiet,
                    Weight = member.Weight,
                    LastSeenMs = member.LastSeenMs
                };
            }
            // Moves each bucket to its share of the new rate.
            next.Share(_clockMs(), measure: false);
            return next;
        }
    }

    /// <summary>The rate the app's share is set to now, 0 when it has none. For tests.</summary>
    internal long ShareOf(uint processId)
    {
        lock (_lock)
            return _members.TryGetValue(processId, out var member) ? member.Bucket.RefillBytesPerSecond : 0;
    }

    private void Share(long now, bool measure)
    {
        if (measure)
        {
            double seconds = Math.Max(now - _periodStartMs, 1) / 1000.0;
            _periodStartMs = now;
            List<uint>? idle = null;
            foreach (var (processId, member) in _members)
            {
                if (now - member.LastSeenMs >= IdleMs)
                {
                    (idle ??= []).Add(processId);
                    continue;
                }
                member.Wants = member.Asked / seconds * Headroom;
                // Its share goes to the others until it asks again.
                member.Quiet = member.Asked == 0;
                member.Asked = 0;
            }
            if (idle is not null)
            {
                foreach (var processId in idle)
                    _members.Remove(processId);
            }
        }

        int count = _members.Count;
        if (count == 0)
            return;

        var entries = new (int Weight, double Wants)[count];
        var members = new Member[count];
        int idx = 0;
        foreach (var (processId, member) in _members)
        {
            int weight = Math.Max(_weightOf(processId), 1);
            member.Weight = weight;
            entries[idx] = (weight, member.Wants);
            members[idx] = member;
            idx++;
        }

        var shares = Split(Rate, entries);
        for (int i = 0; i < count; i++)
        {
            var member = members[i];
            long rate = Math.Max((long)shares[i], MinimumRate);
            // Small moves aren't worth a new bucket.
            long current = member.Bucket.RefillBytesPerSecond;
            if (Math.Abs(rate - current) * 50 > current)
                member.Bucket = member.Bucket.WithRate(rate);
        }
    }

    /// <summary>
    /// Shares <paramref name="rate"/> out by weight, giving no one more than they want until
    /// everyone has what they want, then the rest to everyone by weight.
    /// </summary>
    internal static double[] Split(long rate, IReadOnlyList<(int Weight, double Wants)> members)
    {
        int count = members.Count;
        var shares = new double[count];
        if (count == 0)
            return shares;

        var isClosed = new bool[count];
        int openCount = count;
        double left = rate;
        double closedSum = 0;
        bool settled;
        do
        {
            settled = true;
            double weights = 0;
            for (int i = 0; i < count; i++)
            {
                if (!isClosed[i])
                    weights += members[i].Weight;
            }

            for (int i = 0; i < count; i++)
            {
                if (isClosed[i])
                    continue;
                double fair = left * members[i].Weight / weights;
                if (members[i].Wants <= fair)
                {
                    shares[i] = members[i].Wants;
                    closedSum += shares[i];
                    isClosed[i] = true;
                    openCount--;
                    settled = false;
                }
            }
            if (!settled)
                left = rate - closedSum;
        } while (!settled && openCount > 0);

        if (openCount > 0)
        {
            double weights = 0;
            for (int i = 0; i < count; i++)
            {
                if (!isClosed[i])
                    weights += members[i].Weight;
            }
            for (int i = 0; i < count; i++)
            {
                if (!isClosed[i])
                    shares[i] = left * members[i].Weight / weights;
            }
            return shares;
        }

        // Everyone has what they want. Nobody's held to that: the rest goes round by weight.
        double spare = rate - closedSum;
        double all = 0;
        for (int i = 0; i < count; i++)
            all += members[i].Weight;
        for (int i = 0; i < count; i++)
            shares[i] += spare * members[i].Weight / all;
        return shares;
    }

    private sealed class Member(TokenBucket bucket)
    {
        public TokenBucket Bucket { get; set; } = bucket;

        /// <summary>Bytes charged in the current period.</summary>
        public long Asked { get; set; }

        /// <summary>What it asked for in the last period, with room to grow. Unknown at first, so all of it.</summary>
        public double Wants { get; set; } = double.PositiveInfinity;

        /// <summary>Asked for nothing in the last period, so its share is down to the floor.</summary>
        public bool Quiet { get; set; }

        public int Weight { get; set; } = 1;
        public long LastSeenMs { get; set; }
    }
}
