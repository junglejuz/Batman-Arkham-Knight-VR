using System;
using System.Numerics;

namespace AKVRRoomscale;

internal enum CombatStroke { None, Strike, Reach }

internal enum PunchDirection { None, Straight, SwingLeft, SwingRight, Uppercut, HammerDown }

internal enum StrikePrompt { None, Straight, SwingLeft, SwingRight, Uppercut, HammerDown, Flurry }

internal enum StrikeZone { Chest, Head, LeftChest, RightChest }

internal struct CombatHandMotion
{
    private Vector3 previous, guard, lastVelocity, directionalRun;
    private long previousTick, lastTriggerTick, fistHeldUntil, lastMoveTick;
    private uint origin;
    private bool armed, prevCounterWindow;
    private float peakSpeed;

    // Exact Arkham Shadow build 350961 constants (gesture-spec.md & counter-constants.json):
    internal const float CriticalSpeedThreshold = 3.20f;      // GetPunchLandData critical-speed literal
    internal const float MinMoveDistCounter = 0.22f;          // MIN_MOVE_DIST_ONSCREEN / OFFSCREEN = 0.22m
    internal const float OffscreenReachDist = 0.41f;          // OFFSCREEN_REACH_DIST = 0.41m
    internal const float OffscreenTooLow = -0.45f;            // OFFSCREEN_TOO_LOW = 0.45m below head
    internal const float MinForwardOnscreen = 0.30f;          // MIN_FORWARD_ONSCREEN = 0.30m
    internal const float PunchLocationMaxError = 0.25f;       // tan(angle) * targetDist <= 0.25m
    private const long FistReleaseGraceMs = 200;              // UpdateFistHeld 0.20s release grace
    private const long NormalCooldownMs = 190;                // Prevents follow-through from double-triggering next mark
    private const long BeatdownCooldownMs = 140;              // Per-hand cooldown during Beatdown (other hand still hits in 45ms!)

    internal Vector3 StrokeTravel { get; private set; }
    internal float PeakSpeed { get; private set; }
    internal float CounterAccumulatedTravel { get; private set; }
    internal float LastSpeed3D { get; private set; }
    internal float LastPlanarSpeed { get; private set; }
    internal float LastRadius { get; private set; }
    internal bool FistHeld { get; private set; }

    internal void ResetCounterAccumulation() => CounterAccumulatedTravel = 0f;

    internal void CommitStrike(long now, Vector3 travel, float speed)
    {
        armed = false;
        lastTriggerTick = now;
        StrokeTravel = travel;
        PeakSpeed = speed;
        peakSpeed = 0f;
        directionalRun = default;
    }

    // Wind-up-proof directional arrow swing detector:
    // Checks instantaneous fist velocity + monotonic directional run in the EXACT arrow direction!
    // Moving your hand the opposite way to wind up NEVER triggers a false punch and NEVER locks out cooldown!
    internal bool TryMatchDirectionalArrow(long now, StrikePrompt prompt, Vector3 gazeForward,
        out Vector3 matchedTravel, out float matchedSpeed)
    {
        matchedTravel = default;
        matchedSpeed = 0f;
        if (!FistHeld || previousTick == 0) return false;
        if (lastTriggerTick != 0 && now - lastTriggerTick < NormalCooldownMs) return false;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return false;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        float velFwd = lastVelocity.X * fwd.X + lastVelocity.Y * fwd.Y;
        float velRight = lastVelocity.X * right.X + lastVelocity.Y * right.Y;
        float velUp = lastVelocity.Z;
        float planarVel = MathF.Sqrt(velFwd * velFwd + velRight * velRight);

        float runRight = directionalRun.X * right.X + directionalRun.Y * right.Y;
        float runUp = directionalRun.Z;

        bool matched = prompt switch
        {
            // SwingLeft displays >> (deliberate RIGHTWARD whip >= 1.35 m/s over >= 0.11m — never slow drift!)
            StrikePrompt.SwingLeft => velRight >= 1.35f && velRight >= MathF.Abs(velFwd) * 0.60f && runRight >= 0.11f,
            // SwingRight displays << (deliberate LEFTWARD whip <= -1.35 m/s over >= 0.11m — never slow drift!)
            StrikePrompt.SwingRight => velRight <= -1.35f && -velRight >= MathF.Abs(velFwd) * 0.60f && runRight <= -0.11f,
            // Uppercut displays ^^ (deliberate UPWARD punch >= 1.35 m/s over >= 0.11m)
            StrikePrompt.Uppercut => velUp >= 1.35f && velUp >= planarVel * 0.60f && runUp >= 0.11f,
            // HammerDown displays vv (deliberate DOWNWARD slam <= -1.35 m/s over >= 0.11m)
            StrikePrompt.HammerDown => velUp <= -1.35f && -velUp >= planarVel * 0.60f && runUp <= -0.11f,
            _ => false,
        };
        if (!matched) return false;

        matchedTravel = directionalRun;
        matchedSpeed = lastVelocity.Length();
        CommitStrike(now, matchedTravel, matchedSpeed);
        return true;
    }

