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

    // Tracks enemies recently Cape-Stunned by CapeStunSweep (5s Beatdown eligibility window)
    private static readonly nint[] _stunnedPtrs = new nint[8];
    private static readonly long[] _stunnedUntil = new long[8];
    private static int _stunnedNext;
    private static nint _pendingStunCancelPtr;

    internal static void MarkCapeStunned(nint enemyPtr, long now)
    {
        _pendingStunCancelPtr = enemyPtr;
        for (int i = 0; i < _stunnedPtrs.Length; ++i)
        {
            if (_stunnedPtrs[i] == enemyPtr) { _stunnedUntil[i] = now + 5000; return; }
        }
        int slot = _stunnedNext++ % _stunnedPtrs.Length;
        _stunnedPtrs[slot] = enemyPtr;
        _stunnedUntil[slot] = now + 5000;
    }

    private static bool IsBeatdownEligible(RPawnVillain target, long now)
    {
        if (target.IsStunned()) return true;
        for (int i = 0; i < _stunnedPtrs.Length; ++i)
        {
            if (_stunnedPtrs[i] == target.Ptr && now <= _stunnedUntil[i]) return true;
        }
        return false;
    }

    private static void ClearCapeStunned(nint enemyPtr)
    {
        for (int i = 0; i < _stunnedPtrs.Length; ++i)
            if (_stunnedPtrs[i] == enemyPtr) _stunnedUntil[i] = 0;
    }

    // Exact Arkham Shadow Freeflow tuning adapted to UE3 character scale (100 uu = 1 meter, capsules ~35uu each)
    private const float MaxLeapRange = 920f;         // 9.2m Punch-To acquisition range
    private const float PunchToStandoff = 102f;      // 1.02m center-to-center sweet spot (clear view + natural arm's reach!)
    private const float MaxLockOnAngleDeg = 34f;     // Matches Arkham Shadow IN_VIEW_ANGLE = 34 deg
    private const float MeleeInstantRange = 136f;    // Within 1.36m hits immediately; further leaps once to 1.02m standoff
    private const float MaxStrikeReach = 195f;       // Hard melee reach cap — NEVER land a punch from 2m+ away!
    private const float LeapSpeedUuPerMs = 7.2f;     // ~72 m/s snappy Arkham Shadow leap-in (~0.10s)
    private const long LeapMaxDurationMs = 280;
    private const long ComboWindowMs = 2400;         // CheckTimeout 1.5s-2.4s
    private const long HitFlashMs = 380;
    private const float EvadeDistance = 210f;        // 2.1m directional evade dash
    private const float EvadeSpeedUuPerMs = 1.6f;
    private const long EvadeCooldownMs = 420;
    private const float HitSlideDistance = 105f;     // 1.05m smooth Arkham Shadow knockback slide on taking a hit
    private const float HitSlideMaxSpeedUuPerMs = 0.56f;
    private const float OffscreenHitFaceDeg = 34f;   // Face attacker automatically if hit from outside +-34 deg FOV

    private enum LeapResult { Moving, Arrived, Blocked }

    private readonly CombatHandMotion[] hands = new CombatHandMotion[2];
    private readonly long[] sampled = new long[2];

    // Target lock-on & combo state
    private RPawnVillain? gazeTarget;
    private RPawnVillain? focus;
    private ComboPromptStep currentStep;
    private int comboStep;
    private int comboPattern;
    private bool inBeatdown;
    private long promptShownAt, comboEnds;

    // Freeflow leap (teleport dash to target on opener, combo follow-up, or target-switch)
    private RPawnVillain? leapTarget;
    private ComboPromptStep leapStep;
    private bool leapIsOpener;
    private int leapHand;
    private float leapPeakSpeed;
    private bool leapApproachOnly;
    private Vector3 leapSwingDir;
    private Vector3 leapHandWorld;
    private bool leapHasHandWorld;
    private long leapUntil;
    private long counterCooldownUntil;
    private long lastTickMs;

    // Evade / Redirect, OpenXR Haptics, and native VR camera yaw snap bridges
    private delegate* unmanaged<float*, float*, uint*, int> _readEvade;
    private delegate* unmanaged<uint, float, float, float, void> _haptic;
    private delegate* unmanaged<float, void> _turnYaw;
    private uint prevStickClicks;
    private Vector3 evadeDir;
    private float evadeRemaining;
    private long evadeCooldownUntil;

    // Arkham Shadow 1-to-1 player hit reaction (face off-screen attacker + boundary-safe backward slide, zero torso tilt)
    private Vector3 hitSlideDir;
    private float hitSlideRemaining;
    private float hitSlideTotal;
    private long hitSlideLockUntil;
    private nint lastHitMovePtr;
    private int lastPlayerHealth;
    private long hitReactionCooldownUntil;

    // Impact flash animation feedback
    private Vector3 flash;
    private Vector3 flashDir;
    private long flashStartedAt;
    private int flashStyle;

    private nint owner;
    private RPawnPlayerBm? hiddenMeshPawn;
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
        {
            _readEvade = (delegate* unmanaged<float*, float*, uint*, int>)GetProcAddress(module, "akvr_combat_evade_read");
            _haptic = (delegate* unmanaged<uint, float, float, float, void>)GetProcAddress(module, "akvr_combat_haptic");
            _turnYaw = (delegate* unmanaged<float, void>)GetProcAddress(module, "akvr_combat_turn_yaw_deg");
        }
    }

    private void PulseHaptic(uint handMask, float amplitude, float durationSec, float freqHz)
    {
        if (_haptic != null) _haptic(handMask, amplitude, durationSec, freqHz);
    }

    public override void OnEnterMenu() => Reset();
    public override void OnUnload() => Reset();
    public override void OnEnterGame()
    {
        fault = false;
        Reset();
    }

    private void RestoreHiddenMesh()
    {
        if (hiddenMeshPawn is { IsValid: true, Mesh: { IsValid: true } mesh })
        {
            try { mesh.SetHidden(false); } catch (Exception) { }
        }
        hiddenMeshPawn = null;
    }

    private void Reset()
    {
        RestoreHiddenMesh();
        owner = 0;
        Array.Clear(hands);
        Array.Clear(sampled);
        gazeTarget = focus = leapTarget = null;
        currentStep = default;
        leapStep = default;
        leapIsOpener = false;
        inBeatdown = false;
        comboStep = 0;
        promptShownAt = comboEnds = flashStartedAt = leapUntil = counterCooldownUntil = 0;
        evadeRemaining = 0f;
        hitSlideRemaining = 0f;
        hitSlideTotal = 0f;
        hitSlideLockUntil = 0;
        lastHitMovePtr = 0;
        lastPlayerHealth = 0;
        hitReactionCooldownUntil = 0;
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

            // 0. Arkham Shadow 1-to-1 Player Hit Reaction:
            // Intercept RCombatMove_BatmanHit (or combat HP drop) BEFORE its 3rd-person stagger animation can
            // twist or tilt Batman's torso into first-person:
            //  - If hit from off-screen (>= 34 deg), turn to face the attacker cleanly.
            //  - Cancel the native 3rd-person stagger move so the torso & VR arms stay locked in first-person.
            //  - Apply a smooth, decelerating, wall/ledge-safe backward knockback slide.
            HandlePlayerHitReaction(pc, player, manager, ref gazeYawDeg, ref gazeForward, now);
            lastPlayerHealth = player.Health;

            // Prevent ANY native combat move (BatmanHit, Redirect, Evade, Stumble, etc.) from twisting Batman's torso
            // into the HMD or tilting the internal camera roll (which tilts/hides native counter indicators)!
            string moveClass = player.CombatMove is { IsValid: true } cm ? (cm.Class?.Name.ToString() ?? "") : "";
            bool isNativeVault = moveClass.Contains("Redirect", StringComparison.OrdinalIgnoreCase) ||
                moveClass.Contains("Evade", StringComparison.OrdinalIgnoreCase);
            if (player.CombatMove != null || player.RemovingCombatMove != null || hitSlideRemaining > 0f || now < hitSlideLockUntil)
            {
                player.bLockDesiredRotation = false;
                player.bDesiredRotationSet = false;
                player.SetYawRadians(gazeYawDeg * (MathF.PI / 180f));
                var desiredRot = player.DesiredRotation;
                desiredRot.Yaw = gazeYawDeg;
                desiredRot.Pitch = 0f;
                desiredRot.Roll = 0f;
                player.DesiredRotation = desiredRot;
            }
            var pcRotNow = pc.Rotation;
            if (MathF.Abs(pcRotNow.Roll) > 0.5f)
            {
                pcRotNow.Roll = 0f;
                pc.SetRotation(pcRotNow);
            }
            if (isNativeVault)
            {
                if (hiddenMeshPawn?.Ptr != player.Ptr && player.Mesh is { IsValid: true } mesh)
                {
                    try { mesh.SetHidden(true); hiddenMeshPawn = player; } catch (Exception) { }
                }
            }
            else if (hiddenMeshPawn != null)
            {
                RestoreHiddenMesh();
                // Snap Batman's torso cleanly back to the HMD heading on landing so the body NEVER faces the camera!
                player.bLockDesiredRotation = false;
                player.bDesiredRotationSet = false;
                player.SetYawRadians(gazeYawDeg * (MathF.PI / 180f));
                var desiredRot = player.DesiredRotation;
                desiredRot.Yaw = gazeYawDeg;
                desiredRot.Pitch = 0f;
                desiredRot.Roll = 0f;
                player.DesiredRotation = desiredRot;
            }

            // If the player just Cape-Stunned an enemy, cancel any active regular hit mark on them so they show
            // the Punch-To Reticle and transition cleanly into the 5->4->3->2->1 Beatdown sequence!
            if (_pendingStunCancelPtr != 0)
            {
                nint stunnedPtr = _pendingStunCancelPtr;
                _pendingStunCancelPtr = 0;
                if (focus != null && focus.Ptr == stunnedPtr)
                {
                    focus = null;
                    currentStep = default;
                    comboStep = 0;
                    inBeatdown = false;
                }
            }

            // Expire combo prompt if window elapsed, target defeated, or enemy moved far out of combo range.
            // Never prematurely drop focus right after a hit-reaction stagger or native combo counter dip!
            bool focusTooFar = ValidTarget(focus) && leapTarget == null &&
                now - promptShownAt > 650 &&
                HorizontalDistSq(player.Location, focus!.Location) > 480f * 480f;
            if (now >= comboEnds || !ValidTarget(focus) || focusTooFar)
            {
                focus = null;
                currentStep = default;
                comboStep = 0;
                inBeatdown = false;
            }

            // 1. Update gaze raycast lock-on target (shows Arkham Shadow Punch-To Reticle — including on Cape-Stunned enemies!).
            gazeTarget = FindGazeTarget(player, manager, eye, gazeForward);

            bool anyCounterWindow = HasAnyCounterThreat(manager, player);

            // 2. Process active knockback hit-slide or directional Evade / Redirect dash.
            if (hitSlideRemaining > 0f)
            {
                StepHitSlide(player, hitSlideDir, ref hitSlideRemaining, hitSlideTotal, dt);
            }
            else if (evadeRemaining > 0f)
            {
                StepDash(player, evadeDir, ref evadeRemaining, dt * EvadeSpeedUuPerMs);
            }
            else
            {
                TryStartEvade(pc, player, manager, gazeForward, now);
            }

            // 3. Process active Freeflow Leap (teleport-dash to target on opener, combo follow-up, or target-switch).
            if (leapTarget != null)
            {
                if (now >= leapUntil || !ValidTarget(leapTarget))
                {
                    if (ValidTarget(leapTarget))
                        Debug.Log($"AKVR Freeflow leap timeout dist={MathF.Sqrt(HorizontalDistSq(player.Location, leapTarget!.Location)):F0}uu");
                    leapTarget = null;
                }
                else
                {
                    var leapState = StepLeapToTarget(player, leapTarget, dt);
                    if (leapState == LeapResult.Arrived)
                    {
                        var landed = leapTarget;
                        int handUsed = leapHand;
                        float speedUsed = leapPeakSpeed;
                        var stepUsed = leapStep;
                        bool openerUsed = leapIsOpener;
                        bool approachOnly = leapApproachOnly;
                        var swingDirUsed = leapSwingDir;
                        var handWorldUsed = leapHandWorld;
                        bool hasHandWorldUsed = leapHasHandWorld;
                        leapTarget = null;
                        leapApproachOnly = false;
                        FaceTargetYaw(pc, player, landed, gazeYawDeg, minDeltaDeg: 14f);
                        if (approachOnly)
                        {
                            // Arkham Shadow Punch-To arrival:
                            // - If the target was Cape-Stunned -> enter 1-to-1 Beatdown Countdown (5 -> 4 -> 3 -> 2 -> 1 -> Explosive Finisher)!
                            // - Otherwise -> present a non-repeating random Arkham Shadow combo sequence!
                            focus = landed;
                            comboStep = 1;
                            inBeatdown = IsBeatdownEligible(landed, now);
                            if (inBeatdown) ClearCapeStunned(landed.Ptr);
                            comboPattern = inBeatdown ? 0 : FreeflowContact.PickNextPattern(comboPattern, 6);
                            currentStep = FreeflowContact.NextComboStep(1, handUsed, inBeatdown, comboPattern);
                            promptShownAt = now;
                            comboEnds = now + (inBeatdown ? 2800L : ComboWindowMs);
                            Debug.Log($"AKVR Punch-To approach arrived -> {(inBeatdown ? "BEATDOWN 5-4-3-2-1" : $"pat={comboPattern} prompt={currentStep.Prompt}")}");
                        }
                        else
                        {
                            ExecuteRhythmStrike(pc, player, landed, handUsed, speedUsed, stepUsed, isOpener: openerUsed,
                                swingDirUsed, handWorldUsed, hasHandWorldUsed, now);
                        }
                    }
                    else if (leapState == LeapResult.Blocked)
                    {
                        Debug.Log($"AKVR Freeflow leap blocked dist={MathF.Sqrt(HorizontalDistSq(player.Location, leapTarget.Location)):F0}uu (strike cancelled)");
                        leapTarget = null;
                    }
                }
            }

            // 4. Sample BOTH tracked VR hands in HMD-LOCAL coordinates (+X=forward, +Y=right, +Z=up)!
            // Rotating with the right stick or walking with the left stick produces 0.000 m/s fake velocity in HMD-local space!
            bool acted = false;
            int trackedHands = 0;
            bool expectSwing = currentStep.Prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight
                or StrikePrompt.Uppercut or StrikePrompt.HammerDown;
            bool rapidFlurry = currentStep.Prompt == StrikePrompt.Flurry;

            Span<bool> handValid = stackalloc bool[2];
            Span<Vector3> handLocal = stackalloc Vector3[2];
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
                handLocal[(int)side] = WorldOffsetToHmdLocal(hand, gazeForward);
                handWorld[(int)side] = worldPos;
                handGrip[(int)side] = grip;
                handStroke[(int)side] = hands[side].Sample(now, generation, handLocal[(int)side], grip, index, expectSwing, anyCounterWindow, rapidFlurry);
            }

            // PASS 1 (OFF-SCREEN PARRY): Lateral reach >= 0.41m toward an off-screen attacker (closed fist or open hand).
            // Never conflicts with forward punches at your focused enemy!
            if (anyCounterWindow && now >= counterCooldownUntil)
            {
                for (int side = 0; side < 2 && !acted; ++side)
                {
                    if (!handValid[side]) continue;
                    var counterTarget = FindShadowCounterTarget(manager, player, eye, gazeForward,
                        handLocal[side], hands[side].CounterAccumulatedTravel, offscreenOnly: true);
                    if (counterTarget != null)
                    {
                        acted = ExecuteShadowCounter(pc, player, counterTarget, eye, gazeYawDeg, side, now);
                        if (acted)
                        {
                            hands[0].ResetCounterAccumulation();
                            hands[1].ResetCounterAccumulation();
                            leapTarget = null;
                            counterCooldownUntil = now + 260;
                        }
                    }
                }
            }

            // PASS 2 (INTENTIONAL COMBO HIT ON FOCUSED ENEMY):
            // Wait a brief inter-beat grace (115ms normal, 45ms for Cape-Stun Beatdown rapid alternating punches!)
            long promptGraceMs = rapidFlurry ? 45L : 115L;
            if (!acted && leapTarget == null && now >= counterCooldownUntil &&
                now - promptShownAt >= promptGraceMs &&
                ValidTarget(focus) && currentStep.Prompt != StrikePrompt.None &&
                !CounterIndicators.Eligible(focus!, player))
            {
                bool isDirectional = currentStep.Prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight
                    or StrikePrompt.Uppercut or StrikePrompt.HammerDown;
                Vector3 toFocus = focus!.Location - player.Location;
                toFocus.Z = 0;

                if (toFocus.LengthSquared() <= MaxLeapRange * MaxLeapRange)
                {
                    for (uint side = 0; side < 2 && !acted; ++side)
                    {
                        if (!handValid[(int)side]) continue;
                        string handLabel = side == 0 ? "L" : "R";

                        if (isDirectional)
                        {
                            // Wind-up-proof directional arrow matching in HMD-local space:
                            // ONLY fires on deliberate whip >= 1.35 m/s over >= 0.11m in the EXACT arrow direction!
                            if (hands[side].TryMatchDirectionalArrow(now, currentStep.Prompt, Vector3.UnitX,
                                out var arrowTravel, out float arrowSpeed))
                            {
                                Vector3 worldTravel = HmdLocalToWorld(arrowTravel, gazeForward);
                                Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                                Debug.Log($"AKVR arrow punch hand={handLabel} prompt={currentStep.Prompt} speed={arrowSpeed:F2}");
                                StartLeapOrInstantStrike(pc, player, focus, (int)side, arrowSpeed, currentStep, isOpener: false,
                                    swingDir, handWorld[(int)side], hasHandWorld: true, now);
                                acted = true;
                            }
                            continue;
                        }

                        // Single circle (RequireZoneHand == false): EITHER hand can punch at the circle!
                        // Alternating 3-hit chain (RequireZoneHand == true): Lower-Left (L) -> Mid-Right (R) -> Upper-Left/Head (L)!
                        bool zoneHandAllowed = !currentStep.RequireZoneHand || currentStep.Zone switch
                        {
                            StrikeZone.LeftChest => side == 0,
                            StrikeZone.RightChest => side == 1,
                            StrikeZone.Head => side == 0,
                            _ => true,
                        };
                        float directRadius = rapidFlurry ? 36f : 26f;
                        bool directFistHit = HasActivePromptPos &&
                            Vector3.DistanceSquared(handWorld[(int)side], ActivePromptWorldPos) <= directRadius * directRadius;

                        // Direct physical fist-through-circle hit (either hand: alternating OR continuous same-hand during Beatdown!)
                        if (zoneHandAllowed && directFistHit && handStroke[(int)side] != CombatStroke.Strike &&
                            hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out var directTravel, out float directSpeed, rapidFlurry))
                        {
                            Vector3 worldTravel = HmdLocalToWorld(directTravel, gazeForward);
                            Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                            Debug.Log($"AKVR direct circle hit hand={handLabel} speed={directSpeed:F2} prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
                            StartLeapOrInstantStrike(pc, player, focus, (int)side, directSpeed, currentStep, isOpener: false,
                                swingDir, handWorld[(int)side], hasHandWorld: true, now);
                            acted = true;
                            continue;
                        }

                        if (handStroke[(int)side] != CombatStroke.Strike) continue;
                        bool dirMatched = CombatHandMotion.MatchesPromptTravel(currentStep.Prompt, hands[side].StrokeTravel, Vector3.UnitX, side);
                        bool locMatched = directFistHit || (HasActivePromptPos &&
                            CombatHandMotion.PassesLocationCheck(eye, ActivePromptWorldPos, handWorld[(int)side], currentStep.Prompt));
                        if ((zoneHandAllowed || directFistHit) && dirMatched && (!HasActivePromptPos || locMatched))
                        {
                            PunchDirection dir = CombatHandMotion.ClassifyPunch(hands[side].StrokeTravel, Vector3.UnitX, side);
                            float speed = hands[side].PeakSpeed;
                            Vector3 worldTravel = HmdLocalToWorld(hands[side].StrokeTravel, gazeForward);
                            Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                            Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} loc={locMatched} matched prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
                            StartLeapOrInstantStrike(pc, player, focus, (int)side, speed, currentStep, isOpener: false,
                                swingDir, handWorld[(int)side], hasHandWorld: true, now);
                            acted = true;
                        }
                    }
                }
            }

            // PASS 3 (ON-SCREEN PARRY — closed fist OR open hand):
            // Fires when you reach/block toward an on-screen attacker instead of hitting a focused combo prompt!
            if (!acted && anyCounterWindow && now >= counterCooldownUntil)
            {
                for (int side = 0; side < 2 && !acted; ++side)
                {
                    if (!handValid[side]) continue;
                    var counterTarget = FindShadowCounterTarget(manager, player, eye, gazeForward,
                        handLocal[side], hands[side].CounterAccumulatedTravel, offscreenOnly: false);
                    if (counterTarget != null)
                    {
                        acted = ExecuteShadowCounter(pc, player, counterTarget, eye, gazeYawDeg, side, now);
                        if (acted)
                        {
                            hands[0].ResetCounterAccumulation();
                            hands[1].ResetCounterAccumulation();
                            leapTarget = null;
                            counterCooldownUntil = now + 260;
                        }
                    }
                }
            }

            // PASS 4 (OPENER / TARGET-SWITCH STRIKES):
            if (!acted && leapTarget == null && now >= counterCooldownUntil)
            {
                for (uint side = 0; side < 2 && !acted; ++side)
                {
                    if (!handValid[(int)side] || handStroke[(int)side] != CombatStroke.Strike) continue;

                    PunchDirection dir = CombatHandMotion.ClassifyPunch(hands[side].StrokeTravel, Vector3.UnitX, side);
                    float speed = hands[side].PeakSpeed;
                    string handLabel = side == 0 ? "L" : "R";
                    Vector3 worldTravel = HmdLocalToWorld(hands[side].StrokeTravel, gazeForward);

                    // Case A: Mid-combo target switch — looking at a DIFFERENT valid enemy and throwing a straight punch.
                    if (ValidTarget(gazeTarget) && ValidTarget(focus) && gazeTarget!.Ptr != focus!.Ptr &&
                        dir == PunchDirection.Straight)
                    {
                        Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} -> switch target");
                        Vector3 swingDir = ComputeSwingDirection(StrikePrompt.Straight, worldTravel, gazeForward, player, gazeTarget);
                        StartLeapOrInstantStrike(pc, player, gazeTarget, (int)side, speed,
                            new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest), isOpener: true,
                            swingDir, handWorld[(int)side], hasHandWorld: true, now);
                        acted = true;
                        continue;
                    }

                    // Case B: Opener punch toward a NEW gaze-locked target (never bypass an active focus prompt's hand/direction check!)
                    RPawnVillain? openerTarget = gazeTarget ?? FindClosestInFront(player, manager, eye, gazeForward);
                    bool forwardPunch = dir != PunchDirection.None ||
                        CombatHandMotion.MatchesPromptTravel(StrikePrompt.Straight, hands[side].StrokeTravel, Vector3.UnitX, side);
                    if (ValidTarget(openerTarget) && forwardPunch)
                    {
                        bool sameFocusedPrompt = focus != null && openerTarget!.Ptr == focus.Ptr && currentStep.Prompt != StrikePrompt.None;
                        if (sameFocusedPrompt) continue;
                        var stepToRun = new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest);
                        Vector3 swingDir = ComputeSwingDirection(stepToRun.Prompt, worldTravel, gazeForward, player, openerTarget!);
                        Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} -> opener");
                        StartLeapOrInstantStrike(pc, player, openerTarget!, (int)side, speed, stepToRun, isOpener: true,
                            swingDir, handWorld[(int)side], hasHandWorld: true, now);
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
                flashDir,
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
        RPawnVillain target, int handSide, float peakSpeed, ComboPromptStep step, bool isOpener,
        Vector3 swingDir, Vector3 handWorldPos, bool hasHandWorld, long now)
    {
        if (player.StrikeWoosh is { IsValid: true } woosh)
            player.StartAudioEvent(woosh);

        Vector3 delta = target.Location - player.Location;
        delta.Z = 0;
        if (delta.LengthSquared() <= MeleeInstantRange * MeleeInstantRange)
        {
            ExecuteRhythmStrike(pc, player, target, handSide, peakSpeed, step, isOpener, swingDir, handWorldPos, hasHandWorld, now);
            return;
        }
        // PunchTo_Far haptic (100ms, 0.75 amplitude from feedback.md) for leaps > 2m
        if (delta.LengthSquared() > 200f * 200f)
            PulseHaptic(1u << handSide, 0.75f, 0.10f, 100f);

        leapTarget = target;
        leapStep = step;
        leapIsOpener = isOpener;
        // Cape-Stunned enemy (> 1.36m) OR far Punch-To (> 2.4m): zip right in front of them and pop the Beatdown/Combo sequence!
        leapApproachOnly = isOpener && (IsBeatdownEligible(target, now) || delta.LengthSquared() > 240f * 240f);
        leapHand = handSide;
        leapPeakSpeed = peakSpeed;
        leapSwingDir = swingDir;
        leapHandWorld = handWorldPos;
        leapHasHandWorld = hasHandWorld;
        leapUntil = now + LeapMaxDurationMs;
        Debug.Log($"AKVR Freeflow leap -> target={target.Ptr} dist={delta.Length():F0}uu opener={isOpener} approachOnly={leapApproachOnly}");
    }

    private static Vector3 ComputeSwingDirection(StrikePrompt prompt, Vector3 strokeTravel,
        Vector3 gazeForward, RPawnPlayerBm player, RPawnVillain target)
    {
        Vector3 fwd = new(gazeForward.X, gazeForward.Y, 0f);
        if (fwd.LengthSquared() < 0.001f)
        {
            fwd = target.Location - player.Location;
            fwd.Z = 0f;
        }
        fwd = fwd.LengthSquared() > 0.001f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        Vector3 right = Vector3.Normalize(new Vector3(-fwd.Y, fwd.X, 0f));

        return prompt switch
        {
            // SwingLeft (>>): swings left-to-right across the enemy's jaw -> throws enemy to the RIGHT!
            StrikePrompt.SwingLeft => Vector3.Normalize(fwd * 0.40f + right * 0.92f),
            // SwingRight (<<): swings right-to-left across the enemy's jaw -> throws enemy to the LEFT!
            StrikePrompt.SwingRight => Vector3.Normalize(fwd * 0.40f - right * 0.92f),
            // Uppercut (^^): launches enemy upward and back!
            StrikePrompt.Uppercut => Vector3.Normalize(fwd * 0.60f + Vector3.UnitZ * 0.80f),
            // HammerDown (vv): slams enemy downward and forward!
            StrikePrompt.HammerDown => Vector3.Normalize(fwd * 0.72f - Vector3.UnitZ * 0.69f),
            _ => strokeTravel.LengthSquared() > 0.002f ? Vector3.Normalize(strokeTravel) : fwd,
        };
    }

    private static Vector3 ComputeContactPoint(RPawnVillain target, Vector3 handWorldPos, bool hasHandWorld, bool isHead)
    {
        Vector3 bodyAnchor = target.Location + Vector3.UnitZ * (isHead ? 40f : 24f);
        if (!hasHandWorld) return bodyAnchor;
        Vector3 fromBody = handWorldPos - bodyAnchor;
        float dist = fromBody.Length();
        if (dist < 1f) return bodyAnchor;
        // Place VFX right at the actual fist contact point clamped to the enemy's surface (<= 34uu from anchor)
        return dist <= 34f ? handWorldPos : bodyAnchor + (fromBody / dist) * 34f;
    }

    private static float HorizontalDistSq(Vector3 a, Vector3 b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return dx * dx + dy * dy;
    }

    // Moves Batman along a horizontal direction in safe <=40uu swept chunks using UE3's native
    // Actor.Move collision/sliding (never box-FastTrace that false-positives on curbs/actors).
    private static bool MoveSafeChunks(RPawnPlayerBm player, Vector3 dir, float totalDist, out float movedTotal)
    {
        movedTotal = 0f;
        float remaining = totalDist;
        while (remaining > 1f)
        {
            float chunk = MathF.Min(remaining, 40f);
            Vector3 origin = player.Location;
            Vector3 move = dir * chunk;
            Vector3 goal = origin + move;

            // Only abort for a deep abyss (> 2.4m drop with no floor underneath).
            if (player.FastTrace(goal - Vector3.UnitZ * 240f, goal + Vector3.UnitZ * 40f))
                return false;

            player.Move(move);
            float moved = MathF.Sqrt(HorizontalDistSq(origin, player.Location));
            if (moved < chunk * 0.15f)
            {
                // Retry with a 22uu step-up for curbs, stairs, or uneven pavement.
                Vector3 beforeStep = player.Location;
                player.Move(Vector3.UnitZ * 22f);
                player.Move(move);
                player.Move(Vector3.UnitZ * -22f);
                moved = MathF.Sqrt(HorizontalDistSq(origin, player.Location));
                if (moved < 2.5f)
                {
                    if (player.Location.Z > beforeStep.Z + 1f)
                        player.Move(Vector3.UnitZ * (beforeStep.Z - player.Location.Z));
                    return false;
                }
            }
            movedTotal += moved;
            remaining -= chunk;
        }
        return true;
    }

    private static LeapResult StepLeapToTarget(RPawnPlayerBm player, RPawnVillain target, long dtMs)
    {
        Vector3 origin = player.Location;
        Vector3 delta = target.Location - origin;
        if (MathF.Abs(delta.Z) > 160f) return LeapResult.Blocked;
        delta.Z = 0f;
        float dist = delta.Length();
        float stop = MathF.Max(PunchToStandoff, player.GetCollisionRadius() + target.GetCollisionRadius() + 14f);
        if (dist <= stop + 16f) return LeapResult.Arrived;

        float step = MathF.Min(dist - stop, dtMs * LeapSpeedUuPerMs);
        Vector3 dir = delta / dist;
        bool movedCleanly = MoveSafeChunks(player, dir, step, out float moved);

        float rem = MathF.Sqrt(HorizontalDistSq(player.Location, target.Location));
        if (rem <= stop + 32f)
        {
            Debug.Log($"AKVR Freeflow leap arrived dist={rem:F0}uu (step={moved:F0}uu)");
            return LeapResult.Arrived;
        }
        if (!movedCleanly && moved < 4f)
            return rem <= MaxStrikeReach ? LeapResult.Arrived : LeapResult.Blocked;

        return LeapResult.Moving;
    }

    private void ExecuteRhythmStrike(RPlayerControllerCombat pc, RPawnPlayerBm player,
        RPawnVillain target, int handSide, float peakSpeed, ComboPromptStep executedStep, bool isOpener,
        Vector3 swingDir, Vector3 handWorldPos, bool hasHandWorld, long now)
    {
        float strikeDist = MathF.Sqrt(HorizontalDistSq(player.Location, target.Location));
        if (strikeDist > MaxStrikeReach)
        {
            Debug.Log($"AKVR strike skipped: target too far ({strikeDist:F0}uu > {MaxStrikeReach:F0}uu)");
            return;
        }
        bool isFlurry = executedStep.Prompt == StrikePrompt.Flurry;
        bool isFlurryFinisher = isFlurry && executedStep.FlurryRemaining <= 1;
        bool isSwing = executedStep.Prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight;
        bool isUppercut = executedStep.Prompt == StrikePrompt.Uppercut;
        bool isHammer = executedStep.Prompt == StrikePrompt.HammerDown;
        bool critical = !isOpener && (peakSpeed >= CombatHandMotion.CriticalSpeedThreshold || isHammer);
        // ALL directional arrow punches (>>, <<, ^^, vv) and Flurry finishers throw the enemy to the floor
        // in the exact direction you swung your fist (1-to-1 with Arkham Shadow!)
        bool isDirectionalThrow = isSwing || isUppercut || isHammer || isFlurryFinisher;
        bool isHead = executedStep.Zone == StrikeZone.Head || isSwing || isUppercut || isHammer;

        Vector3 impactPos = ComputeContactPoint(target, handWorldPos, hasHandWorld && !isOpener, isHead);

        // Flurry intermediate hits deal light rapid damage so all 3-5 rapid punches land before the finisher!
        float damage = isFlurry && !isFlurryFinisher
            ? 2.5f
            : (isDirectionalThrow || critical ? 9f : 4.5f);

        // Protect the enemy from premature KO during multi-circle chains; allow knockdown/KO on directional arrow throws!
        bool allowKo = isDirectionalThrow || (isOpener && target.Health <= 3);
        if (isDirectionalThrow && target.Health <= 12)
            damage = MathF.Max(damage, target.Health + 8f);

        if (!ApplyHit(pc, player, target, handSide, counter: false, critical, isSwing, isHead,
            damage, allowKo, isDirectionalThrow, isUppercut, swingDir, impactPos, now, out bool isKo))
            return;

        // Drop focus if the enemy was KO'd or thrown to the floor — never show standing prompts on a downed enemy!
        if (!isKo && !isDirectionalThrow && ValidTarget(target))
        {
            if (isOpener || focus == null || focus.Ptr != target.Ptr)
            {
                focus = target;
                comboStep = 1;
                inBeatdown = IsBeatdownEligible(target, now);
                if (inBeatdown) ClearCapeStunned(target.Ptr);
                comboPattern = inBeatdown ? 0 : FreeflowContact.PickNextPattern(comboPattern, 6);
            }
            else
            {
                comboStep++;
            }
            // Keep Beatdown active through all 5->4->3->2->1 hits even if native stun expires mid-flurry!
            bool beatdown = inBeatdown || IsBeatdownEligible(target, now);
            inBeatdown = beatdown;
            currentStep = FreeflowContact.NextComboStep(comboStep, handSide, beatdown, comboPattern);
            promptShownAt = now;
            comboEnds = now + (beatdown ? 2800L : ComboWindowMs);
        }
        else
        {
            focus = null;
            currentStep = default;
            comboStep = 0;
            inBeatdown = false;
        }
    }

    private void TryStartEvade(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 gazeForward, long now)
    {
        if (_readEvade == null || now < evadeCooldownUntil) return;
        float stickRight = 0f, stickForward = 0f;
        uint clicks = 0;
        if (_readEvade(&stickRight, &stickForward, &clicks) == 0) return;

        uint risingEdge = clicks & ~prevStickClicks;
        prevStickClicks = clicks;
        if (risingEdge == 0) return;

        Vector2 stick = new(stickRight, stickForward);
        bool neutralStick = stick.LengthSquared() < 0.25f * 0.25f;
        if (neutralStick)
            stick = new Vector2(0f, -1f);
        else
            stick = Vector2.Normalize(stick);

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < 0.001f) return;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);

        Vector2 world2D = fwd * stick.Y + right * stick.X;

        // Native Arkham Knight Double-Tap-A Redirect / Vault-Over-Enemy!
        // Works on both unblockable chargers AND regular standing enemies when dodging toward them with L3!
        // (Torso mesh hides cleanly during the ~0.45s flip and yaw locks to HMD on landing so the body never faces the camera!)
        RPawnVillain? redirectTarget = FindEvadeRedirectTarget(player, manager, world2D, neutralStick);
        if (redirectTarget != null)
        {
            try
            {
                if (pc.TryRedirect(redirectTarget))
                {
                    evadeCooldownUntil = now + EvadeCooldownMs;
                    leapTarget = null;
                    PulseHaptic(3u, 0.70f, 0.18f, 110f);
                    Debug.Log($"AKVR native Redirect/Vault over enemy={redirectTarget.Ptr} stick=({stick.X:F2},{stick.Y:F2})");
                    return;
                }
            }
            catch (Exception) { }

            // Fallback if native TryRedirect declines an unblockable charger: cancel charge + sidestep cleanly!
            if (IsUnblockableAttack(redirectTarget, player))
            {
                if (redirectTarget.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk)
                {
                    try { atk.MoveCountered(); } catch (Exception) { }
                }
                Vector2 sideDir = Vector2.Normalize(world2D * 0.78f + right * (stick.X >= 0f ? 0.62f : -0.62f));
                evadeDir = new Vector3(sideDir.X, sideDir.Y, 0f);
                evadeRemaining = EvadeDistance * 1.25f;
                evadeCooldownUntil = now + EvadeCooldownMs;
                leapTarget = null;
                PulseHaptic(3u, 0.70f, 0.18f, 110f);
                Debug.Log($"AKVR fallback sidestep-evade past unblockable charger={redirectTarget.Ptr}");
                return;
            }
        }

        evadeDir = new Vector3(world2D.X, world2D.Y, 0f);
        evadeRemaining = EvadeDistance;
        evadeCooldownUntil = now + EvadeCooldownMs;
        leapTarget = null;
        // OnRedirectBegin haptic (0.15s from feedback.md)
        PulseHaptic(3u, 0.55f, 0.15f, 95f);
        Debug.Log($"AKVR Freeflow evade stick=({stick.X:F2},{stick.Y:F2})");
    }

    private static bool IsUnblockableAttack(RPawnVillain enemy, RPawnPlayerBm player) =>
        enemy.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk &&
        atk.Target == player && !atk.bCanCounter && (atk.bCounterIconOn || atk.bCounterPromptOn);

    private static RPawnVillain? FindEvadeRedirectTarget(RPawnPlayerBm player, RBMCombatManager manager,
        Vector2 dodgeDir2D, bool neutralStick)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? bestCharger = null;
        float bestChargerDistSq = float.PositiveInfinity;
        RPawnVillain? bestInDir = null;
        float bestDirDistSq = float.PositiveInfinity;

        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy)) continue;
            Vector2 toEnemy = new(enemy!.Location.X - player.Location.X, enemy.Location.Y - player.Location.Y);
            float distSq = toEnemy.LengthSquared();
            if (distSq < 1f || distSq > 520f * 520f) continue;

            Vector2 dir = toEnemy / MathF.Sqrt(distSq);
            float dot = Vector2.Dot(dir, dodgeDir2D);
            bool unblockable = IsUnblockableAttack(enemy, player);

            // Always prioritize an unblockable charging attacker if dodging toward them (or neutral click when they're rushing you!)
            if (unblockable && (dot >= 0.25f || (neutralStick && distSq <= 420f * 420f)) && distSq < bestChargerDistSq)
            {
                bestChargerDistSq = distSq;
                bestCharger = enemy;
            }
            else if (!neutralStick && dot >= 0.55f && distSq <= 340f * 340f && distSq < bestDirDistSq)
            {
                bestDirDistSq = distSq;
                bestInDir = enemy;
            }
        }
        return bestCharger ?? bestInDir;
    }

    private static void StepDash(RPawnPlayerBm player, Vector3 dir, ref float remaining, float step)
    {
        float moveAmt = MathF.Min(remaining, step);
        if (moveAmt < 0.5f) { remaining = 0f; return; }
        if (!MoveSafeChunks(player, dir, moveAmt, out _))
        {
            remaining = 0f;
            return;
        }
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
        int handSide, bool counter, bool critical, bool isSwing, bool isHead, float damage,
        bool allowKo, bool directionalThrow, bool isUppercut, Vector3 swingDir, Vector3 contact, long now, out bool isKo)
    {
        isKo = false;
        if (!ValidTarget(enemy)) return false;
        Vector3 heading = swingDir.LengthSquared() > 0.01f
            ? new Vector3(swingDir.X, swingDir.Y, 0f)
            : new Vector3(enemy.Location.X - player.Location.X, enemy.Location.Y - player.Location.Y, 0f);
        if (heading.LengthSquared() < 0.001f) heading = Vector3.UnitX;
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
        // CRITICAL: Use Arkham Knight's Beatdown damage types for non-finisher circle hits so the enemy
        // STAYS STANDING right in front of you during 3-hit chains!
        // Use RDmgType_KnockBack (with Impulse + bHeavyHit + HitReactionHeading) for directional arrow punches
        // so the enemy actually gets THROWN TO THE FLOOR in the direction you swung!
        if (counter)
        {
            // Arkham Shadow 1-to-1 parry behavior:
            // - High-HP enemy (allowKo == false): deflect & stagger STANDING right in front of you so rhythm combo markers appear!
            // - Low-HP enemy (allowKo == true): full counter knockdown/KO straight to the floor!
            hit.DamageType = allowKo
                ? RDmgType_Counter.StaticClass()
                : RDmgType_BeatDownStart.StaticClass();
        }
        else if (directionalThrow)
        {
            hit.DamageType = (enemy.Health <= effectiveDamage)
                ? RDmgType_BeatDownCriticalEnd.StaticClass()
                : RDmgType_KnockBack.StaticClass();
            hit.Impulse = new Vector3(heading.X * 580f, heading.Y * 580f, isUppercut ? 380f : 180f);
            hit.bHeavyHit = true;
            hit.bCritical = true;
            hit.bWillKnockOverOtherPawns = true;
            hit.BoneName = new FName(isHead ? "Bip01-Head" : "Bip01-Spine2");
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
        Debug.Log($"AKVR tracked {(counter ? "counter" : critical ? "CRITICAL strike" : "strike")} hand={handLabel} dmg={damage:F1} throw={directionalThrow} target={enemy.Ptr} result={result}");

        bool landed = result == RPawnCombat.DamageResult.DMG_Hit || result == RPawnCombat.DamageResult.DMG_KO;
        if (!landed) return false;

        isKo = result == RPawnCombat.DamageResult.DMG_KO;

        // Directional Throw-to-the-Floor: launch the enemy in the exact direction you swung your fist!
        if (!counter && directionalThrow)
        {
            float horizImpulse = isUppercut ? 220f : 340f;
            float upImpulse = isUppercut ? 240f : 110f;
            enemy.Velocity = new Vector3(heading.X * horizImpulse, heading.Y * horizImpulse, upImpulse);
        }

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

        // Arkham Shadow OpenXR Haptics (feedback.md):
        // Regular = 0.25s, Critical = 0.50s, KO = 0.70s (both hands), Counter = 0.45s
        uint handBit = 1u << Math.Clamp(handSide, 0, 1);
        if (counter)
            PulseHaptic(handBit, 1.0f, 0.45f, 130f);
        else if (isKo)
            PulseHaptic(3u, 1.0f, 0.70f, 75f);
        else if (critical)
            PulseHaptic(handBit, 1.0f, 0.50f, 110f);
        else
            PulseHaptic(handBit, 0.85f, 0.25f, 85f);

        flash = contact;
        flashDir = swingDir.LengthSquared() > 0.01f ? swingDir : heading;
        flashStartedAt = now;
        flashStyle = counter
            ? CounterIndicators.HitStyleCounter
            : (critical || isKo ? CounterIndicators.HitStyleCritical : CounterIndicators.HitStyleNormal);
        return true;
    }

    // Exact Arkham Shadow PlayerCounter.CounterCheck target matcher (gesture-spec.md):
    // Works with CLOSED FIST OR OPEN HAND. Matches offscreen lateral reach (+/-0.41m) or onscreen forward reach (>= 0.30m)
    // once accumulated hand travel >= 0.22m and hand.Z >= -0.45m.
    private static Vector3 WorldOffsetToHmdLocal(Vector3 worldOffset, Vector3 gazeForward)
    {
        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < 0.0001f) return worldOffset;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);
        return new Vector3(
            worldOffset.X * fwd.X + worldOffset.Y * fwd.Y,
            worldOffset.X * right.X + worldOffset.Y * right.Y,
            worldOffset.Z);
    }

    private static Vector3 HmdLocalToWorld(Vector3 localVec, Vector3 gazeForward)
    {
        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < 0.0001f) return localVec;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);
        return new Vector3(
            fwd.X * localVec.X + right.X * localVec.Y,
            fwd.Y * localVec.X + right.Y * localVec.Y,
            localVec.Z);
    }

    private static RPawnVillain? FindShadowCounterTarget(RBMCombatManager manager, RPawnPlayerBm player,
        Vector3 eye, Vector3 gazeForward, Vector3 handLocal, float accumulatedTravel, bool offscreenOnly)
    {
        if (handLocal.Z < CombatHandMotion.OffscreenTooLow || accumulatedTravel < CombatHandMotion.MinMoveDistCounter)
            return null;

        float inViewCos = MathF.Cos(34f * (MathF.PI / 180f));
        Vector3 fwdNorm = Vector3.Normalize(gazeForward);
        var list = manager.UniqueCombatantList;
        RPawnVillain? best = null;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy) || !CounterIndicators.Eligible(enemy!, player)) continue;
            Vector3 toEnemy = enemy!.Location - eye;
            float distSq = toEnemy.LengthSquared();
            if (distSq < 1f) continue;
            bool isOnscreen = Vector3.Dot(toEnemy / MathF.Sqrt(distSq), fwdNorm) >= inViewCos;
            if (offscreenOnly && isOnscreen) continue;
            if (!offscreenOnly && !isOnscreen) continue;
            Vector3 toEnemyLocal = WorldOffsetToHmdLocal(toEnemy, gazeForward);
            if (!CombatHandMotion.MatchesShadowCounter(handLocal, accumulatedTravel, Vector3.UnitX, toEnemyLocal, isOnscreen))
                continue;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = enemy;
            }
        }
        return best;
    }

    private bool ExecuteShadowCounter(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain best,
        Vector3 eye, float gazeYawDeg, int handSide, long now)
    {
        if (best.CombatMove is not { IsValid: true } move) return false;
        float dist = Vector3.Distance(best.Location, eye);
        Debug.Log($"AKVR Shadow parry/counter hand={(handSide == 0 ? "L" : "R")} fist={hands[handSide].FistHeld} travel={hands[handSide].CounterAccumulatedTravel:F2}m dist={dist:F0}uu target={best.Ptr}");

        Vector3 counterDir = best.Location - player.Location;
        counterDir.Z = 0f;
        if (counterDir.LengthSquared() > 1f) counterDir = Vector3.Normalize(counterDir);
        else counterDir = Vector3.UnitX;

        // Arkham Shadow 1-to-1: parrying a healthy enemy (> 8 HP) staggers them STANDING so rhythm combo indicators appear;
        // parrying a low-HP enemy (<= 8 HP) knocks them cleanly to the floor!
        bool counterKnockdown = best.Health <= 8;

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
                    6f, allowKo: counterKnockdown, directionalThrow: false, isUppercut: false, counterDir, best.Location + Vector3.UnitZ * 26f, now, out isKo);
                break;
            }
        }
        else if (move is RCombatMove_VillainAttack attack)
        {
            attack.MoveCountered();
            ApplyHit(pc, player, best, handSide, counter: true, critical: false, isSwing: false, isHead: false,
                6f, allowKo: counterKnockdown, directionalThrow: false, isUppercut: false, counterDir, best.Location + Vector3.UnitZ * 26f, now, out isKo);
            countered = true;
        }

        if (!countered) return false;

        // Teleport Batman right up to standoff distance in front of the parried enemy
        // AND snap-turn the native VR camera directly onto them (1-to-1 with Arkham Shadow!).
        TeleportToStandoff(player, best);
        FaceTargetYaw(pc, player, best, gazeYawDeg, minDeltaDeg: 8f);

        if (!isKo && ValidTarget(best))
        {
            focus = best;
            inBeatdown = false;
            comboStep = 1;
            comboPattern = FreeflowContact.PickNextPattern(comboPattern, 6);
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

    private static void TeleportToStandoff(RPawnPlayerBm player, RPawnVillain target)
    {
        Vector3 delta = target.Location - player.Location;
        if (MathF.Abs(delta.Z) > 160f) return;
        delta.Z = 0f;
        float dist = delta.Length();
        if (dist < 1f) return;
        float stop = MathF.Max(PunchToStandoff, player.GetCollisionRadius() + target.GetCollisionRadius() + 42f);
        if (dist <= stop + 12f) return;

        Vector3 dir = delta / dist;
        MoveSafeChunks(player, dir, dist - stop, out float moved);
        float after = MathF.Sqrt(HorizontalDistSq(player.Location, target.Location));
        Debug.Log($"AKVR parry teleport dist {dist:F0}uu -> {after:F0}uu (moved={moved:F0}uu)");
    }

    private void FaceTargetYaw(RPlayerControllerCombat pc, RPawnPlayerBm player,
        RPawnVillain target, float currentGazeYawDeg, float minDeltaDeg = 10f)
    {
        Vector3 toTarget = target.Location - player.Location;
        toTarget.Z = 0f;
        if (toTarget.LengthSquared() < 1f) return;
        float targetYawDeg = MathF.Atan2(toTarget.Y, toTarget.X) * (180f / MathF.PI);
        float deltaDeg = targetYawDeg - currentGazeYawDeg;
        while (deltaDeg > 180f) deltaDeg -= 360f;
        while (deltaDeg < -180f) deltaDeg += 360f;
        if (MathF.Abs(deltaDeg) < minDeltaDeg) return;

        // Rotate the native VR camera base yaw via g_roomSyncTotal so the headset view actually turns!
        if (_turnYaw != null)
        {
            _turnYaw(deltaDeg);
        }
        else
        {
            var pcRot = pc.Rotation;
            pcRot.Yaw += deltaDeg;
            pc.SetRotation(pcRot);
        }

        player.SetYawRadians(targetYawDeg * (MathF.PI / 180f));
        var desiredRot = player.DesiredRotation;
        desiredRot.Yaw = targetYawDeg;
        desiredRot.Pitch = 0f;
        desiredRot.Roll = 0f;
        player.DesiredRotation = desiredRot;
    }

    private void HandlePlayerHitReaction(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        ref float gazeYawDeg, ref Vector3 gazeForward, long now)
    {
        RCombatMove_BatmanHit? hitMove = player.CombatMove as RCombatMove_BatmanHit;
        bool hasValidHitMove = hitMove is { IsValid: true };
        bool isNewHitMove = hasValidHitMove && hitMove!.Ptr != lastHitMovePtr;
        bool healthDropped = !hasValidHitMove && lastPlayerHealth > 0 && player.Health < lastPlayerHealth &&
            now >= hitReactionCooldownUntil;

        // Always exit RCombatMove_BatmanHit cleanly so UE3's 3rd-person stagger/spin animation
        // NEVER twists or tilts Batman's torso into first-person and VR arms stay live.
        if (hasValidHitMove)
        {
            Actor? attacker = (Actor?)hitMove!.HitBy ?? hitMove.DmgInfo.Attacker;
            Vector3 fallbackHeading = hitMove.HitReactionHeading;
            try { hitMove.ExitMove(); } catch (Exception) { }

            if (!isNewHitMove || now < hitReactionCooldownUntil)
                return;

            lastHitMovePtr = hitMove.Ptr;
            TriggerHitReaction(pc, player, manager, attacker, fallbackHeading, ref gazeYawDeg, ref gazeForward, now);
            return;
        }

        if (healthDropped)
        {
            Actor? attacker = FindClosestAttacker(player, manager);
            TriggerHitReaction(pc, player, manager, attacker, default, ref gazeYawDeg, ref gazeForward, now);
        }
    }

    private void TriggerHitReaction(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        Actor? attacker, Vector3 fallbackHeading, ref float gazeYawDeg, ref Vector3 gazeForward, long now)
    {
        hitReactionCooldownUntil = now + 260;
        hitSlideLockUntil = now + 420;

        // Interrupt any active combo/leap just like Arkham Shadow when taking a hit.
        leapTarget = null;
        focus = null;
        currentStep = default;
        comboStep = 0;
        inBeatdown = false;
        evadeRemaining = 0f;

        if (attacker is not { IsValid: true })
            attacker = FindClosestAttacker(player, manager);

        // 1. If hit from an off-screen position (>= 34 deg outside FOV), face the attacker cleanly!
        Vector3 slideDir = default;
        if (attacker is { IsValid: true })
        {
            Vector3 toAttacker = attacker.Location - player.Location;
            toAttacker.Z = 0f;
            if (toAttacker.LengthSquared() > 1f)
            {
                Vector3 dirToAttacker = Vector3.Normalize(toAttacker);
                slideDir = -dirToAttacker;

                float targetYawDeg = MathF.Atan2(dirToAttacker.Y, dirToAttacker.X) * (180f / MathF.PI);
                float deltaDeg = targetYawDeg - gazeYawDeg;
                while (deltaDeg > 180f) deltaDeg -= 360f;
                while (deltaDeg < -180f) deltaDeg += 360f;

                if (MathF.Abs(deltaDeg) >= OffscreenHitFaceDeg)
                {
                    if (_turnYaw != null)
                    {
                        _turnYaw(deltaDeg);
                    }
                    else
                    {
                        var pcRot = pc.Rotation;
                        pcRot.Yaw += deltaDeg;
                        pc.SetRotation(pcRot);
                    }
                    gazeYawDeg = targetYawDeg;
                    float rad = targetYawDeg * (MathF.PI / 180f);
                    gazeForward = new Vector3(MathF.Cos(rad), MathF.Sin(rad), 0f);
                    Debug.Log($"AKVR hit reaction: turned {deltaDeg:F1}deg to face off-screen attacker={attacker.Ptr}");
                }
            }
        }

        // 2. Fallback slide direction if attacker position wasn't available: HitReactionHeading or straight back.
        if (slideDir.LengthSquared() < 0.01f)
        {
            Vector3 h = new(fallbackHeading.X, fallbackHeading.Y, 0f);
            if (h.LengthSquared() > 0.01f)
                slideDir = Vector3.Normalize(h);
            else
            {
                Vector3 back = new(-gazeForward.X, -gazeForward.Y, 0f);
                slideDir = back.LengthSquared() > 0.01f ? Vector3.Normalize(back) : -Vector3.UnitX;
            }
        }

        // 3. Start smooth, decelerating, boundary-safe Arkham Shadow knockback slide + tactile hit pulse.
        hitSlideDir = slideDir;
        hitSlideRemaining = HitSlideDistance;
        hitSlideTotal = HitSlideDistance;
        PulseHaptic(3u, 0.90f, 0.22f, 65f);
        Debug.Log($"AKVR hit reaction: slide={HitSlideDistance:F0}uu dir=({slideDir.X:F2},{slideDir.Y:F2})");
    }

    private static RPawnVillain? FindClosestAttacker(RPawnPlayerBm player, RBMCombatManager manager)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? bestAttacking = null;
        float bestAttackDistSq = float.PositiveInfinity;
        RPawnVillain? bestAny = null;
        float bestAnyDistSq = 300f * 300f;

        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy)) continue;
            float distSq = HorizontalDistSq(player.Location, enemy!.Location);
            if (enemy.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk && atk.Target == player)
            {
                if (distSq < bestAttackDistSq)
                {
                    bestAttackDistSq = distSq;
                    bestAttacking = enemy;
                }
            }
            if (distSq < bestAnyDistSq)
            {
                bestAnyDistSq = distSq;
                bestAny = enemy;
            }
        }
        return bestAttacking ?? bestAny;
    }

    private static void StepHitSlide(RPawnPlayerBm player, Vector3 dir, ref float remaining, float total, long dtMs)
    {
        // Ease-out deceleration (fast initial knockback that smoothly brakes to a stop like Arkham Shadow).
        float progress = total > 1f ? Math.Clamp(remaining / total, 0.20f, 1f) : 1f;
        float moveAmt = MathF.Min(remaining, dtMs * HitSlideMaxSpeedUuPerMs * progress);
        if (moveAmt < 0.5f) { remaining = 0f; return; }
        if (!MoveHitSlideSafe(player, dir, moveAmt))
        {
            remaining = 0f;
            return;
        }
        remaining -= moveAmt;
    }

    // Strict wall & ledge boundary-safe slide using UE3's native capsule collision (never clips walls or slides off roofs).
    private static bool MoveHitSlideSafe(RPawnPlayerBm player, Vector3 dir, float totalDist)
    {
        float remaining = totalDist;
        while (remaining > 0.5f)
        {
            float chunk = MathF.Min(remaining, 18f);
            Vector3 origin = player.Location;
            Vector3 move = dir * chunk;
            Vector3 goal = origin + move;

            // Stop immediately at any ledge/drop-off (> 1.2m with no floor underneath).
            if (player.FastTrace(goal - Vector3.UnitZ * 120f, goal + Vector3.UnitZ * 30f))
                return false;

            player.Move(move);
            float moved = MathF.Sqrt(HorizontalDistSq(origin, player.Location));
            if (moved < chunk * 0.25f)
            {
                // Allow only a tiny 12uu step-up for low floor curbs/thresholds; halt cleanly at walls/railings.
                Vector3 beforeStep = player.Location;
                player.Move(Vector3.UnitZ * 12f);
                player.Move(move);
                player.Move(Vector3.UnitZ * -12f);
                moved = MathF.Sqrt(HorizontalDistSq(origin, player.Location));
                if (moved < 2.5f)
                {
                    if (player.Location.Z > beforeStep.Z + 0.5f)
                        player.Move(Vector3.UnitZ * (beforeStep.Z - player.Location.Z));
                    return false;
                }
            }
            remaining -= chunk;
        }
        return true;
    }
}
