#Requires -Version 5.1
<#
.SYNOPSIS
    pxd Update Fixer (CLI) - Windows Update problems explained in plain English, then fixed.

.DESCRIPTION
    The console edition of pxd Update Fixer. Nothing is installed and nothing is saved. Run it straight from the web:

        irm pxdtek.com/uf | iex

    (pxdtek.com serves the latest copy of
        https://raw.githubusercontent.com/pxdtek/pxdUpdateFixer/main/cli/pxdUpdateFixer.ps1)

    Diagnose (read only, no administrator rights needed): failed updates with their error codes explained, services
    and their start types, a waiting restart, free space, the size of the update caches, group policy (WSUS,
    deferrals, version holds), paused updates, metered connection, the last successful check and install, servicing
    errors, and (on request) the updates that are waiting.

    Fix (needs an administrator PowerShell; every step is shown and confirmed first): the standard Windows Update
    reset (stop the services, rename SoftwareDistribution and catroot2 to .old copies, clear the BITS queue, put
    service start types back to Windows' defaults, start the services again), deleting copies from earlier resets,
    DISM /RestoreHealth, SFC /scannow and Check for updates. pending.xml is never touched; no DLLs are re-registered.

    With parameters through the web:
        & ([scriptblock]::Create((irm pxdtek.com/uf))) -Diagnose
        & ([scriptblock]::Create((irm pxdtek.com/uf))) -Fix -Steps reset,dism -Yes      (administrator; e.g. as SYSTEM)

.PARAMETER Diagnose
    Non-interactive: print the diagnosis and return.
.PARAMETER Report
    Non-interactive: write the diagnosis as text to this file (not with PXD_INMEMORY=1).
.PARAMETER Pending
    With -Diagnose / -Report: also ask Windows Update which updates are waiting (can take up to 2 minutes).
.PARAMETER Fix
    Non-interactive fix with the steps in -Steps. Each step still asks first unless -Yes is given.
.PARAMETER Steps
    reset, deleteold, dism, sfc, scan (default: reset).
.PARAMETER Yes
    Answer yes to every step (for remote tools that run as SYSTEM with nobody to ask).
.PARAMETER Explain
    Explain one error code (0x80070002, 80070002 or -2147024894) and return.
#>
[CmdletBinding()]
param(
    [switch]$Diagnose,
    [string]$Report = '',
    [switch]$Pending,
    [switch]$Fix,
    [string[]]$Steps = @('reset'),
    [switch]$Yes,
    [string]$Explain = ''
)

$script:UfVersion = '1.0.0'
# In-memory mode (set by the pxd Toolkit console while it runs this script): nothing is saved. The renamed .old
# folders are the fix itself, so they are made either way.
$script:UfInMemory = $env:PXD_INMEMORY -eq '1'
$script:UfEof = $false

# Test hook: PXDUF_TEST_ROOT points at a fake tree (<root>\Windows, <root>\ProgramData) with a fake service layer
# (<root>\services.json). Services, DISM, SFC and UsoClient are then never touched for real; every call is written
# to <root>\journal.log. Event logs and policies are still read (read only) from this PC.
$script:UfTest = ''
if ($env:PXDUF_TEST_ROOT) { $script:UfTest = $env:PXDUF_TEST_ROOT.TrimEnd('\') }

# ======================================================================================
#  Helpers
# ======================================================================================

function Test-UfAdmin {
    try { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) } catch { $false }
}

function Get-UfSize($bytes) {
    if ($null -eq $bytes) { return '?' }
    $b = [double]$bytes
    if ($b -lt 1024) { return ('{0:0} B' -f $b) }
    $units = 'KB', 'MB', 'GB', 'TB'; $i = -1
    while ($b -ge 1024 -and $i -lt $units.Count - 1) { $b /= 1024; $i++ }
    if ($b -ge 100) { return ('{0:0} {1}' -f $b, $units[$i]) }
    ('{0:0.#} {1}' -f $b, $units[$i])
}

# An HRESULT as Windows shows it: -2147024894 -> 0x80070002.
# (0xFFFFFFFF is -1 in PowerShell, so the mask is spelled out as an Int64.)
$script:UfMask = [int64]4294967295
function Get-UfHex($hr) { '0x{0:X8}' -f ([int64]$hr -band $script:UfMask) }

function Get-UfAgo([datetime]$when) {
    $d = (Get-Date) - $when
    if ($d.TotalMinutes -lt 2) { return 'just now' }
    if ($d.TotalHours -lt 1) { return "$([int]$d.TotalMinutes) minutes ago" }
    if ($d.TotalHours -lt 48) { return "$([int]$d.TotalHours) hours ago" }
    "$([int]$d.TotalDays) days ago"
}

function Get-UfShort([string]$t) { if ($t.Length -gt 90) { return $t.Substring(0, 87) + '...' }; $t }

# ======================================================================================
#  Error codes (the same table as the app's Core\ErrorCodes.cs)
# ======================================================================================

# code | what helps | what it means | what to do
$script:UfCodeText = @'
0x80070002|Reset|A file the update needs is missing, usually because a download was cut off.|Reset Windows Update components so the update downloads again.
0x80070003|Reset|A folder the update needs is missing.|Reset Windows Update components.
0x80070005|Admin|Access denied: something blocked Windows Update from changing a file or setting.|Restart, pause third-party antivirus for a moment, then reset Windows Update components.
0x8007000D|Reset|The update data is damaged (invalid data).|Reset Windows Update components; if it comes back, run DISM RestoreHealth.
0x8007000E|Restart|Windows ran out of memory while installing.|Close other programs or restart, then try again.
0x80070020|Restart|A file is in use by another program (often antivirus or a backup tool).|Restart and try again; pause third-party antivirus if it keeps happening.
0x80070057|Reset|Windows Update got a value it didn't expect (invalid parameter).|Reset Windows Update components.
0x80070070|Space|The disk is full.|Free up space on C: (Disk Cleanup, Storage Sense) and try again.
0x80070422|Policy|The Windows Update service is disabled.|Set the service back to Manual (the reset does this) and try again.
0x8007045B|Restart|Windows was shutting down when the update tried to install.|Restart and try again.
0x80070490|Repair|Windows couldn't find a component the update needs (element not found).|Run DISM RestoreHealth and SFC, then try again.
0x800704C7|Retry|The install was cancelled (a restart, a shutdown or someone stopped it).|Try again.
0x8007054F|Reset|An internal error happened in Windows Update.|Reset Windows Update components.
0x800705B4|Network|It timed out.|Check the internet connection and try again.
0x800705B9|Repair|An update file couldn't be read (XML error).|Run DISM RestoreHealth, then reset Windows Update components.
0x80070643|Retry|The installer hit a fatal error. Common with .NET, Defender and recovery-partition (WinRE) updates.|Restart and try again; for a WinRE update, Microsoft's fix is a bigger recovery partition.
0x80070652|Restart|Another installation is already running.|Wait for it to finish (or restart) and try again.
0x80070BC2|Restart|The update needs a restart to finish.|Restart Windows.
0x80070BC9|Restart|A restart from an earlier update is still waiting.|Restart Windows, then try again.
0x8007001F|Drivers|A device isn't working (often a driver update).|Update or roll back the device's driver, then try again.
0x80072EE2|Network|The connection to the update server timed out.|Check the internet connection, VPN and firewall.
0x80072EE7|Network|The update server's name couldn't be found (DNS).|Check the internet connection and DNS settings.
0x80072EFD|Network|Couldn't connect to the update server.|Check the firewall, proxy and VPN.
0x80072EFE|Network|The connection to the update server was cut off.|Check the internet connection and try again.
0x80072F8F|Network|A secure connection failed, often because the PC's date and time are wrong.|Set the correct date, time and time zone, then try again.
0x80072F76|Network|The server's answer was cut or changed on the way (often a proxy or web filter).|Check the proxy or web filter.
0x80240016|Restart|Another install is running, or a restart is waiting.|Restart and try again.
0x80240017|None|The update doesn't apply to this PC.|Nothing to do.
0x8024000B|Retry|The operation was cancelled.|Try again.
0x8024001E|Restart|The update service stopped or Windows was shutting down.|Restart and try again.
0x8024001F|Network|No network connection.|Connect to the internet and try again.
0x80240020|Retry|The update needs someone signed in.|Sign in and try again.
0x80240022|Reset|Every update in the batch failed.|Reset Windows Update components and try again.
0x8024002E|Policy|Windows Update is blocked by a policy.|Check the group policy settings listed under Services and settings.
0x80240034|Reset|The download failed.|Reset Windows Update components so it downloads again.
0x80240438|Network|The update server can't be reached (blocked or offline).|Check the internet connection, the proxy and any policy that blocks Microsoft's servers.
0x80242006|Reset|The update's description data is damaged.|Reset Windows Update components.
0x8024200B|Repair|The installer reported a failure.|Reset Windows Update components, then run DISM RestoreHealth.
0x8024200D|Retry|More of the update has to be downloaded first.|Try again; it carries on with the download.
0x80242016|Restart|After the restart the update wasn't in the state it expected.|Restart once more and try again.
0x80244007|Network|The update server (WSUS) refused the request.|Ask whoever runs the WSUS server, or check the server address under Services and settings.
0x80244010|Retry|Too many round trips to the update server.|Try again.
0x80244018|Network|The server said forbidden (HTTP 403), often a proxy or web filter.|Check the proxy or web filter.
0x80244019|Network|The server said not found (HTTP 404), often a wrong WSUS address.|Check the WSUS server address under Services and settings.
0x80244022|Network|The update server is busy (HTTP 503).|Try again later.
0x8024401C|Network|The request to the update server timed out.|Check the internet connection and try again.
0x8024402C|Network|The proxy or server name couldn't be found.|Check the proxy settings (netsh winhttp reset proxy) and DNS.
0x8024402F|Network|Update lists were changed on the way, often by a firewall or web filter.|Check the firewall or web filter.
0x80246007|Reset|The update hasn't been downloaded.|Reset Windows Update components so it downloads again.
0x80246008|Reset|The download service (BITS) failed.|Reset Windows Update components (it also clears the BITS queue).
0x80246017|Admin|The download needs administrator rights.|Run it from an administrator account.
0x8024A10A|Restart|The update service was shutting down.|Restart and try again.
0x80073D02|Retry|A Store app couldn't update because it (or something it changes) was open.|Close the app, then update it again from the Microsoft Store.
0x80D02002|Network|Delivery Optimization timed out downloading the update.|Check the internet connection and try again.
0x800F081F|Repair|The files needed to repair or install the update couldn't be found.|Run DISM RestoreHealth (needs internet), then try again.
0x800F0831|Repair|A part of an earlier update is missing from the component store.|Run DISM RestoreHealth, or install the latest cumulative update by hand.
0x800F0900|Repair|An update file couldn't be read (XML error in servicing).|Run DISM RestoreHealth and SFC.
0x800F0922|Space|The update couldn't finish: often the System Reserved partition is too small, a VPN is connected, or .NET is damaged.|Disconnect VPNs, free some space and try again; check the System Reserved partition.
0x800F0923|Drivers|A driver or program on this PC isn't compatible with the update.|Update drivers (graphics first) and try again.
0x800F0982|Repair|A component the update changes wasn't found (often a language pack).|Reset Windows Update components and run DISM RestoreHealth.
0x800F0986|Repair|An update delta couldn't be applied.|Reset Windows Update components and run DISM RestoreHealth.
0x800F0988|Repair|Old component versions are in the way.|Run DISM /Online /Cleanup-Image /StartComponentCleanup, then try again.
0x80073701|Repair|A component the update needs is missing from the component store.|Run DISM RestoreHealth and SFC.
0x80073712|Repair|The component store is damaged.|Run DISM RestoreHealth, then SFC, then try again.
0x8007371B|Repair|A set of components couldn't be installed together.|Run DISM RestoreHealth.
0x800736CC|Repair|A system file doesn't match what it should be.|Run DISM RestoreHealth and SFC.
0xC1900101|Drivers|A driver failed during the Windows upgrade, so it rolled back.|Update drivers, unplug extra USB devices and try again.
0xC1900107|Restart|Clean-up from an earlier upgrade is still waiting.|Restart, run Disk Cleanup, then try again.
0xC1900200|None|This PC doesn't meet the minimum requirements for that Windows version.|Check the Windows version's requirements.
0xC1900208|Drivers|A program on this PC blocks the upgrade.|Uninstall or update the program named in the upgrade report.
0xC190020E|Space|Not enough free space for the upgrade.|Free up space on C: and try again.
'@
$script:UfCodes = @{}
foreach ($line in ($script:UfCodeText -split "`n")) {
    $p = $line.Trim() -split '\|'
    if ($p.Count -lt 4) { continue }
    $script:UfCodes[[uint32]::Parse($p[0].Substring(2), 'HexNumber')] = @{ Kind = $p[1]; Meaning = $p[2]; Fix = $p[3]; Known = $true }
}

# "0x80070002", "80070002", "-2147024894" or "2147942402" -> [uint32], or $null.
function ConvertTo-UfCode($s) {
    if ($null -eq $s) { return $null }
    if ($s -is [int] -or $s -is [long] -or $s -is [uint32]) { return [uint32]([int64]$s -band $script:UfMask) }
    $t = ([string]$s).Trim()
    if ($t -match '^0[xX]([0-9a-fA-F]{1,8})$') { return [uint32]::Parse($Matches[1], 'HexNumber') }
    if ($t -match '^-?\d+$') { $n = [int64]$t; if ($n -lt 0 -or $n -gt 0xFFFF) { return [uint32]($n -band $script:UfMask) } }
    if ($t -match '^[0-9a-fA-F]{8}$') { return [uint32]::Parse($t, 'HexNumber') }
    $null
}

# The table's entry, or a best guess from the code's family.
function Get-UfExplain([uint32]$Code) {
    if ($script:UfCodes.ContainsKey($Code)) { return $script:UfCodes[$Code] }
    $family = $Code -shr 16
    if ($family -eq 0x8024) { return @{ Kind = 'Reset'; Meaning = "A Windows Update error that isn't one of the common ones."; Fix = 'Reset Windows Update components and try again.'; Known = $false } }
    if ($family -eq 0x800F) { return @{ Kind = 'Repair'; Meaning = 'A Windows servicing (component store) error.'; Fix = 'Run DISM RestoreHealth and SFC, then try again.'; Known = $false } }
    if (($Code -shr 20) -eq 0xC19) { return @{ Kind = 'Drivers'; Meaning = 'A Windows upgrade (setup) error.'; Fix = 'Free space, update drivers and try the upgrade again.'; Known = $false } }
    if ($family -eq 0x8007) {
        $w = [int]($Code -band 0xFFFF)
        if ($w -ge 12000 -and $w -lt 12200) { return @{ Kind = 'Network'; Meaning = 'A network error while talking to the update server.'; Fix = 'Check the internet connection, proxy and firewall.'; Known = $false } }
        $msg = ''
        try { $msg = (New-Object ComponentModel.Win32Exception($w)).Message } catch { }
        if (-not $msg -or $msg -like 'Unknown error*') { $msg = "Windows error $w." }
        return @{ Kind = 'Reset'; Meaning = "Windows says: $($msg.TrimEnd('.'))."; Fix = 'If it keeps failing, reset Windows Update components.'; Known = $false }
    }
    @{ Kind = 'Reset'; Meaning = 'Not one of the common Windows Update errors.'; Fix = "If it keeps failing, reset Windows Update components; search the code on Microsoft's site."; Known = $false }
}

# ======================================================================================
#  Where things are, and the service layer (real, or the fake one under PXDUF_TEST_ROOT)
# ======================================================================================

function Get-UfPaths {
    if ($script:UfTest) { $win = "$($script:UfTest)\Windows"; $pd = "$($script:UfTest)\ProgramData" }
    else { $win = $env:SystemRoot; if (-not $win) { $win = 'C:\Windows' }; $pd = $env:ProgramData; if (-not $pd) { $pd = 'C:\ProgramData' } }
    @{
        Windows = $win
        Cache = Join-Path $win 'SoftwareDistribution'
        Catroot = Join-Path $win 'System32\catroot2'
        Bits = Join-Path $pd 'Microsoft\Network\Downloader'
        Pending = Join-Path $win 'WinSxS\pending.xml'
    }
}

# name, display name, Windows' default start type, protected (left alone)
$script:UfServices = @(
    @('wuauserv', 'Windows Update', 'Manual', $false),
    @('bits', 'Background Intelligent Transfer Service', 'Manual', $false),
    @('cryptsvc', 'Cryptographic Services', 'Automatic', $false),
    @('msiserver', 'Windows Installer', 'Manual', $false),
    @('UsoSvc', 'Update Orchestrator Service', 'AutomaticDelayed', $false),
    @('TrustedInstaller', 'Windows Modules Installer', 'Manual', $false),
    @('WaaSMedicSvc', 'Windows Update Medic Service', 'Manual', $true)
)
$script:UfResetServices = @('wuauserv', 'bits', 'cryptsvc', 'msiserver')
$script:UfStartOrder = @('cryptsvc', 'bits', 'wuauserv', 'msiserver')

function Get-UfStartText([string]$m) {
    switch ($m) { 'AutomaticDelayed' { 'Automatic (delayed)' } 'Unknown' { '?' } default { $m } }
}

function Write-UfJournal([string]$Text) {
    if ($script:UfTest) { [IO.File]::AppendAllText("$($script:UfTest)\journal.log", $Text + "`r`n") }
}

function Get-UfFakeServices {
    $file = "$($script:UfTest)\services.json"
    if (-not (Test-Path -LiteralPath $file)) { return @{} }
    $o = [IO.File]::ReadAllText($file) | ConvertFrom-Json
    $h = @{}
    foreach ($p in $o.PSObject.Properties) { $h[$p.Name] = @{ Status = [string]$p.Value.Status; Start = [string]$p.Value.Start; WontStop = [bool]$p.Value.WontStop } }
    $h
}

function Save-UfFakeServices($h) {
    $o = [ordered]@{}
    foreach ($k in $h.Keys) { $o[$k] = [ordered]@{ Status = $h[$k].Status; Start = $h[$k].Start; WontStop = $h[$k].WontStop } }
    [IO.File]::WriteAllText("$($script:UfTest)\services.json", ($o | ConvertTo-Json))
}

function Get-UfRegStart([string]$Name) {
    try {
        $k = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -ErrorAction Stop
        switch ([int]$k.Start) {
            2 { if ($k.DelayedAutostart -eq 1) { 'AutomaticDelayed' } else { 'Automatic' } }
            3 { 'Manual' }
            4 { 'Disabled' }
            default { 'Unknown' }
        }
    } catch { 'Unknown' }
}

# @{ Status; Start } or $null when there is no such service.
function Get-UfService([string]$Name) {
    if ($script:UfTest) {
        $h = Get-UfFakeServices
        if ($h.ContainsKey($Name)) { return @{ Status = $h[$Name].Status; Start = $h[$Name].Start } }
        return $null
    }
    try { $s = Get-Service -Name $Name -ErrorAction Stop } catch { return $null }
    @{ Status = [string]$s.Status; Start = (Get-UfRegStart $s.ServiceName) }
}

# Returns @($ok, $message).
function Stop-UfService([string]$Name) {
    if ($script:UfTest) {
        Write-UfJournal "stop $Name"
        $h = Get-UfFakeServices
        if ($h[$Name].WontStop) { return @($false, "didn't stop within 45 seconds") }
        $was = $h[$Name].Status; $h[$Name].Status = 'Stopped'; Save-UfFakeServices $h
        if ($was -eq 'Stopped') { return @($true, 'was already stopped') }
        return @($true, 'stopped')
    }
    try {
        $s = Get-Service -Name $Name -ErrorAction Stop
        if ($s.Status -eq 'Stopped') { return @($true, 'was already stopped') }
        foreach ($d in @($s.DependentServices)) {
            if ($d.Status -ne 'Stopped') { try { $d.Stop(); $d.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) } catch { } }
        }
        if ($s.Status -ne 'StopPending') { $s.Stop() }
        $s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(45))
        return @($true, 'stopped')
    } catch {
        $m = $_.Exception.Message
        if ($_.Exception.InnerException) { $m = $_.Exception.InnerException.Message }
        if ($m -match 'Time out|timed out') { $m = "didn't stop within 45 seconds" }
        return @($false, $m)
    }
}

function Start-UfService([string]$Name) {
    if ($script:UfTest) {
        Write-UfJournal "start $Name"
        $h = Get-UfFakeServices
        if ($h[$Name].Start -eq 'Disabled') { return @($false, 'it is disabled') }
        $h[$Name].Status = 'Running'; Save-UfFakeServices $h
        return @($true, 'running')
    }
    try {
        $s = Get-Service -Name $Name -ErrorAction Stop
        if ($s.Status -eq 'Running') { return @($true, 'was already running') }
        if ($s.Status -ne 'StartPending') { $s.Start() }
        $s.WaitForStatus('Running', [TimeSpan]::FromSeconds(45))
        return @($true, 'running')
    } catch {
        $m = $_.Exception.Message
        if ($_.Exception.InnerException) { $m = $_.Exception.InnerException.Message }
        return @($false, $m)
    }
}

function Set-UfServiceStart([string]$Name, [string]$Mode) {
    if ($script:UfTest) {
        Write-UfJournal "config $Name $Mode"
        $h = Get-UfFakeServices; $h[$Name].Start = $Mode; Save-UfFakeServices $h
        return @($true, 'set')
    }
    $word = switch ($Mode) { 'Automatic' { 'auto' } 'AutomaticDelayed' { 'delayed-auto' } 'Manual' { 'demand' } default { 'disabled' } }
    $out = & "$env:SystemRoot\System32\sc.exe" config $Name start= $word 2>&1
    if ($LASTEXITCODE -eq 0) { return @($true, 'set') }
    @($false, (($out | ForEach-Object { "$_".Trim() } | Where-Object { $_ }) -join ' '))
}

# Runs a Windows tool, showing its output as it comes. Returns @{ Exit; Lines }.
function Invoke-UfTool([string]$Exe, [string[]]$Arguments) {
    $lines = New-Object System.Collections.Generic.List[string]
    if ($script:UfTest) {
        Write-UfJournal "run $Exe $($Arguments -join ' ')"
        $canned = switch -Regex ("$Exe $($Arguments -join ' ')") {
            'dism.*RestoreHealth' { @('Deployment Image Servicing and Management tool', '[==========================100.0%==========================]', 'The restore operation completed successfully.', 'The component store corruption was repaired.', 'The operation completed successfully.'); break }
            'dism' { @('No component store corruption detected.', 'The operation completed successfully.'); break }
            'sfc' { @('Beginning system scan.  This process will take some time.', 'Verification 100% complete.', 'Windows Resource Protection found corrupt files and successfully repaired them.'); break }
            default { @() }
        }
        foreach ($l in $canned) { $lines.Add($l); Write-Host "    $l" -ForegroundColor DarkGray }
        return @{ Exit = 0; Lines = $lines }
    }
    $path = "$env:SystemRoot\System32\$Exe"
    if (-not [Environment]::Is64BitProcess -and [Environment]::Is64BitOperatingSystem) { $path = "$env:SystemRoot\Sysnative\$Exe" }
    $saved = [Console]::OutputEncoding
    try {
        # SFC writes UTF-16 when its output is captured; DISM writes the console's code page.
        if ($Exe -like 'sfc*') { [Console]::OutputEncoding = [Text.Encoding]::Unicode }
        & $path @Arguments 2>&1 | ForEach-Object {
            $t = ("$_" -replace "`0", '')
            $last = ($t -split "`r" | Where-Object { $_.Trim() } | Select-Object -Last 1)
            if ($last) { $last = $last.Trim(); $lines.Add($last); Write-Host "    $last" -ForegroundColor DarkGray }
        }
        $code = $LASTEXITCODE
    } catch {
        $lines.Add($_.Exception.Message); $code = -1
    } finally {
        try { [Console]::OutputEncoding = $saved } catch { }
    }
    @{ Exit = $code; Lines = $lines }
}

# A one-line verdict from DISM's or SFC's output: @($verdict, 'good'|'repaired'|'warn'|'bad').
function Get-UfVerdict([string]$Tool, [int]$Exit, $Lines) {
    $all = ($Lines -join "`n")
    $last = ($Lines | Where-Object { $_ -and $_ -notmatch '\d+(\.\d+)?\s*%' } | Select-Object -Last 1)
    if ($all -match '(?i)must be an administrator|Elevated permissions are required' -or $Exit -eq 740) { return @('Needs administrator rights.', 'bad') }
    if ($all -match '(?i)repair pending|pending\.xml') { return @('A repair is pending: restart Windows, then run it again.', 'warn') }
    if ($Tool -eq 'sfc') {
        if ($all -match '(?i)did not find any integrity violations') { return @('No integrity violations found.', 'good') }
        if ($all -match '(?i)successfully repaired') { return @('Found corrupt files and repaired them.', 'repaired') }
        if ($all -match '(?i)unable to fix') { return @("Found corrupt files it couldn't fix. Try DISM /RestoreHealth, then SFC again.", 'bad') }
        if ($all -match '(?i)could not perform the requested operation') { return @("SFC couldn't run the scan. Try again in Safe Mode.", 'bad') }
    } else {
        if ($all -match '(?i)No component store corruption detected') { return @('No component store corruption detected.', 'good') }
        if ($all -match '(?i)corruption was repaired') { return @('The component store was repaired.', 'repaired') }
        if ($all -match '(?i)component store is repairable') { return @('The component store is damaged but repairable: run DISM /RestoreHealth.', 'warn') }
        if ($all -match '(?i)source files could not be found') { return @("Repair files couldn't be downloaded. Check the internet connection.", 'bad') }
    }
    if ($Exit -ne 0) { return @("Finished with exit code $Exit. $last".Trim(), 'bad') }
    if ($last) { return @($last, 'good') }
    @('Finished.', 'good')
}

# ======================================================================================
#  Diagnosis (read only)
# ======================================================================================

function Get-UfFolderSize([string]$Dir) {
    if (-not (Test-Path -LiteralPath $Dir -PathType Container)) { return $null }
    $sum = 0
    try { foreach ($f in @(Get-ChildItem -LiteralPath $Dir -Recurse -Force -File -ErrorAction SilentlyContinue)) { $sum += $f.Length } } catch { }
    $sum
}

function Get-UfOldCopies {
    $p = Get-UfPaths
    $list = @()
    foreach ($pair in @(@($p.Windows, 'SoftwareDistribution'), @((Join-Path $p.Windows 'System32'), 'catroot2'))) {
        try { $list += @(Get-ChildItem -LiteralPath $pair[0] -Directory -Force -Filter "$($pair[1]).old*" -ErrorAction Stop | ForEach-Object { $_.FullName }) } catch { }
    }
    @($list | Sort-Object)
}

# Event 20: [0] error code, [1] title. Event 19: [0] title. (As pxd Report reads them.)
function ConvertTo-UfHistory($Events) {
    $out = @()
    foreach ($e in $Events) {
        $data = @($e.Data)
        if ($e.Id -eq 20 -and $data.Count -ge 2) { $out += @{ When = $e.When; Title = (Get-UfTitle $data[1]); Success = $false; Code = (ConvertTo-UfCode $data[0]) } }
        elseif ($e.Id -eq 19 -and $data.Count -ge 1) { $out += @{ When = $e.When; Title = (Get-UfTitle $data[0]); Success = $true; Code = $null } }
    }
    @($out | Sort-Object { $_.When } -Descending)
}

function Get-UfTitle($o) {
    $t = ([string]$o).Trim()
    if ($t -cmatch '^[0-9A-Z]{12}-') { return 'Store app ' + $t.Substring(13) }
    $t
}

function Get-UfUpdateEvents([int]$Days = 90) {
    try {
        @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Microsoft-Windows-WindowsUpdateClient'; Id = 19, 20; StartTime = (Get-Date).AddDays(-$Days) } -MaxEvents 300 -ErrorAction Stop |
            ForEach-Object { @{ Id = $_.Id; When = $_.TimeCreated; Data = @($_.Properties | ForEach-Object { $_.Value }) } })
    } catch { @() }
}

