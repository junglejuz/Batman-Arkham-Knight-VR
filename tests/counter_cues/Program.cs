using System;
using System.Numerics;
using AKVRRoomscale;

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
}

static Vector3 Place(Vector3 heading, Vector3 target)
{
    Check(CounterCueGeometry.TryPlace(Vector3.Zero, heading, target, out var center,
        out var across, out var axis, out var size), "Missing cue");
    Check(size > 0 && Math.Abs(Vector3.Dot(across, axis)) < .001, "Invalid fan geometry");
    return center;
}

var forward = Vector3.UnitX;
var target = new Vector3(100, 5, 10);
Check(Place(forward, target) == target, "Front cue must follow target");
Check(Place(forward, target * 2) == target * 2, "Updated target position");
var left = Place(forward, -Vector3.UnitY * 160);
var right = Place(forward, Vector3.UnitY * 160);
Check(left.Y < 0 && right.Y > 0 && left.X > 0 && right.X > 0, "Opposite simultaneous threats");
var angle = MathF.Atan2(right.Y, right.X) * 180 / MathF.PI;
Check(Math.Abs(angle - 16) < .01, "Peripheral angle");
Check(Place(forward, -forward * 150).Z < 0, "Direct rear fallback");
var turned = Place(Vector3.UnitY, Vector3.UnitY * 160);
Check(turned == Vector3.UnitY * 160, "Turning toward a peripheral target");
Check(!CounterCueGeometry.TryPlace(Vector3.Zero, forward, Vector3.Zero, out _, out _, out _, out _), "Zero range");
Check(!CounterCueGeometry.TryPlace(Vector3.Zero, forward, new(float.NaN), out _, out _, out _, out _), "Invalid target");
Console.WriteLine("Passed counter cue placement checks");
foreach (bool fist in new[] { true, false })
{
    CombatHandMotion hand = default;
    float grip = fist ? .95f : 0f, index = .78f;
    CombatStroke Sample(long t, float x, uint generation = 1) =>
        hand.Sample(t, generation, Vector3.UnitX * x, grip, index);
    Sample(10, .30f); Sample(20, .30f); Sample(40, .39f);
    Check(Sample(60, .49f) == (fist ? CombatStroke.Strike : CombatStroke.Reach), "Outward stroke");
    Check(Sample(80, .54f) == CombatStroke.None, "Held extension");
    Sample(100, .32f); Sample(120, .32f);
    Check(Sample(140, .50f, 2) == CombatStroke.None, "Recenter discards stroke");
    Sample(160, .32f, 2); Sample(180, .32f, 2);
    Check(Sample(330, .50f, 2) == CombatStroke.None, "Stale pose discards stroke");
}
Check(CombatHandMotion.PointsAt(Vector3.UnitY, Vector3.UnitY * 100), "Reach toward attacker");
Check(!CombatHandMotion.PointsAt(Vector3.UnitY, Vector3.UnitX * 100), "Wrong-side reach");
Console.WriteLine("Passed combat stroke and direction checks");
