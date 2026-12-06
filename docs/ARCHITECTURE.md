# Arkham Knight VR foundation

## Ownership and layout

This work extends the existing runtime; it does not replace its stereo pipeline.
`src/` retains the loader, camera, D3D11, overlay and OpenXR integration. `native/`
is the separately built native-stereo/DLSS/AFW XInput module. `integrations/`
contains the optional FPVBatmobile bridge. Existing local changes are preserved.

Experimental roomscale body follow adds a separate engine-tick BmSDK helper and
fixed-size atomic publication boundary; see [ROOMSCALE.md](ROOMSCALE.md) for its
ownership, private helper ABI, gates and pending headset acceptance.

Optional HMD-plus-stick body yaw is a separate module/toggle using the same
engine-tick helper; see [BODY_FOLLOW.md](BODY_FOLLOW.md) for native rotation
ownership, tests and pending animation/camera acceptance.

Arm IK has a separate allocation-free solver and grip-target mailbox under
`src/ik/`, with a read-only BmSDK rig probe. See [ARM_IK.md](ARM_IK.md) for the
implemented/offline-tested boundary and the unverified native control binding.

New boundaries:

- `src/input/`: OpenXR actions, fixed-size observations and the optional pure
  Touch-to-Xbox mapper. No game memory access, ImGui dependency or controller meshes.
  `src/gamepad.cpp` retains ownership of XInput interception/menu filtering.
- `src/core/`: bounded diagnostic queue and process-lifetime file writer.
- `tests/`: standalone offline tests, including injected OpenXR dispatch.
- `docs/`: architecture, input contract, RE evidence index and validation gates.
- `vendor/`: existing in-tree third-party code. Sibling `../references/` supplies
  external source dependencies; generated/build output stays in ignored directories.

The bootstrap's existing DllMain starts `init_thread`; logger initialization runs
in that worker, outside loader lock, before Present hooks are installed. Present
owns the OpenXR session, frame calls, input module and all snapshot reads. Existing
camera publication mechanisms remain unchanged. Do not read the input snapshot
from the engine/camera thread: future consumers require a separately designed,
data-race-free publication boundary.

## Frame and resource lifecycle

After creating the existing D3D11 OpenXR session, create/suggest input actions,
create four action spaces, then attach once. Input failure is optional and does
not prevent reference-space creation or stereo output. There is no frame-by-frame
input initialization retry.

`prepare_instance` also exposes the instance-only action/binding stage to the
standalone `controller_runtime_probe`; the game path still invokes it through
normal session initialization. It creates no tracking spaces or session on its own.

The separate `simulated_openxr_host` target uses the real loader with a generated,
process-local headless-runtime manifest. Its Khronos-based fixture and scripted
controller scenarios belong exclusively to tests. See the input acceptance document
for isolation, invocation and limitations; neither fixture target enters normal
runtime builds or game packages.

On each successful normal application frame begin, after the frame lock's repeat
submissions and final `xrWaitFrame`, synchronize once and locate grip/aim poses at
the head sample's `g_predicted` time relative to its selected `g_localSpace`
(which may actually be STAGE). Sample even when `shouldRender` is false, provided
the session is focused. Repeated compositor submissions do not poll actions.

STOPPING and unsuccessful/absent frame starts invalidate values. EXITING or
LOSS_PENDING releases action spaces. The existing runtime does not reconstruct
a lost graphics session; recovery beyond its existing behavior is outside this
milestone. A new-session caller must release input spaces before destroying its
session, then initialize input with the replacement session. Release the input
instance resources before destroying the parent instance. The existing no-HMD
instance-rebuild path cannot own input resources because it has no system/session;
it deliberately does not touch Present-owned input state. STOPPING/READY of the same session
does not reattach its action set. Do not release/reinitialize a still-live attached
session as an input retry mechanism.

## Logging and performance