# Failure codes in CBS.log text: "[HRESULT = 0x800f0922 - CBS_E_INSTALLERS_FAILED]".
function Get-UfCbsErrors([string]$Text) {
    $found = @{}
    foreach ($line in ($Text -split "`n")) {
        if ($line -notmatch '(?i)error|failed') { continue }
        if ($line -notmatch '(?i)\b(?:hr|hresult|error|status|code)\s*[:=]?\s*(0x[0-9a-f]{8})\b') { continue }
        $code = ConvertTo-UfCode $Matches[1]
        if ($null -eq $code -or ($code -band [int64]2147483648) -eq 0) { continue }
        $when = $null
        if ($line -match '^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})') { try { $when = [datetime]::ParseExact($Matches[1], 'yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture) } catch { } }
        $found[$code] = @{ When = $when; Code = $code; Source = 'CBS.log' }
    }
    @($found.Values | Sort-Object { if ($_.When) { $_.When } else { [datetime]::MinValue } } -Descending | Select-Object -First 20)
}

function Get-UfServicing([string]$WinDir) {
    $list = @()
    $cbs = Join-Path $WinDir 'Logs\CBS\CBS.log'
    try {
        if (Test-Path -LiteralPath $cbs) {
            $fs = New-Object IO.FileStream($cbs, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            try {
                $tail = 2MB
                if ($fs.Length -gt $tail) { [void]$fs.Seek(-$tail, [IO.SeekOrigin]::End) }
                $text = (New-Object IO.StreamReader($fs)).ReadToEnd()
            } finally { $fs.Dispose() }
            $list += @(Get-UfCbsErrors $text | Where-Object { -not $_.When -or $_.When -gt (Get-Date).AddDays(-30) })
        }
    } catch { }
    try {
        foreach ($e in @(Get-WinEvent -FilterHashtable @{ LogName = 'Setup'; Level = 1, 2; StartTime = (Get-Date).AddDays(-30) } -MaxEvents 40 -ErrorAction Stop)) {
            if ("$($e.Message)" -match '0x[0-9a-fA-F]{8}') {
                $code = ConvertTo-UfCode $Matches[0]
                if ($null -ne $code -and ($code -band [int64]2147483648) -ne 0 -and -not ($list | Where-Object { $_.Code -eq $code })) { $list += @{ When = $e.TimeCreated; Code = $code; Source = 'Setup log' } }
            }
        }
    } catch { }
    $list
}

function Get-UfPolicies {
    $h = [ordered]@{}
    foreach ($k in 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate', 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU') {
        try {
            $item = Get-Item -LiteralPath $k -ErrorAction Stop
            foreach ($n in $item.GetValueNames()) { if ($n) { $h[$n] = [string]$item.GetValue($n) } }
        } catch { }
    }
    $h
}

$script:UfPolicyNames = [ordered]@{
    WUServer = 'WSUS server updates come from'; WUStatusServer = 'WSUS reporting server'; UseWUServer = 'Use the WSUS server (1 = yes)'
    NoAutoUpdate = 'Automatic updates off (1 = off)'; AUOptions = 'How updates install (2 notify, 3 download, 4 schedule)'
    DisableWindowsUpdateAccess = 'Windows Update blocked for users'; DoNotConnectToWindowsUpdateInternetLocations = "Microsoft's servers blocked"
    TargetReleaseVersion = 'Hold at a Windows version'; TargetReleaseVersionInfo = 'Version held at'; ProductVersion = 'Product held at'
    DeferFeatureUpdates = 'Defer feature updates'; DeferFeatureUpdatesPeriodInDays = 'Feature update delay (days)'
    DeferQualityUpdates = 'Defer quality updates'; DeferQualityUpdatesPeriodInDays = 'Quality update delay (days)'
}

function Get-UfPausedUntil {
    $best = $null
    try {
        $k = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -ErrorAction Stop
        foreach ($n in 'PauseUpdatesExpiryTime', 'PauseQualityUpdatesEndTime', 'PauseFeatureUpdatesEndTime') {
            $v = $k.$n
            if ($v) {
                try {
                    $t = [datetime]::Parse([string]$v, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]'AssumeUniversal,AdjustToUniversal').ToLocalTime()
                    if (-not $best -or $t -gt $best) { $best = $t }
                } catch { }
            }
        }
    } catch { }
    $best
}

# @($metered or $null, $allowedAnyway). Windows PowerShell 5.1 can ask Windows; PowerShell 7 can't, so it says unknown.
function Get-UfMetered {
    $allowed = $false
    try { $allowed = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -ErrorAction Stop).AllowAutoWindowsUpdateDownloadOverMeteredNetwork -eq 1 } catch { }
    $m = $null
    if ($PSVersionTable.PSEdition -ne 'Core') {
        try {
            $null = [Windows.Networking.Connectivity.NetworkInformation, Windows, ContentType = WindowsRuntime]
            $prof = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
            if ($prof) { $cost = $prof.GetConnectionCost(); $m = ("$($cost.NetworkCostType)" -eq 'Fixed' -or "$($cost.NetworkCostType)" -eq 'Variable') }
        } catch { }
    }
    @($m, $allowed)
}

function Get-UfLastResults {
    $scan = $null; $inst = $null
    try {
        $au = New-Object -ComObject Microsoft.Update.AutoUpdate
        $r = $au.Results
        if ($r.LastSearchSuccessDate -and ([datetime]$r.LastSearchSuccessDate).Year -gt 1990) { $scan = ([datetime]$r.LastSearchSuccessDate).ToLocalTime() }
        if ($r.LastInstallationSuccessDate -and ([datetime]$r.LastInstallationSuccessDate).Year -gt 1990) { $inst = ([datetime]$r.LastInstallationSuccessDate).ToLocalTime() }
    } catch { }
    @($scan, $inst)
}

# Updates offered but not installed. Asks the update server, so it gives up after $Seconds.
function Get-UfPendingUpdates([int]$Seconds = 120) {
    $ps = [powershell]::Create()
    [void]$ps.AddScript({
        $s = New-Object -ComObject Microsoft.Update.Session
        $s.ClientApplicationID = 'pxd Update Fixer'
        $r = $s.CreateUpdateSearcher().Search('IsInstalled=0 and IsHidden=0')
        foreach ($u in $r.Updates) {
            $kb = ''; if ($u.KBArticleIDs.Count -gt 0) { $kb = 'KB' + $u.KBArticleIDs.Item(0) }
            [pscustomobject]@{ Title = [string]$u.Title; Kb = $kb; Size = [int64]$u.MaxDownloadSize; Downloaded = [bool]$u.IsDownloaded }
        }
    })
    $h = $ps.BeginInvoke()
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not $h.IsCompleted -and $sw.Elapsed.TotalSeconds -lt $Seconds) { Start-Sleep -Milliseconds 250 }
    if (-not $h.IsCompleted) {
        try { $ps.BeginStop($null, $null) | Out-Null } catch { }
        return @{ List = $null; Note = "The search took longer than $Seconds seconds and was left to finish on its own. Try again later." }
    }
    try {
        $res = @($ps.EndInvoke($h))
        if ($ps.Streams.Error.Count -gt 0 -and $res.Count -eq 0) {
            $ex = $ps.Streams.Error[0].Exception
            while ($ex.InnerException) { $ex = $ex.InnerException }
            $hex = Get-UfHex $ex.HResult
            return @{ List = $null; Note = "The search failed ($hex): $((Get-UfExplain (ConvertTo-UfCode $hex)).Meaning)" }
        }
        $note = 'No updates are waiting.'; if ($res.Count) { $note = "$($res.Count) update(s) waiting." }
        return @{ List = $res; Note = $note }
    } catch {
        return @{ List = $null; Note = "The search failed: $($_.Exception.Message)" }
    } finally { $ps.Dispose() }
}

function Get-UfDiagnosis([switch]$WithPending) {
    $p = Get-UfPaths
    $d = @{ Taken = Get-Date; Notes = @(); Elevated = (Test-UfAdmin) }
    try {
        $cv = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop
        $name = [string]$cv.ProductName
        if ([int]$cv.CurrentBuildNumber -ge 22000) { $name = $name -replace 'Windows 10', 'Windows 11' }
        $d.Windows = "$name $($cv.DisplayVersion) (build $($cv.CurrentBuildNumber).$($cv.UBR))" -replace '  ', ' '
    } catch { $d.Windows = 'Windows' }
    $d.Services = @(foreach ($s in $script:UfServices) {
        $now = Get-UfService $s[0]
        if ($now) { @{ Name = $s[0]; Display = $s[1]; Default = $s[2]; Protected = $s[3]; Exists = $true; Status = $now.Status; Start = $now.Start } }
        else { @{ Name = $s[0]; Display = $s[1]; Default = $s[2]; Protected = $s[3]; Exists = $false; Status = 'Missing'; Start = 'Unknown' } }
    })
    $d.History = @(ConvertTo-UfHistory (Get-UfUpdateEvents 90))
    $d.Servicing = @(Get-UfServicing $p.Windows)
    $d.Restart = @()
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $d.Restart += 'Windows Update' }
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $d.Restart += 'component servicing' }
    if (Test-Path -LiteralPath $p.Pending) { $d.Restart += 'pending.xml waiting in WinSxS' }
    try { $drive = New-Object IO.DriveInfo(([IO.Path]::GetPathRoot($p.Windows))); $d.Free = $drive.AvailableFreeSpace; $d.Total = $drive.TotalSize } catch { $d.Notes += "Disk space couldn't be read." }
    $d.Cache = Get-UfFolderSize $p.Cache
    $d.Catroot = Get-UfFolderSize $p.Catroot
    $d.Old = @(Get-UfOldCopies | ForEach-Object { @{ Path = $_; Bytes = (Get-UfFolderSize $_) } })
    $d.Policies = Get-UfPolicies
    $d.Paused = Get-UfPausedUntil
    $m = Get-UfMetered; $d.Metered = $m[0]; $d.MeteredAllowed = $m[1]
    $lr = Get-UfLastResults; $d.LastScan = $lr[0]; $d.LastInstall = $lr[1]
    if (-not $d.LastInstall) { $ok = @($d.History | Where-Object { $_.Success -and $_.Title -notlike 'Store app *' }); if ($ok.Count) { $d.LastInstall = $ok[0].When } }
    $d.Pending = $null; $d.PendingNote = 'Not looked for (P in the menu, or -Pending).'
    if ($WithPending) { $r = Get-UfPendingUpdates 120; $d.Pending = $r.List; $d.PendingNote = $r.Note }
    $d.Store = $null
    $d
}

