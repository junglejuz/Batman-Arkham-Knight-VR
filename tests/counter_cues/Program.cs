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

// Pattern 0: Chest -> Diagonal Up-Left (↖) -> Diagonal Down-Right (↘) -> HammerDown
Check(FreeflowContact.NextComboStep(1, 0, false, 0) is { Prompt: StrikePrompt.Straight, RequireZoneHand: false }, "Pattern 0 step 1 single circle (either hand)");
Check(FreeflowContact.NextComboStep(2, 0, false, 0).Prompt == StrikePrompt.DiagUpLeft, "Pattern 0 step 2 diagonal up-left");
Check(FreeflowContact.NextComboStep(3, 1, false, 0).Prompt == StrikePrompt.DiagDownRight, "Pattern 0 step 3 diagonal down-right");
Check(FreeflowContact.NextComboStep(4, 1, false, 0).Prompt == StrikePrompt.HammerDown, "Pattern 0 step 4 hammer down");
// Pattern 1: Head Circle -> Diagonal Up-Right (↗) -> Right Hook << -> Uppercut
Check(FreeflowContact.NextComboStep(1, 0, false, 1) is { Prompt: StrikePrompt.Straight, Zone: StrikeZone.Head, RequireZoneHand: false }, "Pattern 1 step 1 head circle");
Check(FreeflowContact.NextComboStep(2, 0, false, 1).Prompt == StrikePrompt.DiagUpRight, "Pattern 1 step 2 diagonal up-right");
// Pattern 2: Regular 3-Hit Countdown Flurry (3 -> 2 -> 1 without stun!)
Check(FreeflowContact.NextComboStep(1, 0, false, 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 3 }, "Pattern 2 step 1 flurry 3");
Check(FreeflowContact.NextComboStep(2, 1, false, 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 2 }, "Pattern 2 step 2 flurry 2");
Check(FreeflowContact.NextComboStep(3, 0, false, 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 1 }, "Pattern 2 step 3 flurry 1");
// Cape Stun Beatdown: 8-hit sequence (4 fill-up punches -> 4 -> 3 -> 2 -> 1 countdown -> explosive finisher)
Check(FreeflowContact.BeatdownHitPulse(50) > 1.15f, "Beatdown 0.10s hit-pulse bounces outward");
// Pattern 3: Multi-Zone Sequential Chain with dual preview rings
Check(FreeflowContact.NextComboStep(1, 0, false, 3) is { Zone: StrikeZone.LeftChest, HasPreviewNext: true, NextZone: StrikeZone.RightChest, HasPreviewSecond: true, SecondZone: StrikeZone.Head }, "Pattern 3 dual preview ring");
// Cape Stun Beatdown: 8 -> 7 -> 6 -> 5 (center fill-up) -> 4 -> 3 -> 2 -> 1 (countdown)
var bdStart = FreeflowContact.NextComboStep(1, 0, true);
var bdFill2 = FreeflowContact.NextComboStep(3, 0, true);
var bdCount4 = FreeflowContact.NextComboStep(5, 0, true);
var bdEnd = FreeflowContact.NextComboStep(8, 0, true);
Check(bdStart is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 8, FlurryTotal: 8, FlurryCountdownStart: 4 }, "Stun beatdown starts at 8 hits (4 fill + 4 countdown)");
Check(bdCount4 is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 4, FlurryTotal: 8, FlurryCountdownStart: 4 }, "Stun beatdown enters 4..1 countdown after 4 fill punches");
Check(bdEnd is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 1, FlurryTotal: 8, FlurryCountdownStart: 4 }, "Stun beatdown ends at 1");
float fill0 = FreeflowContact.BeatdownFillTargetScale(bdStart);
float fill2 = FreeflowContact.BeatdownFillTargetScale(bdFill2);
float fill4 = FreeflowContact.BeatdownFillTargetScale(bdCount4);
Check(fill0 < fill2 && fill2 < fill4 && MathF.Abs(fill4 - FreeflowContact.BeatdownFillMaxScale) < 0.001f, "Beatdown center fill grows monotonically to full glow at countdown");
Check(FreeflowContact.BeatdownFillAnimatedScale(fill0, fill2, 0) == fill0 &&
      FreeflowContact.BeatdownFillAnimatedScale(fill0, fill2, 200) == fill2, "Beatdown fill animation interpolates cleanly");
Check(FreeflowContact.BeatdownFillTargetScale(FreeflowContact.NextComboStep(1, 0, false, 2)) == 0f, "Regular 3-hit countdown has no beatdown fill-up phase");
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
Check(!CombatHandMotion.PassesLocationCheck(Vector3.Zero, new(76f, 0f, 0f), new(70f, 55f, 0f), StrikePrompt.Straight), "Wide straight miss > 0.48m rejected");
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
    Check(!hookHand.TryMatchDirectionalArrow(130, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _), "A 14 cm hook is shorter than the 15 cm Shadow swing and must NOT trigger yet");
    hookHand.Sample(160, 1, new(0.33f, -0.08f, 0f), 0.95f, 0.8f, swing: true);
    Check(hookHand.TryMatchDirectionalArrow(160, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _), "Full leftward swing MUST trigger << (SwingRight) after wind-up");
}

