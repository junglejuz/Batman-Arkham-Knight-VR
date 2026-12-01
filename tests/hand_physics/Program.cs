using System;
using System.Collections.Generic;
using System.Numerics;
using AKVRRoomscale;

static void Expect(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
}

// 1. Capsule-vs-capsule separation normal & depth.
{
    var a = new HandPhysicsGeometry.Capsule(new Vector3(0, 0, 0), new Vector3(0, 0, 10), 2f);
    var b = new HandPhysicsGeometry.Capsule(new Vector3(3, 0, 0), new Vector3(3, 0, 10), 2f);
    var c = HandPhysicsGeometry.CapsuleVsCapsule(a, b);
    Expect(c.Hit, "Overlapping capsules must report a hit");
    Expect(MathF.Abs(c.Depth - 1f) < 0.01f, $"Expected depth 1.0, got {c.Depth}");
    Expect(c.PushOutNormal.X < -0.99f, $"Expected push-out along -X, got {c.PushOutNormal}");
}

// 2. Sphere-vs-plane bounded patch (inside vs outside patch extent).
{
    var plane = new HandPhysicsGeometry.SurfacePlane(Vector3.Zero, Vector3.UnitZ, 20f, 1000);
    var hit = HandPhysicsGeometry.SphereVsPlane(new Vector3(5, 0, 1.5f), 3f, plane);
    Expect(hit.Hit && MathF.Abs(hit.Depth - 1.5f) < 0.01f, "Sphere inside plane patch must penetrate by 1.5 cm");
    var miss = HandPhysicsGeometry.SphereVsPlane(new Vector3(40, 0, 1.5f), 3f, plane);
    Expect(!miss.Hit, "Sphere far outside bounded patch extent must not hit");
}

// 3. Critically damped spring respects max angular speed and converges without overshoot.
{
    float v = 0f, vel = 0f;
    for (int i = 0; i < 60; ++i)
    {
        float prev = v;
        HandPhysicsGeometry.DampedStep(ref v, ref vel, 1.0f, 1f / 0.035f, 0.011f, 6.0f);
        Expect(v - prev <= 6.0f * 0.011f + 1e-4f, "Step exceeded max speed");
        Expect(v <= 1.005f, $"Critically damped spring overshot target: {v}");
    }
    Expect(MathF.Abs(v - 1.0f) < 0.02f, $"Spring failed to converge: {v}");
}

// Helper to build a straight-ish relaxed hand pointing along +X, palm facing -Z.
static FingerSurfaceSolver.HandInput MakeTestHand(Vector3 wristPos, float initialCurlRad, bool touching)
{
    static FingerSurfaceSolver.FingerChainInput MakeFinger(float yOff, float curl, bool isThumb)
    {
        Vector3 axis = Vector3.UnitY; // +angle around +Y rotates +X toward -Z (palm face).
        return new FingerSurfaceSolver.FingerChainInput
        {
            BasePos = new Vector3(isThumb ? 3.5f : 7.5f, yOff, 0f),
            BaseRot = Quaternion.Identity,
            Seg0 = new Vector3(3.5f, 0f, 0f),
            Seg1 = new Vector3(2.4f, 0f, 0f),
            Seg2 = new Vector3(1.8f, 0f, 0f),
            Q0 = Quaternion.CreateFromAxisAngle(axis, curl),
            Q1 = Quaternion.CreateFromAxisAngle(axis, curl),
            Q2 = Quaternion.CreateFromAxisAngle(axis, curl),
            Axis0 = axis, Axis1 = axis, Axis2 = axis,
            Flex0 = curl, Flex1 = curl, Flex2 = curl,
            Moves0 = !isThumb, Moves1 = true, Moves2 = true,
        };
    }

    return new FingerSurfaceSolver.HandInput
    {
        WristPos = wristPos,
        WristRot = Quaternion.Identity,
        PalmFacingWorld = -Vector3.UnitZ,
        PalmForwardWorld = Vector3.UnitX,
        Scale = 1f,
        Touching = touching,
        Gripping = false,
        HoldingEdge = false,
        F0 = MakeFinger(4.0f, initialCurlRad * 0.5f, true),
        F1 = MakeFinger(2.5f, initialCurlRad, false),
        F2 = MakeFinger(0.5f, initialCurlRad, false),
        F3 = MakeFinger(-1.5f, initialCurlRad, false),
        F4 = MakeFinger(-3.5f, initialCurlRad, false),
    };
}