# What the diagnosis means, worst first: @{ Level = 3 bad | 2 warn | 1 info | 0 good; Text; Advice; Kind }. Same rules as the app.
function Get-UfFindings($d) {
    $f = New-Object System.Collections.Generic.List[object]
    function Add-F($Level, $Text, $Advice, $Kind) { $f.Add(@{ Level = $Level; Text = $Text; Advice = $Advice; Kind = $Kind }) }
    $now = $d.Taken
    foreach ($s in $d.Services) {
        if ($s.Exists -and $s.Start -eq 'Disabled' -and $s.Protected) { Add-F 2 "$($s.Display) ($($s.Name)) is disabled." "It repairs Windows Update when it breaks. Windows protects it, so the reset leaves it alone; a tweak tool usually turned it off on purpose." 'None' }
        elseif ($s.Exists -and $s.Start -eq 'Disabled') { Add-F 3 "$($s.Display) ($($s.Name)) is disabled." "Windows Update can't work without it. The reset sets it back to $(Get-UfStartText $s.Default)." 'Reset' }
        if (-not $s.Exists -and $s.Name -in 'wuauserv', 'bits', 'cryptsvc') { Add-F 3 "The $($s.Display) service ($($s.Name)) is missing." 'This needs an in-place repair of Windows (a repair install).' 'Repair' }
    }
    $recent = @($d.History | Where-Object { $_.When -gt $now.AddDays(-30) })
    $failed = @($recent | Where-Object { -not $_.Success -and $_.Title -notlike 'Store app *' })
    $groups = @($failed | Group-Object { if ($null -ne $_.Code) { [uint32]$_.Code } else { [uint32]0 } } | Sort-Object Count -Descending)
    foreach ($g in $groups) {
        $code = [uint32]$g.Name
        $e = Get-UfExplain $code
        $titles = @($g.Group | ForEach-Object { $_.Title } | Select-Object -Unique)
        $still = $false
        foreach ($t in $titles) {
            $lastFail = ($g.Group | Where-Object { $_.Title -eq $t } | Measure-Object -Property When -Maximum).Maximum
            if (-not ($recent | Where-Object { $_.Success -and $_.Title -eq $t -and $_.When -gt $lastFail })) { $still = $true }
        }
        if (-not $still) { continue }
        $what = "$($titles.Count) updates"; if ($titles.Count -eq 1) { $what = Get-UfShort $titles[0] }
        $times = "$($g.Count) times"; if ($g.Count -eq 1) { $times = 'once' } elseif ($g.Count -eq 2) { $times = 'twice' }
        $lvl = 2; if ($g.Count -ge 3) { $lvl = 3 }
        Add-F $lvl "$what failed $times with $(Get-UfHex $code): $($e.Meaning)" $e.Fix $e.Kind
    }
    $store = @($recent | Where-Object { -not $_.Success -and $_.Title -like 'Store app *' }).Count
    if ($store) { Add-F 1 "$store Store app update(s) failed in the last 30 days." "Store apps update through the Microsoft Store; open it and choose Get updates. The reset doesn't affect them." 'Retry' }
    if ($d.Restart.Count) { Add-F 2 "A restart is waiting: $($d.Restart -join ', ')." 'Restart Windows before trying anything else; updates often finish then.' 'Restart' }
    if ($null -ne $d.Free) {
        if ($d.Free -lt 4GB) { Add-F 3 "Only $(Get-UfSize $d.Free) free on the system drive." 'Updates need room to download and unpack. Free at least 10 GB (Disk Cleanup, Storage Sense).' 'Space' }
        elseif ($d.Free -lt 10GB) { Add-F 2 "$(Get-UfSize $d.Free) free on the system drive." 'A big update or a Windows upgrade needs 10 to 20 GB free.' 'Space' }
    }
    if ($d.Cache -gt 4GB) { Add-F 1 "The update download cache (SoftwareDistribution) is $(Get-UfSize $d.Cache)." 'The reset moves it aside so Windows starts a clean one.' 'Reset' }
    if ($d.Old.Count) {
        $sum = 0; foreach ($o in $d.Old) { $sum += $o.Bytes }
        $w = 'copies'; $v = 'are'; if ($d.Old.Count -eq 1) { $w = 'copy'; $v = 'is' }
        Add-F 1 "$($d.Old.Count) $w from an earlier reset $v still there ($(Get-UfSize $sum))." 'The fix can delete them once updates work again.' 'None'
    }
    $pol = $d.Policies
    if ($pol['NoAutoUpdate'] -eq '1') { Add-F 2 'Automatic updates are turned off by a policy (NoAutoUpdate).' 'Updates only install when someone starts them. Ask whoever manages this PC, or change the policy.' 'Policy' }
    if ($pol['DisableWindowsUpdateAccess'] -eq '1') { Add-F 2 'Windows Update is blocked by a policy (DisableWindowsUpdateAccess).' 'Ask whoever manages this PC, or change the policy.' 'Policy' }
    if ($pol['WUServer'] -and ($null -eq $pol['UseWUServer'] -or $pol['UseWUServer'] -eq '1')) {
        $lvl = 1; if ($pol['DoNotConnectToWindowsUpdateInternetLocations'] -eq '1') { $lvl = 2 }
        Add-F $lvl "Updates come from a WSUS server ($($pol['WUServer'])), not straight from Microsoft." 'If that server is gone or offline, updates fail with network errors. Ask whoever runs it.' 'Policy'
    }
    if ($pol['TargetReleaseVersionInfo']) { Add-F 1 "This PC is held at Windows version $($pol['TargetReleaseVersionInfo']) by a policy (TargetReleaseVersion)." "Feature updates past that version won't be offered." 'Policy' }
    $df = $pol['DeferFeatureUpdatesPeriodInDays']; $dq = $pol['DeferQualityUpdatesPeriodInDays']
    if (($df -and $df -ne '0') -or ($dq -and $dq -ne '0')) {
        if (-not $df) { $df = '0' }; if (-not $dq) { $dq = '0' }
        Add-F 1 "Updates are deferred by policy (feature $df days, quality $dq days)." "They arrive later than on other PCs; that's on purpose." 'Policy'
    }
    if ($d.Paused -and $d.Paused -gt $now) { Add-F 2 "Updates are paused until $($d.Paused.ToString('yyyy-MM-dd'))." 'Resume them in Settings > Windows Update.' 'Policy' }
    if ($d.Metered -eq $true -and -not $d.MeteredAllowed) { Add-F 2 "This connection is set as metered, so updates don't download on their own." 'Turn off Metered connection for this network, or allow updates over metered connections in Settings > Windows Update > Advanced options.' 'Network' }
    if ($d.LastInstall -and $d.LastInstall -lt $now.AddDays(-45)) { Add-F 2 "No update has installed for $([int]($now - $d.LastInstall).TotalDays) days." 'Windows releases updates monthly. Check the history and the errors above.' 'Reset' }
    if ($d.LastScan -and $d.LastScan -lt $now.AddDays(-7)) { Add-F 2 "Windows hasn't checked for updates successfully for $([int]($now - $d.LastScan).TotalDays) days." 'Look at the errors above; the reset and a new check usually clear this.' 'Reset' }
    foreach ($e in @($d.Servicing | Select-Object -First 3)) { $x = Get-UfExplain $e.Code; Add-F 1 "Component servicing logged $(Get-UfHex $e.Code): $($x.Meaning)" $x.Fix $x.Kind }
    if ($d.Store -and $d.Store[1] -ne 'good') { Add-F 2 "Component store: $($d.Store[0])" 'Run DISM RestoreHealth, then SFC (F in the menu).' 'Repair' }
    if ($d.Pending -and @($d.Pending).Count) { Add-F 1 "$(@($d.Pending).Count) update(s) are waiting to install." 'Install them in Settings > Windows Update.' 'None' }
    if (-not $f.Count) { Add-F 0 'Nothing wrong found.' 'Windows Update looks healthy on this PC.' 'None' }
    @($f | Sort-Object { $_.Level } -Descending)
}

