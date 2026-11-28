using System;
using System.Numerics;

namespace AKVRRoomscale;

internal static class CapeStunContact
{
    internal const int PointCount = 21;
    internal const float MaxPush = 48f;

    internal static bool Swept(ReadOnlySpan<Vector3> previous, ReadOnlySpan<Vector3> current,
        Vector3 from, Vector3 to, float radius, float halfHeight)
    {
        if (previous.IsEmpty) return Overlaps(current, to, radius, halfHeight);

        // Subdivide by cape travel relative to the moving enemy.
        var travel = to - from;
        float distance = 0f;
        for (int i = 0; i < PointCount; ++i)
            distance = Math.Max(distance, Vector3.Distance(current[i] - previous[i], travel));
        int steps = Math.Clamp((int)MathF.Ceiling(distance / (radius * .4f)), 1, 24);
        Span<Vector3> pose = stackalloc Vector3[PointCount];
        for (int step = 0; step <= steps; ++step)
        {
            float t = (float)step / steps;
            for (int i = 0; i < PointCount; ++i)
                pose[i] = Vector3.Lerp(previous[i], current[i], t);
            if (Overlaps(pose, Vector3.Lerp(from, to, t), radius, halfHeight)) return true;
        }
        return false;
    }

    internal static float Clearance(ReadOnlySpan<Vector3> pose, Vector3 center, Vector3 outward,
        float radius, float halfHeight)
    {
        const float margin = 4f;
        // A swept contact can already have cleared by the time we receive it.
        for (float push = margin; push < MaxPush; push += margin)
            if (!Overlaps(pose, center + outward * push, radius + margin, halfHeight))
                return push;
        return MaxPush;
    }

    private static bool Overlaps(ReadOnlySpan<Vector3> pose, Vector3 center, float radius, float halfHeight)
    {
        for (int chain = 0; chain < PointCount - 3; chain += 3)
        {
            for (int row = 0; row < 2; ++row)
            {
                int i = chain + row;
                if (Touches(pose[i], pose[i + 3], pose[i + 1], center, radius, halfHeight) ||
                    Touches(pose[i + 3], pose[i + 4], pose[i + 1], center, radius, halfHeight))
                    return true;
            }
        }
        return false;
    }

    private static bool Touches(Vector3 a, Vector3 b, Vector3 c, Vector3 center, float radius, float height)
    {
        Span<Vector3> triangle = stackalloc Vector3[3] { a - center, b - center, c - center };
        if ((triangle[0].X > radius && triangle[1].X > radius && triangle[2].X > radius) ||
            (triangle[0].X < -radius && triangle[1].X < -radius && triangle[2].X < -radius) ||
            (triangle[0].Y > radius && triangle[1].Y > radius && triangle[2].Y > radius) ||
            (triangle[0].Y < -radius && triangle[1].Y < -radius && triangle[2].Y < -radius))
            return false;

        // Clip the cloth to the enemy's vertical cylinder before testing its footprint.
        Span<Vector3> lower = stackalloc Vector3[5];
        Span<Vector3> polygon = stackalloc Vector3[5];
        int count = Clip(triangle, lower, -height, 1f);
        if (count == 0) return false;
        count = Clip(lower[..count], polygon, height, -1f);
        if (count == 0) return false;
        bool positive = false, negative = false;
        float radiusSquared = radius * radius;
        for (int i = 0; i < count; ++i)
        {
            var p = polygon[i];
            var q = polygon[(i + 1) % count];
            var start = new Vector2(p.X, p.Y);
            var edge = new Vector2(q.X - p.X, q.Y - p.Y);
            float lengthSquared = edge.LengthSquared();
            float t = lengthSquared > 0f ? Math.Clamp(-Vector2.Dot(start, edge) / lengthSquared, 0f, 1f) : 0f;
            if ((start + edge * t).LengthSquared() <= radiusSquared) return true;
            float cross = p.X * q.Y - p.Y * q.X;
            positive |= cross > 0f;
            negative |= cross < 0f;
        }
        return count >= 3 && positive != negative;
    }

    private static int Clip(ReadOnlySpan<Vector3> input, Span<Vector3> output, float z, float sign)
    {
        int count = 0;
        var previous = input[^1];
        bool previousInside = (previous.Z - z) * sign >= 0f;
        foreach (var current in input)
        {
            bool inside = (current.Z - z) * sign >= 0f;
            if (inside != previousInside)
                output[count++] = Vector3.Lerp(previous, current, (z - previous.Z) / (current.Z - previous.Z));
            if (inside) output[count++] = current;
            previous = current;
            previousInside = inside;
        }
        return count;
    }
}
