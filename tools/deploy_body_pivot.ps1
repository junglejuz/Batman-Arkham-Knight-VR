param([string]$GameRoot = 'J:\Gaming\New folder\steamapps\common\Batman Arkham Knight')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'install\ModLoader.ps1')
$bin = Join-Path $GameRoot 'Binaries\Win64'
if (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) { throw 'Close Batman before installing the combined body/IK payload.' }
if ((Get-AkvrProxyName $bin) -ne 'dinput8Hooked.dll') { throw 'Expected the existing UAL/BmSDK chain.' }
if ((Get-ModHash (Join-Path $bin 'BatmanAK.exe')).Replace('-','') -ne '2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB') { throw 'Executable identity differs from the inspected build.' }
function Assert-SourceGuard([string]$name) {
    $guard = Get-Content -LiteralPath (Join-Path $repo "build-body-pivot\source-guard\$name") -Raw | ConvertFrom-Json
    foreach ($p in $guard.PSObject.Properties) {
        $path = Join-Path $repo $p.Name
        if ((Get-ModHash $path).Replace('-','').ToLowerInvariant() -ne $p.Value) { throw "Concurrent source change: $($p.Name). Rebuild the combined payload before installing." }
    }
    if ($name -eq 'build-inputs.json') {
        $files = Get-ChildItem -LiteralPath (Join-Path $repo 'src'),(Join-Path $repo 'integrations') -Recurse -File |
            Where-Object { $_.Extension -in '.cpp','.h','.hpp','.cs' -and $_.FullName -notmatch '[\\/](obj|bin)[\\/]' }
        foreach ($file in $files) {
            $relative = $file.FullName.Substring($repo.Length+1)
            if ($null -eq $guard.PSObject.Properties[$relative]) { throw "New concurrent source: $relative. Rebuild before deployment." }
        }
    }
}
Assert-SourceGuard 'ik-before.json'
Assert-SourceGuard 'build-inputs.json'
# Installed scripts outside the update set are covered by the hash checks below.
$dll = Join-Path $repo 'build-body-pivot\Release\dinput8.dll'
foreach ($export in 'akvr_script_camera_finalize','akvr_body_follow_observe','akvr_arm_ik_evaluate','akvr_roomscale_prepare') {
    if (-not (Test-ModExport $dll $export)) { throw "Combined payload lacks $export" }
}
$sdk = Join-Path $bin 'sdk\BmSDK.dll'
& rtk proxy dotnet build (Join-Path $repo 'integrations\Roomscale\Roomscale.csproj') -c Release "-p:BmSdkDll=$sdk" -v:q
if ($LASTEXITCODE -ne 0) { throw 'Combined helper compilation failed.' }
Assert-SourceGuard 'build-inputs.json'
$updates = @(
    @{ Source=$dll; Target=(Join-Path $bin 'dinput8Hooked.dll'); Name='dinput8Hooked.dll' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\RoomscaleScript.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\RoomscaleScript.cs'); Name='RoomscaleScript.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BodyFacingPolicy.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BodyFacingPolicy.cs'); Name='BodyFacingPolicy.cs' }
)
$updates = @($updates | Where-Object { (Get-ModHash $_.Source) -ne (Get-ModHash $_.Target) })
if ($updates.Count -eq 0) { Write-Host 'Combined build is already installed.'; return }
$protected = @{}
foreach ($relative in 'Binaries\Win64\dinput8.dll','Binaries\Win64\XINPUT9_1_0.dll','Binaries\Win64\akvr_settings.ini','Binaries\Win64\openvr_api.dll','BmGame\Scripts','BmGame\Mods') {
    $path = Join-Path $GameRoot $relative
    if (-not (Test-Path -LiteralPath $path)) { continue }
    $files = if (Test-Path -LiteralPath $path -PathType Container) { Get-ChildItem -LiteralPath $path -File -Recurse } else { Get-Item -LiteralPath $path }
    foreach ($file in $files) { if ($file.FullName -notin $updates.Target) { $protected[$file.FullName] = Get-ModHash $file.FullName } }
}
$backup = Join-Path (Split-Path -Parent $repo) ('installation-backups\body-pivot-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $backup | Out-Null
foreach ($u in $updates) {
    $u.OldHash = Get-ModHash $u.Target; $u.NewHash = Get-ModHash $u.Source; $u.Backup = Join-Path $backup $u.Name
    Copy-Item -LiteralPath $u.Target -Destination $u.Backup
    if ((Get-ModHash $u.Backup) -ne $u.OldHash) { throw 'Backup verification failed.' }
}
@{ updates=$updates; preserved=$protected; headsetVerified=$false; isolatedBuild='build-body-pivot' } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $backup 'deployment.json') -Encoding UTF8
if (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) { throw 'Game started during preparation.' }
Assert-SourceGuard 'ik-before.json'; Assert-SourceGuard 'build-inputs.json'
foreach ($u in $updates) { if ((Get-ModHash $u.Target) -ne $u.OldHash) { throw 'Installed target changed during preparation.' } }
try {
    foreach ($u in $updates) { Copy-Item -LiteralPath $u.Source -Destination $u.Target -Force; if ((Get-ModHash $u.Target) -ne $u.NewHash) { throw 'Installed payload mismatch.' } }
    foreach ($path in $protected.Keys) { if ((Get-ModHash $path) -ne $protected[$path]) { throw "Protected file changed: $path" } }
} catch {
    foreach ($u in $updates) { Copy-Item -LiteralPath $u.Backup -Destination $u.Target -Force; if ((Get-ModHash $u.Target) -ne $u.OldHash) { throw 'Rollback verification failed.' } }
    throw
}
Write-Host "Combined body-pivot/IK build installed. IK sources/helper, loader, stereo and settings preserved. Backup: $backup"
