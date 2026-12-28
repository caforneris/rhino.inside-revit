<#
.SYNOPSIS
    Resolves a Revit crash dump to a managed stack using SOS via dotnet-dump.

.DESCRIPTION
    Revit ships two very different dumps and only one of them is worth opening.

    The Autodesk CER dump (%LOCALAPPDATA%\Autodesk\CER\<id>\<report>\*.dmp.zip)
    is a minimal dump: one thread, ~12 KB of stack, no CLR heap. SOS cannot walk
    a managed stack out of it, so a crash in JIT compiled code resolves to
    nothing but a raw address.

    The dump this repo captures for itself
    (%LOCALAPPDATA%\RhinoInside.Revit\Diagnostics\rir-crash-*.dmp, written by
    Diagnostics.ShutdownTrace) includes private read/write memory, which carries
    the managed heap. That is the one SOS can name methods from.

    Point this at either; it will tell you which kind it got.

.PARAMETER Dump
    Path to a .dmp. Defaults to the newest dump ShutdownTrace has captured.

.PARAMETER Commands
    SOS commands to run. The defaults cover the crash-on-exit case: which
    threads exist, what the faulting one was doing, and what the managed stack
    looked like with arguments and locals.

.EXAMPLE
    ./Analyze-Dump.ps1
    Analyzes the newest self-captured dump.

.EXAMPLE
    ./Analyze-Dump.ps1 -Dump C:\path\to\rir-crash-54596-20260831-155630.dmp
#>
[CmdletBinding()]
param(
    [string]   $Dump,
    [string[]] $Commands = @(
        'clrthreads',
        'clrstack -a',
        'dumpstack',
        'analyzeoom',
        'eeversion'
    )
)

$ErrorActionPreference = 'Stop'

$DiagnosticsDir = Join-Path $env:LOCALAPPDATA 'RhinoInside.Revit\Diagnostics'

# ------------------------------------------------------------- locate ------
if (-not $Dump) {
    $newest = Get-ChildItem -Path $DiagnosticsDir -Filter '*.dmp' -ErrorAction SilentlyContinue |
              Sort-Object LastWriteTime -Descending |
              Select-Object -First 1

    if (-not $newest) {
        Write-Host "No dump found in $DiagnosticsDir" -ForegroundColor Yellow
        Write-Host ""
        Write-Host "That folder fills up when Revit next crashes on exit with this build" -ForegroundColor Gray
        Write-Host "installed. Pass -Dump to analyze an Autodesk CER dump instead, but see" -ForegroundColor Gray
        Write-Host "the note in this script about what CER dumps cannot tell you." -ForegroundColor Gray
        exit 1
    }

    $Dump = $newest.FullName
}

if (-not (Test-Path $Dump)) { throw "Dump not found: $Dump" }

$dumpItem = Get-Item $Dump
Write-Host "Dump:  $($dumpItem.FullName)" -ForegroundColor Cyan
Write-Host "Size:  $([math]::Round($dumpItem.Length / 1MB, 1)) MB" -ForegroundColor Cyan
Write-Host "Taken: $($dumpItem.LastWriteTime)" -ForegroundColor Cyan

# A minimal CER dump is a few MB and has no heap; ours runs to hundreds.
if ($dumpItem.Length -lt 60MB) {
    Write-Host ""
    Write-Host "This dump is small enough to be a minimal one (likely Autodesk CER)." -ForegroundColor Yellow
    Write-Host "SOS will probably not resolve a managed stack from it. Prefer a dump" -ForegroundColor Yellow
    Write-Host "from $DiagnosticsDir." -ForegroundColor Yellow
}

# ------------------------------------------------------------- tooling -----
$dotnetDump = Get-Command dotnet-dump -ErrorAction SilentlyContinue
if (-not $dotnetDump) {
    $candidate = Join-Path $env:USERPROFILE '.dotnet\tools\dotnet-dump.exe'
    if (Test-Path $candidate) {
        $dotnetDump = $candidate
    } else {
        Write-Host ""
        Write-Host "dotnet-dump not found. Install it with:" -ForegroundColor Yellow
        Write-Host "  dotnet tool install -g dotnet-dump" -ForegroundColor Gray
        exit 1
    }
} else {
    $dotnetDump = $dotnetDump.Source
}

# ------------------------------------------------------------- analyze -----
# Symbols come from the PDBs beside the payload (Build-CarverBundle ships them)
# and, for the runtime itself, from the Microsoft symbol server.
$arguments = @('analyze', $Dump)
foreach ($command in @('setsymbolserver -ms') + $Commands + @('exit')) {
    $arguments += '-c'
    $arguments += $command
}

Write-Host ""
Write-Host "Running: dotnet-dump analyze with $($Commands.Count) SOS command(s)" -ForegroundColor Cyan
Write-Host ("-" * 78) -ForegroundColor DarkGray

& $dotnetDump @arguments

Write-Host ("-" * 78) -ForegroundColor DarkGray
Write-Host ""
Write-Host "Read the breadcrumb trace alongside this:" -ForegroundColor Gray
Write-Host "  $DiagnosticsDir\shutdown-trace.log" -ForegroundColor Gray
Write-Host "The last line before the fault is the teardown step that did not survive." -ForegroundColor Gray
