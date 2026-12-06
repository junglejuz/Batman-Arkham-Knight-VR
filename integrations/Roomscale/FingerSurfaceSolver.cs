using System;
using System.Collections.Generic;
using System.Numerics;

namespace AKVRRoomscale;

// Phase 2: Anatomical finger surface adaptation.
// Solves single-curl flexion/extension bends around each joint's calibrated anatomical hinge axis
// against world surface planes, self-body capsules, nearby character capsules, and the opposite hand.
// All units are UE3 centimeters; angles are in radians internally and exposed in radians.
internal sealed class FingerSurfaceSolver
{
    private const float DegToRad = MathF.PI / 180f;
    private const float SkinMarginCm = 0.22f;
    private const float ContactTolCm = 0.15f;
    private const float MaxAngularSpeedRad = 6.0f;

    // Anatomical ROM limits (radians from straight finger; positive = flexion toward palm).
    // Finger order matches HandFingerRig: 0=Thumb, 1=Index, 2=Middle, 3=Ring, 4=Little.
    internal static readonly float[,] LoRad =
    {
        { 0f, -10f * DegToRad, -20f * DegToRad },   // Thumb (CMC fixed, MCP, IP)
        { -30f * DegToRad, -8f * DegToRad, -20f * DegToRad }, // Index
        { -30f * DegToRad, -8f * DegToRad, -20f * DegToRad }, // Middle
        { -30f * DegToRad, -8f * DegToRad, -20f * DegToRad }, // Ring
        { -30f * DegToRad, -8f * DegToRad, -20f * DegToRad }, // Little
    };

    internal static readonly float[,] HiRad =
    {
        { 0f, 55f * DegToRad, 80f * DegToRad },     // Thumb
        { 90f * DegToRad, 105f * DegToRad, 85f * DegToRad },  // Index
        { 90f * DegToRad, 105f * DegToRad, 85f * DegToRad },  // Middle
        { 90f * DegToRad, 105f * DegToRad, 85f * DegToRad },  // Ring
        { 90f * DegToRad, 110f * DegToRad, 85f * DegToRad },  // Little
    };

    // Armored gauntlet finger segment radii (cm).
    private static readonly float[,] SegmentRadiusCm =
    {
        { 0.0f, 1.10f, 0.95f },
        { 1.05f, 0.90f, 0.78f },
        { 1.05f, 0.90f, 0.78f },
        { 1.00f, 0.85f, 0.72f },
        { 0.92f, 0.78f, 0.68f },
    };

    // Per-finger kinematics in wrist-local space.
    internal struct FingerChainInput
    {
        public Vector3 BasePos;         // Knuckle/CMC position in wrist space (cm)
        public Quaternion BaseRot;      // Parent orientation in wrist space
        public Vector3 Seg0, Seg1, Seg2;// Local bone translations to next joint / fingertip (cm)
        public Quaternion Q0, Q1, Q2;   // Current local rotations from HandFingerRig (before contact bend)
        public Vector3 Axis0, Axis1, Axis2; // Anatomical flexion hinge axis in each bone's local frame
        public float Flex0, Flex1, Flex2;   // Current flexion from straight finger (radians)
        public bool Moves0, Moves1, Moves2;
    }

    internal struct HandInput
    {
        public Vector3 WristPos;
        public Quaternion WristRot;
        public Vector3 PalmFacingWorld; // Unit vector pointing out of the palm face (flexion side)
        public Vector3 PalmForwardWorld; // Unit vector from wrist toward middle knuckle
        public float Scale;
        public bool Touching;
        public bool Gripping;
        public bool HoldingEdge;
        public FingerChainInput F0, F1, F2, F3, F4;

        public readonly FingerChainInput GetFinger(int index) => index switch
        {
            0 => F0, 1 => F1, 2 => F2, 3 => F3, _ => F4
        };
    }

    private readonly float[,,] _shown = new float[2, 5, 3];
    private readonly float[,,] _shownVel = new float[2, 5, 3];
    private readonly float[,,] _lastFlex = new float[2, 5, 3];
    private readonly bool[] _hasLastFlex = new bool[2];
    private readonly long[] _lastTick = new long[2];

    // Reusable scratch buffer for combined obstacles during a solve pass.
    private readonly List<HandPhysicsGeometry.Capsule> _capsules = new(72);

    internal void Reset(int side)
    {
        for (int f = 0; f < 5; ++f)
        for (int j = 0; j < 3; ++j)
        {
            _shown[side, f, j] = 0f;
            _shownVel[side, f, j] = 0f;
            _lastFlex[side, f, j] = 0f;
        }
        _hasLastFlex[side] = false;
        _lastTick[side] = 0;
    }

