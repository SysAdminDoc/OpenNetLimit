using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

using OpenNetLimit.Core;
using OpenNetLimit.UI.ViewModels;

namespace OpenNetLimit.UI.Services;

public enum WindowCloseAction
{
    Close,
    HideToTray,
    Cancel
}

public sealed record UiPreferencesData
{
    public bool CloseToTray { get; init; }
    public bool UseBitsPerSecond { get; init; }

    /// <summary>The text size picked in Settings. Null until one is, which follows Windows' own.</summary>
    public int? TextSizePercent { get; init; }

    /// <summary>How long the last answer in the Ask window was for, which the next prompt starts on.</summary>
    public RuleDurationPreset AskDuration { get; init; } = RuleDurationPreset.Forever;

    /// <summary>The programs kept at the top of the app list, by the name each has in it.</summary>
    public IReadOnlyList<string> PinnedApps { get; init; } = [];

    /// <summary>The column the app list was last sorted by. Null until a heading is clicked, which is fastest first.</summary>
    public string? AppSortColumn { get; init; }
    public ListSortDirection AppSortDirection { get; init; }

    /// <summary>Whether the small window with the speeds was open when the app last closed, so it opens again.</summary>
    public bool SpeedWindowOpen { get; init; }

    /// <summary>Where the speed window was last dragged to. Null until it's moved, which puts it in the bottom right corner.</summary>
    public double? SpeedWindowLeft { get; init; }
    public double? SpeedWindowTop { get; init; }
}

/// <summary>
/// Process-wide display unit state (B/s vs bits/s) shared by live speeds, chart axes, and limit labels.
/// </summary>
public static class DisplayUnits
{
    /// <summary>Bytes per second represented by 1 KB/s.</summary>
    public const long BytesPerKilobyte = 1024;

    /// <summary>Bytes per second represented by 1 Kbps (1,000 bits/s ÷ 8).</summary>
    public const long BytesPerKilobit = 125;

    private static RateDisplayUnit _rateUnit = RateDisplayUnit.BytesPerSecond;

    public static RateDisplayUnit RateUnit => _rateUnit;
    public static bool UseBitsPerSecond => _rateUnit == RateDisplayUnit.BitsPerSecond;

    public static event Action<RateDisplayUnit>? UnitChanged;

    public static void SetUnit(RateDisplayUnit unit)
    {
        if (_rateUnit == unit)
            return;
        _rateUnit = unit;
        UnitChanged?.Invoke(unit);
    }

    public static void SetUseBitsPerSecond(bool useBits) =>
        SetUnit(useBits ? RateDisplayUnit.BitsPerSecond : RateDisplayUnit.BytesPerSecond);

    public static long InputUnitBytes(RateDisplayUnit unit) =>
        unit == RateDisplayUnit.BitsPerSecond ? BytesPerKilobit : BytesPerKilobyte;

    public static long InputUnitBytes() => InputUnitBytes(_rateUnit);

    public static string InputUnitLabel(RateDisplayUnit unit) =>
        LocalizationManager.Text(unit == RateDisplayUnit.BitsPerSecond ? "RateUnit_KilobitsPerSecond" : "RateUnit_Kbps");

    public static string InputUnitLabel() => InputUnitLabel(_rateUnit);

    /// <summary>
    /// What a box for a speed holds, in bits when it was typed in bytes and the other way round, so
    /// a mix-up of the two shows before it's saved. Empty for 0 and for text that isn't a speed.
    /// </summary>
    public static string InOtherUnit(string typed, RateDisplayUnit unit)
    {
        if (!SpeedText.TryParse(typed, unit, out var speed) || speed.BytesPerSecond == 0)
            return string.Empty;
        return ByteFormatting.FormatRate(speed.BytesPerSecond, speed.Unit == RateDisplayUnit.BitsPerSecond
            ? RateDisplayUnit.BytesPerSecond
            : RateDisplayUnit.BitsPerSecond);
    }

    /// <summary>The text in a box for a speed says its own unit, so the label beside the box doesn't apply.</summary>
    public static bool SaysItsUnit(string typed, RateDisplayUnit unit) =>
        SpeedText.TryParse(typed, unit, out var speed) && speed.HasUnit;

    public static string FormatRate(long bytesPerSecond) =>
        ByteFormatting.FormatRate(bytesPerSecond, _rateUnit);

    public static string FormatRateAxis(double bytesPerSecond) =>
        ByteFormatting.FormatRateAxis(bytesPerSecond, _rateUnit);
}

/// <summary>
/// Per-user UI preferences and window lifecycle helpers (close-to-tray, --minimized start,
/// UAC elevation, and sign-in autostart registration).
/// </summary>
public static class UiPreferences
{
    private const string FileName = "ui-preferences.json";
    private const int ErrorCancelled = 1223;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static UiPreferencesData Load(string? path = null)
    {
        var file = path ?? UiPaths.SettingsFile(FileName);
        try
        {
            if (!File.Exists(file))
                return new UiPreferencesData();
            var json = File.ReadAllText(file);
            return JsonSerializer.Deserialize<UiPreferencesData>(json, JsonOptions) ?? new UiPreferencesData();
        }
        catch
        {
            return new UiPreferencesData();
        }
    }

