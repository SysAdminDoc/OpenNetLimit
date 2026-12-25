using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>What a change from the app list did, worded for the Applications card.</summary>
/// <param name="LastWrite">
/// The service's reply to the last change it made, null when nothing was sent. It says whether the
/// change was saved, and a save has the changes before it in it too.
/// </param>
internal sealed record LimitOutcome(string Message, bool IsError, string? LastWrite = null);

/// <summary>
/// One app a change from the right-click menu goes to: its name for the message, why it's left
/// alone when it is (a Windows process, say), and the change itself.
/// </summary>
internal sealed record AppChange(string Name, string? LeftAlone, Func<Task<LimitOutcome>> Change);

/// <summary>
/// The changes the app list makes: limits, blocks and priority. Each reads the rules, sends its
/// change and words what the service answered: what changed, or why it didn't.
/// <c>status</c> is the service's last status, which says the network the PC is on,
/// so a rule for another network isn't taken for the one in force.
/// </summary>
internal sealed class AppLimitActions(Func<string, Task<string?>> send, Func<DiagnosticInfo?>? status = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    private DiagnosticInfo? Status => status?.Invoke();

    /// <summary>
    /// Limits the program, or the service when <paramref name="serviceName"/> names one in a
    /// svchost. Changes the rule the service applies to it when there is one, else adds one.
    /// <paramref name="processPath"/> lets a svchost copy outside Windows' folders be limited by
    /// its path. A rule deleted somewhere else meanwhile is added again. A null rate leaves that
    /// direction at what the rule says, which isn't what the row shows while a used-up data cap
    /// slows the app down.
    /// </summary>
    public Task<LimitOutcome> SetAsync(string processName, long? downloadBytesPerSec, long? uploadBytesPerSec,
        string? serviceName = null, string? processPath = null, bool setActiveUntil = false, DateTime? activeUntil = null) =>
        AgainIfGoneAsync(() => SetOnceAsync(processName, downloadBytesPerSec, uploadBytesPerSec, serviceName, processPath,
            setActiveUntil, activeUntil), processName);

    /// <summary>
    /// The limits in force on the program and on the services in it, for the Set limit dialog to
    /// start from: give it a service's name, or null for the program. A wider rule's limit (one on
    /// the program's folder, say) counts when that's the one holding it, as on its row. The error
    /// instead when the rules can't be read: a dialog that opened at 0 would take a limit off.
    /// </summary>
    public async Task<(Func<string?, BandwidthRule?>? Limits, LimitOutcome? Error)> ReadLimitsAsync(string processName, string? processPath)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return (null, Failed(readError));
        return (service =>
        {
            var services = service is null ? null : new[] { service };
            return LimitMenu.Deciding(rules, processName, processPath, services, Status) is { Action: RuleAction.Limit } deciding
                ? deciding
                : LimitMenu.ExistingLimit(rules, processName, service, processPath, Status);
        }, null);
    }

    /// <summary>The rate a Limit rule holds the direction to, 0 for none.</summary>
    internal static long RateOf(BandwidthRule? rule, RuleDirection direction) =>
        rule is not { Action: RuleAction.Limit } || rule.Direction != RuleDirection.Both && rule.Direction != direction ? 0
        : direction == RuleDirection.Download ? rule.DownloadBytesPerSecond : rule.UploadBytesPerSecond;

    private async Task<LimitOutcome> SetOnceAsync(string processName, long? downloadBytesPerSec, long? uploadBytesPerSec,
        string? serviceName, string? processPath, bool setActiveUntil, DateTime? activeUntil)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);

        var services = serviceName is null ? null : new[] { serviceName };
        var rule = LimitMenu.ExistingLimit(rules, processName, serviceName, processPath, Status);
        var hadLimit = rule is not null;
        // An Allow rule of the program's own (one that only set its priority, say) turns into the limit.
        rule ??= serviceName is null ? OwnInForce(rules, processName, processPath, RuleAction.Allow) : null;
        var deciding = LimitMenu.Deciding(rules, processName, processPath, services, Status);
        // The row shows the deciding rule's rates, so those are the ones left alone.
        var shown = deciding is { Action: RuleAction.Limit } ? deciding : rule;
        long down = downloadBytesPerSec ?? RateOf(shown, RuleDirection.Download);
        long up = uploadBytesPerSec ?? RateOf(shown, RuleDirection.Upload);
        // A limit for an hour is used again once it has run out. Each new one would leave another
        // dead rule in the list. Behind a block it's added new, since its old place could be ahead.
        if (rule is null && deciding is not { Action: RuleAction.Block })
        {
            rule = LimitMenu.RanOut(rules, processName, serviceName, processPath, Status);
            if (rule is not null)
            {
                rule.ActiveUntil = null;
                rule.TrafficPriority = deciding?.TrafficPriority ?? rule.TrafficPriority;
                rule.SkipPcLimit = deciding?.SkipPcLimit ?? rule.SkipPcLimit;
            }
        }
        var isNew = rule is null;
        if (rule is null)
        {
            rule = LimitMenu.NewLimit(processName, serviceName, down, up, processPath);
            // Keeps the priority the rule deciding for the program gave it, whether the whole-PC
            // limit leaves it out, whether each process has the limit to itself, and whether the
            // programs it starts follow it.
            rule.TrafficPriority = deciding?.TrafficPriority ?? TrafficPriority.Normal;
            rule.SkipPcLimit = deciding?.SkipPcLimit ?? false;
            rule.LimitEachProcess = deciding?.LimitEachProcess ?? false;
            rule.IncludeChildren = deciding is { IncludeChildren: true } && rule.CanIncludeChildren;
        }
        else
        {
            rule.Action = RuleAction.Limit;
            rule.DownloadBytesPerSecond = down;
            rule.UploadBytesPerSecond = up;
            // Both rates come from the dialog, 0 for no limit that way. A rule kept on one
            // direction would ignore the other one typed in.
            rule.Direction = RuleDirection.Both;
        }
        if (setActiveUntil)
            rule.ActiveUntil = activeUntil;
        // A wider rule deciding for the program (one on its folder, say) would leave the limit
        // unused, so it goes ahead of that. Never ahead of a block, which would let the program out.
        if (deciding is not null && !ReferenceEquals(deciding, rule))
        {
            if (deciding.Action != RuleAction.Block)
                rule.Priority = LimitMenu.OrderAbove(rules, processName, processPath, services);
            else if (isNew)
                rule.Priority = deciding.Priority;
        }

        var command = (isNew ? "ADD_RULE " : "UPDATE_RULE ") + JsonSerializer.Serialize(rule, JsonOptions);
        var reply = await send(command);
        if (!isNew && RulesViewModel.IsRuleGone(reply))
            return RuleGone;
        if (RulesViewModel.WriteErrorOf(reply) is { } error)
            return Failed(error);
        return Done(hadLimit ? "AppLimit_Changed" : "AppLimit_Set", RuleRow.TargetOf(rule), RuleRow.LimitOf(rule)) with { LastWrite = reply };
    }

    /// <summary>
    /// Takes the limit off the program from the row: its own Limit rule goes, or turns into an
    /// Allow rule when it carries a priority, leaves the program out of the whole-PC limit or a
    /// wider rule (one on its folder, say) would limit the program once it's gone. A limit from a
    /// wider rule alone is lifted by an Allow rule of its own ahead of it. Blocks stay; Unblock is
    /// for those.
    /// </summary>
    public async Task<LimitOutcome> ClearLimitAsync(string processName, string? processPath)
    {
        var outcome = await ClearLimitOnceAsync(processName, processPath, "AppLimit_NothingToRemove");
        if (!ReferenceEquals(outcome, RuleGone))
            return outcome;
        // Deleting the rule somewhere else took its limit off. A wider rule's limit is still lifted
        // from the rules as they are now, and with none, the line says the rule went elsewhere.
        outcome = await ClearLimitOnceAsync(processName, processPath, "Rules_Gone");
        return ReferenceEquals(outcome, RuleGone) ? Done("Rules_Gone", processName) : outcome;
    }

    /// <param name="nothingLeftKey">What to say when no limit is left to take off.</param>
    private async Task<LimitOutcome> ClearLimitOnceAsync(string processName, string? processPath, string nothingLeftKey)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);

        var own = LimitMenu.ExistingLimit(rules, processName, serviceName: null, processPath, Status);
        var deciding = LimitMenu.Deciding(rules, processName, processPath, status: Status);
        var widerLimit = own is not null
            && LimitMenu.Deciding(rules.Where(r => !ReferenceEquals(r, own)).ToList(), processName, processPath, status: Status) is { Action: RuleAction.Limit };
        string command;
        if (own is not null && (own.TrafficPriority != TrafficPriority.Normal || own.SkipPcLimit || widerLimit))
        {
            own.Action = RuleAction.Allow;
            // Ahead of the wider limit it sat behind, but never ahead of a block.
            if (widerLimit && !ReferenceEquals(own, deciding) && deciding is not { Action: RuleAction.Block })
                own.Priority = LimitMenu.OrderAbove(rules, processName, processPath);
            command = "UPDATE_RULE " + JsonSerializer.Serialize(own, JsonOptions);
        }
        else if (own is not null)
        {
            command = $"REMOVE_RULE {own.Id}";
        }
        else if (deciding is { Action: RuleAction.Limit })
        {
            var allow = LimitMenu.NewOwn(processName, processPath, RuleAction.Allow);
            allow.Priority = LimitMenu.OrderAbove(rules, processName, processPath);
            allow.TrafficPriority = deciding.TrafficPriority;
            allow.SkipPcLimit = deciding.SkipPcLimit;
            allow.LimitEachProcess = deciding.LimitEachProcess;
            allow.IncludeChildren = deciding.IncludeChildren && allow.CanIncludeChildren;
            command = "ADD_RULE " + JsonSerializer.Serialize(allow, JsonOptions);
        }
        else
        {
            return Done(nothingLeftKey, processName);
        }

        var reply = await send(command);
        if (command.StartsWith("UPDATE_RULE ", StringComparison.Ordinal) && RulesViewModel.IsRuleGone(reply))
            return RuleGone;
        if (RulesViewModel.WriteErrorOf(reply) is { } error)
            return Failed(error);
        return Done("AppLimit_Removed", own is null ? processName : RuleRow.TargetOf(own)) with { LastWrite = reply };
    }

    /// <summary>
    /// Cuts the program off with a Block rule of its own, ahead of every rule that reaches it. Its
    /// limit stays, so it's back once the program is unblocked.
    /// </summary>
    public async Task<LimitOutcome> BlockAsync(string processName, string? processPath)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);
        if (LimitMenu.Deciding(rules, processName, processPath, status: Status) is { Action: RuleAction.Block })
            return Done("AppLimit_AlreadyBlocked", processName);

        var block = LimitMenu.NewOwn(processName, processPath, RuleAction.Block);
        block.Priority = LimitMenu.OrderAbove(rules, processName, processPath);
        var reply = await send("ADD_RULE " + JsonSerializer.Serialize(block, JsonOptions));
        if (RulesViewModel.WriteErrorOf(reply) is { } error)
            return Failed(error);
        return Done("AppLimit_Blocked", RuleRow.TargetOf(block)) with { LastWrite = reply };
    }

    /// <summary>
    /// Lets the program connect again: its own Block rules go. When something would still hold it
    /// back (a wider Block rule, or Ask mode with no rule left on it), a rule of its own goes
    /// ahead of that: its Limit rule when it has one, so the limit is back, else an Allow rule.
    /// A rule deleted somewhere else meanwhile means working that out again.
    /// </summary>
    public Task<LimitOutcome> UnblockAsync(string processName, string? processPath, bool askMode) =>
        AgainIfGoneAsync(() => UnblockOnceAsync(processName, processPath, askMode), processName);

    private async Task<LimitOutcome> UnblockOnceAsync(string processName, string? processPath, bool askMode)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);

        var program = ProcessNames.Normalize(processName) ?? processName;
        // The blocks cutting off all of the program's traffic now. One on a port or an address, or
        // one outside its hours, isn't what the row shows, so it stays as the user set it.
        var ownBlocks = rules.Where(r => r.Action == RuleAction.Block && !r.HasConnectionFilters && LimitMenu.InForce(r, Status)
            && LimitMenu.IsOwn(r, processName, processPath)).ToList();
        var rest = rules.Except(ownBlocks).ToList();
        var deciding = LimitMenu.Deciding(rest, processName, processPath, status: Status);
        bool stillHeld = deciding is { Action: RuleAction.Block }
            || askMode && !rest.Any(r => AnswersAskMode(r, program, processPath));
        if (ownBlocks.Count == 0 && !stillHeld)
        {
            // Nothing but a used-up data cap cuts it off, and that lifts only when the cap resets.
            return deciding is { Action: RuleAction.Limit, Quota.OnExceeded: QuotaAction.Block }
                ? Failed(LocalizationManager.Format("AppLimit_QuotaBlocked", processName))
                : Done("AppLimit_NotBlocked", processName);
        }

        var commands = new List<string>();
        if (stillHeld)
        {
            var order = LimitMenu.OrderAbove(rest, processName, processPath);
            if (OwnInForce(rest, processName, processPath, RuleAction.Limit) is { } limit)
            {
                limit.Priority = order;
                commands.Add("UPDATE_RULE " + JsonSerializer.Serialize(limit, JsonOptions));
            }
            else if (ownBlocks.Count > 0)
            {
                // The Block rule becomes the Allow rule, which keeps it where the user put it in the list.
                var allow = ownBlocks[0];
                ownBlocks.RemoveAt(0);
                allow.Action = RuleAction.Allow;
                allow.Enabled = true;
                allow.Priority = order;
                commands.Add("UPDATE_RULE " + JsonSerializer.Serialize(allow, JsonOptions));
            }
            else
            {
                var allow = LimitMenu.NewOwn(processName, processPath, RuleAction.Allow);
                allow.Priority = order;
                commands.Add("ADD_RULE " + JsonSerializer.Serialize(allow, JsonOptions));
            }
        }
        commands.AddRange(ownBlocks.Select(r => $"REMOVE_RULE {r.Id}"));

        string? reply = null;
        foreach (var command in commands)
        {
            // An update comes first, so a rule deleted elsewhere is found before anything changed.
            reply = await send(command);
            if (command.StartsWith("UPDATE_RULE ", StringComparison.Ordinal) && RulesViewModel.IsRuleGone(reply))
                return RuleGone;
            if (RulesViewModel.WriteErrorOf(reply) is { } error)
                return Failed(error);
        }
        return Done("AppLimit_Unblocked", processName) with { LastWrite = reply };
    }

    /// <summary>Sets how the program shares the whole-PC limit.</summary>
    public Task<LimitOutcome> SetPriorityAsync(string processName, string? processPath, TrafficPriority priority,
        bool askMode = false) =>
        AgainIfGoneAsync(() => ChangeShareOnceAsync(processName, processPath, askMode,
            rule => (rule?.TrafficPriority ?? TrafficPriority.Normal) == priority, rule => rule.TrafficPriority = priority,
            Done("AppLimit_Priority", processName, PriorityName(priority)),
            "AppLimit_PriorityWhileBlocked", "AppLimit_PriorityAskFirst"), processName);

    /// <summary>Leaves the program out of the whole-PC limit, or puts it back under it.</summary>
    public Task<LimitOutcome> SetSkipPcLimitAsync(string processName, string? processPath, bool skip,
        bool askMode = false) =>
        AgainIfGoneAsync(() => ChangeShareOnceAsync(processName, processPath, askMode,
            rule => (rule?.SkipPcLimit ?? false) == skip, rule => rule.SkipPcLimit = skip,
            Done(skip ? "AppLimit_LeftOut" : "AppLimit_PutBack", processName),
            "AppLimit_LeftOutWhileBlocked", "AppLimit_LeftOutAskFirst"), processName);

    /// <summary>
    /// Changes how the program shares the whole-PC limit. The rule that decides for it carries
    /// that: its own Limit or Allow rule changes, a wider one is copied into a rule of its own
    /// ahead of it (so the other programs it covers keep theirs), and with no rule an Allow rule
    /// of its own holds it. In Ask mode a program with no rule is waiting on its prompt, and an
    /// Allow rule would answer that for the user, so the prompt comes first. A rule deleted
    /// somewhere else meanwhile means going by the rules as they are now.
    /// </summary>
    private async Task<LimitOutcome> ChangeShareOnceAsync(string processName, string? processPath, bool askMode,
        Func<BandwidthRule?, bool> hasIt, Action<BandwidthRule> change, LimitOutcome done, string whileBlockedKey,
        string askFirstKey)
    {
        var (rules, readError) = await ReadRulesAsync();
        if (rules is null)
            return Failed(readError);

        var deciding = LimitMenu.Deciding(rules, processName, processPath, status: Status);
        if (deciding is { Action: RuleAction.Block })
            return Failed(LocalizationManager.Format(whileBlockedKey, processName));
        if (hasIt(deciding))
            return done;
        if (deciding is null && askMode)
        {
            var program = ProcessNames.Normalize(processName) ?? processName;
            if (!rules.Any(r => AnswersAskMode(r, program, processPath)))
                return Failed(LocalizationManager.Format(askFirstKey, processName));
        }

        string command;
        if (deciding is not null && LimitMenu.IsOwn(deciding, processName, processPath))
        {
            change(deciding);
            command = "UPDATE_RULE " + JsonSerializer.Serialize(deciding, JsonOptions);
        }
        else
        {
            var own = LimitMenu.NewOwn(processName, processPath, deciding?.Action ?? RuleAction.Allow);
            if (deciding is not null)
            {
                // The copy limits the program just as the wider rule did, and when it did: the same
                // rates, hours, dates, networks, profile and data cap. Without the network, say, a
                // limit for metered connections would hold the program back at home as well.
                own.Direction = deciding.Direction;
                own.DownloadBytesPerSecond = deciding.DownloadBytesPerSecond;
                own.UploadBytesPerSecond = deciding.UploadBytesPerSecond;
                own.LimitEachProcess = deciding.LimitEachProcess;
                own.IncludeChildren = deciding.IncludeChildren && own.CanIncludeChildren;
                own.TrafficPriority = deciding.TrafficPriority;
                own.SkipPcLimit = deciding.SkipPcLimit;
                own.Schedule = deciding.Schedule;
                own.ActiveFrom = deciding.ActiveFrom;
                own.ActiveUntil = deciding.ActiveUntil;
                own.MeteredOnly = deciding.MeteredOnly;
                own.NetworkNames = deciding.NetworkNames;
                own.ProfileName = deciding.ProfileName;
                own.Quota = deciding.Quota;
            }
            change(own);
            own.Priority = LimitMenu.OrderAbove(rules, processName, processPath);
            command = "ADD_RULE " + JsonSerializer.Serialize(own, JsonOptions);
        }

        var reply = await send(command);
        if (command.StartsWith("UPDATE_RULE ", StringComparison.Ordinal) && RulesViewModel.IsRuleGone(reply))
            return RuleGone;
        if (RulesViewModel.WriteErrorOf(reply) is { } error)
            return Failed(error);
        return done with { LastWrite = reply };
    }

    /// <summary>
    /// Whether the rule keeps Ask mode from asking about the program, by the service's own test: it's
    /// on, hasn't run out, belongs to the active profile and names the program, connection filters or not.
    /// </summary>
    private bool AnswersAskMode(BandwidthRule rule, string program, string? processPath) =>
        rule.Enabled && !rule.IsExpired() && (Status is not { } now || rule.AppliesInProfile(now.ActiveProfile))
        && rule.MatchesProcessIgnoringPublisher(program, processPath);

    /// <summary>The priority's name in the language shown.</summary>
    public static string PriorityName(TrafficPriority priority) => LocalizationManager.Text(priority switch
    {
        TrafficPriority.Low => "Priority_Low",
        TrafficPriority.High => "Priority_High",
        _ => "Priority_Normal"
    });

    /// <summary>
    /// The program's own rule with this action that's in force for all of its traffic, first in
    /// match order. One on a port or an address covers only those connections.
    /// </summary>
    private BandwidthRule? OwnInForce(IEnumerable<BandwidthRule> rules, string processName, string? processPath,
        RuleAction action) =>
        rules.FirstOrDefault(r => r.Action == action && !r.HasConnectionFilters && LimitMenu.InForce(r, Status)
            && LimitMenu.IsOwn(r, processName, processPath));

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
        string? lastWrite = null;
        foreach (var rule in targets)
        {
            var reply = await send($"REMOVE_RULE {rule.Id}");
            if (RulesViewModel.WriteErrorOf(reply) is { } error)
            {
                firstError ??= error;
                refused.Add(rule);
            }
            else
            {
                lastWrite = reply;
                removed.Add(rule);
            }
        }

        if (firstError is null)
            return Done(removed.Count == 1 ? "AppLimit_Removed" : "AppLimit_RemovedMany", Names(removed)) with { LastWrite = lastWrite };
        if (removed.Count == 0)
            return Failed(firstError);
        return new LimitOutcome(
            LocalizationManager.Format("AppLimit_RemovedSome", Names(removed), Names(refused), firstError),
            IsError: true, lastWrite);
    }

    /// <summary>
    /// Makes the same change on each app selected in the list, one after another, and says it in
    /// one line. One app says what its own change said. Several say which changed, with
    /// <paramref name="manyKey"/> ({0} the apps, {1} <paramref name="detail"/>), or which did and
    /// which didn't, with <paramref name="someKey"/> ({0} changed, {1} not, {2} the first reason).
    /// An app with a reason to be left alone isn't sent anything, and counts as one that didn't.
    /// </summary>
    public static async Task<LimitOutcome> ForEachAsync(IReadOnlyList<AppChange> apps, string manyKey, string someKey,
        string? detail = null)
    {
        if (apps.Count == 1)
            return apps[0].LeftAlone is { } reason ? Failed(reason) : await apps[0].Change();

        var changed = new List<string>();
        var unchanged = new List<string>();
        string? firstError = null;
        string? lastWrite = null;
        foreach (var app in apps)
        {
            var outcome = app.LeftAlone is { } reason ? Failed(reason) : await app.Change();
            lastWrite = outcome.LastWrite ?? lastWrite;
            if (outcome.IsError)
            {
                firstError ??= outcome.Message;
                unchanged.Add(app.Name);
            }
            else
            {
                changed.Add(app.Name);
            }
        }

        if (firstError is null)
            return new LimitOutcome(LocalizationManager.Format(manyKey, Names(changed), detail ?? string.Empty), IsError: false, lastWrite);
        if (changed.Count == 0)
            return Failed(firstError) with { LastWrite = lastWrite };
        return new LimitOutcome(LocalizationManager.Format(someKey, Names(changed), Names(unchanged), firstError), IsError: true, lastWrite);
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

    private static string Names(IEnumerable<BandwidthRule> rules) => Names(rules.Select(RuleRow.TargetOf));

    private static string Names(IEnumerable<string> names) =>
        LocalizationManager.JoinList(names.Distinct(StringComparer.CurrentCultureIgnoreCase));

    private static LimitOutcome Done(string key, params object[] args) =>
        new(LocalizationManager.Format(key, args), IsError: false);

    private static LimitOutcome Failed(string error) => new(error, IsError: true);

    /// <summary>
    /// What a change returns, never shown, when the service turned its UPDATE_RULE down because the
    /// rule was deleted somewhere else (onl, the REST API) after the change read the rules.
    /// </summary>
    private static readonly LimitOutcome RuleGone = new(string.Empty, IsError: true);

    /// <summary>
    /// Runs a change, and once more when the rule it changed was deleted somewhere else after it read
    /// the rules. The service changes only a rule that's there, so the second run reads the rules
    /// again and goes by them. Gone a second time, the line says so, the way the Rules tab does.
    /// </summary>
    private static async Task<LimitOutcome> AgainIfGoneAsync(Func<Task<LimitOutcome>> change, string target)
    {
        var outcome = await change();
        if (ReferenceEquals(outcome, RuleGone))
            outcome = await change();
        return ReferenceEquals(outcome, RuleGone) ? Failed(LocalizationManager.Format("Rules_Gone", target)) : outcome;
    }
}
