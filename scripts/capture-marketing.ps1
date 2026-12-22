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
$app = Join-Path $repoRoot 'src\OpenNetLimit.UI\bin\Release\net10.0-windows\OpenNetLimit.UI.exe'
$output = if ([string]::IsNullOrWhiteSpace($OutputDir)) { Join-Path $repoRoot 'assets\screenshots' } else { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir) }

dotnet build $solution -c Release
if ($LASTEXITCODE -ne 0) { throw 'The release build failed.' }

dotnet run --project $captureProject -c Release -p:Platform=x64 --no-build -- --app $app --output $output --suite $Suite
if ($LASTEXITCODE -ne 0) { throw 'The isolated screenshot capture failed.' }

Write-Host "Screenshots updated in $output"
