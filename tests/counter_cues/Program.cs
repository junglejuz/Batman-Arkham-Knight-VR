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

// Pattern 0: Chest -> Head -> Right Hook -> HammerDown
Check(FreeflowContact.NextComboStep(1, 0, false, 0) is { Prompt: StrikePrompt.Straight, RequireZoneHand: false }, "Pattern 0 step 1 single circle (either hand)");
Check(FreeflowContact.NextComboStep(2, 0, false, 0) is { Prompt: StrikePrompt.Straight, Zone: StrikeZone.Head, RequireZoneHand: false }, "Pattern 0 step 2 head circle (either hand)");
Check(FreeflowContact.NextComboStep(3, 1, false, 0).Prompt == StrikePrompt.SwingRight, "Pattern 0 step 3 right hook");
Check(FreeflowContact.NextComboStep(4, 1, false, 0).Prompt == StrikePrompt.HammerDown, "Pattern 0 step 4 hammer down");
// Pattern 1: Head Circle -> Left Hook >> -> Chest -> Uppercut
Check(FreeflowContact.NextComboStep(1, 0, false, 1) is { Prompt: StrikePrompt.Straight, Zone: StrikeZone.Head, RequireZoneHand: false }, "Pattern 1 step 1 head circle");
Check(FreeflowContact.NextComboStep(2, 0, false, 1).Prompt == StrikePrompt.SwingLeft, "Pattern 1 step 2 left hook");
// Pattern 2: Chest -> Left Hook >> -> Right Hook << -> Uppercut (numbered Beatdown is exclusive to Cape-Stunned enemies!)
Check(FreeflowContact.NextComboStep(1, 0, false, 2).Prompt == StrikePrompt.Straight, "Pattern 2 step 1 chest");
Check(FreeflowContact.NextComboStep(2, 1, false, 2).Prompt == StrikePrompt.SwingLeft, "Pattern 2 step 2 left hook");
Check(FreeflowContact.NextComboStep(3, 0, false, 2).Prompt == StrikePrompt.SwingRight, "Pattern 2 step 3 right hook");
// Cape Stun Beatdown: exclusive 5 -> 4 -> 3 -> 2 -> 1 countdown + 0.10s hit-pulse bounce
Check(FreeflowContact.BeatdownHitPulse(50) > 1.15f, "Beatdown 0.10s hit-pulse bounces outward");
// Pattern 3: Multi-Zone Sequential Chain with dual preview rings
Check(FreeflowContact.NextComboStep(1, 0, false, 3) is { Zone: StrikeZone.LeftChest, HasPreviewNext: true, NextZone: StrikeZone.RightChest, HasPreviewSecond: true, SecondZone: StrikeZone.Head }, "Pattern 3 dual preview ring");
// Cape Stun Beatdown: 5 -> 4 -> 3 -> 2 -> 1
Check(FreeflowContact.NextComboStep(1, 0, true) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 5 }, "Stun beatdown starts at 5");
Check(FreeflowContact.NextComboStep(5, 0, true) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 1 }, "Stun beatdown ends at 1");
Check(FreeflowContact.PromptScale(0) < FreeflowContact.PromptScale(150), "Prompt pops in over 150ms");

// 5. 1-to-1 Arkham Shadow RE Handoff checks (placement.md & gesture-spec.md)
var proj = FreeflowContact.ProjectWidgetToReach(Vector3.Zero, new(200f, 0f, 0f));
Check(MathF.Abs(proj.X - 76f) < 0.01f, "Widget capped at 0.76m from HMD eye");
var projClose = FreeflowContact.ProjectWidgetToReach(Vector3.Zero, new(60f, 0f, 0f));
Check(MathF.Abs(projClose.X - 50f) < 0.01f, "Widget pulled 0.10m toward head when closer than 0.86m");

Check(CombatHandMotion.MatchesShadowCounter(new(0.05f, -0.45f, -0.10f), 0.25f, Vector3.UnitX, new(-20f, -180f, 0f), isOnscreen: false), "Offscreen left reach <= -0.41m");
Check(!CombatHandMotion.MatchesShadowCounter(new(0.05f, 0.45f, -0.10f), 0.25f, Vector3.UnitX, new(-20f, -180f, 0f), isOnscreen: false), "Wrong side offscreen rejected");
Check(!CombatHandMotion.MatchesShadowCounter(new(0.05f, -0.45f, -0.50f), 0.25f, Vector3.UnitX, new(-20f, -180f, 0f), isOnscreen: false), "Below -0.45m rejected");
Check(CombatHandMotion.MatchesShadowCounter(new(0.35f, 0f, -0.10f), 0.24f, Vector3.UnitX, new(150f, 0f, 0f), isOnscreen: true), "Onscreen forward >= 0.30m");
Check(CombatHandMotion.PassesLocationCheck(Vector3.Zero, new(76f, 0f, 0f), new(70f, 10f, 0f), StrikePrompt.Straight), "Straight punch within 0.25m lateral error");
Check(!CombatHandMotion.PassesLocationCheck(Vector3.Zero, new(76f, 0f, 0f), new(70f, 40f, 0f), StrikePrompt.Straight), "Wide straight miss > 0.25m rejected");
for (int prev = 0; prev < 6; ++prev)
    Check(FreeflowContact.PickNextPattern(prev, 6) != prev, "Combo pattern never repeats previous index");

// 6. Wind-up-proof directional arrow swing checks (wind-up right must NOT trigger <<, swing left MUST trigger <<!)
{
    CombatHandMotion hookHand = default;
    // Wind-up RIGHT (+Y in UE3 when facing +X) with clenched fist
    hookHand.Sample(10, 1, new(0.30f, 0.00f, 0f), 0.95f, 0.8f, swing: true);
    hookHand.Sample(40, 1, new(0.30f, 0.06f, 0f), 0.95f, 0.8f, swing: true);
    hookHand.Sample(70, 1, new(0.30f, 0.14f, 0f), 0.95f, 0.8f, swing: true);
    Check(!hookHand.TryMatchDirectionalArrow(70, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _), "Rightward wind-up must NOT trigger << (SwingRight)");
    // Now reverse and swing LEFT (-Y) across the enemy's face
    hookHand.Sample(100, 1, new(0.31f, 0.08f, 0f), 0.95f, 0.8f, swing: true);
    hookHand.Sample(130, 1, new(0.32f, 0.00f, 0f), 0.95f, 0.8f, swing: true);
    Check(hookHand.TryMatchDirectionalArrow(130, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _), "Leftward swing MUST trigger << (SwingRight) immediately after wind-up");
}
Console.WriteLine("Passed gaze lock-on and Arkham Shadow RE 1-to-1 checks");
