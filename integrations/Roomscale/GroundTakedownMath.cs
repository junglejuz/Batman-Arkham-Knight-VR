#nullable enable
using System;
using System.Numerics;

namespace AKVRRoomscale;

internal enum GroundTakedownPhase
{
    Idle,
    Approaching,
    MultiPunch,
    DualHammer,
    KoFinish,
    RisingOut,
}

// Pure math, coordinate conversion, authored BsAI_GroundTakedown_04 descriptors,
// grounded strike / dual-hammer pair detection, and knockdown-window tracking.
// Kept free of BmSDK runtime types so offline unit tests can exercise every branch directly.
internal static class GroundTakedownMath
{
    internal const float UnityToUnrealScale = 100f;

    // --- Authored BsAI_GroundTakedown_04 constants (build 350961) ---
    internal const float AuthoredEntryDistanceUnity = 0.41f;
    internal const float AuthoredHammerDistanceUnity = 0.86f;
    internal const float AuthoredCrouchHeightUnity = 1.20f;
    internal const float AuthoredPlayerSyncYawDeg = 180.0f;
    internal const float AuthoredGroundHandSpeedLiteral = 1.35f;
    internal const float AuthoredMultiPunchDelaySeconds = 0.05f;
    internal const float AuthoredMinMoveTimeSeconds = 0.30f;
    internal const float AuthoredExtendedTimeoutSeconds = 2.00f;
    internal const float AuthoredBlendTimeSeconds = 0.01f;
    internal const int MultiPunchRequiredHits = 5;

    // Authored Unity combo-frame _location values for BsAI_GroundTakedown_04 (meters, Unity +X right, +Y up, +Z forward)
    internal static readonly Vector3 AuthoredEntryLocationUnity = new(-0.05f, -0.97f, -0.10f);
    internal static readonly Vector3 AuthoredMultiLocationUnity = new(-0.02f, -0.97f, -0.19f);
    internal static readonly Vector3 AuthoredHammerLeftLocationUnity = new(-0.15f, -1.10f, -0.30f);
    internal static readonly Vector3 AuthoredHammerRightLocationUnity = new(0.15f, -1.10f, -0.30f);
    internal static readonly Vector3 AuthoredHammerRightWidgetOffsetUnity = new(0.02f, 0.08f, -0.03f);
    internal const float AuthoredHammerLeftRollDeg = 170.0f;
    internal const float AuthoredHammerRightRollDeg = -170.0f;

    // Ordered _04 baked Knight reaction clip names
    internal const string EntryClipName = "AKVR_Shadow_BsAi_GT_010_PunchTo";
    internal static readonly string[] MultiPunchClipNames =
    {
        "AKVR_Shadow_BsAi_GT_020_Multi",
        "AKVR_Shadow_BsAi_GT_030_Multi",
        "AKVR_Shadow_BsAi_GT_040_Multi",
        "AKVR_Shadow_BsAi_GT_050_Multi",
        "AKVR_Shadow_BsAi_GT_070_Multi_LastHit",
    };
    internal const string KoClipName = "AKVR_Shadow_BsAi_GT_080_KO";
    internal const string PlayerPoseClipName = "CH_Btmn_010_GroundTakedownPose";

    // --- Independent tunable spatial offsets (Knight cm/uu & degrees) ---
    // 1. Player placement (independent of bone sampling and widget offsets)
    internal static float PlayerApproachDistanceUu = AuthoredEntryDistanceUnity * UnityToUnrealScale; // 41 uu
    internal static float EnemyChestAnchorLeadUu = 36f; // Pelvis->Chest lead so 41uu standoff straddles right over the enemy's hips, close to chest/face
    internal static float ContactPelvisForwardFromEyeUu = 8f; // At contact, re-center enemy pelvis on Batman's live HMD centerline (head ~60uu ahead)
    internal static float EnemySupineFloorSinkUu = 16f; // Removes baked SupportFloor lift so supine back/hips rest flush on the asphalt (~6cm pelvis Z)
    internal static float ApproachHopPeakCm = 44f; // Smooth Shadow forward-pounce upward hop peak (cm) during approach
    internal static long ApproachMinDurationMs = 340; // Minimum forward-hop approach duration (ms) so entry reads as a smooth hop, not a dash
    internal static long ApproachMaxHopDurationMs = 480; // Upper bound for normal approach hop duration (ms)
    internal static float PlayerCrouchHeightUu = AuthoredCrouchHeightUnity * UnityToUnrealScale;      // 120 uu
    internal static float PlayerSyncYawOffsetDeg = AuthoredPlayerSyncYawDeg;                          // 180 deg

