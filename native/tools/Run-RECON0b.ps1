# RECON0b 2026-12-06 (vignette pass + DLSS depth flag, camera checked still; NOTES RECON0 RESULTS 5)
# was: RECON0 2026-12-06 (NOTES "TEST PLAN RECON0"; JJ: "you are free to use the fake headset") - the native-stereo frame map + baselines before
# any reconstruction code. Fake headset (xrsim), JJ's settings + DLLs backed up and restored. Captures are moved off the nearly full E: drive
# to akvr_native\re\run_2026-12-06_recon0b right after each one; the run stops if E: falls below 1.5 GB.
param([string]$out = "D:\Documents\Antigravity\VR_Modding\akvr_native\re\run_2026-12-06_recon0b")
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
Copy-Item "$root\akvr_native\build\Release\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force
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
    function PostCrcs([bool]$all) {   # the LEFT eye's immediate full-screen passes (1-4 draws), from a fresh passmap
        Cmd "passmap" 3
        $pm = PmLines; $inLeft = $false; $crcs = New-Object System.Collections.Generic.List[string]; $clears = 0; $list = New-Object System.Collections.Generic.List[string]
        foreach ($l in $pm) {
            if ($l -like "*LEFT EYE RENDER BEGINS*") { $inLeft = $true; continue }
            if ($l -like "*LEFT EYE RENDER ENDS*") { $inLeft = $false; continue }
            if ($inLeft -and $l -match "\.\.\.(\d+) draws \(first pixel shader crc ([0-9A-F]{8})\)") {
                $n = [int]$Matches[1]; $c = $Matches[2]
                if ($n -ge 1 -and $n -le 4 -and $c -ne "00000000" -and -not $crcs.Contains($c)) { $crcs.Add($c) }
            }
        }
        return $crcs
    }
    # 0 - stillness: two shots 10 s apart
    Cmd "mark RECON0b 0: stillness" 1
    Cap "pairshot b_s1"; Start-Sleep 8; Cap "pairshot b_s2"
    $d = Still "b_s1" "b_s2"; Say "stillness 10 s: diff $d (camera still if < 4)"

    # 1 - vignette: both eyes one camera, each post-chain pass skipped (crcs from RECON0's map, before the stencil clear)
    Cmd "mark RECON0b 1: vignette skips" 1
    Cmd "eyesame 2" 3; Cap "pairshot b_v0"
    $cand = @("A94CB39B", "DF4680B9", "401D415C", "ADD61541", "501FB285", "5913742D", "35A468BB", "84CC8FEE")
    foreach ($c in $cand) { Cmd "psskip $c" 2; Cap "pairshot b_v_$c" }
    Cmd "psskip 0" 2; Cap "pairshot b_v9"
    $d = Still "b_v0" "b_v9"; Say "vignette block stillness: diff $d"
    $o = python $vs $out "b_v0" ($cand | ForEach-Object { "b_v_$_" }); $o | ForEach-Object { Say "  $_" }
    $hit = $o | Where-Object { $_ -match "\(x(\d+\.\d+)\)" -and [double]$Matches[1] -ge 1.15 -and $_ -match "centre\s+([\d.]+)" }
    if ($d -ge 4) { Say "camera moved during the block - repeat once"; Cap "pairshot b_v0r"; foreach ($c in $cand) { Cmd "psskip $c" 2; Cap "pairshot b_vr_$c" }; Cmd "psskip 0" 2; Cap "pairshot b_v9r"; $d2 = Still "b_v0r" "b_v9r"; Say "repeat stillness: diff $d2"; python $vs $out "b_v0r" ($cand | ForEach-Object { "b_vr_$_" }) | ForEach-Object { Say "  $_" } }
    if (-not $hit) {
        Say "no candidate raised edge/centre by 15 % - follow-up: every full-screen pass of the left eye render"
        $all = PostCrcs $true; Say "all left-eye full-screen passes: $($all -join ' ')"
        $extra = $all | Where-Object { $cand -notcontains $_ } | Select-Object -First 16
        foreach ($c in $extra) { Cmd "psskip $c" 2; Cap "pairshot b_w_$c" }
        Cmd "psskip 0" 2; Cap "pairshot b_w9"
        python $vs $out "b_v0" ($extra | ForEach-Object { "b_w_$_" }) "b_w9" | ForEach-Object { Say "  $_" }
    }
    Cmd "eyesame 0" 3

    # 2 - DLSS depth flag A/B, head still: edge flicker between consecutive shots
    Cmd "mark RECON0b 2: dlssdepthinv 0" 1
    Cmd "dlssdepthinv 0" 6
    for ($k = 1; $k -le 4; $k++) { Cap "pairshot b_d0_$k" }
    Cmd "dlssdepthinv 1" 6
    Cmd "mark RECON0b 2: dlssdepthinv 1 (as installed)" 1
    for ($k = 1; $k -le 4; $k++) { Cap "pairshot b_d1_$k" }
    $d = Still "b_d0_1" "b_d1_4"; Say "depth block stillness (first vs last): diff $d"
    Cmd "mark RECON0b done" 2
} finally {
    if (Alive) { Stop-Process -Id $script:proc.Id -Force; Start-Sleep 5 }
    MoveCaps
    Copy-Item "$akn\akn_log.txt" "$out\akn_log_recon0b.txt" -Force -ErrorAction SilentlyContinue
    Copy-Item "$out\akvr_settings.ini.jj" "$g\akvr_settings.ini" -Force
    Say "restored JJ's settings (DLLs unchanged: the installed RECON0 build); E: free $(FreeGB) GB"
}
