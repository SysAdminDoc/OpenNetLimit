using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// Someone's account on this PC: its <c>DOMAIN\name</c>, and the name of its profile folder, which
/// can be another one (<c>Dana.OFFICE</c>). Either can be null when Windows doesn't say.
/// </summary>
public sealed record LocalAccount(string? Name, string? ProfileFolder);

/// <summary>The accounts on this PC, and how <see cref="DiagnoseBundle"/> takes their names out.</summary>
public static class LocalAccounts
{
    private const string ProfileList = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const int NormalAccounts = 2;

    /// <summary>Asking Windows for a domain account's name can wait on a domain that can't be reached.</summary>
    private static readonly TimeSpan NameLookup = TimeSpan.FromSeconds(5);

    /// <summary>Every account made on this PC, and everyone else with a profile here, like a domain account.</summary>
    [SupportedOSPlatform("windows")]
    internal static async Task<IReadOnlyList<LocalAccount>> ReadAsync(CancellationToken ct)
    {
        var accounts = AccountNames().Select(name => new LocalAccount($"{Environment.MachineName}\\{name}", null)).ToList();
        var profiles = Profiles();
        accounts.AddRange(profiles.Select(profile => new LocalAccount(null, profile.Folder)));

        // The folders are known already, so a name that takes too long isn't waited for.
        var names = new List<string>();
        var lookup = Task.Run(() =>
        {
            foreach (var (sid, _) in profiles)
            {
                if (NameOf(sid) is { } name)
                    lock (names) names.Add(name);
            }
        }, ct);
        await Task.WhenAny(lookup, Task.Delay(NameLookup, ct));
        ct.ThrowIfCancellationRequested();
        lock (names)
            accounts.AddRange(names.Select(name => new LocalAccount(name, null)));
        return accounts;
    }

    /// <summary>
    /// Finds the accounts' names in text, in JSON too: a <c>DOMAIN\name</c>, or a name that's a
    /// folder in a path. Null when there's nobody to look for. A bare word is left alone, since an
    /// account can be called "service" or "user".
    /// </summary>
    internal static Regex? Pattern(IReadOnlyList<LocalAccount> accounts)
    {
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "[REDACTED-PC]" };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            if (account.ProfileFolder is { } folder)
                names.Add(folder);
            if (account.Name?.Split('\\', 2) is [var domain, var name])
            {
                domains.Add(domain);
                names.Add(name);
            }
        }
        // "\n" in JSON is a line break, not an account called n.
        names.RemoveWhere(name => name.Length < 2);
        if (names.Count == 0)
            return null;
        return new Regex($@"(?:(?<![\w.-])({AnyOf(domains)})[\\/]+|(?<=[\\/]))(?:{AnyOf(names)})(?!\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // JSON writes a letter like é as \u00E9. The longest goes first, so Dana.OFFICE isn't cut to Dana.
        static string AnyOf(IEnumerable<string> words) => string.Join('|', words
            .SelectMany(word => new[] { word, JsonEncodedText.Encode(word).ToString() })
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(word => word.Length)
            .Select(Regex.Escape));
    }

    [SupportedOSPlatform("windows")]
    private static List<(SecurityIdentifier Sid, string Folder)> Profiles()
    {
        using var list = Registry.LocalMachine.OpenSubKey(ProfileList)
            ?? throw new InvalidOperationException("Windows' ProfileList registry key is missing.");
        var profiles = new List<(SecurityIdentifier, string)>();
        foreach (var name in list.GetSubKeyNames())
        {
            // People, from this PC, a domain (S-1-5-21) or a work account (S-1-12-1). The rest are Windows' own.
            if (!name.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !name.StartsWith("S-1-12-1-", StringComparison.Ordinal))
                continue;
            using var profile = list.OpenSubKey(name);
            // Windows adds .bak to the key of a profile it couldn't load.
            if (profile?.GetValue("ProfileImagePath") is string path && Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } folder)
                profiles.Add((new SecurityIdentifier(name.Replace(".bak", "", StringComparison.OrdinalIgnoreCase)), folder));
        }
        return profiles;
    }

    [SupportedOSPlatform("windows")]
    private static string? NameOf(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            // A removed account, or a domain that didn't answer. Its folder still says who it was.
            return null;
        }
    }

    private static List<string> AccountNames()
    {
        var result = NetUserEnum(null, 0, NormalAccounts, out var buffer, -1, out var read, out _, IntPtr.Zero);
        try
        {
            if (result != 0)
                throw new Win32Exception(result);
            return Enumerable.Range(0, read)
                .Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)) ?? "")
                .ToList();
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                NetApiBufferFree(buffer);
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserEnum(string? server, int level, int filter, out IntPtr buffer, int maxLength,
        out int read, out int total, IntPtr resume);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