    // 2. Target bone sampling offsets (independent of player placement and widget offsets)
    internal static Vector3 HeadBoneSamplingOffsetUu = new(0f, 0f, 6f);
    internal static Vector3 UpperChestSamplingOffsetUu = new(0f, 0f, 8f);

    // 3. Widget offsets & rolls (independent per-cue local Vector3 + roll relative to target/combo frame)
    // Local axes: X = player-forward, Y = player-right, Z = world-up (Knight cm/uu)
    internal static Vector3 MultiWidgetLocalOffsetUu = new(0f, 0f, 10f);
    internal static Vector3 LeftHammerWidgetLocalOffsetUu = new(0f, -6f, 6f);
    internal static Vector3 RightHammerWidgetLocalOffsetUu = new(0f, 6f, 6f);
    internal static float LeftHammerCueRollDeg = AuthoredHammerLeftRollDeg;   // +170 deg -> +10 deg inward from straight down
    internal static float RightHammerCueRollDeg = AuthoredHammerRightRollDeg; // -170 deg -> -10 deg inward from straight down

    // Converts a Unity combo-frame local offset (+X right, +Y up, +Z enemy-forward) into Knight player-aligned local axes
    // (+X along playerForward = -enemyForward for 180 deg sync, +Y along playerRight, +Z world up), in cm/uu.
    internal static Vector3 ConvertUnityComboLocalToKnight(Vector3 unityLocal, bool mirrored = false)
    {
        float ux = mirrored ? -unityLocal.X : unityLocal.X;
        float uy = unityLocal.Y;
        float uz = unityLocal.Z;
        return new Vector3(
            -uz * UnityToUnrealScale,
            ux * UnityToUnrealScale,
            uy * UnityToUnrealScale);
    }

    // Converts Shadow's authored Hammer roll (+/-170 deg where 180 deg = pointing straight down) into the
    // 2D quad rotation around view-forward relative to an upright downward-pointing swing_down sprite.
    // +170 deg (Left) -> +10 deg inward tilt; -170 deg (Right) -> -10 deg inward tilt.
    internal static float HammerRollToDownwardTiltRad(float authoredRollDeg, bool mirrored = false)
    {
        float roll = mirrored ? -authoredRollDeg : authoredRollDeg;
        float tiltDeg = roll >= 0f ? (180f - roll) : (-180f - roll);
        return tiltDeg * (MathF.PI / 180f);
    }

    // Builds an orthonormal horizontal combo frame facing from Batman toward the grounded enemy.
    // For _04 (playerSyncYaw = 180 deg): enemy pawn forward (+X_enemy) points toward Batman, so
    // playerForward = -enemyForward (points from enemy pelvis toward enemy head), playerRight = Cross(UnitZ, playerForward).
    internal static void BuildComboFrame(Vector3 enemyFloorPos, Vector3 playerPos, float syncYawOffsetDeg,
        out Vector3 playerForward, out Vector3 playerRight, out float enemyPawnYawDeg, out float playerYawDeg)
    {
        Vector3 toEnemy = new(enemyFloorPos.X - playerPos.X, enemyFloorPos.Y - playerPos.Y, 0f);
        playerForward = toEnemy.LengthSquared() > 1f ? Vector3.Normalize(toEnemy) : Vector3.UnitX;
        playerRight = Vector3.Cross(Vector3.UnitZ, playerForward);
        playerRight = playerRight.LengthSquared() > 0.001f ? Vector3.Normalize(playerRight) : Vector3.UnitY;

        playerYawDeg = MathF.Atan2(playerForward.Y, playerForward.X) * (180f / MathF.PI);
        enemyPawnYawDeg = WrapDegrees(playerYawDeg + syncYawOffsetDeg);
    }

    // Computes Batman's smooth ballistic forward-hop horizontal progress [0..1] from normalized time [0..1].
    internal static float ComputeApproachHorizontalProgress(float timeProgress)
    {
        float t = Math.Clamp(timeProgress, 0f, 1f);
        // Smooth launch + gentle deceleration into touchdown (no initial lurch or abrupt stop).
        return t * t * (3f - 2f * t) * 0.35f + (1f - (1f - t) * (1f - t)) * 0.65f;
    }

