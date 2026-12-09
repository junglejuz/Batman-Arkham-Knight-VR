"""Build the AKVR download package in the sibling builds/current/packages directory.

The zip has no top folder (Windows' "Extract All" already makes one named after the zip) and uses
standard forward-slash entry names. 2026-09-29: a zip made with PowerShell 5.1 (Compress-Archive /
.NET Framework ZipFile) stored "files\\d3d11.dll" with a backslash; 7-Zip opened it, but Windows'
built-in extractor refused the whole archive as "invalid" (JJ's test run).

Usage (from anywhere): python akvr/tools/make_package.py
"""
import glob
import os
import shutil
import zipfile

AKVR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIST = os.path.join(os.path.dirname(AKVR), 'builds', 'current', 'packages')
PKG = os.path.join(DIST, 'AKVR-ArkhamKnight')
ZIP = PKG + '.zip'

FILES = {  # package path -> source path (relative to akvr/)
    'Install-AKVR.bat': 'install/Install-AKVR.bat',
    'Install-AKVR.ps1': 'install/Install-AKVR.ps1',
    'ModLoader.ps1': 'install/ModLoader.ps1',
    'Uninstall-AKVR.bat': 'install/Uninstall-AKVR.bat',
    'Uninstall-AKVR.ps1': 'install/Uninstall-AKVR.ps1',
    'grapnel_prompt_locale.ps1': 'tools/grapnel_prompt_locale.ps1',
    'AKVR-Launch-VR.bat': 'install/AKVR-Launch-VR.bat',                  # the installer puts both in the game folder + shortcuts
    'AKVR-Launch-VR-SteamVR.bat': 'install/AKVR-Launch-VR-SteamVR.bat',
    'dinput8.dll': '../builds/current/runtime/Release/dinput8.dll',     # head tracking, headset output, panel
    'XINPUT9_1_0.dll': '../builds/current/native/Release/XINPUT9_1_0.dll', # native stereo + DLSS
    'openvr_api.dll': '../references/openvr/bin/win64/openvr_api.dll', # imported by the legacy beacon
    'README.md': 'README.md',
    'MOD_COMPATIBILITY.md': 'MOD_COMPATIBILITY.md',
    'LICENSE-openvr.txt': '../references/openvr/LICENSE',
    'LICENSE-luma-framework.md': 'LICENSE-luma-framework.md',            # Luma's licence: names must be kept
    'LICENSE-BmSDK.md': '../BmSDK-AK/LICENSE.md',                      # MIT licence for bundled BmSDK runtime
    'LICENSE-Ultimate-ASI-Loader.txt': '../references/Ultimate-ASI-Loader/license',  # MIT licence for bundled UAL
    'files/nvngx_dlss.dll': 'native/third_party/ngx/bin/nvngx_dlss.dll', # NVIDIA DLSS 310.9.1 (the tested copy)
    'files/akvr_settings.ini': 'install/files/akvr_settings.ini',       # the tested setup, first install only
    'files/akvr_batarang_art.txt': 'install/files/akvr_batarang_art.txt',
    'files/akvr_batmobile_handles.txt': 'install/files/akvr_batmobile_handles.txt',
    'files/akvr_cockpit_art.txt': 'install/files/akvr_cockpit_art.txt',
    'files/akvr_enemy_reactions.json': 'install/files/akvr_enemy_reactions.json',
    'files/akvr_combat_tuning.json': 'install/files/akvr_combat_tuning.json',
    'files/akvr_ladder_legs.bin': 'install/files/akvr_ladder_legs.bin',
    'files/akvr_shadow_cape_guides.json': 'install/files/akvr_shadow_cape_guides.json',
    'files/akvr_motion_combat.enabled': 'install/files/akvr_motion_combat.enabled',
    'files/akvr_imported_pose_preview.enabled': 'install/files/akvr_imported_pose_preview.enabled',
    'files/akn/cape_shape.json': 'install/files/akn/cape_shape.json',
    'files/akn/cape_stun_preview.enable': 'install/files/akn/cape_stun_preview.enable',
    'files/akn/forearm_offsets.json': 'install/files/akn/forearm_offsets.json',
    'files/akn/hand-poses/gadget_holds.json': 'install/files/akn/hand-poses/gadget_holds.json',
    'files/akn/hand-poses/gadget_aim_axis.json': 'install/files/akn/hand-poses/gadget_aim_axis.json',
    'files/akn/hand-poses/poses.json': 'install/files/akn/hand-poses/poses.json',
    'files/plugins/AkvrArmRegistration.asi': '../builds/current/arm-registration/Release/AkvrArmRegistration.asi',
    'files/plugins/AkvrSprintSteering.asi': '../builds/current/sprint-steering/Release/AkvrSprintSteering.asi',
    'files/README.txt': 'install/files/README.txt',
}

# The AKVR launcher (launcher/build.ps1). The installer puts it in the game folder and points the VR shortcuts at it.
# CI builds it into builds/current/launcher like the other build outputs; a plain local build lands in launcher/bin.
_launcher = '../builds/current/launcher/AKVR-Launcher.exe'
if not os.path.isfile(os.path.join(AKVR, _launcher)):
    _launcher = 'launcher/bin/AKVR-Launcher.exe'
FILES['AKVR-Launcher.exe'] = _launcher

