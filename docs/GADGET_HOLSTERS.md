# Gadget holsters

Hand-off record for the gadget holster feature: the user's rules (verbatim), the decisions taken, what
already exists, and the build order. Keep this file current as steps finish (see "Status" at the end).

## Context

### Free-roam forearm wheel (December 5, 2026)

Hold grip in either hip holster for 0.6 seconds. The panel follows the gripping arm, even when it reaches across the body. Its stick highlights a gadget. Release grip to assign that gadget to the touched holster and equip it in the gripping hand. Releasing before moving the stick cancels. With default bindings the right-hand wheel leaves walking available and the left-hand wheel leaves turning available. The VR menu's **Menus and screens → Preview native forearm gadget wheel** opens a right-arm comparison in free roam. No story event is required.

**Projector reconstruction.** The extracted `RGauntletProjector.StartVideoProjection.Function` has two serialized final calls to `_InitializeHologram`. To reproduce the lookup, run `xt-forge re search <StartVideoProjection.Function> --hex --pattern "1c 9c 3d 01 00"` on the extracted BmGame function. In this extraction they are at file offsets `0x233` and `0x248`. These are package bytecode offsets. Resolve object indices against that package's export and import tables. The bone attachment branch in the initializer attaches the world movie, ray mesh, movie mesh, detective masks and light, and can spawn the conversation lighting rig. The video startup sets the transition and enables the light. `PlayerTick` advances the projector materials.

**Reusing the surface.** In `WristHologram.cs`, construct a private projector from the controller archetype, giving it private components before calling `Initialise`. Give a private world-rendered movie and its projector material the same dedicated render target via `RenderTexture` and `MovieTexture`. Pass the movie and skeletal attachment to `_InitializeHologram`. Tick the projector on game time. The right arm uses `Bip01_Point_Gauntlet_Screen`; the left mirrors that mount in forearm-local space. The stock ray and screen move as a group. The previous copied-ray switch and cyan-card offsets are retained in settings for the older experiment. The overhead map stays paused.

**Wheel-specific work.** The controller's `OpenWheel` wrapper calls `IgnoreMoveInput`. The private movie instead uses the stock compact inventory population, `OpenWheelPrivate`, `SetWheelArrowAngle`, and `SelectWheelGadgetPrivate`. The latter three call the wheel's Flash presentation functions. The private movie's index callback and close notification must be isolated because they can close the HUD wheel or clear the controller's radial-movie reference. Another panel needs its own equivalent presentation and callback audit. Input ownership belongs to the holster session. A short native lease reserves its stick and expires if managed ticks stop.

**Teardown and verification.** Release or cancel the session on a real menu, a stock projection, pawn change, or lost input. Detach the private components, destroy the private lighting rig, release the movie and restore the local player's projection flag when safe. Startup, attachment/asset identity and half a second of advancing world time have distinct log messages. The build, wheel-sector cases and simulated OpenXR test can be checked offline. Stereo appearance, readable content on both arms, walking or turning during selection, and stock-call handoff require a live run.

Gadgets on foot already work from the right hand without native animation: the stance is blocked, the gadget sits
in the hand at its recorded native offset with its recorded native finger hold, the aim ray comes from the gadget
(muzzle socket or learned barrel axis), equip/put-away sounds play, and a depth reticle marks the hit point.
Next: two holsters, one on each side of Batman's waist. Gadgets are assigned to holsters through the native gadget
wheel and equipped/stowed by grabbing at the holster with either hand. This file documents the design requirements,
decisions, and build plan for anyone working on the feature.

### Native forearm map investigation

The hologram map experiment was retired. The replacement uses a small round indicator on either forearm. Touch one with the opposite index finger to call `OpenLevelUpOrMap`, the same action used by Xbox Back and Tab. The stock map retains its normal pause and backscreen behavior. The indicator requires a fresh approach after tracking recovers or the map closes. The indicator and the projector's faster ray startup are compiled for a headset test.

Most Wanted (D-pad Right) and AR Challenges (D-pad Left) use the same `RGFxMovieMissionWheel` asset with different modes. `OpenWheelPrivate` calls the movie's `InitFlash` and then sets a regular gameplay pause flag. The movie's own `Init` also calls `SetPause`. `InitFlash` calls `_root.UC_InitFlash` and `XI_GetStickAngMag` supplies Flash's `.m_aStickAngMag` array. The follow-up needs private presentation and input for the two modes. Give each mode a distinct indicator on the arm so it can be opened independently of the stock D-pad wheel.

The first Mission Wheel preview is staged under `builds/staging/forearm-mission-wheels`. The round indicator opens the normal map, the elongated indicator previews Most Wanted, and the flat disc previews AR Challenges. A second touch on the same arm and indicator closes the preview. The private movie uses the stock `MW` or `AR_Category` data mode and the forearm projector. It initializes the movie's data references and Flash without the stock menu opener or initializer. Gameplay sticks remain available. The preview supplies a neutral menu stick, so selecting missions and launching challenges are future work. Verify that both movies populate and display in the headset before enabling their selection callbacks.

The stock map has two rendering paths. `RPlayerController.EnableMap3D` spawns `RGFxWorldMovieActorMap3D`. Its `PreRender` calls `ProjectIcons` with the active canvas. The city geometry is rendered through the game's map view state. The stereo investigation in `native/src/probe.cpp` records that a fresh right-eye view state rendered the regular city during the same map session. The earlier `SceneCapture2D` wrist experiment therefore does not establish that the stock map view can be captured.

The packaged `CityX.upk` contains `RGFxMovieBackScreen_Normal`. Its extracted `XI_CalcMapScreenStick` calls `SetCameraAngles`, `XI_SetIconState` calls `SetMapPostProcessValues`, and `XI_OnOut` calls `SetPause`. The decoupled test needs the map camera, render state, and icon projection on one offscreen target while the gameplay view remains active. The intended interaction is an opposite-index touch on either arm, toggling the panel on the touched arm while both sticks remain on their gameplay bindings. No native map target or touch interaction was deployed in this pass.

