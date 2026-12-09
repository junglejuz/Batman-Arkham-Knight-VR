using System;
using System.Numerics;

namespace AKVRRoomscale;

internal enum CombatStroke { None, Strike, Reach }

internal enum PunchDirection { None, Straight, SwingLeft, SwingRight, Uppercut, HammerDown }

internal enum StrikePrompt
{
    None,
    Straight,
    SwingLeft,
    SwingRight,
    Uppercut,
    HammerDown,
    DiagUpRight,
    DiagUpLeft,
    DiagDownRight,
    DiagDownLeft,
    BatclawPull,
    Flurry,
}

internal enum StrikeZone { Chest, Head, LeftChest, RightChest }

internal struct CombatHandMotion
{
    private Vector3 previous, guard, lastVelocity, directionalRun;
    // Per-axis peak |velocity| of the current directional run; an axis resets together with its run,
    // so a wind-up in the opposite direction never counts toward the swing's weight.
    private Vector3 runPeak;
    // Best unmatched arrow attempt since the last reset (for the combo-expiry diagnostic only).
    private float diagRunAlong, diagPeak, diagVelAlong;
    private int diagNoFist, diagCooldown;
    private long rejectLoggedAt;
    // Set when a real-looking arrow swing was rejected; MotionCombat logs and clears it (rate-limited, rare).
    internal string? PendingRejection;
    internal long PendingRejectionAt;
    private long previousTick, lastTriggerTick, fistHeldUntil, lastMoveTick;
    private double previousSeconds; // high-resolution timestamp of the previous sample (0 = none)
    private uint origin;
    private bool armed, prevCounterWindow;
    private float peakSpeed, maxFwdX;
    // Contact tracking: a committed strike lands when the fist decelerates (or after a short cap).
    private bool contactPending;
    private long contactCommitTick;
    private float contactPeak;

    // Exact Arkham Shadow build 350961 constants (gesture-spec.md & counter-constants.json):
    internal const float CriticalSpeedThreshold = 3.20f;      // GetPunchLandData critical-speed literal
    internal const float MinMoveDistCounter = 0.22f;          // MIN_MOVE_DIST_ONSCREEN / OFFSCREEN = 0.22m
    internal const float OffscreenReachDist = 0.41f;          // OFFSCREEN_REACH_DIST = 0.41m
    internal const float OffscreenTooLow = -0.45f;            // OFFSCREEN_TOO_LOW = 0.45m below head
    internal const float MinForwardOnscreen = 0.30f;          // MIN_FORWARD_ONSCREEN = 0.30m
    internal const float PunchLocationMaxError = 0.48f;       // Generous guide-cone tolerance (hit marks guide your punch, not pinpoint needles!)
    private const long FistReleaseGraceMs = 200;              // UpdateFistHeld 0.20s release grace
    // Per-hand cooldown after a committed strike (Arkham Shadow PunchDetector 0.50 s, live-tunable).
    private static long NormalCooldownMs => (long)(CombatTuning.Current.HandCooldownSeconds * 1000f);

    internal Vector3 StrokeTravel { get; private set; }
    internal float PeakSpeed { get; private set; }
    internal float CounterAccumulatedTravel { get; private set; }
    internal float LastSpeed3D { get; private set; }
    internal float LastPlanarSpeed { get; private set; }
    internal float LastRadius { get; private set; }
    internal bool FistHeld { get; private set; }

    internal void ResetCounterAccumulation() => CounterAccumulatedTravel = 0f;

    internal bool ContactPending => contactPending;

    // True once the committed stroke has reached its contact moment: speed has dropped below
    // ContactDecelRatio of the stroke's peak, or ContactMaxDelaySeconds elapsed. Consumes the pending contact.
    internal bool TryReachContact(long now)
    {
        if (!contactPending) return false;
        var t = CombatTuning.Current;
        bool decelerated = contactPeak > 0f && LastSpeed3D <= contactPeak * t.ContactDecelRatio;
        bool timedOut = now - contactCommitTick >= (long)(t.ContactMaxDelaySeconds * 1000f);
        if (!decelerated && !timedOut) return false;
        contactPending = false;
        return true;
    }

    internal void CancelContact() => contactPending = false;

