using System.Windows;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using WpfComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace OpenNetLimit.UI;

/// <summary>Lists the programs and networks that switch to each profile.</summary>
public partial class ProfileTriggersDialog : Window
{
    private readonly IReadOnlyList<ProfileSummary> _profiles;
    private readonly NetworkState? _network;

    /// <summary>Each profile's lists as they're typed, kept while another profile is on screen.</summary>
    private readonly Dictionary<string, (string Programs, string Networks)> _typed = new(StringComparer.OrdinalIgnoreCase);
    private string? _shown;

    /// <param name="network">The network the service last said the PC is on, for the button that adds it.</param>
    public ProfileTriggersDialog(IReadOnlyList<ProfileSummary> profiles, string activeProfile, bool automatic, NetworkState? network)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        _profiles = profiles;
        _network = network;
        AutomaticCheck.IsChecked = automatic;
        AddNetworkButton.IsEnabled = network is { NetworkNames.Length: > 0 };
        AddNetworkButton.ToolTip = network is { NetworkNames.Length: > 0 }
            ? LocalizationManager.JoinList(network.NetworkNames)
            : LocalizationManager.Text("RuleEditor_AddNetworkDisabledHint");
        foreach (var profile in profiles)
        {
            _typed[profile.Name] = (Lines(profile.Programs), Lines(profile.Networks));
            ProfileCombo.Items.Add(new WpfComboBoxItem { Content = ProfileText.NameOf(profile.Name), Tag = profile.Name });
        }
        Show(profiles.FirstOrDefault(p => p.Name.Equals(activeProfile, StringComparison.OrdinalIgnoreCase))?.Name);
    }

    /// <summary>The profiles whose lists were changed.</summary>
    public IReadOnlyDictionary<string, ProfileTriggers> Changed { get; private set; } = new Dictionary<string, ProfileTriggers>();

    /// <summary>Whether programs and networks may switch the profile. Null when none is listed, so it makes no difference.</summary>
    public bool? Automatic { get; private set; }

    private static string Lines(IEnumerable<string> names) => string.Join(Environment.NewLine, names);

    private void Show(string? profile)
    {
        ProfileCombo.SelectedItem = ProfileCombo.Items.OfType<WpfComboBoxItem>().FirstOrDefault(item => (string)item.Tag == profile);
    }

    private void Keep()
    {
        if (_shown is not null)
            _typed[_shown] = (ProgramsBox.Text, NetworksBox.Text);
    }

    private void OnProfilePicked(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ProfileCombo.SelectedItem is not WpfComboBoxItem { Tag: string profile })
            return;
        Keep();
        _shown = profile;
        (ProgramsBox.Text, NetworksBox.Text) = _typed[profile];
    }

    private void OnProgramsChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        ProgramsBox.ClearValue(BorderBrushProperty);
    }

    /// <summary>Adds the networks the PC is on, as the service last read them, to the list.</summary>
    private void OnAddNetwork(object sender, RoutedEventArgs e)
    {
        if (_network is not null)
            NetworksBox.Text = RuleDraft.AddNetworks(NetworksBox.Text, _network.NetworkNames);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (TryRead())
            DialogResult = true;
    }

    /// <summary>Reads what was typed, or shows the profile and the name that can't be a program's.</summary>
    internal bool TryRead()
    {
        Keep();
        var changed = new Dictionary<string, ProfileTriggers>(StringComparer.OrdinalIgnoreCase);
        bool anyListed = false;
        foreach (var profile in _profiles)
        {
            var (programs, networks) = _typed[profile.Name];
            if (AutoPauseConfig.InvalidNames(programs) is [var invalid, ..])
            {
                Show(profile.Name);
                ErrorText.Text = LocalizationManager.Format("Settings_AutoPauseBadName", invalid);
                ErrorText.Visibility = Visibility.Visible;
                Announce.Now(ErrorText);
                ProgramsBox.SetResourceReference(BorderBrushProperty, "DangerBrush");
                ProgramsBox.Focus();
                return false;
            }
            var triggers = new ProfileTriggers
            {
                Programs = AutoPauseConfig.ParseProcessList(programs),
                Networks = [.. RuleDraft.NetworkLines(networks)]
            };
            anyListed |= !triggers.IsEmpty;
            if (!triggers.Programs.SequenceEqual(profile.Programs) || !triggers.Networks.SequenceEqual(profile.Networks))
                changed[profile.Name] = triggers;
        }
        Changed = changed;
        Automatic = anyListed ? AutomaticCheck.IsChecked == true : null;
        return true;
    }
}
