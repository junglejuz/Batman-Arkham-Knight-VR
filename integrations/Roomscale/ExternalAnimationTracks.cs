#nullable enable
using System;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace AKVRRoomscale;

// Uniformly sampled local poses in Knight's skeleton order, in centimeters and XYZW.
internal sealed record ExternalAnimationTracks(string Name, float Rate, string[] Bones, float[][] Frames,
    string? PosePolicy = null, ExternalAnimationTracks.Facing? OpeningFacing = null, float? RootReferenceZ = null,
    bool GroundedContact = false)
{
    internal sealed record Facing(float[] Component, float[] RootLocal, float PreviewDegrees)
    {
        internal Vector3 ComponentVector => new(Component[0], Component[1], Component[2]);
        internal Vector3 RootVector => new(RootLocal[0], RootLocal[1], RootLocal[2]);
        internal bool IsValid => Unit(Component) && Unit(RootLocal) && float.IsFinite(PreviewDegrees);
        private static bool Unit(float[] values) => values is { Length: 3 } &&
            Array.TrueForAll(values, float.IsFinite) &&
            MathF.Abs(values[0]*values[0] + values[1]*values[1] + values[2]*values[2] - 1f) < 0.005f;
    }
    internal float Duration => (Frames.Length - 1) / Rate;
    internal bool IsCueKnockdown => Name is "AKVR_Shadow_BsAi_030_Kdwn" or "AKVR_Shadow_BsAi_030_Kdwn_CueLeft";
    internal bool HasAnatomicalBake => PosePolicy is "KnightAnatomicalV2" or "KnightNativeJointFramesV3" or "KnightAlignedFacingV4" or "KnightNativeCoordinatesV5" or "KnightContactV6";

    internal static ExternalAnimationTracks Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 2 or > 16_000_000) throw new InvalidDataException("Track file size is out of range.");
        return Decode(stream);
    }

    internal static ExternalAnimationTracks Decode(Stream stream)
    {
        var clip = JsonSerializer.Deserialize<ExternalAnimationTracks>(stream)
            ?? throw new InvalidDataException("Missing clip.");
        if (clip.Name is null || !clip.Name.StartsWith("AKVR_", StringComparison.Ordinal) || clip.Name.Length > 63 ||
            clip.Name.AsSpan().IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_".AsSpan()) >= 0 ||
            !float.IsFinite(clip.Rate) || clip.Rate is < 1 or > 240 ||
            clip.Bones is not { Length: >= 1 and <= 512 } || clip.Frames is not { Length: >= 2 and <= 2401 })
            throw new InvalidDataException("Invalid clip header.");
        if (clip.PosePolicy is ("KnightAlignedFacingV4" or "KnightNativeCoordinatesV5" or "KnightContactV6") && clip.OpeningFacing is not { IsValid: true })
            throw new InvalidDataException("Aligned clip is missing its verified facing frame.");
        if (clip.PosePolicy == "KnightContactV6" &&
            (clip.RootReferenceZ is not float reference || !float.IsFinite(reference) || MathF.Abs(reference) > 300f))
            throw new InvalidDataException("Contact clip is missing its valid root height reference.");

        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string bone in clip.Bones)
            if (string.IsNullOrWhiteSpace(bone) || bone.Length > 63 || !seen.Add(bone))
                throw new InvalidDataException("Missing or duplicate bone name.");

        foreach (var frame in clip.Frames)
        {
            if (frame is null || frame.Length != clip.Bones.Length * 7 || !Array.TrueForAll(frame, float.IsFinite))
                throw new InvalidDataException("Invalid pose size or component.");
            for (int i = 0; i < clip.Bones.Length; i++)
                if (MathF.Abs(DecodeRotation(frame, i * 7).LengthSquared() - 1f) > 0.002f)
                    throw new InvalidDataException($"Invalid quaternion for '{clip.Bones[i]}'.");
        }
        return clip;
    }

    internal (Vector3 Position, Quaternion Rotation) GetKey(int frame, int bone)
    {
        float[] values = Frames[frame];
        int i = bone * 7;
        return (new Vector3(values[i], values[i + 1], values[i + 2]), DecodeRotation(values, i));
    }

    internal (int From, int To, float Weight) SampleFrame(float elapsed)
    {
        float time = Math.Clamp(elapsed * Rate, 0f, Frames.Length - 1);
        int from = (int)time;
        return (from, Math.Min(from + 1, Frames.Length - 1), time - from);
    }

    internal (Vector3 Position, Quaternion Rotation) SampleKey((int From, int To, float Weight) sample, int bone)
    {
        float t = sample.Weight;
        if (t <= 0f || sample.From == sample.To) return GetKey(sample.From, bone);
        if (t >= 1f) return GetKey(sample.To, bone);

        var (p0, q0) = GetKey(Math.Max(0, sample.From - 1), bone);
        var (p1, q1) = GetKey(sample.From, bone);
        var (p2, q2) = GetKey(sample.To, bone);
        var (p3, q3) = GetKey(Math.Min(Frames.Length - 1, sample.To + 1), bone);

        float t2 = t * t;
        float t3 = t2 * t;
        var pos = 0.5f * (
            2f * p1 +
            (p2 - p0) * t +
            (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 +
            (-p0 + 3f * p1 - 3f * p2 + p3) * t3);

        if (Quaternion.Dot(q0, q1) < 0f) q0 = Quaternion.Negate(q0);
        if (Quaternion.Dot(q1, q2) < 0f) q2 = Quaternion.Negate(q2);
        if (Quaternion.Dot(q2, q3) < 0f) q3 = Quaternion.Negate(q3);

        var rot = (
            q1 * 2f +
            (q2 - q0) * t +
            (q0 * 2f - q1 * 5f + q2 * 4f - q3) * t2 +
            (-q0 + q1 * 3f - q2 * 3f + q3) * t3) * 0.5f;
        rot = rot.LengthSquared() > 1e-6f
            ? Quaternion.Normalize(rot)
            : Quaternion.Normalize(Quaternion.Slerp(q1, q2, t));
        return (pos, rot);
    }

    private static Quaternion DecodeRotation(float[] f, int i) => new(f[i+3], f[i+4], f[i+5], f[i+6]);
}
