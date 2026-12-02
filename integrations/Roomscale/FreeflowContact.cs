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
    bool RequireZoneHand = false);

internal static class FreeflowContact
{
    // Arkham Shadow HUD Beatdown/Sequential timings (COMBAT_GAMEPLAY_HANDOFF.md): show = 0.125s, hit-pulse = 0.10s
    internal const float PromptShowMs = 125f;
    internal const float HitPulseMs = 100f;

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

    // Full 6-pattern Arkham Shadow combo library + Cape Stun 5-hit Beatdown Flurry:
    // - Stunned (Beatdown): 5 -> 4 -> 3 -> 2 -> 1 rapid alternating punches (14.7s)
    // - Pattern 0 (Hook -> Chest -> Hook -> HammerDown): 1.3s -> 2.0s -> 2.7s + 36.0s
    // - Pattern 1 (Head Circle -> Right Hook -> Chest -> Uppercut): 32.0s -> 32.7s -> 33.3s
    // - Pattern 2 (3-Hit Rapid Flurry -> HammerDown): 6.7s -> 7.3s, 10.0s -> 10.7s
    // - Pattern 3 (Multi-Zone Chain Left -> Head -> Right -> Uppercut with preview ring): 24.0s
    // - Pattern 4 (Left-Right-Left Hook Flurry -> HammerDown)
    // - Pattern 5 (Chest -> Uppercut -> HammerDown Critical Finisher)
    internal static ComboPromptStep NextComboStep(int comboStep, int lastHand, bool enemyStunned, int pattern = 0)
    {
        if (enemyStunned)
        {
            int rem = 5 - ((comboStep - 1) % 5);
            return new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: rem);
        }

        int phase = ((comboStep - 1) % 4 + 4) % 4;
        int p = ((pattern % 6) + 6) % 6;
        return p switch
        {
            // Pattern 0: Chest Circle -> Diagonal Up-Left (↖) -> Diagonal Down-Right (↘) -> HammerDown (vv)
            0 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.DiagUpLeft, StrikeZone.RightChest),
                2 => new ComboPromptStep(StrikePrompt.DiagDownRight, StrikeZone.LeftChest),
                _ => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            },
            // Pattern 1: Head Circle -> Diagonal Up-Right (↗) -> Left Hook (<<) -> Uppercut (^^)
            1 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Head),
                1 => new ComboPromptStep(StrikePrompt.DiagUpRight, StrikeZone.LeftChest),
                2 => new ComboPromptStep(StrikePrompt.SwingRight, StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
            // Pattern 2: Regular 3-Hit Countdown Sequence (3 -> 2 -> 1 -> Explosive Finisher) — no stun needed!
            // (Full 5 -> 4 -> 3 -> 2 -> 1 Beatdown remains exclusive to Cape-Stunned enemies!)
            2 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 3),
                1 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 2),
                2 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 1),
                _ => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.Head),
            },
            // Pattern 3: 3-Hit Alternating Circle Chain (Left -> Right -> Head) with dual preview rings -> Diagonal Up-Right (↗)
            3 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.LeftChest, 0, true, StrikeZone.RightChest, true, StrikeZone.Head, RequireZoneHand: true),
                1 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.RightChest, 0, true, StrikeZone.Head, false, StrikeZone.Chest, RequireZoneHand: true),
                2 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Head, 0, false, StrikeZone.Chest, false, StrikeZone.Chest, RequireZoneHand: false),
                _ => new ComboPromptStep(StrikePrompt.DiagUpRight, StrikeZone.Head),
            },
            // Pattern 4: Chest Circle -> Right Hook (>>) -> Diagonal Down-Left (↙) -> Uppercut (^^)
            4 => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(StrikePrompt.SwingLeft, StrikeZone.LeftChest),
                2 => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            },
            // Pattern 5: Chest Circle -> Opposite Diagonal Up-Hook (↖ / ↗) -> Diagonal Down-Hook -> HammerDown (vv)
            _ => phase switch
            {
                0 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
                1 => new ComboPromptStep(lastHand == 0 ? StrikePrompt.DiagUpLeft : StrikePrompt.DiagUpRight,
                                         lastHand == 0 ? StrikeZone.RightChest : StrikeZone.LeftChest),
                2 => new ComboPromptStep(lastHand == 0 ? StrikePrompt.DiagDownRight : StrikePrompt.DiagDownLeft,
                                         lastHand == 0 ? StrikeZone.LeftChest : StrikeZone.RightChest),
                _ => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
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
    internal static int PickNextPattern(int previousIndex, int count = 6)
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
}
