using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Control;

/// <summary>Answers "which rule applies to this program, and why not the others" for the pipe and the REST API.</summary>
internal static class ProgramRules
{
    /// <summary>
    /// One answer for each copy of the program that's running: its path and the services in it
    /// decide which rules reach it. A program that isn't running gets one answer by what was typed.
    /// </summary>
    /// <param name="program">A name ("steam", "steam.exe") or a full path.</param>
    public static IReadOnlyList<RuleExplanation> Explain(IRuleEngine rules, ITrafficMonitor monitor, string program)
    {
        var typed = program.Trim().Trim('"');
        var path = typed.Contains('\\') ? typed : null;
        var name = ProcessNames.Normalize(path is null ? typed : Path.GetFileName(path)) ?? typed;

        var running = monitor.GetAllProcesses()
            .Where(p => p.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)
                && (path is null || path.Equals(p.ProcessPath, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(p => (p.ProcessPath?.ToUpperInvariant(), string.Join('\n', p.Services ?? []), p.IsProtected))
            .Select(p => rules.Explain(p.ProcessName, p.ProcessPath, p.Services, p.IsProtected))
            .ToList();
        return running.Count > 0 ? running : [rules.Explain(name, path)];
    }
}
