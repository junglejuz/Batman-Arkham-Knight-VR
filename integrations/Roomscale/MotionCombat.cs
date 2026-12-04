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
    internal static bool IsAerialVaulting { get; private set; }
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
    private const float MaxLeapRange = 1400f;        // 14.0m Punch-To & Aerial Vault acquisition range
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
    private const float BatclawMaxRange = 1100f;     // 11m Batclaw hook acquisition range
    private const float BatclawPullSpeedUuPerMs = 2.8f;
    private const float BatclawSlowMoScale = 0.28f;  // 1-to-1 Arkham Shadow airborne slow-mo before Hammer-Down Slam!

    private enum LeapResult { Moving, Arrived, Blocked }
    private enum BatclawPhase { None, Hooked, Pulling, MidAirPunch, SlowMoSlam }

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

    // Evade / Redirect, OpenXR Haptics, VR button A, and native VR camera yaw snap bridges
    private delegate* unmanaged<float*, float*, uint*, int> _readEvade;
    private delegate* unmanaged<float*, float*, int> _readRightStick;
    private delegate* unmanaged<float*, float*, int> _readButtons;
    private delegate* unmanaged<int> _readNoEnemyAttacks;
    private delegate* unmanaged<int> _readForceGesture;
    private delegate* unmanaged<int, void> _blockGrapple;
    private delegate* unmanaged<uint, float, float, float, void> _haptic;
    private delegate* unmanaged<float, void> _turnYaw;
    private uint prevStickClicks;
    private bool prevButtonA;
    private Vector3 evadeDir;
    private float evadeRemaining;
    private long evadeCooldownUntil;

    // Arkham Shadow 1-to-1 Aerial Redirect Vault:
    //  Stage 1 [0.00..0.16]: fast ground run-up INTO enemy (ramp).
    //  Stage 2 [0.16..0.44]: springboard launch HIGH (+2.60m) off enemy's shoulders + BM_Combat.Redirect legs/cape + Redirect_Stumble + 180-deg turn.
    //  Stage 3 [0.44..0.84]: very paused 0.15x slow-mo mid-air hang window with Strike Circle -> punch to launch enemy forward!
    //  Stage 4 [0.84..1.00]: clean landing behind enemy if no mid-air punch happened.
    private const long VaultDurationMs = 1550;
    private const float VaultPeakHeight = 260f;
    private bool vaultActive;
    private RPawnVillain? vaultTarget;
    private RPawnPlayerBm? vaultPlayer;
    private WorldInfo? vaultSlowMoWorld;
    private Vector3 vaultStartPos, vaultRampPos, vaultLandPos, vaultDir;
    private float vaultFloorZ, vaultStartYaw, vaultTotalYawDelta, vaultYawApplied, vaultEnemyOrigYaw;
    private long vaultStartedAt;
    private bool vaultPromptShown, vaultStumbledEnemy, vaultStruckMidAir;
    private long vaultStrikeLandStartAt;
    private Vector3 vaultStrikeStartPos, vaultStrikeDestPos, vaultStrikeLaunchDir, vaultStrikeHandWorld;
    private RPawnVillain? vaultStrikeTarget;
    private int vaultStrikeHand;
    private bool vaultStrikeImpactApplied;
    private bool vaultPlayedAirAnim;
    private int vaultPostLandLogFrames;
    private bool rightStickVaultArmed = true;
    private RPawnVillain? vaultBackHoldTarget;
    private float vaultBackHoldYaw;
    private long vaultBackHoldUntil;
    private AnimSequence? cachedBmRedirectAnim, cachedBmLandAnim;
    private AkEvent? cachedVaultCapeSfx, cachedVaultGearSfx, cachedLandCapeSfx, cachedLandGearSfx;
    private bool vaultAssetsLookedUp;

    // Arkham Shadow 1-to-1 Batclaw Pull -> Mid-Air Launch Punch -> Slow-Motion Upside-Down Float -> Hammer-Down Slam
    private BatclawPhase batclawPhase;
    private RPawnVillain? batclawTarget;
    private RPawnVillain? batclawFlippedPawn;
    private Rotator batclawOrigMeshRot;
    private Vector3 batclawOrigMeshTrans;
    private RHarpoonGun? batclawGun;
    private WorldInfo? slowMoWorld;
    private long batclawPhaseEnds;
    private long batclawSlowMoStartedAt;
    private ReactionProfile? batclawLaunchProfile;
    private long batclawCooldownUntil;
    private float batclawPullStartDist;
    private bool batclawRopeStraightened;
    private readonly float[] batclawMaxX = new float[2];

    // Arkham Shadow 1-to-1 player hit reaction (face off-screen attacker + boundary-safe backward slide, zero torso tilt)
    private Vector3 hitSlideDir;
    private float hitSlideRemaining;
    private float hitSlideTotal;
    private long hitSlideLockUntil;
    private static long bodyStabilizeUntil;
    public static bool IsStabilizingBody => IsAerialVaulting || Environment.TickCount64 < bodyStabilizeUntil;
    private nint lastHitMovePtr;
    private int lastPlayerHealth;
    private long hitReactionCooldownUntil;

    // Tuner-driven airborne tumble / slow-mo for regular hits (akvr_enemy_reactions.json; Batclaw uses its own phase)
    private RPawnVillain? tumblePawn;
    private bool tumbleOwnsMesh;
    private Rotator tumbleOrigRot;
    private Vector3 tumbleOrigTrans;
    private ReactionProfile? tumbleProfile;
    private long tumbleStartedAt, tumbleEndsAt;
    private WorldInfo? tumbleWorld;
    private RBMCombatManager? lastManager;
    private int reactionConfigGeneration = -1;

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
            _readRightStick = (delegate* unmanaged<float*, float*, int>)GetProcAddress(module, "akvr_combat_right_stick_read");
            _readButtons = (delegate* unmanaged<float*, float*, int>)GetProcAddress(module, "akvr_batmobile_handle_buttons");
            _readNoEnemyAttacks = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_combat_no_enemy_attacks");
            _readForceGesture = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_combat_force_gesture");
            _blockGrapple = (delegate* unmanaged<int, void>)GetProcAddress(module, "akvr_combat_block_grapple");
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
        if (_blockGrapple != null) _blockGrapple(0);
        EndAerialVault(restoreTime: true);
        vaultBackHoldTarget = null;
        vaultAssetsLookedUp = false;
        cachedBmRedirectAnim = cachedBmLandAnim = null;
        cachedVaultCapeSfx = cachedVaultGearSfx = cachedLandCapeSfx = cachedLandGearSfx = null;
        ClearBatclaw(restoreTime: true);
        EndAirTumble();
        EnemyAnimPlayer.Reset();
        lastManager = null;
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
        prevButtonA = false;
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
        // Hot-reload akvr_enemy_reactions.json (written by tools/EnemyReactionTuner) without restarting the game.
        EnemyReactionConfig.Poll(Environment.TickCount64);
        if (EnemyReactionConfig.Generation != reactionConfigGeneration)
        {
            reactionConfigGeneration = EnemyReactionConfig.Generation;
            if (EnemyReactionConfig.LastMessage is { } reactionMessage)
                Debug.Log($"AKVR enemy reactions: {reactionMessage}");
        }
        try
        {
            if (Game.GetPlayerController(0) is not RPlayerControllerCombat pc || !pc.IsValid ||
                pc.bCinematicMode || pc.IsPaused() || pc.Pawn is not RPawnPlayerBm player || !player.IsValid ||
                player.Health <= 0 ||
                (player.Physics != Actor.EPhysics.PHYS_Walking && !(vaultActive && player.Physics is Actor.EPhysics.PHYS_Flying or Actor.EPhysics.PHYS_Falling)))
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

            // VR Menu testing toggle: prevent all enemies from attacking (they still walk, circle, and react naturally!)
            if (_readNoEnemyAttacks != null && _readNoEnemyAttacks() != 0)
                SuppressAllEnemyAttacks(manager, player);
            lastManager = manager;
            UpdateAirTumble(now);
            EnemyAnimPlayer.Tick(now);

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
            if (vaultPostLandLogFrames > 0)
            {
                --vaultPostLandLogFrames;
                string smName = player.CurrentSpecialMove is { IsValid: true } smDbg ? (smDbg.Class?.Name.ToString() ?? "?") : "none";
                string cmName = player.CombatMove is { IsValid: true } cmDbg ? (cmDbg.Class?.Name.ToString() ?? "?") : "none";
                Debug.Log($"AKVR vault post-land rem={vaultPostLandLogFrames}: pos=({player.Location.X:F1},{player.Location.Y:F1},{player.Location.Z:F1}) vel=({player.Velocity.X:F0},{player.Velocity.Y:F0},{player.Velocity.Z:F0}) yaw={player.Rotation.Yaw:F1} gaze={gazeYawDeg:F1} phys={player.Physics} sm={smName} cm={cmName}");
            }
            if (player.CombatMove != null || player.RemovingCombatMove != null || hitSlideRemaining > 0f || now < hitSlideLockUntil)
            {
                if (now < bodyStabilizeUntil && !vaultActive && player.CurrentSpecialMove is { IsValid: true } landSm)
                {
                    try { landSm.FinishSpecialMove(); } catch (Exception) { }
                }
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

            // 2. Process active knockback hit-slide or directional Evade / Redirect dash (skip while mid-air vault owns motion).
            if (hitSlideRemaining > 0f)
            {
                StepHitSlide(player, hitSlideDir, ref hitSlideRemaining, hitSlideTotal, dt);
            }
            else if (evadeRemaining > 0f)
            {
                StepDash(player, evadeDir, ref evadeRemaining, dt * EvadeSpeedUuPerMs);
            }
            else if (!vaultActive)
            {
                if (!TryStartRightStickAerialVault(pc, player, manager, gazeYawDeg, gazeForward, now))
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
                            comboPattern = inBeatdown ? 0 : FreeflowContact.PickNextPattern(comboPattern, FreeflowContact.PatternCount);
                            currentStep = ResolveComboStep(landed, 1, handUsed, inBeatdown, comboPattern);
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
            bool expectSwing = CombatHandMotion.IsDirectionalPrompt(currentStep.Prompt);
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
                            ClearBatclaw(restoreTime: true);
                            hands[0].ResetCounterAccumulation();
                            hands[1].ResetCounterAccumulation();
                            leapTarget = null;
                            counterCooldownUntil = now + 260;
                        }
                    }
                }
            }

            // PASS 1.25 (ARKHAM SHADOW 1-TO-1 AERIAL REDIRECT VAULT -> MID-AIR 180-DEG TURN -> AERIAL PUNCH OR LAND):
            if (vaultBackHoldTarget is { IsValid: true } holdEnemy && now < vaultBackHoldUntil)
            {
                try { var hr = holdEnemy.Rotation; hr.Yaw = vaultBackHoldYaw; holdEnemy.SetRotation(hr); } catch (Exception) { }
            }
            else if (vaultBackHoldTarget != null)
            {
                vaultBackHoldTarget = null;
            }
            if (!acted && vaultActive)
            {
                acted = UpdateAerialVault(pc, player, manager, ref gazeYawDeg, ref gazeForward,
                    handValid, handLocal, handWorld, handStroke, now);
            }

            // PASS 1.5 (ARKHAM SHADOW 1-TO-1 BATCLAW PULL -> MID-AIR LAUNCH PUNCH -> SLOW-MO HAMMER-DOWN SLAM):
            // Activates on Right-Hand Button A ONLY when in combat looking at an enemy AND NOT looking at a rooftop grapple ledge
            // (so rooftop grapple-launch to glide keeps working with zero conflict!).
            if (!acted && leapTarget == null)
            {
                acted = UpdateBatclawSlam(pc, player, manager, eye, gazeYawDeg, gazeForward,
                    handValid, handLocal, handWorld, handStroke, dt, now);
            }

            // PASS 2 (INTENTIONAL COMBO HIT ON FOCUSED ENEMY):
            // 75ms inter-hand debounce during countdowns prevents next-frame off-hand sway double-triggers (2 & 1 firing at once),
            // while still allowing >13 punches/sec with zero per-hand time cooldown!
            long promptGraceMs = rapidFlurry ? 75L : 115L;
            if (!acted && leapTarget == null && now >= counterCooldownUntil &&
                now - promptShownAt >= promptGraceMs &&
                ValidTarget(focus) && currentStep.Prompt != StrikePrompt.None &&
                !CounterIndicators.Eligible(focus!, player))
            {
                bool isDirectional = CombatHandMotion.IsDirectionalPrompt(currentStep.Prompt);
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

                        if (rapidFlurry)
                        {
                            // Beatdown (5->4->3->2->1) & Regular 3-Hit Countdown (3->2->1):
                            // Zero cooldown, works at ANY speed (fast or slow), either hand, strictly 1 hit per punch gesture!
                            bool beatDirect = HasActivePromptPos &&
                                Vector3.DistanceSquared(handWorld[(int)side], ActivePromptWorldPos) <= 45f * 45f;
                            bool beatLoc = beatDirect || !HasActivePromptPos ||
                                CombatHandMotion.PassesLocationCheck(eye, ActivePromptWorldPos, handWorld[(int)side], currentStep.Prompt);
                            if (hands[side].TryMatchBeatdownPunch(now, handLocal[(int)side], beatDirect, beatLoc,
                                out var beatTravel, out float beatSpeed))
                            {
                                Vector3 worldTravel = HmdLocalToWorld(beatTravel, gazeForward);
                                Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                                Debug.Log($"AKVR beatdown punch hand={handLabel} speed={beatSpeed:F2} direct={beatDirect} flurry={currentStep.FlurryRemaining}");
                                StartLeapOrInstantStrike(pc, player, focus, (int)side, beatSpeed, currentStep, isOpener: false,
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
                        bool directFistHit = HasActivePromptPos &&
                            Vector3.DistanceSquared(handWorld[(int)side], ActivePromptWorldPos) <= 34f * 34f;

                        // Direct physical forward punch (hit circle is a visual guide — works even if fist is slightly outside 34cm!)
                        if (zoneHandAllowed && handStroke[(int)side] != CombatStroke.Strike &&
                            hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out var directTravel, out float directSpeed))
                        {
                            Vector3 worldTravel = HmdLocalToWorld(directTravel, gazeForward);
                            Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                            Debug.Log($"AKVR direct circle hit hand={handLabel} speed={directSpeed:F2} direct={directFistHit} prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
                            StartLeapOrInstantStrike(pc, player, focus, (int)side, directSpeed, currentStep, isOpener: false,
                                swingDir, handWorld[(int)side], hasHandWorld: true, now);
                            acted = true;
                            continue;
                        }

                        if (handStroke[(int)side] != CombatStroke.Strike) continue;
                        // Hit circles are visual guides (just like Arkham Shadow) — never reject a clean forward punch
                        // because the fist is at chest height instead of eye height or because the circle feels slightly far!
                        bool dirMatched = CombatHandMotion.MatchesPromptTravel(currentStep.Prompt, hands[side].StrokeTravel, Vector3.UnitX, side);
                        if ((zoneHandAllowed || directFistHit) && dirMatched)
                        {
                            PunchDirection dir = CombatHandMotion.ClassifyPunch(hands[side].StrokeTravel, Vector3.UnitX, side);
                            float speed = hands[side].PeakSpeed;
                            Vector3 worldTravel = HmdLocalToWorld(hands[side].StrokeTravel, gazeForward);
                            Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                            Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} direct={directFistHit} matched prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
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
                            ClearBatclaw(restoreTime: true);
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
                    if (!handValid[(int)side]) continue;
                    Vector3 strokeTravel;
                    float speed;
                    if (handStroke[(int)side] == CombatStroke.Strike)
                    {
                        strokeTravel = hands[side].StrokeTravel;
                        speed = hands[side].PeakSpeed;
                    }
                    else if (hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out var jabTravel, out float jabSpeed))
                    {
                        strokeTravel = jabTravel;
                        speed = jabSpeed;
                    }
                    else
                    {
                        continue;
                    }

                    PunchDirection dir = CombatHandMotion.ClassifyPunch(strokeTravel, Vector3.UnitX, side);
                    string handLabel = side == 0 ? "L" : "R";
                    Vector3 worldTravel = HmdLocalToWorld(strokeTravel, gazeForward);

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
                        CombatHandMotion.MatchesPromptTravel(StrikePrompt.Straight, strokeTravel, Vector3.UnitX, side);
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
            RPawnVillain? cueReticle = (vaultActive && vaultPromptShown && ValidTarget(vaultTarget))
                ? vaultTarget
                : (batclawPhase is BatclawPhase.Pulling or BatclawPhase.MidAirPunch && ValidBatclawTarget(batclawTarget))
                    ? batclawTarget
                    : gazeTarget;
            RPawnVillain? cueStrike = batclawPhase == BatclawPhase.SlowMoSlam
                ? (ValidBatclawTarget(batclawTarget) ? batclawTarget : null)
                : (ValidTarget(focus) ? focus : null);
            CounterIndicators.SetCombatCues(
                cueReticle,
                cueStrike,
                cueStrike != null ? currentStep : default,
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
        // Always land the initial strike on arrival (for BOTH regular distant enemies AND Cape-Stunned enemies),
        // then immediately present the Beatdown (5->4->3->2->1) or next regular combo prompt!
        leapApproachOnly = false;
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

        if (CombatHandMotion.IsDirectionalPrompt(prompt))
        {
            var (dirR, dirU) = CombatHandMotion.DirectionalPromptAxis(prompt);
            return Vector3.Normalize(fwd * 0.45f + right * (dirR * 0.88f) + Vector3.UnitZ * (dirU * 0.78f));
        }
        return strokeTravel.LengthSquared() > 0.002f ? Vector3.Normalize(strokeTravel) : fwd;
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
        bool isDirectional = CombatHandMotion.IsDirectionalPrompt(executedStep.Prompt);
        bool isSwing = executedStep.Prompt is StrikePrompt.SwingLeft or StrikePrompt.SwingRight
            or StrikePrompt.DiagUpRight or StrikePrompt.DiagUpLeft
            or StrikePrompt.DiagDownRight or StrikePrompt.DiagDownLeft;
        bool isHammer = executedStep.Prompt is StrikePrompt.HammerDown or StrikePrompt.DiagDownRight or StrikePrompt.DiagDownLeft;
        bool critical = !isOpener && (peakSpeed >= CombatHandMotion.CriticalSpeedThreshold || isHammer);
        // ALL directional arrow punches (cardinal + 45-deg diagonal) and Flurry finishers throw the enemy to the floor
        // in the exact direction you swung your fist (1-to-1 with Arkham Shadow!)
        bool isDirectionalThrow = isDirectional || isFlurryFinisher;
        var profile = EnemyReactionConfig.Get(GestureFor(executedStep.Prompt, isFlurryFinisher));
        bool isHead = profile.TargetBone switch
        {
            "Head" => true,
            "Chest" => false,
            _ => executedStep.Zone == StrikeZone.Head || isDirectional,
        };

        Vector3 impactPos = ComputeContactPoint(target, handWorldPos, hasHandWorld && !isOpener, isHead);

        // Base damage per gesture comes from the tuner; regular punches thrown at critical speed deal double
        // (matches the old 4.5 -> 9 rule). Flurry intermediate hits stay light so every rapid punch lands.
        float damage = !isDirectionalThrow && !isFlurry && critical ? profile.Damage * 2f : profile.Damage;

        // Protect the enemy from premature KO during multi-circle chains and on a Cape-Stunned Beatdown opener;
        // respect the tuner's configured Damage & AllowKo (no forced instant-KO inflation that skips directional swipe animations!).
        bool stunOpener = isOpener && IsBeatdownEligible(target, now);
        bool allowKo = !stunOpener && profile.AllowKo && !profile.KeepStanding &&
            (isDirectionalThrow || (isOpener && target.Health <= 3));

        if (!ApplyHit(pc, player, target, handSide, profile, counter: false, critical, isSwing, isHead,
            damage, allowKo, isDirectionalThrow, applyLaunch: true, swingDir, impactPos, now, out bool isKo))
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
                comboPattern = inBeatdown ? 0 : FreeflowContact.PickNextPattern(comboPattern, FreeflowContact.PatternCount);
            }
            else
            {
                comboStep++;
            }
            // Keep Beatdown active through all 5->4->3->2->1 hits even if native stun expires mid-flurry!
            bool beatdown = inBeatdown || IsBeatdownEligible(target, now);
            inBeatdown = beatdown;
            currentStep = ResolveComboStep(target, comboStep, handSide, beatdown, comboPattern);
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

    // Right thumbstick pushed forward toward an enemy triggers the Arkham Shadow 1-to-1 Aerial Redirect Vault!
    // Left stick & clicks remain completely unchanged.
    private bool TryStartRightStickAerialVault(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        float gazeYawDeg, Vector3 gazeForward, long now)
    {
        if (_readRightStick == null || vaultActive || now < evadeCooldownUntil) return false;
        float rx = 0f, ry = 0f;
        if (_readRightStick(&rx, &ry) == 0) return false;

        if (ry < 0.35f) rightStickVaultArmed = true;
        if (!rightStickVaultArmed || ry < 0.68f || ry < MathF.Abs(rx) * 1.05f) return false;

        Vector2 fwd = new(gazeForward.X, gazeForward.Y);
        if (fwd.LengthSquared() < 0.001f) return false;
        fwd = Vector2.Normalize(fwd);
        Vector2 right = new(-fwd.Y, fwd.X);
        Vector2 stickDir = Vector2.Normalize(new Vector2(rx, ry));
        Vector2 world2D = fwd * stickDir.Y + right * stickDir.X;

        // Prioritize the enemy currently highlighted by the white Punch-To Reticle (gazeTarget)!
        RPawnVillain? target = null;
        if (ValidTarget(gazeTarget) &&
            HorizontalDistSq(player.Location, gazeTarget!.Location) <= MaxLeapRange * MaxLeapRange)
        {
            target = gazeTarget;
        }
        else
        {
            target = FindEvadeRedirectTarget(player, manager, world2D, neutralStick: false);
        }
        if (target == null) return false;

        rightStickVaultArmed = false;
        StartAerialVault(pc, player, manager, target, gazeYawDeg, rx, now);
        return true;
    }

    private void TryStartEvade(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 gazeForward, long now)
    {
        if (_readEvade == null || now < evadeCooldownUntil || vaultActive) return;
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

        // Native Arkham Knight Double-Tap-A Redirect / Vault-Over-Enemy (left stick + click kept as before).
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

    private void EnsureVaultAssetsLoaded()
    {
        if (vaultAssetsLookedUp) return;
        vaultAssetsLookedUp = true;
        cachedBmRedirectAnim = EnemyAnimPlayer.FindBatmanSequence("Redirect")
            ?? EnemyAnimPlayer.FindBatmanSequence("Redirect_ALT")
            ?? EnemyAnimPlayer.FindBatmanSequence("Evade_Forward_01");
        cachedBmLandAnim = EnemyAnimPlayer.FindBatmanSequence("Environment_Evade_Land");
        try
        {
            foreach (var ev in Game.FindObjects<AkEvent>())
            {
                if (ev is not { IsValid: true } || ev.IsClassDefaultObject) continue;
                string name = ev.Name.ToString();
                if (cachedVaultCapeSfx == null && name.Equals("Play_BM_CAPE_EVADE_FORWARD_01_a", StringComparison.OrdinalIgnoreCase)) cachedVaultCapeSfx = ev;
                else if (cachedVaultGearSfx == null && name.Equals("Play_BM_Gear_Evade_Forward_01_a", StringComparison.OrdinalIgnoreCase)) cachedVaultGearSfx = ev;
                else if (cachedLandCapeSfx == null && name.Equals("Play_BM_CAPE_ENVIRONMENT_EVADE_LAND_a", StringComparison.OrdinalIgnoreCase)) cachedLandCapeSfx = ev;
                else if (cachedLandGearSfx == null && name.Equals("Play_BM_Gear_Environment_Evade_Land_a", StringComparison.OrdinalIgnoreCase)) cachedLandGearSfx = ev;
            }
        }
        catch (Exception) { }
    }

    private void StartAerialVault(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        RPawnVillain target, float gazeYawDeg, float stickX, long now)
    {
        EnsureVaultAssetsLoaded();
        ClearBatclaw(restoreTime: true);
        leapTarget = null;
        focus = null;
        currentStep = default;
        inBeatdown = false;

        // Cancel any unblockable charge on the vaulted enemy and defer other attackers during the aerial vault!
        if (target.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk && atk.Target == player)
        {
            try { atk.MoveCountered(); } catch (Exception) { }
        }
        DeferOtherEnemyAttacks(manager, player, target);

        Vector3 startPos = player.Location;
        Vector3 toEnemy = target.Location - startPos;
        toEnemy.Z = 0f;
        float dist = toEnemy.Length();
        Vector3 dir = dist > 1f ? (toEnemy / dist) : Vector3.UnitX;

        // Ramp point right at the enemy's chest/shoulders (42 cm in front of them) + landing point 2.75 m behind them
        // so at +2.60 m apex height Batman looks down at a comfortable ~43-deg angle and sees the enemy clearly!
        Vector3 rampPos = new(target.Location.X - dir.X * 42f, target.Location.Y - dir.Y * 42f, startPos.Z);
        Vector3 traceStart = new(target.Location.X, target.Location.Y, startPos.Z + 35f);
        float chosenDist = 90f;
        foreach (float tryDist in new[] { 275f, 225f, 175f, 130f, 90f })
        {
            Vector3 probe = new(target.Location.X + dir.X * tryDist, target.Location.Y + dir.Y * tryDist, startPos.Z + 35f);
            if (player.FastTrace(probe, traceStart)) { chosenDist = tryDist; break; }
        }
        Vector3 desiredLand = new(target.Location.X + dir.X * chosenDist, target.Location.Y + dir.Y * chosenDist, startPos.Z);

        float targetYaw = MathF.Atan2(target.Location.Y - desiredLand.Y, target.Location.X - desiredLand.X) * (180f / MathF.PI);
        float yawDelta = ((targetYaw - gazeYawDeg + 540f) % 360f) - 180f;
        if (MathF.Abs(MathF.Abs(yawDelta) - 180f) < 6f)
            yawDelta = stickX < -0.15f ? -180f : 180f;

        vaultActive = true;
        IsAerialVaulting = true;
        vaultTarget = target;
        vaultPlayer = player;
        vaultStartPos = startPos;
        vaultRampPos = rampPos;
        vaultLandPos = desiredLand;
        vaultDir = dir;
        vaultFloorZ = startPos.Z;
        vaultStartYaw = gazeYawDeg;
        vaultTotalYawDelta = yawDelta;
        vaultYawApplied = 0f;
        vaultEnemyOrigYaw = target.Rotation.Yaw;
        vaultStartedAt = now;
        vaultPromptShown = false;
        vaultStumbledEnemy = false;
        vaultStruckMidAir = false;
        vaultStrikeTarget = null;
        vaultStrikeImpactApplied = false;
        vaultPlayedAirAnim = false;
        evadeCooldownUntil = now + VaultDurationMs + 320;

        try
        {
            player.IgnoreCollisionWithPawn = target;
            // Stay in PHYS_Walking during the Stage-1 ground run-up (u < 0.16) and only enter
            // PHYS_Falling once strictly airborne (Z >= floor + 18cm) so UE3 NEVER spawns
            // RSpecialMoveInstance_Land (which resets the VR camera yaw on landing!).
            player.Velocity = Vector3.Zero;
            if (player.StrikeWoosh is { IsValid: true } woosh) player.StartAudioEvent(woosh);
        }
        catch (Exception) { }

        PulseHaptic(3u, 0.50f, 0.10f, 95f);
        Debug.Log($"AKVR Arkham Shadow Aerial Vault run-up -> ramp -> 2.6m launch over target={target.Ptr} dist={dist:F0}uu anim={cachedBmRedirectAnim?.SequenceName} yawDelta={yawDelta:F1}deg");
    }

    private bool UpdateAerialVault(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        ref float gazeYawDeg, ref Vector3 gazeForward,
        ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, ReadOnlySpan<Vector3> handWorld,
        ReadOnlySpan<CombatStroke> handStroke, long now)
    {
        if (!vaultActive)
        {
            EndAerialVault(restoreTime: true);
            return false;
        }
        // If Batman already punched mid-air, dive-fly smoothly TO the enemy (like Arkham Shadow!)
        // and deliver the heavy impact punch on arrival at melee standoff!
        if (vaultStruckMidAir)
        {
            const float DiveDurationMs = 200f;
            float dtDrop = Math.Clamp((now - vaultStrikeLandStartAt) / DiveDurationMs, 0f, 1f);
            float ease = dtDrop * dtDrop * (3f - 2f * dtDrop);

            // Track live enemy position if still valid so the dive always lands right at melee standoff!
            if (ValidTarget(vaultStrikeTarget))
            {
                Vector3 toTarget = vaultStrikeTarget!.Location - vaultStrikeStartPos;
                toTarget.Z = 0f;
                float d = toTarget.Length();
                Vector3 approach = d > 1f ? (toTarget / d) : -vaultDir;
                vaultStrikeDestPos = new Vector3(
                    vaultStrikeTarget.Location.X - approach.X * PunchToStandoff,
                    vaultStrikeTarget.Location.Y - approach.Y * PunchToStandoff,
                    vaultFloorZ);
                vaultStrikeLaunchDir = approach;
                gazeYawDeg = MathF.Atan2(approach.Y, approach.X) * (180f / MathF.PI);
            }

            Vector3 divePos = Vector3.Lerp(vaultStrikeStartPos, vaultStrikeDestPos, ease);
            try
            {
                // Use PHYS_Flying (never PHYS_Falling!) so UE3 never triggers RSpecialMoveInstance_Land!
                player.SetPhysics(Actor.EPhysics.PHYS_Flying);
                player.Velocity = Vector3.Zero;
                if (!player.SetLocation(divePos))
                    player.Move(divePos - player.Location);
                player.bLockDesiredRotation = false;
                player.bDesiredRotationSet = true;
                player.SetYawRadians(gazeYawDeg * (MathF.PI / 180f));
                var dr = player.DesiredRotation;
                dr.Yaw = gazeYawDeg;
                dr.Pitch = 0f;
                dr.Roll = 0f;
                player.DesiredRotation = dr;
                if (player.Anim is { IsValid: true } diveAnim)
                {
                    diveAnim.StopFaceAt();
                    diveAnim.StopMoveTo();
                    diveAnim.OverrideYawVelocity(0f);
                }
            }
            catch (Exception) { }

            if (!vaultStrikeImpactApplied && dtDrop >= 0.82f)
            {
                vaultStrikeImpactApplied = true;
                if (ValidTarget(vaultStrikeTarget))
                {
                    var aerialProfile = EnemyReactionConfig.Get(ReactionGesture.FlurryFinisher).Clone();
                    var aerialClip = EnemyReactionConfig.Get(ReactionGesture.AerialVaultPunch).Animation;
                    if (aerialClip.IsSet)
                    {
                        aerialProfile.Animation = aerialClip;
                        aerialProfile.AnimationToLeft = aerialProfile.AnimationToRight = ClipChoice.None;
                        aerialProfile.StartAnimation = aerialProfile.EndAnimation = ClipChoice.None;
                        aerialProfile.Gesture = nameof(ReactionGesture.AerialVaultPunch);
                    }
                    aerialProfile.Damage = MathF.Max(aerialProfile.Damage, 12f);
                    aerialProfile.PushPower = MathF.Max(aerialProfile.PushPower, 500f);
                    aerialProfile.LiftPower = MathF.Max(aerialProfile.LiftPower, 180f);
                    aerialProfile.HeavyImpact = true;
                    aerialProfile.AllowKo = true;
                    ApplyHit(pc, player, vaultStrikeTarget!, vaultStrikeHand, aerialProfile,
                        counter: false, critical: true, isSwing: false, isHead: false,
                        aerialProfile.Damage, allowKo: true, directionalThrow: true, applyLaunch: true,
                        vaultStrikeLaunchDir,
                        ComputeContactPoint(vaultStrikeTarget!, vaultStrikeHandWorld, hasHandWorld: true, isHead: false),
                        now, out _);
                }
            }

            if (dtDrop >= 1f)
            {
                EndAerialVault(restoreTime: true, playLandAnim: true, landYawDeg: gazeYawDeg);
                hitSlideLockUntil = Math.Max(hitSlideLockUntil, now + 380);
                bodyStabilizeUntil = Math.Max(bodyStabilizeUntil, now + 380);
                PulseHaptic(3u, 0.35f, 0.10f, 80f);
            }
            return true;
        }
        if (!ValidTarget(vaultTarget))
        {
            EndAerialVault(restoreTime: true);
            return false;
        }
        var target = vaultTarget!;
        float u = Math.Clamp((now - vaultStartedAt) / (float)VaultDurationMs, 0f, 1f);
        var (horizT, liftZ, turnT) = FreeflowContact.SampleAerialVault(u, VaultPeakHeight);

        // 1. At u >= 0.16 (Batman hits the enemy ramp!): springboard launch HIGH (+2.60m) off the enemy's shoulders!
        //    - Keep Batman's first-person torso 100% upright & stable (never play a 3rd-person 360-deg flip clip!).
        //    - Play native Wwise cape/gear whoosh SFX + push/stumble enemy forward with Redirect_Stumble!
        if (!vaultStumbledEnemy && u >= 0.16f)
        {
            vaultStumbledEnemy = true;
            try
            {
                // Keep Batman in Standing pose (never Falling -> Standing) so landing never triggers
                // UE3's crouch-compress bob or 180-deg pose-transition yaw spin!
                if (cachedVaultCapeSfx is { IsValid: true }) player.StartAudioEvent(cachedVaultCapeSfx);
                if (cachedVaultGearSfx is { IsValid: true }) player.StartAudioEvent(cachedVaultGearSfx);
                EnemyAnimPlayer.PlayRedirectStumble(target,player);
                Vector3 shoveDir = -vaultDir;
                target.Move(new Vector3(shoveDir.X * 28f, shoveDir.Y * 28f, 0f));
                target.Velocity = new Vector3(shoveDir.X * 150f, shoveDir.Y * 150f, 0f);
                player.PlaySound_Impact(
                    Villain: target, bIsStrike: false, bFinishingBlow: false, bIsHeadImpact: false,
                    bIsPunch: false, bIsStrong: false, bIsBlocked: false, bCanEmote: true,
                    bIsQuick: true, bPlayerAttacked: false, bForceEmote: false);
            }
            catch (Exception) { }
            PulseHaptic(3u, 0.72f, 0.14f, 105f);
        }

        // Keep the vaulted enemy facing forward (1-to-1 with Arkham Shadow — their back stays exposed to Batman!).
        try
        {
            var er = target.Rotation;
            er.Yaw = vaultEnemyOrigYaw;
            target.SetRotation(er);
            DeferOtherEnemyAttacks(manager, player, target);
        }
        catch (Exception) { }

        // 2. 3-point path: [0.0..0.5] = start->rampPos (on the ground), [0.5..1.0] = rampPos->landPos (high +2.60m arc!).
        Vector3 horizPos = horizT <= 0.50f
            ? Vector3.Lerp(vaultStartPos, vaultRampPos, horizT / 0.50f)
            : Vector3.Lerp(vaultRampPos, vaultLandPos, (horizT - 0.50f) / 0.50f);
        bool airbornePhase = u >= 0.16f;
        Vector3 desiredPos = new(horizPos.X, horizPos.Y, vaultFloorZ + liftZ);
        if (u < 1f)
        {
            try
            {
                // Use PHYS_Flying while airborne (now supported by fp_on_foot_pawn in camera.cpp and
                // TickTorso in ArmIkProbe.cs!) so UE3 NEVER enters physFalling or spawns RSpecialMoveInstance_Land!
                player.SetPhysics(airbornePhase ? Actor.EPhysics.PHYS_Flying : Actor.EPhysics.PHYS_Walking);
                player.Velocity = Vector3.Zero;
                if (!player.SetLocation(desiredPos))
                    player.Move(desiredPos - player.Location);
            }
            catch (Exception) { }
        }

        // 3. Smooth mid-air 180-deg camera + body turn so Batman faces down at the enemy's back at the apex!
        //    Open-loop thresholded integral (>= 1.0 deg per emit, above camera.cpp's 0.5 deg cutoff):
        //    zero degrees dropped, zero oscillation, and never fights physical HMD head movement mid-air!
        float desiredApplied = vaultTotalYawDelta * turnT;
        float stepYaw = desiredApplied - vaultYawApplied;
        if (MathF.Abs(stepYaw) >= 1.0f)
        {
            vaultYawApplied += stepYaw;
            if (_turnYaw != null) _turnYaw(stepYaw);
            gazeYawDeg += stepYaw;
            float rad = gazeYawDeg * (MathF.PI / 180f);
            gazeForward = new Vector3(MathF.Cos(rad), MathF.Sin(rad), 0f);
        }
        try
        {
            player.bLockDesiredRotation = false;
            player.bDesiredRotationSet = true;
            if (player.Anim is { IsValid: true } anim)
            {
                anim.StopFaceAt();
                anim.StopMoveTo();
                anim.OverrideYawVelocity(0f);
            }
            player.SetYawRadians(gazeYawDeg * (MathF.PI / 180f));
            var dr = player.DesiredRotation;
            dr.Yaw = gazeYawDeg;
            dr.Pitch = 0f;
            dr.Roll = 0f;
            player.DesiredRotation = dr;
        }
        catch (Exception) { }

        // 4. Mid-air VERY PAUSED slow-mo apex hang (u in [0.42..0.84], TimeDilation = 0.15x!):
        //    Shows the white Punch-To Reticle (cueReticle = vaultTarget, focus = null) just like Arkham Shadow!
        if (u >= 0.36f)
        {
            if (!vaultPromptShown)
            {
                vaultPromptShown = true;
                focus = null;
                currentStep = default;
            }
            if (u >= 0.42f && u <= 0.84f && player.WorldInfo is { IsValid: true } wi)
            {
                vaultSlowMoWorld = wi;
                wi.TimeDilation = 0.15f;
            }
            else if (u > 0.84f && vaultSlowMoWorld is { IsValid: true } wiRestore)
            {
                wiRestore.TimeDilation = 1.0f;
                vaultSlowMoWorld = null;
            }

            // Detect mid-air punch from either hand -> launch the enemy forward across the room!
            for (int side = 0; side < 2; ++side)
            {
                if (!handValid[side]) continue;
                bool punched = handStroke[side] == CombatStroke.Strike ||
                    hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out _, out _) ||
                    hands[side].TryMatchDirectionalArrow(now, StrikePrompt.HammerDown, Vector3.UnitX, out _, out _) ||
                    hands[side].TryMatchDirectionalArrow(now, StrikePrompt.SwingLeft, Vector3.UnitX, out _, out _) ||
                    hands[side].TryMatchDirectionalArrow(now, StrikePrompt.SwingRight, Vector3.UnitX, out _, out _);
                if (punched)
                {
                    ExecuteAerialVaultStrike(pc, player, target, side, gazeYawDeg, handWorld[side], now);
                    return true;
                }
            }
        }

        // 5. No mid-air punch -> Batman lands cleanly behind the enemy with boot/cape land SFX, enemy back stays exposed!
        if (u >= 1f)
        {
            EndAerialVault(restoreTime: true, playLandAnim: true, landYawDeg: gazeYawDeg);
            hitSlideLockUntil = Math.Max(hitSlideLockUntil, now + 380);
            bodyStabilizeUntil = Math.Max(bodyStabilizeUntil, now + 380);
            vaultBackHoldTarget = target;
            vaultBackHoldYaw = vaultEnemyOrigYaw;
            vaultBackHoldUntil = now + 750;
            focus = target;
            comboStep = 1;
            inBeatdown = false;
            comboPattern = FreeflowContact.PickNextPattern(comboPattern, FreeflowContact.PatternCount);
            currentStep = ResolveComboStep(target, 1, 1, false, comboPattern);
            promptShownAt = now;
            comboEnds = now + ComboWindowMs;
            PulseHaptic(3u, 0.38f, 0.11f, 80f);
            Debug.Log("AKVR Aerial Vault landed cleanly behind enemy (no mid-air punch)");
        }
        return true;
    }

    private void ExecuteAerialVaultStrike(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain target,
        int handSide, float gazeYawDeg, Vector3 handWorldPos, long now)
    {
        // Prefer whichever enemy the player is looking at in mid-air (if within leap range),
        // otherwise dive straight onto the vaulted enemy!
        RPawnVillain strikeTarget = (ValidTarget(gazeTarget) &&
            HorizontalDistSq(player.Location, gazeTarget!.Location) <= MaxLeapRange * MaxLeapRange)
            ? gazeTarget!
            : target;

        Vector3 startPos = player.Location;
        Vector3 toEnemy = strikeTarget.Location - startPos;
        toEnemy.Z = 0f;
        float dist = toEnemy.Length();
        Vector3 approach = dist > 1f ? (toEnemy / dist) : -vaultDir;
        Vector3 destPos = new(
            strikeTarget.Location.X - approach.X * PunchToStandoff,
            strikeTarget.Location.Y - approach.Y * PunchToStandoff,
            vaultFloorZ);

        // Restore world time immediately and dive-fly straight to the enemy (Arkham Shadow mid-air Punch-To!).
        if (vaultSlowMoWorld is { IsValid: true } wi && batclawPhase != BatclawPhase.SlowMoSlam)
        {
            try { wi.TimeDilation = 1.0f; } catch (Exception) { }
        }
        vaultSlowMoWorld = null;
        vaultStruckMidAir = true;
        vaultStrikeLandStartAt = now;
        vaultStrikeStartPos = startPos;
        vaultStrikeDestPos = destPos;
        vaultStrikeLaunchDir = approach;
        vaultStrikeHandWorld = handWorldPos;
        vaultStrikeTarget = strikeTarget;
        vaultStrikeHand = handSide;
        vaultStrikeImpactApplied = false;

        if (player.StrikeWoosh is { IsValid: true } woosh)
        {
            try { player.StartAudioEvent(woosh); } catch (Exception) { }
        }
        PulseHaptic(handSide == 0 ? 1u : 2u, 0.55f, 0.10f, 110f);

        focus = null;
        currentStep = default;
        comboStep = 0;
        inBeatdown = false;
        Debug.Log($"AKVR Aerial Vault MID-AIR DIVE STRIKE hand={(handSide == 0 ? "L" : "R")} dist={dist:F0}uu -> flying to enemy={strikeTarget.Ptr}!");
    }

    private void EndAerialVault(bool restoreTime, bool playLandAnim = false, float? landYawDeg = null)
    {
        if (restoreTime && vaultSlowMoWorld is { IsValid: true } wi && batclawPhase != BatclawPhase.SlowMoSlam)
        {
            try { wi.TimeDilation = 1.0f; } catch (Exception) { }
        }
        vaultSlowMoWorld = null;
        if (vaultPlayer is { IsValid: true } p)
        {
            try
            {
                p.IgnoreCollisionWithPawn = null;
                // Place cleanly at vaultFloorZ while still in PHYS_Flying, then transition directly to
                // PHYS_Walking so UE3 never enters physFalling or spawns RSpecialMoveInstance_Land,
                // and never jolts the skeleton with a PHYS_None -> Falling -> Standing transition.
                p.Velocity = Vector3.Zero;
                if (MathF.Abs(p.Location.Z - vaultFloorZ) > 0.5f)
                    p.SetLocation(new Vector3(p.Location.X, p.Location.Y, vaultFloorZ));
                p.SetPhysics(Actor.EPhysics.PHYS_Walking);
                if (p.CurrentSpecialMove is { IsValid: true } sm)
                {
                    try { sm.FinishSpecialMove(); } catch (Exception) { }
                }
                if (p.Anim is { IsValid: true } anim)
                {
                    anim.ClearQueue();
                    anim.StopMoveTo();
                    anim.StopFaceAt();
                    anim.OverrideYawVelocity(0f);
                }
                if (playLandAnim)
                {
                    if (cachedLandCapeSfx is { IsValid: true }) p.StartAudioEvent(cachedLandCapeSfx);
                    if (cachedLandGearSfx is { IsValid: true }) p.StartAudioEvent(cachedLandGearSfx);
                }
                float finalYaw = HeadsetGaze.TryReadView(out _, out float liveYaw) && float.IsFinite(liveYaw)
                    ? liveYaw
                    : (landYawDeg ?? p.Rotation.Yaw);
                p.bLockDesiredRotation = false;
                p.bDesiredRotationSet = true;
                p.SetYawRadians(finalYaw * (MathF.PI / 180f));
                var dr = p.DesiredRotation;
                dr.Yaw = finalYaw;
                dr.Pitch = 0f;
                dr.Roll = 0f;
                p.DesiredRotation = dr;
            }
            catch (Exception) { }
        }
        vaultActive = false;
        IsAerialVaulting = false;
        vaultStruckMidAir = false;
        vaultStrikeTarget = null;
        vaultStrikeImpactApplied = false;
        vaultPlayedAirAnim = false;
        vaultTarget = null;
        vaultPlayer = null;
        vaultPromptShown = false;
        vaultStumbledEnemy = false;
        vaultPostLandLogFrames = 0;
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
            if (distSq < 1f || distSq > 1200f * 1200f) continue;

            Vector2 dir = toEnemy / MathF.Sqrt(distSq);
            float dot = Vector2.Dot(dir, dodgeDir2D);
            bool unblockable = IsUnblockableAttack(enemy, player);

            // Always prioritize an unblockable charging attacker if dodging toward them (or neutral click when they're rushing you!)
            if (unblockable && (dot >= 0.25f || (neutralStick && distSq <= 650f * 650f)) && distSq < bestChargerDistSq)
            {
                bestChargerDistSq = distSq;
                bestCharger = enemy;
            }
            else if (!neutralStick && dot >= 0.45f && distSq <= 1200f * 1200f && distSq < bestDirDistSq)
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
        !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable() &&
        !EnemyAnimPlayer.IsKoPending(enemy);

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

    // Whitelisted string -> class lookup for akvr_enemy_reactions.json (EnemyReactionConfig.KnownReactions).
    internal static Class? ResolveDamageType(string name) => name switch
    {
        "RDmgType_BeatDown" => RDmgType_BeatDown.StaticClass(),
        "RDmgType_BeatDownStart" => RDmgType_BeatDownStart.StaticClass(),
        "RDmgType_BeatDownEnd" => RDmgType_BeatDownEnd.StaticClass(),
        "RDmgType_BeatDownCritical" => RDmgType_BeatDownCritical.StaticClass(),
        "RDmgType_BeatDownCriticalStart" => RDmgType_BeatDownCriticalStart.StaticClass(),
        "RDmgType_BeatDownCriticalEnd" => RDmgType_BeatDownCriticalEnd.StaticClass(),
        "RDmgType_Strike" => RDmgType_Strike.StaticClass(),
        "RDmgType_QuickStrike" => RDmgType_QuickStrike.StaticClass(),
        "RDmgType_CriticalStrike" => RDmgType_CriticalStrike.StaticClass(),
        "RDmgType_HeavyStrike" => RDmgType_HeavyStrike.StaticClass(),
        "RDmgType_MultiStrike" => RDmgType_MultiStrike.StaticClass(),
        "RDmgType_Counter" => RDmgType_Counter.StaticClass(),
        "RDmgType_CounterWeak" => RDmgType_CounterWeak.StaticClass(),
        "RDmgType_CriticalCounter" => RDmgType_CriticalCounter.StaticClass(),
        "RDmgType_SuperStun" => RDmgType_SuperStun.StaticClass(),
        "RDmgType_SuperStunFinal" => RDmgType_SuperStunFinal.StaticClass(),
        "RDmgType_ShockedStumble" => RDmgType_ShockedStumble.StaticClass(),
        "RDmgType_BlockBreaker" => RDmgType_BlockBreaker.StaticClass(),
        "RDmgType_BlockBreakerWeak" => RDmgType_BlockBreakerWeak.StaticClass(),
        "RDmgType_GroupStun" => RDmgType_GroupStun.StaticClass(),
        "RDmgType_BigHit" => RDmgType_BigHit.StaticClass(),
        "RDmgType_BigZapHit" => RDmgType_BigZapHit.StaticClass(),
        "RDmgType_KnockBack" => RDmgType_KnockBack.StaticClass(),
        "RDmgType_Ragdoll" => RDmgType_Ragdoll.StaticClass(),
        "RDmgType_AirStrike" => RDmgType_AirStrike.StaticClass(),
        "RDmgType_AirStrikeEnd" => RDmgType_AirStrikeEnd.StaticClass(),
        "RDmgType_AirStrikeEndHigh" => RDmgType_AirStrikeEndHigh.StaticClass(),
        "RDmgType_BatClaw" => RDmgType_BatClaw.StaticClass(),
        "RDmgType_BatclawPull" => RDmgType_BatclawPull.StaticClass(),
        "RDmgType_BatClawSlam" => RDmgType_BatClawSlam.StaticClass(),
        "RDmgType_BatClawSlamSuper" => RDmgType_BatClawSlamSuper.StaticClass(),
        "RDmgType_ChargeStrike" => RDmgType_ChargeStrike.StaticClass(),
        "RDmgType_SwingKick" => RDmgType_SwingKick.StaticClass(),
        "RDmgType_StrikeFloor" => RDmgType_StrikeFloor.StaticClass(),
        _ => null,
    };

    private ComboPromptStep ResolveComboStep(RPawnVillain target, int step, int handSide, bool beatdown, int pattern)
    {
        int forced = _readForceGesture != null ? _readForceGesture() : 0;
        ComboPromptStep chosen = forced switch
        {
            1 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
            2 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 3 - ((step - 1) % 3)),
            3 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 5 - ((step - 1) % 5)),
            4 => new ComboPromptStep(StrikePrompt.SwingLeft, StrikeZone.LeftChest),
            5 => new ComboPromptStep(StrikePrompt.SwingRight, StrikeZone.RightChest),
            6 => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            7 => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            8 => new ComboPromptStep(StrikePrompt.DiagUpRight, StrikeZone.LeftChest),
            9 => new ComboPromptStep(StrikePrompt.DiagUpLeft, StrikeZone.RightChest),
            10 => new ComboPromptStep(StrikePrompt.DiagDownRight, StrikeZone.LeftChest),
            11 => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.RightChest),
            _ => FreeflowContact.NextComboStep(step, handSide, beatdown, pattern),
        };
        bool isFlurryFinisher = chosen.Prompt == StrikePrompt.Flurry && chosen.FlurryRemaining <= 1;
        EnemyAnimPlayer.PlayPromptPose(target, EnemyReactionConfig.Get(GestureFor(chosen.Prompt, isFlurryFinisher)));
        return chosen;
    }

    private static ReactionGesture GestureFor(StrikePrompt prompt, bool flurryFinisher) => prompt switch
    {
        StrikePrompt.Flurry => flurryFinisher ? ReactionGesture.FlurryFinisher : ReactionGesture.FlurryHit,
        StrikePrompt.SwingLeft => ReactionGesture.SwingLeft,
        StrikePrompt.SwingRight => ReactionGesture.SwingRight,
        StrikePrompt.Uppercut => ReactionGesture.Uppercut,
        StrikePrompt.HammerDown => ReactionGesture.HammerDown,
        StrikePrompt.DiagUpRight => ReactionGesture.DiagUpRight,
        StrikePrompt.DiagUpLeft => ReactionGesture.DiagUpLeft,
        StrikePrompt.DiagDownRight => ReactionGesture.DiagDownRight,
        StrikePrompt.DiagDownLeft => ReactionGesture.DiagDownLeft,
        _ => ReactionGesture.Straight,
    };

    private Class ReactionClass(ReactionProfile p, bool useKo, bool critical)
    {
        string name = useKo ? p.KoReaction : p.Reaction;
        // Automatic Beatdown variants: first hit of a chain starts the beatdown, a critical-speed finisher goes critical.
        if (!useKo && name == "RDmgType_BeatDown" && comboStep == 0) name = "RDmgType_BeatDownStart";
        if (useKo && critical && name == "RDmgType_BeatDownEnd") name = "RDmgType_BeatDownCriticalEnd";
        return ResolveDamageType(name) ?? RDmgType_BeatDown.StaticClass();
    }

    private bool ApplyHit(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain enemy,
        int handSide, ReactionProfile profile, bool counter, bool critical, bool isSwing, bool isHead, float damage,
        bool allowKo, bool directionalThrow, bool applyLaunch, Vector3 swingDir, Vector3 contact, long now, out bool isKo)
    {
        isKo = false;
        if (!ValidTarget(enemy)) return false;
        Vector3 heading = swingDir.LengthSquared() > 0.01f
            ? new Vector3(swingDir.X, swingDir.Y, 0f)
            : new Vector3(enemy.Location.X - player.Location.X, enemy.Location.Y - player.Location.Y, 0f);
        if (heading.LengthSquared() < 0.001f) heading = Vector3.UnitX;
        heading = Vector3.Normalize(heading);
        Vector3 side = new(-heading.Y, heading.X, 0f); // right of the swing direction

        // Which way the hit pushes, seen from Batman: picks the tuner's to-left / to-right clip variant.
        Vector3 toEnemy = new(enemy.Location.X - player.Location.X, enemy.Location.Y - player.Location.Y, 0f);
        float pushSide = 0f;
        if (toEnemy.LengthSquared() > 1f)
        {
            toEnemy = Vector3.Normalize(toEnemy);
            pushSide = Vector3.Dot(heading, new Vector3(-toEnemy.Y, toEnemy.X, 0f)); // + = Batman's right
        }
        int pushSideIdx = pushSide > 0.35f ? 1 : pushSide < -0.35f ? -1 : 0;
        var chosenClip = EnemyReactionConfig.AnimationFor(profile, pushSideIdx);
        bool importedVisual = ImportedPosePreview.IsImportedName(chosenClip.Clip);
        bool importedAvailable = importedVisual && ImportedPosePreview.CanPlayReaction(enemy, chosenClip);
        // Verify the clip is actually loaded/playable before deferring KO! Otherwise an unloaded clip
        // would set lethalWithClip=true (preventing KO) while EnemyAnimPlayer.Arm skipped playing it!
        bool hasCustomClip = EnemyAnimPlayer.CanPlay(enemy, profile, pushSideIdx);

        // Non-lethal combo protection: keep the enemy standing at >= 1 HP until the combination finisher!
        // Also: when the user configured a real Arkham Knight clip in akvr_enemy_reactions.json (e.g. arrow swipes,
        // Beatdown finishers), keep the hit pose-driven (non-ragdoll RDmgType_BeatDown, no instant PhysX ragdoll
        // takedown) so RAnimNode_Pose.ChangePose ALWAYS runs and plays the tuned animation clip!
        bool lethalWithClip = false;
        if (profile.KeepStanding) allowKo = false;
        float effectiveDamage = damage;
        if (hasCustomClip && allowKo && enemy.Health <= damage)
        {
            lethalWithClip = true;
            allowKo = false;
        }
        if (!allowKo)
        {
            if (enemy.Health <= 2) enemy.Health = 3;
            effectiveDamage = MathF.Min(damage, MathF.Max(1f, enemy.Health - 2f));
        }

        var hit = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
        hit.Attacker = player;
        bool useKo = allowKo && (!directionalThrow || enemy.Health <= effectiveDamage);
        hit.DamageType = hasCustomClip
            ? (directionalThrow && !profile.KeepStanding && !importedAvailable
                ? RDmgType_KnockBack.StaticClass()
                : (comboStep == 0 ? RDmgType_BeatDownStart.StaticClass() : RDmgType_BeatDown.StaticClass()))
            : ReactionClass(profile, useKo, critical);
        if (profile.HeavyImpact && !profile.KeepStanding && !hasCustomClip)
        {
            hit.Impulse = heading * profile.ImpulseHorizontal + side * (profile.SideThrow * 1.7f) +
                Vector3.UnitZ * profile.ImpulseVertical;
            hit.bHeavyHit = true;
            hit.bCritical = true;
            hit.bWillKnockOverOtherPawns = true;
            hit.BoneName = new FName(isHead ? "Bip01_Head" : "Bip01_Spine2");
        }
        hit.DamageAmount = effectiveDamage;
        hit.bCanBeBlocked = false;
        hit.bIgnoreBatmanAttackMove = true;
        // When playing a custom clip from the Tuner, keep HitReactionHeading straight away from Batman so UE3's
        // RBMBehaviour_HitReaction never spins the enemy 65 deg sideways before our clip plays!
        hit.HitReactionHeading = hasCustomClip && toEnemy.LengthSquared() > 0.01f ? toEnemy : heading;

        int comboBefore = pc.GetComboLength();
        // Arm the tuner's real clip before the hit so the game's own hit-reaction ChangePose can carry it.
        EnemyAnimPlayer.Arm(enemy, profile, pushSideIdx, lethalWithClip ? player : null, faceTarget: player);
        var result = enemy.DamagedBy(hit);
        string handLabel = handSide == 0 ? "L" : "R";
        Debug.Log($"AKVR tracked {(counter ? "counter" : critical ? "CRITICAL strike" : "strike")} hand={handLabel} dmg={damage:F1} throw={directionalThrow} clip={hasCustomClip} reaction={(useKo ? profile.KoReaction : profile.Reaction)} target={enemy.Ptr} result={result}");

        bool landed = result == RPawnCombat.DamageResult.DMG_Hit || result == RPawnCombat.DamageResult.DMG_KO;
        if (!landed) { EnemyAnimPlayer.Cancel(enemy); return false; }
        if (importedAvailable && tumblePawn?.Ptr == enemy.Ptr) EndAirTumble();
        bool importedPoseStarted = EnemyAnimPlayer.Commit(enemy);

        isKo = result == RPawnCombat.DamageResult.DMG_KO || lethalWithClip;
        if (isKo)
        {
            if (focus?.Ptr == enemy.Ptr)
            {
                focus = null;
                currentStep = default;
                comboStep = 0;
                inBeatdown = false;
            }
            if (leapTarget?.Ptr == enemy.Ptr)
                leapTarget = null;
        }

        // Launch velocity: only apply extra physics launch when NOT playing a baked root-motion clip
        // (or on a downward slam), so root-motion knockdown clips never float awkwardly in mid-air at the end!
        if (applyLaunch && !importedPoseStarted && !profile.KeepStanding && (!hasCustomClip || profile.LiftPower < -100f) &&
            (profile.PushPower != 0f || profile.SideThrow != 0f || profile.LiftPower != 0f))
        {
            try
            {
                enemy.Velocity = heading * profile.PushPower + side * profile.SideThrow +
                    Vector3.UnitZ * profile.LiftPower;
            }
            catch (Exception) { }
        }
        if (applyLaunch && !profile.KeepStanding && profile.HasAirEffect)
            StartAirTumble(enemy, profile, now, applyMeshEffect: !importedPoseStarted);
        if (profile.DeferOthers && lastManager is { IsValid: true } deferManager)
            DeferOtherEnemyAttacks(deferManager, player, enemy);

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

        bool spawnedNativeVfx = false;
        try
        {
            var impactPs = player.GetImpactPS(result, enemy, critical || isKo, critical || directionalThrow, Math.Max(1, pc.GetComboLength()));
            if (impactPs is not { IsValid: true })
            {
                var strength = (RPawnPlayerCombat.HitStrength)((critical || isKo || directionalThrow) ? 2 : 1);
                impactPs = RCombatMove_BatmanCounter.DefaultObject.GetImpactPS(strength);
            }
            if (impactPs is { IsValid: true })
            {
                var dirRot = new Rotator
                {
                    Pitch = 0f,
                    Yaw = MathF.Atan2(heading.Y, heading.X) * (180f / MathF.PI),
                    Roll = 0f
                };
                // Spawn Rocksteady's native 3D UE3 impact ParticleSystem right at the fist-to-enemy contact point!
                if (player.WorldInfo?.MyEmitterPool is { IsValid: true } pool)
                {
                    var psc = pool.SpawnEmitter(impactPs, contact, dirRot);
                    spawnedNativeVfx = psc is { IsValid: true };
                }
                if (!spawnedNativeVfx)
                {
                    var bone = new FName(isHead ? "Bip01-Head" : "Bip01-Spine2");
                    player.SpawnHitParticles(enemy, bone, dirRot, impactPs, handSide == 0, default, default);
                    spawnedNativeVfx = true;
                }
                try
                {
                    var rainBone = new FName(isHead ? "Bip01-Head" : "Bip01-Spine2");
                    player.SpawnRainImpactFX(enemy, rainBone, dirRot);
                }
                catch (Exception) { }
                Debug.Log($"AKVR native hit VFX: ps={impactPs.GetPathName()} spawned={spawnedNativeVfx} crit={critical || isKo || directionalThrow}");
            }
        }
        catch (Exception ex)
        {
            Debug.Log($"AKVR native hit VFX error: {ex.Message}");
        }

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

        // Only fall back to the 2D billboard flash if native UE3 impact particles failed to spawn.
        if (!spawnedNativeVfx)
        {
            flash = contact;
            flashDir = swingDir.LengthSquared() > 0.01f ? swingDir : heading;
            flashStartedAt = now;
            flashStyle = counter
                ? CounterIndicators.HitStyleCounter
                : (critical || isKo ? CounterIndicators.HitStyleCritical : CounterIndicators.HitStyleNormal);
        }
        else
        {
            flashStartedAt = 0;
        }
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
        var parryProfile = EnemyReactionConfig.Get(counterKnockdown ? ReactionGesture.ParryKnockdown : ReactionGesture.ParryStagger);
        bool parryHead = parryProfile.TargetBone == "Head";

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
                countered = ApplyHit(pc, player, best, handSide, parryProfile, counter: true, critical: false, isSwing: false, isHead: parryHead,
                    parryProfile.Damage, allowKo: counterKnockdown && parryProfile.AllowKo, directionalThrow: false, applyLaunch: true, counterDir, best.Location + Vector3.UnitZ * 26f, now, out isKo);
                break;
            }
        }
        else if (move is RCombatMove_VillainAttack attack)
        {
            attack.MoveCountered();
            ApplyHit(pc, player, best, handSide, parryProfile, counter: true, critical: false, isSwing: false, isHead: parryHead,
                parryProfile.Damage, allowKo: counterKnockdown && parryProfile.AllowKo, directionalThrow: false, applyLaunch: true, counterDir, best.Location + Vector3.UnitZ * 26f, now, out isKo);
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
            comboPattern = FreeflowContact.PickNextPattern(comboPattern, FreeflowContact.PatternCount);
            currentStep = ResolveComboStep(best, 1, handSide, best.IsStunned(), comboPattern);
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

        // Always exit RCombatMove_BatmanHit cleanly AND cancel any queued 3rd-person stagger/twist
        // animation on Batman's skeleton so his torso/belt NEVER turns or dislocates into the camera!
        if (hasValidHitMove)
        {
            Actor? attacker = (Actor?)hitMove!.HitBy ?? hitMove.DmgInfo.Attacker;
            Vector3 fallbackHeading = hitMove.HitReactionHeading;
            try
            {
                hitMove.ExitMove();
                player.bLockDesiredRotation = false;
                player.bDesiredRotationSet = false;
                if (player.Anim is { IsValid: true } anim)
                {
                    anim.ClearQueue();
                    anim.StopAllOverlaysInstantly();
                    anim.StopFaceAt();
                    anim.StopMoveTo();
                }
                player.ChangePose(new FName("Standing"), new FName("Relaxed"), FName.None, false, default, default, RAnimUtil.EMirrorChoice.MC_No, 1f);
            }
            catch (Exception) { }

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
        hitSlideLockUntil = now + 520;
        bodyStabilizeUntil = Math.Max(bodyStabilizeUntil, now + 520);

        // Interrupt any active combo/leap/Batclaw just like Arkham Shadow when taking a hit.
        ClearBatclaw(restoreTime: true);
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

        // Keep Batman's torso yaw & DesiredRotation immediately locked to gazeYawDeg on hit!
        try
        {
            player.bLockDesiredRotation = false;
            player.bDesiredRotationSet = false;
            player.SetYawRadians(gazeYawDeg * (MathF.PI / 180f));
            var dr = player.DesiredRotation;
            dr.Yaw = gazeYawDeg;
            dr.Pitch = 0f;
            dr.Roll = 0f;
            player.DesiredRotation = dr;
        }
        catch (Exception) { }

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

    // ==================== ARKHAM SHADOW 1-TO-1 BATCLAW SLAM ====================
    // Input: Right-Hand Button A (ONLY when in combat with a valid enemy target AND NOT looking at a rooftop grapple ledge,
    // so rooftop Grapple Launch -> Glide stays 100% conflict-free!).
    // Sequence:
    //  1. Hooked      -> Native RHarpoonGun fires + attaches cable, glowing 3D Pull-Back arrow appears on enemy.
    //  2. Pulling     -> Player yanks hand back toward chest -> enemy flies through the air straight to Batman.
    //  3. MidAirPunch -> Player punches incoming enemy -> launches enemy UP into the air + triggers 0.28x Slow-Motion!
    //  4. SlowMoSlam  -> Glowing Hammer-Down (vv) arrow appears -> downward slam restores 1.0x time & slams enemy into floor!
    private bool UpdateBatclawSlam(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 eye, float gazeYawDeg, Vector3 gazeForward,
        ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, ReadOnlySpan<Vector3> handWorld,
        ReadOnlySpan<CombatStroke> handStroke, long dtMs, long now)
    {
        bool buttonA = ReadRightButtonA();
        bool risingA = buttonA && !prevButtonA;
        prevButtonA = buttonA;

        // Suppress rooftop RB Grapple on button A while in combat looking at an enemy or mid-Batclaw
        // (whenever you look up at a rooftop grapple ledge, rooftopGrappleActive is true -> RB Grapple works normally!).
        bool rooftopGrappleActive = player.GrappleGun is { IsValid: true, bShowingGrappleIcon: true };
        bool combatBatclawReady = batclawPhase != BatclawPhase.None || (!rooftopGrappleActive && gazeTarget != null);
        if (_blockGrapple != null) _blockGrapple(combatBatclawReady ? 1 : 0);

        // If idle, check for Right-Hand A trigger (strictly gated against rooftop grapple-launch icon!).
        if (batclawPhase == BatclawPhase.None)
        {
            if (risingA && now >= batclawCooldownUntil && now >= counterCooldownUntil)
            {
                if (!rooftopGrappleActive)
                {
                    var target = FindBatclawTarget(player, manager, eye, gazeForward);
                    if (target != null)
                    {
                        StartBatclawHook(pc, player, target, gazeForward, handValid, handLocal, now);
                        return true;
                    }
                }
            }
            return false;
        }

        // Safety abort if target died/vanished or phase timed out (ALWAYS restores TimeDilation = 1.0f!).
        if (!ValidBatclawTarget(batclawTarget) || now >= batclawPhaseEnds)
        {
            ClearBatclaw(restoreTime: true);
            focus = null;
            currentStep = default;
            comboStep = 0;
            inBeatdown = false;
            return false;
        }

        var victim = batclawTarget!;
        Vector3 rightMuzzle = handValid[1]
            ? handWorld[1] + gazeForward * 14f
            : eye + gazeForward * 35f - Vector3.UnitZ * 18f;
        if (batclawGun is { IsValid: true } activeGun)
        {
            if (GadgetPoseOverride.MuzzleRay(activeGun, out var mPos, out _, out _))
            {
                rightMuzzle = mPos;
            }
            else if (activeGun.Mesh is { IsValid: true } gmPos)
            {
                try { rightMuzzle = gmPos.GetPosition(); } catch (Exception) { }
            }
        }
        Vector3 victimChest = victim.Location + Vector3.UnitZ * 24f;
        if (victim.Mesh is { IsValid: true } vChestMesh)
        {
            try
            {
                Vector3 boneLoc = vChestMesh.GetBoneLocation(new FName("Bip01_Spine2"), 0);
                if (float.IsFinite(boneLoc.X) && boneLoc.LengthSquared() > 1f)
                    victimChest = boneLoc;
            }
            catch (Exception) { }
        }

        switch (batclawPhase)
        {
            case BatclawPhase.Hooked:
            {
                focus = null;
                currentStep = default;
                // Keep the real 3D Batclaw gun mesh + NATIVE UE3 HarpoonRope[0] locked from claw muzzle -> enemy chest!
                if (batclawGun is { IsValid: true } heldGun)
                {
                    try
                    {
                        if (heldGun.Mesh is { IsValid: true, HiddenGame: true } gm) gm.SetHidden(false);
                        if (heldGun.Mesh2 is { IsValid: true, HiddenGame: true } gm2) gm2.SetHidden(false);
                        UpdateNativeBatclawRope(heldGun, player, victim, rightMuzzle, victimChest);
                    }
                    catch (Exception) { }
                }
                // Pure native UE3 rope ONLY (no fallback texture cable) + flat cyan Pull-Back arrow on top of Batclaw barrel!
                CounterIndicators.SetBatclawVisual(true, showPullOnHand: true, rightMuzzle, victimChest, drawFallbackCable: false);

                // Detect pull-back yank with right hand (or left hand) toward Batman's chest!
                for (int side = 1; side >= 0; --side)
                {
                    if (!handValid[side]) continue;
                    if (hands[side].TryMatchPullBack(now, handLocal[side], ref batclawMaxX[side], out float pullSpeed))
                    {
                        BeginBatclawPull(pc, player, victim, pullSpeed, now);
                        return true;
                    }
                }
                return true;
            }

            case BatclawPhase.Pulling:
            {
                focus = null;
                currentStep = default;
                if (EnemyReactionConfig.Get(ReactionGesture.BatclawPull).DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);
                // Keep the native 3D UE3 steel rope taut & reeling in while the enemy is pulled toward Batman!
                if (batclawGun is { IsValid: true } pullingGun)
                {
                    try { UpdateNativeBatclawRope(pullingGun, player, victim, rightMuzzle, victimChest); }
                    catch (Exception) { }
                }
                // Hide the cyan Pull-Back arrow on yank; never show any fallback texture cable!
                CounterIndicators.SetBatclawVisual(false, showPullOnHand: false, default, default, drawFallbackCable: false);

                // Allow throwing the punch IMMEDIATELY while the enemy is being pulled toward us!
                for (int side = 0; side < 2; ++side)
                {
                    if (!handValid[side]) continue;
                    bool punched = handStroke[side] == CombatStroke.Strike ||
                        hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out _, out _) ||
                        hands[side].TryMatchDirectionalArrow(now, StrikePrompt.Uppercut, Vector3.UnitX, out _, out _);
                    if (punched)
                    {
                        ExecuteBatclawTeleportLaunch(pc, player, manager, victim, side, gazeYawDeg, gazeForward, handWorld[side], now);
                        return true;
                    }
                }

                // 1-to-1 Arkham Shadow: pull the enemy only SLIGHTLY forward (~1.2m yank) so they stay at medium range
                // with the Punch-To Reticle ready, then your punch teleports Batman right to them for the Slow-Mo Slam!
                Vector3 toPlayer = player.Location - victim.Location;
                toPlayer.Z = 0f;
                float dist = toPlayer.Length();
                float minStop = MathF.Max(140f, player.GetCollisionRadius() + victim.GetCollisionRadius() + 45f);
                float stopDist = MathF.Max(minStop, batclawPullStartDist - 125f);

                if (dist <= stopDist + 14f)
                {
                    EnterBatclawMidAirPunch(pc, player, victim, gazeYawDeg, now);
                    return true;
                }

                Vector3 dir = toPlayer / dist;
                float stepHoriz = MathF.Min(dist - stopDist, dtMs * BatclawPullSpeedUuPerMs);
                Vector3 before = victim.Location;
                victim.Move(new Vector3(dir.X * stepHoriz, dir.Y * stepHoriz, 0f));
                float moved = MathF.Sqrt(HorizontalDistSq(before, victim.Location));
                if (moved < 2f)
                    EnterBatclawMidAirPunch(pc, player, victim, gazeYawDeg, now);
                return true;
            }

            case BatclawPhase.MidAirPunch:
            {
                // Enemy has been pulled forward with the Arkham Shadow Punch-To Reticle on their chest!
                // Throwing a punch teleports Batman right to them, flips them floating upside-down in mid-air, and triggers Slow-Mo!
                focus = null;
                currentStep = default;
                if (EnemyReactionConfig.Get(ReactionGesture.BatclawPull).DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);
                CounterIndicators.SetBatclawVisual(false, false, default, default);
                for (int side = 0; side < 2; ++side)
                {
                    if (!handValid[side]) continue;
                    bool punched = handStroke[side] == CombatStroke.Strike ||
                        hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out _, out _) ||
                        hands[side].TryMatchDirectionalArrow(now, StrikePrompt.Uppercut, Vector3.UnitX, out _, out _);
                    if (punched)
                    {
                        ExecuteBatclawTeleportLaunch(pc, player, manager, victim, side, gazeYawDeg, gazeForward, handWorld[side], now);
                        return true;
                    }
                }
                return true;
            }

            case BatclawPhase.SlowMoSlam:
            {
                focus = victim;
                comboEnds = now + 1500;
                currentStep = new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head);
                CounterIndicators.SetBatclawVisual(false, false, default, default);
                // Keep other enemies circling naturally WITHOUT attacking or interrupting the slow-mo Hammer-Down Slam!
                var launchTuning = batclawLaunchProfile ?? EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch);
                if (launchTuning.DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);
                // Keep slow-motion active & smoothly hold the enemy FLOATING UPSIDE-DOWN in mid-air (1-to-1 Arkham Shadow!)
                if (player.WorldInfo is { IsValid: true } wi)
                {
                    slowMoWorld = wi;
                    wi.TimeDilation = launchTuning.SlowMo;
                }
                UpdateUpsideDownFloat(victim, now);
                for (int side = 0; side < 2; ++side)
                {
                    if (!handValid[side]) continue;
                    // Downward Hammer-Down slam gesture (vv)!
                    if (hands[side].TryMatchDirectionalArrow(now, StrikePrompt.HammerDown, Vector3.UnitX, out _, out float slamSpeed))
                    {
                        ExecuteBatclawSlowMoSlam(pc, player, victim, side, slamSpeed, gazeForward, handWorld[side], now);
                        return true;
                    }
                }
                return true;
            }
        }
        return false;
    }

    private void StartBatclawHook(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain target,
        Vector3 gazeForward, ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, long now)
    {
        batclawPhase = BatclawPhase.Hooked;
        batclawTarget = target;
        batclawRopeStraightened = false;
        batclawPhaseEnds = now + 2600;
        batclawMaxX[0] = handValid[0] ? handLocal[0].X : 0f;
        batclawMaxX[1] = handValid[1] ? handLocal[1].X : 0f;

        focus = null;
        inBeatdown = false;
        comboStep = 1;
        currentStep = default;
        promptShownAt = now;
        comboEnds = now + 2600;

        // Equip native 3D RHarpoonGun right into Batman's right hand (using calibrated HandPose + explicit SetHidden(false)
        // so the real 3D Batclaw gun mesh is 100% solid & visible!) + fire native sound!
        batclawGun = FindHarpoonGun(player);
        Vector3 chestPos = target.Location + Vector3.UnitZ * 24f;
        if (batclawGun is { IsValid: true } gun)
        {
            try
            {
                GadgetPoseOverride.HolsterHold(player, gun, 1);
                if (player.Mesh is { IsValid: true } pm && gun.Mesh is { IsValid: true } gm &&
                    GadgetPoseOverride.HandPose(gun, 1, out string handBone, out var loc, out var q))
                {
                    pm.DetachComponent(gm);
                    pm.AttachComponent(gm, new FName(handBone), loc, GadgetPoseOverride.ToRotator(q), Vector3.One);
                    gm.SetHidden(false);
                }
                else
                {
                    gun.AttachToHand(new FName("Bip01_R_Hand"));
                    if (gun.Mesh is { IsValid: true } gmFallback) gmFallback.SetHidden(false);
                }
                if (gun.Mesh2 is { IsValid: true } gm2) gm2.SetHidden(false);
                gun.SetHidden(false);
                gun.HarpoonTarget = target;
                gun.HarpoonTargetPos_0 = chestPos;
                gun.PlayFireSound();
                gun.ReSpawnProjectile();
                // Prevent GadgetPoseOverride from redirecting FireHarpoonProjectile onto a random wall/surface!
                GadgetPoseOverride.SuppressNextHarpoonAimRedirect = true;
                gun.FireHarpoonProjectile(0, chestPos);
            }
            catch (Exception) { }
        }
        else if (player.StrikeWoosh is { IsValid: true } woosh)
        {
            player.StartAudioEvent(woosh);
        }

        // Square the enemy straight toward Batman before playing the hook reaction so they never flinch sideways!
        Vector3 hookToPlayer = new(player.Location.X - target.Location.X, player.Location.Y - target.Location.Y, 0f);
        if (hookToPlayer.LengthSquared() > 1f)
        {
            hookToPlayer = Vector3.Normalize(hookToPlayer);
            FaceActorToward(target, hookToPlayer);
        }
        else hookToPlayer = Vector3.UnitX;

        // Apply non-lethal standing chest-hooked recoil (hitHeading points AWAY from Batman so UE3 keeps enemy facing us!).
        ApplyBatclawDamage(player, target, EnemyReactionConfig.Get(ReactionGesture.BatclawHook), -hookToPlayer, pullDir: hookToPlayer);

        PulseHaptic(2u, 0.85f, 0.14f, 140f);
        Debug.Log($"AKVR Batclaw HOOKED target={target.Ptr} dist={MathF.Sqrt(HorizontalDistSq(player.Location, target.Location)):F0}uu");
    }

    private void BeginBatclawPull(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain victim, float pullSpeed, long now)
    {
        batclawPhase = BatclawPhase.Pulling;
        batclawPhaseEnds = now + 700;
        batclawPullStartDist = MathF.Sqrt(HorizontalDistSq(player.Location, victim.Location));

        // Keep the Batclaw gun + native UE3 rope visible while reeling the enemy in (stowed on arrival or punch)!
        if (batclawGun is { IsValid: true } gun)
        {
            try
            {
                if (gun.ClawReleaseSound is { IsValid: true } snd) player.StartAudioEvent(snd);
            }
            catch (Exception) { }
        }
        else if (player.StrikeWoosh is { IsValid: true } woosh)
        {
            player.StartAudioEvent(woosh);
        }

        // Square the enemy straight toward Batman BEFORE playing the BatclawPull animation.
        // CRITICAL: HitReactionHeading in Arkham Knight is the incoming hit direction (AWAY from Batman = -towardPlayer);
        // passing towardPlayer spun the enemy 180 deg backward!
        Vector3 towardPlayer = player.Location - victim.Location;
        towardPlayer.Z = 0f;
        if (towardPlayer.LengthSquared() > 1f)
        {
            towardPlayer = Vector3.Normalize(towardPlayer);
            FaceActorToward(victim, towardPlayer);
        }
        else towardPlayer = Vector3.UnitX;
        ApplyBatclawDamage(player, victim, EnemyReactionConfig.Get(ReactionGesture.BatclawPull), -towardPlayer, pullDir: towardPlayer);

        PulseHaptic(2u, 1.0f, 0.22f, 95f);
        Debug.Log($"AKVR Batclaw PULL yanked speed={pullSpeed:F2}m/s dist={batclawPullStartDist:F0}uu");
    }

    private void EnterBatclawMidAirPunch(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain victim,
        float gazeYawDeg, long now)
    {
        StowBatclawGunOnly();
        batclawPhase = BatclawPhase.MidAirPunch;
        batclawPhaseEnds = now + 1600;
        FaceTargetYaw(pc, player, victim, gazeYawDeg, minDeltaDeg: 18f);
        focus = null;
        currentStep = default;
        promptShownAt = now;
        comboEnds = now + 1600;
        Debug.Log("AKVR Batclaw enemy pulled -> Punch-To Reticle ready for Teleport Launch!");
    }

    private void ExecuteBatclawTeleportLaunch(RPlayerControllerCombat pc, RPawnPlayerBm player, RBMCombatManager manager,
        RPawnVillain victim, int handSide, float gazeYawDeg, Vector3 gazeForward, Vector3 handWorldPos, long now)
    {
        StowBatclawGunOnly();
        CounterIndicators.SetBatclawVisual(false, false, default, default);
        var launch = EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch);
        batclawLaunchProfile = launch;
        if (launch.DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);

        // 1-to-1 Arkham Shadow: Batman TELEPORTS right up to the pulled enemy and faces them cleanly!
        TeleportToStandoff(player, victim);
        FaceTargetYaw(pc, player, victim, gazeYawDeg, minDeltaDeg: 8f);

        Vector3 fwd = victim.Location - player.Location;
        fwd.Z = 0f;
        fwd = fwd.LengthSquared() > 1f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        Vector3 launchDir = Vector3.Normalize(fwd * 0.35f + Vector3.UnitZ * 0.94f);

        // Non-lethal AIRBORNE launch punch: keep pose-driven (directionalThrow: false so RDmgType_BeatDown runs
        // and bCanBeHitInCombat stays true during 0.25x Slow-Mo!) while Beatdown_Strike_End_01 launches them upside-down!
        bool launchHead = launch.TargetBone != "Chest";
        if (!ApplyHit(pc, player, victim, handSide, launch, counter: false, critical: false, isSwing: false, isHead: launchHead,
            launch.Damage, allowKo: false, directionalThrow: false, applyLaunch: false, launchDir,
            ComputeContactPoint(victim, handWorldPos, hasHandWorld: true, isHead: launchHead), now, out _))
        {
            // If DamagedBy declined during BatclawPull recovery, still play the tuned BatclawLaunch clip directly!
            EnemyAnimPlayer.Arm(victim, launch, 0, faceTarget: player);
            EnemyAnimPlayer.Commit(victim);
        }

        bool hasLaunchClip = EnemyReactionConfig.AnimationFor(launch, 0).IsSet;
        bool wantsCustomFlip = !hasLaunchClip && (launch.FlipPitch != 0f || launch.FlipRoll != 0f || launch.LiftHeight > 0.5f);
        if (wantsCustomFlip && victim.Mesh is { IsValid: true } vMesh)
        {
            batclawFlippedPawn = victim;
            batclawOrigMeshRot = vMesh.Rotation;
            batclawOrigMeshTrans = vMesh.Translation;
            try
            {
                victim.Move(Vector3.UnitZ * 32f);
                victim.SetPhysics(Actor.EPhysics.PHYS_Falling);
                Vector3 launchSide = new(-fwd.Y, fwd.X, 0f);
                victim.Velocity = fwd * launch.PushPower + launchSide * launch.SideThrow + Vector3.UnitZ * launch.LiftPower;
            }
            catch (Exception) { }
        }
        else
        {
            batclawFlippedPawn = null;
        }
        batclawSlowMoStartedAt = now;

        if (player.WorldInfo is { IsValid: true } wi)
        {
            slowMoWorld = wi;
            wi.TimeDilation = launch.SlowMo;
        }
        long floatMs = Math.Max(300L, (long)launch.FloatMs);
        batclawPhase = BatclawPhase.SlowMoSlam;
        batclawPhaseEnds = now + floatMs;
        focus = victim;
        currentStep = new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head);
        promptShownAt = now;
        comboEnds = now + floatMs;
        Debug.Log($"AKVR Batclaw launch entered slow-motion slam window; legacyMeshFlip={wantsCustomFlip}");
    }

    private void UpdateUpsideDownFloat(RPawnVillain victim, long now)
    {
        try
        {
            var launch = batclawLaunchProfile ?? EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch);
            float t = Math.Clamp((now - batclawSlowMoStartedAt) / MathF.Max(30f, launch.FlipMs), 0f, 1f);
            float ease = 1f - (1f - t) * (1f - t);
            if (victim.Mesh is { IsValid: true } vMesh && batclawFlippedPawn?.Ptr == victim.Ptr)
            {
                var r = batclawOrigMeshRot;
                r.Roll += launch.FlipRoll * ease;
                r.Pitch += launch.FlipPitch * ease;
                vMesh.SetRotation(r);
                // Keep upside-down torso suspended right at chest/head height in front of Batman!
                vMesh.SetTranslation(batclawOrigMeshTrans + Vector3.UnitZ * (launch.LiftHeight * ease));
            }
            // Gentle slow-mo buoyancy so the enemy stays floating suspended in mid-air until slammed down!
            if (!ImportedPosePreview.OwnsReactionPose(victim) &&
                victim.Physics == Actor.EPhysics.PHYS_Falling && victim.Velocity.Z < 15f)
                victim.Velocity = new Vector3(victim.Velocity.X * 0.85f, victim.Velocity.Y * 0.85f, 22f);
        }
        catch (Exception) { }
    }

    // Tuner airborne effect for regular hits (e.g. an Uppercut given a flip or slow-mo in akvr_enemy_reactions.json):
    // lifts/rotates the victim mesh, optionally slows world time, then restores everything after FloatMs.
    private void StartAirTumble(RPawnVillain victim, ReactionProfile profile, long now, bool applyMeshEffect)
    {
        if (batclawPhase != BatclawPhase.None) return; // the Batclaw launch owns mesh flip + slow-mo
        EndAirTumble();
        if (!applyMeshEffect && profile.SlowMo >= 0.999f) return;
        tumblePawn = victim;
        tumbleProfile = profile;
        tumbleStartedAt = now;
        tumbleEndsAt = now + Math.Max((long)profile.FlipMs, (long)profile.FloatMs) + 60;
        tumbleOwnsMesh = applyMeshEffect && victim.Mesh is { IsValid: true };
        if (tumbleOwnsMesh && victim.Mesh is { IsValid: true } mesh)
        {
            tumbleOrigRot = mesh.Rotation;
            tumbleOrigTrans = mesh.Translation;
        }
        if (profile.SlowMo < 0.999f && victim.WorldInfo is { IsValid: true } wi)
        {
            try { wi.TimeDilation = profile.SlowMo; tumbleWorld = wi; } catch (Exception) { }
        }
    }

    private void UpdateAirTumble(long now)
    {
        if (tumbleProfile is not { } p) return;
        if (now >= tumbleEndsAt || tumblePawn is not { IsValid: true, Mesh: { IsValid: true } mesh })
        {
            EndAirTumble();
            return;
        }
        if (!tumbleOwnsMesh) return;
        try
        {
            float t = Math.Clamp((now - tumbleStartedAt) / MathF.Max(30f, p.FlipMs), 0f, 1f);
            float ease = 1f - (1f - t) * (1f - t);
            var r = tumbleOrigRot;
            r.Roll += p.FlipRoll * ease;
            r.Pitch += p.FlipPitch * ease;
            mesh.SetRotation(r);
            mesh.SetTranslation(tumbleOrigTrans + Vector3.UnitZ * (p.LiftHeight * ease));
            if (p.FloatMs > 0f && tumblePawn.Physics == Actor.EPhysics.PHYS_Falling && tumblePawn.Velocity.Z < 15f)
                tumblePawn.Velocity = new Vector3(tumblePawn.Velocity.X * 0.85f, tumblePawn.Velocity.Y * 0.85f, 22f);
        }
        catch (Exception) { }
    }

    private void EndAirTumble()
    {
        if (tumbleOwnsMesh && tumblePawn is { IsValid: true, Mesh: { IsValid: true } mesh })
        {
            try
            {
                mesh.SetRotation(tumbleOrigRot);
                mesh.SetTranslation(tumbleOrigTrans);
            }
            catch (Exception) { }
        }
        if (tumbleWorld is { IsValid: true } wi && batclawPhase != BatclawPhase.SlowMoSlam)
        {
            try { wi.TimeDilation = 1.0f; } catch (Exception) { }
        }
        tumblePawn = null;
        tumbleOwnsMesh = false;
        tumbleProfile = null;
        tumbleWorld = null;
        tumbleStartedAt = tumbleEndsAt = 0;
    }

    // Non-freezing AI attack deferral during Batclaw Pull -> Launch -> Slow-Mo Slam:
    // Other enemies keep circling, breathing, and moving naturally, but do NOT start attacks or interrupt the slam!
    private static void DeferOtherEnemyAttacks(RBMCombatManager manager, RPawnPlayerBm player, RPawnVillain victim)
    {
        try
        {
            manager.DelayNextAttack(1.8f);
            var list = manager.UniqueCombatantList;
            for (int i = 0; i < list.Count; ++i)
            {
                var enemy = list[i].Pawn;
                if (enemy is not { IsValid: true } || enemy.Ptr == victim.Ptr) continue;
                if (enemy.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk && atk.Target == player)
                {
                    try { atk.ExitMove(); } catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

    // VR Menu testing toggle ("Combat testing: prevent enemies from attacking"):
    // Keeps all enemies moving, circling, and reacting to your strikes naturally while blocking all enemy attacks!
    private static void SuppressAllEnemyAttacks(RBMCombatManager manager, RPawnPlayerBm player)
    {
        try
        {
            manager.DelayNextAttack(2.5f);
            var list = manager.UniqueCombatantList;
            for (int i = 0; i < list.Count; ++i)
            {
                var enemy = list[i].Pawn;
                if (enemy is not { IsValid: true }) continue;
                if (enemy.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk && atk.Target == player)
                {
                    try { atk.ExitMove(); } catch (Exception) { }
                }
                else if (enemy.CombatMove is RCombatMove_VillainSimultaneousAttack { IsValid: true } group)
                {
                    try { group.ExitMove(); } catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

    private void ExecuteBatclawSlowMoSlam(RPlayerControllerCombat pc, RPawnPlayerBm player, RPawnVillain victim,
        int handSide, float slamSpeed, Vector3 gazeForward, Vector3 handWorldPos, long now)
    {
        // Restore 1.0x time immediately on impact!
        ClearBatclaw(restoreTime: true);
        batclawCooldownUntil = now + 900;

        Vector3 fwd = new(gazeForward.X, gazeForward.Y, 0f);
        fwd = fwd.LengthSquared() > 0.001f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        Vector3 slamDir = Vector3.Normalize(fwd * 0.45f - Vector3.UnitZ * 0.89f);

        // Restore walking physics & hit eligibility just before ApplyHit so DamagedBy ALWAYS accepts the Slow-Mo Slam finisher!
        try
        {
            victim.bCanBeHitInCombat = true;
            if (victim.Physics == Actor.EPhysics.PHYS_Falling)
                victim.SetPhysics(Actor.EPhysics.PHYS_Walking);
        }
        catch (Exception) { }

        // Massive Batclaw Slam finisher (RDmgType_BatClawSlamSuper) -> slams the floating enemy straight down into the pavement!
        var slam = EnemyReactionConfig.Get(ReactionGesture.BatclawSlowMoSlam);
        bool slamHead = slam.TargetBone != "Chest";
        ApplyHit(pc, player, victim, handSide, slam, counter: false, critical: true, isSwing: false, isHead: slamHead,
            slam.Damage, allowKo: slam.AllowKo && !slam.KeepStanding, directionalThrow: true, applyLaunch: true, slamDir,
            ComputeContactPoint(victim, handWorldPos, hasHandWorld: true, isHead: slamHead), now, out _);
        PulseHaptic(3u, 1.0f, 0.65f, 70f);

        focus = null;
        currentStep = default;
        comboStep = 0;
        inBeatdown = false;
        Debug.Log($"AKVR Batclaw SLOW-MO SLAM FINISHER landed speed={slamSpeed:F2}m/s!");
    }

    // Non-lethal Batclaw hook / pull reaction (always keeps the enemy alive for the follow-up launch).
    private static void ApplyBatclawDamage(RPawnPlayerBm player, RPawnVillain enemy, ReactionProfile profile,
        Vector3 hitHeading, Vector3? pullDir = null)
    {
        try
        {
            if (enemy.Health <= 2) enemy.Health = 3;
            var hit = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
            hit.Attacker = player;
            hit.DamageType = ResolveDamageType(profile.Reaction) ?? RDmgType_SuperStun.StaticClass();
            hit.DamageAmount = MathF.Min(profile.Damage, MathF.Max(1f, enemy.Health - 2f));
            hit.bCanBeBlocked = false;
            hit.bIgnoreBatmanAttackMove = true;
            hit.HitReactionHeading = hitHeading;
            EnemyAnimPlayer.Arm(enemy, profile, 0, faceTarget: player);
            enemy.DamagedBy(hit);
            EnemyAnimPlayer.Commit(enemy);
            // Pull velocity travels along pullDir (toward Batman), NOT hitHeading (which faces away from Batman)!
            Vector3 moveDir = pullDir ?? hitHeading;
            if (!profile.KeepStanding && (profile.PushPower != 0f || profile.SideThrow != 0f || profile.LiftPower != 0f))
            {
                Vector3 side = new(-moveDir.Y, moveDir.X, 0f);
                enemy.Velocity = moveDir * profile.PushPower + side * profile.SideThrow + Vector3.UnitZ * profile.LiftPower;
            }
        }
        catch (Exception) { }
    }

    private bool ValidBatclawTarget(RPawnVillain? enemy) =>
        batclawPhase == BatclawPhase.SlowMoSlam
            ? (enemy is { IsValid: true, bDeleteMe: false, Health: > 0 })
            : (enemy is { IsValid: true, bDeleteMe: false, Health: > 0, bHostile: true,
                   bIsValidCombatant: true, bCanBeHitInCombat: true, Physics: Actor.EPhysics.PHYS_Walking } &&
               !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable());

    private void ClearBatclaw(bool restoreTime)
    {
        CounterIndicators.SetBatclawVisual(false, false, default, default);
        if (batclawFlippedPawn is { IsValid: true, Mesh: { IsValid: true } fMesh })
        {
            try
            {
                fMesh.SetRotation(batclawOrigMeshRot);
                fMesh.SetTranslation(batclawOrigMeshTrans);
            }
            catch (Exception) { }
        }
        batclawFlippedPawn = null;
        batclawLaunchProfile = null;
        if (restoreTime && slowMoWorld is { IsValid: true } wi)
        {
            try { wi.TimeDilation = 1.0f; } catch (Exception) { }
        }
        slowMoWorld = null;
        if (batclawGun is { IsValid: true } gun)
        {
            try
            {
                HideNativeBatclawRope(gun);
                gun.TurnOffProjectiles();
                gun.AttachToBelt();
            }
            catch (Exception) { }
            GadgetPoseOverride.HolsterRelease("batclaw cleared");
        }
        batclawGun = null;
        batclawTarget = null;
        batclawPhase = BatclawPhase.None;
        batclawPhaseEnds = 0;
    }

    private bool UpdateNativeBatclawRope(RHarpoonGun gun, RPawnPlayerBm player, RPawnVillain victim,
        Vector3 muzzleWorld, Vector3 victimChest)
    {
        try
        {
            var ropes = gun.HarpoonRope;
            if (ropes.Count <= 0) return false;
            // Hide any secondary multi-prong ropes (1, 2) so only ONE clean taut native cable connects muzzle -> enemy chest!
            for (int i = 1; i < ropes.Count; ++i)
            {
                if (ropes[i] is { IsValid: true } extra)
                {
                    try { extra.DetachRopeEnd1(); } catch (Exception) { }
                    try { extra.DetachRopeEnd2(); } catch (Exception) { }
                    extra.SetHidden(true);
                }
            }
            var rope = ropes[0];
            if (rope is not { IsValid: true }) return false;
            rope.SetHidden(false);

            // Pin the 3-prong claw projectile right onto the enemy's chest & mark bFixed=true to stop flight curve!
            try
            {
                var projs = gun.Projectile;
                if (projs.Count > 0 && projs[0] is { IsValid: true } proj0)
                {
                    proj0.bFixed = true;
                    proj0.WiggleSize = 0f;
                    proj0.WiggleOffset = 0f;
                    proj0.WigglePeriod = 0f;
                    proj0.FireSpeed = 0f;
                    proj0.SetLocation(victimChest);
                    proj0.Velocity = default;
                }
                for (int i = 1; i < projs.Count; ++i)
                {
                    if (projs[i] is { IsValid: true } extraProj) extraProj.Hide(true);
                }
            }
            catch (Exception) { }

            // Rebuild the rope spline straight once after FireHarpoonProjectile so zero leftover lateral curve remains!
            float span = MathF.Max(Vector3.Distance(muzzleWorld, victimChest), 20f);
            rope.SetNoCollisions();
            rope.bEnableRopeSpooling = false;
            rope.SpoolEffectStength = 0f;
            rope.RopeSphereWeight = 0f;
            rope.AutoRopeLengthSlackRatio = 0f;
            rope.AutoRopeLengthMinLength = 10f;
            rope.AutoRopeLengthMaxLength = span;
            rope.RopeLength = span;
            rope.RopeSectionLength = span;
            rope.AttachRopeEnd1WorldSpace(player, muzzleWorld, default, player.Mesh, 0f);
            rope.AttachRopeEnd2WorldSpace(victim, victimChest, default, victim.Mesh, 0f);
            if (!batclawRopeStraightened || !rope.GetIsRopeInitialised())
            {
                try { rope.FinaliseRope(); } catch (Exception) { }
                rope.InitialiseRope();
                batclawRopeStraightened = true;
            }
            rope.SetGradualRopeLengthChange(span, (RRopeComponentBase.ERopeLengthChangeType)0, 0.01f);
            rope.UpdateRope();
            return true;
        }
        catch (Exception) { return false; }
    }

    private static void FaceActorToward(RPawnVillain villain, Vector3 dir2D)
    {
        try
        {
            float yawRad = MathF.Atan2(dir2D.Y, dir2D.X);
            float yawDeg = yawRad * (180f / MathF.PI);
            villain.SetYawRadians(yawRad);
            var desired = villain.DesiredRotation;
            desired.Yaw = yawDeg;
            desired.Pitch = 0f;
            desired.Roll = 0f;
            villain.DesiredRotation = desired;
        }
        catch (Exception) { }
    }

    private void StowBatclawGunOnly()
    {
        if (batclawGun is { IsValid: true } gun)
        {
            try
            {
                HideNativeBatclawRope(gun);
                gun.TurnOffProjectiles();
                gun.AttachToBelt();
            }
            catch (Exception) { }
            GadgetPoseOverride.HolsterRelease("batclaw stowed");
        }
        batclawGun = null;
    }

    private static void HideNativeBatclawRope(RHarpoonGun gun)
    {
        try
        {
            var ropes = gun.HarpoonRope;
            for (int i = 0; i < ropes.Count; ++i)
            {
                var rope = ropes[i];
                if (rope is not { IsValid: true }) continue;
                try { rope.DetachRopeEnd1(); } catch (Exception) { }
                try { rope.DetachRopeEnd2(); } catch (Exception) { }
                rope.SetHidden(true);
            }
        }
        catch (Exception) { }
    }

    private bool ReadRightButtonA()
    {
        if (_readButtons == null) return false;
        float lh = 0f, rh = 0f;
        int mask = _readButtons(&lh, &rh);
        return mask >= 0 && (mask & 4) != 0;
    }

    private static RHarpoonGun? FindHarpoonGun(RPawnPlayerBm player)
    {
        try
        {
            if (player.InvManager is not { IsValid: true } invMgr) return null;
            var cur = invMgr.InventoryChain;
            for (int guard = 0; guard < 64 && cur is { IsValid: true }; ++guard)
            {
                if (cur is RHarpoonGun gun) return gun;
                cur = cur._Inventory;
            }
        }
        catch (Exception) { }
        return null;
    }

    private static RPawnVillain? FindBatclawTarget(RPawnPlayerBm player, RBMCombatManager manager,
        Vector3 eye, Vector3 gazeForward)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? best = null;
        float bestScore = float.PositiveInfinity;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy)) continue;
            float distSq = HorizontalDistSq(player.Location, enemy!.Location);
            if (distSq < 140f * 140f || distSq > BatclawMaxRange * BatclawMaxRange) continue;
            Vector3 chest = enemy.Location + Vector3.UnitZ * 20f;
            float score = FreeflowContact.ScoreGazeTarget(eye, gazeForward, chest, BatclawMaxRange, MaxLockOnAngleDeg);
            if (score >= bestScore) continue;
            if (!player.FastTrace(chest, eye)) continue;
            bestScore = score;
            best = enemy;
        }
        return best;
    }
}
