using System;
using System.Collections.Generic;
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace AKVRRoomscale;

// Phase 4: Character (NPC) capsule generation for hand/finger surface collision,
// plus weighted ragdoll limb grabbing for unconscious/ragdolled enemies.
internal sealed class CharacterContactGrab
{
    private const float ScanRadiusCm = 185f;
    private const float GrabRadiusCm = 16f;
    private const float TearDistanceCm = 55f;
    private const float GrabThreshold = 0.72f;
    private const float ReleaseThreshold = 0.35f;
    private const float MaxPullSpeedCm = 900f;
    private const float WeightYieldFraction = 0.32f;
    private const int MaxCapsules = 48;

    private static readonly FName Pelvis = new("Bip01_Pelvis");
    private static readonly FName Spine2 = new("Bip01_Spine2");
    private static readonly FName Neck = new("Bip01_Neck");
    private static readonly FName Head = new("Bip01_Head");
    private static readonly FName LUpperArm = new("Bip01_L_UpperArm");
    private static readonly FName LForearm = new("Bip01_L_Forearm");
    private static readonly FName LHand = new("Bip01_L_Hand");
    private static readonly FName RUpperArm = new("Bip01_R_UpperArm");
    private static readonly FName RForearm = new("Bip01_R_Forearm");
    private static readonly FName RHand = new("Bip01_R_Hand");
    private static readonly FName LThigh = new("Bip01_L_Thigh");
    private static readonly FName LCalf = new("Bip01_L_Calf");
    private static readonly FName RThigh = new("Bip01_R_Thigh");
    private static readonly FName RCalf = new("Bip01_R_Calf");

    private static readonly FName[] GrabbableBones =
    [
        LHand, RHand, LForearm, RForearm, Head, Spine2, LCalf, RCalf
    ];

    private sealed class RagdollHold
    {
        public Pawn? TargetPawn;
        public SkeletalMeshComponent? Mesh;
        public FName BoneName;
        public Vector3 LocalAnchor;
        public long LastTick;
    }

    private readonly List<HandPhysicsGeometry.Capsule> _capsules = new(MaxCapsules);
    private readonly List<Pawn> _nearbyPawns = new(12);
    private readonly RagdollHold?[] _holds = new RagdollHold?[2];
    private readonly bool[] _wasGripping = new bool[2];

    internal IReadOnlyList<HandPhysicsGeometry.Capsule> Capsules => _capsules;
    internal bool IsHolding(int side) => _holds[side] != null;

    internal void ReleaseAll()
    {
        _holds[0] = null;
        _holds[1] = null;
        _capsules.Clear();
        _nearbyPawns.Clear();
    }

    internal void Release(int side) => _holds[side] = null;

    // Scan nearby characters and emit world-space skeletal capsule proxies for hand & finger collision.
    internal void RefreshCapsules(RPawnPlayerAnim player)
    {
        _capsules.Clear();
        _nearbyPawns.Clear();

        if (player.WorldInfo is not { IsValid: true } world) return;
        Vector3 playerPos = player.Location;
        if (!HandPhysicsGeometry.IsFinite(playerPos)) return;

        float maxDistSq = ScanRadiusCm * ScanRadiusCm;
        int guard = 0;
        for (var p = world.PawnList; p != null && p.IsValid && guard++ < 128; p = p.NextPawn)
        {
            if (p.Ptr == player.Ptr || p.bHidden) continue;
            Vector3 loc = p.Location;
            if (!HandPhysicsGeometry.IsFinite(loc) || Vector3.DistanceSquared(loc, playerPos) > maxDistSq) continue;
            if (p.Mesh is not { IsValid: true } mesh) continue;

            _nearbyPawns.Add(p);
            int ownerId = (int)(p.Ptr & 0x7FFFFFFF);
            EmitCharacterCapsules(mesh, ownerId);
            if (_capsules.Count >= MaxCapsules) break;
        }
    }

    // Update ragdoll limb grabbing and apply subtle weight-yield pull onto `handPos` when carrying a heavy limb.
    internal void UpdateGrab(
        Span<Vector3> handPos, ReadOnlySpan<Quaternion> handRot,
        ReadOnlySpan<float> gripValues, ReadOnlySpan<bool> eligible, long now)
    {
        for (int side = 0; side < 2; ++side)
        {
            bool gripping = gripValues[side] >= (_wasGripping[side] ? ReleaseThreshold : GrabThreshold);
            bool freshPress = gripping && !_wasGripping[side];
            _wasGripping[side] = gripping;

            if (!eligible[side])
            {
                _holds[side] = null;
                continue;
            }

            if (_holds[side] != null)
            {
                if (!gripping)
                {
                    _holds[side] = null;
                    continue;
                }
                DriveRagdollHold(side, _holds[side]!, ref handPos[side], handRot[side], now);
            }
            else if (freshPress && HandPhysicsGeometry.IsFinite(handPos[side]))
            {
                TryGrabRagdoll(side, handPos[side], handRot[side], now);
            }
        }
    }

