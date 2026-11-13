# BmSDK and AKVR loading compatibility

This is an experimental compatibility build, not a claim that every mod works in VR.
No game installation was changed while developing it.

## Installation

1. Close the game. Install the official Steam version of BmSDK using its release installer.
2. Run this build's `Install-AKVR.bat`. It detects Ultimate ASI Loader through its
   `IsUltimateASILoader` PE export without executing it.
3. The existing loader remains `Binaries/Win64/dinput8.dll`; AKVR becomes
   `Binaries/Win64/dinput8Hooked.dll`. The updated `XINPUT9_1_0.dll` supplies native stereo.
4. Leave `plugins/BmSDK.Host.asi`, `sdk/`, and BmSDK's other files where its installer puts them.
   User scripts go in `BmGame/Scripts` as usual.
5. Start with AKVR's VR shortcut. Starting normally retains the upstream 2D behavior;
   the ASI loader can still load BmSDK in 2D.

Use UAL's normal startup settings (`DontLoadFromDllMain=1`, `LoadPlugins=1`). Custom
`LoadFromAPI` restrictions may load BmSDK too late. This installer preserves existing
loader configuration rather than replacing it. Enable UAL's `DebugLog=1` for diagnosis.

Installing or updating BmSDK after an older, direct AKVR installation can replace its
`dinput8.dll`. Rerun this updated AKVR installer after updating BmSDK. Do not copy the
package's raw `dinput8.dll` over BmSDK's loader manually.

Without a loader installed, the installer retains AKVR's original direct-proxy layout.
Unknown `dinput8.dll` loaders, occupied foreign `dinput8Hooked.dll` chains, foreign
`XINPUT9_1_0.dll`, and duplicate AKVR `version.dll` installations stop before backup or
game changes. Other proxy chains require separate integration.

The uninstaller removes AKVR's direct or chained proxy by its VR export, keeps UAL,
and leaves BmSDK's plugins, scripts and managed runtime alone. The added OpenVR import
dependency is packaged; it is removed only if its hash still matches the installed copy.
Pre-existing runtime files are backed up using the existing installer backup workflow.

## Why this layout

BmSDK's release workflow downloads ThirteenAG's x64 Ultimate ASI Loader as `dinput8.dll`.
`BmSDK.Host` itself is an ASI, not a replacement DirectInput implementation. Its DllMain
installs a Detours hook at Steam `FEngineLoop::PreInit`, RVA `0x5B7220`; that hook initializes
.NET and the managed script hooks. A worker that loads it after VR startup is not a
reliable substitute for the loader's startup path.

UAL already supports `<dllname>Hooked.dll`. Its startup path loads the chained original
before scanning ASI plugins. This reuses that established loader instead of adding
another ASI scanner, a second frontend proxy, or loading arbitrary plugins in AKVR's
DllMain. Exact game startup timing remains part of live acceptance below.

AKVR's DirectInput proxy continues forwarding to the absolute System32 DLL. Previously,
60 native stereo callbacks searched `dinput8.dll` for VR exports. With UAL occupying that
name, they silently failed. The native bridge now tries `dinput8Hooked.dll`, `dinput8.dll`,
and `version.dll`, accepting only a module exporting `akvr_finalize_now`. Missing modules
are retried, since XInput may load before the VR payload. Keeping the payload beside the
executable also preserves AKVR's existing settings/launcher paths.

No BmSDK source modification is required. Its current native and managed hook entry RVAs
do not appear as literal hook targets in the inspected AKVR sources. That observation
does not prove the detours or gameplay changes are independent at runtime.

## Validation

Built both Release x64 VR DLLs with MSVC. The clean checkout also required fixing an old
external shader-header include and a broken diagnostic comment. CMake automatic game
deployment now defaults off.

Eight CTest checks passed: HUD geometry, Present boundary, system DirectInput forwarding,
VR export discovery under all three filenames, installer layout/collision handling,
and a real UAL chain test. The last test uses the official x64 loader, a small VR proxy
fixture, and an ASI fixture: the ASI sees the VR export at attach, and DirectInput creates
a genuine Windows interface through UAL -> chained proxy -> System32.

The fixture deliberately does not execute AKVR's game patches or BmSDK's CLR bootstrap
in a test executable. It does not prove actual engine PreInit timing, script lifecycle,
graphics-mod compatibility, headset output, or frame times. The staged package uses the
locally available NVIDIA 310.9.16 runtime and SDK, rather than upstream's noted 310.9.1;
DLSS behavior also needs headset acceptance. Dependency revisions and hashes are in the
build manifest beside the staged package.

## Live acceptance still required

Start with BmSDK and one simple gameplay script only. Confirm the BmSDK log initializes,
the VR menu and recentering work, and head tracking, stereo, HUD and input remain correct.
Test entering gameplay, detective mode, Batmobile, pause, a level load and quitting.
Repeat a normal 2D launch and a VR launch with the script disabled. Then add other mods
one at a time. Check uninstall/reinstall while confirming BmSDK remains installed.

Asset replacements do not inherently need a DLL loader. Gameplay scripts can load using
this bridge, but camera/FOV scripts can compete with head tracking. ReShade, Luma,
3Dmigoto and other stereo/rendering injectors can compete with per-eye rendering, DLSS
and Present hooks; loading them successfully is not evidence of visual compatibility.

## Owning sources

- [BmSDK release packaging](https://github.com/Team-BmSDK/BmSDK-AK/blob/main-bm4/.github/workflows/build-release.yml)
- [BmSDK native bootstrap](https://github.com/Team-BmSDK/BmSDK-AK/blob/main-bm4/src/BmSDK.Host/Framework/detour_manager.cpp)
- [BmSDK managed bootstrap](https://github.com/Team-BmSDK/BmSDK-AK/blob/main-bm4/src/BmSDK/Loader.cs)
- [UAL chain documentation](https://github.com/ThirteenAG/Ultimate-ASI-Loader#description)
- [UAL startup ordering](https://github.com/ThirteenAG/Ultimate-ASI-Loader/blob/master/source/loader/startup/startup.cpp)
