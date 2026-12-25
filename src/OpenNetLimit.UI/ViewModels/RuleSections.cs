using System.Globalization;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// What each section of the rule editor is set to, in a few words, for its heading while it's
/// closed. It reads what's typed so far, so a half-finished value shows as it is.
/// </summary>
public static class RuleSections
{
    /// <param name="duration">The chosen duration's label, or null when the rule doesn't run out.</param>
    public static string When(RuleDraft draft, string? duration)
    {
        var days = Enumerable.Range(0, 7).Where(i => draft.Days[i]).Select(i => (DayOfWeek)i).ToArray();
        return Join(LocalizationManager.Text("Rules_Always"),
            [Hours(draft.ScheduleStart, draft.ScheduleEnd), .. draft.MoreHours.Select(h => Hours(h.Start, h.End)),
                days.Length > 0 ? RuleRow.DaysOf(days, CultureInfo.CurrentCulture) : null, duration]);

        static string Hours(string start, string end) => start.Trim().Length > 0 && end.Trim().Length > 0
            ? LocalizationManager.Format("Rules_TimeRange", start.Trim(), end.Trim())
            : start.Trim() + end.Trim();
    }

    public static string Networks(RuleDraft draft) => Join(LocalizationManager.Text("RuleEditor_AnyNetwork"),
        [draft.MeteredOnly ? LocalizationManager.Text("Rules_MeteredOnly") : null,
            .. draft.NetworkNames.Split('\n', StringSplitOptions.TrimEntries)]);

    /// <param name="period">The chosen period's label, such as "per day".</param>
    public static string DataCap(RuleDraft draft, string period) => draft.HasQuota
        ? Join(string.Empty, $"{draft.QuotaMegabytes.Trim()} {LocalizationManager.Text("RateUnit_MB")} {period}",
            draft is { QuotaPeriod: QuotaPeriod.Monthly, QuotaResetDay: not 1 }
                ? LocalizationManager.Format("RuleEditor_ResetDaySummary", draft.QuotaResetDay) : null)
        : LocalizationManager.Text("RuleEditor_NoCap");

    public static string Connections(RuleDraft draft) => Join(LocalizationManager.Text("RuleEditor_AllConnections"),
        RuleRow.ScopeOf(draft.TrafficScope), draft.ProtocolFilter.ToUpperInvariant(), draft.RemoteAddressFilter,
        draft.RemotePortFilter.Trim() is { Length: > 0 } ports
            ? LocalizationManager.Format(ports.AsSpan().ContainsAny(',', '-') ? "RuleEditor_PortsSummary" : "RuleEditor_PortSummary", ports) : null,
        draft.DnsDomainFilter, draft.CountryFilter, draft.PublisherFilter);

    /// <param name="profile">The chosen profile's label, or null for every profile.</param>
    public static string Organize(RuleDraft draft, string? profile) =>
        Join(LocalizationManager.Text("RuleEditor_NotSet"), draft.Name, draft.GroupName, profile, draft.Note);

    private static string Join(string whenEmpty, params string?[] parts)
    {
        var used = parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()).ToList();
        return used.Count > 0 ? LocalizationManager.JoinPhrases(used) : whenEmpty;
    }
}
