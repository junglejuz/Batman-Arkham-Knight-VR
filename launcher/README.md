# AKVR Launcher

One small exe (`AKVR-Launcher.exe`, Windows 10/11 x64, .NET Framework 4.8 which ships with Windows) that installs,
checks, starts and watches Batman: Arkham Knight VR, and keeps every log in one place.

The installer copies it into the game folder (`Binaries\Win64`) and points the VR shortcuts at it:

| Shortcut | Runs |
| --- | --- |
| Batman Arkham Knight (VR) | `AKVR-Launcher.exe --play` |
| Batman Arkham Knight (VR, SteamVR) | `AKVR-Launcher.exe --play --runtime steamvr` |
| Batman Arkham Knight VR Launcher | `AKVR-Launcher.exe` (settings, logs, repair) |

Starting the game from Steam still plays it flat with nothing of the mod running. The `.bat` launchers are still
installed, as a fallback.

## What Play does

1. **Checks** the game folder, the mod's files (export-based, the same test as the installer), conflicting mods
   (geo-11's `d3d11.dll`, another `dinput8.dll`), the VC++ runtime (14.40 or newer), Steam and the VR runtime.
   If only the mod is missing it offers to install it, then carries on.
2. **Starts Steam** if needed and waits until you are signed in. Without that, Steam restarts the game without its
   VR arguments and it comes up flat.
3. **Starts your VR app** (Virtual Desktop Streamer, or SteamVR) and **asks the runtime for the headset** in a
   separate process (OpenXR `xrCreateInstance` + `xrGetSystem`). If it can't see the headset you get
   Try again / Launch anyway / Cancel instead of a game that starts with no headset.
4. **Starts the game** (`BatmanAK.exe -akvr -akn -aknstereo`, `SteamAppId=208650`; `XR_RUNTIME_JSON` only when you
   pick a runtime other than the system's default) and watches it: window shown, not responding, error boxes, exit
   code. A crash in the first 90 seconds is retried once by itself.
5. **Writes a session report** every time (zip in `%LOCALAPPDATA%\AKVR-Launcher\reports`): the mod's logs,
   BmSDK.log, the native-stereo logs, SteamVR logs, the launcher log, crash dumps and the Windows crash events, plus
   a one-page `summary.txt`. Logs page → "Session reports" opens them.

## Pages

- **Play**: the checks (each with a fix button), Play, the VR runtime for this PC, the last session.
- **Settings**: `akvr_settings.ini` (render mode, DLSS, world scale, first person; only the lines it owns, only
  while the game is closed, with a backup), the feature switches (marker files), and the launcher's own options.
- **Logs**: every log of the launcher, the mod, the game and SteamVR, live, coloured, filterable; session reports.
- **Tools** (on while the mod is in testing): install or update (a zip, a folder, a GitHub release, or the newest
  CI build through the GitHub CLI), shortcuts, uninstall, folders, headset check, environment report.

## Command line

```
AKVR-Launcher.exe [--play] [--runtime active|steamvr|vd|oculus|<runtime.json>] [--game <Win64 folder>]
AKVR-Launcher.exe --selftest <out.json> [--with-probe]     headless environment report, changes nothing
AKVR-Launcher.exe --render-pages <folder>                  a PNG of every page (visual check)
```

A second start brings the open launcher forward (and starts Play if it was the Play shortcut).

## Files

`%LOCALAPPDATA%\AKVR-Launcher\`: `launcher.ini` (its options), `logs\launcher.log` (+ the previous run's),
`reports\`, `packages\` (downloads, the newest two kept). Nothing of its own goes in the game folder except the exe
and `akvr_launcher_install.json` (what was installed, from where). The uninstaller removes both and the shortcuts;
the launcher's logs and reports are left for bug reports.

## Building

```
powershell -ExecutionPolicy Bypass -File launcher\build.ps1 [-Out <folder>]
```

Needs only the C# compiler from Visual Studio or its Build Tools (2019 or newer): no .NET SDK, no NuGet. The UI is
WPF built in code. Output: `launcher\bin\AKVR-Launcher.exe` (CI: `builds\current\launcher`, which
`tools/make_package.py` puts in the package). The icon is `assets\akvr.ico` (`tools\make-icon.ps1` draws it).
