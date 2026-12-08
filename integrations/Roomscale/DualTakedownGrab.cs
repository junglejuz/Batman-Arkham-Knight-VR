#nullable enable
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Original VR combat mechanic for Batman: Arkham Knight's native Dual / Team Takedowns
// (both Partner Dual Play Takedowns and Batmobile Assist Takedowns):
// 1. When a Dual / Batmobile Takedown is ready and neither trigger nor grip is held, shows the
//    Arkham Shadow Predator Pull_Hand reach indicator on the headset-targeted enemy.
// 2. Reaching forward with both open hands (exact Shadow PlayerStealthTakedown reach math)
//    transfers Batman cleanly to the front of the enemy and attaches both hands to their shoulders.
// 3. While held, player locomotion is locked (hold Left Stick to break out cleanly) and the enemy
//    is immobilized in a front struggle/stunned loop (cannot move or attack).
// 4. Raising both hands upward triggers Arkham Knight's native Dual Play or Batmobile Takedown.
internal sealed class DualTakedownGrab
{
    // --- Tunable acquisition, transfer, and cooldown parameters ---
    internal static float MaxGrabRangeUu = 950f;
    internal static float FrontStandoffUu = 74f;
    internal static float TransferSpeedUuPerMs = 7.2f;
    internal static long TransferMaxDurationMs = 380;
    internal static long HoldTimeoutMs = 3200;
    internal static long GrabCooldownMs = 700;

    // --- Independent per-hand shoulder attach spatial offsets (live-updated from F8 VR menu tuner) ---
    internal static Vector3 LeftShoulderPosOffset = new(7.5f, 3.5f, 5.5f);
    internal static Vector3 LeftShoulderRotOffsetDeg = new(0f, 0f, 0f);
    internal static Vector3 RightShoulderPosOffset = new(7.5f, 3.5f, 5.5f);
    internal static Vector3 RightShoulderRotOffsetDeg = new(0f, 0f, 0f);
    internal static float HandEntryBlendMs = 95f;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    private static unsafe delegate* unmanaged<float*, void> _readDualHoldTuning;
    private static unsafe delegate* unmanaged<int> _readVrMenuOpen;
    private static bool _nativeResolved;

    private static unsafe void EnsureNativeBound()
    {
        if (_nativeResolved) return;
        nint module = GetModuleHandleW("dinput8Hooked.dll");
        if (module == 0) module = GetModuleHandleW("dinput8.dll");
        if (module == 0) return;
        _nativeResolved = true;
        _readDualHoldTuning = (delegate* unmanaged<float*, void>)GetProcAddress(module, "akvr_dual_hold_tuning_read");
        _readVrMenuOpen = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_ladder_tuning_menu");
    }

    internal static unsafe bool IsMenuOpen()
    {
        EnsureNativeBound();
        return _readVrMenuOpen != null && _readVrMenuOpen() == 1;
    }

    internal static unsafe void PollNativeTuning()
    {
        EnsureNativeBound();
        if (_readDualHoldTuning == null) return;
        float* values = stackalloc float[19];
        _readDualHoldTuning(values);
        Vector3 overallPos = new(values[0], values[1], values[2]);
        Vector3 overallRot = new(values[3], values[4], values[5]);
        Vector3 leftPos = new(values[6], values[7], values[8]);
        Vector3 leftRot = new(values[9], values[10], values[11]);
        Vector3 rightPos = new(values[12], values[13], values[14]);
        Vector3 rightRot = new(values[15], values[16], values[17]);
        float standoff = values[18];
        if (IsFinite(overallPos) && IsFinite(leftPos) && IsFinite(rightPos))
        {
            LeftShoulderPosOffset = overallPos + leftPos;
            RightShoulderPosOffset = overallPos + rightPos;
        }
        if (IsFinite(overallRot) && IsFinite(leftRot) && IsFinite(rightRot))
        {
            LeftShoulderRotOffsetDeg = overallRot + leftRot;
            RightShoulderRotOffsetDeg = overallRot + rightRot;
        }
        if (float.IsFinite(standoff) && standoff >= 50f && standoff <= 115f)
            FrontStandoffUu = standoff;
    }

    // --- Clean C# events for layering future VR-native feedback or mechanics ---
    internal static event Action<RPawnVillain, DualTakedownMode>? OnEnemyGrabbed;
    internal static event Action<RPawnVillain, DualTakedownMode>? OnDualTakedownTriggered;
    internal static event Action<RPawnVillain, string>? OnGrabReleased;

