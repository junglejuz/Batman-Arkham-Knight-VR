# Body-turn head pivot, isolated from arm IK

The headset test felt better with **Stabilize camera during head turns** disabled.
The current build removes that option and uses the body-relative camera path
from the disabled setting. Body rotation still uses bounded yaw integration.

The generated BmSDK exposes `RPawnCharacter.StartAbsoluteTransitionRotationOnly`
and the read-only `RAnimNode_Pose.GetTransitionAnimFromCurrent` lookup. The
standing Batman stance and a compatible turn clip still need live verification.
The previous `FaceInDirection` probe observed yaw changes without a transition
clip in its sampled frames.

## Prior experimental build

Implemented/offline-tested; headset acceptance pending. The user reported lateral
sliding while turning and requested preservation of the parallel IK progress.

## Evidence and intended correction

The accepted camera alignment uses a body-relative forward offset (installed
value 25 cm), plus the planar head-bone offset. Body yaw rotates around the pawn
root. With a fixed root, the camera therefore traces an arc: a 25 cm offset alone
travels about 35 cm across a 90 degree turn. This is a source/math explanation
for apparent sideways drift, not proof that every reported slide has this cause.

The engine camera callback now publishes its planar eye-to-mesh-origin offset,
converted to body-local coordinates, with actor identity and uptime. On a body
turn, the helper requests the root correction:

`deltaRootXY = R(oldYaw)*localEyeOffset - R(newYaw)*localEyeOffset`

For an unchanged local head pose and fully accepted movement, the corrected eye
position stays fixed in world XY. The pawn root necessarily travels around that
head pivot; this is rotation about the viewpoint rather than a fixed foot/root
pivot. It does not add foot-step animations or solve animation-driven head motion.
Mesh-origin offsets relative to the actor and native bone update timing remain
live verification items; the cached local offset is a bounded approximation.

Corrections require a matching actor, enabled body following/pivot and a fresh
(<=100 ms) camera observation. The pure geometry limits requested root movement
to 2 cm per tick by limiting that tick's yaw amount. Existing continuous yaw motor
speed/acceleration remain. After SetYawRadians, correction is recomputed for the
actual read-back angle and applied through public Pawn.Move on the engine tick.
No SetLocation, collision-flag write, capsule resize or render-thread movement.

Collision response is measured, including deflected as well as partial movement.
The helper never substitutes requested movement for actual movement. A wall may
prevent exact viewpoint preservation; there is no collision bypass or forced
camera teleport to hide that residual. Unexpected nonfinite/oversized/vertical
movement disables pivot correction. Root corrections and roomscale consumption
remain separate: the roomscale solver only consumes its own accepted requests.

**Turn around head position (experimental)** toggles correction for A/B testing
under the existing body-follow panel. It defaults on and saves as `bodypivot`.
The body-follow switch still controls whether any body yaw is driven. Counters
show accepted pivot moves and collision-limited corrections. No extra XR calls.

## Isolation and verification

Build uses `build-body-pivot`, with automatic deployment disabled, and tests use
`build-body-pivot-tests`. The original controller/IK build directories are not
overwritten. Source/IK manifests and pre-change body files are under
`build-body-pivot/source-guard`. All src/ik files, ArmIkProbe.cs, IK tests and its
documentation are hash-checked unchanged. The complete native build includes the
current IK module and must retain its exports. No arm implementation is removed,
replaced or claimed headset-verified by this body change.

Checks include 21 native tests (IK math/bridge included), C# helper tests against
the fake SDK, and real-loader simulated OpenXR. New assertions cover left/right
and wraparound turns, head-position invariance across repeated turns, 2 cm bounds,
foreign/stale/disabled camera observations, swept helper movement and actual
partial-collision accounting. These checks do not establish headset appearance.

`tools/deploy_body_pivot.ps1` installs only the isolated combined native DLL and
the two body helper sources. It verifies source manifests and executable identity,
compiles helpers against the installed BmSDK, requires the installed IK helper to
match the protected source, and preserves IK scripts, loader/stereo/settings/mods
by hash. Any concurrent source difference blocks deployment rather than overwriting
the other fork's progress. DLL + body sources are backed up with a JSON manifest;
restore those three saved files with the game closed to roll back this change.

## Combined headset check

1. In a quiet standing on-foot location, enable body follow and head pivot. Turn
   the HMD both ways without stepping, then hold/reverse the right stick. Judge
   whether the body pivots under the viewpoint instead of sliding sideways.
2. Repeat with head pivot off for a direct A/B. Check near a wall slowly and
   inspect collision-limited counts; do not assume fixed-head behavior at walls.
3. Recheck physical roomscale steps, diagonal walking, recenter and body toggle.
4. Run the current IK milestone's own test without changing its settings. Its
   rig mappings/solver counts should still function. Existing IK limitations
   remain as documented by that workstream.
5. Recheck Batmobile entry/exit and pitch; all existing walking/FP/native-owner
   gates remain in front of body yaw and pivot movement.
