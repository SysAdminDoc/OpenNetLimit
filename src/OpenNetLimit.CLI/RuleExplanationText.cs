using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.CLI;

/// <summary>What <c>onl rules explain</c> prints, in the words the Rules tab uses for a rule's state.</summary>
internal static class RuleExplanationText
{
    private static readonly JsonSerializerOptions ReplyOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The service's answer, one entry for each copy of the program that's running.</summary>
    public static string OfReply(string json) => Of(JsonSerializer.Deserialize<List<RuleExplanation>>(json, ReplyOptions) ?? []);

    private static string Of(List<RuleExplanation> answers)
    {
        var text = new StringBuilder();
        if (answers.Any(answer => answer.IsEnginePaused))
            text.AppendLine("The engine is paused, so nothing is limited or blocked until it resumes.");
        foreach (var answer in answers)
        {
            if (text.Length > 0)
                text.AppendLine();
            Write(text, answer);
        }
        return text.ToString();
    }

    private static void Write(StringBuilder text, RuleExplanation answer)
    {
        text.Append(answer.ProcessName);
        if (answer.Services is { Count: > 0 } services)
            text.Append($" ({string.Join(", ", services)})");
        if (answer.ProcessPath is { } path)
            text.Append($"  {path}");
        text.AppendLine();
        if (answer.IsProtected)
            text.AppendLine("  Windows needs this process, so no rule slows or blocks it.");
        if (answer.StartedBy is { } starter)
            text.AppendLine($"  Follows the rule for {starter}, which started it");

        var names = answer.Rules.ToDictionary(s => s.Rule.Id, s => NameOf(s.Rule));
        var decides = answer.Rules.FirstOrDefault(s => s.Rule.Id == answer.DecidingRule);
        text.Append(decides is null ? "  No rule covers all of its traffic" : $"  {(answer.IsEnginePaused ? "Would be decided" : "Decided")} by {names[decides.Rule.Id]}");
        if (decides?.State is RuleState.DataCapBlocks or RuleState.DataCapSlows)
            text.Append($": {StateOf(decides, names)}");
        text.AppendLine();

        int others = 0;
        foreach (var standing in answer.Rules)
        {
            if (standing == decides)
                continue;
            if (standing.State == RuleState.OtherProgram && !IsAnotherCopy(standing.Rule, answer.ProcessName))
                others++;
            else
                text.AppendLine($"  {names[standing.Rule.Id]}: {StateOf(standing, names)}");
        }
        if (others > 0)
            text.AppendLine(others == 1 ? "  1 rule is for another program" : $"  {others} rules are for other programs");
    }

    private static string StateOf(RuleStanding standing, Dictionary<Guid, string> names) => standing.State switch
    {
        RuleState.Applies when standing.Rule.HasConnectionFilters => "On, for the connections it names",
        // Something else decides, and this one still counts: a used-up cap slows each process on its own.
        RuleState.Applies => "On, for all of the program's processes together",
        RuleState.DataCapBlocks => "Blocked, data cap used up",
        RuleState.DataCapSlows => $"At most {ByteFormatting.FormatRate(standing.Rule.Quota?.ThrottleBytesPerSecond ?? 0)}, data cap used up",
        RuleState.Off => "Off",
        RuleState.Expired => "Expired",
        RuleState.OtherProfile => $"Other profile ({standing.Rule.ProfileName})",
        RuleState.Waiting => standing.StartsAt is { } start
            ? $"Waiting for {RuleStandings.WhenText(start, DateTime.Now, CultureInfo.CurrentCulture)}"
            : "Outside its hours",
        RuleState.NetworkUnknown => "Network unknown",
        RuleState.OtherNetwork => $"Other network (only on {string.Join(", ", standing.Rule.NetworkNames ?? [])})",
        RuleState.NotMetered => "Not metered",
        RuleState.NeedsServiceName => "Needs a service name, since svchost runs many",
        RuleState.Overridden => standing.OverriddenBy is { } winner && names.TryGetValue(winner, out var name)
            ? $"Overridden by {name}"
            : "Overridden",
        RuleState.PublisherRenamed => $"Now signed as {standing.NewPublisher!.Name}",
        RuleState.PublisherRenameUnconfirmed => $"Now signed as {standing.NewPublisher!.Name} (name change unconfirmed)",
        RuleState.OtherPublisher => $"Not signed by {standing.Rule.PublisherFilter}, or not checked yet",
        RuleState.OtherProgram => $"For another copy, {standing.Rule.ProcessPath}",
        _ => standing.State.ToString()
    };

    /// <summary>A rule on a file of the same name somewhere else, like the folder an older version ran from.</summary>
    private static bool IsAnotherCopy(BandwidthRule rule, string processName) =>
        rule.ServiceName is null && rule.ProcessPath is { } path
        && processName.Equals(ProcessNames.Normalize(Path.GetFileName(path)), StringComparison.OrdinalIgnoreCase);

    private static string NameOf(BandwidthRule rule)
    {
        var target = rule.ServiceName ?? rule.ProcessPath ?? rule.ProcessName ?? "";
        var name = string.IsNullOrWhiteSpace(rule.Name) ? target : rule.Name;
        return $"\"{name}\" ({rule.Action.ToString().ToLowerInvariant()})";
    }
}