    internal void CommitStrike(long now, Vector3 travel, float speed)
    {
        contactPending = true;
        contactCommitTick = now;
        contactPeak = MathF.Max(speed, LastSpeed3D);
        armed = false;
        lastTriggerTick = now;
        maxFwdX = previous.X;
        StrokeTravel = travel;
        PeakSpeed = speed;
        peakSpeed = 0f;
        directionalRun = default;
        runPeak = default;
        ResetArrowDiagnostics();
    }

    internal void ResetArrowDiagnostics()
    {
        diagRunAlong = diagPeak = diagVelAlong = 0f;
        diagNoFist = diagCooldown = 0;
        PendingRejection = null;
    }

    internal string ArrowDiagnostics(long now) =>
        $"run={diagRunAlong * 100f:F0}cm peak={diagPeak:F2} along={diagVelAlong:F2} noFist={diagNoFist} cdFrames={diagCooldown} sinceHit={(lastTriggerTick == 0 ? -1 : now - lastTriggerTick)}ms";

    internal static bool IsDirectionalPrompt(StrikePrompt prompt) => prompt is
        StrikePrompt.SwingLeft or StrikePrompt.SwingRight or
        StrikePrompt.Uppercut or StrikePrompt.HammerDown or
        StrikePrompt.DiagUpRight or StrikePrompt.DiagUpLeft or
        StrikePrompt.DiagDownRight or StrikePrompt.DiagDownLeft;

    internal static (float Right, float Up) DirectionalPromptAxis(StrikePrompt prompt) => prompt switch
    {
        StrikePrompt.SwingLeft => (1f, 0f),                      // >> (rightward)
        StrikePrompt.SwingRight => (-1f, 0f),                    // << (leftward)
        StrikePrompt.Uppercut => (0f, 1f),                       // ^^ (upward)
        StrikePrompt.HammerDown => (0f, -1f),                    // vv (downward)
        StrikePrompt.DiagUpRight => (0.7071068f, 0.7071068f),    // ↗ (up-right 45 deg)
        StrikePrompt.DiagUpLeft => (-0.7071068f, 0.7071068f),    // ↖ (up-left 45 deg)
        StrikePrompt.DiagDownRight => (0.7071068f, -0.7071068f), // ↘ (down-right 45 deg)
        StrikePrompt.DiagDownLeft => (-0.7071068f, -0.7071068f), // ↙ (down-left 45 deg)
        _ => (0f, 0f),
    };

    // How far (uu) a fist path looks from the indicator as seen from the eye: both ends of the path are pushed
    // along their eye rays to the indicator's depth, and the closest distance from the indicator to that
    // projected line is returned (so a slash that crosses the arrow on screen reads as ~0).
    internal static float PerceivedIndicatorError(Vector3 eye, Vector3 indicator, Vector3 handFrom, Vector3 handTo)
    {
        Vector3 toIndicator = indicator - eye;
        float depth = toIndicator.Length();
        if (!float.IsFinite(depth) || depth < 1f) return 0f;
        // Project onto the screen plane through the indicator (perpendicular to the eye->indicator ray).
        Vector3 n = toIndicator / depth;
        Vector3 a = handFrom - eye, b = handTo - eye;
        float da = Vector3.Dot(a, n), db = Vector3.Dot(b, n);
        const float minAhead = 5f; // a point at or behind the eye has no screen position
        if (da < minAhead && db < minAhead) return float.MaxValue;
        if (da < minAhead) { a = b; da = db; } else if (db < minAhead) { b = a; db = da; }
        Vector3 pa = eye + a * (depth / da), pb = eye + b * (depth / db);
        return PathDistanceToIndicator(indicator, pa, pb);
    }

    // Closest 3D distance (uu) between this frame's fist path and the indicator: a physical slide-through.
    internal static float PathDistanceToIndicator(Vector3 indicator, Vector3 handFrom, Vector3 handTo)
    {
        Vector3 seg = handTo - handFrom;
        float lenSq = seg.LengthSquared();
        float t = lenSq > 1e-4f ? Math.Clamp(Vector3.Dot(indicator - handFrom, seg) / lenSq, 0f, 1f) : 0f;
        return Vector3.Distance(handFrom + seg * t, indicator);
    }

