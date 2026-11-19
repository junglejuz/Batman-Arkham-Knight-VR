param(
    [Parameter(Mandatory)][string]$GameRoot,
    [string]$RuntimePayload,
    [string]$ArmRegistrationPayload
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'install\ModLoader.ps1')
$bin = Join-Path $GameRoot 'Binaries\Win64'
if (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) { throw 'Close Batman Arkham Knight before deployment.' }
if ((Get-AkvrProxyName $bin) -ne 'dinput8Hooked.dll') { throw 'Expected the existing UAL/BmSDK chained installation.' }
$identity = (Get-ModHash (Join-Path $bin 'BatmanAK.exe')).Replace('-','')
if ($identity -ne '2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB') {
    throw 'Executable differs from the inspected build; deployment stopped.'
}
$sdk = Join-Path $bin 'sdk\BmSDK.dll'
& rtk proxy dotnet build (Join-Path $repo 'integrations\Roomscale\Roomscale.csproj') -c Release "-p:BmSdkDll=$sdk" -v:q
if ($LASTEXITCODE -ne 0) { throw 'Roomscale helper compilation failed.' }
$dll = if ($RuntimePayload) { $RuntimePayload } else { Join-Path $repo '..\builds\current\runtime\Release\dinput8.dll' }
foreach ($export in 'akvr_script_camera_finalize','akvr_roomscale_api_version','akvr_roomscale_prepare','akvr_roomscale_complete','akvr_roomscale_helper_report','akvr_body_follow_query','akvr_body_follow_observe','akvr_arm_ik_evaluate','akvr_direct_head_pose_read_v1') {
    if (-not (Test-ModExport $dll $export)) { throw "Built payload lacks $export; run tools/validate_input.ps1 first." }
}
$updates = @(
    @{ Source=$dll; Target=(Join-Path $bin 'dinput8Hooked.dll'); Name='dinput8Hooked.dll' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\RoomscaleScript.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\RoomscaleScript.cs'); Name='RoomscaleScript.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\GameplayButtonPrompts.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\GameplayButtonPrompts.cs'); Name='GameplayButtonPrompts.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BodyFacingPolicy.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BodyFacingPolicy.cs'); Name='BodyFacingPolicy.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\DirectHeadTracking.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\DirectHeadTracking.cs'); Name='DirectHeadTracking.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HeadPoseMath.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HeadPoseMath.cs'); Name='HeadPoseMath.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HeadsetGaze.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HeadsetGaze.cs'); Name='HeadsetGaze.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ArmIkProbe.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ArmIkProbe.cs'); Name='ArmIkProbe.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HandFingerRig.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HandFingerRig.cs'); Name='HandFingerRig.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HandPoseTuning.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HandPoseTuning.cs'); Name='HandPoseTuning.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeGrab.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeGrab.cs'); Name='CapeGrab.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatmobileHandles.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatmobileHandles.cs'); Name='BatmobileHandles.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatmobileBattleMonitor.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatmobileBattleMonitor.cs'); Name='BatmobileBattleMonitor.cs' }
)
if ($ArmRegistrationPayload) {
    if (-not (Test-ModExport $dll 'akvr_read_hand_gesture') -or
        -not (Test-ModExport $ArmRegistrationPayload 'akvr_finger_evaluation_bind_v2')) {
        throw 'The runtime and arm registration payload must both support hand gestures.'
    }
    $updates += @{ Source=$ArmRegistrationPayload; Target=(Join-Path $bin 'plugins\AkvrArmRegistration.asi'); Name='AkvrArmRegistration.asi' }
}
$preserved = @{}
foreach ($relative in 'Binaries\Win64\dinput8.dll','Binaries\Win64\XINPUT9_1_0.dll','Binaries\Win64\openvr_api.dll',
    'Binaries\Win64\akvr_settings.ini','Binaries\Win64\sdk','Binaries\Win64\plugins','BmGame\Scripts','BmGame\Mods') {
    $path = Join-Path $GameRoot $relative
    if (-not (Test-Path -LiteralPath $path)) { continue }
    $files = if (Test-Path -LiteralPath $path -PathType Container) { Get-ChildItem -LiteralPath $path -File -Recurse } else { Get-Item -LiteralPath $path }
    foreach ($file in $files) {
        if ($file.FullName -notin $updates.Target) { $preserved[$file.FullName] = Get-ModHash $file.FullName }
    }
}
$backup = Join-Path (Split-Path -Parent $repo) ('installation-backups\roomscale-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $backup | Out-Null
. (Join-Path $PSScriptRoot 'grapnel_prompt_locale.ps1')
$locale = Join-Path $GameRoot 'BmGame\Localization\INT\GFxUI.int'
$localePayload = Join-Path $backup 'GFxUI-akvr.int'
New-GrapnelPromptLocale $locale $localePayload
$updates += @{ Source=$localePayload; Target=$locale; Name='GFxUI.int' }
foreach ($u in $updates) {
    $u.Existed = Test-Path -LiteralPath $u.Target -PathType Leaf
    $u.NewHash = Get-ModHash $u.Source
    $u.Backup = Join-Path $backup $u.Name
    if ($u.Existed) {
        $u.OldHash = Get-ModHash $u.Target
        Copy-Item -LiteralPath $u.Target -Destination $u.Backup
        if ((Get-ModHash $u.Backup) -ne $u.OldHash) { throw 'Backup verification failed.' }
    }
}
@{ updates=$updates; executable=$identity; preserved=$preserved; headsetVerified=$false } |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $backup 'deployment.json') -Encoding UTF8
if (Get-Process -Name BatmanAK -ErrorAction SilentlyContinue) { throw 'Game started during preparation.' }
foreach ($u in $updates) {
    if ($u.Existed -and (Get-ModHash $u.Target) -ne $u.OldHash) { throw 'Target changed during preparation.' }
    if (-not $u.Existed -and (Test-Path -LiteralPath $u.Target)) { throw 'Target appeared during preparation.' }
}
try {
    foreach ($u in $updates) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $u.Target) -Force | Out-Null
        Copy-Item -LiteralPath $u.Source -Destination $u.Target -Force
        if ((Get-ModHash $u.Target) -ne $u.NewHash) { throw 'Installed hash mismatch.' }
    }
    foreach ($path in $preserved.Keys) {
        if ((Get-ModHash $path) -ne $preserved[$path]) { throw "Protected file changed: $path" }
    }
} catch {
    foreach ($u in $updates) {
        if ($u.Existed) {
            Copy-Item -LiteralPath $u.Backup -Destination $u.Target -Force
            if ((Get-ModHash $u.Target) -ne $u.OldHash) { throw "Rollback failed: $($u.Target)" }
        } elseif (Test-Path -LiteralPath $u.Target) { Remove-Item -LiteralPath $u.Target -Force }
    }
    throw
}
Write-Host "Roomscale payload and helper installed; default off, lean zone 25 cm. Backup: $backup"
Write-Host "Protected files verified: $($preserved.Count). Headset acceptance pending."
