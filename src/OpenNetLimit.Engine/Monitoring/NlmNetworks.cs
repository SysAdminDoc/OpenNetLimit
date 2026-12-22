using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Monitoring;

/// <summary>
/// Reads the network the PC is on from Windows' Network List Manager: the profile names of the
/// connected networks and the cost of the connection traffic goes out on. Neither is one of the
/// Wi-Fi calls Windows 11 24H2 put behind location consent (those read the radio identifiers of
/// nearby networks or the current one), so reading them raises no location prompt. The service
/// runs outside any user's session besides, where Windows shows no such prompt.
/// </summary>
internal static class NlmNetworks
{
    private const uint CostFixed = 0x2;
    private const uint CostVariable = 0x4;
    private const uint CostOverDataLimit = 0x10000;
    private const uint CostRoaming = 0x40000;
    private const int EnumConnected = 0x1;

    /// <summary>The network as Windows has it now. Throws a <see cref="COMException"/> when the list can't be read.</summary>
    public static NetworkState Read()
    {
        var manager = (INetworkListManager)new NetworkListManagerClass();
        try
        {
            return new NetworkState
            {
                Metered = CostOrNone(manager) is { } cost && IsMetered(cost),
                NetworkNames = ConnectedNames(manager)
            };
        }
        finally
        {
            Marshal.ReleaseComObject(manager);
        }
    }

    /// <summary>
    /// Metered as Settings means it: a fixed or variable cost (a data plan, or "Metered connection"
    /// turned on for the network), roaming, or past the plan's limit.
    /// </summary>
    internal static bool IsMetered(uint cost) =>
        (cost & (CostFixed | CostVariable | CostOverDataLimit | CostRoaming)) != 0;

    /// <summary>
    /// The cost of the connection traffic goes out on, for no address in particular, or null when
    /// this Windows has no cost manager (Windows Server: the cast threw, so no network was ever read
    /// there and rules naming one never switched on). Nothing is metered there.
    /// </summary>
    internal static uint? CostOrNone(object manager)
    {
        if (manager is not INetworkCostManager costs)
            return null;
        Marshal.ThrowExceptionForHR(costs.GetCost(out var cost, IntPtr.Zero));
        return cost;
    }