    public static void Save(UiPreferencesData preferences, string? path = null)
    {
        var file = path ?? UiPaths.SettingsFile(FileName);
        try
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(preferences, JsonOptions));
            File.Move(tmp, file, overwrite: true);
        }
        catch
        {
            // Best-effort user preference persistence.
        }
    }

    public static bool HasMinimizedArg(string[]? args)
    {
        if (args is null || args.Length == 0)
            return false;
        foreach (var arg in args)
        {
            if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("/minimized", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <param name="arguments">What the elevated copy carries on with, such as a running power watch.</param>
    public static ProcessStartInfo? BuildElevationStartInfo(string? executablePath, IEnumerable<string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return null;
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        foreach (var argument in arguments ?? [])
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    public static bool IsUacCancelled(Win32Exception ex) => ex.NativeErrorCode == ErrorCancelled;

    /// <summary>
    /// Decides what clicking Close on the main window does: forced exit always closes, close-to-tray
    /// hides without prompting, and an active Ask mode prompts before exiting so connection prompts
    /// aren't silently orphaned.
    /// </summary>
    public static WindowCloseAction DecideWindowClose(
        bool forceClose,
        bool closeToTray,
        bool askModeEnabled,
        Func<WindowCloseAction> promptAskModeClose)
    {
        if (forceClose)
            return WindowCloseAction.Close;
        if (closeToTray)
            return WindowCloseAction.HideToTray;
        if (askModeEnabled)
            return promptAskModeClose();
        return WindowCloseAction.Close;
    }

    /// <summary>
    /// Decides whether exiting from the tray menu should proceed. When Ask mode is active, prompts
    /// the user so exiting doesn't silently orphan pending and future connection prompts.
    /// </summary>
    public static bool ShouldProceedWithTrayExit(bool askModeEnabled, Func<bool> confirmAskModeExit) =>
        !askModeEnabled || confirmAskModeExit();
}

public interface IRunKeyStore
{
    string? GetValue(string name);
    void SetValue(string name, string value);
    void DeleteValue(string name);
}

/// <summary>The Run key of the user this copy runs as, or of another signed-in user by SID.</summary>
internal sealed class RegistryRunKeyStore(SecurityIdentifier? user = null) : IRunKeyStore
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private RegistryKey Root => user is null ? Registry.CurrentUser : Registry.Users;
    private string KeyPath => user is null ? RunKeyPath : user.Value + @"\" + RunKeyPath;

    public string? GetValue(string name)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        using var key = Root.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(name) as string;
    }

    public void SetValue(string name, string value)
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (user is null)
        {
            using var own = Root.CreateSubKey(KeyPath, writable: true);
            own.SetValue(name, value, RegistryValueKind.String);
            return;
        }
        // Another user's hive is there only while they're signed in. Without it, making the path
        // would make a stray key under HKEY_USERS.
        using var hive = Root.OpenSubKey(user.Value, writable: true)
            ?? throw new IOException($"The registry of {user} isn't loaded.");
        using var key = hive.CreateSubKey(RunKeyPath, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    public void DeleteValue(string name)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var key = Root.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>Registers or removes per-user HKCU Run autostart launching the UI minimized to tray.</summary>
public static class StartupRegistration
{
    public const string ValueName = "OpenNetLimit";

    /// <summary>The option setup runs the app with, as the signed-in user, to turn the entry on and exit.</summary>
    public const string RegisterOption = "--register-startup";

    private static IRunKeyStore DefaultStore = new RegistryRunKeyStore();

    /// <summary>
    /// Writes the entry for <paramref name="user"/> from now on: the user who restarted the app as
    /// administrator, when that made it another account (see <see cref="SettingsCarry"/>).
    /// </summary>
    internal static void UseRunKeyOf(SecurityIdentifier user) => DefaultStore = new RegistryRunKeyStore(user);

    public static bool IsEnabled(IRunKeyStore? store = null)
    {
        try
        {
            return !string.IsNullOrWhiteSpace((store ?? DefaultStore).GetValue(ValueName));
        }
        catch
        {
            return false;
        }
    }

    public static string BuildCommand(string executablePath) => $"\"{executablePath}\" --minimized";

    public static bool SetEnabled(bool enabled, string? executablePath = null, IRunKeyStore? store = null)
    {
        var target = store ?? DefaultStore;
        try
        {
            if (!enabled)
            {
                target.DeleteValue(ValueName);
                return true;
            }
            var exe = executablePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
                return false;
            target.SetValue(ValueName, BuildCommand(exe));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
