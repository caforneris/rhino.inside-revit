<#
.SYNOPSIS
    Installs the Carver Rhino.Inside.Revit bundle into %APPDATA%\Autodesk\ApplicationPlugins.

.DESCRIPTION
    Refuses to run while Revit is open. Revit holds the payload DLLs loaded for
    the life of the process, so a copy over a live install either fails on a
    locked file or leaves a half-replaced bundle behind - which then fails to
    load with no useful error.

    The existing bundle is copied to a timestamped .backup-<stamp> folder before
    anything is removed, so a bad build is one Restore-Backup away from undone.

.PARAMETER Source
    Bundle to install. Defaults to carver/artifacts/rhinoinside-revit.bundle.

.PARAMETER RestoreBackup
    Roll back to the most recent backup instead of installing.

.EXAMPLE
    ./Install-CarverBundle.ps1

.EXAMPLE
    ./Install-CarverBundle.ps1 -RestoreBackup
#>
[CmdletBinding()]
param(
    [string] $Source,
    [switch] $RestoreBackup
)

$ErrorActionPreference = 'Stop'

$Plugins = Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins'
$Live    = Join-Path $Plugins 'rhinoinside-revit.bundle'

# ------------------------------------------------------------ guard --------
$revit = Get-Process Revit -ErrorAction SilentlyContinue
if ($revit) {
    Write-Host "Revit is running (pid $($revit.Id -join ', '))." -ForegroundColor Red
    Write-Host "Close Revit and run this again - the payload DLLs are loaded and locked." -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------- rollback -------
if ($RestoreBackup) {
    $backup = Get-ChildItem -Path $Plugins -Directory -Filter 'rhinoinside-revit.bundle.backup-*' |
              Sort-Object Name -Descending | Select-Object -First 1

    if (-not $backup) { throw "No backup found in $Plugins" }

    if (Test-Path $Live) { Remove-Item $Live -Recurse -Force }
    Copy-Item -Path $backup.FullName -Destination $Live -Recurse -Force
    Write-Host "Restored $($backup.Name) -> $Live" -ForegroundColor Green
    exit 0
}

# ----------------------------------------------------------- install -------
if (-not $Source) { $Source = Join-Path $PSScriptRoot 'artifacts\rhinoinside-revit.bundle' }
if (-not (Test-Path $Source)) { throw "Bundle not found: $Source`nRun Build-CarverBundle.ps1 first." }

# A bundle missing a Revit version that the live one has is a silent downgrade:
# that Revit simply stops seeing Rhino.Inside, with nothing in the journal.
if (Test-Path $Live) {
    $liveVersions = (Get-ChildItem (Join-Path $Live 'Contents') -Directory -ErrorAction SilentlyContinue).Name
    $newVersions  = (Get-ChildItem (Join-Path $Source 'Contents') -Directory -ErrorAction SilentlyContinue).Name
    $dropped      = $liveVersions | Where-Object { $_ -notin $newVersions }

    if ($dropped) {
        Write-Host "Refusing to install: this bundle drops Revit $($dropped -join ', ')," -ForegroundColor Red
        Write-Host "which the installed one supports. Rebuild including those versions." -ForegroundColor Red
        exit 1
    }

    $backup = Join-Path $Plugins ("rhinoinside-revit.bundle.backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    Copy-Item -Path $Live -Destination $backup -Recurse -Force
    Write-Host "Backed up -> $(Split-Path -Leaf $backup)" -ForegroundColor Cyan

    Remove-Item -Path $Live -Recurse -Force
}

Copy-Item -Path $Source -Destination $Plugins -Recurse -Force

$files = Get-ChildItem -Recurse -File $Live
Write-Host "Installed $($files.Count) files ($(($files | Where-Object Extension -eq '.pdb').Count) pdb) -> $Live" -ForegroundColor Green
Write-Host ""
Write-Host "Next Revit session writes its teardown trace to:" -ForegroundColor Gray
Write-Host "  $env:LOCALAPPDATA\RhinoInside.Revit\Diagnostics\shutdown-trace.log" -ForegroundColor Gray
