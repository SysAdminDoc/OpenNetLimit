using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Core.Security;
using OpenNetLimit.Service.Security;
using Xunit;

namespace OpenNetLimit.Tests;

public class VirusTotalVerifierTests : IDisposable
{
    private readonly string _tempFile = Path.Combine(Path.GetTempPath(), $"onl_vt_{Guid.NewGuid()}.bin");

    [Fact]
    public async Task VerifyFileAsync_WithoutApiKey_ReturnsNotConfigured()
    {
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = null },
            NullLogger<VirusTotalVerifier>.Instance,
            new HttpClient(new StubHandler(_ => throw new InvalidOperationException("should not call"))));

        var result = await verifier.VerifyFileAsync(_tempFile);

        Assert.Equal(ProcessVerificationStatus.NotConfigured, result.Status);
    }

    [Fact]
    public async Task VerifyFileAsync_WithMissingFile_ReturnsFileNotFound()
    {
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = "key" },
            NullLogger<VirusTotalVerifier>.Instance,
            new HttpClient(new StubHandler(_ => throw new InvalidOperationException("should not call"))));

        var result = await verifier.VerifyFileAsync(_tempFile);

        Assert.Equal(ProcessVerificationStatus.FileNotFound, result.Status);
    }

    [Theory]
    [InlineData(@"\\attacker\share\evil.exe")]
    [InlineData("//attacker/share/evil.exe")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\C:\Windows\System32\cmd.exe")]
    [InlineData(@"\??\C:\Windows\System32\cmd.exe")]
    [InlineData(@"relative\path.exe")]
    public async Task VerifyFileAsync_RejectsUncDeviceAndRelativePaths(string path)
    {
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = "key" },
            NullLogger<VirusTotalVerifier>.Instance,
            new HttpClient(new StubHandler(_ => throw new InvalidOperationException("should not call"))));

        var result = await verifier.VerifyFileAsync(path);

        Assert.Equal(ProcessVerificationStatus.AccessDenied, result.Status);
    }

    [Fact]
    public async Task VerifyFileAsync_QueriesVirusTotalBySha256()
    {
        await File.WriteAllTextAsync(_tempFile, "known content");
        HttpRequestMessage? request = null;
        var httpClient = new HttpClient(new StubHandler(req =>
        {
            request = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "data": {
                        "attributes": {
                          "last_analysis_stats": {
                            "harmless": 70,
                            "malicious": 1,
                            "suspicious": 2,
                            "undetected": 5,
                            "timeout": 0
                          }
                        }
                      }
                    }
                    """, Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://www.virustotal.com/api/v3/")
        };
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = "key" },
            NullLogger<VirusTotalVerifier>.Instance,
            httpClient);

        var result = await verifier.VerifyFileAsync(_tempFile);

        Assert.Equal(ProcessVerificationStatus.Malicious, result.Status);
        Assert.Equal(1, result.Malicious);
        Assert.Equal(2, result.Suspicious);
        Assert.Equal(70, result.Harmless);
        Assert.NotNull(result.Sha256);
        Assert.EndsWith($"/files/{result.Sha256}", request!.RequestUri!.ToString());
        Assert.Equal("key", request.Headers.GetValues("x-apikey").Single());
    }

    [Fact]
    public async Task VerifyFileAsync_UsesCacheForRepeatedHash()
    {
        await File.WriteAllTextAsync(_tempFile, "cache me");
        var calls = 0;
        var httpClient = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://www.virustotal.com/api/v3/")
        };
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = "key", CacheDuration = TimeSpan.FromHours(1) },
            NullLogger<VirusTotalVerifier>.Instance,
            httpClient);

        var first = await verifier.VerifyFileAsync(_tempFile);
        var second = await verifier.VerifyFileAsync(_tempFile);

        Assert.Equal(ProcessVerificationStatus.Unknown, first.Status);
        Assert.Equal(ProcessVerificationStatus.Unknown, second.Status);
        Assert.True(second.FromCache);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task VerifyFileAsync_WhenVirusTotalTimesOut_AnswersWithAnError()
    {
        await File.WriteAllTextAsync(_tempFile, "slow lookup");
        // What HttpClient throws when its own Timeout passes: the caller's token isn't cancelled.
        var httpClient = new HttpClient(new StubHandler(_ =>
            throw new TaskCanceledException("timed out", new TimeoutException())))
        {
            BaseAddress = new Uri("https://www.virustotal.com/api/v3/")
        };
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = "key" },
            NullLogger<VirusTotalVerifier>.Instance,
            httpClient);

        var result = await verifier.VerifyFileAsync(_tempFile);

        Assert.Equal(ProcessVerificationStatus.Error, result.Status);
        Assert.Contains("in time", result.Error);
    }

    [Fact]
    public async Task VerifyFileAsync_WhenTheCallerCancels_StillThrows()
    {
        await File.WriteAllTextAsync(_tempFile, "cancelled lookup");
        using var cts = new CancellationTokenSource();
        var httpClient = new HttpClient(new StubHandler(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }))
        {
            BaseAddress = new Uri("https://www.virustotal.com/api/v3/")
        };
        var verifier = new VirusTotalVerifier(
            new VirusTotalOptions { ApiKey = "key" },
            NullLogger<VirusTotalVerifier>.Instance,
            httpClient);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verifier.VerifyFileAsync(_tempFile, cts.Token));
    }

    [Fact]
    public async Task VerifyFileAsync_RejectsAFolderLinkThatLeadsToANetworkShare()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"onl_vt_link_{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var link = Path.Combine(folder, "share");
        try
        {
            try
            {
                Directory.CreateSymbolicLink(link, @"\\127.0.0.1\c$\Windows");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Symbolic links need Developer Mode or elevation.
                Assert.Skip($"Can't create a symbolic link here: {ex.Message}");
            }
            var verifier = new VirusTotalVerifier(
                new VirusTotalOptions { ApiKey = "key" },
                NullLogger<VirusTotalVerifier>.Instance,
                new HttpClient(new StubHandler(_ => throw new InvalidOperationException("should not call"))));

            var result = await verifier.VerifyFileAsync(Path.Combine(link, "notepad.exe"));

            // Turned away before anything on the share is opened.
            Assert.Equal(ProcessVerificationStatus.AccessDenied, result.Status);
        }
        finally
        {
            try { Directory.Delete(link); } catch { }
            try { Directory.Delete(folder); } catch { }
        }
    }

    [Theory]
    [InlineData(@"\??\GLOBALROOT\Device\Mup\attacker\share")]
    [InlineData(@"\\?\GLOBALROOT\Device\NamedPipe\evil")]
    [InlineData(@"\??\Volume{11111111-1111-1111-1111-111111111111}\Users\u\dir")]
    [InlineData(@"\\?\Volume{11111111-1111-1111-1111-111111111111}\Users\u\dir")]
    [InlineData(@"\??\UNC\attacker\share\evil.exe")]
    [InlineData(@"\\?\UNC\attacker\share\evil.exe")]
    [InlineData(@"\Device\Mup\attacker\share")]
    [InlineData(@"\\attacker\share\evil.exe")]
    [InlineData("//attacker/share/evil.exe")]
    [InlineData(@"\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Users\u\file.exe:stream")]
    [InlineData(@"sub:stream\file.exe")]
    public void LocalDrivePathValidator_RejectsDangerousLinkTargets(string rawTarget)
    {
        Assert.False(LocalDrivePathValidator.TryParseLinkTarget(rawTarget, @"C:\Users\u", out _));
    }

    [Theory]
    [InlineData(@"\??\C:\Users\u\real", @"C:\Users\u\real")]
    [InlineData(@"\\?\C:\Users\u\real", @"C:\Users\u\real")]
    [InlineData(@"sub\real.exe", @"C:\Users\u\sub\real.exe")]
    [InlineData(@"..\other\real.exe", @"C:\Users\other\real.exe")]
    public void LocalDrivePathValidator_AcceptsLocalDriveAndRelativeLinkTargets(string rawTarget, string expected)
    {
        Assert.True(LocalDrivePathValidator.TryParseLinkTarget(rawTarget, @"C:\Users\u", out var resolved));
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void LocalDrivePathValidator_RejectsDirectoryWhenFileExpected()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onl_dir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(LocalDrivePathValidator.TryResolveLocalFile(dir, out _, out var status, out _));
            Assert.Equal(LocalPathValidationStatus.InvalidPath, status);
        }
        finally
        {
            try { Directory.Delete(dir); } catch { }
        }
    }

    public void Dispose()
    {
        try { File.Delete(_tempFile); } catch { }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
