using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfComboBoxItem = System.Windows.Controls.ComboBoxItem;
using WpfControl = System.Windows.Controls.Control;
using WpfExpander = System.Windows.Controls.Expander;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace OpenNetLimit.UI;

/// <summary>
/// Adds or edits one rule. The save callback sends it to the service and returns the error to
/// show, so the dialog stays open with the user's fields when the service turns it down.
/// </summary>
public partial class RuleEditorDialog : Window
{
    private readonly BandwidthRule? _original;
    private readonly Func<BandwidthRule, Task<string?>> _save;
    private readonly WpfCheckBox[] _dayChecks = new WpfCheckBox[7];
    private readonly List<(WpfTextBox Start, WpfTextBox End)> _moreHours = [];
    private readonly NetworkState? _currentNetwork;
    private readonly RateDisplayUnit _rateUnit;

    /// <summary>The "each process" box as the user left it, while the program holds it ticked. Null otherwise.</summary>
    private bool? _eachProcessChoice;

    /// <param name="currentNetwork">The network the service last said the PC is on, for "Add current network".</param>
    /// <param name="availableProfiles">Named rule profiles configured on the service.</param>
    /// <param name="countriesWork">False when the service said it can't look countries up, so a rule on one matches nothing.</param>
    public RuleEditorDialog(BandwidthRule? original, Func<BandwidthRule, Task<string?>> save,
        NetworkState? currentNetwork = null, IReadOnlyList<string>? availableProfiles = null, bool countriesWork = true)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        _original = original;
        _save = save;
        _currentNetwork = currentNetwork;
        _rateUnit = DisplayUnits.RateUnit;
        var unitLabel = DisplayUnits.InputUnitLabel(_rateUnit);
        DownloadUnitText.Text = unitLabel;
        UploadUnitText.Text = unitLabel;
        ThrottleUnitText.Text = unitLabel;
        // Nothing to add until the service has said which networks the PC is on.
        AddNetworkButton.IsEnabled = NetworkPicker.Choices(currentNetwork).Length > 0;
        AddNetworkButton.ToolTip = AddNetworkButton.IsEnabled
            ? LocalizationManager.JoinList(NetworkPicker.Choices(currentNetwork))
            : LocalizationManager.Text("RuleEditor_AddNetworkDisabledHint");
        if (!countriesWork)
            CountryHintText.Text = LocalizationManager.JoinSentences([LocalizationManager.Text("RuleEditor_CountryHint"), LocalizationManager.Text("RuleEditor_CountryOff")]);
        Title = HeaderTitle.Text = LocalizationManager.Text(original is null ? "RuleEditor_AddTitle" : "RuleEditor_EditTitle");
        // The main button names what it does: a new rule is added, an existing one saved.
        SaveButton.Content = LocalizationManager.Text(original is null ? "Rules_Add" : "Action_Save");

        EditorChoices.Fill(ActionCombo,
            (RuleAction.Limit, "Rules_ActionLimit"), (RuleAction.Block, "Rules_ActionBlock"), (RuleAction.Allow, "Rules_ActionAllow"));
        EditorChoices.Fill(PriorityCombo,
            (TrafficPriority.High, "Priority_High"), (TrafficPriority.Normal, "Priority_Normal"), (TrafficPriority.Low, "Priority_Low"));
        EditorChoices.Fill(ScopeCombo,
            (TrafficScope.All, "RuleEditor_ScopeAll"), (TrafficScope.Internet, "RuleEditor_ScopeInternet"),
            (TrafficScope.Local, "RuleEditor_ScopeLocal"));
        EditorChoices.Fill(PeriodCombo,
            (QuotaPeriod.Daily, "RuleEditor_PeriodDaily"), (QuotaPeriod.Weekly, "RuleEditor_PeriodWeekly"),
            (QuotaPeriod.Monthly, "RuleEditor_PeriodMonthly"));
        foreach (var unit in CapUnits.All)
            QuotaUnitCombo.Items.Add(new WpfComboBoxItem { Content = CapUnits.Label(unit), Tag = unit });
        for (var day = 1; day <= 31; day++)
            ResetDayCombo.Items.Add(new WpfComboBoxItem { Content = day.ToString(CultureInfo.CurrentCulture), Tag = day });
        EditorChoices.Fill(QuotaActionCombo,
            (QuotaAction.Throttle, "RuleEditor_QuotaThrottle"), (QuotaAction.Block, "RuleEditor_QuotaBlock"),
            (QuotaAction.WarnOnly, "RuleEditor_QuotaWarn"));
        EditorChoices.FillDurations(DurationCombo, original?.ActiveUntil);
        FillProfileChoices(availableProfiles, original?.ProfileName);
        ProtocolCombo.Items.Add(new WpfComboBoxItem { Content = LocalizationManager.Text("RuleEditor_ProtocolAny"), Tag = string.Empty });
        ProtocolCombo.Items.Add(new WpfComboBoxItem { Content = "TCP", Tag = "Tcp" });
        ProtocolCombo.Items.Add(new WpfComboBoxItem { Content = "UDP", Tag = "Udp" });
        AddDayChecks();

