# Roomscale body follow - first experimental implementation

Implemented and offline-tested; **headset acceptance pending**. Quest Touch /
Virtual Desktop / VDXR is the acceptance target. Starts disabled. The user chose
a 25 cm horizontal lean zone; the slider supports 0 cm for immediate follow.
No hand-oriented locomotion, IK or other gameplay feature is included.

## Ownership and contract

`src/input/roomscale_solver.h` contains the allocation-free solver. Present
publishes raw tracked OpenXR position, tracking epoch, sample uptime and the
existing camera's room-to-world basis through `AtomicSnapshot<Sample>`.
The BmSDK helper calls prepare/Move/complete sequentially from `OnTick` on the
engine thread. Exactly one helper instance may drive the native solver.
`OnDraw` and Present never move actors. No new game-memory offsets are added.

The solver anchors at the first eligible head sample and requests only excess
motion outside the lean radius, capped at 1.5 m/s and 2 cm per game tick.
The helper calls the installed public `Actor.Move` wrapper, then reads actual
actor translation. Complete consumes only the accepted displacement, including
partial or zero movement. Camera lean subtracts accumulated consumed room-space
translation; the existing FP camera callback subtracts any newer accepted move
since the Present camera publication to avoid applying movement twice.

Native helpers use C calling convention, API version 2:

- `akvr_roomscale_prepare(actor, allowed, x,y,z, &dx,&dy)` returns a request token
  or zero. Permission 0 rebases normally; -1 disables after helper failure.
- `akvr_roomscale_complete(token, actor, x,y,z)` returns 1 on acceptance, 2 for
  an old tracking epoch after recenter, or 0 on a fault and disables movement.
- `akvr_roomscale_api_version()` is used to locate the already-loaded AKVR DLL.
- `akvr_roomscale_helper_report(gate,physics)` publishes the game's exact gate
  without formatting or I/O on the render thread. The overlay displays the game
  gate, tracking gate, solver state and measured lean. The C# helper logs gate
  transitions at most once per second to the existing BmSDK log.

These exports are private to the shipped C# helper, separate from controller
observation. Handles/delegates are cached. Native steady-state operations use
fixed-size atomic mailboxes, no heap allocations, file I/O or waits. BmSDK's
public Move wrapper performs its own UFunction lookup; live cost is unmeasured.

Movement requires focused tracked position, fresh first-person identification,
level horizon, a walking live RPawnPlayer with collision enabled, no cinematic
or special move, and no moving base. Tracking samples older than 250 ms are
rejected. Tracking jumps, pawn replacement, teleports and state transitions
rebase without catch-up. Recenter starts a new epoch. Disabling retains consumed
camera compensation until recenter to avoid a camera jump. Collider size and
collision flags are never written. No vertical roomscale move is requested.

## Evidence and limits

Inspected executable: BatmanAK.exe, 54,632,960 bytes, SHA256
`2684b84dec2c31e5a00bff070b00ae41d4fed4fc4bade51e0d5bc64bfe1b83db`.
Source evidence: `../BmSDK-AK/src/BmSDK/Classes/Engine/Actor.cs` exposes Move and the
installed BmSDK assembly compiles the helper; FrameworkInternal/ScriptManager.cs
loads `.cs` recursively from BmGame/Scripts. REA/Ghidra found the native
`AActorexecMoveSmooth` registration string at VA 0x1423e8d28. That string alone
does **not** establish Actor.Move's wall response. Native sweep/overlap behavior,
animation interactions and game-thread callback timing remain live acceptance
items; no direct engine function address is called by this feature.

## Build, deploy and rollback

Run `powershell -File tools/validate_input.ps1` for isolated Release x64 builds,
17 standalone checks, real-loader simulated OpenXR, trace replay and viewer.
Run `powershell -File tools/deploy_roomscale.ps1` with the game closed. It also
compiles the helper against the installed SDK before copying only the AKVR
payload and BmGame/Scripts/AKVRRoomscale/RoomscaleScript.cs. It verifies executable
identity, backs up both targets and hashes protected loader/stereo/scripts/mods
and settings. It leaves roomscale disabled on first install.

Rollback with the game closed: restore dinput8Hooked.dll from the printed
installation-backups/roomscale-* directory; restore the old RoomscaleScript.cs
if `Existed` in deployment.json is true, otherwise remove only that script.
Do not leave `.cs` backups under BmGame/Scripts: BmSDK compiles them recursively.

## Headset acceptance

1. Load a quiet on-foot location in first person, with level horizon. Recenter
   standing comfortably. Open **Roomscale body follow (experimental)** and check
   **Helper active**, then enable **Move body after physical steps**. Keep 25 cm.
2. Lean below the threshold: body steps should stay unchanged. Take a small
   physical step beyond it: body steps should increase without a camera pop.
   Check forward, backward and both sides, then repeat after a right-stick turn.
3. Approach a wall slowly: Batman's collider must stop without penetrating or
   repeated camera jumps. Physical head lean can still pass geometry; head
   collision/fade is not implemented. Disable if body motion behaves incorrectly.
4. Open the dashboard and return, recenter, and disable/re-enable roomscale.
   Confirm no old movement is replayed. Recheck gamepad/stereo/head tracking.
5. Enter/exit Batmobile and check existing pitch behavior. Body follow should
   stop in the vehicle, animations and airborne states. These gates need runtime
   confirmation; an offline test does not prove the game's pawn classifications.

No runtime CPU/GPU performance result is claimed. Record helper errors, camera
stability, collision response and frame timing before enabling by default.

### Follow-up: helper active but zero body steps

The first headset attempt reported a ticking helper, zero body steps and zero
errors. This establishes heartbeat only; the original display did not identify
the blocking gate. Removed an unnecessary RPlayerControllerCombat downcast:
the installed SDK's local-player API returns RPlayerController and the helper
only uses base-class properties. Kept all movement/collision gates. Added an
offline test that drives the actual C# helper with a base controller, checks
movement acknowledgements, menu/cinematic/collision blocking and hot reload.
OnLoad now supports validating a pawn after hot reload without waiting for an
OnEnterGame event that the SDK does not replay. These fixes still need a fresh
headset run; the old run did not identify the actual controller class or gate.

### Confirmed gate: waiting for world entry

The next headset report showed helper active, zero steps/errors, game gate
`waiting for world entry`, physics -1. The helper was returning before inspecting
the pawn because OnEnterGame had not been delivered. Removed the `_inGame` latch;
entry/menu callbacks now only invalidate the controller cache (entry also clears
a helper fault). Every tick validates the current possessed pawn against all the
existing movement gates. Missing local player/viewport during loading is a
temporary gate and retries without requiring a world-entry callback.

The regression test first reproduced gate 1 and zero requests with no entry
callback, then passed after the fix. It also covers recovery from a temporarily
missing player without any lifecycle notification. Headset movement/collision
acceptance is still pending.

The script-only update was backed up and hot-reloaded in the running game.
BmSDK.log confirmed two scripts compiled successfully (113 ms), followed by
`gate=0, physics=1, controller=RPlayerControllerCombat`. This confirms live pawn
eligibility after removing the lifecycle latch; it does not establish movement
or collision acceptance. `tools/update_roomscale_helper.ps1` performs this
script-only update after checking that the installed native payload matches the
local build, compiles against the installed SDK and preserves native binaries.
