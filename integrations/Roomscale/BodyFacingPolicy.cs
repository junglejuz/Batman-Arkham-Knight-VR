using System;
namespace AKVRRoomscale;

// Smooth only the animation-facing request, never the HMD/camera pose.
internal static class BodyFacingPolicy
{
    internal static float Delta(float a,float b) => MathF.IEEERemainder(a-b,360);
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