    private static string[] ConnectedNames(INetworkListManager manager)
    {
        var names = new List<string>();
        var networks = manager.GetNetworks(EnumConnected);
        try
        {
            while (true)
            {
                uint fetched = 0;
                Marshal.ThrowExceptionForHR(networks.Next(1, out var network, ref fetched));
                if (fetched == 0 || network is null)
                    break;
                try
                {
                    var name = network.GetName();
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(name.Trim());
                }
                finally
                {
                    Marshal.ReleaseComObject(network);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(networks);
        }
        return [.. names.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Calls <paramref name="changed"/> when Windows says a network came, went or changed, or the
    /// connection's cost did. It's called on a thread of Windows' choosing and only says something
    /// moved: read the network again to see what. Null when Windows wouldn't take the subscription.
    /// </summary>
    public static IDisposable? Watch(Action changed)
    {
        object manager;
        try
        {
            manager = new NetworkListManagerClass();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Windows won't say when the network changes, so it's read every few seconds instead: {ex.Message}");
            return null;
        }
        return Advise(manager, changed);
    }

    /// <summary>The IID of the network events, which every Windows with a network list raises.</summary>
    internal static Guid NetworkEventsId => typeof(INetworkEvents).GUID;

    /// <summary>The IID of the cost events, which Windows Server doesn't raise.</summary>
    internal static Guid CostEventsId => typeof(INetworkCostManagerEvents).GUID;

    /// <summary>
    /// Subscribes to each kind of event <paramref name="manager"/> raises, and takes ownership of it.
    /// One it doesn't raise is passed over: Windows Server has no cost events, and asking for them
    /// threw, which left the network events unwatched too.
    /// </summary>
    internal static IDisposable? Advise(object manager, Action changed)
    {
        var advised = new List<(IConnectionPoint Point, int Cookie)>();
        try
        {
            var container = (IConnectionPointContainer)manager;
            var sink = new EventSink(changed);
            // Each kind on its own: a Windows that has no cost events (CONNECT_E_NOCONNECTION) or
            // whose cost point turns the sink away (E_NOINTERFACE, an InvalidCastException here)
            // still raises the network events, and those are what tell the service to read again.
            var refused = new List<string>();
            foreach (var events in new[] { CostEventsId, NetworkEventsId })
            {
                var iid = events;
                IConnectionPoint? point = null;
                try
                {
                    container.FindConnectionPoint(ref iid, out point);
                    if (point is null)
                        continue;
                    point.Advise(sink, out var cookie);
                    advised.Add((point, cookie));
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
                {
                    if (point is not null && Marshal.IsComObject(point))
                        Marshal.ReleaseComObject(point);
                    refused.Add($"{(events == CostEventsId ? "cost" : "network")} events: {ex.Message} (0x{ex.HResult:X8})");
                }
            }
            if (advised.Count == 0)
                throw new COMException($"The Network List Manager took no subscription ({string.Join("; ", refused)}).");
            return new Subscription(manager, advised);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Windows won't say when the network changes, so it's read every few seconds instead: {ex.Message}");
            new Subscription(manager, advised).Dispose();
            return null;
        }
    }

    private sealed class Subscription(object? manager, List<(IConnectionPoint Point, int Cookie)> advised) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            foreach (var (point, cookie) in advised)
            {
                try
                {
                    point.Unadvise(cookie);
                }
                catch (COMException)
                {
                    // Windows' end is gone already, and the subscription with it.
                }
                if (Marshal.IsComObject(point))
                    Marshal.ReleaseComObject(point);
            }
            advised.Clear();
            if (manager is not null && Marshal.IsComObject(manager))
                Marshal.ReleaseComObject(manager);
        }
    }

    /// <summary>What Windows calls. Every call only asks for the network to be read again.</summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class EventSink(Action changed) : INetworkCostManagerEvents, INetworkEvents
    {
        public void CostChanged(uint newCost, IntPtr destination) => changed();
        public void DataPlanStatusChanged(IntPtr destination) => changed();
        public void NetworkAdded(Guid networkId) => changed();
        public void NetworkDeleted(Guid networkId) => changed();
        public void NetworkConnectivityChanged(Guid networkId, int newConnectivity) => changed();
        public void NetworkPropertyChanged(Guid networkId, int flags) => changed();
    }

    // The declarations below follow netlistmgr.h in the Windows SDK, in vtable order. Methods
    // after the last one called are left out.

    [ComImport]
    [Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
    private class NetworkListManagerClass
    {
    }

    [ComImport]
    [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        IEnumNetworks GetNetworks(int flags);
    }

    [ComImport]
    [Guid("DCB00003-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworks
    {
        [PreserveSig]
        int GetNewEnum(out IntPtr enumVariant);

        [PreserveSig]
        int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out INetwork? network, ref uint fetched);
    }

    [ComImport]
    [Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)]
        string GetName();
    }

    [ComImport]
    [Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManager
    {
        [PreserveSig]
        int GetCost(out uint cost, IntPtr destination);
    }

    [ComImport]
    [Guid("DCB00009-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManagerEvents
    {
        void CostChanged(uint newCost, IntPtr destination);
        void DataPlanStatusChanged(IntPtr destination);
    }

    [ComImport]
    [Guid("DCB00004-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkEvents
    {
        void NetworkAdded(Guid networkId);
        void NetworkDeleted(Guid networkId);
        void NetworkConnectivityChanged(Guid networkId, int newConnectivity);
        void NetworkPropertyChanged(Guid networkId, int flags);
    }
}