Xt-Forge anchors for the installed Steam executable use image base `0x140000000`. `MapMode3D` initializes the controller's map camera and calls `EnableMapView`, `EnableMap3D`, and `SetPause`. `EnableMapView` writes the local player's map bit (`+0x8C`, mask `0x100`). `CalcSceneView` tests that bit at VA `0x1409F743E` and writes a conditional value to `FSceneView+0x818` at `0x1409F7467`. Its value also depends on the view-state predicate immediately after the test. These addresses describe the native local-player path. They do not establish how a scene capture initializes its view.

`xt-forge re xrefs-native <BatmanAK.exe> --target 0x142625900 --max-functions 200000` finds the registration for `FMapViewPointCloudPixelShader`. Following references from its shader-type record at `0x1430B3604` reaches `0x140CB1800`, called by the path at `0x140CC1100`. The per-view call at `0x14081DD39` reaches that path after a virtual predicate on the view state. A standalone map render must satisfy that predicate and project the native icons with the same map view and viewport.

The deployed stock-map probe captured the normal map. The local-player map bit and controller map mode were both active. World time stayed at 8.965 s while the map camera moved, rotated, and settled to a 70° FOV. The native icon movie was open throughout and its `RenderTexture` property stayed null. To isolate the next test, inspect the scene-view state and the canvas passed to `PreRender` during a stock map frame, then reproduce those inputs on a separate render target. Logs are under `installation-backups/stock-map-probe-20261205-183442961912`.

The live canvas probe measured `FSceneView+0x818 = 1` during the native map's `PreRender`. In that VR session the canvas and clip rectangle were both 1904 × 2080, with origin (0, 0). The native icon movie had `bWorldRendered = true`, `bDepthTested = false`, and a null `RenderTexture`. An offscreen implementation needs the map view and its point-cloud view-state predicate plus an icon canvas sized to the same target. The observed 1904 × 2080 dimensions are from the current VR viewport. The probe does not establish that setting the view field alone will activate the point-cloud pass. The capture is under `installation-backups/stock-map-canvas-probe-20261205-184017478232`.

Further disassembly distinguishes view construction from renderer submission. The secondary-view constructor at VA `0x14082E6B0` initializes `+0x818` to zero at `0x14082EA4B`. Its four observed call sites are `0x1409D396C`, `0x1409D4030`, `0x1409D4927`, and `0x1409D7C40`. The renderer copies the mode at `0x140813825–0x14081382B`, identifying where a future capture-specific mode would have to exist. The constructor puts its view-state argument at `+0x10`. Separately, the point-cloud call path at `0x14081DD39` gates on an object reached from the submitted view at `+0xD8`; its virtual call at `+0xB0` must succeed. The relationship of that object to the capture path remains unverified. Setting the mode field alone omits this dependency.

The offscreen diagnostic registers its dedicated scene-capture view state with `akn_forearm_map_capture_probe`. The renderer constructor applies mode 1 only while copying a single view with that registered state outside the gameplay stereo families. The managed probe uses a private 512 × 512 target and reports registered renderer matches and elapsed world time. That counter verifies view routing only. Native point-cloud geometry, the icon canvas, and the final composite require separate verification. The staged contact logic uses an opposite-index press and release radius per arm, switches to the touched arm, and uses no stick input. Both builds and the contact cases passed offline.

In the Free Roam run, world time advanced by 2.01 s but the capture component exposed a null view state and matched zero renderer views. The revised diagnostic uses the render target instead. The capture path at VA `0x1409D3672` gets the texture's initialized resource, passes its render target interface at resource offset `+0x68` to the family constructor at `0x1409D372C`, and that constructor stores it in the family at `+0x10`. The revised probe matches that interface before temporarily setting the mode. This identifies the private capture without needing its view state.

The target-based probe matched 172 views in 2.02 s of live Free Roam. The next test compares the resolved pixels from the same private, fixed camera with mode 0 and mode 1. The staged readback observes the verified capture resolve call at `0x1409D3AB3` and saves one 512 × 512 image for each mode. No city or icon output has been visually verified from that target yet.

The subsequent readback deployment saved both 512 × 512 images and matched 228 views over 2.48 s of advancing gameplay time. Both images show the live city from above with ordinary lighting and no stock map icons. Setting only the copied mode field produces a usable offscreen city image and leaves the stock map styling and icon pass unresolved. The original BMPs, PNG previews, and live logs are under `installation-backups/offscreen-map-readback-20261205-190551831643`.

## The user's rules (verbatim, 2026-11-20)
- The holsters needs to be visual and following 1 to 1 the characters move (with an adjuster on the vr menu to adjust
  the offsets of left and right holster)
- We can equip gadgets on left or right hand (we already have the offset, raycast and hand hold pose working more or
  less from right hand, we just need to mirrored to left)
- Gadgets equiping from holster would have two option: tap grip on it holster to equip (smooth transtition to equip
  hand) tap again on holster to unequip or hold equip from holster to equip and if release grip anywere it return
  (smooth not snappy) to it's holster
- To assign gadgets we hold grip on either hoster the gadget wheels opens and we use the srick to assign and equip
  base on which grip I am holding (left vs right)
- We cannot have the same gadgets assigned to both holsters or equip two gadgets at the same time, if we for example
  hold left holster with left grip and try to reassign with an item that is already on right holster then the item
  that was on left holster swap to right holster and the new assigned item equips to the hand doing the assignment
- I would like a blue highlight indicator that would be a copy mesh with blue highlight effect on the area we can stow
  back the equiped gadget when we hover with the equiped hand to the holster area to stow back
- We need to find out how does the inventory works so we can equip directly the gadget from the holster

## Decisions (asked 2026-11-20)
- **Tap / hold-equip / wheel** at a holster, by what the gripping hand does:
  - grip pressed and released within ~0.3 s while in the holster zone = **tap** (equip into that hand; tap again
    with the gadget in hand = stow);
  - grip held and the hand leaves the zone within ~0.4 s = **hold-equip** (gadget follows the hand; releasing the grip
    anywhere returns it smoothly to its holster);
  - grip held with the hand kept in the zone ~0.6 s = **wheel** opens.