    // Computes Batman's subtle forward-hop vertical camera offset (negative = upward hop, positive = crouch drop)
    // across normalized approach progress [0..1], seamlessly dipping into the kneeling crouch on landing.
    internal static float ComputeApproachVerticalOffsetCm(float progress, float crouchDropCm)
    {
        float p = Math.Clamp(progress, 0f, 1f);
        const float hopFraction = 0.78f;
        if (p < hopFraction)
        {
            float u = p / hopFraction;
            // True parabolic ballistic arc 4*u*(1-u) — rises smoothly from takeoff, hangs gently over apex, drops cleanly into landing.
            return -(4f * u * (1f - u)) * MathF.Max(0f, ApproachHopPeakCm);
        }
        float landT = (p - hopFraction) / (1f - hopFraction);
        return landT * landT * MathF.Max(0f, crouchDropCm) * 0.55f;
    }

    // Computes Batman's kneeling approach destination relative to the enemy's floor pelvis anchor.
    // Separated from bone sampling and widget offsets so each layer tunes independently.
    internal static Vector3 ComputeApproachGoal(Vector3 enemyFloorPos, Vector3 playerForward, float approachDistanceUu, float playerFloorZ)
    {
        Vector3 goal = enemyFloorPos - playerForward * MathF.Max(15f, approachDistanceUu);
        goal.Z = playerFloorZ;
        return goal;
    }

    // Computes a cue widget world position from a sampled target bone + authored combo-frame delta + independent widget offset.
    internal static Vector3 ComputeBoneAnchoredWidgetWorld(
        Vector3 sampledBoneWorld,
        Vector3 boneSamplingOffsetUu,
        Vector3 authoredDeltaUnity,
        Vector3 widgetLocalOffsetUu,
        Vector3 playerForward,
        Vector3 playerRight,
        bool mirrored = false)
    {
        Vector3 deltaKnight = ConvertUnityComboLocalToKnight(authoredDeltaUnity, mirrored);
        Vector3 localTotal = deltaKnight + widgetLocalOffsetUu;
        return sampledBoneWorld + boneSamplingOffsetUu
            + playerForward * localTotal.X
            + playerRight * localTotal.Y
            + Vector3.UnitZ * localTotal.Z;
    }

    internal static Vector3 ComputeMultiPunchWidgetWorld(Vector3 sampledHeadWorld, Vector3 playerForward, Vector3 playerRight) =>
        ComputeBoneAnchoredWidgetWorld(
            sampledHeadWorld,
            HeadBoneSamplingOffsetUu,
            Vector3.Zero,
            MultiWidgetLocalOffsetUu,
            playerForward,
            playerRight,
            mirrored: false);

    internal static Vector3 ComputeHammerWidgetWorld(
        bool isRightHand,
        Vector3 sampledHeadWorld,
        Vector3 playerForward,
        Vector3 playerRight,
        bool mirrored = false)
    {
        bool effectiveRight = mirrored ? !isRightHand : isRightHand;
        Vector3 authoredDelta = (effectiveRight ? AuthoredHammerRightLocationUnity : AuthoredHammerLeftLocationUnity)
            - AuthoredMultiLocationUnity;
        if (effectiveRight)
            authoredDelta += AuthoredHammerRightWidgetOffsetUnity;
        Vector3 localOffset = effectiveRight ? RightHammerWidgetLocalOffsetUu : LeftHammerWidgetLocalOffsetUu;
        return ComputeBoneAnchoredWidgetWorld(
            sampledHeadWorld,
            HeadBoneSamplingOffsetUu,
            authoredDelta,
            localOffset,
            playerForward,
            playerRight,
            mirrored: false);
    }

    internal static float WrapDegrees(float deg)
    {
        float w = (deg + 180f) % 360f;
        if (w < 0f) w += 360f;
        return w - 180f;
    }

    // Tracks per-hand 3D ground-punch strokes (works both forward AND downward toward a downed enemy on the floor!)
    // with strict pull-back hysteresis so each physical punch counts at most once and off-hand sway cannot double-trigger.
    internal struct GroundPunchTracker
    {
        private Vector3 _prevPos;
        private Vector3 _guardPos;
        private Vector3 _smoothedVel;
        private double _prevSeconds;
        private long _lastHitAt;
        private float _maxProjection;
        private bool _hasPrev;
        private bool _armed;

        internal void Reset()
        {
            _prevPos = default;
            _guardPos = default;
            _smoothedVel = default;
            _prevSeconds = 0;
            _lastHitAt = 0;
            _maxProjection = float.NegativeInfinity;
            _hasPrev = false;
            _armed = true;
        }

