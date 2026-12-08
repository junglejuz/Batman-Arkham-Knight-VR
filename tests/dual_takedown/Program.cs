using System;
using System.Numerics;
using AKVRRoomscale;

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException($"FAILED: {label}");
}

// 1. Open-hand trigger/grip gating
{
    ReadOnlySpan<bool> valid = [true, true];
    Check(DualTakedownMath.AreBothHandsOpen(valid, [0f, 0f], [0f, 0f]), "open hands accepted");
    Check(DualTakedownMath.AreBothHandsOpen(valid, [0.24f, 0.24f], [0.24f, 0.24f]), "just below threshold accepted");
    Check(!DualTakedownMath.AreBothHandsOpen(valid, [0.30f, 0f], [0f, 0f]), "left grip blocks open-hand grab");
    Check(!DualTakedownMath.AreBothHandsOpen(valid, [0f, 0.30f], [0f, 0f]), "right grip blocks open-hand grab");
    Check(!DualTakedownMath.AreBothHandsOpen(valid, [0f, 0f], [0.30f, 0f]), "left trigger blocks open-hand grab");
    Check(!DualTakedownMath.AreBothHandsOpen(valid, [0f, 0f], [0f, 0.30f]), "right trigger blocks open-hand grab");
    Check(!DualTakedownMath.AreBothHandsOpen([true, false], [0f, 0f], [0f, 0f]), "missing hand rejected");
}

// 2. Shadow TakedownConfig reach limit interpolation (0.35m horizontal, 0.10m straight down)
{
    float horiz = DualTakedownMath.ComputeReachLimitMeters(Vector3.UnitX);
    float down = DualTakedownMath.ComputeReachLimitMeters(-Vector3.UnitZ);
    float diag = DualTakedownMath.ComputeReachLimitMeters(Vector3.Normalize(new Vector3(1f, 0f, -1f)));
    Check(MathF.Abs(horiz - 0.35f) < 0.001f, $"horizontal reach limit={horiz:F3}");
    Check(MathF.Abs(down - 0.10f) < 0.001f, $"downward reach limit={down:F3}");
    Check(MathF.Abs(diag - 0.225f) < 0.002f, $"45-deg down reach limit={diag:F3}");
}

// 3. Two-hand open reach detector (Shadow TakedownGestureCheck parity)
{
    var reach = new DualTakedownMath.ReachTracker();
    Vector3 eye = new(0f, 0f, 170f);
    Vector3 target = new(300f, 0f, 155f); // horizontally ahead at anchor height (170 - 15 = 155)
    Vector3 gaze = Vector3.UnitX;
    ReadOnlySpan<bool> valid = [true, true];
    ReadOnlySpan<float> open = [0.05f, 0.05f];

    // Baseline frame
    Check(!reach.Sample(eye, target, gaze, valid,
        [new(0.20f, -0.20f, -0.15f), new(0.20f, 0.20f, -0.15f)],
        [new(20f, -20f, 155f), new(20f, 20f, 155f)], open, open, 1000, 1.000), "first frame seeds prev");

    // Fast reach forward (+0.20m in 0.05s = 4.0 m/s >= 0.60 m/s), reaching to X=0.40m >= 0.35m
    Check(reach.Sample(eye, target, gaze, valid,
        [new(0.40f, -0.20f, -0.15f), new(0.40f, 0.20f, -0.15f)],
        [new(40f, -20f, 155f), new(40f, 20f, 155f)], open, open, 1050, 1.050), "both open hands reaching forward triggers");

    // Holding trigger rejects reach even with identical velocity and extension
    reach.Reset();
    reach.Sample(eye, target, gaze, valid,
        [new(0.20f, -0.20f, -0.15f), new(0.20f, 0.20f, -0.15f)],
        [new(20f, -20f, 155f), new(20f, 20f, 155f)], open, [0.8f, 0f], 2000, 2.000);
    Check(!reach.Sample(eye, target, gaze, valid,
        [new(0.40f, -0.20f, -0.15f), new(0.40f, 0.20f, -0.15f)],
        [new(40f, -20f, 155f), new(40f, 20f, 155f)], open, [0.8f, 0f], 2050, 2.050), "trigger held rejects reach");

    // Reaching sideways (90 deg > 72 deg) rejects
    reach.Reset();
    reach.Sample(eye, target, gaze, valid,
        [new(0.40f, -0.10f, -0.15f), new(0.40f, 0.10f, -0.15f)],
        [new(40f, -10f, 155f), new(40f, 10f, 155f)], open, open, 3000, 3.000);
    Check(!reach.Sample(eye, target, gaze, valid,
        [new(0.40f, -0.30f, -0.15f), new(0.40f, 0.30f, -0.15f)],
        [new(40f, -30f, 155f), new(40f, 30f, 155f)], open, open, 3050, 3.050), "sideways swing rejected by 72 deg cone");

    // Only one hand reaching rejects
    reach.Reset();
    reach.Sample(eye, target, gaze, valid,
        [new(0.20f, -0.20f, -0.15f), new(0.20f, 0.20f, -0.15f)],
        [new(20f, -20f, 155f), new(20f, 20f, 155f)], open, open, 4000, 4.000);
    Check(!reach.Sample(eye, target, gaze, valid,
        [new(0.40f, -0.20f, -0.15f), new(0.20f, 0.20f, -0.15f)],
        [new(40f, -20f, 155f), new(20f, 20f, 155f)], open, open, 4050, 4.050), "single-hand reach rejected");
}

