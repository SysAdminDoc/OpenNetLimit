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
