using System.Net;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

public interface IRuleEngine
{
    void AddRule(BandwidthRule rule);
    void RemoveRule(Guid ruleId);

    /// <summary>Removes several rules as one change: saved once, and remembered together for an undo.</summary>
    void RemoveRules(IReadOnlyCollection<Guid> ruleIds);
    void UpdateRule(BandwidthRule rule);

    /// <summary>
    /// Replaces a rule that's there and returns true, or changes nothing and returns false when
    /// there's none with its id. <see cref="UpdateRule"/> adds one that's missing, which is right
    /// for an import but brought back a rule someone deleted while another window still showed it.
    /// </summary>
    bool TryUpdateRule(BandwidthRule rule);
    BandwidthRule? GetRule(Guid ruleId);
    IReadOnlyList<BandwidthRule> GetAllRules();

    /// <summary>
    /// The rules, read together with how many times a change left each rule's quota not counting
    /// (the rule off, or its quota gone). A quota that never got checked while its rule was off
    /// still sees it was turned off, and starts over. Ids that were never turned off are missing.
    /// </summary>
    IReadOnlyList<BandwidthRule> GetAllRules(out IReadOnlyDictionary<Guid, long> quotaStops);
    /// <param name="services">The services running in the process, which service rules match on.</param>
    BandwidthRule? FindMatchingRule(string processName, string? processPath, IReadOnlyList<string>? services = null);
    BandwidthRule? FindMatchingRule(string processName, string? processPath, IPAddress? remoteAddress, int? remotePort, string? protocol, string? countryCode = null, string? resolvedDomain = null, IReadOnlyList<string>? services = null);

    /// <summary>
    /// Whether a rule that's turned on and not expired names the program, whatever its hours and connections.
    /// Ask mode leaves such a program alone: someone already decided about it.
    /// </summary>
    bool HasRuleFor(string processName, string? processPath, IReadOnlyList<string>? services = null) =>
        GetAllRules().Any(r => r.Enabled && !r.IsExpired() && r.AppliesInProfile(ActiveProfile) && r.MatchesProcess(processName, processPath, services));

    /// <summary>
    /// The network the PC is on as the service last read it, which rules that follow the network
    /// apply by. Null while it isn't known, when only rules without such a condition apply.
    /// </summary>
    NetworkState? Network { get; set; }

    /// <summary>
    /// Name of the currently active rule profile (defaults to <see cref="ProfilesState.DefaultProfileName"/>).
    /// Rules with a non-empty <see cref="BandwidthRule.ProfileName"/> only apply when it matches.
    /// </summary>
    string ActiveProfile { get; set; }

    /// <summary>
    /// Optional resolver mapping a local executable path to its verified Authenticode publisher name.
    /// </summary>
    Func<string, string?>? PublisherResolver { get; set; }

    /// <summary>
    /// Whether a program's signature is still to be checked, so its publisher isn't known either
    /// way. Asking doesn't start a check, as <see cref="PublisherResolver"/> does.
    /// </summary>
    Func<string, bool>? PublisherUnchecked => null;

    IReadOnlyList<BandwidthRule> GetRulesByGroup(string groupName);
    IReadOnlyList<string> GetGroupNames();
    void LoadRules(string filePath);
    void SaveRules(string filePath);
    string ExportRules();

    /// <param name="replace">Takes out the rules that aren't in <paramref name="json"/>.</param>
    /// <param name="checkOnly">Throws for a list that would be turned away, and changes nothing either way.</param>
    void ImportRules(string json, bool replace = false, bool checkOnly = false);
}
