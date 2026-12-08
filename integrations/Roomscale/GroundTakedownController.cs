#nullable enable
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Implements Arkham Shadow's combat Ground Takedown (BsAI_GroundTakedown_04) and fixes
// Arkham Knight's floor-stunned knockdown window so eligible enemies settle visibly on the floor,
// stay strikeable long enough to engage, remain grounded during the paired sequence, and
// recover cleanly on timeout or interruption.
[Script]
public sealed unsafe class GroundTakedownController : Script
{
    // --- Tunable acquisition, approach, and timing defaults ---
    internal static float MaxApproachRangeUu = 750f;
    internal static float MaxLockOnAngleDeg = 34f;
    internal static float MaxVerticalDeltaUu = 240f;
    internal static float ApproachSpeedUuPerMs = 2.6f;
    internal static long ApproachMaxDurationMs = 760;
    internal static long KoFollowThroughMs = 380;
    internal static long RiseOutDurationMs = 360;
    internal static long CooldownAfterReleaseMs = 450;
    internal static float EnemyClipBlendSeconds = 0.03f;

    // --- Clean C# events for layering future VR-native feedback or mechanics ---
    internal static event Action<RPawnVillain, string>? OnEnemyFloored;
    internal static event Action<RPawnVillain>? OnGroundTakedownStarted;
    internal static event Action<RPawnVillain, int, int>? OnGroundHitAccepted; // (enemy, hitIndex 1..5, remaining)
    internal static event Action<RPawnVillain>? OnDualHammerResolved;
    internal static event Action<RPawnVillain?, string>? OnGroundTakedownEnded;

    private static readonly FName PelvisBone = new("Bip01_Pelvis");
    private static readonly FName HeadBone = new("Bip01_Head");
    private static readonly FName Spine2Bone = new("Bip01_Spine2");

    private static readonly GroundTakedownMath.GroundedWindowTracker Windows = new();
    private static GroundTakedownController? _instance;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    private static delegate* unmanaged<nint, float, void> _publishCrouchDrop;
    private static bool _nativeBound;

    private static void EnsureNativeBound()
    {
        if (_nativeBound) return;
        nint module = GetModuleHandleW("dinput8Hooked.dll");
        if (module == 0) module = GetModuleHandleW("dinput8.dll");
        if (module == 0) return;
        _nativeBound = true;
        _publishCrouchDrop = (delegate* unmanaged<nint, float, void>)GetProcAddress(module, "akvr_combat_crouch_drop_v1");
    }

    private static void PublishCrouchDrop(nint pawnPtr, float dropCm)
    {
        EnsureNativeBound();
        if (_publishCrouchDrop != null) _publishCrouchDrop(pawnPtr, dropCm);
    }

    internal static GroundTakedownController Instance => _instance ??= new GroundTakedownController();
    internal static bool IsActive => _instance is { _phase: not GroundTakedownPhase.Idle };
    internal static bool IsApproaching => _instance is { _phase: GroundTakedownPhase.Approaching };
    internal static bool IsEngaged => _instance is { _phase: GroundTakedownPhase.MultiPunch or GroundTakedownPhase.DualHammer or GroundTakedownPhase.KoFinish };
    internal static nint LockedEnemyPtr => _instance is { _phase: not GroundTakedownPhase.Idle, _target: { IsValid: true } t } ? t.Ptr : 0;
    internal static nint KoSettlingEnemyPtr => _instance is { _koSettlingTarget: { IsValid: true } s } ? s.Ptr : 0;
    internal static bool IsLockedEnemy(nint pawnPtr) => pawnPtr != 0 && (pawnPtr == LockedEnemyPtr || pawnPtr == KoSettlingEnemyPtr);
    internal static RPawnVillain? FloorReticleTarget => _instance?._floorGazeTarget;

    // Live indicator state read by CounterIndicators
    internal static GroundTakedownPhase CurrentPhase => _instance?._phase ?? GroundTakedownPhase.Idle;
    internal static RPawnVillain? ActiveTarget => _instance?._target;
    internal static int RemainingHits => _instance?._remainingHits ?? 0;
    internal static bool MultiPromptVisible => _instance is { _phase: GroundTakedownPhase.MultiPunch } inst &&
        Environment.TickCount64 >= inst._promptVisibleAt;
    internal static long PromptShownAt => _instance?._promptShownAt ?? 0;
    internal static long LastHitAt => _instance?._lastHitAt ?? 0;
    internal static bool LeftHammerLatched => _instance is { _phase: GroundTakedownPhase.DualHammer } inst && inst._hammerPair.LeftLatched;
    internal static bool RightHammerLatched => _instance is { _phase: GroundTakedownPhase.DualHammer } inst && inst._hammerPair.RightLatched;
    internal static Vector3 ActiveComboForward => _instance?._playerForward ?? Vector3.UnitX;
    internal static Vector3 ActiveComboRight => _instance?._playerRight ?? Vector3.UnitY;

    internal delegate bool MoveSafeDelegate(RPawnPlayer player, Vector3 dir, float totalDist, out float movedTotal);

    private GroundTakedownPhase _phase;
    private RPawnVillain? _floorGazeTarget;
    private RPawnVillain? _target;
    private RPawnPlayer? _ownerPawn;
    private nint _ownerPawnPtr;
    private int _playerHealthAtStart;
    private long _sequenceStartedAt;
    private long _approachStartedAt;
    private long _approachDurationMs;
    private long _approachUntil;
    private Vector3 _approachStartPos;
    private long _contactAt;
    private long _promptVisibleAt;
    private long _promptShownAt;
    private long _lastHitAt;
    private long _stepDeadline;
    private long _phaseEndsAt;
    private long _cooldownUntil;
    private int _hitsAccepted;
    private int _remainingHits;
    private int _entryHand;
    private float _entrySpeed;
    private bool _koResolved;
    private bool _savedEnemyMovable = true;
    private bool _savedEnemyBlockActors = true;
    private bool _savedEnemyCollideActors = true;
    private bool _savedEnemyCollideWorld = true;
    private bool _savedEnemyLockLocation;
    private bool _savedEnemyNoEncroach;
    private bool _savedEnemyForceRagdollTrans;
    private bool _savedEnemySyncActorToRoot;
    private float _savedEnemyAnimRate = 1f;
    private float _savedCapsuleHalfHeight = 88f;
    private Vector3 _savedEnemyMeshTrans;
    private RSkeletalMeshComponent_Export.ERootMotionMode _savedRootMotionMode;
    private SkeletalMeshComponent.ERootMotionRotationMode _savedRootMotionRotMode;
    private bool _savedEnableRagdollSupport = true;
    private bool _savedAnimTickDisabled;
    private bool _enemyLockSaved;
    private bool _loggedPostLockCheck;
    private bool _loggedPostLock900;
    private float _maxPreSnapDriftCm;
    private float _maxPreSnapYawDeg;
    private RPawnVillain? _koSettlingTarget;
    private long _koSettlingUntil;
    private Vector3 _koSettlingAnchor;
    private float _koSettlingYawDeg;
    private float _koSettlingCapsuleHalfH = 88f;
    private Vector3 _enemyFloorAnchor;
    private Vector3 _enemyPawnAnchor;
    private Vector3 _approachGoal;
    private Vector3 _playerForward = Vector3.UnitX;
    private Vector3 _playerRight = Vector3.UnitY;
    private float _enemyPawnYawDeg;
    private float _playerYawDeg;
    private readonly GroundTakedownMath.GroundPunchTracker[] _punchTrackers = new GroundTakedownMath.GroundPunchTracker[2];
    private readonly GroundTakedownMath.GroundPunchTracker[] _entryTrackers = new GroundTakedownMath.GroundPunchTracker[2];
    private GroundTakedownMath.HammerPairTracker _hammerPair = new();

    public override void Main()
    {
        if (_instance == null || _instance._phase == GroundTakedownPhase.Idle) _instance = this;
        ShadowEnemyAi.IsEnemyGrounded = IsLockedEnemy;
        ShadowEnemyAi.IsPlayerGroundTakedown = static () => IsActive;
        EnsureNativeBound();
    }

    public override void OnLoad()
    {
        if (_instance == null || _instance._phase == GroundTakedownPhase.Idle) _instance = this;
        ShadowEnemyAi.IsEnemyGrounded = IsLockedEnemy;
        ShadowEnemyAi.IsPlayerGroundTakedown = static () => IsActive;
        EnsureNativeBound();
    }

    public override void OnEnterMenu() => ResetAll();
    public override void OnEnterGame() => ResetAll();
    public override void OnUnload()
    {
        ResetAll();
        ShadowEnemyAi.IsEnemyGrounded = null;
        ShadowEnemyAi.IsPlayerGroundTakedown = null;
        if (_instance == this) _instance = null;
    }

    internal static void ResetAll()
    {
        if (_instance is { _koSettlingTarget: { IsValid: true } settling })
            _instance.FinishKoSettling(settling);
        _instance?.AbortInternal("reset", restoreEnemyRecovery: false, pulseHaptic: null);
        Windows.Clear();
    }

    // ==================== REQUIREMENT 1: GROUNDED WINDOW & RECOVERY HOOKS ====================

    internal static bool IsEligibleGroundEnemyType(RPawnVillain? enemy)
    {
        if (enemy is not { IsValid: true, bDeleteMe: false, Health: > 0, bHostile: true, bIsValidCombatant: true })
            return false;
        if (!enemy.bCanBeTakenDownOnFloor) return false;
        if (enemy.IsBoss()) return false;
        if (enemy is RPawnVillainNinjaBase or RPawnVillainRiddlerMechSuitBase or RPawnVillainThug_SuicideRobotBase)
            return false;
        if (EnemyAnimPlayer.IsKoPending(enemy)) return false;
        return true;
    }

    internal static bool IsEligibleKnockdownReaction(Class? dmgType)
    {
        if (dmgType is not { IsValid: true }) return false;
        string name = dmgType.Name.ToString();
        return name is
            "RDmgType_KnockBack" or "RDmgType_BigHit" or "RDmgType_BatClawSlam" or
            "RDmgType_BatClawSlamSuper" or "RDmgType_AirStrike" or "RDmgType_AirStrikeEnd" or
            "RDmgType_AirStrikeEndHigh" or "RDmgType_Counter" or "RDmgType_CriticalCounter" or
            "RDmgType_SwingKick" or "RDmgType_StrikeFloor" or "RDmgType_Ragdoll" or
            "RDmgType_SuperStunFinal";
    }

