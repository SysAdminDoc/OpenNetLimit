[CmdletBinding()]
param(
    [ValidateSet('marketing', 'dialogs', 'all')]
    [string]$Suite = 'marketing',
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solution = Join-Path $repoRoot 'OpenNetLimit.sln'
$captureProject = Join-Path $repoRoot 'tools\OpenNetLimit.MarketingCapture\OpenNetLimit.MarketingCapture.csproj'
$heroProject = Join-Path $repoRoot 'tools\OpenNetLimit.MarketingHero\OpenNetLimit.MarketingHero.csproj'
$app = Join-Path $repoRoot 'src\OpenNetLimit.UI\bin\Release\net10.0-windows\OpenNetLimit.UI.exe'
$output = if ([string]::IsNullOrWhiteSpace($OutputDir)) { Join-Path $repoRoot 'assets\screenshots' } else { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir) }

dotnet build $solution -c Release
if ($LASTEXITCODE -ne 0) { throw 'The release build failed.' }

dotnet run --project $captureProject -c Release -p:Platform=x64 --no-build -- --app $app --output $output --suite $Suite
if ($LASTEXITCODE -ne 0) { throw 'The isolated screenshot capture failed.' }

# The social preview is drawn from the marketing screenshots, so it follows a new set of them.
if ([string]::IsNullOrWhiteSpace($OutputDir) -and $Suite -ne 'dialogs') {
    dotnet run --project $heroProject -c Release -- --repo $repoRoot --select 2
    if ($LASTEXITCODE -ne 0) { throw 'The social preview render failed.' }
}

Write-Host "Screenshots updated in $output"
