<#
.SYNOPSIS
  On-demand Windows Performance Recorder capture (sampled CPU with call stacks) for stutter investigations.

.DESCRIPTION
  Run it while the game is in the scene that stutters. Records -Seconds of sampled CPU data with
  call stacks (tools\akvr_cpu_sampling.wprp, kept in memory) and saves <workspace>\run-reports\perf-traces\akvr-<time>.etl,
  which opens in Windows Performance Analyzer (WPA). It then writes <same name>-cpu.txt: CPU
  samples of BatmanAK.exe by module and function (xperf), using <workspace>\symbols for our DLLs.
  WPR needs an elevated (Administrator) PowerShell. Nothing is written to the game folder.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\akvr_perf_trace.ps1 -Seconds 20
.EXAMPLE
  # Re-run only the CPU summary of an existing trace:
  powershell -ExecutionPolicy Bypass -File tools\akvr_perf_trace.ps1 -Analyze run-reports\perf-traces\akvr-....etl
#>
[CmdletBinding()]
param(
    [int]$Seconds = 20,
    [int]$DelaySeconds = 0,
    [string]$Analyze = '',
    [string]$Workspace = ''
)
$ErrorActionPreference = 'Stop'
# PowerShell 5 leaves $PSScriptRoot empty inside param() defaults, so resolve it here.
if (-not $Workspace) { $Workspace = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
$wpt = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Windows Performance Toolkit'
$wprPath = Join-Path $wpt 'wpr.exe'
$xperf = Join-Path $wpt 'xperf.exe'

function Write-CpuSummary([string]$etl) {
    if (-not (Test-Path -LiteralPath $xperf)) { Write-Warning 'xperf.exe not found; open the trace in WPA instead.'; return }
    $t = Join-Path (Split-Path -Parent $etl) 'tmp'; New-Item -ItemType Directory -Force -Path $t | Out-Null
    $env:TEMP = $t; $env:TMP = $t   # xperf's scratch files on the trace's drive, not C:
    # Our archived DLL+PDB folders first, then Microsoft's symbol server (cached on the workspace drive, not C:).
    $dirs = @()
    $sym = Join-Path $Workspace 'symbols'
    if (Test-Path -LiteralPath $sym) { $dirs = @(Get-ChildItem -LiteralPath $sym -Directory | ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory } | ForEach-Object FullName) }
    $env:_NT_SYMBOL_PATH = (($dirs + ('srv*' + (Join-Path $Workspace 'symcache') + '*https://msdl.microsoft.com/download/symbols')) -join ';')
    $out = [IO.Path]::ChangeExtension($etl, $null).TrimEnd('.') + '-cpu.txt'
    Write-Host 'Summarising CPU samples (first run downloads Windows symbols; can take a few minutes)...'
    & $xperf -i $etl -symbols -o $out -a profile -detail -process BatmanAK.exe
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $out)) {
        & $xperf -i $etl -symbols -o $out -a profile -detail
    }
    if (Test-Path -LiteralPath $out) { Write-Host "CPU summary: $out" } else { Write-Warning 'xperf could not summarise the trace; open it in WPA.' }
}

if ($Analyze) { Write-CpuSummary (Resolve-Path -LiteralPath $Analyze).Path; return }

if (-not (Test-Path -LiteralPath $wprPath)) { throw 'wpr.exe not found (install the Windows Performance Toolkit).' }
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw 'WPR needs an elevated PowerShell (Run as Administrator).' }
if (-not (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue)) { Write-Warning 'BatmanAK.exe is not running; recording anyway.' }

$dir = Join-Path $Workspace 'run-reports\perf-traces'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
# Everything WPR/xperf writes stays on the workspace drive: its temp files (-recordtempto) and this process's %TEMP%.
$tmp = Join-Path $dir 'tmp'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$env:TEMP = $tmp; $env:TMP = $tmp
$etl = Join-Path $dir ('akvr-{0:yyyyMMdd-HHmmss}.etl' -f (Get-Date))

if ($DelaySeconds -gt 0) { Write-Host "Starting in $DelaySeconds s (put the headset on)..."; Start-Sleep -Seconds $DelaySeconds }
# Memory mode (no -filemode): WPR keeps the trace in RAM and only writes the final .etl to $dir on stop.
# -filemode + GeneralProfile streamed ~8.5 GB to %TEMP% on C: in a few minutes on 2026-12-01 and filled the drive.
# Sampled CPU with stacks only (tools\akvr_cpu_sampling.wprp). The built-in CPU/GPU profiles also stack-walk every
# system call, context switch and Direct3D event, which doubled the kernel time in the first trace. GPU load comes
# from the watcher's perf.csv and the native log instead.
$wprp = Join-Path $PSScriptRoot 'akvr_cpu_sampling.wprp'
& $wprPath -start ($wprp + '!AkvrCpu') -recordtempto $tmp
if ($LASTEXITCODE -ne 0) { throw "wpr -start failed ($LASTEXITCODE). If a trace is already running: wpr -cancel" }
[console]::Beep(880, 200)
try {
    Write-Host "Recording $Seconds s... play the stuttering part now."
    Start-Sleep -Seconds $Seconds
} finally {
    & $wprPath -stop $etl 'AKVR stutter capture'
    [console]::Beep(440, 400)
}
Write-Host "Saved $etl  (WPA: Computation > CPU Usage (Sampled), filter BatmanAK.exe)"
Get-ChildItem -LiteralPath $tmp -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue   # leftovers of this run only
Write-CpuSummary $etl