// 4. FingerSurfaceSolver: free air produces zero bends and emits 14 finger capsules.
{
    var solver = new FingerSurfaceSolver();
    var hand = MakeTestHand(new Vector3(0, 0, 50), 0.35f, false);
    var emptyPlanes = new List<HandPhysicsGeometry.SurfacePlane>();
    var emptyCaps = new List<HandPhysicsGeometry.Capsule>();
    Span<float> bends = stackalloc float[15];
    Span<HandPhysicsGeometry.Capsule> caps = stackalloc HandPhysicsGeometry.Capsule[14];
    bool bent = solver.SolveHand(0, in hand, emptyPlanes, emptyCaps, emptyCaps, emptyCaps, 1000, bends, caps, out int capCount);
    Expect(!bent, "Free air should produce no contact bends");
    Expect(capCount == 14, $"Expected 14 finger capsules, got {capCount}");
}

// 5. FingerSurfaceSolver: curled hand pressed palm-down onto a flat table opens/flattens onto the surface.
{
    var solver = new FingerSurfaceSolver();
    var planes = new List<HandPhysicsGeometry.SurfacePlane>
    {
        new(new Vector3(8, 0, 0), Vector3.UnitZ, 30f, 5000)
    };
    var emptyCaps = new List<HandPhysicsGeometry.Capsule>();
    Span<float> bends = stackalloc float[15];
    Span<HandPhysicsGeometry.Capsule> caps = stackalloc HandPhysicsGeometry.Capsule[14];
    var hand = MakeTestHand(new Vector3(0, 0, 2.2f), 0.65f, true);
    for (int step = 0; step < 25; ++step)
        solver.SolveHand(0, in hand, planes, emptyCaps, emptyCaps, emptyCaps, 1000 + step * 11, bends, caps, out _);

    // Middle finger (index 2 -> joints 6,7,8) must straighten (negative counter-bend against 0.65 rad curl).
    Expect(bends[6] < -0.2f || bends[7] < -0.2f, $"Expected fingers to flatten onto flat table, got bends {bends[6]:F2}/{bends[7]:F2}/{bends[8]:F2}");
    // Verify thumb CMC stays untouched and all 14 movable joints respect anatomical ROM.
    Expect(MathF.Abs(bends[0]) < 1e-4f, $"Thumb CMC must not be turned, got {bends[0]:F3}");
    for (int f = 0; f < 5; ++f)
    for (int j = 0; j < 3; ++j)
    {
        if (f == 0 && j == 0) continue;
        float totalFlex = (f == 0 ? 0.325f : 0.65f) + bends[f * 3 + j];
        Expect(totalFlex >= FingerSurfaceSolver.LoRad[f, j] - 0.05f && totalFlex <= FingerSurfaceSolver.HiRad[f, j] + 0.05f,
            $"Finger {f} joint {j} exceeded anatomical ROM: {totalFlex:F2}");
    }
}

// 6. FingerSurfaceSolver: hand-to-hand collision via emitted finger/palm capsules.
{
    var solver = new FingerSurfaceSolver();
    var emptyPlanes = new List<HandPhysicsGeometry.SurfacePlane>();
    var emptyCaps = new List<HandPhysicsGeometry.Capsule>();
    var otherHand = new List<HandPhysicsGeometry.Capsule>
    {
        // Opposite hand palm positioned right under our fingers.
        new(new Vector3(8, -5, -1.5f), new Vector3(8, 5, -1.5f), 3.5f, HandPhysicsGeometry.RightHandOwnerId, 1)
    };
    Span<float> bends = stackalloc float[15];
    Span<HandPhysicsGeometry.Capsule> caps = stackalloc HandPhysicsGeometry.Capsule[14];
    var hand = MakeTestHand(new Vector3(0, 0, 3.0f), 0.70f, true);
    bool bent = false;
    for (int step = 0; step < 20; ++step)
        bent = solver.SolveHand(0, in hand, emptyPlanes, emptyCaps, emptyCaps, otherHand, 2000 + step * 11, bends, caps, out _);
    Expect(bent, "Fingers touching opposite hand capsule must adapt");
}

// A short surface patch clips a segment even when both endpoints lie outside it.
{
    var patch = new HandPhysicsGeometry.SurfacePlane(Vector3.Zero, Vector3.UnitZ, 0.5f, 0);
    var crossing = new HandPhysicsGeometry.Capsule(new(-3f, 0f, 0.2f), new(3f, 0f, 0.2f), 0.5f);
    var offset = crossing with { A = crossing.A + 2f * Vector3.UnitY, B = crossing.B + 2f * Vector3.UnitY };
    Expect(HandPhysicsGeometry.CapsuleVsPlane(crossing, patch).Hit, "A segment can meet a patch between its endpoints");
    Expect(!HandPhysicsGeometry.CapsuleVsPlane(offset, patch).Hit, "A finite patch must leave adjacent space free");
}

