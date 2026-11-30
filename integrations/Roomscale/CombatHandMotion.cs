using System;
using System.Numerics;

namespace AKVRRoomscale;

internal enum CombatStroke { None, Strike, Reach }

internal struct CombatHandMotion
{
    private Vector3 previous, guard;
    private long previousTick;
    private uint origin;
    private bool armed;

    internal CombatStroke Sample(long now, uint generation, Vector3 hand, float grip, float index)
    {
        long elapsed = now - previousTick;
        bool continuous = previousTick != 0 && elapsed > 0 && elapsed <= 75 &&
            origin == generation && Vector3.DistanceSquared(previous, hand) <= .24f * .24f;
        float radius = new Vector2(hand.X, hand.Y).Length();
        float last = new Vector2(previous.X, previous.Y).Length();
        float speed = continuous ? (radius - last) * 1000 / elapsed : 0;
        previousTick = now; previous = hand; origin = generation;
        if (!continuous) { armed = false; return CombatStroke.None; }
        if (radius <= .48f && MathF.Abs(speed) < .50f)
        {
            armed = true;
            guard = hand;
        }
        if (!armed) return CombatStroke.None;
        var extension = new Vector2(hand.X - guard.X, hand.Y - guard.Y);
        if (extension.LengthSquared() >= .10f * .10f && grip >= .82f && speed >= .95f)
        { armed = false; return CombatStroke.Strike; }
        if (radius >= .48f && grip <= .35f && index <= .78f && speed >= .70f)
        { armed = false; return CombatStroke.Reach; }
        return CombatStroke.None;
    }

    internal static bool PointsAt(Vector3 hand, Vector3 enemy)
    {
        hand.Z = 0; enemy.Z = 0;
        float lengths = hand.Length() * enemy.Length();
        return lengths > .0001f && Vector3.Dot(hand, enemy) >= .8660254f * lengths;
    }
}
