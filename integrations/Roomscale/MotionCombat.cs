using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class MotionCombat : Script
{
    internal static readonly bool Enabled = ReadEnabled();
    internal static bool IsMidCombo { get; private set; }
    internal static Vector3 ActivePromptWorldPos;
    internal static bool HasActivePromptPos;

    // Arkham Shadow Freeflow tuning (Unreal units: 100 uu = 1 meter)
    private const float MaxLeapRange = 750f;         // 7.5m gaze lock-on & teleport leap
    private const float MaxLockOnAngleDeg = 34f;     // Matches Arkham Shadow IN_VIEW_ANGLE = 34 deg
    private const float MeleeInstantRange = 160f;    // Within 1.6m hits immediately without leap delay
    private const float LeapSpeedUuPerMs = 5.6f;     // ~56 m/s snappy Arkham Shadow leap-in
    private const long LeapMaxDurationMs = 260;
    private const long ComboWindowMs = 2600;
    private const long HitFlashMs = 270;
    private const float EvadeDistance = 210f;        // 2.1m directional evade dash
    private const float EvadeSpeedUuPerMs = 1.6f;    // ~130ms dash
    private const long EvadeCooldownMs = 420;

    private readonly CombatHandMotion[] hands = new CombatHandMotion[2];
    private readonly long[] sampled = new long[2];

    // Target lock-on & combo state
    private RPawnVillain? gazeTarget;
    private RPawnVillain? focus;
    private ComboPromptStep currentStep;
    private int comboStep;
    private int comboPattern;
    private int nextPatternSeed;
    private long promptShownAt, comboEnds;

    // Freeflow leap (teleport dash to target on opener, combo follow-up, or target-switch)
    private RPawnVillain? leapTarget;
    private ComboPromptStep leapStep;
    private bool leapIsOpener;
    private int leapHand;
    private float leapPeakSpeed;
    private long leapUntil;
    private long counterCooldownUntil;
    private long lastTickMs;

    // Evade / Redirect dash state
    private delegate* unmanaged<float*, float*, uint*, int> _readEvade;
    private uint prevStickClicks;
    private Vector3 evadeDir;
    private float evadeRemaining;
    private long evadeCooldownUntil;

    // Impact flash animation feedback
    private Vector3 flash;
    private long flashStartedAt;
    private int flashStyle;

    private nint owner;
    private bool fault, announced;
    private string? lastCombatStatus;
    private long nextStatus;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    private static bool ReadEnabled()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        string directory = Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
        return File.Exists(Path.Combine(directory, "akvr_motion_combat.enabled"));
    }

    public override void Main()
    {
        if (!Enabled) return;
        nint module = GetModuleHandleW("dinput8Hooked.dll");
        if (module == 0) module = GetModuleHandleW("dinput8.dll");
        if (module != 0)
            _readEvade = (delegate* unmanaged<float*, float*, uint*, int>)GetProcAddress(module, "akvr_combat_evade_read");
    }

    public override void OnEnterMenu() => Reset();
    public override void OnUnload() => Reset();
    public override void OnEnterGame()
    {
        fault = false;
        Reset();
    }

    private void Reset()
    {
        owner = 0;
        Array.Clear(hands);
        Array.Clear(sampled);
        gazeTarget = focus = leapTarget = null;
        currentStep = default;
        leapStep = default;
        leapIsOpener = false;
        comboStep = 0;
        promptShownAt = comboEnds = flashStartedAt = leapUntil = counterCooldownUntil = 0;
        evadeRemaining = 0f;
        prevStickClicks = 0;
        CounterIndicators.ClearCombatCues();
        IsMidCombo = false;
    }

    private void Report(string status)
    {
        long now = Environment.TickCount64;
        if (status == lastCombatStatus || now < nextStatus) return;
        lastCombatStatus = status;
        nextStatus = now + 1000;
        Debug.Log($"AKVR motion combat: {status}");
    }

    public override void OnTick()
    {
        if (!announced)
        {
            announced = true;
            Debug.Log($"AKVR motion combat script loaded (Arkham Shadow full combo mode v3), enabled={Enabled}");
        }
        if (!Enabled || fault) return;
        try
        {
            if (Game.GetPlayerController(0) is not RPlayerControllerCombat pc || !pc.IsValid ||
                pc.bCinematicMode || pc.IsPaused() || pc.Pawn is not RPawnPlayerBm player || !player.IsValid ||
                player.Health <= 0 || player.Physics != Actor.EPhysics.PHYS_Walking)
            { Report("waiting for on-foot Batman"); Reset(); return; }

            if (player.CombatManager is not { IsValid: true } manager)
            { Report("waiting for combat manager"); Reset(); return; }

            if (!pc.IsInCombat() && !manager.IsOtherCombatantInCombatRange(player))
            { Report("waiting for a nearby combatant"); Reset(); return; }

            if (!HeadsetGaze.TryReadView(out var eye, out float gazeYawDeg, out var gazeForward))
            { Report("waiting for headset pose"); Reset(); return; }

            long now = Environment.TickCount64;
            long dt = lastTickMs > 0 ? Math.Clamp(now - lastTickMs, 1, 50) : 16;
            lastTickMs = now;

            if (owner != player.Ptr) { Reset(); owner = player.Ptr; }

            // Prevent enemy hit-reactions (RCombatMove_BatmanHit) from twisting Batman's torso into the HMD!
            if (player.CombatMove is RCombatMove_BatmanHit)
            {
                player.bLockDesiredRotation = false;
                player.bDesiredRotationSet = false;
                player.SetYawRadians(gazeYawDeg * (MathF.PI / 180f));
                var desiredRot = player.DesiredRotation;
                desiredRot.Yaw = gazeYawDeg;
                player.DesiredRotation = desiredRot;
            }

            // Expire combo prompt if window elapsed or target defeated.
            if (now >= comboEnds || !ValidTarget(focus) || (comboStep > 0 && pc.GetComboLength() == 0 && now - promptShownAt > 450))
            {
                focus = null;
                currentStep = default;
                comboStep = 0;
            }

            // 1. Update gaze raycast lock-on target (shows crisp white Arkham Shadow Punch-To Reticle).
            gazeTarget = FindGazeTarget(player, manager, eye, gazeForward);

            // Auto-prime Beatdown 5-hit flurry circle when looking closely at a newly Cape-Stunned enemy!
            if (focus == null && ValidTarget(gazeTarget) && gazeTarget!.IsStunned())
            {
                Vector3 toStunned = gazeTarget.Location - player.Location;
                toStunned.Z = 0f;
                if (toStunned.LengthSquared() <= 230f * 230f)
                {
                    focus = gazeTarget;
                    comboStep = 1;
                    currentStep = FreeflowContact.NextComboStep(1, 0, enemyStunned: true, 0);
                    promptShownAt = now;
                    comboEnds = now + ComboWindowMs;
                }
            }

            bool anyCounterWindow = HasAnyCounterThreat(manager, player);

            // 2. Process active directional Evade / Redirect dash.
            if (evadeRemaining > 0f)
            {
                StepDash(player, evadeDir, ref evadeRemaining, dt * EvadeSpeedUuPerMs);
            }
            else
            {
                TryStartEvade(player, gazeForward, now);
            }

            // 3. Process active Freeflow Leap (teleport-dash to target on opener, combo follow-up, or target-switch).
            if (leapTarget != null)
            {
                if (now >= leapUntil || !ValidTarget(leapTarget))
                {
                    leapTarget = null;
                }
                else if (StepLeapToTarget(player, leapTarget, dt))
                {
                    var landed = leapTarget;
                    int handUsed = leapHand;
                    float speedUsed = leapPeakSpeed;
                    var stepUsed = leapStep;
                    bool openerUsed = leapIsOpener;
                    leapTarget = null;
                    ExecuteRhythmStrike(pc, player, landed, handUsed, speedUsed, stepUsed, isOpener: openerUsed, now);
                }
            }

            // 4. Sample BOTH tracked VR hands first, then give PARRY 100% PRIORITY over punches!
            bool acted = false;
            int trackedHands = 0;
            bool expectSwing = currentStep.Prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight
                or StrikePrompt.Uppercut or StrikePrompt.HammerDown;
            bool rapidFlurry = currentStep.Prompt == StrikePrompt.Flurry;

            Span<bool> handValid = stackalloc bool[2];
            Span<Vector3> handRel = stackalloc Vector3[2];
            Span<Vector3> handWorld = stackalloc Vector3[2];
            Span<float> handGrip = stackalloc float[2];
            Span<CombatStroke> handStroke = stackalloc CombatStroke[2];

            for (uint side = 0; side < 2; ++side)
            {
                if (!BatarangHandThrow.TryReadCombatHand(side, player, out var hand, out var worldPos, out var grip,
                    out var index, out var generation))
                {
                    hands[side] = default;
                    sampled[side] = 0;
                    continue;
                }
                ++trackedHands;
                sampled[side] = now;
                handValid[(int)side] = true;
                handRel[(int)side] = hand;
                handWorld[(int)side] = worldPos;
                handGrip[(int)side] = grip;
                handStroke[(int)side] = hands[side].Sample(now, generation, hand, grip, index, expectSwing, anyCounterWindow, rapidFlurry);
            }

            // PASS A (PARRY PRIORITY): Check BOTH hands for any parry/block/side-reach BEFORE any punch can fire!
            if (anyCounterWindow && now >= counterCooldownUntil)
            {
                for (int side = 0; side < 2 && !acted; ++side)
                {
                    if (!handValid[side]) continue;
                    bool isParry = handStroke[side] == CombatStroke.Reach;

                    // Even if the player is squeezing grip (closed fist!) while throwing a deliberate reach/block
                    // toward a counter threat, prioritize parrying over punching whoever is in front of them!
                    if (!isParry && handStroke[side] == CombatStroke.Strike)
                    {
                        isParry = IsGestureTowardCounterThreat(manager, player, eye, gazeForward,
                            handRel[side], hands[side].StrokeTravel, hands[side].LastDelta, hands[side].LastRadius);
                    }

                    if (isParry)
                    {
                        acted = TryCounter(pc, player, manager, handRel[side], eye, gazeYawDeg, side, now);
                        if (acted)
                        {
                            leapTarget = null;
                            counterCooldownUntil = now + 260;
                        }
                    }
                }
            }

            // PASS B (RHYTHM STRIKES): Only runs if no parry occurred and we're outside the brief parry follow-through grace.
            if (!acted && leapTarget == null && now >= counterCooldownUntil)
            {
                for (uint side = 0; side < 2 && !acted; ++side)
                {
                    if (!handValid[(int)side] || handStroke[(int)side] != CombatStroke.Strike) continue;

                    PunchDirection dir = CombatHandMotion.ClassifyPunch(hands[side].StrokeTravel, gazeForward, side);
                    float speed = hands[side].PeakSpeed;
                    string handLabel = side == 0 ? "L" : "R";

                    // Case A: Mid-combo target switch — looking at a DIFFERENT valid enemy and throwing a straight punch.
                    if (ValidTarget(gazeTarget) && ValidTarget(focus) && gazeTarget!.Ptr != focus!.Ptr &&
                        dir == PunchDirection.Straight)
                    {
                        Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} -> switch target");
                        StartLeapOrInstantStrike(pc, player, gazeTarget, (int)side, speed,
                            new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest), isOpener: true, now);
                        acted = true;
                        continue;
                    }

                    // Case B: Active rhythm combo prompt on focused enemy!
                    // Triggers on EITHER physical fist hit inside the 3D circle/chevron hitbox (34 uu radius)
                    // OR matching rhythm gesture — and ALWAYS teleports to punching reach if enemy staggered!
                    if (ValidTarget(focus) && currentStep.Prompt != StrikePrompt.None)
                    {
                        Vector3 toFocus = focus!.Location - player.Location;
                        toFocus.Z = 0;
                        bool handAllowed = currentStep.Prompt switch
                        {
                            StrikePrompt.SwingLeft => side == 0,
                            StrikePrompt.SwingRight => side == 1,
                            _ => true,
                        };
                        bool physicalHitBox = handAllowed && HasActivePromptPos &&
                            Vector3.DistanceSquared(handWorld[(int)side], ActivePromptWorldPos) <= 34f * 34f;
                        if (toFocus.LengthSquared() <= MaxLeapRange * MaxLeapRange &&
                            (physicalHitBox || CombatHandMotion.MatchesPromptTravel(currentStep.Prompt, hands[side].StrokeTravel, gazeForward, side)))
                        {
                            Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} phys={physicalHitBox} matched prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
                            StartLeapOrInstantStrike(pc, player, focus, (int)side, speed, currentStep, isOpener: false, now);
                            acted = true;
                            continue;
                        }
                    }

                    // Case C: Opener punch toward the gaze-locked target (or closest standing enemy in front) -> Leap/Teleport and strike!
                    RPawnVillain? openerTarget = gazeTarget ?? FindClosestInFront(player, manager, eye, gazeForward);
                    if (ValidTarget(openerTarget) && dir != PunchDirection.None)
                    {
                        bool continuingSame = focus != null && openerTarget!.Ptr == focus.Ptr && currentStep.Prompt != StrikePrompt.None;
                        var stepToRun = continuingSame ? currentStep : new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest);
                        Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} -> {(continuingSame ? "continue" : "opener")}");
                        StartLeapOrInstantStrike(pc, player, openerTarget!, (int)side, speed, stepToRun, isOpener: !continuingSame, now);
                        acted = true;
                    }
                }
            }

            IsMidCombo = leapTarget != null || (ValidTarget(focus) && currentStep.Prompt != StrikePrompt.None);

            // 5. Publish all Arkham Shadow stereo combat cues.
            CounterIndicators.SetCombatCues(
                gazeTarget,
                ValidTarget(focus) ? focus : null,
                ValidTarget(focus) ? currentStep : default,
                promptShownAt,
                flash,
                flashStartedAt,
                HitFlashMs,
                flashStyle);

            Report($"rhythm active hands={trackedHands}/2 combo={comboStep} prompt={currentStep.Prompt} pat={comboPattern}");
        }
        catch (Exception error)
        {
            Reset();
            fault = true;
            Debug.Log($"AKVR motion combat suspended until next game entry: {error.Message}");
        }
    }

    private void StartLeapOrInstantStrike(RPlayerControllerCombat pc, RPawnPlayerBm player,
        RPawnVillain target, int handSide, float peakSpeed, ComboPromptStep step, bool isOpener, long now)
    {
        if (player.StrikeWoosh is { IsValid: true } woosh)
            player.StartAudioEvent(woosh);

        Vector3 delta = target.Location - player.Location;
        delta.Z = 0;
        if (delta.LengthSquared() <= MeleeInstantRange * MeleeInstantRange)
        {
            ExecuteRhythmStrike(pc, player, target, handSide, peakSpeed, step, isOpener, now);
            return;
        }
        leapTarget = target;
        leapStep = step;
        leapIsOpener = isOpener;
        leapHand = handSide;
        leapPeakSpeed = peakSpeed;
        leapUntil = now + LeapMaxDurationMs;
        Debug.Log($"AKVR Freeflow leap -> target={target.Ptr} dist={delta.Length():F0}uu opener={isOpener}");
    }

    private static bool StepLeapToTarget(RPawnPlayerBm player, RPawnVillain target, long dtMs)
    {
        Vector3 origin = player.Location;
        Vector3 delta = target.Location - origin;
        if (MathF.Abs(delta.Z) > 150f) return true;
        delta.Z = 0f;
        float dist = delta.Length();
        float stop = player.GetCollisionRadius() + target.GetCollisionRadius() + 18f;
        if (dist <= stop) return true;

        float step = MathF.Min(dist - stop, dtMs * LeapSpeedUuPerMs);
        Vector3 dir = delta / dist;
        Vector3 move = dir * step;
        Vector3 goal = origin + move;

        Vector3 chestStart = origin + Vector3.UnitZ * 42f;
        Vector3 chestEnd = goal + Vector3.UnitZ * 42f;
        if (!player.FastTrace(chestEnd, chestStart, new Vector3(12f, 12f, 16f), false))
            return true;

        if (player.FastTrace(goal - Vector3.UnitZ * 120f, goal + Vector3.UnitZ * 20f))
            return true;

        Vector3 before = player.Location;
        player.Move(move);
        if (Vector3.DistanceSquared(player.Location, before) < step * step * 0.08f)
        {
            player.Move(Vector3.UnitZ * 16f);
            player.Move(move);
        }

        Vector3 rem = target.Location - player.Location;
        rem.Z = 0f;
        return rem.Length() <= stop + 22f;
    }

    private void ExecuteRhythmStrike(RPlayerControllerCombat pc, RPawnPlayerBm player,
        RPawnVillain target, int handSide, float peakSpeed, ComboPromptStep executedStep, bool isOpener, long now)
    {
        bool isFlurry = executedStep.Prompt == StrikePrompt.Flurry;
        bool isFlurryFinisher = isFlurry && executedStep.FlurryRemaining <= 1;
        bool isFinisherMove = executedStep.Prompt is StrikePrompt.Uppercut or StrikePrompt.HammerDown || isFlurryFinisher;
        bool critical = !isOpener && (peakSpeed >= CombatHandMotion.CriticalSpeedThreshold || executedStep.Prompt == StrikePrompt.HammerDown);
        bool isSwing = executedStep.Prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight;
        bool isHead = executedStep.Zone == StrikeZone.Head || executedStep.Prompt is StrikePrompt.Uppercut or StrikePrompt.HammerDown;

        Vector3 impactPos = target.Location + Vector3.UnitZ * (isHead ? 40f : 24f);

        // Flurry intermediate hits deal light rapid damage so all 3-5 rapid punches land before the finisher!
        float damage = isFlurry && !isFlurryFinisher
            ? 2.5f
            : (isFinisherMove || critical ? 9f : (isSwing ? 6f : 4.5f));

        // Protect the enemy from premature KO during an active combination until the final Finisher beat!
        bool allowKo = isFinisherMove || (isOpener && target.Health <= 3);
        if (isFinisherMove && target.Health <= 12)
            damage = MathF.Max(damage, target.Health + 8f);

        if (!ApplyHit(pc, player, target, handSide, counter: false, critical, isSwing, isHead, damage, allowKo, impactPos, now, out bool isKo))
            return;

        // Immediately drop focus if the enemy was KO'd or knocked down — never show prompts on a downed enemy!
        if (!isKo && ValidTarget(target))
        {
            if (isOpener || focus == null || focus.Ptr != target.Ptr)
            {
                focus = target;
                comboStep = 1;
                comboPattern = nextPatternSeed++ % 6;
            }
            else
            {
                comboStep++;
            }
            bool stunned = target.IsStunned();
            currentStep = FreeflowContact.NextComboStep(comboStep, handSide, stunned, comboPattern);
            promptShownAt = now;
            comboEnds = now + ComboWindowMs;
        }
        else
        {
            focus = null;
            currentStep = default;
            comboStep = 0;
        }
    }

    private void TryStartEvade(RPawnPlayerBm player, Vector3 gazeForward, long now)
    {
        if (_readEvade == null || now < evadeCooldownUntil) return;
        float stickRight = 0f, stickForward = 0f;
        uint clicks = 0;
        if (_readEvade(&stickRight, &stickForward, &clicks) == 0) return;

        uint risingEdge = clicks & ~prevStickClicks;
        prevStickClicks = clicks;
        if (risingEdge == 0) return;

        Vector2 stick = new(stickRight, stickForward);
        if (stick.LengthSquared() < 0.25f * 0.25f)
            stick = new Vector2(0f, -1f);
        else
            stick = Vector2.Normalize(stick);

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < 0.001f) return;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        Vector2 world2D = fwd * stick.Y + right * stick.X;
        evadeDir = new Vector3(world2D.X, world2D.Y, 0f);
        evadeRemaining = EvadeDistance;
        evadeCooldownUntil = now + EvadeCooldownMs;
        leapTarget = null;
        Debug.Log($"AKVR Freeflow evade stick=({stick.X:F2},{stick.Y:F2})");
    }

    private static void StepDash(RPawnPlayerBm player, Vector3 dir, ref float remaining, float step)
    {
        float moveAmt = MathF.Min(remaining, step);
        if (moveAmt < 0.5f) { remaining = 0f; return; }
        Vector3 origin = player.Location;
        Vector3 move = dir * moveAmt;
        Vector3 goal = origin + move;
        if (!player.FastTrace(goal + Vector3.UnitZ * 42f, origin + Vector3.UnitZ * 42f, new Vector3(12f, 12f, 16f), false) ||
            player.FastTrace(goal - Vector3.UnitZ * 120f, goal + Vector3.UnitZ * 20f))
        {
            remaining = 0f;
            return;
        }
        player.Move(move);
        remaining -= moveAmt;
    }

    private static bool ValidTarget(RPawnVillain? enemy) =>
        enemy is { IsValid: true, bDeleteMe: false, Health: > 0, bHostile: true,
            bIsValidCombatant: true, bCanBeHitInCombat: true, Physics: Actor.EPhysics.PHYS_Walking } &&
        !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable();

    private static bool HasAnyCounterThreat(RBMCombatManager manager, RPawnPlayerBm player)
    {
        var list = manager.UniqueCombatantList;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (ValidTarget(enemy) && CounterIndicators.Eligible(enemy!, player)) return true;
        }
        return false;
    }

    private static RPawnVillain? FindGazeTarget(RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 eye, Vector3 gazeForward)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? best = null;
        float bestScore = float.PositiveInfinity;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy)) continue;
            Vector3 chest = enemy.Location + Vector3.UnitZ * 18f;
            float score = FreeflowContact.ScoreGazeTarget(eye, gazeForward, chest, MaxLeapRange, MaxLockOnAngleDeg);
            if (score >= bestScore) continue;
            if (!player.FastTrace(chest, eye)) continue;
            bestScore = score;
            best = enemy;
        }
        return best;
    }

    private static RPawnVillain? FindClosestInFront(RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 eye, Vector3 gazeForward)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? best = null;
        float bestScore = float.PositiveInfinity;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy)) continue;
            Vector3 chest = enemy.Location + Vector3.UnitZ * 18f;
            float score = FreeflowContact.ScoreGazeTarget(eye, gazeForward, chest, 260f, 55f);
            if (score >= bestScore) continue;
            if (!player.FastTrace(chest, eye)) continue;
            bestScore = score;
            best = enemy;
        }
        return best;
    }

    private bool ApplyHit(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain enemy,
        int handSide, bool counter, bool critical, bool isSwing, bool isHead, float damage, bool allowKo, Vector3 contact, long now, out bool isKo)
    {
        isKo = false;
        if (!ValidTarget(enemy)) return false;
        var heading = enemy.Location - player.Location;
        heading.Z = 0;
        if (heading.LengthSquared() < 1f) heading = Vector3.UnitX;
        heading = Vector3.Normalize(heading);

        // Non-lethal combo protection: keep the enemy standing at >= 1 HP until the combination finisher!
        float effectiveDamage = damage;
        if (!allowKo)
        {
            if (enemy.Health <= 2) enemy.Health = 3;
            effectiveDamage = MathF.Min(damage, MathF.Max(1f, enemy.Health - 2f));
        }

        var hit = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
        hit.Attacker = player;
        // CRITICAL: Use Arkham Knight's Beatdown damage types for non-finisher combo hits so the enemy
        // STAYS STANDING right in front of you instead of falling to the ground mid-combo!
        // Only the final Finisher beat (allowKo == true) uses a lethal knockdown/KO damage type!
        if (counter)
        {
            hit.DamageType = RDmgType_Counter.StaticClass();
        }
        else if (allowKo)
        {
            hit.DamageType = critical
                ? RDmgType_BeatDownCriticalEnd.StaticClass()
                : RDmgType_BeatDownEnd.StaticClass();
        }
        else
        {
            hit.DamageType = comboStep == 0
                ? RDmgType_BeatDownStart.StaticClass()
                : RDmgType_BeatDown.StaticClass();
        }
        hit.DamageAmount = effectiveDamage;
        hit.bCanBeBlocked = false;
        hit.bIgnoreBatmanAttackMove = true;
        hit.HitReactionHeading = heading;

        int comboBefore = pc.GetComboLength();
        var result = enemy.DamagedBy(hit);
        string handLabel = handSide == 0 ? "L" : "R";
        Debug.Log($"AKVR tracked {(counter ? "counter" : critical ? "CRITICAL strike" : "strike")} hand={handLabel} dmg={damage:F1} target={enemy.Ptr} result={result}");

        bool landed = result == RPawnCombat.DamageResult.DMG_Hit || result == RPawnCombat.DamageResult.DMG_KO;
        if (!landed) return false;

        isKo = result == RPawnCombat.DamageResult.DMG_KO;

        try
        {
            if (counter) player.PlaySound_Block();
            player.PlaySound_Impact(
                Villain: enemy,
                bIsStrike: !counter,
                bFinishingBlow: isKo,
                bIsHeadImpact: isHead || critical,
                bIsPunch: true,
                bIsStrong: critical || isKo || isSwing || isHead,
                bIsBlocked: false,
                bCanEmote: true,
                bIsQuick: !critical && !isKo,
                bPlayerAttacked: false,
                bForceEmote: critical || isKo);
        }
        catch (Exception) { }

        try
        {
            var impactPs = player.GetImpactPS(result, enemy, critical || isKo, critical, Math.Max(1, pc.GetComboLength()));
            if (impactPs is { IsValid: true })
            {
                var dirRot = new Rotator
                {
                    Pitch = 0f,
                    Yaw = MathF.Atan2(heading.Y, heading.X) * (180f / MathF.PI),
                    Roll = 0f
                };
                var bone = new FName(isHead ? "Bip01-Head" : "Bip01-Spine2");
                player.SpawnHitParticles(enemy, bone, dirRot, impactPs, handSide == 0, default, default);
            }
        }
        catch (Exception) { }

        int inc = critical ? 2 : 1;
        if (pc.GetComboLength() < comboBefore + inc)
            pc.IncCombo(enemy, inc - Math.Max(0, pc.GetComboLength() - comboBefore), 1);

        flash = contact;
        flashStartedAt = now;
        flashStyle = counter
            ? CounterIndicators.HitStyleCounter
            : (critical || isKo ? CounterIndicators.HitStyleCritical : CounterIndicators.HitStyleNormal);
        return true;
    }

    private static bool IsGestureTowardCounterThreat(RBMCombatManager manager, RPawnPlayerBm player,
        Vector3 eye, Vector3 gazeForward, Vector3 hand, Vector3 travel, Vector3 delta, float radius)
    {
        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < 0.001f) return false;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        float handLat = hand.X * right.X + hand.Y * right.Y;
        float handFwd = hand.X * fwd.X + hand.Y * fwd.Y;
        float travelLat = travel.X * right.X + travel.Y * right.Y;
        float travelFwd = travel.X * fwd.X + travel.Y * fwd.Y;

        var list = manager.UniqueCombatantList;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy) || !CounterIndicators.Eligible(enemy!, player)) continue;
            Vector3 toEnemy = enemy!.Location - eye;

            // Reaching/swinging deliberately toward the counter threat's direction (front, side, or rear).
            if (travel.LengthSquared() >= 0.14f * 0.14f && CombatHandMotion.PointsAt(travel, toEnemy))
                return true;

            // Deliberate sideways reach matching the side of an off-screen attacker (left or right).
            float enemyLat = toEnemy.X * right.X + toEnemy.Y * right.Y;
            bool sameSide = (enemyLat > 20f && travelLat > 0.12f) ||
                            (enemyLat < -20f && travelLat < -0.12f);
            if (sameSide && MathF.Abs(travelLat) > MathF.Abs(travelFwd) * 0.65f)
                return true;

            // Deliberate upward block/parry gesture in front of face when an enemy is actively swinging.
            if (hand.Z >= -0.18f && travel.Z >= 0.14f && handFwd >= 0.15f)
                return true;
        }
        return false;
    }

    private bool TryCounter(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 hand, Vector3 eye, float gazeYawDeg, int handSide, long now)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? alignedBest = null;
        float alignedDistSq = float.PositiveInfinity;
        RPawnVillain? closestBest = null;
        float closestDistSq = float.PositiveInfinity;

        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy) || !CounterIndicators.Eligible(enemy, player)) continue;
            Vector3 toEnemy = enemy.Location - eye;
            float distSq = toEnemy.LengthSquared();
            if (distSq < closestDistSq)
            {
                closestDistSq = distSq;
                closestBest = enemy;
            }
            if (CombatHandMotion.PointsAt(hand, toEnemy) && distSq < alignedDistSq)
            {
                alignedDistSq = distSq;
                alignedBest = enemy;
            }
        }

        var best = alignedBest ?? closestBest;
        if (best?.CombatMove is not { IsValid: true } move) return false;
        Debug.Log($"AKVR parry/counter hand={(handSide == 0 ? "L" : "R")} aligned={alignedBest != null} dist={MathF.Sqrt(alignedBest != null ? alignedDistSq : closestDistSq):F0}uu target={best.Ptr}");

        bool countered = false;
        bool isKo = false;
        if (move is RCombatMove_VillainSimultaneousAttack group)
        {
            var villains = group.VillainList;
            for (int i = 0; i < villains.Count; ++i)
            {
                var entry = villains[i];
                if (entry.Pawn?.Ptr != best.Ptr || !entry.bCanCounter || entry.bCountered) continue;
                entry.bCountered = true;
                villains[i] = entry;
                group.IncCountered();
                countered = ApplyHit(pc, player, best, handSide, counter: true, critical: false, isSwing: false, isHead: false,
                    6f, allowKo: true, best.Location + Vector3.UnitZ * 26f, now, out isKo);
                break;
            }
        }
        else if (move is RCombatMove_VillainAttack attack)
        {
            attack.MoveCountered();
            ApplyHit(pc, player, best, handSide, counter: true, critical: false, isSwing: false, isHead: false,
                6f, allowKo: true, best.Location + Vector3.UnitZ * 26f, now, out isKo);
            countered = true;
        }

        if (!countered) return false;

        // Turn Batman & VR view yaw to face the parried enemy (matching Arkham Shadow!).
        FaceTargetYaw(pc, player, best, gazeYawDeg);

        // Immediately focus the parried enemy for a follow-up combo if still standing.
        if (!isKo && ValidTarget(best))
        {
            focus = best;
            comboStep = 1;
            comboPattern = nextPatternSeed++ % 6;
            currentStep = FreeflowContact.NextComboStep(1, handSide, best.IsStunned(), comboPattern);
            promptShownAt = now;
            comboEnds = now + ComboWindowMs;
        }
        else
        {
            focus = null;
            currentStep = default;
            comboStep = 0;
        }

        return true;
    }

    private static void FaceTargetYaw(RPlayerControllerCombat pc, RPawnPlayerBm player,
        RPawnVillain target, float currentGazeYawDeg)
    {
        Vector3 toTarget = target.Location - player.Location;
        toTarget.Z = 0f;
        if (toTarget.LengthSquared() < 1f) return;
        float targetYawDeg = MathF.Atan2(toTarget.Y, toTarget.X) * (180f / MathF.PI);
        float deltaDeg = targetYawDeg - currentGazeYawDeg;
        while (deltaDeg > 180f) deltaDeg -= 360f;
        while (deltaDeg < -180f) deltaDeg += 360f;
        if (MathF.Abs(deltaDeg) < 12f) return; // Already facing them

        var pcRot = pc.Rotation;
        pcRot.Yaw += deltaDeg;
        pc.SetRotation(pcRot);

        player.SetYawRadians(targetYawDeg * (MathF.PI / 180f));
        var desiredRot = player.DesiredRotation;
        desiredRot.Yaw = targetYawDeg;
        player.DesiredRotation = desiredRot;
    }
}
