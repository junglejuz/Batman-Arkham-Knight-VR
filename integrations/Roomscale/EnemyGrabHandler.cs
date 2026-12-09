using System;
using System.Numerics;
using BmSDK.BmGame;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Handles native enemy grab combat moves (RCombatMove_VillainUnarmedGrab / RCombatMove_JokerBoxerGrab
// and RCombatMove_VillainChargeAttack pin) in VR:
// - Exposes IsPlayerGrabbed so MotionCombat, ArmIkProbe, CapeStunTrace, BatarangHandThrow, and native
//   left-stick movement lock suppress VR gestures/dodges and let hands follow the native animation.
// - Detects a synchronized both-arms side-arc shake in HMD-local space (+Y right / -Y left) and feeds
//   the native break-free strike hook (StartCustomStrike / TriggerStrikeAttempted) on RCombatMove_VillainUnarmedGrab.
internal sealed class EnemyGrabHandler
{
    // Tunable both-arms side-arc break-free thresholds (HMD-local meters & m/s)
    private const float MinHandLateralSpeedMps = 0.72f;
    private const float MinAvgLateralSpeedMps = 0.92f;
    private const float MinHandLateralTravelM = 0.085f;
    private const float MinLateralDominance = 0.42f;
    private const float MaxSampleDtSec = 0.085f;
    private const float MaxStepDistSqM = 0.36f * 0.36f;
    private const long ReverseCooldownMs = 175;
    private const long SameDirCooldownMs = 340;
    private const long PendingBufferMs = 240;

    internal static bool IsPlayerGrabbed { get; private set; }
    internal static bool IsFloorAmbush { get; private set; }
    internal static bool NeedsBreakFree { get; private set; }
    internal static int LastBreakFreeDirection { get; private set; }
    internal static long LastBreakFreeImpulseAt { get; private set; }
    internal static int StrikesCompleted { get; private set; }
    internal static int StrikesRequired { get; private set; }

    internal static event Action<int>? OnBreakFreeImpulse;

    private readonly Vector3[] _prevPos = new Vector3[2];
    private readonly bool[] _hasPrev = new bool[2];
    private readonly float[] _arcTravel = new float[2];
    private double _prevSeconds;
    private int _arcDir; // -1 = sweeping left (-Y), +1 = sweeping right (+Y), 0 = idle
    private int _lastTriggerDir;
    private long _lastTriggerAt;
    private long _pendingImpulseUntil;
    private int _pendingImpulseDir;
    private nint _activeGrabPtr;

    internal void Reset()
    {
        IsPlayerGrabbed = false;
        IsFloorAmbush = false;
        NeedsBreakFree = false;
        LastBreakFreeDirection = 0;
        LastBreakFreeImpulseAt = 0;
        StrikesCompleted = 0;
        StrikesRequired = 0;
        _hasPrev[0] = _hasPrev[1] = false;
        _arcTravel[0] = _arcTravel[1] = 0f;
        _prevSeconds = 0.0;
        _arcDir = 0;
        _lastTriggerDir = 0;
        _lastTriggerAt = 0;
        _pendingImpulseUntil = 0;
        _pendingImpulseDir = 0;
        _activeGrabPtr = 0;
    }

    internal static RCombatMove_VillainUnarmedGrab? FindActiveUnarmedGrab(RPawnPlayer player, RBMCombatManager? manager)
    {
        if (player.CombatMove is RCombatMove_VillainUnarmedGrab { IsValid: true } playerGrab &&
            playerGrab.bTargetGrabbed && !playerGrab.bCountered && !playerGrab.bAllowMovementExit)
            return playerGrab;

        if (manager is { IsValid: true })
        {
            var combatants = manager.UniqueCombatantList;
            for (int i = 0; i < combatants.Count; ++i)
            {
                var enemy = combatants[i].Pawn;
                if (enemy is not { IsValid: true } || enemy.Health <= 0) continue;
                if (enemy.CombatMove is RCombatMove_VillainUnarmedGrab { IsValid: true } g &&
                    g.Target == player && g.bTargetGrabbed && !g.bCountered && !g.bAllowMovementExit)
                    return g;
            }
        }
        return null;
    }

    internal static bool IsChargePinActive(RPawnPlayer player, RBMCombatManager? manager)
    {
        if (player.CombatMove is RCombatMove_VillainChargeAttack { IsValid: true } playerCharge &&
            playerCharge.bStartedGrab && !playerCharge.bAllowMovementExit)
            return true;

        if (manager is { IsValid: true })
        {
            var combatants = manager.UniqueCombatantList;
            for (int i = 0; i < combatants.Count; ++i)
            {
                var enemy = combatants[i].Pawn;
                if (enemy is not { IsValid: true } || enemy.Health <= 0) continue;
                if (enemy.CombatMove is RCombatMove_VillainChargeAttack { IsValid: true } c &&
                    c.Target == player && c.bStartedGrab && !c.bAllowMovementExit)
                    return true;
            }
        }
        return false;
    }

    internal bool Update(RPlayerControllerCombat pc, RPawnPlayer player, RBMCombatManager? manager,
        ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, long now, double seconds,
        Action<uint, float, float, float> pulseHaptic)
    {
        var grab = FindActiveUnarmedGrab(player, manager);
        bool chargePin = grab == null && IsChargePinActive(player, manager);
        bool grabbed = grab != null || chargePin;

        if (!grabbed)
        {
            if (IsPlayerGrabbed || _activeGrabPtr != 0)
            {
                Debug.Log("AKVR grab: player released from enemy grab");
                Reset();
            }
            return false;
        }

        nint movePtr = grab != null ? grab.Ptr : 1;
        if (_activeGrabPtr != movePtr)
        {
            _activeGrabPtr = movePtr;
            _hasPrev[0] = _hasPrev[1] = false;
            _arcTravel[0] = _arcTravel[1] = 0f;
            _prevSeconds = 0.0;
            _arcDir = 0;
            _lastTriggerDir = 0;
            _lastTriggerAt = 0;
            _pendingImpulseUntil = 0;
            _pendingImpulseDir = 0;
            if (grab != null)
            {
                Debug.Log($"AKVR grab: entered unarmed grab move={grab.Class?.Name} maxStrikes={grab.MaxStrikes}");
                pulseHaptic(3u, 0.55f, 0.14f, 120f);
            }
            else
            {
                Debug.Log("AKVR grab: entered charge pin");
            }
        }

        IsPlayerGrabbed = true;
        IsFloorAmbush = chargePin;
        bool struggle = grab != null && !grab.bBreakout;
        NeedsBreakFree = struggle;
        StrikesCompleted = grab != null ? grab.NumStrikes : 0;
        StrikesRequired = grab != null ? Math.Max(grab.MaxStrikes, 1) : 0;

        if (!struggle || grab == null)
        {
            _pendingImpulseUntil = 0;
            return true;
        }

        // Sample synchronized both-arms side-arc gesture in HMD-local space (+Y right, -Y left).
        int detectedDir = SampleBothArmsSideArc(handValid, handLocal, now, seconds);
        if (detectedDir != 0)
        {
            _pendingImpulseDir = detectedDir;
            _pendingImpulseUntil = now + PendingBufferMs;
        }

        // Fire immediately if we have a fresh or buffered arc impulse and the native grab accepts it.
        if (_pendingImpulseUntil != 0 && now <= _pendingImpulseUntil)
        {
            if (TryTriggerNativeBreakFree(pc, grab, _pendingImpulseDir, now, pulseHaptic))
                _pendingImpulseUntil = 0;
        }
        else if (_pendingImpulseUntil != 0 && now > _pendingImpulseUntil)
        {
            _pendingImpulseUntil = 0;
        }

        return true;
    }

    private int SampleBothArmsSideArc(ReadOnlySpan<bool> handValid, ReadOnlySpan<Vector3> handLocal, long now, double seconds)
    {
        if (!handValid[0] || !handValid[1])
        {
            _hasPrev[0] = _hasPrev[1] = false;
            _arcTravel[0] = _arcTravel[1] = 0f;
            _arcDir = 0;
            _prevSeconds = seconds;
            return 0;
        }

        float dt = _prevSeconds > 0.0 ? (float)(seconds - _prevSeconds) : 0f;
        _prevSeconds = seconds;

        if (!_hasPrev[0] || !_hasPrev[1] || dt <= 0.0005f || dt > MaxSampleDtSec)
        {
            _prevPos[0] = handLocal[0];
            _prevPos[1] = handLocal[1];
            _hasPrev[0] = _hasPrev[1] = true;
            if (dt > MaxSampleDtSec)
            {
                _arcTravel[0] = _arcTravel[1] = 0f;
                _arcDir = 0;
            }
            return 0;
        }

        Vector3 dL = handLocal[0] - _prevPos[0];
        Vector3 dR = handLocal[1] - _prevPos[1];
        _prevPos[0] = handLocal[0];
        _prevPos[1] = handLocal[1];

        if (dL.LengthSquared() > MaxStepDistSqM || dR.LengthSquared() > MaxStepDistSqM)
        {
            _arcTravel[0] = _arcTravel[1] = 0f;
            _arcDir = 0;
            return 0;
        }

        Vector3 vL = dL / dt;
        Vector3 vR = dR / dt;
        float speedL = vL.Length();
        float speedR = vR.Length();

        // Both hands moving laterally in the SAME direction (+Y = right, -Y = left).
        int dir = 0;
        if (vL.Y >= MinHandLateralSpeedMps * 0.45f && vR.Y >= MinHandLateralSpeedMps * 0.45f)
            dir = 1;
        else if (vL.Y <= -MinHandLateralSpeedMps * 0.45f && vR.Y <= -MinHandLateralSpeedMps * 0.45f)
            dir = -1;

        if (dir == 0)
        {
            // Decay accumulated arc travel smoothly when hands pause between shakes.
            float decay = MathF.Max(0f, 1f - dt * 8f);
            _arcTravel[0] *= decay;
            _arcTravel[1] *= decay;
            if (_arcTravel[0] < 0.01f && _arcTravel[1] < 0.01f) _arcDir = 0;
            return 0;
        }

        if (dir != _arcDir)
        {
            _arcDir = dir;
            _arcTravel[0] = 0f;
            _arcTravel[1] = 0f;
        }

        _arcTravel[0] += dL.Y * dir;
        _arcTravel[1] += dR.Y * dir;

        float latL = vL.Y * dir;
        float latR = vR.Y * dir;
        float avgLat = 0.5f * (latL + latR);
        bool dominantL = speedL > 0.01f && latL >= speedL * MinLateralDominance;
        bool dominantR = speedR > 0.01f && latR >= speedR * MinLateralDominance;

        if (latL < MinHandLateralSpeedMps || latR < MinHandLateralSpeedMps ||
            avgLat < MinAvgLateralSpeedMps || !dominantL || !dominantR ||
            _arcTravel[0] < MinHandLateralTravelM || _arcTravel[1] < MinHandLateralTravelM)
            return 0;

        long cooldown = (_lastTriggerDir != 0 && dir != _lastTriggerDir) ? ReverseCooldownMs : SameDirCooldownMs;
        if (_lastTriggerAt != 0 && now - _lastTriggerAt < cooldown)
            return 0;

        _lastTriggerAt = now;
        _lastTriggerDir = dir;
        _arcTravel[0] = 0f;
        _arcTravel[1] = 0f;
        return dir;
    }

    private static bool TryTriggerNativeBreakFree(RPlayerControllerCombat pc, RCombatMove_VillainUnarmedGrab grab,
        int dir, long now, Action<uint, float, float, float> pulseHaptic)
    {
        if (!grab.IsValid || !grab.bTargetGrabbed || grab.bBreakout || grab.bCountered)
            return false;

        int beforeStrikes = grab.NumStrikes;
        bool accepted = false;
        try
        {
            accepted = grab.StartCustomStrike();
            if (!accepted && grab.NumStrikes == beforeStrikes && !grab.bBreakout)
                grab.TriggerStrikeAttempted(false);
            if (!accepted && grab.NumStrikes == beforeStrikes && !grab.bBreakout && grab.bAllowNextStrike)
                accepted = pc.TryStrike();
        }
        catch (Exception)
        {
            return false;
        }

        bool progressed = accepted || grab.NumStrikes != beforeStrikes || grab.bBreakout;
        if (!progressed)
            return false;

        LastBreakFreeDirection = dir;
        LastBreakFreeImpulseAt = now;
        StrikesCompleted = grab.NumStrikes;
        StrikesRequired = Math.Max(grab.MaxStrikes, 1);
        pulseHaptic(3u, 0.80f, 0.12f, 165f);
        OnBreakFreeImpulse?.Invoke(dir);
        Debug.Log($"AKVR grab break-free arc dir={(dir > 0 ? "R" : "L")} strikes={grab.NumStrikes}/{grab.MaxStrikes} breakout={grab.bBreakout}");
        return true;
    }
}
