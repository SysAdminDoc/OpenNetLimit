using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenNetLimit.Engine.Interception;

/// <summary>
/// Exception thrown when a native <c>WinDivert.dll</c> call fails.
/// </summary>
public sealed class WinDivertException : Win32Exception
{
    public string WinDivertNativeMethod { get; }

    public WinDivertException(string nativeMethod, int errorCode)
        : base(errorCode)
    {
        WinDivertNativeMethod = nativeMethod;
    }
}

/// <summary>
/// Safe handle wrapper around a WinDivert handle (<c>INVALID_HANDLE_VALUE</c> on error).
/// </summary>
internal sealed class SafeWinDivertHandle : SafeHandleMinusOneIsInvalid
{
    public SafeWinDivertHandle() : base(ownsHandle: true)
    {
    }

    public SafeWinDivertHandle(IntPtr preexistingHandle) : base(ownsHandle: true)
    {
        SetHandle(preexistingHandle);
    }

    protected override bool ReleaseHandle() => WinDivertNative.WinDivertClose(handle);
}

/// <summary>
/// Source-generated <c>[LibraryImport]</c> P/Invoke bindings to native <c>WinDivert.dll</c> (v2.2+),
/// replacing the unmaintained <c>SharpDivert</c> NuGet package and enabling x64 + ARM64 builds.
/// </summary>
internal static unsafe partial class WinDivertNative
{
    private const string LibraryName = "WinDivert.dll";

    [LibraryImport(LibraryName, EntryPoint = "WinDivertOpen", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr WinDivertOpen(
        string filter,
        WinDivert.Layer layer,
        short priority,
        WinDivert.Flag flags);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertRecvEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertRecvEx(
        IntPtr handle,
        byte* pPacket,
        uint packetLen,
        out uint pRecvLen,
        ulong flags,
        WinDivertAddress* pAddr,
        ref uint pAddrLen,
        IntPtr lpOverlapped);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertSendEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertSendEx(
        IntPtr handle,
        byte* pPacket,
        uint packetLen,
        out uint pSendLen,
        ulong flags,
        WinDivertAddress* pAddr,
        uint addrLen,
        IntPtr lpOverlapped);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertShutdown", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertShutdown(
        IntPtr handle,
        WinDivert.ShutdownHow how);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertClose", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertClose(IntPtr handle);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertGetParam", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertGetParam(
        IntPtr handle,
        WinDivert.Param param,
        out ulong pValue);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertSetParam", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertSetParam(
        IntPtr handle,
        WinDivert.Param param,
        ulong value);

