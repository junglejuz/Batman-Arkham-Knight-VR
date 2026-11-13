# OpenXR motion controller observation baseline

This describes the original observation increment. On 2026-11-10 the user
reported the follow-up tracking/recovery checks as passing and authorized the
next [optional gameplay mapping](GAMEPLAY_MAPPING.md). That mapping has its own
pending in-game acceptance; timing and vehicle regressions remain unconfirmed.

## Contract

The acceptance target is Quest Touch through Virtual Desktop/VDXR. Only the
core Oculus Touch interaction profile is suggested; other runtime profiles are
reported honestly, without claiming tested bindings or emulating unsupported
touch sensors. No system/menu binding, haptic action or gameplay routing is added.

`akvr::input::OpenXRInput` accepts an injectable OpenXR dispatch table. Its internal
`InputSnapshot` contains a monotonically increasing sample sequence, XrTime,
base-space handle, focus/initialization status, XrResult, sample CPU duration and
two hands. Each hand contains grip/aim poses, trigger and squeeze scalars,
thumbstick vector/click, primary (left X/right A), secondary (left Y/right B),
and trigger/stick/face-button/thumbrest touch states. Scalar/vector/button values
carry independent activity flags. Raw values are observational: no deadzones,
gesture thresholds, smoothing or button-edge game behavior is introduced.

Positions use meters and OpenXR right-handed +X right/+Y up/-Z forward coordinates;
orientations use xyzw quaternions. The base-space handle identifies the selected
LOCAL/STAGE space, not a game-world transform. Pose `active` means its action is
active and location succeeded. Position/orientation VALID and TRACKED flags remain
independent. Invalid components reset to zero position/identity quaternion and
must not be treated as current measurements. Valid-but-untracked components remain
visible with their actual flags. Consumers must check activity and validity.

Every sample starts with neutral controls and invalid poses. Focus loss skips
synchronization. Any synchronization result other than XR_SUCCESS, including the
positive XR_SESSION_NOT_FOCUSED result, leaves neutral state. Individual query
failure neutralizes that value while preserving successful independent queries.
Initialization failure remains visible in snapshot status. Early frame returns,
STOPPING, input disable and recenter events invalidate published values. New samples
use the current space/time; no hand recenter offset or cached historical pose is
applied. Interaction-profile events invalidate values and refresh cached profile
names on the next focused sync. Profile names are not queried every frame.

In the existing diagnostic overlay, expand **Motion controller diagnostics**.
Each analog/button value shows activity separately. Pose indicators use P/O for
position/orientation validity and p/o for tracking. Sampling can be disabled for
A/B timing checks; disabling never changes the existing gamepad control path.
The toggle is launch-local, defaults on, and is not a saved settings migration.

## Offline validation

The fake-dispatch executable checks creation/suggestion/attachment order, exact
Touch binding count and face-button sides, no reserved bindings, all initialization
failure points, resource cleanup, same-session idempotence and replacement-session
attachment. It checks neutral inactive states, focus loss, failed sync and queries,
valid-but-untracked poses, independent pose flags, profile cache invalidation,
base-space/time forwarding, per-sample synchronization and zero sampling allocations.
Repeated sampling reports fake-dispatch CPU cost, which is not OpenXR runtime cost.
The logger's actual SPSC queue is tested for full/empty behavior, slot reuse and
concurrent producer/consumer ordering. Existing camera, HUD, D3D boundary, loader
layout and UAL-chain tests remain part of the suite.
An isolated writer smoke test also starts the real logger and checks that its
queued marker reaches the flushed file; it never loads the game's hooks.

2026-11-09 result: isolated Release x64 runtime build passed; all 12 CTest checks
passed, including the real UAL fixture. Controller initialization failure injection
covered 49 call sites, and the steady-state test observed zero allocations. The
fake-dispatch microbenchmark is printed by the test executable for local reference;
no real-runtime performance conclusion is drawn from it. Existing proxy ordinal
linker warnings remain; no new input compilation warnings were emitted.

## Autonomous validation without a headset

The optional `controller_runtime_probe` executable links the same input module
and OpenXR loader as the mod. It first prepares the actual production action set
and Touch binding suggestions without requiring a session. It then asks the
runtime for an HMD system. If one is available, it creates a D3D11 device on the
runtime-selected adapter and validates production action-space creation and
session attachment. It does not begin immersive gameplay, render frames, launch
Batman, edit the runtime registry, or deploy a payload.

```powershell
rtk proxy cmake --build build-controller-baseline --config Release --target controller_runtime_probe -j 8
rtk proxy .\build-controller-baseline\Release\controller_runtime_probe.exe
```

Exit 0 means action setup and session attachment succeeded; exit 1 means a probe
failure; exit 2 means action setup succeeded but no HMD was available for session
validation. None of these constitutes a physical tracking/visual acceptance pass.

2026-11-09 autonomous result: installed VirtualDesktopXR reported version 1.1.0.
Ten independent real-runtime runs accepted the action set, all 13 actions and all
26 Touch binding suggestions, then returned `XR_ERROR_FORM_FACTOR_UNAVAILABLE`
(-35) at `xrGetSystem`. All ten exited 2. Full output is retained in the ignored
`build-controller-baseline/runtime_probe.log`.

Expanded simulation now exercises 250,000 mixed-state samples across 1,000 full
input lifecycles per test execution. It independently varies per-hand action
activity/query failure, pose-location failure, validity flags, focus, sync failure,
profile changes and base spaces; sampling remains allocation-free. New targeted
checks exposed and fixed cross-hand error deduplication, re-logging after sync
recovery, and retry after a transient profile lookup failure. Error tracking now
uses fixed per-hand/action slots rather than string searches on the sample path.