# ======================================================================================
#  Showing it (the same lines go to the console in colour and to -Report as text)
# ======================================================================================

function New-UfOut { New-Object System.Collections.Generic.List[object] }
function Add-UfLine($Out, [string]$Text, [string]$Color = 'Gray') { $Out.Add(@($Text, $Color)) }

function Write-UfOut($Out) { foreach ($l in $Out) { Write-Host $l[0] -ForegroundColor $l[1] } }

function Add-UfOverview($o, $d) {
    $p = Get-UfPaths
    Add-UfLine $o "  $($d.Windows), read $($d.Taken.ToString('yyyy-MM-dd HH:mm'))$(if (-not $d.Elevated) { ', without administrator rights (some parts are hidden)' })" 'DarkGray'
    Add-UfLine $o ''
    Add-UfLine $o '  What was found' 'Cyan'
    foreach ($f in (Get-UfFindings $d)) {
        $tag = switch ($f.Level) { 3 { 'PROBLEM'; break } 2 { 'WARNING'; break } 1 { 'NOTE   '; break } default { 'OK     ' } }
        $col = switch ($f.Level) { 3 { 'Red'; break } 2 { 'Yellow'; break } 1 { 'Cyan'; break } default { 'Green' } }
        Add-UfLine $o "  $tag  $($f.Text)" $col
        Add-UfLine $o "           $($f.Advice)" 'DarkGray'
    }
    Add-UfLine $o ''
    Add-UfLine $o '  On this PC' 'Cyan'
    $rows = @(
        @('Free space', "$(Get-UfSize $d.Free) of $(Get-UfSize $d.Total)"),
        @('Download cache', $(if ($null -ne $d.Cache) { "$(Get-UfSize $d.Cache) in $($p.Cache)" } else { 'not there' })),
        @('Signature cache (catroot2)', $(if ($null -ne $d.Catroot) { Get-UfSize $d.Catroot } else { 'not there' })),
        @('Restart waiting', $(if ($d.Restart.Count) { 'yes: ' + ($d.Restart -join ', ') } else { 'no' })),
        @('Paused', $(if ($d.Paused -and $d.Paused -gt $d.Taken) { 'until ' + $d.Paused.ToString('yyyy-MM-dd') } else { 'no' })),
        @('Metered connection', $(if ($d.Metered -eq $true) { if ($d.MeteredAllowed) { 'yes (updates allowed to download anyway)' } else { 'yes: updates wait for another network' } } elseif ($d.Metered -eq $false) { 'no' } else { "couldn't tell" })),
        @('Updates come from', $(if ($d.Policies['WUServer']) { 'WSUS server ' + $d.Policies['WUServer'] } else { 'Microsoft (Windows Update)' })),
        @('Last successful check', $(if ($d.LastScan) { "$($d.LastScan.ToString('yyyy-MM-dd HH:mm')) ($(Get-UfAgo $d.LastScan))" } else { 'unknown' })),
        @('Last update installed', $(if ($d.LastInstall) { "$($d.LastInstall.ToString('yyyy-MM-dd')) ($(Get-UfAgo $d.LastInstall))" } else { 'unknown' })),
        @('Component store', $(if ($d.Store) { $d.Store[0] } else { 'not checked (C in the menu, administrator)' })),
        @('Waiting updates', $(if ($null -ne $d.Pending) { if (@($d.Pending).Count) { "$(@($d.Pending).Count): " + ((@($d.Pending) | Select-Object -First 4 | ForEach-Object { if ($_.Kb) { $_.Kb } else { Get-UfShort $_.Title } }) -join ', ') } else { 'none' } } else { $d.PendingNote }))
    )
    foreach ($r in $rows) { Add-UfLine $o ('  {0,-28}{1}' -f $r[0], $r[1]) }
    foreach ($n in $d.Notes) { Add-UfLine $o "  (not read: $n)" 'DarkGray' }
}