    private enum GrabPhase { Idle, Transferring, Holding }

    private static readonly FName LeftUpperArmBone = new("Bip01_L_UpperArm");
    private static readonly FName RightUpperArmBone = new("Bip01_R_UpperArm");
    private static readonly FName LeftClavicleBone = new("Bip01_L_Clavicle");
    private static readonly FName RightClavicleBone = new("Bip01_R_Clavicle");
    private static readonly FName Spine2Bone = new("Bip01_Spine2");

    private static DualTakedownGrab? _active;

    internal static bool IsActive => _active is { _phase: not GrabPhase.Idle };
    internal static bool IsTransferring => _active is { _phase: GrabPhase.Transferring };
    internal static bool IsHoldingEnemy => _active is { _phase: GrabPhase.Holding };
    internal static nint HeldEnemyPtr => _active is { _phase: not GrabPhase.Idle, _target: { IsValid: true } t } ? t.Ptr : 0;
    internal static bool IsHeldEnemy(nint pawnPtr) => pawnPtr != 0 && pawnPtr == HeldEnemyPtr;
    internal static RPawnVillain? IndicatorTarget => _active?._indicatorTarget;
    internal static RPawnVillain? HeldEnemy => _active is { _phase: GrabPhase.Holding } a ? a._target : null;
    internal static DualTakedownMode AvailableMode => _active?._availableMode ?? DualTakedownMode.None;
    internal static float LiftProgress => _active is { _phase: GrabPhase.Holding } a ? a._lift.Progress : 0f;
    internal static float StickBreakProgress => _active is { _phase: GrabPhase.Holding } a ? a._stickBreak.Progress : 0f;

    internal delegate bool MoveSafeDelegate(RPawnPlayer player, Vector3 dir, float totalDist, out float movedTotal);

    private GrabPhase _phase;
    private DualTakedownMode _availableMode;
    private DualTakedownMode _lastLoggedMode;
    private DualTakedownMode _activeMode;
    private RPawnVillain? _indicatorTarget;
    private RPawnVillain? _target;
    private nint _ownerPawnPtr;
    private int _healthAtStart;
    private long _transferUntil;
    private long _holdStartedAt;
    private long _cooldownUntil;
    private Vector3 _holdEnemyAnchor;
    private DualTakedownMath.ReachTracker _reach;
    private DualTakedownMath.LiftTracker _lift;
    private DualTakedownMath.StickBreakTracker _stickBreak;

    // Live cached enemy shoulder transforms (updated each combat tick while Holding, read by ArmIkProbe)
    private bool _shouldersValid;
    private readonly Vector3[] _shoulderWorld = new Vector3[2];
    private Vector3 _towardPlayerHoriz = Vector3.UnitX;
    private Vector3 _playerRightHoriz = Vector3.UnitY;
    private readonly bool[] _entryCaptured = new bool[2];
    private readonly Quaternion[] _entryRot = new Quaternion[2];

    internal DualTakedownGrab()
    {
        _active = this;
        ShadowEnemyAi.IsEnemyHeld = IsHeldEnemy;
        ShadowEnemyAi.IsPlayerHoldingEnemy = () => IsActive;
    }

    internal void Reset()
    {
        if (_target is { IsValid: true } held)
            EnemyAnimPlayer.StopHeldStruggle(held);
        _phase = GrabPhase.Idle;
        _availableMode = DualTakedownMode.None;
        _lastLoggedMode = DualTakedownMode.None;
        _activeMode = DualTakedownMode.None;
        _indicatorTarget = null;
        _target = null;
        _ownerPawnPtr = 0;
        _healthAtStart = 0;
        _transferUntil = 0;
        _holdStartedAt = 0;
        _shouldersValid = false;
        _entryCaptured[0] = _entryCaptured[1] = false;
        _reach.Reset();
        _lift.Reset();
        _stickBreak.Reset();
    }

    internal static bool IsNativeDualTakedownMove(RCombatMove? move) =>
        move is RCombatMove_DualTakedown or RCombatMove_BatmanBatmobileTakedown;

