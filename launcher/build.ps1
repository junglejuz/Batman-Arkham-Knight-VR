<#
  Builds AKVR-Launcher.exe: one small exe for Windows 10/11 x64, nothing to install (.NET Framework 4.8 is part of
  Windows). Needs only the C# compiler that comes with Visual Studio or its Build Tools (any 2019+); no .NET SDK,
  no NuGet, no XAML compiler (the UI is built in code; its templates are XAML text parsed at start).

  Usage:  powershell -ExecutionPolicy Bypass -File launcher\build.ps1 [-Out <folder>] [-Csc <path to csc.exe>]
#>
param([string]$Out = (Join-Path $PSScriptRoot 'bin'), [string]$Csc)

$ErrorActionPreference = 'Stop'
$Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)   # csc gets an absolute path
$src = Join-Path $PSScriptRoot 'src'
$obj = Join-Path $PSScriptRoot 'obj'
New-Item -ItemType Directory -Force -Path $Out, $obj | Out-Null

# ---- the compiler: Roslyn from Visual Studio / Build Tools (C# 7.3+ is needed; the csc in Windows is C# 5) ----------
if (-not $Csc) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $Csc = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1
    }
}
if (-not $Csc) {
    $Csc = Get-ChildItem -Path "${env:ProgramFiles}\Microsoft Visual Studio", "${env:ProgramFiles(x86)}\Microsoft Visual Studio" -Filter csc.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\Roslyn\\csc\.exe$' } | Sort-Object { $_.VersionInfo.FileVersion } -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Csc -or -not (Test-Path $Csc)) { throw 'No Roslyn csc.exe found. Install Visual Studio Build Tools (C# compiler), or pass -Csc.' }
Write-Host "compiler: $Csc"

# ---- .NET Framework 4.8 implementation assemblies (present on every Windows 10/11) -------------------------------
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$refs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Xml.dll', 'System.Xaml.dll', 'System.Drawing.dll',
          'System.Windows.Forms.dll', 'System.Web.Extensions.dll', 'System.IO.Compression.dll',
          'System.IO.Compression.FileSystem.dll', 'Microsoft.CSharp.dll',
          'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\WindowsBase.dll') | ForEach-Object { Join-Path $fx $_ }
foreach ($r in $refs) { if (-not (Test-Path $r)) { throw "missing reference: $r" } }

# ---- build stamp ---------------------------------------------------------------------------------------------------
$commit = 'dev'
try {
    $c = (& git -C $PSScriptRoot rev-parse --short HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $c) { $commit = $c.Trim() }
    $dirty = (& git -C $PSScriptRoot status --porcelain -- . 2>$null)
    if ($dirty) { $commit += '+' }
} catch { }
if ($env:GITHUB_SHA) { $commit = $env:GITHUB_SHA.Substring(0, 7) }
@"
namespace AkvrLauncher { internal static class BuildStamp { public const string Commit = "$commit"; } }
"@ | Set-Content -Encoding UTF8 (Join-Path $obj 'BuildStamp.cs')

# ---- icon ----------------------------------------------------------------------------------------------------------
$ico = Join-Path $PSScriptRoot 'assets\akvr.ico'
if (-not (Test-Path $ico)) { & (Join-Path $PSScriptRoot 'tools\make-icon.ps1') -Out $ico }

# ---- compile -------------------------------------------------------------------------------------------------------
$files = @(Get-ChildItem $src -Filter *.cs -Recurse | ForEach-Object FullName) + (Join-Path $obj 'BuildStamp.cs')
$exe = Join-Path $Out 'AKVR-Launcher.exe'
$rsp = Join-Path $obj 'csc.rsp'
$lines = @('/nologo', '/nostdlib+', '/target:winexe', '/platform:x64', '/optimize+', '/langversion:7.3',
           '/deterministic+', '/utf8output', '/warn:4', '/nowarn:1591',
           "/out:`"$exe`"", "/win32icon:`"$ico`"", "/win32manifest:`"$(Join-Path $PSScriptRoot 'app.manifest')`"") +
         ($refs | ForEach-Object { "/reference:`"$_`"" }) + ($files | ForEach-Object { "`"$_`"" })
$lines | Set-Content -Encoding UTF8 $rsp
& $Csc /noconfig "@$rsp"
if ($LASTEXITCODE -ne 0) { throw "compile failed ($LASTEXITCODE)" }
$fi = Get-Item $exe
Write-Host ("built {0} ({1:N0} KB, commit {2})" -f $fi.FullName, ($fi.Length / 1KB), $commit) -ForegroundColor Green
