using OpenNetLimit.Core;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;

namespace OpenNetLimit.Service.Control;

/// <summary>Answers "which rule applies to this program, and why not the others" for the pipe and the REST API.</summary>
internal static class ProgramRules
{
    /// <summary>Well past any real name or path. A pipe request can carry 64 KB to compare with every rule.</summary>
    private const int MaxNameLength = 1024;

    public static readonly string NameTooLong = $"a program's name or path can have at most {MaxNameLength} characters";

    public static bool IsTooLong(string program) => program.Length > MaxNameLength;

    /// <summary>Keep the original organization through unrelated edits, including those from older clients.</summary>
    public static void RememberPublisher(BandwidthRule rule, BandwidthRule? previous, ITrafficMonitor monitor,
        AuthenticodeSignerCache? signers)
    {
        if (string.IsNullOrWhiteSpace(rule.PublisherFilter))
            rule.PublisherOrganization = null;
        else if (previous is not null && rule.MatchesPublisher(previous.PublisherFilter))
            rule.PublisherOrganization = previous.PublisherOrganization;
        else
        {
            // Only a signature the service checked names the organization. One a client sent, or the
            // old publisher's, would confirm a later rename that nobody verified.
            rule.PublisherOrganization = null;
            if (signers is not null && SignerFor(rule, monitor.GetAllProcesses, signers.GetVerifiedSigner) is { } signer
                && rule.MatchesPublisher(signer.Name))
                rule.PublisherOrganization = signer.Organization;
        }
    }

    /// <summary>A fixed file, or the running copies a name, service or wildcard reaches. Never pick between different signers.</summary>
    public static VerifiedSigner? SignerFor(BandwidthRule rule, Func<IReadOnlyList<ProcessTrafficInfo>> processes,
        Func<string, VerifiedSigner?> resolve)
    {
        if (rule.ServiceName is null && rule.ProcessPath is { Length: > 0 } path && path.IndexOfAny(['*', '?']) < 0)
            return rule.MatchesProcessIgnoringPublisher(ProcessNames.Normalize(Path.GetFileName(path)) ?? string.Empty, path)
                ? resolve(path) : null;

        VerifiedSigner? found = null;
        // Each file once, however many copies of it run: svchost alone has dozens.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in processes())
        {
            if (process.ProcessPath is not { } file || !seen.Add(file)
                || !rule.MatchesProcessIgnoringPublisher(process.ProcessName, file, process.Services)
                || resolve(file) is not { } signer)
                continue;
            if (found is not null && found != signer)
                return null;
            found = signer;
        }
        return found;
    }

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
        VerifiedSigner? SignerIfChecked(string path) =>
            controlPlane.Signers is { } signers && !signers.IsUnchecked(path) ? signers.GetCachedSigner(path) : null;

        var running = monitor.GetAllProcesses()
            .Where(p => p.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)
                && (path is null || path.Equals(p.ProcessPath, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(p => (p.ProcessPath?.ToUpperInvariant(), string.Join('\n', p.Services ?? []), p.IsProtected, p.Head?.Name, p.Head?.Path))
            .Select(p => RuleStandings.Explain(rules, now, p.ProcessName, p.ProcessPath, p.Services, p.IsProtected,
                engine.PublisherResolver, p.Head, controlPlane.Signers is { } cache ? cache.GetCachedSigner : null))
            .ToList();
        if (running.Count == 0)
            running.Add(RuleStandings.Explain(rules, now, name, path, publisherResolver: PublisherIfChecked,
                signerResolver: controlPlane.Signers is null ? null : SignerIfChecked));
        bool paused = controlPlane.DiagnosticProvider?.Invoke().Paused == true;
        return [.. running.Select(answer => answer with { IsEnginePaused = paused })];
    }
}
