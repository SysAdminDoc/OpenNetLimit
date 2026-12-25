using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>One open connection under an expanded row of the app list.</summary>
public sealed class ConnectionRow : INotifyPropertyChanged
{
    internal ConnectionRow(OpenConnection connection)
    {
        Connection = connection;
        Key = KeyOf(connection);
        Protocol = connection.Protocol.ToUpperInvariant();
        Remote = RemoteOf(connection);
        RemoteAddress = $"{connection.RemoteAddress}:{connection.RemotePort}";
        LocalPort = connection.LocalPort.ToString(CultureInfo.InvariantCulture);
        Since = connection.EstablishedAt.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
    }

    /// <summary>The connection as the service listed it when the row was made, to name it when asking to close it.</summary>
    internal OpenConnection Connection { get; }

    /// <summary>UDP has no connection to close.</summary>
    public bool CanClose => Protocol == "TCP";

    public string CloseAutomationName => LocalizationManager.Format("Connections_CloseAutomation", Remote);

    internal string Key { get; }
    public string Protocol { get; }

    /// <summary>The name the PC looked the address up by, with the port, or the address when there's none.</summary>
    public string Remote { get; }

    /// <summary>The address and port, also when <see cref="Remote"/> shows a name.</summary>
    public string RemoteAddress { get; }

    /// <summary>The tooltip: the name and the address behind it, or nothing when there's only the address.</summary>
    public string? RemoteHint => Remote == RemoteAddress ? null : $"{Remote}\n{RemoteAddress}";

    public string LocalPort { get; }
    public string Since { get; }

    internal long BytesReceived { get; private set; }
    internal long BytesSent { get; private set; }
    private long _lastDownloadRate;
    private long _lastUploadRate;

    private string _downloadDisplay = ProcessViewModel.FormatBytes(0);
    public string DownloadDisplay { get => _downloadDisplay; private set => Set(ref _downloadDisplay, value); }

    private string _uploadDisplay = ProcessViewModel.FormatBytes(0);
    public string UploadDisplay { get => _uploadDisplay; private set => Set(ref _uploadDisplay, value); }

    private string _receivedDisplay = ProcessViewModel.FormatTotalBytes(0);
    public string ReceivedDisplay { get => _receivedDisplay; private set => Set(ref _receivedDisplay, value); }

    private string _sentDisplay = ProcessViewModel.FormatTotalBytes(0);
    public string SentDisplay { get => _sentDisplay; private set => Set(ref _sentDisplay, value); }

    /// <summary>
    /// Takes the connection's byte counts. The rates are what came in and went out since the last
    /// counts, <paramref name="seconds"/> ago. A first reading has nothing to go by, so it's 0.
    /// </summary>
    internal void Update(OpenConnection connection, double? seconds)
    {
        if (seconds is > 0)
        {
            _lastDownloadRate = RateOf(connection.BytesReceived - BytesReceived, seconds.Value);
            _lastUploadRate = RateOf(connection.BytesSent - BytesSent, seconds.Value);
            DownloadDisplay = ProcessViewModel.FormatBytes(_lastDownloadRate);
            UploadDisplay = ProcessViewModel.FormatBytes(_lastUploadRate);
        }
        BytesReceived = connection.BytesReceived;
        BytesSent = connection.BytesSent;
        ReceivedDisplay = ProcessViewModel.FormatTotalBytes(connection.BytesReceived);
        SentDisplay = ProcessViewModel.FormatTotalBytes(connection.BytesSent);
    }

    internal void RefreshRateDisplays()
    {
        DownloadDisplay = ProcessViewModel.FormatBytes(_lastDownloadRate);
        UploadDisplay = ProcessViewModel.FormatBytes(_lastUploadRate);
    }

    // Counts that went down belong to a connection that closed and opened again on the same ports.
    private static long RateOf(long bytes, double seconds) => bytes <= 0 ? 0 : (long)Math.Round(bytes / seconds);

    internal static string KeyOf(OpenConnection c) =>
        $"{c.Protocol}|{c.LocalAddress}|{c.LocalPort}|{c.RemoteAddress}|{c.RemotePort}";

    private static string RemoteOf(OpenConnection c) =>
        string.IsNullOrEmpty(c.RemoteHost) ? $"{c.RemoteAddress}:{c.RemotePort}" : $"{c.RemoteHost}:{c.RemotePort}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value)
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public static class ConnectionList
{
    /// <summary>
    /// Brings the rows in line with the connections open now, in their order (newest first):
    /// rows for closed ones go, new ones get a row, and the rest keep theirs so the rates can be
    /// worked out from the last counts, read <paramref name="seconds"/> ago.
    /// </summary>
    public static void Update(ObservableCollection<ConnectionRow> rows, IReadOnlyList<OpenConnection> open, double? seconds)
    {
        var byKey = rows.ToDictionary(r => r.Key);
        var keep = new HashSet<string>();
        for (int i = 0; i < open.Count; i++)
        {
            var key = ConnectionRow.KeyOf(open[i]);
            // The same connection twice in one answer is shown once.
            if (!keep.Add(key))
                continue;
            if (byKey.TryGetValue(key, out var row))
            {
                row.Update(open[i], seconds);
            }
            else
            {
                row = new ConnectionRow(open[i]);
                row.Update(open[i], seconds: null);
                rows.Add(row);
            }
        }

        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(rows[i].Key))
                rows.RemoveAt(i);
        }

        int position = 0;
        foreach (var key in open.Select(ConnectionRow.KeyOf).Distinct())
        {
            int at = IndexOf(rows, key);
            if (at != position)
                rows.Move(at, position);
            position++;
        }
    }

    private static int IndexOf(ObservableCollection<ConnectionRow> rows, string key)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Key == key)
                return i;
        }
        return -1;
    }
}
