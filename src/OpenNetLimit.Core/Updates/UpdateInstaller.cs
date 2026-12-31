using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OpenNetLimit.Core.Updates;

/// <summary>Why an update was refused.</summary>
public enum UpdateProblem
{
    TurnedOff,
    NotNewer,
    NoCheckedSetup,
    OtherAddress,
    Mismatch
}

/// <summary>An update that was refused. The message is what <c>onl</c> prints.</summary>
/// <param name="found">The version or address it's about, if there is one.</param>
public sealed class UpdateRefusedException(UpdateProblem problem, string message, string found = "") : Exception(message)
{
    public UpdateProblem Problem { get; } = problem;
    public string Found { get; } = found;
}

/// <summary>
/// Downloads the setup of the latest release, once somebody asked for it, and checks it against the
/// SHA-256 GitHub worked out when the file was uploaded. That shows the file is the one GitHub holds,
/// not who built it. Nobody gets to pass in an address or a version: both come from GitHub's answer,
/// the address has to be this repository's, and the version has to be newer.
/// </summary>
public sealed class UpdateInstaller : IDisposable
{
    public const string DownloadAddress = "https://github.com/SysAdminDoc/OpenNetLimit/releases/download/";

    /// <summary>Where github.com sends a request for a release file on to.</summary>
    private static readonly string[] FileHosts = ["release-assets.githubusercontent.com", "objects.githubusercontent.com"];

    private const int MaxRedirects = 3;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static readonly string DownloadFolder = Path.Combine(Path.GetTempPath(), "OpenNetLimit-update");

    private readonly bool _disabledByPolicy;
    private readonly HttpClient _http;
    private readonly string _folder;

