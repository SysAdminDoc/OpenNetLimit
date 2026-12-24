using System.Globalization;
using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

/// <summary>Whether a rule is in force, or the first thing that keeps it from being.</summary>
public enum RuleState
{
    /// <summary>In force. One with a connection filter is, for the connections it names.</summary>
    Applies,
    Off,
    Expired,
    OtherProfile,
    /// <summary>Outside its hours or before its first day.</summary>
    Waiting,
    /// <summary>It follows the network, and the service couldn't read which one the PC is on.</summary>
    NetworkUnknown,
    OtherNetwork,
    NotMetered,
    /// <summary>It's on svchost itself, which only a service's name reaches.</summary>
    NeedsServiceName,
    /// <summary>A rule tried before it decides everything it covers.</summary>
    Overridden,
    /// <summary>It names the program, but asks for a publisher the file isn't signed by, or whose signature isn't checked yet.</summary>
    OtherPublisher,
    /// <summary>It's for another program, or another copy of this one in a different folder.</summary>
    OtherProgram
}

/// <summary>What rules apply by at one moment.</summary>
public sealed record RuleMoment(DateTime UtcNow, NetworkState? Network, string? ActiveProfile);

/// <summary>One rule and why it does or doesn't apply.</summary>
/// <param name="StartsAt">When a waiting rule's hours begin, in local time. Null when they never will again.</param>
/// <param name="OverriddenBy">The id of the rule that decides instead.</param>
public sealed record RuleStanding(
    BandwidthRule Rule,
    [property: JsonConverter(typeof(JsonStringEnumConverter<RuleState>))] RuleState State,
    DateTime? StartsAt = null,
    Guid? OverriddenBy = null);

/// <summary>Which rule decides what happens to a program, and why each other one doesn't.</summary>
/// <param name="IsProtected">Windows needs the process, so no rule touches it whatever the list says.</param>
/// <param name="DecidingRule">
/// The id of the rule all of its traffic follows, but for connections an earlier rule in
/// <paramref name="Rules"/> names. Null when no rule covers all of it.
/// </param>
public sealed record RuleExplanation(
    string ProcessName,
    string? ProcessPath,
    IReadOnlyList<string>? Services,
    bool IsProtected,
    Guid? DecidingRule,
    IReadOnlyList<RuleStanding> Rules);

/// <summary>Works out which rules are in force. The rules come in the order the service tries them.</summary>
public static class RuleStandings
{
    /// <summary>
    /// Every rule's standing by what it says alone, with no program running to look at. Overridden
    /// means an earlier rule takes in everything this one could cover.
    /// </summary>
    public static IReadOnlyList<RuleStanding> Of(IReadOnlyList<BandwidthRule> rules, RuleMoment now) =>
        Judge(rules, now, _ => null, (earlier, rule) => earlier.CoversProgramsOf(rule) && earlier.CoversConnectionsOf(rule));

    /// <summary>Every rule's standing for one program, and the rule that decides.</summary>
    public static RuleExplanation Explain(IReadOnlyList<BandwidthRule> rules, RuleMoment now, string processName,
        string? processPath, IReadOnlyList<string>? services = null, bool isProtected = false,
        Func<string, string?>? publisherResolver = null)
    {
        var standings = Judge(rules, now,
            rule => !rule.MatchesProcessIgnoringPublisher(processName, processPath, services) ? RuleState.OtherProgram
                : !rule.MatchesProcess(processName, processPath, services, publisherResolver) ? RuleState.OtherPublisher
                : null,
            (earlier, rule) => earlier.CoversConnectionsOf(rule));
        var deciding = standings.FirstOrDefault(s => s.State == RuleState.Applies && !s.Rule.HasConnectionFilters);
        return new RuleExplanation(processName, processPath, services, isProtected, deciding?.Rule.Id, standings);
    }

    /// <summary>
    /// When a waiting rule begins, as people say it: the time alone when it's today, with the day
    /// within a week, and the date after that.
    /// </summary>
    public static string WhenText(DateTime start, DateTime localNow, CultureInfo culture) =>
        (start.Date - localNow.Date).Days switch
        {
            0 => start.ToString("t", culture),
            <= 7 => $"{start.ToString("ddd", culture)} {start.ToString("t", culture)}",
            _ => start.ToString("g", culture)
        };

    /// <param name="missesProgram">Why the rule doesn't reach the program asked about, or null when it does.</param>
    /// <param name="covers">Whether the first rule takes in everything the second one covers.</param>
    private static List<RuleStanding> Judge(IReadOnlyList<BandwidthRule> rules, RuleMoment now,
        Func<BandwidthRule, RuleState?> missesProgram, Func<BandwidthRule, BandwidthRule, bool> covers)
    {
        var standings = new List<RuleStanding>(rules.Count);
        var inForce = new List<BandwidthRule>();
        foreach (var rule in rules)
        {
            var state = missesProgram(rule) ?? rule.StateAt(now.UtcNow, now.Network, now.ActiveProfile);
            if (state == RuleState.Applies && rule.TargetsServiceHost())
                state = RuleState.NeedsServiceName;
            var winner = state == RuleState.Applies ? inForce.Find(earlier => covers(earlier, rule)) : null;
            if (winner is not null)
                state = RuleState.Overridden;
            else if (state == RuleState.Applies)
                inForce.Add(rule);
            standings.Add(new RuleStanding(rule, state,
                state == RuleState.Waiting ? rule.NextStart(now.UtcNow) : null, winner?.Id));
        }
        return standings;
    }
}
