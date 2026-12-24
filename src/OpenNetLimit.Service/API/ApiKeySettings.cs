namespace OpenNetLimit.Service.API;

/// <summary>
/// Saves or removes the REST API key for <c>onl api-key</c>, in the service's own protected
/// store, and puts the change in use right away. Every answer says what took effect now and
/// what waits for the next start.
/// </summary>
public sealed class ApiKeySettings
{
    /// <summary>
    /// The shortest key it takes. Another PC gets 10 tries a minute and this PC's programs 50 a
    /// second between them, so length is what keeps a key from being guessed.
    /// </summary>
    internal const int MinimumLength = 16;

    private readonly RestApiOptions _options;
    private readonly Action<string> _saveKey;
    private readonly Action _deleteKey;
    private readonly object _lock = new();

    public ApiKeySettings(RestApiOptions options)
        : this(options, ProtectedKeyStore.SaveKey, ProtectedKeyStore.DeleteKey)
    {
    }

    /// <param name="saveKey">Saves a key for the next start. Tests keep it in memory.</param>
    /// <param name="deleteKey">Removes the saved key, doing nothing when there's none.</param>
    internal ApiKeySettings(RestApiOptions options, Action<string> saveKey, Action deleteKey)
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
        if (Problem(key) is { } problem)
            throw new ArgumentException(problem);

        lock (_lock)
        {
            _saveKey(key!);
            _options.UseSavedKey(key!);
        }

        var message = _options.Enabled
            ? "Saved the API key. The REST API takes it from now on, and after restarts too."
            : "Saved the API key. The REST API is turned off (OPENNETLIMIT_API_DISABLED), so the key is used once it's back on.";
        if (_options.Enabled && _options.RemoteRequested && !_options.RemoteEnabled)
            message += " Remote access turns on at the next service start (Restart-Service OpenNetLimit).";
        if (_options.EnvironmentApiKey is not null)
            message += " OPENNETLIMIT_API_KEY is still in the service's Environment value, where every local user can read it. "
                + "The service ignores it now, so remove it.";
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

        if (_options.KeyFromEnvironment)
            return "Removed the saved API key. The service uses OPENNETLIMIT_API_KEY from its Environment value again, "
                + "where every local user can read it.";

        var message = "Removed the saved API key. The REST API refuses changes from now on, until a key is set again. "
            + "An administrator prompt can still make them over the named pipe.";
        if (_options.RemoteEnabled)
            message += " Remote requests are refused now, and remote access turns off at the next service start.";
        return message;
    }

    /// <summary>Why a key won't do, or null when it will.</summary>
    internal static string? Problem(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return "give a key";
        if (key.Length < MinimumLength)
            return $"the key needs at least {MinimumLength} characters";
        return FitsInAHeader(key) ? null : DoesntFitInAHeader;
    }

    internal const string DoesntFitInAHeader = "the key can hold letters, digits and symbols, with no spaces";

    /// <summary>A key travels in a header, which carries plain printable characters and no spaces.</summary>
    internal static bool FitsInAHeader(string key)
    {
        foreach (var ch in key)
        {
            if (ch is < '!' or > '~')
                return false;
        }
        return true;
    }
}