// 6b. Arrow swings are judged over the whole stroke. Each entry is the hand velocity (m/s) for one 10 ms frame.
{
    static bool Swing(StrikePrompt prompt, params Vector3[] velocities)
    {
        CombatHandMotion hand = default;
        Vector3 pos = new(0.25f, 0f, 0f);
        long t = 10;
        hand.Sample(t, 1, pos, 0.95f, 0.8f, swing: true);
        bool matched = false;
        foreach (var v in velocities)
        {
            t += 10;
            pos += v * 0.010f;
            hand.Sample(t, 1, pos, 0.95f, 0.8f, swing: true);
            matched |= hand.TryMatchDirectionalArrow(t, prompt, Vector3.UnitX, out _, out _);
        }
        return matched;
    }
    static Vector3[] Repeat(Vector3 v, int frames) { var a = new Vector3[frames]; Array.Fill(a, v); return a; }

    // Uppercut that peaks at ~2.6 m/s and is slowing (~1.4 m/s) when it passes 15 cm: the old one-frame rule missed it.
    Check(Swing(StrikePrompt.Uppercut,
        new(0, 0, 1.0f), new(0, 0, 2.0f), new(0, 0, 2.6f), new(0, 0, 2.6f), new(0, 0, 2.4f),
        new(0, 0, 2.0f), new(0, 0, 1.6f), new(0, 0, 1.4f), new(0, 0, 1.3f)), "Slowing full uppercut MUST trigger ^^");
    // Same uppercut thrown forward-and-up (typical real arc) still counts.
    Check(Swing(StrikePrompt.Uppercut,
        new(1.0f, 0, 1.0f), new(1.5f, 0, 2.0f), new(1.5f, 0, 2.6f), new(1.2f, 0, 2.6f), new(1.0f, 0, 2.4f),
        new(0.8f, 0, 2.0f), new(0.6f, 0, 1.6f), new(0.5f, 0, 1.4f), new(0.4f, 0, 1.3f)), "Forward-up uppercut MUST trigger ^^");
    // Diagonal down-left (thrown by the right hand) at an honest speed.
    Check(Swing(StrikePrompt.DiagDownLeft, Repeat(new(0.3f, -1.9f, -1.9f), 9)), "Diagonal swipe MUST trigger the diagonal arrow");
    Check(!Swing(StrikePrompt.Uppercut, Repeat(new(0, 0, 0.6f), 50)), "Slow 30 cm push must NOT trigger");
    Check(!Swing(StrikePrompt.Uppercut, Repeat(new(0, 0, 3.0f), 3)), "9 cm flick must NOT trigger");
    Check(!Swing(StrikePrompt.Uppercut, Repeat(new(0, 3.0f, 0.2f), 8)), "Sideways hook must NOT satisfy an uppercut");
    // Fast downward wind-up followed by a slow lift: the wind-up speed must not count toward the lift's weight.
    var windUp = Repeat(new(0, 0, -3.0f), 5);
    var slowLift = Repeat(new(0, 0, 1.3f), 16);
    Check(!Swing(StrikePrompt.Uppercut, [.. windUp, .. slowLift]), "Fast wind-up + slow lift must NOT trigger ^^");
    Console.WriteLine("Passed whole-stroke arrow swing checks");

    // Indicator location + slide-through. Swing2 forwards the location/pass flags to the matcher.
    static bool Swing2(StrikePrompt prompt, bool locationOk, bool passThrough, params Vector3[] velocities)
    {
        CombatHandMotion hand = default;
        Vector3 pos = new(0.25f, 0f, 0f);
        long t = 10;
        hand.Sample(t, 1, pos, 0.95f, 0.8f, swing: true);
        bool matched = false;
        foreach (var v in velocities)
        {
            t += 10;
            pos += v * 0.010f;
            hand.Sample(t, 1, pos, 0.95f, 0.8f, swing: true);
            matched |= hand.TryMatchDirectionalArrow(t, prompt, Vector3.UnitX, out _, out _, locationOk, passThrough);
        }
        return matched;
    }
    var fullLeft = Repeat(new(0, -3.0f, 0), 8);     // 24 cm << swipe at 3 m/s
    var shortLeft = Repeat(new(0, -1.6f, 0), 6);    // 9.6 cm, 1.6 m/s: too light for a full swing
    Check(Swing2(StrikePrompt.SwingRight, true, false, fullLeft), "Full << swipe near the indicator MUST trigger");
    Check(!Swing2(StrikePrompt.SwingRight, false, false, fullLeft), "Full << swipe far from the indicator must NOT trigger");
    Check(!Swing2(StrikePrompt.SwingRight, true, false, shortLeft), "Short light swipe without passing through must NOT trigger");
    Check(Swing2(StrikePrompt.SwingRight, false, true, shortLeft), "Short swipe that slides through the indicator MUST trigger");
    Check(!Swing2(StrikePrompt.SwingLeft, true, true, fullLeft), "<< motion through a >> indicator must NOT trigger (wrong direction)");
    Check(!Swing2(StrikePrompt.Uppercut, true, true, fullLeft), "Sideways slide through an ^^ indicator must NOT trigger");

    // Circle slide-through: a forward drive through the circle lands even if shorter than a full punch.
    {
        CombatHandMotion circle = default;
        Vector3 p = new(0.25f, 0f, 0f);
        long ct = 10;
        circle.Sample(ct, 1, p, 0.95f, 0.8f);
        bool hitFar = false, hitPass = false;
        for (int i = 0; i < 6; ++i) // 9 cm forward at 1.5 m/s
        {
            ct += 10; p += new Vector3(1.5f, 0, 0) * 0.010f;
            circle.Sample(ct, 1, p, 0.95f, 0.8f);
            hitFar |= circle.TryMatchDirectCircleHit(ct, Vector3.UnitX, out _, out _, locationOk: true, passThrough: false);
        }
        Check(!hitFar, "Short slow jab not through the circle must NOT trigger");
        CombatHandMotion circle2 = default;
        p = new(0.25f, 0f, 0f); ct = 10;
        circle2.Sample(ct, 1, p, 0.95f, 0.8f);
        for (int i = 0; i < 6; ++i)
        {
            ct += 10; p += new Vector3(1.5f, 0, 0) * 0.010f;
            circle2.Sample(ct, 1, p, 0.95f, 0.8f);
            hitPass |= circle2.TryMatchDirectCircleHit(ct, Vector3.UnitX, out _, out _, locationOk: true, passThrough: true);
        }
        Check(hitPass, "Forward slide through the circle MUST trigger");
    }

    // Geometry: path through the indicator and perceived error from the eye.
    Vector3 eyeP = Vector3.Zero, ind = new(60f, 0f, 0f);
    Check(CombatHandMotion.PathDistanceToIndicator(ind, new(55f, -20f, 0f), new(55f, 20f, 0f)) < 6f, "Segment crossing the indicator");
    Check(CombatHandMotion.PathDistanceToIndicator(ind, new(55f, 30f, 0f), new(55f, 50f, 0f)) > 25f, "Segment beside the indicator");
    Check(CombatHandMotion.PerceivedIndicatorError(eyeP, ind, new(30f, 0f, 1f), new(30f, 0f, 1f)) < 3f, "Fist in front of the indicator looks on it");
    Check(CombatHandMotion.PerceivedIndicatorError(eyeP, ind, new(30f, 30f, 0f), new(30f, 30f, 0f)) > 40f, "Fist well to the side looks off it");
    // Slash line: a long diagonal swipe whose ends are far from the arrow still crosses it on screen.
    Check(CombatHandMotion.PerceivedIndicatorError(eyeP, ind, new(30f, 25f, -20f), new(30f, -25f, 20f)) < 2f, "Diagonal slash across the arrow reads as on it");
    Check(CombatHandMotion.PerceivedIndicatorError(eyeP, ind, new(30f, 25f, 25f), new(30f, -25f, 25f)) > 40f, "Slash well above the arrow reads as off it");
    Console.WriteLine("Passed indicator location and slide-through checks");

    // Reaction side: the knockback must travel toward the side the arrow points.
    static float FinalDeg(float lat, float back, float turn) => MathF.Atan2(lat, back) * 180f / MathF.PI + turn;
    float upLeft = EnemyReactionConfig.SidedTurn(51.2f, 223.4f, 21f, -1);   // Cross_01_KO, DiagUpLeft (the video bug)
    Check(FinalDeg(51.2f, 223.4f, upLeft) <= -EnemyReactionConfig.MinSideTravelDeg, "DiagUpLeft throws the enemy to Batman's left");
    float upRight = EnemyReactionConfig.SidedTurn(51.2f, 223.4f, -21f, 1);
    Check(FinalDeg(51.2f, 223.4f, upRight) >= EnemyReactionConfig.MinSideTravelDeg, "DiagUpRight throws the enemy to Batman's right");
    float downRight = EnemyReactionConfig.SidedTurn(26.3f, 44.4f, -66f, 1);  // Hammer_KO, DiagDownRight
    Check(FinalDeg(26.3f, 44.4f, downRight) >= EnemyReactionConfig.MinSideTravelDeg, "DiagDownRight throws the enemy to Batman's right");
    Check(EnemyReactionConfig.SidedTurn(94.5f, 270.2f, 0f, 1) == 0f, "A clip already going the right way keeps its tuned turn");
    Check(EnemyReactionConfig.SidedTurn(51.2f, 223.4f, 21f, 0) == 21f, "Non-directional gestures keep their tuned turn");
    Check(EnemyReactionConfig.TravelSideFor("SwingLeft") == 1 && EnemyReactionConfig.TravelSideFor("SwingRight") == -1 &&
        EnemyReactionConfig.TravelSideFor("DiagUpLeft") == -1 && EnemyReactionConfig.TravelSideFor("Uppercut") == 0, "Gesture travel sides");
    Console.WriteLine("Passed reaction side checks");
}

