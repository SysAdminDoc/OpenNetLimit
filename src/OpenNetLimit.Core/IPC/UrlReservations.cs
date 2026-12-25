using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Core.IPC;

/// <summary>An address Windows keeps for the accounts in <paramref name="Sddl"/>, like <c>http://+:80/</c>.</summary>
public sealed record UrlReservation(string Url, string Sddl);

/// <summary>
/// The web addresses Windows keeps for certain accounts (<c>netsh http show urlacl</c>). The REST
/// API's listener is Windows' own web server, HTTP.sys, where any program may listen on a loopback
/// address nobody reserved, or on a longer path under one another program has, and get the requests
/// for it. So the service reserves its addresses, and a client looks that they're reserved. Only an
/// administrator can make or change a reservation, and it stays while the service is stopped.
/// </summary>
public static partial class UrlReservations
{
    private const string ServiceOnly = "D:(A;;GX;;;SY)(A;;GX;;;BA)";

    private const uint NoError = 0;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ErrorAlreadyExists = 183;
    private const uint ErrorNoMoreItems = 259;
    private const uint InitializeConfig = 2;
    private const int UrlAclInfo = 2;
    private const int QueryNext = 1;

    /// <summary>
    /// Reserves <paramref name="url"/> for LocalSystem and administrators, unless it's reserved
    /// already. Takes an administrator, or it throws a <see cref="Win32Exception"/>.
    /// </summary>
    public static void Reserve(string url)
    {
        var reservation = new UrlAcl { Url = Marshal.StringToHGlobalUni(url), Sddl = Marshal.StringToHGlobalUni(ServiceOnly) };
        try
        {
            UseHttpApi(() =>
            {
                var result = HttpSetServiceConfiguration(0, UrlAclInfo, ref reservation, Marshal.SizeOf<UrlAcl>(), 0);
                if (result is not (NoError or ErrorAlreadyExists))
                    throw new Win32Exception((int)result);
            });
        }
        finally
        {
            Marshal.FreeHGlobal(reservation.Url);
            Marshal.FreeHGlobal(reservation.Sddl);
        }
    }

    /// <summary>Every reservation on this PC. Any account can read them.</summary>
    public static IReadOnlyList<UrlReservation> Read()
    {
        var reservations = new List<UrlReservation>();
        UseHttpApi(() =>
        {
            for (uint index = 0; ReadAt(index) is { } reservation; index++)
                reservations.Add(reservation);
        });
        return reservations;
    }

    /// <summary>
    /// Whether only LocalSystem and administrators can listen on <paramref name="port"/> through
    /// Windows' web server: the whole port is reserved, and no reservation on it lets anyone else in.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool KeepOthersOff(IEnumerable<UrlReservation> reservations, string scheme, int port)
    {
        bool wholePort = false;
        foreach (var reservation in reservations)
        {
            var match = Address().Match(reservation.Url);
            if (!match.Success || match.Groups["port"].Value != port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || !match.Groups["scheme"].Value.Equals(scheme, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsForTheServiceOnly(reservation.Sddl))
                return false;
            wholePort |= match.Groups["path"].Value == "/";
        }
        return wholePort;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsForTheServiceOnly(string sddl) =>
        new RawSecurityDescriptor(sddl).DiscretionaryAcl is { } entries
        && entries.Cast<GenericAce>().All(entry => entry is CommonAce ace
            && (ace.AceQualifier == AceQualifier.AccessDenied || PipeServerCheck.IsServiceOwner(ace.SecurityIdentifier)));

    // The host can be a name, an address, + or *, and an address can come once more after the port.
    [GeneratedRegex(@"^(?<scheme>https?)://(\[[^\]]+\]|[^:/]+):(?<port>\d+)(:[^/]+)?(?<path>/.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    private static UrlReservation? ReadAt(uint index)
    {
        var query = new UrlAclQuery { Kind = QueryNext, Index = index };
        var size = 1024;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = HttpQueryServiceConfiguration(0, UrlAclInfo, ref query, Marshal.SizeOf<UrlAclQuery>(),
                    buffer, size, out var needed, 0);
                if (result == ErrorNoMoreItems)
                    return null;
                if (result == NoError)
                {
                    var found = Marshal.PtrToStructure<UrlAcl>(buffer);
                    return new UrlReservation(Marshal.PtrToStringUni(found.Url) ?? "", Marshal.PtrToStringUni(found.Sddl) ?? "");
                }
                if (result != ErrorInsufficientBuffer)
                    throw new Win32Exception((int)result);
                size = needed;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        throw new Win32Exception((int)ErrorInsufficientBuffer);
    }

    private static void UseHttpApi(Action use)
    {
        var result = HttpInitialize(new HttpApiVersion { Major = 1 }, InitializeConfig, 0);
        if (result != NoError)
            throw new Win32Exception((int)result);
        try
        {
            use();
        }
        finally
        {
            _ = HttpTerminate(InitializeConfig, 0);
        }
    }

    /// <summary>HTTPAPI_VERSION</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HttpApiVersion
    {
        public ushort Major;
        public ushort Minor;
    }

    /// <summary>HTTP_SERVICE_CONFIG_URLACL_SET</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct UrlAcl
    {
        public nint Url;
        public nint Sddl;
    }

    /// <summary>HTTP_SERVICE_CONFIG_URLACL_QUERY</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct UrlAclQuery
    {
        public int Kind;
        public nint Url;
        public uint Index;
    }

    [DllImport("httpapi.dll")]
    private static extern uint HttpInitialize(HttpApiVersion version, uint flags, nint reserved);

    [DllImport("httpapi.dll")]
    private static extern uint HttpTerminate(uint flags, nint reserved);

    [DllImport("httpapi.dll")]
    private static extern uint HttpSetServiceConfiguration(nint service, int configId, ref UrlAcl config, int size, nint overlapped);

    [DllImport("httpapi.dll")]
    private static extern uint HttpQueryServiceConfiguration(nint service, int configId, ref UrlAclQuery query, int querySize,
        nint output, int outputSize, out int needed, nint overlapped);
}
