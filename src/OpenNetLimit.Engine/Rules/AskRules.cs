using OpenNetLimit.Core.Models;

namespace OpenNetLimit.Engine.Rules;

/// <summary>The rule an answer in Ask mode adds.</summary>
public static class AskRules
{
    /// <summary>
    /// A rule on the program by name and path, so another program going by the same name is still
    /// asked about. Not for <see cref="AskChoice.AllowOnce"/>, which adds no rule.
    /// </summary>
    public static BandwidthRule RuleFor(AskPrompt prompt, AskAnswer answer)
    {
        var useWildcard = answer.UseWildcardPath && !string.IsNullOrWhiteSpace(prompt.SuggestedWildcardPath);
        var targetPath = useWildcard
            ? prompt.SuggestedWildcardPath
            : (string.IsNullOrWhiteSpace(prompt.ProcessPath) ? null : prompt.ProcessPath);
        var publisherFilter = !string.IsNullOrWhiteSpace(answer.PublisherFilter)
            ? answer.PublisherFilter.Trim()
            : (useWildcard && !string.IsNullOrWhiteSpace(prompt.VerifiedPublisher) ? prompt.VerifiedPublisher.Trim() : null);

        var rule = new BandwidthRule
        {
            Name = prompt.ProcessName,
            ProcessName = prompt.ProcessName,
            ProcessPath = targetPath,
            PublisherFilter = publisherFilter,
            Direction = RuleDirection.Both,
            ActiveUntil = answer.ActiveUntil is { } until
                ? (until.Kind == DateTimeKind.Local ? until.ToUniversalTime() : DateTime.SpecifyKind(until, DateTimeKind.Utc))
                : null
        };
        switch (answer.Choice)
        {
            case AskChoice.Allow:
                rule.Action = RuleAction.Allow;
                break;
            case AskChoice.Block:
                rule.Action = RuleAction.Block;
                break;
            case AskChoice.Limit:
                long download = Math.Max(answer.DownloadBytesPerSecond, 0);
                long upload = Math.Max(answer.UploadBytesPerSecond, 0);
                if (download == 0 && upload == 0)
                    throw new ArgumentException("Give a download or upload limit, or choose Allow.", nameof(answer));
                rule.Action = RuleAction.Limit;
                rule.DownloadBytesPerSecond = download;
                rule.UploadBytesPerSecond = upload;
                break;
            default:
                throw new ArgumentException($"{answer.Choice} adds no rule.", nameof(answer));
        }
        return rule;
    }

    /// <summary>
    /// Whether <paramref name="older"/> is an answer about the same program that ran out, which
    /// <paramref name="answer"/> takes the place of. Allowing a program for an hour each day would
    /// otherwise leave another dead rule in the list every time. One the user added to since, with
    /// hours or a data cap, stays.
    /// </summary>
    public static bool Replaces(BandwidthRule answer, BandwidthRule older) =>
        older.Enabled && older.IsExpired()
        && older.ProcessName is not null && older.Name == older.ProcessName
        && string.Equals(older.ProcessName, answer.ProcessName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(older.ProcessPath, answer.ProcessPath, StringComparison.OrdinalIgnoreCase)
        && older.ServiceName is null && !older.HasConnectionFilters
        && older.Schedule is null && older.Quota is null && !older.MeteredOnly
        && older.NetworkNames is not { Length: > 0 } && string.IsNullOrWhiteSpace(older.GroupName)
        && string.IsNullOrWhiteSpace(older.ProfileName);
}
