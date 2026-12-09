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
$hasLegacyBatmobile = Test-Path -LiteralPath (Join-Path $GameRoot 'BmGame\Mods\FPVBatmobile')
$identity = (Get-ModHash (Join-Path $bin 'BatmanAK.exe')).Replace('-','')
if ($identity -ne '2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB') {
    throw 'Executable differs from the inspected build; deployment stopped.'
}
$sdk = Join-Path $bin 'sdk\BmSDK.dll'
& rtk proxy dotnet build (Join-Path $repo 'integrations\Roomscale\Roomscale.csproj') -c Release "-p:BmSdkDll=$sdk" -v:q
if ($LASTEXITCODE -ne 0) { throw 'Roomscale helper compilation failed.' }
$dll = if ($RuntimePayload) { $RuntimePayload } else { Join-Path $repo '..\builds\current\runtime\Release\dinput8.dll' }
$wristScript = Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\WristHologram.cs'
foreach ($export in 'akvr_forearm_settings','akvr_forearm_beam_enabled','akvr_forearm_select_stick') {
    if (-not (Test-ModExport $dll $export)) { throw "The forearm wheel requires $export. Rebuild the combined runtime." }
}
if (Test-ModExport $dll 'akvr_forearm_map_active') { throw 'The combined runtime still contains the paused forearm map. Rebuild it before deployment.' }
foreach ($export in 'akvr_glide_kick_input','akvr_script_camera_finalize','akvr_roomscale_api_version','akvr_roomscale_prepare','akvr_roomscale_complete','akvr_roomscale_helper_report','akvr_body_follow_query','akvr_body_follow_observe','akvr_arm_ik_evaluate','akvr_direct_head_pose_read_v1','akvr_batmobile_battle_camera','akvr_batmobile_battle_ray','akvr_batmobile_battle_depth','akvr_batmobile_battle_hit','akvr_arm_ik_read_battle_switch_grip','akvr_batmobile_cockpit_driver','akvr_combat_crouch_drop_v1') {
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
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ArmTrackingReturn.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ArmTrackingReturn.cs'); Name='ArmTrackingReturn.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\PlayableRigCorrection.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\PlayableRigCorrection.cs'); Name='PlayableRigCorrection.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\PlayableCharacterProfile.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\PlayableCharacterProfile.cs'); Name='PlayableCharacterProfile.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\LadderGripMotion.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\LadderGripMotion.cs'); Name='LadderGripMotion.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ManualLadder.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ManualLadder.cs'); Name='ManualLadder.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\LadderLegPose.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\LadderLegPose.cs'); Name='LadderLegPose.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HandFingerRig.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HandFingerRig.cs'); Name='HandFingerRig.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HandPoseTuning.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HandPoseTuning.cs'); Name='HandPoseTuning.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HandPhysicsGeometry.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HandPhysicsGeometry.cs'); Name='HandPhysicsGeometry.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HandContactSolver.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HandContactSolver.cs'); Name='HandContactSolver.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatmanBodyCollisionData.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatmanBodyCollisionData.cs'); Name='BatmanBodyCollisionData.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\FingerSurfaceSolver.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\FingerSurfaceSolver.cs'); Name='FingerSurfaceSolver.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\WorldPropGrab.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\WorldPropGrab.cs'); Name='WorldPropGrab.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CharacterContactGrab.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CharacterContactGrab.cs'); Name='CharacterContactGrab.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeGrab.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeGrab.cs'); Name='CapeGrab.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeStunTrace.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeStunTrace.cs'); Name='CapeStunTrace.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeStunSweep.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeStunSweep.cs'); Name='CapeStunSweep.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeStunPhysics.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeStunPhysics.cs'); Name='CapeStunPhysics.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeStunSkin.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeStunSkin.cs'); Name='CapeStunSkin.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CapeStunContact.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CapeStunContact.cs'); Name='CapeStunContact.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatmobileHandles.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatmobileHandles.cs'); Name='BatmobileHandles.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatmobileBattleMonitor.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatmobileBattleMonitor.cs'); Name='BatmobileBattleMonitor.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatarangHandThrow.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatarangHandThrow.cs'); Name='BatarangHandThrow.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\GadgetPoseOverride.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\GadgetPoseOverride.cs'); Name='GadgetPoseOverride.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\GadgetHolsterProbe.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\GadgetHolsterProbe.cs'); Name='GadgetHolsterProbe.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\GadgetHolsters.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\GadgetHolsters.cs'); Name='GadgetHolsters.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\HudModuleBridge.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\HudModuleBridge.cs'); Name='HudModuleBridge.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\TorsoLeanPolicy.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\TorsoLeanPolicy.cs'); Name='TorsoLeanPolicy.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CombatHandMotion.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CombatHandMotion.cs'); Name='CombatHandMotion.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CounterCueGeometry.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CounterCueGeometry.cs'); Name='CounterCueGeometry.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CounterIndicators.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CounterIndicators.cs'); Name='CounterIndicators.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\FreeflowContact.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\FreeflowContact.cs'); Name='FreeflowContact.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ShadowEnemyAi.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ShadowEnemyAi.cs'); Name='ShadowEnemyAi.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\EnemyGrabHandler.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\EnemyGrabHandler.cs'); Name='EnemyGrabHandler.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\DualTakedownMath.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\DualTakedownMath.cs'); Name='DualTakedownMath.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\DualTakedownGrab.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\DualTakedownGrab.cs'); Name='DualTakedownGrab.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\GroundTakedownMath.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\GroundTakedownMath.cs'); Name='GroundTakedownMath.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\GroundTakedownController.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\GroundTakedownController.cs'); Name='GroundTakedownController.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\EnemyGlideKick.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\EnemyGlideKick.cs'); Name='EnemyGlideKick.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\BatmanGestureAnimation.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\BatmanGestureAnimation.cs'); Name='BatmanGestureAnimation.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\MotionCombat.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\MotionCombat.cs'); Name='MotionCombat.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\CombatTuning.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\CombatTuning.cs'); Name='CombatTuning.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ImpactFeedback.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ImpactFeedback.cs'); Name='ImpactFeedback.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\EnemyAnimPlayer.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\EnemyAnimPlayer.cs'); Name='EnemyAnimPlayer.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\EnemyAnimProbe.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\EnemyAnimProbe.cs'); Name='EnemyAnimProbe.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ExternalAnimationTracks.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ExternalAnimationTracks.cs'); Name='ExternalAnimationTracks.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\ImportedPosePreview.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ImportedPosePreview.cs'); Name='ImportedPosePreview.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\EnemyReactionConfig.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\EnemyReactionConfig.cs'); Name='EnemyReactionConfig.cs' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\akvr_enemy_reactions.json'); Target=(Join-Path $bin 'akvr_enemy_reactions.json'); Name='akvr_enemy_reactions.json' },
    @{ Source=(Join-Path $repo 'integrations\Roomscale\akvr_combat_tuning.json'); Target=(Join-Path $bin 'akvr_combat_tuning.json'); Name='akvr_combat_tuning.json' }
)
$updates += @{ Source=(Join-Path $repo 'integrations\Roomscale\WristHologram.cs'); Target=$wristScript; Name='WristHologram.cs' }
$updates += @{ Source=(Join-Path $repo 'integrations\Roomscale\ForearmMapIndicator.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ForearmMapIndicator.cs'); Name='ForearmMapIndicator.cs' }
$updates += @{ Source=(Join-Path $repo 'integrations\Roomscale\ForearmMissionWheel.cs'); Target=(Join-Path $GameRoot 'BmGame\Scripts\AKVRRoomscale\ForearmMissionWheel.cs'); Name='ForearmMissionWheel.cs' }
$combatAssetsDir = Join-Path $repo 'assets\combat'
if (Test-Path -LiteralPath $combatAssetsDir -PathType Container) {
    foreach ($asset in Get-ChildItem -LiteralPath $combatAssetsDir -Filter '*.png' -File) {
        $updates += @{ Source=$asset.FullName; Target=(Join-Path $bin "akvr_assets\combat\$($asset.Name)"); Name="combat-$($asset.Name)" }
    }
}
$hudAssetsDir = Join-Path $repo 'assets\hud'
if (Test-Path -LiteralPath $hudAssetsDir -PathType Container) {
    foreach ($asset in Get-ChildItem -LiteralPath $hudAssetsDir -Filter '*.png' -File) {
        $updates += @{ Source=$asset.FullName; Target=(Join-Path $bin "akvr_assets\hud\$($asset.Name)"); Name="hud-$($asset.Name)" }
    }
}
$enemyClipsDir = Join-Path $repo 'install\files\akvr_imported_enemy_clips'
if (Test-Path -LiteralPath $enemyClipsDir -PathType Container) {
    foreach ($clip in Get-ChildItem -LiteralPath $enemyClipsDir -Filter 'AKVR_Shadow_BsAi_GT_*.json' -File) {
        $updates += @{ Source=$clip.FullName; Target=(Join-Path $bin "akvr_imported_enemy_clips\$($clip.Name)"); Name="enemyclip-$($clip.Name)" }
    }
}
$batmanClipsDir = Join-Path $repo 'install\files\akvr_batman_gesture_clips'
if (Test-Path -LiteralPath $batmanClipsDir -PathType Container) {
    foreach ($clip in Get-ChildItem -LiteralPath $batmanClipsDir -File | Where-Object { $_.Name -eq 'CH_Btmn_010_GroundTakedownPose.json' -or $_.Name -like 'CH_Btmn_GlideKick_*.json' }) {
        $updates += @{ Source=$clip.FullName; Target=(Join-Path $bin "akvr_batman_gesture_clips\$($clip.Name)"); Name="batmanclip-$($clip.Name)" }
    }
}
if (!$hasLegacyBatmobile) {
    foreach ($name in 'BatmobileCamera.cs','BatmobileCameraState.cs') {
        $updates += @{ Source=(Join-Path $repo "integrations\Roomscale\$name"); Target=(Join-Path $GameRoot "BmGame\Scripts\AKVRRoomscale\$name"); Name=$name }
    }
}
if ($ArmRegistrationPayload) {
    if (-not (Test-ModExport $dll 'akvr_read_hand_gesture') -or
        -not (Test-ModExport $ArmRegistrationPayload 'akvr_finger_evaluation_bind_v2')) {
        throw 'The runtime and arm registration payload must both support hand gestures.'
    }
    $updates += @{ Source=$ArmRegistrationPayload; Target=(Join-Path $bin 'plugins\AkvrArmRegistration.asi'); Name='AkvrArmRegistration.asi' }
}
# The tuner writes live player settings. Install its defaults only when the tune is missing.
if (Test-Path -LiteralPath (Join-Path $bin 'akvr_combat_tuning.json') -PathType Leaf) {
    $updates = @($updates | Where-Object { $_.Name -ne 'akvr_combat_tuning.json' })
}
$preserved = @{}
foreach ($relative in 'Binaries\Win64\dinput8.dll','Binaries\Win64\XINPUT9_1_0.dll','Binaries\Win64\openvr_api.dll',
    'Binaries\Win64\akvr_settings.ini','Binaries\Win64\akvr_combat_tuning.json','Binaries\Win64\akvr_batmobile_handles.txt','Binaries\Win64\sdk','Binaries\Win64\plugins','BmGame\Scripts','BmGame\Mods') {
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
