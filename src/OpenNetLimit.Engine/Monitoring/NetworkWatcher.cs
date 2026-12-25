using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Keeps the network the PC is on. It's read again as soon as Windows says a network or its cost
/// changed, and every few seconds besides in case that notice never comes, so a rule that follows
/// the network goes on or off within five seconds of joining or leaving one either way.
/// </summary>
public sealed class NetworkWatcher : INetworkWatcher, IDisposable
{
    /// <summary>How often the network is read when Windows says nothing. Under five seconds, so even a missed notice is caught in time.</summary>
    internal static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(4);

    private readonly Func<NetworkState> _read;
    private readonly IDisposable? _subscription;
    private readonly Timer _poll;

    /// <summary>One read at a time, so an older read can never land after a newer one.</summary>
    private readonly object _readLock = new();
    private volatile NetworkState? _current;

    /// <summary>Whether the last read failed, so a failing read is logged once and not every poll. Under <see cref="_readLock"/>.</summary>
    private bool _failing;
    private int _readQueued;
    private volatile bool _disposed;

    public NetworkWatcher() : this(NlmNetworks.Read, NlmNetworks.Watch, PollEvery)
    {
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        ReadOwnNetworks();
    }

    /// <summary>One read of the PC's own networks at a time, so an older one can't land after a newer one.</summary>
    private readonly object _ownNetworksLock = new();

    private void OnAddressChanged(object? sender, EventArgs e) => ReadOwnNetworks();

    /// <summary>
    /// Reads the IPv6 networks the PC's adapters are on, at the start and whenever an address
    /// changes, never for a packet. A failed read keeps the last ones.
    /// </summary>
    private void ReadOwnNetworks()
    {
        lock (_ownNetworksLock)
        {
            if (_disposed)
                return;
            try
            {
                SetOwnNetworks(NetworkInterface.GetAllNetworkInterfaces()
                    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
                        && adapter.Supports(NetworkInterfaceComponent.IPv6))
                    .Select(adapter => (adapter.NetworkInterfaceType, adapter.Description,
                        adapter.GetIPProperties().UnicastAddresses.Select(unicast => (unicast.Address, unicast.PrefixLength)))));
            }
            catch (Exception ex)
            {
                // Every kind: this runs on a thread of Windows' notice, where a throw would end the service.
                Trace.TraceWarning($"The PC's own IPv6 networks couldn't be read, so the last ones stay: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Hands the PC's IPv6 networks to <see cref="PcLimitScope"/>. Tunnels, dial-up links and VPN
    /// adapters that pose as Ethernet are left out: what's past them isn't the local network.
    /// </summary>
    internal static void SetOwnNetworks(
        IEnumerable<(NetworkInterfaceType Type, string Description, IEnumerable<(IPAddress, int)> Addresses)> adapters) =>
        PcLimitScope.SetOwnNetworks(adapters
            .Where(adapter => adapter.Type is not (NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
                    or NetworkInterfaceType.Loopback)
                && !TunnelAdapters.IsTunnel((int)adapter.Type, adapter.Description))
            .SelectMany(adapter => adapter.Addresses));

    /// <param name="read">Reads the network. A throw keeps the network as last read.</param>
    /// <param name="watch">Asks Windows to call back when something changed, or returns null when it won't.</param>
    /// <param name="pollEvery">How often the network is read anyway.</param>
    internal NetworkWatcher(Func<NetworkState> read, Func<Action, IDisposable?>? watch, TimeSpan pollEvery)
    {
        _read = read;
        Refresh();
        _subscription = watch?.Invoke(RequestRead);
        _poll = new Timer(_ => Refresh(), null, pollEvery, pollEvery);
    }

    public NetworkState? Current => _current;

    public event Action? Changed;

    public void Refresh()
    {
        bool changed;
        lock (_readLock)
        {
            if (_disposed)
                return;
            NetworkState read;
            try
            {
                read = _read();
            }
            catch (Exception ex)
            {
                // Every kind: this runs on the timer, where a throw would end the service.
                if (!_failing)
                    Trace.TraceWarning($"The network the PC is on couldn't be read, so rules that follow it stay as they are: {ex.Message}");
                _failing = true;
                return;
            }
            _failing = false;
            changed = !read.Equals(_current);
            if (changed)
                _current = read;
        }
        if (changed)
            RaiseChanged();
    }

    /// <summary>
    /// Windows said something changed. The read runs on another thread: Windows' callback
    /// shouldn't wait on it. Notices that come while one is waiting share its read, and one that
    /// comes during a read gets another, since the network may still be settling.
    /// </summary>
    private void RequestRead()
    {
        if (Interlocked.Exchange(ref _readQueued, 1) == 1)
            return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Volatile.Write(ref _readQueued, 0);
            Refresh();
        });
    }

    /// <summary>Calls each handler on its own, so one that throws doesn't keep the change from the rest.</summary>
    private void RaiseChanged()
    {
        if (Changed is not { } handlers)
            return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"A handler for a network change failed: {ex}");
            }
        }
    }

    public void Dispose()
    {
        lock (_readLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        _poll.Dispose();
        _subscription?.Dispose();
    }
}
