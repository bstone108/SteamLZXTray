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
$outDir = Split-Path -Parent $Out
if ($outDir) { New-Item -ItemType Directory -Force $outDir | Out-Null }
$res = Join-Path $env:TEMP "steamlzxtray-installer.res"
# cmd quoting: pass defines without nested PowerShell interpolation issues
$cmd = @"
call `"$vcvars`" && rc /nologo /d VER_MAJOR=$major /d VER_MINOR=$minor /d VER_BUILD=$build /d VER_REV=$rev /d VER_STR=\`"$Version\`" /fo `"$res`" `"$here\bootstrap.rc`" && cl /nologo /O2 /MT /W3 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN `"$here\bootstrap.c`" /Fe:`"$Out`" /link `"$res`" winhttp.lib bcrypt.lib version.lib advapi32.lib user32.lib shell32.lib shlwapi.lib gdi32.lib comctl32.lib kernel32.lib /SUBSYSTEM:WINDOWS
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
