using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service.IPC;

public class PipeServer
{
    internal const int MaxRequestLineLength = 65536;

    /// <summary>The longest request from a client whose process is elevated. The app checks a backup against it before restoring.</summary>
    internal const int MaxElevatedRequestLineLength = IpcProtocol.MaxElevatedRequestLength;

    /// <summary>The most clients turned away at once. Past it a connection is just closed.</summary>
    private const int MaxRefusing = 16;

    /// <summary>How long a turned-away client has to send its request before it's closed without an answer.</summary>
    private static readonly TimeSpan RefusalDeadline = TimeSpan.FromSeconds(2);

    private readonly ITrafficMonitor _trafficMonitor;
    private readonly IRuleEngine _ruleEngine;
    private readonly BandwidthAlertTracker _alertTracker;
    private readonly ControlPlaneState _controlPlane;
    private readonly IProcessVerifier _processVerifier;
    private readonly IGeoIpResolver _geoIpResolver;
    private readonly PluginManager _pluginManager;
    private readonly ILogger<PipeServer> _logger;
    private int _clients;
    private int _nonAdminClients;
    private int _refusing;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    public PipeServer(
        ITrafficMonitor trafficMonitor,
        IRuleEngine ruleEngine,
        BandwidthAlertTracker alertTracker,
        ControlPlaneState controlPlane,
        IProcessVerifier processVerifier,
        IGeoIpResolver geoIpResolver,
        PluginManager pluginManager,
        ILogger<PipeServer> logger)
    {
        _trafficMonitor = trafficMonitor;
        _ruleEngine = ruleEngine;
        _alertTracker = alertTracker;
        _controlPlane = controlPlane;
        _processVerifier = processVerifier;
        _geoIpResolver = geoIpResolver;
        _pluginManager = pluginManager;
        _logger = logger;
    }

    /// <summary>Tests serve on a pipe of their own so they never meet an installed service.</summary>
    internal string PipeName { get; init; } = IpcProtocol.PipeName;

    /// <summary>The most clients served at once. One more is answered "busy" and closed.</summary>
    internal int MaxClients { get; init; } = 64;

    /// <summary>
    /// The most clients without admin rights served at once, so the rest of
    /// <see cref="MaxClients"/> stays free for an elevated UI or CLI.
    /// </summary>
    internal int MaxNonAdminClients { get; init; } = 48;

    /// <summary>How long a new client has to send its first request before it's closed.</summary>
    internal TimeSpan FirstLineDeadline { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait between tries for the pipe's name while another program holds it.</summary>
    internal TimeSpan NameTakenRetry { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Told why nothing can connect when another program holds the pipe's name, and null once the
    /// name is this service's.
    /// </summary>
    internal Action<string?>? NameTakenChanged { get; set; }

    /// <summary>
    /// Serves clients until <paramref name="ct"/> is cancelled. An instance always listens: the
    /// next one opens as soon as a client connects, whether or not there's room to serve it.
    /// Waiting for a free slot first meant 64 idle connections from any local user left nothing
    /// to connect to, so the UI couldn't even learn the engine was up.
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        var pipe = await ClaimNameAsync(ct);
        while (pipe is not null)
        {
            bool connected = true;
            try
            {
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                break;
            }
            catch (IOException ex)
            {
                // A client that hung up as it connected. The next instance listens as usual.
                connected = false;
                _logger.LogDebug(ex, "IPC client left while connecting");
            }
            catch
            {
                pipe.Dispose();
                throw;
            }

            // Opened before this one can close. With no instance open for a moment, any program
            // could take the name, and one that hangs up as it connects can cause that moment.
            NamedPipeServerStream? next;
            try
            {
                next = await OpenNextAsync(ct);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
            if (connected)
                Serve(pipe, ct);
            else
                pipe.Dispose();
            pipe = next;
        }
    }

    /// <summary>
    /// Opens the first instance, which makes the name this service's. Another program that holds
    /// the name keeps every client away, so it's said once and tried again until the name is free.
    /// Null when <paramref name="ct"/> is cancelled first.
    /// </summary>
    private async Task<NamedPipeServerStream?> ClaimNameAsync(CancellationToken ct)
    {
        bool taken = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pipe = CreateSecurePipe(PipeName, firstInstance: true);
                if (taken)
                {
                    _logger.LogInformation("The pipe name {PipeName} is free again, so the app and onl can connect", PipeName);
                    NameTakenChanged?.Invoke(null);
                }
                return pipe;
            }
            catch (Exception ex) when (IsNameTaken(ex))
            {
                if (!taken)
                {
                    taken = true;
                    var reason = $"Another program, or another copy of this service, already uses the pipe name {PipeName}, "
                        + "so the app and onl can't connect to this one. Close it. This service tries again every "
                        + $"{NameTakenRetry.TotalSeconds:0.#} seconds.";
                    _logger.LogError("{Reason}", reason);
                    NameTakenChanged?.Invoke(reason);
                }
            }
            try { await Task.Delay(NameTakenRetry, ct); }
            catch (OperationCanceledException) { break; }
        }
        return null;
    }

    /// <summary>
    /// What Windows answers when the first instance of a pipe isn't the first: access denied, or
    /// all instances busy when the other program allows no more than it has open.
    /// </summary>
    private static bool IsNameTaken(Exception ex)
    {
        const int ErrorPipeBusy = unchecked((int)0x800700E7);
        return ex is UnauthorizedAccessException || ex is IOException { HResult: ErrorPipeBusy };
    }

