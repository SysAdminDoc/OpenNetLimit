[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    # Optional folder holding signed ARM64 WinDivert.dll and WinDivertARM64.sys when packaging win-arm64.
    [string]$WinDivertArm64Dir = '',
    # Leaves out the installer, for a PC without Inno Setup. Releases include it.
    [switch]$SkipSetup,
    # A new or empty folder to build in, in place of the repository's artifacts folder.
    [string]$OutputDir = '',
    # Publishes the build as GitHub release v<version>: a draft with the setup, the ZIP and their
    # .sha256 files, published once they're all on it. The tag must be on origin and point at HEAD.
    [switch]$Publish,
    # The release notes for -Publish.
    [string]$NotesFile = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts'))
$expectedPrefix = $repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar

if ($OutputDir) {
    # Nothing of someone else's gets cleaned away here.
    $artifactRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
    if (Test-Path -LiteralPath (Join-Path $artifactRoot '*')) { throw "The output folder isn't empty: $artifactRoot" }
}
elseif (-not $artifactRoot.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean an artifact path outside the repository: $artifactRoot"
}

[xml]$buildProperties = Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'Directory.Build.props')
$version = [string]$buildProperties.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'Directory.Build.props does not contain a project version.'
}

# Checked before anything is built, so a release that can't go out fails in seconds.
$publishScript = Join-Path $PSScriptRoot 'publish-release.ps1'
if ($Publish) {
    if ($SkipSetup) { throw 'A release includes the installer, so -Publish and -SkipSetup go apart.' }
    if (-not $NotesFile) { throw '-Publish needs -NotesFile with the release notes.' }
    & $publishScript -Version $version -NotesFile $NotesFile -CheckOnly
}

# The first compiler in the list that's new enough. Inno Setup 7.1.1 fixed two flaws in the setups
# that older ones build.
function Find-InnoSetup([string[]] $Candidates) {
    $minimum = [version] '7.1.1'
    $older = @()
    foreach ($path in $Candidates) {
        # The program's own version number is 0.0.0.0, so it gets a script with nothing in it to
        # compile and prints which version it is.
        $version = "[Setup]`nAppName=x`nAppVersion=1`nDefaultDirName=x" | & $path '/O-' '-' | Select-String -Pattern 'Inno Setup (\d+\.\d+\.\d+)' | Select-Object -First 1
        if ($version) { $version = $version.Matches[0].Groups[1].Value }
        if ($version -and [version] $version -ge $minimum) { return $path }
        $older += "$path is $(if ($version) { $version } else { 'something else' })"
    }
    $found = if ($older) { 'is too old: ' + ($older -join ', ') } else { "wasn't found" }
    throw "Inno Setup $found. Install Inno Setup $minimum or newer, or pass -SkipSetup to build only the ZIP."
}

