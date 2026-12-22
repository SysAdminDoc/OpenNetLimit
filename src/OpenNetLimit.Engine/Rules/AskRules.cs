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
}
