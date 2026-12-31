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
    /// <summary>
    /// Another rule decides the speed of everything it covers, or blocks it: one tried before it, or
    /// one whose data cap is used up. A traffic priority it sets still counts.
    /// </summary>
    Overridden,
    /// <summary>It names the program, but asks for a publisher the file isn't signed by, or whose signature isn't checked yet.</summary>
    OtherPublisher,
    /// <summary>It's for another program, or another copy of this one in a different folder.</summary>
    OtherProgram,
    /// <summary>Its data cap is used up, which blocks what it's on, whatever its place among the rules.</summary>
    DataCapBlocks,
    /// <summary>
    /// Its data cap is used up, so what it's on gets the cap's slowdown at most, whatever its place
    /// among the rules. A rule with lower speeds can still hold it further down.
    /// </summary>
    DataCapSlows,
    PublisherRenamed,
    PublisherRenameUnconfirmed
}

/// <summary>The name and organization from one verified leaf certificate.</summary>
public sealed record VerifiedSigner(string Name, string? Organization);

/// <summary>What rules apply by at one moment.</summary>
/// <param name="UsedUpCaps">The ids of the rules whose data cap is used up.</param>
public sealed record RuleMoment(DateTime UtcNow, NetworkState? Network, string? ActiveProfile, IReadOnlySet<Guid> UsedUpCaps);

/// <summary>One rule and why it does or doesn't apply.</summary>
/// <param name="StartsAt">When a waiting rule's hours begin, in local time. Null when they never will again.</param>
/// <param name="OverriddenBy">The id of the rule that decides instead.</param>
public sealed record RuleStanding(
    BandwidthRule Rule,
    [property: JsonPropertyName("state"), JsonConverter(typeof(JsonStringEnumConverter<RuleState>))] RuleState BaseState,
    DateTime? StartsAt = null,
    Guid? OverriddenBy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VerifiedSigner? NewPublisher = null)
{
    // Older clients still read OtherPublisher and ignore the extra detail.
    [JsonIgnore]
    public RuleState State => NewPublisher is null ? BaseState
        : string.IsNullOrWhiteSpace(Rule.PublisherOrganization) ? RuleState.PublisherRenameUnconfirmed
        : RuleState.PublisherRenamed;
}

/// <summary>Which rule decides what happens to a program, and why each other one doesn't.</summary>
/// <param name="IsProtected">Windows needs the process, so no rule touches it whatever the list says.</param>
/// <param name="DecidingRule">
/// The id of the rule all of its traffic follows, but for connections an earlier rule in
/// <paramref name="Rules"/> names: the first one that covers all of it, or the one whose used-up
/// data cap blocks it or holds it lower both ways. Null when no rule covers all of it.
/// </param>
/// <param name="IsEnginePaused">The engine is paused, so nothing in <paramref name="Rules"/> is enforced until it resumes.</param>
/// <param name="StartedBy">The program whose rule it follows because that one started it, or null.</param>
public sealed record RuleExplanation(
    string ProcessName,
    string? ProcessPath,
    IReadOnlyList<string>? Services,
    bool IsProtected,
    Guid? DecidingRule,
    IReadOnlyList<RuleStanding> Rules,
    bool IsEnginePaused = false,
    string? StartedBy = null);

/// <summary>Works out which rules are in force. The rules come in the order the service tries them.</summary>
public static class RuleStandings
{
    /// <summary>
    /// The Rules list, including any current signer the service found for a rule. Overridden means
    /// one other rule takes in everything this one could cover. A rule that's off, has expired or
    /// needs a service's name says that before what its program is signed as, since the Turn on
    /// button goes by Off.
    /// </summary>
    public static IReadOnlyList<RuleStanding> Of(IReadOnlyList<BandwidthRule> rules, RuleMoment now,
        Func<BandwidthRule, VerifiedSigner?>? currentSigner = null) =>
        Judge(rules, now, rule => currentSigner is not null
            && rule.StateAt(now.UtcNow, now.Network, now.ActiveProfile) is not (RuleState.Off or RuleState.Expired)
            && !rule.TargetsServiceHost()
            && currentSigner(rule) is { } signer && !rule.MatchesPublisher(signer.Name)
                ? PublisherMiss(rule, signer) : null,
            (rule, other) => rule.CoversProgramsOf(other), (rule, other) => rule.CouldShareAProgramWith(other));

