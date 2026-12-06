# HMD and right-stick body heading

## Current revision: HMD free-look range

HMD yaw within 35 degrees of the pawn's facing leaves the body planted. Beyond
the range, the body motor targets only the excess angle. For example, a held
45-degree glance requests about 10 degrees of body yaw. Returning inside the
range clears residual motor velocity. Horizontal right-stick input follows the
game's base yaw without the HMD threshold. The angle is a starting value for
headset testing. The existing motor and camera anchor are used.

## Earlier revision: continuous body motor (no angular activation zone)

The user reported the facing-animation approach still felt like snap turning.
The previous 15 degree acquisition zone is removed. Eligible horizontal heading
changes now drive a continuous body motor, including 1 degree changes. It uses
the verified RPawnCharacter.SetYawRadians setter with critically damped angular
control (rate 12/s), velocity capped at 180 degrees/s and acceleration capped at
720 degrees/s squared. The angle is taken around the shortest arc. Neither HMD
tracking nor the existing analog right-stick mapping is filtered or remapped.
The accepted body-relative camera alignment is preserved.

The FaceInDirection path is no longer used. The body motor does not create or
reset any FaceAt target; it yields to existing native facing, desired rotations,
rotation locks and automatic transitions. Velocity resets on those gates,
tracking/session loss, helper disable or pawn replacement. There are no sticky
helper-owned animation requests to clean up. Immediate readback verifies each
reported change. This prioritizes continuous heading; it is **not** a claim that
native stepping animations now work. Footwork remains an independent unresolved
acceptance issue in the tested stance.

Body API version 2 is retained. Its query returns the full HMD-plus-base heading
for both moving and numerically aligned states; the helper's motor executes in
either state. UI wording now reports continuous motor and verified updates.
Tests exercise small-angle response, smooth reversal, angle wrapping, speed and
acceleration bounds, ignored/gated updates, native ownership and disable. Headset
acceptance of continuity remains pending after this change.

The following revisions are historical records, superseded where noted above.

## Earlier revision: native facing requests and body-relative camera

The user confirmed direct yaw rotation works but looks rigid and detached,
especially at extreme head angles. That version is superseded. The implementation
now calls **RPawnCharacter.FaceInDirection** and lets the pose system choose how
to turn. It never calls SetYawRadians, Actor.SetRotation or a forced mesh transform.
It sends full horizontal world heading (HMD plus existing camera base/right stick)
outside a 15 degree free-look zone. Native
animation thresholds, duration, foot synchronization and assets are unchanged.

Latest smoothing revision: the user accepted the body alignment but reported
jumpy turns. Captured records showed actor/mesh changes with `transition=False`,
`clip=none`, `animOff=False` in all 32 bounded snapshots. Those samples establish
no observed turn clip, not that every possible clip/stance is unavailable.
The helper previously stopped at 15 degrees and restarted on crossing that same
boundary, with 5 degree target steps. It now retains its facing request until
within 3 degrees for 150 ms, and filters only the requested facing direction
(exponential rate 10/s, maximum 180 degrees/s). The HMD pose and corrected camera
anchor are unchanged. An already playing automatic transition is not retargeted.
This removes explicit request chatter and quantized target changes; smoother
headset appearance and native footwork remain separate acceptance items.

`BodyFacingPolicy.cs` is compiled and deployed beside RoomscaleScript.cs. Full
deployment backs up both scripts and the DLL. The script-only updater rejects a
missing or mismatched policy file, requiring full closed-game deployment instead
of activating incompatible sources. Tests cover bounded monotonic target motion,
angle wrapping, invalid tick gaps, outer-threshold retention and preserving an
active native animation's target.

Source evidence: RPawnCharacter exposes FaceInDirection, StopFaceAt and its Anim
node; RAnimNode_Pose.PosePlayer.FaceAtRequest.Target carries the request;
RAnimUtil_PosePlayer has TI_FaceAt turn instigators; RPoseConfig.FTurnConfig exposes
FaceAtTurnThreshold and automatic-turn duration. This supports the integration
choice. It does not prove every stance has usable turn animations. REA's MCP
connection was unavailable (transport closed); this revision relies on inspected
SDK source and explicit runtime observations, not a claimed native decompilation.

