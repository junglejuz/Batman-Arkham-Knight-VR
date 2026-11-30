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

// 1. Counter cue placement checks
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

// 2. Strike / Reach gesture & cooldown checks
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

// 3. Arkham Shadow PunchDirection & Rhythm Prompt matching checks
Check(CombatHandMotion.ClassifyPunch(new(.15f, 0f, 0f), Vector3.UnitX, 0) == PunchDirection.Straight, "Left straight punch");
Check(CombatHandMotion.ClassifyPunch(new(.15f, 0f, 0f), Vector3.UnitX, 1) == PunchDirection.Straight, "Right straight punch");
Check(CombatHandMotion.ClassifyPunch(new(.04f, .14f, 0f), Vector3.UnitX, 0) == PunchDirection.SwingLeft, "Left inward hook");
Check(CombatHandMotion.ClassifyPunch(new(.04f, -.14f, 0f), Vector3.UnitX, 1) == PunchDirection.SwingRight, "Right inward hook");
Check(CombatHandMotion.ClassifyPunch(new(.04f, 0f, .16f), Vector3.UnitX, 1) == PunchDirection.Uppercut, "Uppercut");
Check(CombatHandMotion.ClassifyPunch(new(.04f, 0f, -.16f), Vector3.UnitX, 1) == PunchDirection.HammerDown, "HammerDown");

Check(CombatHandMotion.MatchesPrompt(StrikePrompt.Straight, PunchDirection.Straight, 0), "Straight accepts left hand");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.Straight, PunchDirection.Straight, 1), "Straight accepts right hand");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.Flurry, PunchDirection.Straight, 0), "Flurry accepts left punch");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.Flurry, PunchDirection.SwingRight, 1), "Flurry accepts right hook");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.SwingLeft, PunchDirection.SwingLeft, 0), "SwingLeft requires left hand");
Check(!CombatHandMotion.MatchesPrompt(StrikePrompt.SwingLeft, PunchDirection.SwingRight, 1), "SwingLeft rejects right hand");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.SwingRight, PunchDirection.SwingRight, 1), "SwingRight requires right hand");
Check(!CombatHandMotion.MatchesPrompt(StrikePrompt.SwingRight, PunchDirection.Straight, 1), "SwingRight rejects straight punch");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.Uppercut, PunchDirection.Uppercut, 0), "Uppercut accepts either hand");
Check(CombatHandMotion.MatchesPrompt(StrikePrompt.HammerDown, PunchDirection.HammerDown, 1), "HammerDown accepts either hand");
Console.WriteLine("Passed Arkham Shadow punch classification and prompt matching checks");

// 4. Gaze lock-on ("red cast" -> Punch-To Reticle) & Rhythm sequence checks
float centerScore = FreeflowContact.ScoreGazeTarget(Vector3.Zero, Vector3.UnitX, new(400, 0, 0));
float offCenterScore = FreeflowContact.ScoreGazeTarget(Vector3.Zero, Vector3.UnitX, new(400, 120, 0));
float outOfConeScore = FreeflowContact.ScoreGazeTarget(Vector3.Zero, Vector3.UnitX, new(100, 200, 0));
float outOfRangeScore = FreeflowContact.ScoreGazeTarget(Vector3.Zero, Vector3.UnitX, new(900, 0, 0));
Check(float.IsFinite(centerScore) && centerScore < offCenterScore, "Center gaze enemy preferred");
Check(float.IsPositiveInfinity(outOfConeScore), "Outside gaze cone rejected");
Check(float.IsPositiveInfinity(outOfRangeScore), "Outside leap range rejected");

// Pattern 0: Hook -> Chest -> Hook -> HammerDown
Check(FreeflowContact.NextComboStep(1, 0, false, 0).Prompt == StrikePrompt.SwingLeft, "Pattern 0 step 1 left hook");
Check(FreeflowContact.NextComboStep(2, 0, false, 0).Prompt == StrikePrompt.Straight, "Pattern 0 step 2 chest circle");
Check(FreeflowContact.NextComboStep(3, 1, false, 0).Prompt == StrikePrompt.SwingRight, "Pattern 0 step 3 right hook");
Check(FreeflowContact.NextComboStep(4, 1, false, 0).Prompt == StrikePrompt.HammerDown, "Pattern 0 step 4 hammer down");
// Pattern 2: 3-Hit Rapid Flurry (3 -> 2 -> 1 -> HammerDown)
Check(FreeflowContact.NextComboStep(1, 0, false, 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 3 }, "Pattern 2 flurry 3");
Check(FreeflowContact.NextComboStep(2, 1, false, 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 2 }, "Pattern 2 flurry 2");
Check(FreeflowContact.NextComboStep(3, 0, false, 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 1 }, "Pattern 2 flurry 1");
// Pattern 3: Multi-Zone Sequential Chain with preview ring
Check(FreeflowContact.NextComboStep(1, 0, false, 3) is { Zone: StrikeZone.LeftChest, HasPreviewNext: true, NextZone: StrikeZone.Head }, "Pattern 3 preview ring");
// Cape Stun Beatdown: 5 -> 4 -> 3 -> 2 -> 1
Check(FreeflowContact.NextComboStep(1, 0, true) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 5 }, "Stun beatdown starts at 5");
Check(FreeflowContact.NextComboStep(5, 0, true) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 1 }, "Stun beatdown ends at 1");
Check(FreeflowContact.PromptScale(0) < FreeflowContact.PromptScale(150), "Prompt pops in over 150ms");
Console.WriteLine("Passed gaze lock-on and Arkham Shadow rhythm sequence checks");