- **Wheel stick** = the gripping hand's thumbstick (left holster grip → left stick); that stick's normal movement or
  turning is paused while the wheel is open.
- **Holster look** = the assigned gadget's own model hangs at the hip spot; an empty holster shows nothing.

## What already exists (reuse, don't rebuild)
- `integrations/Roomscale/GadgetPoseOverride.cs`: stance blocking (`ControllerPose.GetGadgetPose` component redirect),
  `HoldInHand` (EquipGadget call, AttachToHand fallback, `Reroute` to the hand bone at the recorded offset,
  `PartsOnHand`), recorded holds and offsets (`akn\hand-poses\gadget_holds.json`, `HoldOffset` Bone/Hand/T/Q),
  `AnimTransform` (anim-only bone transforms from LocalAtoms), `FromRotator`/`ToRotator`, sound map
  (`s_soundNames`, `PlayGadgetSound`), aim (`AimTarget`, `MuzzleRay`, `BarrelRay`, `AimController`).
- `integrations/Roomscale/HandFingerRig.cs`: `HoldRight`/`HoldRightPose` (replay a recorded hold),
  `CaptureNativePose(side)` (already produces the mirrored other-hand rotations), `Mirror(q)`.
- `tools/arm_registration/observer.cpp`: `akvr_finger_gadget_hold` lets finger poses apply during gadget flags.
- `src/input/gadget_aim.{h,cpp}`: per-gadget aim mode, pose settings, hand ray, reticle point, world↔tracking.
- `integrations/Roomscale/BatarangHandThrow.cs`: pattern for grip/position input per hand (view grip
  `akvr_arm_ik_read_calibrated_grip_v4`, fingers `akvr_read_hand_gesture`), chest zone tests, attach/belt.
- `src/input/gameplay_pad.h`: the virtual pad built from the VR controllers (can hold/suppress inputs, as for the
  Batarang LT hold) — used to give the wheel the gripping hand's stick and to swallow the holster grips.
- `src/hooks.cpp` panel "Gadgets" block and settings save/load; `tools/deploy_roomscale.ps1` (add new scripts).

## Inventory / wheel API found (BmSDK bindings)
- `pawn.InvManager` (`RInventoryManager`): `AvailableGadgets`, `SelectableGadgets`, `CurrentGadget`,
  `SetCurrentGadget(gadget, notify)`, `SetCurrentGadgetByName`, `GetGadgetByName`, `UnequipAllGadgets`.
- `RPlayerController`: `GetCurrentGadget`, `SelectGadget(int)`, `SelectGadgetReleased`, `EquipGadget`,
  `EquipBatarangLHand`, `GadgetSelectLeft/Right`, `PCGadgetIndexToWheelIndex`.
- Wheel movie `RGFxMovieRadialGadgetSelect`: `OpenWheel`, `CloseWheel`, `SelectWheelGadget(int)`,
  `ManualSelectGadget(int, bool)`, `CheckGadgetWheel`. HUD module `RHudModuleGadgetSelect.SelectGadgetByIndex`.
- Gadget: `AttachToHand(bone)`, `AttachToBelt`, `CalculateEquipBoneName(...)` (EquipBoneName2 = left side bone),
  highlight: `ShowHighlightGadget`, `CreateNewHighlightSkelMesh`, `UpdateGadgetHighlight`, `HighlightSkelMesh`,
  `GadgetSelectMaterial` (candidate for the blue ghost).

## Build order
0. **Save the rules** (first, before code): `docs/GADGET_HOLSTERS.md` with the rules, decisions and this plan; a
   project memory pointing to it.
1. **Probe** (one test session, logs only): which call opens the wheel from script and how the stick drives it;
   that `SetCurrentGadget` + our hold path equips a gadget with no LT held; whether a non-current gadget's mesh can be
   shown attached at the hip; what `ShowHighlightGadget` / `HighlightSkelMesh` look like; the left-hand bones
   (`Bip01_L_Hand`, `Gundummy02`, `EquipBatarangLHand`).
2. **Holster anchors** (new `GadgetHolsters.cs`): left/right holster transforms = `Bip01_Pelvis` (or the thigh) +
   per-side offset (cm, yaw/pitch/roll) from the panel, so they move 1:1 with the body. Assigned gadgets' meshes
   attached there (`AttachComponent` to the pelvis bone at the holster offset). Panel: two offset adjusters, saved by
   the runtime (`holster_left=`, `holster_right=`), read through an export like `akvr_gadget_pose_config`.
3. **Hand interaction**: per hand, zone test (hand world position within ~12 cm of a holster), grip edges and
   timers → tap / hold-equip / wheel per the decisions. Holster grips are swallowed by the virtual pad so they do
   not trigger other grip actions.
4. **Equip from a holster into either hand**: `InvManager.SetCurrentGadget(g)`; generalise `HoldInHand` from right
   only to a chosen side (offset mirrored for the left hand, `HoldLeft`/`HoldLeftPose` in the finger rig from the
   mirrored capture, finger plugin hold for both hands, aim ray and controller-ray fallback per side). One gadget in
   hand at a time: equipping another first returns the held one to its own holster.
5. **Smooth transitions** (~0.25 s ease): the gadget's mesh re-attached each frame to the hand bone with its
   relative transform blended from "holster as seen from the hand" to the recorded hand offset (and back on stow /
   release). Equip/put-away sounds at the start of each.
6. **Wheel assignment**: open the native wheel, route the gripping hand's stick to it, read the chosen gadget on
   grip release; apply the swap rule (chosen gadget already in the other holster → the two holsters swap); the new
   gadget equips into the assigning hand. Assignments saved (`holsters=Left:<Class>,Right:<Class>`).
