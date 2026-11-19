param(
    [Parameter(Mandatory)][string]$GameRoot
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'install\ModLoader.ps1')
$game = (Resolve-Path -LiteralPath $GameRoot).Path
$bin = Join-Path $game 'Binaries\Win64'
$proxy = Get-AkvrProxyName $bin
if (!$proxy) { throw 'An installed AKVR runtime is required.' }
$runtime = Join-Path $bin $proxy
foreach ($symbol in 'akvr_batmobile_first_person','akvr_batmobile_animation_eye',
    'akvr_script_camera_finalize','akvr_batmobile_cockpit_finalize') {
    if (!(Test-ModExport $runtime $symbol)) { throw "The installed runtime lacks $symbol." }
}

$source = Join-Path $repo 'integrations\Roomscale'
$destination = (Resolve-Path -LiteralPath (Join-Path $game 'BmGame\Scripts\AKVRRoomscale')).Path
$legacy = Join-Path $game 'BmGame\Mods\FPVBatmobile'
$files = 'BatmobileCamera.cs','BatmobileCameraState.cs'
foreach ($name in $files) {
    if (Test-Path -LiteralPath (Join-Path $destination $name)) {
        throw "An integrated camera script is already installed: $name"
    }
}
$resolvedLegacy = (Resolve-Path -LiteralPath $legacy).Path
if ($resolvedLegacy -ne $legacy) { throw 'The old mod resolved to an unexpected path.' }
if (Get-Process BatmanAK -ErrorAction SilentlyContinue) { throw 'Close Batman Arkham Knight before deployment.' }

$backupRoot = Join-Path $game 'AKVR-backups'
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$backup = New-Item -ItemType Directory (Join-Path $backupRoot ("integrated-batmobile-camera-" + (Get-Date -Format yyyyMMdd-HHmmssfff)))
$archive = Join-Path $backup.FullName 'FPVBatmobile'
$manifest = [ordered]@{ game = $game; runtimeHash = Get-ModHash $runtime; installed = @{}; archivedMod = @{} }
foreach ($file in Get-ChildItem -LiteralPath $legacy -Recurse -File) {
    $manifest.archivedMod[[IO.Path]::GetRelativePath($legacy, $file.FullName)] = Get-ModHash $file.FullName
}
foreach ($name in $files) {
    $manifest.installed[(Join-Path $destination $name)] = Get-ModHash (Join-Path $source $name)
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $backup.FullName 'deployment.json')
if (Get-Process BatmanAK -ErrorAction SilentlyContinue) { throw 'Batman Arkham Knight started during staging.' }

$added = @()
try {
    Move-Item -LiteralPath $resolvedLegacy -Destination $archive
    foreach ($entry in $manifest.archivedMod.GetEnumerator()) {
        if ((Get-ModHash (Join-Path $archive $entry.Key)) -ne $entry.Value) { throw 'Backup hash mismatch.' }
    }
    foreach ($name in $files) {
        $target = Join-Path $destination $name
        if (Test-Path -LiteralPath $target) { throw "A script appeared during staging: $target" }
        $added += $target
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination $target
        if ((Get-ModHash $target) -ne $manifest.installed[$target]) { throw 'Installed script hash mismatch.' }
    }
    if ((Get-ModHash $runtime) -ne $manifest.runtimeHash) { throw 'The AKVR runtime changed during deployment.' }
} catch {
    foreach ($path in $added) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    if ((Test-Path -LiteralPath $archive) -and !(Test-Path -LiteralPath $legacy)) {
        Move-Item -LiteralPath $archive -Destination $legacy
    }
    throw
}
Write-Output "AKVR Batmobile camera installed. Rollback backup: $($backup.FullName)"
