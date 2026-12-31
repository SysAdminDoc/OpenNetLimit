using System.ComponentModel;
using System.IO;
using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class UiLifecycleTests : IDisposable
{
    private readonly string _tempDir;

    public UiLifecycleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"onl-ui-life-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void UiPreferences_RoundTripsAndFallsBackOnCorruptJson()
    {
        var path = Path.Combine(_tempDir, "ui-preferences.json");

        Assert.False(UiPreferences.Load(path).CloseToTray);

        UiPreferences.Save(new UiPreferencesData { CloseToTray = true }, path);
        Assert.True(UiPreferences.Load(path).CloseToTray);

        File.WriteAllText(path, "{ not valid json");
        Assert.False(UiPreferences.Load(path).CloseToTray);
    }

    [Theory]
    [InlineData(new[] { "--minimized" }, true)]
    [InlineData(new[] { "/MINIMIZED" }, true)]
    [InlineData(new[] { "--other", "--minimized" }, true)]
    [InlineData(new[] { "--other" }, false)]
    [InlineData(new string[0], false)]
    public void HasMinimizedArg_RecognizesSupportedFlags(string[] args, bool expected)
    {
        Assert.Equal(expected, UiPreferences.HasMinimizedArg(args));
    }

    [Fact]
    public void BuildElevationStartInfo_ConfiguresRunAsAndRejectsEmptyPath()
    {
        Assert.Null(UiPreferences.BuildElevationStartInfo(null));
        Assert.Null(UiPreferences.BuildElevationStartInfo("   "));

        var psi = UiPreferences.BuildElevationStartInfo(@"C:\Program Files\OpenNetLimit\OpenNetLimit.UI.exe");
        Assert.NotNull(psi);
        Assert.True(psi.UseShellExecute);
        Assert.Equal("runas", psi.Verb);
        Assert.Equal(@"C:\Program Files\OpenNetLimit\OpenNetLimit.UI.exe", psi.FileName);
        Assert.True(UiPreferences.IsUacCancelled(new Win32Exception(1223)));
        Assert.False(UiPreferences.IsUacCancelled(new Win32Exception(5)));
    }

    [Fact]
    public void BuildElevationStartInfo_PassesItsArgumentsOnWhole()
    {
        var psi = UiPreferences.BuildElevationStartInfo(@"C:\Apps\OpenNetLimit.UI.exe", ["--power-watch", "Sleep|65536|180|armed|My game"]);

        Assert.Equal(["--power-watch", "Sleep|65536|180|armed|My game"], psi!.ArgumentList);
    }

    [Fact]
    public void DecideWindowClose_RespectsForceCloseCloseToTrayAndAskModePrompt()
    {
        int promptCalls = 0;
        WindowCloseAction NeverCalled() { promptCalls++; return WindowCloseAction.Cancel; }

        Assert.Equal(WindowCloseAction.Close,
            UiPreferences.DecideWindowClose(forceClose: true, closeToTray: true, askModeEnabled: true, NeverCalled));
        Assert.Equal(WindowCloseAction.HideToTray,
            UiPreferences.DecideWindowClose(forceClose: false, closeToTray: true, askModeEnabled: true, NeverCalled));
        Assert.Equal(WindowCloseAction.Close,
            UiPreferences.DecideWindowClose(forceClose: false, closeToTray: false, askModeEnabled: false, NeverCalled));
        Assert.Equal(0, promptCalls);

        Assert.Equal(WindowCloseAction.HideToTray,
            UiPreferences.DecideWindowClose(forceClose: false, closeToTray: false, askModeEnabled: true,
                () => WindowCloseAction.HideToTray));
        Assert.Equal(WindowCloseAction.Close,
            UiPreferences.DecideWindowClose(forceClose: false, closeToTray: false, askModeEnabled: true,
                () => WindowCloseAction.Close));
        Assert.Equal(WindowCloseAction.Cancel,
            UiPreferences.DecideWindowClose(forceClose: false, closeToTray: false, askModeEnabled: true,
                () => WindowCloseAction.Cancel));
    }

    [Fact]
    public void ShouldProceedWithTrayExit_ConfirmsOnlyWhenAskModeIsActive()
    {
        int calls = 0;
        Assert.True(UiPreferences.ShouldProceedWithTrayExit(askModeEnabled: false, () => { calls++; return false; }));
        Assert.Equal(0, calls);

        Assert.False(UiPreferences.ShouldProceedWithTrayExit(askModeEnabled: true, () => { calls++; return false; }));
        Assert.Equal(1, calls);

        Assert.True(UiPreferences.ShouldProceedWithTrayExit(askModeEnabled: true, () => { calls++; return true; }));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void StartupRegistration_RoundTripsMinimizedCommandViaStore()
    {
        var store = new InMemoryRunKeyStore();
        Assert.False(StartupRegistration.IsEnabled(store));

        Assert.True(StartupRegistration.SetEnabled(true, @"C:\Program Files\OpenNetLimit\OpenNetLimit.UI.exe", store));
        Assert.True(StartupRegistration.IsEnabled(store));
        Assert.Equal("\"C:\\Program Files\\OpenNetLimit\\OpenNetLimit.UI.exe\" --minimized",
            store.GetValue(StartupRegistration.ValueName));

        Assert.True(StartupRegistration.SetEnabled(false, store: store));
        Assert.False(StartupRegistration.IsEnabled(store));
    }

    [Fact]
    public void RestartingAsAdministrator_CarriesTheSettingsIntoAnotherProfileOnly_AndNeverWritesTheUsers()
    {
        var user = Path.Combine(_tempDir, "user");
        var admin = Path.Combine(_tempDir, "hidden admin");
        Directory.CreateDirectory(user);
        foreach (var (name, text) in new[] { ("culture.txt", "es"), ("theme.txt", "Light"), ("setup-complete", ""),
                     ("ui-preferences.json", """{"closeToTray":true}"""), ("update-check.json", "{}") })
            File.WriteAllText(Path.Combine(user, name), text);
        File.WriteAllBytes(Path.Combine(user, "theme.txt"), new byte[SettingsCarry.MaxFileBytes + 1]);
        var sid = new System.Security.Principal.SecurityIdentifier("S-1-5-21-1-2-3-1001");
        string[] Contents(string folder) => [.. Directory.GetFiles(folder).Order(StringComparer.Ordinal)
            .Select(f => Path.GetFileName(f)! + "=" + Convert.ToHexString(File.ReadAllBytes(f)))];
        var before = Contents(user);

        string[] args = ["--minimized", .. SettingsCarry.ArgumentsFor(user, sid)];
        var carry = Assert.IsType<SettingsCarry>(SettingsCarry.FromArguments(args));
        Assert.Equal(3, carry.CopyInto(admin));

        // The look and the first-run mark, not the update check's state nor a file far too big.
        Assert.Equal(["culture.txt", "setup-complete", "ui-preferences.json"],
            Directory.GetFiles(admin).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("es", File.ReadAllText(Path.Combine(admin, "culture.txt")));
        Assert.Equal(before, Contents(user));
        Assert.Equal(sid, carry.OtherUser(new System.Security.Principal.SecurityIdentifier("S-1-5-21-1-2-3-1002")));
        Assert.Null(carry.OtherUser(sid));

        // Plain UAC: one profile, nothing to do.
        Assert.Equal(0, carry.CopyInto(user + Path.DirectorySeparatorChar));
        Assert.Null(SettingsCarry.FromArguments(["--settings-from", @"relative\folder"]));
    }

    private sealed class InMemoryRunKeyStore : IRunKeyStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public string? GetValue(string name) => _values.TryGetValue(name, out var v) ? v : null;
        public void SetValue(string name, string value) => _values[name] = value;
        public void DeleteValue(string name) => _values.Remove(name);
    }
}