7. **Blue stow highlight**: while a gadget is in hand and that hand is inside its holster zone, show a blue copy of
   the gadget at the holster (native highlight mesh/material if the probe shows it works; otherwise a blue ghost drawn
   by the runtime at the holster transform).
8. **Left-hand polish**: panel fine-tune for the mirrored left offset if the mirror is not exact.

## Files
- New: `integrations/Roomscale/GadgetHolsters.cs`, `docs/GADGET_HOLSTERS.md`
- Edit: `GadgetPoseOverride.cs` (side-aware hold/equip API used by the holsters), `HandFingerRig.cs` (left hold),
  `src/input/gadget_aim.{h,cpp}` (holster settings + exports), `src/hooks.cpp` (panel adjusters, save/load),
  `src/input/gameplay_pad.h` / `gameplay_bridge.cpp` (swallow holster grips, stick to the wheel),
  `tools/arm_registration/observer.cpp` only if the left hand needs more than the existing hold signal,
  `tools/deploy_roomscale.ps1` (install `GadgetHolsters.cs`).

## Verification (combined build, deploy with `tools/deploy_roomscale.ps1`, headset)
1. Holsters follow the body when walking, crouching and turning; panel adjusters move each one live and persist.
2. Tap left holster with the left hand → gadget eases into the left hand with the mirrored native hold; tap again at
   the holster → eases back with the put-away sound. Same on the right.
3. Hold-equip: grab and pull away → gadget follows; release anywhere → it eases back to its holster.
4. Hold at a holster → wheel opens on that hand's stick; picking a gadget assigns and equips it into that hand; picking
   the gadget already in the other holster swaps the two holsters.
5. Never two gadgets in hands; never the same gadget in both holsters.
6. Hovering the holding hand over its holster shows the blue copy; leaving the zone hides it.
7. LT aim and firing still work with a holster-equipped gadget in either hand; reticle and aim follow that hand.
8. Logs: `akn\gadget_pose.log` and a new `akn\gadget_holsters.log` record every state change.

## Probe results (step 1, run in VR 2026-11-20, akn\gadget_holsters.log)
- **A inventory:** works. 15 owned gadgets (Game.FindObjects<RInventoryGadget> with Owner == pawn), each with
  EquipBoneName Gundummy (Magnetic Blast and Batmobile remote also Gundummy02). InvManager.AvailableGadgets[0..3]
  (wheel directions) hold one name each (RHarpoonGun, RLineLauncher, RGooSpray, RResonatorTuner);
  GetGadgetByName(name, true) resolves them. CurrentGadgetDir was GSD_Up.
- **B gadget at the hip:** works. A non-current gadget's Mesh attached to Bip01_Pelvis at a 22 cm right-side offset
  (TransformToBoneSpace) and SetHidden(false) showed at the right hip. AttachToBelt() did NOT move it off the pelvis:
  the holster code must DetachComponent / hide its hip copies itself.
- **C equip with no LT:** works. controller.EquipGadget() put the current gadget in the hand (Gundummy) immediately.
- **D wheel from script: do not use.** RGFxMovieRadialGadgetSelect.OpenWheel() opened the wheel, but the wheel pauses
  the game and scripts stop ticking while it is open, so a script cannot close it (stuck until the user equipped
  something by hand). Use the game's own input instead: BmInput.ini binds XboxTypeS_DPad_Down to
  "Button bGadgetSelectWheel" - hold D-pad Down on the virtual pad (gameplay_pad.h, runs outside the paused world)
  while the holster grip is held, release it on grip release; feed the gripping hand's stick into both pad sticks
  while it is held. Read the chosen gadget (controller.GetCurrentGadget) when scripts tick again.
- **E native highlight:** ShowHighlightGadget showed nothing; GadgetSelectMaterial is none. Not usable for the blue
  stow copy. Next candidate: a second SkeletalMeshComponent built by script (the finger rig already constructs
  SkelControlSingleBone objects this way) using the gadget's SkeletalMesh with a blue/x-ray material (gadgets have
  XrayMaskMesh / XrayMaskMaterial), else a blue ghost drawn by the runtime at the holster.
- **F left hand:** Gundummy02 (index 123) is the left weapon bone, child of Bip01_L_Hand (106); Gundummy (179) is
  the child of Bip01_R_Hand (163). CalculateEquipBoneName accepts Gundummy02 as the custom bone, so a left-hand equip
  is AttachToHand(Gundummy02) natively; the recorded right offset then needs mirroring relative to Bip01_L_Hand.

## Status

- 2026-11-20: plan approved; step 0 (this file) done.
- 2026-11-20: step 1 probe built and deployed: `integrations/Roomscale/GadgetHolsterProbe.cs`, panel button
  "run holster probe" (first person > Gadgets), results in `Binaries/Win64/akn/gadget_holsters.log`. Waiting for
  the user to run it; read that log before step 2.
- 2026-11-20: probe run in VR; results recorded above. Next: step 2 (holster anchors, panel adjusters, hip
  copies of the assigned gadgets).
- 2026-11-20: step 2 built and deployed (not yet tested in the headset): native settings `src/input/gadget_holsters.{h,cpp}`
  (holsters=, holster_left= / holster_right= "fwd,out,up,pitch,yaw,roll" cm/deg, holster_left_gadget= /
  holster_right_gadget=, swap rule in akvr_holster_gadget_set; exports akvr_holster_config, akvr_holster_assign),
  panel first person > Gadgets > Holsters (on/off, per-side gadget picker for testing, six sliders, reset), script
  `integrations/Roomscale/GadgetHolsters.cs` (body-frame offset -> pelvis bone space, attach Mesh/Mesh2 to
  Bip01_Pelvis, skip while in a hand, detach + hide + AttachToBelt when released). Next: step 3 hand interaction.
