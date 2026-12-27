using System.ComponentModel;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The app's Diagnostics file button, against a fake service and a fake Windows. These resolve
/// text, so they can't run while another test switches the language.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class DiagnosticsFileTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"onl-diagfile-{Guid.NewGuid():N}");
    private readonly List<string> _shown = [];

    public DiagnosticsFileTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // A scanner can hold the zip for a moment. The temp folder gets cleaned later.
        }
    }

    private string Folder => Path.Combine(_tempDir, "Diagnostics");

    /// <summary>A service that answers everything the bundle asks.</summary>
    private static Task<string?> Service(string command) => Task.FromResult<string?>(command switch
    {
        "STATUS" => """{"running":true,"activeRules":2}""",
        "PC_LIMIT" => """{"downloadBytesPerSecond":0,"uploadBytesPerSecond":0}""",
        "RULES" => "[]",
        "SNAPSHOT" => """{"processes":[]}""",
        "QUOTAS" => "[]",
        _ => null
    });

    /// <summary>A service that's gone: every command goes unanswered.</summary>
    private static Task<string?> NoService(string command) => Task.FromResult<string?>(null);

    private DiagnosticsFile Create(Func<string, Task<string?>> send, Action<string>? showFile = null, string? folder = null,
        string runningServices = "SERVICE_NAME: Dhcp") =>
        new(send, showFile ?? _shown.Add, folder ?? Folder, dataDir: _tempDir, sources: new DiagnoseSources
        {
            QueryService = (name, _) => Task.FromResult($"SERVICE_NAME: {name} STATE: RUNNING"),
            QueryServiceConfig = (name, _) => Task.FromResult($"SERVICE_NAME: {name}"),
            RunningServices = _ => Task.FromResult(runningServices),
            ServiceEvents = _ => Task.FromResult(string.Empty),
            DriverBlocks = _ => Task.FromResult<IReadOnlyList<DriverBlockEvent>>([]),
            WindowsBuild = _ => Task.FromResult("26100.1"),
            MemoryIntegrity = _ => Task.FromResult("off"),
            DriverPolicy = _ => Task.FromResult("not active on this PC"),
            Antivirus = _ => Task.FromResult("Windows Defender"),
            Accounts = _ => Task.FromResult<IReadOnlyList<LocalAccount>>([]),
            LastSelfTestFile = Path.Combine(_tempDir, "no-selftest.txt")
        });

    private static string Saved(string file, DiagnosticsOutcome outcome) => outcome.Warnings.Count == 0
        ? LocalizationManager.Format("Diagnose_Saved", file)
        : LocalizationManager.Format("Diagnose_SavedWithWarnings", file, string.Join(" ", outcome.Warnings));

    [Fact]
    public async Task TheFile_IsSavedAndShownInItsFolder()
    {
        var outcome = await Create(Service).CreateAsync();

        var file = Assert.Single(Directory.GetFiles(Folder, "opennetlimit-diagnose-*.zip"));
        Assert.Equal([file], _shown);
        Assert.False(outcome.IsError);
        Assert.Equal(Saved(file, outcome), outcome.Message);
    }

    [Fact]
    public async Task WhatToCheckOnThePc_IsSaidAsTheCliSaysIt()
    {
        var outcome = await Create(Service, runningServices: "SERVICE_NAME: Dhcp\nSERVICE_NAME: KNDBWM").CreateAsync();

        var file = Assert.Single(Directory.GetFiles(Folder, "*.zip"));
        var caution = Assert.Single(outcome.Cautions!);
        Assert.Contains("Killer", caution, StringComparison.Ordinal);
        Assert.Equal($"{Saved(file, outcome)} {LocalizationManager.Format("Diagnose_Cautions", caution)}", outcome.Message);
    }

    [Fact]
    public async Task WhatToCheckOnThePc_IsSaidInTheLanguagePicked_WithNoEnglishLeft()
    {
        // A traffic shaper and a VirusTotal key every account can read, the two things Core cautions about.
        static Task<string?> KeyInTheOpen(string command) => command == "STATUS"
            ? Task.FromResult<string?>("""{"running":true,"virusTotalKeyInEnvironment":true}""")
            : Service(command);
        var original = LocalizationManager.CurrentCultureCode;
        LocalizationManager.SetCulture("es", save: false);
        try
        {
            var outcome = await Create(KeyInTheOpen, runningServices: "SERVICE_NAME: KNDBWM").CreateAsync();

            Assert.Equal(
                [
                    $"Killer networking se está ejecutando en este PC. Puede mantener las apps a baja velocidad sin importar cómo esté configurado OpenNetLimit. Para descartarlo, {LocalizationManager.Text("Caution_TurnOff_Killer")}.",
                    LocalizationManager.Format("Caution_VirusTotalKeyReadable", "OPENNETLIMIT_VIRUSTOTAL_API_KEY")
                ],
                outcome.Cautions!);
            // What onl diagnose prints stays English, and none of it shows in the app.
            foreach (var english in new[] { "is running on this PC", "To rule it out", "turn off its prioritization", "every account on this PC", "Administrator terminal" })
                Assert.DoesNotContain(english, outcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("To rule it out, turn off its prioritization", Assert.Single(TrafficShapers.In("SERVICE_NAME: KNDBWM")).Text);
        }
        finally
        {
            LocalizationManager.SetCulture(original, save: false);
        }
    }

    [Fact]
    public async Task WhatCouldntBeRead_IsLeftOutAndSaid()
    {
        var outcome = await Create(NoService).CreateAsync();

        var file = Assert.Single(Directory.GetFiles(Folder, "*.zip"));
        Assert.Equal([file], _shown);
        Assert.False(outcome.IsError);
        Assert.Contains(outcome.Warnings, warning => warning.Contains("STATUS", StringComparison.Ordinal));
        Assert.Equal(LocalizationManager.Format("Diagnose_SavedWithWarnings", file, string.Join(" ", outcome.Warnings)),
            outcome.Message);
    }

    [Fact]
    public async Task WhatCouldntBeRead_IsSaidInTheLanguagePicked_WithNoEnglishLeft()
    {
        var original = LocalizationManager.CurrentCultureCode;
        LocalizationManager.SetCulture("es", save: false);
        try
        {
            // No service to answer, and no driver files to be found.
            var outcome = await Create(NoService).CreateAsync();

            Assert.Contains("El servicio no respondió a STATUS.", outcome.Warnings);
            Assert.Contains("El servicio no respondió a RULES.", outcome.Warnings);
            Assert.Contains(LocalizationManager.Text("DiagnoseWarning_DriverFilesNotFound"), outcome.Warnings);
            foreach (var english in new[] { "Could not", "didn't answer", "Neither sc qc", "driver files", "/api/v1/" })
                Assert.DoesNotContain(english, outcome.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            LocalizationManager.SetCulture(original, save: false);
        }
    }

    [Fact]
    public async Task AFolderItCantWriteTo_SaysWhyAndShowsNothing()
    {
        // A file where the folder should be.
        var blocked = Path.Combine(_tempDir, "blocked");
        File.WriteAllText(blocked, "");

        var outcome = await Create(Service, folder: blocked).CreateAsync();

        Assert.True(outcome.IsError);
        Assert.Empty(_shown);
        Assert.StartsWith(LocalizationManager.Format("Diagnose_Failed", ""), outcome.Message);
    }

    [Fact]
    public async Task AFolderThatWontOpen_StillSaysWhereTheFileIs()
    {
        var denied = new Win32Exception(5);

        var outcome = await Create(Service, showFile: _ => throw denied).CreateAsync();

        var file = Assert.Single(Directory.GetFiles(Folder, "*.zip"));
        Assert.True(outcome.IsError);
        Assert.Equal($"{Saved(file, outcome)} {LocalizationManager.Format("Diagnose_CantShow", denied.Message)}", outcome.Message);
    }
}