    /// <param name="handler">Must not follow redirects by itself.</param>
    public UpdateInstaller(bool disabledByPolicy, HttpMessageHandler? handler = null, string? folder = null)
    {
        _disabledByPolicy = disabledByPolicy;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false });
        _folder = folder ?? DownloadFolder;
    }

    /// <summary>What the setup of a version is called, the way installer\OpenNetLimit.iss names it.</summary>
    public static string SetupName(Version version) =>
        $"OpenNetLimit-v{version.ToString(3)}-setup-{(RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64")}.exe";

    /// <summary>Asks GitHub now, however long ago the last check was. Null when there's nothing newer.</summary>
    public async Task<UpdateInfo?> FindAsync(Version current, CancellationToken cancellationToken)
    {
        RequireTurnedOn();
        return UpdateChecker.Newer((await UpdateChecker.FetchLatestReleaseAsync(_http, cancellationToken)).TagName, current);
    }

    /// <summary>
    /// Downloads and checks the latest release's setup. Throws <see cref="UpdateRefusedException"/>
    /// for one that's not to be installed, and leaves no file behind then.
    /// </summary>
    /// <param name="progress">Gets the percentage each time it changes.</param>
    public async Task<CheckedSetup> DownloadAsync(Version current, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        RequireTurnedOn();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(Patience);
        try
        {
            var release = await UpdateChecker.FetchLatestReleaseAsync(_http, patience.Token);
            if (UpdateChecker.Newer(release.TagName, current) is not { Version: var version })
                throw new UpdateRefusedException(UpdateProblem.NotNewer,
                    $"GitHub's latest release is {release.TagName}, which isn't newer than the {current.ToString(3)} you have.", release.TagName!);

            var name = SetupName(version);
            var file = release.Assets?.FirstOrDefault(asset => asset.Name == name);
            if (file is null || Sha256Of(file.Digest) is not { } expected)
                throw new UpdateRefusedException(UpdateProblem.NoCheckedSetup,
                    $"The release has no {name} with a SHA-256 to check it by.", name);
            var address = $"{DownloadAddress}v{version.ToString(3)}/{name}";
            if (file.BrowserDownloadUrl != address)
                throw OtherAddress(file.BrowserDownloadUrl);

            RemoveDownloads(_folder);
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, Path.GetRandomFileName())).FullName, name);
            FileStream? held = null;
            try
            {
                await SaveAsync(new Uri(address), path, file.Size, progress, patience);
                // Checked through the handle that keeps everyone from changing it until setup runs.
                held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(held, cancellationToken));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw Mismatch();
                return new CheckedSetup(path, version, actual, held, _folder);
            }
            catch
            {
                held?.Dispose();
                RemoveDownloads(_folder);
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"GitHub didn't answer for {Patience.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// Deletes what an earlier update downloaded. One that's still running stays, and goes the next time.
    /// </summary>
    public static void RemoveDownloads(string? folder = null)
    {
        folder ??= DownloadFolder;
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"An earlier update's download couldn't be deleted: {ex.Message}");
        }
    }

    public void Dispose() => _http.Dispose();

    private void RequireTurnedOn()
    {
        if (_disabledByPolicy)
            throw new UpdateRefusedException(UpdateProblem.TurnedOff, $"Updates are turned off on this PC by {UpdateChecker.DisableVariable}.");
    }

    /// <summary>The checksum in "sha256:...", or null for anything else.</summary>
    private static string? Sha256Of(string? digest) =>
        digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest[7..].All(char.IsAsciiHexDigit)
            ? digest[7..] : null;

    private async Task SaveAsync(Uri address, string path, long size, IProgress<int>? progress, CancellationTokenSource patience)
    {
        using var response = await OpenAsync(address, patience.Token);
        await using var body = await response.Content.ReadAsStreamAsync(patience.Token);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        long done = 0;
        var percent = -1;
        while (await body.ReadAsync(buffer, patience.Token) is > 0 and var read)
        {
            patience.CancelAfter(Patience);
            done += read;
            // More than GitHub said there is can't match either, and could fill the drive first.
            if (done > size)
                throw Mismatch();
            await file.WriteAsync(buffer.AsMemory(0, read), patience.Token);
            if (percent != (percent = (int)(done * 100 / size)))
                progress?.Report(percent);
        }
        patience.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    /// <summary>Follows GitHub to where it keeps the file, and nowhere else.</summary>
    private async Task<HttpResponseMessage> OpenAsync(Uri address, CancellationToken cancellationToken)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.Add(UpdateChecker.UserAgent);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode)
                return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) || response.Headers.Location is not { } next)
                    throw new HttpRequestException($"GitHub answered {(int)response.StatusCode}.", null, response.StatusCode);
                address = new Uri(address, next);
                if (redirects == MaxRedirects || address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort
                    || address.UserInfo.Length > 0 || !FileHosts.Contains(address.Host))
                    throw OtherAddress(address.GetLeftPart(UriPartial.Path));
            }
        }
    }

    private static UpdateRefusedException OtherAddress(string? address) => new(UpdateProblem.OtherAddress,
        $"GitHub pointed at '{address}', which is outside this project's releases.", address ?? "");

    private static UpdateRefusedException Mismatch() => new(UpdateProblem.Mismatch,
        "The download's SHA-256 isn't the one GitHub has for it. It was deleted.");
}

/// <summary>
/// A downloaded setup whose SHA-256 was the one GitHub has. Until this is disposed nobody can change
/// or replace the file. Disposing it deletes the file too, unless setup is running from it.
/// </summary>
public sealed class CheckedSetup : IDisposable
{
    private readonly string _path;
    private readonly FileStream _held;
    private readonly string _folder;
    private bool _started;

    internal CheckedSetup(string path, Version version, string sha256, FileStream held, string folder)
    {
        _path = path;
        Version = version;
        Sha256 = sha256;
        _held = held;
        _folder = folder;
    }

    public Version Version { get; }
    public string Sha256 { get; }

    /// <summary>
    /// Has <paramref name="start"/> run the setup as the user, and the setup asks Windows for
    /// administrator itself. One started already elevated can't run anything as the user, so the
    /// start-at-sign-in entry would go into the registry of the account it was elevated to, which
    /// with Administrator Protection on is a hidden one.
    /// </summary>
    public void Start(Action<ProcessStartInfo> start)
    {
        start(new ProcessStartInfo(_path) { UseShellExecute = true });
        _started = true;
    }

    public void Dispose()
    {
        _held.Dispose();
        if (!_started)
            UpdateInstaller.RemoveDownloads(_folder);
    }
}