function Add-UfHistory($o, $d, [switch]$All) {
    $rows = @($d.History | Where-Object { $All -or -not $_.Success })
    Add-UfLine $o "  $(@($d.History).Count) install attempts in the last 90 days, $(@($d.History | Where-Object { -not $_.Success }).Count) failed$(if (-not $All) { ' (failures shown)' })." 'DarkGray'
    if (-not $rows.Count) { Add-UfLine $o '  None.' 'DarkGray'; return }
    foreach ($h in ($rows | Select-Object -First 40)) {
        if ($h.Success) { Add-UfLine $o "  $($h.When.ToString('yyyy-MM-dd'))  INSTALLED   $(Get-UfShort $h.Title)" 'Green'; continue }
        $hex = 'FAILED    '; if ($null -ne $h.Code) { $hex = Get-UfHex $h.Code }
        $col = 'Red'; if ($h.Title -like 'Store app *') { $col = 'Cyan' }
        Add-UfLine $o "  $($h.When.ToString('yyyy-MM-dd'))  $hex  $(Get-UfShort $h.Title)" $col
    }
    $codes = @($d.History | Where-Object { -not $_.Success -and $null -ne $_.Code } | Group-Object { [uint32]$_.Code } | Sort-Object Count -Descending)
    if ($codes.Count) {
        Add-UfLine $o ''
        Add-UfLine $o '  What the codes mean' 'Cyan'
        foreach ($g in $codes) {
            $e = Get-UfExplain ([uint32]$g.Name)
            Add-UfLine $o "  $(Get-UfHex ([uint32]$g.Name)) ($($g.Count)x)  $($e.Meaning)" 'White'
            Add-UfLine $o "              $($e.Fix)" 'DarkGray'
        }
    }
}

