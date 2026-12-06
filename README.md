<p align="center">
  <img src="https://cdn.cloudflare.steamstatic.com/steam/apps/208650/capsule_616x353.jpg" width="616"
       alt="Batman: Arkham Knight">
</p>

# Batman: Arkham Knight VR

A full PC VR mod for **Batman: Arkham Knight** built on OpenXR, bringing native stereoscopic rendering, first-person roomscale movement, tracked VR hands, physical gadget holsters, hand-thrown Batarangs, a physical cape stun sweep, and an interactive Batmobile cockpit.

![The Bat-Signal over Gotham in the rain, seen from a rooftop](images/batsignal_hero.jpg)

## What's Included

- **Native Stereo VR & Performance:** True stereoscopic rendering with OpenXR (Virtual Desktop, SteamVR, or Meta Quest Link), optional NVIDIA DLSS on RTX cards, alternate frame warping, and a configurable desktop mirror.
- **First-Person & Roomscale Movement:** Full first-person VR view with direct head tracking, physical crouching/leaning, head-oriented locomotion, sprint steering, and automatic body follow.
- **Tracked VR Hands & Full Arm IK:** Calibrated two-bone arm IK, dynamic finger posing, hand surface contact physics, and world/character contact grabbing.
- **Physical Gadget Holsters:** Visual left and right waist holsters that move 1:1 with your body. Tap grip to draw/stow smoothly, hold-grip to pull and release to return, or hold grip at the holster to open the radial gadget wheel and assign gadgets to either side—complete with mirrored left-hand grips, aim rays, and blue stow highlights.
- **Hand-Thrown Batarangs & Chest Emblem:** Reach to your chest emblem to grab and physically throw Batarangs, with custom emblem artwork and tuning.
- **Physical Cape Glide & Cape Stun:** Spread your arms from your waist to glide off ledges, or physically sweep your arm (or press Cape Stun) to trigger the custom-shaped VR cape stun.
- **Interactive Batmobile VR Cockpit:** First-person Batmobile cockpit with grab-and-steer handles and an integrated Battle Mode monitor.
- **3D HUD & Widget Attachments:** Detachable HUD elements and widgets anchored in 3D space (wrist, cockpit, headset, or world), plus a floating theater screen for menus, maps, and loading screens.
- **In-Headset VR Menu:** Tune world scale, render resolution, DLSS, holster positions, HUD attachments, and comfort options right inside VR, with all settings saved automatically.
- **All-in-One Installer:** The release package bundles all pre-tuned offsets, custom cape and emblem presets, gadget holds, hand poses, and the required script loader so you can install with a single click—no separate downloads needed.

## Requirements

- **Batman: Arkham Knight** on Steam (Windows 10 or 11).
- A PC VR headset with motion controllers (tested primarily on Quest 3 via Virtual Desktop; SteamVR and Meta Quest Link are also supported).
- An NVIDIA RTX GPU if you want to enable DLSS (optional).

## Installing & Playing

1. Download `AKVR-ArkhamKnight.zip` from the [Releases](https://github.com/andyalpa/Batman-Arkham-Knight-VR/releases) page and extract it anywhere.
2. Double-click **`Install-AKVR.bat`**.
   - The installer finds your Steam copy of Batman: Arkham Knight automatically, backs up your original files and graphics settings, sets the VR frame-rate cap to 90 FPS, and installs the VR runtime, scripts, and pre-tuned presets.
   - If you already have Ultimate ASI Loader or BmSDK installed for other mods, the installer keeps your existing setup intact and chains cleanly alongside it.
3. Start your PC VR software (Virtual Desktop, SteamVR, etc.) and make sure its OpenXR runtime is active.
4. Launch the game using the **`Batman Arkham Knight (VR)`** desktop shortcut (or **`Batman Arkham Knight (VR, SteamVR)`** for SteamVR).
   - Starting the game normally through Steam still launches the regular flat-screen 2D version with your original 2D graphics settings untouched.
   - *Tip:* On a brand-new game install, if hand tracking or arm IK doesn't kick in on the very first launch while the game generates its initial config files, simply restart the game once via the VR shortcut.

## Controls

| Action | Control |
|---|---|
| Move / Turn | Left thumbstick / Right thumbstick |
| Sprint | Click left thumbstick (releases when you stop moving) |
| Crouch | Click right thumbstick on foot |
| Grapple / Interact | Right **A** button |
| Attack / Counter | **X** / **Y** |
| Detective Mode | Briefly squeeze either grip near your temple |
| Draw / Stow Holstered Gadget | Tap grip at your left or right waist holster (or hold-grip and pull out; release anywhere to stow) |
| Assign Holster Gadget | Hold grip at either waist holster to open the gadget wheel, then select with that hand's thumbstick |
| Batarang Throw | Grab from the chest emblem and throw |
| Cape Stun | Physical cape sweep gesture (or press **B**) |
| Cape Glide | Hold both grips near your waist and spread your arms off a ledge, perch, or fall |
| Call / Enter Batmobile | Left grip |
| Open / Close VR Menu | Hold both thumbsticks for 0.5 s, or press **F8** |
| Navigate VR Menu | Left stick to move, **A** to select, **B** to close |
| Recenter View | Hold the headset Menu/Meta button, or press **F12** |
| Save Stereo Screenshot | **F2** |

## Mod Compatibility

The all-in-one installer handles Ultimate ASI Loader and BmSDK automatically and leaves any other third-party BmSDK scripts or plugins untouched. See [MOD_COMPATIBILITY.md](MOD_COMPATIBILITY.md) for technical details on loader chaining and compatibility notes.

## Troubleshooting

| Issue | What to try |
|---|---|
| Game opens on monitor instead of headset | Start your PC VR software first, ensure OpenXR is set as active, then launch from the VR desktop shortcut. |
| Hand tracking / IK didn't activate on first launch | Close the game and launch it a second time from the VR shortcut so the freshly generated config and scripts initialize together. |
| Low frame rate | Lower **Render Size**, pick a faster **DLSS** preset, or enable **Alternate Frame Warping** in the VR menu. |
| World scale or arm length feels off | Adjust **World Scale** or run **Arm Calibration** in the VR menu. |

## Uninstalling

Run **Uninstall Batman Arkham Knight VR** from the Start menu or double-click **`Uninstall-AKVR.bat`** in `Binaries\Win64`. It removes the mod, scripts, shortcuts, and any loader files installed by AKVR, and restores your original game and graphics settings.

## Building from Source

This repository is the full source tree. To compile the runtime, native stereo DLL, ASI plugins, and Roomscale scripts yourself, see [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/COMBINED_BUILD.md](docs/COMBINED_BUILD.md).

To build the all-in-one release ZIP after compiling:

```powershell
python tools/make_package.py
```

## Credits & Legal

Built with MinHook, Dear ImGui, the OpenXR SDK, OpenVR, SMAA, [Ultimate ASI Loader](https://github.com/ThirteenAG/Ultimate-ASI-Loader), and [BmSDK](https://github.com/Team-BmSDK/BmSDK-AK). Per-eye DLSS integration follows the [Luma Framework](https://github.com/Filoppi/Luma-Framework) approach; see [LICENSE-luma-framework.md](LICENSE-luma-framework.md) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for license details.

*Batman: Arkham Knight* © Warner Bros. Entertainment Inc. Batman and related characters are trademarks of DC Comics. This is an unofficial fan mod and requires a legitimate copy of the game.
