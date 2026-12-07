using AKVRRoomscale;
using System.Numerics;

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

// Indices from the original 473-bone gameplay rig. Exercise the same role
// lookups on an identical pose packed into a different mesh layout.
string[] names = ["Pelvis", "Spine", "Spine1", "Neck", "Head", "L_Clavicle", "L_UpperArm",
    "L_Forearm", "L_Hand", "R_Clavicle", "R_UpperArm", "R_Forearm", "R_Hand"];
int[] original = [1, 2, 3, 6, 7, 103, 104, 105, 106, 160, 161, 162, 163];
int[] shuffled = [4, 7, 3, 8, 6, 12, 9, 2, 0, 11, 10, 5, 1];
var parents = new Dictionary<string, string>();
foreach (string side in new[] { "L", "R" })
{
    string Bone(string part) => $"Bip01_{side}_{part}";
    parents[Bone("Hand")] = Bone("Forearm");
    parents[Bone("Forearm")] = Bone("UpperArm");
    parents[Bone("UpperArm")] = Bone("Clavicle");
}
PlayableRig Bind(int[] layout, bool splitHead = false)
{
    var indices = names.Select((n, i) => (Name: "Bip01_" + n, Index: layout[i])).ToDictionary(x => x.Name, x => x.Index);
    if (splitHead) indices.Remove("Bip01_Head");
    return new(n => indices.GetValueOrDefault(n, -1), (a, b) => parents.GetValueOrDefault(a) == b,
        (a, b) => parents.GetValueOrDefault(a) == b);
}
var baseline = Bind(original);
var alternate = Bind(shuffled);
Check(baseline.Fits(473) && !baseline.Fits(163), "original bounds");
Check(alternate.Fits(13) && !alternate.Fits(12), "reordered bounds");
var split = Bind(shuffled, true);
Check(split.Fits(13) && split.Head == split.Neck, "separate head");
for (int frame = 0; frame < 3; ++frame)
{
    var a = new Vector3[473];
    var b = new Vector3[13];
    for (int i = 0; i < names.Length; ++i)
        a[original[i]] = b[shuffled[i]] = new Vector3(i + frame * i, i * i - frame, 1 - i);
    for (int side = 0; side < 2; ++side)
    {
        int start = 5 + side * 4;
        int[] legacy = original[start..(start + 4)];
        int[] first = [baseline.Clavicle[side], baseline.Upper[side], baseline.Elbow[side], baseline.Hand[side]];
        int[] second = [alternate.Clavicle[side], alternate.Upper[side], alternate.Elbow[side], alternate.Hand[side]];
        for (int i = 0; i < 4; ++i)
            Check(a[legacy[i]] == a[first[i]] && a[legacy[i]] == b[second[i]], "solver sample mismatch");
    }
}
parents["Bip01_L_Hand"] = "Bip01_R_Forearm";
Check(!Bind(shuffled).Fits(13), "broken chain");

for (int side = 0; side < 2; ++side)
for (int joint = 0; joint < 15; ++joint)
{
    var parent = joint % 3 == 0 ? Quaternion.Identity : FingerCaptureSpace.ReferenceInWrist(side, joint - 1);
    var child = FingerCaptureSpace.ReferenceInWrist(side, joint);
    var pose = Quaternion.CreateFromYawPitchRoll(.2f, -.5f, .1f);
    var identity = FingerCaptureSpace.Resolve(side, joint, parent, child);
    Check(identity.FromReference(pose) == pose, "original captured finger drift");
    var rest = Quaternion.Normalize(Quaternion.Conjugate(parent) * child);
    var alternateChild = Quaternion.Normalize(child * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .45f));
    var changed = FingerCaptureSpace.Resolve(side, joint, parent, alternateChild);
    var targetRest = Quaternion.Normalize(Quaternion.Conjugate(parent) * alternateChild);
    Check(MathF.Abs(Quaternion.Dot(changed.FromReference(rest), targetRest)) > .99999f, "rest-pose retarget");
    Check(MathF.Abs(Quaternion.Dot(changed.ToReference(changed.FromReference(pose)), pose)) > .99999f, "capture round trip");
}

var corrections = new PlayableRigCorrection[2];
string file = Path.GetTempFileName();
try
{
    File.WriteAllText(file, """
        {"characters":{"Robin":{"right":{"wristCm":[1,2,3]}}},
         "outfits":{"SkinB":{"left":{"shoulderCm":2},"right":{"wristCm":[0,-1,1],"rotationDeg":[0,90,0]}}}}
        """);
    PlayableRigCorrection.Load(file, "Batman", "SkinA", corrections);
    Check(corrections.All(x => x == default && x.Rotation == Quaternion.Identity), "baseline identity");
    PlayableRigCorrection.Load(file, "Robin", "SkinB", corrections);
    Check(corrections[0].ShoulderCm == 2 && corrections[0].WristCm == Vector3.Zero, "left only");
    Check(corrections[1].WristCm == new Vector3(1, 1, 4) && corrections[1].ShoulderCm == 0, "layering");
    Check(Vector3.Distance(Vector3.Transform(Vector3.UnitZ, corrections[1].Rotation), Vector3.UnitX) < 0.00001f, "rotation");
    PlayableRigCorrection.Load(file, "Batman", "SkinA", corrections);
    Check(corrections.All(x => x == default), "A-B-A leak");
}
finally { File.Delete(file); }
Console.WriteLine("Playable rig binding, correction precedence, and switch checks passed.");
