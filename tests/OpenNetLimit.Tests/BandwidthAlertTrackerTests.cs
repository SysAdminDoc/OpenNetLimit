using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

public class BandwidthAlertTrackerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onl_alerts_{Guid.NewGuid()}.json");

    [Fact]
    public void AnAlertThatCouldNeverGoOff_IsRefused_AndNothingChanges()
    {
        var tracker = new BandwidthAlertTracker(new TrafficMonitor());
        var saved = new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 };
        tracker.AddRule(saved);

        Assert.Throws<ArgumentException>(() => tracker.AddRule(new BandwidthAlertRule { ThresholdBytesPerSecond = 0 }));
        Assert.Throws<ArgumentException>(() => tracker.AddRule(new BandwidthAlertRule { ThresholdBytesPerSecond = -1 }));
        Assert.Throws<ArgumentException>(() => tracker.AddRule(new BandwidthAlertRule { ThresholdBytesPerSecond = 1024, Direction = (RuleDirection)9 }));
        Assert.Throws<ArgumentException>(() => tracker.AddRule(new BandwidthAlertRule { ThresholdBytesPerSecond = 1024, CooldownSeconds = -5 }));
        Assert.Throws<ArgumentException>(() => tracker.TryUpdateRule(new BandwidthAlertRule { Id = saved.Id, ThresholdBytesPerSecond = 0 }));

        Assert.Equal(2048, Assert.Single(tracker.GetRules()).ThresholdBytesPerSecond);
    }

    [Fact]
    public void AnAlertSavedBeforeTheCheck_CanStillBeTurnedOff()
    {
        File.WriteAllText(_path, """[{"id":"8c0f8b0e-4a39-4f4e-9d55-4f7f6c7a0c11","name":"Old","thresholdBytesPerSecond":0}]""");
        var tracker = new BandwidthAlertTracker(new TrafficMonitor());
        tracker.LoadRules(_path);
        var old = Assert.Single(tracker.GetRules());
        old.Enabled = false;

        Assert.True(tracker.TryUpdateRule(old));

        Assert.False(Assert.Single(tracker.GetRules()).Enabled);
    }

    [Fact]
    public void Update_FiresAlertWhenThresholdExceeded()
    {
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var tracker = new BandwidthAlertTracker(monitor);
        tracker.AddRule(new BandwidthAlertRule
        {
            Name = "Chrome high usage",
            ProcessName = "chrome",
            Direction = RuleDirection.Download,
            ThresholdBytesPerSecond = 1000
        });
        BandwidthAlertEvent? alert = null;
        tracker.OnAlert += e => alert = e;

        monitor.RecordBytes(1, "chrome", 1500, isUpload: false);
        monitor.SampleRates();
        tracker.Update();

        Assert.NotNull(alert);
        Assert.Equal("chrome", alert.ProcessName);
        Assert.Equal(1500, alert.ObservedBytesPerSecond);
    }

    [Fact]
    public void AlertNamedWithExe_FiresForTheApp()
    {
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var tracker = new BandwidthAlertTracker(monitor);
        tracker.AddRule(new BandwidthAlertRule { ProcessName = "chrome.exe", ThresholdBytesPerSecond = 1000 });
        BandwidthAlertEvent? alert = null;
        tracker.OnAlert += e => alert = e;

        monitor.RecordBytes(1, "chrome", 1500, isUpload: false);
        monitor.SampleRates();
        tracker.Update();

        Assert.NotNull(alert);
    }

    [Fact]
    public void Update_RespectsCooldown()
    {
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var tracker = new BandwidthAlertTracker(monitor);
        tracker.AddRule(new BandwidthAlertRule
        {
            ProcessName = "chrome",
            ThresholdBytesPerSecond = 1000,
            CooldownSeconds = 60
        });
        var count = 0;
        tracker.OnAlert += _ => count++;

        monitor.RecordBytes(1, "chrome", 1500, isUpload: false);
        monitor.SampleRates();
        tracker.Update();
        monitor.RecordBytes(1, "chrome", 1600, isUpload: false);
        monitor.SampleRates();
        tracker.Update();

        Assert.Equal(1, count);
    }

    [Fact]
    public void Rule_MatchesWildcardPath()
    {
        var rule = new BandwidthAlertRule
        {
            ProcessPath = @"*\chrome.exe",
            ThresholdBytesPerSecond = 1000
        };
        var process = new ProcessTrafficInfo
        {
            ProcessName = "chrome",
            ProcessPath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            CurrentDownloadBytesPerSecond = 2000
        };

        Assert.True(rule.Matches(process));
    }

    [Theory]
    // Only a path to go on: a process whose path can't be read isn't the program it names.
    [InlineData(null, @"C:\Tools\curl.exe", false)]
    [InlineData(null, @"*\curl.exe", false)]
    // With a name as well, the name decides when there's no path.
    [InlineData("curl", @"C:\Tools\curl.exe", true)]
    [InlineData("wget", @"C:\Tools\wget.exe", false)]
    // Neither: it watches every app. A blank path is no path.
    [InlineData(null, null, true)]
    [InlineData(null, "", true)]
    [InlineData(null, "  ", true)]
    [InlineData("curl", "", true)]
    [InlineData("wget", " ", false)]
    public void Rule_ForAProcessWithNoPath_GoesByItsNameOnly(string? name, string? path, bool matches)
    {
        var rule = new BandwidthAlertRule { ProcessName = name, ProcessPath = path, ThresholdBytesPerSecond = 1000 };
        var process = new ProcessTrafficInfo { ProcessName = "curl", CurrentDownloadBytesPerSecond = 2000 };

        Assert.Equal(matches, rule.Matches(process));
    }

    [Fact]
    public void Rule_WithABlankPathFromAFile_StillWatchesAppsWithAKnownPath()
    {
        var rule = System.Text.Json.JsonSerializer.Deserialize<BandwidthAlertRule>(
            """{"ProcessName":"chrome","ProcessPath":"","ThresholdBytesPerSecond":1000}""")!;
        var process = new ProcessTrafficInfo
        {
            ProcessName = "chrome",
            ProcessPath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            CurrentDownloadBytesPerSecond = 2000
        };

        Assert.Null(rule.ProcessPath);
        Assert.True(rule.Matches(process));
    }

    [Fact]
    public void RemovingAnAlertThatIsntThere_HasNothingToSave()
    {
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var tracker = new BandwidthAlertTracker(monitor);
        tracker.AddRule(new BandwidthAlertRule { Name = "Big download", ThresholdBytesPerSecond = 2048 });
        var changes = 0;
        tracker.OnRulesChanged += () => changes++;

        tracker.RemoveRule(Guid.NewGuid());

        Assert.Equal(0, changes);
        Assert.Single(tracker.GetRules());
    }

    [Fact]
    public void SaveAndLoad_RoundTripsRules()
    {
        var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), null, sampleOnTimer: false);
        var tracker = new BandwidthAlertTracker(monitor);
        tracker.AddRule(new BandwidthAlertRule
        {
            Name = "Firefox",
            ProcessName = "firefox",
            ThresholdBytesPerSecond = 2048
        });

        tracker.SaveRules(_path);

        var loaded = new BandwidthAlertTracker(monitor);
        loaded.LoadRules(_path);

        var rule = Assert.Single(loaded.GetRules());
        Assert.Equal("Firefox", rule.Name);
        Assert.Equal("firefox", rule.ProcessName);
        Assert.Equal(2048, rule.ThresholdBytesPerSecond);
    }

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
        try { File.Delete(_path + ".tmp"); } catch { }
    }
}
