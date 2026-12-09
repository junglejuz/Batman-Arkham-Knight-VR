using System;
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace AKVRRoomscale;

// Phase 3: Dynamic world-prop grabbing, velocity-driven single/two-hand carrying, and physical throwing.
// Strictly yields to gadgets, hip holsters, Batmobile, cape actions, and native combat/special moves.
internal sealed class WorldPropGrab
{
    private const float GrabThreshold = 0.72f;
    private const float ReleaseThreshold = 0.35f;
    private const float GrabRadiusCm = 14.0f;
    private const float MaxTearDistanceCm = 48.0f;
    private const float MinPropMass = 0.05f;
    private const float MaxPropMass = 120.0f;
    private const float EaseSeconds = 0.15f;
    private const float MaxCarrySpeedCm = 1800f;
    private const float MaxAngularRad = 32f;
    private const float ThrowBoost = 1.15f;
    private const int VelocitySamples = 5;

    private sealed class Hold
    {
        public Actor? Actor;
        public PrimitiveComponent? Component;
        public nint ComponentPtr;
        public Vector3 LocalPos;
        public Quaternion LocalRot = Quaternion.Identity;
        public Vector3 StartLocalPos;
        public Quaternion StartLocalRot = Quaternion.Identity;
        public float Elapsed;
        public long LastTick;
        public Vector3 LastHandPos;
        public Quaternion LastHandRot = Quaternion.Identity;
        public bool HasLastHand;
        public readonly Vector3[] VelHistory = new Vector3[VelocitySamples];
        public readonly Vector3[] AngHistory = new Vector3[VelocitySamples];
        public int HistoryIndex;
        public int HistoryCount;
    }

    private readonly Hold?[] _holds = new Hold?[2];
    private readonly bool[] _wasGripping = new bool[2];

    internal bool IsHolding(int side) => _holds[side] != null;
    internal nint HeldComponentPtr(int side) => _holds[side]?.ComponentPtr ?? 0;

    internal void ReleaseAll()
    {
        Release(0, Vector3.Zero, Vector3.Zero);
        Release(1, Vector3.Zero, Vector3.Zero);
    }

    internal void Release(int side) => Release(side, Vector3.Zero, Vector3.Zero);

    // Update prop grabbing and carrying for both hands.
    // `eligible[side]` is false when the hand owns a gadget, is in a holster/cape zone, or Batman is not on foot.
    internal void Update(RPawnPlayerAnim pawn,
        ReadOnlySpan<Vector3> handPos, ReadOnlySpan<Quaternion> handRot,
        ReadOnlySpan<float> gripValues, ReadOnlySpan<bool> eligible,
        Vector3 pawnVelocity, long now)
    {
        // 1. Handle grab/release transitions per hand.
        for (int side = 0; side < 2; ++side)
        {
            bool gripping = gripValues[side] >= (_wasGripping[side] ? ReleaseThreshold : GrabThreshold);
            bool freshPress = gripping && !_wasGripping[side];
            _wasGripping[side] = gripping;

            if (!eligible[side])
            {
                if (_holds[side] != null) Release(side, Vector3.Zero, Vector3.Zero);
                continue;
            }

            if (_holds[side] != null)
            {
                if (!gripping)
                {
                    ComputeThrowVelocity(_holds[side]!, pawnVelocity, out var linVel, out var angVel);
                    Release(side, linVel, angVel);
                }
            }
            else if (freshPress && HandPhysicsGeometry.IsFinite(handPos[side]))
            {
                TryGrab(side, pawn, handPos[side], handRot[side], now);
            }
        }

        // 2. Drive held rigid bodies (handles both single-hand and two-hand shared prop holds).
        bool sameProp = _holds[0] != null && _holds[1] != null &&
                        _holds[0]!.ComponentPtr == _holds[1]!.ComponentPtr;

        if (sameProp)
        {
            DriveTwoHanded(_holds[0]!, _holds[1]!, handPos[0], handRot[0], handPos[1], handRot[1], pawnVelocity, now);
        }
        else
        {
            for (int side = 0; side < 2; ++side)
            {
                if (_holds[side] != null)
                    DriveSingle(side, _holds[side]!, handPos[side], handRot[side], pawnVelocity, now);
            }
        }
    }

