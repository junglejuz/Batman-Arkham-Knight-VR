# Native VR Settings experiment

The earlier prototypes are quarantined in `integrations/NativeVrSettings/Prototype`. The first registered menu redirects at startup and the second tried to rebuild an open pause movie. The latter crashed as the game entered pause. The shared install was restored by moving the module and its markers outside the BmSDK load path.

## BR Options layout trial

The memory override loaded its bytes before the pause screen opened, but the live game still showed the stock rows. The next candidate puts the same movie change into a staged copy of `BmGame.upk`, so the stock loader can see it from startup. The archive was re-extracted successfully. Its export offsets and 152 of 153 compressed chunks match stock. The one changed chunk contains the same-length pause movie replacement.

- Build `integrations/NativeVrSettings/NativeVrSettings.csproj` against the installed `BmSDK.dll`.
- The companion uses `mod.toml`, `PauseMenuObserver.cs`, `PackagedPauseMenu.cs`, `NativeVrControls.cs`, and the page at `Binaries/Win64/akn/br-options/VrSettings.gfx`. With `akvr_br_options_package.enable`, it verifies the root movie and opens a separate native page in a vacant screen slot through the stock options transition. The original Game and Graphics Options pages keep their own assets.
- The row uses the stock Graphics Options sound mapping. The page uses the game's sliders, choice rows and Back input. Its setting callbacks are attached to that page only after it opens. The runtime exports must report version 2 before the rows initialize.
- The package copy is for a separate live trial. Replacing the installed package requires approval and a verified stock backup. Leave the earlier runtime movie marker disabled.
- Check that the title screen loads. Enter a save and open Pause. Move the stick through **VR Settings** and listen for the standard focus sound. Change one live setting, press Back, then check stock Game Options, Graphics Options, and Resume. Check F8 for the same value. Verify restart settings on a separate relaunch. The `AKVR VR Settings` messages in `BmSDK.log` give the transition result.
- For rollback, close the game and restore the verified stock package backup. Remove the companion marker or move the observer's folder out of `BmGame/Mods` to unload the module entirely.

## Controls

- Rendering cycles through Native, AFW (Experimental), and Mono.
- World Scale spans 0.50–2.00×. Picture Per Eye spans 0.50× to the same height cap as F8, with changes applied after restart. FOV Scale spans 0.65–1.00×. Current Resolution reads the live per-eye backbuffer dimensions when the page opens.
- The sliders show their current multiplier to two decimal places and update it during adjustment. Focus changes use the stock Game Options navigation sound through the Invert Look focus callback.
- DLSS quality is saved for the next start. DLSS Model and Texture Sharpness apply live. Perspective toggles the existing first-person setting.
- Movement Vignette and Snap Turn are disabled template rows. F8 remains available.
