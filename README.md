<p align="center">
  <img src="https://cdn.cloudflare.steamstatic.com/steam/apps/208650/capsule_616x353.jpg" width="616"
       alt="Batman: Arkham Knight">
</p>

# Batman: Arkham Knight VR

This Windows mod adds PC VR to Batman: Arkham Knight. It uses OpenXR and runs
through a compatible PC VR runtime such as Virtual Desktop or SteamVR.

![The Bat-Signal over Gotham in the rain, seen from a rooftop](images/batsignal_hero.jpg)

## Features

- **VR view:** look around and lean with your headset while the game renders
  stereoscopic 3D.
- **VR menu and comfort settings:** adjust world scale, camera position, HUD,
  render size and other options in the headset. Settings are saved.
- **DLSS and alternate frame warping:** optional performance modes; DLSS requires
  a supported NVIDIA RTX graphics card.
- **VR menus and HUD:** menus, map and loading screens appear on a large screen;
  the HUD is placed on a panel in the VR scene.
- **Gamepad controls:** the existing gamepad route remains available. Virtual
  Desktop can present Quest Touch controllers as a gamepad.
- **Motion-controller options (experimental):** controller diagnostics and an
  optional Touch-to-gamepad mapping are available. Check
  [the input status and acceptance notes](docs/INPUT_BASELINE.md) before treating
  these options as fully verified.
- **Optional first-person Batmobile integration:**
  [FPVBatmobile](integrations/FPVBatmobile/README.md) describes a bridge for the
  separate FPVBatmobile mod. That mod is not included, and in-game/headset
  validation of the bridge is still pending.

The optional [head-oriented movement](docs/DIRECTIONAL_MOVEMENT.md) mode also
needs headset validation. See [the architecture guide](docs/ARCHITECTURE.md) for
the implementation and current limits.

## Requirements

- Batman: Arkham Knight on Steam, running on Windows 10 or 11.
- A PC VR headset and its PC VR software, such as Virtual Desktop, SteamVR or
  Meta Quest Link.
- A gamepad for the standard control path.

The project has been used with Quest 3 through Virtual Desktop. Hardware and
runtime results vary; see the engineering notes for the scope of each test.

## Install and play

1. Start Batman: Arkham Knight from Steam once, reach the main menu, then quit.
   This lets the game create its settings files.
2. Download the `AKVR-ArkhamKnight.zip` package from the project's
   [Releases](https://github.com/andyalpa/Batman-Arkham-Knight-VR/releases)
   page, if a release is available, and unpack it.
3. Run `Install-AKVR.bat` from the unpacked package. The installer locates the
   game, backs up its settings and installs the mod files and shortcuts.
4. Start your PC VR software and make sure its OpenXR runtime is active.
5. Start the game with **Batman Arkham Knight (VR)**. To use SteamVR, choose
   **Batman Arkham Knight (VR, SteamVR)**. Starting from Steam launches the
   regular non-VR game.

This repository is the source project. A source checkout is not itself an
install package. If there is no release package yet, see
[CONTRIBUTING.md](CONTRIBUTING.md) to build the project; source builds do not
install themselves into the game.

## Controls

| Action | Control |
|---|---|
| Grapple | **A on the right motion controller** also handles the game's regular A actions |
| Run | Click the left thumbstick. Sprint releases when you stop moving |
| Move / camera / attack / gadgets | Left stick / right stick / X / Y |
| Toggle crouch | Click the right thumbstick on foot |
| Toggle Detective Mode | Briefly squeeze either grip beside your temple |
| Batmobile | Left grip |
| Cape glide | Hold both grips near your waist, then spread your arms. Launch requires an eligible edge, perch or fall |
| Open or close VR menu | Hold both thumbsticks for half a second, or press F8 |
| Move through menu | Left stick |
| Select or finish adjusting | A |
| Close menu | B |
| Recenter view | Hold the headset's menu/Meta button, or press F12 |
| Save a two-eye capture | F2 |

The crouch, Detective Mode, and cape glide controls use the BmSDK roomscale
scripts. See the [combined build guide](docs/COMBINED_BUILD.md) for the development
build and its validation status.

## BmSDK and ASI mod compatibility

An experimental compatibility build supports BmSDK's Ultimate ASI Loader. Install
the official [BmSDK release](https://github.com/Team-BmSDK/BmSDK-AK/releases)
first, then use the AKVR installer. See [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md)
for the loader layout and known limits. The BmSDK project and its scripts are
separate and are not included here.

## Troubleshooting

| Problem | Try this |
|---|---|
| Game appears on the monitor but not in the headset | Start the PC VR software first, set its OpenXR runtime active, then use the VR shortcut. |
| Low frame rate | Lower render size, choose a faster DLSS setting, or enable alternate frame warping in the VR menu. |
| DLSS is unavailable | Turn DLSS off and lower render size. DLSS needs a supported NVIDIA RTX card. |
| World scale feels wrong | Adjust **World Scale** in the VR menu. |

## Uninstall

Run **Uninstall Batman Arkham Knight VR** from the Start menu or run
`Uninstall-AKVR.bat` in the game folder. The uninstaller removes the mod and its
shortcuts and restores the game settings backed up during installation.

## Build, test and contribute

Start with [CONTRIBUTING.md](CONTRIBUTING.md) for dependency setup, build and
offline test commands. [Architecture](docs/ARCHITECTURE.md),
[input status](docs/INPUT_BASELINE.md), and the
[reverse-engineering evidence register](docs/REVERSE_ENGINEERING.md) explain
where the code lives and what has or has not been verified. Offline test passes
do not imply in-game or headset acceptance.

## Credits and license notes

This project uses MinHook, Dear ImGui, the OpenXR SDK, OpenVR and SMAA. Its
per-eye DLSS method follows the [Luma Framework](https://github.com/Filoppi/Luma-Framework)
Arkham Knight mod; see [LICENSE-luma-framework.md](LICENSE-luma-framework.md)
and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for third-party terms.
The DLSS library is NVIDIA's. The image above is Steam store artwork and is not
part of this repository.

Batman: Arkham Knight © Warner Bros. Entertainment Inc. Batman and related
characters are trademarks of DC Comics. This is an unofficial fan mod and
requires your own copy of the game.
