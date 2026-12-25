namespace OpenNetLimit.Engine.Rules;

/// <summary>
/// How many connections a rule decided about, and when the newest of them came up. Kept in
/// <c>rule-matches.json</c> across a restart of the service.
/// </summary>
public sealed record RuleMatches(Guid RuleId, long Connections, DateTime LastUtc);