// 7. Beatdown: same Shadow PunchDetector (>= 15 cm at >= 1.0 m/s), no time cooldown, strictly 1 hit per punch
{
    CombatHandMotion beatHand = default;
    // Arm at guard
    beatHand.Sample(10, 1, new(0.25f, 0f, 0f), 0.95f, 0.8f);
    beatHand.Sample(30, 1, new(0.25f, 0f, 0f), 0.95f, 0.8f);
    // Tiny 1.5cm off-hand sway MUST NOT trigger a false punch
    beatHand.Sample(50, 1, new(0.265f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(!beatHand.TryMatchBeatdownPunch(50, new(0.265f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Tiny 1.5cm off-hand sway must NOT trigger Beatdown punch");
    // A 10 cm punch is too short for Shadow's 15 cm swing
    beatHand.Sample(70, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    beatHand.Sample(90, 1, new(0.35f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(!beatHand.TryMatchBeatdownPunch(90, new(0.35f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "10 cm beatdown punch must NOT register");
    // Full punch (~3 m/s over >= 15 cm) registers
    beatHand.Sample(110, 1, new(0.42f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(beatHand.TryMatchBeatdownPunch(110, new(0.42f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Full beatdown punch into circle MUST register");
    // Continued forward follow-through MUST NOT double-trigger!
    beatHand.Sample(130, 1, new(0.45f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(!beatHand.TryMatchBeatdownPunch(130, new(0.45f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Single Beatdown punch follow-through must NEVER double-trigger");
    // Pull back and punch fast immediately (zero artificial cooldown!)
    beatHand.Sample(150, 1, new(0.38f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    beatHand.Sample(170, 1, new(0.45f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    beatHand.Sample(190, 1, new(0.54f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(beatHand.TryMatchBeatdownPunch(190, new(0.54f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Same-hand Beatdown punch MUST rearm immediately on pull-back with zero cooldown");
    // Slow 0.5 m/s push over 20 cm must NOT register
    CombatHandMotion slowBeat = default;
    bool slowHit = false;
    for (int i = 0; i <= 22; ++i)
    {
        float x = 0.25f + System.Math.Max(0, i - 2) * 0.01f;
        slowBeat.Sample(i * 20, 1, new(x, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
        slowHit |= slowBeat.TryMatchBeatdownPunch(i * 20, new(x, 0f, 0f), directFistHit: true, locMatched: true, out _, out _);
    }
    Check(!slowHit, "Slow 0.5 m/s beatdown push must NOT register");
}

// 8. Diagonal 45-deg arrow swipes (↗, ↖) + Regular 3-hit countdown (3 -> 2 -> 1 without stun)
{
    CombatHandMotion diagHand = default;
    diagHand.Sample(10, 1, new(0.30f, -0.08f, -0.08f), 0.95f, 0.8f, swing: true);
    diagHand.Sample(40, 1, new(0.31f, 0.00f, 0.00f), 0.95f, 0.8f, swing: true);
    diagHand.Sample(70, 1, new(0.32f, 0.08f, 0.08f), 0.95f, 0.8f, swing: true);
    Check(!diagHand.TryMatchDirectionalArrow(70, StrikePrompt.DiagUpLeft, Vector3.UnitX, out _, out _),
        "Up-right diagonal swing must NOT match DiagUpLeft");
    Check(diagHand.TryMatchDirectionalArrow(70, StrikePrompt.DiagUpRight, Vector3.UnitX, out _, out _),
        "Up-right diagonal swing MUST match DiagUpRight");
    Check(FreeflowContact.NextComboStep(1, 0, false, pattern: 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 3 },
        "Regular combat Pattern 2 starts 3-hit countdown at 3 without stun");
    Check(FreeflowContact.NextComboStep(3, 0, false, pattern: 2) is { Prompt: StrikePrompt.Flurry, FlurryRemaining: 1 },
        "Regular combat Pattern 2 finishes 3-hit countdown at 1");
}

// 9. Batclaw Pull-Back Yank gesture check
{
    CombatHandMotion clawHand = default;
    float maxPullX = 0.45f;
    clawHand.Sample(10, 1, new(0.45f, 0f, 0f), 0.1f, 0.2f);
    clawHand.Sample(40, 1, new(0.50f, 0f, 0f), 0.1f, 0.2f);
    Check(!clawHand.TryMatchPullBack(40, new(0.50f, 0f, 0f), ref maxPullX, out _),
        "Extending Batclaw hand forward must NOT trigger pull-back yank");
    clawHand.Sample(80, 1, new(0.44f, 0f, 0f), 0.1f, 0.2f);
    clawHand.Sample(120, 1, new(0.38f, 0f, 0f), 0.1f, 0.2f);
    Check(clawHand.TryMatchPullBack(120, new(0.38f, 0f, 0f), ref maxPullX, out _),
        "Yanking Batclaw hand back >= 8.5cm at >= 0.75 m/s MUST trigger pull");
}
Console.WriteLine("Passed gaze lock-on and Arkham Shadow RE 1-to-1 checks");

// 10. Shadow swing acceptance, contact timing, rhythm and impact feel (CombatTuning defaults)
{
    var t = CombatTuning.Current;
    Check(t.PunchMinSpeed == 2.0f && t.SwingMinSpeed == 2.0f && t.PunchMinTravel == 0.15f && t.HandCooldownSeconds == 0.50f && t.MinMoveSeconds == 0.31f,
        "Defaults: real-velocity punches (2.0 m/s), Shadow travel, cooldown and rhythm");

    // Fast 8 cm flick: speed is there, travel is not.
    CombatHandMotion flick = default;
    flick.Sample(0, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f);
    flick.Sample(10, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f);
    flick.Sample(20, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f);
    bool flickHit = flick.Sample(40, 1, new(0.34f, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike;
    flickHit |= flick.Sample(60, 1, new(0.38f, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike;
    flickHit |= flick.TryMatchDirectCircleHit(60, Vector3.UnitX, out _, out _);
    Check(!flickHit, "8 cm flick must NOT register as a punch");

    // Slow 20 cm push: travel is there, speed (0.5 m/s) is not.
    CombatHandMotion push = default;
    bool pushed = false;
    for (int i = 0; i <= 20; ++i)
    {
        long ms = i * 20;
        float x = 0.30f + Math.Max(0, i - 2) * 0.01f;
        pushed |= push.Sample(ms, 1, new(x, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike;
        pushed |= push.TryMatchDirectCircleHit(ms, Vector3.UnitX, out _, out _);
    }
    Check(!pushed, "Slow 0.5 m/s push must NOT register as a punch");

    // Steady 1.5 m/s push over 30 cm (what in-headset "slow" pushes measured): still not a punch.
    CombatHandMotion firmPush = default;
    bool firmPushed = false;
    for (int i = 0; i <= 25; ++i)
    {
        long ms = i * 20;
        float x = 0.25f + Math.Max(0, i - 3) * 0.03f * Math.Min(1f, Math.Max(0, i - 3) / 3f);
        firmPushed |= firmPush.Sample(ms, 1, new(x, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike;
        firmPushed |= firmPush.TryMatchDirectCircleHit(ms, Vector3.UnitX, out _, out _);
    }
    Check(!firmPushed, "Steady 1.5 m/s push must NOT register as a punch");

    // Same speed sideways: not an arrow swipe either.
    CombatHandMotion slowSwipe = default;
    bool slowSwiped = false;
    for (int i = 0; i <= 25; ++i)
    {
        long ms = i * 20;
        float y = 0.20f - Math.Max(0, i - 3) * 0.03f;
        slowSwipe.Sample(ms, 1, new(0.35f, y, 0f), 0.95f, 0.8f, swing: true);
        slowSwiped |= slowSwipe.TryMatchDirectionalArrow(ms, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _);
    }
    Check(!slowSwiped, "Steady 1.5 m/s sideways move must NOT register as a swipe");

    // Full punch: 16 cm at ~3 m/s registers, then lands at the deceleration contact moment.
    CombatHandMotion full = default;
    full.Sample(0, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f);
    full.Sample(10, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f);
    full.Sample(20, 1, new(0.30f, 0f, 0f), 0.95f, 0.8f);
    full.Sample(40, 1, new(0.35f, 0f, 0f), 0.95f, 0.8f);
    full.Sample(60, 1, new(0.40f, 0f, 0f), 0.95f, 0.8f);
    bool fullHit = full.Sample(80, 1, new(0.46f, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike;
    Check(fullHit, "Full 16 cm / 3 m/s punch registers");
    Check(full.ContactPending && !full.TryReachContact(80), "Hit does not land while the fist is still moving at full speed");
    full.Sample(100, 1, new(0.48f, 0f, 0f), 0.95f, 0.8f);
    full.Sample(120, 1, new(0.485f, 0f, 0f), 0.95f, 0.8f);
    Check(full.TryReachContact(120), "Hit lands once the fist decelerates (contact)");
    Check(!full.ContactPending, "Contact is consumed once");

    // Same hand: a second full punch inside the 0.50 s cooldown is ignored, after it registers.
    bool earlyRepeat = false;
    long tt = 140;
    foreach (float x in new[] { 0.35f, 0.30f, 0.30f, 0.35f, 0.41f, 0.47f })
    { earlyRepeat |= full.Sample(tt, 1, new(x, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike; tt += 20; }
    Check(!earlyRepeat, "Same-hand punch inside 0.50 s cooldown is ignored");
    bool laterRepeat = false;
    tt = 620;
    foreach (float x in new[] { 0.30f, 0.30f, 0.30f, 0.35f, 0.41f, 0.47f })
    { laterRepeat |= full.Sample(tt, 1, new(x, 0f, 0f), 0.95f, 0.8f) == CombatStroke.Strike; tt += 20; }
    Check(laterRepeat, "Same-hand punch after the cooldown registers");

    // Contact cap: a strike that never decelerates still lands after ContactMaxDelaySeconds.
    CombatHandMotion steady = default;
    float sx = 0.30f;
    for (long ms = 900; ms <= 1000; ms += 10) { steady.Sample(ms, 1, new(sx, 0f, 0f), 0.95f, 0.8f); sx += 0.02f; }
    steady.CommitStrike(1000, new(0.2f, 0f, 0f), 2.0f);
    for (long ms = 1010; ms <= 1050; ms += 10) { steady.Sample(ms, 1, new(sx, 0f, 0f), 0.95f, 0.8f); sx += 0.02f; }
    Check(!steady.TryReachContact(1050), "Contact waits while the fist keeps its speed");
    for (long ms = 1060; ms <= 1120; ms += 10) { steady.Sample(ms, 1, new(sx, 0f, 0f), 0.95f, 0.8f); sx += 0.02f; }
    Check(steady.TryReachContact(1000 + (long)(t.ContactMaxDelaySeconds * 1000f)), "Contact cap lands the hit");

    // PlayerCombatSlomo curves.
    Check(CombatTuning.SlomoDilation(ImpactKind.Regular, 0.05f, 1f) == 1f, "Regular slomo holds full speed first 0.10 s");
    Check(MathF.Abs(CombatTuning.SlomoDilation(ImpactKind.Regular, 0.20f, 1f) - 0.30f) < 0.001f, "Regular slomo dips to 0.30 at 0.20 s");
    Check(CombatTuning.SlomoDilation(ImpactKind.Regular, 0.50f, 1f) == 1f, "Regular slomo ends at 0.50 s");
    Check(MathF.Abs(CombatTuning.SlomoDilation(ImpactKind.Knockout, 0.50f, 1f) - 0.20f) < 0.001f, "KO slomo dips to 0.20 at 0.50 s");
    Check(MathF.Abs(CombatTuning.SlomoDilation(ImpactKind.Regular, 0.20f, 0.5f) - 0.65f) < 0.001f, "Strength 0.5 halves the dip");
    Check(CombatTuning.SlomoStrength(t, ImpactKind.Regular, 4f) > CombatTuning.SlomoStrength(t, ImpactKind.Regular, 1f), "Harder swings feel heavier");
    Check(CombatTuning.SlomoStrength(t, ImpactKind.Counter, 3f) == 0f, "Counters take no impact slomo");
    Check(CombatTuning.HapticEnvelope(0.1f, 1.0f, 0.35f) == 1f && CombatTuning.HapticEnvelope(0.9f, 1.0f, 0.35f) < 0.35f &&
        CombatTuning.HapticEnvelope(1.0f, 1.0f, 0.35f) == 0f, "Haptic clip holds then fades");

    // Live tuning file.
    var parsedTuning = CombatTuning.Parse("{ \"_note\": \"x\", \"PunchMinTravel\": 0.12, \"Bogus\": 1, \"MinMoveSeconds\": -1 }", out var tuningWarnings);
    Check(parsedTuning.PunchMinTravel == 0.12f && parsedTuning.MinMoveSeconds == 0.31f && tuningWarnings.Count == 2, "Tuning JSON overrides known keys and warns on bad ones");
    var tuningRoundTrip = CombatTuning.Parse(CombatTuning.ToJson(new CombatTuningValues()), out var tuningRtWarnings);
    Check(tuningRtWarnings.Count == 0 && tuningRoundTrip.SlomoKoStrength == 1f, "Tuning JSON round trip");
    string shippedTuningPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../../integrations/Roomscale/akvr_combat_tuning.json"));
    if (!System.IO.File.Exists(shippedTuningPath)) shippedTuningPath = System.IO.Path.GetFullPath("../../integrations/Roomscale/akvr_combat_tuning.json");
    CombatTuning.Parse(System.IO.File.ReadAllText(shippedTuningPath), out var shippedTuningWarnings);
    Check(shippedTuningWarnings.Count == 0, "Shipped akvr_combat_tuning.json loads cleanly: " + string.Join("; ", shippedTuningWarnings));
}
// 11. Same-millisecond frames (TickCount64 advances in ~15.6 ms steps) must not wipe motion history.
{
    CombatHandMotion tick = default;
    float ty = 0.10f;
    long tt = 0;
    for (int i = 0; i < 4; ++i) { tick.Sample(tt, 1, new(0.35f, ty, 0f), 0.95f, 0.8f, swing: true); tt += 16; }
    bool committed = false;
    for (int i = 0; i < 12 && !committed; ++i)
    {
        ty -= 0.06f;
        tick.Sample(tt, 1, new(0.35f, ty, 0f), 0.95f, 0.8f, swing: true);
        tick.Sample(tt, 1, new(0.35f, ty - 0.01f, 0f), 0.95f, 0.8f, swing: true); // second frame on the same tick
        committed = tick.TryMatchDirectionalArrow(tt, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _);
        tt += 16;
    }
    Check(committed, "Swipe still registers when frames share a clock tick");
    tick.Sample(tt - 16, 1, new(0.35f, ty - 0.08f, 0f), 0.95f, 0.8f, swing: true);
    Check(tick.ContactPending, "Same-tick frame keeps the pending contact");
}
Console.WriteLine("Passed Shadow swing, contact, rhythm and impact checks");

// 10. Enemy reaction tuner config (akvr_enemy_reactions.json) round-trip with MotionCombat + tools/EnemyReactionTuner
{
    static string RepoFile(string relative)
    {
        for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = System.IO.Path.Combine(dir.FullName, relative);
            if (System.IO.File.Exists(candidate)) return candidate;
        }
        string fromCwd = System.IO.Path.GetFullPath(relative);
        Check(System.IO.File.Exists(fromCwd), $"Missing repo file {relative}");
        return fromCwd;
    }

    var gestures = Enum.GetValues<ReactionGesture>();
    var defaults = EnemyReactionConfig.CreateDefaults();
    Check(gestures.Length == 18 && defaults.Length == gestures.Length, "Every VR combat gesture has a reaction profile");

    // C# writer -> parser round trip is lossless and warning-free.
    var reparsed = EnemyReactionConfig.Parse(EnemyReactionConfig.ToJson(defaults), out var rtWarnings);
    Check(rtWarnings.Count == 0, "Default round trip has no warnings: " + string.Join("; ", rtWarnings));
    foreach (var g in gestures)
        Check(EnemyReactionConfig.SameValues(defaults[(int)g], reparsed[(int)g]), $"Round trip keeps {g}");

    // The shipped repo JSON (your tuning, written by the tuner) loads cleanly and survives a round trip.
    var shipped = EnemyReactionConfig.Parse(System.IO.File.ReadAllText(
        RepoFile("integrations/Roomscale/akvr_enemy_reactions.json")), out var shippedWarnings);
    Check(shippedWarnings.Count == 0, "Shipped JSON has no warnings: " + string.Join("; ", shippedWarnings));
    var shippedAgain = EnemyReactionConfig.Parse(EnemyReactionConfig.ToJson(shipped), out _);
    foreach (var g in gestures)
        Check(EnemyReactionConfig.SameValues(shipped[(int)g], shippedAgain[(int)g]), $"Shipped JSON round trip keeps {g}");

    // Real-animation field: names round-trip, bad names are rejected, every profile knows its gesture key.
    var animated = EnemyReactionConfig.Parse("""
        { "gestures": { "Uppercut": { "animation": "Beatdown_Strike_End_03" },
                        "HammerDown": { "animation": "bad name!" } } }
        """, out var animWarnings);
    Check(animated[(int)ReactionGesture.Uppercut].Animation.Spec == "Beatdown_Strike_End_03", "Animation name is read");
    Check(!animated[(int)ReactionGesture.HammerDown].Animation.IsSet && animWarnings.Count == 1, "Bad animation name rejected");
    Check(EnemyReactionConfig.Parse(EnemyReactionConfig.ToJson(animated), out _)[(int)ReactionGesture.Uppercut].Animation.Spec ==
        "Beatdown_Strike_End_03", "Animation name round-trips");
    foreach (var g in gestures) Check(animated[(int)g].Gesture == g.ToString(), $"Profile knows its gesture {g}");

    // Direction variants + mirror suffix (":M" plays the clip mirrored, toward the opposite side).
    var cape = EnemyReactionConfig.Parse("""
        { "gestures": { "CapeStun": { "animation": "CapeHitReaction_Right", "animationToLeft": "CapeHitReaction_Left",
                                      "animationToRight": "CapeHitReaction_Left:M" },
                        "Straight": { "animationToLeft": ":M", "animationToRight": "Bad:X" } } }
        """, out var capeWarnings)[(int)ReactionGesture.CapeStun];
    Check(capeWarnings.Count == 2, "':M' alone and bad suffixes are rejected, got " + capeWarnings.Count);
    Check(EnemyReactionConfig.AnimationFor(cape, -1).Spec == "CapeHitReaction_Left", "Left sweep picks the to-left clip");
    Check(EnemyReactionConfig.AnimationFor(cape, 1).Spec == "CapeHitReaction_Left:M", "Right sweep picks the to-right clip");
    Check(EnemyReactionConfig.AnimationFor(cape, 0).Spec == "CapeHitReaction_Right", "Button stun picks the main clip");
    Check(EnemyReactionConfig.SplitAnimation("CapeHitReaction_Left:M") == ("CapeHitReaction_Left", true) &&
          EnemyReactionConfig.SplitAnimation("Ground_Slam_01") == ("Ground_Slam_01", false), "Mirror suffix splits");
    var noVariant = new ReactionProfile { Animation = new ClipChoice("Main_Clip") };
    Check(EnemyReactionConfig.AnimationFor(noVariant, -1).Clip == "Main_Clip" && EnemyReactionConfig.AnimationFor(noVariant, 1).Clip == "Main_Clip",
        "Empty variants fall back to the main clip");

    // Clip object form: trim window + turn round-trip; plain names stay plain strings; bad windows are rejected.
    var trimmed = EnemyReactionConfig.Parse("""
        { "gestures": {
            "BatclawPull": { "animation": { "clip": "BatClaw_React_01", "mirror": true, "start": 0.2, "end": 1.4, "turn": -35 } },
            "Uppercut": { "animation": { "clip": "Beatdown_Strike_End_01", "start": 1.0, "end": 0.5 } },
            "HammerDown": { "animation": { "clip": "Counter_Leg_Back_03", "spin": 3 } } } }
        """, out var trimWarnings);
    var pull = trimmed[(int)ReactionGesture.BatclawPull].Animation;
    Check(pull == new ClipChoice("BatClaw_React_01", true, 0.2f, 1.4f, -35f), "Clip object is read: " + pull);
    Check(trimmed[(int)ReactionGesture.Uppercut].Animation == new ClipChoice("Beatdown_Strike_End_01", false, 1.0f, 0f, 0f),
        "End before start falls back to play-to-end");
    Check(trimWarnings.Count == 2, "Bad end + unknown clip key warn, got " + trimWarnings.Count + ": " + string.Join("; ", trimWarnings));
    string trimmedJson = EnemyReactionConfig.ToJson(trimmed);
    Check(trimmedJson.Contains("\"turn\": -35") && trimmedJson.Contains("\"animation\": \"Counter_Leg_Back_03\""),
        "Trimmed clips write objects, plain clips write strings");
    Check(EnemyReactionConfig.Parse(trimmedJson, out _)[(int)ReactionGesture.BatclawPull].Animation == pull, "Clip object round-trips");

    // Every default reaction is a supported class.
    foreach (var p in defaults)
        Check(EnemyReactionConfig.IsKnownReaction(p.Reaction) && EnemyReactionConfig.IsKnownReaction(p.KoReaction),
            "Defaults only use supported reactions");

    // Partial / bad files: missing values fall back, out-of-range values clamp, unknown classes are rejected.
    var partial = EnemyReactionConfig.Parse("""
        { "schemaVersion": 1, "gestures": {
            "uppercut": { "slowMo": 0.05, "flipRoll": 165, "reaction": "RDmgType_Nope", "keepStanding": "yes" },
            "HammerDown": { "reaction": "RDmgType_KnockBack", "liftPower": -300, },
            "NotAGesture": {}, "3": {}
        } }
        """, out var partialWarnings);
    var up = partial[(int)ReactionGesture.Uppercut];
    Check(up.SlowMo == 0.15f && up.FlipRoll == 165f && up.Reaction == "RDmgType_AirStrike" && !up.KeepStanding,
        "Uppercut overrides clamp and reject bad values");
    Check(partial[(int)ReactionGesture.HammerDown] is { Reaction: "RDmgType_KnockBack", LiftPower: -300f, PushPower: 340f },
        "HammerDown overrides merge onto defaults");
    Check(EnemyReactionConfig.SameValues(partial[(int)ReactionGesture.Straight], defaults[(int)ReactionGesture.Straight]),
        "Untouched gestures keep defaults");
    Check(partialWarnings.Count == 5, "Partial file reports 5 warnings, got " + partialWarnings.Count + ": " + string.Join("; ", partialWarnings));
    bool threw = false;
    try { EnemyReactionConfig.Parse("{ \"gestures\": { ", out _); }
    catch (System.Text.Json.JsonException) { threw = true; }
    Check(threw, "Malformed JSON is rejected so the game keeps the last good config");

    // MotionCombat resolves every supported reaction class.
    string combat = System.IO.File.ReadAllText(RepoFile("integrations/Roomscale/MotionCombat.cs"));
    foreach (string name in EnemyReactionConfig.KnownReactions)
        Check(combat.Contains($"\"{name}\" => {name}.StaticClass()"), $"MotionCombat.ResolveDamageType handles {name}");

    // The tuner's embedded defaults + dropdown list match the C# side exactly.
    string html = System.IO.File.ReadAllText(RepoFile("tools/EnemyReactionTuner/index.html"));
    const string open = "<script id=\"akvr-defaults\" type=\"application/json\">";
    int start = html.IndexOf(open, StringComparison.Ordinal);
    Check(start >= 0, "Tuner embeds its defaults block");
    start += open.Length;
    int end = html.IndexOf("</script>", start, StringComparison.Ordinal);
    var tunerDefaults = EnemyReactionConfig.Parse(html[start..end], out var tunerWarnings);
    Check(tunerWarnings.Count == 0, "Tuner defaults have no warnings: " + string.Join("; ", tunerWarnings));
    foreach (var g in gestures)
        Check(EnemyReactionConfig.SameValues(defaults[(int)g], tunerDefaults[(int)g]), $"Tuner defaults match C# for {g}");
    foreach (string name in EnemyReactionConfig.KnownReactions)
        Check(html.Contains($"id: '{name}'"), $"Tuner dropdown offers {name}");
    Console.WriteLine("Passed enemy reaction config round-trip checks");
}
