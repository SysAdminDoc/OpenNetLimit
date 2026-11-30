using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>What Set limit or Remove limit did, worded for the Applications card.</summary>
internal sealed record LimitOutcome(string Message, bool IsError);

/// <summary>
/// Set limit and Remove limit from the app list. Each reads the rules, sends its change and words
/// what the service answered: what changed, or why it didn't.
/// </summary>
internal sealed class AppLimitActions(Func<string, Task<string?>> send)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    /// <summary>
    /// Limits the program, or the service when <paramref name="serviceName"/> names one in a
    /// svchost. Changes the rule the service applies to it when there is one, else adds one.
    /// <paramref name="processPath"/> lets a svchost copy outside Windows' folders be limited by
    /// its path.
    /// </summary>
    public async Task<LimitOutcome> SetAsync(string processName, long downloadBytesPerSec, long uploadBytesPerSec,
        string? serviceName = null, string? processPath = null)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);

        var rule = LimitMenu.ExistingLimit(rules, processName, serviceName, processPath);
        var isNew = rule is null;
        if (rule is null)
        {
            rule = LimitMenu.NewLimit(processName, serviceName, downloadBytesPerSec, uploadBytesPerSec, processPath);
        }
        else
        {
            rule.DownloadBytesPerSecond = downloadBytesPerSec;
            rule.UploadBytesPerSecond = uploadBytesPerSec;
            // Both rates come from the dialog, 0 for no limit that way. A rule kept on one
            // direction would ignore the other one typed in.
            rule.Direction = RuleDirection.Both;
        }

        var command = (isNew ? "ADD_RULE " : "UPDATE_RULE ") + JsonSerializer.Serialize(rule, JsonOptions);
        if (RulesViewModel.WriteErrorOf(await send(command)) is { } error)
            return Failed(error);
        return Done(isNew ? "AppLimit_Set" : "AppLimit_Changed", RuleRow.TargetOf(rule), RuleRow.LimitOf(rule));
    }

    /// <summary>Removes the rules on the program and on any service running in it.</summary>
    public async Task<LimitOutcome> RemoveAsync(string processName, IReadOnlyList<string>? services = null,
        string? processPath = null)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);

        var targets = LimitMenu.RulesFor(rules, processName, services, processPath).ToList();
        if (targets.Count == 0)
            return Done("AppLimit_NothingToRemove", processName);

        var removed = new List<BandwidthRule>();
        var refused = new List<BandwidthRule>();
        string? firstError = null;
        foreach (var rule in targets)
        {
            if (RulesViewModel.WriteErrorOf(await send($"REMOVE_RULE {rule.Id}")) is { } error)
            {
                firstError ??= error;
                refused.Add(rule);
            }
            else
            {
                removed.Add(rule);
            }
        }

        if (firstError is null)
            return Done(removed.Count == 1 ? "AppLimit_Removed" : "AppLimit_RemovedMany", Names(removed));
        if (removed.Count == 0)
            return Failed(firstError);
        return new LimitOutcome(
            LocalizationManager.Format("AppLimit_RemovedSome", Names(removed), Names(refused), firstError),
            IsError: true);
    }

    /// <summary>The rules the service has, or why they couldn't be read.</summary>
    private async Task<(List<BandwidthRule>? Rules, string Error)> ReadRulesAsync()
    {
        var reply = await send("RULES");
        if (RulesViewModel.ErrorOf(reply) is { } error)
            return (null, error);
        try
        {
            if (JsonSerializer.Deserialize<List<BandwidthRule?>>(reply!, JsonOptions) is { } rules)
                return (rules.OfType<BandwidthRule>().ToList(), string.Empty);
        }
        catch (JsonException)
        {
            // Not a rule list: said below, the same as no answer.
        }
        return (null, LocalizationManager.Text("Rules_NoService"));
    }

    private static string Names(IEnumerable<BandwidthRule> rules) =>
        string.Join(", ", rules.Select(RuleRow.TargetOf).Distinct(StringComparer.CurrentCultureIgnoreCase));

    private static LimitOutcome Done(string key, params object[] args) =>
        new(LocalizationManager.Format(key, args), IsError: false);

    private static LimitOutcome Failed(string error) => new(error, IsError: true);
}