    internal void ResetAll()
    {
        Reset(0);
        Reset(1);
    }

    // Solve all 5 fingers (15 joints) for one hand.
    // Outputs per-joint hinge bend deltas in radians into `outBends` (length 15, indexed f*3 + j),
    // and optionally emits the solved world-space finger capsules into `outFingerCapsules` (max 14).
    internal bool SolveHand(int side, in HandInput input,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes,
        IReadOnlyList<HandPhysicsGeometry.Capsule> selfCapsules,
        IReadOnlyList<HandPhysicsGeometry.Capsule> characterCapsules,
        IReadOnlyList<HandPhysicsGeometry.Capsule> otherHandCapsules,
        long now, Span<float> outBends, Span<HandPhysicsGeometry.Capsule> outFingerCapsules, out int outCapsuleCount)
    {
        outBends.Clear();
        outCapsuleCount = 0;
        if (!HandPhysicsGeometry.IsFinite(input.WristPos))
        {
            Reset(side);
            return false;
        }

        float dt = _lastTick[side] > 0 ? Math.Clamp((now - _lastTick[side]) / 1000f, 0.004f, 0.05f) : 0.011f;
        _lastTick[side] = now;
        _capsules.Clear();
        byte sideBit = (byte)(1 << side);
        for (int i = 0; i < selfCapsules.Count; ++i)
            if ((selfCapsules[i].SideMask & sideBit) != 0) AddNearby(selfCapsules[i], input.WristPos, input.Scale);
        for (int i = 0; i < characterCapsules.Count; ++i)
            AddNearby(characterCapsules[i], input.WristPos, input.Scale);
        for (int i = 0; i < otherHandCapsules.Count; ++i)
            AddNearby(otherHandCapsules[i], input.WristPos, input.Scale);

        bool hasObstacles = planes.Count > 0 || _capsules.Count > 0;
        bool palmOn = hasObstacles && HandPhysicsGeometry.Unit(input.PalmFacingWorld, out var facing) &&
            IsPalmOn(in input, facing, planes, _capsules);

        bool anyBend = false;
        int ownerId = side == 0 ? HandPhysicsGeometry.LeftHandOwnerId : HandPhysicsGeometry.RightHandOwnerId;
        byte otherMask = (byte)(side == 0 ? 2 : 1);
        Span<float> yield = stackalloc float[3];
        Span<float> target = stackalloc float[3];
        Span<float> shown = stackalloc float[3];
        Span<float> lo = stackalloc float[3];
        Span<float> hi = stackalloc float[3];
        Span<float> flex = stackalloc float[3];
        Span<Vector3> joints = stackalloc Vector3[4];
        for (int f = 0; f < 5; ++f)
        {
            var chain = input.GetFinger(f);
            flex[0] = chain.Flex0;
            flex[1] = chain.Flex1;
            flex[2] = chain.Flex2;
            // Presets can start outside the contact range. Preserve that pose and only allow correction toward the range.
            lo[0] = chain.Moves0 ? MathF.Min(0f, LoRad[f, 0] - flex[0]) : 0f;
            lo[1] = chain.Moves1 ? MathF.Min(0f, LoRad[f, 1] - flex[1]) : 0f;
            lo[2] = chain.Moves2 ? MathF.Min(0f, LoRad[f, 2] - flex[2]) : 0f;
            hi[0] = chain.Moves0 ? MathF.Max(0f, HiRad[f, 0] - flex[0]) : 0f;
            hi[1] = chain.Moves1 ? MathF.Max(0f, HiRad[f, 1] - flex[1]) : 0f;
            hi[2] = chain.Moves2 ? MathF.Max(0f, HiRad[f, 2] - flex[2]) : 0f;
            yield.Clear();
            if (hasObstacles)
                YieldFinger(f, in chain, in input, planes, _capsules, lo, hi, yield);

            yield.CopyTo(target);
            if (palmOn && (f != 0 || input.HoldingEdge))
            {
                PoseFingerWorld(chain, input.WristPos, input.WristRot, input.Scale, yield, joints);
                float padRadius = SegmentRadiusCm[f, 2] * input.Scale;
                Vector3 pad = joints[3] + input.PalmFacingWorld * (1.5f * input.Scale);
                if (!PadSupported(pad, padRadius, input.PalmFacingWorld, planes, _capsules))
                {
                    ReadOnlySpan<float> drape = input.Gripping ? [0.28f, 0.68f, 0.48f] : [0.10f, 0.36f, 0.28f];
                    for (int j = 0; j < 3; ++j)
                        target[j] = Math.Clamp(yield[j] + drape[j], lo[j], hi[j]);
                    LimitWrap(f, in chain, in input, planes, _capsules, yield, target);
                }
            }

            for (int j = 0; j < 3; ++j)
            {
                ref float value = ref _shown[side, f, j];
                ref float velocity = ref _shownVel[side, f, j];
                if (_hasLastFlex[side] && value < 0f && flex[j] < _lastFlex[side, f, j])
                {
                    value = MathF.Min(0f, value + _lastFlex[side, f, j] - flex[j]);
                    velocity = value == 0f ? 0f : MathF.Max(velocity, 0f);
                }
                _lastFlex[side, f, j] = flex[j];
                float tau = MathF.Abs(target[j]) > MathF.Abs(value) ? 0.035f : 0.070f;
                HandPhysicsGeometry.DampedStep(ref value, ref velocity, target[j], 1f / tau, dt, MaxAngularSpeedRad);
                shown[j] = Math.Clamp(value, lo[j], hi[j]);
                if (MathF.Abs(shown[j]) < 1e-4f && MathF.Abs(target[j]) < 1e-4f)
                    shown[j] = 0f;
            }

            // A newly pressed surface can overtake the damped pose. Use the collision solution immediately.
            if (hasObstacles && FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, shown, planes, _capsules) >
                MathF.Max(SkinMarginCm + ContactTolCm,
                    FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, yield, planes, _capsules) + 0.02f))
            {
                yield.CopyTo(shown);
                for (int j = 0; j < 3; ++j)
                    _shownVel[side, f, j] = 0f;
            }