    // Direct physical fist-through-circle hit (deliberate forward punch >= 1.25 m/s normal, >= 0.80 m/s for rapid Beatdown).
    // Requires `armed` so a single punch follow-through NEVER double-triggers two consecutive Beatdown hits!
    internal bool TryMatchDirectCircleHit(long now, Vector3 gazeForward, out Vector3 travel, out float speed, bool rapidFlurry = false)
    {
        travel = default;
        speed = 0f;
        if (!armed || !FistHeld || previousTick == 0) return false;
        long cd = rapidFlurry ? BeatdownCooldownMs : NormalCooldownMs;
        if (lastTriggerTick != 0 && now - lastTriggerTick < cd) return false;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return false;
        fwd = Vector2.Normalize(fwd);
        float velFwd = lastVelocity.X * fwd.X + lastVelocity.Y * fwd.Y;
        float speed3D = lastVelocity.Length();
        float minFwd = rapidFlurry ? 0.80f : 1.25f;
        float minRatio = rapidFlurry ? 0.55f : 0.70f;
        if (velFwd < minFwd || velFwd < speed3D * minRatio) return false;

        travel = directionalRun.LengthSquared() > 0.001f ? directionalRun : lastVelocity * 0.10f;
        speed = MathF.Max(speed3D, velFwd);
        CommitStrike(now, travel, speed);
        return true;
    }

