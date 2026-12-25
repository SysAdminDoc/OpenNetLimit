using System.ComponentModel;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.RateLimiting;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>One row per app in the list, with its processes inside. The rows resolve text, so no other test may switch the language.</summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class AppRowsTests
{
    private const string EdgePath = @"C:\Program Files\Edge\msedge.exe";
    private static readonly DateTime Start = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ARow_ShowsTheProgramsOwnName_AndKeepsTheProcessNameForPinsHintsAndSearch()
    {
        var row = new ProcessViewModel { ProcessId = 4, ProcessName = "Microsoft.Photos.BackgroundSyncAgent", ProgramName = "Microsoft Photos" };

        Assert.Equal("Microsoft Photos", row.ListName);
        Assert.Equal("Microsoft.Photos.BackgroundSyncAgent", row.DisplayName);
        Assert.Contains("Microsoft.Photos.BackgroundSyncAgent", row.NameHint);
        Assert.True(MainViewModel.MatchesProcessFilter(row, "backgroundsync", false, Start));
        Assert.True(MainViewModel.MatchesProcessFilter(row, "photos", false, Start));

        // A svchost's services say more than its description does.
        var host = new ProcessViewModel { ProcessName = "svchost", Services = ["BITS"], ProgramName = "Host Process for Windows Services" };
        Assert.Equal("svchost (BITS)", host.ShownName);

        Assert.Equal("Windows Command Processor", AppNames.Usable(" Windows Command Processor ", "cmd.exe"));
        Assert.Null(AppNames.Usable("Notepad", "notepad.exe"));
        Assert.Null(AppNames.Usable("  ", "tool.exe"));
    }

    private static ProcessTrafficInfo Process(uint id, string name, string? path, long down, long? limit = null, bool ownLimit = false) => new()
    {
        ProcessId = id,
        ProcessName = name,
        ProcessPath = path,
        FirstSeenAt = Start.AddSeconds(id),
        CurrentDownloadBytesPerSecond = down,
        CurrentUploadBytesPerSecond = 10,
        TotalBytesReceived = 1000 * down,
        DownloadLimitBytesPerSecond = limit,
        HasOwnLimit = ownLimit
    };

    [Fact]
    public void PinnedApps_StayOnTopUnderEverySort_AndBothAreBackAfterARestart()
    {
        WpfApp.Run(() =>
        {
            ProcessTrafficInfo[] running =
            [
                Process(10, "chrome", @"C:\Apps\chrome.exe", 4000),
                Process(20, "steam", @"C:\Games\steam.exe", 3000),
                Process(30, "zoom", @"C:\Apps\zoom.exe", 5)
            ];
            try
            {
                using (var vm = new MainViewModel())
                {
                    vm.UpdateProcessList(running, poll: 1);
                    vm.SelectedProcesses = [vm.Processes.Single(r => r.ProcessName == "steam")];
                    vm.PinSelected(true);
                    Assert.True(vm.SelectionIsPinned);
                    Assert.Equal(["steam", "chrome", "zoom"], vm.Processes.Select(r => r.ProcessName));

                    vm.SortAppsBy(nameof(ProcessViewModel.DisplayName), ListSortDirection.Descending);
                    Assert.Equal(["steam", "zoom", "chrome"], vm.Processes.Select(r => r.ProcessName));
                }

                using var next = new MainViewModel();
                next.UpdateProcessList(running, poll: 1);
                Assert.Equal(nameof(ProcessViewModel.DisplayName), next.AppOrderColumn);
                Assert.Equal(ListSortDirection.Descending, next.AppOrderDirection);
                Assert.Equal(["steam", "zoom", "chrome"], next.Processes.Select(r => r.ProcessName));

                next.SelectedProcesses = [next.Processes[0]];
                next.PinSelected(false);
                Assert.Equal(["zoom", "steam", "chrome"], next.Processes.Select(r => r.ProcessName));
            }
            finally
            {
                UiPreferences.Save(new UiPreferencesData());
            }
        });
    }

    [Fact]
    public void AnAppsProcesses_ShareARow_ThatStaysTheSameFromPollToPoll()
    {
        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel();
            vm.UpdateProcessList(
            [
                Process(10, "msedge", EdgePath, 100),
                Process(11, "msedge", EdgePath.ToUpperInvariant(), 4000, limit: 50 * 1024),
                Process(12, "msedge", null, 5),
                Process(20, "steam", @"C:\Games\steam.exe", 3000)
            ], poll: 1);

            // Fastest first, by the speeds added up. The one with no path yet has a row to itself.
            Assert.Equal(["msedge (2)", "steam", "msedge"], vm.Processes.Select(r => r.ListName));
            var edge = vm.Processes[0];
            Assert.Equal(4100, edge.DownloadBytesPerSecond);
            Assert.Equal(20, edge.UploadBytesPerSecond);
            Assert.Equal(4_100_000, edge.TotalBytesReceived);
            Assert.Equal("50", edge.DownloadLimitText);
            Assert.Empty(edge.ProcessRows);

            edge.IsExpanded = true;
            Assert.Equal([ProcessViewModel.FormatBytes(100), ProcessViewModel.FormatBytes(4000)], edge.ProcessRows.Select(p => p.DownloadDisplay));
            var second = edge.ProcessRows[1];

            // The process the row went by exits, and the third one's path is read.
            vm.UpdateProcessList(
            [
                Process(11, "msedge", EdgePath, 200, limit: 50 * 1024),
                Process(12, "msedge", EdgePath, 5, limit: 50 * 1024),
                Process(20, "steam", @"C:\Games\steam.exe", 3000)
            ], poll: 2);

            Assert.Equal(["steam", "msedge (2)"], vm.Processes.Select(r => r.ListName));
            Assert.Same(edge, vm.Processes[1]);
            Assert.Equal([11u, 12u], edge.ProcessIds);
            Assert.Same(second, edge.ProcessRows[0]);
            Assert.Equal(ProcessViewModel.FormatBytes(200), second.DownloadDisplay);

            // A rule that gives each process the whole limit gives each one its own row and boxes.
            vm.UpdateProcessList(
            [
                Process(11, "msedge", EdgePath, 200, limit: 70 * 1024, ownLimit: true),
                Process(12, "msedge", EdgePath, 5)
            ], poll: 3);

            Assert.Equal(["msedge", "msedge"], vm.Processes.Select(r => r.ListName));
            Assert.Equal(["70", ""], vm.Processes.Select(r => r.DownloadLimitText));
            Assert.Same(edge, vm.Processes[0]);
            Assert.Empty(edge.ProcessRows);
        });
    }

    [Fact]
    public void ARow_SaysWhenItFollowsTheRuleOfTheProgramThatStartedIt()
    {
        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel();
            var helper = Process(11, "msedge", EdgePath, 200, limit: 50 * 1024);
            helper.StartedBy = "steam";
            vm.UpdateProcessList([Process(10, "msedge", EdgePath, 100), helper], poll: 1);

            var row = Assert.Single(vm.Processes);
            var hint = LocalizationManager.Format("Row_StartedByHint", "steam");
            Assert.Contains(hint, row.NameHint);

            // It gets a rule of its own.
            helper.StartedBy = null;
            vm.UpdateProcessList([Process(10, "msedge", EdgePath, 100), helper], poll: 2);
            Assert.DoesNotContain(hint, row.NameHint);
        });
    }

    [Fact]
    public void AnAppsTotals_KeepWhatItsExitedProcessesMoved()
    {
        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel();
            vm.UpdateProcessList([Process(10, "msedge", EdgePath, 4000), Process(11, "msedge", EdgePath, 100)], poll: 1);
            var edge = Assert.Single(vm.Processes);

            // The first one exits and Windows gives its ID to a new one. Then that one exits too.
            var reused = Process(10, "msedge", EdgePath, 7);
            reused.FirstSeenAt = Start.AddMinutes(5);
            vm.UpdateProcessList([Process(11, "msedge", EdgePath, 200), reused], poll: 2);
            Assert.Equal(4_207_000, edge.TotalBytesReceived);
            vm.UpdateProcessList([Process(11, "msedge", EdgePath, 200)], poll: 3);
            vm.UpdateProcessList([Process(11, "msedge", EdgePath, 300)], poll: 4);

            Assert.Same(edge, Assert.Single(vm.Processes));
            Assert.Equal(4_307_000, edge.TotalBytesReceived);
            Assert.Equal(ProcessViewModel.FormatTotalBytes(4_307_000), edge.TotalDownDisplay);
        });
    }

    [Fact]
    public void Snapshot_SaysWhichProcessesHaveTheirLimitToThemselves()
    {
        var limiter = new ProcessRateLimiter();
        limiter.SetLimit(1, 1000, 0, sharedBy: null);
        limiter.SetLimit(2, 1000, 0, sharedBy: "rule|app");
        using var monitor = new TrafficMonitor(TimeSpan.FromSeconds(1), limiter, sampleOnTimer: false);
        foreach (uint id in new uint[] { 1, 2, 3 })
            monitor.RecordBytes(id, "app", 100, isUpload: false);

        monitor.SampleRates();

        Assert.Equal([1u], monitor.TakeSnapshot().Processes.Where(p => p.HasOwnLimit).Select(p => p.ProcessId));
    }
}
