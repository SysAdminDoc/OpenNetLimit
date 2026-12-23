using System.Globalization;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

public class QuotaTrackerTests
{
    private static BandwidthRule QuotaRule(QuotaAction action, long limitBytes = 1000) => new()
    {
        ProcessName = "curl",
        Quota = new QuotaConfig { LimitBytes = limitBytes, Period = QuotaPeriod.Daily, OnExceeded = action }
    };

    [Fact]
    public void PercentUsed_DoesNotOverflowNegative_AndSmallQuotaRemainsExceeded()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = QuotaRule(QuotaAction.Block, limitBytes: 1);
        ruleEngine.AddRule(rule);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        // 50 MB against a 1-byte limit: UsedBytes * 100 / LimitBytes exceeds int.MaxValue.
        monitor.RecordBytes(1, "curl", 50_000_000, false);
        tracker.Update();

        var state = tracker.GetQuotaState("curl")!;
        Assert.Equal(int.MaxValue, state.PercentUsed);
        Assert.True(state.IsExceeded);

        // Raising the limit from 1 B to 2 B while still 50 MB over must NOT lift the block.
        rule.Quota!.LimitBytes = 2;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("curl")!.IsExceeded);
    }

    [Theory]
    [InlineData(QuotaAction.Block)]
    [InlineData(QuotaAction.Throttle)]
    public void UpdateIfDue_ChecksAQuotaThatCanRunOutEverySecond(QuotaAction action)
    {
        long now = 0;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(action));
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now);
        Assert.True(tracker.UpdateIfDue());

        // A fast download runs through the whole cap within the second.
        monitor.RecordBytes(1, "curl", 5000, false);
        now += 999;
        Assert.False(tracker.UpdateIfDue());
        now += 1;
        Assert.True(tracker.UpdateIfDue());

        Assert.True(tracker.GetQuotaState("curl")!.IsExceeded);
    }

    [Fact]
    public void UpdateIfDue_ChecksEvery30Seconds_WhenNoQuotaCanRunOut()
    {
        long now = 0;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(QuotaAction.WarnOnly));
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now);
        Assert.True(tracker.UpdateIfDue());

        now += 1000;
        Assert.False(tracker.UpdateIfDue());
        now += 28_999;
        Assert.False(tracker.UpdateIfDue());
        now += 1;
        Assert.True(tracker.UpdateIfDue());
    }

    /// <summary>
    /// An app that installs each version in its own folder deletes the old one, and a file that's
    /// gone has no signature to check.
    /// </summary>
    [Fact]
    public void ACapOnAPublisher_KeepsWhatTheAppUsedBeforeItUpdated()
    {
        const string Old = @"C:\Apps\Chat\app-1.0\chat.exe", New = @"C:\Apps\Chat\app-1.1\chat.exe";
        var signed = new Dictionary<string, string> { [Old] = "Chat Inc." };
        var ruleEngine = new RuleEngine { PublisherResolver = path => signed.GetValueOrDefault(path) };
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessPath = @"C:\Apps\Chat\app-*\chat.exe",
            PublisherFilter = "Chat Inc.",
            Quota = new QuotaConfig { LimitBytes = 1_000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        monitor.RecordBytes(1, "chat", 600, false, Old);
        tracker.Update();
        Assert.Equal(600, tracker.GetQuotaState(rule.Id)!.UsedBytes);

        signed.Remove(Old);
        signed[New] = "Chat Inc.";
        monitor.RecordBytes(2, "chat", 500, false, New);
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id)!;
        Assert.Equal(1_100, state.UsedBytes);
        Assert.True(state.IsExceeded);
    }

    [Fact]
    public void ACapOnAPublisher_NeverCountsAProgramItDidntSign()
    {
        var ruleEngine = new RuleEngine { PublisherResolver = _ => null };
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chat",
            PublisherFilter = "Chat Inc.",
            Quota = new QuotaConfig { LimitBytes = 1_000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        var tracker = new QuotaTracker(ruleEngine, monitor);

        monitor.RecordBytes(1, "chat", 5_000, false, @"C:\Temp\chat.exe");
        tracker.Update();

        Assert.Equal(0, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void UpdateIfDue_GoesBackTo30Seconds_OnceTheQuotaHasRunOut()
    {
        long now = 0;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(QuotaAction.Block));
        monitor.RecordBytes(1, "curl", 500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now);
        tracker.UpdateIfDue();
        monitor.RecordBytes(1, "curl", 5000, false);
        now += 1000;
        tracker.UpdateIfDue();
        Assert.True(tracker.GetQuotaState("curl")!.IsExceeded);

        now += 1000;
        Assert.False(tracker.UpdateIfDue());
    }

    [Fact]
    public void UpdateIfDue_ChecksAtOnce_AfterThePeriodResets()
    {
        long now = 0;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(QuotaAction.Block));
        monitor.RecordBytes(1, "curl", 500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now);
        tracker.UpdateIfDue();
        monitor.RecordBytes(1, "curl", 5000, false);
        now += 1000;
        tracker.UpdateIfDue();

        tracker.ResetPeriod(QuotaPeriod.Daily);
        now += 1;

        Assert.True(tracker.UpdateIfDue());
    }

    [Fact]
    public void AnUpdateFromARuleEdit_PutsOffTheNextCheck()
    {
        long now = 0;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(QuotaAction.Block));
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now);
        tracker.UpdateIfDue();

        now += 900;
        tracker.Update();
        now += 900;

        Assert.False(tracker.UpdateIfDue());
    }
    [Fact]
    public void Update_TracksQuotaUsage()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();

        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig
            {
                LimitBytes = 1_000_000,
                Period = QuotaPeriod.Daily
            }
        });

        monitor.RecordBytes(1, "chrome", 500_000, false);

        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        var state = tracker.GetQuotaState("chrome");
        Assert.NotNull(state);
        Assert.Equal(500_000, state.UsedBytes);
        Assert.Equal(50, state.PercentUsed);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void Update_FiresWarningAtThreshold()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();

        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig
            {
                LimitBytes = 1000,
                Period = QuotaPeriod.Daily,
                WarningPercent = 80
            }
        });

        monitor.RecordBytes(1, "chrome", 900, false);

        string? warned = null;
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.OnQuotaWarning += (name, _) => warned = name;
        tracker.Update();

        Assert.Equal("chrome", warned);
    }

    [Fact]
    public void Update_FiresExceededEvent()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();

        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "firefox",
            Quota = new QuotaConfig
            {
                LimitBytes = 100,
                Period = QuotaPeriod.Daily
            }
        });

        monitor.RecordBytes(2, "firefox", 200, false);

        string? exceeded = null;
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.OnQuotaExceeded += (name, _) => exceeded = name;
        tracker.Update();

        Assert.Equal("firefox", exceeded);
        var state = tracker.GetQuotaState("firefox");
        Assert.True(state!.IsExceeded);
    }

    [Fact]
    public void ResetPeriod_ClearsState()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();

        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig
            {
                LimitBytes = 100,
                Period = QuotaPeriod.Daily
            }
        });

        monitor.RecordBytes(1, "chrome", 200, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);

        tracker.ResetPeriod(QuotaPeriod.Daily);
        Assert.False(tracker.GetQuotaState("chrome")!.IsExceeded);
    }

    [Fact]
    public void ResetPeriod_UsageCountsOnlyBytesSinceReset()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();

        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig
            {
                LimitBytes = 1000,
                Period = QuotaPeriod.Daily
            }
        });

        monitor.RecordBytes(1, "chrome", 800, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        Assert.Equal(800, tracker.GetQuotaState("chrome")!.UsedBytes);

        tracker.ResetPeriod(QuotaPeriod.Daily);
        tracker.Update();
        Assert.Equal(0, tracker.GetQuotaState("chrome")!.UsedBytes);

        monitor.RecordBytes(1, "chrome", 200, false);
        tracker.Update();
        Assert.Equal(200, tracker.GetQuotaState("chrome")!.UsedBytes);
    }

    [Fact]
    public void RaisingTheLimitOfAUsedUpQuota_GivesTheTrafficBack()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        int exceeded = 0;
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.OnQuotaExceeded += (_, _) => exceeded++;
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);

        rule.Quota!.LimitBytes = 5000;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        Assert.False(tracker.GetQuotaState("chrome")!.IsExceeded);

        monitor.RecordBytes(1, "chrome", 4000, false);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);
        Assert.Equal(2, exceeded);
    }

    /// <summary>Lets a test take an app away, the way pruning an exited app will.</summary>
    private sealed class ListedProcesses : ITrafficMonitor
    {
        public List<ProcessTrafficInfo> Processes { get; } = [];

        public ProcessTrafficInfo Add(string name, long bytes, string? path = null)
        {
            var info = new ProcessTrafficInfo { ProcessId = (uint)Processes.Count + 1, ProcessName = name, ProcessPath = path };
            info.AddBytesReceived(bytes);
            Processes.Add(info);
            return info;
        }

        /// <summary>Runs once, inside the next <see cref="GetAllProcesses"/> call.</summary>
        public Action? OnNextList;

        public void RecordBytes(uint processId, string processName, int byteCount, bool isUpload, string? processPath = null,
            DateTime? namedAt = null, long? namedAtTickMs = null) =>
            throw new NotSupportedException();
        public ProcessTrafficInfo? GetProcessInfo(uint processId) => null;
        public IReadOnlyList<ProcessTrafficInfo> GetAllProcesses()
        {
            Interlocked.Exchange(ref OnNextList, null)?.Invoke();
            return Processes.ToList();
        }
        public TrafficSnapshot TakeSnapshot() => new();
        public TrafficUsageDelta TakeUsage() => new();
        public event Action<TrafficSnapshot>? OnSnapshot { add { } remove { } }
    }

    [Fact]
    public void UsedUpQuota_StaysUsedUpWhenUsageDropsWithTheLimitUnchanged()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        });
        var exited = monitor.Add("chrome", 1500);
        monitor.Add("chrome", 100);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);

        monitor.Processes.Remove(exited);
        tracker.Update();

        var state = tracker.GetQuotaState("chrome")!;
        Assert.Equal(100, state.UsedBytes);
        Assert.True(state.IsExceeded);
    }

    [Fact]
    public void RuleEditedToAnotherApp_StartsItsQuotaOver()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        monitor.RecordBytes(2, "msedge", 200, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        rule.ProcessName = "msedge";
        ruleEngine.UpdateRule(rule);
        tracker.Update();

        var state = Assert.Single(tracker.GetAllQuotaStates());
        Assert.Equal("msedge", state.ProcessName);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);

        monitor.RecordBytes(2, "msedge", 300, false);
        tracker.Update();
        Assert.Equal(300, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void RuleNarrowedToAFolderAfterAReset_DoesNotCountTrafficFromBeforeTheReset()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Daily, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false, @"C:\Chrome\chrome.exe");
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        tracker.ResetPeriod(QuotaPeriod.Daily);
        monitor.RecordBytes(1, "chrome", 100, false, @"C:\Chrome\chrome.exe");
        tracker.Update();

        rule.ProcessPath = @"C:\Chrome\*";
        ruleEngine.UpdateRule(rule);
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id)!;
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void QuotaAddedWhileRunning_CountsFromWhenItWasAdded()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        monitor.RecordBytes(1, "chrome", 5000, false);

        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        tracker.Update();
        Assert.Equal(0, tracker.GetQuotaState(rule.Id)!.UsedBytes);

        monitor.RecordBytes(1, "chrome", 300, false);
        tracker.Update();
        var state = tracker.GetQuotaState(rule.Id)!;
        Assert.Equal(300, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public async Task TimerUpdateRunningDuringARuleEdit_DoesNotPutTheOldAppBack()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.Add("chrome", 1500);
        monitor.Add("msedge", 200);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        int exceeded = 0;
        tracker.OnQuotaExceeded += (_, _) => Interlocked.Increment(ref exceeded);

        // The timer's update has read the rules and stalls before it applies them.
        var timerHasReadTheRules = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letTheTimerFinish = new ManualResetEventSlim();
        monitor.OnNextList = () =>
        {
            timerHasReadTheRules.SetResult();
            letTheTimerFinish.Wait(TimeSpan.FromSeconds(10));
        };
        var timer = Task.Run(tracker.Update);
        await timerHasReadTheRules.Task.WaitAsync(TimeSpan.FromSeconds(5));

        rule.ProcessName = "msedge";
        ruleEngine.UpdateRule(rule);
        var edit = Task.Run(tracker.Update);
        // Only an edit that didn't wait for the timer's update gets done in this time.
        await Task.WhenAny(edit, Task.Delay(200));
        bool editRanDuringTheTimerUpdate = edit.IsCompleted;
        letTheTimerFinish.Set();
        await Task.WhenAll(timer, edit).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(editRanDuringTheTimerUpdate);
        var state = Assert.Single(tracker.GetAllQuotaStates());
        Assert.Equal("msedge", state.ProcessName);
        Assert.False(state.IsExceeded);
        Assert.Equal(1, exceeded);
    }

    [Fact]
    public void AlertHandlerThatThrows_DoesNotStopTheOtherAlerts()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        ruleEngine.AddRule(new BandwidthRule { ProcessName = "chrome", Quota = new QuotaConfig { LimitBytes = 1000 } });
        ruleEngine.AddRule(new BandwidthRule { ProcessName = "msedge", Quota = new QuotaConfig { LimitBytes = 1000 } });
        monitor.Add("chrome", 1500);
        monitor.Add("msedge", 900);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        var exceeded = new List<string>();
        var warned = new List<string>();
        tracker.OnQuotaExceeded += (_, _) => throw new InvalidOperationException("plugin down");
        tracker.OnQuotaExceeded += (name, _) => exceeded.Add(name);
        tracker.OnQuotaWarning += (name, _) => warned.Add(name);

        tracker.Update();

        Assert.Equal(["chrome"], exceeded);
        Assert.Equal(["msedge"], warned);
    }

    [Fact]
    public void Alert_CarriesTheUsageItFiredWith()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Daily }
        });
        monitor.Add("chrome", 1500);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        QuotaState? alerted = null;
        tracker.OnQuotaExceeded += (_, state) => alerted = state;
        tracker.Update();

        tracker.ResetPeriod(QuotaPeriod.Daily);

        Assert.NotNull(alerted);
        Assert.Equal(1500, alerted.UsedBytes);
        Assert.True(alerted.IsExceeded);
    }

    [Fact]
    public void AQuotaThatJumpsPastItsCap_IsNotWarnedAboutAfterwards()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(QuotaAction.Block));
        monitor.RecordBytes(1, "curl", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        var alerts = new List<string>();
        tracker.OnQuotaExceeded += (_, _) => alerts.Add("used up");
        tracker.OnQuotaWarning += (_, _) => alerts.Add("warning");

        tracker.Update();
        tracker.Update();

        Assert.Equal(["used up"], alerts);
    }

    [Fact]
    public void RaisedLimit_WarnsAgainWhenUsageNearsTheNewOne()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var rule = new BandwidthRule { ProcessName = "chrome", Quota = new QuotaConfig { LimitBytes = 1000, WarningPercent = 80 } };
        ruleEngine.AddRule(rule);
        var chrome = monitor.Add("chrome", 850);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        int warnings = 0;
        tracker.OnQuotaWarning += (_, _) => warnings++;
        tracker.Update();

        rule.Quota!.LimitBytes = 2000;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        chrome.AddBytesReceived(900);
        tracker.Update();

        Assert.Equal(2, warnings);
    }

    [Fact]
    public void LoweredLimit_KeepsAUsedUpQuotaUsedUpAfterUsageDropped()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        var counted = monitor.Add("chrome", 1100);
        monitor.Add("chrome", 800);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);

        monitor.Processes.Remove(counted);
        rule.Quota!.LimitBytes = 900;
        ruleEngine.UpdateRule(rule);
        tracker.Update();

        var state = tracker.GetQuotaState("chrome")!;
        Assert.Equal(800, state.UsedBytes);
        Assert.True(state.IsExceeded);
    }

    [Fact]
    public void LimitLoweredThenRaised_StaysUsedUpUntilAboveTheLimitItRanOutAt()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        var counted = monitor.Add("chrome", 1100);
        monitor.Add("chrome", 600);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);
        monitor.Processes.Remove(counted);

        rule.Quota!.LimitBytes = 500;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        rule.Quota.LimitBytes = 700;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        bool usedUpAt700 = tracker.GetQuotaState("chrome")!.IsExceeded;
        rule.Quota.LimitBytes = 1200;
        ruleEngine.UpdateRule(rule);
        tracker.Update();

        Assert.True(usedUpAt700);
        Assert.False(tracker.GetQuotaState("chrome")!.IsExceeded);
    }

    [Fact]
    public void UsedUpQuotaThatWarnedFirst_WarnsAgainAfterTheLimitIsRaised()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var rule = new BandwidthRule { ProcessName = "chrome", Quota = new QuotaConfig { LimitBytes = 1000, WarningPercent = 80 } };
        ruleEngine.AddRule(rule);
        var chrome = monitor.Add("chrome", 850);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        int warnings = 0;
        tracker.OnQuotaWarning += (_, _) => warnings++;
        tracker.Update();
        chrome.AddBytesReceived(250);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);

        rule.Quota!.LimitBytes = 2000;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        chrome.AddBytesReceived(600);
        tracker.Update();

        Assert.Equal(2, warnings);
    }

    [Fact]
    public void RaisedWarningLevel_WarnsAgainAtTheNewLevel()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var rule = new BandwidthRule { ProcessName = "chrome", Quota = new QuotaConfig { LimitBytes = 1000, WarningPercent = 50 } };
        ruleEngine.AddRule(rule);
        var chrome = monitor.Add("chrome", 600);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        int warnings = 0;
        tracker.OnQuotaWarning += (_, _) => warnings++;
        tracker.Update();

        rule.Quota!.WarningPercent = 90;
        ruleEngine.UpdateRule(rule);
        tracker.Update();
        Assert.Equal(1, warnings);
        chrome.AddBytesReceived(350);
        tracker.Update();

        Assert.Equal(2, warnings);
    }

    [Fact]
    public void TwoQuotasOnOneAppName_KeepTheirOwnLimits()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new ListedProcesses();
        var small = new BandwidthRule
        {
            ProcessName = "chrome",
            ProcessPath = @"C:\A\*",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        var large = new BandwidthRule
        {
            ProcessName = "chrome",
            ProcessPath = @"C:\B\*",
            Quota = new QuotaConfig { LimitBytes = 5000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(small);
        ruleEngine.AddRule(large);
        monitor.Add("chrome", 2000, @"C:\A\chrome.exe");
        monitor.Add("chrome", 2000, @"C:\B\chrome.exe");
        int exceeded = 0;
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.OnQuotaExceeded += (_, _) => exceeded++;

        for (int i = 0; i < 4; i++)
            tracker.Update();

        Assert.Equal(1, exceeded);
        Assert.True(tracker.GetQuotaState(small.Id)!.IsExceeded);
        Assert.False(tracker.GetQuotaState(large.Id)!.IsExceeded);
    }

    [Fact]
    public void QuotaOnAFolderRuleWithoutAName_IsTrackedAndResets()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessPath = @"C:\Games\Steam\*",
            Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Daily }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "steam", 5000, false, @"C:\Games\Steam\steam.exe");
        var tracker = new QuotaTracker(ruleEngine, monitor);

        tracker.Update();
        Assert.True(tracker.GetQuotaState(rule.Id)!.IsExceeded);

        tracker.ResetPeriod(QuotaPeriod.Daily);
        tracker.Update();
        var state = tracker.GetQuotaState(rule.Id)!;
        Assert.False(state.IsExceeded);
        Assert.Equal(0, state.UsedBytes);
    }

    [Fact]
    public void RemovedQuotaRule_IsForgotten()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        tracker.Update();

        Assert.Empty(tracker.GetAllQuotaStates());
    }

    [Fact]
    public void UsedUpRule_RemovedAndPutBack_StaysUsedUp()
    {
        // Delete then Undo on the Rules tab started the cap over at zero.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        var exceeded = 0;
        tracker.OnQuotaExceeded += (_, _) => exceeded++;
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        tracker.Update();
        monitor.RecordBytes(1, "chrome", 100, false);
        ruleEngine.AddRule(rule.Clone());
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(1600, state.UsedBytes);
        Assert.True(state.IsExceeded);
        Assert.Equal(1, exceeded);
    }

    [Fact]
    public void UsedUpRule_PutBackTurnedOff_StartsOverWhenTurnedOn()
    {
        // An import that brought a deleted rule back turned off kept its old use, so turning it
        // on later found the cap still used up, unlike any other rule turned off and on.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        tracker.Update();
        var off = rule.Clone();
        off.Enabled = false;
        ruleEngine.AddRule(off);
        tracker.Update();
        var on = rule.Clone();
        on.Enabled = true;
        ruleEngine.UpdateRule(on);
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void UsedUpCap_TurnedOffAndOnAgain_StartsOver()
    {
        // With no reset button, this is how a used-up cap gets cleared without raising the limit.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        var quota = rule.Quota;

        rule.Quota = null;
        ruleEngine.UpdateRule(rule.Clone());
        tracker.Update();
        rule.Quota = quota;
        ruleEngine.UpdateRule(rule.Clone());
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void UsedUpRule_TurnedOffAndOnAgain_StartsOver()
    {
        // A rule that was off kept counting, so turning it back on found its cap still used up.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        rule.Enabled = false;
        ruleEngine.UpdateRule(rule.Clone());
        tracker.Update();
        var whileOff = tracker.GetQuotaState(rule.Id);
        monitor.RecordBytes(1, "chrome", 100, false);
        rule.Enabled = true;
        ruleEngine.UpdateRule(rule.Clone());
        tracker.Update();

        Assert.Null(whileOff);
        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public async Task UsedUpRule_TurnedOffAndOnByTwoClientsBeforeAnUpdate_StartsOver()
    {
        // Two clients sent "off" and "on" so close together that both updates read the rule
        // already back on. Neither saw it off, so the app stayed blocked after the reset.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();
        Assert.True(tracker.GetQuotaState(rule.Id)!.IsExceeded);

        var off = rule.Clone();
        off.Enabled = false;
        await Task.Run(() => ruleEngine.UpdateRule(off));
        await Task.Run(() => ruleEngine.UpdateRule(rule.Clone()));
        await Task.WhenAll(Task.Run(tracker.Update), Task.Run(tracker.Update));

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void UsedUpCap_RemovedAndPutBackBeforeAnUpdate_StartsOver()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        var noCap = rule.Clone();
        noCap.Quota = null;
        ruleEngine.UpdateRule(noCap);
        ruleEngine.UpdateRule(rule.Clone());
        tracker.Update();

        Assert.False(tracker.GetQuotaState(rule.Id)!.IsExceeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UsedUpRule_DeletedPutBackOffAndTurnedOn_StartsOver(bool updateWhileDeleted)
    {
        // Delete, an import that brings it back off, then on: all of it can land between two updates.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        if (updateWhileDeleted)
            tracker.Update();
        var off = rule.Clone();
        off.Enabled = false;
        ruleEngine.AddRule(off);
        ruleEngine.UpdateRule(rule.Clone());
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void UsedUpRule_EditedWhileOnBeforeAnUpdate_StaysUsedUp()
    {
        // Only turning it off starts a cap over. Renaming it or moving its priority doesn't.
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        var renamed = rule.Clone();
        renamed.Name = "Browser";
        ruleEngine.UpdateRule(renamed);
        var moved = renamed.Clone();
        moved.Priority = 5;
        ruleEngine.UpdateRule(moved);
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(1500, state.UsedBytes);
        Assert.True(state.IsExceeded);
    }

    [Fact]
    public void RemovedRule_PutBackAfterItsPeriodReset_CountsFromThen()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Daily, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        tracker.Update();
        tracker.ResetPeriod(QuotaPeriod.Daily);
        ruleEngine.AddRule(rule.Clone());
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id);
        Assert.NotNull(state);
        Assert.Equal(0, state.UsedBytes);
        Assert.False(state.IsExceeded);
    }

    [Fact]
    public void RuleRemovedRightBeforeAReset_PutBackLater_DoesNotChargeTheAppsWholeHistory()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Daily, OnExceeded = QuotaAction.Block }
        };
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "chrome", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        tracker.ResetPeriod(QuotaPeriod.Daily);
        tracker.Update();
        ruleEngine.AddRule(rule.Clone());
        tracker.Update();

        Assert.Equal(0, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void GetAllQuotaStates_ReturnsAll()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();

        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            Quota = new QuotaConfig { LimitBytes = 1000 }
        });
        ruleEngine.AddRule(new BandwidthRule
        {
            ProcessName = "firefox",
            Quota = new QuotaConfig { LimitBytes = 2000 }
        });

        monitor.RecordBytes(1, "chrome", 100, false);
        monitor.RecordBytes(2, "firefox", 200, false);

        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        Assert.Equal(2, tracker.GetAllQuotaStates().Count);
    }

    // 2026-11-15 is a Sunday, so its week started on Monday 2026-11-09.
    private static readonly DateTime Sunday = new(2026, 11, 15, 20, 0, 0);

    private static BandwidthRule QuotaRule(QuotaPeriod period, string app = "curl") => new()
    {
        ProcessName = app,
        Quota = new QuotaConfig { LimitBytes = 1000, Period = period, OnExceeded = QuotaAction.Block }
    };

    /// <summary>What a tracker saves after one update that counted <paramref name="usedBytes"/> on the rule's app.</summary>
    private static IReadOnlyList<SavedQuota> SavedAfter(BandwidthRule rule, int usedBytes, DateTime at)
    {
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(rule);
        var monitor = new TrafficMonitor();
        monitor.RecordBytes(1, rule.ProcessName!, usedBytes, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => at);
        tracker.Update();
        return tracker.SaveStates();
    }

    /// <summary>
    /// A tracker in a service restarted at <paramref name="at"/>: handed the saved quotas, then
    /// updated once with <paramref name="newBytes"/> counted on the rule's app since the start.
    /// </summary>
    private static QuotaTracker Restarted(BandwidthRule rule, IEnumerable<SavedQuota?> saved, int newBytes, DateTime at)
    {
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(rule);
        var monitor = new TrafficMonitor();
        if (newBytes > 0)
            monitor.RecordBytes(1, rule.ProcessName!, newBytes, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => at);
        tracker.Restore(saved);
        tracker.Update();
        return tracker;
    }

    [Fact]
    public void Restore_CarriesOnFromWhatTheQuotaHadUsed()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 600, Sunday);

        var tracker = Restarted(rule, saved, 300, Sunday.AddHours(1));

        Assert.Equal(900, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void Restore_KeepsAUsedUpQuotaUsedUp_WithoutAlertingAgain()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 1500, Sunday);
        Assert.True(saved.Single().IsExceeded);
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(rule);
        var tracker = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => 0, () => Sunday.AddHours(1));
        int alerts = 0;
        tracker.OnQuotaExceeded += (_, _) => alerts++;
        tracker.OnQuotaWarning += (_, _) => alerts++;

        tracker.Restore(saved);
        tracker.Update();

        var state = tracker.GetQuotaState(rule.Id)!;
        Assert.True(state.IsExceeded);
        Assert.Equal(1500, state.UsedBytes);
        Assert.Equal(0, alerts);
    }

    [Fact]
    public void Restore_LiftsAUsedUpQuota_WhoseLimitWasRaisedPastItWhileStopped()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 1500, Sunday);
        var raised = rule.Clone();
        raised.Quota!.LimitBytes = 2000;

        var tracker = Restarted(raised, saved, 0, Sunday.AddHours(1));

        Assert.False(tracker.GetQuotaState(rule.Id)!.IsExceeded);
    }

    [Fact]
    public void SaveStates_AfterARestartWithNoNewTraffic_GivesBackWhatWasSaved()
    {
        var rule = QuotaRule(QuotaPeriod.Weekly);
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(rule);
        var monitor = new TrafficMonitor();
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => Sunday);
        monitor.RecordBytes(1, "curl", 900, false);
        tracker.Update();
        monitor.RecordBytes(1, "curl", 600, false);
        tracker.Update();
        var saved = tracker.SaveStates();
        Assert.Equal(new SavedQuota
        {
            RuleId = rule.Id,
            ProcessName = "curl",
            Period = QuotaPeriod.Weekly,
            PeriodStart = new DateOnly(2026, 11, 9),
            UsedBytes = 1500,
            IsExceeded = true,
            UsedUpAtLimitBytes = 1000,
            WarningNotified = true,
            ExceededNotified = true
        }, saved.Single());

        var restarted = Restarted(rule, saved, 0, Sunday.AddHours(1));

        Assert.Equal(saved, restarted.SaveStates());
    }

    [Theory]
    [InlineData(QuotaPeriod.Daily, "2026-11-15 08:00", "2026-11-15 23:59", true)]
    [InlineData(QuotaPeriod.Daily, "2026-11-15 23:59", "2026-11-16 00:00", false)]
    [InlineData(QuotaPeriod.Daily, "2026-11-16 08:00", "2026-11-15 08:00", false)]
    [InlineData(QuotaPeriod.Weekly, "2026-11-09 00:00", "2026-11-15 23:59", true)]
    [InlineData(QuotaPeriod.Weekly, "2026-11-10 12:00", "2026-11-12 12:00", true)]
    [InlineData(QuotaPeriod.Weekly, "2026-11-15 23:59", "2026-11-16 00:00", false)]
    [InlineData(QuotaPeriod.Weekly, "2026-11-08 12:00", "2026-11-09 12:00", false)]
    [InlineData(QuotaPeriod.Monthly, "2026-11-01 00:00", "2026-11-30 23:59", true)]
    [InlineData(QuotaPeriod.Monthly, "2026-10-31 23:59", "2026-11-01 00:00", false)]
    [InlineData(QuotaPeriod.Monthly, "2025-11-15 12:00", "2026-11-15 12:00", false)]
    public void Restore_CarriesOnOnlyWithinThePeriodItWasSavedIn(QuotaPeriod period, string savedAt, string restartedAt, bool carriesOn)
    {
        var rule = QuotaRule(period);
        var saved = SavedAfter(rule, 600, DateTime.Parse(savedAt, CultureInfo.InvariantCulture));

        var tracker = Restarted(rule, saved, 300, DateTime.Parse(restartedAt, CultureInfo.InvariantCulture));

        Assert.Equal(carriesOn ? 900 : 300, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void Restore_StartsOver_WhenTheRuleNowCountsAnotherApp()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 600, Sunday);
        var moved = QuotaRule(QuotaPeriod.Daily, app: "wget");
        moved.Id = rule.Id;

        var tracker = Restarted(moved, saved, 300, Sunday);

        Assert.Equal(300, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void Restore_StartsOver_WhenTheRulesPeriodChanged()
    {
        var daily = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(daily, 600, Sunday);
        var weekly = QuotaRule(QuotaPeriod.Weekly);
        weekly.Id = daily.Id;

        var tracker = Restarted(weekly, saved, 300, Sunday);

        Assert.Equal(300, tracker.GetQuotaState(daily.Id)!.UsedBytes);
    }

    [Fact]
    public void Restore_StartsOver_FromADamagedSave()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 600, Sunday).Single();

        var noName = Restarted(rule, [saved with { ProcessName = null }], 300, Sunday);
        var negative = Restarted(rule, [saved with { UsedBytes = -50 }], 300, Sunday);
        var missing = Restarted(rule, [null], 300, Sunday);

        Assert.Equal(300, noName.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(300, negative.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(300, missing.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void AQuotaMovedToAnotherPeriod_IsSavedAsThatPeriods()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(rule);
        var tracker = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => 0, () => Sunday);
        tracker.Update();
        var weekly = rule.Clone();
        weekly.Quota!.Period = QuotaPeriod.Weekly;

        ruleEngine.UpdateRule(weekly);
        tracker.Update();

        var saved = tracker.SaveStates().Single();
        Assert.Equal(QuotaPeriod.Weekly, saved.Period);
        Assert.Equal(new DateOnly(2026, 11, 9), saved.PeriodStart);
    }

    [Theory]
    [InlineData("2026-11-15", "2026-11-15", "")]
    [InlineData("2026-11-14", "2026-11-15", "Daily")]
    [InlineData("2026-11-15", "2026-11-16", "Daily,Weekly")]
    [InlineData("2026-11-14", "2026-11-17", "Daily,Weekly")]
    [InlineData("2026-11-17", "2026-11-22", "Daily")]
    [InlineData("2026-10-31", "2026-11-01", "Daily,Monthly")]
    [InlineData("2026-10-29", "2026-11-03", "Daily,Weekly,Monthly")]
    [InlineData("2025-11-20", "2026-11-20", "Daily,Weekly,Monthly")]
    [InlineData("2026-11-16", "2026-11-15", "")]
    [InlineData("2026-12-01", "2026-11-30", "")]
    public void PeriodsStartedSince_EndsEveryPeriodThatStartedSinceTheLastCheck(string lastCheck, string now, string expected)
    {
        var started = QuotaTracker.PeriodsStartedSince(
            DateTime.Parse(lastCheck, CultureInfo.InvariantCulture), DateTime.Parse(now, CultureInfo.InvariantCulture));

        Assert.Equal(expected, string.Join(',', started));
    }

    [Fact]
    public void ResetPeriod_SavesTheNewPeriodsStart()
    {
        var now = Sunday;
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(QuotaRule(QuotaPeriod.Weekly));
        var tracker = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => 0, () => now);
        tracker.Update();
        now = new DateTime(2026, 11, 16, 0, 0, 30);

        tracker.ResetPeriod(QuotaPeriod.Weekly);

        Assert.Equal(new DateOnly(2026, 11, 16), tracker.SaveStates().Single().PeriodStart);
    }

    [Fact]
    public void ASavedQuotaWhoseRuleIsMissingAtTheStart_IsSavedAgainUntilItsPeriodEnds()
    {
        // The rules didn't load, so the service started with none.
        var saved = SavedAfter(QuotaRule(QuotaPeriod.Weekly), 600, Sunday);
        var now = Sunday.AddHours(1);
        var tracker = new QuotaTracker(new RuleEngine(), new TrafficMonitor(), () => 0, () => now);
        tracker.Restore(saved);
        tracker.Update();

        var thisWeek = tracker.SaveStates();
        now = new DateTime(2026, 11, 16, 0, 0, 0);
        var nextWeek = tracker.SaveStates();

        Assert.Equal(saved, thisWeek);
        Assert.Empty(nextWeek);
    }

    [Fact]
    public void ASavedQuotaWhoseRuleIsMissingAtTheStart_CarriesOnWhenTheRuleIsBackAtTheNextStart()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 600, Sunday);
        var noRules = new QuotaTracker(new RuleEngine(), new TrafficMonitor(), () => 0, () => Sunday.AddHours(1));
        noRules.Restore(saved);
        noRules.Update();

        var tracker = Restarted(rule, noRules.SaveStates(), 300, Sunday.AddHours(2));

        Assert.Equal(900, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void ASavedQuotaWhoseRuleIsOffAtTheStart_StartsOver()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 600, Sunday);
        var off = rule.Clone();
        off.Enabled = false;

        var tracker = Restarted(off, saved, 0, Sunday.AddHours(1));

        Assert.Empty(tracker.SaveStates());
    }

    [Fact]
    public void AMissingRuleAddedBackWhileRunning_CountsFromThen_AndItsSavedUseIsDropped()
    {
        var rule = QuotaRule(QuotaPeriod.Daily);
        var saved = SavedAfter(rule, 600, Sunday);
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => Sunday.AddHours(1));
        tracker.Restore(saved);
        tracker.Update();

        ruleEngine.AddRule(rule);
        tracker.Update();
        monitor.RecordBytes(1, "curl", 300, false);
        tracker.Update();
        var whileBack = tracker.SaveStates();
        ruleEngine.RemoveRule(rule.Id);
        tracker.Update();

        Assert.Equal(300, Assert.Single(whileBack).UsedBytes);
        Assert.Empty(tracker.SaveStates());
    }
}
