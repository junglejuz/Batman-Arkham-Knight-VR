using System;
using System.Numerics;

namespace AKVRRoomscale;

internal enum CombatStroke { None, Strike, Reach }

internal enum PunchDirection { None, Straight, SwingLeft, SwingRight, Uppercut, HammerDown }

internal enum StrikePrompt { None, Straight, SwingLeft, SwingRight, Uppercut, HammerDown, Flurry }

internal enum StrikeZone { Chest, Head, LeftChest, RightChest }

internal struct CombatHandMotion
{
    private Vector3 previous, guard, counterOrigin;
    private long previousTick, lastTriggerTick, lastCounterTick;
    private uint origin;
    private bool armed, counterArmed, prevCounterWindow;
    private float peakSpeed;

    internal const float CriticalSpeedThreshold = 1.95f;
    private const long NormalCooldownMs = 110;
    private const long FlurryCooldownMs = 70;
    private const long CounterCooldownMs = 220;

    internal Vector3 StrokeTravel { get; private set; }
    internal float PeakSpeed { get; private set; }
    internal float LastSpeed3D { get; private set; }
    internal float LastPlanarSpeed { get; private set; }
    internal float LastOutwardSpeed { get; private set; }
    internal float LastRadius { get; private set; }
    internal Vector3 LastDelta { get; private set; }

    internal CombatStroke Sample(long now, uint generation, Vector3 hand, float grip, float index,
        bool swing = false, bool counterWindowActive = false, bool rapidFlurry = false)
    {
        long elapsed = now - previousTick;
        bool continuous = previousTick != 0 && elapsed > 0 && elapsed <= 85 &&
            origin == generation && Vector3.DistanceSquared(previous, hand) <= .36f * .36f;

        float radius = new Vector2(hand.X, hand.Y).Length();
        float last = new Vector2(previous.X, previous.Y).Length();
        float outwardSpeed = continuous ? (radius - last) * 1000f / elapsed : 0f;
        float speed3D = continuous ? Vector3.Distance(hand, previous) * 1000f / elapsed : 0f;
        float planarSpeed = continuous ?
            new Vector2(hand.X - previous.X, hand.Y - previous.Y).Length() * 1000f / elapsed : 0f;

        LastDelta = continuous ? hand - previous : default;
        LastSpeed3D = speed3D;
        LastPlanarSpeed = planarSpeed;
        LastOutwardSpeed = outwardSpeed;
        LastRadius = radius;

        previousTick = now;
        previous = hand;
        origin = generation;

        if (!continuous)
        {
            armed = false;
            counterArmed = false;
            prevCounterWindow = counterWindowActive;
            peakSpeed = 0f;
            return CombatStroke.None;
        }

        // Independent counter tracker: never blocked by a recent punch's armed=false state!
        // Snapshots counterOrigin the instant a blue counter window opens or whenever hand slows down.
        bool counterCooldownClear = lastCounterTick == 0 || now - lastCounterTick >= CounterCooldownMs;
        if (counterWindowActive && (!prevCounterWindow || !counterArmed || speed3D < .35f))
        {
            counterArmed = true;
            counterOrigin = hand;
        }
        prevCounterWindow = counterWindowActive;

        // Deliberate Counter / Parry check (requires real >= 10cm movement AND >= 0.55 m/s speed — never triggers still!).
        if (counterWindowActive && counterArmed && counterCooldownClear && grip <= .88f)
        {
            Vector3 cTravel = hand - counterOrigin;
            float cDistSq = cTravel.LengthSquared();
            if (cDistSq >= .10f * .10f && (speed3D >= .55f || planarSpeed >= .55f))
            {
                counterArmed = false;
                armed = false;
                lastCounterTick = now;
                lastTriggerTick = now;
                StrokeTravel = cTravel;
                PeakSpeed = MathF.Max(peakSpeed, speed3D);
                peakSpeed = 0f;
                return CombatStroke.Reach;
            }
        }

        long cooldown = rapidFlurry ? FlurryCooldownMs : NormalCooldownMs;
        bool cooldownClear = lastTriggerTick == 0 || now - lastTriggerTick >= cooldown;

        // Rearm punch cleanly for both lead (left) and rear (right) hands.
        if (cooldownClear && ((radius <= .62f && planarSpeed < .55f) || speed3D < .35f || outwardSpeed < -.15f))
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

        // Standard open-hand reach (outside active counter window, e.g. unit tests / pre-reach).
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

        // Closed fist punch (straight, side hook, uppercut, hammer-down, or rapid flurry).
        // Always accepts planarSpeed >= 0.70 m/s so lateral arc hooks register just as crisply as straight punches!
        float minTravel = rapidFlurry ? .075f : .09f;
        if (grip >= .55f && travelLenSq >= minTravel * minTravel)
        {
            bool fastEnough = rapidFlurry
                ? (planarSpeed >= .55f || speed3D >= .65f)
                : (planarSpeed >= .70f || outwardSpeed >= .70f || speed3D >= .80f);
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
            StrikePrompt.Straight => forwardAmt >= .04f,
            StrikePrompt.SwingLeft => side == 0 && (inwardAmt >= .025f || MathF.Abs(rightAmt) >= .05f),
            StrikePrompt.SwingRight => side == 1 && (inwardAmt >= .025f || MathF.Abs(rightAmt) >= .05f),
            StrikePrompt.Uppercut => travel.Z >= .07f,
            StrikePrompt.HammerDown => travel.Z <= -.07f,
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
