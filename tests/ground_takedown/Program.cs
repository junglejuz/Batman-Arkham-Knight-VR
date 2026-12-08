using System;
using System.Numerics;
using AKVRRoomscale;

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException($"FAILED: {label}");
}

// 1. Authored BsAI_GroundTakedown_04 constants and combo-frame conversion
{
    Check(MathF.Abs(GroundTakedownMath.PlayerApproachDistanceUu - 41f) < 0.01f, "approach distance is 41 uu (0.41 Unity units)");
    Check(MathF.Abs(GroundTakedownMath.AuthoredCrouchHeightUnity - 1.20f) < 0.001f, "authored crouch height is 1.20m");
    Check(MathF.Abs(GroundTakedownMath.PlayerSyncYawOffsetDeg - 180f) < 0.01f, "authored sync yaw offset is 180 deg");
    Check(GroundTakedownMath.MultiPunchRequiredHits == 5, "5 follow-up grounded punches required");
    Check(GroundTakedownMath.MultiPunchClipNames.Length == 5, "5 ordered _04 reaction clips");
    Check(GroundTakedownMath.MultiPunchClipNames[4] == "AKVR_Shadow_BsAi_GT_070_Multi_LastHit", "5th hit uses LastHit clip");

    // Unity combo-frame conversion: (+right, +up, +enemyForward) -> Knight (-enemyForward, +right, +up) * 100
    Vector3 converted = GroundTakedownMath.ConvertUnityComboLocalToKnight(new Vector3(0.15f, -1.10f, -0.30f));
    Check(MathF.Abs(converted.X - 30f) < 0.01f, $"forward mapping={converted.X:F2}");
    Check(MathF.Abs(converted.Y - 15f) < 0.01f, $"right mapping={converted.Y:F2}");
    Check(MathF.Abs(converted.Z - (-110f)) < 0.01f, $"up mapping={converted.Z:F2}");

    Vector3 mirrored = GroundTakedownMath.ConvertUnityComboLocalToKnight(new Vector3(0.15f, -1.10f, -0.30f), mirrored: true);
    Check(MathF.Abs(mirrored.Y - (-15f)) < 0.01f, $"mirrored right mapping={mirrored.Y:F2}");
}

// 2. Independent player placement, target-bone sampling, and mirrored hammer widget offsets/rolls
{
    GroundTakedownMath.BuildComboFrame(
        enemyFloorPos: new Vector3(100f, 0f, 0f),
        playerPos: new Vector3(0f, 0f, 88f),
        syncYawOffsetDeg: 180f,
        out Vector3 playerFwd,
        out Vector3 playerRight,
        out float enemyYawDeg,
        out float playerYawDeg);

    Check(Vector3.Dot(playerFwd, Vector3.UnitX) > 0.999f, "player forward points toward enemy");
    Check(Vector3.Dot(playerRight, Vector3.UnitY) > 0.999f, "player right is +Y when facing +X");
    Check(MathF.Abs(playerYawDeg) < 0.1f, $"player yaw={playerYawDeg:F1}");
    Check(MathF.Abs(MathF.Abs(enemyYawDeg) - 180f) < 0.1f, $"enemy yaw 180 deg opposite ({enemyYawDeg:F1})");

    Vector3 goal = GroundTakedownMath.ComputeApproachGoal(new Vector3(100f, 0f, 0f), playerFwd, 41f, 88f);
    Check(MathF.Abs(goal.X - 59f) < 0.01f && MathF.Abs(goal.Z - 88f) < 0.01f, $"approach goal at 41uu standoff ({goal})");

    Vector3 head = new(162f, 0f, 46f);
    Vector3 leftHammer = GroundTakedownMath.ComputeHammerWidgetWorld(false, head, playerFwd, playerRight);
    Vector3 rightHammer = GroundTakedownMath.ComputeHammerWidgetWorld(true, head, playerFwd, playerRight);
    Check(leftHammer.Y < head.Y, $"left hammer cue placed to Batman's left ({leftHammer.Y:F1} < {head.Y:F1})");
    Check(rightHammer.Y > head.Y, $"right hammer cue placed to Batman's right ({rightHammer.Y:F1} > {head.Y:F1})");
    Check(rightHammer.Z > leftHammer.Z, "right hammer includes authored +0.08m widget Y offset");

    float leftTiltDeg = GroundTakedownMath.HammerRollToDownwardTiltRad(+170f) * (180f / MathF.PI);
    float rightTiltDeg = GroundTakedownMath.HammerRollToDownwardTiltRad(-170f) * (180f / MathF.PI);
    Check(MathF.Abs(leftTiltDeg - 10f) < 0.01f, $"left roll +170 -> +10 deg tilt ({leftTiltDeg:F2})");
    Check(MathF.Abs(rightTiltDeg - (-10f)) < 0.01f, $"right roll -170 -> -10 deg tilt ({rightTiltDeg:F2})");
}

