using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class TransferPowerWatchTests
{
    [Fact]
    public void StateMachine_ArmsOnlyAfterActiveTraffic_ResetsOnResume_RestoresAt60s_AndExecutesOnce()
    {
        var now = new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc);
        var watch = new TransferPowerWatch(() => now);
        var config = new TransferPowerWatchConfig(
            "steam",
            PowerWatchAction.Sleep,
            ThresholdBytesPerSecond: 64 * 1024,
            QuietDuration: TimeSpan.FromMinutes(3));

        watch.Start(config);
        Assert.Equal(PowerWatchPhase.WaitingForTraffic, watch.Phase);
        Assert.True(watch.IsActive);

        // Idle traffic before arming must NOT start countdown or execute.
        now = now.AddMinutes(10);
        var idleBeforeArm = watch.TickRate(10 * 1024);
        Assert.Equal(PowerWatchPhase.WaitingForTraffic, watch.Phase);
        Assert.False(idleBeforeArm.ShouldExecuteAction);
        Assert.False(idleBeforeArm.ShouldRestoreFromTray);

        // Traffic crosses threshold -> Armed.
        var armedTick = watch.TickRate(500 * 1024);
        Assert.Equal(PowerWatchPhase.Armed, watch.Phase);
        Assert.False(armedTick.ShouldExecuteAction);

        // Traffic drops below threshold -> CountingDown (3:00 remaining).
        var quietStart = watch.TickRate(10 * 1024);
        Assert.Equal(PowerWatchPhase.CountingDown, watch.Phase);
        Assert.Equal(TimeSpan.FromMinutes(3), watch.Remaining);
        Assert.False(quietStart.ShouldRestoreFromTray);

        // 90s later -> 1:30 remaining (still > 60s, no restore yet).
        now = now.AddSeconds(90);
        var midCountdown = watch.TickRate(0);
        Assert.Equal(TimeSpan.FromSeconds(90), watch.Remaining);
        Assert.False(midCountdown.ShouldRestoreFromTray);

        // Traffic resumes -> resets countdown back to Armed!
        now = now.AddSeconds(10);
        var resumed = watch.TickRate(200 * 1024);
        Assert.Equal(PowerWatchPhase.Armed, watch.Phase);
        Assert.Equal(TimeSpan.FromMinutes(3), watch.Remaining);
        Assert.False(resumed.ShouldRestoreFromTray);

        // Process exits cleanly (empty process list -> 0 B/s) -> starts fresh countdown.
        now = now.AddSeconds(5);
        var exitedStart = watch.Tick([]);
        Assert.Equal(PowerWatchPhase.CountingDown, watch.Phase);
        Assert.False(exitedStart.ShouldRestoreFromTray);

        // Advance to 55s remaining -> enters final 60s window -> restores from tray ONCE.
        now = now.AddSeconds(125);
        var finalWindow = watch.Tick([]);
        Assert.True(finalWindow.ShouldRestoreFromTray);
        Assert.False(finalWindow.ShouldExecuteAction);
        Assert.True(watch.IsFinalWarning);

        // Subsequent ticks inside final 60s do not spam tray restore.
        now = now.AddSeconds(10);
        var finalWindowSecondTick = watch.Tick([]);
        Assert.False(finalWindowSecondTick.ShouldRestoreFromTray);
        Assert.False(finalWindowSecondTick.ShouldExecuteAction);

        // Countdown reaches zero -> executes one-shot action and deactivates.
        now = now.AddSeconds(45);
        var trigger = watch.Tick([]);
        Assert.True(trigger.ShouldExecuteAction);
        Assert.Equal(PowerWatchAction.Sleep, trigger.Action);
        Assert.Equal(PowerWatchPhase.Executed, watch.Phase);
        Assert.False(watch.IsActive);

        // Further ticks do not re-execute.
        now = now.AddMinutes(1);
        Assert.False(watch.Tick([]).ShouldExecuteAction);
    }

    [Fact]
    public void StateMachine_ServiceDisconnectAndEditAndCancelBehaveSafely()
    {
        var now = new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc);
        var watch = new TransferPowerWatch(() => now);
        watch.Start(new TransferPowerWatchConfig("qbittorrent", PowerWatchAction.Shutdown, 64 * 1024, TimeSpan.FromMinutes(2)));

        // Arm via multi-process sum (two worker processes each below 64 KB/s, combined >= 64 KB/s).
        watch.Tick([
            new ProcessTrafficInfo { ProcessName = "qbittorrent", CurrentDownloadBytesPerSecond = 40 * 1024 },
            new ProcessTrafficInfo { ProcessName = "qbittorrent", CurrentDownloadBytesPerSecond = 30 * 1024 }
        ]);
        Assert.Equal(PowerWatchPhase.Armed, watch.Phase);

        // Start quiet countdown.
        watch.Tick([]);
        now = now.AddSeconds(70);
        var warn = watch.Tick([]);
        Assert.True(warn.ShouldRestoreFromTray);
        Assert.Equal(PowerWatchPhase.CountingDown, watch.Phase);

        // Service disconnect resets quiet countdown back to Armed so it can't misfire while disconnected.
        watch.OnServiceDisconnected();
        Assert.Equal(PowerWatchPhase.Armed, watch.Phase);
        Assert.False(watch.IsFinalWarning);

        // Editing the same process preserves Armed state and applies new duration/action.
        watch.Update(new TransferPowerWatchConfig("qbittorrent", PowerWatchAction.Hibernate, 32 * 1024, TimeSpan.FromMinutes(5)));
        Assert.Equal(PowerWatchPhase.Armed, watch.Phase);
        Assert.Equal(PowerWatchAction.Hibernate, watch.Config!.Action);
        Assert.Contains("qbittorrent", watch.FormatBannerText());

        // Cancel returns cleanly to Inactive.
        watch.Cancel();
        Assert.Equal(PowerWatchPhase.Inactive, watch.Phase);
        Assert.False(watch.IsActive);
        Assert.Equal(string.Empty, watch.FormatBannerText());
    }

    [Fact]
    public void EditingPowerWatch_PausesCountdownTicksUntilDialogCloses()
    {
        WpfApp.Run(() =>
        {
            var executed = false;
            var vm = new MainViewModel();
            try
            {
                vm.ExecutePowerAction = _ => executed = true;
                vm.StartPowerWatch(new TransferPowerWatchConfig("steam", PowerWatchAction.Sleep, 64 * 1024, TimeSpan.Zero));

                // Arm the watch, then drop below threshold to enter CountingDown.
                vm.TickPowerWatch([new ProcessTrafficInfo { ProcessName = "steam", CurrentDownloadBytesPerSecond = 200 * 1024 }]);
                vm.TickPowerWatch([]);
                Assert.False(executed);

                // Next tick would execute immediately because QuietDuration is Zero, but IsEditingPowerWatch must block it.
                vm.IsEditingPowerWatch = true;
                vm.TickPowerWatch([]);
                Assert.False(executed);
                Assert.True(vm.HasPowerWatch);

                // Once the Edit dialog closes, the next tick executes the power action.
                vm.IsEditingPowerWatch = false;
                vm.TickPowerWatch([]);
                Assert.True(executed);
                Assert.False(vm.HasPowerWatch);
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void WhileTheEngineIsPausedOrStopped_TheWatchDoesntTakeItForQuiet(bool paused, bool running)
    {
        WpfApp.Run(() =>
        {
            // A paused engine reports no traffic, so the PC shut down in the middle of the download.
            var executed = false;
            using var vm = new MainViewModel { ExecutePowerAction = _ => executed = true };
            vm.StartPowerWatch(new TransferPowerWatchConfig("steam", PowerWatchAction.Shutdown, 64 * 1024, TimeSpan.Zero));
            vm.TickPowerWatch([new ProcessTrafficInfo { ProcessName = "steam", CurrentDownloadBytesPerSecond = 200 * 1024 }]);

            vm.ApplyEngineStatus(new DiagnosticInfo { Running = running, Paused = paused }, announceUnload: false);
            vm.TickPowerWatch([]);
            vm.TickPowerWatch([]);
            Assert.False(executed);
            Assert.True(vm.HasPowerWatch);

            // Running again and quiet for real.
            vm.ApplyEngineStatus(new DiagnosticInfo { Running = true }, announceUnload: false);
            vm.TickPowerWatch([]);
            vm.TickPowerWatch([]);
            Assert.True(executed);
        });
    }

    [Theory]
    [InlineData(100, 80, false)]
    [InlineData(150, 60, true)]
    public void AfterAGapInTheChecks_TheUnseenTimeDoesntCount_AndTheLastMinuteRunsInFull(int quietBefore, int leftAfter, bool warnsAgain)
    {
        var now = new DateTime(2026, 12, 22, 2, 0, 0, DateTimeKind.Utc);
        var watch = new TransferPowerWatch(() => now, maxGap: TransferPowerWatch.MaxCheckGap);
        watch.Start(new TransferPowerWatchConfig("steam", PowerWatchAction.Shutdown, 64 * 1024, TimeSpan.FromMinutes(3)));
        watch.TickRate(500 * 1024);
        watch.TickRate(0);
        for (int second = 0; second < quietBefore; second += 10)
        {
            now = now.AddSeconds(10);
            Assert.False(watch.TickRate(0).ShouldExecuteAction);
        }

        // The PC slept for the night. Shutting down the moment it woke up gave no time to stop it.
        now = now.AddHours(8);
        var afterSleep = watch.TickRate(0);

        Assert.False(afterSleep.ShouldExecuteAction);
        Assert.Equal(TimeSpan.FromSeconds(leftAfter), watch.Remaining);
        Assert.Equal(warnsAgain, afterSleep.ShouldRestoreFromTray);

        bool done = false;
        for (int second = 0; second < leftAfter; second += 10)
        {
            now = now.AddSeconds(10);
            done = watch.TickRate(0).ShouldExecuteAction;
        }
        Assert.True(done);
    }

    [Theory]
    [InlineData(true, PowerWatchPhase.Armed)]
    [InlineData(false, PowerWatchPhase.WaitingForTraffic)]
    public void RestartingAsAdministrator_CarriesTheWatchOn(bool armed, PowerWatchPhase phase)
    {
        var config = new TransferPowerWatchConfig("My \"big\" game | 2", PowerWatchAction.Hibernate, 128 * 1024, TimeSpan.FromMinutes(5));

        var read = PowerWatchHandOver.FromArguments(["--minimized", .. new PowerWatchHandOver(config, armed).ToArguments()]);

        Assert.Equal(new PowerWatchHandOver(config, armed), read);
        var watch = new TransferPowerWatch();
        watch.TakeOver(read!.Config, read.Armed);
        Assert.Equal(phase, watch.Phase);
    }

    [Theory]
    [InlineData("Sleep|65536|180|armed")]
    [InlineData("Restart|65536|180|armed|steam")]
    [InlineData("7|65536|180|armed|steam")]
    [InlineData("Sleep|0|180|armed|steam")]
    [InlineData("Sleep|65536|0|armed|steam")]
    [InlineData("Sleep|65536|99999|armed|steam")]
    [InlineData("Sleep|65536|180|armed|  ")]
    public void AHandOverThatDoesntReadAsAWatch_StartsNone(string value)
    {
        Assert.Null(PowerWatchHandOver.FromArguments(["--power-watch", value]));
        Assert.Null(PowerWatchHandOver.FromArguments(["--power-watch"]));
        Assert.Null(PowerWatchHandOver.FromArguments([]));
    }

    [Fact]
    public void ValidationAndDialog_RoundTripPowerWatchConfig()
    {
        Assert.False(TransferPowerWatchConfig.TryValidate(0, 3, out _));
        Assert.False(TransferPowerWatchConfig.TryValidate(64, 0, out _));
        Assert.False(TransferPowerWatchConfig.TryValidate(64, 241, out _));
        Assert.True(TransferPowerWatchConfig.TryValidate(64, 3, out _));

        WpfApp.Run(() =>
        {
            var existing = new TransferPowerWatchConfig("steam", PowerWatchAction.Hibernate, 128 * 1024, TimeSpan.FromMinutes(5));
            var dialog = new PowerWatchDialog("steam", existing);
            try
            {
                Assert.Equal("128", dialog.ThresholdBox.Text);
                Assert.Equal("5", dialog.QuietMinutesBox.Text);
                Assert.Equal(PowerWatchAction.Hibernate, EditorChoices.Selected(dialog.ActionCombo, PowerWatchAction.Sleep));
            }
            finally
            {
                dialog.Close();
            }
        });
    }
}