Ownership is guarded by the complete semantic target: Active, EnableActor, actor
pointer, bone name, position, coordinate space and description. Existing active
native FaceAt requests and rotation locks win. StopFaceAt is used only if the
current target still matches the helper's snapshot. Explicit-layout generated
FAnimTarget record equality is not used because it may not compare its properties.
An automatic transition already playing may finish after entering the free-look
zone; menus/focus/state exit stop only the helper's still-owned facing request.

Private body API is now version **2**. Query returns 0 for stop/gate, 1 for a full
facing target and 2 for eligible free look (allows an owned native animation to
finish). `akvr_body_follow_observe(actor,yawDegrees,transition,animationsOff)`
publishes actual actor yaw on the engine thread. The camera accepts it only for
the same actor, while enabled, finite and no older than 100 ms. The overlay counts
retained FaceAt requests and shows native automatic-transition activity and the
read-only ForceAnimatedAutomaticTransitionsOff flag. Those counts do not prove
animated feet; the bounded trace records actual transition clip/progress.

Two camera issues were identified: installed fp_forward_cm=25 was applied along
native camera yaw while the pawn faced elsewhere, and the head-to-root offset
was smoothed for 80 ms in world XY. With a valid matching body observation, the
forward offset now follows actual body yaw and XY offsets stay attached without
that smoothing lag. Vertical filtering and the original disabled/stale/other-pawn
fallback are preserved. This fixes body-relative consistency, not a proven
headset-world pivot: a forward camera offset can still orbit during rotation.
Collision-aware root compensation may be needed if the new test still pulls
the viewpoint. No untested root translation or collision bypass was added.

Release/offline validation: 19 native checks plus actual C# helper tests and the
existing real-loader OpenXR simulation. Tests cover complete target ownership,
native takeover, avoiding repeated target restarts, no forced yaw, body-local
camera offset invariance, retained vertical filtering, matching/fresh actor
observations, tracking/focus gates and roomscale regression. Native animation
selection, camera comfort, wall response and vehicle behavior await headset
acceptance of this revision. Disable rotation if the native turn is unavailable;
there is no fallback to rigid forced rotation.

The remaining sections record the earlier iterations and their evidence.

## Earlier implementation record

Implemented and offline-tested, **headset acceptance pending**. This is the
single next feature after the user confirmed roomscale translation works.
Roomscale wall/camera and vehicle regressions still require acceptance; that
confirmation did not establish every collision or transition case.

Enable **Body faces HMD + stick heading (experimental)** under **Roomscale body
follow (experimental)**. It defaults off and saves as `bodyfollow=0/1`. Translation
and rotation have separate toggles; the existing 25 cm lean setting is unchanged.

## Intended behavior

Body yaw follows horizontal HMD heading composed with the existing native camera
base yaw, which already includes the right stick. No extra stick input is injected
and no HMD yaw is added to controller/camera rotation. Small glances have a 15
degree free-look zone. Outside it, the requested body angle approaches the nearest
edge with an exponential response (rate 12/s), capped at 240 degrees/s. Pitch and
roll are preserved. This aims for smooth body catch-up without filtering head
tracking. The resulting camera behavior depends on the game's native response
and must be checked in headset; no native-feeling animation result is claimed.

## Ownership and evidence

`src/input/body_follow.h/.cpp` is a separate fixed-size publication/query module.
Present reuses the existing head location and camera reference/base yaw, with no
additional OpenXR call. The engine-tick helper queries a bounded yaw request and
calls the installed SDK's Arkham-specific `RPawnCharacter.SetYawRadians`, not
Actor.SetRotation or a mesh transform. Its signature is in
`../BmSDK-AK/src/BmSDK/Generated/BmGame/RPawnCharacter.g.cs`. `Classes/Core/Rotator.cs`
exposes degrees; the private native boundary explicitly converts to/from 65536
rotator units per revolution. No new offsets or direct engine call addresses.

