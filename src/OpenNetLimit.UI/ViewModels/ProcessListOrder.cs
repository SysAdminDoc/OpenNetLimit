using System.Collections.ObjectModel;
using System.ComponentModel;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// The order of the app list: fastest download first, then by name, until a column heading picks
/// another, with the pinned apps above the rest. Rows move into place one at a time, never by rebuilding the list, which would take the
/// cursor out of a limit box and close an open priority list. Ties go by name, then process ID,
/// so two polls with the same numbers give the same order.
/// </summary>
internal sealed class ProcessListOrder
{
    public const string DefaultColumn = nameof(ProcessViewModel.DownloadBytesPerSecond);

    /// <summary>The row property the list goes by, as its column's SortMemberPath names it.</summary>
    public string Column { get; private set; } = DefaultColumn;

    public ListSortDirection Direction { get; private set; } = ListSortDirection.Descending;

    /// <summary>What a click on a column heading picks. It stays until another click.</summary>
    public void SortBy(string column, ListSortDirection direction)
    {
        Column = column;
        Direction = direction;
    }

    public int Compare(ProcessViewModel a, ProcessViewModel b)
    {
        // Pinned apps stay on top whichever way the column goes.
        if (a.IsPinned != b.IsPinned)
            return a.IsPinned ? -1 : 1;
        var byColumn = Column switch
        {
            nameof(ProcessViewModel.DisplayName) => ByName(a, b),
            nameof(ProcessViewModel.ProcessId) => a.ProcessId.CompareTo(b.ProcessId),
            nameof(ProcessViewModel.DownloadBytesPerSecond) => a.DownloadBytesPerSecond.CompareTo(b.DownloadBytesPerSecond),
            nameof(ProcessViewModel.UploadBytesPerSecond) => a.UploadBytesPerSecond.CompareTo(b.UploadBytesPerSecond),
            nameof(ProcessViewModel.TotalBytesReceived) => a.TotalBytesReceived.CompareTo(b.TotalBytesReceived),
            nameof(ProcessViewModel.TotalBytesSent) => a.TotalBytesSent.CompareTo(b.TotalBytesSent),
            _ => 0
        };
        if (byColumn != 0)
            return Direction == ListSortDirection.Descending ? -byColumn : byColumn;
        var byName = ByName(a, b);
        return byName != 0 ? byName : a.ProcessId.CompareTo(b.ProcessId);
    }

    private static int ByName(ProcessViewModel a, ProcessViewModel b) =>
        string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>Where a new row goes so the list stays in order: after every row that comes before it.</summary>
    public int PlaceFor(IReadOnlyList<ProcessViewModel> rows, ProcessViewModel row)
    {
        var index = rows.Count;
        while (index > 0 && Compare(rows[index - 1], row) > 0)
            index--;
        return index;
    }

    /// <summary>
    /// Moves the rows that are out of order into place, as few as it takes: the longest run of
    /// rows already in the right order relative to each other stays put. Returns whether any moved.
    /// </summary>
    public bool Apply(ObservableCollection<ProcessViewModel> rows)
    {
        if (rows.Count < 2)
            return false;
        // Where each row belongs. OrderBy keeps rows that compare equal as they are.
        var target = rows.OrderBy(r => r, Comparer<ProcessViewModel>.Create(Compare)).ToList();
        var place = new Dictionary<ProcessViewModel, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < target.Count; i++)
            place[target[i]] = i;

        var staying = InOrder(rows.Select(r => place[r]).ToList());
        if (staying.Count == rows.Count)
            return false;

        // Each row that moves goes right after the one before it in the new order, which is either
        // one that stays or one already moved, so the rows in place stay in order as it goes.
        for (var i = 0; i < target.Count; i++)
        {
            if (staying.Contains(i))
                continue;
            var from = rows.IndexOf(target[i]);
            var to = i == 0 ? 0 : rows.IndexOf(target[i - 1]) + 1;
            if (from < to)
                to--;
            if (from != to)
                rows.Move(from, to);
        }
        return true;
    }

    /// <summary>The places that make up the longest increasing run in <paramref name="places"/>.</summary>
    private static HashSet<int> InOrder(IReadOnlyList<int> places)
    {
        // Patience sorting: tails[k] is the index of the smallest last place of a run k + 1 long.
        var tails = new List<int>();
        var previous = new int[places.Count];
        for (var i = 0; i < places.Count; i++)
        {
            int low = 0, high = tails.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (places[tails[middle]] < places[i])
                    low = middle + 1;
                else
                    high = middle;
            }
            previous[i] = low > 0 ? tails[low - 1] : -1;
            if (low == tails.Count)
                tails.Add(i);
            else
                tails[low] = i;
        }

        var run = new HashSet<int>();
        for (var i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = previous[i])
            run.Add(places[i]);
        return run;
    }

    /// <summary>
    /// Whether the rows have to stay where they are: one is being edited, which a move would take
    /// the cursor out of, or the pointer is on the list, where a row moving would put another app
    /// under a click meant for this one.
    /// </summary>
    public static bool Holds(IEnumerable<ProcessViewModel> rows, bool pointerOnList) =>
        pointerOnList || rows.Any(r => r.IsEditingLimit || r.IsPickingPriority);
}