    [LibraryImport(LibraryName, EntryPoint = "WinDivertHelperParseIPv6Address", StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WinDivertHelperParseIPv6Address(
        string addrStr,
        uint* pAddr);
}

/// <summary>
/// Direct managed wrapper around a native <c>WinDivert.dll</c> handle using source-generated
/// <c>[LibraryImport]</c> calls.
/// </summary>
public sealed class WinDivert : IDisposable
{
    public const short PriorityHighest = 30000;
    public const short PriorityLowest = -30000;
    public const int BatchMax = 255;
    public const int MTUMax = 65575;

    public const ulong QueueLengthDefault = 4096;
    public const ulong QueueLengthMin = 32;
    public const ulong QueueLengthMax = 16384;

    public const ulong QueueTimeDefault = 2000;
    public const ulong QueueTimeMin = 100;
    public const ulong QueueTimeMax = 16000;

    public const ulong QueueSizeDefault = 4194304;
    public const ulong QueueSizeMin = 65535;
    public const ulong QueueSizeMax = 33554432;

    public enum Layer : int
    {
        Network = 0,
        NetworkForward = 1,
        Flow = 2,
        Socket = 3,
        Reflect = 4
    }

    public enum Event : int
    {
        NetworkPacket = 0,
        FlowEstablished = 1,
        FlowDeleted = 2,
        SocketBind = 3,
        SocketConnect = 4,
        SocketListen = 5,
        SocketAccept = 6,
        SocketClose = 7,
        ReflectOpen = 8,
        ReflectClose = 9
    }

    [Flags]
    public enum Flag : ulong
    {
        Sniff = 1,
        Drop = 2,
        RecvOnly = 4,
        ReadOnly = 4,
        SendOnly = 8,
        WriteOnly = 8,
        NoInstall = 16,
        Fragments = 32
    }

    public enum Param : int
    {
        QueueLength = 0,
        QueueTime = 1,
        QueueSize = 2,
        VersionMajor = 3,
        VersionMinor = 4
    }

    public enum ShutdownHow : int
    {
        Recv = 1,
        Send = 2,
        Both = 3
    }

    [Flags]
    public enum ChecksumFlag : ulong
    {
        NoIPv4Checksum = 1,
        NoICMPv4Checksum = 2,
        NoICMPv6Checksum = 4,
        NoTCPChecksum = 8,
        NoUDPChecksum = 16
    }

    private readonly SafeWinDivertHandle _handle;

    public WinDivert(string filter, Layer layer, short priority, Flag flags)
    {
        ArgumentNullException.ThrowIfNull(filter);
        IntPtr raw = WinDivertNative.WinDivertOpen(filter, layer, priority, flags);
        if (raw == IntPtr.Zero || raw == new IntPtr(-1))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new WinDivertException("WinDivertOpen", err);
        }
        _handle = new SafeWinDivertHandle(raw);
    }

    public ulong QueueLength
    {
        get => GetParam(Param.QueueLength);
        set => SetParam(Param.QueueLength, value);
    }

    public ulong QueueTime
    {
        get => GetParam(Param.QueueTime);
        set => SetParam(Param.QueueTime, value);
    }

    public ulong QueueSize
    {
        get => GetParam(Param.QueueSize);
        set => SetParam(Param.QueueSize, value);
    }

    public ulong VersionMajor => GetParam(Param.VersionMajor);
    public ulong VersionMinor => GetParam(Param.VersionMinor);

    private ulong GetParam(Param param)
    {
        bool addedRef = false;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            if (!WinDivertNative.WinDivertGetParam(_handle.DangerousGetHandle(), param, out ulong value))
                throw new WinDivertException("WinDivertGetParam", Marshal.GetLastPInvokeError());
            return value;
        }
        finally
        {
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    private void SetParam(Param param, ulong value)
    {
        bool addedRef = false;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            if (!WinDivertNative.WinDivertSetParam(_handle.DangerousGetHandle(), param, value))
                throw new WinDivertException("WinDivertSetParam", Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    public unsafe (uint RecvLen, uint AddrCount) RecvEx(Span<byte> packet, Span<WinDivertAddress> abuf)
    {
        bool addedRef = false;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            uint addrLen = checked((uint)(abuf.Length * sizeof(WinDivertAddress)));
            fixed (byte* pPacket = packet)
            fixed (WinDivertAddress* pAddr = abuf)
            {
                if (!WinDivertNative.WinDivertRecvEx(
                        _handle.DangerousGetHandle(),
                        packet.IsEmpty ? null : pPacket,
                        (uint)packet.Length,
                        out uint recvLen,
                        flags: 0,
                        abuf.IsEmpty ? null : pAddr,
                        ref addrLen,
                        IntPtr.Zero))
                {
                    throw new WinDivertException("WinDivertRecvEx", Marshal.GetLastPInvokeError());
                }
                return (recvLen, addrLen / (uint)sizeof(WinDivertAddress));
            }
        }
        finally
        {
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    public unsafe uint SendEx(ReadOnlySpan<byte> packet, ReadOnlySpan<WinDivertAddress> addr)
    {
        bool addedRef = false;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            uint addrLen = checked((uint)(addr.Length * sizeof(WinDivertAddress)));
            fixed (byte* pPacket = packet)
            fixed (WinDivertAddress* pAddr = addr)
            {
                if (!WinDivertNative.WinDivertSendEx(
                        _handle.DangerousGetHandle(),
                        packet.IsEmpty ? null : pPacket,
                        (uint)packet.Length,
                        out uint sendLen,
                        flags: 0,
                        addr.IsEmpty ? null : pAddr,
                        addrLen,
                        IntPtr.Zero))
                {
                    throw new WinDivertException("WinDivertSendEx", Marshal.GetLastPInvokeError());
                }
                return sendLen;
            }
        }
        finally
        {
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    public void ShutdownRecv() => Shutdown(ShutdownHow.Recv);
    public void ShutdownSend() => Shutdown(ShutdownHow.Send);
    public void Shutdown() => Shutdown(ShutdownHow.Both);

    private void Shutdown(ShutdownHow how)
    {
        bool addedRef = false;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            if (!WinDivertNative.WinDivertShutdown(_handle.DangerousGetHandle(), how))
                throw new WinDivertException("WinDivertShutdown", Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>16-byte WinDivert host-byte-order IPv6 (or IPv4-mapped IPv6) address.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public unsafe struct IPv6Addr
{
    public fixed uint Raw[4];

    public static IPv6Addr Parse(string addrStr)
    {
        ArgumentNullException.ThrowIfNull(addrStr);
        IPv6Addr result = default;
        if (!WinDivertNative.WinDivertHelperParseIPv6Address(addrStr, result.Raw))
            throw new FormatException($"Invalid IPv6 address: \"{addrStr}\".");
        return result;
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct WinDivertDataNetwork
{
    public uint IfIdx;
    public uint SubIfIdx;
}

[StructLayout(LayoutKind.Sequential)]
public struct WinDivertDataFlow
{
    public ulong EndpointId;
    public ulong ParentEndpointId;
    public uint ProcessId;
    public IPv6Addr LocalAddr;
    public IPv6Addr RemoteAddr;
    public ushort LocalPort;
    public ushort RemotePort;
    public byte Protocol;
}

[StructLayout(LayoutKind.Sequential)]
public struct WinDivertDataSocket
{
    public ulong EndpointId;
    public ulong ParentEndpointId;
    public uint ProcessId;
    public IPv6Addr LocalAddr;
    public IPv6Addr RemoteAddr;
    public ushort LocalPort;
    public ushort RemotePort;
    public byte Protocol;
}

[StructLayout(LayoutKind.Sequential)]
public struct WinDivertDataReflect
{
    public long Timestamp;
    public uint ProcessId;
    public WinDivert.Layer Layer;
    public ulong Flags;
    public short Priority;
}

/// <summary>
/// 80-byte binary-compatible <c>WINDIVERT_ADDRESS</c> structure matching WinDivert 2.2.x ABI
/// on both x64 and ARM64.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 80)]
public struct WinDivertAddress
{
    private const byte FlagSniffed = 0x01;
    private const byte FlagOutbound = 0x02;
    private const byte FlagLoopback = 0x04;
    private const byte FlagImpostor = 0x08;
    private const byte FlagIPv6 = 0x10;
    private const byte FlagIPChecksum = 0x20;
    private const byte FlagTCPChecksum = 0x40;
    private const byte FlagUDPChecksum = 0x80;

    [FieldOffset(0)]
    public long Timestamp;

    [FieldOffset(8)]
    private byte _layer;

    [FieldOffset(9)]
    private byte _event;

    [FieldOffset(10)]
    private byte _flags;

    [FieldOffset(16)]
    public WinDivertDataNetwork Network;

    [FieldOffset(16)]
    public WinDivertDataFlow Flow;

    [FieldOffset(16)]
    public WinDivertDataSocket Socket;

    [FieldOffset(16)]
    public WinDivertDataReflect Reflect;

    public WinDivert.Layer Layer
    {
        readonly get => (WinDivert.Layer)_layer;
        set => _layer = (byte)value;
    }

    public WinDivert.Event Event
    {
        readonly get => (WinDivert.Event)_event;
        set => _event = (byte)value;
    }

    public bool Sniffed
    {
        readonly get => (_flags & FlagSniffed) != 0;
        set => SetFlag(FlagSniffed, value);
    }

    public bool Outbound
    {
        readonly get => (_flags & FlagOutbound) != 0;
        set => SetFlag(FlagOutbound, value);
    }

    public bool Loopback
    {
        readonly get => (_flags & FlagLoopback) != 0;
        set => SetFlag(FlagLoopback, value);
    }

    public bool Impostor
    {
        readonly get => (_flags & FlagImpostor) != 0;
        set => SetFlag(FlagImpostor, value);
    }

    public bool IPv6
    {
        readonly get => (_flags & FlagIPv6) != 0;
        set => SetFlag(FlagIPv6, value);
    }

    public bool IPChecksum
    {
        readonly get => (_flags & FlagIPChecksum) != 0;
        set => SetFlag(FlagIPChecksum, value);
    }

    public bool TCPChecksum
    {
        readonly get => (_flags & FlagTCPChecksum) != 0;
        set => SetFlag(FlagTCPChecksum, value);
    }

    public bool UDPChecksum
    {
        readonly get => (_flags & FlagUDPChecksum) != 0;
        set => SetFlag(FlagUDPChecksum, value);
    }

    private void SetFlag(byte mask, bool value)
    {
        if (value)
            _flags |= mask;
        else
            _flags &= (byte)~mask;
    }
}