        // `strikeAxisLocal` is a unit vector in HMD-local space pointing toward the downed enemy (e.g., forward-and-down).
        // Returns true exactly once per deliberate closed-fist punch stroke along `strikeAxisLocal`.
        internal bool Sample(
            bool valid,
            bool fistHeld,
            Vector3 handLocal,
            Vector3 strikeAxisLocal,
            long nowMs,
            double nowSeconds,
            float minSpeed,
            float minTravel,
            long minHandIntervalMs,
            out float acceptedSpeed)
        {
            acceptedSpeed = 0f;
            if (!valid || strikeAxisLocal.LengthSquared() < 0.25f)
            {
                _hasPrev = false;
                return false;
            }
            Vector3 axis = Vector3.Normalize(strikeAxisLocal);

            if (!_hasPrev)
            {
                _prevPos = handLocal;
                _guardPos = handLocal;
                _prevSeconds = nowSeconds;
                _maxProjection = Vector3.Dot(handLocal, axis);
                _hasPrev = true;
                _armed = true;
                return false;
            }

            float dt = (float)(nowSeconds - _prevSeconds);
            if (dt <= 0.0005f) return false;
            if (dt > 0.12f)
            {
                _prevPos = handLocal;
                _guardPos = handLocal;
                _prevSeconds = nowSeconds;
                _smoothedVel = Vector3.Zero;
                _maxProjection = Vector3.Dot(handLocal, axis);
                return false;
            }

            Vector3 step = handLocal - _prevPos;
            _prevPos = handLocal;
            _prevSeconds = nowSeconds;
            if (step.LengthSquared() > 0.45f * 0.45f)
            {
                _guardPos = handLocal;
                _smoothedVel = Vector3.Zero;
                return false;
            }

            Vector3 instVel = step / dt;
            if (_armed && Vector3.Dot(_smoothedVel, axis) < 0f && Vector3.Dot(instVel, axis) > 0.25f)
                _smoothedVel = Vector3.Zero;
            _smoothedVel = Vector3.Lerp(_smoothedVel, instVel, 0.65f);

            float proj = Vector3.Dot(handLocal, axis);
            float velAlong = Vector3.Dot(_smoothedVel, axis);
            float speed3D = _smoothedVel.Length();

            if (!_armed)
            {
                if (proj > _maxProjection) _maxProjection = proj;
                bool retracted = (_maxProjection - proj >= 0.055f) || velAlong <= -0.25f;
                if (retracted)
                {
                    _armed = true;
                    _guardPos = handLocal;
                    _smoothedVel = Vector3.Zero;
                }
                return false;
            }

            float guardProj = Vector3.Dot(_guardPos, axis);
            if (proj < guardProj || velAlong < 0.18f)
                _guardPos = handLocal;

            if (!fistHeld) return false;
            if (_lastHitAt != 0 && nowMs - _lastHitAt < minHandIntervalMs) return false;

            float travelAlong = Vector3.Dot(handLocal - _guardPos, axis);
            bool hit = travelAlong >= minTravel && velAlong >= minSpeed && velAlong >= speed3D * 0.35f;
            if (!hit) return false;

            _armed = false;
            _maxProjection = proj;
            _lastHitAt = nowMs;
            acceptedSpeed = MathF.Max(speed3D, velAlong);
            return true;
        }
    }

    // Independent L & R downward Hammer finish tracker with tunable pairing window and single-KO latch.
    internal struct HammerPairTracker
    {
        private readonly float[] _peakZ;
        private readonly Vector3[] _prevPos;
        private readonly Vector3[] _smoothedVel;
        private readonly double[] _prevSeconds;
        private readonly bool[] _hasPrev;
        private readonly long[] _latchedAt;
        private readonly float[] _latchedSpeed;
        private bool _resolved;

        public HammerPairTracker()
        {
            _peakZ = new float[2];
            _prevPos = new Vector3[2];
            _smoothedVel = new Vector3[2];
            _prevSeconds = new double[2];
            _hasPrev = new bool[2];
            _latchedAt = new long[2];
            _latchedSpeed = new float[2];
            _resolved = false;
        }

        internal bool LeftLatched => _latchedAt != null && _latchedAt[0] != 0;
        internal bool RightLatched => _latchedAt != null && _latchedAt[1] != 0;
        internal bool Resolved => _resolved;

