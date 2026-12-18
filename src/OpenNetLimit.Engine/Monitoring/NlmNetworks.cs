using System.Runtime.InteropServices;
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
                Metered = IsMetered(CostOf(manager)),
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

    /// <summary>The cost of the connection traffic goes out on, for no address in particular.</summary>
    private static uint CostOf(INetworkListManager manager)
    {
        var costs = (INetworkCostManager)manager;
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
}
