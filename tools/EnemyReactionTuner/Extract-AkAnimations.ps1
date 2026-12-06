<#
.SYNOPSIS
  Extracts the real enemy animations from your Arkham Knight install for the Enemy Reaction Tuner.

.DESCRIPTION
  Runs UModel (UE Viewer, https://www.gildor.org/en/projects/umodel) on the game's packages to export the thug
  skeleton and every thug reaction AnimSet, then builds ak_anim_library.js next to this script.
  The game can be closed. The result is local only (git-ignored): it contains game data, so don't share it.
#>
param(
    [string]$GameRoot = 'K:\Gaming\New folder\steamapps\common\Batman Arkham Knight',
    [string]$UModel = (Join-Path (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))) 'external\umodel\umodel_64.exe'),
    [string]$WorkDir = (Join-Path $env:TEMP 'akvr_anim_export')
)
$ErrorActionPreference = 'Stop'
$settings = Join-Path $PSScriptRoot 'tuner_settings.json'
if (-not $PSBoundParameters.ContainsKey('GameRoot') -and (Test-Path -LiteralPath $settings)) {
    try { $saved = (Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json).gameRoot; if ($saved) { $GameRoot = $saved } } catch { }
}
$cooked = Join-Path $GameRoot 'BmGame\CookedPCConsole'
if (-not (Test-Path -LiteralPath (Join-Path $cooked 'Startup.upk'))) { throw "Arkham Knight packages not found under $cooked (pass -GameRoot)." }
if (-not (Test-Path -LiteralPath $UModel)) { throw "UModel not found at $UModel. Download umodel_win32.zip from gildor.org and pass -UModel <path to umodel_64.exe>." }
$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { throw 'Python 3 is required (python.exe on PATH).' }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null

# Package, object, class. Newest copy first (StartupPatch overrides Startup).
$exports = @(
    @('BmGame.upk', 'Thug_BM3_Skeleton_Skin', 'SkeletalMesh'),
    @('StartupPatch.upk', 'TG_BM_Beatdown', 'AnimSet'),
    @('StartupPatch.upk', 'TG_BM_Counter', 'AnimSet'),
    @('StartupPatch.upk', 'TG_BM_BatClaw_Slam', 'AnimSet'),
    @('StartupPatch.upk', 'TG_BM_Aerial', 'AnimSet'),
    @('StartupPatch.upk', 'TG_BM_Takedown', 'AnimSet'),
    @('StartupPatch.upk', 'TG_HitReaction', 'AnimSet'),
    @('BmGame.upk', 'TG_Combat_Knackered', 'AnimSet'),
    @('BmGame.upk', 'TG_Combat', 'AnimSet'),
    @('BmGame.upk', 'TG_Ragdoll_For_Code', 'AnimSet'),
    @('BmGame.upk', 'TGPipe_HitReaction', 'AnimSet')
)
foreach ($e in $exports) {
    Write-Host "Exporting $($e[1]) from $($e[0]) ..."
    & $UModel -game=batman4 "-path=$cooked" -export "-out=$WorkDir" $e[0] $e[1] $e[2] | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "UModel failed on $($e[1])" }
}
$out = Join-Path $PSScriptRoot 'ak_anim_library.js'
& $python.Source -I (Join-Path $PSScriptRoot 'build_anim_library.py') $WorkDir $out
if ($LASTEXITCODE -ne 0) { throw 'Building the animation library failed.' }
Write-Host "Done. Reload the Enemy Reaction Tuner to see the real animations."
