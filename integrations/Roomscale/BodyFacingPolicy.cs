using System;
using System.Numerics;
namespace AKVRRoomscale;

// Smooth only the animation-facing request, never the HMD/camera pose.
internal static class BodyFacingPolicy
{
    internal static float Delta(float a,float b) => MathF.IEEERemainder(a-b,360);
    internal static float TravelHeading(float controllerYaw, float right, float forward) =>
        MathF.IEEERemainder(controllerYaw + MathF.Atan2(right, forward) * (180f / MathF.PI), 360f);

    internal static Vector3 AlignTravel(Vector3 native, float heading)
    {
        float magnitude = new Vector2(native.X, native.Y).Length();
        if (!(magnitude > 1e-3f) || !float.IsFinite(magnitude) || !float.IsFinite(heading))
            return native;
        float radians = heading * (MathF.PI / 180f);
        return new Vector3(MathF.Cos(radians) * magnitude, MathF.Sin(radians) * magnitude, native.Z);
    }

    internal static float? BrakingHeading(float? previous, float speedSquared) =>
        speedSquared >= 1f ? previous : null;
    internal static float Track(float current, float goal, float dt)
    {
        if (!float.IsFinite(current) || !float.IsFinite(goal) || !(dt > 0f && dt <= .1f))
            return current;
        // Follow continuous stick turns without copying a discontinuity when
        // ownership switches between headset and controller heading.
        const float responseSeconds = .025f;
        const float maxDegreesPerSecond = 360f;
        float correction = Delta(goal, current) * (1f - MathF.Exp(-dt / responseSeconds));
        float maxStep = maxDegreesPerSecond * dt;
        return MathF.IEEERemainder(current + Math.Clamp(correction, -maxStep, maxStep), 360f);
    }
    internal static float Step(float current,float goal,float dt,ref float velocity)
    {
        if(!float.IsFinite(current)||!float.IsFinite(goal)||!float.IsFinite(dt)||dt<0||dt>.1f) { velocity=0; return current; }
        if(dt==0) return current;
        if(!float.IsFinite(velocity)) velocity=0;
        // Keep the damped motor stable across uneven game tick intervals.
        int steps = (int)MathF.Ceiling(dt * 120);
        float stepTime = dt / steps;
        for (int i = 0; i < steps; ++i) {
            float error = Delta(goal, current);
            float acceleration = Math.Clamp(144 * error - 24 * velocity, -720, 720);
            float nextVelocity = Math.Clamp(velocity + acceleration * stepTime, -180, 180);
            current += (velocity + nextVelocity) * .5f * stepTime;
            velocity = nextVelocity;
        }
        return MathF.IEEERemainder(current, 360);
    }
}

