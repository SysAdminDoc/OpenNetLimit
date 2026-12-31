using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Data;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// The Rules tab: every rule and alert the service holds, plus the add, edit, toggle, delete,
/// import and export actions. It talks to the service only through <c>send</c>, so tests can
/// script the replies.
/// </summary>
public sealed class RulesViewModel : INotifyPropertyChanged
{
    /// <summary>The service drops request lines longer than this.</summary>
    internal const int MaxRequestLength = 65536;

    // The service's own options: enums go out as numbers and come back as names or numbers.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    private static readonly JsonSerializerOptions FileOptions = new() { WriteIndented = true };

    private readonly Func<string, Task<string?>> _send;
    private List<BandwidthRule> _rules = [];
    private List<BandwidthAlertRule> _alerts = [];
    private Dictionary<Guid, QuotaUsage> _quotas = [];
    private Dictionary<Guid, RuleMatch> _matches = [];
    private HashSet<Guid> _missing = [];
    private Func<Task>? _undo;
    private bool _loaded;
    private bool _alertsLoaded;
    private FailedLoad? _rulesFailed;
    private FailedLoad? _alertsFailed;

    public RulesViewModel(Func<string, Task<string?>> send)
    {
        _send = send;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>How each change turned out, for the line beside the tabs.</summary>
    public event Action<Notice>? NoticeRaised;

    public ObservableCollection<RuleRow> Rules { get; } = [];
    public ObservableCollection<AlertRow> Alerts { get; } = [];

    /// <summary>Looks on the disk for the program a rule is on. Tests set it.</summary>
    internal Func<BandwidthRule, bool> IsProgramGone { get; init; } = MissingPrograms.IsGone;

    /// <summary>Some rules are on a program that isn't on this PC any more.</summary>
    public bool HasMissingPrograms => _missing.Count > 0;

    /// <summary>How many rules those are, for the line above the list.</summary>
    public string MissingProgramsText => LocalizationManager.Format("Rules_MissingFound", _missing.Count);

    public string RemoveMissingHint => EditHint ?? LocalizationManager.Text("Rules_RemoveMissingHint");

    /// <summary>Which columns a rule fills. The grid leaves out the ones no rule uses.</summary>
    public RuleColumns UsedColumns { get; private set; }

    // Only a list the service sent can be empty. Before that the list says it's loading, or what's wrong.
    public bool HasNoRules => _loaded && Rules.Count == 0 && ChangesRefused is null;
    public bool HasNoAlerts => _alertsLoaded && Alerts.Count == 0 && ChangesRefused is null;

    // A service turning changes away may not have loaded what's saved, so an empty list says why
    // instead of offering to add the first rule.
    public bool ShowsRulesRefused => _loaded && Rules.Count == 0 && ChangesRefused is not null;
    public bool ShowsAlertsRefused => _alertsLoaded && Alerts.Count == 0 && ChangesRefused is not null;

    public bool IsLoadingRules => !_loaded && _rulesFailed is null && Rules.Count == 0;
    public bool IsLoadingAlerts => !_alertsLoaded && _alertsFailed is null && Alerts.Count == 0;

    /// <summary>What the empty rules list says: nothing yet, or why there's nothing. Null while it has rows or loads.</summary>
    public string? RulesEmptyText => Rules.Count > 0 ? (Rules.Any(MatchesFilter) ? null : LocalizationManager.Text("Rules_FilterNone"))
        : _loaded ? ChangesRefused ?? LocalizationManager.Text("Rules_Empty")
        : _rulesFailed?.Text;

    public string? AlertsEmptyText => Alerts.Count > 0 ? null
        : _alertsLoaded ? ChangesRefused ?? LocalizationManager.Text("Alerts_Empty")
        : _alertsFailed?.Text;

    private ICollectionView? _rulesView;

    /// <summary>The rules the filter box lets through, for the grid. Once it's there, only the window's thread can change the list.</summary>
    public ICollectionView RulesView
    {
        get
        {
            if (_rulesView is null)
            {
                _rulesView = CollectionViewSource.GetDefaultView(Rules);
                _rulesView.Filter = row => MatchesFilter((RuleRow)row);
            }
            return _rulesView;
        }
    }

    private string _ruleFilter = string.Empty;

    /// <summary>What the filter box holds. It stays through every reload.</summary>
    public string RuleFilter
    {
        get => _ruleFilter;
        set
        {
            if (!SetField(ref _ruleFilter, value ?? string.Empty))
                return;
            _rulesView?.Refresh();
            // Edit and Delete mustn't act on a rule that's out of sight.
            if (SelectedRule is { } selected && !MatchesFilter(selected))
                SelectedRule = null;
            OnPropertyChanged(nameof(RuleFilterCount));
            OnPropertyChanged(nameof(RulesEmptyText));
        }
    }

    /// <summary>"12 of 80" while something is typed in the filter box, null otherwise.</summary>
    public string? RuleFilterCount => string.IsNullOrWhiteSpace(RuleFilter) || Rules.Count == 0 ? null
        : LocalizationManager.Format("Rules_FilterCount", Rules.Count(MatchesFilter), Rules.Count);

    /// <summary>
    /// Matches a row by its program, name, group, note, profile and state. A rule for all profiles isn't
    /// matched by those words, since the column that shows them may not be there.
    /// </summary>
    private bool MatchesFilter(RuleRow row)
    {
        var needle = RuleFilter.Trim();
        return needle.Length == 0
            || new[] { row.Target, row.Name, row.GroupDisplay, row.NoteDisplay, row.Rule.ProfileName is null ? string.Empty : row.ProfileDisplay, row.StateDisplay }
                .Any(text => text.Contains(needle, StringComparison.CurrentCultureIgnoreCase));
    }

    private string? _changesRefused;
    /// <summary>Why the service turns changes away, or null when it takes them.</summary>
    public string? ChangesRefused
    {
        get => _changesRefused;
        set
        {
            if (SetField(ref _changesRefused, value))
                OnEmptyListsChanged();
        }
    }

    private void OnEmptyListsChanged()
    {
        OnPropertyChanged(nameof(HasNoRules));
        OnPropertyChanged(nameof(HasNoAlerts));
        OnPropertyChanged(nameof(ShowsRulesRefused));
        OnPropertyChanged(nameof(ShowsAlertsRefused));
        OnPropertyChanged(nameof(IsLoadingRules));
        OnPropertyChanged(nameof(IsLoadingAlerts));
        OnPropertyChanged(nameof(RulesEmptyText));
        OnPropertyChanged(nameof(AlertsEmptyText));
    }

    private string _activeProfile = ProfilesState.DefaultProfileName;
    public string ActiveProfile
    {
        get => _activeProfile;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? ProfilesState.DefaultProfileName : value.Trim();
            if (!SetField(ref _activeProfile, normalized))
                return;
            Rebuild();
        }
    }

    /// <summary>
    /// The network the service last said the PC is on, or null while it isn't known. The rows
    /// follow it on the next <see cref="ShowRulesThatRanOut"/>.
    /// </summary>
    public NetworkState? Network { get; set; }

    private bool _isEnginePaused;