            for (int j = 0; j < 3; ++j)
            {
                _shown[side, f, j] = shown[j];
                if (shown[j] == 0f && target[j] == 0f) _shownVel[side, f, j] = 0f;
                outBends[f * 3 + j] = shown[j];
                anyBend |= shown[j] != 0f;
            }

            // Cosmetic drape and its easing do not enter either hand's collision geometry.
            if (outCapsuleCount < outFingerCapsules.Length)
            {
                PoseFingerWorld(chain, input.WristPos, input.WristRot, input.Scale, yield, joints);
                for (int j = f == 0 ? 1 : 0; j < 3 && outCapsuleCount < outFingerCapsules.Length; ++j)
                    outFingerCapsules[outCapsuleCount++] = new HandPhysicsGeometry.Capsule(
                        joints[j], joints[j + 1], SegmentRadiusCm[f, j] * input.Scale, ownerId, otherMask);
            }
        }

        _hasLastFlex[side] = true;
        return anyBend;
    }

    private void AddNearby(in HandPhysicsGeometry.Capsule capsule, Vector3 wrist, float scale)
    {
        float reach = 25f * scale + capsule.Radius;
        if (Vector3.DistanceSquared(wrist, HandPhysicsGeometry.ClosestPointOnSegment(wrist, capsule.A, capsule.B)) <= reach * reach)
            _capsules.Add(capsule);
    }

    private static bool PadSupported(Vector3 pad, float radius, Vector3 facing,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules)
    {
        for (int i = 0; i < planes.Count; ++i)
            if (Vector3.Dot(facing, planes[i].Normal) < -0.25f &&
                Vector3.Dot(pad - planes[i].Point, planes[i].Normal) >= -radius &&
                HandPhysicsGeometry.SphereVsPlane(pad, radius, planes[i]).Hit)
                return true;
        for (int i = 0; i < capsules.Count; ++i)
        {
            var contact = HandPhysicsGeometry.SphereVsCapsule(pad, radius, capsules[i]);
            if (contact.Hit && Vector3.Dot(facing, contact.PushOutNormal) < -0.25f) return true;
        }
        return false;
    }

    private static void YieldFinger(int f, in FingerChainInput chain, in HandInput input,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules,
        ReadOnlySpan<float> lo, ReadOnlySpan<float> hi, Span<float> bends)
    {
        const float limit = SkinMarginCm + ContactTolCm;
        float depth = FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, bends, planes, capsules);
        if (depth <= limit) return;

        // Start at the pad. Move joints closer to the palm when distal motion cannot clear the contact.
        for (int j = 2; j >= 0; --j)
        {
            float start = bends[j];
            float best = start;
            float bestDepth = depth;
            for (int step = 1; step <= 8; ++step)
            {
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    float end = sign < 0 ? lo[j] : hi[j];
                    if (end == start) continue;
                    float candidate = start + (end - start) * (step / 8f);
                    bends[j] = candidate;
                    float candidateDepth = FingerDepth(f, chain, input.WristPos, input.WristRot,
                        input.Scale, bends, planes, capsules);
                    if (candidateDepth <= limit)
                    {
                        float clear = candidate;
                        float blocked = candidate - (end - start) / 8f;
                        for (int iteration = 0; iteration < 5; ++iteration)
                        {
                            bends[j] = (clear + blocked) * 0.5f;
                            if (FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, bends, planes, capsules) <= limit)
                                clear = bends[j];
                            else
                                blocked = bends[j];
                        }
                        bends[j] = clear;
                        return;
                    }
                    if (candidateDepth + 0.001f < bestDepth)
                    {
                        bestDepth = candidateDepth;
                        best = candidate;
                    }
                }
            }
            bends[j] = best;
            depth = bestDepth;
        }
    }

    private static void LimitWrap(int f, in FingerChainInput chain, in HandInput input,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules,
        ReadOnlySpan<float> yield, Span<float> target)
    {
        const float limit = SkinMarginCm + ContactTolCm;
        if (FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, yield, planes, capsules) > limit)
        {
            yield.CopyTo(target);
            return;
        }

        // Stop on the first blocking pose even if the final pose could reach the other side of a thin surface.
        Span<float> sample = stackalloc float[3];
        float allowed = 0f;
        for (int step = 1; step <= 8; ++step)
        {
            float fraction = step / 8f;
            for (int j = 0; j < 3; ++j) sample[j] = yield[j] + (target[j] - yield[j]) * fraction;
            if (FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, sample, planes, capsules) > limit)
                break;
            allowed = fraction;
        }
        for (int j = 0; j < 3; ++j) target[j] = yield[j] + (target[j] - yield[j]) * allowed;
    }

    private static bool IsPalmOn(in HandInput input, Vector3 facing,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules)
    {
        if (!HandPhysicsGeometry.Unit(input.PalmForwardWorld, out var forward)) return false;
        float scale = input.Scale;
        Vector3 center = input.WristPos + forward * (4.5f * scale);
        float reach = input.Touching ? 1.75f : 0.75f;
        return PadSupported(center + facing * (reach * scale), 3.2f * scale, facing, planes, capsules);
    }

    internal static void PoseFingerWorld(in FingerChainInput c, Vector3 wristPos, Quaternion wristRot, float scale,
        ReadOnlySpan<float> bends, Span<Vector3> joints)
    {
        Vector3 p = wristPos + Vector3.Transform(c.BasePos * scale, wristRot);
        Quaternion q = Quaternion.Normalize(wristRot * c.BaseRot);

        Quaternion q0 = c.Q0 * Quaternion.CreateFromAxisAngle(c.Axis0, bends[0]);
        q = Quaternion.Normalize(q * q0);
        joints[0] = p;
        p += Vector3.Transform(c.Seg0 * scale, q);

        Quaternion q1 = c.Q1 * Quaternion.CreateFromAxisAngle(c.Axis1, bends[1]);
        q = Quaternion.Normalize(q * q1);
        joints[1] = p;
        p += Vector3.Transform(c.Seg1 * scale, q);

        Quaternion q2 = c.Q2 * Quaternion.CreateFromAxisAngle(c.Axis2, bends[2]);
        q = Quaternion.Normalize(q * q2);
        joints[2] = p;
        joints[3] = p + Vector3.Transform(c.Seg2 * scale, q);
    }

    private static float FingerDepth(int f, in FingerChainInput c, Vector3 wristPos, Quaternion wristRot, float scale,
        ReadOnlySpan<float> bends, IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes,
        IReadOnlyList<HandPhysicsGeometry.Capsule> capsules)
    {
        Span<Vector3> joints = stackalloc Vector3[4];
        PoseFingerWorld(c, wristPos, wristRot, scale, bends, joints);
        float deepest = 0f;

        for (int j = 0; j < 3; ++j)
        {
            if (f == 0 && j == 0) continue; // Thumb metacarpal sits in the palm.
            float r = SegmentRadiusCm[f, j] * scale + SkinMarginCm;
            var seg = new HandPhysicsGeometry.Capsule(joints[j], joints[j + 1], r);

            for (int i = 0; i < planes.Count; ++i)
            {
                var hit = HandPhysicsGeometry.CapsuleVsPlane(seg, planes[i]);
                if (hit.Hit && hit.Depth > deepest) deepest = hit.Depth;
            }
            for (int i = 0; i < capsules.Count; ++i)
            {
                // Both hands' fingers yield to each other, so each keeps only half the skin margin
                // and touching pads meet instead of curling away from a doubled gap.
                float margin = capsules[i].OwnerId is HandPhysicsGeometry.LeftHandOwnerId or HandPhysicsGeometry.RightHandOwnerId
                    ? -0.5f * SkinMarginCm : 0f;
                var hit = HandPhysicsGeometry.CapsuleVsCapsule(seg, capsules[i], margin);
                if (hit.Hit && hit.Depth > deepest) deepest = hit.Depth;
            }
        }
        return deepest;
    }
}