    private void TryGrab(int side, RPawnPlayerAnim pawn, Vector3 wristPos, Quaternion wristRot, long now)
    {
        if (!FindGrabbableProp(pawn, wristPos, wristRot, side, out var actor, out var comp)) return;
        var body = comp.BodyInstance;
        if (body == null || !body.IsValid) return;

        Vector3 bodyPos = body.GetUnrealWorldPosition();
        var fq = body.GetUnrealWorldOrientation();
        Quaternion bodyRot = NormalizeOrIdentity(new Quaternion(fq.X, fq.Y, fq.Z, fq.W));
        if (!HandPhysicsGeometry.IsFinite(bodyPos)) return;

        Quaternion invHand = Quaternion.Conjugate(wristRot);
        Vector3 localPos = Vector3.Transform(bodyPos - wristPos, invHand);
        Quaternion localRot = Quaternion.Normalize(invHand * bodyRot);

        // Keep grab offset close to the hand (if the prop's pivot is far, keep the actual surface grab offset).
        var hold = new Hold
        {
            Actor = actor,
            Component = comp,
            ComponentPtr = comp.Ptr,
            LocalPos = localPos,
            LocalRot = localRot,
            StartLocalPos = localPos,
            StartLocalRot = localRot,
            Elapsed = 0f,
            LastTick = now,
            LastHandPos = wristPos,
            LastHandRot = wristRot,
            HasLastHand = true,
        };

        // Suppress pawn-blocking collision while held so carrying an object never blocks Batman from walking forward.
        if (_holds[1 - side]?.ComponentPtr != comp.Ptr)
        {
            try
            {
                comp.WakeRigidBody();
                comp.SetRBCollidesWithChannel(PrimitiveComponent.ERBCollisionChannel.RBCC_Pawn, false);
            }
            catch { return; }
        }

        _holds[side] = hold;
    }

    private void DriveSingle(int side, Hold h, Vector3 handPos, Quaternion handRot, Vector3 pawnVel, long now)
    {
        if (h.Actor is not { IsValid: true } || h.Component is not { IsValid: true } comp ||
            comp.BodyInstance is not { IsValid: true } body)
        {
            Release(side, Vector3.Zero, Vector3.Zero);
            return;
        }

        float dt = h.LastTick > 0 ? Math.Clamp((now - h.LastTick) / 1000f, 0.004f, 0.05f) : 0.011f;
        h.LastTick = now;
        h.Elapsed = MathF.Min(EaseSeconds, h.Elapsed + dt);
        RecordHandVelocity(h, handPos, handRot, dt);

        float ease = EaseSeconds > 0f ? Math.Clamp(h.Elapsed / EaseSeconds, 0f, 1f) : 1f;
        Vector3 localP = Vector3.Lerp(h.StartLocalPos, h.LocalPos, ease);
        Quaternion localQ = Quaternion.Slerp(h.StartLocalRot, h.LocalRot, ease);

        Vector3 targetPos = handPos + Vector3.Transform(localP, handRot);
        Quaternion targetRot = Quaternion.Normalize(handRot * localQ);

        Vector3 currentPos = body.GetUnrealWorldPosition();
        var fq = body.GetUnrealWorldOrientation();
        Quaternion currentRot = NormalizeOrIdentity(new Quaternion(fq.X, fq.Y, fq.Z, fq.W));

        if (!HandPhysicsGeometry.IsFinite(currentPos) ||
            Vector3.DistanceSquared(currentPos, targetPos) > MaxTearDistanceCm * MaxTearDistanceCm)
        {
            Release(side, Vector3.Zero, Vector3.Zero);
            return;
        }

        ApplyCarryVelocities(comp, currentPos, currentRot, targetPos, targetRot, pawnVel, dt);
    }