    internal bool UpdateSearching(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain? gazeTarget,
        Vector3 eye,
        Vector3 gazeForward,
        ReadOnlySpan<bool> handValid,
        ReadOnlySpan<Vector3> handLocal,
        ReadOnlySpan<Vector3> handWorld,
        ReadOnlySpan<float> handGrip,
        ReadOnlySpan<float> handTrigger,
        bool suppressed,
        long now,
        double seconds,
        Action<uint, float, float, float> pulseHaptic,
        Action? playTravelSfx = null)
    {
        _active = this;
        PollNativeTuning();
        _indicatorTarget = null;
        _availableMode = DualTakedownMode.None;

        if (suppressed || _phase != GrabPhase.Idle || now < _cooldownUntil ||
            player.CombatMove != null || player.RemovingCombatMove != null ||
            player.CurrentSpecialMove != null ||
            !IsValidGrabTarget(gazeTarget))
        {
            _reach.Reset();
            return false;
        }

        Vector3 toEnemy = gazeTarget!.Location - player.Location;
        toEnemy.Z = 0f;
        if (toEnemy.LengthSquared() > MaxGrabRangeUu * MaxGrabRangeUu)
        {
            _reach.Reset();
            return false;
        }

        if (!DualTakedownMath.AreBothHandsOpen(handValid, handGrip, handTrigger))
        {
            _reach.Reset();
            return false;
        }

        DualTakedownMode mode = DetectAvailableMode(pc, player, manager, gazeTarget);
        if (mode == DualTakedownMode.None)
        {
            _reach.Reset();
            return false;
        }

        _indicatorTarget = gazeTarget;
        _availableMode = mode;
        if (_lastLoggedMode != mode)
        {
            _lastLoggedMode = mode;
            Debug.Log($"AKVR dual grab: ready mode={mode} target={gazeTarget.Ptr} dist={toEnemy.Length():F0}uu");
        }

        Vector3 targetPoint = ComputeTargetReachPoint(gazeTarget);
        if (!_reach.Sample(eye, targetPoint, gazeForward, handValid, handLocal, handWorld,
            handGrip, handTrigger, now, seconds))
            return false;

        // Open-hand Arkham Shadow reach succeeded -> begin transfer to front of enemy!
        _phase = GrabPhase.Transferring;
        _activeMode = mode;
        _target = gazeTarget;
        _ownerPawnPtr = player.Ptr;
        _healthAtStart = player.Health;
        _transferUntil = now + TransferMaxDurationMs;
        _indicatorTarget = null;
        _shouldersValid = false;
        _entryCaptured[0] = _entryCaptured[1] = false;
        _reach.Reset();
        _lift.Reset();
        _stickBreak.Reset();

        CancelEnemyAttack(gazeTarget);
        playTravelSfx?.Invoke();
        pulseHaptic(3u, 0.45f, 0.08f, 120f);
        Debug.Log($"AKVR dual grab: reach accepted mode={mode} target={gazeTarget.Ptr} dist={toEnemy.Length():F0}uu");
        return true;
    }

