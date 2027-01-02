using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

public interface IPacketInterceptor : IDisposable
{
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
    bool IsRunning { get; }

    /// <summary>
    /// Whether the engine still has the driver open: while it runs, and after a loop gave up, whose
    /// handles stay open until <see cref="StopAsync"/>.
    /// </summary>
    bool HasDriverOpen => IsRunning;

    long TotalBlocked { get; }
    long TotalDelayed { get; }
    long TotalDropped { get; }
    long TotalSent { get; }
    IReadOnlyList<object> GetRecentConnectionLog(int maxCount);

    /// <summary>Why the traffic the PC routes for others can't be read, or null when it can.</summary>
    string? ForwardLayerError => null;

    /// <summary>The open connections of one process, or of every process when it's null.</summary>
    IReadOnlyList<OpenConnection> GetOpenConnections(uint? processId) => [];

    /// <summary>Closes the open TCP connections a Block rule or a used-up data cap that blocks covers now.</summary>
    void CloseBlocked() { }

    /// <summary>Closes one open TCP connection. False when it isn't open.</summary>
    bool CloseConnection(OpenConnection connection) => false;

    /// <summary>
    /// The packet loop that spent too long on one batch, so its traffic now goes by unfiltered, or
    /// null while every loop answers. It stays named until the engine is stopped.
    /// </summary>
    string? StalledLoop => null;

    /// <summary>Whether the loop <see cref="StalledLoop"/> names is back, so the engine can be started again.</summary>
    bool StalledLoopReturned => false;
}