Input errors are deduplicated by operation and result, with recovery allowing a
later recurrence to be logged. Initialization and profile changes also emit events.
The Present-thread producer copies a fixed-size record into a 256-entry SPSC
queue; a full queue drops the new record and increments an overlay-visible counter.
Only the writer performs file I/O, to `akvr_captures/akvr_input.txt` beside the game
executable. Records use process uptime in milliseconds and numeric XrResult.
There are no per-frame pose logs. Logger startup failure leaves input operational.

Optional capture/replay and the native desktop viewer are documented in
[INPUT_LAB.md](INPUT_LAB.md). Per-frame binary capture defaults off and shares this
writer through its own bounded queue; it is separate from the default event log.

The writer polls every 100 ms. Startup explicitly pins the payload DLL for process
lifetime so the worker cannot execute unloaded code. Hot unloading is unsupported;
there is no DllMain join or drain, and final queued messages may be lost at process
exit. Existing logs are untouched. The queue requires exactly one producer: do not
call the new event API from engine callbacks or additional worker threads.

Input uses fixed arrays, cached paths/actions, cached performance-counter frequency
and no heap allocation in sampling. Its timer measures input CPU elapsed time,
including OpenXR calls, separately from the existing `xrWaitFrame` pacing timer.
It makes no game-space matrix conversions and adds no second XR instance/session,
polling thread, render target, memory hook or exported DLL ABI.

## Build and dependencies

Run from this repository with VS 2026 x64 build tools and Python available:

```powershell
rtk proxy cmake -S . -B ../builds/current/runtime -G "Visual Studio 18 2026" -A x64 -DAKVR_PROXY=dinput8 -DAKVR_GAME_DIR=
rtk proxy cmake --build ../builds/current/runtime --config Release --target akvr -j 8
rtk proxy cmake -S tests -B ../builds/current/tests -G "Visual Studio 18 2026" -A x64
rtk proxy cmake --build ../builds/current/tests --config Release -j 8
rtk proxy ctest --test-dir ../builds/current/tests -C Release --output-on-failure
```

Runtime configuration generates OpenXR headers. For another runtime build directory,
set the tests' `AKVR_OPENXR_INCLUDE` to its `_deps/openxr/include` absolute path.
To include the existing real-loader fixture test, configure tests with
`-DAKVR_TEST_UAL=<absolute path to official x64 UAL dinput8.dll>`; it copies that
file into the isolated test directory and never runs the actual game or BmSDK.
The main runtime build has no deployment destination. Do not use the standalone
test's input proxy as a game DLL. Preserve the existing UAL/chained-payload layout
when eventually deploying; see `../MOD_COMPATIBILITY.md`.

Observed 2026-11-09: C++17, dynamic CRT, MSVC 19.51.36257.0, Windows SDK
10.0.26100.0, generated OpenXR 1.1.65. Reference revisions (not a network update):

- Runtime base: `c06fa4a6a0dfc6e6960f9add04226ef5f5a24e82`, with pre-existing local changes.
- OpenXR-SDK-Source: `a9f14c416e383d05c142f5a2539a91fe3931b52a`.
- MinHook: `8af6b4acae5a9388fd742b56fa79ece89d96f823`.
- Dear ImGui: `c9a52f48e9e88b3fc920aae271e20290431b5357`.
- OpenVR: `0924064316de3effbcd1acf1e309182a2deb1c05`.
- BmSDK-AK integration source: `55670fcea2a60bdf0249dabc59c1333d7b8e6234`.

The four reference repositories were clean when inspected. Native DLSS packaging
and licensing remain governed by the existing native build and notices.

## Roadmap and gate

Foundation and controller observation are implemented and offline-tested; headset
verification is pending. Later milestones are documentation only, in this order:
directional locomotion, roomscale/collider adjustment, arm IK, finger poses,
diegetic HUD, physical gadgets, then motion combat. Implement one at a time, and
do not start the next gameplay feature until the current acceptance gate passes.
See [INPUT_BASELINE.md](INPUT_BASELINE.md) for the first gate.

2026-11-10: the user confirmed live input/touch and reported tracking/recovery
checks passing, then authorized [gameplay mapping](GAMEPLAY_MAPPING.md). This new
default-off increment awaits its own game acceptance before further mechanics.
