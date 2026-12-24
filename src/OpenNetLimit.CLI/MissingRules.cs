using System.Text.Json;
using System.Text.Json.Nodes;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;

namespace OpenNetLimit.CLI;

/// <summary>
/// <c>onl rules missing</c> and <c>onl rules remove --missing</c>: the rules on a program that
/// isn't on this PC any more. It looks on this PC's own drives, so not at another one's rules.
/// </summary>
internal static class MissingRules
{
    internal delegate Task<(bool Succeeded, string Body)> Send(HttpMethod method, string path, string? body);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    /// <summary>Prints them the way <c>onl rules list</c> prints every rule.</summary>
    public static async Task<int> ListAsync(bool onThisPc, Send send, Action<string> print, TextWriter error,
        Func<BandwidthRule, bool>? isGone = null)
    {
        if (await FindAsync(onThisPc, send, error, isGone) is not { } missing)
            return 1;
        print(new JsonArray([.. missing.Select(rule => rule.Json.DeepClone())]).ToJsonString());
        return 0;
    }

    public static async Task<int> RemoveAsync(bool onThisPc, Send send, TextWriter output, TextWriter error,
        Func<BandwidthRule, bool>? isGone = null)
    {
        if (await FindAsync(onThisPc, send, error, isGone) is not { } missing)
            return 1;
        if (missing.Count == 0)
        {
            output.WriteLine("No rule's program is missing.");
            return 0;
        }
        foreach (var (rule, _) in missing)
        {
            var (succeeded, body) = await send(HttpMethod.Delete, $"/api/v1/rules/{rule.Id}", null);
            if (!succeeded)
            {
                error.WriteLine($"Error: couldn't remove the rule on {rule.ProcessPath}: {body}");
                return 1;
            }
            output.WriteLine($"Removed the rule on {rule.ProcessPath}");
        }
        return 0;
    }

    private static async Task<List<(BandwidthRule Rule, JsonNode Json)>?> FindAsync(bool onThisPc, Send send, TextWriter error,
        Func<BandwidthRule, bool>? isGone)
    {
        if (!onThisPc)
        {
            error.WriteLine("Error: this looks for programs on this PC, so OPENNETLIMIT_API_URL has to point at the service here, like http://127.0.0.1:47719. "
                + "For another PC's rules, run it there.");
            return null;
        }
        var (succeeded, body) = await send(HttpMethod.Get, "/api/v1/rules", null);
        if (!succeeded)
        {
            error.WriteLine(body);
            return null;
        }
        try
        {
            return JsonNode.Parse(body)!.AsArray().OfType<JsonNode>()
                .Select(json => (Rule: json.Deserialize<BandwidthRule>(JsonOptions)!, Json: json))
                .Where(rule => (isGone ?? MissingPrograms.IsGone)(rule.Rule)).ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            error.WriteLine($"Error: the service's rules couldn't be read: {ex.Message}");
            return null;
        }
    }
}
