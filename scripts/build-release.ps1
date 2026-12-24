[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    # Optional folder holding signed ARM64 WinDivert.dll and WinDivert64.sys when packaging win-arm64.
    [string]$WinDivertArm64Dir = '',
    # Leaves out the installer, for a PC without Inno Setup. Releases include it.
    [switch]$SkipSetup
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts'))
$expectedPrefix = $repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar

if (-not $artifactRoot.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean an artifact path outside the repository: $artifactRoot"
}

[xml]$buildProperties = Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'Directory.Build.props')
$version = [string]$buildProperties.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'Directory.Build.props does not contain a project version.'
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
$serviceRoot = Join-Path $packageRoot 'service'

New-Item -ItemType Directory -Path $stagingRoot, $packageRoot, $serviceRoot -Force | Out-Null

$targetPlatform = if ($Runtime -eq 'win-arm64') { 'ARM64' } else { 'x64' }

dotnet publish (Join-Path $repoRoot 'src\OpenNetLimit.UI\OpenNetLimit.UI.csproj') `
    -c Release -r $Runtime -p:Platform=$targetPlatform --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o (Join-Path $stagingRoot 'ui')
if ($LASTEXITCODE -ne 0) { throw 'The UI publish failed.' }

dotnet publish (Join-Path $repoRoot 'src\OpenNetLimit.CLI\OpenNetLimit.CLI.csproj') `
    -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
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
        foreach ($driverFile in @('WinDivert.dll', 'WinDivert64.sys')) {
            $srcFile = Join-Path $WinDivertArm64Dir $driverFile
            if (-not (Test-Path -LiteralPath $srcFile -PathType Leaf)) {
                throw "Missing ARM64 WinDivert binary: $srcFile"
            }
            Copy-Item -LiteralPath $srcFile -Destination $serviceRoot -Force
        }
    } elseif (-not (Test-Path -LiteralPath (Join-Path $serviceRoot 'WinDivert.dll') -PathType Leaf)) {
        Write-Warning 'Packaging win-arm64 without ARM64 WinDivert binaries. Pass -WinDivertArm64Dir once a signed ARM64 WinDivert.sys/WinDivert.dll release is available.'
    }
}

Copy-Item -LiteralPath (Join-Path $stagingRoot 'ui\OpenNetLimit.UI.exe') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $stagingRoot 'cli\onl.exe') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts\Install-Service.ps1') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts\Uninstall-Service.ps1') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt') -Destination $packageRoot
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
