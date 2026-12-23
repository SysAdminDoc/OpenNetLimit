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

# Every WinDivert program shares one driver, and Windows runs it from the files of whichever started
# it. It's only stopped when its file is in a folder that's about to go. Another program's would
# refuse every new start, OpenNetLimit's too, until that program closes.
function Stop-DriverFrom([string[]] $Folders) {
    $driver = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\WinDivert' -ErrorAction SilentlyContinue
    if ($null -eq $driver -or [string]::IsNullOrEmpty($driver.ImagePath)) { return }
    foreach ($folder in $Folders) {
        if ($driver.ImagePath.IndexOf($folder.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            & sc.exe stop WinDivert | Out-Null
            return
        }
    }
}

# Something can hold a file for a moment longer, the driver or a virus scanner for one.
function Move-Folder([string] $From, [string] $To) {
    for ($try = 1; ; $try++) {
        try {
            Move-Item -LiteralPath $From -Destination $To
            return
        }
        catch {
            if ($try -ge 10) { throw }
            Start-Sleep -Seconds 1
        }
    }
}

# The new files are all in place before the old ones go, so a copy that fails leaves the service
# that's there running.
$newFolder = "$serviceFolder.new"
$oldFolder = "$serviceFolder.old"
foreach ($leftover in $newFolder, $oldFolder) {
    if (Test-Path -LiteralPath $leftover) { Remove-Item -LiteralPath $leftover -Recurse -Force }
}
Copy-Item -LiteralPath $source -Destination $newFolder -Recurse

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
$wasRunning = $null -ne $existing -and $existing.Status -ne 'Stopped'
if ($wasRunning) {
    Stop-Service -Name $serviceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
}
# An earlier version ran from wherever its ZIP was unpacked, and so does its driver.
$folders = @($serviceFolder)
$program = (Get-CimInstance -ClassName Win32_Service -Filter "Name='$serviceName'").PathName
if ($program -match '^\s*"([^"]+)"' -or $program -match '^\s*(.+?\.exe)') { $folders += Split-Path -Parent $Matches[1] }
Stop-DriverFrom $folders

# The folder is replaced, so nothing from an older version stays behind.
try {
    if (Test-Path -LiteralPath $serviceFolder) { Move-Folder $serviceFolder $oldFolder }
    Move-Folder $newFolder $serviceFolder
}
catch {
    # Back to how it was.
    if (-not (Test-Path -LiteralPath $serviceFolder) -and (Test-Path -LiteralPath $oldFolder)) {
        Move-Item -LiteralPath $oldFolder -Destination $serviceFolder -ErrorAction SilentlyContinue
    }
    if ($wasRunning) { Start-Service -Name $serviceName -ErrorAction SilentlyContinue }
    throw
}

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
if (Test-Path -LiteralPath $oldFolder) {
    try { Remove-Item -LiteralPath $oldFolder -Recurse -Force }
    catch { Write-Warning "Couldn't delete the earlier version in $oldFolder. Restart Windows, then delete it." }
}
Write-Host 'OpenNetLimit is installed and running.'