    internal static bool IsEligibleKnockdownGesture(ReactionGesture gesture) => gesture is
        ReactionGesture.FlurryFinisher or ReactionGesture.SwingLeft or ReactionGesture.SwingRight or
        ReactionGesture.Uppercut or ReactionGesture.HammerDown or
        ReactionGesture.DiagUpRight or ReactionGesture.DiagUpLeft or
        ReactionGesture.DiagDownRight or ReactionGesture.DiagDownLeft or
        ReactionGesture.ParryKnockdown or ReactionGesture.BatclawSlowMoSlam or
        ReactionGesture.AerialVaultPunch;

    // Called from MotionCombat.ApplyHit when a non-lethal eligible knockdown lands.
    internal static void RegisterKnockdown(RPawnVillain enemy, string reactionLabel, long now)
    {
        if (!IsEligibleGroundEnemyType(enemy)) return;
        float stun = Math.Clamp(CombatTuning.Current.GroundKnockdownStunSeconds, 1.5f, 10.0f);
        Windows.RecordKnockdown(enemy.Ptr, now, stun, reactionLabel);
        Debug.Log($"AKVR GT: knockdown enemy={enemy.Ptr} reaction={reactionLabel} targetStun={stun:F2}s");
    }

    // Called by ImportedPosePreview when a non-lethal imported Shadow knockdown clip lands on the floor.
    // Smoothly transfers the landed skeleton into Knight's native floor-stunned ragdoll state (IsFloorStrikeable = true)
    // with zero extra launch velocity so the enemy settles visibly in place and stays strikeable!
    internal static void TransitionLandedClipToFloorRagdoll(RPawnVillain enemy, RPawnPlayer attacker)
    {
        if (!IsEligibleGroundEnemyType(enemy) || IsLockedEnemy(enemy.Ptr)) return;
        long now = Environment.TickCount64;
        float stun = Math.Clamp(CombatTuning.Current.GroundKnockdownStunSeconds, 1.5f, 10.0f);
        if (!Windows.TryGet(enemy.Ptr, out _))
            Windows.RecordKnockdown(enemy.Ptr, now, stun, "imported_knockdown");
        try
        {
            if (enemy.CombatMove is { IsValid: true } activeMove) activeMove.ExitMove();
            enemy.Velocity = Vector3.Zero;
            enemy.Acceleration = Vector3.Zero;
            var dmg = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
            dmg.Attacker = attacker;
            dmg.DamageType = RDmgType_KnockBack.StaticClass();
            dmg.DamageAmount = 0f;
            dmg.StunTime = stun;
            dmg.Impulse = Vector3.Zero;
            dmg.HitReactionHeading = Vector3.Zero;
            dmg.bHeavyHit = false;
            dmg.bCritical = false;
            dmg.bCanBeBlocked = false;
            dmg.bIgnoreBatmanAttackMove = true;
            dmg.bWillKnockOverOtherPawns = false;
            dmg.bDampRagdollOnTakedown = true;
            enemy.PlayRagdoll(dmg, RGameInfo.RagdollStunType.RAGSTUN_Generic, bKill: false);
            if (enemy.Mesh is { IsValid: true } mesh)
            {
                mesh.SetRBLinearVelocity(Vector3.Zero);
                mesh.SetRBAngularVelocity(Vector3.Zero);
            }
            Windows.MarkFloorSettled(enemy.Ptr, now);
            OnEnemyFloored?.Invoke(enemy, "imported_knockdown");
            Debug.Log($"AKVR GT: floor_settled enemy={enemy.Ptr} fromClip=true stun={stun:F2}s physics={enemy.Physics} floorStrikeable={enemy.IsFloorStrikeable()}");
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR GT: floor ragdoll handoff failed: {error.Message}");
        }
    }

    // Note: BmSDK's RedirectManager marshals parameters via MakeGenericMethod and throws
    // ArgumentException on by-ref/out parameters (e.g. ModifyRagdollGetupTime's `out float`).
    // Keep all [Redirect] hooks strictly by-value, and tune RBMBehaviour_Ragdoll.GetupTimer
    // directly in TickFloorWindows instead.

    [Redirect(typeof(RPawnCombat), nameof(RPawnCombat.ShouldGetUpWhenHitFloor))]
    private static bool RedirectShouldGetUpWhenHitFloor(RPawnCombat self)
    {
        try
        {
            if (MotionCombat.Enabled && self is RPawnVillain villain &&
                Windows.ShouldHoldOnFloor(villain.Ptr, Environment.TickCount64, out _))
                return false;
        }
        catch (Exception) { }
        return self.ShouldGetUpWhenHitFloor();
    }

    [Redirect(typeof(RPawnCombat), nameof(RPawnCombat.ShouldSpeedUpGetUp))]
    private static bool RedirectShouldSpeedUpGetUp(RPawnCombat self)
    {
        try
        {
            if (MotionCombat.Enabled && self is RPawnVillain villain &&
                Windows.ShouldHoldOnFloor(villain.Ptr, Environment.TickCount64, out _))
                return false;
        }
        catch (Exception) { }
        return self.ShouldSpeedUpGetUp();
    }

    [Redirect(typeof(RPawnCombat), nameof(RPawnCombat.GetUpAfterHitFloorDelay))]
    private static float RedirectGetUpAfterHitFloorDelay(RPawnCombat self)
    {
        float delay = self.GetUpAfterHitFloorDelay();
        try
        {
            if (MotionCombat.Enabled && self is RPawnVillain villain &&
                Windows.ShouldHoldOnFloor(villain.Ptr, Environment.TickCount64, out float remaining))
                return MathF.Max(delay, remaining);
        }
        catch (Exception) { }
        return delay;
    }