function Add-UfServicesView($o, $d) {
    Add-UfLine $o ('  {0,-17}{1,-34}{2,-10}{3,-21}{4}' -f 'Name', 'Service', 'Now', 'Starts', 'Windows default') 'DarkGray'
    foreach ($s in $d.Services) {
        $col = 'Gray'
        if (-not $s.Exists -or $s.Start -eq 'Disabled') { $col = 'Red' } elseif ($s.Start -ne $s.Default -and $s.Start -ne 'Unknown') { $col = 'Yellow' }
        $disp = $s.Display; if ($disp.Length -gt 32) { $disp = $disp.Substring(0, 31) + '.' }
        Add-UfLine $o ('  {0,-17}{1,-34}{2,-10}{3,-21}{4}' -f $s.Name, $disp, $s.Status, (Get-UfStartText $s.Start), (Get-UfStartText $s.Default)) $col
    }
    Add-UfLine $o "  Manual services start when needed and stop again, so Stopped is normal for them." 'DarkGray'
    Add-UfLine $o ''
    Add-UfLine $o '  Group policy (HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate)' 'Cyan'
    if (-not $d.Policies.Count) { Add-UfLine $o '  None set: updates come straight from Microsoft, on Windows'' own schedule.' 'DarkGray' }
    foreach ($k in $d.Policies.Keys) {
        $m = $k; if ($script:UfPolicyNames.Contains($k)) { $m = "$($script:UfPolicyNames[$k]) ($k)" }
        Add-UfLine $o ('  {0,-60}{1}' -f $m, $d.Policies[$k])
    }
    Add-UfLine $o ''
    Add-UfLine $o '  Waiting updates' 'Cyan'
    if ($null -eq $d.Pending) { Add-UfLine $o "  $($d.PendingNote)" 'DarkGray' }
    elseif (-not @($d.Pending).Count) { Add-UfLine $o '  None.' 'Green' }
    else { foreach ($u in $d.Pending) { Add-UfLine $o "  $($u.Kb)  $($u.Title)$(if ($u.Size) { '  (' + (Get-UfSize $u.Size) + ')' })$(if ($u.Downloaded) { ', downloaded' })" } }
    if ($d.Servicing.Count) {
        Add-UfLine $o ''
        Add-UfLine $o '  Component servicing errors (CBS)' 'Cyan'
        foreach ($e in ($d.Servicing | Select-Object -First 8)) {
            $x = Get-UfExplain $e.Code
            Add-UfLine $o "  $(Get-UfHex $e.Code)  $(if ($e.When) { $e.When.ToString('yyyy-MM-dd') })  $($e.Source)" 'Yellow'
            Add-UfLine $o "              $($x.Meaning) $($x.Fix)" 'DarkGray'
        }
    }
}

function Get-UfReportText($d) {
    $o = New-UfOut
    Add-UfLine $o "pxd Update Fixer $($script:UfVersion) - diagnosis"
    Add-UfLine $o ''
    Add-UfOverview $o $d
    Add-UfLine $o ''; Add-UfLine $o '  Update history'
    Add-UfHistory $o $d -All
    Add-UfLine $o ''; Add-UfLine $o '  Services and settings'
    Add-UfServicesView $o $d
    Add-UfLine $o ''; Add-UfLine $o 'Made by pxd Update Fixer, pxdtek.com'
    ($o | ForEach-Object { $_[0] }) -join "`r`n"
}

function Write-UfHeader([string]$Title) {
    Write-Host ''
    Write-Host "  $Title" -ForegroundColor White
    Write-Host ('  ' + ('-' * [Math]::Min(70, $Title.Length + 4))) -ForegroundColor DarkCyan
}

# ======================================================================================
#  The fix
# ======================================================================================

function Write-UfLog([string]$Kind, [string]$Text) {
    $t = (Get-Date).ToString('HH:mm:ss')
    switch ($Kind) {
        'ok' { Write-Host "  $t  OK  $Text" -ForegroundColor Green }
        'warn' { Write-Host "  $t  !!  $Text" -ForegroundColor Yellow }
        'fail' { Write-Host "  $t  XX  $Text" -ForegroundColor Red }
        'step' { Write-Host ''; Write-Host "  $t  ==  $Text" -ForegroundColor Cyan }
        default { Write-Host "  $t  --  $Text" -ForegroundColor Gray }
    }
}

function Get-UfStartChanges {
    @(foreach ($s in $script:UfServices) {
        if ($s[3]) { continue }
        $now = Get-UfService $s[0]
        if ($now -and $now.Start -ne 'Unknown' -and $now.Start -ne $s[2]) { @{ Name = $s[0]; From = $now.Start; To = $s[2] } }
    })
}

function Get-UfTarget([string]$Folder) {
    $t = $Folder + $script:UfStamp
    $i = 2
    while (Test-Path -LiteralPath $t) { $t = $Folder + $script:UfStamp + '-' + $i; $i++ }
    $t
}

# The chosen steps, each with everything it will do on this PC.
function Get-UfPlan([string[]]$Chosen) {
    $p = Get-UfPaths
    $script:UfStamp = '.old-' + (Get-Date).ToString('yyyyMMdd-HHmm')
    $plan = @()
    $c = @($Chosen | ForEach-Object { "$_".ToLowerInvariant() })
    if ($c -contains 'reset') {
        $w = @("Stop $(($script:UfResetServices | ForEach-Object { $n = $_; $disp = ($script:UfServices | Where-Object { $_[0] -eq $n })[1]; "$disp ($n)" }) -join ', ').")
        if (Test-Path -LiteralPath $p.Cache) { $w += "Rename $($p.Cache) to $(Split-Path -Leaf (Get-UfTarget $p.Cache)) ($(Get-UfSize (Get-UfFolderSize $p.Cache))). It is the update download cache and database; Windows makes a fresh one. Installed updates stay installed; the history list in Settings may start empty." }
        else { $w += "$($p.Cache) isn't there; nothing to rename." }
        if (Test-Path -LiteralPath $p.Catroot) { $w += "Rename $($p.Catroot) to $(Split-Path -Leaf (Get-UfTarget $p.Catroot)). It is the cache of update signatures; Windows rebuilds it." }
        else { $w += "$($p.Catroot) isn't there; nothing to rename." }
        $w += "Clear the BITS download queue (the qmgr files in $($p.Bits))."
        $ch = Get-UfStartChanges
        if ($ch.Count) { $w += "Set start types back to Windows' defaults: " + (($ch | ForEach-Object { "$($_.Name) $(Get-UfStartText $_.From) to $(Get-UfStartText $_.To)" }) -join ', ') + '.' }
        else { $w += "Service start types are already Windows' defaults; none are changed." }
        $w += "Start $($script:UfStartOrder -join ', ') again."
        $w += "Left alone: pending.xml, installed updates, Windows Update Medic (WaaSMedicSvc). No DLLs are re-registered (modern Windows doesn't need it)."
        $plan += @{ Id = 'reset'; Title = 'Reset Windows Update components'; WillDo = $w; Time = 'about a minute' }
    }
    if ($c -contains 'deleteold') {
        $w = @(Get-UfOldCopies | ForEach-Object { "Delete $_ ($(Get-UfSize (Get-UfFolderSize $_))) for good." })
        if (-not $w.Count) { $w = @('Delete the copies from earlier resets for good (there are none yet).') }
        $w += 'The copies made by this run are kept, in case something needs them.'
        $plan += @{ Id = 'deleteold'; Title = 'Delete copies from earlier resets'; WillDo = $w; Time = 'seconds' }
    }
    if ($c -contains 'dism') {
        $plan += @{ Id = 'dism'; Title = 'Repair the component store (DISM RestoreHealth)'; Time = '10 to 30 minutes'; WillDo = @(
            'Run DISM /Online /Cleanup-Image /RestoreHealth.',
            "It compares Windows' component store with Microsoft's copy and downloads replacements for damaged parts (needs internet).",
            'Nothing is removed. Restart afterwards if it says it repaired something.') }
    }
    if ($c -contains 'sfc') {
        $plan += @{ Id = 'sfc'; Title = 'Check system files (SFC /scannow)'; Time = '5 to 15 minutes'; WillDo = @(
            'Run sfc /scannow.',
            'It checks every protected Windows file and puts back damaged ones from the component store (run DISM first so that store is healthy).') }
    }
    if ($c -contains 'scan') {
        $plan += @{ Id = 'scan'; Title = 'Check for updates now'; Time = 'seconds to start'; WillDo = @(
            'Ask Windows Update to look for updates (UsoClient StartScan), as Check for updates in Settings does.',
            'Updates it finds download and install as Windows normally would.') }
    }
    $plan
}

function Invoke-UfReset {
    $p = Get-UfPaths
    $problems = 0; $renamed = 0
    $stopped = @{}
    $changes = Get-UfStartChanges
    foreach ($n in $script:UfResetServices) {
        if (-not (Get-UfService $n)) { Write-UfLog 'warn' "${n}: there is no such service."; continue }
        $r = Stop-UfService $n
        if ($r[0]) { $stopped[$n] = $true; Write-UfLog 'ok' "Stop ${n}: $($r[1])" } else { $problems++; Write-UfLog 'fail' "Stop ${n}: $($r[1])" }
    }
    foreach ($pair in @(@($p.Cache, 'wuauserv'), @($p.Catroot, 'cryptsvc'))) {
        $dir = $pair[0]
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { Write-UfLog 'info' "$dir isn't there; nothing to rename."; continue }
        $to = Get-UfTarget $dir
        try {
            [IO.Directory]::Move($dir, $to)
            $script:UfMade += $to; $renamed++
            Write-UfLog 'ok' "Renamed $dir to $(Split-Path -Leaf $to)."
        } catch {
            $problems++
            $why = ''; if (-not $stopped[$pair[1]]) { $why = " ($($pair[1]) is still running)" }
            $m = $_.Exception.Message; if ($_.Exception.InnerException) { $m = $_.Exception.InnerException.Message }
            Write-UfLog 'fail' "Couldn't rename $dir${why}: $m"
        }
    }
    if ($stopped['bits']) {
        try {
            $removed = 0
            if (Test-Path -LiteralPath $p.Bits) {
                foreach ($f in @(Get-ChildItem -LiteralPath $p.Bits -File -Force -ErrorAction Stop | Where-Object { $_.Name -like 'qmgr*' -or $_.Name -like 'edb*' })) { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; $removed++ }
            }
            if ($removed) { Write-UfLog 'ok' "BITS queue cleared ($removed file$(if ($removed -ne 1) { 's' }))." } else { Write-UfLog 'ok' 'BITS queue: already empty.' }
        } catch { $problems++; Write-UfLog 'fail' "Couldn't clear the BITS queue: $($_.Exception.Message)" }
    } else { Write-UfLog 'warn' "BITS queue left as it is (BITS didn't stop)." }
    foreach ($c in $changes) {
        $r = Set-UfServiceStart $c.Name $c.To
        if ($r[0]) { Write-UfLog 'ok' "Start type of $($c.Name): $(Get-UfStartText $c.From) to $(Get-UfStartText $c.To)." }
        else { $problems++; Write-UfLog 'fail' "Start type of $($c.Name): $(Get-UfStartText $c.From) to $(Get-UfStartText $c.To) failed: $($r[1])" }
    }
    if (-not $changes.Count) { Write-UfLog 'info' "Start types were already Windows' defaults." }
    foreach ($n in $script:UfStartOrder) {
        $s = Get-UfService $n
        if (-not $s) { continue }
        if ($s.Start -eq 'Disabled') { Write-UfLog 'warn' "Start ${n}: left stopped (it is disabled)."; continue }
        $r = Start-UfService $n
        if ($r[0]) { Write-UfLog 'ok' "Start ${n}: $($r[1])" } else { $problems++; Write-UfLog 'fail' "Start ${n}: $($r[1])" }
    }
    Write-UfLog 'info' 'pending.xml and installed updates were not touched.'
    if (-not $problems) { Write-UfLog 'ok' 'Reset finished. Restart Windows, then check for updates.'; return 'done' }
    Write-UfLog 'warn' "Reset finished with $problems problem(s); see above. A restart, then running it again, often clears them."
    if ($renamed) { return 'partly' }
    'failed'
}