    // Wind-up-proof directional arrow swing detector (supports all 4 cardinal + 4 diagonal 45-deg Arkham Shadow arrows!):
    // Projects fist velocity + monotonic directional run onto the exact arrow direction (dirRight, dirUp).
    // Moving your hand the opposite way to wind up NEVER triggers a false punch and NEVER locks out cooldown!
    // `locationOk`: the fist path came near the indicator during this swing (full swings need it).
    // `passThrough`: the fist just physically slid through the indicator (allows a shorter, lighter swipe).
    // Both still require motion ALONG the arrow, so a swipe the wrong way never counts.
    internal bool TryMatchDirectionalArrow(long now, StrikePrompt prompt, Vector3 gazeForward,
        out Vector3 matchedTravel, out float matchedSpeed, bool locationOk = true, bool passThrough = false)
    {
        matchedTravel = default;
        matchedSpeed = 0f;
        if (previousTick == 0 || !IsDirectionalPrompt(prompt)) return false;
        if (!FistHeld) { ++diagNoFist; return false; }
        if (lastTriggerTick != 0 && now - lastTriggerTick < NormalCooldownMs) { ++diagCooldown; return false; }

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return false;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        float velFwd = lastVelocity.X * fwd.X + lastVelocity.Y * fwd.Y;
        float velRight = lastVelocity.X * right.X + lastVelocity.Y * right.Y;
        float velUp = lastVelocity.Z;

        float runRight = directionalRun.X * right.X + directionalRun.Y * right.Y;
        float runUp = directionalRun.Z;

        var (dirRight, dirUp) = DirectionalPromptAxis(prompt);
        float velAlong = velRight * dirRight + velUp * dirUp;
        float runAlong = runRight * dirRight + runUp * dirUp;
        float screenSpeed = MathF.Sqrt(velRight * velRight + velUp * velUp);
        float runScreen = MathF.Sqrt(runRight * runRight + runUp * runUp);
        // Weight of the whole swing so far (each axis peaks only within its current, same-direction run).
        float swingPeak = runPeak.Length();

        // Deliberate swipe in the arrow direction, judged over the whole stroke (Shadow PunchDetector): >= 15 cm along
        // the arrow, a swing that peaked at full punch speed, and a hand still carrying momentum along the arrow.
        // The old single-frame rule (>= 2.0 m/s along the arrow at the exact frame 15 cm was reached) dropped real
        // uppercuts and diagonals that were slightly off-axis or already slowing.
        var tuning = CombatTuning.Current;
        bool fullSwing = locationOk &&
            runAlong >= tuning.SwingMinTravel &&
            runAlong >= runScreen * 0.60f &&
            swingPeak >= tuning.SwingMinSpeed &&
            velAlong >= tuning.SwingAlongMinSpeed &&
            velAlong >= screenSpeed * 0.50f &&
            velAlong >= MathF.Abs(velFwd) * 0.30f;
        // Slide-through: shorter travel and no peak requirement, but a cleaner direction (within ~53 deg of the arrow).
        bool slideThrough = passThrough &&
            runAlong >= tuning.PassThroughMinTravel &&
            runAlong >= runScreen * 0.60f &&
            velAlong >= tuning.SwingAlongMinSpeed &&
            velAlong >= screenSpeed * 0.60f &&
            velAlong >= MathF.Abs(velFwd) * 0.30f;
        bool matched = fullSwing || slideThrough;
        if (!matched)
        {
            // A swing that clearly looks like an attempt at this arrow: remember the first rule it broke.
            if (PendingRejection is null && runAlong >= tuning.SwingMinTravel && swingPeak >= tuning.SwingMinSpeed * 0.8f)
            {
                string reason = !locationOk && !passThrough ? "location"
                    : swingPeak < tuning.SwingMinSpeed ? "peak"
                    : velAlong < tuning.SwingAlongMinSpeed ? "slowAtEnd"
                    : runAlong < runScreen * 0.60f || velAlong < screenSpeed * 0.50f ? "direction"
                    : "forward";
                if (now - rejectLoggedAt > 400)
                {
                    PendingRejection = $"reason={reason} run={runAlong * 100f:F0}cm peak={swingPeak:F2} along={velAlong:F2} " +
                        $"screen={screenSpeed:F2} fwd={velFwd:F2} loc={locationOk} pass={passThrough}";
                    rejectLoggedAt = PendingRejectionAt = now;
                }
            }
            if (runAlong > diagRunAlong) diagRunAlong = runAlong;
            if (runAlong > 0f && swingPeak > diagPeak) diagPeak = swingPeak;
            if (velAlong > diagVelAlong) diagVelAlong = velAlong;
            return false;
        }

        matchedTravel = directionalRun;
        matchedSpeed = lastVelocity.Length();
        CommitStrike(now, matchedTravel, matchedSpeed);
        return true;
    }