# Bundle all Roomscale BmSDK scripts so the release includes VR hands, holsters, cape, and cockpit.
for _cs in sorted(glob.glob(os.path.join(AKVR, 'integrations', 'Roomscale', '*.cs'))):
    _name = os.path.basename(_cs)
    FILES[f'files/scripts/AKVRRoomscale/{_name}'] = f'integrations/Roomscale/{_name}'

# Bundle all mod assets (e.g. combat indicator PNGs under assets/combat/) into files/akvr_assets/.
_assets_dir = os.path.join(AKVR, 'assets')
if os.path.isdir(_assets_dir):
    for _root, _dirs, _fnames in os.walk(_assets_dir):
        for _fn in sorted(_fnames):
            _full = os.path.join(_root, _fn)
            _rel = os.path.relpath(_full, _assets_dir).replace('\\', '/')
            FILES[f'files/akvr_assets/{_rel}'] = f'assets/{_rel}'

# Bundle custom imported enemy reaction animation clips.
_clips_dir = os.path.join(AKVR, 'install', 'files', 'akvr_imported_enemy_clips')
if os.path.isdir(_clips_dir):
    for _clip in sorted(glob.glob(os.path.join(_clips_dir, '*.json'))):
        _name = os.path.basename(_clip)
        FILES[f'files/akvr_imported_enemy_clips/{_name}'] = f'install/files/akvr_imported_enemy_clips/{_name}'

# Bundle custom Batman gesture animation clips.
_gesture_clips_dir = os.path.join(AKVR, 'install', 'files', 'akvr_batman_gesture_clips')
if os.path.isdir(_gesture_clips_dir):
    for _clip in sorted(glob.glob(os.path.join(_gesture_clips_dir, '*.json'))):
        _name = os.path.basename(_clip)
        FILES[f'files/akvr_batman_gesture_clips/{_name}'] = f'install/files/akvr_batman_gesture_clips/{_name}'

# Bundle character IK profiles, character-specific hand poses, and dash audio cues.
for _char_ini in sorted(glob.glob(os.path.join(AKVR, 'install', 'files', 'akvr_character_*.ini'))):
    _name = os.path.basename(_char_ini)
    FILES[f'files/{_name}'] = f'install/files/{_name}'

_hand_poses_dir = os.path.join(AKVR, 'install', 'files', 'akn', 'hand-poses')
if os.path.isdir(_hand_poses_dir):
    for _root, _dirs, _fnames in os.walk(_hand_poses_dir):
        for _fn in sorted(_fnames):
            _full = os.path.join(_root, _fn)
            _rel = os.path.relpath(_full, _hand_poses_dir).replace('\\', '/')
            FILES[f'files/akn/hand-poses/{_rel}'] = f'install/files/akn/hand-poses/{_rel}'

_dash_audio_dir = os.path.join(AKVR, 'install', 'files', 'akvr_dash_audio')
if os.path.isdir(_dash_audio_dir):
    for _wav in sorted(glob.glob(os.path.join(_dash_audio_dir, '*'))):
        if os.path.isfile(_wav):
            _name = os.path.basename(_wav)
            FILES[f'files/akvr_dash_audio/{_name}'] = f'install/files/akvr_dash_audio/{_name}'

# Bundle self-contained Ultimate ASI Loader + BmSDK runtime so players need zero extra downloads.
_bmsdk_rt = os.path.normpath(os.path.join(AKVR, '..', 'references', 'bmsdk-runtime'))
if os.path.isdir(_bmsdk_rt):
    for _root, _dirs, _fnames in os.walk(_bmsdk_rt):
        for _fn in sorted(_fnames):
            _full = os.path.join(_root, _fn)
            _rel = os.path.relpath(_full, _bmsdk_rt).replace('\\', '/')
            FILES[f'files/bmsdk-runtime/{_rel}'] = os.path.relpath(_full, AKVR).replace('\\', '/')


def main():
    # PACKAGING_GUIDE section 12: test tools behind one switch, off in the package
    with open(os.path.join(AKVR, 'install', 'files', 'akvr_settings.ini'), encoding='utf-8', errors='replace') as f:
        lines = [line.strip() for line in f]
        for bad in ('testtools=1', 'advancedpanel=1'):
            if bad in lines:
                raise SystemExit('refusing: install/files/akvr_settings.ini has ' + bad)
    if os.path.isdir(PKG):
        shutil.rmtree(PKG)
    for dst, src in FILES.items():
        s = os.path.join(AKVR, src)
        if not os.path.isfile(s):
            raise SystemExit('missing: ' + s)
        d = os.path.join(PKG, dst)
        os.makedirs(os.path.dirname(d), exist_ok=True)
        shutil.copy2(s, d)
    if os.path.exists(ZIP):
        os.remove(ZIP)
    with zipfile.ZipFile(ZIP, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for dst in sorted(FILES):
            z.write(os.path.join(PKG, dst), dst)          # dst always uses '/'
    with zipfile.ZipFile(ZIP) as z:
        bad = z.testzip()
        raw = open(ZIP, 'rb').read()
        if bad or b'files\\' in raw:
            raise SystemExit('zip check failed: ' + str(bad or 'backslash entry name'))
        print('%s: %d files, %.1f MB, check OK' % (ZIP, len(z.namelist()), os.path.getsize(ZIP) / 2**20))


if __name__ == '__main__':
    main()
