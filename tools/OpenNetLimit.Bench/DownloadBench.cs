using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace OpenNetLimit.Bench;

/// <summary>
/// One TCP download from a real server, with this program held to a download limit of its own,
/// at each limit in turn. It reports how close each second lands to the limit, how many packets
/// the service's scheduler dropped meanwhile, and what the limiter's queue added to round trips
/// on a second connection to the same server (those answers wait in the same queue). It adds and
/// removes its own rule through onl, so it needs the service running and an elevated prompt.
/// Loopback can't stand in for this: WinDivert sees loopback only on its way out, so a loopback
/// download is charged as the sender's upload.
/// </summary>
internal static class DownloadBench
{
    /// <summary>Cloudflare's speed test hands out as many bytes as it's asked for.</summary>
    private const string DefaultUrl = "https://speed.cloudflare.com/__down?bytes={bytes}";

    private static readonly int[] DefaultLimits = [100, 1024];
    private const int DefaultSeconds = 20;

    /// <summary>Left out of the spread: TCP's slow start and the bucket's first full 64 KB.</summary>
    private static readonly TimeSpan Warmup = TimeSpan.FromSeconds(3);

    /// <summary>Time for the service to apply or lift the rule.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);

    private static readonly TimeSpan ProbeEvery = TimeSpan.FromMilliseconds(250);
    private const int IdleProbes = 10;

    /// <summary>What a probe asks for: about a small page, since an empty reply never waits its turn behind the download.</summary>
    private const string ProbeBytes = "10240";

    internal const string Usage =
        "Usage: onl-bench download [--limits 100,1024] [--seconds 20] [--url <url with {bytes}>] [--onl <path to onl.exe>] [--json]";

    private sealed record Options(IReadOnlyList<int> Limits, int Seconds, string Url, string Onl, bool Json);

    public static int Run(string[] args)
    {
        var options = Parse(args);
        if (options is null)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        return RunAsync(options).GetAwaiter().GetResult();
    }

