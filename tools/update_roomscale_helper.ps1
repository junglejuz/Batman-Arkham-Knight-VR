param([string]$GameRoot = 'J:\Gaming\New folder\steamapps\common\Batman Arkham Knight')
# Script-only update: BmSDK compiles off-thread and activates on the engine
# synchronization context. Never replace a loaded native DLL from this tool.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'install\ModLoader.ps1')
$bin = Join-Path $GameRoot 'Binaries\Win64'
$native = Join-Path $bin 'dinput8Hooked.dll'
$builtNative = Join-Path $repo 'build-controller-baseline\Release\dinput8.dll'
if ((Get-ModHash $native) -ne (Get-ModHash $builtNative)) { throw 'Native build differs from installation. Use full deployment with the game closed.' }
if (-not (Test-ModExport $native 'akvr_roomscale_helper_report')) { throw 'Installed roomscale diagnostics ABI is missing.' }
$source = Join-Path $repo 'integrations\Roomscale\RoomscaleScript.cs'
$target = Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\RoomscaleScript.cs'
$policy = Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BodyFacingPolicy.cs'
if (-not (Test-Path -LiteralPath $policy) -or (Get-ModHash $policy) -ne (Get-ModHash (Join-Path $repo 'integrations\Roomscale\BodyFacingPolicy.cs'))) {
    throw 'Facing policy is missing or differs; use full deployment with the game closed to update matching files.'
}
$armProbe = Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ArmIkProbe.cs'
if (-not (Test-Path -LiteralPath $armProbe) -or (Get-ModHash $armProbe) -ne (Get-ModHash (Join-Path $repo 'integrations\Roomscale\ArmIkProbe.cs'))) {
    throw 'IK probe is missing or differs; use full deployment with the game closed to update matching files.'
}
if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw 'Existing helper missing; use full deployment.' }
$sdk = Join-Path $bin 'sdk\BmSDK.dll'
& rtk proxy dotnet build (Join-Path $repo 'integrations\Roomscale\Roomscale.csproj') -c Release "-p:BmSdkDll=$sdk" -v:q
if ($LASTEXITCODE -ne 0) { throw 'Helper compilation failed.' }
$protected = @{}
foreach ($name in 'dinput8Hooked.dll','dinput8.dll','XINPUT9_1_0.dll','akvr_settings.ini') {
    $path = Join-Path $bin $name
    if (Test-Path -LiteralPath $path -PathType Leaf) { $protected[$path] = Get-ModHash $path }
}
$oldHash = Get-ModHash $target
$newHash = Get-ModHash $source
$backup = Join-Path (Split-Path -Parent $repo) ('installation-backups\roomscale-helper-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $backup | Out-Null
$saved = Join-Path $backup 'RoomscaleScript.cs'
Copy-Item -LiteralPath $target -Destination $saved
if ((Get-ModHash $saved) -ne $oldHash) { throw 'Backup verification failed.' }
@{ target=$target; backup=$saved; oldHash=$oldHash; newHash=$newHash; preserved=$protected; nativeReplaced=$false } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $backup 'deployment.json') -Encoding UTF8
if ((Get-ModHash $target) -ne $oldHash) { throw 'Helper changed during preparation.' }
try {
    Copy-Item -LiteralPath $source -Destination $target -Force
    if ((Get-ModHash $target) -ne $newHash) { throw 'Helper copy verification failed.' }
    # Settings may legitimately change while the game is running. Only assert
    # immutable native payload hashes here; this tool never writes settings.
    foreach ($path in $protected.Keys) {
        if ($path -notlike '*akvr_settings.ini' -and (Get-ModHash $path) -ne $protected[$path]) { throw "Native file changed: $path" }
    }
} catch {
    Copy-Item -LiteralPath $saved -Destination $target -Force
    if ((Get-ModHash $target) -ne $oldHash) { throw 'Helper rollback verification failed.' }
    throw
}
Write-Host "Helper updated and hash-verified. BmSDK hot reload should activate it on a world tick. Backup: $saved"