    internal CombatStroke Sample(long now, uint generation, Vector3 hand, float grip, float index,
        bool swing = false, bool counterWindowActive = false, bool rapidFlurry = false)
    {
        long elapsed = now - previousTick;
        bool continuous = previousTick != 0 && elapsed > 0 && elapsed <= 85 &&
            origin == generation && Vector3.DistanceSquared(previous, hand) <= .36f * .36f;

        Vector3 stepVec = continuous ? hand - previous : default;
        float radius = new Vector2(hand.X, hand.Y).Length();
        float last = new Vector2(previous.X, previous.Y).Length();
        float outwardSpeed = continuous ? (radius - last) * 1000f / elapsed : 0f;
        float stepDist = continuous ? stepVec.Length() : 0f;
        float speed3D = continuous ? stepDist * 1000f / elapsed : 0f;
        float planarSpeed = continuous ?
            new Vector2(stepVec.X, stepVec.Y).Length() * 1000f / elapsed : 0f;

        if (continuous)
        {
            Vector3 instVel = stepVec * (1000f / elapsed);
            lastVelocity = Vector3.Lerp(lastVelocity, instVel, 0.65f);
            if (stepDist > 0.001f)
            {
                // Keep accumulating along axes moving in the same direction; reset immediately when hand reverses from wind-up to swing!
                directionalRun.X = (directionalRun.X * stepVec.X >= 0f) ? directionalRun.X + stepVec.X : stepVec.X;
                directionalRun.Y = (directionalRun.Y * stepVec.Y >= 0f) ? directionalRun.Y + stepVec.Y : stepVec.Y;
                directionalRun.Z = (directionalRun.Z * stepVec.Z >= 0f) ? directionalRun.Z + stepVec.Z : stepVec.Z;
            }
            else if (speed3D < 0.25f)
            {
                directionalRun = default;
            }
        }
        else
        {
            lastVelocity = default;
            directionalRun = default;
        }

        LastSpeed3D = speed3D;
        LastPlanarSpeed = planarSpeed;
        LastRadius = radius;

        // Arkham Shadow UpdateFistHeld: grip closed with 0.20s release grace window.
        if (grip >= .65f) fistHeldUntil = now + FistReleaseGraceMs;
        FistHeld = grip >= .65f || now <= fistHeldUntil;

        previousTick = now;
        previous = hand;
        origin = generation;

        if (!continuous)
        {
            armed = false;
            prevCounterWindow = counterWindowActive;
            CounterAccumulatedTravel = 0f;
            peakSpeed = 0f;
            directionalRun = default;
            return CombatStroke.None;
        }

        // Arkham Shadow PlayerCounter.UpdateHandMovement:
        // Integrates length(handVelocity) * dt (works with CLOSED FIST OR OPEN HAND — zero grip check!).
        if (counterWindowActive)
        {
            if (!prevCounterWindow)
            {
                CounterAccumulatedTravel = 0f;
                lastMoveTick = now;
            }
            if (speed3D >= 0.35f)
            {
                CounterAccumulatedTravel += stepDist;
                lastMoveTick = now;
            }
            else if (now - lastMoveTick > 200)
            {
                CounterAccumulatedTravel = 0f;
            }
        }
        else
        {
            CounterAccumulatedTravel = 0f;
        }
        prevCounterWindow = counterWindowActive;

        long cooldown = rapidFlurry ? BeatdownCooldownMs : NormalCooldownMs;
        bool cooldownClear = lastTriggerTick == 0 || now - lastTriggerTick >= cooldown;

        // Rearm punch symmetrically for both lead (left) and rear (right) hands.
        // During Beatdown, require an actual retraction (outwardSpeed < -0.16) or clear stop (speed3D < 0.38)
        // so one punch's follow-through never rearms mid-stroke, while same-hand pull-back rearms immediately!
        float rearmSpeed = rapidFlurry ? .38f : (swing ? .55f : .40f);
        float rearmOutward = rapidFlurry ? -.16f : (swing ? -.08f : -.14f);
        float rearmPlanar = rapidFlurry ? .42f : .50f;
        if (cooldownClear && ((radius <= .62f && planarSpeed < rearmPlanar) || speed3D < rearmSpeed || outwardSpeed < rearmOutward))
        {
            armed = true;
            guard = hand;
            peakSpeed = 0f;
        }

        if (!armed || !cooldownClear) return CombatStroke.None;

        if (speed3D > peakSpeed) peakSpeed = speed3D;

        Vector3 travel3D = hand - guard;
        float travelLenSq = travel3D.LengthSquared();
        float planarTravelSq = travel3D.X * travel3D.X + travel3D.Y * travel3D.Y;

        // Standard open-hand reach (used by offline tests / non-window reach).
        if (!counterWindowActive && grip <= .40f && index <= .85f && travelLenSq >= .16f * .16f &&
            ((radius >= .44f && outwardSpeed >= .70f) || (planarTravelSq >= .18f * .18f && planarSpeed >= .75f)))
        {
            armed = false;
            lastTriggerTick = now;
            StrokeTravel = travel3D;
            PeakSpeed = MathF.Max(peakSpeed, speed3D);
            peakSpeed = 0f;
            return CombatStroke.Reach;
        }

        // When waiting for a directional arrow (>>, <<, ^^, vv), let TryMatchDirectionalArrow handle it
        // so a wind-up movement NEVER consumes `armed` or triggers a cooldown lockout!
        if (swing) return CombatStroke.None;

        // Exact Arkham Shadow PunchDetector thresholds:
        // - Normal punch: >= 1.15 m/s over >= 0.15m
        // - Cape-Stun Beatdown rapid alternating punches: >= 0.72 m/s over >= 0.08m with 0.08s cooldown!
        float minTravel = rapidFlurry ? .08f : .15f;
        if (FistHeld && travelLenSq >= minTravel * minTravel)
        {
            bool fastEnough = rapidFlurry
                ? (planarSpeed >= .72f || speed3D >= .80f)
                : (planarSpeed >= 1.15f || outwardSpeed >= 1.15f || speed3D >= 1.25f);
            if (fastEnough)
            {
                armed = false;
                lastTriggerTick = now;
                StrokeTravel = travel3D;
                PeakSpeed = MathF.Max(peakSpeed, speed3D);
                peakSpeed = 0f;
                return CombatStroke.Strike;
            }
        }

        return CombatStroke.None;
    }

    // Exact Arkham Shadow PlayerCounter.CounterCheck (gesture-spec.md):
    // Works with CLOSED FIST OR OPEN HAND (no grip check!).
    // - Offscreen: hand.Z >= -0.45m, accumulatedTravel >= 0.22m, signed lateral reach <= -0.41m (left) or >= +0.41m (right).
    // - Onscreen:  hand.Z >= -0.45m, accumulatedTravel >= 0.22m, forward projection toward attacker >= 0.30m.
    internal static bool MatchesShadowCounter(Vector3 hand, float accumulatedTravel,
        Vector3 gazeForward, Vector3 toEnemy, bool isOnscreen)
    {
        if (hand.Z < OffscreenTooLow || accumulatedTravel < MinMoveDistCounter)
            return false;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return false;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        if (isOnscreen)
        {
            Vector2 toAttacker = new(toEnemy.X, toEnemy.Y);
            if (toAttacker.LengthSquared() < 1f) toAttacker = fwd;
            else toAttacker = Vector2.Normalize(toAttacker);
            float forwardToAttacker = hand.X * toAttacker.X + hand.Y * toAttacker.Y;
            return forwardToAttacker >= MinForwardOnscreen;
        }
        else
        {
            float enemyRight = toEnemy.X * right.X + toEnemy.Y * right.Y;
            float handRight = hand.X * right.X + hand.Y * right.Y;
            // Enemy on right -> reach right >= +0.41m; enemy on left -> reach left <= -0.41m.
            // If directly behind (|enemyRight| small), reaching either side >= 0.41m counters!
            if (MathF.Abs(enemyRight) < 25f)
                return MathF.Abs(handRight) >= OffscreenReachDist;
            return enemyRight > 0f ? handRight >= OffscreenReachDist : handRight <= -OffscreenReachDist;
        }
    }

