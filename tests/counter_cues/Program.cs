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
    Check(hookHand.TryMatchDirectionalArrow(130, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _), "Leftward swing MUST trigger << (SwingRight) immediately after wind-up");
}

// 7. Beatdown zero-cooldown, any-speed (slow & fast), strictly 1-hit-per-punch hysteresis checks
{
    CombatHandMotion beatHand = default;
    // Arm at guard
    beatHand.Sample(10, 1, new(0.25f, 0f, 0f), 0.95f, 0.8f);
    beatHand.Sample(30, 1, new(0.25f, 0f, 0f), 0.95f, 0.8f);
    // Tiny 1.5cm off-hand sway MUST NOT trigger a false punch
    beatHand.Sample(50, 1, new(0.265f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(!beatHand.TryMatchBeatdownPunch(50, new(0.265f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Tiny 1.5cm off-hand sway must NOT trigger Beatdown punch");
    // Slow deliberate punch (~0.45 m/s over >= 6.5cm) registers cleanly
    beatHand.Sample(90, 1, new(0.285f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    beatHand.Sample(130, 1, new(0.315f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(beatHand.TryMatchBeatdownPunch(130, new(0.315f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Slow Beatdown punch into circle MUST register");
    // Continued forward follow-through MUST NOT double-trigger!
    beatHand.Sample(170, 1, new(0.36f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(!beatHand.TryMatchBeatdownPunch(170, new(0.36f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Single Beatdown punch follow-through must NEVER double-trigger");
    // Pull back >= 6cm and punch fast immediately (zero artificial cooldown!)
    beatHand.Sample(190, 1, new(0.28f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    beatHand.Sample(210, 1, new(0.35f, 0f, 0f), 0.95f, 0.8f, rapidFlurry: true);
    Check(beatHand.TryMatchBeatdownPunch(210, new(0.35f, 0f, 0f), directFistHit: true, locMatched: true, out _, out _),
        "Same-hand Beatdown punch MUST rearm immediately on pull-back with zero cooldown");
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