    private void DriveTwoHanded(Hold h0, Hold h1,
        Vector3 handPos0, Quaternion handRot0, Vector3 handPos1, Quaternion handRot1,
        Vector3 pawnVel, long now)
    {
        if (h0.Actor is not { IsValid: true } || h0.Component is not { IsValid: true } comp ||
            comp.BodyInstance is not { IsValid: true } body)
        {
            ReleaseAll();
            return;
        }

        float dt = h0.LastTick > 0 ? Math.Clamp((now - h0.LastTick) / 1000f, 0.004f, 0.05f) : 0.011f;
        h0.LastTick = h1.LastTick = now;
        h0.Elapsed = MathF.Min(EaseSeconds, h0.Elapsed + dt);
        h1.Elapsed = MathF.Min(EaseSeconds, h1.Elapsed + dt);
        RecordHandVelocity(h0, handPos0, handRot0, dt);
        RecordHandVelocity(h1, handPos1, handRot1, dt);

        Vector3 target0 = handPos0 + Vector3.Transform(h0.LocalPos, handRot0);
        Vector3 target1 = handPos1 + Vector3.Transform(h1.LocalPos, handRot1);
        Quaternion rot0 = Quaternion.Normalize(handRot0 * h0.LocalRot);
        Quaternion rot1 = Quaternion.Normalize(handRot1 * h1.LocalRot);

        Vector3 targetPos = (target0 + target1) * 0.5f;
        Quaternion targetRot = Quaternion.Slerp(rot0, rot1, 0.5f);

        Vector3 currentPos = body.GetUnrealWorldPosition();
        var fq = body.GetUnrealWorldOrientation();
        Quaternion currentRot = NormalizeOrIdentity(new Quaternion(fq.X, fq.Y, fq.Z, fq.W));

        if (!HandPhysicsGeometry.IsFinite(currentPos) ||
            Vector3.DistanceSquared(currentPos, targetPos) > MaxTearDistanceCm * MaxTearDistanceCm)
        {
            ReleaseAll();
            return;
        }

        ApplyCarryVelocities(comp, currentPos, currentRot, targetPos, targetRot, pawnVel, dt);
    }

    private static void ApplyCarryVelocities(PrimitiveComponent comp,
        Vector3 currentPos, Quaternion currentRot, Vector3 targetPos, Quaternion targetRot,
        Vector3 pawnVel, float dt)
    {
        // Velocity-driven carry with locomotion feed-forward.
        Vector3 linVel = (targetPos - currentPos) / dt + pawnVel * 0.35f;
        float speed = linVel.Length();
        if (speed > MaxCarrySpeedCm) linVel *= MaxCarrySpeedCm / speed;

        Quaternion dq = targetRot * Quaternion.Conjugate(currentRot);
        if (dq.W < 0f) dq = new Quaternion(-dq.X, -dq.Y, -dq.Z, -dq.W);
        Vector3 vPart = new(dq.X, dq.Y, dq.Z);
        float vLen = vPart.Length();
        Vector3 angVel = Vector3.Zero;
        if (vLen > 1e-5f)
        {
            float angle = 2f * MathF.Atan2(vLen, dq.W);
            angVel = (vPart / vLen) * MathF.Min(angle / dt, MaxAngularRad);
        }

        try
        {
            comp.WakeRigidBody();
            comp.SetRBLinearVelocity(linVel, false);
            comp.SetRBAngularVelocity(angVel, false);
        }
        catch { }
    }

    private void Release(int side, Vector3 throwLinVel, Vector3 throwAngVel)
    {
        var h = _holds[side];
        if (h == null) return;
        _holds[side] = null;

        // Only restore pawn collision and apply throw velocity if the other hand isn't still holding the same prop.
        if (_holds[1 - side]?.ComponentPtr == h.ComponentPtr) return;
        if (h.Component is not { IsValid: true } comp) return;

        try
        {
            comp.SetRBCollidesWithChannel(PrimitiveComponent.ERBCollisionChannel.RBCC_Pawn, true);
            if (throwLinVel.LengthSquared() > 1f || throwAngVel.LengthSquared() > 0.01f)
            {
                comp.WakeRigidBody();
                comp.SetRBLinearVelocity(throwLinVel, false);
                comp.SetRBAngularVelocity(throwAngVel, false);
            }
        }
        catch { }
    }

