<#
.SYNOPSIS
  AKVR run watcher: waits for BatmanAK.exe, samples performance, and after the game exits
  collects a crash/run bundle (logs, dumps, Windows events, file hashes) plus a triage report.

.DESCRIPTION
  Runs entirely outside the game process. It never writes into the game folder and never
  deletes the game's or Windows' dumps. The only thing it does to the game process is read
  counters and, if the game stops responding for -HangSeconds, write one minidump of it.

  Bundles go to <workspace>\run-reports\<yyyyMMdd-HHmmss>_<result>\ ; the newest -Keep are kept.
  See docs/CRASH_WATCHER.md.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\akvr_watch.ps1 -Loop
.EXAMPLE
  # Forgot to run the watcher? Collect what the last run left behind:
  powershell -ExecutionPolicy Bypass -File tools\akvr_watch.ps1 -CollectSince '2026-11-30 19:00'
#>
[CmdletBinding()]
param(
    [string]$GameRoot = 'K:\Gaming\New folder\steamapps\common\Batman Arkham Knight',
    [string]$Workspace = '',
    [string]$ReportsRoot = '',
    [string]$SymbolsRoot = '',
    [double]$SampleSeconds = 1.0,
    [int]$HangSeconds = 8,
    [int]$Keep = 30,
    [int]$TailMB = 5,
    [switch]$Loop,
    [switch]$NoTriage,
    [string]$CollectSince = ''
)
$ErrorActionPreference = 'Stop'
# PowerShell 5 leaves $PSScriptRoot empty inside param() defaults, so resolve it here.
if (-not $Workspace) { $Workspace = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
Set-StrictMode -Version 2

if (-not $ReportsRoot) { $ReportsRoot = Join-Path $Workspace 'run-reports' }
if (-not $SymbolsRoot) { $SymbolsRoot = Join-Path $Workspace 'symbols' }
$Win64 = Join-Path $GameRoot 'Binaries\Win64'
$EngineLogs = Join-Path $GameRoot 'BmGame\Logs'
$ExeName = 'BatmanAK'
if (-not (Test-Path -LiteralPath (Join-Path $Win64 'BatmanAK.exe'))) {
    throw "BatmanAK.exe not found under $Win64. Pass -GameRoot."
}
New-Item -ItemType Directory -Force -Path $ReportsRoot, $SymbolsRoot | Out-Null

function Say([string]$text) { Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $text) }

# One watcher at a time: two would record the same session into the same bundle folder.
if (-not $CollectSince) {
    $script:watchMutex = New-Object System.Threading.Mutex($false, 'Local\AKVR_RunWatcher')
    $owned = $false
    try { $owned = $script:watchMutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) {
        Say 'Another AKVR watcher is already running and records the session; this one exits.'
        return
    }
}

# --- Native helpers: process exit code and minidump of a hung process -----------------------
if (-not ('AkvrWatch.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace AkvrWatch {
public static class Native {
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("dbghelp.dll", SetLastError=true)]
    static extern bool MiniDumpWriteDump(IntPtr hProcess, int pid, SafeFileHandle hFile, uint type,
        IntPtr exc, IntPtr user, IntPtr cb);
    const uint SYNCHRONIZE = 0x00100000, QUERY_LIMITED = 0x1000, QUERY = 0x0400, VM_READ = 0x0010;
    // Handle kept open for the whole run so the exit code survives the process.
    public static IntPtr Open(int pid) { return OpenProcess(SYNCHRONIZE | QUERY_LIMITED, false, pid); }
    public static bool Exited(IntPtr h, uint ms) { return WaitForSingleObject(h, ms) == 0; }
    public static long ExitCode(IntPtr h) { uint c; return GetExitCodeProcess(h, out c) ? (long)c : -1; }
    public static void Close(IntPtr h) { if (h != IntPtr.Zero) CloseHandle(h); }
    // MiniDumpWithDataSegs | WithHandleData | WithUnloadedModules | WithThreadInfo | WithIndirectlyReferencedMemory
    public static string Dump(int pid, string path) {
        IntPtr h = OpenProcess(QUERY | VM_READ, false, pid);
        if (h == IntPtr.Zero) return "OpenProcess failed " + Marshal.GetLastWin32Error();
        try {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None)) {
                uint type = 0x1 | 0x4 | 0x20 | 0x40 | 0x1000;
                if (!MiniDumpWriteDump(h, pid, fs.SafeFileHandle, type, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
                    return "MiniDumpWriteDump failed " + Marshal.GetLastWin32Error();
            }
            return "";
        } finally { CloseHandle(h); }
    }
}}
'@
}

