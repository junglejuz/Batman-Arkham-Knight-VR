using System.Numerics;
using AKVRRoomscale;

CheckLadderGripMotion();
CheckClimbHeight();
CheckBottomExit();
CheckRailGripAndLegPhase();
CheckFootSteps();
CheckShoulderSupport();
CheckLateralTravel();
CheckBottomMount();
CheckPalmFirstContact();
CheckLadderTuning();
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
    Check(climb.Target == 120 && MathF.Abs(current - 120) < .001f);
    float blocked = climb.Request(current, 2, 90, 400);
    climb.Accept(current, blocked, 0);
    Check(climb.Request(current, 0, 90, 400) == 0);
    Check(climb.Request(current, -2, 90, 400) == -2);

    climb.Begin(92);
    Check(climb.Request(92, -1, 90, 400) == 0);
    Check(climb.Request(92, 4, 90, 400) == 4);
    Check(climb.Request(96, -6, 90, 400) == -6);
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
    foreach (var palmNormal in new[] { Vector3.UnitZ, -Vector3.UnitZ })
    {
        // Both mirrored wrists put their palms over the rung and fingers toward the wall.
        Check(LadderGripMotion.TryPalmRotation(palmNormal, Vector3.UnitX, -Vector3.UnitZ, -Vector3.UnitY, out var q));
        Check(Vector3.DistanceSquared(Vector3.Transform(palmNormal, q), -Vector3.UnitZ) < .00001f);
        Check(Vector3.DistanceSquared(Vector3.Transform(Vector3.UnitX, q), -Vector3.UnitY) < .00001f);
    }
    Check(LadderGripMotion.LegPhase(0) == 0);
    Check(MathF.Abs(LadderGripMotion.LegPhase(21.35f) - .25f) < .001f);
    Check(MathF.Abs(LadderGripMotion.LegPhase(-21.35f) - .75f) < .001f);
}

static void CheckFootSteps()
{
    var rungs = LadderGripMotion.GetStockRungs("GAMEPLAY_Ladder_512_Mesh_Ref");
    Vector3 entry = new(-12, 42, 9);
    Vector3 boot = new(-12, 14, 9);
    LadderGripMotion.FootStep At(float distance, bool lead = true, int first = 0, int direction = 1) =>
        LadderGripMotion.StepFoot(LadderGripMotion.GetStockRungs("GAMEPLAY_Ladder_512_Mesh_Ref"),
            entry, boot, first, direction, lead, distance);
    Check(At(0).Ankle == entry);
    Check(At(5).Ankle.Z > entry.Z && At(5).Planted < 1f);
    Check(At(5, false).Ankle == entry);
    Check(At(26).Ankle == At(50).Ankle && At(26).Planted == 1f);
    Check(MathF.Abs(At(60, false).Ankle.Z - (rungs[1].Start.Z + rungs[1].Radius + boot.Z)) < .001f);
    Check(At(55).Planted < 1f && At(55, false).Ankle == At(60, false).Ankle);
    Check(At(70).Ankle.Y > boot.Y + rungs[0].Start.Y && At(80, false).Ankle == At(60, false).Ankle);
    Check(MathF.Abs(At(86).Ankle.Z - (rungs[2].Start.Z + rungs[2].Radius + boot.Z)) < .001f);
    Check(MathF.Abs(At(120, first: 5, direction: -1).Ankle.Z -
        (rungs[3].Start.Z + rungs[3].Radius + boot.Z)) < .001f);
    Check(At(1000).Ankle.Z <= rungs[^1].Start.Z + rungs[^1].Radius + boot.Z);
}

static void CheckLadderTuning()
{
    var motion = new LadderGripMotion();
    Vector3 anchor = new(0, 0, 20);
    LadderGripMotion.Rung[] rungs = [new(new(-25, 0, 20), new(25, 0, 20), 4)];
    motion.BeginGrip(0, anchor, new(10, 30, 100), rungs[0]);
    motion.InterruptTracking(); // Open menu with a held contact.
    var left = new LadderGripMotion.Hand(true, true, anchor, new(100, 200, 400));
    var right = left;
    LadderGripMotion.Frame Tick() => motion.Update(left, right, rungs, Vector3.UnitZ, 1, 4, .02f,
        (_, _, _) => true, acrossInTrackingSpace: Vector3.UnitX);
    var first = Tick();
    Check(first.Travel == 0 && first.SideTravel == 0 && motion.TryGetAnchor(0, out var held) && held == anchor);
    Check(!motion.TryGetAnchor(1, out _)); // A menu squeeze does not grab another rung.
    left = left with { TrackingPosition = new(94, 200, 392) };
    var next = Tick();
    Check(next.Travel == 8 && next.SideTravel == 6);
    motion.InterruptTracking();
    left = left with { Squeezed = false };
    Check(Tick().ReleasedLastGrip);

    Quaternion tuned = LadderGripMotion.TuneWrist(Quaternion.Identity, Vector3.UnitZ, Vector3.UnitX, new(0, 0, 30));
    Check(Vector3.DistanceSquared(Vector3.Transform(Vector3.UnitX, tuned), Vector3.UnitX) < .0001f);
    Check(Vector3.DistanceSquared(Vector3.Transform(Vector3.UnitZ, tuned), Vector3.UnitZ) > .01f);
}

