using System.Net;
using System.Text.Json;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>A limit that isn't holding is noticed, and one that holds never is. The row resolves text, so no other test may switch the language.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class LimitWatchTests
{
    private const string Path = @"C:\Games\steam.exe";
    private const int Megabyte = 1024 * 1024;

    [Theory]
    [InlineData(1024)]
    [InlineData(Megabyte)]
    [InlineData(10 * Megabyte)]
    public void ALimitThatHolds_IsNeverSaidToBeOver(long limit)
    {
        long now = 1_000_000;
        var limiter = new ProcessRateLimiter(() => now);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), limiter, sampleOnTimer: false,
            ruleEngine: new RuleEngine(), tickMs: () => now);
        void Limit(long bytesPerSecond)
        {
            foreach (uint id in new uint[] { 1, 2 })
            {
                limiter.SetApp(id, Path);
                limiter.SetLimit(id, bytesPerSecond, 0, sharedBy: "steam");
            }
        }
        Limit(limit);

        // Two processes share it and send all it takes, ahead of its rate as far as packets may
        // queue. The limit is cut to a quarter on the way, and later put back.
        for (int second = 0; second < 60; second++)
        {
            if (second is 25 or 40)
                Limit(second == 25 ? limit / 4 : limit);
            for (int step = 0; step < 50; step++)
            {
                now += 20;
                bool sent = true;
                while (sent)
                {
                    sent = false;
                    foreach (uint id in new uint[] { 1, 2 })
                    {
                        if (!limiter.TryReserve(id, 1460, isUpload: false, PacketScheduler.MaxDelay, out _))
                            continue;
                        monitor.RecordBytes(id, "steam", 1460, isUpload: false, Path);
                        sent = true;
                    }
                }
            }
            monitor.SampleRates();
            Assert.All(monitor.TakeSnapshot().Processes, p => Assert.Null(p.DownloadOverLimitBytesPerSecond));
        }
        Assert.Empty(monitor.GetLimitOverruns());
    }

    [Fact]
    public void ALimitThatIsntHolding_ShowsOnTheRow_AndIsRecordedOnceForTheDiagnosticsFile()
    {
        var rules = new RuleEngine();
        var rule = new BandwidthRule { Name = "Slow Steam", ProcessName = "steam", DownloadBytesPerSecond = Megabyte };
        rules.AddRule(rule);
        var limiter = new ProcessRateLimiter();
        foreach (uint id in new uint[] { 1, 2 })
        {
            limiter.SetApp(id, Path);
            limiter.SetLimit(id, Megabyte, 0, sharedBy: "steam");
        }
        var local = IPAddress.Parse("192.168.1.20");
        var flows = new FlowTracker();
        flows.RegisterFlow(new FlowKey(TransportProtocol.Tcp, local, 50000, IPAddress.Parse("203.0.113.5"), 443), 2, "steam", Path);
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), limiter, sampleOnTimer: false, flows: flows,
            ruleEngine: rules, adapterOf: address => address.Equals(local) ? "Contoso Wi-Fi 7" : null);
        void Seconds(int count, int first, int second)
        {
            for (int i = 0; i < count; i++)
            {
                monitor.RecordBytes(1, "steam", first, isUpload: false, Path);
                monitor.RecordBytes(2, "steam", second, isUpload: false, Path);
                monitor.SampleRates();
            }
        }

        // Neither process is over the limit by itself, but they share it. The sample the limit
        // shows up in doesn't count.
        Seconds(10, Megabyte / 2, Megabyte);
        Assert.Empty(monitor.GetLimitOverruns());
        Seconds(6, Megabyte / 2, Megabyte);
        var overrun = Assert.Single(monitor.GetLimitOverruns());
        Assert.Equal(new LimitOverrun
        {
            Time = overrun.Time,
            ProcessName = "steam",
            RuleId = rule.Id,
            RuleName = "Slow Steam",
            Direction = RuleDirection.Download,
            LimitBytesPerSecond = Megabyte,
            MeasuredBytesPerSecond = Megabyte * 3 / 2,
            Adapter = "Contoso Wi-Fi 7"
        }, overrun);

        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel();
            vm.UpdateProcessList(monitor.TakeSnapshot().Processes, poll: 1);
            var row = Assert.Single(vm.Processes);
            Assert.Equal("steam (2)" + Environment.NewLine + LocalizationManager.Format("Row_OverLimit",
                "↓ " + ProcessViewModel.FormatBytes(Megabyte * 3 / 2)), row.ListName);

            // One second within the limit clears the row, and going over again soon is the same event.
            Seconds(1, Megabyte / 2, Megabyte / 2);
            vm.UpdateProcessList(monitor.TakeSnapshot().Processes, poll: 2);
            Assert.Equal("steam (2)", row.ListName);
        });
        Seconds(15, Megabyte, Megabyte);
        Assert.Single(monitor.GetLimitOverruns());

        var control = new ControlPlaneState { LimitOverrunsProvider = monitor.GetLimitOverruns };
        var status = DiagnoseBundle.RedactJson(
            JsonSerializer.Serialize(control.GetDiagnostics(), new JsonSerializerOptions(JsonSerializerDefaults.Web)), includeApps: false);
        Assert.Contains("Contoso Wi-Fi 7", status);
        Assert.DoesNotContain("steam", status, StringComparison.OrdinalIgnoreCase);

        // A rule that lets some of its connections through makes the app's speed say nothing about the limit.
        rules.AddRule(new BandwidthRule { ProcessName = "steam", Action = RuleAction.Allow, RemotePortFilter = 443, Priority = 10 });
        Seconds(15, Megabyte, Megabyte);
        Assert.All(monitor.TakeSnapshot().Processes, p => Assert.Null(p.DownloadOverLimitBytesPerSecond));
        Assert.Single(monitor.GetLimitOverruns());
    }
}
