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
    private const long TouchMemoryMs = 100;
    private const long WrapHoldMs = 150;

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

    // Full wrap angles (radians): knuckle, middle, distal.
    private static readonly float[] WrapAngles = [1.10f, 1.50f, 0.90f];
    // Max passive hyperextension back-bend past straight (radians).
    private static readonly float[] BackAngles = [0.35f, 0.10f, 0.30f];
    // Fingertip squeeze adjustment when gripping a surface (radians).
    private static readonly float[] SqueezeAngles = [-0.20f, 0.60f, 0.35f];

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
        public Vector3 DesiredWristPos;
        public Vector3 PalmFacingWorld; // Unit vector pointing out of the palm face (flexion side)
        public Vector3 PalmForwardWorld; // Unit vector from wrist toward middle knuckle
        public float Scale;
        public bool Touching;
        public bool OnWorld;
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
    private readonly long[] _touchedAt = new long[2];
    private readonly long[] _wrapUntil = new long[2];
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
        _touchedAt[side] = 0;
        _wrapUntil[side] = 0;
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

        float dt = _lastTick[side] > 0 ? Math.Clamp((now - _lastTick[side]) / 1000f, 0.004f, 0.05f) : 0.011f;
        _lastTick[side] = now;

        // Gather all active capsules for this side.
        _capsules.Clear();
        byte sideBit = (byte)(1 << side);
        for (int i = 0; i < selfCapsules.Count; ++i)
            if ((selfCapsules[i].SideMask & sideBit) != 0)
                _capsules.Add(selfCapsules[i]);
        for (int i = 0; i < characterCapsules.Count; ++i)
            _capsules.Add(characterCapsules[i]);
        for (int i = 0; i < otherHandCapsules.Count; ++i)
            _capsules.Add(otherHandCapsules[i]);

        bool hasObstacles = planes.Count > 0 || _capsules.Count > 0;
        Span<float> want = stackalloc float[15];
        Span<float> wantOpen = stackalloc float[15];
        want.Clear();
        wantOpen.Clear();

        if (hasObstacles && HandPhysicsGeometry.IsFinite(input.WristPos))
        {
            Vector3 solveWristPos = input.WristPos;

            // 1. Palm-projection: advance test palm along tracking error (up to 5 cm) until palm box meets obstacle.
            Vector3 toDesired = input.DesiredWristPos - solveWristPos;
            float distToDesired = toDesired.Length();
            if (distToDesired > 0.2f)
            {
                float maxAdv = MathF.Min(distToDesired, 5.0f);
                Vector3 advVec = toDesired * (maxAdv / distToDesired);
                if (PalmDepth(solveWristPos, input.WristRot, input.PalmForwardWorld, side, planes, _capsules) <= ContactTolCm)
                {
                    const int steps = 6;
                    int hitStep = 0;
                    for (int s = 1; s <= steps; ++s)
                    {
                        if (PalmDepth(solveWristPos + advVec * (s / (float)steps), input.WristRot, input.PalmForwardWorld, side, planes, _capsules) > ContactTolCm)
                        {
                            hitStep = s;
                            break;
                        }
                    }
                    if (hitStep == 0)
                    {
                        solveWristPos += advVec;
                    }
                    else
                    {
                        float lo = (hitStep - 1) / (float)steps;
                        float hi = hitStep / (float)steps;
                        for (int it = 0; it < 4; ++it)
                        {
                            float mid = 0.5f * (lo + hi);
                            if (PalmDepth(solveWristPos + advVec * mid, input.WristRot, input.PalmForwardWorld, side, planes, _capsules) > ContactTolCm)
                                hi = mid;
                            else
                                lo = mid;
                        }
                        solveWristPos += advVec * lo;
                    }
                }
            }

            // 2. Palm-On detection with touch memory (100 ms) and wrap hysteresis (150 ms).
            if (input.Touching) _touchedAt[side] = now;
            bool recentlyTouched = now - _touchedAt[side] < TouchMemoryMs;
            bool palmOn = false;
            if (HandPhysicsGeometry.Unit(input.PalmFacingWorld, out var palmFacing))
            {
                palmOn = IsPalmOn(solveWristPos, input.WristRot, input.PalmForwardWorld, palmFacing, side, planes, _capsules, recentlyTouched);
                if (palmOn) _wrapUntil[side] = now + WrapHoldMs;
                else palmOn = now < _wrapUntil[side];
            }

            // 3. Solve each of the 5 fingers.
            for (int f = 0; f < 5; ++f)
            {
                var chain = input.GetFinger(f);
                bool thumbWrap = f == 0 && input.HoldingEdge;
                bool wrap = palmOn && (f != 0 || thumbWrap);
                float squeeze = input.Gripping && wrap && f != 0 ? 1f : 0f;
                SolveFinger(f, chain, solveWristPos, input.WristRot, input.Scale, planes, _capsules, wrap, squeeze,
                    want.Slice(f * 3, 3), wantOpen.Slice(f * 3, 3));
            }

            // 4. Back-of-hand press: knuckles/dorsum pressed on a surface gently straightens relaxed fingers up to 35%.
            if (!palmOn && input.OnWorld && HandPhysicsGeometry.Unit(input.PalmFacingWorld, out var facing))
            {
                Vector3 refused = input.WristPos - input.DesiredWristPos;
                float refusedLen = refused.Length();
                float backDot = refusedLen > 0.1f ? Vector3.Dot(refused, facing) / refusedLen : 0f;
                if (backDot > 0.5f && refusedLen > 0.4f)
                {
                    float k = 0.35f * Math.Clamp((refusedLen - 0.4f) / 4.0f, 0f, 1f) * Math.Clamp((backDot - 0.5f) / 0.3f, 0f, 1f);
                    for (int idx = 0; idx < 15; ++idx)
                        if (wantOpen[idx] < 0f)
                            want[idx] = MathF.Min(want[idx], wantOpen[idx] * k);
                }
            }
        }

        // 5. Animation-open compensation, critically damped easing, and immediate anti-penetration clamp.
        bool anyBend = false;
        int ownerId = side == 0 ? HandPhysicsGeometry.LeftHandOwnerId : HandPhysicsGeometry.RightHandOwnerId;
        byte otherMask = (byte)(side == 0 ? 2 : 1);
        Span<float> testF = stackalloc float[3];
        Span<Vector3> joints = stackalloc Vector3[4];

        for (int f = 0; f < 5; ++f)
        {
            var chain = input.GetFinger(f);
            Span<float> curFlex = [chain.Flex0, chain.Flex1, chain.Flex2];
            for (int j = 0; j < 3; ++j)
            {
                ref float v = ref _shown[side, f, j];
                ref float vel = ref _shownVel[side, f, j];

                // Open compensation: if controller/animation opened while we held a negative counter-bend,
                // reduce the negative bend immediately so fingers don't pop hyper-extended.
                if (_hasLastFlex[side] && v < 0f)
                {
                    float opened = _lastFlex[side, f, j] - curFlex[j];
                    if (opened > 0f)
                    {
                        v = MathF.Min(0f, v + opened);
                        vel = v == 0f ? 0f : MathF.Max(vel, 0f);
                    }
                }
                _lastFlex[side, f, j] = curFlex[j];

                float target = want[f * 3 + j];
                float tau = MathF.Abs(target) > MathF.Abs(v) ? 0.035f : 0.070f;
                HandPhysicsGeometry.DampedStep(ref v, ref vel, target, 1f / tau, dt, MaxAngularSpeedRad);
                if (MathF.Abs(v) < 1e-4f && MathF.Abs(target) < 1e-4f)
                {
                    v = 0f;
                    vel = 0f;
                }
            }

            // Immediate depenetration clamp if the smoothed finger is still inside an obstacle.
            if (hasObstacles && HandPhysicsGeometry.IsFinite(input.WristPos))
            {
                Span<float> shownF = [_shown[side, f, 0], _shown[side, f, 1], _shown[side, f, 2]];
                float inLimit = SkinMarginCm + 0.08f;
                float depthNow = FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, shownF, planes, _capsules);
                if (depthNow > inLimit)
                {
                    Span<float> targetF = want.Slice(f * 3, 3);
                    float depthTarget = FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, targetF, planes, _capsules);
                    if (depthTarget < depthNow)
                    {
                        float lo = 0f, hi = 1f;
                        for (int it = 0; it < 5; ++it)
                        {
                            float mid = 0.5f * (lo + hi);
                            for (int j = 0; j < 3; ++j) testF[j] = shownF[j] + (targetF[j] - shownF[j]) * mid;
                            if (FingerDepth(f, chain, input.WristPos, input.WristRot, input.Scale, testF, planes, _capsules) > inLimit)
                                lo = mid;
                            else
                                hi = mid;
                        }
                        for (int j = 0; j < 3; ++j)
                        {
                            _shown[side, f, j] = shownF[j] + (targetF[j] - shownF[j]) * hi;
                            _shownVel[side, f, j] = 0f;
                        }
                    }
                }
            }

            for (int j = 0; j < 3; ++j)
            {
                float bend = _shown[side, f, j];
                outBends[f * 3 + j] = bend;
                if (MathF.Abs(bend) > 1e-4f) anyBend = true;
            }

            // Emit final world-space finger capsules so the opposite hand can collide/wrap on them.
            if (outFingerCapsules.Length > 0 && HandPhysicsGeometry.IsFinite(input.WristPos))
            {
                Span<float> finalBends = [_shown[side, f, 0], _shown[side, f, 1], _shown[side, f, 2]];
                PoseFingerWorld(chain, input.WristPos, input.WristRot, input.Scale, finalBends, joints);
                for (int j = 0; j < 3; ++j)
                {
                    if (f == 0 && j == 0) continue; // Thumb metacarpal sits inside the palm.
                    if (outCapsuleCount < outFingerCapsules.Length)
                    {
                        outFingerCapsules[outCapsuleCount++] = new HandPhysicsGeometry.Capsule(
                            joints[j], joints[j + 1], SegmentRadiusCm[f, j], ownerId, otherMask);
                    }
                }
            }
        }

        _hasLastFlex[side] = true;
        return anyBend;
    }

    private static void SolveFinger(int f, in FingerChainInput c, Vector3 wristPos, Quaternion wristRot, float scale,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules,
        bool wrap, float squeeze, Span<float> outBend, Span<float> outOpen)
    {
        Span<float> lo = [LoRad[f, 0] - c.Flex0, LoRad[f, 1] - c.Flex1, LoRad[f, 2] - c.Flex2];
        Span<float> hi = [HiRad[f, 0] - c.Flex0, HiRad[f, 1] - c.Flex1, HiRad[f, 2] - c.Flex2];
        Span<bool> moves = [c.Moves0, c.Moves1, c.Moves2];
        Span<float> open = stackalloc float[3];
        Span<float> curFlex = [c.Flex0, c.Flex1, c.Flex2];
        for (int j = 0; j < 3; ++j)
            open[j] = moves[j] ? Math.Clamp(MathF.Min(0f, -curFlex[j]), lo[j], hi[j]) : 0f;
        open.CopyTo(outOpen);

        float inMost = SkinMarginCm + ContactTolCm;
        Span<float> a = stackalloc float[3];
        Span<float> zero = stackalloc float[3];
        zero.Clear();

        static void BackAt(float v, ReadOnlySpan<bool> mv, ReadOnlySpan<float> loS, ReadOnlySpan<float> openS, Span<float> dst)
        {
            for (int j = 0; j < 3; ++j)
                dst[j] = mv[j] ? MathF.Max(loS[j], openS[j] - BackAngles[j] * v) : 0f;
        }

        static void PressedOut(int fi, in FingerChainInput ch, Vector3 wPos, Quaternion wRot, float sc,
            IReadOnlyList<HandPhysicsGeometry.SurfacePlane> pl, IReadOnlyList<HandPhysicsGeometry.Capsule> cap,
            ReadOnlySpan<bool> mv, ReadOnlySpan<float> loS, ReadOnlySpan<float> openS, float lim, Span<float> dst)
        {
            Span<float> t = stackalloc float[3];
            BackAt(1f, mv, loS, openS, t);
            if (FingerDepth(fi, ch, wPos, wRot, sc, t, pl, cap) > lim)
            {
                t.CopyTo(dst);
                return;
            }
            float loV = 0f, hiV = 1f;
            for (int it = 0; it < 5; ++it)
            {
                float mid = 0.5f * (loV + hiV);
                BackAt(mid, mv, loS, openS, t);
                if (FingerDepth(fi, ch, wPos, wRot, sc, t, pl, cap) > lim) loV = mid;
                else hiV = mid;
            }
            BackAt(hiV, mv, loS, openS, dst);
        }

        static bool CurledOut(int fi, in FingerChainInput ch, Vector3 wPos, Quaternion wRot, float sc,
            IReadOnlyList<HandPhysicsGeometry.SurfacePlane> pl, IReadOnlyList<HandPhysicsGeometry.Capsule> cap,
            ReadOnlySpan<bool> mv, ReadOnlySpan<float> loS, ReadOnlySpan<float> hiS, float lim, Span<float> dst)
        {
            Span<float> t = stackalloc float[3];
            float loV = 0f, hiV = -1f;
            for (float v = 0.1f; v < 1.25f; v += 0.1f)
            {
                for (int j = 0; j < 3; ++j) t[j] = mv[j] ? Math.Clamp(WrapAngles[j] * v, loS[j], hiS[j]) : 0f;
                if (FingerDepth(fi, ch, wPos, wRot, sc, t, pl, cap) <= lim)
                {
                    hiV = v;
                    break;
                }
                loV = v;
            }
            if (hiV < 0f) return false;
            for (int it = 0; it < 4; ++it)
            {
                float mid = 0.5f * (loV + hiV);
                for (int j = 0; j < 3; ++j) t[j] = mv[j] ? Math.Clamp(WrapAngles[j] * mid, loS[j], hiS[j]) : 0f;
                if (FingerDepth(fi, ch, wPos, wRot, sc, t, pl, cap) > lim) loV = mid;
                else hiV = mid;
            }
            for (int j = 0; j < 3; ++j) dst[j] = mv[j] ? Math.Clamp(WrapAngles[j] * hiV, loS[j], hiS[j]) : 0f;
            return true;
        }

        static void BendAt(float tVal, ReadOnlySpan<float> baseA, ReadOnlySpan<bool> mv, ReadOnlySpan<float> loS, ReadOnlySpan<float> hiS, Span<float> dst)
        {
            float w0 = MathF.Min(tVal, 1f);
            float w12 = MathF.Max(0f, tVal - 1f);
            Span<float> w = [w0, w12, w12];
            for (int j = 0; j < 3; ++j)
                dst[j] = mv[j] ? Math.Clamp(baseA[j] + w[j] * WrapAngles[j], loS[j], hiS[j]) : baseA[j];
        }

        if (wrap)
        {
            open.CopyTo(a);
            if (FingerDepth(f, c, wristPos, wristRot, scale, open, planes, capsules) > inMost)
                PressedOut(f, c, wristPos, wristRot, scale, planes, capsules, moves, lo, open, inMost, a);
        }
        else
        {
            a.Clear();
            if (FingerDepth(f, c, wristPos, wristRot, scale, zero, planes, capsules) > inMost)
            {
                if (FingerDepth(f, c, wristPos, wristRot, scale, open, planes, capsules) > inMost)
                {
                    // Both current pose and open pose penetrate: compare palm-side back-bend vs nail-side curl.
                    Span<float> backB = stackalloc float[3];
                    Span<float> curlB = stackalloc float[3];
                    PressedOut(f, c, wristPos, wristRot, scale, planes, capsules, moves, lo, open, inMost, backB);
                    bool curlOk = CurledOut(f, c, wristPos, wristRot, scale, planes, capsules, moves, lo, hi, inMost, curlB);
                    bool backOk = FingerDepth(f, c, wristPos, wristRot, scale, backB, planes, capsules) <= inMost;
                    float backCost = MathF.Abs(backB[0]) + MathF.Abs(backB[1]) + MathF.Abs(backB[2]);
                    float curlCost = MathF.Abs(curlB[0]) + MathF.Abs(curlB[1]) + MathF.Abs(curlB[2]);
                    if (curlOk && (!backOk || curlCost < backCost)) curlB.CopyTo(a);
                    else backB.CopyTo(a);
                }
                else
                {
                    // Bisect from open toward controller pose.
                    float loV = 0f, hiV = 1f;
                    Span<float> t = stackalloc float[3];
                    for (int it = 0; it < 6; ++it)
                    {
                        float mid = 0.5f * (loV + hiV);
                        for (int j = 0; j < 3; ++j) t[j] = open[j] * (1f - mid);
                        if (FingerDepth(f, c, wristPos, wristRot, scale, t, planes, capsules) > inMost) hiV = mid;
                        else loV = mid;
                    }
                    for (int j = 0; j < 3; ++j) a[j] = open[j] * (1f - loV);
                }
            }
        }

        if (wrap)
        {
            // Knuckle-first wrap: t in [0..1] flexes MCP so straight fingers lay flat on walls/tables;
            // t in [1..2] flexes PIP+DIP so fingers extending past an edge curl around it.
            Span<float> testB = stackalloc float[3];
            BendAt(0.06f, a, moves, lo, hi, testB);
            if (FingerDepth(f, c, wristPos, wristRot, scale, testB, planes, capsules) <= ContactTolCm)
            {
                const float kDrape = 0.35f;
                const float kStep = 0.04f;
                const float kMost = 2.0f;
                float loT = 0.06f, hiT = -1f;
                for (float tVal = 0.06f + kStep; tVal <= kMost + 0.001f; tVal += kStep)
                {
                    float at = MathF.Min(tVal, kMost);
                    BendAt(at, a, moves, lo, hi, testB);
                    if (FingerDepth(f, c, wristPos, wristRot, scale, testB, planes, capsules) > ContactTolCm)
                    {
                        hiT = at;
                        break;
                    }
                    loT = at;
                }
                if (hiT < 0f)
                {
                    // Over a drop/ledge: relaxed 35% droop instead of closing into a fist.
                    for (int j = 0; j < 3; ++j)
                        if (moves[j]) a[j] = Math.Clamp(a[j] + kDrape * WrapAngles[j], lo[j], hi[j]);
                }
                else
                {
                    for (int it = 0; it < 4; ++it)
                    {
                        float mid = 0.5f * (loT + hiT);
                        BendAt(mid, a, moves, lo, hi, testB);
                        if (FingerDepth(f, c, wristPos, wristRot, scale, testB, planes, capsules) > ContactTolCm) hiT = mid;
                        else loT = mid;
                    }
                    BendAt(loT, a, moves, lo, hi, testB);
                    testB.CopyTo(a);
                }
            }

            if (squeeze > 0f)
            {
                for (int j = 0; j < 3; ++j)
                    if (moves[j]) a[j] = Math.Clamp(a[j] + SqueezeAngles[j] * squeeze, lo[j], hi[j]);
            }

            // Final depenetration pass so wrap/squeeze never leaves a finger inside geometry.
            float deep = FingerDepth(f, c, wristPos, wristRot, scale, a, planes, capsules);
            if (deep > inMost)
            {
                float openDeep = FingerDepth(f, c, wristPos, wristRot, scale, open, planes, capsules);
                bool useZero = openDeep > inMost &&
                    FingerDepth(f, c, wristPos, wristRot, scale, zero, planes, capsules) < MathF.Min(deep, openDeep);
                if (useZero || openDeep < deep)
                {
                    Span<float> target = useZero ? zero : open;
                    float loV = 0f, hiV = 1f;
                    for (int it = 0; it < 5; ++it)
                    {
                        float mid = 0.5f * (loV + hiV);
                        for (int j = 0; j < 3; ++j) testB[j] = a[j] + (target[j] - a[j]) * mid;
                        if (FingerDepth(f, c, wristPos, wristRot, scale, testB, planes, capsules) > inMost) loV = mid;
                        else hiV = mid;
                    }
                    for (int j = 0; j < 3; ++j) a[j] += (target[j] - a[j]) * hiV;
                }
            }
        }

        a.CopyTo(outBend);
    }

    private static bool IsPalmOn(Vector3 wristPos, Quaternion wristRot, Vector3 palmForwardWorld, Vector3 palmFacing, int side,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules, bool held)
    {
        float here = PalmDepth(wristPos, wristRot, palmForwardWorld, side, planes, capsules);
        Span<float> reach = [1.5f, 3.0f, 4.5f];
        int count = held ? 3 : 1;
        for (int i = 0; i < count; ++i)
        {
            if (PalmDepth(wristPos + palmFacing * reach[i], wristRot, palmForwardWorld, side, planes, capsules) > here + 0.4f)
                return true;
        }
        return false;
    }

    private static float PalmDepth(Vector3 wristPos, Quaternion wristRot, Vector3 palmForwardWorld, int side,
        IReadOnlyList<HandPhysicsGeometry.SurfacePlane> planes, IReadOnlyList<HandPhysicsGeometry.Capsule> capsules)
    {
        Vector3 along = palmForwardWorld.LengthSquared() > 0.25f
            ? palmForwardWorld
            : Vector3.Transform(side == 0 ? Vector3.UnitX : -Vector3.UnitX, wristRot);
        Vector3 palmCenter = wristPos + along * 4.5f;
        float palmR = 3.2f;
        float deepest = 0f;

        for (int i = 0; i < planes.Count; ++i)
        {
            var c = HandPhysicsGeometry.SphereVsPlane(palmCenter, palmR, planes[i]);
            if (c.Hit && c.Depth > deepest) deepest = c.Depth;
        }
        for (int i = 0; i < capsules.Count; ++i)
        {
            var c = HandPhysicsGeometry.SphereVsCapsule(palmCenter, palmR, capsules[i]);
            if (c.Hit && c.Depth > deepest) deepest = c.Depth;
        }
        return deepest;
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
            float r = SegmentRadiusCm[f, j] + SkinMarginCm;
            var seg = new HandPhysicsGeometry.Capsule(joints[j], joints[j + 1], r);

            for (int i = 0; i < planes.Count; ++i)
            {
                var hit = HandPhysicsGeometry.CapsuleVsPlane(seg, planes[i]);
                if (hit.Hit && hit.Depth > deepest) deepest = hit.Depth;
            }
            for (int i = 0; i < capsules.Count; ++i)
            {
                var hit = HandPhysicsGeometry.CapsuleVsCapsule(seg, capsules[i]);
                if (hit.Hit && hit.Depth > deepest) deepest = hit.Depth;
            }
        }
        return deepest;
    }
}
