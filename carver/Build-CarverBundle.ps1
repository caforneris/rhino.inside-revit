<#
.SYNOPSIS
    Builds the Carver ApplicationPlugins bundle for Rhino.Inside.Revit,
    containing every supported Revit version in a single bundle.

.DESCRIPTION
    Upstream Rhino.Inside.Revit ships a per-Revit-version WiX MSI
    (src/RhinoInside.Revit.Setup). Carver instead deploys an Autodesk
    ApplicationPlugins bundle to %APPDATA%\Autodesk\ApplicationPlugins.

    A single build of RhinoInside.Revit.dll only ever accepts ONE Revit major
    version -- see carver/BUNDLE.md for the full explanation. The payload must
    therefore be nested per Revit version, and PackageContents.xml declares one
    <Components> block per version so Revit selects the matching folder:

        <bundle>/
          PackageContents.xml
          Contents/2025/{RhinoInside.Revit.addin, Loader.dll, R8/...}
          Contents/2026/{RhinoInside.Revit.addin, Loader.dll, R8/...}

    Do NOT flatten this back to a single Contents/R8 folder. Doing so silently
    breaks every Revit version except the one the payload was compiled for.

.PARAMETER RevitVersions
    Revit versions to include. Each must have matching build configurations
    (Release-<version>-R8 for the managed projects, Release-<version> for the
    Loader).

.PARAMETER RhinoVersion
    Rhino major version the payload targets. Selects the R<n> subfolder name
    and the -R8 build configuration suffix.

.PARAMETER OutputPath
    Directory to write the .bundle into. Defaults to carver/artifacts under the
    repository root.

.PARAMETER SkipBuild
    Assemble the bundle from existing bin/ output without invoking a build.

.PARAMETER NoSymbols
    Leave the .pdb files out of the payload. They ship by default so a crash
    dump can be resolved to file and line -- see the symbols note below.

.EXAMPLE
    ./Build-CarverBundle.ps1
    Builds Revit 2025, 2026 and 2027 and writes carver/artifacts/rhinoinside-revit.bundle

.EXAMPLE
    ./Build-CarverBundle.ps1 -RevitVersions 2025,2026,2027 -SkipBuild
#>
[CmdletBinding()]
param(
    [string[]] $RevitVersions = @('2025', '2026', '2027'),
    [string]   $RhinoVersion  = '8',
    [string]   $OutputPath,
    [switch]   $SkipBuild,
    [switch]   $NoSymbols
)

$ErrorActionPreference = 'Stop'

$RepoRoot   = Split-Path -Parent $PSScriptRoot
$SrcRoot    = Join-Path $RepoRoot 'src'
$Solution   = Join-Path $SrcRoot  'RhinoInside.Revit.sln'
$RhinoDir   = "R$RhinoVersion"

if (-not $OutputPath) { $OutputPath = Join-Path $PSScriptRoot 'artifacts' }
$BundleRoot = Join-Path $OutputPath 'rhinoinside-revit.bundle'

# As in src/RevitAPI.targets: Revit 2025 and 2026 run on .NET 8, Revit 2027 on .NET 10.
$TargetFrameworks = @{ '2025' = 'net8.0-windows'; '2026' = 'net8.0-windows'; '2027' = 'net10.0-windows' }

# Native is C++ and is neither Revit- nor Rhino-version specific, so it is
# built once and shared by every version folder.
$NativeDll = Join-Path $SrcRoot "RhinoInside.Revit.Native\bin\x64\Release\RhinoInside.Revit.Native.dll"
$Manifest  = Join-Path $SrcRoot 'RhinoInside.Revit.Setup\opennurbs_private.manifest'
$AddinFile = Join-Path $SrcRoot 'RhinoInside.Revit.Loader\Properties\RhinoInside.Revit.addin'

