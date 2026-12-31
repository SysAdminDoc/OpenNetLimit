using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using OpenNetLimit.CLI;
using OpenNetLimit.Core.Updates;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// Installing an update, against a fake GitHub and with nothing started. The app's messages resolve
/// text, so these can't run while another test switches the language.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class UpdateInstallerTests : IDisposable
{
    private static readonly Version Running = new(1, 1, 0, 0);
    private static readonly byte[] Setup = Encoding.UTF8.GetBytes("the setup GitHub has");
    private static readonly string Name = UpdateInstaller.SetupName(new Version(1, 2, 0));
    private static readonly string Address = "https://github.com/SysAdminDoc/OpenNetLimit/releases/download/v1.2.0/" + Name;
    private const string Storage = "https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sp=r";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"onl-setup-{Guid.NewGuid():N}");
    private readonly FakeGitHub _github = new();
    private readonly List<ProcessStartInfo> _started = [];

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private UpdateInstaller Installer(bool disabledByPolicy = false) => new(disabledByPolicy, _github, _folder);

    private string[] Downloads => Directory.Exists(_folder) ? Directory.GetFiles(_folder, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task TheSetupGitHubHolds_IsDownloadedAndStartedAsTheUser_ForItToAskForAdministrator()
    {
        using var installer = Installer();
        using (var setup = await installer.DownloadAsync(Running, null, TestContext.Current.CancellationToken))
        {
            Assert.Equal([UpdateChecker.LatestReleaseApi, Address, Storage], _github.Asked);
            Assert.Equal(new Version(1, 2, 0), setup.Version);
            // Nobody gets to swap it between the check and the start.
            var file = Assert.Single(Downloads);
            Assert.Throws<IOException>(() => File.WriteAllText(file, "another setup"));
            Assert.Throws<IOException>(() => File.Delete(file));

            setup.Start(_started.Add);
        }

        var started = Assert.Single(_started);
        // Not "runas": setup runs the start-at-sign-in entry as the user who started it, which an
        // elevated start leaves it no way to do.
        Assert.Equal((Assert.Single(Downloads), "", true), (started.FileName, started.Verb, started.UseShellExecute));
        Assert.Equal(Setup, await File.ReadAllBytesAsync(started.FileName, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("v1.1.0", UpdateProblem.NotNewer)]
    [InlineData("v1.0.2", UpdateProblem.NotNewer)]
    [InlineData("no digest", UpdateProblem.NoCheckedSetup)]
    [InlineData("other digest", UpdateProblem.Mismatch)]
    [InlineData("longer file", UpdateProblem.Mismatch)]
    [InlineData("https://github.com/SomeoneElse/OpenNetLimit/releases/download/v1.2.0/", UpdateProblem.OtherAddress)]
    [InlineData("http://127.0.0.1:8080/", UpdateProblem.OtherAddress)]
    [InlineData("to https://example.invalid/setup.exe", UpdateProblem.OtherAddress)]
    [InlineData("to http://release-assets.githubusercontent.com/setup.exe", UpdateProblem.OtherAddress)]
    public async Task AnythingElse_IsRefusedAndNothingIsLeft(string answer, UpdateProblem problem)
    {
        switch (answer)
        {
            case ['v', ..]: _github.Tag = answer; break;
            case "no digest": _github.Digest = null; break;
            case "other digest": _github.Digest = "sha256:" + new string('0', 64); break;
            case "longer file": _github.Size = Setup.Length - 1; break;
            case ['t', 'o', ' ', .. var address]: _github.SentTo = address; break;
            default: _github.FileAddress = answer + Name; break;
        }
        using var installer = Installer();

        var refused = await Assert.ThrowsAsync<UpdateRefusedException>(() => installer.DownloadAsync(Running, null, TestContext.Current.CancellationToken));

        Assert.Equal(problem, refused.Problem);
        Assert.Empty(Downloads);
        Assert.All(_github.Asked, asked => Assert.Contains(asked, new[] { UpdateChecker.LatestReleaseApi, Address, Storage }));
    }

    [Fact]
    public async Task TurnedOffByPolicy_NothingIsAsked()
    {
        using var installer = Installer(disabledByPolicy: true);

        var refused = await Assert.ThrowsAsync<UpdateRefusedException>(() => installer.DownloadAsync(Running, null, TestContext.Current.CancellationToken));

        Assert.Equal(UpdateProblem.TurnedOff, refused.Problem);
        Assert.Equal(1, await Onl(installer, "install"));
        Assert.Empty(_github.Asked);
    }

    [Fact]
    public async Task TheUpdateButton_SaysHowItWent()
    {
        using var installer = Installer();
        Task<Notice> Press(Action<ProcessStartInfo> start) =>
            new UpdateInstall(installer, start).RunAsync(Running, new Progress<int>(), TestContext.Current.CancellationToken);

        Assert.Equal(new Notice(LocalizationManager.Format("Update_Started", "1.2.0")), await Press(_started.Add));
        Assert.Equal(new Notice(LocalizationManager.Text("Update_NotStarted")), await Press(_ => throw new Win32Exception(1223)));
        Assert.Empty(Downloads);
        _github.Digest = "sha256:" + new string('0', 64);
        Assert.Equal(new Notice(LocalizationManager.Text("Update_Mismatch"), IsError: true), await Press(_started.Add));
        Assert.Single(_started);
    }

    [Fact]
    public async Task Onl_DownloadsOnlyWhenAskedToInstall()
    {
        using var installer = Installer();

        Assert.Equal(0, await Onl(installer));
        Assert.Equal([UpdateChecker.LatestReleaseApi], _github.Asked);
        Assert.Empty(_started);

        Assert.Equal(0, await Onl(installer, "install"));
        Assert.Single(_started);
    }

    private Task<int> Onl(UpdateInstaller installer, params string[] args) =>
        UpdateCommand.RunAsync(args, Running, installer, _started.Add, TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken);

    /// <summary>Answers like GitHub does: the release, then a redirect to where the file is, then the file.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public string Tag { get; set; } = "v1.2.0";
        public string? Digest { get; set; } = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Setup));
        public long Size { get; set; } = Setup.Length;
        public string FileAddress { get; set; } = Address;
        public string SentTo { get; set; } = Storage;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.AbsoluteUri;
            Asked.Add(address);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (address == UpdateChecker.LatestReleaseApi)
            {
                var digest = Digest is null ? "null" : $"\"{Digest}\"";
                response.Content = new StringContent($$"""
                    {"tag_name":"{{Tag}}","assets":[
                        {"name":"{{Name}}.sha256","size":105,"digest":{{digest}},"browser_download_url":"{{FileAddress}}.sha256"},
                        {"name":"{{Name}}","size":{{Size}},"digest":{{digest}},"browser_download_url":"{{FileAddress}}"}]}
                    """);
            }
            else if (address == Address)
            {
                response.StatusCode = HttpStatusCode.Found;
                response.Headers.Location = new Uri(SentTo);
            }
            else
            {
                response.Content = new ByteArrayContent(Setup);
            }
            return Task.FromResult(response);
        }
    }
}
