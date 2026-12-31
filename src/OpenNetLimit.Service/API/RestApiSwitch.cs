namespace OpenNetLimit.Service.API;

/// <summary>
/// Whether the REST API listens, for <c>onl api on|off</c> and Settings. The API runs on HTTP.sys
/// inside a service with full control of the PC, so it can be turned off for anyone who only uses
/// the app and <c>onl</c>, which go over the local pipe. Off is saved, so it stays off after a
/// restart, and OPENNETLIMIT_API_DISABLED keeps it off whatever's saved.
/// </summary>
public sealed class RestApiSwitch
{
    private readonly string _offMarker;
    private readonly object _lock = new();
    private bool _savedOff;

    /// <summary>Cancelled once the API is turned off; a new one each time it's turned on.</summary>
    private CancellationTokenSource _whileOn = new();

    /// <summary>Done while it's on; a new one waits each time it's turned off.</summary>
    private TaskCompletionSource _turnedOn = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="offMarker">The file that says it was turned off, in the service's data folder.</param>
    /// <param name="offByEnvironment">OPENNETLIMIT_API_DISABLED is set.</param>
    public RestApiSwitch(string offMarker, bool offByEnvironment)
    {
        _offMarker = offMarker;
        OffByEnvironment = offByEnvironment;
        _savedOff = File.Exists(offMarker);
        if (On)
            _turnedOn.SetResult();
        else
            _whileOn.Cancel();
    }

    /// <summary>OPENNETLIMIT_API_DISABLED is set, so it's off whatever was saved.</summary>
    public bool OffByEnvironment { get; }

    public bool On
    {
        get
        {
            lock (_lock)
                return !OffByEnvironment && !_savedOff;
        }
    }

    /// <summary>Cancelled once the API is turned off.</summary>
    public CancellationToken WhileOn
    {
        get
        {
            lock (_lock)
                return _whileOn.Token;
        }
    }

    /// <summary>Done once the API is on, right away when it already is.</summary>
    public Task WhenOnAsync(CancellationToken cancellationToken)
    {
        Task turnedOn;
        lock (_lock)
            turnedOn = _turnedOn.Task;
        return turnedOn.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Turns the API on or off from now on, and after restarts. Returns what to tell the user, or
    /// throws <see cref="InvalidOperationException"/> when that couldn't be saved, leaving it as it was.
    /// </summary>
    public string Set(bool on)
    {
        lock (_lock)
        {
            bool wasOn = !OffByEnvironment && !_savedOff;
            try
            {
                if (on && File.Exists(_offMarker))
                {
                    File.SetAttributes(_offMarker, FileAttributes.Normal);
                    File.Delete(_offMarker);
                }
                else if (!on)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_offMarker)!);
                    File.WriteAllText(_offMarker, DateTime.UtcNow.ToString("O"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"couldn't save that: {ex.Message}", ex);
            }
            _savedOff = !on;
            bool isOn = !OffByEnvironment && on;
            if (isOn && !wasOn)
            {
                _whileOn.Dispose();
                _whileOn = new CancellationTokenSource();
                _turnedOn.TrySetResult();
            }
            else if (!isOn && wasOn)
            {
                _whileOn.Cancel();
                _turnedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if (OffByEnvironment)
            return on
                ? "Saved. The REST API still stays off while OPENNETLIMIT_API_DISABLED is in the service's environment."
                : "The REST API is off, and stays off once OPENNETLIMIT_API_DISABLED is gone.";
        return on
            ? "The REST API is on."
            : "The REST API is off, and stays off after restarts. The app and onl go on over the local pipe.";
    }
}
