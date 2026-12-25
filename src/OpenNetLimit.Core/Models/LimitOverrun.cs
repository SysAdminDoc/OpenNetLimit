namespace OpenNetLimit.Core.Models;

/// <summary>One time a limit didn't hold: an app moved data well past it for 10 seconds or more.</summary>
public sealed record LimitOverrun
{
    /// <summary>When it was noticed (UTC), 10 seconds or more after it began.</summary>
    public DateTime Time { get; init; }

    public string ProcessName { get; init; } = string.Empty;

    /// <summary>The rule whose limit didn't hold, null when no rule covers the whole app any more.</summary>
    public Guid? RuleId { get; init; }

    public string? RuleName { get; init; }

    /// <summary>Which way it was over.</summary>
    public RuleDirection Direction { get; init; }

    public long LimitBytesPerSecond { get; init; }

    /// <summary>What everything under the limit moved a second, on average since it went over.</summary>
    public long MeasuredBytesPerSecond { get; init; }

    /// <summary>The network adapter the app's busiest connection was on, null when it couldn't be read.</summary>
    public string? Adapter { get; init; }
}
