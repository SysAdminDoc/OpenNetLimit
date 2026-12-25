using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Core.Interfaces;

/// <summary>Which processes follow the rule of the one that started them (<see cref="BandwidthRule.IncludeChildren"/>).</summary>
public interface IProcessFamilies
{
    /// <summary>
    /// The process whose rule this one follows as of the last look: itself when a rule that
    /// includes the programs it starts covers it, or the nearest one that started it with such a
    /// rule. Null when there's none, or when a rule of its own covers it. Only reads what the last
    /// look found, so the packet loop can call it.
    /// </summary>
    /// <returns>False when the last look didn't have the process, or none was needed.</returns>
    bool TryGetHead(uint processId, out FamilyHead? head);

    /// <summary>The head <see cref="TryGetHead"/> finds, or null.</summary>
    FamilyHead? HeadOf(uint processId) => TryGetHead(processId, out var head) ? head : null;

    /// <summary>Looks at the running processes and the rules again, raising <see cref="Changed"/> when a process follows another now.</summary>
    void Refresh();

    /// <summary>Raised before an exited process's ID can go to another one.</summary>
    event Action? Changed;
}