    private void TryGrabRagdoll(int side, Vector3 wristPos, Quaternion wristRot, long now)
    {
        float bestDistSq = GrabRadiusCm * GrabRadiusCm;
        Pawn? bestPawn = null;
        SkeletalMeshComponent? bestMesh = null;
        FName bestBone = default;
        Vector3 bestBonePos = default;

        for (int i = 0; i < _nearbyPawns.Count; ++i)
        {
            var p = _nearbyPawns[i];
            if (!p.IsValid || p.Mesh is not { IsValid: true } mesh) continue;
            bool isRagdoll = p.Physics == Actor.EPhysics.PHYS_RigidBody || mesh.PhysicsWeight > 0.5f;
            if (!isRagdoll) continue;

            for (int b = 0; b < GrabbableBones.Length; ++b)
            {
                if (!TryBonePos(mesh, GrabbableBones[b], out var pos)) continue;
                float dSq = Vector3.DistanceSquared(wristPos, pos);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestPawn = p;
                    bestMesh = mesh;
                    bestBone = GrabbableBones[b];
                    bestBonePos = pos;
                }
            }
        }

        if (bestPawn == null || bestMesh == null) return;
        ImportedPosePreview.ReleaseLandingForGrab(bestPawn);
        Quaternion invHand = Quaternion.Conjugate(wristRot);
        _holds[side] = new RagdollHold
        {
            TargetPawn = bestPawn,
            Mesh = bestMesh,
            BoneName = bestBone,
            LocalAnchor = Vector3.Transform(bestBonePos - wristPos, invHand),
            LastTick = now,
        };
    }

    private void DriveRagdollHold(int side, RagdollHold hold, ref Vector3 handPos, Quaternion handRot, long now)
    {
        if (hold.TargetPawn is not { IsValid: true } pawn ||
            hold.Mesh is not { IsValid: true } mesh ||
            (pawn.Physics != Actor.EPhysics.PHYS_RigidBody && mesh.PhysicsWeight <= 0.3f) ||
            !TryBonePos(mesh, hold.BoneName, out var bonePos))
        {
            _holds[side] = null;
            return;
        }

        float dt = hold.LastTick > 0 ? Math.Clamp((now - hold.LastTick) / 1000f, 0.004f, 0.05f) : 0.011f;
        hold.LastTick = now;

        Vector3 targetPos = handPos + Vector3.Transform(hold.LocalAnchor, handRot);
        Vector3 gap = targetPos - bonePos;
        float dist = gap.Length();
        if (dist > TearDistanceCm)
        {
            _holds[side] = null;
            return;
        }

        // Steer the ragdoll bone toward the hand with bounded velocity-change impulse.
        Vector3 desiredVel = gap / dt;
        float sp = desiredVel.Length();
        if (sp > MaxPullSpeedCm) desiredVel *= MaxPullSpeedCm / sp;

        try
        {
            mesh.WakeRigidBody(hold.BoneName);
            mesh.AddImpulse(desiredVel * 0.45f, bonePos, hold.BoneName, bVelChange: true, bAffectAllBodies: false);
        }
        catch
        {
            _holds[side] = null;
            return;
        }

        // Subtle weighted hand yield so carrying a ragdoll limb feels weighty instead of weightless.
        if (dist > 1.0f)
            handPos -= gap * WeightYieldFraction;
    }

    private void EmitCharacterCapsules(SkeletalMeshComponent mesh, int ownerId)
    {
        bool hasPelvis = TryBonePos(mesh, Pelvis, out var pelvis);
        bool hasSpine2 = TryBonePos(mesh, Spine2, out var spine2);
        bool hasNeck = TryBonePos(mesh, Neck, out var neck);
        bool hasHead = TryBonePos(mesh, Head, out var head);

        if (hasPelvis && hasSpine2) AddCapsule(pelvis, spine2, 13.5f, ownerId);
        if (hasSpine2 && hasNeck) AddCapsule(spine2, neck, 12.5f, ownerId);
        if (hasHead) AddCapsule(head, head + Vector3.UnitZ * 8.5f, 10.5f, ownerId);

        if (TryBonePos(mesh, LUpperArm, out var lua) && TryBonePos(mesh, LForearm, out var lfa))
        {
            AddCapsule(lua, lfa, 5.8f, ownerId);
            if (TryBonePos(mesh, LHand, out var lh)) AddCapsule(lfa, lh, 4.6f, ownerId);
        }
        if (TryBonePos(mesh, RUpperArm, out var rua) && TryBonePos(mesh, RForearm, out var rfa))
        {
            AddCapsule(rua, rfa, 5.8f, ownerId);
            if (TryBonePos(mesh, RHand, out var rh)) AddCapsule(rfa, rh, 4.6f, ownerId);
        }
        if (TryBonePos(mesh, LThigh, out var lt) && TryBonePos(mesh, LCalf, out var lc))
            AddCapsule(lt, lc, 7.5f, ownerId);
        if (TryBonePos(mesh, RThigh, out var rt) && TryBonePos(mesh, RCalf, out var rc))
            AddCapsule(rt, rc, 7.5f, ownerId);
    }

    private void AddCapsule(Vector3 a, Vector3 b, float radius, int ownerId)
    {
        if (_capsules.Count >= MaxCapsules) return;
        if (Vector3.DistanceSquared(a, b) > 120f * 120f) return; // Guard invalid/collapsed bone positions.
        if (HandPhysicsGeometry.TryMakeCapsule(a, b, radius, ownerId, 3, out var cap))
            _capsules.Add(cap);
    }

    private static bool TryBonePos(SkeletalMeshComponent mesh, FName bone, out Vector3 pos)
    {
        try
        {
            pos = mesh.GetBoneLocation(bone, 0);
            return HandPhysicsGeometry.IsFinite(pos) && pos.LengthSquared() > 1f;
        }
        catch
        {
            pos = default;
            return false;
        }
    }
}
