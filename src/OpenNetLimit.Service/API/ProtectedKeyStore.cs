using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service.API;

/// <summary>
/// Keeps the REST API's key and the VirusTotal one in the Credential Manager of the account the
/// service runs as (LocalSystem), where only that account can read them.
/// </summary>
public static class ProtectedKeyStore
{
    private const string CredentialTarget = "OpenNetLimit/ApiKey";
    private const string VirusTotalTarget = "OpenNetLimit/VirusTotalApiKey";
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;

    private static readonly string LegacyKeyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OpenNetLimit", "apikey.protected");

    public static string? LoadKey()
    {
        var key = LoadFromCredentialManager();
        if (key is not null)
            return key;

        key = LoadFromDpapiLegacy(LegacyKeyFilePath, DataFolderAccess.IsTrustedFile);
        if (key is not null)
        {
            try
            {
                SaveToCredentialManager(key);
                File.Delete(LegacyKeyFilePath);
            }
            catch { }
        }

        return key;
    }

    public static string? LoadVirusTotalKey() => LoadFromCredentialManager(VirusTotalTarget);

    public static void SaveVirusTotalKey(string apiKey) => SaveToCredentialManager(VirusTotalTarget, apiKey);

    /// <summary>Removes the saved VirusTotal key. One that isn't there is already removed.</summary>
    public static void DeleteVirusTotalKey() => DeleteFromCredentialManager(VirusTotalTarget);

    /// <summary>Saves the REST API's key.</summary>
    public static void SaveKey(string apiKey)
    {
        SaveToCredentialManager(CredentialTarget, apiKey);
    }

    /// <summary>
    /// Removes the saved key, and the older DPAPI file too, which <see cref="LoadKey"/> would
    /// otherwise bring back at the next start. A key that isn't there is already removed.
    /// </summary>
    public static void DeleteKey()
    {
        DeleteFromCredentialManager(CredentialTarget);
        if (File.Exists(LegacyKeyFilePath))
            File.Delete(LegacyKeyFilePath);
    }

    private static string? LoadFromCredentialManager() => LoadFromCredentialManager(CredentialTarget);

    /// <summary>Tests read, save and delete a target of their own, never the service's.</summary>
    internal static string? LoadFromCredentialManager(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var credPtr))
            return null;

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
            if (cred.CredentialBlobSize <= 0 || cred.CredentialBlob == IntPtr.Zero)
                return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void SaveToCredentialManager(string apiKey) => SaveToCredentialManager(CredentialTarget, apiKey);

    internal static void SaveToCredentialManager(string target, string apiKey)
    {
        var bytes = Encoding.UTF8.GetBytes(apiKey);
        var cred = new CREDENTIAL
        {
            Type = CRED_TYPE_GENERIC,
            TargetName = target,
            CredentialBlobSize = bytes.Length,
            CredentialBlob = Marshal.AllocHGlobal(bytes.Length),
            Persist = CRED_PERSIST_LOCAL_MACHINE,
            UserName = "OpenNetLimit"
        };

        try
        {
            Marshal.Copy(bytes, 0, cred.CredentialBlob, bytes.Length);
            if (!CredWrite(ref cred, 0))
                throw new InvalidOperationException($"CredWrite failed: {Marshal.GetLastPInvokeError()}");
        }
        finally
        {
            Marshal.FreeHGlobal(cred.CredentialBlob);
        }
    }

    internal static void DeleteFromCredentialManager(string target)
    {
        if (CredDelete(target, CRED_TYPE_GENERIC, 0))
            return;
        var error = Marshal.GetLastPInvokeError();
        if (error != ERROR_NOT_FOUND)
            throw new InvalidOperationException($"CredDelete failed: {error}");
    }

    /// <summary>
    /// Any account on this PC can protect data with its machine-wide DPAPI key, so decrypting it
    /// proves nothing about who saved it. Only the file's owner does.
    /// </summary>
    internal static string? LoadFromDpapiLegacy(string path, Func<string, bool> hasTrustedOwner)
    {
        if (!File.Exists(path) || !hasTrustedOwner(path))
            return null;

        try
        {
            var encrypted = File.ReadAllBytes(path);
            var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch
        {
            return null;
        }
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWrite(ref CREDENTIAL credential, int flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }
}