- 2026-11-20: step 2 tested by the user: works.
- 2026-11-20: steps 3-4 built and deployed (not yet tested in the headset). GadgetHolsters.cs: per-hand grip
  (akvr_read_hand_gesture, on .65 / off .45) and hand position (akvr_arm_ik_read_calibrated_grip_v4 + pawn carry);
  15 cm holster zone; Pressed -> release = tap, leave 1.5x zone = hold-equip, 600 ms in zone = wheel (logged only);
  one gadget out at a time. GadgetPoseOverride: HolsterHold(pawn, gadget, side) / HolsterRelease (counts as use
  with no LT, SetCurrentGadget), left hand = AttachToHand(Gundummy02) + MirrorOffset (z flipped, q -x,-y),
  hand-bone parts detached before AttachToBelt. HandFingerRig: HoldLeft / HoldLeftSource mirrored through the
  rig joint bases. Transitions are still instant (step 5), wheel is step 6.
- 2026-11-20: steps 3-4 tested by the user: work.
- 2026-11-20: steps 5-6 built and deployed (not yet tested in the headset). Wheel: gameplay_pad.h request_wheel /
  wheel_state / clear_wheel (exports akvr_gadget_wheel_request/_state/_clear in gameplay_bridge.cpp) hold D-pad Down
  while the requesting hand grip is held (Present thread, keeps running while the game is paused), that hand stick
  on both pad sticks, 30 s cap; GadgetHolsters.OpenWheel/WheelDone assign the current gadget to the holster through
  akvr_holster_assign (swap rule) and equip it into that hand. Easing: GadgetHolsters StartEase/ApplyEase (250 ms
  smoothstep, hand bone <-> pelvis, both ends recomputed each frame); GadgetPoseOverride.HandPose exposes the
  recorded/mirrored hand offset. Next: step 7 blue stow highlight, step 8 left-hand fine-tune.
- 2026-11-20: step 6 first test failed: the wheel opened but the stick did not select and it stayed open; manual
  selection did not reassign. Causes: (1) the paused wheel makes the runtime report a menu, and the pad dropped
  D-pad Down in the first paused frame when the hold was gated on menuMode; (2) stale hand data after the pause reset
  the hand to Idle before WheelDone ran. Fixed (hold no longer gated on menuMode; Wheel phase skips the tracking
  check and always reads the result). Deployed, retest pending. If releasing D-pad Down does not close the wheel,
  the game expects a confirm button instead - check the log for "wheel chose" vs "ended without a choice".
- 2026-11-20: step 6 retested by the user: the wheel assignment works.
- 2026-11-20: left-hand gadgets were upside down (offset right). Fix: MirrorOffset adds a half-turn about the
  gadget local +X (the barrel; learned axis (1,0,0)) after the mirrored rotation. Step 8 done in the same build:
  left_hand_adjust= (shift x,y,z cm in hand-bone space; pitch, yaw, roll in the gadget frame), panel Holsters >
  "left-hand gadget fine-tune", export akvr_left_hand_adjust_read; a left-held gadget re-attaches live on change.
  Deployed, retest pending. Remaining: step 7 (blue stow highlight).
- 2026-11-20: holster gadgets did not fire (seen and heard in hand, trigger did nothing). Fix: gameplay_pad.h
  set_gadget_hand (export akvr_gadget_hand_hold, refreshed every tick by GadgetHolsters, 200 ms): that hand
  trigger touch or light press holds LT (gadget aim), a full pull (> .6) presses RT (fire); the pad no longer
  turns RT into crouch for that time.
- 2026-11-20: step 7 built: GadgetHolsters.ShowGhost - a SkeletalMeshComponent built from the gadget mesh as the
  template, re-coloured with the best loaded material whose path matches Hologram/Holo/GadgetHighlight/Highlight/
  Ghost/XRay/Detective/Scan (candidates in akn/gadget_ghost_materials.txt, fallback the gadget XrayMaskMaterial),
  attached at the holster while the holding hand is in that holster zone. Deployed; firing and the highlight
  await a headset test. All eight steps are now built.
- 2026-11-20: CRASH: the step 7 copy (a SkeletalMeshComponent built by script with the gadget mesh as the
  template) crashed the render thread on the first grab (both sessions end at "stow highlight for ..."). Do not
  construct mesh components from script. Replaced by the gadget own XrayMaskMesh (game-created), detached from
  its real parent, hung at the holster and restored afterwards; shown only after the holding hand left the holster
  zone and came back; crash guard file akn/gadget_ghost_pending (written before the first show, removed after 2 s
  safe; present at start = highlight off). Deployed, retest pending.
- 2026-11-20: the x-ray copy (XrayMaskMesh) never rendered outside detective mode. Step 7 is now a runtime-drawn
  blue ring at the holster (gadget_aim.cpp akvr_gadget_stow_marker / akvr_gadget_stow_point, xr.cpp GADGETSTOW,
  7 cm, drawn in every HUD mode with the marker-card shaders restored); GadgetHolsters.ShowGhost only publishes
  the holster position (still only after the hand left the zone and came back).
- 2026-11-20: firing. A short LT press is the game quick-fire Batarang; a fast pull sent LT and RT in one frame.
  Pad GADGETFIRE2: LT held at least 400 ms once aim starts, RT only after 150 ms of aim. Diagnostics: export
  akvr_gadget_pad_diag; GadgetHolsters.LogPad writes "pad LT= RT= gadgetHand= aimPressed= ..." on change. Open
  report: LT with no holster gadget out did nothing (no sample in the log yet) - read the pad lines next time.
- RETICLE: owned by another chat (GADGETRETICLE4/5 in earlyres.cpp / xr.cpp; the ring hides once a native
  reticle part is learned). Do not change the reticle code from the holster work.
- 2026-11-20 (Batarang chat): the chest-drawn Batarang (BatarangHandThrow.cs) now uses the shared hand hold
  (GadgetPoseOverride.HolsterHold / HolsterRelease) for its recorded hold pose and offset, mirrored for the left
  hand. Before taking the hold it calls the new GadgetHolsters.StowForOther(why), which sends any holster gadget
  back home, so only the Batarang is out. It releases the hold only while HolsterGadget is still the Batarang.
  GadgetPoseOverride.PlayGadgetSound is now internal (used for the Batarang draw and put-away sounds).
  Chest hold-to-aim (stock LT) is switched off in BatarangHandThrow (HoldToAimEnabled = false).