# Keyed by 8-digit hex text (PowerShell 5 reads 0xC0000005 as a negative Int32).
$ExceptionNames = @{
    'C0000005' = 'ACCESS_VIOLATION'; 'C0000409' = 'STACK_BUFFER_OVERRUN (fail-fast / /GS)';
    'C00000FD' = 'STACK_OVERFLOW'; 'C0000374' = 'HEAP_CORRUPTION'; 'C000001D' = 'ILLEGAL_INSTRUCTION';
    'C0000094' = 'INT_DIVIDE_BY_ZERO'; '80000003' = 'BREAKPOINT'; 'E06D7363' = 'C++ EXCEPTION';
    'C0000602' = 'FAIL_FAST'; 'C0000017' = 'NO_MEMORY'; '40010004' = 'DBG_TERMINATE_PROCESS';
    'C000013A' = 'CONTROL_C_EXIT'; '887A0005' = 'DXGI_ERROR_DEVICE_REMOVED'; '887A0006' = 'DXGI_ERROR_DEVICE_HUNG'
}

# --- Mod file fingerprint (which build was running) ----------------------------------------
function Get-ModFiles {
    $list = New-Object System.Collections.ArrayList
    $candidates = @()
    foreach ($n in 'dinput8.dll', 'dinput8Hooked.dll', 'XINPUT9_1_0.dll', 'openvr_api.dll', 'akvr_settings.ini') {
        $candidates += (Join-Path $Win64 $n)
    }
    $plugins = Join-Path $Win64 'plugins'
    if (Test-Path -LiteralPath $plugins) { $candidates += (Get-ChildItem -LiteralPath $plugins -Filter *.asi -File | ForEach-Object FullName) }
    $scripts = Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale'
    if (Test-Path -LiteralPath $scripts) { $candidates += (Get-ChildItem -LiteralPath $scripts -Filter *.cs -File | ForEach-Object FullName) }
    foreach ($p in $candidates) {
        if (-not (Test-Path -LiteralPath $p)) { continue }
        $i = Get-Item -LiteralPath $p
        $h = $null
        try { $h = (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash } catch { $h = 'locked' }
        [void]$list.Add([ordered]@{ path = $p.Substring($GameRoot.Length).TrimStart('\'); size = $i.Length;
            modified = $i.LastWriteTime.ToString('s'); sha256 = $h })
    }
    return ,$list
}

# --- Archive DLL+PDB pairs from the build folder that match what is installed ---------------
function Save-Symbols($modFiles) {
    $pairs = @(
        @{ installed = 'Binaries\Win64\dinput8Hooked.dll'; build = 'builds\current\runtime\Release\dinput8.dll' },
        @{ installed = 'Binaries\Win64\XINPUT9_1_0.dll'; build = 'builds\current\native\Release\XINPUT9_1_0.dll' },
        @{ installed = 'Binaries\Win64\plugins\AkvrArmRegistration.asi'; build = 'builds\current\arm-registration\Release\AkvrArmRegistration.asi' },
        @{ installed = 'Binaries\Win64\plugins\AkvrSprintSteering.asi'; build = 'builds\current\sprint-steering\Release\AkvrSprintSteering.asi' }
    )
    $out = New-Object System.Collections.ArrayList
    foreach ($pair in $pairs) {
        $inst = $modFiles | Where-Object { $_.path -eq $pair.installed } | Select-Object -First 1
        if (-not $inst) { continue }
        $hash12 = $inst.sha256.Substring(0, [Math]::Min(12, $inst.sha256.Length))
        $name = [IO.Path]::GetFileName($pair.installed)
        $dest = Join-Path $SymbolsRoot (Join-Path $name $hash12)
        $status = 'no matching build'
        if (Test-Path -LiteralPath (Join-Path $dest '*.pdb')) {
            $status = 'archived'
        } else {
            $built = Join-Path $Workspace $pair.build
            $pdb = [IO.Path]::ChangeExtension($built, '.pdb')
            if ((Test-Path -LiteralPath $built) -and (Get-FileHash -LiteralPath $built -Algorithm SHA256).Hash -eq $inst.sha256) {
                if (Test-Path -LiteralPath $pdb) {
                    New-Item -ItemType Directory -Force -Path $dest | Out-Null
                    Copy-Item -LiteralPath $pdb -Destination $dest -Force
                    Copy-Item -LiteralPath (Join-Path $GameRoot $pair.installed) -Destination (Join-Path $dest $name) -Force
                    $status = 'archived now'
                } else { $status = 'build matches but has no PDB (rebuild after CRASHSYMS change)' }
            }
        }
        [void]$out.Add([ordered]@{ module = $name; sha12 = $hash12; folder = $dest; status = $status })
    }
    return ,$out
}

# --- Perf sampling --------------------------------------------------------------------------
function Get-GpuSample([int]$procId) {
    $r = @{ gpu3d = ''; vramMB = '' }
    try {
        $s = Get-Counter -Counter @("\GPU Engine(pid_${procId}_*engtype_3D)\Utilization Percentage",
                                    "\GPU Process Memory(pid_${procId}_*)\Dedicated Usage") -ErrorAction Stop
        $u = 0.0; $m = 0.0
        foreach ($c in $s.CounterSamples) {
            if ($c.Path -like '*utilization percentage') { $u += $c.CookedValue } else { $m += $c.CookedValue }
        }
        $r.gpu3d = [Math]::Round($u, 1); $r.vramMB = [Math]::Round($m / 1MB, 0)
    } catch { }
    return $r
}

function Tail-Copy([string]$src, [string]$dst, [long]$maxBytes) {
    try {
        $fs = [IO.File]::Open($src, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            $start = [Math]::Max(0, $fs.Length - $maxBytes)
            [void]$fs.Seek($start, 'Begin')
            $out = [IO.File]::Create($dst)
            try { $fs.CopyTo($out) } finally { $out.Dispose() }
            return ($start -gt 0)
        } finally { $fs.Dispose() }
    } catch { return $null }
}

# --- Bundle collection ----------------------------------------------------------------------
function Collect-Bundle([hashtable]$session, [datetime]$since, [string]$bundle) {
    $logs = Join-Path $bundle 'logs'
    New-Item -ItemType Directory -Force -Path $logs | Out-Null
    $max = [long]$TailMB * 1MB
    $collected = New-Object System.Collections.ArrayList

    # Mod and engine text logs touched during the run (+ the native log's previous copies, which the
    # next launch rotates, and the settings file always).
    $sources = @()
    $sources += Get-ChildItem -LiteralPath $Win64 -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(akvr_.*\.(txt|log|ini)|BmSDK\.log)$' }
    foreach ($d in 'akn', 'akvr_captures') {
        $p = Join-Path $Win64 $d
        if (Test-Path -LiteralPath $p) { $sources += Get-ChildItem -LiteralPath $p -File | Where-Object { $_.Extension -in '.txt', '.log' } }
    }
    if (Test-Path -LiteralPath $EngineLogs) { $sources += Get-ChildItem -LiteralPath $EngineLogs -File | Where-Object { $_.Extension -in '.txt', '.log' } }
    $steam = $null
    try { $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction Stop).SteamPath } catch { }
    if ($steam) {
        $sl = Join-Path $steam 'logs'
        if (Test-Path -LiteralPath $sl) {
            $sources += Get-ChildItem -LiteralPath $sl -File | Where-Object { $_.Name -match '^(vrserver|vrcompositor|vrmonitor|vrclient_BatmanAK|xrclient_BatmanAK).*\.txt$' }
        }
    }
    foreach ($f in $sources) {
        $always = $f.Name -in 'akvr_settings.ini', 'akn_log.txt', 'akn_log_prev.txt'
        if (-not $always -and $f.LastWriteTime -lt $since) { continue }
        $rel = if ($f.FullName.StartsWith($GameRoot)) { $f.FullName.Substring($GameRoot.Length).TrimStart('\') } else { 'steam\' + $f.Name }
        $dst = Join-Path $logs ($rel -replace '[\\/:]', '__')
        $cut = Tail-Copy $f.FullName $dst $max
        if ($null -ne $cut) {
            [void]$collected.Add([ordered]@{ source = $f.FullName; copy = (Split-Path -Leaf $dst); bytes = $f.Length;
                modified = $f.LastWriteTime.ToString('s'); truncatedToTail = $cut })
        }
    }
    $session.logs = $collected

    # Dumps: copy the small Unreal ones, reference the large WER ones.
    $dumps = New-Object System.Collections.ArrayList
    if (Test-Path -LiteralPath $EngineLogs) {
        foreach ($f in Get-ChildItem -LiteralPath $EngineLogs -Filter *.dmp -File | Where-Object { $_.LastWriteTime -ge $since }) {
            Copy-Item -LiteralPath $f.FullName -Destination $bundle -Force
            [void]$dumps.Add([ordered]@{ kind = 'unreal'; path = (Join-Path $bundle $f.Name); source = $f.FullName; bytes = $f.Length; time = $f.LastWriteTime.ToString('s') })
        }
    }
    $wer = Join-Path $env:LOCALAPPDATA 'CrashDumps'
    if (Test-Path -LiteralPath $wer) {
        foreach ($f in Get-ChildItem -LiteralPath $wer -Filter 'BatmanAK.exe*.dmp' -File | Where-Object { $_.LastWriteTime -ge $since }) {
            [void]$dumps.Add([ordered]@{ kind = 'wer'; path = $f.FullName; bytes = $f.Length; time = $f.LastWriteTime.ToString('s') })
        }
    }
    foreach ($f in Get-ChildItem -LiteralPath $bundle -Filter 'hang-*.dmp' -File -ErrorAction SilentlyContinue) {
        [void]$dumps.Add([ordered]@{ kind = 'hang'; path = $f.FullName; bytes = $f.Length; time = $f.LastWriteTime.ToString('s') })
    }
    $session.dumps = $dumps

    # Windows events: application crashes/hangs for the game, and display driver resets (TDR).
    $events = New-Object System.Collections.ArrayList
    try {
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since; Id = 1000, 1001, 1002, 1026 } -ErrorAction Stop |
            Where-Object { $_.Message -match 'BatmanAK' } | ForEach-Object {
                [void]$events.Add([ordered]@{ log = 'Application'; id = $_.Id; source = $_.ProviderName; time = $_.TimeCreated.ToString('s'); message = $_.Message })
            }
    } catch { }
    try {
        Get-WinEvent -FilterHashtable @{ LogName = 'System'; StartTime = $since } -ErrorAction Stop |
            Where-Object { ($_.ProviderName -eq 'Display' -and $_.Id -eq 4101) -or $_.ProviderName -match 'nvlddmkm|amdkmdag|Resource-Exhaustion' -or $_.Id -eq 2004 } |
            Select-Object -First 50 | ForEach-Object {
                $msg = $_.Message; if (-not $msg) { $msg = ($_.Properties | ForEach-Object Value) -join ' | ' }
                [void]$events.Add([ordered]@{ log = 'System'; id = $_.Id; source = $_.ProviderName; time = $_.TimeCreated.ToString('s'); message = $msg })
            }
    } catch { }
    $session.events = $events
}

function Trim-Reports {
    $dirs = @(Get-ChildItem -LiteralPath $ReportsRoot -Directory | Sort-Object Name -Descending)
    if ($dirs.Count -gt $Keep) { $dirs | Select-Object -Skip $Keep | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force } }
}

function Finish-Bundle([hashtable]$session, [string]$bundle) {
    $session | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $bundle 'session.json') -Encoding UTF8
    $final = $bundle
    $target = '{0}_{1}' -f $bundle, $session.result
    try { Rename-Item -LiteralPath $bundle -NewName (Split-Path -Leaf $target); $final = $target } catch { }
    Say "Bundle: $final"
    if (-not $NoTriage) {
        $triage = Join-Path $PSScriptRoot 'akvr_triage.py'
        $py = Get-Command py -ErrorAction SilentlyContinue
        if (-not $py) { $py = Get-Command python -ErrorAction SilentlyContinue }
        if ($py -and (Test-Path -LiteralPath $triage)) {
            Say 'Running triage...'
            & $py.Source $triage $final
            if (Test-Path -LiteralPath (Join-Path $final 'report.md')) { Say ("Report: " + (Join-Path $final 'report.md')) }
        } else { Say 'Python not found; skipped triage (run tools\akvr_triage.py later).' }
    }
    Trim-Reports
    return $final
}

