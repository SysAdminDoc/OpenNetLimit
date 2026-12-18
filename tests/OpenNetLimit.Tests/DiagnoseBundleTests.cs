using System.IO.Compression;
using System.Text.Json;
using OpenNetLimit.CLI;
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
            (svc, _) => Task.FromResult($"SERVICE_NAME: {svc} STATE: RUNNING"));

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("manifest.json"));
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
            (svc, _) => Task.FromResult($"SERVICE_NAME: {svc} STATE: RUNNING"));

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
            (svc, _) => Task.FromResult($"SERVICE_NAME: {svc} STATE: RUNNING"));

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
}
