# Builds the native installer with MSVC, statically linked CRT (/MT): no .NET, no VC++ redistributable.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$Out
)
$ErrorActionPreference = "Stop"
if ($Version -notmatch '^(\d{4})\.(\d{2})\.(\d{2})\.(\d{2,})$') { throw "Version '$Version' is not YYYY.MM.DD.BB" }
$major = [int]$Matches[1]
$minor = [int]$Matches[2]
$build = [int]$Matches[3]
$rev = [int]$Matches[4]

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found" }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw "MSVC toolset not found" }
$vcvars = Join-Path $vs "VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found at $vcvars" }

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $here
$txt = Join-Path $repo "src\AssetNames.txt"
$hdr = Join-Path $repo "src\asset-names.h"
if (-not (Test-Path $txt)) { throw "src/AssetNames.txt not found" }
$h = @("/* Generated from src/AssetNames.txt. Do not edit by hand; run scripts/gen-asset-names.py. */", "#pragma once", "")
Get-Content $txt | ForEach-Object {
    $line = $_.Trim()
    if (-not $line -or $line.StartsWith("#") -or ($line.IndexOf("=") -lt 0)) { return }
    $parts = $line.Split("=", 2)
    $h += "#define SLZX_$($parts[0].Trim()) `"$($parts[1].Trim())`""
}
$h += ""
[IO.File]::WriteAllText($hdr, (($h -join "`n") + "`n"))
Write-Host "wrote $hdr from AssetNames.txt"

# Release-feed logic tests (installer/tests): run before building; a failure stops the build.
$objDir = Join-Path $env:TEMP "steamlzxtray-installer-obj"
New-Item -ItemType Directory -Force $objDir | Out-Null
$testExe = Join-Path $objDir "release_logic_tests.exe"
cmd /c "call `"$vcvars`" >nul && cl /nologo /W3 /D_CRT_SECURE_NO_WARNINGS /Fo`"$objDir\\`" `"$here\tests\release_logic_tests.c`" `"$here\release_logic.c`" /Fe:`"$testExe`""
if ($LASTEXITCODE -ne 0) { throw "release logic tests failed to build (exit $LASTEXITCODE)" }
& $testExe
if ($LASTEXITCODE -ne 0) { throw "release logic tests failed (exit $LASTEXITCODE)" }

$outDir = Split-Path -Parent $Out
if ($outDir) { New-Item -ItemType Directory -Force $outDir | Out-Null }
$res = Join-Path $env:TEMP "steamlzxtray-installer.res"
# cmd quoting: pass defines without nested PowerShell interpolation issues
$cmd = @"
call `"$vcvars`" && rc /nologo /d VER_MAJOR=$major /d VER_MINOR=$minor /d VER_BUILD=$build /d VER_REV=$rev /d VER_STR=\`"$Version\`" /fo `"$res`" `"$here\bootstrap.rc`" && cl /nologo /O1 /MT /W3 /Gy /Gw /GL /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /Fo`"$objDir\\`" `"$here\bootstrap.c`" `"$here\release_logic.c`" /Fe:`"$Out`" /link `"$res`" winhttp.lib bcrypt.lib version.lib advapi32.lib user32.lib kernel32.lib /INCREMENTAL:NO /OPT:REF /OPT:ICF /LTCG /SUBSYSTEM:WINDOWS
"@
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "installer build failed with exit $LASTEXITCODE" }
if (-not (Test-Path $Out)) { throw "installer was not produced at $Out" }

$imports = cmd /c "`"$vcvars`" >nul && dumpbin /imports `"$Out`""
if ($LASTEXITCODE -ne 0) { throw "dumpbin /imports failed" }
Write-Host $imports
$dllLines = @()
foreach ($line in ($imports -split "`r?`n")) {
    if ($line -match '(?i)(?:DLL Name:\s*)?([A-Za-z0-9_\-]+\.dll)\s*$') { $dllLines += $Matches[1] }
}
Write-Host "Imported DLLs: $($dllLines -join ', ')"
$forbidden = [regex]'(?i)^(hostfxr|coreclr|hostpolicy|mscoree|vcruntime\d*|msvcp\d+)\.dll$'
$hits = $dllLines | Where-Object { $_ -match $forbidden }
if ($hits) { throw "installer has a forbidden import (NET or VC runtime): $($hits -join ', ')" }
Write-Host "OK: $Out has no hostfxr/coreclr/hostpolicy/mscoree/vcruntime/msvcp imports"
$vi = (Get-Item $Out).VersionInfo
Write-Host "Installer ProductVersion=$($vi.ProductVersion) FileVersion=$($vi.FileVersion) Comments=$($vi.Comments)"