    // Direct physical forward punch detector for regular circles & Punch-To teleport openers.
    // Uses monotonic forward travel (`directionalRun.X >= 5.5cm`) instead of brittle `armed` guard pauses so quick jabs NEVER miss!
    internal bool TryMatchDirectCircleHit(long now, Vector3 gazeForward, out Vector3 travel, out float speed,
        bool locationOk = true, bool passThrough = false)
    {
        travel = default;
        speed = 0f;
        if (!FistHeld || previousTick == 0) return false;
        if (lastTriggerTick != 0 && now - lastTriggerTick < NormalCooldownMs) return false;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < .0001f) return false;
        fwd = Vector2.Normalize(fwd);
        float velFwd = lastVelocity.X * fwd.X + lastVelocity.Y * fwd.Y;
        float runFwd = directionalRun.X * fwd.X + directionalRun.Y * fwd.Y;
        float speed3D = lastVelocity.Length();
        var tuning = CombatTuning.Current;
        bool fullPunch = locationOk && velFwd >= tuning.PunchMinSpeed && runFwd >= tuning.PunchMinTravel;
        // Slide-through: the fist passed through the circle while still driving forward.
        bool slideThrough = passThrough && velFwd >= tuning.SwingAlongMinSpeed && runFwd >= tuning.PassThroughMinTravel;
        if (!(fullPunch || slideThrough) || velFwd < speed3D * 0.45f) return false;