    /// <summary>Every rule's standing for one program, and the rule that decides.</summary>
    /// <param name="head">The process whose rule it follows because that one started it, null when none.</param>
    public static RuleExplanation Explain(IReadOnlyList<BandwidthRule> rules, RuleMoment now, string processName,
        string? processPath, IReadOnlyList<string>? services = null, bool isProtected = false,
        Func<string, string?>? publisherResolver = null, FamilyHead? head = null,
        Func<string, VerifiedSigner?>? signerResolver = null)
    {
        RuleStanding? Miss(BandwidthRule rule)
        {
            // Keep the certificates Covers checked, on the program and its parent. When one of them
            // is the same organization's new name, that's the one to tell about.
            var signers = new List<VerifiedSigner>(2);
            string? Publisher(string path)
            {
                var current = signerResolver is not null ? signerResolver(path)
                    : publisherResolver?.Invoke(path) is { } name ? new VerifiedSigner(name, null) : null;
                if (current is not null)
                    signers.Add(current);
                return current?.Name;
            }

            if (rule.Covers(processName, processPath, services, head, Publisher))
                return null;
            if (!rule.MatchesProcessIgnoringPublisher(processName, processPath, services)
                && !(head is not null && rule.IncludeChildren && rule.MatchesProcessIgnoringPublisher(head.Name, head.Path)))
                return new RuleStanding(rule, RuleState.OtherProgram);
            var misses = signers.Select(signer => PublisherMiss(rule, signer)).ToList();
            return misses.Find(miss => miss.NewPublisher is not null) ?? misses.FirstOrDefault() ?? PublisherMiss(rule, null);
        }

        var standings = Judge(rules, now, Miss,
            // Every rule left is on this program.
            (_, _) => true, (_, _) => true);
        var deciding = standings.Find(s => s.State == RuleState.Applies && !s.Rule.HasConnectionFilters)?.Rule;
        var cap = standings.Find(s => s.State is RuleState.DataCapBlocks or RuleState.DataCapSlows)?.Rule;
        if (cap is not null && (deciding is null || InForce.HoldsLower(cap, deciding)))
            deciding = cap;
        return new RuleExplanation(processName, processPath, services, isProtected, deciding?.Id, standings, StartedBy: head?.Name);
    }

