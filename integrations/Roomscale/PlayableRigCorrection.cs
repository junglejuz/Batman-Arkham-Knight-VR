using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace AKVRRoomscale;

// Optional akvr_ik_corrections.json next to BatmanAK.exe. Keys are runtime class/asset paths.
// {"characters":{"BmScript.RPawnPlayerRobin":{"right":{"wristCm":[0,0,1]}}},
//  "outfits":{"Package.Mesh":{"left":{"rotationDeg":[0,2,0],"shoulderCm":1}}}}
internal readonly record struct PlayableRigCorrection(Vector3 WristCm, Vector3 RotationDeg, float ShoulderCm)
{
    internal Quaternion Rotation => RotationDeg == Vector3.Zero ? Quaternion.Identity :
        Quaternion.CreateFromYawPitchRoll(RotationDeg.Y * (MathF.PI / 180f),
            RotationDeg.X * (MathF.PI / 180f), RotationDeg.Z * (MathF.PI / 180f));

    internal static void Load(string path, string character, string outfit, PlayableRigCorrection[] result)
    {
        Array.Clear(result);
        if (!File.Exists(path)) return;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        for (int side = 0; side < 2; ++side)
        {
            string hand = side == 0 ? "left" : "right";
            var a = Read(root, "characters", character, hand);
            var b = Read(root, "outfits", outfit, hand);
            result[side] = new(a.WristCm + b.WristCm, a.RotationDeg + b.RotationDeg, a.ShoulderCm + b.ShoulderCm);
        }
    }

    private static PlayableRigCorrection Read(JsonElement root, string group, string key, string side)
    {
        if (!root.TryGetProperty(group, out var entries) || !entries.TryGetProperty(key, out var rig) ||
            !rig.TryGetProperty(side, out var hand)) return default;
        return new(Vector(hand, "wristCm"), Vector(hand, "rotationDeg"),
            hand.TryGetProperty("shoulderCm", out var v) ? Scalar(v) : 0f);
    }

    private static float Scalar(JsonElement number) =>
        number.TryGetSingle(out var value) && float.IsFinite(value) && Math.Abs(value) <= 360 ?
            value : throw new FormatException("Expected a finite IK correction in the range -360 to 360.");

    private static Vector3 Vector(JsonElement hand, string field)
    {
        if (!hand.TryGetProperty(field, out var v)) return default;
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3)
            throw new FormatException(field + " must contain three components.");
        return new(Scalar(v[0]), Scalar(v[1]), Scalar(v[2]));
    }
}

// Resolved once per mesh binding. A rig may reorder the bones on either arm.
internal sealed class PlayableRig
{
    internal readonly int[] Upper, Elbow, Hand, Clavicle;
    internal readonly int Pelvis, Spine, Spine1, Neck, Head;
    private readonly int lastBone;
    private readonly bool complete;

    internal PlayableRig(Func<string, int> index, Func<string, string, bool> parent, Func<string, string, bool> descendant)
    {
        int Find(string name) => index("Bip01_" + name);
        int[] Pair(string name) => [Find("L_" + name), Find("R_" + name)];
        Upper = Pair("UpperArm");
        Elbow = Pair("Forearm");
        Hand = Pair("Hand");
        Clavicle = Pair("Clavicle");
        Pelvis = Find("Pelvis");
        Spine = Find("Spine");
        Spine1 = Find("Spine1");
        Neck = Find("Neck");
        int head = Find("Head");
        Head = head >= 0 ? head : Neck;
        int[] required = [.. Upper, .. Elbow, .. Hand, .. Clavicle, Pelvis, Spine, Spine1, Neck, Head];
        lastBone = required.Max();
        complete = required.Min() >= 0;
        foreach (var side in new[] { "L", "R" })
        {
            string Bone(string part) => $"Bip01_{side}_{part}";
            complete &= parent(Bone("Hand"), Bone("Forearm")) &&
                parent(Bone("Forearm"), Bone("UpperArm")) &&
                descendant(Bone("UpperArm"), Bone("Clavicle"));
        }
    }

    internal bool Fits(int count) => complete && count > lastBone && count <= 8192;

}