    internal bool UpdateActive(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        Vector3 gazeForward,
        float gazeYawDeg,
        Vector2 leftStick,
        ReadOnlySpan<bool> handValid,
        ReadOnlySpan<Vector3> handLocal,
        long dtMs,
        long now,
        double seconds,
        MoveSafeDelegate moveSafeChunks,
        Action<RPawnVillain, float> faceTargetYaw,
        Action<uint, float, float, float> pulseHaptic)
    {
        _active = this;
        if (_phase == GrabPhase.Idle) return false;
        PollNativeTuning();
        bool tuningMenuOpen = IsMenuOpen();

        if (_ownerPawnPtr != player.Ptr || player.Health <= 0 ||
            (!tuningMenuOpen && player.Health < _healthAtStart) ||
            EnemyGrabHandler.IsPlayerGrabbed || IsNativeDualTakedownMove(player.CombatMove))
        {
            Release("player interrupted", now, pulseHaptic, vibrate: false);
            return false;
        }

        if (!IsValidGrabTarget(_target))
        {
            Release("target invalid", now, pulseHaptic, vibrate: false);
            return false;
        }

        var enemy = _target!;
        SuppressAllEnemyAttacksOnPlayer(manager, player);
        CancelEnemyAttack(enemy);
        FaceEnemyToward(enemy, player.Location);
        ZeroActorMotion(enemy);

        if (_phase == GrabPhase.Transferring)
        {
            if (now >= _transferUntil)
            {
                float remSq = HorizontalDistSq(player.Location, enemy.Location);
                float maxArrive = FrontStandoffUu + 55f;
                if (remSq <= maxArrive * maxArrive)
                {
                    EnterHold(player, enemy, gazeYawDeg, now, seconds, faceTargetYaw, pulseHaptic);
                    return true;
                }
                Release("transfer timeout", now, pulseHaptic, vibrate: false);
                return false;
            }

            Vector3 delta = enemy.Location - player.Location;
            if (MathF.Abs(delta.Z) > 150f)
            {
                Release("elevation blocked", now, pulseHaptic, vibrate: false);
                return false;
            }
            delta.Z = 0f;
            float dist = delta.Length();
            float stop = MathF.Max(FrontStandoffUu, player.GetCollisionRadius() + enemy.GetCollisionRadius() + 10f);

            if (dist <= stop + 14f)
            {
                EnterHold(player, enemy, gazeYawDeg, now, seconds, faceTargetYaw, pulseHaptic);
                return true;
            }

            float step = MathF.Min(dist - stop, dtMs * TransferSpeedUuPerMs);
            Vector3 dir = delta / dist;
            bool movedCleanly = moveSafeChunks(player, dir, step, out float moved);
            float rem = MathF.Sqrt(HorizontalDistSq(player.Location, enemy.Location));
            if (rem <= stop + 22f)
            {
                EnterHold(player, enemy, gazeYawDeg, now, seconds, faceTargetYaw, pulseHaptic);
                return true;
            }
            if (!movedCleanly && moved < 3.5f)
            {
                if (rem <= stop + 52f)
                {
                    EnterHold(player, enemy, gazeYawDeg, now, seconds, faceTargetYaw, pulseHaptic);
                    return true;
                }
                Release("transfer blocked", now, pulseHaptic, vibrate: false);
                return false;
            }
            return true;
        }

        // --- Phase.Holding ---
        ZeroActorMotion(player);

        // Keep held enemy pinned cleanly in front of Batman so they cannot walk away or slide off-center.
        Vector3 drift = _holdEnemyAnchor - enemy.Location;
        drift.Z = 0f;
        if (drift.LengthSquared() > 2.5f * 2.5f && drift.LengthSquared() < 120f * 120f)
        {
            try { enemy.Move(drift); } catch (Exception) { }
        }

        // Keep front-facing struggle / stunned animation looping while held.
        EnemyAnimPlayer.PlayHeldStruggleLoop(enemy, player, now);

        // Update live shoulder bone anchors for ArmIkProbe.
        RefreshShoulderAnchors(player, enemy, gazeForward);

        // While F8 VR menu is open, freeze the hold pose & timeout so the user can live-tune
        // hand offsets and standoff distance without breaking out or triggering the takedown!
        if (tuningMenuOpen)
        {
            _holdStartedAt += Math.Clamp(dtMs, 0, 100);
            _stickBreak.Reset();
            _lift.Begin(now, seconds);
            AdjustLiveTuningStandoff(player, enemy, moveSafeChunks);
            return true;
        }

        // Hold Left Stick backward to break out of the shoulder hold cleanly.
        if (_stickBreak.Update(leftStick, dtMs))
        {
            Release("left stick held backward", now, pulseHaptic, vibrate: true);
            return false;
        }

        // Timeout: enemy breaks free if the player does not perform the upward gesture in time.
        if (HoldTimeoutMs > 0 && now - _holdStartedAt >= HoldTimeoutMs)
        {
            pulseHaptic(3u, 0.65f, 0.14f, 110f);
            Release("enemy broke free (timeout)", now, pulseHaptic, vibrate: false);
            return false;
        }

        // Synchronized two-hand upward lift gesture -> trigger native Dual / Batmobile Takedown!
        if (_lift.Sample(handValid, handLocal, now, seconds))
        {
            var mode = _activeMode;
            Debug.Log($"AKVR dual grab: upward lift detected -> triggering {mode} on target={enemy.Ptr}");
            bool triggered = TriggerNativeDualTakedown(pc, player, manager, enemy, mode, gazeYawDeg, faceTargetYaw, pulseHaptic, now);
            if (triggered)
            {
                OnDualTakedownTriggered?.Invoke(enemy, mode);
                _cooldownUntil = now + 1100;
                Reset();
                return false;
            }
            // If native move refused momentarily (e.g. tight wall clearance), keep holding briefly with a subtle buzz
            // or release if dual takedown is no longer available.
            if (DetectAvailableMode(pc, player, manager, enemy) == DualTakedownMode.None)
            {
                Release("takedown no longer available", now, pulseHaptic, vibrate: true);
                return false;
            }
            _lift.Begin(now, seconds);
            pulseHaptic(3u, 0.35f, 0.08f, 95f);
        }

        return true;
    }

