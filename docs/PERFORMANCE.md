# Performance

How the frame time is spent, the switches that change it, and the measured results. Use the run watcher and
compare tool for every change ([CRASH_WATCHER.md](CRASH_WATCHER.md)).

## Baseline (2026-12-01)

These numbers are from a 20-minute session with engine stereo, DLSS Balanced (`dlss=4`, scale 0.58) and a 72 Hz
headset over Virtual Desktop. The machine has a Ryzen 7 9800X3D (8 threads visible) and an RTX 4090.

- The game holds 72 fps against the headset's 72 most of the time. The GPU is about 80% busy.
- Dips to 44–65 fps happen when leaving the Batmobile, when gliding, and when crossing the city.
- During those dips the GPU becomes *less* busy (55–70%), so the dips are **CPU-bound**.

The CPU trace of BatmanAK.exe (Batmobile exit and glide) split the time as follows:

| Part | Share |
|---|---|
| Game code | 38% |
| NVIDIA driver + Direct3D 11 (draw-call cost, doubled by rendering two eyes) | 25% |
| Windows kernel (about half of it was the trace's own stack walking) | 15% |
| NVIDIA shader compiler (new scenery) | 5% |
| PhysX | 4% |
| AKVR runtime + native module | 1% |
| C# scripts (.NET) | ~2% |

## Switches (all default to the previous behaviour)

| Key | Values | What it does | Visual change |
|---|---|---|---|
| `game_present_rate` | 0 (default) / 60 / 30 / 15 | Once the desktop mirror owns the screen, the game's own window is hidden. This presents that window only N times a second instead of every frame. The headset, input, HUD and the mirror window are unaffected. | None |
| `threadlag` | 0 (default) / 1 | 1 writes `OneFrameThreadLag=True` at start-up, so the game thread can run one frame ahead and overlap with the render thread. It applies from the **next launch**. | Possible: see below |

Two changes have no switch, because their behaviour is unchanged:

- **`page_ok` cache** (`earlyres.cpp`, PAGECACHE): 256 slots instead of 64, and it also remembers unreadable
  regions for 250 ms. This cuts the `VirtualQuery` kernel calls made by HUD and marker memory reads.
- **Cursor clip** (`desktop_mirror.cpp`, CLIPONCE): the game re-clips the cursor every frame. The same rectangle
  is now applied at most every 250 ms instead of every frame.

### Results (2026-12-01)

- **`game_present_rate=30`**: no gain you can feel in the open world. The compare tool showed better on-foot numbers,
  but the routes differed (shorter run, less Batmobile), and the Batmobile seconds were slightly worse. Presenting
  the hidden game window was not a bottleneck on this machine. It is harmless to leave at 30 or set back to 0.
- **`threadlag=1`**: **do not use with engine stereo.** In both runs the menus ran normally, then the game froze for
  good the moment gameplay started drawing (no error logged: a game/render-thread deadlock). The native stereo
  module builds the second eye on the game thread and expects the render thread to finish with it in the same frame.
  Making the lag work needs that eye-pair hand-over redesigned; it is not a settings change.

### `threadlag` — what to check in the headset (only after the hand-over is redesigned)

The older stereo mode measured 44 → 84 fps with the lag on. It was turned off (THREADSYNC, 2026-10-02) because
the world was drawn one frame behind the camera that rain and HUD markers used. Engine stereo now renders both
eyes in one frame and submits each pair with its stamped pose, so retest these with `threadlag=1`:

- both eyes agree; the horizon stays level when you turn your head;
- the reticle and distance markers stay locked to their targets;
- rain looks the same as with 0;
- hands, holsters, cape glide and gadget poses still line up;
- `pose: stamp-matched` in `akn_log.txt` stays at ~100%.

## How to A/B a switch

1. Close the game. Change one key in `Binaries\Win64\akvr_settings.ini` (back it up first; edit only that line).
2. Run `tools\akvr_watch.ps1 -Loop`, play the same route (Batmobile exit → glide over the city, ~10 min), then quit.
3. Change the key back (or to the next value) and repeat.
4. Run `python tools\akvr_compare.py --last2`. It prints fps mean/p5, % slow seconds, GPU busy, VR submit p95 and
   draws/s for on foot / glide / vehicle, plus the settings that differ.
5. For a stutter you can feel, run `tools\akvr_perf_trace.ps1 -Seconds 20 -DelaySeconds 20` from an administrator
   PowerShell during it. It records sampled CPU with stacks (`tools\akvr_cpu_sampling.wprp`); all its files are
   written to the workspace drive.

## Outside the mod

- NVIDIA Control Panel, program settings for BatmanAK.exe: **Threaded optimization = On**, **Low Latency Mode =
  Off**, **Shader Cache Size = Unlimited**. Never clear `%LOCALAPPDATA%\NVIDIA\DXCache`, and keep free space on C:
  so newly compiled shaders can be saved.
- Close screen recorders and overlays you are not using; with 8 hardware threads every core counts.

## Hidden lens-corner mask (`hiddenmask`)

The headset never shows the corners of each eye's image. With `hiddenmask=1` in `akvr_settings.ini` (default 0;
applies at the next launch) the runtime asks the headset runtime for its hidden-area mesh (`XR_KHR_visibility_mask`;
Virtual Desktop offers it). The native module then marks those corners as already drawn in each eye's scene depth,
right after the eye's depth clear. Every scene draw there fails the depth test, so the GPU skips shading pixels you
cannot see.

