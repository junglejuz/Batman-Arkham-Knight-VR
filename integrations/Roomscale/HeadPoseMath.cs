using System;
using System.Numerics;

namespace AKVRRoomscale;

internal static class HeadPoseMath
{
    private const float Rad = MathF.PI / 180f;

    internal static Quaternion Rotation(float pitch, float yaw, float roll) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw * Rad) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, -pitch * Rad) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, -roll * Rad);

    internal static Vector3 Angles(Quaternion rotation)
    {
        var x = Vector3.Transform(Vector3.UnitX, rotation);
        var y = Vector3.Transform(Vector3.UnitY, rotation);
        var z = Vector3.Transform(Vector3.UnitZ, rotation);
        return new(
            MathF.Atan2(x.Z, MathF.Sqrt(x.X * x.X + x.Y * x.Y)) / Rad,
            MathF.Atan2(x.Y, x.X) / Rad,
            -MathF.Atan2(y.Z, z.Z) / Rad);
    }

    internal static float Wrap(float degrees) => MathF.IEEERemainder(degrees, 360f);

    internal static Vector3 Target(float pitch, float relativeYaw, float roll)
    {
        relativeYaw = Wrap(relativeYaw);
        return new Vector3(
            pitch < 0f ? Limit(pitch, 50f, 70f) : Limit(pitch, 35f, 55f),
            Limit(relativeYaw, 45f, 70f),
            Limit(roll, 22f, 35f));
    }

    internal static float RearInfluence(float relativeYaw)
    {
        float rear = Math.Clamp((MathF.Abs(Wrap(relativeYaw)) - 110f) / 45f, 0f, 1f);
        return 1f - rear * rear * (3f - 2f * rear);
    }

    private static float Limit(float angle, float knee, float maximum)
    {
        float excess = MathF.Abs(angle) - knee;
        if (excess <= 0f) return angle;
        float remaining = maximum - knee;
        return MathF.CopySign(knee + remaining * (excess / (remaining + excess)), angle);
    }
}
