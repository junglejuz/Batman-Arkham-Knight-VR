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
    private const float FollowUpLeapRange = 480f;    // Shadow runs ComboPunchTo on every combo step: follow-ups close up to 4.8 m
    private const float LeapSpeedUuPerMs = 7.2f;     // ~72 m/s snappy Arkham Shadow leap-in (~0.10s)
    private const long LeapMaxDurationMs = 280;
    private const long ComboWindowMs = 2400;         // CheckTimeout 1.5s-2.4s
    private const long HitFlashMs = 380;
    private const float EvadeDistance = 210f;        // 2.1m directional evade dash
    private const float EvadeSpeedUuPerMs = 1.6f;
    private const long EvadeCooldownMs = 420;
    private const float HitSlideDistance = 32f;      // Short first-person knockback, bounded by world collision.
    private const float HitSlideMaxSpeedUuPerMs = 0.56f;
    private const float BatclawMaxRange = 1100f;     // 11m Batclaw hook acquisition range
    private const float BatclawPullSpeedUuPerMs = 3.2f;
    private const float BatclawSlowMoScale = 0.20f;  // Deep Arkham Shadow almost-frozen slow-mo hang in Followup_010_PunchTo
    private const long BatclawSlowMoDelayMs = 180;   // Play f04-f09 punch follow-through at crisp 1.0x before slow-mo engages at f10 hang
    private const long BatclawSlowMoRampMs = 90;     // Smooth 90ms ease from 1.0x into deep slow-mo right as Followup_010_PunchTo enters f10-f48 hang
    private const float BatclawLungeStandoff = 84f;  // 0.84m close arm's-reach standoff matching Arkham Shadow's 0.80m Punch-To framing
    private const long BatclawLungeDurationMs = 220; // Smooth, readable 220ms approach (never feels like an instant snap)
    private const float BatclawLungeMinSpeedUuPerMs = 3.2f;
    private const float BatclawMuzzleInsetUu = 6f;   // Tuck native cable 6cm into Batclaw barrel tip so fast hand motion shows zero gap
    private const long BatclawSlamCueDelayMs = 180;  // ~180ms post-launch flash before Hammer-Down fist cue pops in
    private const long BatclawDefaultFloatMs = 1450; // Generous slow-mo hang window matching Arkham Shadow

    private enum LeapResult { Moving, Arrived, Blocked }
    private enum BatclawPhase { None, Hooked, Pulling, MidAirPunch, Lunging, SlowMoSlam }

    private readonly CombatHandMotion[] hands = new CombatHandMotion[2];
    private readonly long[] sampled = new long[2];
    // Combo indicator tracking per hand: previous fist world position, last time the fist path looked close to the
    // indicator (location tolerance) or physically slid through it, and the closest look this prompt (diagnostics).
    private readonly Vector3[] indicatorPrevHand = new Vector3[2];
    private readonly bool[] indicatorHasPrev = new bool[2];
    private readonly long[] indicatorNearAt = new long[2];
    private readonly long[] indicatorPassAt = new long[2];
    private readonly float[] indicatorBestErr = { float.MaxValue, float.MaxValue };
    private long indicatorPromptShownAt;
    private const int IndicatorHistLen = 32;          // ~0.45 s of fist samples per hand at 72 Hz
    private const long IndicatorSlashWindowMs = 350;  // how far back a swipe's slash line may start
    private readonly Vector3[] indicatorHist = new Vector3[2 * IndicatorHistLen];
    private readonly long[] indicatorHistAt = new long[2 * IndicatorHistLen];
    private readonly int[] indicatorHistHead = new int[2];
    private const long IndicatorNearWindowMs = 300;  // a full swing must have passed near the indicator this recently
    private const long IndicatorPassWindowMs = 120;  // slide-through stays valid this long after crossing
    private readonly EnemyGrabHandler grabHandler = new();
    private bool grabMovementLocked;
    private readonly DualTakedownGrab dualGrab = new();
    private bool dualGrabMovementLocked;
    private bool dualTakedownCameraActive;
    private bool groundTakedownMovementLocked;

    // Target lock-on & combo state
    private RPawnVillain? gazeTarget;
    private RPawnVillain? focus;
    private ComboPromptStep currentStep;
    private int comboStep;
    private readonly Dictionary<(nint Enemy, ReactionPhase Phase), (string Clip, uint Count)> reactionHistory = new();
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

    // Committed swings wait for the fist's contact moment before the hit lands (Arkham Shadow LandCurrentMove).
    private struct PendingStrike
    {
        public RPawnVillain? Target;
        public float Speed;
        public ComboPromptStep Step;
        public bool IsOpener;
        public Vector3 SwingDir;
        public Vector3 HandWorld;
        public long QueuedAt;
    }
    private readonly PendingStrike[] pendingStrikes = new PendingStrike[2];
    private long lastStrikeAt;
    private readonly ImpactFeedback impact = new();
    private float impactPeakSpeed;
    private bool impactNoSlomo;
    private int combatTuningGeneration = -1;

    // Evade / Redirect, OpenXR Haptics, VR button A, and native VR camera yaw snap bridges
    private delegate* unmanaged<float*, float*, uint*, int> _readEvade;
    private delegate* unmanaged<nint, int> _railExitActive;
    private delegate* unmanaged<float*, float*, int> _readRightStick;
    private delegate* unmanaged<float*, float*, int> _readButtons;
    private delegate* unmanaged<int> _readNoEnemyAttacks;
    private delegate* unmanaged<int> _readForceGesture;
    private delegate* unmanaged<int, void> _blockGrapple;
    private delegate* unmanaged<int, void> _lockMovement;
    private delegate* unmanaged<nint, int, void> _publishGrabCamera;
    private delegate* unmanaged<int, void> _setTakedownDefer;
    private delegate* unmanaged<int> _readDualTakedownThirdPerson;
    private delegate* unmanaged<uint, float, float, float, void> _haptic;
    private delegate* unmanaged<float, void> _turnYaw;
    private static delegate* unmanaged<nint,void> _publishGestureView;
    private delegate* unmanaged<nint,void> _publishRedirectLanding;
    private static delegate* unmanaged<nint,nint,float,float,float,void> _kickApproachEye;
    private delegate* unmanaged<nint,float,void> _redirectHeading;
    private delegate* unmanaged<float*,int> _readFpBaseYaw;
    private static MotionCombat? activeInstance;
    private static nint gestureMotionPawn;
    private static nint stickDodgeEvadePawn;
    private static long stickDodgeEvadeUntilTicks;
    private static bool stickDodgeEvadeNotified;
    private long gestureRecoveryUntil;
    private uint prevStickClicks;
    private bool evadeInputReady, evadePressed;
    private Vector2 evadeStick;
    private long stickDodgeAt;
    private long stickDodgeStartTicks;
    private float stickDodgeRequested, stickDodgeMoved;
    private ReactionGesture stickDodgeGesture;
    private bool stickDodgePoseStarted;
    private const string DashAudioFolder = "akvr_dash_audio";
    private const int MaxDashAudioVoices = 2;
    private static int dashAudioVoices, dashAudioSerial;
    private bool stickDodgeMovementLocked;
    private bool prevButtonA;
    private Vector3 evadeDir;
    private float evadeRemaining;
    private long evadeCooldownUntil;

    private bool vaultActive;
    private RPawnVillain? vaultTarget;
    private RPawnPlayer? vaultPlayer;
    private WorldInfo? vaultSlowMoWorld;
    private Vector3 vaultStartPos, vaultRampPos, vaultLandPos, vaultLandingGoal, vaultDir;
    private float vaultFloorZ, vaultViewStart, vaultViewDelta, vaultBodyDelta, vaultTargetHeading;
    private long vaultStartedAt, vaultContactAt, vaultNextFloorCheck, vaultAirBlockedAt;
    private bool vaultEnemyFacingOwned, vaultEnemyPreviousLock, vaultEnemyPreviousDesired;
    private Rotator vaultEnemyPreviousRotation;
    private bool vaultPromptShown, vaultStumbledEnemy, vaultPlayedJumpOff, vaultStruckMidAir, vaultAllowsAerial;
    private bool soloDodgeMode;
    private long vaultStrikeLandStartAt;
    private Vector3 vaultStrikeStartPos, vaultStrikeDestPos, vaultStrikeLaunchDir, vaultStrikeHandWorld;
    private RPawnVillain? vaultStrikeTarget;
    private int vaultStrikeHand;
    private bool vaultStrikeImpactApplied;
    private bool vaultPlayedAirAnim;
    private int vaultPostLandLogFrames;
    private bool rightStickVaultArmed = true;
    private long redirectRequestedUntil, redirectRayAt;
    private RPawnVillain? redirectRayTarget;
    private AnimSequence? cachedBmRedirectAnim, cachedBmLandAnim;
    private AkEvent? cachedVaultCapeSfx, cachedVaultGearSfx, cachedLandCapeSfx, cachedLandGearSfx;
    private bool vaultAssetsLookedUp;

    // Arkham Shadow 1-to-1 Batclaw Pull -> Mid-Air Launch Punch -> Slow-Motion Upside-Down Float -> Hammer-Down Slam
    private BatclawPhase batclawPhase;
    private RPawnVillain? batclawTarget;
    private RPawnVillain? batclawFlippedPawn;
    private RPawnVillain? batclawFrozenPawn;
    private bool batclawSavedMovable = true;
    private bool batclawSavedBlockActors = true;
    private Rotator batclawOrigMeshRot;
    private Vector3 batclawOrigMeshTrans;
    private RHarpoonGun? batclawGun;
    private WorldInfo? slowMoWorld;
    private long batclawPhaseEnds;
    private long batclawSlowMoStartedAt;
    private ReactionProfile? batclawLaunchProfile;
    private long batclawCooldownUntil;
    private float batclawPullStartDist;
    private int batclawPullBlockedTicks;
    private int batclawLungeHand;
    private float batclawLungeSpeedUuPerMs;
    private Vector3 batclawHookOrigin;
    private Vector3 batclawHangOrigin;
    private float batclawHangYawRad;
    private bool batclawRopeStraightened;
    private readonly float[] batclawMaxX = new float[2];

    private Vector3 lastGazeEye;
    private float lastGazeYawDeg;
    private Vector3 lastGazeForward = Vector3.UnitX;
    private bool hasLastGaze;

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
    private RPawnPlayer? hiddenMeshPawn;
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
        activeInstance = this;
        if (!Enabled) return;
        nint module = GetModuleHandleW("dinput8Hooked.dll");
        if (module == 0) module = GetModuleHandleW("dinput8.dll");
        if (module != 0)
        {
            _readEvade = (delegate* unmanaged<float*, float*, uint*, int>)GetProcAddress(module, "akvr_combat_evade_read");
            _railExitActive = (delegate* unmanaged<nint, int>)GetProcAddress(module, "akvr_fp_rail_exit_active");
            _readRightStick = (delegate* unmanaged<float*, float*, int>)GetProcAddress(module, "akvr_combat_right_stick_read");
            _readButtons = (delegate* unmanaged<float*, float*, int>)GetProcAddress(module, "akvr_batmobile_handle_buttons");
            _readNoEnemyAttacks = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_combat_no_enemy_attacks");
            _readForceGesture = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_combat_force_gesture");
            _blockGrapple = (delegate* unmanaged<int, void>)GetProcAddress(module, "akvr_combat_block_grapple");
            _lockMovement = (delegate* unmanaged<int, void>)GetProcAddress(module, "akvr_ladder_movement_observe");
            _publishGrabCamera = (delegate* unmanaged<nint, int, void>)GetProcAddress(module, "akvr_fp_grab_camera_v2");
            _setTakedownDefer = (delegate* unmanaged<int, void>)GetProcAddress(module, "akvr_fp_takedown_defer");
            _readDualTakedownThirdPerson = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_dual_takedown_third_person_enabled");
            _haptic = (delegate* unmanaged<uint, float, float, float, void>)GetProcAddress(module, "akvr_combat_haptic");
            _turnYaw = (delegate* unmanaged<float, void>)GetProcAddress(module, "akvr_combat_turn_yaw_deg");
            _publishGestureView = (delegate* unmanaged<nint,void>)GetProcAddress(module,"akvr_combat_gesture_view_v1");
            _publishRedirectLanding = (delegate* unmanaged<nint,void>)GetProcAddress(module,"akvr_redirect_landing_v1");
            _kickApproachEye = (delegate* unmanaged<nint,nint,float,float,float,void>)GetProcAddress(module,"akvr_kick_approach_eye_v1");
            _redirectHeading = (delegate* unmanaged<nint,float,void>)GetProcAddress(module,"akvr_redirect_heading_v1");
            _readFpBaseYaw = (delegate* unmanaged<float*,int>)GetProcAddress(module,"akvr_fp_view_base_yaw");
        }
    }

    internal static bool OwnsGestureView(RPawnPlayer player) => gestureMotionPawn == player.Ptr;

    internal static bool IsStickDodgeActive(nint pawnPtr) =>
        pawnPtr != 0 && pawnPtr == stickDodgeEvadePawn &&
        System.Diagnostics.Stopwatch.GetTimestamp() < stickDodgeEvadeUntilTicks;

    // Suppress UE3's native double-tap-A floor roll while VR motion combat is active (Shadow has no forward floor roll).
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.SpawnEvade))]
    private static void RedirectBaseSpawnEvade(RPlayerController self, bool bCanQueue)
    {
        if (activeInstance is { owner: not 0 } inst && self.Pawn?.Ptr == inst.owner) return;
        self.SpawnEvade(bCanQueue);
    }

    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.SpawnEvade))]
    private static void RedirectCombatSpawnEvade(RPlayerControllerCombat self, bool bCanQueue)
    {
        if (activeInstance is { owner: not 0 } inst && self.Pawn?.Ptr == inst.owner) return;
        self.SpawnEvade(bCanQueue);
    }

    // Native evade parity: while stick-dodging, enemies lose magnetic tracking (just like RCombatMove_BatmanEvade.CanBeTracked).
    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.CanBeTracked))]
    private static bool RedirectPlayerCanBeTracked(RPawnPlayer self)
    {
        if (IsStickDodgeActive(self.Ptr)) return false;
        return self.CanBeTracked();
    }

    // Native evade parity: enemy combat strikes miss Batman during the stick-dodge i-frame window and register a native evade.
    [Redirect(typeof(RPawnPlayerCombat), nameof(RPawnPlayerCombat.DamagedBy))]
    private static RPawnCombat.DamageResult RedirectPlayerDamagedBy(RPawnPlayerCombat self, RPawnCombat.FDamageInfo DmgInfo)
    {
        if (IsStickDodgeActive(self.Ptr) && DmgInfo.Attacker is RPawnVillain)
        {
            if (!stickDodgeEvadeNotified)
            {
                stickDodgeEvadeNotified = true;
                try { self.CombatManager?.SuccessfulEvade(self); } catch (Exception) { }
            }
            return RPawnCombat.DamageResult.DMG_None;
        }
        return self.DamagedBy(DmgInfo);
    }

    internal static void PublishKickApproachEye(nint pawn, nint mesh, Vector3 offset)
    {
        if (_kickApproachEye != null) _kickApproachEye(pawn, mesh, offset.X, offset.Y, offset.Z);
    }

    internal static void PublishGestureView(nint pawn)
    {
        if (pawn == 0 && ManualLadder.HasDirectHold)
            return;
        if (_publishGestureView != null) _publishGestureView(pawn);
    }

    internal static void GlideKickFeedback() => activeInstance?.PulseHaptic(3, .60f, .08f, 90f);

    private void PulseHaptic(uint handMask, float amplitude, float durationSec, float freqHz)
    {
        if (_haptic != null) _haptic(handMask, amplitude, durationSec, freqHz);
    }

    public override void OnEnterMenu() => Reset();
    public override void OnUnload()
    {
        Reset();
        if (activeInstance == this) activeInstance = null;
    }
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
        soloDodgeMode = false;
        stickDodgeAt = 0;
        stickDodgeStartTicks = 0;
        stickDodgeEvadePawn = 0;
        stickDodgeEvadeUntilTicks = 0;
        stickDodgeEvadeNotified = false;
        if (stickDodgeMovementLocked && !grabMovementLocked && _lockMovement != null) _lockMovement(0);
        stickDodgeMovementLocked = false;
        gestureRecoveryUntil = 0;
        gestureMotionPawn = 0;
        PublishGestureView(0);
        if (_publishRedirectLanding != null) _publishRedirectLanding(0);
        redirectRequestedUntil = redirectRayAt = 0;
        redirectRayTarget = null;
        if (!BatmanGestureAnimation.PlayingKick) BatmanGestureAnimation.Stop();
        grabHandler.Reset();
        dualGrab.Reset();
        GroundTakedownController.ResetAll();
        if ((grabMovementLocked || dualGrabMovementLocked || groundTakedownMovementLocked) && _lockMovement != null) _lockMovement(0);
        grabMovementLocked = false;
        dualGrabMovementLocked = false;
        dualTakedownCameraActive = false;
        groundTakedownMovementLocked = false;
        if (_publishGrabCamera != null) _publishGrabCamera(0, 0);
        if (_setTakedownDefer != null) _setTakedownDefer(0);
        if (_blockGrapple != null) _blockGrapple(0);
        EndAerialVault(restoreTime: true);
        vaultAssetsLookedUp = false;
        cachedBmRedirectAnim = cachedBmLandAnim = null;
        cachedVaultCapeSfx = cachedVaultGearSfx = cachedLandCapeSfx = cachedLandGearSfx = null;
        ClearBatclaw(restoreTime: true);
        EndAirTumble();
        EnemyAnimPlayer.Reset();
        reactionHistory.Clear();
        lastManager = null;
        RestoreHiddenMesh();
        owner = 0;
        Array.Clear(hands);
        Array.Clear(sampled);
        Array.Clear(pendingStrikes);
        lastStrikeAt = 0;
        impact.Cancel(restoreTime: true);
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
        evadeInputReady = evadePressed = false;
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
        CombatTuning.Poll(Environment.TickCount64);
        if (CombatTuning.Generation != combatTuningGeneration)
        {
            combatTuningGeneration = CombatTuning.Generation;
            if (CombatTuning.LastMessage is { } tuningMessage)
                Debug.Log($"AKVR combat tuning: {tuningMessage}");
        }
        if (EnemyReactionConfig.Generation != reactionConfigGeneration)
        {
            reactionConfigGeneration = EnemyReactionConfig.Generation;
            if (EnemyReactionConfig.LastMessage is { } reactionMessage)
                Debug.Log($"AKVR enemy reactions: {reactionMessage}");
        }
        try
        {
            if (Game.GetPlayerController(0) is not RPlayerControllerCombat pc || !pc.IsValid ||
                pc.bCinematicMode || pc.IsPaused() || pc.Pawn is not RPawnPlayer player || !player.IsValid ||
                player.Health <= 0 ||
                (player.Physics != Actor.EPhysics.PHYS_Walking &&
                    !(vaultActive && player.Physics is Actor.EPhysics.PHYS_Flying or Actor.EPhysics.PHYS_Falling) &&
                    EnemyGrabHandler.FindActiveUnarmedGrab(player, player.CombatManager) == null &&
                    !EnemyGrabHandler.IsChargePinActive(player, player.CombatManager) &&
                    !DualTakedownGrab.IsNativeDualTakedownMove(player.CombatMove) &&
                    !DualTakedownGrab.IsNativeDualTakedownMove(player.RemovingCombatMove)))
            { Report("waiting for on-foot Batman"); Reset(); return; }

            bool inNativeDualTakedownEarly = DualTakedownGrab.IsNativeDualTakedownMove(player.CombatMove) ||
                DualTakedownGrab.IsNativeDualTakedownMove(player.RemovingCombatMove);
            if (HeadsetGaze.TryReadView(out var eye, out float gazeYawDeg, out var gazeForward))
            {
                lastGazeEye = eye;
                lastGazeYawDeg = gazeYawDeg;
                lastGazeForward = gazeForward;
                hasLastGaze = true;
            }
            else if (DualTakedownGrab.IsActive || GroundTakedownController.IsActive || inNativeDualTakedownEarly)
            {
                // Opening F8 / VR menu suppresses gaze_camera_eligible() (!akvr_gamepad_menu()).
                // Preserve the active shoulder hold or dual takedown instead of calling Reset().
                if (hasLastGaze)
                {
                    eye = lastGazeEye;
                    gazeYawDeg = lastGazeYawDeg;
                    gazeForward = lastGazeForward;
                }
                else
                {
                    eye = player.Location + Vector3.UnitZ * 64f;
                    gazeYawDeg = player.Rotation.Yaw;
                    float yawRad = gazeYawDeg * (MathF.PI / 180f);
                    gazeForward = new Vector3(MathF.Cos(yawRad), MathF.Sin(yawRad), 0f);
                }
            }
            else
            { Report("waiting for headset pose"); Reset(); return; }

            long now = Environment.TickCount64;
            long dt = lastTickMs > 0 ? Math.Clamp(now - lastTickMs, 1, 50) : 16;
            lastTickMs = now;

            if (owner != player.Ptr) { Reset(); owner = player.Ptr; }
            if (gestureRecoveryUntil != 0 && now >= gestureRecoveryUntil)
            {
                gestureRecoveryUntil = 0;
                gestureMotionPawn = 0;
                if (!BatmanGestureAnimation.OwnsPose(player)) PublishGestureView(0);
            }
            SampleEvadeInput();
            if (OwnsGestureView(player)) PublishGestureView(player.Ptr);

            // Native Dual Play / Batmobile Assist Takedown smooth first-person camera perspective:
            // Uses the same head-following grab camera (akvr_fp_grab_camera_v2 mode=1) as enemy-grab breakout
            // and yields player yaw/body rotation to the paired animation while suppressing VR gestures.
            // Checked before IsInCombat() so finishing the last enemy keeps the smooth camera until the move ends.
            bool inNativeDualTakedown = DualTakedownGrab.IsNativeDualTakedownMove(player.CombatMove) ||
                DualTakedownGrab.IsNativeDualTakedownMove(player.RemovingCombatMove);
            if (inNativeDualTakedown)
            {
                soloDodgeMode = false;
                if (DualTakedownGrab.IsActive) dualGrab.Reset();
                if (dualGrabMovementLocked)
                {
                    if (_lockMovement != null && !grabMovementLocked && !stickDodgeMovementLocked) _lockMovement(0);
                    dualGrabMovementLocked = false;
                }
                bool useThirdPerson = _readDualTakedownThirdPerson != null && _readDualTakedownThirdPerson() != 0;
                if (useThirdPerson)
                {
                    if (_publishGrabCamera != null && !EnemyGrabHandler.IsPlayerGrabbed) _publishGrabCamera(0, 0);
                    if (_setTakedownDefer != null) { _setTakedownDefer(1); dualTakedownCameraActive = true; }
                }
                else
                {
                    if (_setTakedownDefer != null) _setTakedownDefer(0);
                    if (_publishGrabCamera != null) { _publishGrabCamera(player.Ptr, 1); dualTakedownCameraActive = true; }
                }
                if (_blockGrapple != null) _blockGrapple(1);
                EnemyAnimPlayer.Tick(now);
                ClearPendingStrikes();
                ClearBatclaw(restoreTime: true);
                EndAerialVault(restoreTime: true);
                focus = null;
                gazeTarget = null;
                leapTarget = null;
                currentStep = default;
                comboStep = 0;
                inBeatdown = false;
                evadeRemaining = 0f;
                FinishStickDodge(player, "interrupted by dual takedown");
                hitSlideRemaining = 0f;
                hitSlideLockUntil = 0;
                lastPlayerHealth = player.Health;
                IsMidCombo = false;
                CounterIndicators.ClearCombatCues();
                CounterIndicators.SetDualTakedownCue(false, false, null, 0f, 0f);
                return;
            }
            if (dualTakedownCameraActive)
            {
                if (_publishGrabCamera != null && !EnemyGrabHandler.IsPlayerGrabbed) _publishGrabCamera(0, 0);
                if (_setTakedownDefer != null) _setTakedownDefer(0);
                if (_blockGrapple != null) _blockGrapple(0);
                dualTakedownCameraActive = false;
            }

            var manager = player.CombatManager;
            if (manager is not { IsValid:true } || (!vaultActive && !DualTakedownGrab.IsActive && !GroundTakedownController.IsActive && !pc.IsInCombat() && !manager.IsOtherCombatantInCombatRange(player)))
            {
                if (!soloDodgeMode)
                {
                    Reset();
                    owner = player.Ptr;
                    soloDodgeMode = true;
                }
                if (player.CurrentSpecialMove is null && player.CombatMove is null)
                {
                    if (stickDodgeAt != 0) AdvanceStickDodge(player,now);
                    else if (evadeRemaining > 0f) StepDash(player,evadeDir,ref evadeRemaining,dt * EvadeSpeedUuPerMs);
                    else TryStartEvade(pc,player,null,gazeForward,now);
                }
                EnemyAnimPlayer.Tick(now);
                return;
            }
            soloDodgeMode = false;

            // VR Menu testing toggle: prevent all enemies from attacking (they still walk, circle, and react naturally!)
            if (_readNoEnemyAttacks != null && _readNoEnemyAttacks() != 0)
                SuppressAllEnemyAttacks(manager, player);
            lastManager = manager;
            UpdateAirTumble(now);
            EnemyAnimPlayer.Tick(now);
            impact.Tick(now, PulseHaptic);

            // Enemy grab special treatment (RCombatMove_VillainUnarmedGrab / Charge pin):
            // Suppress all VR gesture attacks, evade/dodge, and left-stick movement; let ArmIkProbe
            // follow native animation; detect synchronized both-arms side-arc shakes to break free.
            bool grabDetected = EnemyGrabHandler.FindActiveUnarmedGrab(player, manager) != null ||
                EnemyGrabHandler.IsChargePinActive(player, manager);
            if (grabDetected)
            {
                Span<bool> grabHandValid = stackalloc bool[2];
                Span<Vector3> grabHandLocal = stackalloc Vector3[2];
                for (uint side = 0; side < 2; ++side)
                {
                    if (BatarangHandThrow.TryReadCombatHand(side, player, out var hand, out _, out _, out _, out _))
                    {
                        grabHandValid[(int)side] = true;
                        grabHandLocal[(int)side] = WorldOffsetToHmdLocal(hand, gazeForward);
                    }
                }
                double grabSeconds = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
                if (grabHandler.Update(pc, player, manager, grabHandValid, grabHandLocal, now, grabSeconds, PulseHaptic))
                {
                    if (_lockMovement != null) { _lockMovement(1); grabMovementLocked = true; }
                    if (_publishGrabCamera != null) _publishGrabCamera(player.Ptr, EnemyGrabHandler.IsFloorAmbush ? 2 : 1);
                    if (_blockGrapple != null) _blockGrapple(1);
                    ClearPendingStrikes();
                    ClearBatclaw(restoreTime: true);
                    EndAerialVault(restoreTime: true);
                    focus = null;
                    gazeTarget = null;
                    leapTarget = null;
                    currentStep = default;
                    comboStep = 0;
                    inBeatdown = false;
                    evadeRemaining = 0f;
                    FinishStickDodge(player, "interrupted by grab");
                    hitSlideRemaining = 0f;
                    hitSlideLockUntil = 0;
                    lastPlayerHealth = player.Health;
                    IsMidCombo = false;
                    CounterIndicators.ClearCombatCues();
                    CounterIndicators.SetGrabBreakCue(EnemyGrabHandler.NeedsBreakFree,
                        EnemyGrabHandler.LastBreakFreeDirection, EnemyGrabHandler.LastBreakFreeImpulseAt);
                    return;
                }
            }
            if (EnemyGrabHandler.IsPlayerGrabbed)
            {
                grabHandler.Reset();
                CounterIndicators.SetGrabBreakCue(false, 0, 0);
            }
            if (grabMovementLocked)
            {
                if (_lockMovement != null && !dualGrabMovementLocked) _lockMovement(0);
                if (_publishGrabCamera != null) _publishGrabCamera(0, 0);
                grabMovementLocked = false;
            }

            // Dual / Batmobile Takedown front shoulder grab active state (Transferring or Holding):
            // Suppress movement (unless left stick held to break), suppress normal gestures/dodges,
            // keep enemy immobilized, attach hands to shoulders, and trigger native takedown on upward lift.
            if (DualTakedownGrab.IsActive)
            {
                Span<bool> dualHandValid = stackalloc bool[2];
                Span<Vector3> dualHandLocal = stackalloc Vector3[2];
                for (uint side = 0; side < 2; ++side)
                {
                    if (BatarangHandThrow.TryReadCombatHand(side, player, out var hand, out _, out _, out _, out _))
                    {
                        dualHandValid[(int)side] = true;
                        dualHandLocal[(int)side] = WorldOffsetToHmdLocal(hand, gazeForward);
                    }
                }
                double dualSeconds = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
                bool keepHolding = dualGrab.UpdateActive(pc, player, manager, gazeForward, gazeYawDeg, evadeStick,
                    dualHandValid, dualHandLocal, dt, now, dualSeconds, MoveSafeChunks,
                    (target, minDeg) => FaceTargetYaw(pc, player, target, gazeYawDeg, minDeg), PulseHaptic);
                if (keepHolding)
                {
                    if (_lockMovement != null) { _lockMovement(1); dualGrabMovementLocked = true; }
                    if (_blockGrapple != null) _blockGrapple(1);
                    ClearPendingStrikes();
                    ClearBatclaw(restoreTime: true);
                    EndAerialVault(restoreTime: true);
                    focus = null;
                    gazeTarget = null;
                    leapTarget = null;
                    currentStep = default;
                    comboStep = 0;
                    inBeatdown = false;
                    evadeRemaining = 0f;
                    FinishStickDodge(player, "interrupted by dual grab");
                    hitSlideRemaining = 0f;
                    hitSlideLockUntil = 0;
                    lastPlayerHealth = player.Health;
                    IsMidCombo = false;
                    CounterIndicators.ClearCombatCues();
                    CounterIndicators.SetDualTakedownCue(
                        ready: false,
                        holding: DualTakedownGrab.IsHoldingEnemy,
                        target: DualTakedownGrab.HeldEnemy,
                        liftProgress: DualTakedownGrab.LiftProgress,
                        stickBreakProgress: DualTakedownGrab.StickBreakProgress);
                    return;
                }
            }
            if (dualGrabMovementLocked)
            {
                if (_lockMovement != null && !grabMovementLocked && !stickDodgeMovementLocked && !groundTakedownMovementLocked) _lockMovement(0);
                if (_blockGrapple != null && !groundTakedownMovementLocked) _blockGrapple(0);
                dualGrabMovementLocked = false;
                CounterIndicators.SetDualTakedownCue(false, false, null, 0f, 0f);
            }

            // Arkham Shadow Combat Ground Takedown active state (Approaching -> MultiPunch 5..1 -> DualHammer -> KoFinish -> RisingOut):
            // Suppress locomotion/grapple and standing prompts while preserving direct HMD tracking and tracked wrists.
            if (GroundTakedownController.IsActive)
            {
                Span<bool> gtHandValid = stackalloc bool[2];
                Span<bool> gtHandFist = stackalloc bool[2];
                Span<Vector3> gtHandLocal = stackalloc Vector3[2];
                Span<Vector3> gtHandWorld = stackalloc Vector3[2];
                double gtSeconds = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
                for (uint side = 0; side < 2; ++side)
                {
                    if (BatarangHandThrow.TryReadCombatHand(side, player, out var hand, out var worldPos, out var grip,
                        out var index, out var generation))
                    {
                        gtHandValid[(int)side] = true;
                        gtHandLocal[(int)side] = WorldOffsetToHmdLocal(hand, gazeForward);
                        gtHandWorld[(int)side] = worldPos;
                        hands[side].Sample(now, generation, gtHandLocal[(int)side], grip, index,
                            false, false, true, seconds: gtSeconds);
                        gtHandFist[(int)side] = hands[side].FistHeld || grip >= CombatTuning.Current.FistGrip;
                    }
                    else
                    {
                        hands[side] = default;
                    }
                }
                bool keepGrounded = GroundTakedownController.Instance.UpdateActive(
                    pc, player, manager, eye, gazeForward, gazeYawDeg,
                    gtHandValid, gtHandFist, gtHandLocal, gtHandWorld,
                    dt, now, gtSeconds, MoveSafeChunks,
                    (target, minDeg) => FaceTargetYaw(pc, player, target, gazeYawDeg, minDeg), PulseHaptic);
                if (keepGrounded)
                {
                    if (_lockMovement != null) { _lockMovement(1); groundTakedownMovementLocked = true; }
                    if (_blockGrapple != null) _blockGrapple(1);
                    ClearPendingStrikes();
                    ClearBatclaw(restoreTime: true);
                    EndAerialVault(restoreTime: true);
                    focus = null;
                    gazeTarget = null;
                    leapTarget = null;
                    currentStep = default;
                    comboStep = 0;
                    inBeatdown = false;
                    evadeRemaining = 0f;
                    FinishStickDodge(player, "interrupted by ground takedown");
                    hitSlideRemaining = 0f;
                    hitSlideLockUntil = 0;
                    lastPlayerHealth = player.Health;
                    IsMidCombo = true;
                    CounterIndicators.ClearStandingPrompts();
                    return;
                }
            }
            if (groundTakedownMovementLocked)
            {
                if (_lockMovement != null && !grabMovementLocked && !dualGrabMovementLocked && !stickDodgeMovementLocked) _lockMovement(0);
                if (_blockGrapple != null && !dualGrabMovementLocked) _blockGrapple(0);
                groundTakedownMovementLocked = false;
            }

            // Preserve headset heading when intercepting Knight's third-person hit move.
            HandlePlayerHitReaction(player, manager, gazeYawDeg, gazeForward, now);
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
                if (!OwnsGestureView(player))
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
            }
            var pcRotNow = pc.Rotation;
            if (!OwnsGestureView(player) && MathF.Abs(pcRotNow.Roll) > 0.5f)
            {
                pcRotNow.Roll = 0f;
                pc.SetRotation(pcRotNow);
            }
            if (isNativeVault && !vaultActive)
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
                // A live prompt on a still-valid enemy ran out: say why the swing was not accepted.
                if (currentStep.Prompt != StrikePrompt.None && ValidTarget(focus))
                {
                    Debug.Log($"AKVR combo expired prompt={currentStep.Prompt} reason={(focusTooFar ? "tooFar" : "timeout")} " +
                        $"counterBlocked={CounterIndicators.Eligible(focus!, player)} " +
                        $"L[{hands[0].ArrowDiagnostics(now)} locErr={IndicatorErrCm(0)}cm] " +
                        $"R[{hands[1].ArrowDiagnostics(now)} locErr={IndicatorErrCm(1)}cm]");
                }
                hands[0].ResetArrowDiagnostics();
                hands[1].ResetArrowDiagnostics();
                indicatorBestErr[0] = indicatorBestErr[1] = float.MaxValue;
                focus = null;
                currentStep = default;
                comboStep = 0;
                inBeatdown = false;
            }

            // 1. Update gaze raycast lock-on target (shows Arkham Shadow Punch-To Reticle — including on Cape-Stunned enemies!).
            gazeTarget = FindGazeTarget(player, manager, eye, gazeForward);
            SampleRedirectInput(now);

            bool anyCounterWindow = HasAnyCounterThreat(manager, player);

            // 2. Process active knockback hit-slide or directional Evade / Redirect dash (skip while mid-air vault owns motion).
            if (!vaultActive && hitSlideRemaining > 0f)
            {
                StepHitSlide(player, hitSlideDir, ref hitSlideRemaining, hitSlideTotal, dt);
            }
            else if (!vaultActive && stickDodgeAt != 0)
            {
                AdvanceStickDodge(player,now);
            }
            else if (!vaultActive && evadeRemaining > 0f)
            {
                StepDash(player, evadeDir, ref evadeRemaining, dt * EvadeSpeedUuPerMs);
            }
            else if (!vaultActive)
            {
                if (!TryStartRightStickAerialVault(player, now))
                    TryStartEvade(pc, player, manager, gazeForward, now);
            }

            // 3. Process the assisted approach for an opener or a target switch.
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
                        var wanted = leapTarget;
                        leapTarget = null;
                        leapApproachOnly = false;
                        Vector3 leapDir = wanted.Location - player.Location;
                        bool heightBlocked = MathF.Abs(leapDir.Z) > 160f;
                        leapDir.Z = 0f;
                        // Arkham freeflow: when the path is blocked by another thug, the strike lands on whoever is in the way.
                        var blocker = heightBlocked ? null : FindLeapBlocker(manager, player, wanted, leapDir);
                        Debug.Log($"AKVR Freeflow leap blocked dist={leapDir.Length():F0}uu reason={(heightBlocked ? "height" : blocker != null ? "enemy" : "collision")} " +
                            (blocker != null ? $"-> blocker strike target={blocker.Ptr}" : "(strike cancelled)"));
                        if (blocker != null)
                        {
                            FaceTargetYaw(pc, player, blocker, gazeYawDeg, minDeltaDeg: 14f);
                            ExecuteRhythmStrike(pc, player, blocker, leapHand, leapPeakSpeed, leapStep, isOpener: leapIsOpener,
                                leapSwingDir, leapHandWorld, leapHasHandWorld, now);
                        }
                        else
                        {
                            PulseHaptic(1u << leapHand, 0.35f, 0.06f, 60f); // feel the whiff instead of nothing
                        }
                    }
                }
            }

            // 4. Sample BOTH tracked VR hands in HMD-LOCAL coordinates (+X=forward, +Y=right, +Z=up)!
            // Rotating with the right stick or walking with the left stick produces 0.000 m/s fake velocity in HMD-local space!
            bool acted = stickDodgeAt != 0;
            int trackedHands = 0;
            bool expectSwing = CombatHandMotion.IsDirectionalPrompt(currentStep.Prompt);
            bool rapidFlurry = currentStep.Prompt == StrikePrompt.Flurry;

            Span<bool> handValid = stackalloc bool[2];
            Span<Vector3> handLocal = stackalloc Vector3[2];
            Span<Vector3> handWorld = stackalloc Vector3[2];
            Span<float> handGrip = stackalloc float[2];
            Span<float> handTrigger = stackalloc float[2];
            Span<CombatStroke> handStroke = stackalloc CombatStroke[2];
            double sampleSeconds = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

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
                handTrigger[(int)side] = index;
                handStroke[(int)side] = hands[side].Sample(now, generation, handLocal[(int)side], grip, index, expectSwing, anyCounterWindow && ShadowEnemyAi.SampleMovement(now), rapidFlurry,
                    seconds: sampleSeconds);
            }

            if (vaultActive)
                acted = UpdateAerialVault(pc, player, manager, handValid, handLocal, handWorld, handStroke, now, dt);

            // PASS 0 (CONTACT): land swings committed on earlier frames once the fist decelerates.
            for (int side = 0; side < 2 && !acted; ++side)
            {
                ref var pending = ref pendingStrikes[side];
                if (pending.Target == null) continue;
                if (!ValidTarget(pending.Target)) { pending = default; hands[side].CancelContact(); continue; }
                bool contact = !handValid[side] || hands[side].TryReachContact(now) ||
                    now - pending.QueuedAt >= (long)(CombatTuning.Current.ContactMaxDelaySeconds * 1000f) + 60;
                if (!contact) continue;
                var p = pending;
                pending = default;
                hands[side].CancelContact();
                Vector3 contactWorld = handValid[side] ? handWorld[side] : p.HandWorld;
                Debug.Log($"AKVR strike contact hand={(side == 0 ? "L" : "R")} after={now - p.QueuedAt}ms speed={p.Speed:F2} prompt={p.Step.Prompt}");
                StartLeapOrInstantStrike(pc, player, p.Target!, side, p.Speed, p.Step, p.IsOpener,
                    p.SwingDir, contactWorld, hasHandWorld: true, now, playWoosh: false);
                // Not `acted`: a counter cue arriving on the same frame must still be answerable.
            }
            bool strikePending = pendingStrikes[0].Target != null || pendingStrikes[1].Target != null;

            // PASS 1 (PARRY, off-screen AND on-screen): like Arkham Shadow, an open counter window takes priority
            // over combo punches, so a swing toward an attacker counters instead of being spent on the combo prompt.
            if (anyCounterWindow && (now >= counterCooldownUntil || ShadowEnemyAi.PairActive))
            {
                for (int side = 0; side < 2 && (!acted || ShadowEnemyAi.PairActive); ++side)
                {
                    if (!handValid[side]) continue;
                    // `offscreenOnly: false` means ON-SCREEN only, so check off-screen attackers first, then on-screen.
                    var counterTarget = FindShadowCounterTarget(manager, player, eye, gazeForward,
                            handLocal[side], hands[side].CounterAccumulatedTravel, side, offscreenOnly: true)
                        ?? FindShadowCounterTarget(manager, player, eye, gazeForward,
                            handLocal[side], hands[side].CounterAccumulatedTravel, side, offscreenOnly: false);
                    if (counterTarget != null)
                    {
                        if (ExecuteShadowCounter(pc, player, counterTarget, eye, gazeYawDeg, side, now))
                        {
                            acted = true;
                            ClearBatclaw(restoreTime: true);
                            hands[side].ResetCounterAccumulation();
                            if (!ShadowEnemyAi.PairActive) hands[1 - side].ResetCounterAccumulation();
                            ClearPendingStrikes();
                            leapTarget = null;
                            counterCooldownUntil = now + 260;
                        }
                    }
                }
            }

            // PASS 1.5 (ARKHAM SHADOW 1-TO-1 BATCLAW PULL -> MID-AIR LAUNCH PUNCH -> SLOW-MO HAMMER-DOWN SLAM):
            // Activates on Right-Hand Button A ONLY when in combat looking at an enemy AND NOT looking at a rooftop grapple ledge
            // (so rooftop grapple-launch to glide keeps working with zero conflict!).
            if (!acted && leapTarget == null)
            {
                acted = UpdateBatclawSlam(pc, player, manager, eye, gazeYawDeg, gazeForward,
                    handValid, handLocal, handWorld, handStroke, dt, now);
            }

            // PASS 1.7 (DUAL / BATMOBILE TAKEDOWN FRONT SHOULDER GRAB):
            // Active ONLY when Dual Play or Batmobile Takedown is ready AND neither trigger nor grip is held.
            // Uses Arkham Shadow's predator two-hand open reach (Pull_Hand indicator) to transfer in front of
            // the headset-targeted enemy and attach both hands to their shoulders.
            bool suppressDualSearch = acted || leapTarget != null || vaultActive ||
                batclawPhase != BatclawPhase.None || anyCounterWindow || BatarangHandThrow.OwnsCombatReticle;
            if (dualGrab.UpdateSearching(pc, player, manager, gazeTarget, eye, gazeForward,
                handValid, handLocal, handWorld, handGrip, handTrigger, suppressDualSearch, now, sampleSeconds, PulseHaptic,
                () => PlayTravelDashAudio(player)))
            {
                acted = true;
                if (_lockMovement != null) { _lockMovement(1); dualGrabMovementLocked = true; }
                ClearPendingStrikes();
                ClearBatclaw(restoreTime: true);
                focus = null;
                currentStep = default;
                comboStep = 0;
                inBeatdown = false;
            }

            // PASS 1.8 (ARKHAM SHADOW COMBAT GROUND TAKEDOWN):
            // Track floored knockdown windows every combat tick and allow an aiming entry punch onto a floor-eligible enemy
            // without weakening ValidTarget() for standing punches. Pass 1 already handled active parries/counters (acted),
            // so do not let background enemy windups, charged Dual/Batmobile meter, or an off-axis standing focus block entry.
            Span<bool> groundHandFist = stackalloc bool[2];
            groundHandFist[0] = handValid[0] && (hands[0].FistHeld || handGrip[0] >= CombatTuning.Current.FistGrip);
            groundHandFist[1] = handValid[1] && (hands[1].FistHeld || handGrip[1] >= CombatTuning.Current.FistGrip);
            bool suppressGroundSearch = acted || leapTarget != null || vaultActive ||
                batclawPhase != BatclawPhase.None || BatarangHandThrow.OwnsCombatReticle ||
                DualTakedownGrab.IsActive;
            RPawnVillain? activeStandingFocus = (ValidTarget(focus) && currentStep.Prompt != StrikePrompt.None) ? focus : null;
            bool groundStarted = GroundTakedownController.Instance.UpdateSearching(pc, player, manager,
                gazeTarget, activeStandingFocus, eye, gazeForward,
                handValid, groundHandFist, handLocal, suppressGroundSearch, now, sampleSeconds, PulseHaptic);
            if (!groundStarted && !suppressGroundSearch &&
                GroundTakedownController.FloorReticleTarget is { IsValid: true } floorTarget)
            {
                for (int side = 0; side < 2 && !groundStarted; ++side)
                {
                    if (handStroke[side] == CombatStroke.Strike)
                    {
                        groundStarted = GroundTakedownController.Instance.TryStartFromExternalPunch(
                            player, floorTarget, side, MathF.Max(hands[side].PeakSpeed, 1.5f), now, PulseHaptic);
                    }
                }
            }
            if (groundStarted)
            {
                acted = true;
                if (_lockMovement != null) { _lockMovement(1); groundTakedownMovementLocked = true; }
                if (_blockGrapple != null) _blockGrapple(1);
                ClearPendingStrikes();
                ClearBatclaw(restoreTime: true);
                focus = null;
                currentStep = default;
                comboStep = 0;
                inBeatdown = false;
                IsMidCombo = true;
            }

            // PASS 2 (INTENTIONAL COMBO HIT ON FOCUSED ENEMY):
            // 75ms inter-hand debounce during countdowns prevents next-frame off-hand sway double-triggers (2 & 1 firing at once),
            // while still allowing >13 punches/sec with zero per-hand time cooldown!
            // Arkham Shadow IsGoodPunch minimum move time: 0.31 s per combo step (0.08 s in a beatdown / countdown).
            var rhythm = CombatTuning.Current;
            TrackIndicatorPaths(handValid, handWorld, eye, now, rhythm);
            long promptGraceMs = (long)(((rapidFlurry || inBeatdown) ? rhythm.BeatdownMinMoveSeconds : rhythm.MinMoveSeconds) * 1000f);
            if (!acted && !strikePending && leapTarget == null && now >= counterCooldownUntil &&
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
                            bool arrowLocOk = IndicatorLocationOk((int)side, now, rhythm);
                            bool arrowPass = IndicatorPassedThrough((int)side, now);
                            if (hands[side].TryMatchDirectionalArrow(now, currentStep.Prompt, Vector3.UnitX,
                                out var arrowTravel, out float arrowSpeed, arrowLocOk, arrowPass))
                            {
                                Vector3 worldTravel = HmdLocalToWorld(arrowTravel, gazeForward);
                                Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                                Debug.Log($"AKVR arrow punch hand={handLabel} prompt={currentStep.Prompt} speed={arrowSpeed:F2} slideThrough={arrowPass} locErr={IndicatorErrCm((int)side)}cm");
                                hands[side].PendingRejection = null;
                                QueueStrike(pc, player, focus, (int)side, arrowSpeed, currentStep, isOpener: false,
                                    swingDir, handWorld[(int)side], hasHandWorld: true, now);
                                acted = true;
                            }
                            else if (hands[side].PendingRejection is { } rejected && now - hands[side].PendingRejectionAt >= 250)
                            {
                                Debug.Log($"AKVR arrow rejected hand={handLabel} prompt={currentStep.Prompt} {rejected} locErr={IndicatorErrCm((int)side)}cm");
                                hands[side].PendingRejection = null;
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
                                QueueStrike(pc, player, focus, (int)side, beatSpeed, currentStep, isOpener: false,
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
                        // The circle's location matters (generous tolerance); sliding the fist through it also lands.
                        bool circleLocOk = IndicatorLocationOk((int)side, now, rhythm);
                        bool circlePass = IndicatorPassedThrough((int)side, now);

                        // Direct physical forward punch toward the circle, or a forward slide through it.
                        if (zoneHandAllowed && handStroke[(int)side] != CombatStroke.Strike &&
                            hands[side].TryMatchDirectCircleHit(now, Vector3.UnitX, out var directTravel, out float directSpeed,
                                circleLocOk, circlePass))
                        {
                            Vector3 worldTravel = HmdLocalToWorld(directTravel, gazeForward);
                            Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                            Debug.Log($"AKVR direct circle hit hand={handLabel} speed={directSpeed:F2} direct={directFistHit} slideThrough={circlePass} locErr={IndicatorErrCm((int)side)}cm prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
                            QueueStrike(pc, player, focus, (int)side, directSpeed, currentStep, isOpener: false,
                                swingDir, handWorld[(int)side], hasHandWorld: true, now);
                            acted = true;
                            continue;
                        }

                        if (handStroke[(int)side] != CombatStroke.Strike) continue;
                        // Hit circles are visual guides (just like Arkham Shadow) — never reject a clean forward punch
                        // because the fist is at chest height instead of eye height or because the circle feels slightly far!
                        bool dirMatched = CombatHandMotion.MatchesPromptTravel(currentStep.Prompt, hands[side].StrokeTravel, Vector3.UnitX, side);
                        if ((zoneHandAllowed || directFistHit) && dirMatched && (circleLocOk || circlePass))
                        {
                            PunchDirection dir = CombatHandMotion.ClassifyPunch(hands[side].StrokeTravel, Vector3.UnitX, side);
                            float speed = hands[side].PeakSpeed;
                            Vector3 worldTravel = HmdLocalToWorld(hands[side].StrokeTravel, gazeForward);
                            Vector3 swingDir = ComputeSwingDirection(currentStep.Prompt, worldTravel, gazeForward, player, focus);
                            Debug.Log($"AKVR punch hand={handLabel} dir={dir} speed={speed:F2} direct={directFistHit} matched prompt={currentStep.Prompt} flurry={currentStep.FlurryRemaining}");
                            QueueStrike(pc, player, focus, (int)side, speed, currentStep, isOpener: false,
                                swingDir, handWorld[(int)side], hasHandWorld: true, now);
                            acted = true;
                        }
                    }
                }
            }

            // PASS 3 (ON-SCREEN PARRY — closed fist OR open hand):
            // Fires when you reach/block toward an on-screen attacker instead of hitting a focused combo prompt!
            if (!acted && anyCounterWindow && (now >= counterCooldownUntil || ShadowEnemyAi.PairActive))
            {
                for (int side = 0; side < 2 && !acted; ++side)
                {
                    if (!handValid[side]) continue;
                    var counterTarget = FindShadowCounterTarget(manager, player, eye, gazeForward,
                        handLocal[side], hands[side].CounterAccumulatedTravel, side, offscreenOnly: false);
                    if (counterTarget != null)
                    {
                        if (ExecuteShadowCounter(pc, player, counterTarget, eye, gazeYawDeg, side, now))
                        {
                            acted = true;
                            ClearBatclaw(restoreTime: true);
                            hands[side].ResetCounterAccumulation();
                            if (!ShadowEnemyAi.PairActive) hands[1 - side].ResetCounterAccumulation();
                            ClearPendingStrikes();
                            leapTarget = null;
                            counterCooldownUntil = now + 260;
                        }
                    }
                }
            }

            // PASS 4 (OPENER / TARGET-SWITCH STRIKES):
            if (!acted && !strikePending && leapTarget == null && now >= counterCooldownUntil &&
                now - lastStrikeAt >= (long)(CombatTuning.Current.MinMoveSeconds * 1000f))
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
                        QueueStrike(pc, player, gazeTarget, (int)side, speed,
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
                        QueueStrike(pc, player, openerTarget!, (int)side, speed, stepToRun, isOpener: true,
                            swingDir, handWorld[(int)side], hasHandWorld: true, now);
                        acted = true;
                    }
                }
            }

            IsMidCombo = leapTarget != null || strikePending || (ValidTarget(focus) && currentStep.Prompt != StrikePrompt.None);

            // 5. Publish all Arkham Shadow stereo combat cues.
            RPawnVillain? cueReticle = vaultActive
                ? (vaultPromptShown && !vaultStruckMidAir && ValidTarget(vaultTarget) ? vaultTarget : null)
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
            CounterIndicators.SetDualTakedownCue(
                ready: DualTakedownGrab.IndicatorTarget != null,
                holding: false,
                target: DualTakedownGrab.IndicatorTarget,
                liftProgress: 0f,
                stickBreakProgress: 0f);

            Report($"rhythm active hands={trackedHands}/2 combo={comboStep} prompt={currentStep.Prompt} pat={comboPattern}");
        }
        catch (Exception error)
        {
            Reset();
            fault = true;
            Debug.Log($"AKVR motion combat suspended until next game entry: {error.Message}");
        }
    }

    // A recognised swing. Openers toward distant enemies start the Punch-To immediately so the arrival and the
    // fist extension coincide; everything else waits for the fist's contact moment (PASS 0) before the hit lands.
    private void QueueStrike(RPlayerControllerCombat pc, RPawnPlayer player,
        RPawnVillain target, int handSide, float peakSpeed, ComboPromptStep step, bool isOpener,
        Vector3 swingDir, Vector3 handWorldPos, bool hasHandWorld, long now)
    {
        Vector3 delta = target.Location - player.Location;
        delta.Z = 0;
        if (!isOpener && delta.LengthSquared() > FollowUpLeapRange * FollowUpLeapRange)
        {
            hands[handSide].CancelContact();
            Debug.Log($"AKVR Freeflow follow-up out of reach: target={target.Ptr} dist={delta.Length():F0}uu");
            return;
        }
        if (delta.LengthSquared() > MeleeInstantRange * MeleeInstantRange)
        {
            // Out of arm's reach: start the Punch-To now so the arrival meets the fist extension.
            hands[handSide].CancelContact();
            StartLeapOrInstantStrike(pc, player, target, handSide, peakSpeed, step, isOpener, swingDir, handWorldPos, hasHandWorld, now);
            return;
        }
        if (player.StrikeWoosh is { IsValid: true } woosh)
            player.StartAudioEvent(woosh);
        pendingStrikes[handSide] = new PendingStrike
        {
            Target = target,
            Speed = peakSpeed,
            Step = step,
            IsOpener = isOpener,
            SwingDir = swingDir,
            HandWorld = handWorldPos,
            QueuedAt = now,
        };
    }

    private void ClearPendingStrikes()
    {
        Array.Clear(pendingStrikes);
        hands[0].CancelContact();
        hands[1].CancelContact();
    }

    private void StartLeapOrInstantStrike(RPlayerControllerCombat pc, RPawnPlayer player,
        RPawnVillain target, int handSide, float peakSpeed, ComboPromptStep step, bool isOpener,
        Vector3 swingDir, Vector3 handWorldPos, bool hasHandWorld, long now, bool playWoosh = true)
    {
        Vector3 delta = target.Location - player.Location;
        delta.Z = 0;
        float distanceSquared = delta.LengthSquared();
        if (!isOpener && distanceSquared > FollowUpLeapRange * FollowUpLeapRange)
        {
            Debug.Log($"AKVR Freeflow follow-up out of reach: target={target.Ptr} dist={MathF.Sqrt(distanceSquared):F0}uu");
            return;
        }
        if (playWoosh && player.StrikeWoosh is { IsValid: true } woosh)
            player.StartAudioEvent(woosh);
        hitSlideRemaining = 0f;
        if (distanceSquared <= MeleeInstantRange * MeleeInstantRange)
        {
            ExecuteRhythmStrike(pc, player, target, handSide, peakSpeed, step, isOpener, swingDir, handWorldPos, hasHandWorld, now);
            return;
        }
        // PunchTo_Far haptic (100ms, 0.75 amplitude from feedback.md) for leaps > 2m
        if (distanceSquared > 200f * 200f)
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
        Vector3 gazeForward, RPawnPlayer player, RPawnVillain target)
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
    private static bool MoveSafeChunks(RPawnPlayer player, Vector3 dir, float totalDist, out float movedTotal)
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

    private static LeapResult StepLeapToTarget(RPawnPlayer player, RPawnVillain target, long dtMs)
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

        // Stalled on a thug or prop in the path: steer around it (+-30, then +-60 degrees) like Shadow's
        // ComboPunchTo, keeping only a detour that actually closes distance to the target.
        if (!movedCleanly && moved < 4f)
        {
            ReadOnlySpan<float> detourDeg = stackalloc float[] { 30f, -30f, 60f, -60f };
            for (int i = 0; i < detourDeg.Length; ++i)
            {
                float rad = detourDeg[i] * (MathF.PI / 180f);
                float c = MathF.Cos(rad), s = MathF.Sin(rad);
                Vector3 side = new(dir.X * c - dir.Y * s, dir.X * s + dir.Y * c, 0f);
                Vector3 before = player.Location;
                float distBefore = HorizontalDistSq(before, target.Location);
                bool clean = MoveSafeChunks(player, side, step, out float sideMoved);
                if (sideMoved >= 4f && HorizontalDistSq(player.Location, target.Location) < distBefore)
                {
                    movedCleanly = clean;
                    moved = sideMoved;
                    break;
                }
                // Undo a detour that went nowhere useful so the next try starts from the same spot.
                if (sideMoved > 0f) player.Move(before - player.Location);
            }
        }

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

    private void ExecuteRhythmStrike(RPlayerControllerCombat pc, RPawnPlayer player,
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
        bool critical = !isOpener && (peakSpeed >= CombatHandMotion.CriticalSpeedThreshold || isHammer || isFlurryFinisher);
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

        lastStrikeAt = now;
        impactPeakSpeed = peakSpeed;
        // Shadow flags multi-hit flurry steps NoSlomo; only the finisher gets the time dip.
        impactNoSlomo = isFlurry && !isFlurryFinisher;

        if (!ApplyHit(pc, player, target, handSide, profile, counter: false, critical, isSwing, isHead,
            damage, allowKo, isDirectionalThrow, applyLaunch: true, swingDir, impactPos, now, out bool isKo,
            isDirectionalThrow ? ReactionPhase.Finisher : isOpener ? ReactionPhase.Opener : ReactionPhase.FollowUp))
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

    private void SampleRedirectInput(long now)
    {
        if (ValidTarget(gazeTarget))
        {
            redirectRayTarget = gazeTarget;
            redirectRayAt = now;
        }
        if (_readRightStick == null) return;
        float rx = 0f, ry = 0f;
        if (_readRightStick(&rx, &ry) == 0) return;
        if (ry < 0.35f) rightStickVaultArmed = true;
        if (!rightStickVaultArmed || ry < 0.60f || ry < MathF.Abs(rx) * 1.05f) return;
        rightStickVaultArmed = false;
        redirectRequestedUntil = now + 350;
        Debug.Log($"AKVR redirect intent: tick={now} x={rx:F2} y={ry:F2} ray={gazeTarget?.Ptr}");
    }

    private bool TryStartRightStickAerialVault(RPawnPlayer player, long now)
    {
        if (redirectRequestedUntil == 0) return false;
        if (now > redirectRequestedUntil)
        {
            Debug.Log($"AKVR redirect intent expired: tick={now} cooldown={now < evadeCooldownUntil} rayAgeMs={now - redirectRayAt}");
            redirectRequestedUntil = 0;
            return false;
        }
        if (now < evadeCooldownUntil) return false;
        var target = ValidTarget(gazeTarget) ? gazeTarget : now - redirectRayAt <= 140 ? redirectRayTarget : null;
        if (!ValidTarget(target) || HorizontalDistSq(player.Location, target!.Location) > MaxLeapRange * MaxLeapRange)
            return false;
        redirectRequestedUntil = 0;
        return StartAerialVault(player, target, now);
    }

    private void SampleEvadeInput()
    {
        evadePressed = false;
        if (_readEvade == null) return;
        float stickRight = 0f, stickForward = 0f;
        uint clicks = 0;
        if (_readEvade(&stickRight, &stickForward, &clicks) == 0)
        {
            evadeInputReady = false;
            return;
        }
        // Only Left Stick click (bit 0) triggers evade/redirect; Right Stick click (bit 1) is crouch.
        uint leftClick = clicks & 1u;
        evadePressed = evadeInputReady && (leftClick & ~prevStickClicks) != 0;
        evadeInputReady = true;
        prevStickClicks = leftClick;
        evadeStick = new(stickRight, stickForward);
    }

    private void TryStartEvade(RPlayerControllerCombat pc, RPawnPlayer player, RBMCombatManager? manager,
        Vector3 gazeForward, long now)
    {
        if (!evadePressed || now < evadeCooldownUntil || vaultActive) return;
        Vector2 stick = evadeStick;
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

        // Forward + left-stick click: keep enemy rollover/redirect in combat, never forward-dash in empty space (1-to-1 Shadow).
        bool forwardDodge = stick.Y > MathF.Abs(stick.X);
        if (forwardDodge)
        {
            if (manager is null) return;
            RPawnVillain? redirectTarget = FindEvadeRedirectTarget(player, manager, world2D, neutralStick);
            if (redirectTarget == null) return;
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
            }
            return;
        }

        evadeDir = new Vector3(world2D.X, world2D.Y, 0f);
        leapTarget = null;
        // Align Batman's body forward along VR gaze so backing up or strafing before L3 click never plays the dodge rotated/backward.
        AlignRedirectBody(player, MathF.Atan2(fwd.Y, fwd.X));
        stickDodgeGesture = -stick.Y >= MathF.Abs(stick.X) ? ReactionGesture.DodgeBack :
            stick.X < 0f ? ReactionGesture.DodgeLeft : ReactionGesture.DodgeRight;
        stickDodgeAt = now;
        stickDodgeStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        stickDodgeRequested = stickDodgeMoved = 0f;
        stickDodgePoseStarted = false;
        stickDodgeEvadeNotified = false;
        stickDodgeEvadePawn = player.Ptr;
        stickDodgeEvadeUntilTicks = stickDodgeStartTicks +
            (long)(FreeflowContact.StickDodgeEvadeWindowSeconds * System.Diagnostics.Stopwatch.Frequency);
        if (_lockMovement != null)
        {
            _lockMovement(1);
            stickDodgeMovementLocked = true;
        }
        var vel = player.Velocity;
        if (vel.X != 0f || vel.Y != 0f)
            player.Velocity = new Vector3(0f, 0f, vel.Z);
        if (manager is { IsValid: true } && HasAnyCounterThreat(manager, player))
        {
            stickDodgeEvadeNotified = true;
            try { manager.SuccessfulEvade(player); } catch (Exception) { }
        }
        gestureRecoveryUntil = 0;
        gestureMotionPawn = player.Ptr;
        PublishGestureView(player.Ptr);
        Debug.Log($"AKVR stick dodge input: {stickDodgeGesture} pawn={player.Ptr} start={player.Location}");
        // OnRedirectBegin haptic (0.15s from feedback.md)
        PulseHaptic(3u, 0.55f, 0.15f, 95f);
    }

    private void AdvanceStickDodge(RPawnPlayer player, long now)
    {
        if (stickDodgeMovementLocked && _lockMovement != null)
            _lockMovement(1);
        var vel = player.Velocity;
        if (vel.X != 0f || vel.Y != 0f)
            player.Velocity = new Vector3(0f, 0f, vel.Z);

        float elapsed = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - stickDodgeStartTicks) /
            (double)System.Diagnostics.Stopwatch.Frequency);
        float wanted = FreeflowContact.StickDodgeDistance(elapsed);
        float delta = Math.Min(wanted - stickDodgeRequested, 36f);
        if (delta > 0.02f)
        {
            stickDodgeRequested += delta;
            bool clear = MoveSafeChunks(player, evadeDir, delta, out float moved);
            stickDodgeMoved += moved;
            if (moved > 0.25f && !stickDodgePoseStarted)
            {
                stickDodgePoseStarted = true;
                BatmanGestureAnimation.Play(player, stickDodgeGesture, FreeflowContact.StickDodgeAnimSeconds);
                QueueStickDodgeAudio();
            }
            if (!clear || (delta > 1.5f && moved < delta * 0.15f))
            {
                FinishStickDodge(player, "blocked");
                return;
            }
        }
        if (elapsed >= FreeflowContact.StickDodgeSeconds) FinishStickDodge(player, "complete");
    }

    [DllImport("winmm.dll", EntryPoint = "mciSendStringW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DashAudioCommand(string command, nint result, uint resultChars, nint callback);

    private static void PlayTravelDashAudio(RPawnPlayer player)
    {
        string? game = Path.GetDirectoryName(Environment.ProcessPath);
        if (game != null && File.Exists(Path.Combine(game, DashAudioFolder, "dash-start-1.wav")))
        {
            QueueStickDodgeAudio();
            return;
        }
        if (player.StrikeWoosh is { IsValid: true } woosh)
        {
            try { player.StartAudioEvent(woosh); } catch (Exception) { }
        }
    }

    private static void QueueStickDodgeAudio()
    {
        if (System.Threading.Interlocked.Increment(ref dashAudioVoices) > MaxDashAudioVoices)
        {
            System.Threading.Interlocked.Decrement(ref dashAudioVoices);
            return;
        }
        if (!System.Threading.ThreadPool.QueueUserWorkItem(static _ => PlayStickDodgeAudio()))
            System.Threading.Interlocked.Decrement(ref dashAudioVoices);
    }

    private static void PlayStickDodgeAudio()
    {
        string alias = $"akvrDash{(uint)System.Threading.Interlocked.Increment(ref dashAudioSerial)}";
        bool opened = false;
        try
        {
            string? game = Path.GetDirectoryName(Environment.ProcessPath);
            if (game == null) return;
            string path = Path.Combine(game, DashAudioFolder, $"dash-start-{Random.Shared.Next(1, 4)}.wav");
            if (!File.Exists(path)) return;
            // Dedicated waveaudio device avoids the process-wide PlaySound slot used by cockpit cues.
            opened = DashAudioCommand($"open \"{path}\" type waveaudio alias {alias}", 0, 0, 0) == 0;
            if (opened) DashAudioCommand($"play {alias} wait", 0, 0, 0);
        }
        catch (Exception) { }
        finally
        {
            if (opened) DashAudioCommand($"close {alias}", 0, 0, 0);
            System.Threading.Interlocked.Decrement(ref dashAudioVoices);
        }
    }

    private void FinishStickDodge(RPawnPlayer? player, string reason)
    {
        if (stickDodgeAt == 0) return;
        Debug.Log($"AKVR stick dodge end: {stickDodgeGesture} reason={reason} requested={stickDodgeRequested:F1}uu moved={stickDodgeMoved:F1}uu pose={stickDodgePoseStarted}");
        stickDodgeAt = 0;
        stickDodgeStartTicks = 0;
        if (stickDodgeMovementLocked && !grabMovementLocked && _lockMovement != null)
            _lockMovement(0);
        stickDodgeMovementLocked = false;
        if (player is { IsValid: true })
        {
            var vel = player.Velocity;
            if (vel.X != 0f || vel.Y != 0f)
                player.Velocity = new Vector3(0f, 0f, vel.Z);
        }
        evadeCooldownUntil = Math.Max(evadeCooldownUntil, Environment.TickCount64 + FreeflowContact.StickDodgeCooldownMs);
        if (reason != "complete")
        {
            stickDodgeEvadePawn = 0;
            stickDodgeEvadeUntilTicks = 0;
            BatmanGestureAnimation.Fade(stickDodgeGesture);
        }
        gestureMotionPawn = 0;
        if (!stickDodgePoseStarted) PublishGestureView(0);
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

    private static bool TryPlanRedirectLanding(RPawnPlayer player, Vector3 floorReference, Vector3 target,
        Vector3 dir, out Vector3 landing)
    {
        landing = default;
        if (!TryVaultGround(player, floorReference, out float startGround))
            startGround = floorReference.Z - 88f;
        // Trace overhead against world geometry only so nearby thugs behind the target never reject the vault.
        Vector3 traceStart = new(target.X, target.Y, floorReference.Z + 110f);
        Vector3 right = new(-dir.Y, dir.X, 0f);
        foreach (var (forward, lateral) in new[] {
            (380f, 0f), (330f, 0f), (280f, 0f), (230f, 0f), (185f, 0f), (145f, 0f), (105f, 0f), (85f, 0f),
            (280f, 80f), (280f, -80f), (210f, 80f), (210f, -80f), (145f, 70f), (145f, -70f), (105f, 85f), (105f, -85f),
            (70f, 70f), (70f, -70f) })
        {
            Vector3 probe = traceStart + dir * forward + right * lateral;
            Vector3 floorProbe = probe - Vector3.UnitZ * 110f;
            var wallHit = player.Trace(out _, out _, probe, traceStart,
                Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
            if (wallHit is { IsValid: true } ||
                !TryVaultGround(player, floorProbe, out float ground) || MathF.Abs(ground - startGround) > 72f) continue;
            landing = floorProbe + Vector3.UnitZ * (ground - startGround);
            return true;
        }
        return false;
    }

    private bool StartAerialVault(RPawnPlayer player, RPawnVillain target, long now)
    {
        Vector3 startPos = player.Location;
        Vector3 toEnemy = target.Location - startPos;
        toEnemy.Z = 0f;
        float dist = toEnemy.Length();
        if (dist < 1f) return false;
        Vector3 dir = toEnemy / dist;
        EnsureVaultAssetsLoaded();
        RestoreHiddenMesh();
        ClearBatclaw(restoreTime: true);
        leapTarget = null;
        focus = null;
        currentStep = default;
        inBeatdown = false;

        vaultActive = true;
        IsAerialVaulting = true;
        gestureRecoveryUntil = 0;
        gestureMotionPawn = player.Ptr;
        PublishGestureView(player.Ptr);
        vaultTarget = target;
        vaultPlayer = player;
        vaultStartPos = startPos;
        vaultRampPos = startPos + dir * MathF.Max(0f, dist - 78f);
        vaultDir = dir;
        vaultStartedAt = now;
        vaultContactAt = 0;
        vaultViewStart = 0f;
        vaultViewDelta = 0f;
        vaultAllowsAerial = IsBeatdownEligible(target, now);
        vaultPromptShown = false;
        vaultStumbledEnemy = false;
        vaultPlayedJumpOff = false;
        vaultStruckMidAir = false;
        vaultStrikeTarget = null;
        vaultStrikeImpactApplied = false;
        vaultPlayedAirAnim = false;
        AlignRedirectBody(player, MathF.Atan2(dir.Y, dir.X));
        BatmanGestureAnimation.Play(player, ReactionGesture.VaultRunUp, FreeflowContact.RedirectApproachMs / 1000f);

        try
        {
            player.IgnoreCollisionWithPawn = target;
            player.Velocity = Vector3.Zero;
            if (player.StrikeWoosh is { IsValid: true } woosh) player.StartAudioEvent(woosh);
        }
        catch (Exception) { }

        PulseHaptic(3u, 0.50f, 0.10f, 95f);
        Debug.Log($"AKVR vault run-up: tick={now} target={target.Ptr} start={startPos} contact={vaultRampPos}");
        return true;
    }

    private static void AlignRedirectBody(RPawnPlayer player, float yawRadians)
    {
        player.bLockDesiredRotation = false;
        player.bDesiredRotationSet = false;
        player.SetYawRadians(yawRadians);
        var desired = player.DesiredRotation;
        desired.Yaw = yawRadians * (180f / MathF.PI);
        player.DesiredRotation = desired;
    }

    private static bool TryVaultGround(RPawnPlayer player, Vector3 at, out float height)
    {
        var hit = player.Trace(out Vector3 point, out Vector3 normal, at - Vector3.UnitZ * 180f, at + Vector3.UnitZ * 35f,
            Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
        height = point.Z;
        return hit is { IsValid:true } && normal.Z >= 0.72f && float.IsFinite(height);
    }

    private bool UpdateAerialVault(RPlayerControllerCombat pc, RPawnPlayer player, RBMCombatManager manager,
        ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, ReadOnlySpan<Vector3> handWorld,
        ReadOnlySpan<CombatStroke> handStroke, long now, long dt)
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
            const float DiveDurationMs = 240f;
            float dtDrop = Math.Clamp((now - vaultStrikeLandStartAt) / DiveDurationMs, 0f, 1f);
            float ease = dtDrop * dtDrop * (3f - 2f * dtDrop);
            // Sweep forward first and drop Z smoothly (quadratic ease-in) so the chest/shoulders never
            // pitch up into the VR camera during the opening dive frames.
            float zEase = dtDrop * dtDrop;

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
            }

            Vector3 divePos = new(
                vaultStrikeStartPos.X + (vaultStrikeDestPos.X - vaultStrikeStartPos.X) * ease,
                vaultStrikeStartPos.Y + (vaultStrikeDestPos.Y - vaultStrikeStartPos.Y) * ease,
                vaultStrikeStartPos.Z + (vaultStrikeDestPos.Z - vaultStrikeStartPos.Z) * zEase);
            float diveYawRad = MathF.Atan2(vaultStrikeLaunchDir.Y, vaultStrikeLaunchDir.X);
            AlignRedirectBody(player, diveYawRad);
            // Keep both gesture view and redirect heading live throughout PHYS_Flying so camera.cpp never
            // drops out of first-person mode at the 150ms timeout mid-dive!
            PublishGestureView(player.Ptr);
            if (_redirectHeading != null) _redirectHeading(player.Ptr, vaultViewStart + vaultViewDelta);
            try
            {
                // Use PHYS_Flying + smooth swept Move() only (no mid-dive SetLocation teleport) so the mesh
                // and VR camera stay strictly in lockstep throughout the travel.
                player.SetPhysics(Actor.EPhysics.PHYS_Flying);
                player.Velocity = Vector3.Zero;
                Vector3 step = divePos - player.Location;
                float stepLen = step.Length();
                if (stepLen > 0.5f)
                {
                    int chunks = Math.Clamp((int)MathF.Ceiling(stepLen / 24f), 1, 8);
                    Vector3 chunk = step / chunks;
                    for (int c = 0; c < chunks; ++c)
                        player.Move(chunk);
                }
                if (player.Anim is { IsValid: true } diveAnim)
                {
                    diveAnim.StopFaceAt();
                    diveAnim.StopMoveTo();
                    diveAnim.OverrideYawVelocity(0f);
                }
            }
            catch (Exception) { }

            if (dtDrop >= 1f)
            {
                // Land and stop player motion cleanly BEFORE firing ApplyHit (and its hit-stop TimeDilation)
                // so Batman's skeletal mesh never freezes out-of-sync with the camera mid-travel.
                var impactTarget = vaultStrikeTarget;
                int impactHand = vaultStrikeHand;
                Vector3 impactDir = vaultStrikeLaunchDir;
                Vector3 impactHandWorld = vaultStrikeHandWorld;
                vaultStrikeImpactApplied = true;
                EndAerialVault(restoreTime: true, playLandAnim: true);
                hitSlideLockUntil = Math.Max(hitSlideLockUntil, now + 380);
                bodyStabilizeUntil = Math.Max(bodyStabilizeUntil, now + 380);
                if (ValidTarget(impactTarget))
                {
                    var aerialProfile = EnemyReactionConfig.Get(ReactionGesture.FlurryFinisher).Clone();
                    var aerial = EnemyReactionConfig.Get(ReactionGesture.AerialVaultPunch);
                    var aerialClip = aerial.Animation;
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
                    ApplyHit(pc, player, impactTarget!, impactHand, aerialProfile,
                        counter: false, critical: true, isSwing: false, isHead: false,
                        aerialProfile.Damage, allowKo: true, directionalThrow: true, applyLaunch: true,
                        impactDir,
                        ComputeContactPoint(impactTarget!, impactHandWorld, hasHandWorld: true, isHead: false),
                        now, out _, batmanGestureOverride: ReactionGesture.AerialVaultPunch);
                }
                PulseHaptic(3u, 0.35f, 0.10f, 80f);
            }
            return true;
        }
        if (!vaultStumbledEnemy && !ValidTarget(vaultTarget))
        {
            Debug.Log($"AKVR vault cancelled before contact: tick={now} reason=target invalid");
            EndAerialVault(restoreTime: true);
            return false;
        }
        var target = vaultTarget!;

        if (!vaultStumbledEnemy)
        {
            float approachTime = (now - vaultStartedAt) / (float)FreeflowContact.RedirectApproachMs;
            Vector3 toTarget = target.Location - vaultStartPos;
            toTarget.Z = 0f;
            float range = toTarget.Length();
            if (range > 78f && Vector3.Dot(toTarget, vaultDir) > 0f)
            {
                vaultDir = toTarget / range;
                vaultRampPos = vaultStartPos + vaultDir * (range - 78f);
            }
            Vector3 groundGoal = Vector3.Lerp(vaultStartPos, vaultRampPos, FreeflowContact.RedirectApproach(approachTime));
            Vector3 approach = groundGoal - player.Location;
            approach.Z = 0f;
            float distance = approach.Length();
            bool blockedApproach = distance > 1f && !MoveSafeChunks(player, approach / distance, MathF.Min(distance, 48f), out _);
            bool closeEnough = HorizontalDistSq(player.Location, target.Location) <= 135f * 135f;
            if (blockedApproach && !closeEnough &&
                !FreeflowContact.ReachedVaultContact(player.Location, target.Location, vaultRampPos, vaultDir))
            {
                Debug.Log($"AKVR vault cancelled before contact: tick={now} target={target.Ptr} reason=blocked approach");
                EndAerialVault(restoreTime:true);
                return false;
            }
            if (!blockedApproach && approachTime < 0.85f) return true;
            if (!closeEnough && !FreeflowContact.ReachedVaultContact(player.Location,target.Location,vaultRampPos,vaultDir))
            {
                if (approachTime < 1.85f) return true;
                Debug.Log($"AKVR vault cancelled before contact: tick={now} target={target.Ptr} gap={Vector3.Distance(player.Location,target.Location):F1} rampError={MathF.Sqrt(HorizontalDistSq(player.Location,vaultRampPos)):F1}");
                evadeCooldownUntil = now + 150;
                EndAerialVault(restoreTime:true);
                return false;
            }
            if (!TryPlanRedirectLanding(player, player.Location, target.Location, vaultDir, out vaultLandPos))
            {
                Debug.Log($"AKVR redirect rejected: no clear landing floor tick={now}");
                evadeCooldownUntil = now + 150;
                EndAerialVault(restoreTime:true);
                return false;
            }
            vaultStumbledEnemy = true;
            vaultContactAt = now;
            vaultFloorZ = vaultLandPos.Z;
            vaultLandingGoal = vaultLandPos;
            vaultNextFloorCheck = now + 100;
            vaultAirBlockedAt = 0;
            evadeCooldownUntil = now + FreeflowContact.RedirectAirMs + FreeflowContact.RedirectLandingMs;
            vaultRampPos = player.Location;
            Vector3 backToTarget = target.Location - vaultLandPos;
            float travelHeading = MathF.Atan2(vaultDir.Y, vaultDir.X);
            float travelHeadingDeg = travelHeading * (180f / MathF.PI);
            float targetHeading = MathF.Atan2(backToTarget.Y, backToTarget.X) * (180f / MathF.PI);
            AlignRedirectBody(player, travelHeading);
            if (!HeadsetGaze.TryReadView(out _, out float gazeAtContact))
                gazeAtContact = travelHeadingDeg;
            float baseAtContact = gazeAtContact;
            if (_readFpBaseYaw != null && _readFpBaseYaw(&baseAtContact) == 0) baseAtContact = gazeAtContact;
            vaultViewStart = baseAtContact;
            vaultViewDelta = FreeflowContact.RedirectTurnDelta(gazeAtContact, targetHeading, -1f);
            float spinSign = vaultViewDelta < 0f ? -1f : 1f;
            vaultBodyDelta = FreeflowContact.RedirectTurnDelta(travelHeadingDeg, targetHeading, spinSign);
            vaultTargetHeading = targetHeading;
            if (_redirectHeading != null) _redirectHeading(player.Ptr, vaultViewStart);
            Debug.Log($"AKVR vault contact: tick={now} target={target.Ptr} player={player.Location} landing={vaultLandPos} viewBase={baseAtContact:F1} turn={vaultViewDelta:F1} bodyTurn={vaultBodyDelta:F1}");
            BatmanGestureAnimation.Play(player, ReactionGesture.VaultContact, 0.72f);
            try
            {
                if (target.CombatMove is RCombatMove_VillainAttack { IsValid: true } attack && attack.Target == player)
                    attack.MoveCountered();
                HoldRedirectEnemyFacing(target);
                DeferOtherEnemyAttacks(manager, player, target);
                if (cachedVaultCapeSfx is { IsValid: true }) player.StartAudioEvent(cachedVaultCapeSfx);
                if (cachedVaultGearSfx is { IsValid: true }) player.StartAudioEvent(cachedVaultGearSfx);
                bool imported = EnemyAnimPlayer.PlayRedirectStumble(target, player, startStage: true);
                Debug.Log($"AKVR vault enemy stage1 (aerial contact) dispatched: tick={now} target={target.Ptr} imported={imported}");
                if (!imported)
                {
                    target.Velocity = new Vector3(vaultDir.X * 100f, vaultDir.Y * 100f, target.Velocity.Z);
                }
                player.PlaySound_Impact(
                    Villain: target, bIsStrike: false, bFinishingBlow: false, bIsHeadImpact: false,
                    bIsPunch: false, bIsStrong: false, bIsBlocked: false, bCanEmote: true,
                    bIsQuick: true, bPlayerAttacked: false, bForceEmote: false);
            }
            catch (Exception) { }
            PulseHaptic(3u, 0.72f, 0.14f, 105f);
            return true;
        }

        bool liveEnemy = ValidTarget(target);
        if (liveEnemy) DeferOtherEnemyAttacks(manager, player, target);

        float airTime = Math.Clamp((now - vaultContactAt) / (float)FreeflowContact.RedirectAirMs, 0f, 1f);
        var (travel, lift, turn, descent) = FreeflowContact.SampleRedirectAir(airTime);
        // Stage 2: right after Batman impulses off the enemy's chest (~175ms), chain the enemy from
        // ReDirect_Forward_Aerial into ReDirect_Forward_JumpOff so he stumbles forward with his back facing us.
        if (!vaultPlayedJumpOff && airTime >= 0.08f)
        {
            vaultPlayedJumpOff = true;
            if (liveEnemy)
            {
                bool chained = EnemyAnimPlayer.PlayRedirectStumble(target, player, startStage: false);
                Debug.Log($"AKVR vault enemy stage2 (jump-off) dispatched: tick={now} target={target.Ptr} chained={chained}");
            }
        }
        // Release enemy yaw lock as soon as the stumble clip finishes so the enemy can naturally turn back toward Batman.
        if (vaultEnemyFacingOwned && (!liveEnemy || (vaultPlayedJumpOff && now - vaultContactAt >= 650 && !ImportedPosePreview.IsActiveFor(target))))
            ReleaseRedirectEnemyFacing();

        // Keep aerial trajectory strictly world-locked to the contact-planned landing point (never follow enemy drift).
        Vector3 desiredPos = Vector3.Lerp(vaultRampPos, vaultLandPos, travel);
        desiredPos.Z = vaultRampPos.Z + lift + (vaultLandPos.Z - vaultRampPos.Z) * descent;
        player.SetPhysics(Actor.EPhysics.PHYS_Flying);
        player.Velocity = Vector3.Zero;
        player.Move(desiredPos - player.Location);
        if (Vector3.DistanceSquared(player.Location, desiredPos) > 14f * 14f)
        {
            if (vaultAirBlockedAt == 0) vaultAirBlockedAt = now;
            if (now - vaultAirBlockedAt > 100 || airTime >= 1f)
            {
                Debug.Log($"AKVR redirect interrupted: swept air path blocked tick={now} progress={airTime:F2} wanted={desiredPos} actual={player.Location}");
                EndAerialVault(restoreTime: true, fallFromCurrentPosition: true);
                return true;
            }
        }
        else vaultAirBlockedAt = 0;

        if (_redirectHeading != null)
        {
            float travelHeading = MathF.Atan2(vaultDir.Y, vaultDir.X) * (180f / MathF.PI);
            _redirectHeading(player.Ptr, vaultViewStart + vaultViewDelta * turn);
            AlignRedirectBody(player, (travelHeading + vaultBodyDelta * turn) * (MathF.PI / 180f));
        }

        try
        {
            if (player.Anim is { IsValid: true } anim)
            {
                anim.StopFaceAt();
                anim.StopMoveTo();
                anim.OverrideYawVelocity(0f);
            }
        }
        catch (Exception) { }

        // Show the mid-air punch reticle and allow dive-punch on ANY vaulted enemy (matching Arkham Shadow).
        // Only apply 0.15x slow-mo for cape-stunned aerial follow-ups; standard vaults run at crisp 1.0x world speed.
        if (airTime >= 0.22f && airTime <= 0.85f && ValidTarget(target))
        {
            if (!vaultPromptShown)
            {
                vaultPromptShown = true;
                focus = null;
                currentStep = default;
            }
            if (vaultAllowsAerial && player.WorldInfo is { IsValid: true } wi)
            {
                vaultSlowMoWorld = wi;
                wi.TimeDilation = 0.15f;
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
                if (punched && ValidTarget(target))
                {
                    ExecuteAerialVaultStrike(player, target, side, handWorld[side], now);
                    return true;
                }
            }
        }
        else if (vaultPromptShown)
        {
            vaultPromptShown = false;
            if (vaultSlowMoWorld is { IsValid: true } wiRestore) wiRestore.TimeDilation = 1.0f;
            vaultSlowMoWorld = null;
        }

        if (airTime >= 1f)
        {
            float baseAtLanding = 0f;
            if (_readFpBaseYaw != null) _readFpBaseYaw(&baseAtLanding);
            float farSide = liveEnemy ? FreeflowContact.RedirectFarSideDepth(player.Location, target.Location, vaultDir) : 0f;
            float enemyYaw = liveEnemy ? target.Rotation.Yaw : 0f;
            EndAerialVault(restoreTime: true, playLandAnim: true);
            PulseHaptic(3u, 0.38f, 0.11f, 80f);
            Debug.Log($"AKVR redirect touchdown: tick={now} airMs={now - vaultContactAt} pos={player.Location} farSide={farSide:F1} enemyYaw={enemyYaw:F1} viewBase={baseAtLanding:F1}");
        }
        return true;
    }

    private void ExecuteAerialVaultStrike(RPawnPlayer player, RPawnVillain target,
        int handSide, Vector3 handWorldPos, long now)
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
        ReleaseRedirectEnemyFacing();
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

    private void EndAerialVault(bool restoreTime, bool playLandAnim = false, bool fallFromCurrentPosition = false)
    {
        if (_redirectHeading != null) _redirectHeading(0, 0f);
        ReleaseRedirectEnemyFacing();
        bool plainTouchdown = vaultActive && playLandAnim && !vaultStruckMidAir;
        if (vaultActive)
        {
            if (playLandAnim) gestureRecoveryUntil = Environment.TickCount64 +
                (plainTouchdown ? FreeflowContact.RedirectLandingMs : 120);
            else gestureMotionPawn = 0;
            BatmanGestureAnimation.Stop(ReactionGesture.VaultRunUp);
            BatmanGestureAnimation.Fade(ReactionGesture.VaultContact);
            Debug.Log($"AKVR vault end: tick={Environment.TickCount64} contacted={vaultStumbledEnemy} landed={playLandAnim}");
        }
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
                if (playLandAnim && vaultStruckMidAir && MathF.Abs(p.Location.Z - vaultFloorZ) > 0.5f)
                    p.SetLocation(new Vector3(p.Location.X, p.Location.Y, vaultFloorZ));
                p.SetPhysics(fallFromCurrentPosition || (!playLandAnim && vaultStumbledEnemy)
                    ? Actor.EPhysics.PHYS_Falling : Actor.EPhysics.PHYS_Walking);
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
                    if (plainTouchdown)
                    {
                        if (_publishRedirectLanding != null) _publishRedirectLanding(p.Ptr);
                        BatmanGestureAnimation.PlayRedirectLanding(p);
                    }
                    if (cachedLandCapeSfx is { IsValid: true }) p.StartAudioEvent(cachedLandCapeSfx);
                    if (cachedLandGearSfx is { IsValid: true }) p.StartAudioEvent(cachedLandGearSfx);
                }
                p.bLockDesiredRotation = false;
                p.bDesiredRotationSet = false;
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
        vaultPlayedJumpOff = false;
        vaultPostLandLogFrames = 0;
    }

    private void HoldRedirectEnemyFacing(RPawnVillain target)
    {
        vaultEnemyPreviousRotation = target.DesiredRotation;
        vaultEnemyPreviousLock = target.bLockDesiredRotation;
        vaultEnemyPreviousDesired = target.bDesiredRotationSet;
        vaultEnemyFacingOwned = true;
        var facing = target.Rotation;
        facing.Yaw = MathF.Atan2(-vaultDir.Y, -vaultDir.X) * (180f / MathF.PI);
        target.SetRotation(facing);
        target.DesiredRotation = facing;
        target.bDesiredRotationSet = true;
        target.bLockDesiredRotation = true;
        if (vaultPlayer is { IsValid: true } vp) target.IgnoreCollisionWithPawn = vp;
        if (target.Anim is { IsValid: true } anim) anim.StopFaceAt();
    }

    private void ReleaseRedirectEnemyFacing()
    {
        if (!vaultEnemyFacingOwned) return;
        vaultEnemyFacingOwned = false;
        if (vaultTarget is not { IsValid: true, bDeleteMe: false } target) return;
        try
        {
            target.bLockDesiredRotation = vaultEnemyPreviousLock;
            target.bDesiredRotationSet = vaultEnemyPreviousDesired;
            target.DesiredRotation = vaultEnemyPreviousRotation;
            target.IgnoreCollisionWithPawn = null;
        }
        catch (Exception) { }
    }

    private static bool IsUnblockableAttack(RPawnVillain enemy, RPawnPlayer player) =>
        enemy.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk &&
        atk.Target == player && !atk.bCanCounter && (atk.bCounterIconOn || atk.bCounterPromptOn);

    private static RPawnVillain? FindEvadeRedirectTarget(RPawnPlayer player, RBMCombatManager manager,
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

    private static void StepDash(RPawnPlayer player, Vector3 dir, ref float remaining, float step)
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

    // Per tick: record when each fist's path (previous -> current world position) looked close to the active combo
    // indicator from the eye, and when it physically slid through it. No allocations; skipped without an indicator.
    private void TrackIndicatorPaths(ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handWorld, Vector3 eye,
        long now, CombatTuningValues tuning)
    {
        if (indicatorPromptShownAt != promptShownAt)
        {
            indicatorPromptShownAt = promptShownAt;
            indicatorNearAt[0] = indicatorNearAt[1] = 0;
            indicatorPassAt[0] = indicatorPassAt[1] = 0;
            indicatorBestErr[0] = indicatorBestErr[1] = float.MaxValue;
        }
        for (int side = 0; side < 2; ++side)
        {
            if (!handValid[side]) { indicatorHasPrev[side] = false; continue; }
            Vector3 from = indicatorHasPrev[side] ? indicatorPrevHand[side] : handWorld[side];
            indicatorPrevHand[side] = handWorld[side];
            indicatorHasPrev[side] = true;
            if (!HasActivePromptPos) continue;
            // Ignore teleports (leap, recenter): a real fist moves far less than 40uu in one tick.
            int histBase = side * IndicatorHistLen;
            if (Vector3.DistanceSquared(from, handWorld[side]) > 40f * 40f)
            {
                from = handWorld[side];
                Array.Clear(indicatorHistAt, histBase, IndicatorHistLen);
            }
            int head = indicatorHistHead[side] = (indicatorHistHead[side] + 1) % IndicatorHistLen;
            indicatorHist[histBase + head] = handWorld[side];
            indicatorHistAt[histBase + head] = now;

            // Judge the swipe as a slash: the straight line from any point of the last 350 ms of fist travel to the
            // fist now. A big arcing swipe whose fist passes over the arrow still slashes across it; a swipe
            // somewhere else on screen does not.
            float err = CombatHandMotion.PerceivedIndicatorError(eye, ActivePromptWorldPos, from, handWorld[side]);
            for (int i = 0; i < IndicatorHistLen; ++i)
            {
                long at = indicatorHistAt[histBase + i];
                if (at == 0 || now - at > IndicatorSlashWindowMs) continue;
                float chord = CombatHandMotion.PerceivedIndicatorError(eye, ActivePromptWorldPos,
                    indicatorHist[histBase + i], handWorld[side]);
                if (chord < err) err = chord;
            }
            if (err < indicatorBestErr[side]) indicatorBestErr[side] = err;
            if (err <= tuning.IndicatorLocationTolerance * 100f) indicatorNearAt[side] = now;
            if (CombatHandMotion.PathDistanceToIndicator(ActivePromptWorldPos, from, handWorld[side]) <=
                tuning.IndicatorPassRadius * 100f)
                indicatorPassAt[side] = now;
        }
    }

    private bool IndicatorLocationOk(int side, long now, CombatTuningValues tuning) =>
        !HasActivePromptPos || tuning.IndicatorLocationTolerance <= 0f ||
        (indicatorNearAt[side] != 0 && now - indicatorNearAt[side] <= IndicatorNearWindowMs);

    private bool IndicatorPassedThrough(int side, long now) =>
        HasActivePromptPos && indicatorPassAt[side] != 0 && now - indicatorPassAt[side] <= IndicatorPassWindowMs;

    private int IndicatorErrCm(int side) =>
        indicatorBestErr[side] == float.MaxValue ? -1 : (int)indicatorBestErr[side];

    // Nearest other enemy within melee reach and within ~50 deg of a blocked leap's direction (the one in the way).
    private static RPawnVillain? FindLeapBlocker(RBMCombatManager manager, RPawnPlayer player,
        RPawnVillain wanted, Vector3 leapDir)
    {
        if (leapDir.LengthSquared() < 1f) return null;
        leapDir = Vector3.Normalize(leapDir);
        RPawnVillain? best = null;
        float bestDistSq = MaxStrikeReach * MaxStrikeReach;
        var list = manager.UniqueCombatantList;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!ValidTarget(enemy) || enemy!.Ptr == wanted.Ptr) continue;
            Vector3 to = enemy.Location - player.Location;
            if (MathF.Abs(to.Z) > 160f) continue;
            to.Z = 0f;
            float distSq = to.LengthSquared();
            if (distSq >= bestDistSq || distSq < 1f) continue;
            if (Vector3.Dot(to / MathF.Sqrt(distSq), leapDir) < 0.64f) continue; // cos 50 deg
            best = enemy;
            bestDistSq = distSq;
        }
        return best;
    }

    private static bool HasAnyCounterThreat(RBMCombatManager manager, RPawnPlayer player)
    {
        var list = manager.UniqueCombatantList;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (ValidTarget(enemy) && CounterIndicators.Eligible(enemy!, player)) return true;
        }
        return false;
    }

    private static RPawnVillain? FindGazeTarget(RPawnPlayer player, RBMCombatManager manager,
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

    private static RPawnVillain? FindClosestInFront(RPawnPlayer player, RBMCombatManager manager,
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
        var tuning = CombatTuning.Current;
        int beatdownHits = Math.Clamp((int)MathF.Round(tuning.BeatdownTotalHits), 5, 12);
        int beatdownCountdown = Math.Clamp((int)MathF.Round(tuning.BeatdownCountdownStart), 1, Math.Min(5, beatdownHits));
        int forced = _readForceGesture != null ? _readForceGesture() : 0;
        ComboPromptStep chosen = forced switch
        {
            1 => new ComboPromptStep(StrikePrompt.Straight, StrikeZone.Chest),
            2 => new ComboPromptStep(StrikePrompt.Flurry, StrikeZone.Chest, FlurryRemaining: 3 - ((step - 1) % 3), FlurryTotal: 3, FlurryCountdownStart: 3),
            3 => FreeflowContact.NextComboStep(step, handSide, enemyStunned: true, pattern: 0, beatdownHits, beatdownCountdown),
            4 => new ComboPromptStep(StrikePrompt.SwingLeft, StrikeZone.LeftChest),
            5 => new ComboPromptStep(StrikePrompt.SwingRight, StrikeZone.RightChest),
            6 => new ComboPromptStep(StrikePrompt.Uppercut, StrikeZone.Head),
            7 => new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head),
            8 => new ComboPromptStep(StrikePrompt.DiagUpRight, StrikeZone.LeftChest),
            9 => new ComboPromptStep(StrikePrompt.DiagUpLeft, StrikeZone.RightChest),
            10 => new ComboPromptStep(StrikePrompt.DiagDownRight, StrikeZone.LeftChest),
            11 => new ComboPromptStep(StrikePrompt.DiagDownLeft, StrikeZone.RightChest),
            _ => FreeflowContact.NextComboStep(step, handSide, beatdown, pattern, beatdownHits, beatdownCountdown),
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

    private bool ApplyHit(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain enemy,
        int handSide, ReactionProfile profile, bool counter, bool critical, bool isSwing, bool isHead, float damage,
        bool allowKo, bool directionalThrow, bool applyLaunch, Vector3 swingDir, Vector3 contact, long now, out bool isKo,
        ReactionPhase phase = ReactionPhase.None, ReactionGesture? batmanGestureOverride = null)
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
        ClipChoice? adaptive = null;
        Action? whenPresented = null;
        if (phase != ReactionPhase.None && profile.AdaptiveEnabled && profile.ReactionVariants.Length > 0 &&
            EnemyReactionConfig.SupportsAdaptive(profile.Gesture) && enemy.Class?.Name.ToString() == "RPawnVillainThug" &&
            enemy.Physics == Actor.EPhysics.PHYS_Walking)
        {
            if (allowKo && !profile.KeepStanding && enemy.Health <= damage) phase = ReactionPhase.Knockout;
            var impactSide = pushSideIdx < 0 ? ReactionSide.Left : pushSideIdx > 0 ? ReactionSide.Right : ReactionSide.Center;
            var zone = isHead ? ReactionZone.Head : ReactionZone.Chest;
            var key = (Enemy: enemy.Ptr, Phase: phase);
            reactionHistory.TryGetValue(key, out var previous);
            uint draw = unchecked((uint)(nuint)enemy.Ptr + 0x9E3779B9u * (previous.Count + (uint)phase));
            draw ^= draw >> 16;
            draw = unchecked(draw * 0x85EBCA6Bu);
            draw ^= draw >> 13;
            adaptive = EnemyReactionConfig.SelectVariant(profile.ReactionVariants, phase, impactSide, zone,
                previous.Clip, draw, choice => EnemyAnimPlayer.CanPlay(enemy, choice));
            if (adaptive is not null)
            {
                // Imported Shadow clips carry their own root motion; ImportedPosePreview moves the capsule with it
                // (the native hit uses the in-place BeatDown reaction, so nothing else pushes the enemy).
                // A tuner-set InPlace on the variant is still respected.
                chosenClip = adaptive;
                string selectedName = chosenClip.Clip;
                whenPresented = () =>
                {
                    if (reactionHistory.Count >= 256 && !reactionHistory.ContainsKey(key)) reactionHistory.Clear();
                    reactionHistory[key] = (selectedName, previous.Count + 1u);
                    Debug.Log($"AKVR adaptive reaction: enemy={key.Enemy} gesture={profile.Gesture} phase={phase} side={impactSide} zone={zone} clip={selectedName}");
                };
            }
            else Debug.Log($"AKVR adaptive reaction fallback: gesture={profile.Gesture} phase={phase} side={impactSide} zone={zone} clip={chosenClip.Clip}");
        }
        bool importedVisual = ImportedPosePreview.IsImportedName(chosenClip.Clip);
        // Verify the clip is actually loaded/playable before deferring KO! Otherwise an unloaded clip
        // would set lethalWithClip=true (preventing KO) while EnemyAnimPlayer.Arm skipped playing it!
        bool hasCustomClip = adaptive is not null || EnemyAnimPlayer.CanPlay(enemy, chosenClip);
        bool importedAvailable = importedVisual && hasCustomClip;

        // Non-lethal combo protection: keep the enemy standing at >= 1 HP until the combination finisher!
        // Also: when the user configured a real Arkham Knight/Shadow KO or finisher clip in akvr_enemy_reactions.json,
        // defer ragdoll until the clip finishes. NEVER defer a lethal KO behind an in-place standing recoil
        // (Beatdown_HitReaction_* / Generic_Hit_Reaction) — let native KO trigger immediately on impact instead!
        bool lethalWithClip = false;
        if (profile.KeepStanding) allowKo = false;
        float effectiveDamage = damage;
        bool standingRecoilClip = chosenClip.Clip.StartsWith("Beatdown_HitReaction_", StringComparison.OrdinalIgnoreCase) ||
            chosenClip.Clip.Equals("Generic_Hit_Reaction", StringComparison.OrdinalIgnoreCase);
        if (hasCustomClip && allowKo && enemy.Health <= damage)
        {
            if (standingRecoilClip)
            {
                hasCustomClip = false;
                importedAvailable = false;
                adaptive = null;
            }
            else
            {
                lethalWithClip = true;
                allowKo = false;
            }
        }
        if (!allowKo)
        {
            if (enemy.Health <= 2) enemy.Health = 3;
            effectiveDamage = MathF.Min(damage, MathF.Max(1f, enemy.Health - 2f));
        }

        var hit = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
        hit.Attacker = player;
        bool useKo = allowKo && (!directionalThrow || enemy.Health <= effectiveDamage);
        bool parsedGesture = System.Enum.TryParse<ReactionGesture>(profile.Gesture, out var gestureEnum);
        bool eligibleKnockdown = !lethalWithClip && !useKo && !profile.KeepStanding &&
            GroundTakedownController.IsEligibleGroundEnemyType(enemy) &&
            (directionalThrow ||
             (parsedGesture && GroundTakedownController.IsEligibleKnockdownGesture(gestureEnum)) ||
             GroundTakedownController.IsEligibleKnockdownReaction(ResolveDamageType(profile.Reaction)));
        hit.DamageType = hasCustomClip
            ? (directionalThrow && !profile.KeepStanding && !importedAvailable
                ? RDmgType_KnockBack.StaticClass()
                // BeatDownStart carries a ~2 m native knockback. An imported Shadow clip is in place, so the
                // capsule would slide away under a standing pose; use the in-place BeatDown reaction instead.
                : (comboStep == 0 && !importedAvailable ? RDmgType_BeatDownStart.StaticClass() : RDmgType_BeatDown.StaticClass()))
            : ReactionClass(profile, useKo, critical);
        if (eligibleKnockdown)
        {
            GroundTakedownController.RegisterKnockdown(enemy, profile.Gesture, now);
            if (!importedAvailable)
            {
                hit.StunTime = Math.Clamp(CombatTuning.Current.GroundKnockdownStunSeconds, 1.5f, 10.0f);
                if (!GroundTakedownController.IsEligibleKnockdownReaction(hit.DamageType))
                    hit.DamageType = RDmgType_KnockBack.StaticClass();
            }
        }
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
        Action<RPawnVillain>? floorKnockdownHandoff = (eligibleKnockdown && importedAvailable)
            ? targetPawn => GroundTakedownController.TransitionLandedClipToFloorRagdoll(targetPawn, player)
            : null;
        EnemyAnimPlayer.Arm(enemy, profile, pushSideIdx, lethalWithClip ? player : null, faceTarget: player, selected: adaptive,
            onFloorKnockdown: floorKnockdownHandoff);
        var result = enemy.DamagedBy(hit);
        string handLabel = handSide == 0 ? "L" : "R";
        Debug.Log($"AKVR tracked {(counter ? "counter" : critical ? "CRITICAL strike" : "strike")} hand={handLabel} dmg={damage:F1} throw={directionalThrow} clip={hasCustomClip} reaction={(useKo ? profile.KoReaction : profile.Reaction)} target={enemy.Ptr} result={result}");

        bool landed = result == RPawnCombat.DamageResult.DMG_Hit || result == RPawnCombat.DamageResult.DMG_KO;
        if (!landed) { EnemyAnimPlayer.Cancel(enemy); return false; }
        if (batmanGestureOverride is ReactionGesture overrideGesture)
            BatmanGestureAnimation.Play(player,overrideGesture);
        else if (System.Enum.TryParse<ReactionGesture>(profile.Gesture,out var batmanGesture))
            BatmanGestureAnimation.Play(player,batmanGesture);
        if (importedAvailable && tumblePawn?.Ptr == enemy.Ptr) EndAirTumble();
        bool importedPoseStarted = EnemyAnimPlayer.Commit(enemy, whenPresented: whenPresented);
        if (!importedPoseStarted) ImportedPosePreview.BlendToNative(enemy);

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
        if (!ShadowEnemyAi.PairActive && profile.DeferOthers && lastManager is { IsValid: true } deferManager)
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
                if (spawnedNativeVfx)
                    WorldIndicatorCapture.Record("punch", enemy.Ptr, critical || isKo || directionalThrow ? 1u : 0u, contact);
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

        // Arkham Shadow impact weight (feedback.md): PlayerCombatSlomo dip + haptic clips
        // (regular 250 ms, critical 750 ms, KO 1.0 s both hands, counter 0.5 s), scaled by swing speed.
        uint handBit = 1u << Math.Clamp(handSide, 0, 1);
        var impactKind = counter ? ImpactKind.Counter : isKo ? ImpactKind.Knockout : critical ? ImpactKind.Critical : ImpactKind.Regular;
        impact.Start(player.WorldInfo, impactKind, impactPeakSpeed, allowSlomo: !impactNoSlomo,
            isKo ? 3u : handBit,
            impactKind switch { ImpactKind.Regular => 0.85f, _ => 1.0f },
            impactKind switch { ImpactKind.Counter => 130f, ImpactKind.Knockout => 75f, ImpactKind.Critical => 110f, _ => 85f },
            PulseHaptic, now);
        Debug.Log($"AKVR impact kind={impactKind} speed={impactPeakSpeed:F2} slomo={impact.SlomoActive}");
        impactPeakSpeed = 0f;
        impactNoSlomo = false;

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

    private static RPawnVillain? FindShadowCounterTarget(RBMCombatManager manager, RPawnPlayer player,
        Vector3 eye, Vector3 gazeForward, Vector3 handLocal, float accumulatedTravel, int handSide, bool offscreenOnly)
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
            if (!ValidTarget(enemy) || !CounterIndicators.Eligible(enemy!, player) ||
                !ShadowEnemyAi.HandCanCounter(enemy!.Ptr, handSide)) continue;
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

    private bool ExecuteShadowCounter(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain best,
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
                ShadowEnemyAi.Defended(best.Ptr, handSide);
                group.IncCountered();
                countered = ApplyHit(pc, player, best, handSide, parryProfile, counter: true, critical: false, isSwing: false, isHead: parryHead,
                    parryProfile.Damage, allowKo: counterKnockdown && parryProfile.AllowKo, directionalThrow: false, applyLaunch: true, counterDir, best.Location + Vector3.UnitZ * 26f, now, out isKo);
                countered |= ShadowEnemyAi.PairActive; // native group already consumed this counter
                break;
            }
        }
        else if (move is RCombatMove_VillainAttack attack)
        {
            ShadowEnemyAi.Defended(best.Ptr, handSide);
            attack.MoveCountered();
            ApplyHit(pc, player, best, handSide, parryProfile, counter: true, critical: false, isSwing: false, isHead: parryHead,
                parryProfile.Damage, allowKo: counterKnockdown && parryProfile.AllowKo, directionalThrow: false, applyLaunch: true, counterDir, best.Location + Vector3.UnitZ * 26f, now, out isKo);
            countered = true;
        }

        if (!countered) return false;

        // Teleport Batman right up to standoff distance in front of the parried enemy
        // AND snap-turn the native VR camera directly onto them (1-to-1 with Arkham Shadow!).
        if (!ShadowEnemyAi.PairActive)
        {
            TeleportToStandoff(player, best);
            FaceTargetYaw(pc, player, best, gazeYawDeg, minDeltaDeg: 8f);
        }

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

    private static void TeleportToStandoff(RPawnPlayer player, RPawnVillain target)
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

    private void FaceTargetYaw(RPlayerControllerCombat pc, RPawnPlayer player,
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

    private void HandlePlayerHitReaction(RPawnPlayer player, RBMCombatManager manager,
        float gazeYawDeg, Vector3 gazeForward, long now)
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
            TriggerHitReaction(player, manager, attacker, fallbackHeading, gazeYawDeg, gazeForward, now);
            return;
        }

        if (healthDropped)
        {
            Actor? attacker = FindClosestAttacker(player, manager);
            TriggerHitReaction(player, manager, attacker, default, gazeYawDeg, gazeForward, now);
        }
    }

    private void TriggerHitReaction(RPawnPlayer player, RBMCombatManager manager,
        Actor? attacker, Vector3 fallbackHeading, float gazeYawDeg, Vector3 gazeForward, long now)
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
        FinishStickDodge(player, "interrupted by hit");

        if (attacker is not { IsValid: true })
            attacker = FindClosestAttacker(player, manager);

        Vector3 slideDir = default;
        if (attacker is { IsValid: true })
        {
            Vector3 toAttacker = attacker.Location - player.Location;
            toAttacker.Z = 0f;
            if (toAttacker.LengthSquared() > 1f)
                slideDir = -Vector3.Normalize(toAttacker);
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

    private static RPawnVillain? FindClosestAttacker(RPawnPlayer player, RBMCombatManager manager)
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

    private static void StepHitSlide(RPawnPlayer player, Vector3 dir, ref float remaining, float total, long dtMs)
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
    private static bool MoveHitSlideSafe(RPawnPlayer player, Vector3 dir, float totalDist)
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
    private bool UpdateBatclawSlam(RPlayerControllerCombat pc, RPawnPlayer player, RBMCombatManager manager,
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
            // If the player did not punch down before SlowMoSlam expired, drop the enemy onto the floor
            // disoriented (non-lethal knockdown) so they recover naturally via Arkham Knight's native AI.
            var timedOutVictim = batclawPhase == BatclawPhase.SlowMoSlam && now >= batclawPhaseEnds &&
                ValidBatclawTarget(batclawTarget) ? batclawTarget : null;
            ClearBatclaw(restoreTime: true);
            if (timedOutVictim != null)
            {
                Vector3 fallDir = timedOutVictim.Location - player.Location;
                fallDir.Z = 0f;
                fallDir = fallDir.LengthSquared() > 1f ? Vector3.Normalize(fallDir) : Vector3.UnitX;
                ImportedPosePreview.BlendToNative(timedOutVictim);
                var dropProfile = new ReactionProfile
                {
                    Reaction = "RDmgType_BatClawSlam",
                    KoReaction = "RDmgType_BatClawSlam",
                    Damage = 1f,
                    PushPower = 110f,
                    LiftPower = -220f,
                    AllowKo = false,
                    KeepStanding = false,
                };
                ApplyBatclawDamage(player, timedOutVictim, dropProfile, fallDir, pullDir: fallDir);
                Debug.Log("AKVR Batclaw SlowMoSlam expired -> enemy dropped disoriented to floor for native recovery");
            }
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
            if (GadgetPoseOverride.MuzzleRay(activeGun, out var mPos, out var mDir, out _))
            {
                // Tuck 6cm back into the barrel tip so fast VR hand movement never leaves a visible gap.
                rightMuzzle = mPos - mDir * BatclawMuzzleInsetUu;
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
                // Keep the real 3D Batclaw gun mesh + NATIVE UE3 HarpoonRope[0] locked straight from muzzle -> enemy chest!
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
                // Pure native UE3 steel rope ONLY (no custom texture cable) + on-gadget cyan Pull-Back arrow!
                CounterIndicators.SetBatclawVisual(true, showPullOnHand: true, rightMuzzle, victimChest, drawFallbackCable: false);

                // Hold the hooked enemy in place (1-to-1 Shadow: stunned on the spot, never backing away before yank).
                try
                {
                    if (victim.Velocity.X != 0f || victim.Velocity.Y != 0f)
                        victim.Velocity = new Vector3(0f, 0f, victim.Velocity.Z);
                    if (victim.Acceleration.X != 0f || victim.Acceleration.Y != 0f)
                        victim.Acceleration = new Vector3(0f, 0f, victim.Acceleration.Z);
                    Vector3 hookDrift = batclawHookOrigin - victim.Location;
                    hookDrift.Z = 0f;
                    if (hookDrift.LengthSquared() > 1f && hookDrift.LengthSquared() < 120f * 120f)
                        victim.Move(hookDrift);
                }
                catch (Exception) { }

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
                // Keep the native 3D UE3 steel rope taut & straight while reeling the enemy in!
                if (batclawGun is { IsValid: true } pullingGun)
                {
                    try { UpdateNativeBatclawRope(pullingGun, player, victim, rightMuzzle, victimChest); }
                    catch (Exception) { }
                }
                // Hide the cyan Pull-Back arrow on yank; never show any custom texture cable!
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
                        StartBatclawLunge(pc, player, manager, victim, side, gazeYawDeg, gazeForward, handWorld[side], now);
                        return true;
                    }
                }

                // 1-to-1 Arkham Shadow: when Success_Pull imported clip owns the pose, its authored footsteps carry
                // the enemy naturally forward; otherwise (non-thug / fallback), smoothly pull the capsule forward.
                Vector3 toPlayer = player.Location - victim.Location;
                toPlayer.Z = 0f;
                float dist = toPlayer.Length();
                float minStop = MathF.Max(180f, player.GetCollisionRadius() + victim.GetCollisionRadius() + 90f);
                bool pullWindowDone = now >= batclawPhaseEnds - 200;
                if (dist <= minStop || pullWindowDone)
                {
                    EnterBatclawMidAirPunch(pc, player, victim, gazeYawDeg, now);
                    return true;
                }
                if (!ImportedPosePreview.OwnsReactionPose(victim) && dist > 1f)
                {
                    float stopDist = MathF.Max(minStop, batclawPullStartDist - 260f);
                    if (dist > stopDist)
                    {
                        Vector3 dir = toPlayer / dist;
                        float step = MathF.Min(dist - stopDist, MathF.Max(1f, dtMs) * BatclawPullSpeedUuPerMs);
                        victim.Move(new Vector3(dir.X * step, dir.Y * step, 0f));
                    }
                }
                return true;
            }

            case BatclawPhase.MidAirPunch:
            {
                // Enemy has been pulled forward with the Arkham Shadow Punch-To Reticle on their chest!
                // Throwing a punch zip-lunges Batman right to them and triggers the Slow-Mo Hammer-Down Slam!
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
                        StartBatclawLunge(pc, player, manager, victim, side, gazeYawDeg, gazeForward, handWorld[side], now);
                        return true;
                    }
                }
                return true;
            }

            case BatclawPhase.Lunging:
            {
                focus = null;
                currentStep = default;
                CounterIndicators.SetBatclawVisual(false, false, default, default);
                if (EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch).DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);

                Vector3 delta = victim.Location - player.Location;
                delta.Z = 0f;
                float dist = delta.Length();
                float stop = MathF.Max(BatclawLungeStandoff, player.GetCollisionRadius() + victim.GetCollisionRadius() + 16f);
                if (dist <= stop + 16f)
                {
                    Vector3 handPos = handValid[batclawLungeHand] ? handWorld[batclawLungeHand] : eye + gazeForward * 50f;
                    ExecuteBatclawTeleportLaunch(pc, player, manager, victim, batclawLungeHand, gazeYawDeg, gazeForward, handPos, now);
                    return true;
                }

                Vector3 dir = delta / dist;
                float step = MathF.Min(dist - stop, dtMs * batclawLungeSpeedUuPerMs);
                MoveSafeChunks(player, dir, step, out float moved);
                float rem = MathF.Sqrt(HorizontalDistSq(player.Location, victim.Location));
                if (rem <= stop + 20f || moved < 2f)
                {
                    Vector3 handPos = handValid[batclawLungeHand] ? handWorld[batclawLungeHand] : eye + gazeForward * 50f;
                    ExecuteBatclawTeleportLaunch(pc, player, manager, victim, batclawLungeHand, gazeYawDeg, gazeForward, handPos, now);
                }
                return true;
            }

            case BatclawPhase.SlowMoSlam:
            {
                focus = victim;
                comboEnds = now + 1500;
                long slowMoAge = now - batclawSlowMoStartedAt;
                // Delay the Hammer-Down fist cue by ~180ms so the launch starburst flash clears cleanly first (1-to-1 Shadow).
                if (slowMoAge >= BatclawSlamCueDelayMs)
                {
                    if (currentStep.Prompt != StrikePrompt.HammerDown)
                    {
                        currentStep = new ComboPromptStep(StrikePrompt.HammerDown, StrikeZone.Head);
                        promptShownAt = now;
                    }
                }
                else
                {
                    currentStep = default;
                }
                CounterIndicators.SetBatclawVisual(false, false, default, default);
                // Keep other enemies circling naturally WITHOUT attacking or interrupting the slow-mo Hammer-Down Slam!
                var launchTuning = batclawLaunchProfile ?? EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch);
                if (launchTuning.DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);
                // Keep 1.0x speed during the initial ~240ms impact recoil (f00-f07), then ease smoothly into deep slow-mo
                // right as Followup_010_PunchTo enters its ultra-smooth 0.9deg/frame hang (f10-f48) — 1-to-1 Arkham Shadow!
                if (launchTuning.SlowMo < 0.99f && player.WorldInfo is { IsValid: true } wi)
                {
                    slowMoWorld = wi;
                    float targetSlowMo = launchTuning.SlowMo > 0.05f ? launchTuning.SlowMo : BatclawSlowMoScale;
                    if (slowMoAge < BatclawSlowMoDelayMs)
                    {
                        wi.TimeDilation = 1.0f;
                    }
                    else
                    {
                        float ramp = Math.Clamp((slowMoAge - BatclawSlowMoDelayMs) / (float)BatclawSlowMoRampMs, 0f, 1f);
                        wi.TimeDilation = 1.0f + (targetSlowMo - 1.0f) * ramp;
                    }
                }
                try
                {
                    if (batclawFlippedPawn == null)
                    {
                        if (victim.Physics != Actor.EPhysics.PHYS_None)
                            victim.SetPhysics(Actor.EPhysics.PHYS_None);
                        if (victim.bMovable)
                            victim.bMovable = false;
                        batclawFrozenPawn = victim;
                    }
                    if (victim.Velocity.LengthSquared() > 0.001f)
                        victim.Velocity = Vector3.Zero;
                    if (victim.Acceleration.LengthSquared() > 0.001f)
                        victim.Acceleration = Vector3.Zero;
                    // Hard world-space lock during SlowMoSlam so neither UE3 nor player encroachment can shake the enemy.
                    if ((batclawHangOrigin - victim.Location).LengthSquared() > 0.01f)
                    {
                        victim.bMovable = true;
                        victim.SetLocation(batclawHangOrigin);
                        victim.bMovable = false;
                    }
                    float yawDiff = victim.Rotation.Yaw * (MathF.PI / 180f) - batclawHangYawRad;
                    float yawErr = MathF.Abs(MathF.Atan2(MathF.Sin(yawDiff), MathF.Cos(yawDiff)));
                    if (yawErr > 0.002f)
                    {
                        victim.bMovable = true;
                        victim.SetYawRadians(batclawHangYawRad);
                        victim.bMovable = false;
                    }
                }
                catch (Exception) { }
                if (batclawFlippedPawn != null)
                    UpdateUpsideDownFloat(victim, now);
                if (slowMoAge >= 120L)
                {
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
                }
                return true;
            }
        }
        return false;
    }

    private void StartBatclawHook(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain target,
        Vector3 gazeForward, ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, long now)
    {
        batclawPhase = BatclawPhase.Hooked;
        batclawTarget = target;
        batclawHookOrigin = target.Location;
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
                PinBatclawProjectile(gun, chestPos);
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

        // Apply non-lethal standing chest-hooked recoil (play Shadow BatClaw_Intro directly when configured so
        // native RDmgType_ShockedStumble / RBMBehaviour_HitReaction never lingers into Pull or SlowMoSlam!).
        var hookProfile = EnemyReactionConfig.Get(ReactionGesture.BatclawHook);
        if (EnemyReactionConfig.AnimationFor(hookProfile, 0).IsSet)
        {
            try
            {
                if (target.CombatMove is { IsValid: true } activeMove) activeMove.ExitMove();
                target.Velocity = Vector3.Zero;
                target.Acceleration = Vector3.Zero;
                if (target.Health > 3)
                    target.Health = Math.Max(3, target.Health - (int)MathF.Ceiling(MathF.Max(1f, hookProfile.Damage)));
            }
            catch (Exception) { }
            EnemyAnimPlayer.Arm(target, hookProfile, 0, faceTarget: player);
            EnemyAnimPlayer.Commit(target);
        }
        else
        {
            ApplyBatclawDamage(player, target, hookProfile, -hookToPlayer, pullDir: hookToPlayer);
        }

        PulseHaptic(2u, 0.85f, 0.14f, 140f);
        Debug.Log($"AKVR Batclaw HOOKED target={target.Ptr} dist={MathF.Sqrt(HorizontalDistSq(player.Location, target.Location)):F0}uu");
    }

    private void BeginBatclawPull(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain victim, float pullSpeed, long now)
    {
        batclawPhase = BatclawPhase.Pulling;
        batclawPhaseEnds = now + 1150;
        batclawPullBlockedTicks = 0;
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
        var pullProfile = EnemyReactionConfig.Get(ReactionGesture.BatclawPull);
        if (EnemyReactionConfig.AnimationFor(pullProfile, 0).IsSet)
        {
            // Play Shadow's Success_Pull directly without triggering native RDmgType_ShockedStumble,
            // which otherwise shoves the enemy 2m backward against the pull and drops them into the floor on exit!
            try
            {
                if (victim.CombatMove is { IsValid: true } activeMove) activeMove.ExitMove();
                victim.Velocity = Vector3.Zero;
                victim.Acceleration = Vector3.Zero;
                if (victim.Health > 3)
                    victim.Health = Math.Max(3, victim.Health - (int)MathF.Ceiling(MathF.Max(1f, pullProfile.Damage)));
            }
            catch (Exception) { }
            EnemyAnimPlayer.Arm(victim, pullProfile, 0, faceTarget: player);
            EnemyAnimPlayer.Commit(victim);
        }
        else
        {
            ApplyBatclawDamage(player, victim, pullProfile, -towardPlayer, pullDir: towardPlayer);
        }

        PulseHaptic(2u, 1.0f, 0.22f, 95f);
        Debug.Log($"AKVR Batclaw PULL yanked speed={pullSpeed:F2}m/s dist={batclawPullStartDist:F0}uu");
    }

    private void EnterBatclawMidAirPunch(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain victim,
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

    private void StartBatclawLunge(RPlayerControllerCombat pc, RPawnPlayer player, RBMCombatManager manager,
        RPawnVillain victim, int handSide, float gazeYawDeg, Vector3 gazeForward, Vector3 handWorldPos, long now)
    {
        StowBatclawGunOnly();
        CounterIndicators.SetBatclawVisual(false, false, default, default);
        if (EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch).DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);

        Vector3 delta = victim.Location - player.Location;
        delta.Z = 0f;
        float dist = delta.Length();
        float stop = MathF.Max(BatclawLungeStandoff, player.GetCollisionRadius() + victim.GetCollisionRadius() + 16f);
        if (dist <= stop + 18f)
        {
            ExecuteBatclawTeleportLaunch(pc, player, manager, victim, handSide, gazeYawDeg, gazeForward, handWorldPos, now);
            return;
        }

        batclawPhase = BatclawPhase.Lunging;
        batclawLungeHand = handSide;
        batclawLungeSpeedUuPerMs = MathF.Max(BatclawLungeMinSpeedUuPerMs, (dist - stop) / BatclawLungeDurationMs);
        batclawPhaseEnds = now + 420;
        FaceTargetYaw(pc, player, victim, gazeYawDeg, minDeltaDeg: 8f);
        Debug.Log($"AKVR Batclaw zip-lunge start dist={dist:F0}uu stop={stop:F0}uu speed={batclawLungeSpeedUuPerMs:F2}uu/ms");
    }

    private void ExecuteBatclawTeleportLaunch(RPlayerControllerCombat pc, RPawnPlayer player, RBMCombatManager manager,
        RPawnVillain victim, int handSide, float gazeYawDeg, Vector3 gazeForward, Vector3 handWorldPos, long now)
    {
        StowBatclawGunOnly();
        CounterIndicators.SetBatclawVisual(false, false, default, default);
        var launch = EnemyReactionConfig.Get(ReactionGesture.BatclawLaunch);
        batclawLaunchProfile = launch;
        if (launch.DeferOthers) DeferOtherEnemyAttacks(manager, player, victim);

        // Ensure clean arm's-reach standoff & facing (1.20m) so enemy upper body & outstretched arms frame cleanly.
        Vector3 toEnemy = victim.Location - player.Location;
        toEnemy.Z = 0f;
        float dist = toEnemy.Length();
        float stop = MathF.Max(BatclawLungeStandoff, player.GetCollisionRadius() + victim.GetCollisionRadius() + 16f);
        if (dist > stop + 14f)
            MoveSafeChunks(player, toEnemy / dist, dist - stop, out _);
        FaceTargetYaw(pc, player, victim, gazeYawDeg, minDeltaDeg: 8f);

        Vector3 fwd = victim.Location - player.Location;
        fwd.Z = 0f;
        fwd = fwd.LengthSquared() > 1f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        FaceActorToward(victim, -fwd);
        Vector3 launchDir = Vector3.Normalize(fwd * 0.35f + Vector3.UnitZ * 0.94f);

        // Non-lethal launch punch: when an imported Shadow clip (Followup_010_PunchTo) owns the reaction,
        // play it directly with PHYS_None and zero native RBMBehaviour_HitReaction (RDmgType_ShockedStumble),
        // eliminating all per-frame UE3 capsule shove/rotation shaking while keeping full impact SFX, VFX & haptics!
        bool hasLaunchClip = EnemyReactionConfig.AnimationFor(launch, 0).IsSet;
        bool launchHead = launch.TargetBone != "Chest";
        Vector3 launchContact = ComputeContactPoint(victim, handWorldPos, hasHandWorld: true, isHead: launchHead);
        if (hasLaunchClip)
        {
            try
            {
                if (victim.CombatMove is { IsValid: true } activeMove) activeMove.ExitMove();
                victim.Velocity = Vector3.Zero;
                victim.Acceleration = Vector3.Zero;
                batclawSavedMovable = victim.bMovable;
                batclawSavedBlockActors = victim.bBlockActors;
                victim.SetCollision(victim.bCollideActors, false);
                victim.SetPhysics(Actor.EPhysics.PHYS_None);
                victim.bMovable = false;
                batclawFrozenPawn = victim;
                if (victim.Health > 3)
                    victim.Health = Math.Max(3, victim.Health - (int)MathF.Ceiling(MathF.Max(1f, launch.Damage)));
                player.PlaySound_Impact(
                    Villain: victim,
                    bIsStrike: true,
                    bFinishingBlow: false,
                    bIsHeadImpact: launchHead,
                    bIsPunch: true,
                    bIsStrong: true,
                    bIsBlocked: false,
                    bCanEmote: true,
                    bIsQuick: false,
                    bPlayerAttacked: false,
                    bForceEmote: false);
            }
            catch (Exception) { }
            EnemyAnimPlayer.Arm(victim, launch, 0, faceTarget: player);
            EnemyAnimPlayer.Commit(victim);
        }
        else if (!ApplyHit(pc, player, victim, handSide, launch, counter: false, critical: false, isSwing: false, isHead: launchHead,
            launch.Damage, allowKo: false, directionalThrow: false, applyLaunch: false, launchDir,
            launchContact, now, out _))
        {
            EnemyAnimPlayer.Arm(victim, launch, 0, faceTarget: player);
            EnemyAnimPlayer.Commit(victim);
        }
        // Always trigger the bold Arkham Shadow launch starburst VFX + tactile punch thump on contact!
        flash = launchContact;
        flashDir = launchDir;
        flashStartedAt = now;
        flashStyle = CounterIndicators.HitStyleCritical;
        PulseHaptic(handSide == 0 ? 1u : 2u, 0.95f, 0.20f, 110f);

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

        if (launch.SlowMo < 0.99f && player.WorldInfo is { IsValid: true } wi)
        {
            slowMoWorld = wi;
            wi.TimeDilation = 1.0f; // Stay at 1.0x for BatclawSlowMoDelayMs so f00-f07 recoil snaps cleanly before slow-mo hang
        }
        long floatMs = launch.FloatMs > 0f ? Math.Max(300L, (long)launch.FloatMs) : BatclawDefaultFloatMs;
        batclawHangOrigin = victim.Location;
        batclawHangYawRad = MathF.Atan2(-fwd.Y, -fwd.X);
        try
        {
            victim.Velocity = Vector3.Zero;
            victim.Acceleration = Vector3.Zero;
            victim.SetYawRadians(batclawHangYawRad);
            var desired = victim.DesiredRotation;
            desired.Yaw = batclawHangYawRad * (180f / MathF.PI);
            victim.DesiredRotation = desired;
            if (!wantsCustomFlip)
            {
                victim.SetPhysics(Actor.EPhysics.PHYS_None);
                batclawFrozenPawn = victim;
            }
        }
        catch (Exception) { }
        batclawPhase = BatclawPhase.SlowMoSlam;
        batclawPhaseEnds = now + floatMs;
        focus = victim;
        currentStep = default; // Hammer-Down cue pops in cleanly after BatclawSlamCueDelayMs (~180ms)
        promptShownAt = now;
        comboEnds = now + floatMs;
        Debug.Log($"AKVR Batclaw launch entered slow-motion slam window ({floatMs}ms); legacyMeshFlip={wantsCustomFlip}");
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
    private static void DeferOtherEnemyAttacks(RBMCombatManager manager, RPawnPlayer player, RPawnVillain victim)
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
    private static void SuppressAllEnemyAttacks(RBMCombatManager manager, RPawnPlayer player)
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

    private void ExecuteBatclawSlowMoSlam(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain victim,
        int handSide, float slamSpeed, Vector3 gazeForward, Vector3 handWorldPos, long now)
    {
        // Restore 1.0x time immediately on impact!
        ClearBatclaw(restoreTime: true);
        batclawCooldownUntil = now + 900;

        Vector3 fwd = new(gazeForward.X, gazeForward.Y, 0f);
        fwd = fwd.LengthSquared() > 0.001f ? Vector3.Normalize(fwd) : Vector3.UnitX;
        Vector3 slamDir = Vector3.Normalize(fwd * 0.25f - Vector3.UnitZ * 0.97f);

        // Restore walking physics & hit eligibility just before ApplyHit so DamagedBy ALWAYS accepts the Slow-Mo Slam finisher!
        try
        {
            victim.bCanBeHitInCombat = true;
            if (victim.Physics == Actor.EPhysics.PHYS_Falling)
                victim.SetPhysics(Actor.EPhysics.PHYS_Walking);
        }
        catch (Exception) { }

        // Massive Batclaw Slam finisher -> plays exact Arkham Shadow Batclaw_Followup_020_KDwn straight into the floor!
        var slam = EnemyReactionConfig.Get(ReactionGesture.BatclawSlowMoSlam);
        bool slamHead = slam.TargetBone != "Chest";
        if (!ApplyHit(pc, player, victim, handSide, slam, counter: false, critical: true, isSwing: false, isHead: slamHead,
            slam.Damage, allowKo: slam.AllowKo && !slam.KeepStanding, directionalThrow: true, applyLaunch: true, slamDir,
            ComputeContactPoint(victim, handWorldPos, hasHandWorld: true, isHead: slamHead), now, out _))
        {
            EnemyAnimPlayer.Arm(victim, slam, 0, faceTarget: player);
            EnemyAnimPlayer.Commit(victim);
        }
        PulseHaptic(3u, 1.0f, 0.75f, 60f);

        focus = null;
        currentStep = default;
        comboStep = 0;
        inBeatdown = false;
        Debug.Log($"AKVR Batclaw SLOW-MO SLAM FINISHER landed speed={slamSpeed:F2}m/s!");
    }

    // Non-lethal Batclaw hook / pull reaction (always keeps the enemy alive for the follow-up launch).
    private static void ApplyBatclawDamage(RPawnPlayer player, RPawnVillain enemy, ReactionProfile profile,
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
            var result = enemy.DamagedBy(hit);
            if (result == RPawnCombat.DamageResult.DMG_Hit && System.Enum.TryParse<ReactionGesture>(profile.Gesture,out var gesture))
                BatmanGestureAnimation.Play(player,gesture);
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
        if (batclawFrozenPawn is { IsValid: true } frozenPawn)
        {
            try
            {
                frozenPawn.bMovable = batclawSavedMovable;
                frozenPawn.SetCollision(frozenPawn.bCollideActors, batclawSavedBlockActors);
                if (frozenPawn.Physics == Actor.EPhysics.PHYS_None)
                    frozenPawn.SetPhysics(Actor.EPhysics.PHYS_Walking);
            }
            catch (Exception) { }
        }
        batclawFrozenPawn = null;
        batclawSavedMovable = true;
        batclawSavedBlockActors = true;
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

    private bool UpdateNativeBatclawRope(RHarpoonGun gun, RPawnPlayer player, RPawnVillain victim,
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
            PinBatclawProjectile(gun, victimChest);

            // Force native RSimpleRopeComponent to a SINGLE straight taut segment (RopeSectionLength > span => 2 endpoints,
            // zero intermediate sag nodes, zero spline curve, exact span length with zero slack!).
            float span = MathF.Max(Vector3.Distance(muzzleWorld, victimChest), 20f);
            float singleSection = MathF.Max(span * 1.5f, 1500f);
            bool needInit = !batclawRopeStraightened || !rope.GetIsRopeInitialised();
            if (needInit)
            {
                // Finish projectile flight & clear native curved rope BEFORE configuring & attaching our straight ends.
                try { gun.ProjectileReachedDest(0); } catch (Exception) { }
                try { rope.FinaliseRope(); } catch (Exception) { }
                try { rope.DetachRopeEnd1(); } catch (Exception) { }
                try { rope.DetachRopeEnd2(); } catch (Exception) { }
            }
            rope.SetNoCollisions();
            rope.RopeSplinePath = null;
            rope.bEnableRopeSpooling = false;
            rope.SpoolEffectStength = 0f;
            rope.RopeSphereWeight = 0f;
            rope.RopeStretch = 0f;
            rope.RopeRenderStartPos = 0f;
            rope.AutoRopeLengthCanOnlyShorten = false;
            rope.EnforceMinLength = false;
            rope.EnforceLengthUsingSpring = false;
            rope.HasConstraint = false;
            rope.AutoRopeLengthSlackRatio = 0f;
            rope.AutoRopeLengthMinLength = 10f;
            rope.AutoRopeLengthMaxLength = singleSection;
            rope.RopeLengthControlType = RRopeComponentBase.ERopeLengthControlType.ROPELENGTHCONTROLTYPE_ContinuousAutoLength;
            try { rope.StopCurrentRopeLengthChange(); } catch (Exception) { }
            rope.RopeLength = span;
            rope.RopeSectionLength = singleSection;
            // Attach both ends in pure world space (actor=null, component=null) so UE3 never rotates muzzleWorld
            // through player.Mesh's yaw offset (which caused e1Err=215uu sideways pull!). Updated every tick!
            rope.AttachRopeEnd1WorldSpace(null!, muzzleWorld, default, null!, 0f);
            rope.AttachRopeEnd2WorldSpace(null!, victimChest, default, null!, 0f);
            if (needInit)
            {
                rope.InitialiseRope();
                batclawRopeStraightened = true;
                try
                {
                    var e1 = rope.GetWorldSpaceEnd1AttachPos();
                    var e2 = rope.GetWorldSpaceEnd2AttachPos();
                    Debug.Log($"AKVR Batclaw rope init span={span:F0}uu ropeLen={rope.RopeLength:F0}uu endDist={rope.CalculateDistanceBetweenRopeEnds():F0}uu e1Err={Vector3.Distance(e1, muzzleWorld):F1}uu e2Err={Vector3.Distance(e2, victimChest):F1}uu");
                }
                catch (Exception) { }
            }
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

    private static void PinBatclawProjectile(RHarpoonGun gun, Vector3 victimChest)
    {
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

    private static RHarpoonGun? FindHarpoonGun(RPawnPlayer player)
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

    private static RPawnVillain? FindBatclawTarget(RPawnPlayer player, RBMCombatManager manager,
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
