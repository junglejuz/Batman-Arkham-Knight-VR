using System;
namespace AKVRRoomscale;

// Smooth only the animation-facing request, never the HMD/camera pose.
internal static class BodyFacingPolicy
{
    internal static float Delta(float a,float b) => MathF.IEEERemainder(a-b,360);
    internal static float? BrakingHeading(float? previous, float speedSquared) =>
        speedSquared >= 1f ? previous : null;
    internal static float StandingHeading(float held, float headset, float deliberateTurn)
    {
        // Anchor neck freedom to the settled VR facing, not the actor yaw
        // that native gadget/idle animation may have just overwritten.
        held=MathF.IEEERemainder(held+(float.IsFinite(deliberateTurn)?deliberateTurn:0),360);
        if(!float.IsFinite(headset)) return held;
        float neck=Delta(headset,held);
        if(MathF.Abs(neck)>35f) held+=neck-MathF.CopySign(35f,neck);
        return MathF.IEEERemainder(held,360);
    }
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