function Invoke-UfDeleteOld {
    $old = @(Get-UfOldCopies | Where-Object { $script:UfMade -notcontains $_ })
    if (-not $old.Count) { Write-UfLog 'info' 'No copies from earlier resets to delete.'; return 'done' }
    $failed = 0
    foreach ($o in $old) {
        $size = Get-UfFolderSize $o
        try { Remove-Item -LiteralPath $o -Recurse -Force -ErrorAction Stop; Write-UfLog 'ok' "Deleted $o ($(Get-UfSize $size))." }
        catch { $failed++; Write-UfLog 'fail' "Couldn't delete ${o}: $($_.Exception.Message)" }
    }
    if (-not $failed) { return 'done' }
    if ($failed -eq $old.Count) { return 'failed' }
    'partly'
}

function Invoke-UfRepairTool([string]$Tool) {
    if ($Tool -eq 'sfc') { $exe = 'sfc.exe'; $a = @('/scannow') } else { $exe = 'dism.exe'; $a = @('/Online', '/Cleanup-Image', '/RestoreHealth') }
    Write-UfLog 'info' "Running $exe $($a -join ' ') (its progress shows below)"
    $r = Invoke-UfTool $exe $a
    $v = Get-UfVerdict $Tool $r.Exit $r.Lines
    $name = 'DISM'; if ($Tool -eq 'sfc') { $name = 'SFC' }
    switch ($v[1]) {
        'good' { Write-UfLog 'ok' "${name}: $($v[0])"; 'done' }
        'repaired' { Write-UfLog 'ok' "${name}: $($v[0])"; 'done' }
        'warn' { Write-UfLog 'warn' "${name}: $($v[0])"; 'partly' }
        default { Write-UfLog 'fail' "${name}: $($v[0])"; 'failed' }
    }
}

function Invoke-UfScan {
    $r = Invoke-UfTool 'UsoClient.exe' @('StartScan')
    if ($r.Exit -eq 0) { Write-UfLog 'ok' 'Asked Windows Update to check for updates. Watch Settings > Windows Update for what it finds.'; return 'done' }
    if (-not $script:UfTest) {
        try { (New-Object -ComObject Microsoft.Update.AutoUpdate).DetectNow(); Write-UfLog 'ok' 'Asked Windows Update to check for updates.'; return 'done' } catch { }
    }
    Write-UfLog 'fail' "Couldn't start a check (UsoClient exit code $($r.Exit)). Use Check for updates in Settings."
    'failed'
}

function Read-UfKey([string]$Prompt) {
    $k = Read-Host $Prompt
    if ($null -eq $k) { $script:UfEof = $true; return 'q' }   # piped input ran out
    $k.Trim()
}

# Shows each step with everything it will do, asks, then runs it. Returns the results.
function Invoke-UfFix([string[]]$Chosen, [switch]$All) {
    if (-not $script:UfTest -and -not (Test-UfAdmin)) {
        Write-Host ''
        Write-Host '  The fix needs administrator rights.' -ForegroundColor Yellow
        Write-Host '  Open an administrator PowerShell (right-click Start > Terminal (Admin)) and run:' -ForegroundColor Gray
        Write-Host '      irm pxdtek.com/uf | iex' -ForegroundColor White
        Write-Host '  Diagnosis works without them.' -ForegroundColor DarkGray
        return $null
    }
    $script:UfMade = @()
    $plan = @(Get-UfPlan $Chosen)
    $results = [ordered]@{}
    if (-not $plan.Count) { Write-Host '  No steps picked.' -ForegroundColor DarkGray; return $results }
    $i = 0
    foreach ($s in $plan) {
        $i++
        Write-Host ''
        Write-Host "  Step $i of $($plan.Count): $($s.Title)   ($($s.Time))" -ForegroundColor White
        Write-Host '  This will:' -ForegroundColor DarkGray
        foreach ($w in $s.WillDo) { Write-Host "   - $w" -ForegroundColor Gray }
        $ans = 'y'
        if (-not $All) { $ans = Read-UfKey '  Run this step? Y run it, N skip it, Q stop here' }
        if ($ans -match '^(?i)q') {
            Write-UfLog 'info' 'Stopped: the remaining steps were not run.'
            foreach ($r in $plan[($i - 1)..($plan.Count - 1)]) { $results[$r.Id] = 'declined' }
            break
        }
        if ($ans -notmatch '^(?i)y') { $results[$s.Id] = 'declined'; Write-UfLog 'info' "Skipped: $($s.Title)."; continue }
        Write-UfLog 'step' $s.Title
        try {
            $results[$s.Id] = switch ($s.Id) {
                'reset' { Invoke-UfReset }
                'deleteold' { Invoke-UfDeleteOld }
                'dism' { Invoke-UfRepairTool 'dism' }
                'sfc' { Invoke-UfRepairTool 'sfc' }
                'scan' { Invoke-UfScan }
            }
        } catch { Write-UfLog 'fail' "$($s.Title) stopped with an error: $($_.Exception.Message)"; $results[$s.Id] = 'failed' }
    }
    $done = @($results.Values | Where-Object { $_ -eq 'done' }).Count
    $bad = @($results.Values | Where-Object { $_ -eq 'failed' -or $_ -eq 'partly' }).Count
    $skip = @($results.Values | Where-Object { $_ -eq 'declined' }).Count
    Write-Host ''
    $msg = "Finished: $done step(s) done, $bad with problems, $skip skipped."
    if ($results['reset'] -eq 'done' -or $results['reset'] -eq 'partly') { $msg += ' Restart Windows, then check for updates.' }
    if ($bad) { Write-UfLog 'warn' $msg } else { Write-UfLog 'ok' $msg }
    $results
}

function Invoke-UfFixMenu($d) {
    $sel = [ordered]@{ reset = $true; deleteold = $false; dism = $false; sfc = $false; scan = $false }
    foreach ($f in (Get-UfFindings $d)) { if ($f.Kind -eq 'Repair' -and $f.Level -ge 2) { $sel.dism = $true; $sel.sfc = $true } }
    $names = [ordered]@{
        reset = 'Reset Windows Update components (stop services, rename the caches, clear BITS, default start types, start services)'
        deleteold = "Delete copies from earlier resets ($(@(Get-UfOldCopies).Count) now; this run's own are kept)"
        dism = 'Repair the component store: DISM /RestoreHealth (10 to 30 minutes)'
        sfc = 'Check system files: sfc /scannow (5 to 15 minutes)'
        scan = 'Check for updates afterwards'
    }
    while (-not $script:UfEof) {
        Write-UfHeader 'Fix'
        $i = 0
        foreach ($k in $names.Keys) { $i++; $mark = ' '; if ($sel[$k]) { $mark = 'x' }; Write-Host "  $i [$mark] $($names[$k])" -ForegroundColor $(if ($sel[$k]) { 'White' } else { 'Gray' }) }
        Write-Host ''
        Write-Host '  Numbers turn steps on or off (e.g. 3 4).  G go: each step is shown and asked first.  B back' -ForegroundColor DarkGray
        $k = Read-UfKey '  Choose'
        if ($k -match '^(?i)b?$' -or $k -match '^(?i)q$') { return }
        if ($k -match '^(?i)g') {
            $chosen = @($sel.Keys | Where-Object { $sel[$_] })
            [void](Invoke-UfFix $chosen)
            return
        }
        foreach ($n in ($k -split '[\s,]+' | Where-Object { $_ -match '^\d+$' })) {
            $idx = [int]$n - 1
            if ($idx -ge 0 -and $idx -lt $names.Count) { $key = @($names.Keys)[$idx]; $sel[$key] = -not $sel[$key] }
        }
    }
}

# ======================================================================================
#  The console
# ======================================================================================

# ---- PD header ---------------------------------------------------------------------------------------------------
# The pxd logo beside the tool's name, shown when a pxdtek CLI tool starts. The master copy is cli/PdHeader.ps1 in the
# pxdtek repo; each tool carries a copy (they run through irm | iex, so they can't load it). tools/sync-header.ps1
# copies it into them.
# Ten drawings of the logo, from tools/pdlogos.mjs: solid blocks, braille dots, shades and plain ASCII, tilted like the
# logo or upright, the pxd in white and the ring in cyan. They're stored as gzip + base64 so this stays ASCII and
# irm | iex never trips on encoding. Each time, one is picked at random from those that fit the window (braille only
# in Windows Terminal or VS Code, whose fonts have the dots); a window too narrow for any gets a one-line header.
# Nothing is kept between runs: under irm | iex the script scope is the caller's own session.