Live log readback now establishes that the character setter changes both actor
and mesh world yaw. Native turn animation quality and whether pawn rotation
pulls the camera still require headset acceptance.

The helper yields to locked desired rotation and active native desired targets.
It sets no persistent desired-rotation flags, so disabling stops yaw commands
without restoring an old body angle. The same walking/on-foot/first-person/focus gates as roomscale apply.
Samples older than 100 ms, tracking loss and near-vertical head direction stop
requests. Actor replacement or long tick gaps rebase without catch-up. Body
helper faults disable this toggle independently of roomscale translation.

Private body helper API version 1 exports:

- `akvr_body_follow_query(actor, allowed, actualYawRUU, &targetYawRUU, &dt)`:
  1 requests a character yaw update, 0 stops updates.
- `akvr_body_follow_report(result)`: 1 measured actor change matching the target
  within 0.2 degrees, 0 no verified change, 2 native ownership, negative helper
  fault. These immediate readbacks do not establish visual quality or retention
  after the next game tick.
- `akvr_body_follow_api_version()`: resolved once alongside the existing helper.

The native path uses atomic fixed-size snapshots and performs no per-frame heap
allocation, I/O or waits. SDK wrapper and animation cost remain unmeasured live.

## Verification and deployment

`tools/validate_input.ps1` builds Release x64 without auto-deployment, runs 18
native tests, the actual C# helper against fake game/native boundaries, real-loader
simulated OpenXR, trace replay and viewer checks. Body tests cover free-look,
wraparound, bounded smooth response, HMD-plus-stick composition, focus/stale
samples, native locks/targets, radians conversion and ignored yaw writes that
must not count as successful movement.

`tools/deploy_roomscale.ps1` installs both the DLL and matching helper with the
game closed, backs up targets, and verifies protected loader/stereo/settings/mod
hashes. Use its printed backup to restore both targets if needed. Build success
and fake engine responses do not establish runtime animation or headset behavior.

Headset test, in a quiet on-foot area:

1. Enable the rotation toggle, close the menu and glance left/right. Turn farther
   to see whether shoulders/feet follow smoothly. Look down to inspect the body.
2. Turn with the right stick with your head centered, then combine stick and
   physical turning. Check for doubled turn, camera drift, head-position pulling,
   body snapping, foot sliding or rotation that stops immediately.
3. Walk forward/strafe and take physical roomscale steps. Recenter, open/close
   the dashboard and disable/re-enable the toggle. Verify no accumulated turn.
4. Check native special moves and Batmobile entry/exit/pitch. These should yield
   to the game; report any conflict and disable the rotation toggle.

If the body does not turn, report **Body yaw** state and accepted-request count.
Do not force actor rotation to bypass native ownership without identifying what
owns the target. Keep this increment separate from arm IK or other features.

## Failed generic target and live correction

The first headset report had 853 accepted requests but no visible turn. A bounded
trace (at most 32 records per helper load, at most two per second, game thread
only) showed actor and mesh world yaw fixed at 89.96 degrees while requested
targets and controller yaw changed. The generic Engine.Pawn.SetDesiredRotation
return value therefore did not establish movement. Replaced it with the
Arkham character-facing setter while preserving the native smoothing, state
gates and refusal to overwrite native desired targets. No forced mesh transform.

The actual C# helper regression test passes against the fake boundary, including
an intentionally ignored setter that must report failure. Compilation against
the installed BmSDK passed with zero warnings/errors. A backed-up script-only
hot reload compiled successfully (151 ms). Subsequent live records showed actor
yaw 41.48 / 23.38 / -8.20 degrees and mesh yaw 42.04 / 25.71 / -7.90 degrees,
with target-matching actor readbacks. This proves the previously fixed actor/mesh
now change; camera stability, foot animation and headset feel remain pending.

The loaded DLL's existing UI still says "uses native desired rotation" because
this correction replaced only the helper script without restarting the game.
The current helper uses SetYawRadians; the accepted-request counter now counts
measured actor changes rather than API acknowledgements. UI copy should be
updated in the next closed-game native deployment.
