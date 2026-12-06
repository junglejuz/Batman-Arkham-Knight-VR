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

## Always-on savings (kept)

- **`page_ok` cache** (`src/earlyres.cpp`, PAGECACHE): 256 slots instead of 64, and unreadable regions are remembered
  for 250 ms. Fewer `VirtualQuery` kernel calls from the HUD / marker memory reads (about 0.8% of the game's CPU in the
  trace).
- **Cursor clip** (`src/desktop_mirror.cpp`, CLIPONCE): the game re-clipped the cursor every frame. The same rectangle is
  now applied at most every 250 ms.

## Switches to test (2026-12-04, all off by default)

| Key | Where | What it does | Look |
|---|---|---|---|
| `drawfast=1` | native (also live: `drawfast 0/1` in `akn\command.txt`) | Each eye-render draw asks Direct3D for its pixel / vertex shader once instead of 3 + 2 times. Shader-bind and depth-bind lookups get per-thread caches (no shared lock per bind). CPU only | Identical |
| `posepredict=1` | runtime (next launch) | The head and hand poses that drive the next frame are predicted for when that frame is actually shown (+1 display period), not for the current frame. Less reprojection, smaller gap on head turns. `2` = + the measured frame interval (follows dips, at most 4 periods) | Same picture, steadier on head turns (check hands / HUD / markers stay locked) |
| `sharpen=0.0..1.0` | runtime (next launch) | Contrast-adaptive sharpening of the finished eye pair before the HUD is drawn; both eyes separately. Works with and without DLSS | Sharper; check for halos on bright edges |
| `rtprio=1` | runtime (next launch) | The game's render thread one step above normal priority | Identical |

**Turning them on:** change the mod's own lines in `akvr_settings.ini` (it writes `posepredict=`, `sharpen=`, `rtprio=` near
the end). A copy added higher up is overridden by the later line, because the last value wins. `drawfast=` is read by the
native module, and the first line wins there. Each switch reports itself: `DRAWFAST 1: draws sharing one shader lookup/s`
in `akn\akn_log.txt`, and `head pose predicted ahead: posepredict N | sharpen ...` in `akvr_startup_log.txt`.

**First run with all four on (2026-12-04 14:01, 5.5 min, `run-reports\20261204-140106_closed`):**
- On foot: 66.2 fps mean, p5 53, 37% of seconds below 66, GPU busy median 86%.
- Vehicle: 58.5 fps mean (p5 6 = load hitches).
- Of the 121 slow seconds, only 34 were CPU-bound (GPU under 75%). The rest had the GPU at its limit.
- DLSS costs 1.61 ms per eye (3.2 ms of the 13.9 ms frame at 72 Hz).
- For comparison, 12-01 (20 min, before these switches and before other features were added since): on foot 70.3 fps,
  10% slow, GPU 80%. The GPU load is higher now, so the remaining drops are mostly GPU-bound, which `drawfast` (CPU)
  cannot help. Not yet separated: how much of the extra GPU load is `sharpen` versus newer features or the route.

Not applicable here (checked): no lock is held across the headset frame wait (`akvr_xr_frame_begin`), so the game threads never wait on it.

## Measured: where the smoke cost is (2026-12-02)

Firing the Batmobile cannon indoors drops the frame rate from 72 to about 56. GameWorks smoke is off, so this is the
game's ordinary particle smoke. While the smoke is on screen, the GPU stays about 92% busy, and the frame rate returns to
72 only when the smoke clears. The cost is the GPU shading many layers of see-through smoke cards, once per eye.

Removing three quarters of the mod's own per-card smoke work changed the frame rate by less than 1 fps: 0 of 61,219
draws differed, the picture was identical, and fps went from 58.4 to 58.8. The mod's per-card work is not the
bottleneck.

### Fix: the game's own half-resolution particles (HALFRESFX, kept)

`BmGame\Config\BmSystemSettings.ini` has NVIDIA's particle downsampling block (Arkham Knight's PC GameWorks additions):

```
NVParticleDownsampling=True
NVParticleDownsamplingDepthScale=1.0
NVHalfResParticlesMaxResX=2560
NVHalfResParticlesMaxResY=1600
```

The game draws particles into a half-resolution buffer, but only up to 2560×1600. Each VR eye renders at 1904×**2080**,
taller than 1600, so the game may be skipping its own particle optimization in VR: every flat-screen player at 1600p or
below gets it. The 952×1040 RGBA16F target seen by SHADOWDETAIL (exactly half the eye size) is probably that buffer,
used only by a few draws. To test, with the game closed: back up the ini, raise both maximums (e.g. `4096` / `4096`), then
compare cannon smoke with `akvr_compare.py`. If it helps, the mod can write these values at start-up (`kComfortKeys`
in `src/earlyres.cpp`), the same as `MaxFPS`.

**Result (2026-12-02 20:44, limits 4096×4096, same indoor cannon spot):**

| Smoke on screen | Particle draws/s | fps mean (min) | GPU busy |
|---|---|---|---|
| Before (limits 2560×1600) | ~4,300 | 56–58 (53) | 88–92% |
| After (limits 4096×4096) | ~6,000 (more smoke) | **69 (47 = one hitch; most seconds 65–73)** | 83% |

More smoke on screen, and the frame rate stays near 72. The game's own half-res particle path was off in VR. The player confirmed the smoke looks right.
The mod now writes both limits as 4096 at every start (`kComfortKeys` in `src/earlyres.cpp`, HALFRESFX). Original
file backup: `installation-backups\BmSystemSettings.ini.before-halfres-test-20261202-200732`.

## Depth targets each eye renders (measured 2026-12-01)

| Target | Draws/s per eye | What it is |
|---|---|---|
| 1904×2080 D32S8 | 51–81K | The eye's scene depth |
| 1024×1024 D32S8 + RGBA8 | 6–20K | Shaded shadow / effect passes (16 shader pairs, about 14 per frame per eye) |
| 476×520 R32 + R32F | 22–67K | Occlusion queries: bounding boxes with no pixel shader. Per eye by nature |

## Tried and removed (2026-12-02)

Each of these was built behind an off-by-default switch, measured in game, and then removed from the code.

| Experiment | Idea | Result |
|---|---|---|
| `game_present_rate` | Present the hidden game window less often | No felt gain in the open world |
| `threadlag` | Let the game and render threads overlap (`OneFrameThreadLag=True`) | Froze at gameplay start (the FRAMESYNC counter rewind deadlocks). With FRAMESYNC off, it crashed in the first-person skeleton search (engine object naming races the render thread). It would need a redesign of the eye-pair hand-over and of every game-thread read of render objects |
| `hiddenmask` | Mark the lens corners as already drawn in each eye's depth | Virtual Desktop + Quest 3 reports a 1-triangle hidden area per eye: nothing to save |
| `shadowstat` / `shadowdetail` | Measure depth-only passes per eye, for sharing shadows between the eyes | The quarter-size pass is occlusion queries (per eye by nature). Shadow work is about 3% of draws. Not worth sharing |
| `spritecpu` | Run the smoke-card axis pass once per eye render instead of per card | Identical picture but no fps change. The smoke cost is GPU pixel shading |
| `smokevrs` | Shade smoke once per 2×2 pixels (NVIDIA variable-rate shading, NVAPI) | The smoke-only mode never matched a draw. The all-particles mode crashed the NVIDIA driver at its first draw (deferred contexts) |

## How to A/B a change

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
