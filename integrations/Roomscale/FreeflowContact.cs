using System;
using System.Numerics;

namespace AKVRRoomscale;

internal readonly record struct ComboPromptStep(
    StrikePrompt Prompt,
    StrikeZone Zone,
    int FlurryRemaining = 0,
    bool HasPreviewNext = false,
    StrikeZone NextZone = StrikeZone.Chest,
    bool HasPreviewSecond = false,
    StrikeZone SecondZone = StrikeZone.Chest,
    bool RequireZoneHand = false,
    int FlurryTotal = 0,
    int FlurryCountdownStart = 0);

internal static class FreeflowContact
{
    // Arkham Shadow HUD Beatdown/Sequential timings (COMBAT_GAMEPLAY_HANDOFF.md): show = 0.125s, hit-pulse = 0.10s
    internal const float PromptShowMs = 125f;
    internal const float HitPulseMs = 100f;
    // Arkham Shadow Cape-Stun Beatdown: 8 rapid punches (4 fill-up punches -> 4 -> 3 -> 2 -> 1 -> explosive finisher)
    internal const int DefaultBeatdownHits = 8;
    internal const int DefaultBeatdownCountdownStart = 4;
    internal const float BeatdownFillMinScale = 0.20f;
    internal const float BeatdownFillMaxScale = 0.96f;
    internal const float BeatdownFillAnimMs = 110f;

    internal static bool SweepsBody(Vector3 from, Vector3 to, Vector3 center, float radius, float halfHeight)
    {
        if (!float.IsFinite(radius) || !float.IsFinite(halfHeight) || radius <= 0 || halfHeight <= 0) return false;
        Vector3 delta = to - from;
        int steps = Math.Clamp((int)MathF.Ceiling(delta.Length() / 3f), 1, 32);
        float reach = radius + 7f;
        for (int i = 0; i <= steps; ++i)
        {
            Vector3 point = from + delta * (i / (float)steps) - center;
            if (MathF.Abs(point.Z) <= halfHeight + 5f &&
                point.X * point.X + point.Y * point.Y <= reach * reach) return true;
        }
        return false;
    }

    internal static bool IsSwing(Vector3 travel, Vector3 toward, uint side)
    {
        var forward = new Vector2(toward.X, toward.Y);
        if (forward.LengthSquared() < 1f) return false;
        forward = Vector2.Normalize(forward);
        float lateral = -forward.Y * travel.X + forward.X * travel.Y;
        return lateral * (side == 0 ? 1f : -1f) >= .012f;
    }