        ShowDraft(original is null ? RuleDraft.ForNew(_rateUnit) : RuleDraft.From(original, _rateUnit));
        UpdateFieldStates();
        UpdateWildcardButton();
        UpdateSections();
        if (original is not null)
            OpenUsedSections(original);
        WatchSections();
        // On a screen too short for the form it scrolls instead of cutting off the buttons.
        MaxHeight = SystemParameters.WorkArea.Height;
        Loaded += (_, _) =>
        {
            // From here a section opens inside the window. Growing would push the buttons off the screen.
            Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            // A service rule names no program, so start where its target is.
            (original?.ServiceName is null ? ProgramBox : ServiceBox).Focus();
        };
    }

    private IEnumerable<WpfExpander> Sections =>
        [WhenExpander, NetworksExpander, QuotaExpander, ConnectionFiltersExpander, OrganizeExpander];

    /// <summary>What an existing rule already uses is open from the start, so nothing about it is hidden.</summary>
    private void OpenUsedSections(BandwidthRule rule)
    {
        WhenExpander.IsExpanded = rule.Schedule is not null || rule.ActiveUntil is not null;
        NetworksExpander.IsExpanded = rule.MeteredOnly || rule.NetworkNames is { Length: > 0 };
        QuotaExpander.IsExpanded = rule.Quota is not null;
        ConnectionFiltersExpander.IsExpanded = rule.HasConnectionFilters || !string.IsNullOrWhiteSpace(rule.PublisherFilter);
    }

    private void WatchSections()
    {
        RoutedEventHandler update = (_, _) => UpdateSections();
        AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) =>
        {
            UpdateSections();
            ShowSpeedsInOtherUnit();
        }));
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => UpdateSections()));
        AddHandler(ToggleButton.CheckedEvent, update);
        AddHandler(ToggleButton.UncheckedEvent, update);
        foreach (var section in Sections)
        {
            section.Expanded += (_, _) =>
            {
                if (IsLoaded)
                    Dispatcher.BeginInvoke(() => section.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
            };
        }
    }

    /// <summary>Puts what each section is set to in its heading, for the eye and for a screen reader.</summary>
    private void UpdateSections()
    {
        var draft = ReadDraft();
        Show(WhenExpander, RuleSections.When(draft, draft.Duration == RuleDurationPreset.Forever ? null : LabelOf(DurationCombo)));
        Show(NetworksExpander, RuleSections.Networks(draft));
        Show(QuotaExpander, RuleSections.DataCap(draft, LabelOf(PeriodCombo)));
        Show(ConnectionFiltersExpander, RuleSections.Connections(draft));
        Show(OrganizeExpander, RuleSections.Organize(draft, draft.ProfileName.Length == 0 ? null : LabelOf(ProfileCombo)));
        ShowEachProcess(draft.AlwaysEachProcess);
        IncludeChildrenCheck.Visibility = draft.CanIncludeChildren ? Visibility.Visible : Visibility.Collapsed;

        static string LabelOf(WpfComboBox combo) => (combo.SelectedItem as WpfComboBoxItem)?.Content as string ?? string.Empty;
        static void Show(WpfExpander section, string summary)
        {
            section.Tag = summary;
            AutomationProperties.SetHelpText(section, summary);
        }
    }

    /// <summary>
    /// Holds the "each process" box ticked for a program that runs other apps, and says why. The
    /// rule keeps what the user chose, so the box goes back to it with another program.
    /// </summary>
    private void ShowEachProcess(bool always)
    {
        if (always == _eachProcessChoice.HasValue)
            return;
        var choice = _eachProcessChoice ?? EachProcessCheck.IsChecked == true;
        _eachProcessChoice = always ? choice : null;
        EachProcessCheck.IsChecked = always || choice;
        EachProcessCheck.IsEnabled = !always;
        EachProcessAlwaysText.Visibility = always ? Visibility.Visible : Visibility.Collapsed;
        if (always && IsLoaded)
            Announce.Now(EachProcessAlwaysText);
    }

    /// <summary>"= ↓ 67.1 Mbps  ↑ 8.4 Mbps" under the boxes, and no "KB/s" beside a speed that says its own unit.</summary>
    private void ShowSpeedsInOtherUnit()
    {
        SpeedOtherText.Text = EditorChoices.InOtherUnit(DownloadBox, UploadBox, _rateUnit);
        // Hidden rather than collapsed, so the box after it stays where it is.
        foreach (var (box, unit) in new[] { (DownloadBox, DownloadUnitText), (UploadBox, UploadUnitText), (ThrottleBox, ThrottleUnitText) })
            unit.Visibility = DisplayUnits.SaysItsUnit(box.Text, _rateUnit) ? Visibility.Hidden : Visibility.Visible;

        ThrottleOtherText.Text = EditorChoices.InOtherUnit(ThrottleBox, _rateUnit);
        ThrottleOtherText.Visibility = ThrottleOtherText.Text.Length > 0 && ThrottlePanel.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void AddDayChecks()
    {
        var culture = CultureInfo.CurrentCulture;
        foreach (var day in RuleRow.WeekOrder(culture))
        {
            var check = new WpfCheckBox
            {
                Content = culture.DateTimeFormat.GetAbbreviatedDayName(day),
                Margin = new Thickness(0, 4, 12, 4)
            };
            AutomationProperties.SetName(check, culture.DateTimeFormat.GetDayName(day));
            _dayChecks[(int)day] = check;
            DaysPanel.Children.Add(check);
        }
    }

    /// <summary>Another start and end under the first ones, with a button that takes them out again.</summary>
    private WpfTextBox AddHours(string start, string end)
    {
        var startBox = new WpfTextBox { Width = 80, Text = start };
        var endBox = new WpfTextBox { Width = 80, Text = end };
        AutomationProperties.SetName(startBox, LocalizationManager.Text("RuleEditor_StartTimeAutomation"));
        AutomationProperties.SetName(endBox, LocalizationManager.Text("RuleEditor_EndTimeAutomation"));
        var remove = new System.Windows.Controls.Button
        {
            Content = "\uE74D",
            Style = (Style)FindResource("IconButton"),
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = LocalizationManager.Text("RuleEditor_RemoveHours")
        };
        AutomationProperties.SetName(remove, LocalizationManager.Text("RuleEditor_RemoveHours"));
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(142, 0, 0, 10) };
        row.Children.Add(startBox);
        row.Children.Add(new TextBlock { Text = LocalizationManager.Text("RuleEditor_To"), Style = (Style)FindResource("InlineText") });
        row.Children.Add(endBox);
        row.Children.Add(remove);
        var boxes = (startBox, endBox);
        remove.Click += (_, _) =>
        {
            _moreHours.Remove(boxes);
            MoreHoursPanel.Children.Remove(row);
            UpdateSections();
            // The button that had the focus is gone.
            AddHoursButton.Focus();
        };
        _moreHours.Add(boxes);
        MoreHoursPanel.Children.Add(row);
        return startBox;
    }

    private void OnAddHours(object sender, RoutedEventArgs e) => AddHours(string.Empty, string.Empty).Focus();

    private void FillProfileChoices(IReadOnlyList<string>? availableProfiles, string? existingProfile)
    {
        ProfileCombo.Items.Add(new WpfComboBoxItem
        {
            Content = LocalizationManager.Text("Rules_ProfileAll"),
            Tag = string.Empty
        });
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in availableProfiles ?? [ProfilesState.DefaultProfileName])
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                ProfileCombo.Items.Add(new WpfComboBoxItem { Content = ProfileText.NameOf(trimmed), Tag = trimmed });
        }
        if (!string.IsNullOrWhiteSpace(existingProfile))
        {
            var trimmed = existingProfile.Trim();
            if (seen.Add(trimmed))
                ProfileCombo.Items.Add(new WpfComboBoxItem { Content = ProfileText.NameOf(trimmed), Tag = trimmed });
        }
    }

    private void SelectProfile(string profileName)
    {
        var trimmed = profileName.Trim();
        foreach (WpfComboBoxItem item in ProfileCombo.Items)
        {
            if (item.Tag is string tag && tag.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                ProfileCombo.SelectedItem = item;
                return;
            }
        }
        ProfileCombo.SelectedIndex = 0;
    }

    private void ShowDraft(RuleDraft draft)
    {
        ProgramBox.Text = draft.ProcessName;
        PathBox.Text = draft.ProcessPath;
        ServiceBox.Text = draft.ServiceName;
        NameBox.Text = draft.Name;
        EditorChoices.Select(ActionCombo, draft.Action);
        EditorChoices.Select(PriorityCombo, draft.TrafficPriority);
        IncludeChildrenCheck.IsChecked = draft.IncludeChildren;
        SkipPcLimitCheck.IsChecked = draft.SkipPcLimit;
        DownloadBox.Text = draft.DownloadKbps;
        UploadBox.Text = draft.UploadKbps;
        EachProcessCheck.IsChecked = draft.LimitEachProcess;
        StartBox.Text = draft.ScheduleStart;
        EndBox.Text = draft.ScheduleEnd;
        foreach (var (start, end) in draft.MoreHours)
            AddHours(start, end);
        for (var i = 0; i < 7; i++)
            _dayChecks[i].IsChecked = draft.Days[i];
        EditorChoices.Select(DurationCombo, draft.Duration);
        MeteredOnlyCheck.IsChecked = draft.MeteredOnly;
        NetworksBox.Text = draft.NetworkNames;
        GroupBox.Text = draft.GroupName;
        NoteBox.Text = draft.Note;
        SelectProfile(draft.ProfileName);
        EnabledCheck.IsChecked = draft.Enabled;
        EditorChoices.Select(ScopeCombo, draft.TrafficScope);
        RemoteAddressBox.Text = draft.RemoteAddressFilter;
        RemotePortBox.Text = draft.RemotePortFilter;
        SelectProtocol(draft.ProtocolFilter);
        DomainBox.Text = draft.DnsDomainFilter;
        CountryBox.Text = draft.CountryFilter;
        PublisherBox.Text = draft.PublisherFilter;
        QuotaCheck.IsChecked = draft.HasQuota;
        QuotaBox.Text = draft.QuotaAmount;
        EditorChoices.Select(QuotaUnitCombo, draft.QuotaUnit);
        EditorChoices.Select(PeriodCombo, draft.QuotaPeriod);
        ResetDayCombo.SelectedIndex = Math.Clamp(draft.QuotaResetDay, 1, 31) - 1;
        EditorChoices.Select(QuotaActionCombo, draft.QuotaAction);
        ThrottleBox.Text = draft.ThrottleKbps;
    }

    private void SelectProtocol(string protocol)
    {
        var trimmed = protocol.Trim();
        foreach (WpfComboBoxItem item in ProtocolCombo.Items)
        {
            if (item.Tag is string tag && tag.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                ProtocolCombo.SelectedItem = item;
                return;
            }
        }
        if (trimmed.Length > 0)
        {
            var custom = new WpfComboBoxItem { Content = trimmed, Tag = trimmed };
            ProtocolCombo.Items.Add(custom);
            ProtocolCombo.SelectedItem = custom;
            return;
        }
        ProtocolCombo.SelectedIndex = 0;
    }

    private RuleDraft ReadDraft()
    {
        var draft = new RuleDraft
        {
            ProcessName = ProgramBox.Text,
            ProcessPath = PathBox.Text,
            ServiceName = ServiceBox.Text,
            Name = NameBox.Text,
            Action = EditorChoices.Selected(ActionCombo, RuleAction.Limit),
            TrafficPriority = EditorChoices.Selected(PriorityCombo, TrafficPriority.Normal),
            IncludeChildren = IncludeChildrenCheck.IsChecked == true,
            SkipPcLimit = SkipPcLimitCheck.IsChecked == true,
            RateUnit = _rateUnit,
            DownloadKbps = DownloadBox.Text,
            UploadKbps = UploadBox.Text,
            LimitEachProcess = _eachProcessChoice ?? EachProcessCheck.IsChecked == true,
            ScheduleStart = StartBox.Text,
            ScheduleEnd = EndBox.Text,
            MoreHours = [.. _moreHours.Select(boxes => (boxes.Start.Text, boxes.End.Text))],
            Duration = EditorChoices.Selected(DurationCombo, RuleDurationPreset.Forever),
            MeteredOnly = MeteredOnlyCheck.IsChecked == true,
            NetworkNames = NetworksBox.Text,
            GroupName = GroupBox.Text,
            Note = NoteBox.Text,
            ProfileName = ProfileCombo.SelectedItem is WpfComboBoxItem { Tag: string prof } ? prof : string.Empty,
            Enabled = EnabledCheck.IsChecked == true,
            TrafficScope = EditorChoices.Selected(ScopeCombo, TrafficScope.All),
            RemoteAddressFilter = RemoteAddressBox.Text,
            RemotePortFilter = RemotePortBox.Text,
            ProtocolFilter = ProtocolCombo.SelectedItem is WpfComboBoxItem { Tag: string p } ? p : string.Empty,
            DnsDomainFilter = DomainBox.Text,
            CountryFilter = CountryBox.Text,
            PublisherFilter = PublisherBox.Text,
            HasQuota = QuotaCheck.IsChecked == true,
            QuotaAmount = QuotaBox.Text,
            QuotaUnit = EditorChoices.Selected(QuotaUnitCombo, CapUnit.Gigabytes),
            QuotaPeriod = EditorChoices.Selected(PeriodCombo, QuotaPeriod.Daily),
            QuotaResetDay = ResetDayCombo.SelectedIndex + 1,
            QuotaAction = EditorChoices.Selected(QuotaActionCombo, QuotaAction.Throttle),
            ThrottleKbps = ThrottleBox.Text
        };
        for (var i = 0; i < 7; i++)
            draft.Days[i] = _dayChecks[i].IsChecked == true;
        return draft;
    }

    private void OnChoiceChanged(object sender, RoutedEventArgs e) => UpdateFieldStates();

    private void OnPathTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateWildcardButton();
        _ = ShowPathMatchesAsync();
    }

    /// <summary>
    /// Names the running programs the path matches, or says that none do. It waits for a pause in the
    /// typing, so half a path isn't looked up and a screen reader doesn't speak up at every letter.
    /// </summary>
    private async Task ShowPathMatchesAsync()
    {
        var typed = PathBox.Text;
        var path = typed.Trim().Trim('"').Trim();
        // A screenshot would otherwise show what this PC runs.
        if (path.Length == 0 || MarketingCapture.IsEnabled)
        {
            PathMatchText.Visibility = Visibility.Collapsed;
            return;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        if (PathBox.Text != typed)
            return;
        var running = await Task.Run(RunningPrograms.ReadPaths);
        if (PathBox.Text != typed)
            return;
        PathMatchText.Text = PathMatches(path, running);
        PathMatchText.Visibility = Visibility.Visible;
        Announce.Now(PathMatchText);
    }

    private const int MaxPathMatchNames = 8;

    internal static string PathMatches(string path, IEnumerable<string> running)
    {
        // The rule itself decides, so svchost, which no path covers, isn't named here either.
        var rule = new BandwidthRule { ProcessPath = path };
        var names = running
            .Select(program => (Path: program, Name: ProcessNames.Normalize(System.IO.Path.GetFileName(program)) ?? string.Empty))
            .Where(program => rule.MatchesProcessIgnoringPublisher(program.Name, program.Path))
            .Select(program => program.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var listed = LocalizationManager.JoinList(names.Take(MaxPathMatchNames));
        return names.Count switch
        {
            0 => LocalizationManager.Text("RuleEditor_PathMatchesNone"),
            <= MaxPathMatchNames => LocalizationManager.Format("RuleEditor_PathMatches", listed),
            _ => LocalizationManager.Format("RuleEditor_PathMatchesMore", listed, names.Count - MaxPathMatchNames)
        };
    }

    private void UpdateWildcardButton()
    {
        if (WildcardPathButton is null || PathBox is null)
            return;
        var suggested = VersionedPathWildcards.SuggestWildcardPath(PathBox.Text);
        WildcardPathButton.Visibility = suggested is not null ? Visibility.Visible : Visibility.Collapsed;
        if (suggested is not null)
            WildcardPathButton.Tag = suggested;
    }

    private void OnUseVersionWildcard(object sender, RoutedEventArgs e)
    {
        if (WildcardPathButton.Tag is string suggested && !string.IsNullOrWhiteSpace(suggested))
            PathBox.Text = suggested;
    }

    /// <summary>Speeds only apply to Limit, and the data cap fields only when the cap is on.</summary>
    private void UpdateFieldStates()
    {
        // Selection and check events can fire while the window is still being built.
        if (ThrottlePanel is null || QuotaActionCombo is null || ShortMonthText is null)
            return;
        var action = EditorChoices.Selected(ActionCombo, RuleAction.Limit);
        DownloadBox.IsEnabled = UploadBox.IsEnabled = action == RuleAction.Limit;
        SpeedPanel.Visibility = action == RuleAction.Limit ? Visibility.Visible : Visibility.Collapsed;
        // A blocked program sends nothing to share out.
        PriorityCombo.IsEnabled = action != RuleAction.Block;
        PriorityPanel.Visibility = SkipPcLimitCheck.Visibility = action != RuleAction.Block ? Visibility.Visible : Visibility.Collapsed;
        var quota = QuotaCheck.IsChecked == true;
        QuotaBox.IsEnabled = QuotaUnitCombo.IsEnabled = PeriodCombo.IsEnabled = ResetDayCombo.IsEnabled
            = QuotaActionCombo.IsEnabled = ThrottleBox.IsEnabled = quota;
        ResetDayRow.Visibility = EditorChoices.Selected(PeriodCombo, QuotaPeriod.Daily) == QuotaPeriod.Monthly
            ? Visibility.Visible
            : Visibility.Collapsed;
        // February has no 29th most years, so say what happens then.
        ShortMonthText.Visibility = ResetDayCombo.SelectedIndex >= 28 ? Visibility.Visible : Visibility.Collapsed;
        ThrottlePanel.Visibility = EditorChoices.Selected(QuotaActionCombo, QuotaAction.Throttle) == QuotaAction.Throttle
            ? Visibility.Visible
            : Visibility.Collapsed;
        ShowSpeedsInOtherUnit();
    }

    /// <summary>Adds the network the PC's traffic goes out on, as the service last read it, to the list.</summary>
    private void OnAddNetwork(object sender, RoutedEventArgs e) => NetworkPicker.Add(AddNetworkButton, _currentNetwork, NetworksBox);

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        if (EditorChoices.BrowseForProgram(this, PathBox.Text) is not { } path)
            return;
        PathBox.Text = path;
        if (ProgramBox.Text.Trim().Length == 0)
            ProgramBox.Text = System.IO.Path.GetFileName(path);
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var result = ReadDraft().Build(_original);
        if (result.ErrorText is { } wrong)
        {
            ShowError(wrong, FieldFor(result.Field));
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = false;
        var error = await _save(result.Rule!);
        SaveButton.IsEnabled = true;
        if (error is not null)
        {
            ShowError(error, null);
            return;
        }
        if (IsVisible)
            DialogResult = true;
    }

    private WpfControl? FieldFor(DraftField field) => field switch
    {
        DraftField.Target => ProgramBox,
        DraftField.Service => ServiceBox,
        DraftField.Download => DownloadBox,
        DraftField.Upload => UploadBox,
        DraftField.Start => StartBox,
        DraftField.End => EndBox,
        DraftField.MoreHours => _moreHours.Where(boxes => !RuleDraft.IsBlank((boxes.Start.Text, boxes.End.Text)))
            .SelectMany(boxes => new[] { boxes.Start, boxes.End }).FirstOrDefault(box => !RuleDraft.IsTime(box.Text)),
        DraftField.Quota => QuotaBox,
        DraftField.Throttle => ThrottleBox,
        DraftField.RemoteAddress => RemoteAddressBox,
        DraftField.RemotePort => RemotePortBox,
        DraftField.Domain => DomainBox,
        DraftField.Country => CountryBox,
        _ => null
    };

    private void ShowError(string message, WpfControl? field)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        Announce.Now(ErrorText);
        if (field is null)
            return;
        // A closed section would hide the field, and nothing hidden can take the focus.
        for (DependencyObject? parent = field; parent is not null; parent = LogicalTreeHelper.GetParent(parent))
        {
            if (parent is WpfExpander section)
                section.IsExpanded = true;
        }
        UpdateLayout();
        (field as WpfTextBox)?.SelectAll();
        field.Focus();
        field.BringIntoView();
    }
}

