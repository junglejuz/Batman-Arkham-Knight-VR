# Real custom enemy reactions — research (2026-12-01)

**Goal:** make enemies in-game move the way the Enemy Reaction Tuner preview shows (flail, fold, tumble, get up),
instead of only picking one of Arkham Knight's built-in reaction animations.

## What the mod can do today

`MotionCombat` picks an `RDmgType_*` class (the game chooses and plays its own animation), then adds launch velocity,
a whole-mesh flip/lift and world slow-mo. It cannot move individual limbs, so the preview's arm and leg motion is
invented.

## Building blocks that already exist (proven in this repo)

| Capability | Where it is proven | What it gives enemies |
|---|---|---|
| Insert `SkelControlSingleBone` / `SkelControlLimb` into a live AnimTree from C# and drive `BoneRotation` + `ControlStrength` | `DirectHeadTracking.cs`, `HandFingerRig.cs`, `ArmIkProbe.cs` (Batman only) | Per-bone pose layered over the native animation, which is exactly what the preview draws |
| Native hook on the mesh skeletal-control init (`tools/arm_registration/observer.cpp`, `observe`) that calls C# **before** the engine builds its control cache | `ArmIkProbe.PrepareLimbs` | Runs for every mesh; only the C# side filters to Batman. Enemies very likely pass through the same entry point |
| Per-bone ragdoll impulses: `mesh.WakeRigidBody(bone)` + `mesh.AddImpulse(vel, pos, bone, bVelChange: true)` | `CharacterContactGrab.cs` (on knocked-out enemies) | Real physical tumbling / flips after a KO |

## APIs found in BmSDK, not yet used on enemies

- `AnimNodeSlot.PlayCustomAnim(name, rate, blendIn, blendOut, loop, override, start, end)` and `PlayCustomAnimByDuration`:
  play **any** sequence from the enemy's `AnimSets` by name (other moves' stumbles, flips and falls)
- `RPawnCharacter.PlayCustomAdditiveOverlay` / `PlayCustomGlobalAdditiveOverlay`: additive layering on top of the reaction
- `RPawnVillain.PlayHitReaction(FDamageInfo)`, `Pawn.InitRagdoll` / `TermRagdoll`, `SkeletalMeshComponent.PhysicsWeight`
- `AnimSet.Sequences`, `AnimSequence.SequenceName` / `SequenceLength`: list what each enemy can play

## Options

1. **Play other real Arkham Knight animations** (`PlayCustomAnim` in an enemy slot). Lowest effort and fully native
   quality. Limited to animations that exist in the enemy's sets. The tuner would get an "Animation" dropdown
   filled from the probe dump (no 3D preview of the real clip, only its name and length).
2. **Bone overlay** (inject `SkelControlSingleBone`s on spine, neck, clavicles, arms and thighs at enemy AnimTree init;
   drive them from the tuner's pose curves). Makes the preview's motion real. Needs C# registration on enemy meshes
   through the existing native callback, plus careful release on KO, ragdoll and despawn. Highest effort and risk.
3. **Ragdoll tumble** (switch to ragdoll on chosen hits and push chosen bones). Physical and convincing for heavy
   throws and the Batclaw slam. Only for knockdown/KO moments, because enemies can't easily recover from ragdoll.

Recommended order: 1 → 3 → 2. A mix is likely best: a native clip for the main motion, a ragdoll for big throws, and a
small bone overlay for exaggeration.

## Status (2026-12-01): option 1 built

- UModel (`-game=batman4`) exports every AnimSet from `Startup.upk` / `StartupPatch.upk` / `BmGame.upk` offline.
  The thug side of Batman's paired moves is `TG_BM_*` (Beatdown, Counter, BatClaw_Slam, Aerial, Takedown); generic
  reactions are in `TG_HitReaction`, `TG_Combat(_Knackered)`, `TG_Ragdoll_For_Code`.
- Export quirk: tracks Arkham Knight omits come out as zero position + identity rotation. Those bones must use the
  PSK bind pose (and non-root positions always come from the bind pose); non-root rotations are ActorX-conjugated.
- Thug bone names use underscores (`Bip01_Head`, `Bip01_Spine2`). `MotionCombat` still uses `Bip01-Head` /
  `Bip01-Spine2` for hit bones and the Batclaw chest point, so those lookups miss.
- `tools/EnemyReactionTuner/Extract-AkAnimations.bat` → `ak_anim_library.js` (203 clips) → tuner picker and preview.
  `EnemyAnimPlayer.cs` plays the chosen clip in-game.
- Live probe: thugs (`AnimTree_Generic.NormalCharacter`) have no AnimNodeSlots and no mesh AnimSets; Rocksteady plays
  one-shots as pose transitions. The player therefore arms the clip before `DamagedBy`, hooks that enemy's
  `RPawnCharacter.ChangePose` and puts the clip in `FCustomTransitionConfig.Config.CustomFullBodyAnim`. If no native
  `ChangePose` arrives within 220 ms, it calls `ChangePose` itself with the enemy's last seen stances. Every step is
  logged as `AKVR enemy anim: …` (deployed 18:03, not yet seen in the headset).

## Step 0: probe (done, needs one fight)

`integrations/Roomscale/EnemyAnimProbe.cs` (read-only, changes nothing in the game) writes
`Binaries\Win64\akvr_enemy_anim_dump.json` for up to 8 enemy types once combat starts. It records:
- animation sets with every sequence name and length
- slot nodes
- skeletal-control counts
- physics asset
- which bone spellings resolve

### Open questions the dump answers

- Do enemy AnimTrees have an `AnimNodeSlot` that `PlayCustomAnim` can use? (decides option 1)
- Are skeletal controls enabled on enemy meshes, and do they already have control lists? (decides option 2)
- Do `Bip01-Head` / `Bip01-Spine2` (used by `MotionCombat` for hit bones and the Batclaw rope) resolve, or only the
  underscore form `Bip01_Head`? If only the underscore form resolves, `hit.BoneName` and the chest-bone lookup in
  `MotionCombat` silently miss today.
