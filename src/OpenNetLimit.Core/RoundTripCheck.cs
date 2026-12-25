using System.Net;
using System.Net.NetworkInformation;

namespace OpenNetLimit.Core;

/// <summary>What a <see cref="RoundTripCheck"/> is doing.</summary>
public enum RoundTripStep
{
    WaitingForQuiet,
    MeasuringQuiet,
    WaitingForDownload,
    MeasuringDownload
}

public enum RoundTripOutcome
{
    Done,
    NoAnswer,
    NeverQuiet,
    NoDownload
}

/// <summary>What a check found, in milliseconds and bytes a second. A time it never measured is null.</summary>
public sealed record RoundTripReport(RoundTripOutcome Outcome, long? QuietMs = null, long? DownloadMs = null,
    long DownloadBytesPerSecond = 0);

/// <summary>
/// Measures how long a round trip takes while the line is quiet, then during a download the user
/// starts. A big jump means the line queues, and a whole-PC limit a little under its speed keeps
/// that queue short. It contacts nothing until <see cref="RunAsync"/>, and it downloads nothing itself.
/// </summary>
/// <param name="ping">One round trip in milliseconds, or null when nothing came back.</param>
/// <param name="downloadSpeed">
/// How fast this PC is downloading from the internet, in bytes a second. A copy from another PC
/// at home doesn't fill the line.
/// </param>
/// <param name="delay">Waits between two looks. Tests don't.</param>
public sealed class RoundTripCheck(
    Func<CancellationToken, Task<long?>> ping,
    Func<CancellationToken, Task<long>> downloadSpeed,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    /// <summary>Where the pings go: Cloudflare's public DNS server, which answers from a place near most lines.</summary>
    public const string Server = "1.1.1.1";

    /// <summary>1 Mbps. From here on a download is running, and under it the line is quiet.</summary>
    internal const long DownloadRuns = 128 * 1024;

    private const int Pings = 20;
    private const int FewestPings = 5;
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(500);
    private const int QuietLooks = 120;
    private const int DownloadLooks = 360;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <param name="step">Called as each step starts, with the quiet time once it's known.</param>
    public async Task<RoundTripReport> RunAsync(Action<RoundTripStep, long?> step, CancellationToken ct = default)
    {
        if (await downloadSpeed(ct) >= DownloadRuns)
        {
            step(RoundTripStep.WaitingForQuiet, null);
            if (!await WaitAsync(downloading: false, QuietLooks, ct))
                return new RoundTripReport(RoundTripOutcome.NeverQuiet);
        }
        step(RoundTripStep.MeasuringQuiet, null);
        var quiet = await MeasureAsync(downloading: false, ct);
        if (quiet.Sent < FewestPings)
            return new RoundTripReport(RoundTripOutcome.NeverQuiet);
        if (quiet.Ms is null)
            return new RoundTripReport(RoundTripOutcome.NoAnswer);

        step(RoundTripStep.WaitingForDownload, quiet.Ms);
        if (!await WaitAsync(downloading: true, DownloadLooks, ct))
            return new RoundTripReport(RoundTripOutcome.NoDownload, quiet.Ms);
        step(RoundTripStep.MeasuringDownload, quiet.Ms);
        var busy = await MeasureAsync(downloading: true, ct);
        if (busy.Sent < FewestPings)
            return new RoundTripReport(RoundTripOutcome.NoDownload, quiet.Ms);
        return new RoundTripReport(busy.Ms is null ? RoundTripOutcome.NoAnswer : RoundTripOutcome.Done,
            quiet.Ms, busy.Ms, busy.Speed);
    }

    private async Task<bool> WaitAsync(bool downloading, int looks, CancellationToken ct)
    {
        for (int look = 0; look < looks; look++)
        {
            if (await downloadSpeed(ct) >= DownloadRuns == downloading)
                return true;
            await _delay(Between, ct);
        }
        return false;
    }

    /// <summary>The middle round trip of the pings sent while a download was, or wasn't, running, and how fast it ran.</summary>
    private async Task<(int Sent, long? Ms, long Speed)> MeasureAsync(bool downloading, CancellationToken ct)
    {
        var times = new List<long>(Pings);
        int sent = 0;
        long speeds = 0;
        for (int look = 0; look < Pings * 2 && sent < Pings; look++)
        {
            long speed = await downloadSpeed(ct);
            if (speed >= DownloadRuns == downloading)
            {
                sent++;
                speeds += speed;
                if (await ping(ct) is { } ms)
                    times.Add(ms);
            }
            await _delay(Between, ct);
        }
        times.Sort();
        return (sent, times.Count == 0 ? null : times[times.Count / 2], sent == 0 ? 0 : speeds / sent);
    }

    /// <summary>One real ping to <see cref="Server"/>.</summary>
    public static Task<long?> PingServerAsync(CancellationToken ct) => PingServerAsync(TimeSpan.FromSeconds(3), ct);

    /// <summary>The same, giving up after <paramref name="timeout"/>.</summary>
    public static async Task<long?> PingServerAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(IPAddress.Parse(Server), timeout, cancellationToken: ct);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException)
        {
            return null;
        }
    }
}
