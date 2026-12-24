using OpenNetLimit.Service.API;

namespace OpenNetLimit.Service.Security;

/// <summary>
/// Saves or removes the VirusTotal key for <c>onl virustotal-key</c>, in the protected store the
/// REST API's key is in, and puts the change in use right away.
/// </summary>
public sealed class VirusTotalKeySettings
{
    private readonly VirusTotalOptions _options;
    private readonly Action<string> _saveKey;
    private readonly Action _deleteKey;
    private readonly object _lock = new();

    public VirusTotalKeySettings(VirusTotalOptions options)
        : this(options, ProtectedKeyStore.SaveVirusTotalKey, ProtectedKeyStore.DeleteVirusTotalKey)
    {
    }

    /// <param name="saveKey">Saves a key for the next start. Tests keep it in memory.</param>
    /// <param name="deleteKey">Removes the saved key, doing nothing when there's none.</param>
    internal VirusTotalKeySettings(VirusTotalOptions options, Action<string> saveKey, Action deleteKey)
    {
        _options = options;
        _saveKey = saveKey;
        _deleteKey = deleteKey;
    }

    /// <summary>
    /// Saves <paramref name="key"/> and uses it from now on. Returns what to tell the user, or
    /// throws <see cref="ArgumentException"/> for a key it won't take and
    /// <see cref="InvalidOperationException"/> when it couldn't be saved, leaving the key in use as it was.
    /// </summary>
    public string Set(string? key)
    {
        key = key?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new ArgumentException("give a key");
        if (!ApiKeySettings.FitsInAHeader(key))
            throw new ArgumentException(ApiKeySettings.DoesntFitInAHeader);

        lock (_lock)
        {
            _saveKey(key);
            _options.UseSavedKey(key);
        }

        var message = _options.Enabled
            ? "Saved the VirusTotal key. Lookups use it from now on, and after restarts too."
            : "Saved the VirusTotal key. Lookups are turned off (OPENNETLIMIT_VIRUSTOTAL_DISABLED), so the key is used once they're back on.";
        if (_options.EnvironmentApiKey is not null)
            message += " OPENNETLIMIT_VIRUSTOTAL_API_KEY is still in the service's environment, where every account on this PC "
                + "can read it. The service ignores it now, so remove it.";
        return message;
    }

    /// <summary>
    /// Removes the saved key and goes back to the one in the service's environment, or none, as
    /// the next start would. Returns what to tell the user.
    /// </summary>
    public string Clear()
    {
        lock (_lock)
        {
            _deleteKey();
            _options.ForgetSavedKey();
        }

        return _options.KeyFromEnvironment
            ? "Removed the saved VirusTotal key. The service uses OPENNETLIMIT_VIRUSTOTAL_API_KEY from its environment again, "
                + "where every account on this PC can read it."
            : "Removed the saved VirusTotal key. Lookups are off from now on, until a key is set again.";
    }
}
