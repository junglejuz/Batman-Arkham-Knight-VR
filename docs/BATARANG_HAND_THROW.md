# Batarang hand throw (plan)

Goal: the batarang leaves the tracked hand and flies where that hand threw it,
while the game keeps its own animation, combo, ammo and enemy reactions.

Status: plan only. Based on the BatarangProbe capture of November 19, 2026
(`archive/experiments/batarang-probe`, 26 throws, no enemies targeted).

**Superseded on November 19, 2026.** The first Stage 1 build (LT throw redirected
to the hand) reached the hand on only 3 of 62 throws. Its read of the hand pose
during the throw ran out of step with the per-frame arm update, so it fell back
to the game's own values. LT also starts the game's aim mode, which takes the
camera out of first person and shows the head.
`integrations/Roomscale/BatarangHandThrow.cs` now works without LT:

- Draw: squeeze either grip with that hand at the chest (12-70 cm below the eyes,
  within 40 cm of the body axis) while the batarang is on the belt.
- Throw: release the grip after moving the hand at least 18 cm at 1.2 m/s or more.
  Slower releases cancel.
- Aim: a trace along the headset view. An enemy hit becomes the batarang target.
- The script spawns the projectile itself (`SpawnBatarangProjectile` and
  `ThrowBatarangCommon`), so no throw animation, aim mode or head reveal occurs.
  LT keeps the stock throw.
- The hand pose is sampled every tick and logged to `akn\batarang_hand_throw.log`.

Later the same day: the chest zone was narrowed to 22-48 cm below the eye and within 22 cm
of the body axis. Holding still for 350 ms after drawing now calls
`akvr_batarang_aim_hold` (`src/input/batarang_aim.cpp`), which holds the stock LT
through the gameplay pad. `camera.cpp` now keeps first person during batarang aim,
whether that aim comes from this hold or from the game's aiming-with-batarang flag.
Releasing the grip throws the stock way, and the `SpawnBatarangProjectile` redirect
moves the launch to the tracked hand.

November 22, 2026: the chest zone was tightened again, to 25-40 cm below the eye
and within 18 cm of the body axis, so either grip must reach the sternum rather
than the belt or the outside of the ribs. The previous zone was 22-48 cm below
the eye and within 22 cm.

## What the capture showed

Both input paths end in the same three calls, about 140-160 ms after the press
or release:

```
ThrowBatarangHand(bone)                       bone = Gundummy | Gundummy02
  SpawnBatarangProjectile(cls, launch, dir, targetPos, target, bone, rope,
                          secondary, mirror, canCombo, managed)
  ThrowBatarangCommon(proj) -> ThrowGadget(from, BRAEC_Batarang, id)
```

- Quick throw: LT tap -> `PC.FireQuickGadgetType QGT_GadgetLT` -> `quickFire`
  -> `FireGadgetCombat` -> `AimedFireBatarang` -> `GetThrowState = Firing`.
  Up to three taps chain (`maxQuick=3`); `QuickBatarangTimeout` ends the combo.
- Aimed throw: LT hold -> `DontQuickThrowBatarang`, `aimBatarang=True`, pose
  `StandingBatarang`, `PlayGadgetAnim Open`; release -> `ButtonReleased` -> throw.
- Hands alternate: `Gundummy` (mirror=False) and `Gundummy02` (mirror=True).
- `SpawnBatarangProjectile` takes the launch point, direction and target point
  as plain arguments. A redirect can pass different values to the original.
  This is the single interception point for both paths.

## Design

### Stage 1: aim from the hand (trigger stays the trigger)

LT still throws, but the projectile starts at the tracked hand and follows it.

1. New script `integrations/Roomscale/BatarangHandThrow.cs`, a `[Script]` with
   `[Redirect]` on `RBatarang.SpawnBatarangProjectile`.
2. Read the throwing hand with the existing `akvr_arm_ik_read_calibrated_grip_v4`
   export (world-space grip, as `ArmIkProbe` already does). Use the same
   `Generation` freshness check as `CapeGrab`.
3. Pick the hand: the game's `bone` choice alternates. Use
   `Gundummy` -> right controller, `Gundummy02` -> left controller, and verify the
   mapping in the headset. Later stages can force the side.
4. Replace the arguments:
   - `launch` = grip position plus a small forward offset (clear the hand mesh).
   - `dir` = grip forward axis (Stage 1) or hand velocity (Stage 2).
   - `targetPos` = `launch + dir * range` when `target` is none.
   - When `target` is a valid enemy, keep the game's `target` and `targetPos`
     (keeps auto-lock and combat reactions) unless the hand direction is more
     than about 35 degrees away from it, in which case drop the target.
5. Also update `self.AimLocation` / `self.AimDirection` before calling the
   original, so `ThrowGadget` warns the right enemies.
6. Fallback: no fresh grip pose, IK drive off, Batmobile or cutscene -> call the
   original unchanged. A setting `BatarangHandThrow=0|1` in `akvr_settings.ini`
   (default 0 until headset acceptance).

### Stage 2: throw gesture

A flick of the hand fires the batarang without pressing LT.

1. Native detector `src/input/batarang_throw.h`, shaped like `CapeGlide`. It reads
   `InputSnapshot` hand poses each frame and keeps about 100 ms of positions.
2. Trigger: grip held, hand moves forward from at or above the shoulder, and the
   horizontal speed passes about 2.5 m/s for at least two frames. Then a
   cooldown of 250 ms. The detector reports the hand side and the release velocity.
3. `gameplay_pad.h` synthesizes one LT tap (press about 2 frames) on detection,
   which reuses the stock quick-throw path, combo and ammo. Rapid flicks inside the
   combo window chain like tapping.
4. Publish the throw (side, velocity, tick) through a new
   `akvr_batarang_throw_read` export. `BatarangHandThrow.cs` uses that velocity
   as `dir` and forces the matching hand instead of the alternating one.
5. Holding LT (aimed mode) keeps working as in Stage 1, aimed by the hand.

### Stage 3 (optional): polish

- Overhand vs. sidearm flick sets `mirror` and the throw anim side.
- Haptic pulse on release.
- Remote-controlled batarang (`RBatarang_Controllable`) steered by hand roll.

## Open questions to answer with one more capture

Extend the probe (filter `AttachToBelt` noise, keep the rest) and record:

1. Throws at enemies, including multi-enemy quick throws: the values of `target`
   and `targetPos`, and whether `InformTargetOfThrow` returns True.
2. Turning while throwing: whether `dir` follows the camera or the pawn.
3. Does the projectile honor a `dir` and `targetPos` that disagree with the
   animation? (Test in Stage 1 with a fixed 45-degree offset.)
4. Which controller matches which bone (`Gundummy` vs `Gundummy02`) in first person.

## Acceptance

- Offline: compiles with the installed script set (`Combined.csproj`).
- In game, flat: LT throws are unchanged with the setting off.
- Headset: throws leave the visible hand and land where the hand points, within
  about 1 m at 10 m; enemy throws still stun; the three-throw combo still chains.

## Deployment

Copy only `BatarangHandThrow.cs` (Stage 1) the same way as the probe, with a
hash record under `installation-backups`. Stage 2 also needs the runtime
`dinput8.dll` rebuilt from `builds/current` and installed as `dinput8Hooked.dll`.
Rebuild it from the combined source so other chats' changes stay in.
