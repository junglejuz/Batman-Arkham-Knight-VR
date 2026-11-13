# Input Lab: capture, replay and desktop inspection

This is diagnostic tooling for the first input milestone. It does not add gameplay
bindings, render hands into Batman, inject replayed controls, or replace headset
acceptance. It is built separately and has not been deployed to the game.

## One-command validation and viewer

From the repository root:

```powershell
rtk proxy powershell -NoProfile -ExecutionPolicy Bypass -File tools/validate_input.ps1
```

The command configures Release x64 with game deployment explicitly disabled,
builds the runtime payload, simulator and viewer, runs standalone regressions and
the real-loader simulation, records/replays the simulator trace, tests viewer
keyboard/scrub/playback and quaternion directions in a hidden window, and renders
`build-controller-baseline/input-lab-preview.bmp` for visual checking. It does
not launch the game or a visible viewer. Existing proxy-ordinal linker warnings
and optional SDK dependency warnings are unrelated to the input diagnostics.

`build-controller-baseline/input-validation.json` records successful commands,
source/dependency revisions, local file changes, source-file SHA-256 fingerprints,
build configuration and artifact paths. Headset verification remains false.
This validates AKVR, not a new build of the separate `native/` stereo module.
The optional existing UAL fixture can be selected explicitly with
`-UalFixture 'C:/path/to/official/x64/dinput8.dll'`; otherwise the tests retain
their existing CMake-cache fixture setting. No fixture is downloaded or installed.

Open `build-controller-baseline/Open-Input-Lab-Release.cmd` to view the generated
simulator recording. The executable also accepts a stopped `.aktrace` file as
its first argument, or **Open trace** opens a file picker. Controls:

- **Space** or **Play / pause**: replay using recorded OpenXR time intervals.
- **Left / right**: step one frame; the slider scrubs the full recording.
- **V**: cycle isometric, front and top views; **O** opens another trace.
- HMD is white, left controller cyan, right amber. Grip and aim are separate.
  Pose axes show +X red, +Y green, +Z blue; aim rays point down local -Z.
- Missing position validity hides a pose. Orientation-only tracking is reported
  without inventing a location. Validity, tracking, activity and button values are
  distinct. LOCAL/STAGE coordinates remain in meters, without game-world conversion.

Simulator recordings are visibly labeled **SIMULATED OPENXR RUNTIME**. They contain
scripted values from the production input module through the real loader, not
physical controller measurements. The viewer uses GDI, makes no OpenXR/network/game
calls, and stores only one current frame in memory rather than loading the full
recording. Frame reads validate checksums; unsupported, empty, truncated or oversized
files are rejected. The current reader limit is 256 MiB.

## Optional game capture (later live test)

After an explicitly deployed build is tested, expand **Motion controller
diagnostics** in the existing overlay and enable **Record diagnostic trace**.
Sampling must be enabled first. Recording defaults off each launch and stops on
manual disable, sampling disable, 120 seconds of incoming samples, or 10,800 sample
attempts, whichever applies first. A single completed live capture is at most
8,683,224 bytes including its header. Samples are only captured after successful
normal frame begin, not during the frame-lock's repeat submissions. Failed frame
starts appear as time gaps, not fabricated controller states.

The producer encodes a fixed-size record and pushes into a separate 256-entry SPSC
queue. It never opens/writes files, allocates heap memory or waits. The existing
100 ms log worker drains and flushes this queue; there is no additional worker.
When full, the queue drops new records and increments the overlay's dropped count.
The written/dropped counters are cumulative for the process. File errors stop the
affected capture without disabling VR/input; error status is visible in the overlay.
Do not repeatedly toggle capture to work around a persistent disk error.

Files are created beside the game executable in `akvr_captures`, named
`akvr_input_<pid>_<uptime>_<generation>.aktrace`. Exclusive creation prevents
overwriting an existing capture. Turn recording off and allow the worker to drain
before opening a recording. Process exit can lose the final queued records; a
partially written frame is rejected by the reader. The process-lifetime writer
retains the existing no-hot-unload/no-DllMain-join limitation.

The capture reuses the existing raw head-space locate at the input frame's predicted
time, before camera tilt/recenter adjustments; it adds no OpenXR locate call.
Input sample CPU time excludes optional capture encoding/checksum cost. Synthetic
timing is not a VDXR performance measurement.

## Format and replay boundary

Version 1 uses a 24-byte header and 804-byte packed records with a byte-order marker,
IEEE floats, fixed-width integers, explicit LOCAL/STAGE identity and an FNV-1a
record checksum for accidental corruption. Sources distinguish runtime, synthetic
and simulated-runtime data. Each frame stores sequence/time, readiness/focus/result,
input CPU duration, head pose, both grip/aim poses, analog values, per-value activity,
button/touch values and cached profile names. Button activity uses bits 3..10 in
the same order as stick click, primary, secondary, trigger touch, stick touch,
primary touch, secondary touch, thumbrest touch; analog activity uses bits 0..2.

Native space/path handles and pointers are never serialized. Decoded inspection
snapshots deliberately have null handles; they must never be passed to OpenXR or
game input. Inspection replay reconstructs observed output, not the original
hardware/runtime implementation or a complete XR call stream. A trace alone cannot
reproduce every cause of a runtime failure. Simulator fixture traces are not subject
to the live recorder's two-minute cap and use the distinct simulated source label.

## Production integration audit and validation

Production and simulated hosts now use the same `OpenXRInput::handle_event` policy.
It clears values immediately on focus loss before potentially blocking frame waits,
ignores other sessions' events, releases spaces on session loss/exit, and releases
instance input resources on instance loss. The game's own state/camera recenter
handling also rejects events for other sessions. OpenXR input owners cannot be
copied. Existing frame pairing, camera composition, gamepad controls and native
stereo rendering remain in their original subsystems. This does not implement new
graphics-session recovery.

Release validation passes 13 standalone checks with the configured UAL fixture,
plus the real-loader simulator and hidden viewer controls. Recording/replay tests
cover allocation-free encoding/enqueue, neutral/inactive state, missing runtime
handles, queue overflow, automatic frame cap, format/version rejection, truncated
records and checksum failure. The actual worker smoke test verifies both log and
trace records reach flushed files. A 23,600-frame simulated trace was written and
every frame checksum-verified on replay. Debug input/trace/writer checks pass with
MSVC runtime checks; expected cache-line padding warnings remain.

The rendered preview was visually checked. Initial implementation did not deploy
or test in-game. On 2026-11-10 the diagnostic menu visibility fix was deployed with
a verified backup, and the user confirmed controller readings plus input/touch
detection in the headset. Remaining headset acceptance checks are tracked in
`INPUT_BASELINE.md`; full acceptance is still pending.
