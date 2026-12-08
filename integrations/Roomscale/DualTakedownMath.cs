#nullable enable
using System;
using System.Numerics;

namespace AKVRRoomscale;

internal enum DualTakedownMode
{
    None = 0,
    PartnerDualPlay = 1,
    BatmobileAssist = 2,
}

// Pure, allocation-free gesture and spatial math for the Dual / Team Takedown VR front shoulder grab:
// - Reach detection mirrors Arkham Shadow build 350961 PlayerStealthTakedown.TakedownGestureCheck
//   (TakedownConfig: _reachingDistance=0.35, _reachingDistanceDown=0.10, _velocityMinimum=0.60,
//   _velocityAngle=72 deg, _delayLeniency=0.25s).
// - Upward lift detection mirrors ComboMove.UpdatePull (travel >= 0.18-0.19m) adapted for a
//   synchronized two-hand upward heave while gripping the enemy's shoulders.
// - Left-stick hold-to-break prevents accidental movement while allowing deliberate release.
internal static class DualTakedownMath
{
    // Exact Arkham Shadow build 350961 TakedownConfig reach tuning
    internal const float OpenHandMaxGrip = 0.25f;
    internal const float OpenHandMaxTrigger = 0.25f;
    internal const float AnchorDownOffsetUu = 15f;      // 0.15m below head (head.position - up * 0.15)
    internal const float ReachDistanceForwardM = 0.35f; // _reachingDistance
    internal const float ReachDistanceDownM = 0.10f;    // _reachingDistanceDown
    internal const float ReachVelocityMinMps = 0.60f;   // _velocityMinimum
    internal const float ReachVelocityAngleDeg = 72f;   // _velocityAngle
    internal const long ReachDelayLeniencyMs = 250;     // _delayLeniency

    // Synchronized two-hand upward lift trigger tuning (HMD-local +Z meters & m/s)
    internal const long LiftGraceMs = 220;
    internal const float LiftMinTravelM = 0.18f;        // Matches Shadow ComboMove pull threshold (~0.19m)
    internal const float LiftMinSpeedMps = 0.70f;
    internal const float LiftSlowTravelM = 0.24f;
    internal const float LiftSlowSpeedMps = 0.45f;
    internal const float LiftMinDominance = 0.45f;
    internal const float LiftDecayPerSec = 3.5f;

    // Left-stick hold-backward-to-break tuning (leftStick.Y < 0 = backward)
    internal const float StickBreakDeflection = 0.55f;
    internal const float StickBreakReleaseDeflection = 0.38f;
    internal const long StickBreakHoldMs = 350;

    internal const float MaxSampleDtSec = 0.085f;
    internal const float MaxStepDistSqM = 0.40f * 0.40f;

    internal static readonly float ReachVelocityMinCos = MathF.Cos(ReachVelocityAngleDeg * (MathF.PI / 180f));

    internal static bool AreBothHandsOpen(ReadOnlySpan<bool> handValid, ReadOnlySpan<float> handGrip, ReadOnlySpan<float> handTrigger) =>
        handValid.Length >= 2 && handGrip.Length >= 2 && handTrigger.Length >= 2 &&
        handValid[0] && handValid[1] &&
        handGrip[0] < OpenHandMaxGrip && handGrip[1] < OpenHandMaxGrip &&
        handTrigger[0] < OpenHandMaxTrigger && handTrigger[1] < OpenHandMaxTrigger;

    internal static float ComputeReachLimitMeters(Vector3 targetAxisWorld)
    {
        float cosDown = Math.Clamp(Vector3.Dot(targetAxisWorld, -Vector3.UnitZ), -1f, 1f);
        float angleDeg = MathF.Acos(cosDown) * (180f / MathF.PI);
        float t = Math.Clamp(angleDeg / 90f, 0f, 1f);
        return ReachDistanceDownM + (ReachDistanceForwardM - ReachDistanceDownM) * t;
    }

    internal static Vector3 HmdLocalToWorldVector(Vector3 local, Vector3 gazeForward)
    {
        Vector3 fwd = new(gazeForward.X, gazeForward.Y, 0f);
        fwd = fwd.LengthSquared() > 0.0001f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        Vector3 right = Vector3.Normalize(new Vector3(-fwd.Y, fwd.X, 0f));
        return fwd * local.X + right * local.Y + Vector3.UnitZ * local.Z;
    }

    internal struct ReachTracker
    {
        private Vector3 _prevL, _prevR;
        private bool _hasPrev;
        private double _prevSeconds;
        private long _lastAimedL, _lastAimedR;

        internal void Reset()
        {
            _prevL = _prevR = default;
            _hasPrev = false;
            _prevSeconds = 0.0;
            _lastAimedL = _lastAimedR = 0;
        }

