namespace OpenNetLimit.Core.Models;

/// <summary>
/// The process at the head of a family: a rule that includes the programs it starts covers it, and
/// they follow that rule with it. It may have exited since. <paramref name="StartedAt"/> tells it
/// from a later process with its ID.
/// </summary>
public sealed record FamilyHead(uint ProcessId, long StartedAt, string Name, string? Path);
