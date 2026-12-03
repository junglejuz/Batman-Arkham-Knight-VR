#nullable enable
using System;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace AKVRRoomscale;

// Uniformly sampled local poses in Knight's skeleton order, in centimeters and XYZW.
internal sealed record ExternalAnimationTracks(string Name, float Rate, string[] Bones, float[][] Frames, string? PosePolicy = null)
{
    internal float Duration => (Frames.Length - 1) / Rate;
    internal bool HasAnatomicalBake => PosePolicy is "KnightAnatomicalV2" or "KnightNativeJointFramesV3";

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
        var a = GetKey(sample.From, bone);
        var b = GetKey(sample.To, bone);
        return (Vector3.Lerp(a.Position, b.Position, sample.Weight),
            Quaternion.Normalize(Quaternion.Slerp(a.Rotation, b.Rotation, sample.Weight)));
    }

    private static Quaternion DecodeRotation(float[] f, int i) => new(f[i+3], f[i+4], f[i+5], f[i+6]);
}
