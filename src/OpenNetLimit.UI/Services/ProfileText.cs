using System.Globalization;
using System.Windows.Data;
using OpenNetLimit.Core.Models;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// What to call a rule profile on screen. The built-in one is stored as "Default" on every PC, so
/// it's named in the app's language here. Names people typed are shown as they typed them.
/// </summary>
public sealed class ProfileText : IMultiValueConverter
{
    /// <summary>
    /// Stands for Automatic in a list of profiles, where programs and networks pick one. No profile
    /// can have it as its name, since a name can't hold a slash.
    /// </summary>
    public const string Automatic = "/";

    /// <summary>The Automatic entry's text, with the profile that's active under it.</summary>
    public static string AutomaticName(string activeProfile) => LocalizationManager.Format("Profile_Automatic", NameOf(activeProfile));

    /// <summary>What chose the active profile, for the status bar.</summary>
    public static string ReasonOf(string profile, ProfileChoice choice) => choice.By switch
    {
        ProfileChooser.Program => LocalizationManager.Format("Profile_ReasonProgram", NameOf(profile), choice.ProgramName ?? string.Empty),
        ProfileChooser.Network => LocalizationManager.Format("Profile_ReasonNetwork", NameOf(profile), choice.NetworkName ?? string.Empty),
        ProfileChooser.Hand => LocalizationManager.Format("Profile_ReasonHand", NameOf(profile)),
        _ => LocalizationManager.Format("Profile_ReasonNothing", NameOf(profile))
    };

    public static string NameOf(string profile) => NameOf(profile, LocalizationManager.Text("Profile_DefaultName"));

    /// <param name="values">
    /// The stored name, then the built-in profile's name so a language change shows at once. A list
    /// with Automatic in it gives the active profile too.
    /// </param>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values switch
        {
            [Automatic, _, string active] => AutomaticName(active),
            [Automatic, ..] => LocalizationManager.Text("Profile_TriggersAutomatic"),
            [string profile, string builtIn, ..] => NameOf(profile, builtIn),
            _ => string.Empty
        };

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string NameOf(string profile, string builtIn) =>
        profile.Equals(ProfilesState.DefaultProfileName, StringComparison.OrdinalIgnoreCase) ? builtIn : profile;
}
