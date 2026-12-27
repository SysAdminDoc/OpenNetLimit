using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Windows.Markup;
using OpenNetLimit.Core;
using DataBinding = System.Windows.Data.Binding;
using DataBindingMode = System.Windows.Data.BindingMode;

namespace OpenNetLimit.UI.Services;

public sealed class LocalizationManager : INotifyPropertyChanged
{
    private const string DefaultCultureCode = "en";
    private static readonly string[] CultureOrder = ["en", "es", "zh-Hans", "ko"];

    private static readonly string CulturePath = UiPaths.SettingsFile("culture.txt");

    private static readonly ResourceManager Resources =
        new("OpenNetLimit.UI.Resources.Strings", typeof(LocalizationManager).Assembly);

    private CultureInfo _culture = CultureInfo.GetCultureInfo(DefaultCultureCode);
    private string _cultureCode = DefaultCultureCode;

    public static LocalizationManager Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public static event Action? CultureChanged
    {
        add => Instance.CultureChangedCore += value;
        remove => Instance.CultureChangedCore -= value;
    }

    private event Action? CultureChangedCore;

    public static string CurrentCultureCode => Instance._cultureCode;

    public static string CurrentLanguageName => LanguageName(Instance._cultureCode);

    /// <summary>A language, named in that language: "English", "Español", "中文(简体)".</summary>
    public static string LanguageName(string cultureCode)
    {
        var culture = CultureInfo.GetCultureInfo(cultureCode);
        var name = culture.NativeName;
        return name[..1].ToUpper(culture) + name[1..];
    }

    public static IReadOnlyList<string> SupportedCultureCodes => CultureOrder;

    public static System.Windows.FlowDirection CurrentFlowDirection =>
        CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft
            ? System.Windows.FlowDirection.RightToLeft
            : System.Windows.FlowDirection.LeftToRight;

    public static void ApplyFlowDirection(System.Windows.Window window) =>
        window.FlowDirection = CurrentFlowDirection;

    public string this[string key] => Translate(key);

    public static string Text(string key) => Instance.Translate(key);

    /// <summary>The text in each language the app comes in, to recognize one that was saved while another was picked.</summary>
    internal static IReadOnlyList<string> InEveryLanguage(string key) =>
        [.. CultureOrder.Select(code => Resources.GetString(key, CultureInfo.GetCultureInfo(code))).OfType<string>()];

    public static string Format(string key, params object[] args)
    {
        return string.Format(Instance._culture, Instance.Translate(key), args);
    }

    /// <summary>Things of one kind in a row, as the language lists them: "BITS, DoSvc" or "BITS、DoSvc".</summary>
    public static string JoinList(IEnumerable<string> items) => string.Join(Text("List_Separator"), items);

    /// <summary>Phrases of different kinds in a row, such as hours and days: "9:00 to 17:00, Mon" or "9:00 至 17:00，周一".</summary>
    public static string JoinPhrases(IEnumerable<string> phrases) => string.Join(Text("List_PhraseSeparator"), phrases);

    /// <summary>
    /// Sentences in a row. A space follows each one, except one that ends in a full-width stop ("。", "！", "？"),
    /// since Chinese runs its sentences on. A sentence that ends in a value, like a path or an error, still gets the space.
    /// </summary>
    public static string JoinSentences(IEnumerable<string> sentences)
    {
        var text = new System.Text.StringBuilder();
        foreach (var sentence in sentences)
        {
            if (sentence.Length == 0)
                continue;
            if (text.Length > 0 && text[text.Length - 1] is not ('。' or '！' or '？'))
                text.Append(' ');
            text.Append(sentence);
        }
        return text.ToString();
    }

    public static void ApplySavedCulture()
    {
        Instance.ApplyCulture(LoadSavedCulture(), save: false);
    }

    public static void SetCulture(string cultureName, bool save = true)
    {
        Instance.ApplyCulture(cultureName, save);
    }

    private void ApplyCulture(string? cultureName, bool save)
    {
        var normalized = NormalizeCulture(cultureName);
        _cultureCode = normalized;
        _culture = CultureInfo.GetCultureInfo(normalized);
        CultureInfo.DefaultThreadCurrentCulture = _culture;
        CultureInfo.DefaultThreadCurrentUICulture = _culture;
        Thread.CurrentThread.CurrentCulture = _culture;
        Thread.CurrentThread.CurrentUICulture = _culture;
        ByteFormatting.Numbers = _culture;

        if (save)
            SaveCulture(normalized);

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(DataBinding.IndexerName));
        CultureChangedCore?.Invoke();
    }

    private string Translate(string key)
    {
        return Resources.GetString(key, _culture) ?? key;
    }

    private static string LoadSavedCulture()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("OPENNETLIMIT_UI_CULTURE");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return fromEnvironment;

        try
        {
            if (File.Exists(CulturePath))
                return File.ReadAllText(CulturePath).Trim();
        }
        catch
        {
            // Fall back to the OS UI culture.
        }

        return CultureInfo.CurrentUICulture.Name;
    }

    private static void SaveCulture(string cultureCode)
    {
        try
        {
            var dir = Path.GetDirectoryName(CulturePath);
            if (dir is not null)
                Directory.CreateDirectory(dir);
            File.WriteAllText(CulturePath, cultureCode);
        }
        catch
        {
            // Best-effort user preference persistence.
        }
    }

    private static string NormalizeCulture(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
            return DefaultCultureCode;

        foreach (var cultureCode in CultureOrder)
        {
            if (cultureName.Equals(cultureCode, StringComparison.OrdinalIgnoreCase) ||
                cultureName.StartsWith(cultureCode + "-", StringComparison.OrdinalIgnoreCase))
                return cultureCode;
        }

        // Windows reports Chinese as zh-CN or zh-SG, which name their script only through the
        // parent culture (zh-Hans). zh-TW and zh-HK lead to zh-Hant, which has no translation.
        try
        {
            for (var culture = CultureInfo.GetCultureInfo(cultureName);
                 !string.IsNullOrEmpty(culture.Name);
                 culture = culture.Parent)
            {
                foreach (var cultureCode in CultureOrder)
                {
                    if (culture.Name.Equals(cultureCode, StringComparison.OrdinalIgnoreCase))
                        return cultureCode;
                }
            }
        }
        catch (CultureNotFoundException)
        {
            // A name Windows doesn't know, like a hand-edited culture.txt.
        }

        return DefaultCultureCode;
    }
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new DataBinding($"[{Key}]")
        {
            Source = LocalizationManager.Instance,
            Mode = DataBindingMode.OneWay
        };

        return binding.ProvideValue(serviceProvider);
    }
}