function Get-OutDir {
    param([string] $Project, [string] $Configuration)
    $revit = [regex]::Match($Configuration, '20\d\d').Value
    if (-not $TargetFrameworks[$revit]) { throw "No target framework is listed for Revit $revit." }
    Join-Path $SrcRoot "$Project\bin\$Configuration\$($TargetFrameworks[$revit])"
}

function Copy-Required {
    param([string] $Source, [string] $Destination)
    if (-not (Test-Path $Source)) {
        throw "Required build output missing: $Source`nBuild it first, or drop -SkipBuild."
    }
    Copy-Item -Path $Source -Destination $Destination -Force
}

# ---------------------------------------------------------------- build ----
if (-not $SkipBuild) {
    foreach ($revit in $RevitVersions) {
        Write-Host "Building Revit $revit ..." -ForegroundColor Cyan

        # Build the managed payload projects directly rather than the solution.
        # The solution configurations are named "Release-R8|<revit>" and map to
        # the per-project "Release-<revit>-R8" configurations, so passing the
        # project name to the solution fails with MSB4126. The solution config
        # also includes RhinoInside.Revit.Native (C++), which the dotnet CLI
        # cannot build; the script takes that DLL prebuilt from bin\x64\Release.
        # AddIn and GH reference RhinoInside.Revit and RhinoInside.Revit.External,
        # so those two builds cover the whole managed payload.
        foreach ($project in @('RhinoInside.Revit.AddIn', 'RhinoInside.Revit.GH')) {
            & dotnet build (Join-Path $SrcRoot "$project\$project.csproj") `
                -c "Release-$revit-$RhinoDir" -v minimal
            if ($LASTEXITCODE -ne 0) { throw "Build failed for $project Release-$revit-$RhinoDir" }
        }

        & dotnet build (Join-Path $SrcRoot 'RhinoInside.Revit.Loader\RhinoInside.Revit.Loader.csproj') `
            -c "Release-$revit" -v minimal
        if ($LASTEXITCODE -ne 0) { throw "Build failed for Loader Release-$revit" }
    }
}

# ------------------------------------------------------------- assemble ----
if (Test-Path $BundleRoot) { Remove-Item $BundleRoot -Recurse -Force }
New-Item -ItemType Directory -Path $BundleRoot -Force | Out-Null

foreach ($revit in $RevitVersions) {
    Write-Host "Assembling Contents/$revit ..." -ForegroundColor Cyan

    $versionDir = Join-Path $BundleRoot "Contents\$revit"
    $payloadDir = Join-Path $versionDir $RhinoDir
    New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null

    $addInOut  = Get-OutDir 'RhinoInside.Revit.AddIn'  "Release-$revit-$RhinoDir"
    $ghOut     = Get-OutDir 'RhinoInside.Revit.GH'     "Release-$revit-$RhinoDir"
    $loaderOut = Get-OutDir 'RhinoInside.Revit.Loader' "Release-$revit"

    # Stage 1: the Loader sits beside the R<n> folder and probes it at runtime
    # (RhinoInside.Revit.AddIn/Loader.cs -- Path.Combine(directory, "R{n}", ...)),
    # which is precisely why per-version nesting works with no code change.
    Copy-Required (Join-Path $loaderOut 'RhinoInside.Revit.Loader.dll') $versionDir

    # The repo template targets the MSI layout, where the Loader lives in a
    # RhinoInside.Revit subfolder. In the bundle it sits beside the .addin, so
    # the Assembly element must be the bare file name -- otherwise Revit cannot
    # resolve it and the add-in silently fails to load.
    $addinXml = [xml](Get-Content $AddinFile)
    $addinXml.RevitAddIns.AddIn.Assembly = 'RhinoInside.Revit.Loader.dll'
    $addinXml.Save((Join-Path $versionDir 'RhinoInside.Revit.addin'))

    # Stage 2: the version-specific payload
    foreach ($file in @(
        'RhinoInside.Revit.AddIn.dll',
        'RhinoInside.Revit.dll',
        'RhinoInside.Revit.External.dll',
        'RhinoInside.Revit.xml',
        'Lokad.ILPack.dll'
    )) {
        Copy-Required (Join-Path $addInOut $file) $payloadDir
    }

    Copy-Required (Join-Path $ghOut 'RhinoInside.Revit.GH.gha') $payloadDir
    Copy-Required $NativeDll $payloadDir
    Copy-Required $Manifest  $payloadDir

    # Stage 3: symbols. Release builds set <DebugType>full</DebugType>
    # (src/Directory.Build.props), so these are real Windows PDBs.
    #
    # SOS names the faulting managed method from assembly metadata alone, but
    # only a PDB turns that into a file and line number -- and only if the PDB
    # is findable when the dump is opened. Shipping them beside the payload
    # means a dump stays readable after the build tree is cleaned or the
    # bundle is copied to another machine. Omit with -NoSymbols for a release
    # where the extra ~15 MB matters.
    if (-not $NoSymbols) {
        foreach ($pdb in @(
            (Join-Path $loaderOut 'RhinoInside.Revit.Loader.pdb')
        )) {
            if (Test-Path $pdb) { Copy-Item -Path $pdb -Destination $versionDir -Force }
        }

        foreach ($name in @(
            'RhinoInside.Revit.AddIn',
            'RhinoInside.Revit',
            'RhinoInside.Revit.External'
        )) {
            $pdb = Join-Path $addInOut "$name.pdb"
            if (Test-Path $pdb) { Copy-Item -Path $pdb -Destination $payloadDir -Force }
        }

        $ghPdb = Join-Path $ghOut 'RhinoInside.Revit.GH.pdb'
        if (Test-Path $ghPdb) { Copy-Item -Path $ghPdb -Destination $payloadDir -Force }

        $nativePdb = [IO.Path]::ChangeExtension($NativeDll, '.pdb')
        if (Test-Path $nativePdb) { Copy-Item -Path $nativePdb -Destination $payloadDir -Force }
    }
}

# ------------------------------------------------ PackageContents.xml ------
# One <Components> block per Revit version. RuntimeRequirements pins each block
# to a single series so Revit loads only the payload compiled for it.
$components = foreach ($revit in $RevitVersions) {
@"
	<Components Description="Revit $revit">
		<RuntimeRequirements OS="Win64" Platform="Revit" SeriesMin="R$revit" SeriesMax="R$revit"/>
		<ComponentEntry AppName="Rhino.Inside.Revit" ModuleName="./Contents/$revit/RhinoInside.Revit.addin"/>
	</Components>
"@
}

$packageContents = @"
<?xml version="1.0" encoding="utf-8"?>
<ApplicationPackage SchemaVersion="1.0" AutodeskProduct="Revit" ProductType="Application" Name="Rhino.Inside.Revit" AppVersion="1.36" Description="Rhino.Inside.Revit - Run Rhino and Grasshopper inside Autodesk Revit" Author="McNeel" ProductCode="{02EFF7F0-4921-4FD3-91F6-A87B6BA9BF74}" UpgradeCode="{02EFF7F0-4921-4FD3-91F6-A87B6BA9BF75}">
	<CompanyDetails Name="Robert McNeel and Associates" Email="tech@mcneel.com" Url="https://www.rhino3d.com/inside/revit/"/>
$($components -join "`n")
</ApplicationPackage>
"@

$xmlPath = Join-Path $BundleRoot 'PackageContents.xml'
[System.IO.File]::WriteAllText($xmlPath, $packageContents, (New-Object System.Text.UTF8Encoding $false))

Write-Host ""
Write-Host "Bundle written to $BundleRoot" -ForegroundColor Green
Write-Host "Revit versions: $($RevitVersions -join ', ')" -ForegroundColor Green
Write-Host ""
Write-Host "To install locally, copy it to:" -ForegroundColor Gray
Write-Host "  $env:APPDATA\Autodesk\ApplicationPlugins\" -ForegroundColor Gray
