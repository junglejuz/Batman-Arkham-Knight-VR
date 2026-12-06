# First live arm-rig inventory - 2026-11-10

User completed the read-only run and moved body/HMD rotation work to a separate
fork. This review changes no body/camera/controller code and deploys nothing.
Only one Git worktree is registered in this checkout; a chat fork should not be
assumed to provide file isolation. Keep further edits scoped to IK and coordinate
any shared runtime build/deployment before replacing the game DLL.

## Observed in BmSDK.log

- Player mesh: `BatEntry.TheWorld:PersistentLevel:RPawnPlayerBm_0:SkeletalMeshComponent_664`.
- Skeleton has **473 bones**.
- Head: 7 `Bip01_Head`, parent `Bip01_Neck`.
- Left chain: 103 clavicle -> 104 upper arm -> 105 forearm -> 106 hand.
- Right chain: 160 clavicle -> 161 upper arm -> 162 forearm -> 163 hand.
- Exact arm names: `Bip01_L_UpperArm`, `Bip01_L_Forearm`, `Bip01_L_Hand`,
  and corresponding `Bip01_R_*`. Both chains passed native ancestry checks;
  these correspond to rig mask 3 in the probe.
- Runtime tree: `Transient.AnimTree_303`, Outer `Transient`.
- Template: `AnimTree_Generic.PlayerCharacter`, distinct from the runtime tree.
- Mesh skeletal controls enabled; **567 instances and 567 tick-array entries**.
- Existing `SkelControl_CCD_IK_0`, Outer `Transient.AnimTree_303`, MainBone **106**.
- Existing `SkelControl_CCD_IK_1`, same Outer, MainBone **163**.
- Both CCD controls had strength **0**, tick tag **0**, empty initialization-error
  text at the inventory sample. This is one snapshot, not proof of tick order
  or absence of later/native ownership.
- No ArmIkProbe exception/stopped records were found in this retained run.

The logger caps control details at **128 of 567** instances. The two wrist CCD
controls are included; it is not a complete inventory of all remaining controls.
Solver successes, clamp counters and actual grip target values were shown only
in the overlay, not retained in this log. They cannot be reconstructed from the
bone mapping lines. No controller-driven rendered arm acceptance is claimed.

## Implication and next verification

The follow-up probe matches CCD instances to each verified wrist bone across the
full instance list, up to 2,048 entries. It reports tick-list registration,
runtime and template name lookup, effector space and chain settings, and the
flags that govern strength and ticking. For each uniquely matched wrist it logs
up to 24 `OnTick` observations at 250 ms intervals, including the mesh and control
tick tags, effector position, strength and current wrist position.
Turning the existing preview off and back on starts a fresh sample on the next
eligible walking tick. The inventory and solver preview only read engine state.

The Nov 11 run logged both CCD controls in world space at tick-list indices 0
and 1. Each matched its runtime tree's named control, with a distinct template
lookup. Both reported zero strength and zero strength target. The first wrist
sample then crashed in BmSDK's `GetBoneQuaternion` on two launches. The probe
kept the position getter used by the solver preview. The corrected live run
captured two full sets of 24 samples per wrist without a new crash. Mesh ticks
advanced, while the control tick, strength and strength target stayed at zero.

The rotation follow-up copies each wrist's indexed `SpaceBases` atom through
the SDK. It checks bounds, stride, quaternion length, translation and scale.
It labels the rotation as component-space and reports the difference between
the reconstructed world position and `GetBoneLocation`. Check this difference
while turning before relying on the component-to-world transform.

BmSDK source dispatches script `OnTick` before the original `RGameInfo:Tick`
script body. The probe samples after the mesh tick tag changes and logs the
mesh tag before and after reading the pose and the CCD control tag. This locates
the observation within the script lifecycle. An idle control's zero tag cannot
establish its native evaluation phase when enabled.

The headset rotation run returned 96 valid samples, with stable mesh tags
during each read and a maximum world-position difference of 0.00025 units.

### Left-wrist activation crash

The F6 experiment set the idle left CCD control's effector and strength
directly. The log reached the activation marker, then Knight crashed before
the first follow-up sample. Two crash dumps recorded a read from address zero
at BatmanAK.exe RVA `0xF48A34`.

Offline inspection matched the captured RIP to the executable, then matched
the reported caller to the CCD class's native evaluation slot:

- The animation evaluator at `0x3044FD` calls the control's virtual slot
  `+0x2C0`. The class registration and constructor identify that slot on
  `SkelControl_CCD_IK` as `0x978430`.
- The CCD evaluator saves a temporary allocator chunk marker on entry and
  calls the allocator cleanup routine at `0x97A60E`. Both dumps have
  `r8=0` at `mov rax, [r8]` in that cleanup. The allocator's current chunk
  became null while the saved chunk was still non-null. The crash is inside
  an active CCD evaluation. The dumps do not establish how the chunk chain
  got out of sync.
- The corresponding `SkelControlLimb` slot points to `0x972F70`. That
  routine has neither the direct scratch-stack access nor the direct
  cleanup call seen in CCD. This makes it a candidate for further
  investigation. Its transitive allocator behavior, mesh ownership and
  native registration still need verification.