- 2026-11-20 (Batarang chat): the left-hand Batarang looked flipped compared to the right. MirrorOffset now takes
  the gadget name and skips the barrel half-turn for RBatarangBm and RBatarang_Controllable (s_noLeftFlip): a flat,
  mirror-symmetric blade only needs the plain mirror. Other gadgets keep the half-turn. Deployed, retest pending.
- 2026-11-20: firing works (both hands); blue marker shown. Two issues: (1) the first pull after an equip only
  aimed (pad log: LT on, aimPressed True, RT never sent - the pull ended before 150 ms of aim). Pad GADGETFIRE3
  latches the pull and fires once aim has settled (>= 120 ms of RT), keeping aim until it has gone out.
  (2) some gadgets stayed active after being stowed: Stow now calls gadget.CancelGadget() before easing back.
  Deployed, retest pending.
- 2026-11-20: wheel: the stick highlights, but releasing D-pad Down does not select - only A confirms. Pad
  GADGETWHEEL2: on grip release, if the wheel is still open (menuMode = game paused) the pad presses A for ~100 ms
  holding the last picked stick direction (state 3 = confirming), else nothing; GadgetHolsters waits through
  state 3. Deployed, retest pending.
- 2026-11-20: CRASH x3 right after the Smoke Bomb (RSmokeBombBm, the only gadget with a zero recorded offset)
  came out of a holster; last log line each time "barrel axis loaded" (the barrel ray from the gadget mesh
  position, then a FastTrace). Native render-thread crash, no script error. Not proven. Safeguards: SaneRay -
  muzzle/barrel rays only when finite and starting within 2.5 m of the pawn, else the controller ray (logged);
  per-gadget holster equip crash guard (akn/holster_equip_pending for 3 s; found at start -> the gadget is listed
  in akn/holster_unsafe.txt and refused from holsters). Deployed, retest pending.
- 2026-11-21: the Smoke Bomb crashed once more after SaneRay (no ray rejected, so the ray was not the cause);
  the crash guard caught it and akn/holster_unsafe.txt now lists RSmokeBombBm, so it is refused from holsters. The
  other gadgets ran normally afterwards. gadget_pose.log now keeps the previous session as gadget_pose.prev.log
  (the crashed session trail was lost to the overwrite). Open: root cause of the Smoke Bomb crash - next
  experiment would skip SetCurrentGadget or the ease for it and read gadget_pose.prev.log after a crash.
- 2026-11-21: CRASHHUNT for the Smoke Bomb. Ruled out: the script SetCurrentGadget (a crash came after a wheel
  pick where it was already current) and the aim ray (SaneRay rejected nothing). The crash addresses are in
  BatmanAK.exe on the rendering thread, so the suspect is the gadget mesh placement. Staged crash guard in
  GadgetHolsters.CrashStage: strikes in akn/holster_crash_strikes.txt (legacy holster_unsafe.txt = 1 strike);
  stage 1 = no easing and no hand-bone Reroute (GadgetPoseOverride.HolsterSafeStage), stage 2 = also not hung at
  the hip, stage 3 = refused. The Smoke Bomb starts at stage 1. Read the strikes file and gadget_pose.prev.log
  after each crash to see which stage still crashed.
- 2026-11-21: stage 1 (no ease, no Reroute) still crashed; last steps: EquipGadget, AttachToHand, NotifyGadgetEquip,
  equip sound, "native equip call ... inHand=True bone=Gundummy", finger hold on, then the crash. Remaining suspect:
  the game equips while our hip attachment holds the mesh. Stages now: 1 no ease/Reroute, 2 + detach from the
  hip right before the equip, 3 + not hung at the hip, 4 refused. The pending marker from the stage-1 crash makes
  the next launch stage 2. Also fixed for every gadget: the placement loop never re-hangs a gadget that is out of
  a holster (it could race the equip and put it back on the pelvis).
- 2026-11-21: stage 2 (detach from the hip before the equip) still crashed with the same trail, ending at
  "barrel axis loaded". Recorded finger holds checked: all valid. Pattern across every Smoke Bomb crash: the last
  step is building its model-based aim ray (MuzzleRay socket scan / BarrelRay GetPosition+GetRotation+FastTrace);
  the one time it worked in hand (2026-11-20 via LT) it used the controller ray. Stages renumbered: 3 = controller
  ray only, the gadget model is not read (GadgetPoseOverride modelRay), 4 = not hung at the hip, 5 = refused.
  Next launch is stage 3.
- 2026-11-21 GADGETSTOWQUIET (deployed): user report - stowed gadgets stayed "active" (Smoke Bomb trajectory line
  stayed while walking; grabbing the other holster in that state crashed). Log: after "holster release" the stowed
  gadget stayed the game's CurrentGadget and the next physical LT aimed it again. Now a stow (GadgetHolsters.Stow ->
  Deactivate): gadget.CancelGadget + controller.CancelGadget; the pad sends LT/RT released for 350 ms and then until
  both are let go (export akvr_gadget_stowed, max 3 s); the selection moves off the stowed gadget to the Batarang
  (InvManager.TryToSelectBatarang). Equip waits (up to 1.5 s, `_pending`) while anything still aims or fires
  (controller.bAimGadgetPressed, current gadget bAiming/IsFiring) and is dropped if a hold-equip grip is released
  first. Not done for StowForOther (chest Batarang takes over). Log lines: "deactivated (...)", "waiting for ...".
- 2026-11-21 LEARNFREEZE (deployed, touches the reticle chat's earlyres.cpp at the user's request): the "black flash"
  on gadget use was a ~1.2 s game freeze ("hitch ... stereo paused" in akn_log.txt) 0.7 s into each aim - the
  automatic gadget-reticle learn ran the full HUD name search (akvr_hud_layers_discover). The automatic learn now uses
  the quick search (cached names only); the full search runs only from the panel's "learn gadget reticle" button.
  Trade-off: a gadget whose reticle parts were never named before is not auto-learned any more.
