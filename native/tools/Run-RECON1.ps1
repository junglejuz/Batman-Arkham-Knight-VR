# RECON1 2026-12-06 - first run of the recon mode (NOTES "TEST PLAN RECON1"): new AKN + AKVR installed for the run, the previous DLLs put back after
# was: RECON0 2026-12-06 (NOTES "TEST PLAN RECON0"; JJ: "you are free to use the fake headset") - the native-stereo frame map + baselines before
# any reconstruction code. Fake headset (xrsim), JJ's settings + DLLs backed up and restored. Captures are moved off the nearly full E: drive
# to akvr_native\re\run_2026-12-06_recon1 right after each one; the run stops if E: falls below 1.5 GB.
param([string]$out = "D:\Documents\Antigravity\VR_Modding\akvr_native\re\run_2026-12-06_recon1")
$g = "E:\Games\Steam\steamapps\common\Batman Arkham Knight\Binaries\Win64"
$akn = "$g\akn"; $root = "D:\Documents\Antigravity\VR_Modding"
$xs = "$env:LOCALAPPDATA\AKN\xrsim"; $tools = "$root\ac6vr\tools\xrsim-tools"
$menu = "$PSScriptRoot\akmenu.py"
if (Get-Process | Where-Object { $_.Path -like "*steamapps*" -and $_.Path -notlike "*SteamVR*" }) { "another game is running - stop"; exit 1 }
New-Item -ItemType Directory -Force -Path $out | Out-Null
# JJ's logs first (the mod rotates them at start), then his settings + DLLs
foreach ($f in "akn_log.txt", "akn_log_prev.txt", "akn_log_prev2.txt") { if (Test-Path "$akn\$f") { Copy-Item "$akn\$f" "$out\jj_before_$f" -Force } }
$bk = "$root\akvr\diagnostics\before-RECON0-20261206"
if (-not (Test-Path "$bk\dinput8.dll")) { Copy-Item "$g\dinput8.dll" $bk -Force }
Copy-Item "$g\akvr_settings.ini" "$out\akvr_settings.ini.jj" -Force
$bk1 = "$root\akvr\diagnostics\before-RECON1-20261206"; New-Item -ItemType Directory -Force -Path $bk1 | Out-Null
if (-not (Test-Path "$bk1\XINPUT9_1_0.dll")) { Copy-Item "$g\XINPUT9_1_0.dll" "$bk1\XINPUT9_1_0.dll" -Force; Copy-Item "$g\dinput8.dll" "$bk1\dinput8.dll" -Force }
Copy-Item "$root\akvr_native\build\Release\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force
Copy-Item "$root\akvr\build-dinput8\Release\dinput8.dll" "$g\dinput8.dll" -Force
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
function Cap($c) { Cmd $c 2; MoveCaps; $f = FreeGB; if ($f -lt 1.5) { Say "E: only $f GB free - stop"; throw "disk" } }
function Head($r) { try { & "$tools\xrsim-cmd.ps1" -Dir $xs -Quiet "head rot $r" | Out-Null; Say "head rot $r" } catch { Say "head cmd failed $_" } }
function Focus { python $menu click 0.98 0.97 | Out-Null; Start-Sleep -Milliseconds 400 }
function InMenu { $l = Select-String -Path "$akn\akn_log.txt" -Pattern "  main menu (-?\d)" | Select-Object -Last 1; return ($l -and $l.Matches[0].Groups[1].Value -eq "1") }
function PmLines { Select-String -Path "$akn\akn_log.txt" -Pattern "PASSMAP" | ForEach-Object { $_.Line } }
try {
    Say "E: free $(FreeGB) GB"
    $env:XR_RUNTIME_JSON = "$xs\akn_xrsim64.json"; $env:BVR_XRSIM_DIR = $xs; $env:SteamAppId = "208650"
    Start-Process -FilePath "$g\BatmanAK.exe" -ArgumentList "-akvr", "-akn", "-aknstereo" -WorkingDirectory $g
    $t0 = Get-Date
    for ($i = 0; $i -lt 60; $i++) { Start-Sleep 1; $script:proc = Get-Process BatmanAK -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -gt $tStart } | Select-Object -First 1; if ($script:proc -and $script:proc.MainWindowHandle -ne 0) { break } }
    if (-not $script:proc) { Say "game did not start"; exit 3 }
    Say "game pid $($script:proc.Id)"
    try { & "$tools\xrsim-cmd.ps1" -Dir $xs -Quiet "fov eye l -49.48 35.50 39.38 -50.52" "fov eye r -35.50 49.48 39.38 -50.52" | Out-Null } catch {}
    Start-Sleep 8; python $menu click 0.5 0.4 | Out-Null
    Start-Sleep 6; python $menu click 0.352 0.523 | Out-Null
    Start-Sleep 8; Focus; python $menu key 0x0D | Out-Null
    for ($i = 0; $i -lt 10 -and -not (InMenu); $i++) { Start-Sleep 1 }
    Start-Sleep 2; Focus; python $menu key 0x0D | Out-Null
    Say ("Continue pressed ({0:N0} s after launch)" -f ((Get-Date) - $t0).TotalSeconds)
    for ($try = 0; $try -lt 2; $try++) { Start-Sleep 8; if (-not (InMenu)) { break }; Say "still in the main menu - Enter again"; Focus; python $menu key 0x0D | Out-Null }
    $ws = python "$PSScriptRoot\wait_steady.py" 8 20 60 --after-hitch; Say "$ws"
    if (InMenu) { Say "did not leave the main menu - stop"; exit 2 }
    Say "in gameplay - walk back from the training terminal"
    Focus; python $menu hold 0x53 2.0 | Out-Null; Start-Sleep 3
    Head "0 0 0"; Start-Sleep 3

    $vs = "$PSScriptRoot\vigscore.py"
    function Still($a, $b) { $o = python $vs $out $a $b; $o | ForEach-Object { Say "  $_" }; $l = $o | Select-Object -Last 1; if ($l -match "diff to ref\s+([\d.]+)") { return [double]$Matches[1] }; return 99 }
    function LogHas($pat) { $l = Select-String -Path "$akn\akn_log.txt" -Pattern $pat | Select-Object -Last 1; if ($l) { return $l.Line } else { return "" } }
    # 0 - native baseline + stillness
    Cmd "mark RECON1 0: native" 1
    Cap "pairshot n1"; Start-Sleep 8; Cap "pairshot n2"
    $d = Still "n1" "n2"; Say "native stillness: $d"
    # 1 - recon on
    Cmd "mark RECON1 1: recon 1" 1
    Cmd "recon 1" 6
    $r = LogHas "recon: rebuilding|recon: native -"; Say "decision: $r"
    if (-not (LogHas "  RECON on")) { Say "no RECON status yet - follow-up: afw 0 + recon 1"; Cmd "afw 0" 2; Cmd "recon 1" 6 }
    if ($r -like "*detective*") { Cmd "recon det 1" 4 }
    Say ("status: " + (LogHas "  RECON "))
    # 2 - flicker + speed
    Cmd "mark RECON1 2: recon still shots" 1
    for ($k = 1; $k -le 4; $k++) { Cap "pairshot r1_$k" }
    Start-Sleep 8
    Say ("status: " + (LogHas "  RECON "))
    # 3 - which step filled where
    Cmd "recon debug 1" 2; Cap "pairshot r1_dbg"; Cmd "recon debug 0" 2
    # 4 - same camera: rebuilt must equal drawn
    Cmd "eyesame 1" 4; Cap "pairshot r1_same1"; Cap "pairshot r1_same2"; Cmd "eyesame 0" 3
    # 5 - eye history off / on
    Cmd "recon history 0" 4; Cap "pairshot r1_h0a"; Cap "pairshot r1_h0b"; Say ("status: " + (LogHas "  RECON ")); Cmd "recon history 1" 4
    Cap "pairshot r1_5"
    # 6 - back to native
    Cmd "mark RECON1 6: recon 0" 1
    Cmd "recon 0" 5; Cap "pairshot n3"; Cap "pairshot n4"
    # 7 - vignette toggle (native), 3 pairs 1 s apart
    Cmd "mark RECON1 7: vignette toggle A94CB39B" 1
    for ($k = 1; $k -le 3; $k++) { Cmd "psskip 0" 1; Cap "pairshot v_off$k"; Cmd "psskip A94CB39B" 1; Cap "pairshot v_on$k" }
    Cmd "psskip 0" 2
    # 8 - fallbacks with recon on: detective, map, pause
    Cmd "mark RECON1 8: fallbacks" 1
    Cmd "recon 1" 4
    Focus; python $menu hold 0x58 0.15 | Out-Null; Start-Sleep 4; Say ("detective: " + (LogHas "recon: rebuilding|recon: native -")); Cap "pairshot r1_det"
    Focus; python $menu hold 0x58 0.15 | Out-Null; Start-Sleep 4; Say ("detective off: " + (LogHas "recon: rebuilding|recon: native -"))
    Focus; python $menu key 0x09 | Out-Null; Start-Sleep 5; Say ("map: " + (LogHas "recon: rebuilding|recon: native -")); Cap "capmk r1_map"
    Focus; python $menu key 0x09 | Out-Null; Start-Sleep 4; Say ("map off: " + (LogHas "recon: rebuilding|recon: native -"))
    Focus; python $menu key 0x1B | Out-Null; Start-Sleep 4; Cap "capmk r1_pause"; Focus; python $menu key 0x1B | Out-Null; Start-Sleep 4
    Cap "pairshot r1_end"
    Cmd "recon 0" 3
    Cmd "mark RECON1 done" 2
} finally {
    if (Alive) { Stop-Process -Id $script:proc.Id -Force; Start-Sleep 5 }
    MoveCaps
    Copy-Item "$akn\akn_log.txt" "$out\akn_log_recon1.txt" -Force -ErrorAction SilentlyContinue
    Copy-Item "$out\akvr_settings.ini.jj" "$g\akvr_settings.ini" -Force
    Copy-Item "$bk1\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force; Copy-Item "$bk1\dinput8.dll" "$g\dinput8.dll" -Force
    Say "restored JJ's settings and the DLLs from before the run; E: free $(FreeGB) GB"
}