/// <summary>Helpers the dialogs share.</summary>
internal static class EditorChoices
{
    /// <summary>
    /// Shows what a speed box holds in the other unit: "8192 KB/s = 67.1 Mbps". The label beside
    /// the box goes while the text says its own unit: "20 Mbps = 2.4 MB/s".
    /// </summary>
    public static void ShowOtherUnit(WpfTextBox box, TextBlock label, TextBlock other, RateDisplayUnit unit)
    {
        label.Visibility = DisplayUnits.SaysItsUnit(box.Text, unit) ? Visibility.Collapsed : Visibility.Visible;
        other.Text = InOtherUnit(box, unit);
    }

    /// <summary>
    /// What a speed box holds in the other unit, "= 2.4 MB/s", or nothing when it holds no speed.
    /// A screen reader reads it with the box.
    /// </summary>
    public static string InOtherUnit(WpfTextBox box, RateDisplayUnit unit)
    {
        var speed = DisplayUnits.InOtherUnit(box.Text, unit);
        var text = speed.Length == 0 ? string.Empty : $"= {speed}";
        AutomationProperties.SetHelpText(box, text);
        return text;
    }

    /// <summary>The same for a download and an upload box, on one line: "= ↓ 67.1 Mbps  ↑ 8.4 Mbps".</summary>
    public static string InOtherUnit(WpfTextBox download, WpfTextBox upload, RateDisplayUnit unit)
    {
        var speeds = new List<string>(2);
        if (InOtherUnit(download, unit) is { Length: > 0 } down)
            speeds.Add($"↓ {down[2..]}");
        if (InOtherUnit(upload, unit) is { Length: > 0 } up)
            speeds.Add($"↑ {up[2..]}");
        return speeds.Count == 0 ? string.Empty : $"= {string.Join("  ", speeds)}";
    }