- 2026-11-21 LEFTUSE (deployed): user report - a left-hand gadget got glitchy and showed up in the right hand after a
  use. Pose log: during the use move (LineLauncherLoop) the game re-attached it to the right weapon bone Gundummy, and
  Reroute only moved parts found on Gundummy02 for the left hand. Reroute now also moves parts on the other hand's
  weapon bone to the holding hand. Also: the stow deactivation's TryToSelectBatarang notified the controller, which
  equipped the Batarang natively in the right hand right after a stow; it is now InvManager.SetCurrentGadget(RBatarangBm,
  false) (silent).
- 2026-11-23 LEFTANIM: user report - left-hand gadget and its children (e.g. grapple/line cables) stay on the left hand,
  but Batman's gadget-use animation remained native right-handed. GadgetPoseOverride.MirrorLeftGadgetAnim now mirrors
  Batman's native RAnimNode_Pose.PosePlayer active/queued FStanceChange entries (Transition.Mirrored,
  Transition.Input.Mirrored = MC_Yes, Pose.Input.Mirrored) for gadget special moves (Batclaw, Harpoon, LineLauncher,
  PlaceGooMine, SmokeBombGrapple), firing transitions/stances, and active WeaponOverlays while triggered from the left
  hand (with latch across chained moves and Batarang throws). Plain standing/crouching locomotion and unrelated
  traversal moves stay unmirrored, and temporary overlay mirror bits are restored when the overlay finishes. Logs
  "left-anim mirrored: ..." to akn\gadget_pose.log.
- 2026-11-23 GADGETKEEPIK (deployed): user request - make gadget trigger behavior selectable per gadget between native
  animation and continuing from the tracked IK hand/first-person body without pausing IK (e.g. Batclaw FireBatClaw /
  HarpoonFail dropped fpLevel=0 and released arms because pawn.Physics changed from PHYS_Walking). Added per-gadget
  setting gadget_use_ik= (0 = native anim, 1 = keep IK) in src/input/gadget_aim.{h,cpp} and VR panel Gadgets rows
  (src/hooks.cpp), exports akvr_gadget_use_ik_mode and akvr_gadget_keep_ik_now. When set to keep IK: camera.cpp keeps
  fp_on_foot_pawn (fpLevel=1), ArmIkProbe keeps tracked arms and torso lean, HandFingerRig and observer.cpp keep the
  finger hold active through gadget special moves and non-Walking physics. When set to native anim: IK cleanly hands off
  to the native (or left-mirrored) trigger animation.
- 2026-11-23 BODYLOCK + GADGETTHROW + LTBLOCK (deployed):
  (1) ArmIkProbe BodyLock: registers SkelControlSingleBone controls (AKVRBodyLock_*) on Pelvis/Spine..Spine3/Thighs/Calves
      prepended ahead of AKVRTorsoLean; snapshots clean standing LocalAtoms and locks those 9 bones during Keep-IK gadget
      special moves so the body stays rock-solid in first person while RAnimNode_Pose still ticks AnimNotifies underneath.
  (2) Per-gadget throw trigger (gadget_throw_trigger=, VR panel "throw" checkbox, exports akvr_gadget_throw_mode /
      akvr_gadget_throw_fire): swinging and releasing grip (>= 1.5 m/s) in HoldEquip or mid-air grip on a tap-equipped
      throwable gadget aims along the swing direction (GadgetPoseOverride.SetThrowAim) and fires the gadget via GameplayPad.
  (3) Blocked physical LT and R3 from activating gadgets on foot when holsters are enabled (gameplay_pad.h /
      gameplay_bridge.cpp): physical LT is zeroed on foot unless a holster gadget or chest Batarang aim is active, R3 is
      always stripped on foot (crouch only), and physical RT is zeroed when ungrounded.
- 2026-11-23 BODYLOCK2 + R3CROUCH (deployed):
  (1) R3 click still equipped Batarang because crouch (RT = StealthOrGadgetPressed) sets controller.bGadgetButtonHeld=true,
      which HandFingerRig.IsUsingGadget treated as gadget use and triggered GadgetPoseOverride.HoldInHand -> EquipGadget.
      Removed standalone bGadgetButtonHeld from IsUsingGadget.
  (2) Switched AKVRBodyLock_* from BCS_ParentBoneSpace/LocalAtoms (which still moved when Bip01 root animated) to
      BCS_ComponentSpace/SpaceBases using HeadPoseMath.Angles and appended to tail.NextControl (matching DirectHeadTracking),
      with engage/release logging to akn\gadget_pose.log. Retest pending.
- 2026-11-23 OFFSETFIX + MIRRORFIX + TORSOHOLD (deployed):
  (1) Batclaw (RHarpoonGunBm) stuck on forearm / animating natively: caused by a false crash strike (RHarpoonGunBm 1 in
      akn\holster_crash_strikes.txt) from closing the game within 3 s of equipping it, which set HolsterSafeStage=1 and
      skipped Reroute(). Cleared the stale strike and added CancelEquipGuard() in GadgetHolsters OnEnterMenu/OnUnload so
      clean exits never write false crash strikes.
  (2) Chest Batarang offset breaking/inverting after Batclaw or REC:
      - GadgetPoseOverride.HolsterSafeStage was never reset on HolsterRelease() or BatarangHandThrow.Equip(), so after a
        stage-1 gadget the Batarang also skipped Reroute() and sat inside the forearm on Gundummy. Reset HolsterSafeStage=0
        and _holsterSide=1 on release/detach and in BatarangHandThrow.Equip().
      - LEFTANIM left Pose.Input.Mirrored=true on non-normal stances (e.g. REC MagneticBlastIdle), which UE3 PosePlayer
        inherited into Standing via MC_KeepCurrent, causing subsequent right-hand EquipGadget() calls to attach RBatarangBm
        to Gundummy02 with inverted orientation. Added ClearNormalMirror() on changes + queue whenever !leftUse or KeepIkActive,
        guarded right-hand Gundummy02 equips back to Gundummy, and detached stale hand-bone attachments on HolsterHold().
  (3) Removed conflicting AKVRBodyLock_* controls from ArmIkProbe.cs (they fought AkvrFirstPersonTorso/Pelvis/Feet).
      Instead, during GadgetPoseOverride.KeepIkBodyHold: ArmIkProbe.TickTorso() holds VR heading and cancels full 3D spine
      tilt via the existing AkvrFirstPersonTorso control, while GadgetPoseOverride skips PlayWeaponOverlay, clears active
      overlays (StopAllOverlaysInstantly), and zeroes root motion (OverrideYawVelocity/OverrideTranslationVelocity) during
      Keep-IK gadget special moves. Retest pending.