    private static bool FindGrabbableProp(RPawnPlayerAnim pawn, Vector3 wristPos, Quaternion wristRot, int side,
        out Actor actor, out PrimitiveComponent component)
    {
        actor = null!;
        component = null!;
        Vector3 palmForward = Vector3.Transform(side == 0 ? Vector3.UnitX : -Vector3.UnitX, wristRot);
        Vector3 palmNormal = Vector3.Transform(side == 0 ? -Vector3.UnitZ : Vector3.UnitZ, wristRot);
        Vector3 palmCenter = wristPos + palmForward * 5.0f;

        Span<Vector3> probes =
        [
            palmCenter + palmNormal * GrabRadiusCm,
            palmCenter + palmForward * GrabRadiusCm,
            palmCenter - Vector3.UnitZ * GrabRadiusCm,
            palmCenter - palmNormal * (GrabRadiusCm * 0.6f),
        ];

        Vector3 extent = new(6.5f, 6.5f, 6.5f);
        float bestDistSq = float.MaxValue;
        Actor? bestActor = null;
        PrimitiveComponent? bestComp = null;

        for (int i = 0; i < probes.Length; ++i)
        {
            Actor? hit = pawn.Trace(out var hitLoc, out _, probes[i], palmCenter,
                BmSDK.Component.ECollisionFilter.COF_TraceActors, extent, out var info, 0);
            if (hit == null || !hit.IsValid || hit.Ptr == pawn.Ptr || hit is Pawn || hit is Vehicle) continue;
            if (hit is not KActor && hit is not RigidBodyBase) continue;
            var comp = info.HitComponent;
            if (comp == null || !comp.IsValid || comp.BodyInstance is not { IsValid: true }) continue;

            float mass = comp.GetRBMass();
            if (!float.IsFinite(mass) || mass < MinPropMass || mass > MaxPropMass) continue;

            float dSq = Vector3.DistanceSquared(palmCenter, hitLoc);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestActor = hit;
                bestComp = comp;
            }
        }

        if (bestActor == null || bestComp == null) return false;
        actor = bestActor;
        component = bestComp;
        return true;
    }

    private static void RecordHandVelocity(Hold h, Vector3 handPos, Quaternion handRot, float dt)
    {
        if (h.HasLastHand)
        {
            Vector3 v = (handPos - h.LastHandPos) / dt;
            Quaternion dq = handRot * Quaternion.Conjugate(h.LastHandRot);
            if (dq.W < 0f) dq = new Quaternion(-dq.X, -dq.Y, -dq.Z, -dq.W);
            Vector3 vp = new(dq.X, dq.Y, dq.Z);
            float vl = vp.Length();
            Vector3 w = vl > 1e-5f ? (vp / vl) * (2f * MathF.Atan2(vl, dq.W) / dt) : Vector3.Zero;

            h.VelHistory[h.HistoryIndex] = v;
            h.AngHistory[h.HistoryIndex] = w;
            h.HistoryIndex = (h.HistoryIndex + 1) % VelocitySamples;
            if (h.HistoryCount < VelocitySamples) ++h.HistoryCount;
        }
        h.LastHandPos = handPos;
        h.LastHandRot = handRot;
        h.HasLastHand = true;
    }

    private static void ComputeThrowVelocity(Hold h, Vector3 pawnVel, out Vector3 linVel, out Vector3 angVel)
    {
        if (h.HistoryCount == 0)
        {
            linVel = pawnVel;
            angVel = Vector3.Zero;
            return;
        }
        Vector3 sumV = Vector3.Zero, sumW = Vector3.Zero;
        for (int i = 0; i < h.HistoryCount; ++i)
        {
            sumV += h.VelHistory[i];
            sumW += h.AngHistory[i];
        }
        linVel = (sumV / h.HistoryCount) * ThrowBoost + pawnVel;
        angVel = sumW / h.HistoryCount;
        float sp = linVel.Length();
        if (sp > MaxCarrySpeedCm) linVel *= MaxCarrySpeedCm / sp;
        float aw = angVel.Length();
        if (aw > MaxAngularRad) angVel *= MaxAngularRad / aw;
    }

    private static Quaternion NormalizeOrIdentity(Quaternion q) =>
        q.LengthSquared() > 1e-4f ? Quaternion.Normalize(q) : Quaternion.Identity;
}
