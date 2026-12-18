using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

/// <summary>
/// The network the PC is on, kept up to date. Rules that follow the network go on and off by it.
/// </summary>
public interface INetworkWatcher
{
    /// <summary>The network as last read, or null when it hasn't been read yet or never could be.</summary>
    NetworkState? Current { get; }

    /// <summary>Raised after <see cref="Current"/> changed. Handlers run on a thread of their own.</summary>
    event Action? Changed;

    /// <summary>Reads the network again now, raising <see cref="Changed"/> when it differs.</summary>
    void Refresh();
}
