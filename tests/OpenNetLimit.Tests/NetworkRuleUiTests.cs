using System.Windows;
using System.Windows.Controls.Primitives;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// Rules that follow the network in the app: the rule editor, the rules list and the app list's
/// quick changes. These resolve text, so they can't run while another test switches the language.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class NetworkRuleUiTests
{
    private static readonly NetworkState Hotspot = new() { Metered = true, NetworkNames = ["Phone hotspot"] };
    private static readonly NetworkState HomeWifi = new() { NetworkNames = ["Home WiFi"] };

    [Fact]
    public void TheEditor_ShowsTheConditionAndSavesWhatWasTyped()
    {
        var rule = new BandwidthRule
        {
            ProcessName = "steam", DownloadBytesPerSecond = 65_536, MeteredOnly = true, NetworkNames = ["Home WiFi", "Office"]
        };

        var draft = RuleDraft.From(rule);
        bool shownMetered = draft.MeteredOnly;
        var shownNetworks = draft.NetworkNames.Split(Environment.NewLine);
        draft.MeteredOnly = false;
        draft.NetworkNames = " office \r\n\r\nPhone hotspot\nOFFICE\n";
        var saved = draft.Build(rule).Rule!;

        Assert.True(shownMetered);
        Assert.Equal(new[] { "Home WiFi", "Office" }, shownNetworks);
        Assert.False(saved.MeteredOnly);
        Assert.Equal(new[] { "office", "Phone hotspot" }, saved.NetworkNames);
    }

    [Fact]
    public void EmptyingTheNetworks_LetsTheRuleApplyOnAnyNetwork()
    {
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 65_536, NetworkNames = ["Home WiFi"] };
        var draft = RuleDraft.From(rule);
        draft.NetworkNames = "  \r\n";

        var saved = draft.Build(rule).Rule!;

        Assert.Null(saved.NetworkNames);
        Assert.False(saved.HasNetworkCondition);
    }

    [Fact]
    public void AddingTheNetworkThePcIsOn_SkipsNamesAlreadyListed()
    {
        var text = RuleDraft.AddNetworks("home wifi", ["Home WiFi", "Network 2"]);

        Assert.Equal(new[] { "home wifi", "Network 2" }, text.Split(Environment.NewLine));
    }

    [Fact]
    public void TheRulesList_ShowsWhereTheRuleApplies()
    {
        var anywhere = new RuleRow(new BandwidthRule { ProcessName = "steam" }, null).NetworkDisplay;
        var metered = new RuleRow(new BandwidthRule { ProcessName = "steam", MeteredOnly = true }, null).NetworkDisplay;
        var named = RuleRow.NetworkOf(new BandwidthRule { NetworkNames = ["Home WiFi", "Office"] });
        var both = RuleRow.NetworkOf(new BandwidthRule { MeteredOnly = true, NetworkNames = ["Phone hotspot"] });

        Assert.Equal(string.Empty, anywhere);
        Assert.Equal(LocalizationManager.Text("Rules_MeteredOnly"), metered);
        Assert.Equal(LocalizationManager.Format("Rules_OnNetworks", "Home WiFi, Office"), named);
        Assert.Equal(LocalizationManager.Format("Rules_MeteredOnNetworks", "Phone hotspot"), both);
        Assert.All(new[] { metered, named, both }, text => Assert.DoesNotContain("Rules_", text));
        Assert.Contains("Home WiFi, Office", named);
        Assert.Contains("Phone hotspot", both);
    }

    [Fact]
    public void TheEditorWindow_ShowsAndSavesWhetherEachProcessGetsTheWholeLimit() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 65_536, LimitEachProcess = true };
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });

        bool? shown = editor.EachProcessCheck.IsChecked;
        editor.EachProcessCheck.IsChecked = false;
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.True(shown);
        Assert.False(saved!.LimitEachProcess);
    });

    [Fact]
    public void TheEditorWindow_AddsHoursAndTheRulesTabListsThem() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var rule = new BandwidthRule
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = 65_536,
            Schedule = new RuleSchedule { StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(12, 0) }
        };
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });
        System.Windows.Controls.TextBox[] Boxes() =>
            [.. editor.MoreHoursPanel.Children.OfType<System.Windows.Controls.StackPanel>().SelectMany(row => row.Children.OfType<System.Windows.Controls.TextBox>())];

        editor.AddHoursButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Boxes()[0].Text = "13:00";
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Null(saved);
        Boxes()[1].Text = "17:00";
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal([new ScheduleHours(new TimeOnly(13, 0), new TimeOnly(17, 0))], saved!.Schedule!.MoreHours!);
        Assert.Contains(LocalizationManager.Format("Rules_TimeRange", new TimeOnly(13, 0).ToString("t"), new TimeOnly(17, 0).ToString("t")),
            RuleRow.ScheduleOf(saved.Schedule));
    });

    [Fact]
    public void TheEditorWindow_HoldsTheEachProcessBoxTickedForAProgramThatRunsOtherApps() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var rule = new BandwidthRule { ProcessName = "java", DownloadBytesPerSecond = 65_536 };
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });
        (bool?, bool, Visibility) Box() =>
            (editor.EachProcessCheck.IsChecked, editor.EachProcessCheck.IsEnabled, editor.EachProcessAlwaysText.Visibility);
        (bool?, bool, Visibility) held = (true, false, Visibility.Visible);
        (bool?, bool, Visibility) free = (false, true, Visibility.Collapsed);

        Assert.Equal(held, Box());
        // One limit for all of them with a connection filter, and another program goes by the box.
        editor.RemotePortBox.Text = "443";
        Assert.Equal(free, Box());
        editor.RemotePortBox.Text = "";
        editor.PathBox.Text = "\"C:\\Games\\steam.exe\"";
        Assert.Equal(free, Box());
        editor.PathBox.Text = @"C:\Tools\python3.12.exe";
        Assert.Equal(held, Box());
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        // Saved as the user left it, and the list says what it comes to.
        Assert.False(saved!.LimitEachProcess);
        Assert.EndsWith(" · " + LocalizationManager.Text("Rules_EachProcessNote"), RuleRow.LimitAndPriorityOf(saved));
    });

    [Fact]
    public void TheEditorWindow_OffersTheProgramsItStarts_ButNotForWindowsDesktopOrAService() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 65_536, IncludeChildren = true };
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });

        Assert.Equal((true, Visibility.Visible), (editor.IncludeChildrenCheck.IsChecked, editor.IncludeChildrenCheck.Visibility));
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.True(saved!.IncludeChildren);
        Assert.EndsWith(" · " + LocalizationManager.Text("Rules_IncludeChildrenNote"), RuleRow.LimitAndPriorityOf(saved));

        editor.ServiceBox.Text = "BITS";
        Assert.Equal(Visibility.Collapsed, editor.IncludeChildrenCheck.Visibility);
        editor.ServiceBox.Text = "";
        editor.PathBox.Text = "\"C:\\Windows\\explorer.exe\"";
        Assert.Equal(Visibility.Collapsed, editor.IncludeChildrenCheck.Visibility);
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.False(saved.IncludeChildren);
    });

    [Fact]
    public void TheEditorWindow_LeavesTheProgramOutOfTheWholePcLimit() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var body = OpenNetLimit.CLI.Program.BuildAddRuleBody(["--process", "steam", "--action", "Allow", "--skip-pc-limit"], TextWriter.Null)!;
        var rule = new BandwidthRule { ProcessName = "steam", Action = RuleAction.Allow, SkipPcLimit = Equals(body["skipPcLimit"], true) };
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });

        Assert.True(editor.SkipPcLimitCheck.IsChecked);
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.True(saved!.SkipPcLimit);
        Assert.Equal(LocalizationManager.Text("Rules_SkipPcLimitNote"), RuleRow.LimitAndPriorityOf(saved));
    });

    [Fact]
    public void ANote_GoesFromOnlToTheEditor_AndThroughExportAndImport() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var body = OpenNetLimit.CLI.Program.BuildAddRuleBody(["--process", "steam", "--action", "Block", "--note", "Bedtime"], TextWriter.Null)!;
        var editor = new RuleEditorDialog(new BandwidthRule { ProcessName = "steam", Action = RuleAction.Block, Note = (string?)body["note"] }, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });
        Assert.Equal("Bedtime", editor.NoteBox.Text);
        Assert.Equal("Bedtime", editor.OrganizeExpander.Tag);
        editor.NoteBox.Text = " Bedtime, ask Ana ";
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        var engine = new RuleEngine();
        engine.AddRule(saved!);
        var other = new RuleEngine();
        other.ImportRules(engine.ExportRules());

        Assert.Equal("Bedtime, ask Ana", Assert.Single(other.GetAllRules()).Note);
        // A bug report never carries it.
        Assert.DoesNotContain("Bedtime", OpenNetLimit.Core.Diagnostics.DiagnoseBundle.RedactJson(engine.ExportRules(), includeApps: true));
        saved!.Note = new string('x', BandwidthRule.MaxNoteLength + 1);
        Assert.Throws<ArgumentException>(() => other.AddRule(saved));
    });

    [Fact]
    public void ARuleForInternetTrafficOnly_GoesFromOnlToTheEditorAndBack() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var body = OpenNetLimit.CLI.Program.BuildAddRuleBody(["--process", "backup", "--upload", "1024", "--scope", "internet"], TextWriter.Null)!;
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            Converters = { new EnumNameOrNumberConverter() }
        };
        var rule = System.Text.Json.JsonSerializer.Deserialize<BandwidthRule>(System.Text.Json.JsonSerializer.Serialize(body), options)!;
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        });

        Assert.Equal(TrafficScope.Internet, rule.TrafficScope);
        Assert.True(editor.ConnectionFiltersExpander.IsExpanded);
        Assert.Equal(LocalizationManager.Text("RuleEditor_ScopeInternet"), editor.ConnectionFiltersExpander.Tag);
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal(TrafficScope.Internet, saved!.TrafficScope);
        Assert.Equal(1024 * 1024, saved.UploadBytesPerSecond);
        Assert.EndsWith(" · " + LocalizationManager.Text("RuleEditor_ScopeInternet"), RuleRow.LimitAndPriorityOf(saved));
        Assert.Null(OpenNetLimit.CLI.Program.BuildAddRuleBody(["--process", "backup", "--upload", "1024", "--scope", "cloud"], TextWriter.Null));
    });

    [Fact]
    public void TheRulesList_SaysWhenEachProcessGetsTheWholeLimit()
    {
        var note = LocalizationManager.Text("Rules_EachProcessNote");
        var each = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 65_536, LimitEachProcess = true };
        var shared = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 65_536 };
        // One limit for all it matches, so the note would be wrong here.
        var filtered = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 65_536, LimitEachProcess = true, RemotePortFilter = 443 };

        Assert.Equal(RuleRow.LimitOf(each) + " · " + note, RuleRow.LimitAndPriorityOf(each));
        Assert.Equal(RuleRow.LimitOf(shared), RuleRow.LimitAndPriorityOf(shared));
        Assert.Equal(RuleRow.LimitOf(filtered), RuleRow.LimitAndPriorityOf(filtered));
        // Set through the API or onl. The processes share nothing, so the list has to say so.
        Assert.Equal(note, RuleRow.LimitAndPriorityOf(new BandwidthRule { ProcessName = "steam", Action = RuleAction.Allow, LimitEachProcess = true }));
        Assert.DoesNotContain("Rules_", note);
    }

    [Fact]
    public void TheEditorWindow_ShowsTheConditionAndAddsTheNetworkThePcIsOn() => WpfApp.Run(() =>
    {
        BandwidthRule? saved = null;
        var rule = new BandwidthRule
        {
            ProcessName = "steam", DownloadBytesPerSecond = 65_536, MeteredOnly = true, NetworkNames = ["Office"]
        };
        var editor = new RuleEditorDialog(rule, edited =>
        {
            saved = edited;
            return Task.FromResult<string?>(null);
        }, HomeWifi);

        bool? shownMetered = editor.MeteredOnlyCheck.IsChecked;
        var shownNetworks = editor.NetworksBox.Text;
        bool canAdd = editor.AddNetworkButton.IsEnabled;
        Click(editor.AddNetworkButton);
        editor.MeteredOnlyCheck.IsChecked = false;
        Click(editor.SaveButton);

        Assert.True(shownMetered);
        Assert.Equal("Office", shownNetworks);
        Assert.True(canAdd);
        Assert.NotNull(saved);
        Assert.False(saved.MeteredOnly);
        Assert.Equal(new[] { "Office", "Home WiFi" }, saved.NetworkNames);
    });

    [Fact]
    public void TheEditorWindow_AddsTheNetworkInUse_AndListsThemWhenThereAreSeveral() => WpfApp.Run(() =>
    {
        var withVpn = new NetworkState { NetworkNames = ["Home WiFi", "Work VPN"], InUseNames = ["Home WiFi"] };
        var editor = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null), withVpn);
        Click(editor.AddNetworkButton);
        var addedOne = editor.NetworksBox.Text;

        var twoInUse = new NetworkState { NetworkNames = ["Home WiFi", "Work VPN"], InUseNames = ["Home WiFi", "Work_VPN"] };
        var other = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null), twoInUse);
        var menu = NetworkPicker.Add(other.AddNetworkButton, twoInUse, other.NetworksBox);
        var addedBeforePicking = other.NetworksBox.Text;
        var items = menu!.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
        items[1].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent, items[1]));
        menu.IsOpen = false;

        Assert.Equal("Home WiFi", addedOne);
        Assert.Equal(string.Empty, addedBeforePicking);
        Assert.Equal(new[] { "Home WiFi", "Work_VPN" }, items.Select(item => ((System.Windows.Controls.TextBlock)item.Header).Text));
        Assert.Equal("Work_VPN", other.NetworksBox.Text);
    });

    [Fact]
    public void TheEditorWindow_BeforeTheNetworkIsKnown_HasNoNetworkToAdd() => WpfApp.Run(() =>
    {
        var editor = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null), currentNetwork: null);

        Assert.False(editor.AddNetworkButton.IsEnabled);
        Assert.False(editor.MeteredOnlyCheck.IsChecked);
        Assert.Equal(string.Empty, editor.NetworksBox.Text);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheEditorWindow_SaysWhenARuleOnCountriesWouldMatchNothing(bool countriesWork) => WpfApp.Run(() =>
    {
        var editor = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null), countriesWork: countriesWork);

        Assert.Contains(LocalizationManager.Text("RuleEditor_CountryHint"), editor.CountryHintText.Text);
        Assert.Equal(!countriesWork, editor.CountryHintText.Text.Contains(LocalizationManager.Text("RuleEditor_CountryOff")));
    });

    [Fact]
    public void TheApp_ReadsTheNetworkFromTheServicesStatus()
    {
        var status = ServiceStatusTracker.ParseDiagnostics(
            """{"running":true,"activeRules":1,"network":{"metered":true,"networkNames":["Phone hotspot"]}}""");

        Assert.Equal(Hotspot, status?.Network);
    }

    [Fact]
    public async Task SetLimit_OffTheRulesNetwork_AddsALimitInsteadOfChangingOneThatDoesNotApply()
    {
        var sent = new List<string>();
        var actions = Actions(sent, Guid.NewGuid(), () => new DiagnosticInfo { Running = true, Network = HomeWifi });

        var outcome = await actions.SetAsync("steam", 1024 * 1024, 0);

        Assert.False(outcome.IsError);
        Assert.Equal(new[] { "RULES", "ADD_RULE" }, Verbs(sent));
    }

    [Fact]
    public async Task SetLimit_OnTheRulesNetwork_ChangesThatRule()
    {
        var sent = new List<string>();
        var id = Guid.NewGuid();
        var actions = Actions(sent, id, () => new DiagnosticInfo { Running = true, Network = Hotspot });

        await actions.SetAsync("steam", 1024 * 1024, 0);

        Assert.Equal(new[] { "RULES", "UPDATE_RULE" }, Verbs(sent));
        Assert.Contains(id.ToString(), sent[1]);
        Assert.Contains("\"meteredOnly\":true", sent[1]);
    }

    [Fact]
    public async Task SetLimit_BeforeTheAppHasHeardFromTheService_GoesByTheRulesHoursAlone()
    {
        var sent = new List<string>();
        var actions = Actions(sent, Guid.NewGuid(), () => null);

        await actions.SetAsync("steam", 1024 * 1024, 0);

        Assert.Equal(new[] { "RULES", "UPDATE_RULE" }, Verbs(sent));
    }

    /// <summary>A service with one metered-only limit on steam.</summary>
    private static AppLimitActions Actions(List<string> sent, Guid id, Func<DiagnosticInfo?> status) => new(command =>
    {
        sent.Add(command);
        return Task.FromResult<string?>(command == "RULES"
            ? $$"""[{"id":"{{id}}","processName":"steam","action":0,"downloadBytesPerSecond":4096,"meteredOnly":true}]"""
            : """{"ok":true}""");
    }, status);

    private static IEnumerable<string> Verbs(List<string> sent) => sent.Select(c => c.Split(' ', 2)[0]);

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
}