    private static Options? Parse(string[] args)
    {
        var limits = DefaultLimits.ToList();
        var seconds = DefaultSeconds;
        var url = DefaultUrl;
        string? onl = null;
        var json = false;
        for (var i = 0; i < args.Length; i++)
        {
            var hasValue = i + 1 < args.Length;
            switch (args[i])
            {
                case "--limits" when hasValue:
                    limits.Clear();
                    foreach (var part in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) || kb <= 0)
                            return null;
                        limits.Add(kb);
                    }
                    if (limits.Count == 0)
                        return null;
                    break;
                case "--seconds" when hasValue:
                    if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds <= 0)
                        return null;
                    break;
                case "--url" when hasValue:
                    url = args[++i];
                    if (!Uri.TryCreate(url.Replace("{bytes}", "0"), UriKind.Absolute, out _))
                        return null;
                    break;
                case "--onl" when hasValue:
                    onl = args[++i];
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    return null;
            }
        }
        return new Options(limits, seconds, url, onl ?? FindOnl(), json);
    }

    /// <summary>onl.exe on the PATH, or where the installer puts it.</summary>
    private static string FindOnl()
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(folder.Trim().Trim('"'), "onl.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenNetLimit", "onl.exe");
    }

    private static async Task<int> RunAsync(Options options)
    {
        // Ctrl+C ends the run instead of the process, so the bench's rule still gets removed.
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            var onl = new OnlCli(options.Onl);
            var status = await onl.StatusAsync(cancel.Token);
            if (!status.Running)
                throw new BenchSetupException($"The packet engine isn't running{(status.Problem is { } problem ? $": {problem}" : ".")}");

            using var self = Process.GetCurrentProcess();
            var results = new Dictionary<string, object>();
            var allPassed = true;
            foreach (var kb in options.Limits)
            {
                object result;
                string line;
                try
                {
                    var run = await MeasureAsync(onl, self.ProcessName, kb, options, cancel.Token);
                    allPassed &= run.Passed;
                    result = run;
                    line = run.ToString();
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException
                                           || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
                {
                    var reason = ex is OperationCanceledException ? "the server stopped answering." : ex.Message;
                    allPassed = false;
                    result = new { error = reason };
                    line = $"failed: {reason}";
                }
                results[$"download{kb}"] = result;
                if (!options.Json)
                    Console.WriteLine($"download {kb} KB/s  {line}");
            }

            if (options.Json)
                Console.WriteLine(JsonSerializer.Serialize(results,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return allPassed ? 0 : 1;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.Error.WriteLine("Cancelled.");
            return 1;
        }
        catch (BenchSetupException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 3;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task<DownloadResult> MeasureAsync(OnlCli onl, string processName, int kilobytes, Options options,
        CancellationToken ct)
    {
        long limit = kilobytes * 1024L;
        // Enough that the server is still sending when the window ends.
        long bytes = limit * (long)(Warmup.TotalSeconds + options.Seconds + 15);
        var url = new Uri(options.Url.Replace("{bytes}", bytes.ToString(CultureInfo.InvariantCulture)));
        // A file with no size to ask for gets a HEAD request as its probe.
        var probeUrl = new Uri(options.Url.Replace("{bytes}", ProbeBytes));
        var probeMethod = options.Url.Contains("{bytes}") ? HttpMethod.Get : HttpMethod.Head;

        var ruleId = await onl.AddDownloadLimitAsync(processName, kilobytes, ct);
        try
        {
            await Task.Delay(Settle, ct);
            using var probe = new Prober(probeUrl, probeMethod);
            var idle = await probe.SampleAsync(IdleProbes, ct);
            long droppedBefore = (await onl.StatusAsync(ct)).Dropped;
            var (perSecond, loaded, lost) = await DownloadAsync(url, probe, options.Seconds, ct);
            long droppedAfter = (await onl.StatusAsync(ct)).Dropped;
            if (loaded.Count == 0)
                throw new IOException("No probe came back while the download ran.");
            return new DownloadResult(kilobytes, DownloadMath.SpreadOf(perSecond, limit), droppedAfter - droppedBefore,
                new AddedDelay(loaded.Count, lost, DownloadMath.Percentile(idle, 0.50), DownloadMath.Percentile(loaded, 0.99))
                {
                    LoadedMedianMs = DownloadMath.Percentile(loaded, 0.50)
                });
        }
        finally
        {
            // With no token: the rule mustn't outlive a cancelled run.
            await onl.RemoveRuleAsync(ruleId);
        }
    }

    private static async Task<(long[] PerSecond, List<double> Loaded, int Lost)> DownloadAsync(Uri url, Prober probe,
        int seconds, CancellationToken ct)
    {
        var window = Warmup + TimeSpan.FromSeconds(seconds);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // One that stalls this long past its window has failed.
        stop.CancelAfter(window + TimeSpan.FromSeconds(30));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(stop.Token);

        var clock = Stopwatch.StartNew();
        var probing = probe.WhileAsync(clock, Warmup, window, stop.Token);
        var reads = new List<(double AtSeconds, long Bytes)>();
        var buffer = new byte[64 * 1024];
        (List<double> Ms, int Lost) probed;
        try
        {
            while (clock.Elapsed < window)
            {
                var read = await body.ReadAsync(buffer, stop.Token);
                if (read == 0)
                    throw new IOException("The download ended before the measurement did. Point --url at a bigger file.");
                reads.Add((clock.Elapsed.TotalSeconds, read));
            }
        }
        finally
        {
            stop.Cancel();
            // The probes stop on the cancel and keep what they have.
            probed = await probing;
        }
        return (DownloadMath.PerSecond(reads, Warmup.TotalSeconds, seconds), probed.Ms, probed.Lost);
    }

    /// <summary>Small requests on a connection of their own, each timed from sending it to its last byte.</summary>
    private sealed class Prober(Uri url, HttpMethod method) : IDisposable
    {
        private readonly HttpClient _client = new(new SocketsHttpHandler { MaxConnectionsPerServer = 1 })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        /// <summary>Round trips with nothing else running. The first sets the connection up and isn't one of them.</summary>
        public async Task<List<double>> SampleAsync(int count, CancellationToken ct)
        {
            await OnceAsync(ct);
            var samples = new List<double>(count);
            for (var i = 0; i < count; i++)
            {
                await Task.Delay(ProbeEvery, ct);
                if (await OnceAsync(ct) is { } ms)
                    samples.Add(ms);
            }
            if (samples.Count == 0)
                throw new IOException($"No probe reached {url.Host}.");
            return samples;
        }

        /// <summary>Round trips from <paramref name="from"/> to <paramref name="until"/> on the clock, and how many were lost.</summary>
        public async Task<(List<double> Ms, int Lost)> WhileAsync(Stopwatch clock, TimeSpan from, TimeSpan until,
            CancellationToken ct)
        {
            var samples = new List<double>();
            var lost = 0;
            try
            {
                while (clock.Elapsed < until)
                {
                    await Task.Delay(ProbeEvery, ct);
                    if (clock.Elapsed < from)
                        continue;
                    if (await OnceAsync(ct) is { } ms)
                        samples.Add(ms);
                    else
                        lost++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The download ended, so the probes do too.
            }
            return (samples, lost);
        }

        /// <summary>One round trip in milliseconds, or null when it timed out or failed.</summary>
        private async Task<double?> OnceAsync(CancellationToken ct)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var request = new HttpRequestMessage(method, url);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            catch (Exception ex) when (ex is HttpRequestException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                return null;
            }
        }

        public void Dispose() => _client.Dispose();
    }
}

/// <summary>Something the bench needs from the service or onl isn't there.</summary>
internal sealed class BenchSetupException(string message) : Exception(message);

/// <summary>The service's command line, run hidden: the bench's own rule, and the scheduler's drop count.</summary>
internal sealed class OnlCli(string path)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public async Task<(bool Running, string? Problem, long Dropped)> StatusAsync(CancellationToken ct)
    {
        using var reply = await RunJsonAsync(["status"], ct);
        var root = reply.RootElement;
        return (Find(root, "running")?.ValueKind == JsonValueKind.True,
            Find(root, "engineError")?.GetString(),
            Find(root, "packetsDropped")?.GetInt64() ?? throw new BenchSetupException("onl status gave no packetsDropped."));
    }

    /// <summary>Puts a download limit on the process and returns the rule's ID.</summary>
    public async Task<string> AddDownloadLimitAsync(string processName, int kilobytes, CancellationToken ct)
    {
        var kb = kilobytes.ToString(CultureInfo.InvariantCulture);
        using var reply = await RunJsonAsync(
            ["rules", "add", "--process", processName, "--download", kb, "--name", $"onl-bench download {kb} KB/s"], ct);
        return Find(reply.RootElement, "id")?.GetString()
            ?? throw new BenchSetupException("onl rules add didn't give the new rule's ID.");
    }

    /// <summary>Removes the bench's rule. A failure is reported with the command that finishes the job.</summary>
    public async Task RemoveRuleAsync(string id)
    {
        try
        {
            var (exit, output, error) = await RunAsync(["rules", "remove", id], CancellationToken.None);
            if (exit == 0)
                return;
            Console.Error.WriteLine($"Couldn't remove the bench's rule: {FirstLine(error, output)}");
        }
        catch (BenchSetupException ex)
        {
            Console.Error.WriteLine($"Couldn't remove the bench's rule: {ex.Message}");
        }
        Console.Error.WriteLine($"Remove it with: onl rules remove {id}");
    }

    private async Task<JsonDocument> RunJsonAsync(string[] args, CancellationToken ct)
    {
        var (exit, output, error) = await RunAsync(args, ct);
        if (exit != 0)
            throw new BenchSetupException($"onl {string.Join(' ', args)} failed: {FirstLine(error, output)}");
        try
        {
            return JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            throw new BenchSetupException($"onl {string.Join(' ', args)} didn't answer in JSON: {FirstLine(output, error)}");
        }
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(string[] args, CancellationToken ct)
    {
        if (!File.Exists(path))
            throw new BenchSetupException($"Can't find onl.exe at {path}. Pass its path with --onl.");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        Process? started;
        try
        {
            started = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new BenchSetupException($"Couldn't start {path}: {ex.Message}");
        }
        using var process = started ?? throw new BenchSetupException($"Couldn't start {path}.");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(Patience);
        try
        {
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            throw new BenchSetupException($"onl {string.Join(' ', args)} didn't finish in {Patience.TotalSeconds:F0} s.");
        }
        return (process.ExitCode, await output, await error);
    }

    /// <summary>A property by name, in whatever case the service wrote it.</summary>
    private static JsonElement? Find(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static string FirstLine(params string[] texts) =>
        texts.Select(text => text.Trim()).FirstOrDefault(text => text.Length > 0)?.Split('\n')[0].Trim()
        ?? "no output";
}