- **No visible change by design.** The mask is a conservative 96×96 grid: a cell is used only if all of it lies
  inside the hidden area, so a visible pixel is never covered.
- The engine eye is narrower than the lens (`fovscale`) and turned. The mesh is mapped with the same maths the
  engine renders with.
- **Render thread:** the eye is known, so that eye's own mask is used.
- **Worker threads:** the eye is only a guess, so the mask uses only the cells hidden in *both* eyes. A wrong guess
  can never cover a visible pixel.
- It saves GPU time (scene shading in the corners), not CPU. Spend the headroom on DLSS Quality (`dlss=3`).
- **Undo:**
  - `hiddenmask=0` in the ini (the extension is then never even requested);
  - or live, the AKN command `hiddenmask 0` (write it to `Binaries\Win64\akn\command.txt`).
- **Log:** `HIDDENMASK:` in `akn_log.txt` every second. It shows masks drawn per second (render thread / worker
  threads), and the scene depth size it recognised. A `HIDDENMASK: masks rebuilt` line shows the triangle counts.
- **What to check in the headset:**
  - nothing missing or black at the edges of your view, in either eye;
  - no shimmer at the lens edge;
  - then compare GPU busy with `akvr_compare.py`.

### Result (2026-12-01)

- **Virtual Desktop + Quest 3 gives a 1-triangle mask per eye.** The pancake lenses show almost the whole
  rectangle, so there is practically nothing to mask on this headset. Keep `hiddenmask=0` here. The feature stays
  for headsets with real masks, e.g. SteamVR runtimes.
- The first build never drew even that: AKN asked for the mask version before the runtime had built the masks.
  This is fixed (HIDDENMASK2) in the runtime, but not deployed yet.

## Shadow-pass measurement (`SHADOWSTAT`)

### Result (2026-12-01, 4-minute run)

Every depth target each eye binds per second, across three samples (right eye / left eye):

| Target | Draws/s per eye | Binds/s per eye | Reading |
|---|---|---|---|
| 1904×2080 D32S8 | 51–81K | ~9.2–10.2K | Each eye's scene depth |
| 1024×1024 D32S8 | 6–20K | ~500–880 (8–12 per frame) | Shadow map. One texture reused by several lights in turn. |
| 476×520 R32 (¼ eye size) | 22–67K | ~240 (3 per frame) | Quarter-resolution depth pass, nearly as many draws as the scene |

- **Shadow sharing** would save one eye's shadow draws: about 5–10% of all draws. The shadow texture is re-rendered
  for one light after another, so sharing needs a cached copy per light. The lights must also be matched between the
  eyes, and each eye can cull a different set of lights, which risks wrong shadows on a light.
- **The quarter-resolution pass is the larger unknown.** Identify it before deciding what to share.

### SHADOWDETAIL result (2026-12-01, 13-minute run)

- **476×520 R32 (+ an R32F colour target):** one vertex shader (`4641ff3d22219e42`) with **no pixel shader** made
  31.4 M draws, about 40 K per second for both eyes. A second pair made 188 K.
  - Reading: depth-only bounding boxes drawn against a quarter-resolution copy of the depth. This is the engine's
    occlusion queries ("is this object hidden?"), so it is per eye by nature.
  - Using one eye's results for the other risks objects popping in one eye only. Not shared.
- **1024×1024 D32S8 + an RGBA8 colour target:** 16 vertex/pixel shader pairs with real pixel shaders, about 14 binds
  per frame per eye.
  - Reading: shaded rendering (coloured/translucent shadows or a render-to-texture effect), not one depth map the
    eyes could reuse.
  - Sharing it would need per-pass caching and matching between the eyes, for about 3% of draws.
- **952×1040 R16 + RGBA16F:** a few thousand draws in total. Negligible.
- **Conclusion:** sharing work between the eyes has little safe upside (a few percent of draws, each with a
  visible-mismatch risk). The larger lever is still overlapping the game and render threads, which needs the eye-pair
  hand-over redesigned.
- `shadowstat 0` / `shadowdetail 0` turn the counting off. The shader-pair counting adds two shader lookups per
  small-target draw, so leave it off in normal play.

This is measurement only; nothing drawn changes. Before any shadow work is shared between the eyes, the native
module counts every depth-only pass (a depth target bound with no colour target: shadow maps and depth pre-passes)
per eye. It logs each target's size and format, binds and draws per second, split right eye / left eye / unknown.
The line is `SHADOWSTAT:` in `akn_log.txt`.

One run with it tells us which shadow targets both eyes draw separately (shareable) and which the engine already
renders once. The shared-shadow switch will be built from that data, so a wrong guess can't corrupt shadows in one
eye. Live off: AKN command `shadowstat 0`.

## Next steps under investigation

- **Share view-independent work between the eyes** (native `probe.cpp`): each eye is a full `RenderViewFamily`,
  so shadow depth passes run twice. Next, find out what the "other renders" in the per-second log are (about 2×
  the eye renders), and prototype one shared dominant-light shadow for both eyes behind a flag. Occlusion stays
  per eye.
- **Hidden-area mask**: skip shading the lens corners that are never visible, if the runtime offers the
  visibility-mask extension. Then spend the GPU headroom on DLSS Quality (`dlss=3`) or DLAA (`dlss=1`), keeping GPU
  busy under ~90%.
