[CmdletBinding()]
param(
    # The released version, like 1.3.1. Defaults to the one in Directory.Build.props.
    [string]$Version = '',
    # A setup to describe in place of the published one, with the address it will be downloaded from.
    [string]$SetupFile = '',
    [string]$InstallerUrl = '',
    # Where the manifests go. Defaults to artifacts\winget, in the folder layout winget-pkgs uses.
    [string]$OutputDir = '',
    # The manifest schema. The newest one `winget validate` accepts.
    [string]$ManifestVersion = '1.12.0'
)

# Writes the winget manifests (version, installer and en-US locale) for a release. winget passes
# Inno Setup's silent switches itself, and runs installs as a standard user, so the elevation the
# setup needs is declared. By default it reads the setup's address and SHA-256 from the GitHub
# release. Check the manifests with `winget validate --manifest <folder>`; submitting them to
# winget-pkgs is done by hand.

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$identifier = 'SysAdminDoc.OpenNetLimit'
$repoUrl = 'https://github.com/SysAdminDoc/OpenNetLimit'

if (-not $Version) {
    [xml]$buildProperties = Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'Directory.Build.props')
    $Version = [string]$buildProperties.Project.PropertyGroup.Version
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "The version should look like 1.3.1, not '$Version'." }
$tag = "v$Version"
$setupName = "OpenNetLimit-$tag-setup-win-x64.exe"
$releaseDate = $null

if ($SetupFile) {
    if (-not $InstallerUrl) { throw '-SetupFile needs -InstallerUrl, the address the setup will be downloaded from.' }
    $sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $SetupFile).Hash
}
else {
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/SysAdminDoc/OpenNetLimit/releases/tags/$tag" `
        -Headers @{ 'User-Agent' = 'onl-winget-manifest'; 'Accept' = 'application/vnd.github+json' }
    $asset = @($release.assets | Where-Object { $_.name -eq $setupName })
    if ($asset.Count -ne 1) { throw "Release $tag has no asset named $setupName." }
    if ([string]$asset[0].digest -notmatch '^sha256:([0-9a-fA-F]{64})$') {
        throw "GitHub gives no SHA-256 for $setupName. Download it and pass -SetupFile and -InstallerUrl."
    }
    $sha256 = $Matches[1].ToUpperInvariant()
    $InstallerUrl = [string]$asset[0].browser_download_url
    if ($release.published_at) { $releaseDate = ([datetime]$release.published_at).ToUniversalTime().ToString('yyyy-MM-dd') }
}

if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot 'artifacts\winget' }
$folder = Join-Path $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir) "manifests\s\SysAdminDoc\OpenNetLimit\$Version"
New-Item -ItemType Directory -Path $folder -Force | Out-Null

$copyright = (Get-Content -LiteralPath (Join-Path $repoRoot 'LICENSE') | Where-Object { $_ -like 'Copyright*' } | Select-Object -First 1)

function Write-Manifest([string] $Kind, [string] $Name, [string[]] $Lines) {
    $text = @("# yaml-language-server: `$schema=https://aka.ms/winget-manifest.$Kind.$ManifestVersion.schema.json", '',
        "PackageIdentifier: $identifier", "PackageVersion: $Version") + $Lines +
        @("ManifestType: $Kind", "ManifestVersion: $ManifestVersion", '')
    $path = Join-Path $folder $Name
    [IO.File]::WriteAllText($path, ($text -join "`n"), [Text.UTF8Encoding]::new($false))
    Write-Host $path
}

Write-Manifest 'version' "$identifier.yaml" @('DefaultLocale: en-US')

Write-Manifest 'installer' "$identifier.installer.yaml" (@(
        'InstallerType: inno',
        'Scope: machine',
        'ElevationRequirement: elevationRequired',
        'UpgradeBehavior: install',
        # Inno Setup names the uninstall entry after the setup's AppId.
        "ProductCode: '{235DC51D-963E-435F-87F1-CAC0D50B3534}_is1'",
        'Commands:',
        '- onl') +
    @(if ($releaseDate) { "ReleaseDate: $releaseDate" }) +
    @('Installers:',
        '- Architecture: x64',
        "  InstallerUrl: $InstallerUrl",
        "  InstallerSha256: $sha256"))

Write-Manifest 'defaultLocale' "$identifier.locale.en-US.yaml" @(
    'PackageLocale: en-US',
    'Publisher: SysAdminDoc',
    'PublisherUrl: https://github.com/SysAdminDoc',
    "PublisherSupportUrl: $repoUrl/issues",
    'PackageName: OpenNetLimit',
    "PackageUrl: $repoUrl",
    'License: MIT',
    "LicenseUrl: $repoUrl/blob/main/LICENSE",
    "Copyright: $copyright",
    'ShortDescription: See which apps use your connection. Set the limits that matter.',
    'Description: OpenNetLimit shows how much bandwidth each Windows app is using and lets you cap or block any of them. It runs locally, keeps traffic history in SQLite and enforces limits through WinDivert.',
    'Tags:',
    '- bandwidth',
    '- bandwidth-limiter',
    '- network',
    '- network-monitor',
    '- traffic-shaping',
    '- windivert',
    "ReleaseNotesUrl: $repoUrl/releases/tag/$tag")
