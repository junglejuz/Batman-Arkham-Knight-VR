# RECON0 2026-12-06 (NOTES "TEST PLAN RECON0"; JJ: "you are free to use the fake headset") - the native-stereo frame map + baselines before
# any reconstruction code. Fake headset (xrsim), JJ's settings + DLLs backed up and restored. Captures are moved off the nearly full E: drive
# to akvr_native\re\run_2026-12-06_recon0 right after each one; the run stops if E: falls below 1.5 GB.
param([string]$out = "D:\Documents\Antigravity\VR_Modding\akvr_native\re\run_2026-12-06_recon0")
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

    # 1 - the frame map
    Cmd "mark RECON0 1: passmap (street, still)" 1
    Cmd "passmap" 3
    $pm = PmLines
    $done = $pm | Where-Object { $_ -like "*frame complete*" }
    $cut = $pm | Where-Object { $_ -like "*900 lines*" }
    Say "PASSMAP lines $($pm.Count), complete $([bool]$done), cut $([bool]$cut)"
    if (-not $pm) { Say "no PASSMAP lines - follow-up: trace + after"; Cmd "trace" 2; Cmd "after" 2 }
    elseif ($cut -and -not $done) { Say "cut - follow-up: passmap 2"; Cmd "passmap 2" 3 }
    Cmd "depthprobe 1" 3
    Cap "capmk r0_street"

    # 2 - flicker + speed baseline, native
    Cmd "mark RECON0 2: native baseline 20 s still" 1
    for ($k = 1; $k -le 8; $k++) { Cap "pairshot r0f$k" }
    Start-Sleep 8

    # 3 - one eye drawn (AFW) for the headroom number
    Cmd "mark RECON0 3: afw 1" 1
    Cmd "afw 1" 10
    for ($k = 1; $k -le 4; $k++) { Cap "pairshot r0a$k" }
    Start-Sleep 6
    Cmd "afw 0" 6
    Cmd "mark RECON0 3 end: afw 0" 1

    # 4 - vignette hunt: same spot, own lenses; then each full-screen pass of the LEFT eye after its last depth clear skipped once
    Cmd "mark RECON0 4: eyesame 2 + post pass skips" 1
    Cmd "eyesame 2" 3; Cap "pairshot r0v_base"
    $inLeft = $false; $afterClear = $false; $crcs = New-Object System.Collections.Generic.List[string]
    foreach ($l in $pm) {
        if ($l -like "*LEFT EYE RENDER BEGINS*") { $inLeft = $true; $afterClear = $false; continue }
        if ($l -like "*LEFT EYE RENDER ENDS*") { $inLeft = $false; continue }
        if ($inLeft -and $l -like "*DEPTH CLEAR*") { $afterClear = $true; $crcs.Clear(); continue }
        if ($inLeft -and $afterClear -and $l -match "\.\.\.(\d+) draws \(first pixel shader crc ([0-9A-F]{8})\)") {
            $n = [int]$Matches[1]; $c = $Matches[2]
            if ($n -ge 1 -and $n -le 4 -and $c -ne "00000000" -and -not $crcs.Contains($c)) { $crcs.Add($c) }
        }
    }
    Say "post-pass candidates after the left eye's last depth clear: $($crcs -join ' ')"
    $i = 0
    foreach ($c in $crcs) { if ($i -ge 14) { break }; $i++; Cmd "psskip $c" 2; Cap "pairshot r0v_$c" }
    Cmd "psskip 0" 2
    Cmd "eyesame 0" 3

    # 5 - DLSS depth flag A/B (features rebuild live)
    Cmd "mark RECON0 5: dlssdepthinv 0" 1
    Cmd "dlssdepthinv 0" 6
    for ($k = 1; $k -le 4; $k++) { Cap "pairshot r0d0_$k" }
    Cmd "dlssdepthinv 1" 6
    Cmd "mark RECON0 5: dlssdepthinv 1 (as installed)" 1
    for ($k = 1; $k -le 4; $k++) { Cap "pairshot r0d1_$k" }

    # 6 - detective mode (key X)
    Cmd "mark RECON0 6: detective" 1
    Focus; python $menu hold 0x58 0.15 | Out-Null; Start-Sleep 4
    Cmd "passmap 2" 3
    Cmd "depthprobe 1" 3
    Cap "capmk r0_det"
    Focus; python $menu hold 0x58 0.15 | Out-Null; Start-Sleep 4

    # 8 - markers with a head turn (MK1130 data)
    Cmd "mark RECON0 8: markers, head 15 right" 1
    Head "15 0 0"; Start-Sleep 3; Cap "capmk r0_mk15"; Head "0 0 0"; Start-Sleep 3; Cap "capmk r0_mk0"

    # 9 - map (TAB) and pause (Esc)
    Cmd "mark RECON0 9: map" 1
    Focus; python $menu key 0x09 | Out-Null; Start-Sleep 5; Cap "capmk r0_map"
    Focus; python $menu key 0x09 | Out-Null; Start-Sleep 4
    Cmd "mark RECON0 9: pause" 1
    Focus; python $menu key 0x1B | Out-Null; Start-Sleep 4; Cap "capmk r0_pause"
    Focus; python $menu key 0x1B | Out-Null; Start-Sleep 4
    Cmd "mark RECON0 done" 2
} finally {
    if (Alive) { Stop-Process -Id $script:proc.Id -Force; Start-Sleep 5 }
    MoveCaps
    Copy-Item "$akn\akn_log.txt" "$out\akn_log_recon0.txt" -Force -ErrorAction SilentlyContinue
    Copy-Item "$out\akvr_settings.ini.jj" "$g\akvr_settings.ini" -Force
    Say "restored JJ's settings (DLLs unchanged: the installed RECON0 build); E: free $(FreeGB) GB"
}
