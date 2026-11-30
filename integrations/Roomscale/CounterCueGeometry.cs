using System;
using System.Numerics;

namespace AKVRRoomscale;

internal static class CounterCueGeometry
{
    // All vertices are in Knight world space. Both eyes project the same mesh.
    internal static bool TryPlace(Vector3 eye, Vector3 forward, Vector3 target,
        out Vector3 center, out Vector3 across, out Vector3 axis, out float size)
    {
        center = across = axis = default;
        size = 0;
        Vector3 delta = target - eye;
        float range = delta.Length();
        if (!float.IsFinite(range) || range < 1 || !float.IsFinite(forward.LengthSquared()) ||
            forward.LengthSquared() < .5f) return false;
        forward = Vector3.Normalize(forward);
        Vector3 right = Vector3.Cross(Vector3.UnitZ, forward);
        if (right.LengthSquared() < .001f) return false;
        right = Vector3.Normalize(right);
        Vector3 up = Vector3.Cross(forward, right);
        float depth = Vector3.Dot(delta, forward);
        float side = Vector3.Dot(delta, right);
        float height = Vector3.Dot(delta, up);
        if (depth >= range * MathF.Cos(34f * MathF.PI / 180f))
        {
            center = target;
            across = right;
            axis = up;
            size = Math.Clamp(range * .065f, 10f, 24f);
        }
        else
        {
            // Two independent edge cues can coexist. Directly behind uses the lower edge.
            Vector2 direction = new(side / range, height / range);
            if (depth < 0 && MathF.Abs(direction.X) < .06f) direction = new(0, -1);
            if (direction.LengthSquared() < .0001f) return false;
            direction = Vector2.Normalize(direction);
            axis = direction.X * right + direction.Y * up;
            const float angle = 16f * MathF.PI / 180f;
            center = eye + 82 * (MathF.Cos(angle) * forward + MathF.Sin(angle) * axis);
            across = direction.Y * right - direction.X * up;
            size = 5.5f;
        }
        return true;
    }
}
