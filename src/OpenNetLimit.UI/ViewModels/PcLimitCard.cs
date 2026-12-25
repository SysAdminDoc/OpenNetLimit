using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// The whole-PC limit's card on the Realtime tab: the limit the service last reported, and why
/// the last change from the app didn't take.
/// </summary>
internal sealed class PcLimitCard
{
    /// <summary>The limit every app shares in every profile without one of its own, as the service last reported it.</summary>
    public WholePcLimit Limit { get; private set; } = WholePcLimit.Off;

    /// <summary>The active profile's own limit, or null when it has none.</summary>
    public WholePcLimit? ProfileLimit { get; private set; }

    private string? _profile;

    public WholePcLimit InForce => ProfileLimit ?? Limit;

    /// <summary>Why the last change didn't take, or null.</summary>
    public string? Error { get; private set; }

    public string Display => PcLimitText.Rates(InForce);

    /// <summary>How many apps in the list are left out of it.</summary>
    public int LeftOut { get; private set; }

    /// <summary>
    /// Which traffic it counts, how many apps it leaves out and whether it's the profile's own, or
    /// why the last change didn't take.
    /// </summary>
    public string Hint => Error ?? (ProfileLimit is null ? PcLimitText.Scope(Limit, LeftOut)
        : LocalizationManager.Format("PcLimit_OfProfile", _profile!, PcLimitText.Scope(ProfileLimit, LeftOut)));

    /// <summary>Takes the active profile's own limit, if it has one. True when the card changed.</summary>
    public bool ReportProfile(ProfileSummary? active)
    {
        if (ProfileLimit == active?.PcLimit && (ProfileLimit is null || _profile == active!.Name))
            return false;
        ProfileLimit = active?.PcLimit;
        _profile = active?.Name;
        Error = null;
        return true;
    }

    /// <summary>Counts the apps left out, each once however many processes it runs. True when that changed.</summary>
    public bool ReportLeftOut(IEnumerable<ProcessTrafficInfo> processes)
    {
        int count = processes.Where(p => p.SkipsPcLimit)
            .Select(p => p.ProcessPath ?? p.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (LeftOut == count)
            return false;
        LeftOut = count;
        return true;
    }

    /// <summary>
    /// The service reports the limit in effect. One changed from anywhere (the CLI, REST, another
    /// copy of the app) answers whatever went wrong with the last try. The same limit again
    /// leaves the error up. True when the card changed.
    /// </summary>
    public bool Report(WholePcLimit limit)
    {
        if (Limit == limit)
            return false;
        Limit = limit;
        Error = null;
        return true;
    }

    /// <summary>
    /// The poll's answer to PC_LIMIT. A service from before the whole-PC limit answers with an
    /// error, which changes nothing. True when the card changed.
    /// </summary>
    public bool ReportReply(string? reply) =>
        RulesViewModel.ErrorOf(reply) is null && Parse(reply) is { } limit && Report(limit);

    /// <summary>
    /// The service's answer to a change the app sent, null when none came. An error stays on the
    /// card until the limit changes or the app reconnects.
    /// </summary>
    public void Answered(string? reply, WholePcLimit sent)
    {
        var error = RulesViewModel.ErrorOf(reply);
        if (error is null)
            Report(Parse(reply) ?? sent);
        Error = error;
    }

    /// <summary>
    /// Whatever kept the last change from taking was about a service that's gone since. True
    /// when the card changed.
    /// </summary>
    public bool Reconnected()
    {
        if (Error is null)
            return false;
        Error = null;
        return true;
    }

    /// <summary>
    /// A reply that's a limit, read as strictly as the service reads one. Any JSON object used to
    /// pass, with what it lacked read as 0, so {"ok":true} showed the limit as off.
    /// </summary>
    private static WholePcLimit? Parse(string? json) =>
        json is null ? null : WholePcLimit.Parse(ServiceProblem.WithoutNotSaved(json), out _);
}