    // Called from ArmIkProbe.UpdateArm to attach Batman's left & right hands to the held enemy's shoulders.
    internal static bool TryApplyShoulderHandGrip(
        int side,
        long now,
        Vector3 visibleWrist,
        Quaternion visibleRotation,
        Vector3 palmFacingLocal,
        Vector3 palmForwardLocal,
        Vector3 palmCenterLocal,
        ref Vector3 wristPosition,
        ref Quaternion wristRotation)
    {
        var self = _active;
        if (self == null || self._phase != GrabPhase.Holding || !self._shouldersValid || side is < 0 or > 1)
            return false;
        PollNativeTuning();

        Vector3 offset = side == 0 ? LeftShoulderPosOffset : RightShoulderPosOffset;
        Vector3 rotTrim = side == 0 ? LeftShoulderRotOffsetDeg : RightShoulderRotOffsetDeg;

        DualTakedownMath.ComputeShoulderPalmFrame(
            side,
            self._shoulderWorld[side],
            self._towardPlayerHoriz,
            self._playerRightHoriz,
            offset,
            out var palmWorld,
            out var palmNormalWorld,
            out var fingerForwardWorld);

        if (!LadderGripMotion.TryPalmRotation(palmFacingLocal, palmForwardLocal, palmNormalWorld, fingerForwardWorld, out var targetRot))
            return false;

        if (rotTrim != Vector3.Zero)
            targetRot = LadderGripMotion.TuneWrist(targetRot, palmFacingLocal, palmForwardLocal, rotTrim);

        if (!self._entryCaptured[side])
        {
            self._entryCaptured[side] = true;
            self._entryRot[side] = visibleRotation;
        }

        float t = Math.Clamp((now - self._holdStartedAt) / MathF.Max(1f, HandEntryBlendMs), 0f, 1f);
        t = t * t * (3f - 2f * t);
        wristRotation = Quaternion.Slerp(self._entryRot[side], targetRot, t);
        wristPosition = LadderGripMotion.WristAtPalm(palmWorld, palmCenterLocal, wristRotation);
        return true;
    }

    private void EnterHold(
        RPawnPlayer player,
        RPawnVillain enemy,
        float gazeYawDeg,
        long now,
        double seconds,
        Action<RPawnVillain, float> faceTargetYaw,
        Action<uint, float, float, float> pulseHaptic)
    {
        _phase = GrabPhase.Holding;
        _holdStartedAt = now;
        _holdEnemyAnchor = enemy.Location;
        _entryCaptured[0] = _entryCaptured[1] = false;
        _lift.Begin(now, seconds);
        _stickBreak.Reset();

        ZeroActorMotion(player);
        ZeroActorMotion(enemy);
        FaceEnemyToward(enemy, player.Location);
        faceTargetYaw(enemy, 10f);
        EnemyAnimPlayer.PlayHeldStruggleLoop(enemy, player, now);
        RefreshShoulderAnchors(player, enemy, player.Rotation.ToDirection());

        pulseHaptic(3u, 0.72f, 0.14f, 145f);
        OnEnemyGrabbed?.Invoke(enemy, _activeMode);
        Debug.Log($"AKVR dual grab: holding shoulders mode={_activeMode} target={enemy.Ptr} dist={MathF.Sqrt(HorizontalDistSq(player.Location, enemy.Location)):F0}uu");
    }

    private void Release(string reason, long now, Action<uint, float, float, float> pulseHaptic, bool vibrate)
    {
        var releasedTarget = _target;
        if (releasedTarget is { IsValid: true })
            EnemyAnimPlayer.StopHeldStruggle(releasedTarget);
        if (vibrate)
            pulseHaptic(3u, 0.30f, 0.08f, 95f);
        _cooldownUntil = now + GrabCooldownMs;
        Reset();
        if (releasedTarget != null)
            OnGrabReleased?.Invoke(releasedTarget, reason);
        Debug.Log($"AKVR dual grab: released ({reason})");
    }