- 2026-11-23 BODYPOSEHOLD (deployed):
  Even with AkvrFirstPersonTorso holding spine yaw/tilt, RAnimNode_Pose still evaluated the full-body gadget trigger
  animation (e.g. CustomInstantAim) into LocalAtoms/SpaceBases for pelvis, thighs, calves, feet, and upper spine.
  Added a native MinHook on USkeletalMeshComponent::ApplySkelControls (0x304340) in tools/arm_registration/observer.cpp
  (exports akvr_body_pose_hold / akvr_body_pose_hold_count):
  - During normal idle/walking, snapshots unmodified LocalAtoms + SpaceBases right at entry to ApplySkelControls (before
    any VR SkelControls run).
  - While KeepIkBodyHold is active (gadget special move, firing, non-normal movement stance, or 350 ms fire latch),
    RAnimNode_Pose still ticks normally (preserving all AnimNotifies / projectile spawns / sounds), then ApplySkelControls
    restores the clean idle LocalAtoms + SpaceBases before all VR SkelControls (AkvrFirstPersonTorso, arms, fingers, head)
    run cleanly on top. Also locks pawn.Rotation during Keep-IK gadget special moves so the root does not spin. Retest pending.
- 2026-11-23 BODYPOSEHOLD2 (deployed):
  Extended Keep-IK body pose hold through the post-action blend-out transition (450 ms minimum tail + while
  anim.IsInAnyTransition() || PosePlayer.Changes.Count > 1 up to 1.8 s, releasing immediately if the player starts walking)
  and kept pawn.Rotation locked through the tail so the recovery animation at the end of a gadget trigger no longer moves
  the body or forearms. Retest pending.
- 2026-11-23 HANDFLICKER (deployed):
  Fixed the 1-2 frame hand/gadget flicker during Keep-IK gadget triggers:
  (1) GadgetPoseOverride.AttachToHandSeen now calls Reroute() immediately in the same call after self.AttachToHand() so
      mid-move AttachToHand calls never sit on Gundummy for a frame waiting for OnTick().
  (2) tools/arm_registration/observer.cpp fingerOwnersStillFree() skips the CurrentSpecialMove pointer mismatch and
      animation-slot checks while gadgetHoldActive() is true so fingers never drop out for 1-2 frames when a gadget
      special move transitions (null -> FireBatClaw -> HarpoonFail -> null). Retest pending.
- 2026-11-23 GADGETFLICKER (deployed):
  Hand flicker gone; gadget itself still flickered for 1 frame because subclasses (RHarpoonGun, RMagneticBlast, etc.)
  override AttachToHand and detaching/re-attaching the mesh mid-move recreated its render proxy. Added a
  ComponentRedirect on GadgetUsePose.AttachToHand (which intercepts subclass overrides) + AlreadyOnTargetHand() check so
  redundant mid-animation AttachToHand calls are skipped entirely while the gadget is already on the target hand bone.
  Retest pending.
- 2026-11-25 HALRETICLE (deployed):
  Native gadget reticle stayed headset-locked with no depth because kAimTag color-transform smuggling was unreliable and
  xr.cpp gated hit-point placement on akvr_cam_aim_head_now(). Reserved hud_attachments::kGadgetReticleSlot (slot 63),
  routed mod/Targets/0 and mod/Targets/1 (< 48 children) directly in earlyres.cpp's Scaleform HAL::Draw hook while
  akvr_gadget_aiming_now() is true, and updated xr.cpp to read slot 63 (akn_hud_attachment_image) and place the isolated
  native reticle at akvr_gadget_reticle_point() (gadget muzzle raycast in hand mode, headset gaze in headset mode) at
  true stereo world depth scaled by dist / hudDist. Retest pending.
- 2026-11-25 HALRETICLE2 (deployed):
  Fixed reticle snapping back to the flat HUD plane after firing / between trigger presses:
  - Added akvr_gadget_reticle_active() (fresh target within 250 ms OR akvr_gadget_aiming_now()) and included HolsterHeld()
    in GadgetPoseOverride.GadgetInUse() so HAL::Draw slot 63 isolation and depth projection stay active continuously for
    the entire time a gadget is held, aimed, fired, or recovering.
  - Shows the world-depth aiming reticle (retSRV) at handHit while holding a gadget whenever the game itself is not
    currently drawing its native reticle (seamlessly handing off to the isolated native reticle in slot 63 as soon as
    the game draws it, with zero snap back to the flat HUD plane). Retest pending.
- 2026-11-25 HALRETICLE3 (deployed):
  Fixed the brief reticle disappearance gap after firing: during post-fire fade-out, mod/Targets/0 still emitted
  draws at near-zero alpha so nativeReticleAtHit hid the continuous depth reticle before the native reticle disappeared.
  Now nativeReticleAtHit only suppresses the continuous depth reticle while akvr_gadget_aiming_now() is true. Retest pending.
- 2026-11-25 HALRETICLE4 (deployed):
  Added akvr_gadget_wants_circle_reticle() so the stand-in circle reticle is kept for chest Batarangs (RBatarangBm /
  RBatarang_Controllable / RBatarang_MultiTarget) while all other gadgets with native reticles use only their isolated
  native reticle (slot 63) without alternating with the circle reticle. Retest pending.