// Parent-relative reference rotations from the original Gold Symbol hand skeleton.
// ActorX export mirrors Y and conjugates non-root rotations. Undoing both negates Y.
internal static class FingerCaptureSpace
{
    private static readonly Quaternion[] ReferenceLocal =
    [
        new(0.578054965f, -0.373571247f, -0.0509584546f, -0.723671257f),
        new(3.51571106e-09f, -1.28266286e-08f, 0.0692650527f, -0.997598231f),
        new(8.55782467e-09f, -6.46761444e-09f, 0.0855463669f, -0.996334136f),
        new(0.117165819f, -0.094694823f, 0.098515287f, -0.98366648f),
        new(3.03657615e-08f, -9.9391757e-09f, 0.126586959f, -0.991955459f),
        new(-5.35504014e-08f, 5.5675633e-09f, 0.0499292649f, -0.998752713f),
        new(0.00702432403f, -0.0340778381f, 0.0939254239f, -0.994970977f),
        new(-1.81330108e-07f, 1.96559879e-09f, 0.159086138f, -0.987264693f),
        new(-1.03671894e-07f, 2.02496633e-08f, 0.0289304778f, -0.999581397f),
        new(-0.00484909443f, 0.035102278f, 0.0863059834f, -0.995638251f),
        new(-9.54389545e-09f, 6.35123065e-09f, 0.129453659f, -0.991585433f),
        new(-1.29319787e-07f, 2.17887486e-08f, 0.121076122f, -0.992643178f),
        new(-0.0291758534f, 0.100445509f, 0.0622548722f, -0.992564201f),
        new(-1.37950442e-08f, 5.17081089e-09f, 0.128738657f, -0.991678476f),
        new(-4.82390078e-07f, 1.28932911e-07f, 0.219992414f, -0.975501537f),
        new(-0.578055024f, 0.373571277f, -0.0509585105f, -0.723671257f),
        new(-2.42089881e-09f, 2.61842636e-08f, 0.0692650229f, -0.997598231f),
        new(-3.41322242e-08f, 2.01385113e-08f, 0.0855462998f, -0.996334136f),
        new(-0.117165886f, 0.0946948752f, 0.098515287f, -0.983666539f),
        new(-9.14065481e-08f, 2.44509781e-08f, 0.126586944f, -0.991955459f),
        new(-6.34176445e-08f, 2.30152111e-08f, 0.0499292538f, -0.998752713f),
        new(-0.00702435197f, 0.0340778343f, 0.0939254165f, -0.994970977f),
        new(6.22540881e-08f, 1.02169189e-08f, 0.159086138f, -0.987264693f),
        new(3.14199227e-08f, -1.51364095e-08f, 0.0289304852f, -0.999581397f),
        new(0.00484907627f, -0.0351022407f, 0.0863059834f, -0.995638251f),
        new(-3.92643749e-08f, 1.27501396e-08f, 0.129453614f, -0.991585433f),
        new(8.66422099e-08f, 5.88855542e-09f, 0.121076137f, -0.992643178f),
        new(0.0291758459f, -0.100445494f, 0.0622549057f, -0.992564201f),
        new(-4.82992206e-08f, 1.57773847e-08f, 0.128738642f, -0.991678476f),
        new(5.31906494e-07f, -1.05191653e-07f, 0.219992369f, -0.975501537f),
    ];

    internal static Quaternion ReferenceInWrist(int side, int joint)
    {
        Quaternion rotation = Quaternion.Identity;
        for (int i = joint - joint % 3; i <= joint; ++i)
            rotation *= ReferenceLocal[side * 15 + i];
        return Quaternion.Normalize(rotation);
    }

    internal readonly record struct Mapping(Quaternion Parent, Quaternion Child)
    {
        public Quaternion FromReference(Quaternion pose) => Parent == Quaternion.Identity && Child == Quaternion.Identity
            ? pose : Quaternion.Normalize(Parent * pose * Child);
        public Quaternion ToReference(Quaternion pose) => Parent == Quaternion.Identity && Child == Quaternion.Identity
            ? pose : Quaternion.Normalize(Quaternion.Conjugate(Parent) * pose * Quaternion.Conjugate(Child));
    }

    internal static Mapping Resolve(int side, int joint, Quaternion parent, Quaternion child)
    {
        var referenceParent = joint % 3 == 0 ? Quaternion.Identity : ReferenceInWrist(side, joint - 1);
        var referenceChild = ReferenceInWrist(side, joint);
        if (MathF.Abs(Quaternion.Dot(referenceParent, parent)) > .999999f &&
            MathF.Abs(Quaternion.Dot(referenceChild, child)) > .999999f)
            return new(Quaternion.Identity, Quaternion.Identity);
        return new(Quaternion.Normalize(Quaternion.Conjugate(parent) * referenceParent),
            Quaternion.Normalize(Quaternion.Conjugate(referenceChild) * child));
    }
}
