using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Interception;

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
            var connected = Connected(manager, AdaptersInUse());
            return new NetworkState
            {
                Metered = CostOrNone(manager) is { } cost && IsMetered(cost),
                NetworkNames = [.. connected.Select(network => network.Name).Distinct(StringComparer.Ordinal)],
                InUseNames = InUse(connected)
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

    /// <summary>A connected network: its name, whether Windows found the internet on it, and whether one of its adapters has the default route.</summary>
    internal readonly record struct ConnectedNetwork(string Name, bool Internet, bool DefaultRoute);

    /// <summary>
    /// The networks traffic goes out on: the ones with the default route, and only the
    /// internet-connected ones of those when several have it. With no default route anywhere, the
    /// same from every connected network, so there's still one to add on a network with no way out.
    /// A VPN that routes only its own addresses, a Hyper-V switch and a second adapter without a
    /// gateway are left out.
    /// </summary>
    internal static string[] InUse(IReadOnlyList<ConnectedNetwork> networks)
    {
        var chosen = networks.Where(network => network.DefaultRoute).ToList();
        if (chosen.Count == 0)
            chosen = [.. networks];
        if (chosen.Count > 1 && chosen.Any(network => network.Internet))
            chosen = [.. chosen.Where(network => network.Internet)];
        return [.. chosen.Select(network => network.Name).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>A default route of an adapter, weighed as Windows weighs it, and whether the adapter is a VPN's tunnel.</summary>
    internal readonly record struct AdapterRoute(Guid Adapter, AddressFamily Family, long Metric, bool Tunnel);

    /// <summary>
    /// The adapters traffic goes out on: in each address family, the one whose default route has
    /// the lowest metric, which is the one Windows picks (ties kept). Ethernet and a hotspot can
    /// both have a gateway, and only one of them carries anything. When the one picked is a VPN's
    /// tunnel, the network under it carries the tunnel, so the lowest of the others is kept too.
    /// </summary>
    internal static HashSet<Guid> InUseAdapters(IEnumerable<AdapterRoute> routes)
    {
        var inUse = new HashSet<Guid>();
        foreach (var family in routes.GroupBy(route => route.Family))
        {
            long best = family.Min(route => route.Metric);
            var chosen = family.Where(route => route.Metric == best).ToList();
            inUse.UnionWith(chosen.Select(route => route.Adapter));
            var under = family.Where(route => !route.Tunnel).ToList();
            if (chosen.Any(route => route.Tunnel) && under.Count > 0)
            {
                long lowest = under.Min(route => route.Metric);
                inUse.UnionWith(under.Where(route => route.Metric == lowest).Select(route => route.Adapter));
            }
        }
        return inUse;
    }

    /// <summary>
    /// <see cref="InUseAdapters"/> from the routing table, or every adapter with a gateway when
    /// the table can't be read.
    /// </summary>
    private static HashSet<Guid> AdaptersInUse()
    {
        try
        {
            var adapters = new Dictionary<(AddressFamily, uint), (Guid Id, bool Tunnel)>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || !Guid.TryParse(adapter.Id, out var id))
                    continue;
                bool tunnel = adapter.NetworkInterfaceType == NetworkInterfaceType.Ppp
                    || TunnelAdapters.IsTunnel((int)adapter.NetworkInterfaceType, adapter.Description);
                var properties = adapter.GetIPProperties();
                if (adapter.Supports(NetworkInterfaceComponent.IPv4) && properties.GetIPv4Properties() is { } v4)
                    adapters[(AddressFamily.InterNetwork, (uint)v4.Index)] = (id, tunnel);
                if (adapter.Supports(NetworkInterfaceComponent.IPv6) && properties.GetIPv6Properties() is { } v6)
                    adapters[(AddressFamily.InterNetworkV6, (uint)v6.Index)] = (id, tunnel);
            }
            var routes = new List<AdapterRoute>();
            foreach (var route in RouteHops.ReadDefaultRoutes())
            {
                if (adapters.TryGetValue((route.Family, route.Index), out var adapter))
                    routes.Add(new AdapterRoute(adapter.Id, route.Family, route.Metric, adapter.Tunnel));
            }
            return InUseAdapters(routes);
        }
        catch (Exception ex) when (ex is NetworkInformationException or Win32Exception)
        {
            Trace.TraceWarning($"The PC's routes couldn't be read, so every network with a gateway counts as in use: {ex.Message}");
            return AdaptersWithAGateway();
        }
    }

    /// <summary>
    /// The adapters with a gateway, which is what a default route gives them. A gateway of
    /// 0.0.0.0 or :: is none.
    /// </summary>
    private static HashSet<Guid> AdaptersWithAGateway()
    {
        var routed = new HashSet<Guid>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus == OperationalStatus.Up && Guid.TryParse(adapter.Id, out var id)
                    && adapter.GetIPProperties().GatewayAddresses.Any(gateway =>
                        !gateway.Address.Equals(IPAddress.Any) && !gateway.Address.Equals(IPAddress.IPv6Any)))
                    routed.Add(id);
            }
        }
        catch (NetworkInformationException ex)
        {
            // Then the internet-connected networks are the ones in use.
            Trace.TraceWarning($"The PC's routes couldn't be read, so the network in use is the one with the internet: {ex.Message}");
        }
        return routed;
    }

    private static List<ConnectedNetwork> Connected(INetworkListManager manager, HashSet<Guid> routed)
    {
        var connected = new List<ConnectedNetwork>();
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
                        connected.Add(new ConnectedNetwork(name.Trim(), network.GetIsConnectedToInternet(), IsInUse(network, name, routed)));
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
        return connected;
    }

    /// <summary>Whether the network is on an adapter in use. One whose connections can't be read isn't, and the others still are.</summary>
    private static bool IsInUse(INetwork network, string name, HashSet<Guid> adapters)
    {
        try
        {
            return IsOnAny(network, adapters);
        }
        catch (COMException ex)
        {
            Trace.TraceWarning($"The connections of network '{name}' couldn't be read, so it counts as not in use: {ex.Message}");
            return false;
        }
    }

    /// <summary>Whether one of the network's connections goes through one of <paramref name="adapters"/>.</summary>
    private static bool IsOnAny(INetwork network, HashSet<Guid> adapters)
    {
        if (adapters.Count == 0)
            return false;
        var connections = network.GetNetworkConnections();
        try
        {
            while (true)
            {
                uint fetched = 0;
                Marshal.ThrowExceptionForHR(connections.Next(1, out var connection, ref fetched));
                if (fetched == 0 || connection is null)
                    return false;
                try
                {
                    if (adapters.Contains(connection.GetAdapterId()))
                        return true;
                }
                finally
                {
                    Marshal.ReleaseComObject(connection);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(connections);
        }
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

        void SetName([MarshalAs(UnmanagedType.BStr)] string name);

        [return: MarshalAs(UnmanagedType.BStr)]
        string GetDescription();

        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);

        Guid GetNetworkId();

        int GetDomainType();

        IEnumNetworkConnections GetNetworkConnections();

        void GetTimeCreatedAndConnected(out uint createdLow, out uint createdHigh, out uint connectedLow, out uint connectedHigh);

        /// <summary>The <c>IsConnectedToInternet</c> property.</summary>
        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetIsConnectedToInternet();
    }

    [ComImport]
    [Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections
    {
        [PreserveSig]
        int GetNewEnum(out IntPtr enumVariant);

        [PreserveSig]
        int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection? connection, ref uint fetched);
    }

    [ComImport]
    [Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        INetwork GetNetwork();

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetIsConnectedToInternet();

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetIsConnected();

        int GetConnectivity();

        Guid GetConnectionId();

        Guid GetAdapterId();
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
