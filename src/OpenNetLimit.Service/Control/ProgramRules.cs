using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Service.Control;

/// <summary>Answers "which rule applies to this program, and why not the others" for the pipe and the REST API.</summary>
internal static class ProgramRules
{
    /// <summary>Well past any real name or path. A pipe request can carry 64 KB to compare with every rule.</summary>
    private const int MaxNameLength = 1024;

    public static readonly string NameTooLong = $"a program's name or path can have at most {MaxNameLength} characters";

    public static bool IsTooLong(string program) => program.Length > MaxNameLength;

    /// <summary>
    /// One answer for each copy of the program that's running: its path, the services in it and the
    /// program that started it decide which rules reach it. A program that isn't running gets one
    /// answer by what was typed.
    /// </summary>
    /// <param name="program">A name ("steam", "steam.exe") or a full path, checked with <see cref="IsTooLong"/> first.</param>
    public static IReadOnlyList<RuleExplanation> Explain(IRuleEngine engine, ITrafficMonitor monitor,
        ControlPlaneState controlPlane, string program)
    {
        var typed = program.Trim().Trim('"');
        var path = typed.Contains('\\') ? typed : null;
        var name = ProcessNames.Normalize(path is null ? typed : Path.GetFileName(path)) ?? typed;

        var rules = engine.GetAllRules();
        var now = new RuleMoment(DateTime.UtcNow, engine.Network, engine.ActiveProfile, controlPlane.UsedUpCaps(rules));
        // Anyone on the PC may ask, about any file. Looking up a publisher has the signature checked,
        // so for a file that isn't running it's only what an earlier check found. Otherwise asking
        // about one file after another would have the service read them all, and push the programs
        // that do run out of the cache their rules go by.
        string? PublisherIfChecked(string path) =>
            engine.PublisherUnchecked?.Invoke(path) == true ? null : engine.PublisherResolver?.Invoke(path);

        var running = monitor.GetAllProcesses()
            .Where(p => p.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)
                && (path is null || path.Equals(p.ProcessPath, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(p => (p.ProcessPath?.ToUpperInvariant(), string.Join('\n', p.Services ?? []), p.IsProtected, p.Head?.Name, p.Head?.Path))
            .Select(p => RuleStandings.Explain(rules, now, p.ProcessName, p.ProcessPath, p.Services, p.IsProtected, engine.PublisherResolver, p.Head))
            .ToList();
        if (running.Count == 0)
            running.Add(RuleStandings.Explain(rules, now, name, path, publisherResolver: PublisherIfChecked));
        bool paused = controlPlane.DiagnosticProvider?.Invoke().Paused == true;
        return [.. running.Select(answer => answer with { IsEnginePaused = paused })];
    }
}
