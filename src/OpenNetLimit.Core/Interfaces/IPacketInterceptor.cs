using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

public interface IPacketInterceptor : IDisposable
{
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
    bool IsRunning { get; }
    long TotalBlocked { get; }
    long TotalDelayed { get; }
    long TotalDropped { get; }
    long TotalSent { get; }
    IReadOnlyList<object> GetRecentConnectionLog(int maxCount);

    /// <summary>The open connections of one process, or of every process when it's null.</summary>
    IReadOnlyList<OpenConnection> GetOpenConnections(uint? processId) => [];
}
