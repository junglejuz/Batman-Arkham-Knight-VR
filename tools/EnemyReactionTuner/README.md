# AKVR Enemy Reaction Tuner

Tune how enemies react to each VR combat gesture, with a live 3D preview. Works offline; the game can be closed or running.

## Start

Double-click `Start-EnemyReactionTuner.bat`. It opens the tuner in an app window at `http://localhost:8765/`.
(You can also open `index.html` directly. Then **Export** downloads the file instead of installing it.)

## Use

1. Pick a gesture on the left (Straight, Uppercut, Batclaw Launch, …).
2. Change the sliders. The preview replays on every change. Drag the view to orbit, scroll to zoom, and use
   **Batman's eyes (VR)** to see it from the headset.
3. **Final blow (low HP)** previews the knockout version of the hit.
4. **⇪ Export to Game** saves `integrations/Roomscale/akvr_enemy_reactions.json` and copies it to
   `Binaries\Win64\akvr_enemy_reactions.json`. A running game picks it up within about half a second, so there's no restart.

Greyed-out settings are ignored by the game for that gesture. The mannequin approximates each reaction; the real
animation comes from the chosen Arkham Knight `RDmgType_*` class.

## Real Arkham Knight animations

The **Real Animation** list plays genuine thug clips from the game (203 clips: beatdown strikes, counters, Batclaw
slams, cape/electric/super-stun reactions, knockdowns, get-ups), both in the preview and in-game.

1. One-time setup: download UModel (`umodel_win32.zip` from https://www.gildor.org/en/projects/umodel) and unzip it to
   `F:\Coding\Batman\external\umodel\`. You also need Python 3.
2. Double-click `Extract-AkAnimations.bat`. It exports the thug animation sets from your install in about a minute
   and writes `ak_anim_library.js` here.
3. Reload the tuner. Search the list (e.g. `Strike_End`, `Counter`, `Super_Stun`), and use ◀ ▶ to audition clips.

Direction:
- **Mirror** plays a clip toward the opposite side (saved as `Clip_Name:M`). Most Arkham Knight reactions drift
  toward Batman's left, so the right-hand direction usually uses the mirrored clip.
- **Direction variants** (optional): a separate clip for when the hit pushes the enemy toward Batman's left or right.
  For strikes this follows the swing direction. For Cape Stun it follows your hand sweep: the right hand sweeping left
  uses the to-left clip.
- **Push** (under the 3D view) previews either side.

`assign_default_clips.py` writes the recommended clip for every gesture (picked by measured motion with
`analyze_clips.py`) and keeps all your other settings.

`ak_anim_library.js` is game data from your own copy: it's git-ignored, so don't share it. In-game, `EnemyAnimPlayer.cs`
finds the chosen clip among the loaded animations, attaches its set to the enemy if needed, and plays it in the
enemy's slot. Each play is logged as `AKVR enemy anim: …` in `BmSDK.log`.

## How it connects

- `integrations/Roomscale/EnemyReactionConfig.cs` loads and hot-reloads the JSON. Missing or bad values fall back to
  the built-in defaults, and a broken file keeps the last good settings. Messages appear in the BmSDK log as
  `AKVR enemy reactions: …`.
- `MotionCombat.cs` (punches, parries, Batclaw) and `CapeStunSweep.cs` (Cape Stun) read one profile per gesture.
- `tools/deploy_roomscale.ps1` installs the script and the repo JSON.
- `tests/counter_cues` checks that the C# defaults, the shipped JSON and the tuner's built-in defaults all match.
