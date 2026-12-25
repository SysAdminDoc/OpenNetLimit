using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.UI.Services;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error
}

public sealed class PipeClient : IDisposable
{
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly string _pipeName;
    private readonly Func<SecurityIdentifier, bool>? _trusts;

    public PipeClient() : this(IpcProtocol.PipeName)
    {
    }

    /// <summary>A client of another pipe than the service's. Tests stand in for the service with one.</summary>
    /// <param name="trusts">Which owners of the pipe count as the service, the real rule when null.</param>
    internal PipeClient(string pipeName, Func<SecurityIdentifier, bool>? trusts = null)
    {
        _pipeName = pipeName;
        _trusts = trusts;
    }

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string? LastError { get; private set; }

    /// <summary>Set when the last attempt found another program holding the service's pipe name, and sent it nothing.</summary>
    public NotTheServiceException? Impostor { get; private set; }

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        State = ConnectionState.Connecting;
        LastError = null;
        Impostor = null;

        try
        {
            Disconnect();

            // Asynchronous, so a read that waits too long for its reply can be cancelled.
            // Identification lets the service see who's asking without being able to act as
            // this user, which a program holding the pipe name in its place could otherwise do.
            _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await _pipe.ConnectAsync(2000, ct);
            PipeServerCheck.RequireTheService(_pipe, _trusts);

            _reader = new StreamReader(_pipe, Encoding.UTF8);
            _writer = new StreamWriter(_pipe, Encoding.UTF8) { AutoFlush = true };

            State = ConnectionState.Connected;
            return true;
        }
        catch (TimeoutException)
        {
            LastError = "Service not running";
            State = ConnectionState.Disconnected;
            return false;
        }
        catch (NotTheServiceException ex)
        {
            Disconnect();
            Impostor = ex;
            LastError = ex.Message;
            State = ConnectionState.Error;
            return false;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = ConnectionState.Error;
            return false;
        }
    }

    /// <summary>How long a reply may take before the service counts as gone.</summary>
    internal static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Pausing unloads the driver and resuming loads it, an import or restore writes every rule, and stats read the database.</summary>
    internal static readonly TimeSpan SlowReplyTimeout = TimeSpan.FromSeconds(30);

    internal static TimeSpan ReplyTimeoutFor(string command)
    {
        var verb = command.Split(' ', 2)[0];
        return verb is "PAUSE" or "RESUME" or "IMPORT_RULES" or "SET_AUTO_PAUSE" or "RESTORE" || verb.StartsWith("STATS_", StringComparison.Ordinal)
            ? SlowReplyTimeout
            : DefaultReplyTimeout;
    }

    /// <summary>
    /// Sends one command and returns its one-line reply, or null when the service is gone. A
    /// service that doesn't answer within <paramref name="replyTimeout"/> (see
    /// <see cref="ReplyTimeoutFor"/>) counts as gone too: the pipe closes, and the caller reconnects.
    /// </summary>
    public async Task<string?> SendCommandAsync(string command, TimeSpan? replyTimeout = null)
    {
        await _sendLock.WaitAsync();
        try
        {
            StreamWriter? writer;
            StreamReader? reader;

            lock (_lock)
            {
                if (_pipe is null || !_pipe.IsConnected || _writer is null || _reader is null)
                {
                    State = ConnectionState.Disconnected;
                    return null;
                }

                // Capture references under lock to prevent Disconnect() from
                // nulling them between check and use
                writer = _writer;
                reader = _reader;
            }

            using var timeout = new CancellationTokenSource(replyTimeout ?? ReplyTimeoutFor(command));
            await writer.WriteLineAsync(command.AsMemory(), timeout.Token);
            var response = await reader.ReadLineAsync(timeout.Token);
            return response;
        }
        catch (Exception ex)
        {
            // A reply that never came leaves half a line in the reader, so the pipe can't be reused.
            System.Diagnostics.Trace.TraceWarning(ex is OperationCanceledException
                ? $"The service didn't answer {command.Split(' ', 2)[0]} in time; reconnecting."
                : $"Pipe command {command.Split(' ', 2)[0]} failed: {ex.Message}");
            State = ConnectionState.Disconnected;
            Disconnect();
            return null;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            try { _writer?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _writer = null;
            _reader = null;
            _pipe = null;
        }
        State = ConnectionState.Disconnected;
    }

    public void Dispose() => Disconnect();
}
