# AKVR-Version-Switch.ps1 - two versions of the Arkham Knight VR mod in one game folder (JJ 2026-12-06).
#   mine = JJ's own mod (AKVR dinput8.dll + AKN XINPUT9_1_0.dll)
#   fork = andyalpa's fork + the fast stereo mode (Ultimate ASI Loader as dinput8.dll, AKVR as dinput8Hooked.dll,
#          its AKN, BmSDK scripts and ASI plugins)
# Only the files whose names clash are swapped; each version keeps its own copy in akvr_versions\<name>\ together
# with its own akvr_settings.ini. The fork's other files (plugins\, sdk\, presets, BmGame\Scripts\AKVRRoomscale) stay
# in place: only the ASI loader loads them, and that loader is present only while the fork is active.
#   oldfill = JJ's own mod with the rebuilt-eye gap filling from BEFORE FPARMS (2026-12-09): today's AKVR dinput8.dll + the
#          pre-FPARMS AKN XINPUT9_1_0.dll, for an A/B of the infill (JJ 2026-12-10). Launcher: AKVR-Launch-VR-OldFill.bat
#   -To mine|fork|oldfill  make that version the active one (nothing happens if it already is)
#   -Launch           then start the game in VR (-SteamVR: through SteamVR), wait for it to close, and switch back to mine
param([ValidateSet('mine', 'fork', 'oldfill')][string]$To = 'mine', [switch]$Launch, [switch]$SteamVR)
$ErrorActionPreference = 'Stop'
$g = $PSScriptRoot
$root = Join-Path $g 'akvr_versions'
$activeFile = Join-Path $root 'active.txt'
$swap = @('dinput8.dll', 'dinput8Hooked.dll', 'XINPUT9_1_0.dll', 'akvr_settings.ini', 'akn\nvngx_dlss.dll')

function Test-GameRunning { [bool](Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) }

function Switch-Version([string]$want) {
    $active = if (Test-Path $activeFile) { (Get-Content $activeFile -Raw).Trim() } else { 'mine' }
    if ($active -eq $want) { return }
    if (Test-GameRunning) { throw 'Batman: Arkham Knight is running. Close it first.' }
    $from = Join-Path $root $active
    $into = Join-Path $root $want
    if (-not (Test-Path (Join-Path $into 'XINPUT9_1_0.dll'))) { throw "akvr_versions\$want is missing its files." }
    # keep the settings the active version saved while it ran
    Copy-Item (Join-Path $g 'akvr_settings.ini') (Join-Path $from 'akvr_settings.ini') -Force
    foreach ($f in $swap) {
        $dst = Join-Path $g $f
        $src = Join-Path $into $f
        if (Test-Path $src) { Copy-Item $src $dst -Force }
        elseif (Test-Path $dst) { Remove-Item $dst -Force }   # e.g. dinput8Hooked.dll when going back to mine
    }
    Set-Content -Path $activeFile -Value $want -NoNewline
    Write-Host "AKVR version now: $want"
}

if ($Launch -and (Test-GameRunning)) { Write-Host 'Batman: Arkham Knight is already running. Close it, then start it again.'; Read-Host 'Press Enter'; exit 1 }
Switch-Version $To
if (-not $Launch) { exit 0 }

if ($SteamVR) {
    $json = $null
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if ($steam -and (Test-Path "$steam\steamapps\common\SteamVR\steamxr_win64.json")) { $json = "$steam\steamapps\common\SteamVR\steamxr_win64.json" }
    if (-not $json) { Write-Host 'SteamVR was not found.'; Read-Host 'Press Enter'; exit 1 }
    $env:XR_RUNTIME_JSON = $json
}
$env:SteamAppId = '208650'
Start-Process -FilePath (Join-Path $g 'BatmanAK.exe') -ArgumentList '-akvr -akn -aknstereo' -WorkingDirectory $g
Write-Host 'Game started. Leave this window open: when the game closes, your own version is put back.'
Start-Sleep -Seconds 15
while (Test-GameRunning) { Start-Sleep -Seconds 3 }
Start-Sleep -Seconds 3
if ($To -ne 'mine') { Switch-Version 'mine' }
