using System.Numerics;
using AKVRRoomscale;

static void Near(float actual, float expected, string label, float tolerance = .001f)
{
    if (!(MathF.Abs(actual - expected) <= tolerance))
        throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
}

Vector3 natural = HeadPoseMath.Target(-22f, 32f, -18f);
Near(natural.X, -22f, "natural pitch");
Near(natural.Y, 32f, "natural yaw");
Near(natural.Z, -18f, "natural roll");

Quaternion rotation = HeadPoseMath.Rotation(natural.X, natural.Y, natural.Z);
Vector3 actual = HeadPoseMath.Angles(rotation);
Near(actual.X, natural.X, "combined pitch");
Near(actual.Y, natural.Y, "combined yaw");
Near(actual.Z, natural.Z, "combined roll");
Near(Vector3.Transform(Vector3.UnitX, HeadPoseMath.Rotation(-30, 0, 0)).Z, -.5f, "look down");
Near(Vector3.Transform(Vector3.UnitX, HeadPoseMath.Rotation(0, 30, 0)).Y, .5f, "turn right");
Near(Vector3.Transform(Vector3.UnitY, HeadPoseMath.Rotation(0, 0, 30)).Z, -.5f, "right ear down");

Near(HeadPoseMath.Wrap(-179 - 179), 2f, "body yaw wrap");
Near(HeadPoseMath.RearInfluence(179.99f), 0, "rear look at positive wrap");
Near(HeadPoseMath.RearInfluence(-179.99f), 0, "rear look at negative wrap");
Near(HeadPoseMath.RearInfluence(132.5f), .5f, "rear fade midpoint");

Vector3 knee = HeadPoseMath.Target(-50, 45, 22);
Vector3 beyond = HeadPoseMath.Target(-50.01f, 45.01f, 22.01f);
Near(Vector3.Distance(knee, beyond), 0, "soft limits continuous", .018f);
Vector3 extreme = HeadPoseMath.Target(-90, 150, 90);
if (extreme.X <= -70f || extreme.X >= -50f || extreme.Y >= 70f ||
    extreme.Y <= 45f || extreme.Z >= 35f || extreme.Z <= 22f)
    throw new InvalidOperationException($"Soft limits out of range: {extreme}");

Console.WriteLine("PASS direct head axis signs, combined orientation, natural range, soft limits and rear yaw wrap");
