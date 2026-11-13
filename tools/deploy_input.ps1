param([string]$GameBin = 'J:\Gaming\New folder\steamapps\common\Batman Arkham Knight\Binaries\Win64')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'install\ModLoader.ps1')
if (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) { throw 'Close Batman Arkham Knight before deployment.' }
$source = Join-Path $repo 'build-controller-baseline\Release\dinput8.dll'
if (-not (Test-ModExport $source 'akvr_finalize_now') -or -not (Test-ModExport $source 'akvr_script_camera_finalize')) {
    throw 'Build the input baseline first: source payload is absent or lacks required VR/camera exports.'
}
if ((Get-AkvrProxyName $GameBin) -ne 'dinput8Hooked.dll') {
    throw 'This update requires the existing BmSDK/UAL chained installation; no loader layout was changed.'
}
$target = Join-Path $GameBin 'dinput8Hooked.dll'
if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw 'Existing AKVR payload missing. Use the full installer for an initial installation.' }
$preserved = @{}
foreach ($name in 'dinput8.dll','XINPUT9_1_0.dll','openvr_api.dll','akvr_settings.ini') {
    $path = Join-Path $GameBin $name
    if (Test-Path -LiteralPath $path -PathType Leaf) { $preserved[$path] = Get-ModHash $path }
}
$sourceHash = Get-ModHash $source
$oldHash = Get-ModHash $target
$backup = Join-Path (Split-Path -Parent $repo) ('installation-backups\controller-input-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $backup | Out-Null
$saved = Join-Path $backup 'dinput8Hooked.dll'
Copy-Item -LiteralPath $target -Destination $saved
if ((Get-ModHash $saved) -ne $oldHash) { throw 'Backup hash verification failed; deployment stopped.' }
@{ source=$source; target=$target; backup=$saved; oldHash=$oldHash; newHash=$sourceHash; preserved=$preserved } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $backup 'deployment.json') -Encoding UTF8
if (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) { throw 'Game started during preparation; deployment stopped.' }
if ((Get-ModHash $target) -ne $oldHash) { throw 'Installed payload changed during preparation; deployment stopped.' }
try {
    Copy-Item -LiteralPath $source -Destination $target -Force
    if ((Get-ModHash $target) -ne $sourceHash) { throw 'Installed payload hash does not match the source.' }
    foreach ($path in $preserved.Keys) {
        if ((Get-ModHash $path) -ne $preserved[$path]) { throw "Protected file changed during deployment: $path" }
    }
} catch {
    Copy-Item -LiteralPath $saved -Destination $target -Force
    if ((Get-ModHash $target) -ne $oldHash) { throw 'Deployment failed and rollback verification failed. Restore the saved DLL before launching.' }
    throw
}
Write-Host 'Input baseline installed and hash-verified. BmSDK loader, native stereo DLL and settings preserved.'
Write-Host "Backup: $saved"
Write-Host 'Launch using the existing Batman Arkham Knight (VR) shortcut, with Virtual Desktop/VDXR active.'
