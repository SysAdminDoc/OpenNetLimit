using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// What the tray icon says while the window is closed: the PC's speeds and how many limits hold,
/// or that the engine is paused or stopped. It also raises one notice when a data cap is used up and one when the
/// engine stops without being paused, rather than one on every poll.
/// </summary>
public sealed class TrayStatus
{
    /// <summary>The most a tray icon's tooltip shows (NOTIFYICONDATA.szTip, 128 with the terminator).</summary>
    public const int MaxTooltipLength = 127;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    /// <summary>
    /// The tooltip: not connected, paused, stopped, or the PC's speeds and how many limits hold. A
    /// status that isn't known while connected counts as running, the way the status pill shows it.
    /// </summary>
    public static string Tooltip(bool connected, DiagnosticInfo? status, int limitsInForce,
        long downloadBytesPerSecond = 0, long uploadBytesPerSecond = 0) =>
        !connected ? LocalizationManager.Text("Tray_TooltipNotConnected")
        : status is { Paused: true } ? LocalizationManager.Text("Tray_TooltipPaused")
        : status is { Running: false } ? LocalizationManager.Text("Tray_TooltipStopped")
        : LocalizationManager.Format(limitsInForce switch
        {
            0 => "Tray_TooltipNoLimits",
            1 => "Tray_TooltipOneLimit",
            _ => "Tray_TooltipLimits"
        }, DisplayUnits.FormatRate(downloadBytesPerSecond), DisplayUnits.FormatRate(uploadBytesPerSecond), limitsInForce);

    /// <summary>
    /// The limits holding now: each app the service limits or blocks, counted once however many
    /// processes it runs (a svchost once per set of services), and the whole-PC limit when it's on.
    /// </summary>
    public static int LimitsInForce(IEnumerable<ProcessTrafficInfo> processes, WholePcLimit pcLimit) =>
        processes
            .Where(p => p.IsBlocked || p.DownloadLimitBytesPerSecond > 0 || p.UploadLimitBytesPerSecond > 0)
            .Select(p => ProcessRowText.DisplayName(p.ProcessName, p.Services))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count()
        + (pcLimit.IsOff ? 0 : 1);

    private bool _stopShown;

    /// <summary>
    /// The notice for an engine that stopped or failed to start, once until it's seen running or
    /// paused again. A pause or resume says how it went itself, so a status from one passes
    /// <paramref name="announce"/> false: it counts as said.
    /// </summary>
    public TrayNotice? EngineReported(DiagnosticInfo status, bool announce = true)
    {
        if (status.Running || status.Paused)
        {
            _stopShown = false;
            return null;
        }
        // The service gives a reason whenever its engine fails or stops, so one with none is still
        // starting: the pipe answers before the engine is up, at sign-in say. That's no failure.
        if (_stopShown || string.IsNullOrWhiteSpace(status.EngineError))
            return null;
        _stopShown = true;
        return announce
            ? new TrayNotice("Tray_EngineStopped_Title", Body: status.EngineError, IsWarning: true)
            : null;
    }

    /// <summary>The data caps used up as of the last list read, null before one has been.</summary>
    private HashSet<Guid>? _usedUp;

    /// <summary>
    /// A notice for each data cap a QUOTAS reply shows used up that the one before didn't. The
    /// first list read only notes which are, so opening the app doesn't repeat old news. A cap
    /// that resets and runs out again gets a new notice. A reply that isn't a list changes nothing.
    /// </summary>
    public IReadOnlyList<TrayNotice> QuotasReported(string? reply)
    {
        List<QuotaReport>? quotas;
        try
        {
            quotas = string.IsNullOrWhiteSpace(reply) || !reply.TrimStart().StartsWith('[')
                ? null
                : JsonSerializer.Deserialize<List<QuotaReport>>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            quotas = null;
        }
        if (quotas is null)
            return [];

        var usedUp = quotas.Where(q => q is { IsExceeded: true }).ToList();
        var notices = _usedUp is null
            ? []
            : usedUp.Where(q => !_usedUp.Contains(q.RuleId)).Select(UsedUp).ToList();
        _usedUp = usedUp.Select(q => q.RuleId).ToHashSet();
        return notices;
    }

    private static TrayNotice UsedUp(QuotaReport quota) => new("Tray_QuotaUsedUp_Title",
        Body: LocalizationManager.Format(quota.Action switch
        {
            QuotaAction.Block => "Tray_QuotaBlocked_Body",
            QuotaAction.Throttle => "Tray_QuotaThrottled_Body",
            _ => "Tray_QuotaWarned_Body"
        }, quota.ProcessName),
        IsWarning: true);

    /// <summary>The part of a QUOTAS reply the tray needs. The name is the rule's service, program or path.</summary>
    private sealed record QuotaReport(Guid RuleId, string ProcessName, bool IsExceeded, QuotaAction Action);
}
