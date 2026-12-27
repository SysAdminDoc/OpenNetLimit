using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Engine.Interception;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class DiagnoseBundleTests : IDisposable
{
    private readonly string _tempDir;

    public DiagnoseBundleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"onl-diag-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void RedactText_RedactsApiKeysRemoteIpsAndUserPaths_PreservesLoopbackAndBuildNumbers()
    {
        var input = """
            OS: Microsoft Windows 10.0.26100.2605
            X-OpenNetLimit-Key: super-secret-key-1234567890
            Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig
            Connected to 93.184.216.34:443 and 2001:db8::42 from 127.0.0.1 and ::1
            Path: C:\Users\Alice\AppData\Local\OpenNetLimit\rules.json
            """;

        var redacted = DiagnoseBundle.RedactText(input);

        Assert.Contains("10.0.26100.2605", redacted);
        Assert.Contains("127.0.0.1", redacted);
        Assert.Contains("::1", redacted);
        Assert.DoesNotContain("super-secret-key-1234567890", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted);
        Assert.DoesNotContain("93.184.216.34", redacted);
        Assert.DoesNotContain("2001:db8::42", redacted);
        Assert.DoesNotContain("Alice", redacted);
        Assert.Contains(@"C:\Users\<user>\AppData", redacted);
        Assert.Contains("[REDACTED]", redacted);
        Assert.Contains("[REDACTED-IP]", redacted);
    }

    [Theory]
    [InlineData("Riot Client.exe")]
    [InlineData("game.exe")]
    [InlineData("game.exe", "Riot Client.exe")]
    public void TheProgramsHoldingTheDriver_AreLeftOutOfTheStatus(params string[] programs)
    {
        foreach (var reason in new[]
        {
            DriverUnloader.StillLoaded(DriverServiceState.StopPending, null, programs),
            DriverUnloader.StillLoaded(DriverServiceState.Running, null, programs),
            DriverUnloader.StillLoaded(null, "Windows didn't stop it: Access is denied (Windows error 5)", programs)
        })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new { engineError = reason, driverLoadedReason = reason, notes = new[] { reason } });

            var without = DiagnoseBundle.RedactJson(json, includeApps: false);
            Assert.DoesNotContain("Riot", without);
            Assert.DoesNotContain("Client", without);
            Assert.DoesNotContain("game", without);
            Assert.Contains("restart Windows", without, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(reason.Contains("Access is denied"), without.Contains("Access is denied"));
            Assert.Contains(programs[0], DiagnoseBundle.RedactJson(json, includeApps: true));
        }
    }

    [Fact]
    public void RedactText_RedactsJsonKeysEmailsUrlTokensAndForwardSlashPaths()
    {
        var input = """
            Plugin failed: {"webhookUrl": "https://hooks.example.com/services/T0/B0/abc", "apiKey": "k-777"}
            Callback https://example.net/cb?user=1&access_token=tok456&sig=sig789 refused
            Reported by someone.else@example.org
            Log at C:/Users/Dana/AppData/Local/OpenNetLimit and C:\\Users\\Erin\\Desktop
            """;

        var redacted = DiagnoseBundle.RedactText(input);

        Assert.DoesNotContain("hooks.example.com", redacted);
        Assert.DoesNotContain("k-777", redacted);
        Assert.DoesNotContain("tok456", redacted);
        Assert.DoesNotContain("sig789", redacted);
        Assert.DoesNotContain("someone.else@example.org", redacted);
        Assert.DoesNotContain("Dana", redacted);
        Assert.DoesNotContain("Erin", redacted);
        Assert.Contains("user=1", redacted);
        Assert.Contains("C:/Users/<user>/AppData", redacted);
        Assert.Contains("[REDACTED-EMAIL]", redacted);
    }

    [Fact]
    public void SummarizeRules_CountsCountryAndDomainFilters_InAHandEditedFile()
    {
        var rules = """
            // edited by hand
            [
              {"processName":"a","countryFilter":["CN"]},
              {"processName":"b","dnsDomainFilter":"*.example.com"},
              {"processName":"c","countryFilter":[]},
              {"processName":"d","protocolFilter":6},
            ]
            """;

        using var summary = JsonDocument.Parse(DiagnoseBundle.SummarizeRules(rules));

        Assert.Equal(4, summary.RootElement.GetProperty("totalRules").GetInt32());
        Assert.Equal(3, summary.RootElement.GetProperty("withConnectionFilters").GetInt32());
    }

    [Fact]
    public async Task CreateAsync_ReplacesAFileAlreadyAtTheOutputPath()
    {
        var zipPath = Path.Combine(_tempDir, "existing.zip");
        File.WriteAllText(zipPath, "not a zip");

        await DiagnoseBundle.CreateAsync(
            zipPath,
            includeApps: false,
            Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null),
            Quiet());

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("manifest.json"));
    }

    [Fact]
    public async Task CreateAsync_DefaultMode_RedactsAutoPausedByProcessInServiceStatus()
    {
        var zipPath = Path.Combine(_tempDir, "status-redact.zip");

        await DiagnoseBundle.CreateAsync(
            zipPath,
            includeApps: false,
            Path.Combine(_tempDir, "no-data"),
            (endpoint, _) => Task.FromResult<string?>(endpoint == "/api/v1/status"
                ? """{"running":true,"paused":true,"autoPausedByProcess":"VALORANT-Win64-Shipping"}"""
                : null),
            Quiet());

        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("service-status.json");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry.Open());
        var text = await reader.ReadToEndAsync();
        Assert.DoesNotContain("VALORANT-Win64-Shipping", text);
        Assert.Contains("[OMITTED]", text);
    }

    [Theory]
    [InlineData(true, false, "Save the key with `onl virustotal-key set`")]
    [InlineData(true, true, "ignores this one, so remove the variable")]
    [InlineData(false, true, null)]
    [InlineData(false, false, null)]
    public async Task AVirusTotalKeyEveryAccountCanRead_IsACaution_NotAPartLeftOut(bool inEnvironment, bool saved, string? says)
    {
        var zipPath = Path.Combine(_tempDir, "readable-key.zip");
        var status = JsonSerializer.Serialize(new DiagnosticInfo { VirusTotalKeyInEnvironment = inEnvironment, VirusTotalKeySaved = saved },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var result = await DiagnoseBundle.CreateAsync(zipPath, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (endpoint, _) => Task.FromResult<string?>(endpoint == "/api/v1/status" ? status : null), Quiet());

        Assert.DoesNotContain(result.Warnings, warning => warning.Text.Contains("VirusTotal"));
        using var zip = ZipFile.OpenRead(zipPath);
        using var manifest = JsonDocument.Parse(Read(zip, "manifest.json"));
        var listed = manifest.RootElement.GetProperty("cautions").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(result.Cautions.Select(caution => caution.Text), listed);
        if (says is null)
        {
            Assert.Empty(result.Cautions);
            return;
        }
        var caution = Assert.Single(result.Cautions).Text;
        Assert.Contains("every account on this PC can read the VirusTotal key", caution);
        Assert.Contains(says, caution);
    }

    [Fact]
    public async Task AnotherTrafficShaperThatsRunning_IsNamed_WithWhereToTurnItOff()
    {
        // The way sc query lists a running service, with Killer's bandwidth manager among them.
        const string running = """

            SERVICE_NAME: Dhcp
            DISPLAY_NAME: DHCP Client
                    TYPE               : 20  WIN32_SHARE_PROCESS
                    STATE              : 4  RUNNING

            SERVICE_NAME: KNDBWM
            DISPLAY_NAME: Killer Dynamic Bandwidth Management
                    TYPE               : 10  WIN32_OWN_PROCESS
                    STATE              : 4  RUNNING
            """;
        var zipPath = Path.Combine(_tempDir, "shapers.zip");

        var result = await DiagnoseBundle.CreateAsync(zipPath, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), Quiet() with { RunningServices = _ => Task.FromResult(running) });

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.Contains("Other traffic shapers: Killer networking", Read(zip, "environment.txt"));
        var caution = Assert.Single(result.Cautions).Text;
        Assert.StartsWith("Killer networking is running on this PC.", caution);
        Assert.Contains("Killer Intelligence Center", caution);

        var status = new StringWriter();
        OpenNetLimit.CLI.Program.NoteTrafficShapers(running, status);
        Assert.Equal($"Note: {caution}{Environment.NewLine}", status.ToString());
        Assert.Empty(TrafficShapers.In("SERVICE_NAME: Dhcp"));
    }

    [Fact]
    public async Task CreateAsync_IncludeAppsMode_PreservesAutoPausedByProcessInServiceStatus()
    {
        var zipPath = Path.Combine(_tempDir, "status-include.zip");

        await DiagnoseBundle.CreateAsync(
            zipPath,
            includeApps: true,
            Path.Combine(_tempDir, "no-data"),
            (endpoint, _) => Task.FromResult<string?>(endpoint == "/api/v1/status"
                ? """{"running":true,"paused":true,"autoPausedByProcess":"VALORANT-Win64-Shipping"}"""
                : null),
            Quiet());

        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("service-status.json");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry.Open());
        var text = await reader.ReadToEndAsync();
        Assert.Contains("VALORANT-Win64-Shipping", text);
    }

    [Fact]
    public async Task CreateAsync_DefaultMode_OmitsAppsAndRedactsSecretsAndIps()
    {
        var dataDir = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "last-error.txt"),
            "2026-12-01T00:00:00Z [engine] Failed connecting to 203.0.113.55 with apiKey=secret999 for bob@example.com in C:/Users/Bob/AppData"
            + "\nPlugin said {\"webhookUrl\": \"https://hooks.example.com/secret/abc\", \"secretToken\": \"tok123\"}");
        File.WriteAllText(Path.Combine(dataDir, "alerts.json"),
            """
            // alert rules, with a trailing comma
            [{"name":"secretapp spike","processName":"secretapp","processPath":"C:\\Users\\Bob\\secretapp.exe","thresholdBytesPerSecond":1000},]
            """);
        File.WriteAllText(Path.Combine(dataDir, "quotas.json"),
            """{"version":1,"quotas":[{"ruleId":"7d3c1c55-1f0e-4a43-9a32-2f3f1b0f5a10","processName":"secretapp","usedBytes":5}]}""");
        File.WriteAllText(Path.Combine(dataDir, "ask-mode.json"), """{"enabled":true}""");
        File.WriteAllText(Path.Combine(dataDir, "history.json"), """{"hourlyDays":30,"dailyDays":0}""");
        File.WriteAllText(Path.Combine(dataDir, "pc-limit.json"), """{"downloadBytesPerSecond":1048576,"uploadBytesPerSecond":0}""");
        File.WriteAllText(Path.Combine(dataDir, "rules.json"),
            """[{"processName":"secretapp","action":"Limit"}]""");

        var zipPath = Path.Combine(_tempDir, "diag-default.zip");
        var endpoints = new Dictionary<string, string>
        {
            ["/api/v1/status"] = """{"running":true,"activeRules":2}""",
            ["/api/v1/pc-limit"] = """{"downloadBytesPerSecond":1048576,"uploadBytesPerSecond":0,"includeLan":false}""",
            ["/api/v1/rules"] = """[{"processName":"secretapp","processPath":"C:\\Users\\Bob\\secretapp.exe","action":"Limit","remoteAddressFilter":"198.51.100.7/32"}]""",
            ["/api/v1/snapshot"] = """{"processes":[{"processName":"secretapp","processPath":"C:\\Users\\Bob\\secretapp.exe"}]}"""
        };

        var result = await DiagnoseBundle.CreateAsync(
            zipPath,
            includeApps: false,
            dataDir,
            (ep, _) => Task.FromResult(endpoints.TryGetValue(ep, out var v) ? v : null),
            Quiet());

        Assert.True(File.Exists(result.OutputPath));
        using var zip = ZipFile.OpenRead(result.OutputPath);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();

        Assert.Contains("manifest.json", names);
        Assert.Contains("environment.txt", names);
        Assert.Contains("service-status.json", names);
        Assert.Contains("rules-summary.json", names);
        Assert.Contains("last-error.txt", names);
        Assert.Contains("data/alerts.json", names);
        Assert.Contains("data/quotas.json", names);
        Assert.Contains("data/ask-mode.json", names);
        Assert.Contains("data/history.json", names);
        Assert.Contains("data/pc-limit.json", names);
        // App-identifying files must NOT be included without --include-apps.
        Assert.DoesNotContain("rules.json", names);
        Assert.DoesNotContain("data/rules.json", names);
        Assert.DoesNotContain("snapshot.json", names);
        Assert.DoesNotContain("quotas.json", names);

        // Verify redaction across every entry in the archive.
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("secret999", text);
            Assert.DoesNotContain("tok123", text);
            Assert.DoesNotContain("hooks.example.com", text);
            Assert.DoesNotContain("bob@example.com", text);
            Assert.DoesNotContain("203.0.113.55", text);
            Assert.DoesNotContain("198.51.100.7", text);
            Assert.DoesNotContain("secretapp", text);
            Assert.DoesNotContain("Bob", text);
        }

        using var summaryReader = new StreamReader(zip.GetEntry("rules-summary.json")!.Open());
        using var summaryDoc = JsonDocument.Parse(summaryReader.ReadToEnd());
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("totalRules").GetInt32());
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("withConnectionFilters").GetInt32());
    }

    [Fact]
    public async Task CreateAsync_WithIncludeApps_IncludesRulesAndSnapshotWithRedactedPathsAndIps()
    {
        var dataDir = Path.Combine(_tempDir, "data2");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "rules.json"),
            """[{"processName":"firefox","processPath":"C:\\Users\\Carol\\Apps\\firefox.exe","action":"Limit"}]""");
        var zipPath = Path.Combine(_tempDir, "diag-apps.zip");

        var endpoints = new Dictionary<string, string>
        {
            ["/api/v1/status"] = """{"running":true}""",
            ["/api/v1/rules"] = """[{"processName":"firefox","processPath":"C:\\Users\\Carol\\Apps\\firefox.exe","action":"Limit","remoteAddressFilter":"8.8.8.8"}]""",
            ["/api/v1/snapshot"] = """{"processes":[{"processName":"firefox","processPath":"C:\\Users\\Carol\\Apps\\firefox.exe"}]}""",
            ["/api/v1/quotas"] = """[]"""
        };

        await DiagnoseBundle.CreateAsync(
            zipPath,
            includeApps: true,
            dataDir,
            (ep, _) => Task.FromResult(endpoints.TryGetValue(ep, out var v) ? v : null),
            Quiet());

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("rules.json"));
        Assert.NotNull(zip.GetEntry("snapshot.json"));
        Assert.NotNull(zip.GetEntry("quotas.json"));
        Assert.NotNull(zip.GetEntry("data/rules.json"));

        using var rulesReader = new StreamReader(zip.GetEntry("rules.json")!.Open());
        var rulesText = rulesReader.ReadToEnd();
        Assert.Contains("firefox", rulesText);
        Assert.DoesNotContain("Carol", rulesText);
        Assert.DoesNotContain("8.8.8.8", rulesText);
        Assert.Contains("[REDACTED-IP]", rulesText);
    }

    [Fact]
    public async Task CreateAsync_AddsWindowsSecurityDriverEventsAndTheLastSelfTest_Redacted()
    {
        var serviceFolder = Path.Combine(_tempDir, "Program Files", "OpenNetLimit", "service");
        Directory.CreateDirectory(serviceFolder);
        var driver = Path.Combine(serviceFolder, "WinDivert64.sys");
        File.WriteAllBytes(driver, [1, 2, 3, 4]);
        var library = Path.Combine(serviceFolder, "WinDivert.dll");
        File.WriteAllBytes(library, [5, 6, 7]);
        var selfTest = Path.Combine(_tempDir, "last-selftest.txt");
        File.WriteAllText(selfTest, "OpenNetLimit self test: 256.0 KB/s upload limit on onl\n  limited 262.1 KB/s  ok\nPASS\nlog in C:\\Users\\Bob\\AppData");
        var sources = Quiet() with
        {
            QueryServiceConfig = (name, _) => Task.FromResult(name == "WinDivert"
                ? $"SERVICE_NAME: WinDivert\n        TYPE               : 1  KERNEL_DRIVER\n        BINARY_PATH_NAME   : \\??\\{driver}\n"
                : $"SERVICE_NAME: OpenNetLimit\n        BINARY_PATH_NAME   : \"{Path.Combine(serviceFolder, "OpenNetLimit.Service.exe")}\"\n        SERVICE_START_NAME : LocalSystem\n"),
            ServiceEvents = _ => Task.FromResult(
                "Event[0]:\n  Source: OpenNetLimit\n  Computer: DESKTOP-SECRET1\n  User: S-1-5-21-1111111111-2222222222-3333333333-1001\n"
                + "  Description:\nREST call from 203.0.113.9 refused, apiKey=abc123\n"
                + "Event[1]:\n  Source: OpenNetLimit\n  User: S-1-12-1-4444444444-555555555-666666666-777777777\n"),
            DriverBlocks = _ => Task.FromResult(DriverBlockEventsTests.Recorded(
                DriverBlockEventsTests.PolicyEvent(3077, "{8f9cb695-5d48-48d6-a329-7202b44607e3}", "x", DevicePath.FromAny(driver)),
                DriverBlockEventsTests.SignatureEvent())),
            WindowsBuild = _ => Task.FromResult("26100.2605 (24H2, Professional)"),
            MemoryIntegrity = _ => Task.FromResult("on"),
            DriverPolicy = _ => Task.FromResult("evaluation mode"),
            Antivirus = _ => Task.FromResult("Windows Defender, Contoso Antivirus"),
            LastSelfTestFile = selfTest
        };
        var zipPath = Path.Combine(_tempDir, "diag-windows.zip");

        var result = await DiagnoseBundle.CreateAsync(zipPath, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), sources);

        using var zip = ZipFile.OpenRead(zipPath);
        var environment = Read(zip, "environment.txt");
        Assert.Contains("Windows build: 26100.2605 (24H2, Professional)", environment);
        Assert.Contains("Memory Integrity: on", environment);
        Assert.Contains("Windows Driver Policy: evaluation mode", environment);
        Assert.Equal("evaluation mode", result.DriverPolicy);
        Assert.Contains("Antivirus: Windows Defender, Contoso Antivirus", environment);
        Assert.Contains("KERNEL_DRIVER", environment);
        Assert.Contains("SERVICE_START_NAME : LocalSystem", environment);
        Assert.Contains(Convert.ToHexString(SHA256.HashData([1, 2, 3, 4])), environment);
        Assert.Contains(Convert.ToHexString(SHA256.HashData([5, 6, 7])), environment);
        Assert.Contains("WinDivert.dll", environment);
        var events = Read(zip, "service-events.txt");
        Assert.Contains("REST call from", events);
        var blocks = Read(zip, "driver-block-events.txt").Split(Environment.NewLine);
        Assert.Contains("event 3077  WinDivert64.sys blocked  by: The Windows Driver Policy", blocks[0]);
        Assert.EndsWith("file: OpenNetLimit's", blocks[0]);
        Assert.EndsWith("file: at another path", blocks[1]);
        var lastSelfTest = Read(zip, "last-selftest.txt");
        Assert.Contains("PASS", lastSelfTest);
        Assert.Empty(result.Warnings);

        foreach (var entry in zip.Entries)
        {
            var text = Read(zip, entry.FullName);
            Assert.DoesNotContain("203.0.113.9", text);
            Assert.DoesNotContain("abc123", text);
            Assert.DoesNotContain("DESKTOP-SECRET1", text);
            Assert.DoesNotContain("S-1-5-21-1111111111", text);
            Assert.DoesNotContain("S-1-12-1-4444444444", text);
            Assert.DoesNotContain("Bob", text);
            if (_tempDir.StartsWith(@"C:\Users\", StringComparison.OrdinalIgnoreCase))
                Assert.DoesNotContain(_tempDir, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CreateAsync_HidesTheNamesOfEveryAccountOnThePc_InEveryFile()
    {
        var dataDir = Path.Combine(_tempDir, "data-accounts");
        Directory.CreateDirectory(dataDir);
        const string logged = @"OFFICE\dana and CONTOSO\José signed in. Couldn't open D:\Profiles\Dana.OFFICE\game.cfg or \Device\HarddiskVolume3\Users\José\x.txt";
        File.WriteAllText(Path.Combine(dataDir, "last-error.txt"), logged);
        File.WriteAllText(Path.Combine(dataDir, "rules.json"),
            JsonSerializer.Serialize(new[] { new { processName = "game", processPath = @"D:\Profiles\José\game.exe" } }));
        var sources = Quiet() with
        {
            Accounts = _ => Task.FromResult<IReadOnlyList<LocalAccount>>(
                [new(@"OFFICE\Dana", null), new(null, "Dana.OFFICE"), new(@"CONTOSO\José", "José")]),
            QueryServiceConfig = (name, _) => Task.FromResult($"SERVICE_NAME: {name}\n        SERVICE_START_NAME : CONTOSO\\José\n"),
            ServiceEvents = _ => Task.FromResult($"Event[0]:\n  User Name: OFFICE\\Dana\n  Description:\n{logged}\n"),
            Antivirus = _ => throw new InvalidOperationException(@"Access is denied for CONTOSO\José.")
        };
        var zipPath = Path.Combine(_tempDir, "diag-accounts.zip");

        await DiagnoseBundle.CreateAsync(zipPath, includeApps: true, dataDir,
            (endpoint, _) => Task.FromResult<string?>(endpoint == "/api/v1/status" ? JsonSerializer.Serialize(new { running = true, engineError = logged }) : null),
            sources);

        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            var text = Read(zip, entry.FullName);
            Assert.DoesNotContain("Dana", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Jos", text);
            if (entry.FullName.EndsWith(".json", StringComparison.Ordinal))
                JsonDocument.Parse(text).Dispose();
        }
        Assert.Equal(@"[REDACTED-ACCOUNT] and [REDACTED-ACCOUNT] signed in. Couldn't open D:\Profiles\<user>\game.cfg or \Device\HarddiskVolume3\Users\<user>\x.txt",
            Read(zip, "last-error.txt"));
        Assert.Contains("SERVICE_START_NAME : [REDACTED-ACCOUNT]", Read(zip, "environment.txt"));
        Assert.Contains("game.exe", Read(zip, "data/rules.json"));
    }

    [Theory]
    [InlineData("Quota warning for Baldur's Gate: 3: 80% used (8/10 bytes)", "Quota warning for [REDACTED-APP]: 80% used (8/10 bytes)")]
    [InlineData("Quota exceeded for chrome: 11/10 bytes — action: Block", "Quota exceeded for [REDACTED-APP]: 11/10 bytes — action: Block")]
    [InlineData("Bandwidth alert: steam went over 5 MB/s", "Bandwidth alert: [REDACTED-APP]")]
    [InlineData("Error stopping the packet interceptor for auto-pause (dota2)", "Error stopping the packet interceptor for auto-pause ([REDACTED-APP])")]
    [InlineData(@"verification failed for C:\Program Files (x86)\Some Game\game.exe", "verification failed for [REDACTED-APP]")]
    [InlineData(@"\\nas\tools\sync.exe is unsigned, and so is torrent.exe.", "[REDACTED-APP] is unsigned, and so is [REDACTED-APP].")]
    [InlineData(@"C:\Program Files\OpenNetLimit\service\OpenNetLimit.Service.exe and svchost.exe", @"C:\Program Files\OpenNetLimit\service\OpenNetLimit.Service.exe and svchost.exe")]
    public async Task CreateAsync_TheEventLogNamesNoAppsUnlessTheyWereAskedFor(string logged, string expected)
    {
        var dataDir = Path.Combine(_tempDir, "data-apps");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "last-error.txt"), logged);
        var sources = Quiet() with { ServiceEvents = _ => Task.FromResult($"Event[0]:\n  Description:\n{logged}\r\n\r\nEvent[1]:\n") };

        foreach (var includeApps in new[] { false, true })
        {
            var zipPath = Path.Combine(_tempDir, $"diag-apps-{includeApps}.zip");
            await DiagnoseBundle.CreateAsync(zipPath, includeApps, dataDir, (_, _) => Task.FromResult<string?>(null), sources);

            using var zip = ZipFile.OpenRead(zipPath);
            var shown = includeApps ? logged : expected;
            Assert.Equal($"Event[0]:\n  Description:\n{shown}\r\n\r\nEvent[1]:\n", Read(zip, "service-events.txt"));
            Assert.Equal(shown, Read(zip, "last-error.txt"));
        }
    }

    [Fact]
    public async Task CreateAsync_APartThatCantBeRead_IsAWarning_AndTheRestIsStillWritten()
    {
        var selfTest = Path.Combine(_tempDir, "last-selftest.txt");
        File.WriteAllText(selfTest, "PASS");
        Task<string> Fails(CancellationToken _) => throw new InvalidOperationException("Access is denied");
        var sources = Quiet() with
        {
            QueryServiceConfig = (_, _) => throw new InvalidOperationException("sc.exe is missing"),
            ServiceEvents = Fails,
            DriverBlocks = _ => throw new InvalidOperationException("Access is denied"),
            WindowsBuild = Fails,
            MemoryIntegrity = Fails,
            DriverPolicy = Fails,
            Antivirus = Fails,
            LastSelfTestFile = selfTest
        };
        var zipPath = Path.Combine(_tempDir, "diag-warnings.zip");

        DiagnoseResult result;
        // Held open without sharing, so it can't be read.
        using (new FileStream(selfTest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await DiagnoseBundle.CreateAsync(zipPath, includeApps: false, Path.Combine(_tempDir, "no-data"),
                (_, _) => Task.FromResult<string?>(null), sources);
        }

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("environment.txt"));
        Assert.NotNull(zip.GetEntry("manifest.json"));
        foreach (var part in new[] { "service's entries in the event log", "Code Integrity event log", "sc qc WinDivert", "sc qc OpenNetLimit", "driver files", "Windows build", "Memory Integrity", "Windows Driver Policy", "antivirus", "last self test" })
            Assert.Contains(result.Warnings, w => w.Text.Contains(part, StringComparison.OrdinalIgnoreCase));
        using var manifest = JsonDocument.Parse(Read(zip, "manifest.json"));
        Assert.Equal(result.Warnings.Count, manifest.RootElement.GetProperty("warnings").GetArrayLength());
    }

    [Fact]
    public async Task CreateAsync_WithNoSelfTestRunYet_SaysSoWithoutAWarning()
    {
        var zipPath = Path.Combine(_tempDir, "diag-noselftest.zip");

        var result = await DiagnoseBundle.CreateAsync(zipPath, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), Quiet() with { LastSelfTestFile = Path.Combine(_tempDir, "none.txt") });

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.Null(zip.GetEntry("last-selftest.txt"));
        Assert.Contains("onl selftest", Read(zip, "environment.txt"));
        Assert.DoesNotContain(result.Warnings, w => w.Text.Contains("self test", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(@"        BINARY_PATH_NAME   : \??\C:\Program Files\OpenNetLimit\service\WinDivert64.sys", @"C:\Program Files\OpenNetLimit\service\WinDivert64.sys")]
    [InlineData(@"        BINARY_PATH_NAME   : ""C:\Program Files\OpenNetLimit\service\OpenNetLimit.Service.exe"" --run", @"C:\Program Files\OpenNetLimit\service\OpenNetLimit.Service.exe")]
    [InlineData(@"        BINARY_PATH_NAME   : C:\Tools\OpenNetLimit\OpenNetLimit.Service.exe --run", @"C:\Tools\OpenNetLimit\OpenNetLimit.Service.exe")]
    [InlineData("[SC] OpenService FAILED 1060:\n\nThe specified service does not exist as an installed service.", null)]
    public void BinaryPath_IsReadFromScQc(string scQc, string? path)
    {
        Assert.Equal(path, DiagnoseBundle.BinaryPath("SERVICE_NAME: x\n" + scQc + "\n        LOAD_ORDER_GROUP   :\n"));
    }

    [Fact]
    public async Task CreateInFolderAsync_AsksTheServiceOverThePipe_AndReturnsTheFolder()
    {
        var folder = Path.Combine(_tempDir, "Diagnostics");
        var asked = new List<string>();

        var result = await DiagnoseBundle.CreateInFolderAsync(command =>
            {
                asked.Add(command);
                return Task.FromResult<string?>(command switch
                {
                    "STATUS" => """{"running":true,"activeRules":2}""",
                    "PC_LIMIT" => """{"downloadBytesPerSecond":0,"uploadBytesPerSecond":0}""",
                    "RULES" => """{"error":"stats unavailable"}""",
                    _ => null
                });
            },
            folder: folder, dataDir: Path.Combine(_tempDir, "no-data"), sources: Quiet());

        Assert.Equal(folder, result.Folder);
        Assert.Equal(folder, Path.GetDirectoryName(result.OutputPath));
        Assert.StartsWith("opennetlimit-diagnose-", Path.GetFileName(result.OutputPath));
        Assert.Equal(["STATUS", "PC_LIMIT", "RULES"], asked);
        using var zip = ZipFile.OpenRead(result.OutputPath);
        Assert.Contains("\"activeRules\": 2", Read(zip, "service-status.json"));
        Assert.Contains(result.Warnings, w => w.Text.Contains("stats unavailable"));
    }

    [Fact]
    public void WinDivertOpenException_Error1275And577_ExplainBuild26300DriverPolicyAndDocs()
    {
        var err1275 = OpenNetLimit.Engine.Interception.WinDivertOpenException.DescribeError(1275);
        var err577 = OpenNetLimit.Engine.Interception.WinDivertOpenException.DescribeError(577);

        Assert.Contains("26300", err1275);
        Assert.Contains("HVCI", err1275);
        Assert.Contains("enterprise-driver-deployment.md", err1275);

        Assert.Contains("26300", err577);
        Assert.Contains("HVCI", err577);
        Assert.Contains("enterprise-driver-deployment.md", err577);
    }

    [Fact]
    public void FormatDriverSignature_HandlesExpiredValidBlankAndUnspecifiedDates()
    {
        var now = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal("signed by WinDivert, expires 2023-09-21 UTC (expired)",
            DiagnoseSources.FormatDriverSignature("WinDivert", new DateTime(2023, 9, 21, 0, 0, 0, DateTimeKind.Utc), now));
        Assert.Equal("signed by Microsoft, expires 2028-01-15 UTC",
            DiagnoseSources.FormatDriverSignature("Microsoft", new DateTime(2028, 1, 15, 0, 0, 0, DateTimeKind.Utc), now));
        Assert.Equal("signed by unknown signer, expires 2028-01-15 UTC",
            DiagnoseSources.FormatDriverSignature("   ", new DateTime(2028, 1, 15, 0, 0, 0, DateTimeKind.Unspecified), now));
    }

    [Fact]
    public async Task CreateAsync_RecordsWinDivertSysSigningStatusMissingLockedAndUnknownWithoutLeakingPaths()
    {
        var driverDir = Path.Combine(_tempDir, "secret-corp-folder");
        Directory.CreateDirectory(driverDir);
        var sysPath = Path.Combine(driverDir, "WinDivert64.sys");
        var dllPath = Path.Combine(driverDir, "WinDivert.dll");
        File.WriteAllBytes(sysPath, [1, 2, 3, 4]);
        File.WriteAllBytes(dllPath, [5, 6, 7]);
        var dllHash = Convert.ToHexString(SHA256.HashData([5, 6, 7]));

        var sources = Quiet() with
        {
            QueryServiceConfig = (name, _) => Task.FromResult(name == "WinDivert"
                ? $"SERVICE_NAME: WinDivert\n        BINARY_PATH_NAME   : \\??\\{sysPath}"
                : $"SERVICE_NAME: {name}"),
            ReadDriverSignature = _ => DiagnoseSources.FormatDriverSignature(
                "Test Signer", new DateTime(2023, 9, 21, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc))
        };

        // 1. Present and signed: Driver files section must not echo directory path.
        var zipPresent = Path.Combine(_tempDir, "diag-present.zip");
        var resPresent = await DiagnoseBundle.CreateAsync(zipPresent, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), sources);
        Assert.Empty(resPresent.Warnings);
        using (var zip = ZipFile.OpenRead(zipPresent))
        {
            var env = Read(zip, "environment.txt");
            var driverSection = env[(env.IndexOf("--- Driver files ---", StringComparison.Ordinal))..];
            Assert.Contains("WinDivert64.sys status: present  signature: signed by Test Signer, expires 2023-09-21 UTC (expired)", driverSection);
            Assert.DoesNotContain("secret-corp-folder", driverSection, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Unsigned / unreadable signature returns null -> "unsigned or unreadable".
        var zipUnsigned = Path.Combine(_tempDir, "diag-unsigned.zip");
        await DiagnoseBundle.CreateAsync(zipUnsigned, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), sources with { ReadDriverSignature = _ => null });
        using (var zip = ZipFile.OpenRead(zipUnsigned))
        {
            Assert.Contains("WinDivert64.sys status: present  signature: unsigned or unreadable", Read(zip, "environment.txt"));
        }

        // 3. Locked WinDivert64.sys emits "present (unreadable)" without leaking path in warnings.
        var zipLocked = Path.Combine(_tempDir, "diag-locked.zip");
        DiagnoseResult resLocked;
        using (new FileStream(sysPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            resLocked = await DiagnoseBundle.CreateAsync(zipLocked, includeApps: false, Path.Combine(_tempDir, "no-data"),
                (_, _) => Task.FromResult<string?>(null), sources);
        }
        using (var zip = ZipFile.OpenRead(zipLocked))
        {
            var env = Read(zip, "environment.txt");
            Assert.Contains("WinDivert64.sys status: present (unreadable)  signature: unreadable", env);
        }
        Assert.Contains(resLocked.Warnings, w => w.Text.Contains("WinDivert64.sys"));
        Assert.DoesNotContain(resLocked.Warnings, w => w.Text.Contains("secret-corp-folder", StringComparison.OrdinalIgnoreCase));

        // 4. WinDivert64.sys quarantined while WinDivert.dll remains -> dll hash kept, quarantine status shown, 0 warnings.
        File.Delete(sysPath);
        var zipMissing = Path.Combine(_tempDir, "diag-missing.zip");
        var resMissing = await DiagnoseBundle.CreateAsync(zipMissing, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), sources);
        Assert.Empty(resMissing.Warnings);
        using (var zip = ZipFile.OpenRead(zipMissing))
        {
            var env = Read(zip, "environment.txt");
            Assert.Contains(dllHash, env);
            Assert.Contains("WinDivert64.sys status: missing (may have been quarantined by antivirus)", env);
        }

        // 5. No service/driver paths configured at all -> "unknown", NOT falsely "missing".
        var zipUnknown = Path.Combine(_tempDir, "diag-unknown.zip");
        await DiagnoseBundle.CreateAsync(zipUnknown, includeApps: false, Path.Combine(_tempDir, "no-data"),
            (_, _) => Task.FromResult<string?>(null), Quiet());
        using (var zip = ZipFile.OpenRead(zipUnknown))
        {
            var env = Read(zip, "environment.txt");
            Assert.Contains("WinDivert64.sys status: unknown (no driver or service path configured)", env);
        }
    }

    private static string Read(ZipArchive zip, string entry)
    {
        using var reader = new StreamReader(zip.GetEntry(entry)!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>A PC where every part reads, with nothing in it worth redacting.</summary>
    private static DiagnoseSources Quiet() => new()
    {
        QueryService = (name, _) => Task.FromResult($"SERVICE_NAME: {name} STATE: RUNNING"),
        QueryServiceConfig = (name, _) => Task.FromResult($"SERVICE_NAME: {name}"),
        RunningServices = _ => Task.FromResult("SERVICE_NAME: Dhcp"),
        ServiceEvents = _ => Task.FromResult(string.Empty),
        DriverBlocks = _ => Task.FromResult<IReadOnlyList<DriverBlockEvent>>([]),
        WindowsBuild = _ => Task.FromResult("26100.1"),
        MemoryIntegrity = _ => Task.FromResult("off"),
        DriverPolicy = _ => Task.FromResult("not active on this PC"),
        Antivirus = _ => Task.FromResult("Windows Defender"),
        Accounts = _ => Task.FromResult<IReadOnlyList<LocalAccount>>([]),
        LastSelfTestFile = Path.Combine(Path.GetTempPath(), $"onl-no-selftest-{Guid.NewGuid():N}.txt")
    };
}
