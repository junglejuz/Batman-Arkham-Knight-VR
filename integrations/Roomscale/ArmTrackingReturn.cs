using System;
using System.Numerics;

namespace AKVRRoomscale;

// One binding owns one return. All captured points are in skeletal mesh space.
internal struct ArmTrackingReturn(long started, Vector3 wrist, Quaternion rotation, Vector3 pole, Vector3 shoulder,
    bool grappleArrival = false)
{
    private float durationMs;
    private float previousPoleAngle;
    internal float Weight { get; private set; }
    internal Vector3 Shoulder => shoulder;

    internal float Advance(long now, Vector3 destination, Quaternion orientation, float reach)
    {
        if (durationMs == 0f)
        {
            float distance = Vector3.Distance(wrist, destination) / reach;
            float dot = Math.Clamp(MathF.Abs(Quaternion.Dot(rotation, orientation)), 0f, 1f);
            float angle = MathF.Acos(dot) * (3f / MathF.PI); // Half angle relative to 60 degrees.
            float demand = Math.Clamp(MathF.Max(distance, angle), 0f, 1f);
            durationMs = grappleArrival ? 35f + 55f * demand : 45f + 105f * demand;
        }
        float t = Math.Clamp((now - started) / durationMs, 0f, 1f);
        t += 0.5f * t * (1f - t);
        return Weight = t * t * (3f - 2f * t);
    }

    internal Vector3 BlendTarget(Vector3 destination) => Vector3.Lerp(wrist, destination, Weight);
    internal Quaternion BlendRotation(Quaternion destination)
    {
        if (Weight <= 0f) return rotation;
        if (Weight >= 1f) return destination;
        return Quaternion.Slerp(rotation, destination, Weight);
    }

    internal Vector3 BlendPole(Vector3 destination, Vector3 currentShoulder, Vector3 target)
    {
        // Interpolate around the reach axis. A straight line between opposing
        // elbow planes would pass through the arm and flip the two-bone solve.
        Vector3 axis = target - currentShoulder;
        if (Weight <= 0f) return pole;
        if (Weight >= 1f) return destination;
        if (axis.LengthSquared() < 1e-6f) return Vector3.Lerp(pole, destination, Weight);
        axis = Vector3.Normalize(axis);
        Vector3 a = pole - currentShoulder, b = destination - currentShoulder;
        float alongA = Vector3.Dot(a, axis), alongB = Vector3.Dot(b, axis);
        a -= axis * alongA;
        b -= axis * alongB;
        float radiusA = a.Length(), radiusB = b.Length();
        if (radiusA < .001f || radiusB < .001f) return Vector3.Lerp(pole, destination, Weight);
        a /= radiusA;
        b /= radiusB;
        float angle = MathF.Atan2(Vector3.Dot(axis, Vector3.Cross(a, b)), Vector3.Dot(a, b));
        angle = previousPoleAngle + MathF.IEEERemainder(angle - previousPoleAngle, 2f * MathF.PI);
        previousPoleAngle = angle;
        var bend = Vector3.Transform(a, Quaternion.CreateFromAxisAngle(axis, angle * Weight));
        return currentShoulder + axis * float.Lerp(alongA, alongB, Weight)
            + bend * float.Lerp(radiusA, radiusB, Weight);
    }
}
