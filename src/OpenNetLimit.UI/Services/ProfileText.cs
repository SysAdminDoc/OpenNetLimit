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
    public static string NameOf(string profile) => NameOf(profile, LocalizationManager.Text("Profile_DefaultName"));

    /// <param name="values">The stored name, then the built-in profile's name so a language change shows at once.</param>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string profile, string builtIn] ? NameOf(profile, builtIn) : string.Empty;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string NameOf(string profile, string builtIn) =>
        profile.Equals(ProfilesState.DefaultProfileName, StringComparison.OrdinalIgnoreCase) ? builtIn : profile;
}