    private bool TriggerNativeDualTakedown(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain target,
        DualTakedownMode preferredMode,
        float gazeYawDeg,
        Action<RPawnVillain, float> faceTargetYaw,
        Action<uint, float, float, float> pulseHaptic,
        long now)
    {
        // Release our pose hook and restore hit/move eligibility before handing off to Arkham Knight's native move.
        EnemyAnimPlayer.StopHeldStruggle(target);
        try
        {
            target.bCanBeHitInCombat = true;
            if (target.Physics != Actor.EPhysics.PHYS_Walking)
                target.SetPhysics(Actor.EPhysics.PHYS_Walking);
        }
        catch (Exception) { }

        // Align controller and player facing squarely toward the held enemy so native spatial checks accept immediately.
        faceTargetYaw(target, 0f);
        try
        {
            Vector3 toEnemy = target.Location - player.Location;
            if (toEnemy.X * toEnemy.X + toEnemy.Y * toEnemy.Y > 1f)
            {
                float yawDeg = MathF.Atan2(toEnemy.Y, toEnemy.X) * (180f / MathF.PI);
                var pcRot = pc.Rotation;
                pcRot.Yaw = yawDeg;
                pc.SetRotation(pcRot);
            }
        }
        catch (Exception) { }

        bool ok = false;
        if (preferredMode == DualTakedownMode.PartnerDualPlay)
        {
            ok = TryTriggerPartnerDualTakedown(pc, player, target);
            if (!ok && IsBatmobileAssistAvailable(pc, player, manager, target))
                ok = TryTriggerBatmobileTakedown(pc, player, manager, target);
        }
        else if (preferredMode == DualTakedownMode.BatmobileAssist)
        {
            ok = TryTriggerBatmobileTakedown(pc, player, manager, target);
            if (!ok && IsPartnerDualPlayAvailable(pc, player))
                ok = TryTriggerPartnerDualTakedown(pc, player, target);
        }

        if (ok)
            pulseHaptic(3u, 0.95f, 0.24f, 160f);
        return ok;
    }

    private static bool TryTriggerPartnerDualTakedown(RPlayerControllerCombat pc, RPawnPlayer player, RPawnVillain target)
    {
        try
        {
            if (player is RPawnPlayerCombat playerCombat &&
                player.WorldInfo?.Game is RGameInfo gameInfo &&
                gameInfo.GetDualPlayPawn() is RPawnPlayerCombat { IsValid: true } buddy)
            {
                bool spawned = playerCombat.SpawnDualComboTakeDown(target, buddy);
                if (spawned || player.CombatMove is RCombatMove_DualTakedown)
                {
                    if (pc.CanDoDualPlayTakedown())
                        pc.SpendDualPlayAdrenaline();
                    Debug.Log($"AKVR dual grab: spawned Partner Dual Takedown via SpawnDualComboTakeDown target={target.Ptr}");
                    return true;
                }
            }
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR dual grab: SpawnDualComboTakeDown exception: {error.Message}");
        }

        try
        {
            if (pc.TrySpawnDualComboTakedown(bOverrideCurrentMove: true) || player.CombatMove is RCombatMove_DualTakedown)
            {
                Debug.Log("AKVR dual grab: spawned Partner Dual Takedown via TrySpawnDualComboTakedown");
                return true;
            }
            if (pc.TrySpawnDualPlayMove() || player.CombatMove is RCombatMove_DualTakedown)
            {
                Debug.Log("AKVR dual grab: spawned Partner Dual Takedown via TrySpawnDualPlayMove");
                return true;
            }
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR dual grab: TrySpawnDualComboTakedown exception: {error.Message}");
        }
        return false;
    }

    private static bool TryTriggerBatmobileTakedown(RPlayerControllerCombat pc, RPawnPlayer player,
        RBMCombatManager manager, RPawnVillain target)
    {
        try
        {
            if (player is not RPawnPlayerCombat playerCombat) return false;
            var batmobile = FindBatmobile(pc, player);
            if (batmobile is not { IsValid: true }) return false;

            try { manager.SetCurrBatmobileTakedownTarget(target); } catch (Exception) { }
            playerCombat.SpawnBatmobileTakedown(batmobile, target);
            if (player.CombatMove is RCombatMove_BatmanBatmobileTakedown)
            {
                if (pc.IsBatmobileTakedownReady())
                    pc.SpendBatmobileTakedownAdrenaline();
                Debug.Log($"AKVR dual grab: spawned Batmobile Assist Takedown target={target.Ptr}");
                return true;
            }
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR dual grab: SpawnBatmobileTakedown exception: {error.Message}");
        }
        return false;
    }