// 4. Synchronized two-hand upward lift trigger
{
    var lift = new DualTakedownMath.LiftTracker();
    ReadOnlySpan<bool> valid = [true, true];
    lift.Begin(1000, 1.000);

    // During 220ms grace window, even large upward motion must NOT trigger
    Check(!lift.Sample(valid, [new(0.35f, -0.20f, -0.10f), new(0.35f, 0.20f, -0.10f)], 1100, 1.100), "grace window ignores initial pose");
    Check(!lift.Sample(valid, [new(0.35f, -0.20f, 0.25f), new(0.35f, 0.20f, 0.25f)], 1180, 1.180), "grace window suppresses premature lift");

    // After grace window, establish resting baseline then lift only left hand -> rejected
    lift.Begin(2000, 2.000);
    lift.Sample(valid, [new(0.35f, -0.20f, -0.10f), new(0.35f, 0.20f, -0.10f)], 2200, 2.200);
    for (int step = 1; step <= 6; ++step)
    {
        long tMs = 2200 + step * 30;
        double tSec = tMs / 1000.0;
        Check(!lift.Sample(valid, [new(0.35f, -0.20f, -0.10f + step * 0.04f), new(0.35f, 0.20f, -0.10f)], tMs, tSec),
            "single-hand lift rejected");
    }

    // Both hands lifting smoothly upward (+0.24m over 240ms = 1.0 m/s) -> triggers!
    lift.Begin(3000, 3.000);
    lift.Sample(valid, [new(0.35f, -0.20f, -0.10f), new(0.35f, 0.20f, -0.10f)], 3210, 3.210);
    bool fired = false;
    for (int step = 1; step <= 8 && !fired; ++step)
    {
        long tMs = 3210 + step * 30;
        double tSec = tMs / 1000.0;
        float z = -0.10f + step * 0.035f;
        fired = lift.Sample(valid, [new(0.35f, -0.20f, z), new(0.35f, 0.20f, z)], tMs, tSec);
    }
    Check(fired, "synchronized both-hands upward lift triggers");
    Check(lift.Progress >= 0.99f, $"lift progress reaches 1.0 ({lift.Progress:F2})");
}

// 5. Left-stick hold-backward-to-break tracker
{
    var stick = new DualTakedownMath.StickBreakTracker();
    for (int i = 0; i < 10; ++i)
        Check(!stick.Update(new Vector2(0f, 0.9f), 50), "holding forward does not break hold");
    for (int i = 0; i < 10; ++i)
        Check(!stick.Update(new Vector2(0.9f, 0f), 50), "holding sideways does not break hold");
    Check(!stick.Update(new Vector2(0f, -0.8f), 100), "brief backward flick does not break");
    Check(!stick.Update(new Vector2(0f, -0.1f), 50), "returning to neutral resets timer");
    Check(stick.Progress == 0f, "progress cleared on neutral");
    bool broke = false;
    for (int i = 0; i < 8 && !broke; ++i)
        broke = stick.Update(new Vector2(0f, -0.9f), 50);
    Check(broke, "continuous backward stick hold >= 350ms breaks grab");
}

// 6. Independent left/right shoulder palm frame symmetry (stays rigidly anchored on shoulders)
{
    Vector3 towardPlayer = -Vector3.UnitX; // enemy at +X facing Batman at origin
    Vector3 playerRight = Vector3.UnitY;
    DualTakedownMath.ComputeShoulderPalmFrame(0, new Vector3(100f, -18f, 140f), towardPlayer, playerRight,
        new Vector3(7.5f, 3.5f, 5.5f), out var palmL, out var normL, out var fwdL);
    DualTakedownMath.ComputeShoulderPalmFrame(1, new Vector3(100f, 18f, 140f), towardPlayer, playerRight,
        new Vector3(7.5f, 3.5f, 5.5f), out var palmR, out var normR, out var fwdR);

    Check(palmL.Y < -18f && palmR.Y > 18f, "left/right palms sit cleanly on outer front shoulder surfaces");
    Check(MathF.Abs(palmR.Z - palmL.Z) < 0.001f && MathF.Abs(palmL.Z - 145.5f) < 0.001f, "palms stay anchored at shoulder height without lifting");
    Check(MathF.Abs(Vector3.Dot(normL, fwdL)) < 0.001f && MathF.Abs(Vector3.Dot(normR, fwdR)) < 0.001f,
        "palm normal and finger forward are orthonormal");
    Check(normL.X > 0f && normR.X > 0f, "palms face into the enemy's shoulders");
    Check(fwdL.Z > 0f && fwdR.Z > 0f, "fingers drape upward over the shoulder crest");
}

Console.WriteLine("Passed all DualTakedownMath checks (open-hand gate, Shadow reach, upward lift, stick break, shoulder frames).");
