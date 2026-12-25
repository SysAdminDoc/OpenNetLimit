using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Core.IPC;

/// <summary>
/// Whether the port a client just connected to is the service's REST API. While the service is
/// stopped any program can listen there, and a client that doesn't look sends it the API key.
/// <para>
/// The service listens through Windows' own web server, HTTP.sys, so Windows gives the System
/// process (4) as the owner of its connections and never the service's. Any other owner is another
/// program. HTTP.sys takes loopback listeners from any program too, unless the address is reserved,
/// so the address also has to be one that Windows keeps for LocalSystem and administrators. Those
/// are the two <see cref="PipeServerCheck"/> trusts, and only an administrator can change a
/// reservation. A process id is never what the service is known by, since ids get reused. Any but
/// 4 only goes in the message.
/// </para>
/// </summary>
public static partial class RestServerCheck
{
    private const uint HttpSysProcessId = 4;
    private const string ServiceProgram = "OpenNetLimit.Service";

    /// <summary>
    /// Throws <see cref="NotTheServiceException"/> unless the connection leads to the service. Call
    /// it right after connecting, before anything is sent.
    /// </summary>
    /// <param name="ownerOf">Which process holds the other end, Windows' own answer when null. Tests pass their own.</param>
    /// <param name="reservations">The addresses Windows keeps for certain accounts, read when null. Tests pass their own.</param>
    public static void RequireTheService(Socket connection, string scheme,
        Func<Socket, uint?>? ownerOf = null, Func<IReadOnlyList<UrlReservation>>? reservations = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The OpenNetLimit service runs on Windows only.");

        var port = ((IPEndPoint)connection.RemoteEndPoint!).Port;
        var owner = (ownerOf ?? OwnerOf)(connection);
        if (owner != HttpSysProcessId)
        {
            var (name, processId) = PipeServerCheck.ProgramWith(owner);
            throw NotTheServiceException.OnPort(port, name, processId);
        }
        if (UrlReservations.KeepOthersOff((reservations ?? UrlReservations.Read)(), scheme, port))
            return;
        throw HttpSysProgram(port) is var (program, id)
            ? NotTheServiceException.OnPort(port, program, id)
            : NotTheServiceException.NotReserved(port);
    }

    /// <summary>
    /// The process that holds the other end of a connection to this PC, from Windows' table of TCP
    /// connections, or null when it isn't there.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static uint? OwnerOf(Socket connection)
    {
        // Their local end is this socket's remote one, and the other way around.
        var theirs = Unmapped(connection.RemoteEndPoint!);
        var ours = Unmapped(connection.LocalEndPoint!);
        bool v6 = theirs.AddressFamily == AddressFamily.InterNetworkV6;
        // MIB_TCPROW_OWNER_PID, and MIB_TCP6ROW_OWNER_PID with the scope ids between.
        var (rowSize, addressSize, local, localPort, remote, remotePort, owner) =
            v6 ? (56, 16, 0, 20, 24, 44, 52) : (24, 4, 4, 8, 12, 16, 20);

        var table = ReadTable(v6 ? AfInet6 : AfInet);
        var count = BinaryPrimitives.ReadInt32LittleEndian(table);
        for (var i = 0; i < count; i++)
        {
            var row = table.AsSpan(4 + i * rowSize, rowSize);
            if (Port(row[localPort..]) == theirs.Port && Port(row[remotePort..]) == ours.Port
                && row.Slice(local, addressSize).SequenceEqual(theirs.Address.GetAddressBytes())
                && row.Slice(remote, addressSize).SequenceEqual(ours.Address.GetAddressBytes()))
                return BinaryPrimitives.ReadUInt32LittleEndian(row[owner..]);
        }
        return null;
    }

    private static IPEndPoint Unmapped(EndPoint end)
    {
        var ip = (IPEndPoint)end;
        return ip.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ip.Address.MapToIPv4(), ip.Port) : ip;
    }

    /// <summary>Ports sit in network byte order in the low two bytes of the DWORD.</summary>
    private static int Port(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value);

    /// <summary>The table can grow between the size query and the read, so retry a few times.</summary>
    private static byte[] ReadTable(int family)
    {
        var buffer = new byte[16 * 1024];
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var size = buffer.Length;
            var result = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidAll, 0);
            if (result == NoError)
                return buffer;
            if (result != ErrorInsufficientBuffer)
                throw new InvalidOperationException($"Reading the connection table failed (Windows error {result}).");
            buffer = new byte[size + 1024];
        }
        throw new InvalidOperationException("The connection table kept growing while it was being read.");
    }

    /// <summary>
    /// The program besides the service that listens on the port through HTTP.sys, for the message
    /// alone, or null when there's none or Windows won't say.
    /// </summary>
    private static (string Name, uint? ProcessId)? HttpSysProgram(int port)
    {
        try
        {
            using var netsh = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "netsh.exe"), "http show servicestate view=requestq")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            return ProgramOnPort(netsh.StandardOutput.ReadToEnd(), port);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Finds the program in netsh's list, one block for each listener, from the first line that
    /// isn't indented to the next. The labels are in Windows' language, so only the addresses, the
    /// process id and the program's path are looked at.
    /// </summary>
    internal static (string Name, uint? ProcessId)? ProgramOnPort(string serviceState, int port)
    {
        foreach (var block in ListenerStart().Split(serviceState))
        {
            if (!Regex.IsMatch(block, $@"^\s+https?://[^\s/]*:{port}[:/]", RegexOptions.IgnoreCase | RegexOptions.Multiline))
                continue;
            foreach (Match program in ProgramLine().Matches(block))
            {
                var name = Path.GetFileNameWithoutExtension(program.Groups["path"].Value.Trim());
                if (!name.Equals(ServiceProgram, StringComparison.OrdinalIgnoreCase)
                    && uint.TryParse(program.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    return (name, id);
            }
        }
        return null;
    }

    [GeneratedRegex(@"^(?=\S)", RegexOptions.Multiline)]
    private static partial Regex ListenerStart();

    [GeneratedRegex(@"^\s+[^\d\r\n]*(?<id>\d+)\D[^\r\n]*?(?<path>[A-Za-z]:\\[^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex ProgramLine();

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const uint NoError = 0;
    private const uint ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(byte[] table, ref int size, bool sort, int addressFamily, int tableClass, uint reserved);
}
