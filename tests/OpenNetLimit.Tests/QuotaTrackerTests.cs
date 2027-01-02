using System.Globalization;
using System.Text.Json;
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
        var day = Sunday;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        ruleEngine.AddRule(QuotaRule(QuotaAction.Block));
        monitor.RecordBytes(1, "curl", 500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now, () => day);
        tracker.UpdateIfDue();
        monitor.RecordBytes(1, "curl", 5000, false);
        now += 1000;
        tracker.UpdateIfDue();

        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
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
    public void ANewPeriod_ClearsState()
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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();
        Assert.True(tracker.GetQuotaState("chrome")!.IsExceeded);

        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
        Assert.False(tracker.GetQuotaState("chrome")!.IsExceeded);
    }

    [Fact]
    public void ANewPeriod_CountsOnlyBytesSinceItBegan()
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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();
        Assert.Equal(800, tracker.GetQuotaState("chrome")!.UsedBytes);

        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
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

    [Fact]
    public void ACapOnARuleWithHours_DoesntMoveOutsideThem()
    {
        var time = Sunday.Date.AddHours(2);
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = QuotaRule(QuotaAction.WarnOnly, limitBytes: 1_000_000);
        rule.Schedule = new RuleSchedule { StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(23, 59) };
        ruleEngine.AddRule(rule);
        long now = 0;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => now, () => time);
        tracker.Update();

        monitor.RecordBytes(1, "curl", 400_000, false);
        // Within a second of its hours beginning, so the night's download stays on its side.
        time = Sunday.Date.AddHours(8);
        now += 1000;
        Assert.True(tracker.UpdateIfDue());
        long atNight = tracker.GetQuotaState(rule.Id)!.UsedBytes;
        monitor.RecordBytes(1, "curl", 300_000, false);
        tracker.Update();

        Assert.Equal(0, atNight);
        Assert.Equal(300_000, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void ACapOnOneSideOfTheNetwork_LeavesTheOtherOut()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rules = new[] { TrafficScope.Internet, TrafficScope.Local, TrafficScope.All }.ToDictionary(scope => scope, scope =>
        {
            var rule = QuotaRule(QuotaAction.WarnOnly, limitBytes: 1_000_000);
            rule.TrafficScope = scope;
            ruleEngine.AddRule(rule);
            return rule;
        });
        var tracker = new QuotaTracker(ruleEngine, monitor);
        tracker.Update();

        monitor.RecordBytes(1, "curl", 400_000, true, scope: TrafficScope.Local);
        monitor.RecordBytes(1, "curl", 30_000, false);
        tracker.Update();
        long Used(TrafficScope scope) => tracker.GetQuotaState(rules[scope].Id)!.UsedBytes;
        Assert.Equal((30_000, 400_000, 430_000), (Used(TrafficScope.Internet), Used(TrafficScope.Local), Used(TrafficScope.All)));

        // Pointed at the other side, it keeps what it used and counts that side from then.
        var moved = rules[TrafficScope.Internet].Clone();
        moved.TrafficScope = TrafficScope.Local;
        ruleEngine.UpdateRule(moved);
        tracker.Update();
        monitor.RecordBytes(1, "curl", 5_000, false, scope: TrafficScope.Local);
        monitor.RecordBytes(1, "curl", 70_000, false);
        tracker.Update();
        Assert.Equal(35_000, Used(TrafficScope.Internet));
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
            DateTime? namedAt = null, long? namedAtTickMs = null, TrafficScope scope = TrafficScope.Internet, bool repeated = false) =>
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
    public void ALaunchersCap_KeepsWhatAHelperUsedBeforeItGotItsOwnRule()
    {
        const long used = 100 * 1024 * 1024;
        var time = Sunday;
        var ruleEngine = new RuleEngine();
        var rule = QuotaRule(QuotaPeriod.Daily, "launcher");
        rule.IncludeChildren = true;
        rule.Quota!.LimitBytes = 2 * used;
        ruleEngine.AddRule(rule);
        var monitor = new ListedProcesses();
        var launcher = monitor.Add("launcher", 0);
        var helper = monitor.Add("helper", 500);
        helper.Head = new FamilyHead(launcher.ProcessId, 1, "launcher", null);
        helper.BytesBeforeHead = 500;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => time);
        tracker.Update();
        helper.AddBytesReceived(used);
        tracker.Update();
        Assert.Equal(used, tracker.GetQuotaState(rule.Id)!.UsedBytes);

        ruleEngine.AddRule(new BandwidthRule { ProcessName = "helper", Action = RuleAction.Allow });
        helper.Head = null;
        helper.BytesBeforeHead = 0;
        helper.AddBytesSent(200);
        tracker.Update();
        Assert.Equal(used, tracker.GetQuotaState(rule.Id)!.UsedBytes);

        monitor.Processes.Remove(helper);
        tracker.Update();
        Assert.Equal(used, tracker.GetQuotaState(rule.Id)!.UsedBytes);
        var restarted = Restarted(rule, tracker.SaveStates(), 200, time);
        Assert.Equal(used + 200, restarted.GetQuotaState(rule.Id)!.UsedBytes);

        time = time.AddDays(1);
        Assert.Equal(1, tracker.ResetEndedPeriods());
        tracker.Update();
        Assert.Equal(0, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void AHelperLeavingJustAfterAReset_DoesntSubtractYesterdaysUse()
    {
        var time = Sunday;
        var ruleEngine = new RuleEngine();
        var rule = QuotaRule(QuotaPeriod.Daily, "launcher");
        rule.IncludeChildren = true;
        ruleEngine.AddRule(rule);
        var monitor = new ListedProcesses();
        var launcher = monitor.Add("launcher", 0);
        var helper = monitor.Add("helper", 700);
        helper.Head = new FamilyHead(launcher.ProcessId, 1, "launcher", null);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => time);
        tracker.Update();

        time = time.AddDays(1);
        tracker.ResetEndedPeriods();
        helper.Head = null;
        launcher.AddBytesReceived(100);
        tracker.Update();

        Assert.Equal(100, tracker.GetQuotaState(rule.Id)!.UsedBytes);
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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();
        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        QuotaState? alerted = null;
        tracker.OnQuotaExceeded += (_, state) => alerted = state;
        tracker.Update();

        day = day.AddDays(1);
        tracker.ResetEndedPeriods();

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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);

        tracker.Update();
        Assert.True(tracker.GetQuotaState(rule.Id)!.IsExceeded);

        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        tracker.Update();
        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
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
        var day = Sunday;
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();

        ruleEngine.RemoveRule(rule.Id);
        day = day.AddDays(1);
        tracker.ResetEndedPeriods();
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
            CountingSince = Sunday,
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
    public void ResetEndedPeriods_EndsEveryPeriodThatStartedSinceTheLastCheck(string lastCheck, string now, string expected)
    {
        var day = Day(lastCheck);
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rules = Enum.GetValues<QuotaPeriod>().ToDictionary(period => period, period => QuotaRule(period));
        foreach (var rule in rules.Values)
            ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "curl", 600, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();
        day = Day(now);

        int count = tracker.ResetEndedPeriods();

        var reset = rules.Where(r => tracker.GetQuotaState(r.Value.Id)!.UsedBytes == 0).Select(r => r.Key).ToList();
        Assert.Equal(expected, string.Join(',', reset));
        Assert.Equal(reset.Count, count);
    }

    private static DateTime Day(string text) => DateTime.Parse(text, CultureInfo.InvariantCulture);

    [Theory]
    // A plain day, on both sides of it.
    [InlineData(15, "2026-12-14", "2026-11-15")]
    [InlineData(15, "2026-12-15", "2026-12-15")]
    [InlineData(1, "2026-12-31", "2026-12-01")]
    [InlineData(20, "2027-01-05", "2026-12-20")]
    // February ends a period on its last day when it has no such day, and March goes back to it.
    [InlineData(31, "2026-02-27", "2026-01-31")]
    [InlineData(31, "2026-02-28", "2026-02-28")]
    [InlineData(31, "2026-03-30", "2026-02-28")]
    [InlineData(31, "2026-03-31", "2026-03-31")]
    [InlineData(29, "2026-02-28", "2026-02-28")]
    [InlineData(29, "2026-03-28", "2026-02-28")]
    [InlineData(29, "2026-03-29", "2026-03-29")]
    // A leap year has a 29th.
    [InlineData(29, "2028-02-28", "2028-01-29")]
    [InlineData(29, "2028-02-29", "2028-02-29")]
    [InlineData(31, "2028-02-28", "2028-01-31")]
    [InlineData(31, "2028-02-29", "2028-02-29")]
    [InlineData(30, "2028-03-01", "2028-02-29")]
    [InlineData(31, "2026-04-30", "2026-04-30")]
    [InlineData(31, "2026-05-30", "2026-04-30")]
    public void AMonthlyPeriod_StartsOnItsDay_OrTheMonthsLast(int resetDay, string today, string start)
    {
        var quota = new QuotaConfig { Period = QuotaPeriod.Monthly, ResetDay = resetDay };

        Assert.Equal(DateOnly.FromDateTime(Day(start)), quota.PeriodStartOn(DateOnly.FromDateTime(Day(today))));
    }

    [Fact]
    public void AMonthlyPeriod_StartsTwelveTimesAYear_WhateverTheDay()
    {
        for (int resetDay = 1; resetDay <= 31; resetDay++)
        {
            var quota = new QuotaConfig { Period = QuotaPeriod.Monthly, ResetDay = resetDay };
            var starts = Enumerable.Range(0, 366).Select(i => new DateOnly(2028, 1, 1).AddDays(i))
                .Where(day => quota.PeriodStartOn(day) == day).ToList();

            Assert.Equal(Enumerable.Range(1, 12), starts.Select(day => day.Month));
        }
    }

    private static BandwidthRule MonthlyRule(int resetDay, long limitBytes = 1000)
    {
        var rule = QuotaRule(QuotaPeriod.Monthly);
        rule.Quota!.ResetDay = resetDay;
        rule.Quota.LimitBytes = limitBytes;
        return rule;
    }

    [Fact]
    public void AMonthlyCap_StartsOverOnItsOwnDay_AndLeavesOneOnAnotherDayAlone()
    {
        var day = Day("2026-12-14 20:00");
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var onThe15th = MonthlyRule(15);
        var onThe1st = MonthlyRule(1);
        ruleEngine.AddRule(onThe15th);
        ruleEngine.AddRule(onThe1st);
        monitor.RecordBytes(1, "curl", 1500, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();
        Assert.Equal(0, tracker.ResetEndedPeriods());

        day = Day("2026-12-15 00:00");
        Assert.Equal(1, tracker.ResetEndedPeriods());

        Assert.Equal(0, tracker.GetQuotaState(onThe15th.Id)!.UsedBytes);
        Assert.False(tracker.GetQuotaState(onThe15th.Id)!.IsExceeded);
        Assert.Equal(1500, tracker.GetQuotaState(onThe1st.Id)!.UsedBytes);
        Assert.True(tracker.GetQuotaState(onThe1st.Id)!.IsExceeded);
    }

    [Fact]
    public void ACapThatStartsOnThe31st_StartsOverOnTheLastDayOfFebruary_AndAgainOnMarch31st()
    {
        var day = Day("2026-02-27");
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(MonthlyRule(31));
        var tracker = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => 0, () => day);
        tracker.Update();
        var resets = new List<DateOnly>();
        for (; day < Day("2026-05-01"); day = day.AddDays(1))
        {
            if (tracker.ResetEndedPeriods() > 0)
                resets.Add(DateOnly.FromDateTime(day));
        }

        Assert.Equal([new(2026, 2, 28), new(2026, 3, 31), new(2026, 4, 30)], resets);
    }

    [Fact]
    public void AClockSetBack_StartsNothingOver_NorDoesPuttingItRight()
    {
        var day = Day("2026-12-15 00:10");
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rules = new[] { MonthlyRule(15), QuotaRule(QuotaPeriod.Daily), QuotaRule(QuotaPeriod.Weekly) };
        foreach (var rule in rules)
            ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "curl", 600, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();

        foreach (var clock in new[] { "2026-12-14 23:10", "2026-11-02 12:00", "2026-12-15 00:11" })
        {
            day = Day(clock);
            Assert.Equal(0, tracker.ResetEndedPeriods());
            tracker.Update();
            Assert.All(rules, rule => Assert.Equal(600, tracker.GetQuotaState(rule.Id)!.UsedBytes));
        }

        // And the next day still ends the daily one.
        day = Day("2026-12-16 00:00");
        Assert.Equal(1, tracker.ResetEndedPeriods());
    }

    [Fact]
    public void AClockSetAMonthAhead_EndsAPeriodOnlyOnceAnotherCheckAgrees_AndPuttingItRightTakesThePeriodBack()
    {
        var day = Day("2026-12-15 12:00");
        long tickMs = 0;
        void Wait(TimeSpan time, DateTime? clockSetTo = null)
        {
            tickMs += (long)time.TotalMilliseconds;
            day = clockSetTo ?? day + time;
        }
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = MonthlyRule(1);
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "curl", 600, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => tickMs, () => day, clockCheckMs: () => tickMs);
        tracker.Update();
        Assert.Equal(0, tracker.ResetEndedPeriods());
        QuotaState State() => tracker.GetQuotaState(rule.Id)!;

        // Set a month ahead, and put right again before the next check: nothing started over.
        Wait(TimeSpan.FromMinutes(1), Day("2027-01-15 12:01"));
        Assert.Equal(0, tracker.ResetEndedPeriods());
        Wait(TimeSpan.FromMinutes(1), Day("2026-12-15 12:02"));
        Assert.Equal(0, tracker.ResetEndedPeriods());
        Wait(TimeSpan.FromMinutes(1));
        Assert.Equal(0, tracker.ResetEndedPeriods());
        Assert.Equal(600, State().UsedBytes);

        // Left ahead, the check after agrees, and the month it says is over ends.
        Wait(TimeSpan.FromMinutes(1), Day("2027-01-15 12:04"));
        Assert.Equal(0, tracker.ResetEndedPeriods());
        Wait(TimeSpan.FromMinutes(1));
        Assert.Equal(1, tracker.ResetEndedPeriods());
        monitor.RecordBytes(1, "curl", 100, false);
        tracker.Update();

        // Put right, the January that began early goes back to December, keeping its use, and
        // ends with December instead of running on to February.
        Wait(TimeSpan.FromMinutes(1), Day("2026-12-15 12:06"));
        Assert.Equal(0, tracker.ResetEndedPeriods());
        Wait(TimeSpan.FromMinutes(1));
        Assert.Equal(0, tracker.ResetEndedPeriods());
        Assert.Equal(new DateOnly(2026, 12, 1), tracker.SaveStates().Single().PeriodStart);
        Assert.Equal(100, State().UsedBytes);
        Wait(Day("2027-01-01 00:00") - day);
        Assert.Equal(1, tracker.ResetEndedPeriods());
    }

    [Fact]
    public void AClockAheadAtARestart_StartsTheNewPeriod_AndPuttingItRightBringsBackTheOldOnesUse()
    {
        var day = Day("2026-12-31 20:00");
        long tickMs = 0;
        var ruleEngine = new RuleEngine();
        var rule = MonthlyRule(1);
        ruleEngine.AddRule(rule);
        var monitor = new TrafficMonitor();
        monitor.RecordBytes(1, "curl", 600, false);
        var before = new QuotaTracker(ruleEngine, monitor, () => tickMs, () => day, clockCheckMs: () => tickMs);
        before.Update();
        var saved = before.SaveStates();

        // Started again with the clock five hours ahead, so December looks over.
        day = Day("2027-01-01 01:00");
        var restarted = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => tickMs, () => day, clockCheckMs: () => tickMs);
        restarted.Restore(saved);
        restarted.Update();
        Assert.Equal(0, restarted.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(0, restarted.ResetEndedPeriods());

        // Put right: December comes back with what it had used.
        tickMs += 60_000;
        day = Day("2026-12-31 20:01");
        Assert.Equal(0, restarted.ResetEndedPeriods());
        tickMs += 60_000;
        day += TimeSpan.FromMinutes(1);
        Assert.Equal(0, restarted.ResetEndedPeriods());
        restarted.Update();
        Assert.Equal(600, restarted.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(new DateOnly(2026, 12, 1), restarted.SaveStates().Single().PeriodStart);
    }

    [Fact]
    public void AClockBehindAtARestart_KeepsThePeriodAndItsUse()
    {
        var day = Day("2027-01-01 03:00");
        long tickMs = 0;
        var ruleEngine = new RuleEngine();
        var rule = MonthlyRule(1);
        ruleEngine.AddRule(rule);
        var monitor = new TrafficMonitor();
        monitor.RecordBytes(1, "curl", 600, false);
        var before = new QuotaTracker(ruleEngine, monitor, () => tickMs, () => day, clockCheckMs: () => tickMs);
        before.Update();
        var saved = before.SaveStates();

        // Back from Linux, which left the hardware clock on UTC: eight hours behind in Beijing, so still December.
        day = Day("2026-12-31 19:00");
        var restarted = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => tickMs, () => day, clockCheckMs: () => tickMs);
        restarted.Restore(saved);
        restarted.Update();
        Assert.Equal(600, restarted.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(0, restarted.ResetEndedPeriods());

        // The clock syncs. January goes on with what it had used.
        tickMs += 60_000;
        day = Day("2027-01-01 03:05");
        Assert.Equal(0, restarted.ResetEndedPeriods());
        tickMs += 60_000;
        day += TimeSpan.FromMinutes(1);
        Assert.Equal(0, restarted.ResetEndedPeriods());
        restarted.Update();
        Assert.Equal(600, restarted.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(new DateOnly(2027, 1, 1), restarted.SaveStates().Single().PeriodStart);
    }

    /// <summary>
    /// A cap that had used <paramref name="used"/> bytes of its 1000 in the month before its reset day
    /// moved from the 1st to <paramref name="newDay"/> on 2026-12-24.
    /// </summary>
    private static (QuotaTracker Tracker, BandwidthRule Rule, TrafficMonitor Monitor) MovedOnThe24th(int used, int newDay,
        Func<BandwidthRule, DateOnly, long?>? history, List<string>? alerts = null)
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = MonthlyRule(1);
        ruleEngine.AddRule(rule);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => Day("2026-12-24 12:00")) { UsedSince = history };
        tracker.OnQuotaWarning += (_, state) => alerts?.Add($"warned {state.PercentUsed}");
        tracker.OnQuotaExceeded += (_, state) => alerts?.Add($"used up {state.PercentUsed}");
        monitor.RecordBytes(1, "curl", used, false);
        tracker.Update();

        var moved = rule.Clone();
        moved.Quota!.ResetDay = newDay;
        ruleEngine.UpdateRule(moved);
        tracker.Update();
        return (tracker, moved, monitor);
    }

    [Fact]
    public void AfterAFifthOfThePeriod_ACapSaysWhetherItWillLast()
    {
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var fast = MonthlyRule(15);
        var slow = MonthlyRule(15);
        slow.ProcessName = "slow";
        ruleEngine.AddRule(fast);
        ruleEngine.AddRule(slow);
        var now = Day("2026-12-15 00:00");
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => now);
        tracker.Update();
        (bool?, DateTime?) Said(BandwidthRule rule) => tracker.GetQuotaState(rule.Id) is { } state
            ? (state.WillLast, state.RunsOutAt?.ToLocalTime()) : default;

        // 6 of 31 days in, with 60% of one cap gone and 6% of the other.
        monitor.RecordBytes(1, "curl", 600, false);
        monitor.RecordBytes(2, "slow", 60, false);
        now = Day("2026-12-21 00:00");
        tracker.Update();
        Assert.Equal((null, null), Said(fast));

        now = Day("2026-12-24 00:00");
        Assert.Equal((false, Day("2026-12-30 00:00")), Said(fast));
        Assert.Equal((true, null), Said(slow));

        // One added now is judged by its use from here on, and a restart doesn't change that.
        var late = MonthlyRule(15);
        late.ProcessName = "slow";
        ruleEngine.AddRule(late);
        tracker.Update();
        monitor.RecordBytes(2, "slow", 500, false);
        now = Day("2026-12-30 00:00");
        tracker.Update();
        Assert.Equal((null, null), Said(late));
        var restarted = Restarted(late, tracker.SaveStates(), 0, Day("2027-01-03 00:00")).GetQuotaState(late.Id)!;
        Assert.Equal((false, Day("2027-01-13 00:00")), (restarted.WillLast, restarted.RunsOutAt?.ToLocalTime()));
    }

    [Fact]
    public void ANewResetDay_LaterInTheMonth_KeepsWhatTheHistoryHasFromThenOn()
    {
        DateOnly? asked = null;
        var (tracker, rule, monitor) = MovedOnThe24th(600, 15, (_, since) =>
        {
            asked = since;
            return 250;
        });

        Assert.Equal(new DateOnly(2026, 12, 15), asked);
        Assert.Equal(250, tracker.GetQuotaState(rule.Id)!.UsedBytes);
        var saved = tracker.SaveStates().Single();
        Assert.Equal(new DateOnly(2026, 12, 15), saved.PeriodStart);
        Assert.Equal(15, saved.ResetDay);

        monitor.RecordBytes(1, "curl", 100, false);
        tracker.Update();
        Assert.Equal(350, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void ANewResetDay_NeverAddsUse_WhenTheHistoryCountsMoreThanTheRuleDid()
    {
        var (tracker, rule, _) = MovedOnThe24th(600, 15, (_, _) => 9_000);

        Assert.Equal(600, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void ANewResetDay_KeepsAllItsUse_WithoutAHistory()
    {
        var (none, rule, _) = MovedOnThe24th(600, 15, history: null);
        var (unreadable, other, _) = MovedOnThe24th(600, 15, (_, _) => null);

        Assert.Equal(600, none.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(600, unreadable.GetQuotaState(other.Id)!.UsedBytes);
        Assert.Equal(new DateOnly(2026, 12, 15), none.SaveStates().Single().PeriodStart);
    }

    [Fact]
    public void ANewResetDay_StillToComeThisMonth_KeepsAllItsUse()
    {
        // The 28th hasn't come, so the period now began on November 28, before the count did.
        var (tracker, rule, _) = MovedOnThe24th(600, 28, (_, _) => throw new InvalidOperationException("nothing to ask"));

        Assert.Equal(600, tracker.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(new DateOnly(2026, 11, 28), tracker.SaveStates().Single().PeriodStart);
    }

    [Fact]
    public void ANewResetDay_LiftsACapThatRanOutBeforeIt_AndItCanRunOutAgain()
    {
        var alerts = new List<string>();
        var (tracker, rule, monitor) = MovedOnThe24th(1200, 15, (_, _) => 300, alerts);

        Assert.False(tracker.GetQuotaState(rule.Id)!.IsExceeded);
        Assert.Equal(300, tracker.GetQuotaState(rule.Id)!.UsedBytes);

        monitor.RecordBytes(1, "curl", 550, false);
        tracker.Update();
        monitor.RecordBytes(1, "curl", 200, false);
        tracker.Update();
        Assert.True(tracker.GetQuotaState(rule.Id)!.IsExceeded);
        Assert.Equal(["used up 120", "warned 85", "used up 105"], alerts);
    }

    [Fact]
    public void ANewResetDay_LeavesACapUsedUp_WhenItRanOutSinceThen()
    {
        var alerts = new List<string>();
        var (tracker, rule, _) = MovedOnThe24th(1500, 15, (_, _) => 1100, alerts);

        Assert.True(tracker.GetQuotaState(rule.Id)!.IsExceeded);
        Assert.Equal(["used up 150"], alerts);
    }

    [Fact]
    public void ANewResetDayOnADailyCap_DoesntEndItsDay()
    {
        var day = Sunday;
        var ruleEngine = new RuleEngine();
        var monitor = new TrafficMonitor();
        var rule = QuotaRule(QuotaPeriod.Daily);
        ruleEngine.AddRule(rule);
        monitor.RecordBytes(1, "curl", 600, false);
        var tracker = new QuotaTracker(ruleEngine, monitor, () => 0, () => day);
        tracker.Update();

        // Midnight passes, and the edit gets in before the check that ends the day.
        day = day.AddDays(1);
        var edited = rule.Clone();
        edited.Quota!.ResetDay = 9;
        ruleEngine.UpdateRule(edited);
        tracker.Update();

        Assert.Equal(1, tracker.ResetEndedPeriods());
        Assert.Equal(0, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Theory]
    [InlineData("2026-12-15 08:00", "2027-01-14 23:59", true)]
    [InlineData("2026-12-14 23:59", "2026-12-15 00:00", false)]
    [InlineData("2026-12-20 12:00", "2027-01-15 00:00", false)]
    public void Restore_CarriesAMonthlyCapOn_WithinTheMonthItsDayBegan(string savedAt, string restartedAt, bool carriesOn)
    {
        var rule = MonthlyRule(15);
        var saved = SavedAfter(rule, 600, Day(savedAt));

        var tracker = Restarted(rule, saved, 300, Day(restartedAt));

        Assert.Equal(carriesOn ? 900 : 300, tracker.GetQuotaState(rule.Id)!.UsedBytes);
    }

    [Fact]
    public void Restore_FromAFileWithoutAResetDay_CarriesOnAsTheFirst()
    {
        // Written by the version before there was a reset day.
        var rule = MonthlyRule(1);
        var saved = JsonSerializer.Deserialize<SavedQuota>(
            $$"""{"ruleId":"{{rule.Id}}","processName":"curl","period":2,"periodStart":"2026-12-01","usedBytes":600}""",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Equal(1, saved.ResetDay);

        Assert.Equal(900, Restarted(rule, [saved], 300, Day("2026-12-24")).GetQuotaState(rule.Id)!.UsedBytes);

        // The day changed while the service was stopped, which only a hand-edited file can do.
        var moved = rule.Clone();
        moved.Quota!.ResetDay = 15;
        var restarted = Restarted(moved, [saved], 300, Day("2026-12-24"));
        Assert.Equal(900, restarted.GetQuotaState(rule.Id)!.UsedBytes);
        Assert.Equal(new DateOnly(2026, 12, 15), restarted.SaveStates().Single().PeriodStart);
    }

    [Fact]
    public void ASavedCapWhoseRuleIsMissing_IsKeptUntilItsOwnDay()
    {
        var saved = SavedAfter(MonthlyRule(15), 600, Day("2026-12-20"));
        var now = Day("2026-12-21");
        var tracker = new QuotaTracker(new RuleEngine(), new TrafficMonitor(), () => 0, () => now);
        tracker.Restore(saved);
        tracker.Update();

        now = Day("2027-01-02");
        Assert.Equal(saved, tracker.SaveStates());
        now = Day("2027-01-15");
        Assert.Empty(tracker.SaveStates());
    }

    [Fact]
    public void ANewPeriod_SavesItsStart()
    {
        var now = Sunday;
        var ruleEngine = new RuleEngine();
        ruleEngine.AddRule(QuotaRule(QuotaPeriod.Weekly));
        var tracker = new QuotaTracker(ruleEngine, new TrafficMonitor(), () => 0, () => now);
        tracker.Update();
        now = new DateTime(2026, 11, 16, 0, 0, 30);

        tracker.ResetEndedPeriods();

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
