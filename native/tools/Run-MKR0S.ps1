# MKR-0S 2026-12-10 - fake-headset self-check + first data of the marker redesign probes (NOTES "TEST PLAN MKR-0S"; JJ asleep: "free to
# proceed with this plan using the fake headset ... continue the current game and just spin in circles"). New AKN + AKVR installed for the
# run only (root files; JJ's mine slot untouched), JJ's logs / settings / DLLs backed up and put back. Head-only moves through xrsim; game
# keys only for the title menu (log says main menu) and, if no marker is found anywhere, one short walk forward (JJ allowed "move around").
param([string]$out = "D:\Documents\Antigravity\VR_Modding\akvr_native\re\run_2026-12-10_mkr0s")
$g = "E:\Games\Steam\steamapps\common\Batman Arkham Knight\Binaries\Win64"
$akn = "$g\akn"; $root = "D:\Documents\Antigravity\VR_Modding"
$xs = "$env:LOCALAPPDATA\AKN\xrsim"; $tools = "$root\ac6vr\tools\xrsim-tools"
$menu = "$PSScriptRoot\akmenu.py"
if (Get-Process | Where-Object { $_.Path -like "*steamapps*" -and $_.Path -notlike "*SteamVR*" }) { "another game is running - stop"; exit 1 }
if ((Get-Content "$g\akvr_versions\active.txt" -ErrorAction SilentlyContinue) -ne "mine") { "active version is not mine - stop"; exit 1 }
New-Item -ItemType Directory -Force -Path $out | Out-Null
foreach ($f in "akn_log.txt", "akn_log_prev.txt", "akn_log_prev2.txt") { if (Test-Path "$akn\$f") { Copy-Item "$akn\$f" "$out\jj_before_$f" -Force } }
$bk = "$root\akvr\diagnostics\before-MKR0S-20261210"; New-Item -ItemType Directory -Force -Path $bk | Out-Null
if (-not (Test-Path "$bk\XINPUT9_1_0.dll")) { Copy-Item "$g\XINPUT9_1_0.dll" "$bk\XINPUT9_1_0.dll" -Force; Copy-Item "$g\dinput8.dll" "$bk\dinput8.dll" -Force; Copy-Item "$g\akvr_settings.ini" "$bk\akvr_settings.ini" -Force }
Copy-Item "$g\akvr_settings.ini" "$out\akvr_settings.ini.jj" -Force
Copy-Item "$root\akvr\native\build\Release\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force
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
function Head($y, $p) { try { & "$tools\xrsim-cmd.ps1" -Dir $xs -Quiet "head rot $y $p 0" | Out-Null } catch { Say "head cmd failed $_" } }
function Focus { python $menu click 0.98 0.97 | Out-Null; Start-Sleep -Milliseconds 400 }
function InMenu { $l = Select-String -Path "$akn\akn_log.txt" -Pattern "  main menu (-?\d)" | Select-Object -Last 1; return ($l -and $l.Matches[0].Groups[1].Value -eq "1") }
function LogLast($pat) { $l = Select-String -Path "$akn\akn_log.txt" -Pattern $pat | Select-Object -Last 1; if ($l) { return $l.Line } else { return "" } }
function LogCount($pat) { return @(Select-String -Path "$akn\akn_log.txt" -Pattern $pat).Count }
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
try {
    Say "E: free $(FreeGB) GB"
    if ((FreeGB) -lt 1.2) { Say "E: too full - stop"; exit 4 }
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
    Start-Sleep 2; if (InMenu) { Focus; python $menu key 0x0D | Out-Null }
    Say ("Continue pressed ({0:N0} s after launch)" -f ((Get-Date) - $t0).TotalSeconds)
    for ($try = 0; $try -lt 2; $try++) { Start-Sleep 8; if (-not (InMenu)) { break }; Say "still in the main menu - Enter again"; Focus; python $menu key 0x0D | Out-Null }
    $ws = python "$PSScriptRoot\wait_steady.py" 8 20 60 --after-hitch; Say "$ws"
    if (InMenu) { Say "did not leave the main menu - stop"; exit 2 }
    Say ("exports: " + (LogLast "MKR: AKVR exports|MKR: .*GFx natives|execProject"))
    Head 0 0; Start-Sleep 2
    # T0: instance table on; sweep the head to find markers (instances + projected points)
    Cmd "mkr tree 1" 3
    Say ("exports: " + (LogLast "MKR: AKVR exports"))
    $best = @(-1, 0, 0, 0)
    foreach ($walk in 0, 1) {
        foreach ($y in 0, 45, 90, 135, 180, 225, 270, 315) {
            foreach ($p in 0, -20) {
                Head $y $p; Start-Sleep 2.2
                $s = Status; Say ("  sweep yaw $y pitch $p : instances {0} Project/s {1}" -f $s[0], $s[1])
                $score = $s[0] * 10 + [math]::Min($s[1], 9)
                if ($score -gt $best[0]) { $best = @($score, $y, $p, $s[0]) }
            }
        }
        if ($best[3] -gt 0 -or $walk -eq 1) { break }
        Say "no marker instance at any heading - walk forward 1.2 s (JJ: move around a little), sweep again"
        Head 0 0; Focus; python $menu hold 0x57 1.2 | Out-Null; Start-Sleep 3
    }
    $yc = $best[1]; $pc = $best[2]
    Say "best heading yaw $yc pitch $pc (instances $($best[3]))"
    Head $yc $pc; Start-Sleep 3
    Cmd "capmk mkr0s_best" 6; MoveCaps
    if ((FreeGB) -lt 1.0) { Say "E: low - skip further pictures" }
    # T1 still control, T2 spin control (old path, no z mark)
    Census 240 "T1_still_z0" 0 $yc $pc
    Census 480 "T2_spin_z0" 40 $yc $pc
    # T3 / T4: z mark on
    Cmd "mkr zmark 1" 3
    Census 240 "T3_still_z1" 0 $yc $pc
    Census 480 "T4_spin_z1" 40 $yc $pc
    Cmd "capmk mkr0s_z1" 6; MoveCaps
    # T5: z mark off again - the marks must be gone
    Cmd "mkr zmark 0" 3
    Census 120 "T5_still_z0_after" 0 $yc $pc
    # T6: PROJSEQ while the head moves (game thread)
    Cmd "mkr projseq 300" 0
    Spin $yc $pc 40 10
    Cmd "mkr projseq 0" 1
    Say ("projseq lines: " + (LogCount "PROJSEQ "))
    # T7: wider spin (markers at the edge / behind) with z mark, longest census
    Cmd "mkr zmark 1" 3
    Census 600 "T7_widespin_z1" 90 $yc $pc
    Cmd "mkr zmark 0" 2
    Cmd "mkr tree 0" 1
    Cmd "mark MKR0S done" 2
} finally {
    if (Alive) { Stop-Process -Id $script:proc.Id -Force; Start-Sleep 5 }
    MoveCaps
    Copy-Item "$akn\akn_log.txt" "$out\akn_log_mkr0s.txt" -Force -ErrorAction SilentlyContinue
    if (Test-Path "$akn\mkr") { Get-ChildItem "$akn\mkr\census_*.csv" | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Move-Item $_.FullName $out -Force } }
    Get-ChildItem $g -Include "VR-Log.txt","akvr_startup_log.txt" -Path "$g\*" -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Copy-Item $_.FullName $out -Force }
    Copy-Item "$out\akvr_settings.ini.jj" "$g\akvr_settings.ini" -Force
    Copy-Item "$bk\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force; Copy-Item "$bk\dinput8.dll" "$g\dinput8.dll" -Force
    Say "restored JJ's settings and the DLLs from before the run; E: free $(FreeGB) GB"
}
