using System;
using System.Numerics;
using System.Diagnostics;

namespace AKVRRoomscale;

internal struct VisualHandFilter
{
    private long _tick;
    private Vector3 _position;
    private Quaternion _rotation;
    private bool _tracking;
    private Vector3 _motionCenter;
    private Quaternion _turnCenter;

    // Positions are in metres relative to the moving mesh frame.
    internal bool Apply(ref Vector3 position, ref Quaternion rotation, long tick, int percent)
    {
        // The Windows system tick can repeat across consecutive 72 Hz frames.
        // Use the performance counter so short frames retain filter history.
        float seconds = (float)((tick - _tick) / (double)Stopwatch.Frequency);
        bool blend = _tracking && seconds is > 0f and <= .05f && percent > 0;
        if (blend)
        {
            float strength = percent * .01f;
            float history = MathF.Exp(-seconds / (.060f * strength));
            float distance = Vector3.Distance(position, _position);
            // Chord length stays accurate even for sub-degree wrist movements.
            Quaternion previous = Quaternion.Dot(rotation, _rotation) < 0f ? -_rotation : _rotation;
            float chord = (rotation - previous).Length();
            float angle = 4f * MathF.Asin(Math.Clamp(.5f * chord, 0f, 1f));

            // Limit the trailing distance and fade history out completely on deliberate motion.
            // Each axis of movement (translation or rotation) responds independently.
            float posHistory = HistoryWeight(history, distance, .0032f * strength, seconds * .30f);
            float rotHistory = HistoryWeight(history, angle, .016f * strength, seconds * 1.5f);
            if (percent > 25)
            {
                // A longer average distinguishes a sustained reach from back-and-forth tremor.
                // The average only selects the gain. It never becomes the hand target.
                const float trendSeconds = .065f;
                float trendAlpha = 1f - MathF.Exp(-seconds / trendSeconds);
                float extra = (percent - 25) / 75f;
                float linearSpeed = Vector3.Distance(position, _motionCenter) * trendAlpha / seconds;
                float turnChord = Quaternion.Dot(rotation, _turnCenter) < 0f
                    ? (rotation + _turnCenter).Length() : (rotation - _turnCenter).Length();
                float angularSpeed = 4f * MathF.Asin(Math.Clamp(.5f * turnChord, 0f, 1f)) * trendAlpha / seconds;
                float steadyHistory = MathF.Exp(-seconds / (.14f * strength));
                posHistory = Stabilize(posHistory, steadyHistory, extra, linearSpeed, .08f, .18f,
                    distance, .009f, .026f);
                rotHistory = Stabilize(rotHistory, steadyHistory, extra, angularSpeed, .55f, 1.2f,
                    angle, .065f, .18f);
                _motionCenter = Vector3.Lerp(_motionCenter, position, trendAlpha);
                _turnCenter = Quaternion.Normalize(Quaternion.Slerp(_turnCenter, rotation, trendAlpha));
            }
            else
            {
                _motionCenter = position;
                _turnCenter = rotation;
            }
            if (posHistory > 0f) position = Vector3.Lerp(position, _position, posHistory);
            if (rotHistory > 0f) rotation = Quaternion.Normalize(Quaternion.Slerp(rotation, previous, rotHistory));
        }
        else
        {
            _motionCenter = position;
            _turnCenter = rotation;
        }
        _tracking = percent > 0;
        _position = position;
        _rotation = rotation;
        _tick = tick;
        return blend;
    }

    private static float Stabilize(float lightHistory, float steadyHistory, float extra, float speed,
        float quietSpeed, float movingSpeed, float error, float maxTrail, float breakaway)
    {
        if (error <= 0f) return 0f;
        float motion = Math.Clamp((speed - quietSpeed) / (movingSpeed - quietSpeed), 0f, 1f);
        float quiet = 1f - motion * motion * (3f - 2f * motion);
        float departure = Math.Clamp((error - maxTrail) / (breakaway - maxTrail), 0f, 1f);
        float weight = MathF.Min(steadyHistory, maxTrail / error) *
            (1f - departure * departure * (3f - 2f * departure));
        return lightHistory + extra * quiet * MathF.Max(0f, weight - lightHistory);
    }

    private static float HistoryWeight(float history, float error, float maxTrail, float bypassDistance)
    {
        if (error <= 0f || error >= bypassDistance) return 0f;
        float t = error / bypassDistance;
        float fade = 1f - t * t * (3f - 2f * t);
        return MathF.Min(history * fade, maxTrail / error);
    }
}
