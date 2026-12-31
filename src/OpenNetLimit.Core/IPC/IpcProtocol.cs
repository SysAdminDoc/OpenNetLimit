namespace OpenNetLimit.Core.IPC;

public static class IpcProtocol
{
    public const string PipeName = "OpenNetLimit";
    public const int ProtocolVersion = 1;

    /// <summary>
    /// The longest request the service takes over the pipe from an elevated client, as much as the
    /// REST API takes: a backup being restored holds every rule in one line.
    /// </summary>
    public const int MaxElevatedRequestLength = 1024 * 1024;

    public const string RuleNotFound = "rule not found";
    public const string AlertRuleNotFound = "alert rule not found";
    public const string ConnectionNotOpen = "that connection isn't open any more";

    public static readonly HashSet<string> ReadCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "SNAPSHOT", "RULES", "PROCESSES", "STATUS", "CONNECTION_LOG", "EXPORT_RULES",
        "STATS_HOURLY", "STATS_DAILY", "STATS_TOP", "QUOTAS", "ALERT_RULES", "ALERT_EVENTS",
        "PLUGINS", "GROUPS", "GROUP_RULES", "PC_LIMIT", "CONNECTIONS", "ASK", "AUTO_PAUSE",
        "PROFILES", "EXPLAIN_RULES", "HISTORY", "PC_LIMIT_SUGGESTION", "METERED_NETWORKS",
        "BACKUP"
    };

    public static readonly HashSet<string> WriteCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD_RULE", "REMOVE_RULE", "UPDATE_RULE", "IMPORT_RULES", "VERIFY_PROCESS", "GEOIP",
        "ADD_ALERT_RULE", "UPDATE_ALERT_RULE", "REMOVE_ALERT_RULE", "RELOAD_PLUGINS",
        "PAUSE", "RESUME", "SET_PC_LIMIT", "CHANGE_PC_LIMIT", "SET_ASK_MODE", "ASK_ANSWER", "SET_AUTO_PAUSE",
        "CLOSE_CONNECTION",
        "ADD_PROFILE", "USE_PROFILE", "DELETE_PROFILE", "SET_PROFILE_TRIGGERS", "SET_HISTORY",
        "SET_METERED_NETWORKS", "SET_PROFILE_PC_LIMIT", "RESTORE", "PREVIEW_RESTORE",
        // The REST API key lets a caller make every change above, so only administrators set it.
        "SET_API_KEY", "CLEAR_API_KEY",
        // And turn the REST API on or off.
        "SET_REST_API",
        // This one is an account's own at VirusTotal, with its own daily allowance.
        "SET_VIRUSTOTAL_KEY", "CLEAR_VIRUSTOTAL_KEY"
    };

    public static bool IsValidCommand(string command) =>
        ReadCommands.Contains(command) || WriteCommands.Contains(command);

    public static bool RequiresAdmin(string command) =>
        WriteCommands.Contains(command);
}