# Adds one program's publish to the package folder, where all three run on one copy of .NET. The app
# goes in first, since its .NET has the desktop parts. Of two different copies of a file the newer one
# stays, by the assembly's version and then the file's, which is how .NET picks one as well. Without
# the desktop parts, .NET has a WindowsBase.dll that only stands in for the real one, for example.
function Add-Publish([string] $From, [string] $To) {
    function Get-FileVersion([string] $Path) {
        $assembly = [version] '0.0.0.0'
        try { $assembly = [Reflection.AssemblyName]::GetAssemblyName($Path).Version } catch { $null = $_ } # Not a .NET file.
        $file = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
        $assembly
        [version]::new($file.FileMajorPart, $file.FileMinorPart, $file.FileBuildPart, $file.FilePrivatePart)
    }
    $root = (Get-Item -LiteralPath $From).FullName.TrimEnd('\')
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File) {
        $name = $file.FullName.Substring($root.Length + 1)
        $target = Join-Path $To $name
        if (Test-Path -LiteralPath $target) {
            if ((Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) { continue }
            $there = @(Get-FileVersion $target)
            $new = @(Get-FileVersion $file.FullName)
            if ("$there$new" -notmatch '[1-9]') { throw "Two of the programs come with a different $name, and neither says which is newer." }
            if ($new[0] -lt $there[0] -or ($new[0] -eq $there[0] -and $new[1] -le $there[1])) { continue }
        }
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    }
}

# Found before anything is built, so a missing compiler fails in seconds, not after the publishes.
$isccPath = $null
if (-not $SkipSetup) {
    $isccPath = Find-InnoSetup (@(
        (Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) })
}

if (Test-Path -LiteralPath $artifactRoot) {
    Remove-Item -LiteralPath $artifactRoot -Recurse -Force
}

$stagingRoot = Join-Path $artifactRoot 'staging'
$packageName = "OpenNetLimit-v$version-$Runtime"
$packageRoot = Join-Path $artifactRoot $packageName
$serviceRoot = Join-Path $stagingRoot 'service'

New-Item -ItemType Directory -Path $stagingRoot, $packageRoot, $serviceRoot -Force | Out-Null

$targetPlatform = if ($Runtime -eq 'win-arm64') { 'ARM64' } else { 'x64' }

dotnet publish (Join-Path $repoRoot 'src\OpenNetLimit.UI\OpenNetLimit.UI.csproj') `
    -c Release -r $Runtime -p:Platform=$targetPlatform --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o (Join-Path $stagingRoot 'ui')
if ($LASTEXITCODE -ne 0) { throw 'The UI publish failed.' }

dotnet publish (Join-Path $repoRoot 'src\OpenNetLimit.CLI\OpenNetLimit.CLI.csproj') `
    -c Release -r $Runtime --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o (Join-Path $stagingRoot 'cli')
if ($LASTEXITCODE -ne 0) { throw 'The CLI publish failed.' }

dotnet publish (Join-Path $repoRoot 'src\OpenNetLimit.Service\OpenNetLimit.Service.csproj') `
    -c Release -r $Runtime -p:Platform=$targetPlatform --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $serviceRoot
if ($LASTEXITCODE -ne 0) { throw 'The service publish failed.' }

if ($Runtime -eq 'win-arm64') {
    if (-not [string]::IsNullOrWhiteSpace($WinDivertArm64Dir)) {
        foreach ($driverFile in @('WinDivert.dll', 'WinDivertARM64.sys')) {
            $srcFile = Join-Path $WinDivertArm64Dir $driverFile
            if (-not (Test-Path -LiteralPath $srcFile -PathType Leaf)) {
                throw "Missing ARM64 WinDivert binary: $srcFile"
            }
            Copy-Item -LiteralPath $srcFile -Destination $serviceRoot -Force
        }
    } elseif (-not (Test-Path -LiteralPath (Join-Path $serviceRoot 'WinDivert.dll') -PathType Leaf)) {
        Write-Warning 'Packaging win-arm64 without ARM64 WinDivert binaries. Pass -WinDivertArm64Dir once a signed ARM64 WinDivertARM64.sys/WinDivert.dll release is available.'
    }
}

Add-Publish (Join-Path $stagingRoot 'ui') $packageRoot
Add-Publish (Join-Path $stagingRoot 'cli') $packageRoot
Add-Publish $serviceRoot $packageRoot
# What Install-Service.ps1 copies out of the package.
Get-ChildItem -LiteralPath $serviceRoot -Recurse -File | ForEach-Object { $_.FullName.Substring($serviceRoot.Length + 1) } |
    Set-Content -LiteralPath (Join-Path $packageRoot 'service-files.txt') -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts\Install-Service.ps1') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts\Uninstall-Service.ps1') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt') -Destination $packageRoot
# The licenses that file points to. A package that carries its own gives it at the version this build
# shipped, so the text can't fall behind the code. The rest are kept in the repository.
$licenseRoot = Join-Path $packageRoot 'licenses'
Copy-Item -LiteralPath (Join-Path $repoRoot 'licenses') -Destination $licenseRoot -Recurse
$packageCache = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$shipped = (Get-Content -Raw -LiteralPath (Join-Path $stagingRoot 'ui\OpenNetLimit.UI.deps.json')) +
    (Get-Content -Raw -LiteralPath (Join-Path $serviceRoot 'OpenNetLimit.Service.deps.json'))
foreach ($license in @(
        @('SkiaSharp', 'LICENSE.txt', 'SkiaSharp.txt'),
        @('SkiaSharp.NativeAssets.Win32', 'THIRD-PARTY-NOTICES.txt', 'SkiaSharp-third-party.txt'),
        @('HarfBuzzSharp', 'LICENSE.txt', 'HarfBuzzSharp.txt'),
        @('SourceGear.sqlite3', 'LICENSE.txt', 'SQLite.txt'),
        @('Native.WinDivert', 'LICENSE', 'WinDivert.txt'),
        @("runtimepack.Microsoft.NETCore.App.Runtime.$Runtime", 'LICENSE.TXT', 'dotnet.txt'),
        @("runtimepack.Microsoft.NETCore.App.Runtime.$Runtime", 'THIRD-PARTY-NOTICES.TXT', 'dotnet-third-party.txt'),
        @("runtimepack.Microsoft.WindowsDesktop.App.Runtime.$Runtime", 'LICENSE', 'dotnet-desktop.txt'))) {
    if ($shipped -notmatch ('"' + [regex]::Escape($license[0]) + '/([^"]+)"')) {
        throw "$($license[0]) isn't in this build any more. Bring THIRD-PARTY-NOTICES.txt and this list in line with what ships."
    }
    $source = Join-Path $packageCache ((($license[0] -replace '^runtimepack\.', '') + '\' + $Matches[1]).ToLowerInvariant() + '\' + $license[1])
    Copy-Item -LiteralPath $source -Destination (Join-Path $licenseRoot $license[2])
}
Copy-Item -LiteralPath (Join-Path $repoRoot 'docs') -Destination (Join-Path $packageRoot 'docs') -Recurse

function Write-Checksum([string]$path) {
    $fileHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash
    [IO.File]::WriteAllText("$path.sha256", "$fileHash  $([IO.Path]::GetFileName($path))`r`n")
    Write-Host "$path"
    Write-Host "SHA-256: $fileHash"
}

if ($isccPath) {
    & $isccPath /Q "/DAppVersion=$version" "/DSourceDir=$packageRoot" "/DOutputDir=$artifactRoot" "/DRuntime=$Runtime" `
        (Join-Path $repoRoot 'installer\OpenNetLimit.iss')
    if ($LASTEXITCODE -ne 0) { throw 'The installer build failed.' }
}

$zipPath = Join-Path $artifactRoot "$packageName.zip"
Compress-Archive -LiteralPath $packageRoot -DestinationPath $zipPath -CompressionLevel Optimal

Remove-Item -LiteralPath $stagingRoot -Recurse -Force

Write-Checksum $zipPath
if ($isccPath) { Write-Checksum (Join-Path $artifactRoot "OpenNetLimit-v$version-setup-$Runtime.exe") }

if ($Publish) {
    $setupPath = Join-Path $artifactRoot "OpenNetLimit-v$version-setup-$Runtime.exe"
    & $publishScript -Version $version -NotesFile $NotesFile -Assets @($setupPath, "$setupPath.sha256", $zipPath, "$zipPath.sha256")
}