    private static RVehicleBatmobileBase? FindBatmobile(RPlayerControllerCombat pc, RPawnPlayer player)
    {
        try
        {
            var car = pc.BatmobilePawn;
            if (car is { IsValid: true }) return car;
        }
        catch (Exception) { }
        if (player.WorldInfo?.Game is not RGameInfo gi) return null;
        try
        {
            var car = gi.GetBatmobile();
            if (car is { IsValid: true }) return car;
        }
        catch (Exception) { }
        try
        {
            var car = gi.Batmobile;
            if (car is { IsValid: true }) return car;
        }
        catch (Exception) { }
        return null;
    }

    internal static DualTakedownMode DetectAvailableMode(
        RPlayerControllerCombat pc,
        RPawnPlayer player,
        RBMCombatManager manager,
        RPawnVillain target)
    {
        if (IsPartnerDualPlayAvailable(pc, player))
            return DualTakedownMode.PartnerDualPlay;
        if (IsBatmobileAssistAvailable(pc, player, manager, target))
            return DualTakedownMode.BatmobileAssist;
        return DualTakedownMode.None;
    }

    private static bool IsPartnerDualPlayAvailable(RPlayerControllerCombat pc, RPawnPlayer player)
    {
        try
        {
            if (!pc.CanDoDualPlayTakedown()) return false;
            return player.WorldInfo?.Game is RGameInfo gi && gi.GetDualPlayPawn() is RPawnPlayerCombat { IsValid: true };
        }
        catch (Exception) { return false; }
    }

    private static bool IsBatmobileAssistAvailable(RPlayerControllerCombat pc, RPawnPlayer player,
        RBMCombatManager manager, RPawnVillain target)
    {
        try
        {
            if (!pc.IsBatmobileTakedownReady()) return false;
            if (player is not RPawnPlayerCombat playerCombat) return false;
            if (FindBatmobile(pc, player) is not { IsValid: true }) return false;

            if (manager.CurrBatmobileTakedownTarget is { IsValid: true } current && current.Ptr == target.Ptr)
                return true;

            if (!pc.IsBatmobileTakedownAllowed()) return false;
            return manager.IsPosWithinBatmobileTakedownRange(target, target.Location, playerCombat) &&
                manager.DoesPosPassBatmobileTakedownLOSChecks(target.Location, target, playerCombat);
        }
        catch (Exception) { return false; }
    }

    private void RefreshShoulderAnchors(RPawnPlayer player, RPawnVillain enemy, Vector3 fallbackForward)
    {
        Vector3 toPlayer = player.Location - enemy.Location;
        toPlayer.Z = 0f;
        Vector3 toward = toPlayer.LengthSquared() > 1f
            ? Vector3.Normalize(toPlayer)
            : (fallbackForward.LengthSquared() > 0.01f ? -Vector3.Normalize(new Vector3(fallbackForward.X, fallbackForward.Y, 0f)) : Vector3.UnitX);
        // Facing the enemy (along -toward), Batman's right axis is cross(UnitZ, -toward)
        Vector3 right = Vector3.Cross(Vector3.UnitZ, -toward);
        right = right.LengthSquared() > 0.001f ? Vector3.Normalize(right) : Vector3.UnitY;

        _towardPlayerHoriz = toward;
        _playerRightHoriz = right;

        // Facing the enemy from the front:
        // - Batman's LEFT hand (side 0) grabs the enemy's RIGHT shoulder (Bip01_R_UpperArm / R_Clavicle).
        // - Batman's RIGHT hand (side 1) grabs the enemy's LEFT shoulder (Bip01_L_UpperArm / L_Clavicle).
        Vector3 fallbackBase = enemy.Location + Vector3.UnitZ * 42f;
        _shoulderWorld[0] = SampleShoulderBone(enemy, RightUpperArmBone, RightClavicleBone, fallbackBase - right * 17f);
        _shoulderWorld[1] = SampleShoulderBone(enemy, LeftUpperArmBone, LeftClavicleBone, fallbackBase + right * 17f);
        _shouldersValid = IsFinite(_shoulderWorld[0]) && IsFinite(_shoulderWorld[1]);
    }

