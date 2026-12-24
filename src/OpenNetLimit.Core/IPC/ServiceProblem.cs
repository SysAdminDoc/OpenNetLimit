using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenNetLimit.Core.IPC;

/// <summary>What a <see cref="ServiceProblem"/> is about. A later service can have more of them.</summary>
public static class ServiceProblemKinds
{
    /// <summary>A change is in force, but its file couldn't be written, so a restart loses it.</summary>
    public const string Change = "change";

    /// <summary>How much of the data caps is used couldn't be written.</summary>
    public const string QuotaUse = "quotaUse";

    /// <summary>What apps used couldn't be written to the traffic history.</summary>
    public const string History = "history";

    /// <summary>Traffic the PC routes for others can't be read, so the whole-PC limit leaves it out.</summary>
    public const string RoutedTraffic = "routedTraffic";
}

/// <summary>
/// Something that went wrong beside what the service was asked: a change that's in force but
/// couldn't be saved, or work it does on its own that failed.
/// </summary>
public sealed record ServiceProblem
{
    /// <summary>The field the reply to a change has when the change couldn't be saved.</summary>
    public const string NotSavedField = "notSaved";

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>One of <see cref="ServiceProblemKinds"/>.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>The file that couldn't be written, with its folder. Null when it isn't about a file.</summary>
    public string? File { get; init; }

    /// <summary>Why, in the words Windows or the service gave.</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>The whole of it as a sentence, for <c>onl</c> and scripts. The app words it in its own language.</summary>
    public string Message { get; init; } = string.Empty;

    public static ServiceProblem Of(string kind, string? file, string reason) => new()
    {
        Kind = kind,
        File = file,
        Reason = reason,
        Message = kind switch
        {
            ServiceProblemKinds.QuotaUse =>
                $"How much of each data cap is used couldn't be saved to {file}, so a restart would bring back an older count: {reason}",
            ServiceProblemKinds.History =>
                $"What apps used couldn't be written to {file}, so the history leaves it out: {reason}",
            ServiceProblemKinds.RoutedTraffic =>
                $"Traffic this PC passes on for other devices doesn't count toward the whole-PC limit, because it couldn't be watched: {reason}",
            _ => $"What you changed is in force but couldn't be saved to {file}, so a restart will lose it: {reason}"
        }
    };

    /// <summary>
    /// Why the change a reply answers couldn't be saved, or null when it was. Also null when the
    /// service is older than this field, and when the reply isn't JSON.
    /// </summary>
    public static ServiceProblem? NotSavedIn(string? reply)
    {
        if (reply is null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(NotSavedField, out var problem)
                && problem.ValueKind == JsonValueKind.Object
                    ? problem.Deserialize<ServiceProblem>(ReadOptions)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The reply with nothing in it but what the service sends when the change was saved, for a
    /// reader that turns down fields it doesn't know.
    /// </summary>
    public static string WithoutNotSaved(string reply)
    {
        if (NotSavedIn(reply) is null)
            return reply;
        var body = JsonNode.Parse(reply)!.AsObject();
        body.Remove(NotSavedField);
        return body.ToJsonString();
    }
}
