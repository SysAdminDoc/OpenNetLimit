[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$serviceName = 'OpenNetLimit'
$source = Join-Path $PSScriptRoot 'service'
# The service runs as SYSTEM, so its files go where only administrators can change them. In a
# folder like C:\Tools any user could swap the program for one of their own.
$serviceFolder = Join-Path $env:ProgramFiles 'OpenNetLimit Service'
$serviceExecutable = Join-Path $serviceFolder 'OpenNetLimit.Service.exe'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
$isAdministrator = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdministrator) {
    Write-Error 'Open an Administrator PowerShell window, then run this script again.'
    exit 1
}

if (-not (Test-Path -LiteralPath (Join-Path $source 'OpenNetLimit.Service.exe') -PathType Leaf)) {
    Write-Error "Service executable not found in $source"
    exit 1
}

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -ne $existing -and $existing.Status -ne 'Stopped') {
    Stop-Service -Name $serviceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
}
# The driver keeps its own file open until it unloads. It says so when it isn't there, which is fine.
& sc.exe stop WinDivert | Out-Null

# The folder is replaced, so nothing from an older version stays behind.
for ($try = 1; Test-Path -LiteralPath $serviceFolder; $try++) {
    try {
        Remove-Item -LiteralPath $serviceFolder -Recurse -Force
    }
    catch {
        if ($try -ge 10) { throw }
        Start-Sleep -Seconds 1
    }
}
Copy-Item -LiteralPath $source -Destination $serviceFolder -Recurse

if ($null -eq $existing) {
    New-Service `
        -Name $serviceName `
        -BinaryPathName ('"{0}"' -f $serviceExecutable) `
        -DisplayName 'OpenNetLimit' `
        -Description 'Per-application bandwidth control and traffic monitoring.' `
        -StartupType Automatic | Out-Null
}
else {
    # Not sc.exe: Windows PowerShell drops the quotes around the path on the way to it, and
    # Windows then tries C:\Program.exe before a service under C:\Program Files.
    $change = Get-CimInstance -ClassName Win32_Service -Filter "Name='$serviceName'" |
        Invoke-CimMethod -MethodName Change -Arguments @{
            PathName  = '"{0}"' -f $serviceExecutable
            StartMode = 'Automatic'
        }
    if ($change.ReturnValue -ne 0) {
        throw "Could not update the $serviceName service. Windows returned $($change.ReturnValue)."
    }
}

& sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null

Start-Service -Name $serviceName
(Get-Service -Name $serviceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
Write-Host 'OpenNetLimit is installed and running.'
