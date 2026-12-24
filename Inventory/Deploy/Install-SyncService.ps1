# Installs (or updates) the online sync service on the SERVER PC (the PC with PostgreSQL). Not on the stations.
#
#   The service "InventorySync" (Inventory - Online sync) sends the shop's data to the online database every
#   Sync:IntervalSeconds. It is installed in <program folder>\Sync and reads the program's appsettings.json and
#   appsettings.local.json (Sync section, ApiKey). Starts with Windows (delayed, after PostgreSQL), runs as
#   Local Service, restarts by itself after a crash. Logs: C:\ProgramData\Inventory\SyncLogs, errors also in the
#   Windows event log (Application, source InventorySync).
#
# Run as administrator, from the Deploy folder of the published program:
#   powershell -ExecutionPolicy Bypass -File Install-SyncService.ps1                   install / update
#   powershell -ExecutionPolicy Bypass -File Install-SyncService.ps1 -Uninstall        remove (logs are kept)
# Parameters:
#   -AppFolder     the program's folder (Inventory.exe, appsettings.json). Default: the folder above Deploy.
#   -SourceFolder  the published service files. Default: <AppFolder>\Sync (already in place: nothing is copied).
# Before: the database has Database\sync_outbox.sql and sync_payload.sql, and appsettings.json has its Sync section.

param(
    [string]$AppFolder = (Split-Path -Parent $PSScriptRoot),
    [string]$SourceFolder,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'InventorySync'
$DisplayName = 'Inventory - Online sync'
$Description = 'Sends the shop data (sales, purchases, stock...) to the online database for the reports, website and mobile app.'
$ExeName     = 'Inventory.SyncService.exe'
$LocalService = '*S-1-5-19'                          # NT AUTHORITY\LOCAL SERVICE, in any Windows language
$LogFolder   = Join-Path $env:ProgramData 'Inventory\SyncLogs'

function Write-Step($text) { Write-Host "-> $text" -ForegroundColor Cyan }

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw 'Run this script as administrator (right-click PowerShell > Run as administrator).' }

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

function Stop-SyncService {
    if ($existing -and $existing.Status -ne 'Stopped') {
        Write-Step "Stopping $ServiceName"
        Stop-Service -Name $ServiceName -Force
        (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
}

# --- Uninstall --------------------------------------------------------------------------------------------
if ($Uninstall) {
    if (-not $existing) { Write-Host "$ServiceName is not installed."; return }
    Stop-SyncService
    Write-Step "Removing $ServiceName"
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed ($LASTEXITCODE)." }
    Write-Host "Removed. The files in $(Join-Path $AppFolder 'Sync') and the logs in $LogFolder are kept." -ForegroundColor Green
    return
}

# --- Install / update -------------------------------------------------------------------------------------
$AppFolder = (Resolve-Path $AppFolder).Path
if (-not (Test-Path (Join-Path $AppFolder 'appsettings.json'))) {
    throw "There is no appsettings.json in $AppFolder. Give the program's folder: -AppFolder 'C:\...'"
}
$Target = Join-Path $AppFolder 'Sync'
if (-not $SourceFolder) { $SourceFolder = $Target }
$SourceFolder = (Resolve-Path $SourceFolder).Path
if (-not (Test-Path (Join-Path $SourceFolder $ExeName))) {
    throw "$ExeName is not in $SourceFolder. Publish it there first: dotnet publish Inventory.SyncService -c Release -o `"$Target`""
}

Stop-SyncService

if ($SourceFolder -ne $Target) {
    Write-Step "Copying the service to $Target"
    New-Item -ItemType Directory -Force -Path $Target | Out-Null
    Copy-Item -Path (Join-Path $SourceFolder '*') -Destination $Target -Recurse -Force
}

Write-Step 'Rights: Local Service reads the program folder, writes the log folder'
& icacls.exe $AppFolder /grant "${LocalService}:(OI)(CI)RX" /T /C /Q | Out-Null
New-Item -ItemType Directory -Force -Path $LogFolder | Out-Null
& icacls.exe $LogFolder /grant "${LocalService}:(OI)(CI)M" /T /C /Q | Out-Null

if (-not [Diagnostics.EventLog]::SourceExists($ServiceName)) {
    Write-Step 'Event log source'
    [Diagnostics.EventLog]::CreateEventSource($ServiceName, 'Application')
}

$binPath = "`"$(Join-Path $Target $ExeName)`" --settings `"$AppFolder`""
if ($existing) {
    Write-Step "Updating $ServiceName"
    & sc.exe config $ServiceName binPath= $binPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed ($LASTEXITCODE)." }
} else {
    Write-Step "Creating $ServiceName"
    New-Service -Name $ServiceName -BinaryPathName $binPath -DisplayName $DisplayName -Description $Description -StartupType Automatic | Out-Null
}

# Delayed start, Local Service, restart 1 minute after a crash (counter reset after a day)
& sc.exe config $ServiceName start= delayed-auto obj= 'NT AUTHORITY\LocalService' password= '' | Out-Null
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
& sc.exe description $ServiceName $Description | Out-Null

# Start after the local PostgreSQL service when there is one
$pg = Get-Service -Name 'postgresql*' -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
if ($pg) {
    Write-Step "Starts after $($pg.Name)"
    & sc.exe config $ServiceName depend= $pg.Name | Out-Null
} else {
    Write-Host '   No PostgreSQL service found on this PC: no start order set.' -ForegroundColor Yellow
}

Write-Step "Starting $ServiceName"
Start-Service -Name $ServiceName
Start-Sleep -Seconds 3
$state = (Get-Service -Name $ServiceName).Status
Write-Host ''
Write-Host "$DisplayName is $state." -ForegroundColor Green
Write-Host "Settings: $(Join-Path $AppFolder 'appsettings.json') (Sync) and appsettings.local.json (Sync:ApiKey)"
Write-Host "Logs:     $LogFolder"
