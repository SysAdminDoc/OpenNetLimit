using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Storage;

/// <summary>
/// Traffic the history database couldn't take yet, added up per app and UTC hour, so the next
/// write that works still puts it in the hour it moved in. Holds a set number of rows at most, so
/// a database that stays broken can't use up the memory: past it the oldest hour goes.
/// </summary>
internal sealed class UnsavedHistory(int maxRows = UnsavedHistory.DefaultMaxRows)
{
    /// <summary>
    /// A row is one app in one hour, so 50 apps that are never quiet fill this in about eight
    /// days. It comes to 1 to 2 MB.
    /// </summary>
    internal const int DefaultMaxRows = 10_000;

    private readonly SortedDictionary<DateTime, Dictionary<string, ProcessUsageDelta>> _hours = [];

    public int Rows { get; private set; }

    /// <summary>The first and last hour some traffic was dropped from, or null while none was.</summary>
    public (DateTime First, DateTime Last)? DroppedHours { get; private set; }

    /// <summary>Keeps an interval that couldn't be written, dropping the oldest hours when there's no room for it.</summary>
    public void Add(TrafficUsageDelta usage)
    {
        var at = usage.Timestamp;
        var hour = new DateTime(at.Year, at.Month, at.Day, at.Hour, 0, 0, DateTimeKind.Utc);
        foreach (var app in usage.Processes)
        {
            if (app.BytesReceived == 0 && app.BytesSent == 0)
                continue;
            if (_hours.TryGetValue(hour, out var apps) && apps.TryGetValue(app.ProcessName, out var kept))
            {
                apps[app.ProcessName] = new ProcessUsageDelta(0, app.ProcessName,
                    kept.BytesReceived + app.BytesReceived, kept.BytesSent + app.BytesSent,
                    kept.LocalBytesReceived + app.LocalBytesReceived, kept.LocalBytesSent + app.LocalBytesSent,
                    kept.RepeatedBytesReceived + app.RepeatedBytesReceived, kept.RepeatedBytesSent + app.RepeatedBytesSent);
                continue;
            }
            if (Rows >= maxRows && !DropOldestHourExcept(hour))
            {
                NoteDropped(hour);
                continue;
            }
            if (apps is null)
                _hours[hour] = apps = new Dictionary<string, ProcessUsageDelta>(StringComparer.Ordinal);
            apps[app.ProcessName] = app with { ProcessId = 0 };
            Rows++;
        }
    }

    /// <summary>What's kept as one interval per hour, each stamped with its hour.</summary>
    public IEnumerable<TrafficUsageDelta> ByHour() => _hours.Select(hour => new TrafficUsageDelta
    {
        Timestamp = hour.Key,
        Processes = [.. hour.Value.Values],
        TotalBytesReceived = hour.Value.Values.Sum(app => app.BytesReceived - app.RepeatedBytesReceived),
        TotalBytesSent = hour.Value.Values.Sum(app => app.BytesSent - app.RepeatedBytesSent)
    });

    /// <summary>Forgets what's kept once it's written. <see cref="DroppedHours"/> stays, since those never will be.</summary>
    public void Clear()
    {
        _hours.Clear();
        Rows = 0;
    }

    private bool DropOldestHourExcept(DateTime current)
    {
        foreach (var (hour, apps) in _hours)
        {
            if (hour == current)
                continue;
            Rows -= apps.Count;
            _hours.Remove(hour);
            NoteDropped(hour);
            return true;
        }
        return false;
    }

    private void NoteDropped(DateTime hour) =>
        DroppedHours = DroppedHours is not { } dropped ? (hour, hour)
            : (hour < dropped.First ? hour : dropped.First, hour > dropped.Last ? hour : dropped.Last);
}
