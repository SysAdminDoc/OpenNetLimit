using System.Windows;
using System.Windows.Controls;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI;

/// <summary>Asks what to call a new rule profile.</summary>
public partial class ProfileNameDialog : Window
{
    public ProfileNameDialog()
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        NameBox.MaxLength = ProfilesState.MaxProfileNameLength;
        Loaded += (_, _) => NameBox.Focus();
    }

    /// <summary>The profiles there are, so a name that's taken is caught here and not by the service.</summary>
    public IReadOnlyCollection<string> Taken { get; init; } = [];

    public string ProfileName { get; private set; } = string.Empty;

    /// <summary>What's wrong with a name, in the user's language, or null when it can be used.</summary>
    internal static string? Problem(string? text, IReadOnlyCollection<string> taken)
    {
        if (string.IsNullOrWhiteSpace(text))
            return LocalizationManager.Text("Profile_NameEmpty");
        if (!ProfilesState.TryNormalizeName(text, out var name, out _))
            return LocalizationManager.Text("Profile_NameBad");
        return taken.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? LocalizationManager.Format("Profile_NameTaken", name)
            : null;
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e) => ErrorText.Visibility = Visibility.Collapsed;

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (Problem(NameBox.Text, Taken) is { } problem)
        {
            ErrorText.Text = problem;
            ErrorText.Visibility = Visibility.Visible;
            Announce.Now(ErrorText);
            NameBox.Focus();
            NameBox.SelectAll();
            return;
        }
        ProfilesState.TryNormalizeName(NameBox.Text, out var name, out _);
        ProfileName = name;
        DialogResult = true;
    }
}
