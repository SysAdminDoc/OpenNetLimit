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

# The file a service named OpenNetLimit runs, when it belongs to another program: one that calls itself
# something else, or has no version resource at all. Every OpenNetLimit.Service.exe so far calls itself
# OpenNetLimit.Service. Nothing when the service is OpenNetLimit's, or its file is gone.
function Get-ForeignProgram([string] $PathName) {
    $file = if ($PathName -match '^\s*"([^"]+)"' -or $PathName -match '^\s*(.+?\.exe)') { $Matches[1] } else { $PathName.Trim() }
    if (-not $file -or -not (Test-Path -LiteralPath $file -PathType Leaf)) { return '' }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($file).ProductName -in 'OpenNetLimit.Service', 'OpenNetLimit') { return '' }
    return $file
}

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -eq $existing) {
    Write-Host 'OpenNetLimit is not installed.'
    exit 0
}

$foreign = Get-ForeignProgram (Get-CimInstance -ClassName Win32_Service -Filter "Name='$serviceName'").PathName
if ($foreign) {
    Write-Error "Nothing was removed. The $serviceName service on this PC runs $foreign, which is another program."
    exit 1
}

if ($existing.Status -ne 'Stopped') {
    Stop-Service -Name $serviceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
}

# Where Install-Service.ps1 put the service, and where an earlier version ran it from.
$serviceFolder = Join-Path $env:ProgramFiles 'OpenNetLimit Service'
$folders = @($serviceFolder)
$program = (Get-CimInstance -ClassName Win32_Service -Filter "Name='$serviceName'").PathName
if ($program -match '^\s*"([^"]+)"' -or $program -match '^\s*(.+?\.exe)') { $folders += Split-Path -Parent $Matches[1] }
Stop-DriverFrom $folders

& sc.exe delete $serviceName | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Could not remove the $serviceName service. sc.exe returned $LASTEXITCODE."
}

# The service reserved the REST API's address for itself.
& netsh.exe http delete urlacl url=http://127.0.0.1:47719/ | Out-Null

# The driver can hold its file for a moment longer.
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

Write-Host 'OpenNetLimit was removed.'
$dataFolder = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) $serviceName
if (Test-Path -LiteralPath $dataFolder) {
    Write-Host "Your rules and traffic history are still in $dataFolder. To delete them too, run .\onl.exe data remove."
}