        internal bool Sample(Vector3 eyeWorld, Vector3 targetPointWorld, Vector3 gazeForward,
            ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, ReadOnlySpan<Vector3> handWorld,
            ReadOnlySpan<float> handGrip, ReadOnlySpan<float> handTrigger, long nowMs, double seconds)
        {
            if (!AreBothHandsOpen(handValid, handGrip, handTrigger))
            {
                _hasPrev = false;
                _lastAimedL = _lastAimedR = 0;
                _prevSeconds = seconds;
                return false;
            }

            Vector3 anchor = eyeWorld - Vector3.UnitZ * AnchorDownOffsetUu;
            Vector3 toTarget = targetPointWorld - anchor;
            float distSq = toTarget.LengthSquared();
            if (!float.IsFinite(distSq) || distSq < 4f)
            {
                _hasPrev = false;
                _prevSeconds = seconds;
                return false;
            }
            Vector3 targetAxis = toTarget / MathF.Sqrt(distSq);

            float dt = _prevSeconds > 0.0 ? (float)(seconds - _prevSeconds) : 0f;
            _prevSeconds = seconds;

            if (!_hasPrev || dt <= 0.0005f || dt > MaxSampleDtSec)
            {
                _prevL = handLocal[0];
                _prevR = handLocal[1];
                _hasPrev = true;
                return false;
            }

            Vector3 dL = handLocal[0] - _prevL;
            Vector3 dR = handLocal[1] - _prevR;
            _prevL = handLocal[0];
            _prevR = handLocal[1];

            if (dL.LengthSquared() > MaxStepDistSqM || dR.LengthSquared() > MaxStepDistSqM)
                return false;

            Vector3 vLocalL = dL / dt;
            Vector3 vLocalR = dR / dt;
            UpdateAimTimestamp(vLocalL, gazeForward, targetAxis, nowMs, ref _lastAimedL);
            UpdateAimTimestamp(vLocalR, gazeForward, targetAxis, nowMs, ref _lastAimedR);

            bool aimFreshL = _lastAimedL != 0 && nowMs - _lastAimedL <= ReachDelayLeniencyMs;
            bool aimFreshR = _lastAimedR != 0 && nowMs - _lastAimedR <= ReachDelayLeniencyMs;
            if (!aimFreshL || !aimFreshR)
                return false;

            float reachLimitM = ComputeReachLimitMeters(targetAxis);
            float projL = Vector3.Dot(handWorld[0] - anchor, targetAxis) * 0.01f;
            float projR = Vector3.Dot(handWorld[1] - anchor, targetAxis) * 0.01f;
            return projL >= reachLimitM && projR >= reachLimitM;
        }

        private static void UpdateAimTimestamp(Vector3 localVel, Vector3 gazeForward, Vector3 targetAxis,
            long nowMs, ref long lastAimedMs)
        {
            float speed = localVel.Length();
            if (speed < ReachVelocityMinMps) return;
            Vector3 worldVel = HmdLocalToWorldVector(localVel, gazeForward);
            float worldSpeed = worldVel.Length();
            if (worldSpeed <= 0.001f) return;
            float align = Vector3.Dot(worldVel / worldSpeed, targetAxis);
            if (align >= ReachVelocityMinCos)
                lastAimedMs = nowMs;
        }
    }

    internal struct LiftTracker
    {
        private Vector3 _prevL, _prevR;
        private float _baseZL, _baseZR;
        private float _travelL, _travelR;
        private bool _hasPrev, _hasBase;
        private double _prevSeconds;
        private long _startedAtMs;

        internal float Progress { get; private set; }

        internal void Begin(long nowMs, double seconds)
        {
            _prevL = _prevR = default;
            _baseZL = _baseZR = 0f;
            _travelL = _travelR = 0f;
            _hasPrev = _hasBase = false;
            _prevSeconds = seconds;
            _startedAtMs = nowMs;
            Progress = 0f;
        }

        internal void Reset()
        {
            _prevL = _prevR = default;
            _baseZL = _baseZR = 0f;
            _travelL = _travelR = 0f;
            _hasPrev = _hasBase = false;
            _prevSeconds = 0.0;
            _startedAtMs = 0;
            Progress = 0f;
        }