    internal static float ScoreGazeTarget(Vector3 eye, Vector3 gazeForward, Vector3 enemyPos,
        float maxRange = 750f, float maxAngleDeg = 34f, float maxVerticalDelta = 170f)
    {
        Vector3 delta = enemyPos - eye;
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y) || !float.IsFinite(delta.Z))
            return float.PositiveInfinity;
        if (MathF.Abs(delta.Z) > maxVerticalDelta) return float.PositiveInfinity;

        float distSq = delta.LengthSquared();
        if (distSq < 1f || distSq > maxRange * maxRange) return float.PositiveInfinity;

        float fwdLenSq = gazeForward.LengthSquared();
        if (!float.IsFinite(fwdLenSq) || fwdLenSq < .25f) return float.PositiveInfinity;

        Vector3 dir = Vector3.Normalize(delta);
        Vector3 fwd = Vector3.Normalize(gazeForward);
        float cos = Vector3.Dot(dir, fwd);
        float minCos = MathF.Cos(maxAngleDeg * (MathF.PI / 180f));
        if (cos < minCos) return float.PositiveInfinity;

        float angleError = 1f - cos;
        float distNorm = MathF.Sqrt(distSq) / maxRange;
        return angleError * 4.0f + distNorm * 0.25f;
    }

    internal const int PatternCount = 10;

    // Full 10-pattern Arkham Shadow combo library + Cape Stun 8-hit Beatdown Flurry (4 fill-up + 4->3->2->1 countdown).
    // Every directional arrow finisher is reachable on phase 1 (or after a 3-circle chain) before focus drops on throw.
    internal static ComboPromptStep NextComboStep(int comboStep, int lastHand, bool enemyStunned, int pattern = 0,
        int beatdownHits = DefaultBeatdownHits, int beatdownCountdownStart = DefaultBeatdownCountdownStart)
    {
        if (enemyStunned)
        {
            int total = Math.Clamp(beatdownHits, 5, 12);
            int countdown = Math.Clamp(beatdownCountdownStart, 1, Math.Min(5, total));
            int rem = total - ((comboStep - 1) % total);
            return new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest,
                FlurryRemaining: rem, FlurryTotal: total, FlurryCountdownStart: countdown);
        }

        int phase = ((comboStep - 1) % 4 + 4) % 4;
        int p = ((pattern % PatternCount) + PatternCount) % PatternCount;
        return p switch
        {
            // Pattern 0: Chest Circle -> Diagonal Up-Left (↖)
            0 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.DiagUpLeft, StrikeZone.RightChest),
                2 => new ComboPromptStep(StrikePrompt.DiagDownRight, StrikeZone.LeftChest),
                _ => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            },
            // Pattern 1: Head Circle -> Diagonal Up-Right (↗)
            1 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Head),
                1 => new ComboPromptStep(StrikePrompt.DiagUpRight, StrikeZone.LeftChest),
                2 => new ComboPromptStep(StrikePrompt.SwingRight, StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
            // Pattern 2: Regular 3-Hit Countdown Sequence (3 -> 2 -> 1 -> Explosive Finisher) — no stun needed!
            2 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 3, FlurryTotal: 3, FlurryCountdownStart: 3),
                1 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 2, FlurryTotal: 3, FlurryCountdownStart: 3),
                2 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 1, FlurryTotal: 3, FlurryCountdownStart: 3),
                _ => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.Head),
            },
            // Pattern 3: 3-Hit Alternating Circle Chain (Left -> Right -> Head) with dual preview rings -> Uppercut (^^)
            3 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.LeftChest, 0, true, StrikeZone.RightChest, true, StrikeZone.Head, RequireZoneHand: true),
                1 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.RightChest, 0, true, StrikeZone.Head, false, StrikeZone.Chest, RequireZoneHand: true),
                2 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Head, 0, false, StrikeZone.Chest, false, StrikeZone.Chest, RequireZoneHand: false),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
            // Pattern 4: Chest Circle -> Right Hook (>>)
            4 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.SwingLeft, StrikeZone.LeftChest),
                2 => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
            // Pattern 5: Chest Circle -> Left Hook (<<)
            5 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.SwingRight, StrikeZone.RightChest),
                2 => new ComboPromptStep(StrikePrompt.DiagDownRight, StrikeZone.LeftChest),
                _ => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            },
            // Pattern 6: Head Circle -> Uppercut (^^)
            6 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Head),
                1 => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
                2 => new ComboPromptStep(StrikePrompt.SwingLeft, StrikeZone.LeftChest),
                _ => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            },
            // Pattern 7: Head Circle -> Hammer Down (vv)
            7 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Head),
                1 => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
                2 => new ComboPromptStep(StrikePrompt.SwingRight, StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
            // Pattern 8: Chest Circle -> Diagonal Down-Right (↘)
            8 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.DiagDownRight, StrikeZone.LeftChest),
                2 => new ComboPromptStep(StrikePrompt.DiagUpLeft, StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            },
            // Pattern 9: Chest Circle -> Diagonal Down-Left (↙)
            _ => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.RightChest),
                2 => new ComboPromptStep(StrikePrompt.DiagUpRight, StrikeZone.LeftChest),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
        };
    }

    internal static StrikePrompt NextPrompt(int comboStep, int lastHand, bool enemyStunned, int pattern = 0) =>
        NextComboStep(comboStep, lastHand, enemyStunned, pattern).Prompt;

    // Exact Arkham Shadow skeletal placement projection (placement.md 0x1f183dc-0x1f184dc):
    // head + normalize(point - head) * min(length(point - head) - 0.10m, maxReach)
    internal static Vector3 ProjectWidgetToReach(Vector3 eye, Vector3 bonePoint, float maxReach = 76f)
    {
        Vector3 ray = bonePoint - eye;
        float dist = ray.Length();
        if (!float.IsFinite(dist) || dist < 1f) return bonePoint;
        float projectedDist = MathF.Min(MathF.Max(dist - 10f, 35f), maxReach);
        return eye + (ray / dist) * projectedDist;
    }

    // Arkham Shadow non-repeating authored combo selector (placement.md 0x1f109b0-0x1f10a90).
    internal static int PickNextPattern(int previousIndex, int count = PatternCount)
    {
        if (count <= 1) return 0;
        if (previousIndex < 0 || previousIndex >= count)
            return Random.Shared.Next(0, count);
        int pick = Random.Shared.Next(0, count - 1);
        return pick >= previousIndex ? pick + 1 : pick;
    }

    internal static float PromptScale(long ageMs)
    {
        if (ageMs < 0) ageMs = 0;
        if (ageMs < PromptShowMs)
        {
            float t = ageMs / PromptShowMs;
            float inv = 1f - t;
            return 0.45f + 0.55f * (1f - inv * inv) + 0.08f * MathF.Sin(t * MathF.PI);
        }
        float beat = (ageMs - PromptShowMs) * 0.0085f;
        return 1.0f + 0.07f * MathF.Sin(beat);
    }

    // Arkham Shadow Beatdown 0.10s elastic hit-pulse bounce on each rapid punch (COMBAT_GAMEPLAY_HANDOFF.md)
    internal static float BeatdownHitPulse(long msSinceHit)
    {
        if (msSinceHit < 0 || msSinceHit >= HitPulseMs) return 1f;
        float t = msSinceHit / HitPulseMs;
        return 1f + 0.22f * MathF.Sin(t * MathF.PI);
    }

    // Center golden fill disc scale for Cape-Stun Beatdown: starts as a tight dot (0.20) and fills
    // progressively with each punch until reaching full interior glow (0.96) as the 4->3->2->1 countdown appears.
    internal static float BeatdownFillTargetScale(ComboPromptStep step)
    {
        if (step.Prompt != StrikePrompt.Flurry || step.FlurryTotal <= 0 ||
            step.FlurryCountdownStart <= 0 || step.FlurryTotal <= step.FlurryCountdownStart)
            return 0f;
        int fillSteps = step.FlurryTotal - step.FlurryCountdownStart;
        int hitsDone = Math.Clamp(step.FlurryTotal - step.FlurryRemaining, 0, fillSteps);
        float progress = hitsDone / (float)fillSteps;
        return BeatdownFillMinScale + (BeatdownFillMaxScale - BeatdownFillMinScale) * progress;
    }

    // Smooth 110ms ease-out + subtle punch overshoot as the Beatdown center fill expands on each hit.
    internal static float BeatdownFillAnimatedScale(float fromScale, float toScale, long elapsedMs)
    {
        if (elapsedMs <= 0) return fromScale;
        if (elapsedMs >= BeatdownFillAnimMs) return toScale;
        float t = elapsedMs / BeatdownFillAnimMs;
        float inv = 1f - t;
        float eased = 1f - inv * inv * inv;
        float pop = toScale > fromScale + 0.01f ? 0.055f * MathF.Sin(t * MathF.PI) : 0f;
        return Math.Clamp(fromScale + (toScale - fromScale) * eased + pop, 0f, BeatdownFillMaxScale + 0.04f);
    }

    // Arkham Shadow 1-to-1 DodgeMovement & CapeEvade timings:
    // 7.2 m/s initial speed, -13 m/s^2 decel -> 0.554s travel (~199.4 uu), 0.65s movement lock,
    // 0.85s body/arm animation duration (matching Shadow 0.83s clip), 0.60s evade i-frame window, 400ms cooldown.
    internal const float StickDodgeSeconds = 0.65f;
    internal const float StickDodgeAnimSeconds = 0.85f;
    internal const float StickDodgeEvadeWindowSeconds = 0.60f;
    internal const long StickDodgeCooldownMs = 400;

    internal static float StickDodgeDistance(float seconds)
    {
        const float speed = 720f;
        const float deceleration = 1300f;
        float movingTime = Math.Clamp(seconds, 0f, speed / deceleration);
        return speed * movingTime - 0.5f * deceleration * movingTime * movingTime;
    }

    internal static bool ReachedVaultContact(Vector3 player, Vector3 enemy, Vector3 ramp, Vector3 direction)
    {
        Vector3 gap = enemy-player;
        if (MathF.Abs(gap.Z) > 95f) return false;
        gap.Z = 0f;
        Vector3 remaining = ramp-player;
        remaining.Z = 0f;
        return gap.LengthSquared() <= 115f*115f && Vector3.Dot(gap,direction) >= -8f &&
            remaining.LengthSquared() <= 24f*24f;
    }

    internal const long RedirectApproachMs = 350;
    internal const long RedirectAirMs = 2280;
    internal const long RedirectLandingMs = 440;
    internal const float RedirectDescentStart = 0.78f;
    internal const float RedirectPeakLiftUu = 212f;

    internal static float RedirectApproach(float t) => Ease(Math.Clamp(t, 0f, 1f));

    internal static (float Travel, float Lift, float Turn, float Descent) SampleRedirectAir(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        // 0..7.5% (~170ms): visible boot-plant & physical impulse on the enemy's chest before launching over.
        // 7.5..30%: fast launch up and over the enemy, followed by smooth backward drift during plateau hover.
        float plantCreep = 0.04f * Ease(Math.Clamp(t / 0.075f, 0f, 1f));
        float vaultPhase = Ease(Math.Clamp((t - 0.070f) / 0.230f, 0f, 1f));
        float driftPhase = Ease(Math.Clamp((t - 0.190f) / 0.810f, 0f, 1f));
        float travel = plantCreep + 0.62f * vaultPhase + 0.34f * driftPhase;

        // Gentle 28uu push-off lift during boot plant, then steep launch to 212uu plateau (24..78%), clean descent (78..100%).
        float plantPush = 28f * Ease(Math.Clamp(t / 0.075f, 0f, 1f));
        float launchRise = (RedirectPeakLiftUu - 28f) * Ease(Math.Clamp((t - 0.065f) / 0.175f, 0f, 1f));
        float descent = Ease(Math.Clamp((t - RedirectDescentStart) / (1f - RedirectDescentStart), 0f, 1f));
        float lift = (plantPush + launchRise) * (1f - descent);

        // Fast 180-degree mid-air turn starting right after boot impulse and finishing as plateau hover begins.
        float turn = Ease(Math.Clamp((t - 0.095f) / 0.145f, 0f, 1f));
        return (travel, lift, turn, descent);
    }

    internal static float RedirectFarSideDepth(Vector3 landing, Vector3 enemy, Vector3 across) =>
        Vector2.Dot(new Vector2(landing.X - enemy.X, landing.Y - enemy.Y), new Vector2(across.X, across.Y));

    internal static bool NeedsRedirectLandingUpdate(Vector3 landing, Vector3 enemy, Vector3 across)
    {
        Vector3 delta = landing - enemy;
        float lateral = delta.Y * across.X - delta.X * across.Y;
        return RedirectFarSideDepth(landing, enemy, across) < 135f || MathF.Abs(lateral) > 125f;
    }

    internal static float RedirectHeadingDelta(float from, float to) =>
        MathF.IEEERemainder(to - from, 360f);

    // Resolves the +-180-degree branch cut so camera and body always spin in the same direction.
    internal static float RedirectTurnDelta(float from, float to, float preferredSign = -1f)
    {
        float delta = MathF.IEEERemainder(to - from, 360f);
        if (MathF.Abs(delta) >= 165f)
            delta = preferredSign < 0f ? -MathF.Abs(delta) : MathF.Abs(delta);
        return delta;
    }

    private static float Ease(float t) => t * t * (3f - 2f * t);

}
