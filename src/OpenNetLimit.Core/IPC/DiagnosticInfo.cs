using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.IPC;

public class DiagnosticInfo
{
    public int ProtocolVersion { get; set; } = IpcProtocol.ProtocolVersion;

    /// <summary>
    /// The service's version, such as 1.4.1. Only the service sets it, with no default here, so a
    /// status from a service too old to send it reads as null and not as the reader's own version.
    /// </summary>
    public string? ServiceVersion { get; set; }

    public bool Running { get; set; }

    /// <summary>Why the packet engine isn't running, when the service knows. Null when it's healthy.</summary>
    public string? EngineError { get; set; }

    /// <summary>Paused on request: no packets are filtered and the driver is unloaded if it could be.</summary>
    public bool Paused { get; set; }

    /// <summary>Whether the pause stays on when the service or Windows restarts.</summary>
    public bool StayPaused { get; set; }

    /// <summary>When a timed pause ends and the engine resumes by itself (UTC). Null for a pause until resumed, and while not paused.</summary>
    public DateTime? PausedUntil { get; set; }

    /// <summary>Name of the watchlisted process that triggered an automatic pause, or null.</summary>
    public string? AutoPausedByProcess { get; set; }

    /// <summary>While paused, why the WinDivert driver is still loaded. Null once it's unloaded.</summary>
    public string? DriverLoadedReason { get; set; }

    /// <summary>
    /// Why the service turns away changes to rules, alerts and the whole-PC limit, so the app can
    /// say so before one is tried. Null when it takes them.
    /// </summary>
    public string? ChangesRefused { get; set; }

    /// <summary>
    /// The newest thing that went wrong beside the engine, such as a change that couldn't be saved.
    /// It stays until a later save works. Null when there's nothing.
    /// </summary>
    public ServiceProblem? Problem { get; set; }

    /// <summary>
    /// When Windows last logged that its driver policy would block the WinDivert driver (UTC). The
    /// driver loaded anyway, and limits hold. Null when Windows hasn't said so.
    /// </summary>
    public DateTime? DriverBlockWarnedAt { get; set; }

    public int ActiveFlows { get; set; }

    /// <summary>The rules in force now: turned on, inside their schedule, on their network, and in the active profile.</summary>
    public int ActiveRules { get; set; }

    /// <summary>Name of the active rule profile (e.g. "Default", "Gaming", "Work").</summary>
    public string ActiveProfile { get; set; } = ProfilesState.DefaultProfileName;

    /// <summary>What chose the active profile. Null from a service too old to say.</summary>
    public ProfileChoice? ProfileChoice { get; set; }

    /// <summary>
    /// The network the service last read: whether the connection is metered and the names of the
    /// connected networks. Null when it couldn't be read, and rules that follow the network wait.
    /// </summary>
    public NetworkState? Network { get; set; }

    public long PacketsDelayed { get; set; }
    public long PacketsDropped { get; set; }
    public long PacketsSent { get; set; }
    public long PacketsBlocked { get; set; }
    public DateTime StartedAt { get; set; }

    // Non-secret integration status indicators displayed in the UI Settings dialog.
    public bool VirusTotalConfigured { get; set; }

    /// <summary>Whether the VirusTotal key in use was saved with <c>onl virustotal-key set</c>.</summary>
    public bool VirusTotalKeySaved { get; set; }

    /// <summary>
    /// Whether the service's environment holds a VirusTotal key, in use or not. Every account on the
    /// PC can read it there.
    /// </summary>
    public bool VirusTotalKeyInEnvironment { get; set; }
    public bool GeoIpEnabled { get; set; }
    public string? GeoIpSource { get; set; }
    public bool ApiKeyConfigured { get; set; }

    /// <summary>Whether the REST API listens. Null from a service too old to say, or one that can't turn it off.</summary>
    public bool? RestApiOn { get; set; }

    /// <summary>OPENNETLIMIT_API_DISABLED keeps the REST API off, so the switch can't turn it on.</summary>
    public bool RestApiOffByEnvironment { get; set; }

    /// <summary>Days the history keeps an app's daily totals, or 0 when they're kept for good.</summary>
    public int StatsRetentionDays { get; set; } = HistoryRetention.Default.DailyDays;

    /// <summary>Days the history keeps an app's traffic hour by hour.</summary>
    public int StatsHourlyRetentionDays { get; set; } = HistoryRetention.Default.HourlyDays;

    /// <summary>
    /// Why the traffic history isn't being saved, or which hours it's missing because it couldn't
    /// be for too long. Null while every interval since the service started is in it.
    /// </summary>
    public string? HistoryProblem { get; set; }

    /// <summary>The last 20 times a limit didn't hold since the service started, newest first.</summary>
    public IReadOnlyList<LimitOverrun> LimitOverruns { get; set; } = [];

    /// <summary>What the whole-PC limit is at while it follows the line. Null when it doesn't, and nothing is pinged.</summary>
    public LineFollowing? FollowingLine { get; set; }
}