Both the initial and hardened-code 20-run repetitions of the 12-test Release suite
passed (240 executions each). The final repetition includes 5,000,000 simulated
samples and 20,000 input lifecycles, with no sampled allocations or assertion
failures. The independent Debug controller, queue and actual writer tests all pass.
The final Release repetition output is in
`build-controller-tests/autonomous_repeat.log`.
AddressSanitizer configuration was attempted but the installed VS toolchain lacks
`clang_rt.asan_dynamic_runtime_thunk-x86_64.lib`; no ASan result is claimed.
An independent Debug build with `/W4` and MSVC's default runtime checks is used
as an additional check, not as an ASan substitute. Cache-line alignment produces
expected C4324 padding warnings in that build.

## Real loader with a simulated runtime

The optional test target now includes a headless, test-only OpenXR runtime DLL.
It compiles the pinned Khronos SDK `src/tests/test_runtimes/runtime_test.cpp`
unchanged through a wrapper, retaining its independent handle, action-type,
binding-path and session implementation. The wrapper adds deterministic controller
signals and fault scenarios. It is not VDXR and does not imitate its compositor.
Production `OpenXRInput` reaches this DLL through the actual statically linked
OpenXR loader, rather than an injected dispatch table. The standalone host models
the relevant frame/event ownership without executing the game's Present hook.

```powershell
rtk proxy cmake --build build-controller-baseline --config Release --target simulated_openxr_host -j 8
rtk proxy ctest --test-dir build-controller-baseline -C Release -R simulated_openxr_loader_lifecycle --output-on-failure -V
```

The Python runner validates the generated manifest, sets `XR_RUNTIME_JSON` and
implicit-layer disable controls only in its child environment, bounds execution
time, and checks ActiveRuntime registry values before/after. It never registers
the fixture, edits system runtime settings, launches the game, or deploys files.
The host also checks the runtime identity before creating sessions. Both fixture
targets are excluded from normal builds and packaging; generated manifests and
artifacts live under ignored build directories. Removing those build artifacts
fully removes the simulated runtime; the repository changes are ordinary test code.

Each run checks 10 instance lifecycles, 100 session lifecycles and 24,000 scripted
steps. Expected results include 23,600 samples, 24,200 balanced frame begins/ends,
22,600 input synchronizations, 76,000 hand locations, 200 wait and 200 begin
failures, 1,000 unfocused frames, 2,000 failed-sync frames, 1,200 profile events,
200 recenter events, 50 session losses and 600 repeat submissions without input
resampling. Assertions check left/right values, independent validity/tracking,
button neutralization, profile retry, current head/hand time and base-space
agreement, and zero live runtime objects after teardown. Session replacement is
tested at the input-module boundary; the game still has no new session recovery.

Twenty consecutive complete runs passed, covering 200 instance lifecycles,
2,000 sessions, 480,000 scripted steps and 484,000 balanced runtime frames, with
zero protocol errors or live objects left after teardown. Selected installed
game/mod DLL and settings file hashes matched before/after the repetition, and
the runner verified the runtime registry on each invocation. Full repetition
output is in `build-controller-baseline/simulation_repeat.log`. The original
12-test Release regression suite also passed after adding the simulator.

These synthetic tests
do not establish real runtime frame timing, GPU/compositor behavior, in-game hook
compatibility, physical tracking, visual quality or comfort. Their test-runtime
allocations are not representative of VDXR. The separate fake-dispatch test remains
the allocation check for the input module itself.

## Headset acceptance: pending

2026-11-10 live user report: controller readings, input detection and touch
detection work in the headset after deploying the build with controller
diagnostics visible in the normal VR menu. Live action/input/touch detection is
confirmed. Independent hand translation/rotation, focus/sleep recovery, recenter,
performance and Batmobile regression acceptance have not yet been explicitly
confirmed. Gameplay mappings remain out of scope for this observation build.

The initial offline work performed no headset test, game launch, deployment or
real-runtime timing capture. The subsequent deployment and partial live result
are recorded above. Offline tests do not establish headset performance or comfort.
Use the existing tested installation workflow and a reversible payload backup for
any later live test; do not overwrite UAL with the raw payload DLL.

1. Launch through VDXR. Verify stereo, HMD rotation/lean, recenter, existing gamepad
   controls and VR menu before opening controller diagnostics.
2. Verify left/right identity and grip/aim transforms while translating/rotating
   each controller independently. Check trigger, squeeze, axes, stick clicks, X/Y,
   A/B and supported touches. Record profile names and any inactive sensor.
3. Let each controller sleep and wake; open/close the runtime dashboard; remove
   focus and regain it. Verify neutral controls and invalid pose flags while
   unavailable, then fresh data without stale presses after recovery.
4. Recenter with both hands visible. Confirm head and hand measurements share the
   new base space without a lasting relative jump. Check loading, pause and resume.
5. Repeat Batmobile entry/exit, pursuit/battle modes, head aiming and decoupled pitch.
   The previous camera bridge remains headset-unverified; keep that result separate.
6. In the same stationary scene, fixed refresh/resolution/settings, alternate
   sampling on/off/on for at least 60 seconds per condition after warmup. Capture
   overall CPU/GPU frame-time median/p95 and missed frames using the runtime's
   existing timing tool. Record input CPU duration separately from `xrWaitFrame`.
   Do not label fake-dispatch measurements as runtime overhead.

Pass only when controls/validity recover correctly, camera/gamepad behavior remains
correct, and sampling causes no repeatable frame-time regression beyond measurement
noise. Record runtime version, hardware, refresh rate, measurements, log drops and
functional results here before advancing the roadmap. If overhead is measurable,
profile this feature before setting a numerical acceptance budget or adding work.