    // Exact Arkham Shadow PunchLocationCheck (placement.md):
    // targetDistance * tan(angle(head->target, head->hand)) <= 0.25m (bypassed for Swing & Hammer).
    internal static bool PassesLocationCheck(Vector3 eye, Vector3 targetWorld, Vector3 handWorld, StrikePrompt prompt)
    {
        if (prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight or StrikePrompt.HammerDown)
            return true;
        Vector3 toTarget = targetWorld - eye;
        Vector3 toHand = handWorld - eye;
        float targetDist = toTarget.Length();
        float handDist = toHand.Length();
        if (targetDist < 1f || handDist < 1f) return true;
        float cos = Math.Clamp(Vector3.Dot(toTarget / targetDist, toHand / handDist), -1f, 1f);
        if (cos <= 0.1f) return false;
        float angle = MathF.Acos(cos);
        // Convert targetDist from Unreal cm to meters (100 uu = 1m)
        float lateralErrMeters = (targetDist * 0.01f) * MathF.Tan(angle);
        return lateralErrMeters <= PunchLocationMaxError;
    }

    internal static PunchDirection ClassifyPunch(Vector3 travel, Vector3 gazeForward, uint side)
    {
        float lenSq = travel.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < .06f * .06f) return PunchDirection.None;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return PunchDirection.None;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        float forwardAmt = travel.X * fwd.X + travel.Y * fwd.Y;
        float rightAmt = travel.X * right.X + travel.Y * right.Y;
        float upAmt = travel.Z;
        float planarLen = MathF.Sqrt(forwardAmt * forwardAmt + rightAmt * rightAmt);

        if (upAmt >= .12f && upAmt >= planarLen * 1.15f)
            return PunchDirection.Uppercut;

        if (upAmt <= -.08f && -upAmt >= planarLen * .65f)
            return PunchDirection.HammerDown;

        float inwardAmt = side == 0 ? rightAmt : -rightAmt;
        if (inwardAmt >= .04f && inwardAmt >= MathF.Abs(forwardAmt) * .50f)
            return side == 0 ? PunchDirection.SwingLeft : PunchDirection.SwingRight;

        if (forwardAmt >= .04f)
            return PunchDirection.Straight;

        return PunchDirection.None;
    }

    internal static bool MatchesPrompt(StrikePrompt prompt, PunchDirection direction, uint side) => prompt switch
    {
        StrikePrompt.Straight => direction == PunchDirection.Straight,
        StrikePrompt.Flurry => direction != PunchDirection.None,
        StrikePrompt.SwingLeft => side == 0 && direction == PunchDirection.SwingLeft,
        StrikePrompt.SwingRight => side == 1 && direction == PunchDirection.SwingRight,
        StrikePrompt.Uppercut => direction == PunchDirection.Uppercut,
        StrikePrompt.HammerDown => direction == PunchDirection.HammerDown,
        _ => direction != PunchDirection.None,
    };

    internal static bool MatchesPromptTravel(StrikePrompt prompt, Vector3 travel, Vector3 gazeForward, uint side)
    {
        PunchDirection classified = ClassifyPunch(travel, gazeForward, side);
        if (MatchesPrompt(prompt, classified, side)) return true;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return false;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);
        float forwardAmt = travel.X * fwd.X + travel.Y * fwd.Y;
        float rightAmt = travel.X * right.X + travel.Y * right.Y;
        float inwardAmt = side == 0 ? rightAmt : -rightAmt;

        return prompt switch
        {
            StrikePrompt.Straight => forwardAmt >= .035f,
            // SwingLeft displays >> (swing rightward across jaw); SwingRight displays << (swing leftward across jaw)
            StrikePrompt.SwingLeft => rightAmt >= .025f || (side == 0 && inwardAmt >= .02f),
            StrikePrompt.SwingRight => rightAmt <= -.025f || (side == 1 && inwardAmt >= .02f),
            StrikePrompt.Uppercut => travel.Z >= .055f,
            StrikePrompt.HammerDown => travel.Z <= -.055f,
            StrikePrompt.Flurry => travel.LengthSquared() >= .05f * .05f,
            _ => false,
        };
    }

    internal static bool PointsAt(Vector3 hand, Vector3 enemy)
    {
        hand.Z = 0; enemy.Z = 0;
        float lengths = hand.Length() * enemy.Length();
        return lengths > .0001f && Vector3.Dot(hand, enemy) >= .6427876f * lengths;
    }
}