        internal void Reset()
        {
            if (_latchedAt == null) return;
            Array.Clear(_peakZ);
            Array.Clear(_prevPos);
            Array.Clear(_smoothedVel);
            Array.Clear(_prevSeconds);
            Array.Clear(_hasPrev);
            Array.Clear(_latchedAt);
            Array.Clear(_latchedSpeed);
            _resolved = false;
        }

        internal void EnsureInitialized()
        {
            if (_latchedAt == null) this = new HammerPairTracker();
        }

        // Samples both hands for downward hammer strikes. Returns true ONCE when both Left and Right
        // have latched within `pairWindowMs`. Outputs `newlyLatchedMask` (bit 0 = L, bit 1 = R) for telemetry/haptics.
        internal bool Sample(
            ReadOnlySpan<bool> handValid,
            ReadOnlySpan<bool> fistHeld,
            ReadOnlySpan<Vector3> handLocal,
            long nowMs,
            double nowSeconds,
            float minDownSpeed,
            float minDownTravel,
            long pairWindowMs,
            out uint newlyLatchedMask,
            out float pairPeakSpeed)
        {
            EnsureInitialized();
            newlyLatchedMask = 0;
            pairPeakSpeed = 0f;
            if (_resolved) return false;

            long clampedWindow = Math.Max(40L, pairWindowMs);

            // Expire single-side latch if partner hand did not arrive within the tunable pairing window.
            for (int side = 0; side < 2; ++side)
            {
                if (_latchedAt[side] != 0 && _latchedAt[1 - side] == 0 && nowMs - _latchedAt[side] > clampedWindow)
                {
                    _latchedAt[side] = 0;
                    _latchedSpeed[side] = 0f;
                    if (handValid[side]) _peakZ[side] = handLocal[side].Z;
                }
            }

            for (int side = 0; side < 2; ++side)
            {
                if (!handValid[side])
                {
                    _hasPrev[side] = false;
                    continue;
                }

                Vector3 pos = handLocal[side];
                if (!_hasPrev[side])
                {
                    _prevPos[side] = pos;
                    _prevSeconds[side] = nowSeconds;
                    _peakZ[side] = pos.Z;
                    _smoothedVel[side] = Vector3.Zero;
                    _hasPrev[side] = true;
                    continue;
                }

                float dt = (float)(nowSeconds - _prevSeconds[side]);
                if (dt <= 0.0005f) continue;
                if (dt > 0.12f)
                {
                    _prevPos[side] = pos;
                    _prevSeconds[side] = nowSeconds;
                    _peakZ[side] = pos.Z;
                    _smoothedVel[side] = Vector3.Zero;
                    continue;
                }

                Vector3 step = pos - _prevPos[side];
                _prevPos[side] = pos;
                _prevSeconds[side] = nowSeconds;
                if (step.LengthSquared() > 0.45f * 0.45f)
                {
                    _peakZ[side] = pos.Z;
                    _smoothedVel[side] = Vector3.Zero;
                    continue;
                }

                Vector3 instVel = step / dt;
                if (_smoothedVel[side].Z > 0f && instVel.Z < -0.25f)
                    _smoothedVel[side] = Vector3.Zero;
                _smoothedVel[side] = Vector3.Lerp(_smoothedVel[side], instVel, 0.65f);
                if (pos.Z > _peakZ[side] || _smoothedVel[side].Z > -0.15f)
                    _peakZ[side] = MathF.Max(_peakZ[side], pos.Z);

                if (_latchedAt[side] != 0 || !fistHeld[side]) continue;

                float downSpeed = -_smoothedVel[side].Z;
                float downTravel = _peakZ[side] - pos.Z;
                float speed3D = _smoothedVel[side].Length();

                // Deliberate downward hammer slam (allows slight forward/inward angle just like the video).
                if (downSpeed >= minDownSpeed && downTravel >= minDownTravel && downSpeed >= speed3D * 0.48f)
                {
                    _latchedAt[side] = nowMs;
                    _latchedSpeed[side] = MathF.Max(speed3D, downSpeed);
                    newlyLatchedMask |= 1u << side;
                }
            }

            if (_latchedAt[0] != 0 && _latchedAt[1] != 0 &&
                Math.Abs(_latchedAt[0] - _latchedAt[1]) <= clampedWindow)
            {
                _resolved = true;
                pairPeakSpeed = MathF.Max(_latchedSpeed[0], _latchedSpeed[1]);
                return true;
            }

            return false;
        }
    }

