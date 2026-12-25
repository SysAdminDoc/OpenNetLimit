using System.ComponentModel;
using System.Runtime.CompilerServices;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>One process under the opened row of an app that runs several.</summary>
public sealed class AppProcessRow : INotifyPropertyChanged
{
    private readonly uint _processId;
    private readonly DateTime _firstSeenAt;
    private long _downloadBytesPerSecond;
    private long _uploadBytesPerSecond;

    internal AppProcessRow(ProcessTrafficInfo process)
    {
        _processId = process.ProcessId;
        _firstSeenAt = process.FirstSeenAt;
        Update(process);
    }

    /// <summary>Its process ID, since its name is the app's.</summary>
    public string Name => LocalizationManager.Format("Process_IdHint", _processId);

    private string _downloadDisplay = string.Empty;
    public string DownloadDisplay { get => _downloadDisplay; private set => Set(ref _downloadDisplay, value); }

    private string _uploadDisplay = string.Empty;
    public string UploadDisplay { get => _uploadDisplay; private set => Set(ref _uploadDisplay, value); }

    private string _receivedDisplay = string.Empty;
    public string ReceivedDisplay { get => _receivedDisplay; private set => Set(ref _receivedDisplay, value); }

    private string _sentDisplay = string.Empty;
    public string SentDisplay { get => _sentDisplay; private set => Set(ref _sentDisplay, value); }

    /// <summary>Whether the row is this process's, and not an earlier one's that had its ID.</summary>
    internal bool IsFor(ProcessTrafficInfo process) =>
        _processId == process.ProcessId && _firstSeenAt == process.FirstSeenAt;

    internal void Update(ProcessTrafficInfo process)
    {
        _downloadBytesPerSecond = process.CurrentDownloadBytesPerSecond;
        _uploadBytesPerSecond = process.CurrentUploadBytesPerSecond;
        RefreshRateDisplays();
        ReceivedDisplay = ProcessViewModel.FormatTotalBytes(process.TotalBytesReceived);
        SentDisplay = ProcessViewModel.FormatTotalBytes(process.TotalBytesSent);
    }

    internal void RefreshRateDisplays()
    {
        DownloadDisplay = ProcessViewModel.FormatBytes(_downloadBytesPerSecond);
        UploadDisplay = ProcessViewModel.FormatBytes(_uploadBytesPerSecond);
    }

    internal void Relocalize() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value)
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