// An index pad yields at its distal joint first, with the same response for a mirrored hand.
{
    var solver = new FingerSurfaceSolver();
    var emptyCaps = Array.Empty<HandPhysicsGeometry.Capsule>();
    Span<float> bends = stackalloc float[15];
    Span<HandPhysicsGeometry.Capsule> caps = stackalloc HandPhysicsGeometry.Capsule[14];
    float firstBend = 0f;
    for (int side = 0; side < 2; ++side)
    {
        float mirror = side == 0 ? 1f : -1f;
        var hand = MakeTestHand(new Vector3(0f, 0f, 1.25f), 0f, false);
        hand.F0.BasePos.Y *= mirror;
        hand.F1.BasePos.Y *= mirror;
        hand.F2.BasePos.Y *= mirror;
        hand.F3.BasePos.Y *= mirror;
        hand.F4.BasePos.Y *= mirror;
        HandPhysicsGeometry.SurfacePlane[] patches =
        [
            new(new Vector3(15.32f, 2.5f * mirror, 0.80f), Vector3.UnitZ, 0.2f, 0)
        ];
        solver.SolveHand(side, in hand, patches, emptyCaps, emptyCaps, emptyCaps, 1000, bends, caps, out _);
        Expect(bends[5] < -0.05f && bends[3] == 0f && bends[4] == 0f, $"Index pad contact should yield at the distal hinge alone, got {bends[3]:F3}/{bends[4]:F3}/{bends[5]:F3}");
        for (int joint = 0; joint < bends.Length; ++joint)
            if (joint != 5) Expect(bends[joint] == 0f, $"Untouched joint {joint} should keep its gesture");
        Expect(HandPhysicsGeometry.CapsuleVsPlane(caps[4], patches[0]).Depth < 0.18f, "Index pad should clear the hard surface");
        if (side == 0) firstBend = bends[5];
        else Expect(MathF.Abs(bends[5] - firstBend) < 1e-4f, "Mirrored fingers should yield equally");
    }
}

// A table supports most fingers while the little finger overhangs the end of a rail or ledge.
{
    var solver = new FingerSurfaceSolver();
    var emptyCaps = Array.Empty<HandPhysicsGeometry.Capsule>();
    var hand = MakeTestHand(new Vector3(0f, 0f, 2f), 0f, true);
    HandPhysicsGeometry.SurfacePlane[] ledge =
    [
        new(new Vector3(4.5f, 0f, 0f), Vector3.UnitZ, 2.5f, 0),
        new(new Vector3(14.8f, 1.7f, 0f), Vector3.UnitZ, 2.7f, 0),
        new(new Vector3(12f, -1.5f, -1f), -Vector3.UnitY, 2.2f, 0)
    ];
    Span<float> bends = stackalloc float[15];
    Span<HandPhysicsGeometry.Capsule> caps = stackalloc HandPhysicsGeometry.Capsule[14];
    Span<HandPhysicsGeometry.Capsule> passiveCaps = stackalloc HandPhysicsGeometry.Capsule[14];
    for (int step = 0; step < 30; ++step)
        solver.SolveHand(0, in hand, ledge, emptyCaps, emptyCaps, emptyCaps, 1000 + step * 11, bends, caps, out _);

    float drape = bends[13];
    Expect(drape > 0.15f && bends[4] == 0f && bends[7] == 0f, "Only the overhang should drape over the ledge");
    Expect(MathF.Abs(caps[13].B.Z - hand.WristPos.Z) < 0.001f, "The overhang should have an undraped collision capsule");
    caps.CopyTo(passiveCaps);

    hand.Gripping = true;
    for (int step = 0; step < 30; ++step)
        solver.SolveHand(0, in hand, ledge, emptyCaps, emptyCaps, emptyCaps, 1330 + step * 11, bends, caps, out _);
    Expect(bends[13] > drape + 0.1f, "Grip should deepen the drape where clearance permits");
    for (int i = 0; i < caps.Length; ++i)
        Expect(caps[i] == passiveCaps[i], $"Visual grip wrap should leave collision capsule {i} unchanged");

    var emptyPlanes = Array.Empty<HandPhysicsGeometry.SurfacePlane>();
    hand.Gripping = false;
    solver.SolveHand(0, in hand, emptyPlanes, emptyCaps, emptyCaps, emptyCaps, 1660, bends, caps, out _);
    Expect(bends[13] > 0.1f, "Lifting off should ease out of a drape");
    for (int step = 1; step <= 60; ++step)
        solver.SolveHand(0, in hand, emptyPlanes, emptyCaps, emptyCaps, emptyCaps, 1660 + step * 11, bends, caps, out _);
    Expect(MathF.Abs(bends[13]) < 0.005f, "Fingers should recover the base gesture after release");

    solver.Reset(0);
    solver.SolveHand(0, in hand, emptyPlanes, emptyCaps, emptyCaps, emptyCaps, 2400, bends, caps, out _);
    Expect(bends[13] == 0f, "Contact reset should clear render bend and velocity");
}

Console.WriteLine("hand_physics tests passed (9/9)");