        internal bool Sample(ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, long nowMs, double seconds)
        {
            if (handValid.Length < 2 || handLocal.Length < 2 || !handValid[0] || !handValid[1])
            {
                _hasPrev = false;
                _prevSeconds = seconds;
                return false;
            }

            if (nowMs - _startedAtMs < LiftGraceMs)
            {
                _prevL = handLocal[0];
                _prevR = handLocal[1];
                _baseZL = handLocal[0].Z;
                _baseZR = handLocal[1].Z;
                _hasPrev = true;
                _hasBase = true;
                _prevSeconds = seconds;
                Progress = 0f;
                return false;
            }

            if (!_hasBase)
            {
                _baseZL = handLocal[0].Z;
                _baseZR = handLocal[1].Z;
                _hasBase = true;
            }

            float dt = _prevSeconds > 0.0 ? (float)(seconds - _prevSeconds) : 0f;
            _prevSeconds = seconds;

            if (!_hasPrev || dt <= 0.0005f || dt > MaxSampleDtSec)
            {
                _prevL = handLocal[0];
                _prevR = handLocal[1];
                _hasPrev = true;
                return false;
            }

            Vector3 dL = handLocal[0] - _prevL;
            Vector3 dR = handLocal[1] - _prevR;
            _prevL = handLocal[0];
            _prevR = handLocal[1];

            if (dL.LengthSquared() > MaxStepDistSqM || dR.LengthSquared() > MaxStepDistSqM)
            {
                _travelL = _travelR = 0f;
                Progress = 0f;
                return false;
            }

            // Track lowest resting Z so lifting from a lowered guard also counts cleanly.
            if (handLocal[0].Z < _baseZL) _baseZL = handLocal[0].Z;
            if (handLocal[1].Z < _baseZR) _baseZR = handLocal[1].Z;

            float vzL = dL.Z / dt;
            float vzR = dR.Z / dt;
            float speedL = dL.Length() / dt;
            float speedR = dR.Length() / dt;

            bool upL = dL.Z > 0f && vzL >= 0.20f && (speedL <= 0.01f || vzL >= speedL * LiftMinDominance);
            bool upR = dR.Z > 0f && vzR >= 0.20f && (speedR <= 0.01f || vzR >= speedR * LiftMinDominance);

            if (upL && upR)
            {
                _travelL += dL.Z;
                _travelR += dR.Z;
            }
            else
            {
                float decay = MathF.Max(0f, 1f - dt * LiftDecayPerSec);
                _travelL *= decay;
                _travelR *= decay;
            }

            float riseL = MathF.Max(0f, handLocal[0].Z - _baseZL);
            float riseR = MathF.Max(0f, handLocal[1].Z - _baseZR);
            float minTravel = MathF.Min(_travelL, _travelR);
            float minRise = MathF.Min(riseL, riseR);
            float avgUpSpeed = 0.5f * (vzL + vzR);

            Progress = Math.Clamp(MathF.Max(minTravel / LiftMinTravelM, minRise / LiftSlowTravelM), 0f, 1f);

            bool fastLift = minTravel >= LiftMinTravelM && avgUpSpeed >= LiftMinSpeedMps && vzL >= 0.35f && vzR >= 0.35f;
            bool strongHeave = minRise >= LiftSlowTravelM && avgUpSpeed >= LiftSlowSpeedMps && vzL >= 0.25f && vzR >= 0.25f;
            return fastLift || strongHeave;
        }
    }

    internal struct StickBreakTracker
    {
        private long _heldMs;

        internal float Progress => Math.Clamp(_heldMs / (float)StickBreakHoldMs, 0f, 1f);

        internal void Reset() => _heldMs = 0;

        internal bool Update(Vector2 leftStick, long dtMs)
        {
            float backward = -leftStick.Y;
            bool heldBack = backward >= StickBreakDeflection && backward >= MathF.Abs(leftStick.X);
            if (heldBack)
            {
                _heldMs += Math.Clamp(dtMs, 0, 100);
                return _heldMs >= StickBreakHoldMs;
            }
            if (backward < StickBreakReleaseDeflection || backward < MathF.Abs(leftStick.X) * 0.75f)
                _heldMs = 0;
            return false;
        }
    }

    // Computes independent left/right world palm positions & orientation axes for gripping an enemy's
    // shoulders from the front. Facing the enemy:
    // - Batman's LEFT hand (side == 0) grips the enemy's RIGHT shoulder.
    // - Batman's RIGHT hand (side == 1) grips the enemy's LEFT shoulder.
    // Offset layout (enemy-facing frame): X = toward Batman, Y = outward from enemy spine, Z = world up.
    internal static void ComputeShoulderPalmFrame(
        int side,
        Vector3 shoulderBoneWorld,
        Vector3 towardPlayerHoriz,
        Vector3 playerRightHoriz,
        Vector3 localOffsetUu,
        out Vector3 palmWorld,
        out Vector3 palmNormalWorld,
        out Vector3 fingerForwardWorld)
    {
        // Outward direction from enemy's spine toward that shoulder (left hand -> -playerRight, right hand -> +playerRight)
        Vector3 outward = side == 0 ? -playerRightHoriz : playerRightHoriz;
        Vector3 inward = -outward;
        Vector3 intoEnemy = -towardPlayerHoriz;

        palmWorld = shoulderBoneWorld
            + towardPlayerHoriz * localOffsetUu.X
            + outward * localOffsetUu.Y
            + Vector3.UnitZ * localOffsetUu.Z;

        // Palm presses into the front-top curve of the shoulder, slightly angled inward toward the collar.
        palmNormalWorld = Vector3.Normalize(intoEnemy * 0.72f + inward * 0.30f - Vector3.UnitZ * 0.62f);

        // Fingers drape over the top-back crest of the shoulder (away from Batman and slightly upward).
        Vector3 rawForward = intoEnemy * 0.68f + Vector3.UnitZ * 0.73f - outward * 0.12f;
        rawForward -= Vector3.Dot(rawForward, palmNormalWorld) * palmNormalWorld;
        fingerForwardWorld = rawForward.LengthSquared() > 0.001f
            ? Vector3.Normalize(rawForward)
            : Vector3.UnitZ;
    }
}