    private static RuleStanding PublisherMiss(BandwidthRule rule, VerifiedSigner? signer)
    {
        bool rename = !string.IsNullOrWhiteSpace(signer?.Name)
            && (string.IsNullOrWhiteSpace(rule.PublisherOrganization)
                || rule.PublisherOrganization.Trim().Equals(signer.Organization?.Trim(), StringComparison.OrdinalIgnoreCase));
        return new RuleStanding(rule, RuleState.OtherPublisher, NewPublisher: rename ? signer : null);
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
    /// <param name="coversPrograms">Whether the first rule reaches every program the second one does.</param>
    /// <param name="sharesPrograms">Whether some program could be under both rules.</param>
    private static List<RuleStanding> Judge(IReadOnlyList<BandwidthRule> rules, RuleMoment now,
        Func<BandwidthRule, RuleStanding?> missesProgram, Func<BandwidthRule, BandwidthRule, bool> coversPrograms,
        Func<BandwidthRule, BandwidthRule, bool> sharesPrograms)
    {
        var standings = new List<RuleStanding>(rules.Count);
        foreach (var rule in rules)
        {
            if (missesProgram(rule) is { } miss)
            {
                standings.Add(miss);
                continue;
            }
            var state = rule.StateAt(now.UtcNow, now.Network, now.ActiveProfile);
            if (state == RuleState.Applies && rule.TargetsServiceHost())
                state = RuleState.NeedsServiceName;
            standings.Add(new RuleStanding(rule, state, state == RuleState.Waiting ? rule.NextStart(now.UtcNow) : null));
        }

        var inForce = new InForce([.. standings.Where(s => s.State == RuleState.Applies).Select(s => s.Rule)], now.UsedUpCaps,
            coversPrograms, sharesPrograms);
        for (int i = 0; i < standings.Count; i++)
        {
            if (standings[i].State == RuleState.Applies)
                standings[i] = inForce.StandingOf(standings[i].Rule);
        }
        return standings;
    }

    /// <summary>
    /// The rules nothing in themselves keeps from applying, and which of them decides over the
    /// others, the way the service's <c>RuleReconciler</c> works it out: the first rule that covers a
    /// connection has it, but a used-up data cap counts for all of a program, wherever its rule is in
    /// the order and whatever connections it names. One that blocks wins over everything. The
    /// tightest slowdown holds next to a rule's own speeds, and the lower of the two counts each way.
    /// </summary>
    private sealed class InForce
    {
        private readonly List<BandwidthRule> _rules;
        private readonly List<BandwidthRule> _blockingCaps;
        private readonly List<BandwidthRule> _slowingCaps;
        private readonly Func<BandwidthRule, BandwidthRule, bool> _coversPrograms;
        private readonly Func<BandwidthRule, BandwidthRule, bool> _sharesPrograms;

        /// <summary>The rule tried before each one that takes in everything it covers.</summary>
        private readonly Dictionary<BandwidthRule, BandwidthRule> _coveredBy = new(ReferenceEqualityComparer.Instance);

        public InForce(List<BandwidthRule> rules, IReadOnlySet<Guid> usedUpCaps,
            Func<BandwidthRule, BandwidthRule, bool> coversPrograms, Func<BandwidthRule, BandwidthRule, bool> sharesPrograms)
        {
            _rules = rules;
            _coversPrograms = coversPrograms;
            _sharesPrograms = sharesPrograms;
            var usedUp = rules.FindAll(rule => usedUpCaps.Contains(rule.Id));
            _blockingCaps = usedUp.FindAll(rule => rule.Quota is { OnExceeded: QuotaAction.Block });
            _slowingCaps = usedUp.FindAll(rule => rule.Quota is { OnExceeded: QuotaAction.Throttle, ThrottleBytesPerSecond: > 0 });

            var uncovered = new List<BandwidthRule>();
            foreach (var rule in rules)
            {
                if (uncovered.Find(earlier => coversPrograms(earlier, rule) && earlier.CoversConnectionsOf(rule)) is { } winner)
                    _coveredBy[rule] = winner;
                else
                    uncovered.Add(rule);
            }
        }

        public RuleStanding StandingOf(BandwidthRule rule)
        {
            if (_blockingCaps.Find(cap => Reaches(cap, rule)) is { } blocking)
                return blocking == rule ? new RuleStanding(rule, RuleState.DataCapBlocks) : OverriddenBy(blocking);

            var first = _coveredBy.GetValueOrDefault(rule);
            var slowing = _slowingCaps.FindAll(cap => Reaches(cap, rule));
            if (slowing.Count > 0 && IsBlockedOutright(rule))
                slowing.Clear();
            var tightest = slowing.MinBy(cap => cap.Quota!.ThrottleBytesPerSecond);
            // What a Block rule still lets through is only what an earlier rule names.
            bool blocks = first is null && rule is { Action: RuleAction.Block, HasConnectionFilters: false };
            if (tightest == rule && !blocks)
                return new RuleStanding(rule, RuleState.DataCapSlows);
            if (tightest is not null && Replaces(tightest, first ?? rule, slowing))
                return OverriddenBy(tightest);
            return first is null ? new RuleStanding(rule, RuleState.Applies) : OverriddenBy(first);

            RuleStanding OverriddenBy(BandwidthRule winner) => new(rule, RuleState.Overridden, OverriddenBy: winner.Id);
        }

        /// <summary>
        /// Whether a used-up cap's slowdown is lower than what the rule sets, both ways. Never for a
        /// Block rule, which lets nothing through.
        /// </summary>
        public static bool HoldsLower(BandwidthRule cap, BandwidthRule rule)
        {
            long slowdown = cap.Quota!.ThrottleBytesPerSecond;
            var (download, upload) = SpeedsOf(rule);
            return rule.Action != RuleAction.Block && (download <= 0 || slowdown < download) && (upload <= 0 || slowdown < upload);
        }

        /// <summary>
        /// Whether the slowdown leaves nothing of the rule's own speeds. When each process gets the
        /// slowdown to itself, a speed they share still holds them together.
        /// </summary>
        private static bool Replaces(BandwidthRule cap, BandwidthRule rule, List<BandwidthRule> slowing) =>
            !rule.HasConnectionFilters && HoldsLower(cap, rule)
            && (rule.LimitEachProcess || SpeedsOf(rule) is (<= 0, <= 0)
                || slowing.Exists(other => !other.LimitEachProcess || other.HasConnectionFilters));

        /// <summary>
        /// Whether a Block rule stops all the rule covers, so a slowdown changes nothing. One tried
        /// before the Block rule can let some of it through.
        /// </summary>
        private bool IsBlockedOutright(BandwidthRule rule)
        {
            foreach (var earlier in _rules)
            {
                if (!earlier.HasConnectionFilters && Reaches(earlier, rule))
                    return earlier.Action == RuleAction.Block;
                if (earlier.Action != RuleAction.Block && _sharesPrograms(earlier, rule))
                    return false;
            }
            return false;
        }

        private bool Reaches(BandwidthRule rule, BandwidthRule other) => rule == other || _coversPrograms(rule, other);

        private static (long Download, long Upload) SpeedsOf(BandwidthRule rule) => rule.Action != RuleAction.Limit ? (0, 0) : (
            rule.Direction is RuleDirection.Both or RuleDirection.Download ? rule.DownloadBytesPerSecond : 0,
            rule.Direction is RuleDirection.Both or RuleDirection.Upload ? rule.UploadBytesPerSecond : 0);
    }
}