    // Freeze native ragdoll & AI behaviour ticks ONLY for the enemy actively locked in our paired
    // Ground Takedown so RBMBehaviour_Ragdoll cannot drag/spin the pawn away from the floor anchor.
    // Normal AI and ragdoll ticking resumes automatically the instant IsLockedEnemy becomes false.
    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.TickRagdollState))]
    private static void RedirectTickRagdollState(RPawnVillain self, float DeltaTime)
    {
        if (IsLockedEnemy(self.Ptr)) return;
        self.TickRagdollState(DeltaTime);
    }

    [Redirect(typeof(RBMAIController), nameof(RBMAIController.TickBehaviour))]
    private static void RedirectAiTickBehaviour(RBMAIController self, float DeltaTime)
    {
        try
        {
            if (self.Pawn is { IsValid: true } pawn && IsLockedEnemy(pawn.Ptr)) return;
        }
        catch (Exception) { }
        self.TickBehaviour(DeltaTime);
    }

    [Redirect(typeof(RBMAIController), nameof(RBMAIController.TickBehaviourState))]
    private static void RedirectAiTickBehaviourState(RBMAIController self, float DeltaTime)
    {
        try
        {
            if (self.Pawn is { IsValid: true } pawn && IsLockedEnemy(pawn.Ptr)) return;
        }
        catch (Exception) { }
        self.TickBehaviourState(DeltaTime);
    }

    [Redirect(typeof(RBMBehaviour), nameof(RBMBehaviour.Tick))]
    private static void RedirectBehaviourTick(RBMBehaviour self, float DeltaTime)
    {
        try
        {
            if (self.HostPawn is { IsValid: true } host && IsLockedEnemy(host.Ptr)) return;
            if (self.Villain is { IsValid: true } villain && IsLockedEnemy(villain.Ptr)) return;
        }
        catch (Exception) { }
        self.Tick(DeltaTime);
    }

    // ==================== FLOOR TARGET SELECTION & ENTRY PUNCH ====================

    internal static bool IsFloorEligibleTarget(RPawnVillain? enemy)
    {
        if (!IsEligibleGroundEnemyType(enemy)) return false;
        return enemy!.IsFloorStrikeable();
    }

    internal static Vector3 SampleEnemyChestWorld(RPawnVillain enemy)
    {
        if (enemy.Mesh is { IsValid: true } mesh)
        {
            try
            {
                Vector3 spine = mesh.GetBoneLocation(Spine2Bone, 0);
                if (IsFinite(spine) && spine.LengthSquared() > 1f)
                    return spine + GroundTakedownMath.UpperChestSamplingOffsetUu;
                Vector3 pelvis = mesh.GetBoneLocation(PelvisBone, 0);
                if (IsFinite(pelvis) && pelvis.LengthSquared() > 1f)
                    return pelvis + GroundTakedownMath.UpperChestSamplingOffsetUu;
            }
            catch (Exception) { }
        }
        return enemy.Location + GroundTakedownMath.UpperChestSamplingOffsetUu;
    }

    internal static Vector3 SampleEnemyHeadWorld(RPawnVillain enemy)
    {
        bool isActiveTarget = _instance is { _phase: not GroundTakedownPhase.Idle, _target: { IsValid: true } active } &&
            active.Ptr == enemy.Ptr;
        Vector3 fallback = isActiveTarget
            ? _instance!._enemyFloorAnchor + _instance!._playerForward * 64f + Vector3.UnitZ * 38f
            : enemy.Location + Vector3.UnitZ * 32f;
        if (enemy.Mesh is { IsValid: true } mesh)
        {
            try
            {
                Vector3 head = mesh.GetBoneLocation(HeadBone, 0);
                if (IsFinite(head) && head.LengthSquared() > 1f)
                {
                    if (!isActiveTarget) return head;
                    float anchorZ = _instance!._enemyFloorAnchor.Z;
                    if (HorizontalDistSq(head, _instance!._enemyFloorAnchor) <= 130f * 130f &&
                        head.Z >= anchorZ - 20f && head.Z <= anchorZ + 110f)
                        return head;
                }
            }
            catch (Exception) { }
        }
        return fallback;
    }

    private static Vector3 SampleEnemyPelvisWorld(RPawnVillain enemy)
    {
        if (enemy.Mesh is { IsValid: true } mesh)
        {
            try
            {
                Vector3 pelvis = mesh.GetBoneLocation(PelvisBone, 0);
                if (IsFinite(pelvis) && pelvis.LengthSquared() > 1f)
                    return pelvis;
            }
            catch (Exception) { }
        }
        return enemy.Location;
    }

    private static RBMBehaviour_Ragdoll? FindRagdollBehaviour(RPawnVillain enemy)
    {
        try
        {
            if (enemy.Controller is RBMAIController { IsValid: true } ai)
                return ai.GetBehaviourOfClass(RBMBehaviour_Ragdoll.StaticClass()) as RBMBehaviour_Ragdoll;
        }
        catch (Exception) { }
        return null;
    }

    internal void TickFloorWindows(RBMCombatManager manager, long now)
    {
        TickKoSettling(now);
        Windows.Prune(now);
        var list = manager.UniqueCombatantList;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 }) continue;
            if (IsLockedEnemy(enemy.Ptr)) continue;

            if (!Windows.TryGet(enemy.Ptr, out var entry))
            {
                // Catch native knockdowns (e.g. counter/batarang/environmental knockdowns not initiated through MotionCombat.ApplyHit)
                // without needing an out-parameter [Redirect] on ModifyRagdollGetupTime.
                if (IsEligibleGroundEnemyType(enemy) &&
                    (enemy.IsFloorStrikeable() ||
                     (enemy.Physics == Actor.EPhysics.PHYS_RigidBody &&
                      FindRagdollBehaviour(enemy) is { IsValid: true, bStartedGetUp: false })))
                {
                    float targetStun = Math.Clamp(CombatTuning.Current.GroundKnockdownStunSeconds, 1.5f, 10.0f);
                    Windows.RecordKnockdown(enemy.Ptr, now, targetStun, "native_knockdown");
                    Windows.TryGet(enemy.Ptr, out entry);
                    Debug.Log($"AKVR GT: native_knockdown_tuned enemy={enemy.Ptr} stun={targetStun:F2}s");
                }
                else
                {
                    continue;
                }
            }

            if (enemy.IsFloorStrikeable())
            {
                if (Windows.MarkFloorEligible(enemy.Ptr, now, out long elapsedMs))
                {
                    Debug.Log($"AKVR GT: floor_eligible enemy={enemy.Ptr} afterKnockdownMs={elapsedMs} reaction={entry.SourceReaction} targetStun={entry.TargetStunSeconds:F2}s");
                }
                if (Windows.ShouldHoldOnFloor(enemy.Ptr, now, out float rem))
                {
                    var ragdoll = FindRagdollBehaviour(enemy);
                    if (ragdoll is { IsValid: true, bStartedGetUp: false } && ragdoll.GetupTimer < rem)
                        ragdoll.GetupTimer = rem;
                }
            }
            else if (entry.FloorSettledAt == 0 && enemy.Physics == Actor.EPhysics.PHYS_RigidBody && enemy.IsRagdollAtRest())
            {
                Windows.MarkFloorSettled(enemy.Ptr, now);
            }
            else if (!entry.LockedForTakedown &&
                     enemy.Physics == Actor.EPhysics.PHYS_Walking &&
                     now >= entry.ExtendUntil &&
                     now - entry.KnockdownAt > 1200L)
            {
                // Enemy has stood back up cleanly; allow future knockdowns of this enemy to be tuned again.
                Windows.Remove(enemy.Ptr);
            }
        }
    }

    internal static RPawnVillain? FindFloorGazeTarget(RPawnPlayer player, RBMCombatManager manager,
        Vector3 eye, Vector3 gazeForward)
    {
        var list = manager.UniqueCombatantList;
        RPawnVillain? best = null;
        float bestScore = float.PositiveInfinity;
        for (int i = 0; i < list.Count; ++i)
        {
            var enemy = list[i].Pawn;
            if (!IsFloorEligibleTarget(enemy)) continue;
            Vector3 chest = SampleEnemyChestWorld(enemy!);
            float score = FreeflowContact.ScoreGazeTarget(eye, gazeForward, chest, MaxApproachRangeUu, MaxLockOnAngleDeg, MaxVerticalDeltaUu);
            if (score >= bestScore) continue;
            // Trace slightly above chest (+18 cm) so street curbs or overlapping ragdoll limbs never falsely block LOS.
            if (!player.FastTrace(chest + Vector3.UnitZ * 18f, eye)) continue;
            bestScore = score;
            best = enemy;
        }
        return best;
    }

    private static bool ShouldPreferFloorOverStanding(Vector3 eye, Vector3 gazeForward, Vector3 floorChest, RPawnVillain? standingEnemy)
    {
        if (standingEnemy is not { IsValid: true, bDeleteMe: false, Health: > 0 }) return true;
        float fwdLenSq = gazeForward.LengthSquared();
        if (!float.IsFinite(fwdLenSq) || fwdLenSq < 0.25f) return true;
        Vector3 fwd = gazeForward / MathF.Sqrt(fwdLenSq);
        Vector3 toFloor = floorChest - eye;
        Vector3 toStand = (standingEnemy.Location + Vector3.UnitZ * 42f) - eye;
        float floorDistSq = toFloor.LengthSquared();
        float standDistSq = toStand.LengthSquared();
        if (floorDistSq < 1f || standDistSq < 1f) return true;
        float floorCos = Vector3.Dot(fwd, toFloor / MathF.Sqrt(floorDistSq));
        float standCos = Vector3.Dot(fwd, toStand / MathF.Sqrt(standDistSq));
        // If aiming more directly at the floored enemy, or looking downward (>10 deg) at a floored enemy
        // with a standing enemy behind/further away, floor takedown takes priority cleanly.
        if (floorCos >= standCos - 0.02f) return true;
        if (fwd.Z < -0.18f && floorCos >= 0.85f && standDistSq >= floorDistSq * 0.75f) return true;
        return false;
    }

    // Updates grounded target selection and detects an initiating entry punch toward an eligible floor enemy.
    // Returns true if Ground Takedown started (Approach phase begun).
    internal bool UpdateSearching(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain? standingGazeTarget,
        RPawnVillain? standingFocusTarget,
        Vector3 eye,
        Vector3 gazeForward,
        ReadOnlySpan<bool> handValid,
        ReadOnlySpan<bool> handFist,
        ReadOnlySpan<Vector3> handLocal,
        bool suppressed,
        long now,
        double seconds,
        Action<uint, float, float, float> pulseHaptic)
    {
        _instance = this;
        TickFloorWindows(manager, now);
        _floorGazeTarget = null;

        if (suppressed || _phase != GroundTakedownPhase.Idle || now < _cooldownUntil ||
            player.CombatMove != null || player.CurrentSpecialMove != null)
        {
            _entryTrackers[0].Reset();
            _entryTrackers[1].Reset();
            return false;
        }

        var candidate = FindFloorGazeTarget(player, manager, eye, gazeForward);
        if (candidate == null)
        {
            _entryTrackers[0].Reset();
            _entryTrackers[1].Reset();
            return false;
        }

        Vector3 chestWorld = SampleEnemyChestWorld(candidate);
        // Only yield to a standing enemy when the player is actually aiming more directly at that standing enemy!
        if (!ShouldPreferFloorOverStanding(eye, gazeForward, chestWorld, standingGazeTarget) ||
            (standingFocusTarget != null && standingFocusTarget.Ptr != standingGazeTarget?.Ptr &&
             !ShouldPreferFloorOverStanding(eye, gazeForward, chestWorld, standingFocusTarget)))
        {
            _entryTrackers[0].Reset();
            _entryTrackers[1].Reset();
            return false;
        }

        _floorGazeTarget = candidate;

        // Blend 3D strike axis between eye->chest and HMD forward so both straight-forward and angled-down
        // entry punches toward the downed enemy register reliably without losing cosine speed projection.
        Vector3 toChestLocal = WorldOffsetToHmdLocal(chestWorld - eye, gazeForward);
        Vector3 chestDir = toChestLocal.LengthSquared() > 1f
            ? Vector3.Normalize(toChestLocal)
            : Vector3.Normalize(new Vector3(0.85f, 0f, -0.52f));
        Vector3 blended = chestDir + Vector3.UnitX * 0.55f;
        Vector3 strikeAxis = blended.LengthSquared() > 0.01f ? Vector3.Normalize(blended) : Vector3.UnitX;

        var tuning = CombatTuning.Current;
        float minSpeed = MathF.Max(0.75f, tuning.GroundTakedownMinSpeed);
        float minTravel = MathF.Max(0.06f, tuning.GroundTakedownMinTravel);

        for (int side = 0; side < 2; ++side)
        {
            if (!_entryTrackers[side].Sample(handValid[side], handFist[side], handLocal[side], strikeAxis,
                now, seconds, minSpeed, minTravel, 280L, out float speed))
                continue;

            return BeginApproach(player, candidate, side, speed, now, pulseHaptic);
        }

        return false;
    }

    internal bool TryStartFromExternalPunch(RPawnPlayer player, RPawnVillain candidate, int handSide, float speed,
        long now, Action<uint, float, float, float> pulseHaptic)
    {
        _instance = this;
        if (_phase != GroundTakedownPhase.Idle || now < _cooldownUntil || !IsFloorEligibleTarget(candidate))
            return false;
        return BeginApproach(player, candidate, handSide, speed, now, pulseHaptic);
    }

    private bool BeginApproach(RPawnPlayer player, RPawnVillain candidate, int handSide, float speed, long now,
        Action<uint, float, float, float> pulseHaptic)
    {
        Vector3 pelvisWorld = SampleEnemyPelvisWorld(candidate);
        float floorZ = SampleGroundZ(player, pelvisWorld, player.Location.Z);
        if (MathF.Abs(floorZ - player.Location.Z) > 130f)
        {
            Debug.Log($"AKVR GT: entry_rejected elevationDelta={MathF.Abs(floorZ - player.Location.Z):F0}uu");
            return false;
        }

        _enemyFloorAnchor = new Vector3(pelvisWorld.X, pelvisWorld.Y, floorZ);
        GroundTakedownMath.BuildComboFrame(
            _enemyFloorAnchor,
            player.Location,
            GroundTakedownMath.PlayerSyncYawOffsetDeg,
            out _playerForward,
            out _playerRight,
            out _enemyPawnYawDeg,
            out _playerYawDeg);

        _approachGoal = GroundTakedownMath.ComputeApproachGoal(
            _enemyFloorAnchor + _playerForward * GroundTakedownMath.EnemyChestAnchorLeadUu,
            _playerForward,
            GroundTakedownMath.PlayerApproachDistanceUu,
            player.Location.Z);

        // Quick direct LOS / obstacle pre-check before locking.
        Vector3 horizontal = _approachGoal - player.Location;
        horizontal.Z = 0f;
        float dist = horizontal.Length();
        if (dist > MaxApproachRangeUu + 80f)
            return false;

        _phase = GroundTakedownPhase.Approaching;
        _target = candidate;
        _floorGazeTarget = null;
        _ownerPawn = player;
        _ownerPawnPtr = player.Ptr;
        _playerHealthAtStart = player.Health;
        _sequenceStartedAt = now;
        _approachStartedAt = now;
        _approachStartPos = player.Location;
        _approachDurationMs = Math.Clamp((long)MathF.Round(dist / 1.05f),
            GroundTakedownMath.ApproachMinDurationMs, GroundTakedownMath.ApproachMaxHopDurationMs);
        _approachUntil = now + Math.Max(ApproachMaxDurationMs, _approachDurationMs + 220L);
        _contactAt = 0;
        _promptVisibleAt = 0;
        _promptShownAt = 0;
        _lastHitAt = 0;
        _hitsAccepted = 0;
        _remainingHits = GroundTakedownMath.MultiPunchRequiredHits;
        _entryHand = handSide;
        _entrySpeed = speed;
        _koResolved = false;
        _enemyLockSaved = false;
        _punchTrackers[0].Reset();
        _punchTrackers[1].Reset();
        _entryTrackers[0].Reset();
        _entryTrackers[1].Reset();
        _hammerPair.Reset();

        Windows.SetLocked(candidate.Ptr, locked: true, now);
        try
        {
            player.IgnoreCollisionWithPawn = candidate;
            if (player.StrikeWoosh is { IsValid: true } woosh)
                player.StartAudioEvent(woosh);
        }
        catch (Exception) { }

        pulseHaptic(1u << Math.Clamp(handSide, 0, 1), 0.55f, 0.08f, 110f);
        Debug.Log($"AKVR GT: entry_punch hand={(handSide == 0 ? "L" : "R")} speed={speed:F2} target={candidate.Ptr} dist={dist:F0}uu goal=({_approachGoal.X:F0},{_approachGoal.Y:F0})");
        return true;
    }

    // ==================== ACTIVE STATE MACHINE TICK ====================

    internal bool UpdateActive(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        Vector3 eye,
        Vector3 gazeForward,
        float gazeYawDeg,
        ReadOnlySpan<bool> handValid,
        ReadOnlySpan<bool> handFist,
        ReadOnlySpan<Vector3> handLocal,
        ReadOnlySpan<Vector3> handWorld,
        long dtMs,
        long now,
        double seconds,
        MoveSafeDelegate moveSafeChunks,
        Action<RPawnVillain, float> faceTargetYaw,
        Action<uint, float, float, float> pulseHaptic)
    {
        _instance = this;
        if (_phase == GroundTakedownPhase.Idle) return false;

        if (_phase == GroundTakedownPhase.RisingOut)
        {
            PublishCrouchDrop(0, 0f);
            if (now >= _phaseEndsAt || _ownerPawnPtr != player.Ptr || player.Health <= 0)
            {
                FinishCleanup("stand_up_complete", restoreEnemyRecovery: false, now);
                return false;
            }
            return true;
        }

        // Player interruption / health drop / invalid owner check.
        if (_ownerPawnPtr != player.Ptr || player.Health <= 0 || player.Health < _playerHealthAtStart ||
            EnemyGrabHandler.IsPlayerGrabbed || DualTakedownGrab.IsActive)
        {
            AbortInternal("player_interrupted", restoreEnemyRecovery: !_koResolved, pulseHaptic);
            return false;
        }

        // Target validity check (during KoFinish, target may already be dead/ragdolled).
        if (_phase != GroundTakedownPhase.KoFinish &&
            (_target is not { IsValid: true, bDeleteMe: false, Health: > 0 }))
        {
            AbortInternal("target_invalid", restoreEnemyRecovery: false, pulseHaptic);
            return false;
        }

        var enemy = _target!;

        switch (_phase)
        {
            case GroundTakedownPhase.Approaching:
                return UpdateApproaching(pc, player, manager, enemy, eye, gazeForward, gazeYawDeg, dtMs, now, moveSafeChunks, faceTargetYaw, pulseHaptic);

            case GroundTakedownPhase.MultiPunch:
                return UpdateMultiPunch(pc, player, manager, enemy, eye, gazeForward, handValid, handFist, handLocal, handWorld, now, seconds, pulseHaptic);

            case GroundTakedownPhase.DualHammer:
                return UpdateDualHammer(pc, player, manager, enemy, eye, gazeForward, handValid, handFist, handLocal, handWorld, now, seconds, pulseHaptic);

            case GroundTakedownPhase.KoFinish:
                return UpdateKoFinish(player, manager, enemy, now);
        }

        return false;
    }

    private bool UpdateApproaching(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain enemy,
        Vector3 eye,
        Vector3 gazeForward,
        float gazeYawDeg,
        long dtMs,
        long now,
        MoveSafeDelegate moveSafeChunks,
        Action<RPawnVillain, float> faceTargetYaw,
        Action<uint, float, float, float> pulseHaptic)
    {
        if (!enemy.IsFloorStrikeable())
        {
            AbortInternal("enemy_recovered_before_contact", restoreEnemyRecovery: true, pulseHaptic);
            return false;
        }

        // Re-track subtle ragdoll settle drift while approaching.
        Vector3 pelvis = SampleEnemyPelvisWorld(enemy);
        _enemyFloorAnchor = new Vector3(pelvis.X, pelvis.Y, _enemyFloorAnchor.Z);
        _approachGoal = GroundTakedownMath.ComputeApproachGoal(
            _enemyFloorAnchor + _playerForward * GroundTakedownMath.EnemyChestAnchorLeadUu,
            _playerForward, GroundTakedownMath.PlayerApproachDistanceUu, player.Location.Z);

        Vector3 toGoal = _approachGoal - player.Location;
        toGoal.Z = 0f;
        float dist = toGoal.Length();
        float arriveTol = 12f;

        long elapsedMs = Math.Max(0L, now - _approachStartedAt);
        float timeProgress = Math.Clamp(elapsedMs / MathF.Max(1f, _approachDurationMs), 0f, 1f);
        float crouchDrop = Math.Clamp(CombatTuning.Current.GroundTakedownCrouchDropCm, 10f, 80f);
        PublishCrouchDrop(player.Ptr, GroundTakedownMath.ComputeApproachVerticalOffsetCm(timeProgress, crouchDrop));

        // Let the smooth ballistic hop arc complete cleanly into touchdown before entering contact.
        if (timeProgress >= 0.98f && dist <= 52f)
        {
            EnterGroundedContact(pc, player, manager, enemy, eye, gazeForward, gazeYawDeg, now, faceTargetYaw, pulseHaptic);
            return true;
        }

        if (now >= _approachUntil)
        {
            if (dist <= 75f)
            {
                EnterGroundedContact(pc, player, manager, enemy, eye, gazeForward, gazeYawDeg, now, faceTargetYaw, pulseHaptic);
                return true;
            }
            AbortInternal("approach_timeout_blocked", restoreEnemyRecovery: true, pulseHaptic);
            return false;
        }

        // Follow smooth ballistic horizontal curve from _approachStartPos to _approachGoal so Batman glides
        // smoothly through the air instead of dashing fast at takeoff and stalling near landing.
        float horizT = GroundTakedownMath.ComputeApproachHorizontalProgress(timeProgress);
        Vector3 desiredHoriz = new(
            _approachStartPos.X + (_approachGoal.X - _approachStartPos.X) * horizT,
            _approachStartPos.Y + (_approachGoal.Y - _approachStartPos.Y) * horizT,
            player.Location.Z);
        Vector3 toDesired = new(desiredHoriz.X - player.Location.X, desiredHoriz.Y - player.Location.Y, 0f);
        float stepDist = toDesired.Length();

        if (stepDist > 0.5f)
        {
            Vector3 dir = toDesired / stepDist;
            float maxStep = MathF.Max(1f, dtMs) * ApproachSpeedUuPerMs;
            float step = MathF.Min(stepDist, maxStep);
            bool movedCleanly = moveSafeChunks(player, dir, step, out float moved);
            float rem = MathF.Sqrt(HorizontalDistSq(player.Location, _approachGoal));

            if (rem <= arriveTol && timeProgress >= 0.90f)
            {
                EnterGroundedContact(pc, player, manager, enemy, eye, gazeForward, gazeYawDeg, now, faceTargetYaw, pulseHaptic);
                return true;
            }

            if (!movedCleanly && moved < 2.0f && step > 6.0f)
            {
                if (rem <= 65f)
                {
                    EnterGroundedContact(pc, player, manager, enemy, eye, gazeForward, gazeYawDeg, now, faceTargetYaw, pulseHaptic);
                    return true;
                }
                AbortInternal("approach_blocked", restoreEnemyRecovery: true, pulseHaptic);
                return false;
            }
        }
        else if (timeProgress >= 0.94f && dist <= 32f)
        {
            EnterGroundedContact(pc, player, manager, enemy, eye, gazeForward, gazeYawDeg, now, faceTargetYaw, pulseHaptic);
            return true;
        }

        return true;
    }

    private void EnterGroundedContact(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain enemy,
        Vector3 eye,
        Vector3 gazeForward,
        float gazeYawDeg,
        long now,
        Action<RPawnVillain, float> faceTargetYaw,
        Action<uint, float, float, float> pulseHaptic)
    {
        _contactAt = now;
        _phase = GroundTakedownPhase.MultiPunch;
        _hitsAccepted = 0;
        _remainingHits = GroundTakedownMath.MultiPunchRequiredHits;
        long delayMs = (long)MathF.Round(GroundTakedownMath.AuthoredMultiPunchDelaySeconds * 1000f);
        _promptVisibleAt = now + delayMs;
        _promptShownAt = _promptVisibleAt;
        _lastHitAt = now;
        long timeoutMs = (long)Math.Clamp(CombatTuning.Current.GroundTakedownStepTimeoutMs, 1200f, 6000f);
        _stepDeadline = now + timeoutMs;

        // Re-center the combo frame directly onto Batman's live HMD head yaw (gazeYawDeg) and HMD XY position
        // so the enemy always lies straight ahead of the user's head with shoulders square left-to-right,
        // even when looking steeply downward or approaching from an angle.
        ZeroHorizontalMotion(player);
        if (float.IsFinite(gazeYawDeg))
        {
            float hmdYawRad = gazeYawDeg * (MathF.PI / 180f);
            _playerForward = new Vector3(MathF.Cos(hmdYawRad), MathF.Sin(hmdYawRad), 0f);
            _playerRight = new Vector3(-_playerForward.Y, _playerForward.X, 0f);
            _playerYawDeg = GroundTakedownMath.WrapDegrees(gazeYawDeg);
            _enemyPawnYawDeg = GroundTakedownMath.WrapDegrees(_playerYawDeg + GroundTakedownMath.PlayerSyncYawOffsetDeg);
            try
            {
                player.bLockDesiredRotation = false;
                player.bDesiredRotationSet = false;
                player.SetYawRadians(hmdYawRad);
                var pDes = player.DesiredRotation;
                pDes.Yaw = _playerYawDeg;
                pDes.Pitch = 0f;
                pDes.Roll = 0f;
                player.DesiredRotation = pDes;
            }
            catch (Exception) { }
        }
        else
        {
            faceTargetYaw(enemy, 10f);
        }

        Vector3 desiredCenterPelvis = new(
            eye.X + _playerForward.X * GroundTakedownMath.ContactPelvisForwardFromEyeUu,
            eye.Y + _playerForward.Y * GroundTakedownMath.ContactPelvisForwardFromEyeUu,
            _enemyFloorAnchor.Z);
        Vector3 shift = new(desiredCenterPelvis.X - _enemyFloorAnchor.X, desiredCenterPelvis.Y - _enemyFloorAnchor.Y, 0f);
        float shiftLen = shift.Length();
        if (shiftLen > 90f)
            shift *= 90f / shiftLen;
        _enemyFloorAnchor.X += shift.X;
        _enemyFloorAnchor.Y += shift.Y;

        // Keep enemy strictly on Batman's asphalt floor plane (prevents curb/torso traces from lifting enemy +12..36cm).
        float playerHalfH = player.GetCollisionHeight();
        if (!float.IsFinite(playerHalfH) || playerHalfH < 40f || playerHalfH > 120f) playerHalfH = 88f;
        float playerFloorZ = player.Location.Z - playerHalfH;
        _enemyFloorAnchor.Z = playerFloorZ;
        _loggedPostLockCheck = false;
        _loggedPostLock900 = false;
        _maxPreSnapDriftCm = 0f;
        _maxPreSnapYawDeg = 0f;

        if (_koSettlingTarget is { IsValid: true } prevSettling)
            FinishKoSettling(prevSettling);

        // Lock enemy in place on the floor, disable ragdoll blend so our Shadow ground clips own the pose cleanly.
        LockEnemyOnFloor(enemy);

        // Blend Batman into CH_Btmn_010_GroundTakedownPose (legs-only, held) + smooth 1.20m camera crouch drop!
        BatmanGestureAnimation.PlayHeld(player, ReactionGesture.GroundTakedownPose, GroundTakedownMath.PlayerPoseClipName);
        float crouchDrop = Math.Clamp(CombatTuning.Current.GroundTakedownCrouchDropCm, 10f, 80f);
        PublishCrouchDrop(player.Ptr, crouchDrop);
        DeferOtherEnemyAttacks(manager, player, enemy);

        // Immediately play _04 entry hit reaction (BsAi_010_PunchTo) on contact!
        bool playedEntry = ImportedPosePreview.PlayGroundTakedownClip(
            enemy, GroundTakedownMath.EntryClipName, _playerForward, EnemyClipBlendSeconds, holdEndPose: true, koAttacker: null);

        // Entry hit feedback (sound, native impact VFX, haptic, combo count +1).
        Vector3 headWorld = SampleEnemyHeadWorld(enemy);
        ApplyGroundHitFeedback(pc, player, enemy, _entryHand, isCritical: false, isKo: false,
            headWorld, now, pulseHaptic);

        OnGroundTakedownStarted?.Invoke(enemy);
        Debug.Log($"AKVR GT: approach_contact target={enemy.Ptr} approachMs={now - _approachStartedAt} entryClip={GroundTakedownMath.EntryClipName} played={playedEntry} crouchDrop={crouchDrop:F0}cm gazeYaw={gazeYawDeg:F1} playerFloorZ={playerFloorZ:F0} player=({player.Location.X:F0},{player.Location.Y:F0},{player.Location.Z:F0}) eye=({eye.X:F0},{eye.Y:F0},{eye.Z:F0}) enemy=({enemy.Location.X:F0},{enemy.Location.Y:F0},{enemy.Location.Z:F0})");
    }

    private bool UpdateMultiPunch(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain enemy,
        Vector3 eye,
        Vector3 gazeForward,
        ReadOnlySpan<bool> handValid,
        ReadOnlySpan<bool> handFist,
        ReadOnlySpan<Vector3> handLocal,
        ReadOnlySpan<Vector3> handWorld,
        long now,
        double seconds,
        Action<uint, float, float, float> pulseHaptic)
    {
        MaintainGroundedLock(player, manager, enemy, now);

        if (now >= _stepDeadline)
        {
            AbortInternal("multi_punch_timeout", restoreEnemyRecovery: true, pulseHaptic);
            return false;
        }

        // Compute 3D strike direction from HMD eye toward the downed enemy's live head bone.
        Vector3 headWorld = SampleEnemyHeadWorld(enemy);
        Vector3 toHeadLocal = WorldOffsetToHmdLocal(headWorld - eye, gazeForward);
        Vector3 strikeAxis = toHeadLocal.LengthSquared() > 1f
            ? Vector3.Normalize(toHeadLocal)
            : Vector3.Normalize(new Vector3(0.75f, 0f, -0.66f));

        var tuning = CombatTuning.Current;
        float minSpeed = MathF.Max(0.75f, tuning.GroundTakedownMinSpeed);
        float minTravel = MathF.Max(0.06f, tuning.GroundTakedownMinTravel);
        long minCadenceMs = (long)Math.Clamp(tuning.GroundTakedownMultiMinMoveSeconds * 1000f, 60f, 600f);

        // Sample both hands every tick so pull-back hysteresis stays accurate, but only accept a hit once visible + cadence met.
        bool canAccept = now >= _promptVisibleAt && (now - _lastHitAt >= minCadenceMs);
        for (int side = 0; side < 2; ++side)
        {
            if (!_punchTrackers[side].Sample(handValid[side], handFist[side], handLocal[side], strikeAxis,
                now, seconds, minSpeed, minTravel, minCadenceMs, out float hitSpeed))
                continue;

            if (!canAccept) continue;

            // Accept strictly ONE strike per contact!
            _hitsAccepted++;
            _remainingHits = Math.Max(0, GroundTakedownMath.MultiPunchRequiredHits - _hitsAccepted);
            _lastHitAt = now;
            _promptShownAt = now;
            long timeoutMs = (long)Math.Clamp(tuning.GroundTakedownStepTimeoutMs, 1200f, 6000f);
            _stepDeadline = now + timeoutMs;

            int clipIdx = Math.Clamp(_hitsAccepted - 1, 0, GroundTakedownMath.MultiPunchClipNames.Length - 1);
            string clipName = GroundTakedownMath.MultiPunchClipNames[clipIdx];
            bool isFifth = _hitsAccepted >= GroundTakedownMath.MultiPunchRequiredHits;

            bool played = ImportedPosePreview.PlayGroundTakedownClip(
                enemy, clipName, _playerForward, EnemyClipBlendSeconds, holdEndPose: true, koAttacker: null);

            Vector3 contactWorld = handValid[side] ? handWorld[side] : headWorld;
            ApplyGroundHitFeedback(pc, player, enemy, side, isCritical: isFifth, isKo: false, contactWorld, now, pulseHaptic);

            OnGroundHitAccepted?.Invoke(enemy, _hitsAccepted, _remainingHits);
            Debug.Log($"AKVR GT: hit_{_hitsAccepted}/{GroundTakedownMath.MultiPunchRequiredHits} hand={(side == 0 ? "L" : "R")} speed={hitSpeed:F2} clip={clipName} played={played} remaining={_remainingHits} tMs={now - _sequenceStartedAt}");

            if (isFifth)
            {
                _phase = GroundTakedownPhase.DualHammer;
                _hammerPair.Reset();
                _promptShownAt = now;
                _stepDeadline = now + timeoutMs + 600L;
                Debug.Log($"AKVR GT: dual_hammer_armed tMs={now - _sequenceStartedAt} pairWindowMs={tuning.GroundTakedownHammerPairWindowMs:F0}");
            }
            break;
        }

        return true;
    }

    private bool UpdateDualHammer(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain enemy,
        Vector3 eye,
        Vector3 gazeForward,
        ReadOnlySpan<bool> handValid,
        ReadOnlySpan<bool> handFist,
        ReadOnlySpan<Vector3> handLocal,
        ReadOnlySpan<Vector3> handWorld,
        long now,
        double seconds,
        Action<uint, float, float, float> pulseHaptic)
    {
        MaintainGroundedLock(player, manager, enemy, now);

        if (now >= _stepDeadline)
        {
            AbortInternal("dual_hammer_timeout", restoreEnemyRecovery: true, pulseHaptic);
            return false;
        }

        var tuning = CombatTuning.Current;
        float minDownSpeed = MathF.Max(0.75f, tuning.GroundTakedownHammerMinSpeed);
        float minDownTravel = MathF.Max(0.06f, tuning.GroundTakedownHammerMinTravel);
        long pairWindowMs = (long)Math.Clamp(tuning.GroundTakedownHammerPairWindowMs, 60f, 1500f);

        // Short 100ms grace after the 5th hit so the 5th punch's follow-through never auto-latches a hammer cue.
        if (now - _lastHitAt < 100L) return true;

        bool pairCompleted = _hammerPair.Sample(
            handValid, handFist, handLocal, now, seconds,
            minDownSpeed, minDownTravel, pairWindowMs,
            out uint newlyLatchedMask, out float pairSpeed);

        if (newlyLatchedMask != 0)
        {
            if ((newlyLatchedMask & 1u) != 0)
            {
                pulseHaptic(1u, 0.55f, 0.07f, 130f);
                Debug.Log($"AKVR GT: hammer_input side=L tMs={now - _sequenceStartedAt}");
            }
            if ((newlyLatchedMask & 2u) != 0)
            {
                pulseHaptic(2u, 0.55f, 0.07f, 130f);
                Debug.Log($"AKVR GT: hammer_input side=R tMs={now - _sequenceStartedAt}");
            }
        }

        if (pairCompleted && !_koResolved)
        {
            _koResolved = true;
            _phase = GroundTakedownPhase.KoFinish;
            _phaseEndsAt = now + KoFollowThroughMs;

            Vector3 headWorld = SampleEnemyHeadWorld(enemy);
            Vector3 contactWorld = (handValid[0] && handValid[1])
                ? (handWorld[0] + handWorld[1]) * 0.5f
                : headWorld;

            // Play BsAi_080_KO ONCE with koAttacker = player (handoff to settled KO ragdoll at clip end).
            bool playedKo = ImportedPosePreview.PlayGroundTakedownClip(
                enemy, GroundTakedownMath.KoClipName, _playerForward, EnemyClipBlendSeconds, holdEndPose: false, koAttacker: player);

            // If imported KO clip could not start (non-thug fallback), resolve native KO ONCE immediately.
            if (!playedKo)
            {
                RestoreEnemyPhysicsFlags(enemy);
                EnemyAnimPlayer.FinishDeferredKo(enemy, player, settleImportedPose: false);
            }

            ApplyGroundHitFeedback(pc, player, enemy, handSide: 1, isCritical: true, isKo: true, contactWorld, now, pulseHaptic);
            pulseHaptic(3u, 1.0f, 0.28f, 80f);

            OnDualHammerResolved?.Invoke(enemy);
            Debug.Log($"AKVR GT: ko_resolved pairSpeed={pairSpeed:F2} clip={GroundTakedownMath.KoClipName} played={playedKo} tMs={now - _sequenceStartedAt}");
        }

        return true;
    }

    private bool UpdateKoFinish(RPawnPlayer player, RBMCombatManager manager, RPawnVillain enemy, long now)
    {
        MaintainGroundedLock(player, manager, enemy, now);

        if (now >= _phaseEndsAt)
        {
            // Transfer enemy lock ownership to _koSettlingTarget so Batman stands up on Shadow's timing
            // while AKVR_Shadow_BsAi_GT_080_KO finishes in place (0cm slide) before KO ragdoll handoff.
            Windows.Remove(enemy.Ptr);
            _koSettlingTarget = enemy;
            _koSettlingUntil = now + 3000L;
            _koSettlingAnchor = _enemyPawnAnchor;
            _koSettlingYawDeg = _enemyPawnYawDeg;
            _koSettlingCapsuleHalfH = _savedCapsuleHalfHeight;
            BatmanGestureAnimation.Fade(ReactionGesture.GroundTakedownPose, RiseOutDurationMs / 1000f);
            PublishCrouchDrop(0, 0f);
            _phase = GroundTakedownPhase.RisingOut;
            _phaseEndsAt = now + RiseOutDurationMs;
            Debug.Log($"AKVR GT: stand_up_begin tMs={now - _sequenceStartedAt}");
        }
        return true;
    }

    private void TickKoSettling(long now)
    {
        if (_koSettlingTarget is not { } settling) return;
        if (settling is not { IsValid: true, bDeleteMe: false } || now >= _koSettlingUntil)
        {
            FinishKoSettling(settling);
            return;
        }
        PinEnemyTransform(settling, _koSettlingAnchor, _koSettlingYawDeg, _koSettlingCapsuleHalfH, recordPreSnap: false);
    }

    // Invoked by ImportedPosePreview.Stop right before FinishDeferredKo so the enemy stays 100% pinned
    // throughout AKVR_Shadow_BsAi_GT_080_KO and transitions cleanly into a settled KO ragdoll in place.
    internal static void OnKoClipHandoff(RPawnVillain enemy)
    {
        if (_instance is not { } inst || enemy is not { IsValid: true }) return;
        if (inst._koSettlingTarget is { IsValid: true } s && s.Ptr == enemy.Ptr)
        {
            inst.FinishKoSettling(enemy);
        }
        else if (inst._target is { IsValid: true } t && t.Ptr == enemy.Ptr)
        {
            inst.RestoreEnemyPhysicsFlags(enemy);
            Windows.Remove(enemy.Ptr);
        }
    }

    private void FinishKoSettling(RPawnVillain enemy)
    {
        _koSettlingTarget = null;
        _koSettlingUntil = 0;
        if (enemy is { IsValid: true, bDeleteMe: false })
        {
            Windows.Remove(enemy.Ptr);
            RestoreEnemyPhysicsFlags(enemy);
        }
    }

    // ==================== LOCKING, RECOVERY, AND CLEANUP ====================

    private void MaintainGroundedLock(RPawnPlayer player, RBMCombatManager manager, RPawnVillain enemy, long now)
    {
        ZeroHorizontalMotion(player);
        PublishCrouchDrop(player.Ptr, Math.Clamp(CombatTuning.Current.GroundTakedownCrouchDropCm, 10f, 80f));
        DeferOtherEnemyAttacks(manager, player, enemy);

        try
        {
            PinEnemyTransform(enemy, _enemyPawnAnchor, _enemyPawnYawDeg, _savedCapsuleHalfHeight, recordPreSnap: true);
            if (!_loggedPostLockCheck && _contactAt > 0 && now - _contactAt >= 280L)
            {
                _loggedPostLockCheck = true;
                Vector3 p = SampleEnemyPelvisWorld(enemy);
                Vector3 h = SampleEnemyHeadWorld(enemy);
                float drift = Vector3.Distance(enemy.Location, _enemyPawnAnchor);
                Debug.Log($"AKVR GT: post_lock_300ms drift={drift:F1}cm preMaxDrift={_maxPreSnapDriftCm:F1}cm preMaxYaw={_maxPreSnapYawDeg:F1}deg isRagdoll={enemy.IsRagdoll()} phys={enemy.Physics} yaw={enemy.Rotation.Yaw:F1} enemy=({enemy.Location.X:F0},{enemy.Location.Y:F0},{enemy.Location.Z:F0}) pelvis=({p.X:F0},{p.Y:F0},{p.Z:F0}) head=({h.X:F0},{h.Y:F0},{h.Z:F0})");
            }
            if (!_loggedPostLock900 && _contactAt > 0 && now - _contactAt >= 900L)
            {
                _loggedPostLock900 = true;
                Vector3 p = SampleEnemyPelvisWorld(enemy);
                Vector3 h = SampleEnemyHeadWorld(enemy);
                float drift = Vector3.Distance(enemy.Location, _enemyPawnAnchor);
                Debug.Log($"AKVR GT: post_lock_900ms drift={drift:F1}cm preMaxDrift={_maxPreSnapDriftCm:F1}cm preMaxYaw={_maxPreSnapYawDeg:F1}deg isRagdoll={enemy.IsRagdoll()} phys={enemy.Physics} yaw={enemy.Rotation.Yaw:F1} enemy=({enemy.Location.X:F0},{enemy.Location.Y:F0},{enemy.Location.Z:F0}) pelvis=({p.X:F0},{p.Y:F0},{p.Z:F0}) head=({h.X:F0},{h.Y:F0},{h.Z:F0})");
            }
        }
        catch (Exception) { }
    }

    private void PinEnemyTransform(RPawnVillain enemy, Vector3 anchor, float yawDeg, float capsuleHalfHeight, bool recordPreSnap)
    {
        if (recordPreSnap)
        {
            float preDrift = Vector3.Distance(enemy.Location, anchor);
            float preYaw = MathF.Abs(GroundTakedownMath.WrapDegrees(enemy.Rotation.Yaw - yawDeg));
            if (float.IsFinite(preDrift) && preDrift > _maxPreSnapDriftCm) _maxPreSnapDriftCm = preDrift;
            if (float.IsFinite(preYaw) && preYaw > _maxPreSnapYawDeg) _maxPreSnapYawDeg = preYaw;
        }
        var ragdoll = FindRagdollBehaviour(enemy);
        if (ragdoll is { IsValid: true })
        {
            ragdoll.bDontPerformGetUp = true;
            ragdoll.bKeepRagdoll = false;
            ragdoll.bDontDisableRagdoll = false;
            ragdoll.bGoneRagdoll = false;
            try { ragdoll.SetTickIsDisabled(true); } catch (Exception) { }
            if (enemy.Controller is RBMAIController { IsValid: true } aiExit)
            {
                try { aiExit.SetTickIsDisabled(true); aiExit.SetStunnedRagdoll(false); aiExit.InstantExitBehaviour(ragdoll, false); } catch (Exception) { }
            }
        }
        if (enemy.CombatMove is { IsValid: true } activeMove)
            try { activeMove.ExitMove(); } catch (Exception) { }
        if (enemy.Mesh is { IsValid: true } mesh)
        {
            if (mesh.PhysicsWeight > 0.01f) mesh.PhysicsWeight = 0f;
            if (mesh.bForceUseRagdollPhysicsTranslation) mesh.bForceUseRagdollPhysicsTranslation = false;
            if (mesh.bSyncActorLocationToRootRigidBody) mesh.bSyncActorLocationToRootRigidBody = false;
            if (mesh.bHasPhysicsAssetInstance) mesh.SetHasPhysicsAssetInstance(false, false);
            if (mesh.GlobalAnimRateScale != 0f) mesh.GlobalAnimRateScale = 0f;
            if (mesh.RootMotionMode != RSkeletalMeshComponent_Export.ERootMotionMode.RMM_Ignore)
                mesh.RootMotionMode = RSkeletalMeshComponent_Export.ERootMotionMode.RMM_Ignore;
            if (mesh.RootMotionRotationMode != SkeletalMeshComponent.ERootMotionRotationMode.RMRM_Ignore)
                mesh.RootMotionRotationMode = SkeletalMeshComponent.ERootMotionRotationMode.RMRM_Ignore;
            mesh.RootMotionVelocity = Vector3.Zero;
            var zeroDelta = mesh.RootMotionDelta;
            zeroDelta.Translation = Vector3.Zero;
            zeroDelta.Rotation = new GameObject.FQuat { X = 0f, Y = 0f, Z = 0f, W = 1f };
            mesh.RootMotionDelta = zeroDelta;
            Vector3 desiredMeshTrans = new(0f, 0f, -capsuleHalfHeight);
            if (Vector3.DistanceSquared(mesh.Translation, desiredMeshTrans) > 1f)
                mesh.SetTranslation(desiredMeshTrans);
        }
        if (enemy.IsRagdoll())
            try { enemy.ResetRagdoll(); } catch (Exception) { }
        enemy.bLastFrameWasRagdoll = false;
        if (enemy.Anim is { IsValid: true } enemyAnim)
        {
            try
            {
                if (enemyAnim.EnableRagdollSupport) enemyAnim.EnableRagdollSupport = false;
                if (!enemyAnim.TickDisabled) enemyAnim.TickDisabled = true;
                enemyAnim.StopFaceAt();
                var mo = enemyAnim.MovementOutput;
                mo.bUpdatedRagdollLastFrame = false;
                mo.DesiredLocation = anchor;
                mo.DesiredPhysics = Actor.EPhysics.PHYS_None;
                mo.YawVelocity = 0f;
                mo.TranslationError = Vector3.Zero;
                var pm = mo.ProceduralMovement; pm.Enabled = false; mo.ProceduralMovement = pm;
                enemyAnim.MovementOutput = mo;
            }
            catch (Exception) { }
        }
        if (enemy.Physics != Actor.EPhysics.PHYS_None)
            enemy.SetPhysics(Actor.EPhysics.PHYS_None);
        float yawErr = MathF.Abs(GroundTakedownMath.WrapDegrees(enemy.Rotation.Yaw - yawDeg));
        if (Vector3.DistanceSquared(enemy.Location, anchor) > 0.5f ||
            yawErr > 0.5f || MathF.Abs(enemy.Rotation.Pitch) > 0.5f || MathF.Abs(enemy.Rotation.Roll) > 0.5f)
        {
            enemy.bLockLocation = false;
            enemy.bMovable = true;
            enemy.bNoEncroachCheck = true;
            try { enemy.SetLocationIgnoringCollision(anchor); } catch (Exception) { }
            enemy.Location = anchor;
            enemy.SetRotation(new Rotator { Pitch = 0f, Yaw = yawDeg, Roll = 0f });
            enemy.ForceUpdateComponents(false, true);
            enemy.bLockLocation = true;
            enemy.bMovable = false;
        }
        enemy.Velocity = Vector3.Zero;
        enemy.Acceleration = Vector3.Zero;
    }

    private void LockEnemyOnFloor(RPawnVillain enemy)
    {
        try
        {
            if (enemy.CombatMove is { IsValid: true } activeMove)
                try { activeMove.ExitMove(); } catch (Exception) { }

            // Exit RBMBehaviour_Ragdoll cleanly (mirroring RCombatMove_BatmanFloorTakedown.ExitTargetBehaviour)
            // and freeze AI ticking so native ragdoll bone-to-actor sync cannot drag or spin the pawn by +24cm/tick.
            if (enemy.Controller is RBMAIController { IsValid: true } ai)
            {
                try { ai.SetTickIsDisabled(true); } catch (Exception) { }
                try { ai.SetStunnedRagdoll(false); } catch (Exception) { }
                var ragdoll = FindRagdollBehaviour(enemy);
                if (ragdoll is { IsValid: true })
                {
                    ragdoll.bDontPerformGetUp = true;
                    ragdoll.bKeepRagdoll = false;
                    ragdoll.bDontDisableRagdoll = false;
                    ragdoll.bGoneRagdoll = false;
                    ragdoll.GetupTimer = MathF.Max(ragdoll.GetupTimer, 8.0f);
                    try { ragdoll.SetTickIsDisabled(true); } catch (Exception) { }
                    try { ai.InstantExitBehaviour(ragdoll, false); } catch (Exception) { }
                }
                try
                {
                    var behaviours = ai.BehaviourList;
                    for (int i = 0; i < behaviours.Count; ++i)
                        if (behaviours[i] is { IsValid: true } b)
                            b.SetTickIsDisabled(true);
                }
                catch (Exception) { }
            }

            if (enemy.RagdollProcessor is { IsValid: true } rp)
                try { rp.Reset(); } catch (Exception) { }

            if (!_enemyLockSaved)
            {
                _savedEnemyMovable = enemy.bMovable;
                _savedEnemyBlockActors = enemy.bBlockActors;
                _savedEnemyCollideActors = enemy.bCollideActors;
                _savedEnemyCollideWorld = enemy.bCollideWorld;
                _savedEnemyLockLocation = enemy.bLockLocation;
                _savedEnemyNoEncroach = enemy.bNoEncroachCheck;
                if (enemy.Mesh is { IsValid: true } savedMesh)
                {
                    _savedEnemyMeshTrans = savedMesh.Translation;
                    _savedEnemyForceRagdollTrans = savedMesh.bForceUseRagdollPhysicsTranslation;
                    _savedEnemySyncActorToRoot = savedMesh.bSyncActorLocationToRootRigidBody;
                    _savedEnemyAnimRate = savedMesh.GlobalAnimRateScale;
                    _savedRootMotionMode = savedMesh.RootMotionMode;
                    _savedRootMotionRotMode = savedMesh.RootMotionRotationMode;
                }
                if (enemy.Anim is { IsValid: true } savedAnim)
                {
                    _savedEnableRagdollSupport = savedAnim.EnableRagdollSupport;
                    _savedAnimTickDisabled = savedAnim.TickDisabled;
                }
                _enemyLockSaved = true;
            }

            // Place pawn at the floor anchor with standing capsule offset so component-space SupportFloor aligns with ground.
            float capsuleHalfHeight = enemy.GetCollisionHeight();
            if (!float.IsFinite(capsuleHalfHeight) || capsuleHalfHeight < 40f || capsuleHalfHeight > 120f)
                capsuleHalfHeight = 88f;
            _savedCapsuleHalfHeight = capsuleHalfHeight;
            _enemyPawnAnchor = new Vector3(_enemyFloorAnchor.X, _enemyFloorAnchor.Y, _enemyFloorAnchor.Z + capsuleHalfHeight);

            // Clear Rocksteady's FRagdollStack (ResetRagdoll) and UE3 ragdoll state so RAnimNode_Pose
            // stops syncing DesiredLocation/RagdollFacing to the torso bone (+24cm/tick & +60deg yaw).
            try { enemy.CancelGetUpFromRagdoll(); } catch (Exception) { }
            try { enemy.ResetRagdoll(); } catch (Exception) { }
            try { enemy.TermRagdoll(); } catch (Exception) { }
            enemy.bLastFrameWasRagdoll = false;

            if (enemy.Mesh is { IsValid: true } mesh)
            {
                try
                {
                    mesh.SetRBLinearVelocity(Vector3.Zero);
                    mesh.SetRBAngularVelocity(Vector3.Zero);
                    mesh.PutRigidBodyToSleep();
                }
                catch (Exception) { }
                mesh.PhysicsWeight = 0f;
                mesh.bForceUseRagdollPhysicsTranslation = false;
                mesh.bSyncActorLocationToRootRigidBody = false;
                if (mesh.bHasPhysicsAssetInstance)
                    mesh.SetHasPhysicsAssetInstance(false, false);
                mesh.bForceDiscardRootMotion = true;
                mesh.RootMotionMode = RSkeletalMeshComponent_Export.ERootMotionMode.RMM_Ignore;
                mesh.RootMotionRotationMode = SkeletalMeshComponent.ERootMotionRotationMode.RMRM_Ignore;
                mesh.RootMotionVelocity = Vector3.Zero;
                var zeroDelta = mesh.RootMotionDelta;
                zeroDelta.Translation = Vector3.Zero;
                zeroDelta.Rotation = new GameObject.FQuat { X = 0f, Y = 0f, Z = 0f, W = 1f };
                mesh.RootMotionDelta = zeroDelta;
                mesh.GlobalAnimRateScale = 0f;
                mesh.SetTranslation(new Vector3(0f, 0f, -capsuleHalfHeight));
                mesh.bUpdateKinematicBonesFromAnimation = true;
            }
            if (enemy.Anim is { IsValid: true } lockAnim)
            {
                try
                {
                    lockAnim.EnableRagdollSupport = false;
                    lockAnim.ForceAnimatedAutomaticTransitionsOff = true;
                    lockAnim.InstantStopMoveTo();
                    lockAnim.StopFaceAt();
                    lockAnim.StopLookAt();
                    lockAnim.StopAimAt();
                    lockAnim.StopAllOverlaysInstantly();
                    var mo = lockAnim.MovementOutput;
                    mo.bUpdatedRagdollLastFrame = false;
                    mo.DesiredLocation = _enemyPawnAnchor;
                    mo.DesiredPhysics = Actor.EPhysics.PHYS_None;
                    mo.YawVelocity = 0f;
                    mo.TranslationError = Vector3.Zero;
                    var pm = mo.ProceduralMovement; pm.Enabled = false; mo.ProceduralMovement = pm;
                    lockAnim.MovementOutput = mo;
                    if (lockAnim.PhysicsOutput is { IsValid: true } po)
                    {
                        po.AlwaysActive = false;
                        po.ForceAlwaysActiveOn = false;
                    }
                    lockAnim.TickDisabled = true;
                }
                catch (Exception) { }
            }

            enemy.IgnoreCollisionWithPawn = _ownerPawn;
            enemy.bLockLocation = false;
            enemy.bMovable = true;
            enemy.bNoEncroachCheck = true;
            enemy.bCollideWorld = false;
            enemy.SetCollision(false, false);
            enemy.SetPhysics(Actor.EPhysics.PHYS_None);
            enemy.Velocity = Vector3.Zero;
            enemy.Acceleration = Vector3.Zero;

            try { enemy.SetLocationIgnoringCollision(_enemyPawnAnchor); } catch (Exception) { }
            enemy.Location = _enemyPawnAnchor;
            enemy.SetRotation(new Rotator { Pitch = 0f, Yaw = _enemyPawnYawDeg, Roll = 0f });
            var desired = enemy.DesiredRotation;
            desired.Yaw = _enemyPawnYawDeg;
            desired.Pitch = 0f;
            desired.Roll = 0f;
            enemy.DesiredRotation = desired;
            enemy.bDesiredRotationSet = true;
            enemy.bLockDesiredRotation = true;
            enemy.ForceUpdateComponents(false, true);
            enemy.bLockLocation = true;
            enemy.bMovable = false;
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR GT: lock enemy on floor error: {error.Message}");
        }
    }

    private void RestoreEnemyPhysicsFlags(RPawnVillain enemy)
    {
        if (!_enemyLockSaved || enemy is not { IsValid: true, bDeleteMe: false }) return;
        _enemyLockSaved = false;
        try
        {
            enemy.IgnoreCollisionWithPawn = null;
            enemy.bLockLocation = _savedEnemyLockLocation;
            enemy.bNoEncroachCheck = _savedEnemyNoEncroach;
            enemy.bMovable = _savedEnemyMovable;
            enemy.bCollideWorld = _savedEnemyCollideWorld;
            enemy.SetCollision(_savedEnemyCollideActors, _savedEnemyBlockActors);
            enemy.bLockDesiredRotation = false;
            enemy.bDesiredRotationSet = false;
            if (enemy.Mesh is { IsValid: true } mesh)
            {
                mesh.SetTranslation(_savedEnemyMeshTrans);
                mesh.bForceUseRagdollPhysicsTranslation = _savedEnemyForceRagdollTrans;
                mesh.bSyncActorLocationToRootRigidBody = _savedEnemySyncActorToRoot;
                mesh.RootMotionMode = _savedRootMotionMode;
                mesh.RootMotionRotationMode = _savedRootMotionRotMode;
                mesh.GlobalAnimRateScale = _savedEnemyAnimRate > 0.01f ? _savedEnemyAnimRate : 1f;
            }
            if (enemy.Anim is { IsValid: true } restoreAnim)
            {
                try
                {
                    restoreAnim.EnableRagdollSupport = _savedEnableRagdollSupport;
                    restoreAnim.ForceAnimatedAutomaticTransitionsOff = false;
                    restoreAnim.TickDisabled = _savedAnimTickDisabled;
                }
                catch (Exception) { }
            }
            if (enemy.Controller is RBMAIController { IsValid: true } ai)
            {
                try
                {
                    var behaviours = ai.BehaviourList;
                    for (int i = 0; i < behaviours.Count; ++i)
                        if (behaviours[i] is { IsValid: true } b)
                            b.SetTickIsDisabled(false);
                }
                catch (Exception) { }
                try { ai.SetTickIsDisabled(false); } catch (Exception) { }
            }
            enemy.ForceUpdateComponents(false, true);
        }
        catch (Exception) { }
    }

    private void ReleaseEnemyLock(RPawnVillain? enemy, bool restoreRecovery, long now)
    {
        if (enemy is not { IsValid: true, bDeleteMe: false }) return;
        Windows.SetLocked(enemy.Ptr, locked: false, now);
        RestoreEnemyPhysicsFlags(enemy);

        if (restoreRecovery && enemy.Health > 0)
        {
            try
            {
                ImportedPosePreview.StopForEnemy(enemy, "ground takedown interrupted");
                var ragdoll = FindRagdollBehaviour(enemy);
                if (ragdoll is { IsValid: true })
                {
                    ragdoll.bDontPerformGetUp = false;
                    ragdoll.GetupTimer = MathF.Min(ragdoll.GetupTimer, 0.8f);
                }
                if (enemy.Mesh is { IsValid: true } mesh)
                {
                    if (!mesh.bHasPhysicsAssetInstance)
                        mesh.SetHasPhysicsAssetInstance(true, true);
                    mesh.UpdateRBBonesFromSpaceBases(true, true);
                    mesh.PhysicsWeight = 1f;
                }
                if (enemy.Physics == Actor.EPhysics.PHYS_None)
                {
                    var dmg = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
                    dmg.Attacker = _ownerPawn;
                    dmg.DamageType = RDmgType_KnockBack.StaticClass();
                    dmg.DamageAmount = 0f;
                    dmg.StunTime = 0.7f;
                    dmg.Impulse = Vector3.Zero;
                    dmg.bCanBeBlocked = false;
                    dmg.bIgnoreBatmanAttackMove = true;
                    enemy.PlayRagdoll(dmg, RGameInfo.RagdollStunType.RAGSTUN_Generic, bKill: false);
                }
            }
            catch (Exception error)
            {
                Debug.Log($"AKVR GT: restore enemy recovery error: {error.Message}");
            }
        }
        else if (!restoreRecovery && _koResolved)
        {
            // Ensure ragdoll behaviour allows KO ragdoll cleanly and remove window entry.
            Windows.Remove(enemy.Ptr);
            try
            {
                var ragdoll = FindRagdollBehaviour(enemy);
                if (ragdoll is { IsValid: true }) ragdoll.bDontPerformGetUp = false;
            }
            catch (Exception) { }
        }
    }

    private void AbortInternal(string reason, bool restoreEnemyRecovery, Action<uint, float, float, float>? pulseHaptic)
    {
        long now = Environment.TickCount64;
        var prevTarget = _target;
        bool wasActive = _phase != GroundTakedownPhase.Idle;

        ReleaseEnemyLock(prevTarget, restoreEnemyRecovery, now);
        BatmanGestureAnimation.Fade(ReactionGesture.GroundTakedownPose, 0.22f);
        PublishCrouchDrop(0, 0f);
        if (pulseHaptic != null && wasActive && restoreEnemyRecovery)
            pulseHaptic(3u, 0.28f, 0.07f, 90f);

        FinishCleanup(reason, restoreEnemyRecovery, now);
    }

    private void FinishCleanup(string reason, bool restoreEnemyRecovery, long now)
    {
        var prevTarget = _target;
        bool wasActive = _phase != GroundTakedownPhase.Idle;
        long totalMs = _sequenceStartedAt > 0 ? now - _sequenceStartedAt : 0;

        if (_ownerPawn is { IsValid: true } owner)
        {
            try { owner.IgnoreCollisionWithPawn = null; } catch (Exception) { }
        }

        _phase = GroundTakedownPhase.Idle;
        _target = null;
        _floorGazeTarget = null;
        _ownerPawn = null;
        _ownerPawnPtr = 0;
        _hitsAccepted = 0;
        _remainingHits = 0;
        _koResolved = false;
        if (_koSettlingTarget is null) _enemyLockSaved = false;
        _cooldownUntil = now + CooldownAfterReleaseMs;
        _punchTrackers[0].Reset();
        _punchTrackers[1].Reset();
        _entryTrackers[0].Reset();
        _entryTrackers[1].Reset();
        _hammerPair.Reset();
        PublishCrouchDrop(0, 0f);

        if (wasActive)
        {
            OnGroundTakedownEnded?.Invoke(prevTarget, reason);
            Debug.Log($"AKVR GT: release reason={reason} restoreRecovery={restoreEnemyRecovery} totalMs={totalMs}");
        }
    }

    // ==================== FEEDBACK & UTILITIES ====================

    private void ApplyGroundHitFeedback(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RPawnVillain enemy,
        int handSide,
        bool isCritical,
        bool isKo,
        Vector3 contactWorld,
        long now,
        Action<uint, float, float, float> pulseHaptic)
    {
        try
        {
            if (!isKo && enemy.Health > 3)
                enemy.Health = Math.Max(3, enemy.Health - 2);

            player.PlaySound_Impact(
                Villain: enemy,
                bIsStrike: true,
                bFinishingBlow: isKo,
                bIsHeadImpact: true,
                bIsPunch: true,
                bIsStrong: isCritical || isKo,
                bIsBlocked: false,
                bCanEmote: true,
                bIsQuick: !isCritical && !isKo,
                bPlayerAttacked: false,
                bForceEmote: isCritical || isKo);
        }
        catch (Exception) { }

        try
        {
            var result = isKo ? RPawnCombat.DamageResult.DMG_KO : RPawnCombat.DamageResult.DMG_Hit;
            var impactPs = player.GetImpactPS(result, enemy, isCritical || isKo, isCritical || isKo, Math.Max(1, pc.GetComboLength()));
            if (impactPs is not { IsValid: true })
            {
                var strength = (RPawnPlayerCombat.HitStrength)((isCritical || isKo) ? 2 : 1);
                impactPs = RCombatMove_BatmanCounter.DefaultObject.GetImpactPS(strength);
            }
            if (impactPs is { IsValid: true } && player.WorldInfo?.MyEmitterPool is { IsValid: true } pool)
            {
                var rot = new Rotator { Pitch = -45f, Yaw = _playerYawDeg, Roll = 0f };
                pool.SpawnEmitter(impactPs, contactWorld, rot);
            }
        }
        catch (Exception) { }

        try
        {
            pc.IncCombo(enemy, isKo ? 2 : 1, 1);
        }
        catch (Exception) { }

        if (!isKo)
        {
            uint mask = 1u << Math.Clamp(handSide, 0, 1);
            pulseHaptic(mask, isCritical ? 0.95f : 0.78f, isCritical ? 0.14f : 0.09f, isCritical ? 110f : 90f);
        }

        CounterIndicators.TriggerHitFlash(
            contactWorld,
            -Vector3.UnitZ,
            now,
            380L,
            (isCritical || isKo) ? CounterIndicators.HitStyleCritical : CounterIndicators.HitStyleNormal);
    }

    private static float SampleGroundZ(RPawnPlayer player, Vector3 at, float fallbackPlayerZ)
    {
        try
        {
            var hit = player.Trace(out Vector3 point, out Vector3 normal,
                at - Vector3.UnitZ * 180f, at + Vector3.UnitZ * 80f,
                Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
            if (hit is { IsValid: true } && normal.Z >= 0.70f && float.IsFinite(point.Z))
                return point.Z;
        }
        catch (Exception) { }
        float halfH = player.GetCollisionHeight();
        return fallbackPlayerZ - (float.IsFinite(halfH) && halfH > 30f ? halfH : 88f);
    }

    private static void ZeroHorizontalMotion(RPawnPlayer player)
    {
        try
        {
            var v = player.Velocity;
            if (v.X != 0f || v.Y != 0f) player.Velocity = new Vector3(0f, 0f, v.Z);
            var a = player.Acceleration;
            if (a.X != 0f || a.Y != 0f) player.Acceleration = new Vector3(0f, 0f, a.Z);
        }
        catch (Exception) { }
    }

    private static void DeferOtherEnemyAttacks(RBMCombatManager manager, RPawnPlayer player, RPawnVillain victim)
    {
        try
        {
            manager.DelayNextAttack(1.8f);
            var list = manager.UniqueCombatantList;
            for (int i = 0; i < list.Count; ++i)
            {
                var other = list[i].Pawn;
                if (other is not { IsValid: true } || other.Ptr == victim.Ptr) continue;
                if (other.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk && atk.Target == player)
                {
                    try { atk.ExitMove(); } catch (Exception) { }
                }
                else if (other.CombatMove is RCombatMove_VillainSimultaneousAttack { IsValid: true } grp && grp.Target == player)
                {
                    try { grp.ExitMove(); } catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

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

    private static float HorizontalDistSq(Vector3 a, Vector3 b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return dx * dx + dy * dy;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