// 3. GroundPunchTracker: 1 accepted strike per contact, forward+downward axis, hysteresis re-arm
{
    var tracker = new GroundTakedownMath.GroundPunchTracker();
    Vector3 axis = Vector3.Normalize(new Vector3(0.75f, 0f, -0.66f)); // punching forward and down toward floored head

    // Seed baseline
    Check(!tracker.Sample(true, true, new Vector3(0.10f, 0.15f, -0.05f), axis, 1000, 1.000, 1.35f, 0.11f, 160L, out _), "seed frame");

    // Slow drift (0.5 m/s) rejected
    Check(!tracker.Sample(true, true, new Vector3(0.10f, 0.15f, -0.05f) + axis * 0.05f, axis, 1100, 1.100, 1.35f, 0.11f, 160L, out _), "slow drift rejected");

    // Crisp punch along axis: +0.16m in 0.05s = 3.2 m/s -> accepted ONCE
    Vector3 p1 = new Vector3(0.10f, 0.15f, -0.05f) + axis * 0.21f;
    Check(tracker.Sample(true, true, p1, axis, 1150, 1.150, 1.35f, 0.11f, 160L, out float spd1), "crisp punch accepted");
    Check(spd1 >= 1.35f, $"punch speed reported ({spd1:F2})");

    // Continuing follow-through on next frames must NOT double-count even after cadence passes
    Check(!tracker.Sample(true, true, p1 + axis * 0.06f, axis, 1200, 1.200, 1.35f, 0.11f, 160L, out _), "follow-through does not double-count");
    Check(!tracker.Sample(true, true, p1 + axis * 0.09f, axis, 1290, 1.290, 1.35f, 0.11f, 160L, out _), "still extended at 140ms");
    Check(!tracker.Sample(true, true, p1 + axis * 0.12f, axis, 1380, 1.380, 1.35f, 0.11f, 160L, out _), "must retract before rearming");

    // Pull back >= 0.075m rearms
    Vector3 retracted = p1 - axis * 0.10f;
    Check(!tracker.Sample(true, true, retracted, axis, 1460, 1.460, 1.35f, 0.11f, 160L, out _), "pull-back rearms without firing");

    // Second punch after retract + cadence accepted
    Check(tracker.Sample(true, true, retracted + axis * 0.18f, axis, 1520, 1.520, 1.35f, 0.11f, 160L, out _), "second punch after retract accepted");

    // Open hand rejected
    tracker.Reset();
    tracker.Sample(true, false, Vector3.Zero, axis, 2000, 2.000, 1.35f, 0.11f, 160L, out _);
    Check(!tracker.Sample(true, false, axis * 0.20f, axis, 2050, 2.050, 1.35f, 0.11f, 160L, out _), "open hand rejected");
}

