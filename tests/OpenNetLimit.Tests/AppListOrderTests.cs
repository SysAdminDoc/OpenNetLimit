using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Data;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The order of the app list: fastest download first, then by name, until a column heading picks
/// another, kept as speeds change without the list being rebuilt.
/// </summary>
public sealed class AppListOrderTests
{
    private uint _lastPid;

    private ProcessViewModel Row(string name, long download, uint pid = 0, long totalReceived = 0) => new()
    {
        ProcessId = pid == 0 ? ++_lastPid : pid,
        ProcessName = name,
        DownloadBytesPerSecond = download,
        TotalBytesReceived = totalReceived
    };

    private static string[] Names(IEnumerable<ProcessViewModel> rows) => rows.Select(r => r.ProcessName).ToArray();

    [Fact]
    public void TheList_PutsTheFastestDownloadFirst_ThenGoesByName()
    {
        var rows = new ObservableCollection<ProcessViewModel>
        {
            Row("steam", 0), Row("Discord", 4096), Row("chrome", 900_000), Row("audiodg", 0), Row("Teams", 4096)
        };

        new ProcessListOrder().Apply(rows);

        Assert.Equal(["chrome", "Discord", "Teams", "audiodg", "steam"], Names(rows));
    }

    [Fact]
    public void ASpeedChange_MovesTheRowWithoutRebuildingTheList()
    {
        var rows = new ObservableCollection<ProcessViewModel> { Row("chrome", 900), Row("steam", 500), Row("Teams", 100) };
        var order = new ProcessListOrder();
        order.Apply(rows);
        // What the grid sees: the filtered view over the rows.
        var view = new ListCollectionView(rows) { Filter = _ => true };
        var changes = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)view).CollectionChanged += (_, e) => changes.Add(e.Action);

        rows[0].DownloadBytesPerSecond = 0;
        var moved = order.Apply(rows);

        Assert.True(moved);
        Assert.Equal(["steam", "Teams", "chrome"], Names(rows));
        Assert.Equal(["steam", "Teams", "chrome"], Names(view.Cast<ProcessViewModel>()));
        // One row went down, so one move, and never a Reset, which takes the cursor out of a limit box.
        Assert.Equal([NotifyCollectionChangedAction.Move], changes);
    }

    [Fact]
    public void AListAlreadyInOrder_StaysPut()
    {
        var rows = new ObservableCollection<ProcessViewModel> { Row("chrome", 900), Row("steam", 500) };
        var changes = 0;
        rows.CollectionChanged += (_, _) => changes++;

        Assert.False(new ProcessListOrder().Apply(rows));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void AColumnHeading_ReplacesTheDefaultOrder()
    {
        var rows = new ObservableCollection<ProcessViewModel>
        {
            Row("chrome", 900, totalReceived: 50), Row("steam", 0, totalReceived: 10), Row("Teams", 100, totalReceived: 30)
        };
        var order = new ProcessListOrder();
        order.Apply(rows);

        order.SortBy(nameof(ProcessViewModel.TotalBytesReceived), ListSortDirection.Ascending);
        order.Apply(rows);

        Assert.Equal(nameof(ProcessViewModel.TotalBytesReceived), order.Column);
        Assert.Equal(["steam", "Teams", "chrome"], Names(rows));

        // And it stays that way as speeds change.
        rows[0].DownloadBytesPerSecond = 5_000_000;
        order.Apply(rows);
        Assert.Equal(["steam", "Teams", "chrome"], Names(rows));
    }

    [Fact]
    public void ANewRow_GoesWhereTheOrderPutsIt()
    {
        var rows = new ObservableCollection<ProcessViewModel> { Row("chrome", 900), Row("steam", 500), Row("Teams", 100) };

        Assert.Equal(1, new ProcessListOrder().PlaceFor(rows, Row("Discord", 700)));
        Assert.Equal(3, new ProcessListOrder().PlaceFor(rows, Row("zoom", 0)));
    }

    [Fact]
    public void RowsHoldStill_WhileOneIsBeingEdited_OrThePointerIsOnTheList()
    {
        var rows = new List<ProcessViewModel> { Row("chrome", 900), Row("steam", 500) };

        Assert.False(ProcessListOrder.Holds(rows, pointerOnList: false));
        Assert.True(ProcessListOrder.Holds(rows, pointerOnList: true));

        rows[1].IsEditingLimit = true;
        Assert.True(ProcessListOrder.Holds(rows, pointerOnList: false));

        rows[1].IsEditingLimit = false;
        rows[0].IsPickingPriority = true;
        Assert.True(ProcessListOrder.Holds(rows, pointerOnList: false));
    }

    [Fact]
    public void AnyShuffle_EndsInOrder()
    {
        var random = new Random(7);
        var order = new ProcessListOrder();
        for (var round = 0; round < 50; round++)
        {
            var rows = new ObservableCollection<ProcessViewModel>(
                Enumerable.Range(0, 12).Select(i => Row($"app{i:D2}", random.Next(0, 5) * 1000, pid: (uint)i + 1)));

            order.Apply(rows);

            var expected = rows.OrderByDescending(r => r.DownloadBytesPerSecond).ThenBy(r => r.ProcessName).ToList();
            Assert.Equal(Names(expected), Names(rows));
        }
    }
}
