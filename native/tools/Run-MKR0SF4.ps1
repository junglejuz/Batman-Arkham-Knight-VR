# MKR-0SF 2026-12-10 - the same owner probe on the FORK (andyalpa): fork slot backed up, fork builds put in as dinput8Hooked.dll +
# XINPUT9_1_0.dll (never dinput8.dll = the ASI loader), switched with JJ's AKVR-Version-Switch.ps1, switched back to mine and restored after.
# Was: MKR-0S3 2026-12-10 - owner probe (Scaleform bundle draw -> AKVR marker tree node). Was MKR-0S2: call stacks of HUD draws (O1 search), same frame as MKR-0S. Was: MKR-0S 2026-12-10 - fake-headset self-check + first data of the marker redesign probes (NOTES "TEST PLAN MKR-0S"; JJ asleep: "free to
# proceed with this plan using the fake headset ... continue the current game and just spin in circles"). New AKN + AKVR installed for the
# run only (root files; JJ's mine slot untouched), JJ's logs / settings / DLLs backed up and put back. Head-only moves through xrsim; game
# keys only for the title menu (log says main menu) and, if no marker is found anywhere, one short walk forward (JJ allowed "move around").
param([string]$out = "D:\Documents\Antigravity\VR_Modding\akvr_native\re\run_2026-12-10_mkr0sF4")
$g = "E:\Games\Steam\steamapps\common\Batman Arkham Knight\Binaries\Win64"
$akn = "$g\akn"; $root = "D:\Documents\Antigravity\VR_Modding"
$xs = "$env:LOCALAPPDATA\AKN\xrsim"; $tools = "$root\ac6vr\tools\xrsim-tools"
$menu = "$PSScriptRoot\akmenu.py"
if (Get-Process | Where-Object { $_.Path -like "*steamapps*" -and $_.Path -notlike "*SteamVR*" }) { "another game is running - stop"; exit 1 }
if ((Get-Content "$g\akvr_versions\active.txt" -ErrorAction SilentlyContinue) -ne "mine") { "active version is not mine - stop"; exit 1 }
New-Item -ItemType Directory -Force -Path $out | Out-Null
foreach ($f in "akn_log.txt", "akn_log_prev.txt", "akn_log_prev2.txt") { if (Test-Path "$akn\$f") { Copy-Item "$akn\$f" "$out\jj_before_$f" -Force } }
$fs = "$g\akvr_versions\fork"; $bk = "$root\akvr\diagnostics\before-MKR0SF-20261210"; New-Item -ItemType Directory -Force -Path $bk | Out-Null
foreach ($f in "dinput8Hooked.dll", "XINPUT9_1_0.dll", "akvr_settings.ini", "dinput8.dll") { Copy-Item "$fs\$f" "$bk\fork_$f" -Force }
Copy-Item "$g\akvr_settings.ini" "$bk\root_akvr_settings.ini" -Force; Copy-Item "$g\akvr_versions\mine\akvr_settings.ini" "$bk\mine_akvr_settings.ini" -Force
$h0 = (Get-FileHash "$g\dinput8.dll").Hash + (Get-FileHash "$g\XINPUT9_1_0.dll").Hash
Copy-Item "$root\akvr_prmerge\build-fork\Release\dinput8.dll" "$fs\dinput8Hooked.dll" -Force
Copy-Item "$root\akvr_prmerge\native\build\Release\XINPUT9_1_0.dll" "$fs\XINPUT9_1_0.dll" -Force
& powershell -NoProfile -ExecutionPolicy Bypass -File "$g\AKVR-Version-Switch.ps1" -To fork
if ((Get-Content "$g\akvr_versions\active.txt") -ne "fork") { "switch to fork failed"; exit 5 }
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
    Cmd "mkr tree 1" 2
    Head 0 0; Start-Sleep 2
    Say ("hooks: " + (LogLast "bundle draws hooked"))
    $n0 = LogCount "MKR census done"
    Cmd "mkr ownerkeys 30" 0; Cmd "mkr owner 6" 0
    $r = WaitCensus $n0 90; Say "owner still : $r"
    if ($r -match "-> (.+\.csv)") { Add-Content "$out\census_files.txt" "still $($Matches[1])" }
    $n0 = LogCount "MKR census done"
    Cmd "mkr owner 10" 0
    $r = WaitCensus $n0 90; Say "owner spin : $r"
    if ($r -match "-> (.+\.csv)") { Add-Content "$out\census_files.txt" "spin $($Matches[1])" }
    for ($k = 0; $k -lt 6; $k++) {
        python $menu mouse 500 0 | Out-Null; Start-Sleep 2
        $n0 = LogCount "MKR census done"
        Cmd "mkr ownerkeys 12" 0; Cmd "mkr owner 6" 0
        $r = WaitCensus $n0 60; Say "owner turn $k : $r"
        if ($r -match "-> (.+\.csv)") { Add-Content "$out\census_files.txt" "turn$k $($Matches[1])" }
    }
    Head 0 0
    Say ("owner lines: " + (LogCount "MKR owner"))
    Cmd "mkr tree 0" 1
    Cmd "mark MKR0S3 done" 2
} finally {
    if (Alive) { Stop-Process -Id $script:proc.Id -Force; Start-Sleep 5 }
    MoveCaps
    Copy-Item "$akn\akn_log.txt" "$out\akn_log_mkr0s.txt" -Force -ErrorAction SilentlyContinue
    if (Test-Path "$akn\mkr") { Get-ChildItem "$akn\mkr\census_*.csv" | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Move-Item $_.FullName $out -Force } }
    Get-ChildItem $g -Include "VR-Log.txt","akvr_startup_log.txt" -Path "$g\*" -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -gt $tStart } | ForEach-Object { Copy-Item $_.FullName $out -Force }
    & powershell -NoProfile -ExecutionPolicy Bypass -File "$g\AKVR-Version-Switch.ps1" -To mine
    foreach ($f in "dinput8Hooked.dll", "XINPUT9_1_0.dll", "akvr_settings.ini", "dinput8.dll") { Copy-Item "$bk\fork_$f" "$fs\$f" -Force }
    Copy-Item "$bk\root_akvr_settings.ini" "$g\akvr_settings.ini" -Force; Copy-Item "$bk\mine_akvr_settings.ini" "$g\akvr_versions\mine\akvr_settings.ini" -Force
    $h1 = (Get-FileHash "$g\dinput8.dll").Hash + (Get-FileHash "$g\XINPUT9_1_0.dll").Hash
    Say ("active: " + (Get-Content "$g\akvr_versions\active.txt") + "; root DLLs same as before: " + ($h0 -eq $h1) + "; hooked dll at root: " + (Test-Path "$g\dinput8Hooked.dll"))
    Say "restored the fork slot, mine active again; E: free $(FreeGB) GB"
}
