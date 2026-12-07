using System.Numerics;
using AKVRRoomscale;

CheckLadderGripMotion();
CheckClimbHeight();
CheckBottomExit();
CheckRailGripAndLegPhase();
Console.WriteLine("Manual ladder grip tests passed.");

static void Check(bool condition)
{
    if (!condition)
        throw new InvalidOperationException("Manual ladder grip assertion failed.");
}

static void CheckClimbHeight()
{
    var climb = new LadderGripMotion.ClimbHeight();
    climb.Begin(90);
    float current = 90;
    for (int i = 0; i < 30; i++)
    {
        float step = climb.Request(current, 1, 90, 400);
        climb.Accept(current, step, step);
        current += step;
        // Simulate a competing native update taking back half of the move.
        if (i < 29) current -= step * .5f;
    }
    Check(climb.Target == 135 && MathF.Abs(current - 135) < .001f);
    float blocked = climb.Request(current, 2, 90, 400);
    climb.Accept(current, blocked, 0);
    Check(climb.Request(current, 0, 90, 400) == 0);
    Check(climb.Request(current, -2, 90, 400) == -3);

    climb.Begin(92);
    Check(climb.Request(92, -1, 90, 400) == 0);
    Check(climb.Request(92, 4, 90, 400) == 6);
    Check(climb.Request(98, -6, 90, 400) == -8);
}

static void CheckBottomExit()
{
    float descent = 0;
    Check(!LadderGripMotion.BottomExit(ref descent, -1, true));
    Check(!LadderGripMotion.BottomExit(ref descent, .5f, true) && descent == 0);
    Check(!LadderGripMotion.BottomExit(ref descent, -5, true));
    Check(!LadderGripMotion.BottomExit(ref descent, -3, false) && descent == 0);
    Check(!LadderGripMotion.BottomExit(ref descent, -3, true));
    Check(LadderGripMotion.BottomExit(ref descent, -3, true));
}

static void CheckRailGripAndLegPhase()
{
    foreach (string mesh in new[] { "GAMEPLAY_Ladder_384_Mesh_Ref", "GAMEPLAY_Ladder_512_Mesh_Ref" })
    {
        var surfaces = LadderGripMotion.GetStockGrips(mesh);
        Check(surfaces[^2].IsRail && surfaces[^1].IsRail);
        foreach (var rail in surfaces[^2..])
        {
            Vector3 near = new(rail.Start.X, -12, 180);
            Check(LadderGripMotion.TryContact(rail, near, 4, out var anchor, 12) && anchor.Z == 180);
            Check(!LadderGripMotion.TryContact(rail, near with { X = 0 }, 4, out _, 12));
            Check(!LadderGripMotion.TryContact(rail, near with { Z = 550 }, 4, out _, 12));
        }
        var motion = new LadderGripMotion();
        motion.BeginGrip(0, surfaces[4].Start, new(0, 0, 100), surfaces[4]);
        var left = new LadderGripMotion.Hand(true, true, surfaces[4].Start, new(0, 0, 90));
        var right = new LadderGripMotion.Hand(true, true, new(30, -8, 210), new(0, 0, 130));
        Check(motion.Update(left, right, surfaces, Vector3.UnitZ, 1, 4, .02f, (_, _, _) => true, 12).Travel == 0);
        Check(motion.TryGetContact(1, out var railAnchor, out var captured) && captured.IsRail && railAnchor.Z == 210);
        Check(motion.Update(left, right with { TrackingPosition = new(0, 0, 120) }, surfaces,
            Vector3.UnitZ, 1, 4, .02f, (_, _, _) => true, 12).Travel == 10);
    }
    foreach (var palmNormal in new[] { Vector3.UnitZ, -Vector3.UnitZ })
    foreach (var targetForward in new[] { Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitX })
    {
        Check(LadderGripMotion.TryPalmRotation(palmNormal, Vector3.UnitX, Vector3.UnitY, targetForward, out var q));
        Check(Vector3.DistanceSquared(Vector3.Transform(palmNormal, q), Vector3.UnitY) < .00001f);
        Check(Vector3.DistanceSquared(Vector3.Transform(Vector3.UnitX, q), targetForward) < .00001f);
    }
    Check(LadderGripMotion.LegPhase(0) == 0);
    Check(MathF.Abs(LadderGripMotion.LegPhase(21.35f) - .25f) < .001f);
    Check(MathF.Abs(LadderGripMotion.LegPhase(-21.35f) - .75f) < .001f);
}

