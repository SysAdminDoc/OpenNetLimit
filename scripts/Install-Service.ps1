[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$serviceName = 'OpenNetLimit'
$source = $PSScriptRoot
# The app, onl and the service share this folder. These are the files the service needs.
$fileList = Join-Path $source 'service-files.txt'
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

foreach ($needed in $fileList, (Join-Path $source 'OpenNetLimit.Service.exe')) {
    if (-not (Test-Path -LiteralPath $needed -PathType Leaf)) {
        Write-Error "$needed is missing. Unpack the whole ZIP, then run the script from there."
        exit 1
    }
}

# Who else can change this folder or something in it, or swap it from a folder above, besides
# administrators and SYSTEM. Nothing when nobody can. An owner can always give themselves the rights,
# so owners count as well.
# $Administrator is the account running this script, which is one even where a folder names it alone.
function Get-OtherWriter([string] $Folder, [string] $Administrator) {
    $trusted = @(
        'S-1-5-18'
        'S-1-5-32-544'
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' # TrustedInstaller
        $Administrator
    )
    # Writing, appending, both kinds of attributes, deleting, changing the rights, taking ownership,
    # and the generic rights that include any of those.
    $anyWrite = 0x500D0156
    $sids = [Security.Principal.SecurityIdentifier]
    $rights = [ordered] @{}
    foreach ($item in @(Get-Item -LiteralPath $Folder -Force) + @(Get-ChildItem -LiteralPath $Folder -Recurse -Force)) {
        $rights[$item.FullName] = $anyWrite
    }
    # In the folders above, deleting what's in them, deleting, changing the rights, taking ownership,
    # and the generic right with all of those. Everyone can add folders to C:\ and to a data drive,
    # which replaces nothing, and nobody can delete or rename a drive's own folder.
    for ($above = [IO.Path]::GetDirectoryName($Folder); $above; $above = [IO.Path]::GetDirectoryName($above)) {
        $rights[$above] = if ([IO.Path]::GetDirectoryName($above)) { 0x100D0040 } else { 0x100C0040 }
    }
    foreach ($path in $rights.Keys) {
        $security = Get-Acl -LiteralPath $path
        $writers = @($security.GetOwner($sids))
        # CREATOR OWNER and OWNER RIGHTS (S-1-3-0 and S-1-3-4) stand for an owner. What a folder above
        # only hands down is in the rights of the folders it went to.
        $writers += $security.GetAccessRules($true, $true, $sids) |
            Where-Object { $_.AccessControlType -eq 'Allow' -and ([int] $_.FileSystemRights -band $rights[$path]) -and $_.IdentityReference.Value -notin 'S-1-3-0', 'S-1-3-4' } |
            Where-Object { $rights[$path] -eq $anyWrite -or $_.PropagationFlags -notmatch 'InheritOnly' } |
            ForEach-Object { $_.IdentityReference }
        foreach ($sid in $writers) {
            if ($trusted -contains $sid.Value) { continue }
            $name = $sid.Value
            try { $name = $sid.Translate([Security.Principal.NTAccount]).Value } catch { $null = $_ } # An account that's gone has no name.
            return "$name can change $path"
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

$foreign = Get-ForeignProgram (Get-CimInstance -ClassName Win32_Service -Filter "Name='$serviceName'").PathName
if ($foreign) {
    Write-Error ("Nothing was installed. The $serviceName service on this PC runs $foreign, which is another program. " +
        "Uninstall that program first, then run this script again.")
    exit 1
}

# The new service would start with files that someone else could have swapped before they were copied.
$writer = Get-OtherWriter $source $identity.User.Value
if ($writer) {
    Write-Error ("Nothing was installed. $writer, and the service runs with full control of this PC. " +
        "Unpack the ZIP again into a folder only administrators can change, like $env:ProgramFiles, then run the script from there: " +
        "Expand-Archive <the ZIP> '$env:ProgramFiles'")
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
foreach ($file in Get-Content -LiteralPath $fileList -Encoding UTF8) {
    $target = Join-Path $newFolder $file
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination $target
}
$writer = Get-OtherWriter $newFolder $identity.User.Value
if ($writer) {
    Remove-Item -LiteralPath $newFolder -Recurse -Force
    Write-Error ("Nothing was installed. $writer, and the service would run from there with full control of this PC. " +
        "Take that right away in the Security tab of that folder's properties, then run this script again.")
    exit 1
}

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
