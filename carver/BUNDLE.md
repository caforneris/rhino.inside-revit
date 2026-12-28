# Carver ApplicationPlugins bundle

How Carver ships Rhino.Inside.Revit, and the one constraint that makes the
layout non-negotiable.

## Why this exists

Upstream ships a **per-Revit-version WiX MSI** (`src/RhinoInside.Revit.Setup`).
Carver instead deploys an Autodesk **ApplicationPlugins bundle** to
`%APPDATA%\Autodesk\ApplicationPlugins\rhinoinside-revit.bundle`, installed by
`carver-installer/rhinoInsideRevitInstall/`.

One bundle carries **all** supported Revit versions. We do not ship one bundle
per Revit version.

## The constraint

`RhinoInside.Revit.dll` is compiled **once per Revit version**. The target
version is baked in at compile time via the `REVIT_20xx` constant
(`src/RevitAPI.targets` sets it from the build configuration), which selects
`MinimumRevitVersion` in `src/Distribution.cs`:

```csharp
#if REVIT_2026
    public static readonly Version MinimumRevitVersion = new Version(2026, 0);
#elif REVIT_2025
    public static readonly Version MinimumRevitVersion = new Version(2025, 0);
```

At startup `src/RhinoInside.Revit/Core.cs` compares on **exact major version**,
not a floor:

```csharp
if (RevitVersion.Major != Distribution.MinimumRevitVersion.Major)
{
    app.Services.WriteJournalComment($"Expected Revit version is ({Distribution.MinimumRevitVersion}) or above!!", ...);
    return ARUI.Result.Cancelled;
}
```

**Therefore a single payload folder can serve exactly one Revit major version.**
A 2026 build does not run on Revit 2025 — it is refused outright, regardless of
what `PackageContents.xml` advertises.

## Required layout

The payload is nested per Revit version, and `PackageContents.xml` declares one
`<Components>` block per version. `RuntimeRequirements` pins each block to a
single series (`SeriesMin` == `SeriesMax`), so Revit only ever loads the folder
built for it:

```
rhinoinside-revit.bundle/
  PackageContents.xml
  Contents/
    2025/
      RhinoInside.Revit.addin
      RhinoInside.Revit.Loader.dll
      R8/                          <- Release-2025-R8 payload
    2026/
      RhinoInside.Revit.addin
      RhinoInside.Revit.Loader.dll
      R8/                          <- Release-2026-R8 payload
```

This needs **no source changes**. The Loader already probes relative to its own
assembly location (`src/RhinoInside.Revit.Loader/Loader.cs`):

```csharp
var directory = Path.GetDirectoryName(assembly.Location);
var path = Path.Combine(directory, $"R{distribution.MajorVersion}", "RhinoInside.Revit.AddIn.dll");
```

Because each version folder contains its own `Loader.dll`, `R8/` resolves
correctly inside it. Note the `R8` here is the **Rhino** major version, not
Revit — that is why a separate Revit dimension had to be added above it.

## Do not do this

**Do not flatten the payload back to a single `Contents/R8/`.** It looks
harmless — the bundle still installs, and whichever Revit version matches the
compiled payload still works perfectly. Every other version silently fails with
only a journal line to show for it:

```
' 0:< Expected Revit version is (2026.0) or above!!
' 0:< API_ERROR { Starting External Application: Rhino.Inside, ... }
```

Nothing surfaces in the Revit UI. This exact regression shipped once already:
a flat `Contents/R8/` was refreshed to the 2026 build while
`PackageContents.xml` still advertised `SeriesMin="R2025" SeriesMax="R2026"`,
so Revit 2025 dutifully loaded the bundle and the payload then rejected it.

Likewise, **do not widen a `<Components>` block to span versions**
(`SeriesMin="R2025" SeriesMax="R2026"`). The manifest range must match what the
payload in that folder actually accepts, which is always exactly one version.

## Building

```powershell
./carver/Build-CarverBundle.ps1                       # Revit 2025, 2026 + 2027
./carver/Build-CarverBundle.ps1 -SkipBuild            # assemble from existing bin/
./carver/Build-CarverBundle.ps1 -RevitVersions 2025,2026,2027
```

Output lands in `carver/artifacts/rhinoinside-revit.bundle`. Copy it over
`carver-installer/rhinoInsideRevitInstall/rhinoinside-revit.bundle` to ship it.

Build configurations, for reference:

| Project | Configuration |
|---|---|
| `RhinoInside.Revit.AddIn`, `.GH`, `RhinoInside.Revit`, `.External` | `Release-<revit>-R8` |
| `RhinoInside.Revit.Loader` | `Release-<revit>` (no `-R8` suffix) |
| `RhinoInside.Revit.Native` | `x64/Release` (C++, version-independent, built once) |

Revit 2025 and 2026 target `net8.0-windows`, Revit 2027 `net10.0-windows`. If a future Revit changes the
TFM, add it to `$TargetFrameworks` in the build script.

## Adding a new Revit version

1. Confirm `src/RevitAPI.targets` and `src/Distribution.cs` handle the version,
   and that `Release-<version>-R8` exists in `src/Directory.Build.props`.
2. Run `./carver/Build-CarverBundle.ps1 -RevitVersions 2025,2026,<new>`.
3. Verify **every** listed version launches — a regression in one version is
   invisible from any other. Check the journal at
   `%LOCALAPPDATA%\Autodesk\Revit\Autodesk Revit <version>\Journals` for
   `API_SUCCESS { Starting External Application: Rhino.Inside ... }`.
