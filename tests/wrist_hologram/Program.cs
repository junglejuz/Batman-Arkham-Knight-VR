#:property PublishAot=false
using System.Numerics;
using System.Reflection;

// Run with the path to the managed assembly built from the installed script set.
var assemblyPath = Path.GetFullPath(args.Single());
Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(assemblyPath)!, "BmSDK.dll"));
var script = Assembly.LoadFrom(assemblyPath).GetType("AKVRRoomscale.WristHologram", throwOnError: true)!;
const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
var panel = script.Assembly.GetType("AKVRRoomscale.ForearmWheelPanel", throwOnError: true)!;
var sector = panel.GetMethod("Sector", flags)!;
for (int slots = 1; slots <= 12; slots++)
{
    for (int i = 0; i < slots; i++)
    {
        foreach (float fraction in new[] { -.45f, 0f, .45f })
        {
            float angle = (i + fraction) * MathF.Tau / slots;
            var actual = sector.Invoke(null, new object[] { MathF.Sin(angle), MathF.Cos(angle), slots, 0f });
            if (!Equals(actual, i)) throw new InvalidOperationException($"wheel sector {actual}, expected {i}/{slots}");
        }
    }
}
foreach (float x in new[] { 0f, .49f, float.NaN })
    if (!Equals(sector.Invoke(null, new object[] { x, 0f, 4, 0f }), -1))
        throw new InvalidOperationException("Neutral or invalid stick selected a gadget");
var centerMethod = script.GetMethod("TryPanelCenter", flags)!;
var poseMethod = script.GetMethod("TryPanelPose", flags)!;
var screenLocalCenter = (Vector3)script.GetField("ScreenCenter", flags)!.GetValue(null)!;

var elbow = new Vector3(20f, 70f, 100f);
var wrist = elbow + Vector3.UnitX * 30f;
var expected = elbow + new Vector3(6f, -7f, 14f);
var armTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f);
var rotated = Center(elbow, wrist, Vector3.Transform(Vector3.UnitZ, armTurn));
Check(elbow + Vector3.Transform(expected - elbow, armTurn), rotated);
if (centerMethod.Invoke(null, new object[] { elbow, elbow, Vector3.UnitZ, .2f, 14f, -7f, default(Vector3) }) is true)
    throw new InvalidOperationException("A collapsed arm pose was accepted.");

var eye = new Vector3(15f, 30f, 154f);
for (int yaw = 0; yaw < 360; yaw += 5)
{
    const float scale = 0.65f;
    object[] poseArgs = {
        elbow, wrist, Vector3.UnitZ, .2f, 14f, -7f, eye, (float)yaw, scale,
        Vector3.Zero, Quaternion.Identity, Vector3.Zero
    };
    if (poseMethod.Invoke(null, poseArgs) is not true)
        throw new InvalidOperationException("The headset-facing pose was rejected.");
    var center = (Vector3)poseArgs[9];
    var facing = (Quaternion)poseArgs[10];
    var origin = (Vector3)poseArgs[11];
    Check(expected, center);
    Check(expected, origin + Vector3.Transform(screenLocalCenter * scale, facing));
    Check(Vector3.Normalize(eye - center), Vector3.Transform(Vector3.UnitZ, facing));
}
Console.WriteLine("PASS wheel sectors for 1–12 gadgets, neutral and invalid input, and wrist placement across 72 headset headings.");

Vector3 Center(Vector3 start, Vector3 end, Vector3 dorsal)
{
    object[] parameters = { start, end, dorsal, .2f, 14f, -7f, default(Vector3) };
    if (centerMethod.Invoke(null, parameters) is not true)
        throw new InvalidOperationException("The arm-relative placement was rejected.");
    return (Vector3)parameters[6];
}

static void Check(Vector3 expected, Vector3 actual)
{
    if (Vector3.DistanceSquared(expected, actual) > .0001f)
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}