# A random logo no wider than $Room (@{ Style; Width; Text = lines; Color = lines }), or $null if none fits.
function Get-PdLogo([int]$Room = [int]::MaxValue) {
    $logos = @(
        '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'
    ) -join ''
    $all = @()
    try {
        $gz = New-Object IO.Compression.GZipStream((New-Object IO.MemoryStream(, [Convert]::FromBase64String($logos))), ([IO.Compression.CompressionMode]::Decompress))
        $body = (New-Object IO.StreamReader($gz, [Text.Encoding]::UTF8)).ReadToEnd()
        foreach ($chunk in ($body -split "`n~`n")) {
            $l = $chunk -split "`n"
            $head = $l[0] -split ' '
            $n = [int]$head[2]
            $all += @{ Style = $head[0]; Width = [int]$head[1]; Text = $l[1..$n]; Color = $l[($n + 1)..(2 * $n)] }
        }
    } catch { return $null }
    $dots = [bool]($env:WT_SESSION -or $env:TERM_PROGRAM -eq 'vscode')
    $fit = @($all | Where-Object { ($dots -or $_.Style -ne 'd') -and $_.Width -le $Room })
    if (-not $fit.Count) { return $null }
    $fit[(Get-Random -Maximum $fit.Count)]
}

# Line $Row of a logo in its colours (W the pxd, C the ring, D its faint edge), no newline; -Pad fills it to the
# logo's width. A row past the logo's end writes only the padding.
function Write-PdLogoLine($Logo, [int]$Row, [switch]$Pad) {
    $line = ''; $mask = ''
    if ($Row -ge 0 -and $Row -lt $Logo.Text.Count) { $line = [string]$Logo.Text[$Row]; $mask = [string]$Logo.Color[$Row] }
    $colors = @{ 'W' = 'White'; 'C' = 'Cyan'; 'D' = 'DarkCyan' }
    # one colour run at a time; spaces join whichever run they're in
    $run = ''; $col = 'Cyan'
    for ($k = 0; $k -lt $line.Length; $k++) {
        $c = $col
        if ($line[$k] -ne ' ' -and $k -lt $mask.Length -and $colors.ContainsKey([string]$mask[$k])) { $c = $colors[[string]$mask[$k]] }
        if ($c -ne $col -and $run) { Write-Host $run -NoNewline -ForegroundColor $col; $run = '' }
        $col = $c; $run += $line[$k]
    }
    if ($run) { Write-Host $run -NoNewline -ForegroundColor $col }
    if ($Pad -and $line.Length -lt $Logo.Width) { Write-Host (' ' * ($Logo.Width - $line.Length)) -NoNewline }
}

function Show-PdHeader {
    param([string]$Name, [string]$Version = '', [string[]]$About = @(), [string]$Command = '')
    $text = New-Object System.Collections.Generic.List[object]
    $text.Add(@($Name, 'White'))
    $text.Add(@(((@($Version, 'pxdtek.com') | Where-Object { $_ }) -join '  -  '), 'DarkGray'))
    if ($About) { $text.Add(@('', 'Gray')); foreach ($a in $About) { $text.Add(@($a, 'Gray')) } }
    if ($Command) { $text.Add(@('', 'Gray')); $text.Add(@($Command, 'DarkCyan')) }
    $textWidth = ($text | ForEach-Object { $_[0].Length } | Measure-Object -Maximum).Maximum

    $w = 0
    try { $w = $Host.UI.RawUI.WindowSize.Width } catch {}
    $logo = Get-PdLogo $(if ($w -gt 0) { $w - $textWidth - 7 } else { [int]::MaxValue })

    Write-Host ''
    if (-not $logo) {
        Write-Host '  (pd) ' -NoNewline -ForegroundColor Cyan
        Write-Host $Name -NoNewline -ForegroundColor White
        Write-Host $(if ($Version) { "  $Version" } else { '' }) -ForegroundColor DarkGray
        Write-Host ''
        return
    }
    $rows = $logo.Text.Count
    $top = [Math]::Max(0, [Math]::Floor(($rows - $text.Count) / 2))
    for ($i = 0; $i -lt [Math]::Max($rows, $top + $text.Count); $i++) {
        $j = $i - $top
        $say = $j -ge 0 -and $j -lt $text.Count -and $text[$j][0]
        Write-Host '  ' -NoNewline
        Write-PdLogoLine $logo $i -Pad:$say
        if ($say) { Write-Host ('    ' + $text[$j][0]) -NoNewline -ForegroundColor $text[$j][1] }
        Write-Host ''
    }
    Write-Host ''
}
# ---- end of PD header --------------------------------------------------------------------------------------------

function Start-UfConsole {
    Show-PdHeader -Name 'Update Fixer' -Version '1.0.0' -Command 'irm pxdtek.com/uf|iex'
    if ($script:UfInMemory) { Write-Host '  In-memory: nothing is saved on this PC (the fix''s .old folders are the fix itself).' -ForegroundColor DarkGray }
    if ($script:UfTest) { Write-Host "  TEST MODE: fake Windows tree and services in $($script:UfTest)" -ForegroundColor Magenta }
    if (-not (Test-UfAdmin)) { Write-Host '  Not elevated: diagnosis works; the fix needs an administrator PowerShell.' -ForegroundColor DarkGray }
    Write-Host '  Reading Windows Update''s state (read only)...' -ForegroundColor DarkCyan
    $d = Get-UfDiagnosis
    $show = 'o'
    while (-not $script:UfEof) {
        switch ($show) {
            'o' { Write-UfHeader 'Overview'; $o = New-UfOut; Add-UfOverview $o $d; Write-UfOut $o }
            'h' { Write-UfHeader 'Update history'; $o = New-UfOut; Add-UfHistory $o $d; Write-UfOut $o }
            'a' { Write-UfHeader 'Update history (all)'; $o = New-UfOut; Add-UfHistory $o $d -All; Write-UfOut $o }
            's' { Write-UfHeader 'Services and settings'; $o = New-UfOut; Add-UfServicesView $o $d; Write-UfOut $o }
        }
        $show = ''
        Write-Host ''
        Write-Host '  O overview   H failed updates   A all history   S services and settings   E explain a code' -ForegroundColor DarkGray
        Write-Host '  P look for waiting updates (slow)   C check component store   F fix...   D diagnose again   Q quit' -ForegroundColor DarkGray
        $k = Read-UfKey '  Choose'
        switch -Regex ($k) {
            '^(?i)q$|^$' { return }
            '^(?i)o$' { $show = 'o'; break }
            '^(?i)h$' { $show = 'h'; break }
            '^(?i)a$' { $show = 'a'; break }
            '^(?i)s$' { $show = 's'; break }
            '^(?i)d$' { Write-Host '  Reading again...' -ForegroundColor DarkCyan; $keep = $d; $d = Get-UfDiagnosis; $d.Pending = $keep.Pending; $d.PendingNote = $keep.PendingNote; $d.Store = $keep.Store; $show = 'o'; break }
            '^(?i)p$' {
                Write-Host '  Asking Windows Update which updates are waiting (up to 2 minutes)...' -ForegroundColor DarkCyan
                $r = Get-UfPendingUpdates 120; $d.Pending = $r.List; $d.PendingNote = $r.Note
                Write-Host "  $($r.Note)" -ForegroundColor Gray; $show = 's'; break
            }
            '^(?i)c$' {
                if (-not $script:UfTest -and -not (Test-UfAdmin)) { Write-Host '  Checking the component store needs an administrator PowerShell.' -ForegroundColor Yellow; break }
                Write-Host '  DISM /CheckHealth (read only)...' -ForegroundColor DarkCyan
                $r = Invoke-UfTool 'dism.exe' @('/Online', '/Cleanup-Image', '/CheckHealth')
                $d.Store = Get-UfVerdict 'dism' $r.Exit $r.Lines
                Write-Host "  Component store: $($d.Store[0])" -ForegroundColor $(if ($d.Store[1] -eq 'good') { 'Green' } else { 'Yellow' }); break
            }
            '^(?i)e' {
                $c = ($k -replace '^(?i)e\s*', '')
                if (-not $c) { $c = Read-UfKey '  Error code (e.g. 0x80070002)' }
                Show-UfExplain $c; break
            }
            '^(?i)f$' {
                Invoke-UfFixMenu $d
                if (-not $script:UfEof) { Write-Host '  Reading again...' -ForegroundColor DarkCyan; $keep = $d; $d = Get-UfDiagnosis; $d.Store = $keep.Store; $show = 'o' }
                break
            }
            '^0[xX][0-9a-fA-F]{8}$|^-\d{9,10}$|^[0-9a-fA-F]{8}$' { Show-UfExplain $k; break }
            default { Write-Host "  Not a choice: $k" -ForegroundColor Yellow }
        }
    }
}

function Show-UfExplain([string]$Text) {
    $c = ConvertTo-UfCode $Text
    if ($null -eq $c) { Write-Host "  '$Text' isn't an error code." -ForegroundColor Yellow; return }
    $e = Get-UfExplain $c
    Write-Host ''
    Write-Host "  $(Get-UfHex $c)" -ForegroundColor White
    Write-Host "  What it means: $($e.Meaning)" -ForegroundColor Gray
    Write-Host "  What to do:    $($e.Fix)" -ForegroundColor Gray
    if (-not $e.Known) { Write-Host "  (Not in the table of common codes; a guess from the code's family.)" -ForegroundColor DarkGray }
}

# ======================================================================================
#  Entry
# ======================================================================================

if ($env:OS -ne 'Windows_NT') { Write-Host 'pxd Update Fixer fixes Windows Update, so it runs on Windows only.' -ForegroundColor Yellow; return }

if ($Explain) { Show-UfExplain $Explain; return }

if ($Diagnose -or $Report) {
    $d = Get-UfDiagnosis -WithPending:$Pending
    if ($Report -and -not $script:UfInMemory) {
        [IO.File]::WriteAllText($Report, (Get-UfReportText $d), (New-Object Text.UTF8Encoding($false)))
        Write-Host "  Saved the diagnosis to $Report" -ForegroundColor Green
    } else {
        if ($Report) { Write-Host '  In-memory: the report is shown instead of saved.' -ForegroundColor DarkGray }
        Write-UfHeader 'Overview'; $o = New-UfOut; Add-UfOverview $o $d; Write-UfOut $o
        Write-UfHeader 'Update history'; $o = New-UfOut; Add-UfHistory $o $d; Write-UfOut $o
        Write-UfHeader 'Services and settings'; $o = New-UfOut; Add-UfServicesView $o $d; Write-UfOut $o
    }
    return
}

if ($Fix) {
    Show-PdHeader -Name 'Update Fixer' -Version '1.0.0' -Command 'irm pxdtek.com/uf|iex'
    $r = Invoke-UfFix $Steps -All:$Yes
    if ($null -eq $r) { return }
    return
}

Start-UfConsole
