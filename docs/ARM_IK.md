# Arm IK bring-up: solver, tracking bridge and read-only rig inventory

Implemented/offline-tested; live rig and native control attachment **pending**.
This starts Phase 2 only. No finger animation, haptics, gadgets or combat.

## Current executable behavior

Under **Arm IK foundation (read-only)**, enable **Inventory arm rig and preview
IK solve**. Defaults off (`armik_preview=0`). Present reuses the existing sampled
grip poses and head location; it adds no OpenXR calls or action synchronization.
Game-thread ArmIkProbe inventories the possessed walking player's mesh and
computes solver previews at at most 20 Hz. No bones or skeletal controls change.
This is deliberately not presented as working controller-driven rendered arms.

`src/ik/two_bone.h` preserves upper/lower segment lengths, clamps targets to the
reachable interval, handles folded/collinear chains, uses a supplied elbow pole
and returns shoulder/elbow world-space direction deltas plus normalized absolute
hand orientation. These are independent world deltas, not parent-local bone
rotations; an adapter must convert correctly. Do not compose the elbow delta
on top of the shoulder delta. Animation/twist distribution remains unimplemented.

`src/ik/arm_input.h/.cpp` publishes fixed-size hand targets through an atomic
snapshot. Targets are **head-relative vectors expressed on game axes**, scaled
by the existing units-per-metre value. OpenXR +X maps to game right, +Y to up,
-Z to forward; reference and base yaw reuse the camera convention. Orientation
converts the handedness using the axial quaternion vector rule det(B)*B*v.
This is frame conversion, not calibrated controller-to-wrist alignment. Each
hand independently requires active valid/tracked grip position and orientation,
ready/focused input and tracked head. Gates and samples older than 100 ms clear
query results. Disable returns inactive immediately. No heap/I/O/wait in native
steady state. The helper is idle except for an enable query while disabled.

Preview goals use anatomical head position plus this head-relative vector.
Rendered camera/head-centre matching, eye separation removal, roomscale lean,
controller-to-wrist offsets, arm-length calibration and an elbow pole tied to
body heading must be finalized before applying any result. The current pole is
only a fixed world-space preview hint, not an accepted elbow behavior.

## Live inventory and evidence

ArmIkProbe.cs accesses the local pawn/mesh through the installed SDK, logs
relevant bone names/parents, maps upper arm/forearm/hand candidates, rejects
twist/roll aliases, then verifies forearm/hand ancestry. It inventories actual
`mesh.SkelControlInstances`, control paths/Outer, MainBone, strength, tick tag
and initialization errors, plus runtime tree/template identity. Inventory is
once per mesh (initial unreadiness retries are limited to once per second).
These observations go to existing BmSDK.log, never the render thread. Candidate
name matches remain provisional until the live inventory is reviewed.

Source evidence is the installed-compatible `../BmSDK-AK/src/BmSDK` SDK:

- Generated/Engine/SkeletalMeshComponent.g.cs: Animations, SpaceBases,
  GetBoneName, GetParentBone, BoneIsChildOf, GetBoneLocation, SkelControlInstances,
  SkelControlTickArray and InitSkelControls.
- Generated/Engine/AnimTree.g.cs: SkelControlLists, BoneName and ControlHead.
- Generated/Engine/SkelControlLimb.g.cs and SkelControlSingleBone.g.cs: native
  limb effector/pole controls and separate wrist rotation properties.
- Generated/Engine/RSkeletalMeshComponent_Export.g.cs: per-instance bone caches.
- Classes/Core/TArray.cs and Framework/MarshalUtil.cs: array headers/wrappers
  and engine allocator ownership.

No direct function addresses or bone offsets are added. Executable identity is
guarded by the existing deployment tool (SHA256 2684b84dec2c31e5a00bff070b00ae41d4fed4fc4bade51e0d5bc64bfe1b83db).

## Required binding boundary

Native limb controls are available, but source signatures do not prove how
Arkham registers a new runtime chain or rebuilds its affected-bone/tick caches.
Do not modify AnimTreeTemplate or SkeletalMesh asset controls, fabricate
FSkelControlInstance caches, force a second skeleton evaluation or write
SpaceBases after animation. First inspect the live player's private tree and
existing controls, then prove control ownership and evaluation order. An
attachment candidate needs guarded enable/disable, restoration and readback.

SDK TArray getters allocate managed wrappers; the probe reads array wrappers
only during inventory. GetBoneNames(out TArray) returns an ephemeral header in
the current generated wrapper, so the probe uses the stable component-owned
SpaceBases header for count and GetBoneName for value names. Do not retain
nested array wrappers obtained from copied explicit-layout structs. Never assign
and dispose a temporary array into an engine field: its header shares storage.

## Helper ABI and checks

Private API version 1: `akvr_arm_ik_active`, `akvr_arm_ik_rig_report(mask)` and
`akvr_arm_ik_evaluate(side, RigSample*, Evaluation*)`. RigSample is five Vec3s
(60 bytes); Evaluation is three Vec3s, quaternion and clamped uint32 (56 bytes),
pack 4. Native static asserts and managed size checks guard the layout. Evaluate
returns 1 on a valid solve, 0 otherwise and clears output. It has no apply method.

Release x64 checks: 21 native tests plus actual existing movement helper tests,
real-loader simulated OpenXR, trace replay and viewer. Pure solver test counts
100,000 solves with zero new/new[] allocations; bridge test counts 10,000
publication/evaluation iterations with zero C++ heap allocations. These are
module/offline observations, not game CPU/GPU timing or headset acceptance.

Deploy using tools/deploy_roomscale.ps1 with game closed. It compiles all helper
sources against the installed BmSDK, backs up and installs the DLL plus matching
scripts, and verifies protected loader/stereo/settings/mod hashes. Backups list
each target and whether it previously existed. ArmIkProbe.cs is the only new
installed script for this increment. Existing settings are preserved.

Next live check: load first-person on-foot gameplay, enable the read-only panel,
close the menu and move both controllers for several seconds. Then reopen and
report rig mask/solve counts, or leave the game running so BmSDK.log can be read.
A mask of 3 means both candidate chains passed ancestry checks; it does not
mean animated IK is attached. Review that evidence before arm bone changes.