    /// <summary>A paused engine enforces nothing, so the State column says what each rule does once it resumes.</summary>
    public bool IsEnginePaused
    {
        get => _isEnginePaused;
        set
        {
            if (SetField(ref _isEnginePaused, value))
                OnPropertyChanged(nameof(EnginePausedText));
        }
    }

    public string? EnginePausedText => IsEnginePaused ? LocalizationManager.Text("Rules_EnginePaused") : null;

    private RuleRow? _selectedRule;
    public RuleRow? SelectedRule
    {
        get => _selectedRule;
        set
        {
            if (!SetField(ref _selectedRule, value)) return;
            OnPropertyChanged(nameof(CanChangeSelectedRule));
            OnPropertyChanged(nameof(ToggleLabel));
            OnPropertyChanged(nameof(RuleActionHint));
            OnGroupChanged();
        }
    }

    private AlertRow? _selectedAlert;
    public AlertRow? SelectedAlert
    {
        get => _selectedAlert;
        set
        {
            if (SetField(ref _selectedAlert, value))
            {
                OnPropertyChanged(nameof(CanChangeSelectedAlert));
                OnPropertyChanged(nameof(AlertActionHint));
            }
        }
    }

    private bool _canEdit;
    /// <summary>The UI runs as administrator, which the service requires for every change.</summary>
    public bool CanEdit
    {
        get => _canEdit;
        set
        {
            if (!SetField(ref _canEdit, value)) return;
            OnPropertyChanged(nameof(CanChangeSelectedRule));
            OnPropertyChanged(nameof(CanChangeSelectedAlert));
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(RuleActionHint));
            OnPropertyChanged(nameof(AlertActionHint));
            OnGroupChanged();
        }
    }

    private bool _canElevate;
    /// <summary>The app isn't running as administrator, so the right-click menus offer to restart it that way.</summary>
    public bool CanElevate
    {
        get => _canElevate;
        set => SetField(ref _canElevate, value);
    }

    private string? _editHint;
    /// <summary>Why the edit buttons are off, or null when they're on so no empty tooltip shows.</summary>
    public string? EditHint
    {
        get => _editHint;
        set
        {
            if (!SetField(ref _editHint, value)) return;
            OnPropertyChanged(nameof(RuleActionHint));
            OnPropertyChanged(nameof(AlertActionHint));
            OnPropertyChanged(nameof(RemoveMissingHint));
            OnPropertyChanged(nameof(LimitWindowsDownloadsHint));
            OnGroupChanged();
        }
    }

    public bool CanChangeSelectedRule => CanEdit && SelectedRule is not null;
    public bool CanChangeSelectedAlert => CanEdit && SelectedAlert is not null;
    public bool CanUndo => CanEdit && _undo is not null;
    public bool CanExport => Rules.Count > 0;
    public string? RuleActionHint => EditHint ?? (SelectedRule is null ? LocalizationManager.Text("Rules_SelectRowHint") : null);
    public string? AlertActionHint => EditHint ?? (SelectedAlert is null ? LocalizationManager.Text("Alerts_SelectRowHint") : null);

    public string ToggleLabel => LocalizationManager.Text(SelectedRule is { IsOff: true } ? "Rules_TurnOn" : "Rules_TurnOff");

    private string _message = string.Empty;
    public string Message
    {
        get => _message;
        private set => SetField(ref _message, value);
    }

    private bool _messageIsError;
    public bool MessageIsError
    {
        get => _messageIsError;
        private set => SetField(ref _messageIsError, value);
    }

    /// <summary>
    /// Reloads rules, quota use and alerts from the service. An empty list says itself why it's
    /// empty, so a notice comes up only when the rows still showing may be out of date.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (await ReloadAsync() is { } error)
            ShowError(error, notice: Rules.Count > 0 || Alerts.Count > 0);
    }

    /// <summary>
    /// The service went away, and may come back with other rules. Rows from before would invite
    /// edits that can't be saved.
    /// </summary>
    internal void ServiceLost()
    {
        _rules = [];
        _alerts = [];
        _quotas = [];
        _matches = [];
        _missing = [];
        _undo = null;
        _loaded = _alertsLoaded = false;
        _rulesFailed = _alertsFailed = new FailedLoad(Reply: null);
        Rebuild();
        OnPropertyChanged(nameof(CanUndo));
    }

    /// <summary>
    /// Reloads everything. Returns what didn't load, or null. A list that didn't come keeps what
    /// it showed, so a failed read never looks like the service has no alerts.
    /// </summary>
    private async Task<string?> ReloadAsync(string? rulesReply = null)
    {
        rulesReply ??= await _send("RULES");
        if (ReadList<BandwidthRule>(rulesReply) is not { } rules)
        {
            // The lists stay, but an empty one no longer claims there's nothing there.
            _loaded = _alertsLoaded = false;
            _rulesFailed = _alertsFailed = new FailedLoad(rulesReply);
            OnEmptyListsChanged();
            return ErrorOf(rulesReply) ?? LocalizationManager.Text("Rules_NoService");
        }
        var missing = await FindMissingAsync(rules);
        var quotasReply = await _send("QUOTAS");
        var quotas = ReadList<QuotaUsage>(quotasReply);
        var alertsReply = await _send("ALERT_RULES");
        var alerts = ReadList<BandwidthAlertRule>(alertsReply);

        _rules = rules;
        _missing = missing;
        if (quotas is not null)
            SetQuotas(quotas);
        SetMatches(rulesReply);
        if (alerts is not null)
            _alerts = alerts;
        _alertsLoaded = alerts is not null;
        _alertsFailed = alerts is null ? new FailedLoad(alertsReply) : null;
        _loaded = true;
        _rulesFailed = null;
        Rebuild();
        if (quotas is null)
            return ErrorOf(quotasReply) ?? LocalizationManager.Text("Rules_NoService");
        if (alerts is null)
            return ErrorOf(alertsReply) ?? LocalizationManager.Text("Rules_NoService");
        return null;
    }

    /// <summary>The rules whose program is gone. Off the window's thread: it reads the disk once a rule.</summary>
    private async Task<HashSet<Guid>> FindMissingAsync(List<BandwidthRule> rules)
    {
        var onAFile = rules.Where(rule => rule.OnlyProgramFile() is not null).ToList();
        return onAFile.Count == 0 ? [] : await Task.Run(() => onAFile.Where(IsProgramGone).Select(rule => rule.Id).ToHashSet());
    }

    /// <summary>
    /// Reloads after a change and says it's done. When the reload fails, both show: the change
    /// went through, and the list may be out of date.
    /// </summary>
    /// <param name="reply">The service's answer to the change. When it couldn't save it, that shows instead.</param>
    /// <param name="offerUndo">Puts Undo beside the message, for a delete.</param>
    private async Task ReloadAfterChangeAsync(string done, string? reply, bool offerUndo = false)
    {
        var outcome = Notice.ForChange(done, reply);
        if (await ReloadAsync() is { } error)
            ShowError($"{outcome.Text} {error}", offerUndo, notSaved: outcome.NotSaved);
        else if (outcome.NotSaved)
            ShowError(outcome.Text, offerUndo, notSaved: true);
        else
            ShowInfo(done, offerUndo);
    }

    /// <summary>Sample rules and alerts for README screenshots.</summary>
    internal void ApplyMarketingFixture()
    {
        var weekdays = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
        var onedrive = new BandwidthRule
        {
            Name = "Backups", ProcessName = "OneDrive", UploadBytesPerSecond = 512 * RuleDraft.BytesPerKilobyte,
            Quota = new QuotaConfig { LimitBytes = 2L * 1024 * RuleDraft.BytesPerMegabyte, Period = QuotaPeriod.Daily }
        };
        _rules =
        [
            new BandwidthRule
            {
                ProcessName = "chrome", GroupName = "Browsers",
                DownloadBytesPerSecond = 8 * RuleDraft.BytesPerMegabyte, UploadBytesPerSecond = RuleDraft.BytesPerMegabyte
            },
            new BandwidthRule
            {
                Name = "Work hours", ProcessName = "steam", GroupName = "Games", DownloadBytesPerSecond = 2 * RuleDraft.BytesPerMegabyte,
                Schedule = new RuleSchedule { StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(17, 0), ActiveDays = weekdays }
            },
            onedrive,
            new BandwidthRule { ProcessPath = @"C:\Program Files\Spotify\Spotify.exe", Action = RuleAction.Block, Enabled = false }
        ];
        _quotas = new() { [onedrive.Id] = new QuotaUsage(onedrive.Id, 1503L * RuleDraft.BytesPerMegabyte, false) };
        _alerts =
        [
            new BandwidthAlertRule { Name = "Big download", Direction = RuleDirection.Download, ThresholdBytesPerSecond = 50 * RuleDraft.BytesPerMegabyte },
            new BandwidthAlertRule { Name = "Stream upload", ProcessName = "obs64", Direction = RuleDirection.Upload, ThresholdBytesPerSecond = 4 * RuleDraft.BytesPerMegabyte, CooldownSeconds = 600 }
        ];
        _loaded = _alertsLoaded = true;
        CanEdit = true;
        Rebuild();
        SelectedRule = Rules.FirstOrDefault(r => r.Rule == onedrive);
    }

    /// <summary>Adds or replaces a rule. Returns what went wrong, or null when the service took it.</summary>
    public async Task<string?> SaveRuleAsync(BandwidthRule rule, bool isNew)
    {
        var json = JsonSerializer.Serialize(rule, JsonOptions);
        var reply = await _send($"{(isNew ? "ADD_RULE" : "UPDATE_RULE")} {json}");
        if (!isNew && IsRuleGone(reply))
            return await ShowGoneAsync("Rules_Gone", RuleRow.TargetOf(rule));
        var error = WriteErrorOf(reply);
        if (error is not null)
            return error;
        _undo = null;
        await ReloadAfterChangeAsync(LocalizationManager.Format(isNew ? "Rules_Added" : "Rules_Saved", RuleRow.TargetOf(rule)), reply);
        return null;
    }

    public async Task UpdatePublisherAsync()
    {
        if (!CanEdit || SelectedRule is not { NewPublisher: { } signer } row)
            return;
        var rule = row.Rule.Clone();
        rule.PublisherFilter = signer.Name;
        rule.PublisherOrganization = signer.Organization;
        if (await SaveRuleAsync(rule, isNew: false) is { } error)
            ShowError(error);
    }

    public async Task SetEnabledAsync(RuleRow row, bool enabled)
    {
        var rule = row.Rule.Clone();
        rule.Enabled = enabled;
        // Turning on one that has run out means it's wanted again. Left with its old end it would stay dead.
        if (enabled && rule.IsExpired())
            rule.ActiveUntil = null;
        var reply = await _send($"UPDATE_RULE {JsonSerializer.Serialize(rule, JsonOptions)}");
        if (IsRuleGone(reply))
        {
            await ShowGoneAsync("Rules_Gone", row.Target);
            return;
        }
        var error = WriteErrorOf(reply);
        if (error is not null)
        {
            ShowError(error);
            return;
        }
        _undo = null;
        await ReloadAfterChangeAsync(LocalizationManager.Format(enabled ? "Rules_TurnedOn" : "Rules_TurnedOff", row.Target), reply);
    }

    /// <summary>Whether the service answered an update with <see cref="IpcProtocol.RuleNotFound"/>.</summary>
    internal static bool IsRuleGone(string? reply) => IsError(reply, IpcProtocol.RuleNotFound);

    private static bool IsError(string? reply, string expected)
    {
        if (reply is null)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                && error.GetString() == expected;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The rule or alert was deleted somewhere else (the command line, another window) after the tab loaded
    /// it, and the service won't bring it back on an update. The tab reloads so it's gone here
    /// too, and says so. Returns what it said.
    /// </summary>
    private async Task<string> ShowGoneAsync(string message, string target)
    {
        var gone = LocalizationManager.Format(message, target);
        ShowError(await ReloadAsync() is { } reloadError ? $"{gone} {reloadError}" : gone);
        return gone;
    }

    /// <summary>Deletes right away. The notice offers to put it back.</summary>
    public async Task DeleteRuleAsync(RuleRow row)
    {
        var reply = await _send($"REMOVE_RULE {row.Rule.Id}");
        if (WriteErrorOf(reply) is { } error)
        {
            ShowError(error);
            return;
        }
        var removed = row.Rule.Clone();
        SetUndo(async () =>
        {
            var undone = await _send($"ADD_RULE {JsonSerializer.Serialize(removed, JsonOptions)}");
            if (WriteErrorOf(undone) is { } undoError)
            {
                ShowError(undoError);
                return;
            }
            await ReloadAfterChangeAsync(LocalizationManager.Format("Rules_Restored", row.Target), undone);
        });
        await ReloadAfterChangeAsync(LocalizationManager.Format("Rules_Deleted", row.Target), reply, offerUndo: true);
    }

    /// <summary>
    /// Deletes every rule whose program is gone, as one change that one undo takes back. It looks
    /// again first, so a program that's back since the list loaded keeps its rule.
    /// </summary>
    public async Task RemoveMissingAsync()
    {
        if (await ReloadAsync() is { } reloadError)
        {
            ShowError(reloadError);
            return;
        }
        // As many as one request holds, which is over 1,700. The line above the list stays for the rest.
        var removed = _rules.Where(rule => _missing.Contains(rule.Id)).Take((MaxRequestLength - "REMOVE_RULE".Length) / 37)
            .Select(rule => rule.Clone()).ToList();
        if (removed.Count == 0)
        {
            ShowInfo(LocalizationManager.Text("Rules_NoneMissing"));
            return;
        }
        var reply = await _send($"REMOVE_RULE {string.Join(' ', removed.Select(rule => rule.Id))}");
        if (WriteErrorOf(reply) is { } error)
        {
            ShowError(error);
            return;
        }
        var only = removed.Count == 1 ? RuleRow.TargetOf(removed[0]) : null;
        SetUndo(async () =>
        {
            // Each request saves the whole list, so the last answer says whether it all was saved.
            string? undone = null;
            foreach (var command in ImportsOf(removed))
            {
                undone = await _send(command);
                if (WriteErrorOf(undone) is { } undoError)
                {
                    ShowError(undoError);
                    return;
                }
            }
            await ReloadAfterChangeAsync(only is null
                ? LocalizationManager.Format("Rules_RestoredMany", removed.Count) : LocalizationManager.Format("Rules_Restored", only), undone);
        });
        await ReloadAfterChangeAsync(only is null
            ? LocalizationManager.Format("Rules_DeletedMissing", removed.Count) : LocalizationManager.Format("Rules_Deleted", only), reply, offerUndo: true);
    }

    /// <summary>The group the selected rule is in, or null.</summary>
    private string? SelectedGroup => SelectedRule?.Rule.GroupName is { } group && !string.IsNullOrWhiteSpace(group) ? group : null;

    private static bool IsIn(BandwidthRule rule, string group) => string.Equals(rule.GroupName, group, StringComparison.OrdinalIgnoreCase);

    private bool SelectedGroupIsOff => SelectedGroup is { } group && Rules.Where(row => IsIn(row.Rule, group)).All(row => row.IsOff);

    public bool HasGroups => UsedColumns.Group;
    public bool CanToggleGroup => CanEdit && SelectedGroup is not null;
    public string ToggleGroupLabel => LocalizationManager.Text(SelectedGroupIsOff ? "Rules_TurnOnGroup" : "Rules_TurnOffGroup");
    public string? GroupActionHint => EditHint ?? (SelectedGroup is null ? LocalizationManager.Text("Rules_SelectGroupHint") : null);

    private void OnGroupChanged()
    {
        OnPropertyChanged(nameof(HasGroups));
        OnPropertyChanged(nameof(CanToggleGroup));
        OnPropertyChanged(nameof(ToggleGroupLabel));
        OnPropertyChanged(nameof(GroupActionHint));
    }

    /// <summary>Turns off every rule in the selected rule's group, or turns them all on when they're all off.</summary>
    public async Task ToggleGroupAsync()
    {
        if (SelectedGroup is not { } group)
            return;
        bool enabled = SelectedGroupIsOff;
        // Read again first, so a rule deleted or edited somewhere else doesn't come back as it was.
        if (await ReloadAsync() is { } reloadError)
        {
            ShowError(reloadError);
            return;
        }
        var changed = _rules.Where(rule => IsIn(rule, group)).Select(rule => rule.Clone()).ToList();
        if (changed.Count == 0)
        {
            ShowInfo(LocalizationManager.Text("Rules_SelectGroupHint"));
            return;
        }
        foreach (var rule in changed)
        {
            rule.Enabled = enabled;
            if (enabled && rule.IsExpired())
                rule.ActiveUntil = null;
        }
        if (await SendAllAsync(ImportsOf(changed)) is not { } reply)
            return;
        _undo = null;
        await ReloadAfterChangeAsync(LocalizationManager.Format(enabled ? "Rules_GroupTurnedOn" : "Rules_GroupTurnedOff", group), reply);
    }

    /// <summary>Whether Windows has a service. Tests set it.</summary>
    internal Func<string, bool> IsServiceInstalled { get; init; } = WindowsDownloads.IsInstalled;

    public string LimitWindowsDownloadsHint => EditHint ?? LocalizationManager.Text("Quiet_ButtonHint");

    /// <summary>One of the rules <see cref="LimitWindowsDownloadsAsync"/> added, for the speeds they have now, or null.</summary>
    public BandwidthRule? WindowsDownloadsRule => WindowsDownloads.InGroup(_rules).FirstOrDefault();

    /// <summary>
    /// Limits everything Windows downloads with, as one change that one undo takes back. The next
    /// time, it changes the speeds of the rules it added.
    /// </summary>
    public async Task LimitWindowsDownloadsAsync(long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        if (await ReloadAsync() is { } reloadError)
        {
            ShowError(reloadError);
            return;
        }
        var plan = WindowsDownloads.PlanFor(_rules, downloadBytesPerSecond, uploadBytesPerSecond, IsServiceInstalled);
        if (await SendAllAsync(ImportsOf(plan.Rules)) is not { } reply)
            return;
        var added = plan.Rules.Select(rule => rule.Id).Except(plan.Replaced.Select(rule => rule.Id)).ToList();
        SetUndo(async () =>
        {
            List<string> commands = [];
            if (added.Count > 0)
                commands.Add($"REMOVE_RULE {string.Join(' ', added)}");
            if (plan.Replaced.Count > 0)
                commands.AddRange(ImportsOf(plan.Replaced));
            if (await SendAllAsync(commands) is { } undone)
                await ReloadAfterChangeAsync(LocalizationManager.Text("Quiet_Undone"), undone);
        });
        var done = LocalizationManager.Format("Quiet_Done", LocalizationManager.JoinList(plan.Limited), plan.Group);
        if (plan.Skipped.Count > 0)
            done = LocalizationManager.JoinSentences([done, LocalizationManager.Format("Quiet_Skipped", LocalizationManager.JoinList(plan.Skipped))]);
        await ReloadAfterChangeAsync(done, reply, offerUndo: true);
    }

    /// <summary>
    /// Sends one change that may take several requests. Each saves the whole list, so the last answer,
    /// which this returns, says whether it all was saved. Null when the service refused one, which it has said.
    /// </summary>
    private async Task<string?> SendAllAsync(IEnumerable<string> commands)
    {
        string? reply = null;
        foreach (var command in commands)
        {
            reply = await _send(command);
            if (WriteErrorOf(reply) is { } error)
            {
                ShowError(error);
                return null;
            }
        }
        return reply;
    }

    /// <summary>The requests that add <paramref name="rules"/> back with their ids, as few as fit the service's limit.</summary>
    private static IEnumerable<string> ImportsOf(List<BandwidthRule> rules)
    {
        const string verb = "IMPORT_RULES ";
        var list = new StringBuilder(verb);
        foreach (var rule in rules)
        {
            var json = JsonSerializer.Serialize(rule, JsonOptions);
            if (list.Length > verb.Length && list.Length + json.Length + 2 > MaxRequestLength)
            {
                yield return list.Append(']').ToString();
                list.Clear().Append(verb);
            }
            list.Append(list.Length == verb.Length ? '[' : ',').Append(json);
        }
        yield return list.Append(']').ToString();
    }

    public async Task<string?> SaveAlertAsync(BandwidthAlertRule alert, bool isNew)
    {
        var json = JsonSerializer.Serialize(alert, JsonOptions);
        var reply = await _send($"{(isNew ? "ADD_ALERT_RULE" : "UPDATE_ALERT_RULE")} {json}");
        if (!isNew && IsError(reply, IpcProtocol.AlertRuleNotFound))
            return await ShowGoneAsync("Alerts_Gone", AlertRow.NameOf(alert));
        var error = WriteErrorOf(reply);
        if (error is not null)
            return error;
        _undo = null;
        await ReloadAfterChangeAsync(LocalizationManager.Format(isNew ? "Alerts_Added" : "Alerts_Saved", AlertRow.NameOf(alert)), reply);
        return null;
    }

    public async Task DeleteAlertAsync(AlertRow row)
    {
        var reply = await _send($"REMOVE_ALERT_RULE {row.Alert.Id}");
        if (WriteErrorOf(reply) is { } error)
        {
            ShowError(error);
            return;
        }
        var removed = row.Alert;
        SetUndo(async () =>
        {
            var undone = await _send($"ADD_ALERT_RULE {JsonSerializer.Serialize(removed, JsonOptions)}");
            if (WriteErrorOf(undone) is { } undoError)
            {
                ShowError(undoError);
                return;
            }
            await ReloadAfterChangeAsync(LocalizationManager.Format("Alerts_Restored", row.Name), undone);
        });
        await ReloadAfterChangeAsync(LocalizationManager.Format("Alerts_Deleted", row.Name), reply, offerUndo: true);
    }

    public async Task UndoAsync()
    {
        var undo = _undo;
        _undo = null;
        OnPropertyChanged(nameof(CanUndo));
        if (undo is not null)
            await undo();
    }

    /// <summary>Saves every rule to <paramref name="path"/> as an indented JSON array.</summary>
    public async Task ExportToAsync(string path)
    {
        var reply = await _send("EXPORT_RULES");
        if (ErrorOf(reply) is { } error)
        {
            ShowError(error);
            return;
        }
        if (ParseArray(reply) is not { } rules)
        {
            ShowError(LocalizationManager.Text("Rules_NoService"));
            return;
        }
        try
        {
            await File.WriteAllTextAsync(path, rules.ToJsonString(FileOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError(LocalizationManager.Format("Rules_FileError", ex.Message));
            return;
        }
        ShowInfo(LocalizationManager.Format("Rules_Exported", rules.Count, Path.GetFileName(path)), detail: path);
    }

    /// <summary>Adds the rules in <paramref name="path"/> next to the current ones.</summary>
    public async Task ImportFromAsync(string path)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError(LocalizationManager.Format("Rules_FileError", ex.Message));
            return;
        }
        if (ParseImport(text) is not { } rules)
        {
            ShowError(LocalizationManager.Text("Rules_ImportNotList"));
            return;
        }
        var command = $"IMPORT_RULES {rules.ToJsonString()}";
        if (command.Length > MaxRequestLength)
        {
            ShowError(LocalizationManager.Text("Rules_ImportTooBig"));
            return;
        }
        var reply = await _send(command);
        if (WriteErrorOf(reply) is { } error)
        {
            ShowError(error);
            return;
        }
        _undo = null;
        await ReloadAfterChangeAsync(LocalizationManager.Format("Rules_Imported", rules.Count, Path.GetFileName(path)), reply);
    }

    /// <summary>Takes in a QUOTAS reply that came while the rules were on screen. The rows follow on the next <see cref="ShowRulesThatRanOut"/>.</summary>
    internal void QuotasReported(string? reply)
    {
        if (ReadList<QuotaUsage>(reply) is { } quotas)
            SetQuotas(quotas);
    }

    private void SetQuotas(List<QuotaUsage> quotas) =>
        _quotas = quotas.GroupBy(q => q.RuleId).ToDictionary(g => g.Key, g => g.First());

    /// <summary>The service lists what each rule matched with the rule itself.</summary>
    private void SetMatches(string? rulesReply) =>
        _matches = (ReadList<RuleMatch>(rulesReply) ?? []).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());

    // A signature check started by the first RULES request finishes in the background.
    internal async Task PollPublishersAsync()
    {
        var rules = _rules;
        if (!rules.Any(r => !string.IsNullOrWhiteSpace(r.PublisherFilter)))
            return;
        // A rule might have been edited elsewhere. Only show a new signer with the rule it came with.
        var reply = await _send("RULES");
        if (rules == _rules && ReadList<RuleMatch>(reply) is { } matches
            && matches.Any(m => m.CurrentSigner != _matches.GetValueOrDefault(m.Id)?.CurrentSigner)
            && await ReloadAsync(reply) is { } error)
            ShowError(error);
    }

    /// <summary>
    /// Shows what the clock, the network or a data cap changed while the rules were on screen: one
    /// ran out, its hours began, or another one took over. Called on every poll.
    /// </summary>
    internal void ShowRulesThatRanOut()
    {
        var states = StatesNow();
        if (Rules.Any(row => (row.StateDisplay, row.NewPublisher) != states[row.Rule.Id]))
            Rebuild();
    }

    /// <summary>The State column's words for each rule right now.</summary>
    private Dictionary<Guid, (string Text, VerifiedSigner? NewPublisher)> StatesNow()
    {
        var states = new Dictionary<Guid, (string, VerifiedSigner?)>(_rules.Count);
        var usedUp = _quotas.Values.Where(q => q.IsExceeded).Select(q => q.RuleId).ToHashSet();
        var now = new RuleMoment(DateTime.UtcNow, Network, _activeProfile, usedUp);
        foreach (var standing in RuleStandings.Of(_rules, now, rule => _matches.GetValueOrDefault(rule.Id)?.CurrentSigner))
        {
            var state = standing.State == RuleState.Applies && !string.IsNullOrEmpty(standing.Rule.DnsDomainFilter)
                && _matches.GetValueOrDefault(standing.Rule.Id) is { MatchedConnections: 0, UnnamedConnections: > 0 }
                    ? LocalizationManager.Text("Rules_NoNamesSeen")
                    : RuleRow.StateOf(standing, _rules.Find(r => r.Id == standing.OverriddenBy));
            var text = !_missing.Contains(standing.Rule.Id) ? state
                // One that's off says so too, since that's what the Turn on button goes by.
                : standing.State is RuleState.Off or RuleState.Expired ? LocalizationManager.Format("Rules_StateProgramMissing", state)
                : LocalizationManager.Text("Rules_ProgramMissing");
            // A file that's gone has no new publisher to move to, whatever its last check said.
            states[standing.Rule.Id] = (text, _missing.Contains(standing.Rule.Id) ? null : standing.NewPublisher);
        }
        return states;
    }

    /// <summary>Rebuilds the rows in the current language.</summary>
    public void Relocalize()
    {
        Message = string.Empty;
        MessageIsError = false;
        Rebuild();
        OnPropertyChanged(nameof(ToggleLabel));
        OnPropertyChanged(nameof(RuleActionHint));
        OnPropertyChanged(nameof(AlertActionHint));
        OnPropertyChanged(nameof(EnginePausedText));
    }

    private void Rebuild()
    {
        var selectedRuleId = SelectedRule?.Rule.Id;
        var selectedAlertId = SelectedAlert?.Alert.Id;

        Rules.Clear();
        var states = StatesNow();
        foreach (var rule in _rules
                     .OrderBy(r => RuleRow.TargetOf(r), StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            Rules.Add(new RuleRow(rule, states[rule.Id].Text, _quotas.GetValueOrDefault(rule.Id), _matches.GetValueOrDefault(rule.Id))
                { NewPublisher = states[rule.Id].NewPublisher });

        Alerts.Clear();
        foreach (var alert in _alerts.OrderBy(AlertRow.NameOf, StringComparer.CurrentCultureIgnoreCase))
            Alerts.Add(new AlertRow(alert));

        SelectedRule = Rules.FirstOrDefault(r => r.Rule.Id == selectedRuleId && MatchesFilter(r));
        SelectedAlert = Alerts.FirstOrDefault(a => a.Alert.Id == selectedAlertId);
        UsedColumns = RuleColumns.In(_rules);
        OnPropertyChanged(nameof(UsedColumns));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(RuleFilterCount));
        OnPropertyChanged(nameof(HasMissingPrograms));
        OnPropertyChanged(nameof(MissingProgramsText));
        OnPropertyChanged(nameof(RemoveMissingHint));
        OnPropertyChanged(nameof(LimitWindowsDownloadsHint));
        OnGroupChanged();
        OnEmptyListsChanged();
    }

    /// <summary>
    /// What went wrong with a change, from the service's reply to it, or null when it said ok.
    /// A reply that's neither ok nor an error counts as the change not going through.
    /// </summary>
    internal static string? WriteErrorOf(string? reply)
    {
        if (ErrorOf(reply) is { } error)
            return error;
        return reply is not null && IsOk(reply) ? null : LocalizationManager.Text("Rules_NoService");
    }

    private void SetUndo(Func<Task> undo)
    {
        _undo = undo;
        OnPropertyChanged(nameof(CanUndo));
    }

    private void ShowInfo(string text, bool offerUndo = false, string? detail = null)
    {
        MessageIsError = false;
        Message = text;
        RaiseNotice(offerUndo, detail);
    }

    private void ShowError(string text, bool offerUndo = false, bool notice = true, bool notSaved = false)
    {
        MessageIsError = true;
        Message = text;
        OnPropertyChanged(nameof(CanUndo));
        if (notice)
            RaiseNotice(offerUndo, detail: null, notSaved);
    }

    private void RaiseNotice(bool offerUndo, string? detail, bool notSaved = false)
    {
        if (!offerUndo || !CanUndo)
        {
            NoticeRaised?.Invoke(new Notice(Message, MessageIsError, detail, NotSaved: notSaved));
            return;
        }
        var undo = _undo;
        NoticeRaised?.Invoke(new Notice(Message, MessageIsError, detail, LocalizationManager.Text("Rules_Undo"), UndoAsync,
            StillStands: () => CanUndo && ReferenceEquals(_undo, undo), NotSaved: notSaved));
    }

    /// <summary>
    /// The error a reply carries: no reply means the service isn't reachable, and
    /// <c>{"error":"..."}</c> is the service turning the request down.
    /// </summary>
    internal static string? ErrorOf(string? reply)
    {
        if (reply is null)
            return LocalizationManager.Text("Rules_NoService");
        try
        {
            using var doc = JsonDocument.Parse(reply);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error))
            {
                // The service sends text. Anything else is shown as it came, not thrown.
                var text = error.ValueKind switch
                {
                    JsonValueKind.String => error.GetString(),
                    JsonValueKind.Null => null,
                    _ => error.GetRawText()
                };
                return LocalizationManager.Format("Rules_ServiceError", text ?? string.Empty);
            }
        }
        catch (JsonException)
        {
            // Not JSON: the caller decides what that means.
        }
        return null;
    }

    private static bool IsOk(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("ok", out var ok) &&
                   ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<T>? ReadList<T>(string? reply)
    {
        if (reply is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<T>>(reply, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonArray? ParseArray(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return JsonNode.Parse(text) as JsonArray;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The rules in an import file: an exported list, or the service's own rules file, which
    /// wraps the list as <c>{"version":1,"rules":[...]}</c>.
    /// </summary>
    private static JsonArray? ParseImport(string text)
    {
        var rules = ParseArray(text) ?? ParseWrapped(text);
        // Every rule is an object. A null or a number in the list isn't a rule file.
        return rules is not null && rules.All(rule => rule is JsonObject) ? rules : null;
    }

    private static JsonArray? ParseWrapped(string text)
    {
        try
        {
            return JsonNode.Parse(text) is JsonObject file && file["rules"] is JsonArray wrapped
                ? (JsonArray)wrapped.DeepClone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>The part of a QUOTAS reply the list shows.</summary>
    internal sealed record QuotaUsage(Guid RuleId, long UsedBytes, bool IsExceeded, bool? WillLast = null, DateTime? RunsOutAt = null);

    /// <summary>The part of a RULES reply that says what each rule matched.</summary>
    internal sealed record RuleMatch(Guid Id, long MatchedConnections = 0, DateTime? LastMatchedAt = null,
        long UnnamedConnections = 0, VerifiedSigner? CurrentSigner = null);

    /// <summary>A list that didn't load, with the reply as it came so the words follow the language.</summary>
    private sealed record FailedLoad(string? Reply)
    {
        public string Text => Reply is null
            ? LocalizationManager.Text("Empty_NotConnected")
            : ErrorOf(Reply) ?? LocalizationManager.Text("Rules_NoService");
    }

    /// <summary>
    /// What a list calls a program: its file name, since a path is too long for a column. A folder
    /// or a pattern keeps the whole path, which is what says what it covers.
    /// </summary>
    internal static string ShortTarget(string target)
    {
        var name = Path.GetFileName(target);
        return name.Length > 0 && Path.HasExtension(name) && name.IndexOfAny(['*', '?']) < 0 ? name : target;
    }
}

/// <summary>The optional rule columns that at least one rule fills.</summary>
public readonly record struct RuleColumns(bool Name, bool Network, bool Group, bool Profile, bool Quota, bool Note = false)
{
    internal static RuleColumns In(IReadOnlyCollection<BandwidthRule> rules) => new(
        Name: rules.Any(r => !string.IsNullOrWhiteSpace(r.Name)),
        Network: rules.Any(r => r.MeteredOnly || r.NetworkNames is { Length: > 0 }),
        Group: rules.Any(r => !string.IsNullOrWhiteSpace(r.GroupName)),
        Profile: rules.Any(r => !string.IsNullOrWhiteSpace(r.ProfileName)),
        Quota: rules.Any(r => r.Quota is not null),
        Note: rules.Any(r => r.Note is not null));
}

/// <summary>One line of the rules list, worded in the language the row was built in.</summary>
public sealed class RuleRow
{
    /// <summary>A row for a rule with no others beside it.</summary>
    internal RuleRow(BandwidthRule rule, RulesViewModel.QuotaUsage? quota, string? activeProfile = null)
        : this(rule, StateOf(RuleStandings.Of([rule],
            new RuleMoment(DateTime.UtcNow, null, activeProfile ?? ProfilesState.DefaultProfileName,
                quota is { IsExceeded: true } ? new HashSet<Guid> { rule.Id } : []))[0], overriddenBy: null), quota)
    {
    }

    internal RuleRow(BandwidthRule rule, string state, RulesViewModel.QuotaUsage? quota, RulesViewModel.RuleMatch? match = null)
    {
        Rule = rule;
        Target = TargetOf(rule);
        TargetShort = rule.ServiceName is null ? RulesViewModel.ShortTarget(Target) : Target;
        Name = rule.Name;
        ActionDisplay = LocalizationManager.Text(rule.Action switch
        {
            RuleAction.Block => "Rules_ActionBlock",
            RuleAction.Allow => "Rules_ActionAllow",
            _ => "Rules_ActionLimit"
        });
        LimitDisplay = LimitAndPriorityOf(rule);
        ScheduleDisplay = ScheduleOf(rule.Schedule);
        GroupDisplay = rule.GroupName ?? string.Empty;
        // A row is one line high, and a note from the API can have more.
        NoteDisplay = rule.Note?.ReplaceLineEndings(" ") ?? string.Empty;
        ProfileDisplay = string.IsNullOrWhiteSpace(rule.ProfileName)
            ? LocalizationManager.Text("Rules_ProfileAll")
            : ProfileText.NameOf(rule.ProfileName);
        QuotaDisplay = QuotaOf(rule.Quota, quota);
        MatchedConnections = match?.MatchedConnections ?? 0;
        MatchedDisplay = MatchedOf(MatchedConnections, match?.LastMatchedAt);
        IsExpired = rule.IsExpired();
        StateDisplay = state;
        NetworkDisplay = NetworkOf(rule);
    }

    public BandwidthRule Rule { get; }
    /// <summary>It was set to end at a time that has passed.</summary>
    public bool IsExpired { get; }
    /// <summary>Does nothing until it's turned on, whether it was turned off or ran out.</summary>
    public bool IsOff => !Rule.Enabled || IsExpired;
    public string Target { get; }
    public string TargetShort { get; }
    public string Name { get; }
    public string ActionDisplay { get; }
    public string LimitDisplay { get; }
    public string ScheduleDisplay { get; }
    public string NetworkDisplay { get; }
    public string GroupDisplay { get; }
    public string NoteDisplay { get; }
    public string ProfileDisplay { get; }
    public string QuotaDisplay { get; }
    public long MatchedConnections { get; }
    public string MatchedDisplay { get; }
    public string StateDisplay { get; }
    internal VerifiedSigner? NewPublisher { get; init; }
    public bool CanUpdatePublisher => NewPublisher is not null;

    /// <summary>The State column: On, what its used-up data cap does, or the first thing that keeps the rule from applying.</summary>
    internal static string StateOf(RuleStanding standing, BandwidthRule? overriddenBy) => standing.State switch
    {
        RuleState.Applies => LocalizationManager.Text("Rules_On"),
        RuleState.Off => LocalizationManager.Text("Rules_Off"),
        RuleState.Expired => LocalizationManager.Text("Rules_Expired"),
        RuleState.OtherProfile => LocalizationManager.Text("Rules_InactiveProfile"),
        RuleState.Waiting when standing.StartsAt is { } start => LocalizationManager.Format("Rules_WaitingFor",
            RuleStandings.WhenText(start, DateTime.Now, CultureInfo.CurrentCulture)),
        RuleState.Waiting => LocalizationManager.Text("Rules_OutsideHours"),
        RuleState.NetworkUnknown => LocalizationManager.Text("Rules_NetworkUnknown"),
        RuleState.OtherNetwork => LocalizationManager.Text("Rules_OtherNetwork"),
        RuleState.NotMetered => LocalizationManager.Text("Rules_NotMetered"),
        RuleState.NeedsServiceName => LocalizationManager.Text("Rules_NeedsServiceName"),
        RuleState.DataCapBlocks => LocalizationManager.Text("Rules_CapBlocks"),
        RuleState.DataCapSlows => LocalizationManager.Format("Rules_CapSlows",
            ProcessViewModel.FormatBytes(standing.Rule.Quota?.ThrottleBytesPerSecond ?? 0)),
        RuleState.Overridden => LocalizationManager.Format("Rules_OverriddenBy", overriddenBy is null ? string.Empty
            : overriddenBy.Name.Length > 0 ? overriddenBy.Name : RulesViewModel.ShortTarget(TargetOf(overriddenBy))),
        RuleState.PublisherRenamed => LocalizationManager.Format("Rules_PublisherRenamed", standing.NewPublisher!.Name),
        RuleState.PublisherRenameUnconfirmed => LocalizationManager.Format("Rules_PublisherUnconfirmed", standing.NewPublisher!.Name),
        RuleState.OtherPublisher => LocalizationManager.Text("Rules_OtherPublisher"),
        _ => throw new ArgumentOutOfRangeException(nameof(standing), standing.State, null)
    };

    internal static string TargetOf(BandwidthRule rule) =>
        rule.ServiceName is { } service ? LocalizationManager.Format("Rules_ServiceTarget", service)
        : rule.ProcessPath ?? rule.ProcessName ?? string.Empty;

    /// <summary>
    /// The Limit column: a Limit rule's rates, whether each process has them to itself, then the
    /// priority when it isn't Normal, and whether it's left out of the whole-PC limit. A blocked
    /// program has nothing to share, so a Block rule shows none of it. Any rule says when it's only
    /// for the internet or the local network, and when it covers the programs its program starts.
    /// </summary>
    internal static string LimitAndPriorityOf(BandwidthRule rule)
    {
        var parts = new List<string>(6);
        if (rule.Action == RuleAction.Limit)
            parts.Add(LimitOf(rule));
        // With a connection filter the rule has one limit for all it matches.
        if (rule.Action != RuleAction.Block && !rule.HasConnectionFilters
            && (rule.LimitEachProcess || HostPrograms.Contains(rule.ProcessName ?? string.Empty, rule.ProcessPath)))
            parts.Add(LocalizationManager.Text("Rules_EachProcessNote"));
        if (rule.Action != RuleAction.Block && rule.TrafficPriority != TrafficPriority.Normal)
            parts.Add(LocalizationManager.Format("Rules_PriorityNote", AppLimitActions.PriorityName(rule.TrafficPriority)));
        if (rule.Action != RuleAction.Block && rule.SkipPcLimit)
            parts.Add(LocalizationManager.Text("Rules_SkipPcLimitNote"));
        if (ScopeOf(rule.TrafficScope) is { } scope)
            parts.Add(scope);
        if (rule.IncludeChildren)
            parts.Add(LocalizationManager.Text("Rules_IncludeChildrenNote"));
        return string.Join(" · ", parts);
    }

    /// <summary>"Internet only" or "Local network only", or null for a rule on all traffic.</summary>
    internal static string? ScopeOf(TrafficScope scope) =>
        scope == TrafficScope.All ? null
        : LocalizationManager.Text(scope == TrafficScope.Internet ? "RuleEditor_ScopeInternet" : "RuleEditor_ScopeLocal");

    /// <summary>The rates a Limit rule holds the app to, in the directions it limits.</summary>
    internal static string LimitOf(BandwidthRule rule)
    {
        var down = rule.Direction is RuleDirection.Upload ? 0 : rule.DownloadBytesPerSecond;
        var up = rule.Direction is RuleDirection.Download ? 0 : rule.UploadBytesPerSecond;
        var parts = new List<string>(2);
        if (down > 0) parts.Add("↓ " + ProcessViewModel.FormatBytes(down));
        if (up > 0) parts.Add("↑ " + ProcessViewModel.FormatBytes(up));
        return parts.Count == 0 ? LocalizationManager.Text("Limit_None") : string.Join("  ", parts);
    }

    internal static string ScheduleOf(RuleSchedule? schedule)
    {
        // The engine only uses a time window with both ends, so a lone time still means always.
        if (schedule is null ||
            (schedule is not { StartTime: not null, EndTime: not null } && schedule.ActiveDays is not { Length: > 0 }))
            return LocalizationManager.Text("Rules_Always");

        var culture = CultureInfo.CurrentCulture;
        var parts = new List<string>(2);
        if (schedule is { StartTime: { } start, EndTime: { } end })
        {
            foreach (var hours in (schedule.MoreHours ?? []).Prepend(new ScheduleHours(start, end)))
            {
                if (hours is { StartTime: { } from, EndTime: { } to })
                    parts.Add(LocalizationManager.Format("Rules_TimeRange", from.ToString("t", culture), to.ToString("t", culture)));
            }
        }
        if (schedule.ActiveDays is { Length: > 0 } days)
            parts.Add(DaysOf(days, culture));
        return LocalizationManager.JoinPhrases(parts);
    }

    /// <summary>
    /// The Network column: empty for a rule that applies on any network, else whether it needs a
    /// metered connection and the networks it applies on, as they were typed.
    /// </summary>
    internal static string NetworkOf(BandwidthRule rule)
    {
        if (rule.NetworkNames is not { Length: > 0 } names)
            return rule.MeteredOnly ? LocalizationManager.Text("Rules_MeteredOnly") : string.Empty;
        return LocalizationManager.Format(rule.MeteredOnly ? "Rules_MeteredOnNetworks" : "Rules_OnNetworks",
            LocalizationManager.JoinList(names));
    }

    /// <summary>
    /// The days in week order, with three or more days in a row shortened to a range:
    /// "Mon to Fri, Sun" instead of six names.
    /// </summary>
    internal static string DaysOf(DayOfWeek[] days, CultureInfo culture)
    {
        string Name(DayOfWeek day) => culture.DateTimeFormat.GetAbbreviatedDayName(day);
        var week = WeekOrder(culture).ToList();
        var parts = new List<string>();
        for (int i = 0; i < week.Count; i++)
        {
            if (!days.Contains(week[i]))
                continue;
            int last = i;
            while (last + 1 < week.Count && days.Contains(week[last + 1]))
                last++;
            if (last - i >= 2)
                parts.Add(LocalizationManager.Format("Rules_TimeRange", Name(week[i]), Name(week[last])));
            else
                parts.AddRange(week.Skip(i).Take(last - i + 1).Select(Name));
            i = last;
        }
        return LocalizationManager.JoinList(parts);
    }

    /// <summary>The days of the week starting from the culture's first day.</summary>
    internal static IEnumerable<DayOfWeek> WeekOrder(CultureInfo culture)
    {
        var first = (int)culture.DateTimeFormat.FirstDayOfWeek;
        return Enumerable.Range(0, 7).Select(i => (DayOfWeek)((first + i) % 7));
    }

    /// <summary>The month and day the way the language writes them, with the month cut short: "Dec 15".</summary>
    internal static string ShortDate(DateOnly date, CultureInfo culture) =>
        date.ToString(culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), culture);

    private static string QuotaOf(QuotaConfig? quota, RulesViewModel.QuotaUsage? usage)
    {
        if (quota is null)
            return string.Empty;
        // In the unit the cap was typed in, so a 10 GB plan reads "4.21 GB of 10 GB". One set in
        // bytes through the API shows as before.
        var unit = CapUnits.Exact(quota.LimitBytes);
        var used = unit is { } typed ? CapUnits.Format(usage?.UsedBytes ?? 0, typed) : ProcessViewModel.FormatTotalBytes(usage?.UsedBytes ?? 0);
        var limit = unit is { } same ? CapUnits.Format(quota.LimitBytes, same) : ProcessViewModel.FormatTotalBytes(quota.LimitBytes);
        var text = quota switch
        {
            // "This month" would be wrong for one that began on the 15th.
            { Period: QuotaPeriod.Monthly, ResetDay: not 1 } => LocalizationManager.Format("Rules_QuotaSince", used, limit,
                ShortDate(quota.PeriodStartOn(DateOnly.FromDateTime(DateTime.Now)), CultureInfo.CurrentCulture)),
            { Period: QuotaPeriod.Monthly } => LocalizationManager.Format("Rules_QuotaMonthly", used, limit),
            { Period: QuotaPeriod.Weekly } => LocalizationManager.Format("Rules_QuotaWeekly", used, limit),
            _ => LocalizationManager.Format("Rules_QuotaDaily", used, limit)
        };
        return usage switch
        {
            { IsExceeded: true } => $"{text} {LocalizationManager.Text("Rules_QuotaUsedUp")}",
            { RunsOutAt: { } at } => LocalizationManager.Format("Rules_QuotaRunsOut", text, TimeOrDay(at.ToLocalTime(), CultureInfo.CurrentCulture)),
            { WillLast: true } => LocalizationManager.Format("Rules_QuotaLasts", text),
            _ => text
        };
    }

    /// <summary>The Matched column: how many connections the rule decided about, and when the last one came up.</summary>
    private static string MatchedOf(long connections, DateTime? last) =>
        connections == 0 || last is null
            ? LocalizationManager.Text("Rules_NotMatched")
            : LocalizationManager.Format("Rules_Matched", connections.ToString("N0", CultureInfo.CurrentCulture),
                TimeOrDay(last.Value.ToLocalTime(), CultureInfo.CurrentCulture));

    /// <summary>The time when it's today, or else the day.</summary>
    private static string TimeOrDay(DateTime at, CultureInfo culture) =>
        at.Date == DateTime.Today ? at.ToString("t", culture) : ShortDate(DateOnly.FromDateTime(at), culture);
}

/// <summary>One line of the alerts list.</summary>
public sealed class AlertRow
{
    internal AlertRow(BandwidthAlertRule alert)
    {
        Alert = alert;
        Name = NameOf(alert);
        Target = alert.ProcessPath ?? alert.ProcessName ?? LocalizationManager.Text("Alerts_EveryApp");
        TargetShort = RulesViewModel.ShortTarget(Target);
        DirectionDisplay = LocalizationManager.Text(alert.Direction switch
        {
            RuleDirection.Download => "Alerts_Download",
            RuleDirection.Upload => "Alerts_Upload",
            _ => "Alerts_Both"
        });
        ThresholdDisplay = ProcessViewModel.FormatBytes(alert.ThresholdBytesPerSecond);
        CooldownDisplay = LocalizationManager.Format("Alerts_CooldownMinutes",
            RuleDraft.Units(alert.CooldownSeconds, 60));
        StateDisplay = LocalizationManager.Text(alert.Enabled ? "Rules_On" : "Rules_Off");
    }

    public BandwidthAlertRule Alert { get; }
    public bool IsOff => !Alert.Enabled;
    public string Name { get; }
    public string Target { get; }
    public string TargetShort { get; }
    public string DirectionDisplay { get; }
    public string ThresholdDisplay { get; }
    public string CooldownDisplay { get; }
    public string StateDisplay { get; }

    internal static string NameOf(BandwidthAlertRule alert) =>
        alert.Name.Length > 0 ? alert.Name : alert.ProcessName ?? alert.ProcessPath ?? LocalizationManager.Text("Alerts_EveryApp");
}