        travel = directionalRun.LengthSquared() > 0.001f ? directionalRun : lastVelocity * 0.10f;
        speed = MathF.Max(speed3D, velFwd);
        CommitStrike(now, travel, speed);
        return true;
    }

    // Any-speed (fast OR slow) 1-to-1 physical punch detector for Beatdown (5->4->3->2->1) and regular 3-hit (3->2->1) countdowns.
    // The circle acts purely as a visual guide (no brittle eye-ray rejection); requires >= 5.5cm intentional forward stroke
    // from `guard` at >= 0.38 m/s so off-hand shoulder sway NEVER double-triggers two numbers at once, while follow-through
    // stays disarmed until you pull back >= 5.5cm!
    internal bool TryMatchBeatdownPunch(long now, Vector3 handLocal, bool directFistHit, bool locMatched,
        out Vector3 travel, out float speed)
    {
        travel = default;
        speed = 0f;
        if (!armed || !FistHeld || previousTick == 0) return false;

        float velFwd = lastVelocity.X;
        float speed3D = lastVelocity.Length();
        float fwdFromGuard = handLocal.X - guard.X;

        // Require an actual intentional forward punch stroke (>= 5.5cm from guard at >= 0.38 m/s) —
        // works at ANY punch speed (slow or fast), never requires pinpoint circle overlap, and immune to off-hand sway!
        var tuning = CombatTuning.Current;
        bool hit = fwdFromGuard >= tuning.BeatdownMinTravel && velFwd >= tuning.BeatdownMinSpeed && velFwd >= speed3D * 0.45f;
        if (!hit) return false;

        travel = directionalRun.LengthSquared() > 0.001f ? directionalRun : (handLocal - guard);
        if (travel.LengthSquared() < 0.001f) travel = lastVelocity * 0.10f;
        speed = MathF.Max(speed3D, velFwd);
        CommitStrike(now, travel, speed);
        return true;
    }

    // Batclaw Yank / Pull-Back gesture (Arkham Shadow 1-to-1):
    // Works with fist OR open/trigger hand. Tracks furthest forward extension `maxPullX`;
    // fires the instant you yank your hand back toward your chest (velFwd <= -0.75 m/s over >= 8.5cm).
    internal bool TryMatchPullBack(long now, Vector3 handLocal, ref float maxPullX, out float pullSpeed)
    {
        pullSpeed = 0f;
        if (previousTick == 0) return false;
        if (!float.IsFinite(maxPullX) || handLocal.X > maxPullX)
            maxPullX = handLocal.X;
        float pulledDist = maxPullX - handLocal.X;
        float velBack = -lastVelocity.X;
        if (pulledDist < 0.085f || velBack < 0.75f) return false;

        pullSpeed = velBack;
        CommitStrike(now, new Vector3(-pulledDist, 0f, 0f), velBack);
        return true;
    }

    // `seconds` is an optional high-resolution timestamp (Stopwatch). Hand speed is computed from it when present,
    // because Environment.TickCount64 only advances in ~15.6 ms steps and makes slow motions read as fast spikes.
    internal CombatStroke Sample(long now, uint generation, Vector3 hand, float grip, float index,
        bool swing = false, bool counterWindowActive = false, bool rapidFlurry = false, double seconds = double.NaN)
    {
        long elapsedMs = now - previousTick;
        bool precise = !double.IsNaN(seconds) && previousSeconds > 0.0;
        float dt = precise ? (float)(seconds - previousSeconds) : elapsedMs / 1000f;
        // Frames that share a clock reading carry no new timing information: treat them as "no new sample"
        // instead of a tracking break (which wiped velocity, swing travel and the pending contact).
        if (previousTick != 0 && dt <= 0.0005f && origin == generation)
        {
            float heldGrip = CombatTuning.Current.FistGrip;
            if (grip >= heldGrip) fistHeldUntil = now + FistReleaseGraceMs;
            FistHeld = grip >= heldGrip || now <= fistHeldUntil;
            return CombatStroke.None;
        }
        bool continuous = previousTick != 0 && dt > 0f && dt <= 0.085f &&
            origin == generation && Vector3.DistanceSquared(previous, hand) <= .36f * .36f;

        Vector3 stepVec = continuous ? hand - previous : default;
        float radius = new Vector2(hand.X, hand.Y).Length();
        float last = new Vector2(previous.X, previous.Y).Length();
        float outwardSpeed = continuous ? (radius - last) / dt : 0f;
        float stepDist = continuous ? stepVec.Length() : 0f;
        float speed3D = continuous ? stepDist / dt : 0f;
        float planarSpeed = continuous ?
            new Vector2(stepVec.X, stepVec.Y).Length() / dt : 0f;

        if (continuous)
        {
            Vector3 instVel = stepVec / dt;
            lastVelocity = Vector3.Lerp(lastVelocity, instVel, 0.65f);
            if (stepDist > 0.001f)
            {
                if (directionalRun.X * stepVec.X < 0f) runPeak.X = 0f;
                if (directionalRun.Y * stepVec.Y < 0f) runPeak.Y = 0f;
                if (directionalRun.Z * stepVec.Z < 0f) runPeak.Z = 0f;
                // Keep accumulating along axes moving in the same direction; reset immediately when hand reverses from wind-up to swing!
                directionalRun.X = (directionalRun.X * stepVec.X >= 0f) ? directionalRun.X + stepVec.X : stepVec.X;
                directionalRun.Y = (directionalRun.Y * stepVec.Y >= 0f) ? directionalRun.Y + stepVec.Y : stepVec.Y;
                directionalRun.Z = (directionalRun.Z * stepVec.Z >= 0f) ? directionalRun.Z + stepVec.Z : stepVec.Z;
            }
            else if (speed3D < 0.25f)
            {
                directionalRun = default;
            }
            // Swing travel only counts while the hand carries momentum: a slow drift followed by a
            // quick flick must not add up to a full swing.
            if (speed3D < CombatTuning.Current.SwingRunMinSpeed) directionalRun = default;
            runPeak = directionalRun == default ? default : Vector3.Max(runPeak, Vector3.Abs(lastVelocity));
        }
        else
        {
            lastVelocity = default;
            directionalRun = default;
            runPeak = default;
        }

        LastSpeed3D = speed3D;
        LastPlanarSpeed = planarSpeed;
        if (contactPending && speed3D > contactPeak) contactPeak = speed3D;
        LastRadius = radius;

        // Arkham Shadow UpdateFistHeld: grip closed with 0.20s release grace window (0.50 threshold so natural fists never drop mid-punch).
        float fistGrip = CombatTuning.Current.FistGrip;
        if (grip >= fistGrip) fistHeldUntil = now + FistReleaseGraceMs;
        FistHeld = grip >= fistGrip || now <= fistHeldUntil;

        previousTick = now;
        previousSeconds = double.IsNaN(seconds) ? 0.0 : seconds;
        previous = hand;
        origin = generation;

        if (!continuous)
        {
            armed = false;
            contactPending = false;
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

        if (rapidFlurry)
        {
            // Beatdown physical hysteresis rearm (ZERO time cooldown!):
            // Track furthest forward extension `maxFwdX` while disarmed; the instant the fist pulls back >= 5.5cm
            // (or actively retracts backward), rearm immediately so the next punch fires at ANY speed (fast or slow),
            // while forward follow-through NEVER rearms or double-triggers!
            if (!armed)
            {
                if (hand.X > maxFwdX) maxFwdX = hand.X;
                bool pulledBack = (maxFwdX - hand.X >= 0.055f) ||
                    lastVelocity.X <= -0.22f || outwardSpeed <= -0.22f;
                if (pulledBack)
                {
                    armed = true;
                    guard = hand;
                    peakSpeed = 0f;
                }
            }
            else if (hand.X < guard.X || lastVelocity.X < 0.15f)
            {
                // Keep guard anchored at the hand while resting/hovering or pulling back so `hand.X - guard.X`
                // strictly measures the forward travel of the current punch (prevents off-hand sway double-triggers!).
                guard = hand;
            }
            // Let TryMatchBeatdownPunch handle Beatdown strikes directly so Sample() NEVER prematurely
            // consumes `armed` before the fist reaches the Beatdown circle!
            return CombatStroke.None;
        }

        bool cooldownClear = lastTriggerTick == 0 || now - lastTriggerTick >= NormalCooldownMs;

        // Rearm punch symmetrically for both lead (left) and rear (right) hands.
        float rearmSpeed = swing ? .55f : .40f;
        float rearmOutward = swing ? -.08f : -.14f;
        if (cooldownClear && ((radius <= .62f && planarSpeed < .50f) || speed3D < rearmSpeed || outwardSpeed < rearmOutward))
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
            maxFwdX = hand.X;
            StrokeTravel = travel3D;
            PeakSpeed = MathF.Max(peakSpeed, speed3D);
            peakSpeed = 0f;
            return CombatStroke.Reach;
        }

        // When waiting for a directional arrow (>>, <<, ^^, vv), let TryMatchDirectionalArrow handle it
        // so a wind-up movement NEVER consumes `armed` or triggers a cooldown lockout!
        if (swing) return CombatStroke.None;

        // Normal punch (regular circle & distant Punch-To opener), Arkham Shadow PunchDetector:
        // a full stroke of >= 15 cm whose peak reached >= 1.0 m/s and that is still moving with intent.
        var punchTuning = CombatTuning.Current;
        // Shadow checks speed when the swing completes: the hand must still be moving at >= PunchMinSpeed.
        if (FistHeld && travelLenSq >= punchTuning.PunchMinTravel * punchTuning.PunchMinTravel &&
            lastVelocity.Length() >= punchTuning.PunchMinSpeed && speed3D >= punchTuning.PunchMinSpeed * 0.7f)
        {
            armed = false;
            lastTriggerTick = now;
            maxFwdX = hand.X;
            StrokeTravel = travel3D;
            PeakSpeed = MathF.Max(peakSpeed, speed3D);
            peakSpeed = 0f;
            contactPending = true;
            contactCommitTick = now;
            contactPeak = PeakSpeed;
            return CombatStroke.Strike;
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

    // Exact Arkham Shadow PunchLocationCheck (placement.md) with generous guide tolerance:
    // Bypassed for all directional swipes so arrow guides never require pinpoint fist overlap.
    internal static bool PassesLocationCheck(Vector3 eye, Vector3 targetWorld, Vector3 handWorld, StrikePrompt prompt)
    {
        if (IsDirectionalPrompt(prompt))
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