    /// <summary>
    /// Opens one more instance. One that won't open (out of resources for a moment) is tried again.
    /// Null when <paramref name="ct"/> is cancelled first.
    /// </summary>
    private async Task<NamedPipeServerStream?> OpenNextAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                return CreateSecurePipe(PipeName, firstInstance: false);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Couldn't open another IPC pipe instance, trying again");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
            catch (OperationCanceledException) { break; }
        }
        return null;
    }

    /// <summary>Answers a client that just connected on a task of its own, or turns it away when there's no room.</summary>
    private void Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        if (!IsFromThisPc(pipe))
        {
            _logger.LogWarning("Closed an IPC connection from another PC");
            pipe.Dispose();
            return;
        }

        if (Interlocked.Increment(ref _clients) > MaxClients)
        {
            Interlocked.Decrement(ref _clients);
            Refuse(pipe, ct);
            return;
        }
        // Who a client is shows only after its first line, so one reconnecting in a loop
        // without ever sending one held every slot, the ones kept for administrators too.
        // Its process says up front whether it's elevated.
        bool countedNonAdmin = !ClientIsElevated(pipe);
        if (countedNonAdmin && Interlocked.Increment(ref _nonAdminClients) > MaxNonAdminClients)
        {
            Interlocked.Decrement(ref _nonAdminClients);
            Interlocked.Decrement(ref _clients);
            Refuse(pipe, ct);
            return;
        }
        _ = Task.Run(() => HandleClient(pipe, countedNonAdmin, ct), CancellationToken.None);
    }

    /// <summary>
    /// Answers "busy" to a client past the cap, after its request so it reads the answer, then
    /// closes. One that sends nothing in time is closed unanswered, and once
    /// <see cref="MaxRefusing"/> are being turned away the rest are closed at once.
    /// </summary>
    private void Refuse(NamedPipeServerStream pipe, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _refusing) > MaxRefusing)
        {
            Interlocked.Decrement(ref _refusing);
            pipe.Dispose();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using (pipe)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(RefusalDeadline);
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    using var writer = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
                    var (line, tooLong) = await ReadLineBoundedAsync(reader, MaxRequestLineLength, deadline.Token);
                    if (line is not null || tooLong)
                        await writer.WriteLineAsync(ErrorResponse("busy: too many clients, try again shortly").AsMemory(), deadline.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // It hung up, or sent nothing in time.
            }
            finally
            {
                Interlocked.Decrement(ref _refusing);
            }
        }, CancellationToken.None);
    }

    internal static NamedPipeServerStream CreateSecurePipe(bool firstInstance = false) =>
        CreateSecurePipe(IpcProtocol.PipeName, firstInstance);

    internal static NamedPipeServerStream CreateSecurePipe(string pipeName, bool firstInstance)
    {
        var options = PipeOptions.Asynchronous;
        if (firstInstance)
            options |= PipeOptions.FirstPipeInstance;

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            options,
            inBufferSize: 4096,
            outBufferSize: 4096,
            BuildPipeSecurity());
    }

    /// <summary>
    /// Whether the client runs on this PC. Windows also offers a pipe to other PCs over file
    /// sharing, so anyone with an account here could read which apps are running and where they
    /// connect. Turning away network logons in the pipe's rights would stop onl over SSH as well,
    /// which runs here, so the check is on where the connection comes from.
    /// </summary>
    private static bool IsFromThisPc(NamedPipeServerStream pipe)
    {
        const int ErrorPipeLocal = 229;
        var name = new char[256];
        return !GetNamedPipeClientComputerName(pipe.SafePipeHandle, name, (uint)(name.Length * sizeof(char)))
            && Marshal.GetLastPInvokeError() == ErrorPipeLocal;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetNamedPipeClientComputerNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientComputerName(SafePipeHandle pipe, [Out] char[] name, uint bytes);

    internal static PipeSecurity BuildPipeSecurity()
    {
        using var self = WindowsIdentity.GetCurrent();
        return BuildPipeSecurity(self.User, new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator));
    }

    /// <param name="serverAccount">The account the service runs as.</param>
    /// <param name="elevated">Whether it runs with administrator rights, as LocalSystem does.</param>
    internal static PipeSecurity BuildPipeSecurity(SecurityIdentifier? serverAccount, bool elevated)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new PipeSecurity();

        security.AddAccessRule(new PipeAccessRule(
            administrators,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        if (elevated)
        {
            // The app and onl talk only to a pipe the system or an administrator owns (see
            // PipeServerCheck). Administrators is the usual owner here anyway, but a Windows policy
            // can make it the account, which the account's programs without elevation could claim too.
            security.SetOwner(administrators);
        }
        else if (serverAccount is not null)
        {
            // Every listening instance after the first needs CreateNewInstance on the pipe. An
            // elevated service gets it through Administrators, but one started without elevation
            // (exactly when the engine can't start) doesn't, so each new instance failed with
            // access denied. An elevated one doesn't get this rule: it would let the account's
            // other programs answer on the service's own pipe.
            security.AddAccessRule(new PipeAccessRule(
                serverAccount,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        // Other users can talk to the service but never open instances of their own.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return security;
    }

    /// <param name="countedNonAdmin">Whether the client was counted against <see cref="MaxNonAdminClients"/> as it connected.</param>
    private async Task HandleClient(NamedPipeServerStream pipe, bool countedNonAdmin, CancellationToken ct)
    {
        string clientIdentity = "unknown";
        try
        {
            using (pipe)
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                using var writer = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
                bool? clientIsAdmin = null;

                while (pipe.IsConnected && !ct.IsCancellationRequested)
                {
                    string? line;
                    bool tooLong;
                    int longest = countedNonAdmin ? MaxRequestLineLength : MaxElevatedRequestLineLength;
                    if (clientIsAdmin is null)
                    {
                        // A client that connects and says nothing held its slot forever, and
                        // enough of them shut everyone out.
                        using var firstLine = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        firstLine.CancelAfter(FirstLineDeadline);
                        try
                        {
                            (line, tooLong) = await ReadLineBoundedAsync(reader, longest, firstLine.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            _logger.LogDebug("IPC client sent nothing within {Deadline}, closing it", FirstLineDeadline);
                            break;
                        }
                    }
                    else
                    {
                        (line, tooLong) = await ReadLineBoundedAsync(reader, longest, ct);
                    }
                    if (tooLong)
                    {
                        await writer.WriteLineAsync(ErrorResponse("request too large"));
                        break;
                    }
                    if (line is null) break;

                    // Windows only lets a pipe server read its client's token after reading data
                    // from it. Asking at connect time always failed, so every client, an elevated
                    // UI included, was "unknown" and non-admin and every limit change was refused.
                    if (clientIsAdmin is null)
                    {
                        var (identity, admin) = IdentifyClient(pipe);
                        clientIdentity = identity;
                        clientIsAdmin = admin;
                        _logger.LogInformation("IPC client connected: {Identity} (admin={IsAdmin})", clientIdentity, clientIsAdmin);
                        if (admin && countedNonAdmin)
                        {
                            // Its process didn't look elevated, or couldn't be read, but its token is an administrator's.
                            Interlocked.Decrement(ref _nonAdminClients);
                            countedNonAdmin = false;
                        }
                        else if (!admin && !countedNonAdmin)
                        {
                            countedNonAdmin = true;
                            if (Interlocked.Increment(ref _nonAdminClients) > MaxNonAdminClients)
                            {
                                await writer.WriteLineAsync(ErrorResponse("busy: too many clients, try again shortly"));
                                break;
                            }
                        }
                    }
                    bool isAdmin = clientIsAdmin.Value;

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        await writer.WriteLineAsync(ErrorResponse("invalid request"));
                        continue;
                    }

                    var parts = line.Split(' ', 2);
                    var action = parts[0].ToUpperInvariant();

                    if (!IpcProtocol.IsValidCommand(action))
                    {
                        await writer.WriteLineAsync(ErrorResponse("unknown command"));
                        continue;
                    }

                    if (IpcProtocol.RequiresAdmin(action) && !isAdmin)
                    {
                        _logger.LogWarning("Unauthorized mutation attempt by {Identity}: {Command}", clientIdentity, action);
                        await writer.WriteLineAsync(ErrorResponse("unauthorized: admin required"));
                        continue;
                    }

                    var payload = parts.Length > 1 ? parts[1] : string.Empty;
                    string response;
                    try
                    {
                        response = await ProcessCommandAsync(action, payload, ct);
                    }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                    {
                        // Something the command waited on gave up (a lookup's own timeout). That
                        // used to end the connection with no answer, so the client hung waiting.
                        _logger.LogWarning(ex, "IPC command {Command} timed out", action);
                        response = ErrorResponse("timed out");
                    }
                    await writer.WriteLineAsync(response);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The service is stopping.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "IPC client error for {Identity}", clientIdentity);
        }
        finally
        {
            if (countedNonAdmin)
                Interlocked.Decrement(ref _nonAdminClients);
            Interlocked.Decrement(ref _clients);
        }
    }

    /// <summary>
    /// Reads one LF/CRLF-delimited line without ever buffering more than <paramref name="maxLength"/>
    /// characters, preventing an unprivileged local user from exhausting service memory.
    /// </summary>
    internal static async Task<(string? Line, bool TooLong)> ReadLineBoundedAsync(
        TextReader reader, int maxLength, CancellationToken ct)
    {
        var sb = new StringBuilder(Math.Min(maxLength, 256));
        var buffer = new char[1];
        bool sawAny = false;

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(0, 1), ct);
            if (read == 0)
                return sawAny ? (sb.ToString(), false) : (null, false);

            sawAny = true;
            char ch = buffer[0];
            if (ch == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r')
                    sb.Length--;
                return (sb.ToString(), false);
            }

            if (sb.Length >= maxLength)
            {
                // Allow a trailing '\r' right before '\n' at exact limit without false positives.
                if (ch == '\r' && sb.Length == maxLength)
                {
                    int next = await reader.ReadAsync(buffer.AsMemory(0, 1), ct);
                    if (next == 0 || buffer[0] == '\n')
                        return (sb.ToString(), false);
                }
                return (null, true);
            }

            sb.Append(ch);
        }
    }

    /// <summary>
    /// Whether a client counts as elevated the moment it connects, read from its process. Only for
    /// counting it against <see cref="MaxNonAdminClients"/>: what it may change is decided from its
    /// own token once it sends a line.
    /// </summary>
    internal Func<NamedPipeServerStream, bool> ClientIsElevated { get; init; } = IsClientElevated;

    /// <summary>Who a client is and whether it's an administrator, read once it has sent a line.</summary>
    internal Func<NamedPipeServerStream, (string Identity, bool IsAdmin)> IdentifyClient { get; init; } = IdentifyByToken;

    /// <summary>The id of the process at the other end of the pipe, or null when Windows won't say.</summary>
    internal static uint? ClientProcessId(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId) ? processId : null;

    /// <summary>
    /// Whether the process at the other end of the pipe runs elevated as an administrator. False
    /// when that can't be read (it exited, or it's protected), which only means it waits in the
    /// slots left for everyone until its first line shows who it is.
    /// </summary>
    internal static bool IsClientElevated(NamedPipeServerStream pipe)
    {
        if (ClientProcessId(pipe) is not { } processId)
            return false;
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
            return false;
        // Duplicate too, since checking a group copies a process token into one that can be checked.
        if (!OpenProcessToken(process, TokenQuery | TokenDuplicate, out var token))
        {
            token.Dispose();
            return false;
        }
        using (token)
        {
            try
            {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex) when (ex is SecurityException or ArgumentException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Who the client is and whether it's an administrator, read from its token. That works at
    /// the Identification level the app and the CLI connect at, which lets the service look at
    /// their token but never act as them. Windows lets a pipe server read it only after reading
    /// data from the client, so asking at connect time made every client "unknown" and non-admin.
    /// A token that can't be read leaves the client "unknown" and not an administrator.
    /// </summary>
    internal static (string Identity, bool IsAdmin) IdentifyByToken(NamedPipeServerStream pipe)
    {
        // Only the token is opened while acting as the client. At Identification the thread can't
        // read the disk then, and a DLL or assembly that failed to load there stays failed. Calling
        // these once first finds advapi32 while the disk can still be read.
        if (OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out var own))
            _ = CloseHandle(own);

        IntPtr token = IntPtr.Zero;
        try
        {
            pipe.RunAsClient(() =>
            {
                // Opened with the service's own rights, since an Identification token can't open anything.
                if (!OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out token))
                    token = IntPtr.Zero;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("unknown", false);
        }
        if (token == IntPtr.Zero)
            return ("unknown", false);

        try
        {
            using var identity = new WindowsIdentity(token);
            return (AccountName(identity.User), new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        }
        catch (Exception ex) when (ex is SecurityException or ArgumentException or UnauthorizedAccessException)
        {
            return ("unknown", false);
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    /// <summary>The account's name, looked up as the service rather than as the client, or its SID when there's none.</summary>
    private static string AccountName(SecurityIdentifier? user)
    {
        if (user is null)
            return "unknown";
        try
        {
            return user.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            // Not mapped to a name (a deleted account), or the lookup failed.
            return user.Value;
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const uint TokenDuplicate = 0x0002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenThreadToken(IntPtr thread, uint desiredAccess, bool openAsSelf, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly HashSet<string> RuleChanges = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD_RULE", "REMOVE_RULE", "UPDATE_RULE", "IMPORT_RULES", "ADD_ALERT_RULE", "UPDATE_ALERT_RULE", "REMOVE_ALERT_RULE",
        "SET_PC_LIMIT", "CHANGE_PC_LIMIT", "SET_AUTO_PAUSE", "ADD_PROFILE", "USE_PROFILE", "DELETE_PROFILE", "SET_PROFILE_TRIGGERS", "SET_HISTORY",
        "SET_METERED_NETWORKS", "SET_PROFILE_PC_LIMIT", "RESTORE", "PREVIEW_RESTORE"
    };

    internal async Task<string> ProcessCommandAsync(string action, string payload, CancellationToken ct)
    {
        if (_controlPlane.ChangesRefused is { } refused && RuleChanges.Contains(action))
            return ErrorResponse(refused);
        var saves = _controlPlane.SaveProblems.Track();
        return saves.AddTo(await RunCommandAsync(action, payload, ct), JsonOptions);
    }

    private Task<string> RunCommandAsync(string action, string payload, CancellationToken ct)
    {
        return action switch
        {
            "SNAPSHOT" => Task.FromResult(JsonSerializer.Serialize(_trafficMonitor.TakeSnapshot(), JsonOptions)),
            "RULES" => Task.FromResult(JsonSerializer.Serialize(RuleList.Of(_ruleEngine, JsonOptions, _trafficMonitor, _controlPlane), JsonOptions)),
            "EXPLAIN_RULES" => Task.FromResult(ExplainRules(payload)),
            "PROCESSES" => Task.FromResult(JsonSerializer.Serialize(_trafficMonitor.GetAllProcesses(), JsonOptions)),
            "STATUS" => Task.FromResult(GetStatusResponse()),
            "CONNECTION_LOG" => Task.FromResult(GetConnectionLog()),
            "EXPORT_RULES" => Task.FromResult(ExportRules()),
            "STATS_HOURLY" => Task.FromResult(HistoryRead(() => GetStatsHourly(payload))),
            "STATS_DAILY" => Task.FromResult(HistoryRead(() => GetStatsDaily(payload))),
            "STATS_TOP" => Task.FromResult(HistoryRead(() => GetStatsTop(payload))),
            "QUOTAS" => Task.FromResult(GetQuotas()),
            "ALERT_RULES" => Task.FromResult(JsonSerializer.Serialize(_alertTracker.GetRules(), JsonOptions)),
            "ALERT_EVENTS" => Task.FromResult(JsonSerializer.Serialize(_alertTracker.GetRecentEvents(), JsonOptions)),
            "PLUGINS" => Task.FromResult(JsonSerializer.Serialize(_pluginManager.GetPlugins(), JsonOptions)),
            "GROUPS" => Task.FromResult(JsonSerializer.Serialize(_ruleEngine.GetGroupNames(), JsonOptions)),
            "GROUP_RULES" => Task.FromResult(GetGroupRules(payload)),
            "ADD_RULE" => Task.FromResult(AddRule(payload)),
            "REMOVE_RULE" => Task.FromResult(RemoveRule(payload)),
            "UPDATE_RULE" => Task.FromResult(UpdateRule(payload)),
            "IMPORT_RULES" => Task.FromResult(ImportRules(payload)),
            "ADD_ALERT_RULE" => Task.FromResult(AddAlertRule(payload)),
            "UPDATE_ALERT_RULE" => Task.FromResult(UpdateAlertRule(payload)),
            "REMOVE_ALERT_RULE" => Task.FromResult(RemoveAlertRule(payload)),
            "RELOAD_PLUGINS" => Task.FromResult(JsonSerializer.Serialize(_pluginManager.Reload(), JsonOptions)),
            "VERIFY_PROCESS" => VerifyProcess(payload, ct),
            "GEOIP" => ResolveGeoIp(payload, ct),
            "PAUSE" => Pause(payload, ct),
            "RESUME" => Resume(ct),
            "SET_API_KEY" => Task.FromResult(SetKey(payload, "REST API key", _controlPlane.ApiKeys is { } keys ? keys.Set : null)),
            "CLEAR_API_KEY" => Task.FromResult(ClearKey("REST API key", _controlPlane.ApiKeys is { } keys ? keys.Clear : null)),
            "SET_REST_API" => Task.FromResult(SetRestApi(payload)),
            "SET_VIRUSTOTAL_KEY" => Task.FromResult(SetKey(payload, "VirusTotal key", _controlPlane.VirusTotalKeys is { } keys ? keys.Set : null)),
            "CLEAR_VIRUSTOTAL_KEY" => Task.FromResult(ClearKey("VirusTotal key", _controlPlane.VirusTotalKeys is { } keys ? keys.Clear : null)),
            "PC_LIMIT" => Task.FromResult(JsonSerializer.Serialize(_controlPlane.GetPcLimit(), JsonOptions)),
            "PC_LIMIT_SUGGESTION" => Task.FromResult(HistoryRead(SuggestPcLimit)),
            "SET_PC_LIMIT" => Task.FromResult(SetPcLimit(payload)),
            "CHANGE_PC_LIMIT" => Task.FromResult(ChangePcLimit(payload)),
            "HISTORY" => Task.FromResult(JsonSerializer.Serialize(_controlPlane.GetHistoryRetention(), JsonOptions)),
            "SET_HISTORY" => Task.FromResult(SetHistoryRetention(payload)),
            "CONNECTIONS" => Task.FromResult(GetOpenConnections(payload)),
            "CLOSE_CONNECTION" => Task.FromResult(_controlPlane.CloseConnection(payload) is { } problem
                ? ErrorResponse(problem.Error)
                : JsonSerializer.Serialize(new { ok = true }, JsonOptions)),
            "ASK" => Task.FromResult(JsonSerializer.Serialize(_controlPlane.GetAskStatus(), JsonOptions)),
            "SET_ASK_MODE" => Task.FromResult(SetAskMode(payload)),
            "ASK_ANSWER" => Task.FromResult(AnswerAsk(payload)),
            "AUTO_PAUSE" => Task.FromResult(JsonSerializer.Serialize(_controlPlane.GetAutoPauseConfig(), JsonOptions)),
            "SET_AUTO_PAUSE" => SetAutoPause(payload),
            "METERED_NETWORKS" => Task.FromResult(JsonSerializer.Serialize(_controlPlane.GetMeteredNetworks(), JsonOptions)),
            "SET_METERED_NETWORKS" => Task.FromResult(SetMeteredNetworks(payload)),
            "BACKUP" => Task.FromResult(GetBackup()),
            "RESTORE" => Restore(payload, preview: false),
            "PREVIEW_RESTORE" => Restore(payload, preview: true),
            "PROFILES" => Task.FromResult(JsonSerializer.Serialize(_controlPlane.GetProfiles(), JsonOptions)),
            "ADD_PROFILE" => Task.FromResult(HandleProfileMutation(payload, _controlPlane.ProfileCreateHandler)),
            "USE_PROFILE" => Task.FromResult(UseProfile(payload)),
            "DELETE_PROFILE" => Task.FromResult(HandleProfileMutation(payload, _controlPlane.ProfileDeleteHandler)),
            "SET_PROFILE_TRIGGERS" => Task.FromResult(HandleProfileMutation(payload,
                _controlPlane.ProfileTriggersHandler is { } setTriggers ? name => setTriggers(name, payload) : null)),
            "SET_PROFILE_PC_LIMIT" => Task.FromResult(HandleProfileMutation(payload,
                _controlPlane.ProfilePcLimitHandler is { } setLimit ? name => setLimit(name, ProfilePcLimitIn(payload)) : null)),
            _ => Task.FromResult(ErrorResponse("unknown command"))
        };
    }

    private async Task<string> Pause(string payload, CancellationToken ct)
    {
        if (_controlPlane.PauseHandler is not { } pause)
            return ErrorResponse("engine control unavailable");
        PauseRequest? request = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            try
            {
                request = JsonSerializer.Deserialize<PauseRequest>(payload, JsonOptions);
            }
            catch (JsonException ex)
            {
                return ErrorResponse($"invalid JSON: {ex.Message}");
            }
        }
        bool stayPaused = request?.StayPaused ?? false;
        if (request?.ForMinutes is not { } minutes)
            return JsonSerializer.Serialize(await pause(stayPaused, ct), JsonOptions);
        if (EngineLifecycleController.TimedPauseProblem(minutes, stayPaused) is { } problem)
            return ErrorResponse(problem);
        if (_controlPlane.TimedPauseHandler is not { } timed)
            return ErrorResponse("engine control unavailable");
        return JsonSerializer.Serialize(await timed(TimeSpan.FromMinutes(minutes), ct), JsonOptions);
    }

    private async Task<string> Resume(CancellationToken ct)
    {
        if (_controlPlane.ResumeHandler is not { } resume)
            return ErrorResponse("engine control unavailable");
        return JsonSerializer.Serialize(await resume(ct), JsonOptions);
    }

    private sealed record PauseRequest(bool StayPaused, int? ForMinutes = null);

    /// <summary>
    /// Saves a key the service keeps, <c>{"key": "..."}</c>, and uses it from now on. The key itself
    /// is never logged or sent back.
    /// </summary>
    private string SetKey(string payload, string name, Func<string?, string>? set)
    {
        if (set is null)
            return ErrorResponse($"{name} settings unavailable");
        string? key;
        try
        {
            key = JsonSerializer.Deserialize<KeyRequest>(payload, JsonOptions)?.Key;
        }
        catch (JsonException)
        {
            // Its message can quote the payload, which holds the key.
            return ErrorResponse("invalid JSON: send {\"key\": \"...\"}");
        }
        try
        {
            var message = set(key);
            _logger.LogInformation("The {Key} was set over the pipe", name);
            return JsonSerializer.Serialize(new { ok = true, message }, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Couldn't save the {Key}", name);
            return ErrorResponse($"couldn't save the key: {ex.Message}");
        }
    }

    private string ClearKey(string name, Func<string>? clear)
    {
        if (clear is null)
            return ErrorResponse($"{name} settings unavailable");
        try
        {
            var message = clear();
            _logger.LogInformation("The saved {Key} was removed over the pipe", name);
            return JsonSerializer.Serialize(new { ok = true, message }, JsonOptions);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't remove the saved {Key}", name);
            return ErrorResponse($"couldn't remove the key: {ex.Message}");
        }
    }

    private sealed record KeyRequest(string? Key);

    /// <summary>Turns the REST API on or off, from now on and after restarts: <c>{"on": false}</c>.</summary>
    private string SetRestApi(string payload)
    {
        if (_controlPlane.RestApi is not { } restApi)
            return ErrorResponse("the REST API can't be turned on or off here");
        bool? on;
        try
        {
            on = JsonSerializer.Deserialize<RestApiRequest>(payload, JsonOptions)?.On;
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        if (on is null)
            return ErrorResponse("send {\"on\": true} or {\"on\": false}");
        try
        {
            var message = restApi.Set(on.Value);
            _logger.LogInformation("The REST API was turned {State} over the pipe", on.Value ? "on" : "off");
            return JsonSerializer.Serialize(new { ok = true, on = restApi.On, message }, JsonOptions);
        }
        catch (InvalidOperationException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private sealed record RestApiRequest(bool? On);

    private string ExplainRules(string program) =>
        string.IsNullOrWhiteSpace(program)
            ? ErrorResponse("name a program")
            : ProgramRules.IsTooLong(program) ? ErrorResponse(ProgramRules.NameTooLong)
            : JsonSerializer.Serialize(ProgramRules.Explain(_ruleEngine, _trafficMonitor, _controlPlane, program), JsonOptions);

    /// <summary>One process's connections when the payload is its ID, every process's when it's empty.</summary>
    private string GetOpenConnections(string payload)
    {
        uint? processId = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            if (!uint.TryParse(payload.Trim(), out var id))
                return ErrorResponse("give a process ID, or nothing for every process");
            processId = id;
        }
        return JsonSerializer.Serialize(_controlPlane.GetOpenConnections(processId), JsonOptions);
    }

    private string SetAskMode(string payload)
    {
        if (_controlPlane.AskModeHandler is not { } set)
            return ErrorResponse("engine control unavailable");
        try
        {
            var request = JsonSerializer.Deserialize<AskModeRequest>(payload, AnyCase);
            var status = request?.Enabled is { } enabled ? set(enabled) : null;
            if (request?.AskWhenMetered is { } whenMetered)
                status = _controlPlane.AskWhenMeteredHandler?.Invoke(whenMetered);
            return status is null
                ? ErrorResponse("say whether Ask mode is on, {\"enabled\": true}, or comes on by itself on metered connections, {\"askWhenMetered\": true}")
                : JsonSerializer.Serialize(status, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private sealed record AskModeRequest(bool? Enabled, bool? AskWhenMetered);

    private sealed record ProfileNameRequest(string? Name, bool? Automatic = null);

    /// <summary>Switches to the profile the payload names, or lets programs and networks pick it with <c>{"automatic":true}</c>.</summary>
    private string UseProfile(string payload)
    {
        if (payload.TrimStart().StartsWith('{') && _controlPlane.ProfileAutomaticHandler is { } automatic)
        {
            try
            {
                if (JsonSerializer.Deserialize<ProfileNameRequest>(payload, AnyCase) is { Automatic: true, Name: null })
                    return JsonSerializer.Serialize(automatic(), JsonOptions);
            }
            catch (JsonException ex)
            {
                return ErrorResponse($"invalid JSON: {ex.Message}");
            }
        }
        return HandleProfileMutation(payload, _controlPlane.ProfileSwitchHandler);
    }

    private string HandleProfileMutation(string payload, Func<string, ProfilesSnapshot>? handler)
    {
        if (handler is null)
            return ErrorResponse("engine control unavailable");

        string? name;
        var trimmed = payload.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                name = JsonSerializer.Deserialize<ProfileNameRequest>(trimmed, AnyCase)?.Name;
            }
            catch (JsonException ex)
            {
                return ErrorResponse($"invalid JSON: {ex.Message}");
            }
        }
        else
        {
            name = trimmed;
        }

        if (string.IsNullOrWhiteSpace(name))
            return ErrorResponse("profile name is required");

        try
        {
            return JsonSerializer.Serialize(handler(name), JsonOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private sealed record ProfilePcLimitRequest(JsonElement Limit);

    /// <summary>The limit in <c>{"name":"Gaming","limit":{...}}</c>, or null when it's sent as null to take the profile's own away.</summary>
    private static WholePcLimit? ProfilePcLimitIn(string payload)
    {
        var limit = payload.TrimStart().StartsWith('{')
            ? JsonSerializer.Deserialize<ProfilePcLimitRequest>(payload, AnyCase)!.Limit
            : default;
        return limit.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Undefined => throw new ArgumentException("send the profile's limit, or null for none of its own: {\"name\":\"Gaming\",\"limit\":{\"downloadBytesPerSecond\":1048576}}"),
            _ => WholePcLimit.Parse(limit.GetRawText(), out var problem) ?? throw new ArgumentException(problem)
        };
    }

    /// <summary>Field names in any case, like the whole-PC limit takes them.</summary>
    private static readonly JsonSerializerOptions AnyCase = new(JsonOptions) { PropertyNameCaseInsensitive = true };

    private string AnswerAsk(string payload)
    {
        if (_controlPlane.AskAnswerHandler is not { } answer)
            return ErrorResponse("engine control unavailable");
        try
        {
            var parsed = JsonSerializer.Deserialize<AskAnswer>(payload, AnyCase);
            if (parsed is null || parsed.Id == Guid.Empty)
                return ErrorResponse("say which prompt this answers (id)");
            return JsonSerializer.Serialize(answer(parsed), JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException or InvalidOperationException)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private async Task<string> SetAutoPause(string payload)
    {
        if (_controlPlane.AutoPauseHandler is not { } set)
            return ErrorResponse("engine control unavailable");
        if (!AutoPauseConfig.TryApplyJson(payload, _controlPlane.GetAutoPauseConfig(), out var config, out var error) || config is null)
            return ErrorResponse(error ?? "invalid auto-pause configuration");
        var saved = await set(config);
        return JsonSerializer.Serialize(saved, JsonOptions);
    }

    private string GetBackup()
    {
        var (backup, _, error) = _controlPlane.GetBackup();
        return backup is null ? ErrorResponse(error) : backup.ToJsonString();
    }

    private async Task<string> Restore(string payload, bool preview)
    {
        var (result, _, error) = await _controlPlane.RestoreAsync(payload, preview);
        return result is null ? ErrorResponse(error) : JsonSerializer.Serialize(result, JsonOptions);
    }

    private string SetMeteredNetworks(string payload)
    {
        if (_controlPlane.MeteredNetworksHandler is not { } set)
            return ErrorResponse("engine control unavailable");
        try
        {
            return JsonSerializer.Serialize(set(MeteredNetworks.Parse(payload)), JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private string SetPcLimit(string payload)
    {
        if (_controlPlane.PcLimitHandler is not { } set)
            return ErrorResponse("engine control unavailable");
        return WholePcLimit.Parse(payload, out var problem) is { } limit
            ? JsonSerializer.Serialize(set(limit), JsonOptions)
            : ErrorResponse(problem!);
    }

    /// <summary>
    /// Changes only the fields sent. The app's dialog sends what was typed in, so a change made
    /// from the CLI while it was open isn't undone by the values it showed.
    /// </summary>
    private string ChangePcLimit(string payload)
    {
        if (_controlPlane.PcLimitChangeHandler is not { } change)
            return ErrorResponse("engine control unavailable");
        return WholePcLimitChange.Parse(payload, out var problem) is { } parsed
            ? JsonSerializer.Serialize(change(parsed), JsonOptions)
            : ErrorResponse(problem!);
    }

    private string SetHistoryRetention(string payload)
    {
        if (_controlPlane.HistoryRetentionHandler is not { } change)
            return ErrorResponse("history settings unavailable");
        return HistoryRetentionChange.Parse(payload, out var problem) is { } parsed
            ? JsonSerializer.Serialize(change(parsed), JsonOptions)
            : ErrorResponse(problem!);
    }

    private string AddAlertRule(string payload)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthAlertRule>(payload, JsonOptions);
            if (rule is null) return ErrorResponse("invalid alert rule");

            _alertTracker.AddRule(rule);
            return JsonSerializer.Serialize(new { ok = true, id = rule.Id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private string UpdateAlertRule(string payload)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthAlertRule>(payload, JsonOptions);
            if (rule is null) return ErrorResponse("invalid alert rule");

            // Deleted since the client read it, so it stays deleted, as a limit does.
            if (!_alertTracker.TryUpdateRule(rule))
                return ErrorResponse(IpcProtocol.AlertRuleNotFound);
            return JsonSerializer.Serialize(new { ok = true, id = rule.Id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private string RemoveAlertRule(string payload)
    {
        if (!Guid.TryParse(payload.Trim(), out var id))
            return ErrorResponse("invalid guid");

        _alertTracker.RemoveRule(id);
        return JsonSerializer.Serialize(new { ok = true }, JsonOptions);
    }

    private async Task<string> VerifyProcess(string payload, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return ErrorResponse("process path is required");

        var result = await _processVerifier.VerifyFileAsync(payload.Trim(), ct);
        return JsonSerializer.Serialize(result, JsonOptions);
    }

    private async Task<string> ResolveGeoIp(string payload, CancellationToken ct)
    {
        if (!IPAddress.TryParse(payload.Trim(), out var ipAddress))
            return ErrorResponse("valid IP address is required");

        var result = await _geoIpResolver.ResolveAsync(ipAddress, ct);
        return JsonSerializer.Serialize(result, JsonOptions);
    }

    private string AddRule(string payload)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthRule>(payload, JsonOptions);
            if (rule is null) return ErrorResponse("invalid rule");

            ProgramRules.RememberPublisher(rule, null, _trafficMonitor, _controlPlane.Signers);
            _ruleEngine.AddRule(rule);
            return JsonSerializer.Serialize(new { ok = true, id = rule.Id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            // A rule with no program. Uncaught, it dropped the client's connection.
            return ErrorResponse(ex.Message);
        }
    }

    private string RemoveRule(string payload)
    {
        // Several ids, with spaces between them, are one change: all of those rules go, or none do.
        var ids = new List<Guid>();
        foreach (var word in payload.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(word, out var id))
                return ErrorResponse("invalid guid");
            ids.Add(id);
        }
        if (ids.Count == 0)
            return ErrorResponse("invalid guid");

        _ruleEngine.RemoveRules(ids);
        return JsonSerializer.Serialize(new { ok = true }, JsonOptions);
    }

    private string UpdateRule(string payload)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<BandwidthRule>(payload, JsonOptions);
            if (rule is null) return ErrorResponse("invalid rule");

            // A rule deleted since the client read it stays deleted. Adding one back is ADD_RULE's
            // job, and IMPORT_RULES still puts back the rules a file holds. Checked before any
            // signature is.
            if (_ruleEngine.GetRule(rule.Id) is not { } previous)
                return ErrorResponse(IpcProtocol.RuleNotFound);
            ProgramRules.RememberPublisher(rule, previous, _trafficMonitor, _controlPlane.Signers);
            if (!_ruleEngine.TryUpdateRule(rule))
                return ErrorResponse(IpcProtocol.RuleNotFound);
            return JsonSerializer.Serialize(new { ok = true, id = rule.Id }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    /// <summary>
    /// The export on one line. The engine writes it indented, and a client reads one line per
    /// reply, so it only ever got the opening bracket.
    /// </summary>
    private string ExportRules() =>
        JsonNode.Parse(_ruleEngine.ExportRules())?.ToJsonString() ?? "[]";

    private string ImportRules(string payload)
    {
        try
        {
            _ruleEngine.ImportRules(payload, replace: false);
            return JsonSerializer.Serialize(new { ok = true }, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ErrorResponse($"invalid JSON: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private string GetStatsHourly(string payload)
    {
        // Read once: a service stop takes it away between two reads.
        if (_controlPlane.StatsProvider is not { } stats) return ErrorResponse("stats unavailable");
        var processName = string.IsNullOrWhiteSpace(payload) ? null : ProcessNames.Normalize(payload);
        var entries = stats.GetHourlyStats(processName);
        return JsonSerializer.Serialize(entries, JsonOptions);
    }

    /// <summary>
    /// The last 30 days, of one program when the payload names it, or as far back as
    /// <c>{"process": "steam", "days": 365}</c> says. No program's name can have a quote in it.
    /// </summary>
    private string GetStatsDaily(string payload)
    {
        if (_controlPlane.StatsProvider is not { } stats) return ErrorResponse("stats unavailable");
        var query = new DailyStatsQuery(payload);
        if (payload.StartsWith('{') && payload.Contains('"'))
        {
            try
            {
                query = JsonSerializer.Deserialize<DailyStatsQuery>(payload, JsonOptions)!;
            }
            catch (JsonException ex)
            {
                return ErrorResponse($"invalid JSON: {ex.Message}");
            }
            if (query.Days <= 0)
                return ErrorResponse("invalid days");
        }
        var processName = string.IsNullOrWhiteSpace(query.Process) ? null : ProcessNames.Normalize(query.Process);
        var entries = stats.GetDailyStats(processName, Math.Min(query.Days, HistoryRetention.MaxDailyDays));
        return JsonSerializer.Serialize(entries, JsonOptions);
    }

    private sealed record DailyStatsQuery(string? Process, int Days = 30);

    private string GetStatsTop(string payload)
    {
        if (_controlPlane.StatsProvider is not { } stats) return ErrorResponse("stats unavailable");
        int days = 7;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            if (!int.TryParse(payload.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                return ErrorResponse("invalid days");
            days = Math.Clamp(parsed, 1, 365);
        }
        var entries = stats.GetTopProcesses(days);
        return JsonSerializer.Serialize(entries, JsonOptions);
    }

    /// <summary>
    /// A history read, or why it couldn't be read: another program has the file locked. That
    /// ended the connection with no answer, so the History tab waited for one.
    /// </summary>
    private static string HistoryRead(Func<string> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException ex)
        {
            return ErrorResponse(ex.Message);
        }
    }

    private string SuggestPcLimit() =>
        _controlPlane.StatsProvider is { } stats
            ? JsonSerializer.Serialize(stats.SuggestPcLimit(), JsonOptions)
            : ErrorResponse("stats unavailable");

    private string GetQuotas()
    {
        var states = _controlPlane.GetQuotaStates();
        return JsonSerializer.Serialize(states, JsonOptions);
    }

    private string GetGroupRules(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return ErrorResponse("group name is required");
        var rules = _ruleEngine.GetRulesByGroup(payload.Trim());
        return JsonSerializer.Serialize(rules, JsonOptions);
    }

    private string GetConnectionLog()
    {
        var entries = _controlPlane.GetConnectionLog();
        return JsonSerializer.Serialize(entries, JsonOptions);
    }

    private string GetStatusResponse()
    {
        var diag = _controlPlane.GetDiagnostics();
        return JsonSerializer.Serialize(diag, JsonOptions);
    }

    private static string ErrorResponse(string message) =>
        JsonSerializer.Serialize(new { error = message }, JsonOptions);
}
