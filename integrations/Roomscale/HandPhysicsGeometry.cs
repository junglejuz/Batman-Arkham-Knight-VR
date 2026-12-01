using System;
using System.Numerics;

namespace AKVRRoomscale;

// Pure geometric primitives, distance/penetration queries, and smoothing filters
// shared by physical hand collision, anatomical finger surface adaptation,
// self-body/hand-to-hand contact, and character contact proxies.
// All linear units are UE3 world units (centimeters; 100 uu = 1 m).
internal static class HandPhysicsGeometry
{
    internal const int SelfOwnerId = -1;
    internal const int LeftHandOwnerId = -2;
    internal const int RightHandOwnerId = -3;

    internal readonly record struct Capsule(Vector3 A, Vector3 B, float Radius, int OwnerId = 0, byte SideMask = 3);

    internal readonly record struct SurfacePlane(Vector3 Point, Vector3 Normal, float HalfExtent, long ExpiresAt, int SourceId = 0);

    internal readonly record struct ContactResult(bool Hit, Vector3 PushOutNormal, float Depth, Vector3 ContactPoint);

    // Closest points between two line segments P1-Q1 and P2-Q2 (Ericson, Real-Time Collision Detection).
    internal static float ClosestPointsBetweenSegments(
        Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2,
        out Vector3 c1, out Vector3 c2)
    {
        Vector3 d1 = q1 - p1;
        Vector3 d2 = q2 - p2;
        Vector3 r = p1 - p2;
        float a = Vector3.Dot(d1, d1);
        float e = Vector3.Dot(d2, d2);
        float f = Vector3.Dot(d2, r);
        float s, t;

        if (a <= 1e-6f && e <= 1e-6f)
        {
            c1 = p1;
            c2 = p2;
            return Vector3.DistanceSquared(c1, c2);
        }
        if (a <= 1e-6f)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e <= 1e-6f)
            {
                t = 0f;
                s = Math.Clamp(-c / a, 0f, 1f);
            }
            else
            {
                float b = Vector3.Dot(d1, d2);
                float denom = a * e - b * b;
                s = denom != 0f ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                t = (b * s + f) / e;
                if (t < 0f)
                {
                    t = 0f;
                    s = Math.Clamp(-c / a, 0f, 1f);
                }
                else if (t > 1f)
                {
                    t = 1f;
                    s = Math.Clamp((b - c) / a, 0f, 1f);
                }
            }
        }

        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
        return Vector3.DistanceSquared(c1, c2);
    }

    internal static Vector3 ClosestPointOnSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq <= 1e-6f) return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return a + ab * t;
    }

    // Penetration of capsule `moving` into capsule `obstacle`.
    // Returns push-out normal pointing from obstacle toward moving.
    internal static ContactResult CapsuleVsCapsule(in Capsule moving, in Capsule obstacle, float extraMargin = 0f)
    {
        float distSq = ClosestPointsBetweenSegments(moving.A, moving.B, obstacle.A, obstacle.B, out var c1, out var c2);
        float sumR = moving.Radius + obstacle.Radius + extraMargin;
        if (distSq >= sumR * sumR) return default;
        float dist = MathF.Sqrt(distSq);
        Vector3 normal;
        if (dist > 1e-4f)
            normal = (c1 - c2) / dist;
        else
        {
            Vector3 fallback = (moving.A + moving.B) * 0.5f - (obstacle.A + obstacle.B) * 0.5f;
            float fl = fallback.Length();
            normal = fl > 1e-4f ? fallback / fl : Vector3.UnitZ;
        }
        float depth = sumR - dist;
        return new ContactResult(true, normal, depth, c2 + normal * obstacle.Radius);
    }

    // Penetration of sphere (center, radius) into capsule `obstacle`.
    internal static ContactResult SphereVsCapsule(Vector3 center, float radius, in Capsule obstacle, float extraMargin = 0f)
    {
        Vector3 closest = ClosestPointOnSegment(center, obstacle.A, obstacle.B);
        Vector3 diff = center - closest;
        float distSq = diff.LengthSquared();
        float sumR = radius + obstacle.Radius + extraMargin;
        if (distSq >= sumR * sumR) return default;
        float dist = MathF.Sqrt(distSq);
        Vector3 normal = dist > 1e-4f ? diff / dist : Vector3.UnitZ;
        return new ContactResult(true, normal, sumR - dist, closest + normal * obstacle.Radius);
    }

    // Penetration of capsule `moving` into a bounded local surface plane patch.
    internal static ContactResult CapsuleVsPlane(in Capsule moving, in SurfacePlane plane, float extraMargin = 0f)
    {
        float limit = moving.Radius + extraMargin;
        float range = plane.HalfExtent + limit;
        Vector3 offset = moving.A - plane.Point;
        Vector3 segment = moving.B - moving.A;
        float startDepth = Vector3.Dot(offset, plane.Normal);
        float depthDelta = Vector3.Dot(segment, plane.Normal);
        Vector3 tangent = offset - plane.Normal * startDepth;
        Vector3 direction = segment - plane.Normal * depthDelta;
        float tangentLengthSq = direction.LengthSquared();
        float enter = 0f, exit = 1f;

        // Clip the segment to the footprint of the patch, including interior crossings.
        if (tangentLengthSq > 1e-6f)
        {
            float center = -Vector3.Dot(tangent, direction) / tangentLengthSq;
            float remaining = range * range - (tangent + direction * center).LengthSquared();
            if (remaining < 0f) return default;
            float half = MathF.Sqrt(remaining / tangentLengthSq);
            enter = MathF.Max(0f, center - half);
            exit = MathF.Min(1f, center + half);
            if (enter > exit) return default;
        }
        else if (tangent.LengthSquared() > range * range)
        {
            return default;
        }

        float at = depthDelta < 0f ? exit : enter;
        float signedDist = startDepth + depthDelta * at;
        if (signedDist >= limit || signedDist < -(limit + 12f)) return default;
        Vector3 projected = moving.A + segment * at - plane.Normal * signedDist;
        float depth = limit - signedDist;
        return depth > 0f ? new ContactResult(true, plane.Normal, depth, projected) : default;
    }

    // Penetration of sphere into a bounded local surface plane patch.
    internal static ContactResult SphereVsPlane(Vector3 center, float radius, in SurfacePlane plane, float extraMargin = 0f)
    {
        float signedDist = Vector3.Dot(center - plane.Point, plane.Normal);
        float limit = radius + extraMargin;
        if (signedDist >= limit || signedDist < -(limit + 12f)) return default;
        Vector3 projected = center - plane.Normal * signedDist;
        Vector3 tangential = projected - plane.Point;
        float maxRange = plane.HalfExtent + radius + extraMargin;
        if (tangential.LengthSquared() > maxRange * maxRange) return default;
        float depth = limit - signedDist;
        return depth > 0f ? new ContactResult(true, plane.Normal, depth, projected) : default;
    }

    // Critically damped spring step (smooth, overshoot-free approach with max speed cap).
    internal static void DampedStep(ref float value, ref float velocity, float target, float omega, float dt, float maxSpeed)
    {
        if (!float.IsFinite(value) || !float.IsFinite(velocity) || !float.IsFinite(target))
        {
            value = float.IsFinite(target) ? target : 0f;
            velocity = 0f;
            return;
        }
        float dtClamped = Math.Clamp(dt, 1e-4f, 0.1f);
        float x = value - target;
        float exp = MathF.Exp(-omega * dtClamped);
        float newX = (x + (velocity + omega * x) * dtClamped) * exp;
        float newV = (velocity - (velocity + omega * x) * omega * dtClamped) * exp;
        float step = (target + newX) - value;
        float maxDelta = maxSpeed * dtClamped;
        if (MathF.Abs(step) > maxDelta)
        {
            value += MathF.CopySign(maxDelta, step);
            velocity = MathF.CopySign(maxSpeed, step);
        }
        else
        {
            value = target + newX;
            velocity = Math.Clamp(newV, -maxSpeed, maxSpeed);
        }
    }

    // Adaptive 1-Euro low-pass filter for Vector3 hand offsets (rock-steady when resting, zero lag when moving).
    internal struct OneEuroFilter3
    {
        private Vector3 _value;
        private Vector3 _deriv;
        private bool _initialized;

        public void Reset(Vector3 value)
        {
            _value = value;
            _deriv = Vector3.Zero;
            _initialized = true;
        }

        public Vector3 Filter(Vector3 input, float dt, float minCutoff = 2.2f, float beta = 0.08f, float dCutoff = 1.0f)
        {
            if (!_initialized || dt <= 1e-5f || !IsFinite(input))
            {
                Reset(IsFinite(input) ? input : Vector3.Zero);
                return _value;
            }
            float dtClamped = Math.Clamp(dt, 1e-4f, 0.1f);
            Vector3 dx = (input - _value) / dtClamped;
            float aD = Alpha(dCutoff, dtClamped);
            _deriv = Vector3.Lerp(_deriv, dx, aD);
            float cutoff = minCutoff + beta * _deriv.Length();
            float a = Alpha(cutoff, dtClamped);
            _value = Vector3.Lerp(_value, input, a);
            return _value;
        }

        private static float Alpha(float cutoff, float dt)
        {
            float tau = 1f / (2f * MathF.PI * MathF.Max(cutoff, 0.01f));
            return 1f / (1f + tau / dt);
        }
    }

    internal static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal static bool Unit(Vector3 v, out Vector3 unit)
    {
        float lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-6f)
        {
            unit = Vector3.Zero;
            return false;
        }
        unit = v / MathF.Sqrt(lenSq);
        return true;
    }

    // Construct a world-space capsule between two bone positions with given radius.
    internal static bool TryMakeCapsule(Vector3 a, Vector3 b, float radius, int ownerId, byte sideMask, out Capsule capsule)
    {
        if (!IsFinite(a) || !IsFinite(b) || !float.IsFinite(radius) || radius <= 0.1f)
        {
            capsule = default;
            return false;
        }
        capsule = new Capsule(a, b, radius, ownerId, sideMask);
        return true;
    }
}