static void CheckPalmFirstContact()
{
    var rung = new LadderGripMotion.Rung(new(-25, 0, 150), new(25, 0, 150), 2);
    var rail = new LadderGripMotion.Rung(new(30, 0, 0), new(30, 0, 160), 3, 5, true);
    Check(LadderGripMotion.AlignContactAlong(rung, new(4, 0, 150), new(0, 17, 149)) == new Vector3(0, 0, 150));
    Check(LadderGripMotion.AlignContactAlong(rail, new(30, 0, 120), new(24, 8, 90)) == new Vector3(30, 0, 108));
    Check(LadderGripMotion.AlignContactAlong(rail, new(30, 0, 155), new(24, 8, 180)) == new Vector3(30, 0, 160));
    Vector3 palm = new(24, 6, 120);
    Vector3 center = new(6, 1, -2);
    Vector3 normal = Vector3.UnitY;
    Vector3 fingers = Vector3.UnitX;
    var entry = Quaternion.Identity;
    var reverse = LadderGripMotion.RailWristRotation(entry, normal, fingers, -normal);
    Check(MathF.Abs(Quaternion.Dot(reverse, entry)) >= MathF.Cos(65f * MathF.PI / 360f) - .0001f);
    Check(Vector3.Dot(Vector3.Transform(fingers, reverse), fingers) > 0f);
    Check(LadderGripMotion.RailWristRotation(entry, normal, fingers, normal) == entry);

    foreach (float weight in new[] { 0f, .5f, 1f })
    {
        var orientation = Quaternion.Slerp(entry, reverse, weight);
        Vector3 wrist = LadderGripMotion.WristAtPalm(palm, center, orientation);
        Check(Vector3.DistanceSquared(wrist + Vector3.Transform(center, orientation), palm) < .000001f);
    }
}

static void CheckBottomMount()
{
    Check(LadderGripMotion.BottomMountOffset(new(12, 45, 90), 48, 1) == Vector3.Zero);
    Check(LadderGripMotion.BottomMountOffset(new(50, 72, 90), 48, 1) == new Vector3(0, -12, 0));
    Check(LadderGripMotion.BottomMountOffset(new(-50, -72, 90), 48, -1) == new Vector3(0, 12, 0));
    Check(LadderGripMotion.BottomMountBlend(1f, 0f, 0f) == 0f);
    Check(LadderGripMotion.BottomMountBlend(1f, 6f, 0f) == .5f);
    Check(LadderGripMotion.BottomMountBlend(1f, 4f, .5f) == .5f);
    Check(LadderGripMotion.BottomMountBlend(1f, 12f, .5f) == 1f);
}

static void CheckLateralTravel()
{
    var motion = new LadderGripMotion();
    Vector3 rungPoint = new(0, 0, 20);
    LadderGripMotion.Rung[] rungs = [new(new(-25, 0, 20), new(25, 0, 20), 4)];
    motion.BeginGrip(0, rungPoint, new(100, 100, 100), rungs[0]);
    var left = new LadderGripMotion.Hand(true, true, rungPoint, new(94, 90, 92));
    var right = new LadderGripMotion.Hand(true, false, rungPoint, new(222, 185, 222));
    LadderGripMotion.Frame Tick(LadderGripMotion.Hand l, LadderGripMotion.Hand r) =>
        motion.Update(l, r, rungs, Vector3.UnitZ, 1, 4, .02f, (_, _, _) => true, 0, Vector3.UnitX, Vector3.UnitY);
    var frame = Tick(left, right);
    Check(frame.Travel == 8 && frame.SideTravel == 6 && frame.DepthTravel == 10);
    Check(Tick(left, right).SideTravel == 0);
    right = right with { Squeezed = true };
    Check(Tick(left, right).SideTravel == 0);
    right = right with { TrackingPosition = new(226, 188, 220) };
    frame = Tick(left, right);
    Check(frame.Travel == 2 && frame.SideTravel == -4 && frame.DepthTravel == -3);
    Check(Tick(left, right with { Tracked = false }).SideTravel == 0);
    Check(Tick(left, right with { TrackingPosition = new(460, 500, 712) }).SideTravel == 0);
    Check(Tick(left, right with { Squeezed = false }).SideTravel == 0);
    Check(LadderGripMotion.SideStep(39, 6) == 3);
    Check(LadderGripMotion.SideStep(-39, -6) == -3);
    Check(LadderGripMotion.PlanarStep(50, -9, 46, 78) == -4);
    Check(LadderGripMotion.PlanarStep(72, 9, 46, 78) == 6);
    Check(LadderGripMotion.PlanarStep(80, -4, 46, 78) == -4);
    Check(LadderGripMotion.PlanarStep(80, 4, 46, 78) == 0);
    Check(LadderGripMotion.SideStep(0, -6) == -6);
}

static void CheckShoulderSupport()
{
    Check(LadderGripMotion.ShoulderSupport(new(39, 20, 8), 53) == Vector3.Zero);
    var reach = new Vector3(53, 40, 20);
    Vector3 support = LadderGripMotion.ShoulderSupport(reach, 53);
    Check(support.Z == 0 && MathF.Abs(support.Length() - 14f) < .001f);
    Check((reach - support).Length() < 60f);
    Check(Vector3.DistanceSquared(LadderGripMotion.ShoulderSupport(new(53, -40, 20), 53),
        new Vector3(support.X, -support.Y, 0)) < .00001f);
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
