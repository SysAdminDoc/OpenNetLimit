namespace OpenNetLimit.Core.Models;

/// <summary>
/// How an app shares the whole-PC limit once traffic fills it. Apps that want more than the
/// limit allows split it by weight. An app alone, or one using less than its share, gets what it
/// asks for. Without a whole-PC limit there's nothing to share and it changes nothing.
/// </summary>
public enum TrafficPriority
{
    Low = -1,
    Normal = 0,
    High = 1
}

public static class TrafficPriorities
{
    /// <summary>The weight an app's share goes by. Each step is four times the one below it.</summary>
    public static int WeightOf(TrafficPriority priority) => priority switch
    {
        TrafficPriority.Low => 1,
        TrafficPriority.High => 16,
        _ => 4
    };
}
