# MKR-11 2026-12-11 - POPCNT diagnosis run (NOTES "TEST PLAN MKR-11"), fake headset, JJ not needed. Installs the test build for the run only
# (root XINPUT9_1_0.dll; the start DLLs are backed up into $out and put back in finally). Template: Run-MKR8c.ps1.
param([string]$out = "D:\Documents\Antigravity\VR_Modding\akvr_native\re\run_2026-12-11_mkr11d", [string]$build = "D:\Documents\Antigravity\VR_Modding\akvr_native\build\Release\XINPUT9_1_0.dll", [string]$plan = "diag", [string]$base = "")
$ErrorActionPreference = "Stop"   # a failed backup / install step must stop the run (run mkr11: a missing $build ran the old build)
$g = "E:\Games\Steam\steamapps\common\Batman Arkham Knight\Binaries\Win64"
$akn = "$g\akn"; $root = "D:\Documents\Antigravity\VR_Modding"
$xs = "$env:LOCALAPPDATA\AKN\xrsim"; $tools = "$root\ac6vr\tools\xrsim-tools"
$menu = "$PSScriptRoot\akmenu.py"
if (Get-Process | Where-Object { $_.Path -like "*steamapps*" -and $_.Path -notlike "*SteamVR*" }) { "another game is running - stop"; exit 1 }
if (Get-Process BatmanAK -ErrorAction SilentlyContinue) { "Arkham Knight is already running - never touch it - stop"; exit 1 }
if ((Get-Content "$g\akvr_versions\active.txt" -ErrorAction SilentlyContinue) -ne "mine") { "active version is not mine - stop"; exit 1 }
New-Item -ItemType Directory -Force -Path $out | Out-Null
foreach ($f in "akn_log.txt", "akn_log_prev.txt", "akn_log_prev2.txt") { if (Test-Path "$akn\$f") { Copy-Item "$akn\$f" "$out\jj_before_$f" -Force } }
Copy-Item "$g\akvr_settings.ini" "$out\akvr_settings.ini.jj" -Force
Copy-Item "$g\XINPUT9_1_0.dll" "$out\XINPUT9_1_0.start.dll" -Force; Copy-Item "$g\dinput8.dll" "$out\dinput8.start.dll" -Force
if ((Get-FileHash "$out\XINPUT9_1_0.start.dll" -Algorithm MD5).Hash -ne (Get-FileHash "$g\XINPUT9_1_0.dll" -Algorithm MD5).Hash) { "start backup mismatch - stop"; exit 1 }
Copy-Item $build "$g\XINPUT9_1_0.dll" -Force
if ((Get-FileHash $build -Algorithm MD5).Hash -ne (Get-FileHash "$g\XINPUT9_1_0.dll" -Algorithm MD5).Hash) { Copy-Item "$out\XINPUT9_1_0.start.dll" "$g\XINPUT9_1_0.dll" -Force; "test build copy mismatch - restored, stop"; exit 1 }
$ErrorActionPreference = "Continue"
$tStart = Get-Date
$script:proc = $null
function Say($m) { $l = "{0:HH:mm:ss} {1}" -f (Get-Date), $m; Write-Host $l; Add-Content "$out\steps.txt" $l }
function Alive { $script:proc -and -not $script:proc.HasExited }
function FreeGB { [math]::Round((Get-PSDrive E).Free / 1GB, 2) }
function MoveCaps { Start-Sleep 3; Get-ChildItem "$akn\*.bmp" | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Move-Item $_.FullName $out -Force } }
function Cmd($c, $w) {
    if (-not (Alive)) { return }
    Set-Content "$akn\command.txt" $c
    for ($i = 0; $i -lt 30 -and (Test-Path "$akn\command.txt"); $i++) { Start-Sleep -Milliseconds 100 }
    Say "sent: $c"; Start-Sleep $w
}
function Head($y, $p) { try { & "$tools\xrsim-cmd.ps1" -Dir $xs -Quiet "head rot $y $p 0" | Out-Null } catch { Say "head cmd failed $_" } }
function Focus { python $menu click 0.98 0.97 | Out-Null; Start-Sleep -Milliseconds 400 }
function InMenu { $l = Select-String -Path "$akn\akn_log.txt" -Pattern "  main menu (-?\d)" | Select-Object -Last 1; return ($l -and $l.Matches[0].Groups[1].Value -eq "1") }
function LogLast($pat) { $l = Select-String -Path "$akn\akn_log.txt" -Pattern $pat | Select-Object -Last 1; if ($l) { return $l.Line } else { return "" } }
function LogCount($pat) { return @(Select-String -Path "$akn\akn_log.txt" -Pattern $pat).Count }
function Pairs { $l = LogLast "stereo 1 frames"; if ($l -match "\| pairs (\d+) \|") { return [int]$Matches[1] }; return -1 }
function PairRate { $a = Pairs; Start-Sleep 3; $b = Pairs; if ($a -lt 0 -or $b -lt 0) { return -1 }; return [math]::Round(($b - $a) / 3) }
function Pop { return (LogLast "MKR11 FLATMARK/s") }
function Status { $l = LogLast "MKR probes:"; $i = -1; $p = -1; if ($l -match "instances (\d+)") { $i = [int]$Matches[1] }; if ($l -match "Project calls/s (\d+)") { $p = [int]$Matches[1] }; return @($i, $p, $l) }
function WaitCensus($n0, $sec) { for ($i = 0; $i -lt $sec; $i++) { if ((LogCount "MKR census done") -gt $n0) { return (LogLast "MKR census done") }; if (-not (Alive)) { return "game gone" }; Start-Sleep 1 }; return "timeout" }
# head path: oscillate around (yc, pc) for $sec seconds (sine sweep, one step per ~0.12 s plus the call)
function Spin($yc, $pc, $amp, $sec) {
    $t0 = Get-Date
    while (((Get-Date) - $t0).TotalSeconds -lt $sec -and (Alive)) {
        $t = ((Get-Date) - $t0).TotalSeconds
        $y = [math]::Round($yc + $amp * [math]::Sin($t * 1.3), 1); $p = [math]::Round($pc + 0.35 * $amp * [math]::Sin($t * 0.9), 1)
        Head $y $p; Start-Sleep -Milliseconds 120
    }
    Head $yc $pc
}
function Census($frames, $tag, $spinAmp, $yc, $pc) {
    $n0 = LogCount "MKR census done"
    Cmd "mark MKR0S census $tag" 0
    Cmd "mkr census $frames" 0
    if ($spinAmp -gt 0) { Spin $yc $pc $spinAmp ([math]::Max(6, $frames / 40)) }
    $r = WaitCensus $n0 90; Say "census $tag : $r"
    if ($r -match "-> (.+\.csv)") { Add-Content "$out\census_files.txt" "$tag $($Matches[1])" }
    $s = Status; Say "  status: $($s[2])"
}
function Phase($name, $cmds, $still, $amp, $spin) {
    Cmd "mark MKR11 phase $name begin" 0
    foreach ($c in $cmds) { Cmd $c 1 }
    Head $script:yc $script:pc; Start-Sleep $still
    if ($spin -gt 0) { Spin $script:yc $script:pc $amp $spin }
    Cmd "mark MKR11 phase $name end" 1
    Say ("  " + (LogLast "MKRFLICK/s")); Say ("  " + (LogLast "MKR7 CACHEUP")); Say ("  " + (LogLast "MKR7 BIND"))
}
$script:yc = 0; $script:pc = 0
try {
    Say "E: free $(FreeGB) GB"
    if ((FreeGB) -lt 1.2) { Say "E: too full - stop"; exit 4 }
    # MKR-11e: a run whose game never started left the fake headset's state.json (cmdSeq 1229) behind -> every head move of the next run failed
    foreach ($f in "state.json", "command.txt") { Remove-Item "$xs\$f" -Force -ErrorAction SilentlyContinue }
    $env:XR_RUNTIME_JSON = "$xs\akn_xrsim64.json"; $env:BVR_XRSIM_DIR = $xs; $env:SteamAppId = "208650"
    Start-Process -FilePath "$g\BatmanAK.exe" -ArgumentList "-akvr", "-akn", "-aknstereo" -WorkingDirectory $g
    $t0 = Get-Date
    for ($i = 0; $i -lt 60; $i++) { Start-Sleep 1; $script:proc = Get-Process BatmanAK -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -gt $tStart } | Select-Object -First 1; if ($script:proc -and $script:proc.MainWindowHandle -ne 0) { break } }
    if (-not $script:proc) { Say "game did not start"; exit 3 }
    Say "game pid $($script:proc.Id)"
    try { & "$tools\xrsim-cmd.ps1" -Dir $xs -Quiet "fov eye l -49.48 35.50 39.38 -50.52" "fov eye r -35.50 49.48 39.38 -50.52" | Out-Null } catch {}
    Start-Sleep 8; python $menu click 0.5 0.4 | Out-Null
    Start-Sleep 6; python $menu click 0.352 0.523 | Out-Null
    # MKR7 run 1: the main menu came ~60 s later than the timed presses - react to the log instead (drive-menus-by-reacting)
    $seen = $false; $left = $false
    for ($i = 0; $i -lt 200 -and (Alive); $i++) {
        Start-Sleep 1
        if (InMenu) { $seen = $true; if ($i % 6 -eq 0) { Focus; python $menu key 0x0D | Out-Null; Say "Enter in the main menu" } }
        elseif ($seen) { $left = $true; break }
        elseif ($i % 15 -eq 14) { Focus; python $menu click 0.5 0.4 | Out-Null }
    }
    Say ("main menu seen $seen, left $left ({0:N0} s after launch)" -f ((Get-Date) - $t0).TotalSeconds)
    $ws = python "$PSScriptRoot\wait_steady.py" 8 20 60 --after-hitch; Say "$ws"
    if (InMenu) { Say "did not leave the main menu - stop"; exit 2 }
    Say ("hooks: " + (LogLast "bundle draws hooked")); Say ("exports: " + (LogLast "MKR: AKVR exports"))
    Head 0 0; Start-Sleep 4
    $found = $false
    for ($k = 0; $k -lt 8 -and (Alive); $k++) {
        Start-Sleep 3; $l = LogLast "MKRFLICK/s"
        Say "turn $k : $l"
        if ($l -match "\| 20[1-4]:") { $found = $true; break }
        python $menu mouse 500 0 | Out-Null
    }
    Say "world markers in view: $found"
    # T0: the test build must be the one running (run mkr11 ran the old build)
    # MKR-11e: stale lines of the previous run passed this check -> the log must have been written by THIS game
    $ok = $false; for ($i = 0; $i -lt 10; $i++) { if ((Get-Item "$akn\akn_log.txt").LastWriteTime -gt $tStart -and (LogCount "MKR11 FLATMARK/s") -gt 0) { $ok = $true; break }; Start-Sleep 1 }
    Say ("T0 test build live: $ok (build $buildHash) | " + (Pop)); Say ("  " + (LogLast "MKR11: complex-mesh draw")); Say ("  " + (LogLast "MKR11 CXOWN"))
    if (-not $ok) { Say "the test build is not running - stop"; return }
    if ($plan -eq "hd") {
        # HDRET 2026-12-11 self-check: the recorder saves valid files and the game keeps presenting (no stall)
        $r0 = PairRate; Say "pairs/s before $r0"
        Phase "D1-hddump-2" @("hddump 2") 4 0 0
        Say ("  " + (LogLast "HDRET dump done"))
        Phase "D2-hddump-2-again" @("hddump 2") 4 0 0
        Say ("  " + (LogLast "HDRET dump done"))
        Phase "D3-soak" @() 2 25 60
        Say ("pairs/s after " + (PairRate)); Say ("  " + (LogLast "hang|HANG|stall"))
        Get-ChildItem "$akn\hddump_*" -Directory | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Move-Item $_.FullName $out -Force }
    } elseif ($plan -eq "twin") {
        # MKR-11h: CTXTWIN fixed (swapped-in d3d11 functions now hooked). ctxtwin 0 = old behaviour (swaps pass by) = control
        Cmd "mkr poppics 6" 1
        Phase "H1-fix-ctxtwin2" @("ctxtwin 2") 20 25 40
        Phase "H2-control-ctxtwin0" @("ctxtwin 0") 2 25 40
        Phase "H3-fix-again-ctxtwin2" @("ctxtwin 2") 2 25 40
        Phase "H4-ctxtwin1-all-contexts" @("ctxtwin 1") 2 25 30
        Cmd "ctxtwin 2" 1
        Phase "H5-soak-defaults" @() 2 30 240
    } elseif ($plan -eq "audit") {
        # MKR-11e AUDIT (JJ 2026-12-11: check our earlier marker work is not causing the pop): each earlier switch flipped ALONE
        # for 25 s of spinning, then set back; pops per phase from the log. $base = the current fix state.
        foreach ($c in ($base -split ";")) { if ($c) { Cmd $c 1 } }
        Phase "A0-control-base" @() 15 25 25
        $flips = @(@("mkr same 0","mkr same 1"), @("mkr unkmark 0","mkr unkmark 1"), @("mkr overflow 0","mkr overflow 1"), @("mkr newout 0","mkr newout 1"),
                   @("mkr bind 0","mkr bind 1"), @("mkr entries 0","mkr entries 1"), @("mkr cacheup 0","mkr cacheup 1"), @("mkr glowown 0","mkr glowown 1"),
                   @("mkr filterown 0","mkr filterown 1"), @("mkcarry 0","mkcarry 1"), @("mkcont 0","mkcont 1"), @("tagfade 0","tagfade 1"),
                   @("mksticky 1","mksticky 0"), @("ctxtwin 1","ctxtwin 2"))
        $i = 1
        foreach ($f in $flips) { Phase ("A{0}-{1}" -f $i, ($f[0] -replace " ", "")) @($f[0]) 2 25 25; Cmd $f[1] 1; $i++ }
        Phase "A99-control-base-again" @() 2 25 25
    } else {
    Phase "T1-diag-cxmem0" @("mkr cxmem 0", "mkr popdump 8") 20 25 30
    Phase "T2-cand-cxmem1" @("mkr cxmem 1", "mkr popdump 4") 20 25 30
    Phase "T3a-ab-cxmem0" @("mkr cxmem 0") 2 25 25
    Phase "T3b-ab-cxmem1" @("mkr cxmem 1") 2 25 25
    Phase "T4-wide-spin-cxmem1" @() 2 45 30
    Phase "T5-soak-cxmem1" @("mkr popdump 4") 2 30 150
    }
    Say ("  " + (Pop)); Say ("  " + (LogLast "MKR11 CXOWN")); Say ("  pairs/s " + (PairRate))
    Head 0 0
    Cmd "mark MKR11 done" 2
} finally {
    if (Alive) { Stop-Process -Id $script:proc.Id -Force; Start-Sleep 5 }
    MoveCaps
    Copy-Item "$akn\akn_log.txt" "$out\akn_log_mkr11.txt" -Force -ErrorAction SilentlyContinue
    if (Test-Path "$akn\mkr") { Get-ChildItem "$akn\mkr\census_*.csv" | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Move-Item $_.FullName $out -Force } }
    Copy-Item "$out\akvr_settings.ini.jj" "$g\akvr_settings.ini" -Force
    Copy-Item "$out\XINPUT9_1_0.start.dll" "$g\XINPUT9_1_0.dll" -Force; Copy-Item "$out\dinput8.start.dll" "$g\dinput8.dll" -Force
    $h = (Get-FileHash "$g\XINPUT9_1_0.dll" -Algorithm MD5).Hash; Say "restored settings + start DLLs (XINPUT9_1_0 now $h); E: free $(FreeGB) GB"
}
