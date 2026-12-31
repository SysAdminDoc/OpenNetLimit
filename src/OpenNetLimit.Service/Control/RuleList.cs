using System.Text.Json;
using System.Text.Json.Nodes;
using OpenNetLimit.Core.Interfaces;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;

namespace OpenNetLimit.Service.Control;

/// <summary>
/// The rules as the pipe and the REST API list them: each with how many connections it matched,
/// when the last one was and how many came without a name for it to match. Those aren't part of the
/// rule, so a saved or exported one doesn't have them.
/// </summary>
internal static class RuleList
{
    public static JsonArray Of(IRuleEngine engine, JsonSerializerOptions options, ITrafficMonitor monitor, ControlPlaneState control)
    {
        IReadOnlyList<ProcessTrafficInfo>? processes = null;
        return new([.. engine.GetAllRules().Select(rule =>
            Of(engine, rule, options, () => processes ??= monitor.GetAllProcesses(), control))]);
    }

    public static JsonObject Of(IRuleEngine engine, BandwidthRule rule, JsonSerializerOptions options,
        Func<IReadOnlyList<ProcessTrafficInfo>> processes, ControlPlaneState control)
    {
        var listed = JsonSerializer.SerializeToNode(rule, options)!.AsObject();
        var matches = (engine as RuleEngine)?.MatchesOf(rule.Id);
        listed["matchedConnections"] = matches?.Connections ?? 0;
        listed["lastMatchedAt"] = matches?.LastUtc;
        listed["unnamedConnections"] = (engine as RuleEngine)?.UnnamedOf(rule.Id) ?? 0;
        if (!string.IsNullOrWhiteSpace(rule.PublisherFilter) && control.Signers is { } cache
            && ProgramRules.SignerFor(rule, processes, cache.GetCachedSigner) is { } signer && !rule.MatchesPublisher(signer.Name))
            listed["currentSigner"] = JsonSerializer.SerializeToNode(signer, options);
        return listed;
    }
}