- The native `InitSkelControls` wrapper reaches `0x30A0B0`. That routine
  reads the animation tree's control lists, resets the mesh's tick and
  instance arrays, and calls virtual initialization methods as it repopulates
  them. It is a whole-mesh rebuild. The `SetSkelControlActive` and
  `SetSkelControlStrength` wrappers reach strength and blend logic through
  separate paths. Swapping the F6 writes for those setters alone does not
  address the CCD allocator failure.

The installed and workspace scripts were restored to the verified read-only
rotation probe. The failed script, log and latest dump are under
`../installation-backups/left-wrist-f6-crash-20261111-060258307486` relative
to the repository root. The follow-up live scan mapped both arms and found
zero `SkelControlLimb` instances across all 567 registered controls on the
tested player mesh. Keep the CCD control inactive. A new Limb control needs
a private runtime tree and a verified mesh initialization phase for
registration. Avoid a live whole-mesh rebuild from the probe's script tick.

### Native animation-tree registration

Static inspection of the installed Knight executable identified this sequence
for the named `SetAnimTreeTemplate` path. All addresses are image RVAs for
the executable identified in [ARM_IK.md](ARM_IK.md).

1. The script wrapper at `0x961D50` calls `0x961B20`. The native method
   prepares the runtime tree, stores it in `Animations` at component offset
   `0x298`, stores the original `AnimTreeTemplate` at `0x290`, then calls
   `0x960A40`. The separately named `SetAnimations` path also reaches
   `0x960A40` after storing its supplied node.
2. The tree setup routine at `0x960A40` initializes animation nodes. Its
   tree-bearing branch calls `InitSkelControls` from `0x960EB3`, then calls
   a component-owner callback if present. A second call at `0x960F53` is
   for a branch where `Animations` is null.
3. `InitSkelControls` reads the runtime tree's control lists from tree
   offset `0x1A4`, resolves the bone references, and calls control
   initialization and affected-bone virtual methods. It uses the results to
   populate the mesh's tick and instance arrays.

The call at `0x960EB3` is the candidate observation point. Verify that
Batman reaches it on a normal load with a newly assigned runtime tree,
that the tree differs from the template, and that the registered lists
and instance counts agree after the call. The exact caller that installs
Batman's tree and whether any other mesh shares that tree are still open.
Once confirmed, add the left limb to the private runtime tree before the
existing registration call and verify the generated entry at zero strength
before driving it.

The separate `AkvrArmRegistration.asi` observer checks the executable
identity and instruction bytes, then records each native registration
call's mesh, tree, caller, thread, and control counts before and after the
original call. It does not write game state. The existing probe matches
the records to the possessed mesh and writes `AKVR IK registration` to
`BmSDK.log` during inventory. Use the normal VR launch and enter on-foot
play with the existing IK preview enabled. No controller motion is needed.

Expect the tree-bearing caller to report return RVA `0x960EB8` and compare
the registered counts to the live counts. Other-mesh records and dropped
records are reported separately. Zero other-mesh records means the tree
was only observed with the matching mesh in the retained registration
history. It cannot rule out sharing outside that history.

The Nov 11 live run captured Batman's mesh returning from `0x960EB8`.
The runtime tree stayed the same across the call and was distinct from the
template. Both the tick and instance counts grew from zero to 567, matching
the later script inventory. There were zero other-mesh records for that
tree and zero dropped records.

The follow-up registration build binds a game-thread callback before the
normal registration call. It requires the observed caller, empty per-mesh
control lists, the primary Batman mesh, and the expected private runtime
tree and wrist chain. It adds one zero-strength `SkelControlLimb` by linking
it after the existing left-wrist list head. Knight follows `NextControl`
when building its own caches. The callback leaves the existing control
strengths alone and never requests a mesh rebuild.

Desktop launch confirmed the new script compiled and bound the callback.
To verify the registration, load the existing save through the normal menu.
The log should show `inactive left control linked`, then an
`AKVR IK arm limb` entry on bone 106 with one tick entry, zero strength and
zero strength target. Check the native and live counts together.

The flat gameplay check passed. Knight registered 568 controls, one more than
the observer baseline, and the live arrays matched. The added control
appeared once on bone 106 and once in the tick array, with zero strength,
zero target strength and no initialization error text. No other mesh was
recorded with the tree. Active evaluation and controller tracking remain
separate checks.

The active flat check passed. The left wrist moved 7.07 game units, the
sampled target error stayed below 0.001 units, and the first pose after cleanup
returned near its original position at zero strength. The control tick tag
stayed zero during successful evaluation, so the pose is the evidence of
evaluation.

Knight later registered both limbs at zero strength. The shortcut trials
reached the script but did not start because their startup check combined
missing tracking and grip-to-wrist distance. The simultaneous driver reads
fresh left and right grip positions before any arm solve.

Relaunch in VR and enter first-person on foot. In the F8 overlay, enable
**Motion controller arm IK → Track both arms**, then close the
overlay. Hold your hands in a comfortable resting pose when starting. Each
hand calibrates its position against the animated wrist when tracking first
becomes valid. The solver drives both upper-arm and forearm chains toward
the controller positions, within the measured reach of each arm.

