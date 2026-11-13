# Reverse-engineering evidence register

This is an initial index and source audit, not a new runtime offset validation.
Do not interpret historical handoffs as current headset acceptance. Controller
observation adds no reverse-engineered offsets, memory layouts or game hooks.

## Executable identity

Observed 2026-11-09, installed `Binaries/Win64/BatmanAK.exe`:

- Size: 54,632,960 bytes.
- SHA-256: `2684b84dec2c31e5a00bff070b00ae41d4fed4fc4bade51e0d5bc64bfe1b83db`.
- Local path: `J:/Gaming/New folder/steamapps/common/Batman Arkham Knight/Binaries/Win64/BatmanAK.exe`.

The byte size matches the historical 2023-build note; that alone does not establish
signature uniqueness or ABI validity. Revalidate signatures after any game update.

## Camera observation and writes

Owning implementation: `src/camera.cpp`; historical evidence: [CAMERA_MAP.md](../CAMERA_MAP.md).

- Read signature: `0F 2E 83 70 05 00 00` (`ucomiss xmm0,[rbx+0x570]`).
  This is a mid-instruction-stream hook, not a callable function; RBX carries the
  camera object. The custom trampoline preserves the instruction/flags contract.
- Position-write signature: `89 83 74 05 00 00 8B 47`; FOV-write signature:
  `89 83 8C 05 00 00 48 8B 5C 24 30`. These are patch sites, not function APIs.
- Current source offsets: position float32 x/y/z at `0x574/0x578/0x57C`;
  pitch/yaw/roll int32 at `0x580/0x584/0x588`; FOV float32 degrees at `0x58C`.
  Rotators use 65,536 units/revolution. These fields are a partial view of a larger
  object, not a complete C++ struct declaration. `CameraView` is a copied diagnostic
  value, not an overlay of engine memory.
- The old camera-map table transposed pitch/yaw; it now matches current constants.
  The historical note reports unique signatures in July 2026. This milestone has
  not rescanned the installed executable or tested those hooks live.

## Batmobile script boundary

Owning implementation: `src/camera.cpp`, `src/late_camera_pose.h`;
integration contract: [FPVBatmobile README](../integrations/FPVBatmobile/README.md).

`akvr_script_camera_finalize(void* camera, int flags, float vehiclePitch,
float vehicleYaw, float vehicleRoll)` returns int and is an existing C-linkage
Windows x64 export (standard platform ABI; managed bridge must match).
Flags 0/1 distinguish script-replaced rotation from retained native battle-mode
head aim. Vehicle angles arrive in degrees and convert to engine rotator units.
Only AKVR's live camera is accepted, with bounds/finite-value guards.

The source treats LastFrameCameraCache as starting at `0x590`, with rotation at
`0x5A0/0x5A4/0x5A8`. This comes from the existing reflected Engine.Camera contract
and bridge source; it is not a newly measured struct layout. The bridge keeps this
history untracked while applying the HMD to the final POV. Offline composition and
restoration tests pass; actual entry/exit and vehicle behavior remain pending.

## Graphics, native module and external loader

- `src/hooks.cpp`: D3D11 Present/ResizeBuffers observation through the existing
  kiero/MinHook boundary. Standard COM interfaces, not game-memory struct overlays.
  Existing graphics-boundary test checks its isolated fixture, not in-game visuals.
- `src/akn_link.*`, `native/src/probe.cpp`, `native/src/akvr_module.h`: existing
  native-stereo callbacks/export discovery. Keep both runtime DLLs from compatible
  builds. See [native handoff](../native/HANDOFF.md) and
  [native notes](../native/NOTES.md) for legacy implementation evidence; their
  numerous engine/shader assumptions are not re-audited by this input milestone.
- [MOD_COMPATIBILITY.md](../MOD_COMPATIBILITY.md): UAL/BmSDK loading evidence,
  including BmSDK's documented Steam PreInit RVA `0x5B7220`. This is an external
  mod's hook, not a new AKVR target; no calling convention or binary validation is
  newly asserted here. Loader-fixture success does not prove CLR/game lifecycle.
- [CLAUDE_HANDOFF.md](../CLAUDE_HANDOFF.md), [GEO11_PLAN.md](../GEO11_PLAN.md),
  [native HUD plan](../native/HUD_REBUILD_PLAN.md) and archived `diagnostics/*.md`
  retain historical investigation context. Check current owning source before reuse.

## Required format for future discoveries

For each new game hook or struct record executable SHA-256/build, module-relative
RVA and/or unique signature with mask, expected instruction bytes and stolen span,
call ABI/register/stack ownership, field types/offsets/units, thread/lifetime,
ownership and write conditions, source evidence, failure behavior, and separate
offline/live verification dates. Mark unknowns explicitly. Do not promote guessed
offsets or a copied game struct into the input observation module.