static void CheckLadderGripMotion() {
    var stock384 = LadderGripMotion.GetStockRungs("GAMEPLAY_Ladder_384_Mesh_Ref");
    var stock512 = LadderGripMotion.GetStockRungs("GAMEPLAY_Ladder_512_Mesh_Ref");
    Check(stock384.Length == 9 && stock512.Length == 12);
    Check(stock384[8].Start.Z == 362.75f && stock512[11].Start.Z == 490.25f);
    Check(LadderGripMotion.GetStockRungs("CustomLadder").IsEmpty);
    Check(LadderGripMotion.TryContact(stock512[7], new Vector3(18, 14, 320), 4, out var approach, 12));
    Check(approach == new Vector3(18, -.04f, 320));
    Check(!LadderGripMotion.TryContact(stock512[7], new Vector3(18, 14, 335), 4, out _, 12));
    Check(!LadderGripMotion.TryContact(stock512[7], new Vector3(31, 14, 320), 4, out _, 12));

    var motion = new LadderGripMotion();
    LadderGripMotion.Rung[] rungs = [
        new(new(-20, 0, 0), new(20, 0, 0), 2),
        new(new(-20, 0, 30), new(20, 0, 30), 2),
    ];
    bool visible = true;
    LadderGripMotion.Frame Tick(LadderGripMotion.Hand left, LadderGripMotion.Hand right,
        float deltaSeconds = LadderGripMotion.MountBlendSeconds / 4) =>
        motion.Update(left, right, rungs, Vector3.UnitZ, 1, 3, deltaSeconds, (_, _, _) => visible);
    var left = new LadderGripMotion.Hand(true, true, new(-12, 3, 0), new(0, 0, 100));
    var right = new LadderGripMotion.Hand(true, false, new(11, 3, 30), new(0, 0, 130));
    var firstGrip = Tick(left, right);
    Check(firstGrip.Travel == 0 && firstGrip.MountBlend == 0);
    Check(motion.TryGetAnchor(0, out var anchor) && anchor == new Vector3(-12, 0, 0));
    Check(Tick(left with { Palm = new(-12, 3, 9) }, right).Travel == 0);
    left = left with { TrackingPosition = new(0, 0, 88) };
    var firstPull = Tick(left, right);
    Check(firstPull.Travel == 12 && MathF.Abs(firstPull.MountBlend - .5f) < .001f);
    right = right with { Squeezed = true };
    var handoff = Tick(left, right);
    Check(handoff.Travel == 0 && handoff.MountBlend > firstPull.MountBlend);
    right = right with { TrackingPosition = new(0, 0, 138) };
    var reversePull = Tick(left, right);
    Check(reversePull.Travel == -8 && reversePull.MountBlend == 1);
    right = right with { Tracked = false };
    Check(Tick(left, right).Travel == 0 && motion.TryGetAnchor(1, out _));
    var rebased = right with { Tracked = true, TrackingPosition = new(0, 0, 500) };
    Check(Tick(left, rebased).Travel == 0 && motion.TryGetAnchor(1, out _));
    Check(Tick(left, right, .11f).Travel == 0);
    right = right with { Tracked = true, TrackingPosition = new(0, 0, 900) };
    Check(Tick(left, right).Travel == 0 && !motion.TryGetAnchor(1, out _));
    var release = Tick(left with { Squeezed = false }, right);
    Check(release.ReleasedLastGrip && release.MountBlend == 0);

    motion.BeginGrip(1, new Vector3(11, 0, 30), new Vector3(0, 0, 130));
    var directPull = Tick(left with { Squeezed = false },
        right with { TrackingPosition = new(0, 0, 120) });
    Check(directPull.Travel == 10 && directPull.MountBlend > 0 && directPull.MountBlend < 1);
    Check(motion.TryGetAnchor(1, out var directAnchor) && directAnchor == new Vector3(11, 0, 30));
    Check(Tick(left with { Squeezed = false }, right with { Squeezed = false }).ReleasedLastGrip);

    motion.BeginGrip(0, new Vector3(-12, 0, 0), left.TrackingPosition);
    var reaching = right with { Palm = new(11, 0, 19) };
    Tick(left, reaching);
    Check(!motion.TryGetAnchor(1, out _));
    Tick(left, reaching with { Palm = right.Palm });
    Check(motion.TryGetAnchor(1, out _));
    foreach (var palm in new Vector3[] { new(21, 0, 0), new(0, 0, 15), new(0, 0, 0) }) {
        motion.Reset();
        visible = palm != Vector3.Zero;
        Tick(left with { Palm = palm }, right with { Squeezed = false });
        Check(!motion.TryGetAnchor(0, out _));
    }
    visible = true;
    foreach (int frameCount in new[] { 45, 90, 120 }) {
        motion.Reset();
        float traveled = 0;
        for (int i = 0; i <= frameCount; i++) {
            var sample = left with { TrackingPosition = new(0, 0, 100 - 24f * i / frameCount) };
            traveled += Tick(sample, right with { Squeezed = false }).Travel;
        }
        Check(MathF.Abs(traveled - 24) < .001f);
    }
}