// 4. HammerPairTracker: simultaneous pair, staggered tunable window, expiry retry, single-KO guarantee
{
    var pair = new GroundTakedownMath.HammerPairTracker();
    ReadOnlySpan<bool> valid = [true, true];
    ReadOnlySpan<bool> fist = [true, true];

    // Simultaneous downward hammer slam resolves ONCE
    pair.Sample(valid, fist, [new(0.25f, -0.20f, 0.10f), new(0.25f, 0.20f, 0.10f)], 1000, 1.000, 1.35f, 0.12f, 380L, out _, out _);
    bool resolved = pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, -0.08f)], 1050, 1.050, 1.35f, 0.12f, 380L, out uint mask, out float spd);
    Check(resolved, "simultaneous dual hammer resolves");
    Check(mask == 3u, $"both hands latched (mask={mask})");
    Check(spd >= 1.35f, $"pair speed reported ({spd:F2})");

    // Subsequent hammer strokes NEVER resolve a second KO!
    Check(!pair.Sample(valid, fist, [new(0.25f, -0.20f, 0.15f), new(0.25f, 0.20f, 0.15f)], 1200, 1.200, 1.35f, 0.12f, 380L, out _, out _), "post-resolve raise");
    Check(!pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.15f), new(0.25f, 0.20f, -0.15f)], 1250, 1.250, 1.35f, 0.12f, 380L, out _, out _), "single-KO latch prevents duplicate resolve");

    // Staggered within tunable 380ms window resolves once
    pair.Reset();
    pair.Sample(valid, fist, [new(0.25f, -0.20f, 0.10f), new(0.25f, 0.20f, 0.10f)], 2000, 2.000, 1.35f, 0.12f, 380L, out _, out _);
    Check(!pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, 0.10f)], 2050, 2.050, 1.35f, 0.12f, 380L, out mask, out _), "left alone latches but does not finish");
    Check(mask == 1u && pair.LeftLatched && !pair.RightLatched, "left latched state");
    Check(!pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, 0.10f)], 2140, 2.140, 1.35f, 0.12f, 380L, out _, out _), "intermediate frame holds left latch");
    Check(!pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, 0.10f)], 2230, 2.230, 1.35f, 0.12f, 380L, out _, out _), "pre-slam right still at top");
    Check(pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, -0.08f)], 2280, 2.280, 1.35f, 0.12f, 380L, out mask, out _), "right within 230ms <= 380ms completes pair");
    Check(mask == 2u, "right newly latched mask");

    // Single-hand latch expires outside window (450ms > 380ms) and resets cleanly for retry
    pair.Reset();
    pair.Sample(valid, fist, [new(0.25f, -0.20f, 0.10f), new(0.25f, 0.20f, 0.10f)], 3000, 3.000, 1.35f, 0.12f, 380L, out _, out _);
    pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, 0.10f)], 3050, 3.050, 1.35f, 0.12f, 380L, out _, out _);
    Check(pair.LeftLatched, "left initially latched");
    for (long t = 3140; t <= 3450; t += 75)
        pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, 0.10f)], t, t / 1000.0, 1.35f, 0.12f, 380L, out _, out _);
    Check(!pair.Sample(valid, fist, [new(0.25f, -0.20f, -0.08f), new(0.25f, 0.20f, -0.08f)], 3500, 3.500, 1.35f, 0.12f, 380L, out _, out _), "expired left latch unlatches before late right");
    Check(!pair.LeftLatched && pair.RightLatched, "expired left cleared while late right freshly latched");
}

// 5. GroundedWindowTracker: knockdown -> floor eligible -> active lock -> release restores recovery
{
    var windows = new GroundTakedownMath.GroundedWindowTracker();
    nint enemy = 0x1234;
    windows.RecordKnockdown(enemy, 1000, 4.8f, "FlurryFinisher");
    Check(windows.ShouldHoldOnFloor(enemy, 1500, out float rem1) && rem1 > 4.0f, "held on floor right after knockdown");
    Check(windows.MarkFloorEligible(enemy, 1600, out long elapsed) && elapsed == 600, "floor_eligible fires once with accurate latency");
    Check(!windows.MarkFloorEligible(enemy, 1700, out _), "floor_eligible does not fire twice");

    // Lock keeps enemy down even past initial 4.8s stun window!
    windows.SetLocked(enemy, true, 5000);
    Check(windows.ShouldHoldOnFloor(enemy, 9000, out float lockedRem) && lockedRem >= 1.5f, "active lock holds enemy indefinitely during takedown");

    // Releasing lock (timeout/interruption) restores normal recovery cleanly!
    windows.SetLocked(enemy, false, 9500);
    Check(!windows.ShouldHoldOnFloor(enemy, 10200, out _), "after release and brief settle, normal recovery resumes");
}

// 6. Approach hop-to-crouch ballistic arc: smooth upward hop mid-leap -> smooth dip into kneeling crouch
{
    float start = GroundTakedownMath.ComputeApproachVerticalOffsetCm(0f, 66f);
    float apex = GroundTakedownMath.ComputeApproachVerticalOffsetCm(0.39f, 66f);
    float land = GroundTakedownMath.ComputeApproachVerticalOffsetCm(1.0f, 66f);
    float h0 = GroundTakedownMath.ComputeApproachHorizontalProgress(0f);
    float hMid = GroundTakedownMath.ComputeApproachHorizontalProgress(0.5f);
    float h1 = GroundTakedownMath.ComputeApproachHorizontalProgress(1f);
    Check(MathF.Abs(start) < 0.01f, "approach vertical offset starts at 0");
    Check(apex < -40f && apex > -48f, "approach peaks with smooth ~44cm upward hop");
    Check(land > 30f && land < 42f, "approach dips into kneeling crouch at contact");
    Check(MathF.Abs(h0) < 0.001f && hMid > 0.55f && hMid < 0.75f && MathF.Abs(h1 - 1f) < 0.001f, "horizontal ballistic progress eases smoothly 0..1");
}

Console.WriteLine("ground_takedown: all checks passed");