    /// <summary>
    /// Fills a combo box in code because the app's ComboBox template has no editable mode or
    /// item template, so each item carries its enum value in <c>Tag</c> and its label as content.
    /// </summary>
    public static void Fill<T>(WpfComboBox combo, params (T Value, string Key)[] choices) where T : struct, Enum
    {
        foreach (var (value, key) in choices)
            combo.Items.Add(new WpfComboBoxItem { Content = LocalizationManager.Text(key), Tag = value });
    }

    /// <summary>How long a rule lasts, with keeping the end it has first when it has one.</summary>
    public static void FillDurations(WpfComboBox combo, DateTime? existingActiveUntil = null)
    {
        combo.Items.Clear();
        if (existingActiveUntil is { } until)
        {
            var local = (until.Kind == DateTimeKind.Local ? until : DateTime.SpecifyKind(until, DateTimeKind.Utc).ToLocalTime())
                .ToString("g", CultureInfo.CurrentCulture);
            combo.Items.Add(new WpfComboBoxItem
            {
                Content = LocalizationManager.Format("Duration_KeepUntil", local),
                Tag = RuleDurationPreset.KeepExisting
            });
        }
        Fill(combo,
            (RuleDurationPreset.Forever, "Duration_Forever"),
            (RuleDurationPreset.Minutes15, "Duration_15m"),
            (RuleDurationPreset.Hours1, "Duration_1h"),
            (RuleDurationPreset.Hours4, "Duration_4h"),
            (RuleDurationPreset.Hours24, "Duration_24h"));
        combo.SelectedIndex = 0;
    }

    public static void Select<T>(WpfComboBox combo, T value) where T : struct, Enum
    {
        foreach (WpfComboBoxItem item in combo.Items)
        {
            if (item.Tag is T tag && EqualityComparer<T>.Default.Equals(tag, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    public static T Selected<T>(WpfComboBox combo, T fallback) where T : struct, Enum =>
        combo.SelectedItem is WpfComboBoxItem { Tag: T value } ? value : fallback;

    /// <summary>Asks for a program file, starting in the folder of the path already typed.</summary>
    public static string? BrowseForProgram(Window owner, string currentPath)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = LocalizationManager.Text("RuleEditor_BrowseFilter"),
            CheckFileExists = true
        };
        var folder = System.IO.Path.GetDirectoryName(currentPath.Trim().Trim('"'));
        if (!string.IsNullOrEmpty(folder) && System.IO.Directory.Exists(folder))
            dialog.InitialDirectory = folder;
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
}