The switch starts off each launch. Each side releases independently when its
tracking becomes invalid. Recenter invalidates the previous pose, and the
driver recalibrates on the next valid sample. Menu, pawn and camera transitions
release the controls on the next eligible script tick. The log reports each
arm's activation, wrist error, and release at zero strength.

The first simultaneous headset run confirmed visible arm motion, mainly
forward and back. Both wrists reached their computed targets: 226 left and
261 right samples, with maximum target error below 0.001 game units. That
error measures the solver against the mod's target, rather than alignment
with the physical controller. The run logged 37 left and 54 right releases
under the combined reference, pose or control guard, plus one left tracking
loss. The current log does not distinguish which combined condition fired.
The controller bridge currently sends position only. The elbow pole is
calibrated from the initial pose and moves with the body. The next alignment
check needs the grip orientation, a calibrated grip-to-wrist transform, and
separate guard reasons before evaluating elbow pivot or forearm twist.

The orientation build exports the full grip pose in the game's camera basis
and calibrates the grip-to-wrist rotation separately per hand. Knight's
`SkelControlLimb` evaluator at `0x972F70` emits three 32-byte component-space
atoms. The observer adjusts the forearm roll and wrist rotation in that output
after the original evaluator, only for the registered mod-owned control and
mesh at the verified call site. Upper-arm and elbow positioning still comes
from the native solver. The elbow pole follows body orientation and takes a
bounded contribution from grip rotation.

Test in VR by rolling both controllers in place, then reaching forward,
sideways and up. The log includes the orientation hook status, angular
error, requested and permitted reach, and individual release causes.
Clavicles, finger curls and any dedicated twist bones continue to use
Knight's animation.

The orientation headset run confirmed wrist rotation. The logs contained
180 samples per arm. The old reach cap was about 57 units and was exceeded
in 38 left and 60 right samples. Wrist rotation error against the computed
orientation was at most 0.04 degrees. Physical controller alignment was
still visibly off.

The alignment build uses the fresh rendered first-person camera center
with native stereo and applies the existing world scale at a 1:1 movement
gain. It estimates the wrist five game units back from the tracked grip
point, rotating that offset with the controller. When a centered camera
is unavailable, including alternating-eye modes, it uses head-bone-relative
movement at the same gain. Native limb stretch is limited to 12 percent.
The log records the origin used and how much requested reach was clipped.
The wrist offset, actual headset alignment, and visible stretch still need
live checks.

### Player arm calibration

In VR, open **F8 → Motion controller arm IK → Calibrate arms**. Look ahead
and extend both arms sideways, palms down and thumbs forward. Release both
triggers, then hold them until **Arm profile active** appears. One stable
capture saves both spans and grip orientations. A rejected capture keeps
the prior profile. Earlier profiles continue to load.

The driver uses the saved grip orientation and wrist offset with Knight's
stock segment lengths. Near full reach, a separate native clavicle control
can rotate each shoulder forward by up to 28 degrees. The limb solver then
uses that shoulder position and keeps the forearm and wrist in the same
chain. The log reports clavicle registration, commanded yaw and remaining
reach shortfall. If clavicle registration is unavailable, the wrist target
is clamped to stock arm reach.

Enable **Track both arms** and check the cuffs while reaching forward and
sideways. Verify that the sleeves retain their width, the cuffs stay joined
through wrist rotation, and the shoulders move forward near full reach.

To collect the run, enter first-person on-foot play. Under **Arm IK foundation
(read-only)**, turn **Inventory arm rig and preview IK solve** off, close the
overlay for a moment, then enable it again. Close the overlay and walk and turn
for at least six seconds while moving both controllers. Turn Batman so the
component-to-world transform changes during the sample. Retain the `AKVR IK wrist`
lines from `BmSDK.log`. A matching tick slot and runtime tree owner are local
evidence. They cannot prove that a control is private to the mesh, that it
evaluated between two script ticks, or that its effector drives wrist rotation.

Review those results before applying IK. Establish the native evaluation phase
and the position and rotation paths, then calibrate and test one rendered arm
with an opt-in adapter that restores the original control state on exit.
Test reach, wrist rotation, head/body turns, recenter, tracking loss, disabling,
and leaving on-foot play before enabling the second arm.

For gesture validation after the wrist checks, use **Record diagnostic trace**
from [Input Lab](INPUT_LAB.md). Record separate tuning and validation takes for
left and right punches, counter reaches, and ordinary reaches, turns and fast
repeated swings. Include seated and standing takes and a take with recentering
or tracking loss. Keep a count of intended gestures for each take. Replay the
validation takes with combat disabled and check for one detection per intended
gesture, no detections during ordinary motion, and a clean rearm after a reset.
The existing simulated-runtime replay and the trace reader test pass. The
searched build trees contain simulator and test-fixture traces, and the
installed Knight directory yielded no live captures. There is no labeled
headset recording available for tuning gesture thresholds yet.

An unmodified log and a source hash/selected-line summary were archived locally
under ignored `build-ik-evidence/run-*/` before the next launch can overwrite it.