    // Tracks eligible enemies knocked down into a usable stunned-on-floor window and ensures
    // normal recovery is restored after timeout or interruption.
    internal sealed class GroundedWindowTracker
    {
        internal sealed class Entry
        {
            public long KnockdownAt;
            public long FloorSettledAt;
            public long FloorEligibleAt;
            public long ExtendUntil;
            public float TargetStunSeconds;
            public bool LockedForTakedown;
            public bool LoggedEligible;
            public string SourceReaction = "";
        }

        private readonly System.Collections.Generic.Dictionary<nint, Entry> _entries = new();

        internal void Clear() => _entries.Clear();

        internal void RecordKnockdown(nint enemyPtr, long nowMs, float stunSeconds, string reaction)
        {
            if (enemyPtr == 0) return;
            float clampedStun = Math.Clamp(stunSeconds, 1.0f, 12.0f);
            long windowMs = (long)((clampedStun + 1.8f) * 1000f); // includes knockdown travel + floor settle + floor window
            _entries[enemyPtr] = new Entry
            {
                KnockdownAt = nowMs,
                ExtendUntil = nowMs + windowMs,
                TargetStunSeconds = clampedStun,
                SourceReaction = reaction,
            };
        }

        internal void MarkFloorSettled(nint enemyPtr, long nowMs)
        {
            if (!_entries.TryGetValue(enemyPtr, out var entry)) return;
            if (entry.FloorSettledAt == 0)
            {
                entry.FloorSettledAt = nowMs;
                entry.ExtendUntil = Math.Max(entry.ExtendUntil, nowMs + (long)(entry.TargetStunSeconds * 1000f));
            }
        }

        internal bool MarkFloorEligible(nint enemyPtr, long nowMs, out long elapsedFromKnockdownMs)
        {
            elapsedFromKnockdownMs = -1;
            if (!_entries.TryGetValue(enemyPtr, out var entry)) return false;
            if (entry.FloorEligibleAt == 0)
            {
                entry.FloorEligibleAt = nowMs;
                entry.ExtendUntil = Math.Max(entry.ExtendUntil, nowMs + (long)(entry.TargetStunSeconds * 1000f));
            }
            if (!entry.LoggedEligible)
            {
                entry.LoggedEligible = true;
                elapsedFromKnockdownMs = nowMs - entry.KnockdownAt;
                return true;
            }
            return false;
        }

        internal void SetLocked(nint enemyPtr, bool locked, long nowMs)
        {
            if (enemyPtr == 0) return;
            if (locked)
            {
                if (!_entries.TryGetValue(enemyPtr, out var entry))
                {
                    entry = new Entry { KnockdownAt = nowMs, TargetStunSeconds = 4.5f, SourceReaction = "native" };
                    _entries[enemyPtr] = entry;
                }
                entry.LockedForTakedown = true;
            }
            else if (_entries.TryGetValue(enemyPtr, out var entry))
            {
                entry.LockedForTakedown = false;
                // Restore normal recovery promptly once released from a timed-out or interrupted takedown.
                entry.ExtendUntil = nowMs;
            }
        }

        internal bool ShouldHoldOnFloor(nint enemyPtr, long nowMs, out float remainingStunSeconds)
        {
            remainingStunSeconds = 0f;
            if (enemyPtr == 0 || !_entries.TryGetValue(enemyPtr, out var entry)) return false;
            if (entry.LockedForTakedown)
            {
                remainingStunSeconds = 6.0f;
                return true;
            }
            if (nowMs < entry.ExtendUntil)
            {
                remainingStunSeconds = MathF.Max(0.25f, (entry.ExtendUntil - nowMs) / 1000f);
                return true;
            }
            return false;
        }

        internal bool TryGet(nint enemyPtr, out Entry entry) => _entries.TryGetValue(enemyPtr, out entry!);

        internal void Remove(nint enemyPtr) => _entries.Remove(enemyPtr);

        internal void Prune(long nowMs)
        {
            if (_entries.Count == 0) return;
            System.Collections.Generic.List<nint>? stale = null;
            foreach (var (ptr, entry) in _entries)
            {
                if (!entry.LockedForTakedown && nowMs > entry.ExtendUntil + 3000L)
                    (stale ??= new()).Add(ptr);
            }
            if (stale != null)
            {
                foreach (var ptr in stale) _entries.Remove(ptr);
            }
        }
    }
}