# --- Collect-only mode ----------------------------------------------------------------------
if ($CollectSince) {
    $since = [datetime]::Parse($CollectSince)
    $bundle = Join-Path $ReportsRoot ((Get-Date).ToString('yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Force -Path $bundle | Out-Null
    $mods = Get-ModFiles
    $session = @{ version = 1; mode = 'collect'; since = $since.ToString('s'); collected = (Get-Date).ToString('s');
        gameRoot = $GameRoot; result = 'collected'; modFiles = $mods; symbols = (Save-Symbols $mods) }
    Collect-Bundle $session $since $bundle
    [void](Finish-Bundle $session $bundle)
    return
}

# --- Watch loop -----------------------------------------------------------------------------
do {
    Say "Waiting for $ExeName.exe (start the game now; Ctrl+C to stop)..."
    $proc = $null
    while (-not $proc) {
        $proc = Get-Process -Name $ExeName -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $proc) { Start-Sleep -Milliseconds 500 }
    }
    $procId = $proc.Id
    $handle = [AkvrWatch.Native]::Open($procId)
    $start = $proc.StartTime
    $cmd = ''
    try { $cmd = (Get-CimInstance Win32_Process -Filter "ProcessId=$procId").CommandLine } catch { }
    Say ("Game running: pid $procId, started {0:HH:mm:ss}, args: {1}" -f $start, $cmd)

    $bundle = Join-Path $ReportsRoot ($start.ToString('yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Force -Path $bundle | Out-Null
    $mods = Get-ModFiles
    $symbols = Save-Symbols $mods
    foreach ($s in $symbols) { Say ("Symbols {0}: {1}" -f $s.module, $s.status) }

    $csvPath = Join-Path $bundle 'perf.csv'
    $csv = New-Object IO.StreamWriter($csvPath, $false, [Text.Encoding]::UTF8)
    $csv.AutoFlush = $true
    $csv.WriteLine('time,uptime_s,cpu_pct,working_set_mb,private_mb,handles,threads,gpu3d_pct,vram_mb,responding')
    $cores = [Environment]::ProcessorCount
    $lastCpu = $proc.TotalProcessorTime.TotalMilliseconds
    $lastT = [Diagnostics.Stopwatch]::StartNew()
    $hangs = New-Object System.Collections.ArrayList
    $hangSince = $null; $hangDumped = $false
    $peakPrivate = 0.0
    $waitMs = [int]($SampleSeconds * 1000)

    while (-not [AkvrWatch.Native]::Exited($handle, $waitMs)) {
        try {
            $proc.Refresh()
            $cpuNow = $proc.TotalProcessorTime.TotalMilliseconds
            $dt = $lastT.Elapsed.TotalMilliseconds; $lastT.Restart()
            $cpuPct = if ($dt -gt 0) { [Math]::Round(100.0 * ($cpuNow - $lastCpu) / ($dt * $cores), 1) } else { 0 }
            $lastCpu = $cpuNow
            $gpu = Get-GpuSample $procId
            $resp = $proc.Responding
            $priv = [Math]::Round($proc.PrivateMemorySize64 / 1MB, 0)
            if ($priv -gt $peakPrivate) { $peakPrivate = $priv }
            $now = Get-Date
            $csv.WriteLine(('{0},{1},{2},{3},{4},{5},{6},{7},{8},{9}' -f $now.ToString('HH:mm:ss.fff'),
                [int]($now - $start).TotalSeconds, $cpuPct, [Math]::Round($proc.WorkingSet64 / 1MB, 0), $priv,
                $proc.HandleCount, $proc.Threads.Count, $gpu.gpu3d, $gpu.vramMB, [int]$resp))
            if (-not $resp) {
                if (-not $hangSince) { $hangSince = $now; Say 'Game window is not responding...' }
                elseif (-not $hangDumped -and ($now - $hangSince).TotalSeconds -ge $HangSeconds) {
                    $hd = Join-Path $bundle ('hang-{0:HHmmss}.dmp' -f $now)
                    Say "Not responding for $HangSeconds s: writing $hd"
                    $err = [AkvrWatch.Native]::Dump($procId, $hd)
                    if ($err) { Say "Hang dump failed: $err" }
                    $hangDumped = $true
                }
            } elseif ($hangSince) {
                [void]$hangs.Add([ordered]@{ from = $hangSince.ToString('s'); to = $now.ToString('s'); seconds = [int]($now - $hangSince).TotalSeconds })
                Say ("Responding again after {0:N0} s" -f ($now - $hangSince).TotalSeconds)
                $hangSince = $null
            }
        } catch { }
    }
    $csv.Dispose()
    $end = Get-Date
    $code = [AkvrWatch.Native]::ExitCode($handle)
    [AkvrWatch.Native]::Close($handle)
    if ($hangSince) { [void]$hangs.Add([ordered]@{ from = $hangSince.ToString('s'); to = $end.ToString('s'); seconds = [int]($end - $hangSince).TotalSeconds; untilExit = $true }) }

    # $code is the unsigned exit code as Int64, or -1 if it could not be read.
    $hex = if ($code -ge 0) { '{0:X8}' -f $code } else { '????????' }
    $codeName = ''
    if ($ExceptionNames.ContainsKey($hex)) { $codeName = $ExceptionNames[$hex] }
    $result = 'clean'
    if ($code -lt 0) { $result = 'unknown' }
    elseif ($hex -eq 'FFFFFFFF') { $result = 'closed' }   # the game's exit code when it is closed from outside (window close / Task Manager); dumps or events still show a real crash
    elseif ($code -ge 3221225472 -or $hex -in '80000003', 'E06D7363', '887A0005', '887A0006') { $result = 'crash' }   # >= 0xC0000000
    elseif ($code -ne 0) { $result = 'exit' + $code }
    if ($hangs.Count -gt 0 -and ($hangs | Where-Object { $_.Contains('untilExit') })) { $result = 'hang' }
    Say ("Game exited: code 0x{0} {1} -> {2}" -f $hex, $codeName, $result)

    # Give Windows Error Reporting time to finish its dump and event entries.
    if ($result -ne 'clean') { Start-Sleep -Seconds 8 } else { Start-Sleep -Seconds 2 }

    $session = @{ version = 1; mode = 'watch'; pid = $procId; commandLine = $cmd; start = $start.ToString('s'); end = $end.ToString('s');
        durationSeconds = [int]($end - $start).TotalSeconds; exitCode = ('0x' + $hex); exitName = $codeName;
        result = $result; hangs = $hangs; peakPrivateMB = $peakPrivate; gameRoot = $GameRoot; modFiles = $mods; symbols = $symbols }
    Collect-Bundle $session $start.AddSeconds(-5) $bundle
    [void](Finish-Bundle $session $bundle)
} while ($Loop)
