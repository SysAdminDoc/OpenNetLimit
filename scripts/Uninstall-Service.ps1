[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$serviceName = 'OpenNetLimit'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
$isAdministrator = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdministrator) {
    Write-Error 'Open an Administrator PowerShell window, then run this script again.'
    exit 1
}

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -eq $existing) {
    Write-Host 'OpenNetLimit is not installed.'
    exit 0
}

if ($existing.Status -ne 'Stopped') {
    Stop-Service -Name $serviceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
}

& sc.exe stop WinDivert | Out-Null

& sc.exe delete $serviceName | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Could not remove the $serviceName service. sc.exe returned $LASTEXITCODE."
}

# Where Install-Service.ps1 put the service. The driver can hold its file for a moment longer.
$serviceFolder = Join-Path $env:ProgramFiles 'OpenNetLimit Service'
for ($try = 1; Test-Path -LiteralPath $serviceFolder; $try++) {
    try {
        Remove-Item -LiteralPath $serviceFolder -Recurse -Force
    }
    catch {
        if ($try -ge 10) {
            Write-Warning "Couldn't delete $serviceFolder. Restart Windows, then delete it."
            break
        }
        Start-Sleep -Seconds 1
    }
}

$eventLogKey = "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$serviceName"
if (Test-Path -LiteralPath $eventLogKey) {
    Remove-Item -LiteralPath $eventLogKey -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host 'OpenNetLimit was removed. Rules and traffic history were kept.'
