# HS1 2026-11-27 (JJ: grapple reticle should glide with the head like Arkham City): HEADSTEER test switch - head kept in the camera
# rotation the game reads back, on foot. Question: does the game's own camera rotation stay put with a held head turn, or does the head
# feed back (drift / spin)? Read "HEADSTEER: game's own camera yaw .. pitch .." lines between the marks.
# JJ's akvr_settings.ini + installed XINPUT9_1_0.dll + dinput8.dll backed up and restored.
param([string]$scr = "$env:TEMP\akn_hs1")
$g = "E:\Games\Steam\steamapps\common\Batman Arkham Knight\Binaries\Win64"
$akn = "$g\akn"; $root = "D:\Documents\Antigravity\VR_Modding"
$xs = "$env:LOCALAPPDATA\AKN\xrsim"; $tools = "$root\ac6vr\tools\xrsim-tools"
$menu = "$PSScriptRoot\akmenu.py"
if (Get-Process | Where-Object { $_.Path -like "*steamapps*" -and $_.Path -notlike "*SteamVR*" }) { "another game is running - stop"; exit 1 }
New-Item -ItemType Directory -Force -Path $scr | Out-Null
Copy-Item "$g\akvr_settings.ini" "$scr\akvr_settings.ini.jj" -Force
$bk = "$root\akvr\diagnostics\before-HS1-20261127"
if (-not (Test-Path $bk)) { New-Item -ItemType Directory -Force -Path $bk | Out-Null; Copy-Item "$g\dinput8.dll", "$g\XINPUT9_1_0.dll", "$g\akvr_settings.ini" $bk -Force }
Copy-Item "$root\akvr_native\build\Release\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force
Copy-Item "$root\akvr\build-dinput8\Release\dinput8.dll" "$g\dinput8.dll" -Force
function Say($m) { $l = "{0:HH:mm:ss} {1}" -f (Get-Date), $m; $l; Add-Content "$scr\hs1_steps.txt" $l }
function Alive { [bool](Get-Process BatmanAK -ErrorAction SilentlyContinue) }
function Cmd($c, $w) { if (-not (Alive)) { return }; Set-Content "$akn\command.txt" $c; for ($i = 0; $i -lt 30 -and (Test-Path "$akn\command.txt"); $i++) { Start-Sleep -Milliseconds 100 }; Say "sent: $c"; Start-Sleep $w }
function Head($r) { try { & "$tools\xrsim-cmd.ps1" -Dir $xs -Quiet "head rot $r" | Out-Null; Say "head rot $r" } catch { Say "head cmd failed $_" } }
function Focus { python $menu click 0.98 0.97 | Out-Null; Start-Sleep -Milliseconds 400 }
function InMenu { $l = Select-String -Path "$akn\akn_log.txt" -Pattern "  main menu (-?\d)" | Select-Object -Last 1; return ($l -and $l.Matches[0].Groups[1].Value -eq "1") }
try {
    $env:XR_RUNTIME_JSON = "$xs\akn_xrsim64.json"; $env:BVR_XRSIM_DIR = $xs; $env:SteamAppId = "208650"
    Start-Process -FilePath "$g\BatmanAK.exe" -ArgumentList "-akvr", "-akn", "-aknstereo" -WorkingDirectory $g
    $t0 = Get-Date
    for ($i = 0; $i -lt 60; $i++) { Start-Sleep 1; $p = Get-Process BatmanAK -ErrorAction SilentlyContinue; if ($p -and $p.MainWindowHandle -ne 0) { break } }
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
    Say "in gameplay"
    Cmd "rotlog 1" 1
    Head "0 0 0"; Start-Sleep 4
    Say "mouse 300 right (game camera must turn)"; Focus; python $menu mouse 300 0 | Out-Null; Start-Sleep 4
    Say "mouse 300 left"; Focus; python $menu mouse -300 0 | Out-Null; Start-Sleep 4
    Cmd "mark HS1 control: headsteer 0, head turned 25 right" 1; Head "25 0 0"; Start-Sleep 8; Head "0 0 0"; Start-Sleep 4
    Cmd "headsteer 1" 1
    Cmd "mark HS1 A: headsteer 1, head straight" 1; Start-Sleep 6
    Cmd "mark HS1 B: headsteer 1, head turned 25 right" 1; Head "25 0 0"; Start-Sleep 12
    Cmd "mark HS1 C: headsteer 1, head up 15" 1; Head "0 15 0"; Start-Sleep 10
    Cmd "mark HS1 D: headsteer 1, head straight again" 1; Head "0 0 0"; Start-Sleep 5
    Say "mouse 300 right with headsteer on"; Focus; python $menu mouse 300 0 | Out-Null; Start-Sleep 5
    Cmd "headsteer 0" 1
    Cmd "mark HS1 E: headsteer 0" 1; Start-Sleep 5
    Cmd "rotlog 0" 1
} finally {
    if (Alive) { Stop-Process -Name BatmanAK -Force; Start-Sleep 5 }
    Copy-Item "$akn\akn_log.txt" "$scr\akn_log_hs1.txt" -Force -ErrorAction SilentlyContinue
    Copy-Item "$scr\akvr_settings.ini.jj" "$g\akvr_settings.ini" -Force
    Copy-Item "$bk\XINPUT9_1_0.dll" "$g\XINPUT9_1_0.dll" -Force
    Copy-Item "$bk\dinput8.dll" "$g\dinput8.dll" -Force
    Say "restored JJ's settings + both DLLs"
}