    private static Vector3 SampleShoulderBone(RPawnVillain enemy, FName upperArm, FName clavicle, Vector3 fallback)
    {
        if (enemy.Mesh is not { IsValid: true } mesh) return fallback;
        try
        {
            Vector3 arm = mesh.GetBoneLocation(upperArm, 0);
            if (!IsFinite(arm) || arm.LengthSquared() < 1f) return fallback;
            Vector3 clav = mesh.GetBoneLocation(clavicle, 0);
            if (IsFinite(clav) && clav.LengthSquared() > 1f && Vector3.DistanceSquared(arm, clav) < 35f * 35f)
                return Vector3.Lerp(arm, clav, 0.22f);
            return arm;
        }
        catch (Exception) { return fallback; }
    }

    private static Vector3 ComputeTargetReachPoint(RPawnVillain enemy)
    {
        if (enemy.Mesh is { IsValid: true } mesh)
        {
            try
            {
                Vector3 spine = mesh.GetBoneLocation(Spine2Bone, 0);
                if (IsFinite(spine) && spine.LengthSquared() > 1f)
                    return spine + Vector3.UnitZ * 8f;
            }
            catch (Exception) { }
        }
        return enemy.Location + Vector3.UnitZ * 32f;
    }

    private static void AdjustLiveTuningStandoff(RPawnPlayer player, RPawnVillain enemy, MoveSafeDelegate moveSafeChunks)
    {
        Vector3 fromEnemy = player.Location - enemy.Location;
        fromEnemy.Z = 0f;
        float dist = fromEnemy.Length();
        if (dist < 1f) return;
        float desired = MathF.Max(FrontStandoffUu, player.GetCollisionRadius() + enemy.GetCollisionRadius() + 4f);
        float err = desired - dist;
        if (MathF.Abs(err) <= 1.5f) return;
        Vector3 dir = (fromEnemy / dist) * MathF.Sign(err);
        float step = MathF.Min(MathF.Abs(err), 12f);
        moveSafeChunks(player, dir, step, out _);
    }

    private static void SuppressAllEnemyAttacksOnPlayer(RBMCombatManager manager, RPawnPlayer player)
    {
        try
        {
            manager.DelayNextAttack(1.5f);
            var list = manager.UniqueCombatantList;
            for (int i = 0; i < list.Count; ++i)
            {
                var other = list[i].Pawn;
                if (other is not { IsValid: true }) continue;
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

    private static void CancelEnemyAttack(RPawnVillain enemy)
    {
        try
        {
            if (enemy.CombatMove is RCombatMove_VillainAttack { IsValid: true } atk)
                atk.ExitMove();
            else if (enemy.CombatMove is RCombatMove_VillainSimultaneousAttack { IsValid: true } grp)
                grp.ExitMove();
        }
        catch (Exception) { }
    }

    private static void FaceEnemyToward(RPawnVillain enemy, Vector3 playerLoc)
    {
        try
        {
            Vector3 d = playerLoc - enemy.Location;
            if (d.X * d.X + d.Y * d.Y < 1f) return;
            float yawDeg = MathF.Atan2(d.Y, d.X) * (180f / MathF.PI);
            enemy.bLockDesiredRotation = false;
            enemy.bDesiredRotationSet = false;
            var r = enemy.Rotation;
            r.Yaw = yawDeg;
            enemy.SetRotation(r);
        }
        catch (Exception) { }
    }

    private static void ZeroActorMotion(Actor actor)
    {
        try
        {
            actor.Velocity = Vector3.Zero;
            actor.Acceleration = Vector3.Zero;
        }
        catch (Exception) { }
    }

    private static bool IsValidGrabTarget(RPawnVillain? enemy) =>
        enemy is { IsValid: true, bDeleteMe: false, Health: > 0, Physics: Actor.EPhysics.PHYS_Walking } &&
        !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable() &&
        !enemy.IsBoss() && !EnemyAnimPlayer.IsKoPending(enemy);

    private static float HorizontalDistSq(Vector3 a, Vector3 b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return dx * dx + dy * dy;
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
