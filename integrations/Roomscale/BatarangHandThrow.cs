using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// VR batarang throw (docs/BATARANG_HAND_THROW.md).
// Squeeze either grip with that hand at the chest to draw the batarang (it appears in that hand).
// - Quick throw: swing and release within HoldToAimMs. The script spawns the projectile itself from the
//   tracked hand, curving onto the point the headset looks at. No game animation.
// - Hold to aim: keep holding still. The runtime holds the stock LT batarang aim (pose, equip, reticle,
//   target lock) while first person stays on. Release the grip to throw; the game's throw leaves the
//   tracked hand and keeps its own target, or the headset aim point when nothing is locked.
// Stock LT batarang throws also leave the tracked hand. Set batarang_hand_throw=0 in akvr_settings.ini
// to turn all of this off. Each step is logged to Binaries\Win64\akn\batarang_hand_throw.log.
[Script]
public sealed unsafe class BatarangHandThrow : Script
{
    // Chest zone, metres relative to the headset eye. Tighter than the logged draws (30-39 cm below the
    // eye, within about 16 cm of the body axis) so either grip must reach the sternum rather than the
    // belt or the outside of the ribs (2026-11-22 tune: was -22/-48 cm, 22 cm radius).
    private const float ChestRadius = .18f, ChestHalfHeight = .14f;
    private static readonly FName ChestBone = new("Bip01_Spine3");
    // Hold-to-aim (stock LT batarang aim from the chest hold) is paused at the user's request (2026-11-19):
    // holding at the chest now only keeps the Batarang in the hand with its gadget hold pose.
    private const bool HoldToAimEnabled = false;
    private const long HoldToAimMs = 350;       // holding this long without swinging enters aim mode
    private const float HoldStillTravel = .10f; // metres: more movement than this counts as a swing
    private const long HandFreshMs = 150;       // a cached hand pose older than this is not used
    private const float GripOn = .65f, GripOff = .45f;
    private const float MinTravel = .18f;      // hand must leave the chest by this much
    private const float MinSpeed = 1.2f;       // m/s, peak over the last 120 ms before release
    private const float LaunchForward = .08f;  // metres ahead of the grip
    private const float TraceRange = 6000f;    // world units (about 60 m)
    private const float MinAimDistance = 1.5f; // metres: nearer hits are ignored
    private const int MaxTraceSteps = 16;
    private const float TraceStep = 150f;      // world units skipped past a volume per retry
    private const float FreeThrowMeters = 20f; // aim distance when nothing is hit
    private const float CurveMinDegrees = 15f, CurveMaxDegrees = 35f;
    // Focus targeting: the enemy nearest the view centre inside this cone becomes the batarang target.
    private const float FocusMinDegrees = 6f, FocusMaxDegrees = 18f;
    private const float FocusMissMeters = 1.2f, FocusRangeMeters = 40f;
    private const long Cooldown = 250;         // ms between throws
    private const long MaxLogBytes = 2L * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GripPose
    {
        public Vector3 Position;
        public Quaternion Rotation;
        public uint Generation, CameraAnchored;
        public float Span, GripForearm, WristOffset, UnitsPerMeter;
        public Quaternion NeutralGrip;
        public uint HasNeutralGrip;
        public Vector3 ForwardGrip, CameraCenter;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ViewGripPose
    {
        public GripPose Grip;
        public Vector3 PawnLocation;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FingerPose { public float Grip, Index, Thumb; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Gaze
    {
        public ulong Tick, Generation;
        public Vector3 Position, Direction;
        public int GamePitch, GameYaw;
    }

    private enum Phase { Idle, Blocked, Drawn, Aiming }
    private struct Sample { public long Tick; public Vector3 Local; }
    private sealed class Hand
    {
        public Phase Phase;
        public Vector3 DrawLocal;
        public long DrawTick, WorldTick, ChestReadyUntil, RetryAttachAt;
        public readonly Queue<Sample> History = new();
        public Vector3 LastWorld, LastEye;
        public float Units;
        public bool HaveWorld;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private delegate* unmanaged<uint, nint, ViewGripPose*, int> _readViewGrip;
    private delegate* unmanaged<uint, GripPose*, int> _readGrip;
    private delegate* unmanaged<uint, FingerPose*, int> _readFingers;
    private delegate* unmanaged<int> _driveActive;
    private delegate* unmanaged<Gaze*, uint> _readGaze;
    private delegate* unmanaged<int, void> _aimHold;
    private delegate* unmanaged<nint, nint, float, float, float, float, float, float, void> _publishReticle;
    private const long FocusIntervalMs = 40;
    private long _focusTick;
    private nint _focusPawn, _focusGadget;
    private Actor? _focusTarget;
    private Vector3 _focusPoint;
    private float _reticleDepth;
    internal static bool OwnsCombatReticle => _instance is { } active && active._focusPawn != 0;
    private static BatarangHandThrow? _instance;
    private static bool _selfSpawn;
    private uint _aimSide;
    private long _aimReleaseUntil;
    private delegate* unmanaged<float, float, float, float, float, int, void> _chestCue;
    private delegate* unmanaged<nint, float, float, float, float, float, void> _chestCueLocal;
    private bool _resolved, _enabled;
    private readonly Hand[] _hands = { new(), new() };
    private RBatarang? _equipped;
    private RBatarang? _swapTo;
    private const long SwapHalfMs = 100;
    private const float SwapDipDegrees = 34f;
    private const float SwapWristShare = .6f;
    private nint _swapMesh;
    private uint _swapSide;
    private long _swapWristAppliedAt;

    internal static bool TryCycleWristTwist(nint mesh, uint side, long now, out Quaternion twist)
    {
        twist = Quaternion.Identity;
        if (_instance is not { _swapStarted: > 0 } owner ||
            owner._swapMesh != mesh || owner._swapSide != side) return false;
        long elapsed = now - owner._swapStarted;
        if (elapsed < 0 || elapsed >= SwapHalfMs * 2) return false;
        twist = SwapDipRotation(side, SwapDipAmount(elapsed) * SwapWristShare);
        return true;
    }

    internal static int ConfirmCycleWristTwist(nint mesh, uint side, long now, int result)
    {
        if (result != 0 && _instance is { } owner && owner._swapMesh == mesh && owner._swapSide == side)
            owner._swapWristAppliedAt = now;
        return result;
    }
    private readonly record struct SwapPart(nint Component, Vector3 Position, Rotator Rotation);
    private readonly SwapPart[] _swapParts = new SwapPart[4];
    private int _swapPartCount;
    private nint _swapPoseGadget;
    private Vector3? _swapGripPivot;
    private long _swapStarted, _triggerPressed;
    private bool _triggerDown, _swapChanged;
    private RBatarang? _variantThrow;
    private long _variantThrowUntil;
    private Vector3 _variantLaunch, _variantDirection, _variantAim;
    private float _variantUnits;
    private uint _variantSide;
    private int _multiLaunched;
    private nint _multiTargetScan;
    private Vector3 _multiTargetEye;
    private Rotator _multiTargetView;
    private RBatarangProjectile_Controllable? _remoteFlight;
    private long _remoteLaunchTick;
    private delegate* unmanaged<int, void> _remoteCamera;
    private delegate* unmanaged<uint, int> _readTrigger;
    private bool _heldByGadgetHold;
    private long _lastThrow, _lastStatus;
    private bool _status, _ticked;
    private static StreamWriter? _log;
    private static bool _logFailed;
    private static long _start;

    public override void OnEnterGame() { Reset(); Resolve(); }
    public override void OnEnterMenu() => Reset();
    public override void OnUnload()
    {
        ClearReticle();
        if (ReferenceEquals(_instance, this)) _instance = null;
        try { _log?.Dispose(); } catch { }
        _log = null;
    }

    private void Reset()
    {
        ClearReticle();
        if (_aimHold != null && (_hands[0].Phase == Phase.Aiming || _hands[1].Phase == Phase.Aiming)) _aimHold(0);
        Unequip("reset", true);
        foreach (var hand in _hands) { hand.Phase = Phase.Idle; hand.ChestReadyUntil = 0; hand.History.Clear(); hand.HaveWorld = false; }
    }

    private void TrackRemoteCamera(RPlayerController? pc, long now)
    {
        if (_remoteFlight == null) return;
        if (pc is not { IsValid: true } ||
            _remoteFlight is not { IsValid: true, bDeleteMe: false } projectile ||
            (projectile.bDisableUserControl && now - _remoteLaunchTick > 150))
        {
            _remoteFlight = null;
            if (_remoteCamera != null) _remoteCamera(0);
            Write("remote Batarang camera released");
            return;
        }
        if (pc.BatarangCamera is { IsValid: true, bDeleteMe: false } camera &&
            camera.TrackingBatarang?.Ptr == projectile.Ptr)
        {
            if (_remoteCamera != null) _remoteCamera(1);
            if (pc.GetViewTarget()?.Ptr != camera.Ptr) pc.SetViewTargetWithBlend(camera, 0);
        }
        else if (now - _remoteLaunchTick > 250)
        {
            _remoteFlight = null;
            if (_remoteCamera != null) _remoteCamera(0);
        }
    }

    // BATARANGCHEST: the drawn Batarang is held like the holster gadgets (GadgetPoseOverride.HolsterHold): the
    // gadget stance is blocked, the Batarang sits at its recorded native hand offset with the recorded native
    // finger hold, mirrored for the left hand. Only the Batarang is equipped: a holster gadget in either hand is
    // sent back to its holster first. Falls back to the plain hand attach when the pawn is not an RPawnPlayer.
    private void Equip(RPawnPlayer pawn, RBatarang batarang, uint side)
    {
        try
        {
            if (pawn is RPawnPlayer bm)
            {
                if (GadgetPoseOverride.HolsterGadget is { } other && other.Ptr != batarang.Ptr)
                    GadgetHolsters.StowForOther("Batarang drawn at the chest");
                if (GadgetPoseOverride.HolsterGadget is { } still && still.Ptr != batarang.Ptr)
                    GadgetPoseOverride.HolsterRelease("Batarang drawn at the chest");
                GadgetPoseOverride.HolsterSafeStage = 0;
                GadgetPoseOverride.HolsterHold(bm, batarang, (int)side);
                GadgetPoseOverride.PlayGadgetSound(bm, batarang, true);
                _heldByGadgetHold = true;
            }
            else
            {
                batarang.AttachToHand(side == 0 ? new FName("Gundummy02") : default);
                _heldByGadgetHold = false;
            }
            if (batarang is RBatarang_MultiTarget multi) multi.UpdateTargetsFromUnlocks(false);
            if (PlayableCharacterProfile.Family != 0 || batarang is RBatarang_MultiTarget or RBatarang_Controllable)
                batarang.AttachToHand(GadgetPoseOverride.EquipBone(pawn, (int)side));
            batarang.PlayGadgetAnim(new FName("Open"));
            SetMultiMeshesVisible(batarang, true);
            _equipped = batarang;
            Write($"equip side={side} gadget-hold={_heldByGadgetHold} state={StateName(batarang)}");
        }
        catch (Exception e) { Write("equip error: " + e.Message); }
    }

    private void Unequip(string why, bool close, bool keepVariantLaunch = false)
    {
        _swapTo = null;
        _swapStarted = _triggerPressed = 0;
        ClearSwapPose();
        if (!keepVariantLaunch)
        {
            _variantThrow = null;
            _variantThrowUntil = 0;
        }
        ClearChestCue();
        var batarang = _equipped;
        _equipped = null;
        if (batarang is not { IsValid: true }) return;
        try
        {
            if (_heldByGadgetHold)
            {
                // Release only our own hold: a holster grab may have taken the hand since.
                if (GadgetPoseOverride.HolsterGadget is { } held && held.Ptr == batarang.Ptr)
                    GadgetPoseOverride.HolsterRelease("Batarang " + why);
                if (close && Game.GetPlayerController(0) is { IsValid: true } pc && pc.Pawn is RPawnPlayer bm)
                    GadgetPoseOverride.PlayGadgetSound(bm, batarang, false);
            }
            else batarang.AttachToBelt();
            if (close)
            {
                batarang.PlayGadgetAnim(new FName("Close"));
                SetMultiMeshesVisible(batarang, false);
            }
            Write($"unequip ({why}) state={StateName(batarang)}");
        }
        catch (Exception e) { Write("unequip error: " + e.Message); }
        _heldByGadgetHold = false;
    }

    private void Resolve()
    {
        if (_resolved) return;
        _resolved = true;
        try
        {
            _enabled = ReadEnabled();
            var runtime = GetModuleHandleW("dinput8Hooked.dll");
            if (runtime == IntPtr.Zero) runtime = GetModuleHandleW("dinput8.dll");
            if (runtime == IntPtr.Zero || sizeof(ViewGripPose) != 108 || sizeof(GripPose) != 96)
            {
                _enabled = false;
                Write("disabled: runtime not loaded or layout mismatch");
                return;
            }
            _readViewGrip = (delegate* unmanaged<uint, nint, ViewGripPose*, int>)GetProcAddress(runtime, "akvr_arm_ik_read_calibrated_grip_v4");
            _readGrip = (delegate* unmanaged<uint, GripPose*, int>)GetProcAddress(runtime, "akvr_arm_ik_read_calibrated_grip_v3");
            _readFingers = (delegate* unmanaged<uint, FingerPose*, int>)GetProcAddress(runtime, "akvr_read_hand_gesture");
            _driveActive = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_arm_ik_drive_active");
            _chestCue = (delegate* unmanaged<float, float, float, float, float, int, void>)
                GetProcAddress(runtime, "akvr_batarang_chest_cue");
            _chestCueLocal = (delegate* unmanaged<nint, float, float, float, float, float, void>)
                GetProcAddress(runtime, "akvr_batarang_chest_cue_v2");
            _readGaze = (delegate* unmanaged<Gaze*, uint>)GetProcAddress(runtime, "akvr_gaze_read_v1");
            _aimHold = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_batarang_aim_hold");
            _publishReticle = (delegate* unmanaged<nint, nint, float, float, float, float, float, float, void>)
                GetProcAddress(runtime, "akvr_batarang_focus_publish");
            if (_readGrip == null || _readFingers == null || _driveActive == null)
            {
                _enabled = false;
                Write("disabled: runtime lacks grip or gesture exports");
                return;
            }
            _instance = this;
            _readTrigger = (delegate* unmanaged<uint, int>)GetProcAddress(runtime, "akvr_gadget_physical_trigger");
            _remoteCamera = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_batarang_remote_camera");
            Write($"ready enabled={_enabled} view-grip={(_readViewGrip != null)} hold-to-aim={(_aimHold != null)} focus-reticle={(_publishReticle != null)}");
        }
        catch (Exception e) { _enabled = false; Write("disabled: " + e.Message); }
    }

    private nint _inventoryPawn;
    private RBatarang? _inventoryBatarang;
    private long _nextInventoryCheck;
    private RBatarang? ChestBatarang(RPawnPlayer pawn, long now)
    {
        if (pawn.Batarang is { IsValid: true } assigned) return assigned;
        if (PlayableCharacterProfile.Family == 0) return null;
        if (_inventoryPawn != pawn.Ptr) { _inventoryPawn = pawn.Ptr; _inventoryBatarang = null; _nextInventoryCheck = 0; }
        if (_inventoryBatarang is { IsValid: true } known && known.Owner == pawn) return known;
        if (now < _nextInventoryCheck) return null;
        _nextInventoryCheck = now + 500;
        if (pawn.InvManager is RInventoryManager { IsValid: true } inv &&
            inv.GetGadgetByName(new FName("RBatarangBm"), true) is RBatarang { IsValid: true } owned && owned.Owner == pawn)
            return _inventoryBatarang = owned;
        return null;
    }

    public override void OnTick()
    {
        try
        {
            if (!_resolved) Resolve();
            if (!_enabled) return;
            long now = Environment.TickCount64;
            if (!_ticked) { _ticked = true; Write("tick running"); }
            var pc = Game.GetPlayerController(0);
            TrackRemoteCamera(pc, now);
            var pawn = pc is { IsValid: true } ? pc.Pawn as RPawnPlayer : null;
            var batarang = pawn is { IsValid: true } ? ChestBatarang(pawn, now) : null;
            int drive = _driveActive();
            if (pc is not { IsValid: true } || pawn is not { IsValid: true } || batarang is not { IsValid: true } || drive == 0)
            {
                if (now - _lastStatus >= 2000)
                {
                    _lastStatus = now;
                    Write($"waiting pc={ClassName(pc)} pawn={ClassName(pc?.Pawn)} batarang={ClassName(batarang)} drive={drive}");
                }
                Reset();
                return;
            }
            if (EnemyGrabHandler.IsPlayerGrabbed || DualTakedownGrab.IsActive)
            {
                Reset();
                return;
            }
            pc.GetPlayerViewPoint(out _, out Rotator view);
            if (_variantThrow != null && now >= _variantThrowUntil)
                Unequip("variant launch finished", false);
            _status = now - _lastStatus >= 1000;
            for (uint side = 0; side < 2; side++)
                Update(side, _hands[side], pc, pawn, batarang, view, now);
            UpdateReticle(pc, pawn, _equipped ?? batarang, view, now);
            if (_status) _lastStatus = now;
        }
        catch (Exception e) { ClearReticle(); Write("tick error: " + e.Message); }
    }

    private void ClearReticle()
    {
        if (_focusPawn == 0) return;
        _focusPawn = _focusGadget = 0;
        _focusTick = 0;
        _focusTarget = null;
        _publishReticle(0, 0, 0, 0, 0, 0, 0, 0);
    }

    private void UpdateReticle(RPlayerController pc, RPawnPlayer pawn, RBatarang batarang, Rotator view, long now)
    {
        if (_publishReticle == null) return;
        if (_equipped is RBatarang_MultiTarget)
        {
            ClearReticle();
            return;
        }
        bool chestHeld = _equipped is { IsValid: true } ||
            _hands[0].Phase == Phase.Aiming || _hands[1].Phase == Phase.Aiming;
        bool nativeHeld = pc.GetCurrentGadget()?.Ptr == batarang.Ptr &&
            (pc.bAimingWithBatarang || batarang.IsGadgetAttachedToHand());
        var hand = _hands[0].WorldTick > _hands[1].WorldTick ? _hands[0] : _hands[1];
        if (pc.bCinematicMode || pawn.DrivenVehicle != null || pawn.Health <= 0 ||
            (!chestHeld && !nativeHeld) || now - hand.WorldTick > HandFreshMs || !hand.HaveWorld)
        {
            ClearReticle();
            return;
        }

        ReadAimGaze(view, hand.LastEye, out Vector3 eye, out Vector3 gaze);
        // Native aimed throws already carry their own lock into SpawnBatarangProjectile.
        var stock = pc.bAimingWithBatarang ? batarang.CurrentBatarangTarget : null;
        bool stockLocked = IsLiveAimTarget(stock);
        if (_focusPawn != pawn.Ptr || _focusGadget != batarang.Ptr || now - _focusTick >= FocusIntervalMs ||
            (_focusTarget != null && !IsLiveAimTarget(_focusTarget)))
        {
            _focusPoint = ResolveAim(pawn, batarang, hand.Units, eye, gaze, out _focusTarget, "", out _);
            if (!IsLiveAimTarget(_focusTarget)) _focusTarget = null;
            float aimDistance = Vector3.Distance(eye, _focusPoint);
            _reticleDepth = _focusTarget == null && !stockLocked
                ? ReticleSurfaceDepth(pawn, eye, gaze, aimDistance, hand.Units) : aimDistance;
            _focusTick = now;
        }

        var target = stockLocked ? stock : _focusTarget;
        Vector3 point = target != null ? batarang.GetBatarangTargetPoint(target) : _focusPoint;
        if ((!Finite(point) || point == Vector3.Zero) && target != null) point = target.Location;
        if (!Finite(point)) { ClearReticle(); return; }

        _focusPawn = pawn.Ptr;
        _focusGadget = batarang.Ptr;
        Vector3 free = eye + gaze * (target != null ? Vector3.Distance(eye, point) : _reticleDepth);
        _publishReticle(pawn.Ptr, target?.Ptr ?? 0, point.X, point.Y, point.Z, free.X, free.Y, free.Z);
    }

    private static float ReticleSurfaceDepth(RPawnPlayer pawn, Vector3 eye, Vector3 gaze, float far, float units)
    {
        // Use the native gadget's solid-world test, including surfaces inside the throw's minimum range.
        const float NearMetres = .10f;
        float near = NearMetres * units;
        Vector3 start = eye + gaze * near;
        if (far <= near || GadgetPoseOverride.SolidAimPathClear(pawn, start, eye + gaze * far)) return far;
        for (int i = 0; i < 14; i++)
        {
            float mid = (near + far) * .5f;
            if (GadgetPoseOverride.SolidAimPathClear(pawn, start, eye + gaze * mid)) near = mid;
            else far = mid;
        }
        return far;
    }

    private static bool IsLiveAimTarget(Actor? target) => target is { IsValid: true, bDeleteMe: false } &&
        (target is not RPawnVillain villain || (villain.Health > 0 && !villain.IsIncapacitated()));

    private void Update(uint side, Hand hand, RPlayerController pc, RPawnPlayer pawn, RBatarang batarang,
        Rotator view, long now)
    {
        FingerPose fingers;
        bool haveGrip = _readFingers(side, &fingers) == 1 && float.IsFinite(fingers.Grip);
        bool tracked = ReadHand(side, pawn, out Vector3 world, out Vector3 eye, out float units);
        Vector3 chest = default, forward = default;
        bool haveChest = tracked && TryChest(pawn, units, out chest, out forward);
        Vector3 chestOffset = haveChest ? (world - chest) / units : default;
        bool inChest = haveChest && MathF.Abs(chestOffset.Z) <= ChestHalfHeight &&
            new Vector2(chestOffset.X, chestOffset.Y).LengthSquared() <= ChestRadius * ChestRadius;
        if (tracked) { hand.LastEye = eye; hand.Units = units; }
        if (_status && (hand.Phase != Phase.Idle || !haveGrip || fingers.Grip >= GripOff))
            Write($"status side={side} phase={hand.Phase} grip={(haveGrip ? fingers.Grip.ToString("F2") : "n/a")} " +
                  $"tracked={tracked} chest={(tracked ? V(chestOffset * 100) + "cm" : "n/a")} " +
                  $"inChest={(inChest)} state={StateName(batarang)}");
        if (!haveGrip)
        {
            if (hand.Phase == Phase.Drawn) { Write($"cancel side={side} (grip lost)"); Unequip("grip lost", true); }
            if (hand.Phase == Phase.Aiming) { Write($"aim cancel side={side} (grip lost)"); _aimHold(0); }
            hand.Phase = Phase.Idle;
            hand.History.Clear();
            return;
        }
        bool pressed = fingers.Grip >= (hand.Phase == Phase.Idle ? GripOn : GripOff);
        if (tracked)
        {
            hand.LastWorld = world;
            hand.WorldTick = now;
            hand.HaveWorld = true;
        }
        // Pawn-relative position in metres, so walking does not count as a swing.
        Vector3 local = tracked ? (world - pawn.Location) / units : default;
        if (tracked)
        {
            hand.History.Enqueue(new Sample { Tick = now, Local = local });
            while (hand.History.Count > 0 && now - hand.History.Peek().Tick > 150) hand.History.Dequeue();
        }

        switch (hand.Phase)
        {
            case Phase.Idle:
                if (!pressed) { hand.ChestReadyUntil = 0; break; }
                if (_variantThrow != null) { hand.Phase = Phase.Blocked; break; }
                bool available = BatarangReady(batarang) || (PlayableCharacterProfile.Family != 0 &&
                    pc.GetCurrentGadget() == batarang && batarang.IsGadgetAttachedToHand() &&
                    !pc.bAimingWithBatarang && !batarang.bAiming);
                if (inChest && _equipped == null && available)
                {
                    hand.ChestReadyUntil = 0;
                    hand.Phase = Phase.Drawn;
                    hand.DrawLocal = local;
                    hand.DrawTick = now;
                    Write($"draw side={side} chest={V(chestOffset * 100)}cm grip={fingers.Grip:F2}");
                    Equip(pawn, batarang, side);
                    hand.RetryAttachAt = now + 120;
                    _triggerDown = _readTrigger != null && _readTrigger(side) != 0;
                    _triggerPressed = 0;
                }
                else if (PlayableCharacterProfile.Family != 0 && tracked && haveChest && _equipped == null &&
                    (inChest || (MathF.Abs(chestOffset.Z) <= ChestHalfHeight + .04f &&
                        new Vector2(chestOffset.X, chestOffset.Y).LengthSquared() <= (ChestRadius + .05f) * (ChestRadius + .05f))) &&
                    (hand.ChestReadyUntil == 0 || now < hand.ChestReadyUntil))
                {
                    if (hand.ChestReadyUntil == 0) hand.ChestReadyUntil = now + (inChest ? 450 : 180);
                }
                else
                {
                    // Pressed elsewhere: ignore until released.
                    hand.Phase = Phase.Blocked;
                    string why = !tracked ? "hand untracked" : !haveChest ? "chest bone unavailable" : !inChest
                        ? $"outside chest {V(chestOffset * 100)}cm" : $"batarang state {StateName(batarang)}";
                    Write($"blocked side={side} grip={fingers.Grip:F2} ({why})");
                }
                break;
            case Phase.Blocked:
                if (!pressed) { hand.ChestReadyUntil = 0; hand.Phase = Phase.Idle; }
                break;
            case Phase.Drawn:
                if (_equipped is not { IsValid: true } heldBatarang ||
                    (_heldByGadgetHold && GadgetPoseOverride.HolsterGadget?.Ptr != heldBatarang.Ptr))
                {
                    hand.Phase = Phase.Blocked;
                    Unequip("hand taken by another gadget", false);
                    break;
                }
                if (pressed)
                {
                    if (PlayableCharacterProfile.Family != 0 && now >= hand.RetryAttachAt &&
                        now - hand.DrawTick < 450 && !heldBatarang.IsGadgetAttachedToHand())
                    {
                        hand.RetryAttachAt = now + 150;
                        heldBatarang.AttachToHand(GadgetPoseOverride.EquipBone(pawn, (int)side));
                    }
                    UpdateVariant(pawn, batarang, heldBatarang, side, now);
                    if (_equipped is RBatarang_MultiTarget { IsValid: true } multi && tracked &&
                        !pc.bCinematicMode && pawn.DrivenVehicle == null && pawn.Health > 0)
                    {
                        UpdateMultiTargets(multi, pc, hand.LastEye, view);
                        if (pc.ModularHud is { IsValid: true, TargetsModule: { IsValid: true } })
                            multi.DrawAimingHUD();
                    }
                    if (inChest && _equipped is { IsValid: true })
                        PublishChestCue(pawn, chest, forward, units);
                    else
                        ClearChestCue();
                    // Held still past HoldToAimMs: hand over to the game's own batarang aim (stock LT hold).
                    float held = tracked ? Vector3.Distance(local, hand.DrawLocal) : 0;
                    if (HoldToAimEnabled && _aimHold != null && now - hand.DrawTick >= HoldToAimMs && held < HoldStillTravel)
                    {
                        Unequip("native aim", false);
                        hand.Phase = Phase.Aiming;
                        _aimSide = side;
                        _aimHold(1);
                        Write($"aim side={side} (stock batarang aim held)");
                    }
                    break;
                }
                hand.Phase = Phase.Idle;
                if (_swapStarted != 0) { Unequip("swap cancelled", true); break; }
                if (!hand.HaveWorld) { Write($"cancel side={side} (untracked)"); Unequip("untracked", true); break; }
                float travel = tracked ? Vector3.Distance(local, hand.DrawLocal) : 0;
                float speed = PeakSpeed(hand.History);
                if (travel < MinTravel || speed < MinSpeed)
                {
                    Write($"cancel side={side} travel={travel:F2}m speed={speed:F1}m/s");
                    Unequip("put away", true);
                    break;
                }
                if (now - _lastThrow < Cooldown) { Write($"cancel side={side} (cooldown)"); Unequip("cooldown", true); break; }
                Vector3 swing = SwingDirection(hand.History, pawn);
                if (heldBatarang.Ptr == batarang.Ptr)
                {
                    Unequip("thrown", false);
                    Throw(side, pc, pawn, batarang, hand.LastWorld, hand.Units, hand.LastEye, view, travel, speed, swing);
                }
                else
                {
                    LaunchVariant(side, pc, pawn, heldBatarang, hand, swing, view, now);
                }
                _lastThrow = now;
                break;
            case Phase.Aiming:
                if (pressed) { _aimHold(1); break; }
                // Releasing LT throws the stock way; the SpawnBatarangProjectile redirect moves it to the hand.
                _aimHold(0);
                hand.Phase = Phase.Idle;
                _aimReleaseUntil = now + 2000;
                Write($"aim release side={side} aimingWithBatarang={pc.bAimingWithBatarang}");
                break;
        }
    }

    private void UpdateVariant(RPawnPlayer pawn, RBatarang regular, RBatarang held, uint side, long now)
    {
        bool down = _readTrigger != null && _readTrigger(side) != 0;
        if (down && !_triggerDown) _triggerPressed = now;
        if (!down && _triggerDown && _triggerPressed != 0 && now - _triggerPressed <= 250 && _swapStarted == 0)
        {
            _swapTo = NextVariant(pawn, regular, held);
            if (_swapTo != null)
            {
                ClearSwapPose();
                _swapMesh = pawn.Mesh?.Ptr ?? 0;
                _swapSide = side;
                _swapStarted = now;
                _swapChanged = false;
            }
        }
        if (!down) _triggerPressed = 0;
        _triggerDown = down;
        if (_swapStarted == 0) return;
        long elapsed = now - _swapStarted;
        if (elapsed >= SwapHalfMs && !_swapChanged)
        {
            if (_swapTo is not { IsValid: true } next)
            {
                ApplySwapDip(pawn, held, side, 0f);
                _swapStarted = 0;
                _swapTo = null;
                ClearSwapPose();
                return;
            }

            ApplySwapDip(pawn, held, side, 0f);
            held.PlayGadgetAnim(new FName("Close"));
            held.AttachToBelt();
            SetMultiMeshesVisible(held, false);
            Equip(pawn, next, side);
            _swapChanged = true;
            held = next;
        }
        float dip = SwapDipAmount(elapsed);
        bool wristDriving = _swapWristAppliedAt >= _swapStarted &&
            now - _swapWristAppliedAt is >= 0 and <= 50;
        ApplySwapDip(pawn, held, side, dip * (wristDriving ? 1f - SwapWristShare : 1f));
        if (elapsed >= SwapHalfMs * 2)
        {
            _swapStarted = 0;
            _swapTo = null;
            ClearSwapPose();
        }
    }

    private static void SetMultiMeshesVisible(RBatarang held, bool visible)
    {
        if (held is not RBatarang_MultiTarget multi) return;
        if (multi.ExtraBatarangMeshes_0 is { IsValid: true } first)
            first.SetHidden(!visible || multi.NumTargets < 2);
        if (multi.ExtraBatarangMeshes_1 is { IsValid: true } second)
            second.SetHidden(!visible || multi.NumTargets < 3);
    }

    private void UpdateMultiTargets(RBatarang_MultiTarget multi, RPlayerController pc, Vector3 fallbackEye, Rotator view)
    {
        if (pc.PlayerCamera is not { IsValid: true }) return;
        ReadAimGaze(view, fallbackEye, out _multiTargetEye, out Vector3 gaze);
        _multiTargetView = Rotator.FromDirection(gaze);
        // Reuse the stock candidate, body-part and line-of-sight filters. The override
        // lives only for this scan so native aimed throws keep their own camera.
        _multiTargetScan = multi.Ptr;
        try { multi.UpdateTarget(); }
        finally { _multiTargetScan = 0; }
    }

    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.GetAutoTargetRotation))]
    private static Rotator GetMultiTargetRotation(RInventoryGadget self) =>
        _instance is { } owner && owner._multiTargetScan == self.Ptr
            ? owner._multiTargetView : self.GetAutoTargetRotation();

    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.GetAutoTargetOrigin))]
    private static Vector3 GetMultiTargetOrigin(RInventoryGadget self, Rotator rotation) =>
        _instance is { } owner && owner._multiTargetScan == self.Ptr
            ? owner._multiTargetEye : self.GetAutoTargetOrigin(rotation);

    private void LaunchVariant(uint side, RPlayerController pc, RPawnPlayer pawn, RBatarang held, Hand hand,
        Vector3 swing, Rotator view, long now)
    {
        if (held is RBatarang_MultiTarget targeting) UpdateMultiTargets(targeting, pc, hand.LastEye, view);
        Vector3 aim = HeadsetAim(pawn, held, hand.Units, hand.LastEye, pc, out _, out var gaze, out _, out _);
        Vector3 straight = SafeNormalize(aim - hand.LastWorld);
        if (Vector3.Dot(straight, gaze) < .5f) straight = gaze;
        _variantThrow = held;
        _variantSide = side;
        _variantLaunch = hand.LastWorld;
        _variantUnits = hand.Units;
        _variantDirection = held is RBatarang_Controllable ? straight : CurvedLaunch(straight, swing, side);
        _variantAim = Vector3.Dot(SafeNormalize(aim - hand.LastWorld), gaze) >= .5f
            ? aim : hand.LastWorld + gaze * (FreeThrowMeters * hand.Units);
        // Multi-target throws can dispatch later blades after the first native launch call returns.
        _variantThrowUntil = now + 900;
        held.AimLocation = _variantLaunch + straight * (LaunchForward * hand.Units);
        held.AimDirection = _variantDirection;
        held.TargetPosition = _variantAim;
        FName bone = new(side == 0 ? "Gundummy02" : "Gundummy");
        try
        {
            _multiLaunched = 0;
            held.ThrowBatarangHand(bone);
            if (held is RBatarang_MultiTarget multi)
            {
                int blades = Math.Clamp(multi.NumTargets, 1, 3);
                var targets = multi.CurrentTargets;
                int order = Math.Min(blades, Math.Min(multi.BatarangThrowOrder.Count, targets.Count));
                int locked = 0;
                for (int i = 0; i < order; i++)
                    if (IsLiveAimTarget(targets[i])) locked++;
                for (int i = 0; i < order && multi.NextBatarangToThrow >= 0 && multi.NextBatarangToThrow < order; i++)
                    multi.ThrowNextBatarang();
                // The native animation only spends the slots it could lock. The rest fly as
                // unguided projectiles of the same variant, spaced around the gesture's aim.
                if (multi.BatarangProjectileClass is { IsValid: true } projectileClass)
                    for (int i = _multiLaunched; i < blades; i++)
                    {
                        int sign = i == 1 ? -1 : 1;
                        float spread = i == 0 ? 0 : sign * 5f * MathF.PI / 180f;
                        Vector3 flight = Vector3.Transform(straight, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, spread));
                        Vector3 origin = _variantLaunch + flight * (LaunchForward * _variantUnits);
                        Vector3 target = origin + flight * Vector3.Distance(origin, _variantAim);
                        _selfSpawn = true;
                        try
                        {
                            if (multi.SpawnBatarangProjectile(projectileClass, origin, flight, target, null!,
                                default, 0, false, side == 0, true, true) is { IsValid: true }) _multiLaunched++;
                        }
                        finally { _selfSpawn = false; }
                    }
                Write($"multi Batarang volley: {_multiLaunched}/{blades} projectiles (native launch slots={order}, locks={locked})");
                Unequip("thrown", false, keepVariantLaunch: true);
                if (pawn.Mesh is { IsValid: true } mesh) GadgetPoseOverride.DetachHandParts(mesh, multi);
                multi.AttachToBelt();
                SetMultiMeshesVisible(multi, false);
                Write($"multi Batarang hand models released side={side} state={StateName(multi)}");
            }
            Write($"variant throw {ClassName(held)} side={side} from={V(_variantLaunch)}");
            if (held is RBatarang_Controllable)
            {
                TrackRemoteCamera(pc, now);
                if (pc.BatarangCamera is { IsValid: true, bDeleteMe: false } camera)
                {
                    pc.SetViewTargetWithBlend(camera, 0);
                    Write("remote Batarang camera cut at launch");
                }
                else Write("remote Batarang camera unavailable at launch");
                Unequip("remote launched", false);
            }
        }
        catch
        {
            Unequip("variant launch failed", true);
            throw;
        }
    }

    [Redirect(typeof(RBatarang_MultiTarget), nameof(RBatarang_MultiTarget.ThrowBatarangIndex))]
    private static RBatarangProjectile TrackMultiBatarangLaunch(RBatarang_MultiTarget self, int index, int order)
    {
        var projectile = self.ThrowBatarangIndex(index, order);
        if (_instance is { } owner && owner._variantThrow?.Ptr == self.Ptr &&
            Environment.TickCount64 < owner._variantThrowUntil && projectile is { IsValid: true })
        {
            owner._multiLaunched++;
            Write($"multi Batarang projectile {ClassName(projectile)} index={index} order={order}");
        }
        return projectile;
    }

    private static RBatarang? NextVariant(RPawnPlayer pawn, RBatarang regular, RBatarang held)
    {
        if (pawn.InvManager is not RInventoryManager { IsValid: true } inventory) return null;
        var multi = inventory.GetGadgetByName(new FName("RBatarang_MultiTarget"), false) as RBatarang_MultiTarget;
        var remote = inventory.GetGadgetByName(new FName("RBatarang_Controllable"), false) as RBatarang_Controllable;
        if (held.Ptr == regular.Ptr && multi is { IsValid: true })
        {
            multi.UpdateTargetsFromUnlocks(false);
            if (multi.NumTargets > 1) return multi;
        }
        if (held is not RBatarang_Controllable && remote is { IsValid: true }) return remote;
        return held.Ptr != regular.Ptr ? regular : null;
    }

    private void ClearSwapPose()
    {
        _swapPartCount = 0;
        _swapPoseGadget = 0;
        _swapGripPivot = null;
        _swapMesh = 0;
        _swapWristAppliedAt = 0;
    }

    private void ApplySwapDip(RPawnPlayer pawn, RBatarang held, uint side, float amount)
    {
        if (pawn.Mesh is not { IsValid: true } mesh ||
            !GadgetPoseOverride.HandPose(held, (int)side, out var bone, out var translation, out _)) return;
        var handBone = new FName(bone);
        var attachments = mesh.Attachments;
        if (_swapPoseGadget != held.Ptr)
        {
            _swapPartCount = 0;
            for (int i = 0; i < attachments.Count && _swapPartCount < _swapParts.Length; i++)
            {
                var attachment = attachments[i];
                if (attachment.BoneName != handBone || attachment.Component is not { IsValid: true } part) continue;
                if (part.Ptr == held.Mesh?.Ptr || part.Ptr == held.Mesh2?.Ptr ||
                    held is RBatarang_MultiTarget multi &&
                    (part.Ptr == multi.ExtraBatarangMeshes_0?.Ptr || part.Ptr == multi.ExtraBatarangMeshes_1?.Ptr))
                    _swapParts[_swapPartCount++] = new SwapPart(part.Ptr, attachment.RelativeLocation, attachment.RelativeRotation);
            }
            if (_swapPartCount == 0) return;
            _swapPoseGadget = held.Ptr;
            _swapGripPivot ??= ReadSwapGripPivot(mesh, handBone, side, translation);
        }

        var pivot = _swapGripPivot.GetValueOrDefault(translation);
        var turn = SwapDipRotation(side, amount);
        for (int i = 0; i < attachments.Count; i++)
        {
            var attachment = attachments[i];
            if (attachment.BoneName != handBone || attachment.Component is not { IsValid: true } part) continue;
            for (int j = 0; j < _swapPartCount; j++)
            {
                var basePose = _swapParts[j];
                if (basePose.Component != part.Ptr) continue;
                attachment.RelativeLocation = amount == 0f
                    ? basePose.Position : pivot + Vector3.Transform(basePose.Position - pivot, turn);
                attachment.RelativeRotation = amount == 0f
                    ? basePose.Rotation : GadgetPoseOverride.ToRotator(turn * GadgetPoseOverride.FromRotator(basePose.Rotation));
                attachments[i] = attachment;
                break;
            }
        }
    }

    private static Vector3 ReadSwapGripPivot(SkeletalMeshComponent mesh, FName handBone, uint side, Vector3 fallback)
    {
        var thumb = new FName(side == 0 ? "Bip01_L_Finger02" : "Bip01_R_Finger02");
        var index = new FName(side == 0 ? "Bip01_L_Finger12" : "Bip01_R_Finger12");
        if (mesh.MatchRefBone(thumb) < 0 || mesh.MatchRefBone(index) < 0) return fallback;
        var grip = (mesh.GetBoneLocation(thumb) + mesh.GetBoneLocation(index)) * .5f;
        mesh.TransformToBoneSpace(handBone, grip, default, out var local, out _);
        return float.IsFinite(local.LengthSquared()) && local.LengthSquared() < 400f ? local : fallback;
    }

    private static float SwapDipAmount(long elapsed)
    {
        float dip = 1f - MathF.Abs(Math.Clamp(elapsed / (float)SwapHalfMs, 0f, 2f) - 1f);
        return dip * dip * (3f - 2f * dip);
    }

    private static Quaternion SwapDipRotation(uint side, float amount)
    {
        // The hand rigs mirror across local Z; the turn axes mirror as axial vectors.
        var axis = Vector3.Normalize(new Vector3(0f, side == 0 ? -1f : 1f, -.5f));
        return Quaternion.CreateFromAxisAngle(axis, SwapDipDegrees * (MathF.PI / 180f) * amount);
    }

    // Stock batarang throws (aim release here, or LT): start at the tracked hand. Keep the game's locked
    // target and its own (curving) launch direction; without a target, aim at the headset view point.
    [Redirect(typeof(RBatarang), nameof(RBatarang.SpawnBatarangProjectile))]
    private static RBatarangProjectile SpawnBatarangProjectile(RBatarang self, Class cls, Vector3 launch, Vector3 dir,
        Vector3 targetPos, Actor target, FName bone, float rope, bool secondary, bool mirror, bool canCombo, bool managed)
    {
        var owner = _instance;
        if (_selfSpawn || owner == null || !owner._enabled)
            return self.SpawnBatarangProjectile(cls, launch, dir, targetPos, target, bone, rope, secondary, mirror, canCombo, managed);
        Vector3 newLaunch = launch, newDir = dir, newTargetPos = targetPos;
        Actor newTarget = target;
        string note = "stock";
        try
        {
            long now = Environment.TickCount64;
            if (owner._variantThrow?.Ptr == self.Ptr && now < owner._variantThrowUntil)
            {
                bool locked = target is { IsValid: true, bDeleteMe: false };
                Vector3 aim = locked ? targetPos : owner._variantAim;
                Vector3 heading = SafeNormalize(aim - owner._variantLaunch);
                Vector3 origin = owner._variantLaunch + heading * (LaunchForward * owner._variantUnits);
                Vector3 flight = locked ? SafeNormalize(dir) : owner._variantDirection;
                var spawned = self.SpawnBatarangProjectile(cls, origin, flight, aim, target, bone, rope, secondary,
                    owner._variantSide == 0, canCombo, managed);
                if (spawned is RBatarangProjectile_Controllable { IsValid: true } remote)
                {
                    owner._remoteFlight = remote;
                    owner._remoteLaunchTick = now;
                    if (owner._remoteCamera != null) owner._remoteCamera(1);
                }
                Write($"variant projectile {ClassName(self)} class={ClassName(spawned)} locked={locked} from={V(origin)}");
                return spawned;
            }
            uint side = now < owner._aimReleaseUntil ? owner._aimSide : mirror ? 0u : 1u;
            var hand = owner._hands[side];
            if (hand.HaveWorld && now - hand.WorldTick <= HandFreshMs && hand.Units > 1 &&
                Game.GetPlayerController(0) is { IsValid: true } pc && pc.Pawn is RPawnPlayer { IsValid: true } pawn)
            {
                bool locked = target is { IsValid: true };
                if (!locked)
                {
                    newTargetPos = owner.HeadsetAim(pawn, self, hand.Units, hand.LastEye, pc, out _, out _,
                        out Actor? focus, out _);
                    if (focus is { IsValid: true }) newTarget = focus;
                }
                Vector3 toAim = newTargetPos - hand.LastWorld;
                toAim = toAim.LengthSquared() < 1f ? SafeNormalize(dir) : Vector3.Normalize(toAim);
                newLaunch = hand.LastWorld + toAim * (LaunchForward * hand.Units);
                // Keep the stock curve when it is a sensible opening angle, otherwise open like a quick throw.
                float opening = MathF.Acos(Math.Clamp(Vector3.Dot(SafeNormalize(dir), toAim), -1f, 1f)) * 180f / MathF.PI;
                newDir = opening <= 50f ? SafeNormalize(dir) : CurvedLaunch(toAim, Vector3.Zero, side);
                note = $"hand side={side} locked={locked} opening={opening:F0}deg";
            }
            else note = $"stock (hand pose not fresh, side={side})";
        }
        catch (Exception e)
        {
            newLaunch = launch; newDir = dir; newTargetPos = targetPos; newTarget = target;
            note = "stock (error " + e.GetType().Name + ")";
        }
        var result = self.SpawnBatarangProjectile(cls, newLaunch, newDir, newTargetPos, newTarget, bone, rope, secondary,
            mirror, canCombo, managed);
        Write($"native throw {note} target={ClassName(target)}->{ClassName(newTarget)} launch={V(launch)}->{V(newLaunch)} dir={D(dir)}->{D(newDir)} " +
              $"targetPos={V(targetPos)}->{V(newTargetPos)} proj={ClassName(result)}");
        return result;
    }

    private static Vector3 SafeNormalize(Vector3 v) => v.LengthSquared() > 1e-6f ? Vector3.Normalize(v) : Vector3.UnitX;

    // World hand position plus the headset eye the arm IK anchors it to. GetPlayerViewPoint is the
    // stock camera, not the headset, so the chest zone must be measured from this eye instead.
    internal static bool TryReadCombatHand(uint side, RPawnPlayer pawn, out Vector3 relative,
        out Vector3 world, out float grip, out float index, out uint generation)
    {
        relative = world = default; grip = index = 0; generation = 0;
        var self = _instance;
        if (self == null || side > 1 || self._driveActive() == 0 ||
            self._equipped is { IsValid: true } || GadgetHolsters.HasDrawnGadget) return false;
        ViewGripPose view = default;
        GripPose pose;
        FingerPose fingers;
        bool mapped = self._readViewGrip != null && self._readViewGrip(side, pawn.Ptr, &view) == 1;
        if (mapped)
            pose = view.Grip;
        else if (self._readGrip(side, &pose) != 1) return false;
        if (self._readFingers(side, &fingers) != 1 || pose.CameraAnchored == 0 ||
            !float.IsFinite(pose.UnitsPerMeter) || pose.UnitsPerMeter <= 1) return false;
        relative = (pose.Position - pose.CameraCenter) / pose.UnitsPerMeter;
        world = pose.Position;
        if (mapped)
        {
            Vector3 carry = pawn.Location - view.PawnLocation;
            if (Finite(carry) && carry.LengthSquared() < 150f * 150f) world += carry;
        }
        grip = fingers.Grip; index = fingers.Index; generation = pose.Generation;
        return Finite(relative) && Finite(world) && float.IsFinite(grip) && float.IsFinite(index);
    }

    private bool ReadHand(uint side, RPawnPlayer pawn, out Vector3 world, out Vector3 eye, out float units)
    {
        world = eye = default;
        units = 0;
        GripPose grip;
        if (_readViewGrip != null)
        {
            ViewGripPose view;
            if (_readViewGrip(side, pawn.Ptr, &view) == 1)
            {
                Vector3 carry = pawn.Location - view.PawnLocation;
                if (Finite(carry) && carry.LengthSquared() <= 150f * 150f)
                {
                    world = view.Grip.Position + carry;
                    eye = view.Grip.CameraCenter + carry;
                    units = view.Grip.UnitsPerMeter;
                    return Finite(world) && Finite(eye) && float.IsFinite(units) && units > 1;
                }
            }
        }
        if (_readGrip(side, &grip) != 1 || grip.CameraAnchored == 0) return false;
        world = grip.Position;
        eye = grip.CameraCenter;
        units = grip.UnitsPerMeter;
        return Finite(world) && Finite(eye) && eye != Vector3.Zero && float.IsFinite(units) && units > 1;
    }

    private static bool TryChest(RPawnPlayer pawn, float units, out Vector3 chest, out Vector3 forward)
    {
        chest = forward = default;
        if (pawn.Mesh is not { IsValid: true } mesh || mesh.MatchRefBone(ChestBone) < 0)
            return false;
        Vector3 direction = pawn.Rotation.ToDirection();
        float yaw = MathF.Atan2(direction.Y, direction.X);
        if (!float.IsFinite(yaw)) return false;
        forward = new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0);
        chest = mesh.GetBoneLocation(ChestBone, 0) + units * .14f * forward;
        return Finite(chest);
    }

    private void ClearChestCue()
    {
        if (_chestCueLocal != null) _chestCueLocal(0, 0, 0, 0, 0, 0);
        else if (_chestCue != null) _chestCue(0, 0, 0, 0, 0, 0);
    }

    private void PublishChestCue(RPawnPlayer pawn, Vector3 chest, Vector3 forward, float units)
    {
        Vector3 point = chest + units * .08f * forward;
        float yaw = MathF.Atan2(forward.Y, forward.X);
        if (_chestCueLocal != null)
        {
            point -= pawn.Location;
            _chestCueLocal(pawn.Ptr, point.X, point.Y, point.Z, yaw, units);
        }
        else if (_chestCue != null) _chestCue(point.X, point.Y, point.Z, yaw, units, 1);
    }

    private static bool BatarangReady(RBatarang batarang) => StateName(batarang) == "GS_AttachedToBelt";
    private static string StateName(RBatarang batarang)
    {
        try { return batarang.GadgetState.ToString(); }
        catch { return "?"; }
    }

    // Direction of the swing over the last samples, pawn-relative (metres), as a unit vector or zero.
    private static Vector3 SwingDirection(Queue<Sample> history, RPawnPlayer pawn)
    {
        if (history.Count < 2) return Vector3.Zero;
        Sample first = default, last = default;
        bool any = false;
        foreach (var sample in history) { if (!any) { first = sample; any = true; } last = sample; }
        Vector3 delta = last.Local - first.Local;
        return delta.LengthSquared() > .0004f ? Vector3.Normalize(delta) : Vector3.Zero;
    }

    private static float PeakSpeed(Queue<Sample> history)
    {
        float peak = 0;
        Sample? previous = null;
        foreach (var sample in history)
        {
            if (previous is { } p && sample.Tick > p.Tick)
                peak = MathF.Max(peak, Vector3.Distance(sample.Local, p.Local) / ((sample.Tick - p.Tick) / 1000f));
            previous = sample;
        }
        return peak;
    }

    private void Throw(uint side, RPlayerController pc, RPawnPlayer pawn, RBatarang batarang, Vector3 hand, float units,
        Vector3 eye, Rotator view, float travel, float speed, Vector3 swing)
    {
        Vector3 aimPoint = HeadsetAim(pawn, batarang, units, eye, pc, out eye, out Vector3 gaze, out Actor? target,
            out string hitName);
        string source = hitName.StartsWith("headset") ? "headset" : "fallback";
        // Straight line from the hand to the aim point. Never let it leave the view cone.
        Vector3 toAim = aimPoint - hand;
        toAim = toAim.LengthSquared() < 1f ? gaze : Vector3.Normalize(toAim);
        if (Vector3.Dot(toAim, gaze) < .5f)
        {
            toAim = gaze;
            aimPoint = hand + gaze * (FreeThrowMeters * units);
            hitName += " (gaze fallback)";
        }
        // Boomerang: like the stock throw, launch off to the side and let the projectile home onto the
        // aim point. The launch follows the swing when it is usable, and always opens at least
        // CurveMinDegrees towards the throwing hand's side.
        Vector3 dir = CurvedLaunch(toAim, swing, side);
        Vector3 launch = hand + toAim * (LaunchForward * units);
        bool left = side == 0;
        RBatarangProjectile? projectile = null;
        string result;
        try
        {
            if (pc is not { IsValid: true } || pawn is not { IsValid: true } || batarang is not { IsValid: true })
            {
                result = "aborted: invalid actor";
            }
            else if (batarang.BatarangProjectileClass is not { IsValid: true } projClass)
            {
                result = "aborted: missing projectile class";
            }
            else if (!Finite(launch) || !Finite(dir) || !Finite(aimPoint) || dir.LengthSquared() < 0.01f)
            {
                result = "aborted: non-finite aim";
            }
            else
            {
                batarang.AimLocation = launch;
                batarang.AimDirection = dir;
                _selfSpawn = true;
                projectile = batarang.SpawnBatarangProjectile(projClass, launch, dir, aimPoint,
                    target is { IsValid: true } ? target : null!, default, 0f, false, left, true, true);
                _selfSpawn = false;
                if (projectile is { IsValid: true })
                {
                    batarang.ThrowBatarangCommon(projectile);
                    result = "thrown";
                }
                else result = "spawn failed";
            }
        }
        catch (Exception e) { result = "error " + e.GetType().Name + ": " + e.Message; }
        finally { _selfSpawn = false; }
        float gazePitch = MathF.Asin(Math.Clamp(gaze.Z, -1f, 1f)) * 180f / MathF.PI;
        float curve = MathF.Acos(Math.Clamp(Vector3.Dot(dir, toAim), -1f, 1f)) * 180f / MathF.PI;
        Write($"throw side={side} {result} aim-from={source} gazePitch={gazePitch:F0}deg curve={curve:F0}deg " +
              $"travel={travel:F2}m speed={speed:F1}m/s launch={V(launch)} dir={D(dir)} toAim={D(toAim)} swing={D(swing)} " +
              $"aim={V(aimPoint)} dist={Vector3.Distance(eye, aimPoint) / units:F1}m hit={hitName} target={ClassName(target)} " +
              $"proj={ClassName(projectile)}");
    }

    // Point the headset is looking at. The gaze sample is the camera after head tracking; when it is
    // stale, fall back to the arm IK eye with the controller view rotation.
    private Vector3 HeadsetAim(RPawnPlayer pawn, RBatarang batarang, float units, Vector3 fallbackEye,
        RPlayerController pc, out Vector3 eye, out Vector3 gaze, out Actor? target, out string hitName)
    {
        pc.GetPlayerViewPoint(out _, out Rotator view);
        bool tracked = ReadAimGaze(view, fallbackEye, out eye, out gaze);
        long age = Environment.TickCount64 - _focusTick;
        if (_focusPawn == pawn.Ptr && _focusGadget == batarang.Ptr && age <= 2 * FocusIntervalMs &&
            _focusTarget is RPawnVillain focused && IsLiveAimTarget(focused))
        {
            Vector3 point = batarang.GetBatarangTargetPoint(focused);
            if (Finite(point) && point != Vector3.Zero && pawn.FastTrace(point, eye, Vector3.Zero, false))
            {
                target = focused;
                hitName = "preview enemy " + ClassName(focused);
                return point;
            }
        }
        return ResolveAim(pawn, batarang, units, eye, gaze, out target, tracked ? "headset:" : "fallback:", out hitName);
    }

    private bool ReadAimGaze(Rotator view, Vector3 fallbackEye, out Vector3 eye, out Vector3 gaze)
    {
        eye = fallbackEye;
        gaze = Direction(view);
        Gaze sample;
        if (_readGaze != null && _readGaze(&sample) != 0 && sample.Generation != 0 && Finite(sample.Position) &&
            Finite(sample.Direction) && sample.Direction.LengthSquared() > .5f)
        {
            eye = sample.Position;
            gaze = Vector3.Normalize(sample.Direction);
            return true;
        }
        return false;
    }

    private Vector3 ResolveAim(RPawnPlayer pawn, RBatarang batarang, float units, Vector3 eye, Vector3 gaze,
        out Actor? target, string source, out string hitName)
    {
        hitName = source;
        bool aimed = false;
        Vector3 aimPoint = default;
        target = null;
        // The enemy you are looking at wins over the scene trace, the same way the stock throw locks on.
        if (FocusedEnemy(pawn, batarang, eye, gaze, units, out RPawnVillain? focused, out Vector3 focusPoint,
            out float focusDegrees, out float focusMeters))
        {
            target = focused;
            hitName += $"enemy {ClassName(focused)} {focusDegrees:F1}deg {focusMeters:F0}m";
            return focusPoint;
        }
        // Walk the headset ray. Invisible volumes (audio, triggers, blocking volumes) and anything closer
        // than MinAimDistance are skipped. A trace that starts inside a volume reports a hit at its start,
        // so each retry starts well past the furthest point reached so far.
        Vector3 end = eye + gaze * TraceRange;
        float reached = 0;
        var skipped = new List<string>();
        try
        {
            for (int step = 0; step < MaxTraceSteps && reached < TraceRange; step++)
            {
                Vector3 start = eye + gaze * reached;
                var hit = pawn.Trace(out Vector3 hitLocation, out _, end, start,
                    Component.ECollisionFilter.COF_Projectile, Vector3.Zero, out _, 0);
                if (hit is not { IsValid: true }) break;
                string name = ClassName(hit);
                float along = Vector3.Dot(hitLocation - eye, gaze);
                if (name.Contains("Volume", StringComparison.OrdinalIgnoreCase) || hit is Volume ||
                    along < MinAimDistance * units || !Finite(hitLocation))
                {
                    skipped.Add(name);
                    reached = MathF.Max(reached + TraceStep, along + 10f);
                    continue;
                }
                aimPoint = hitLocation;
                aimed = true;
                hitName += name;
                if (hit is RPawnVillain villain)
                {
                    target = villain;
                    Vector3 point = batarang.GetBatarangTargetPoint(villain);
                    if (Finite(point) && point != Vector3.Zero) aimPoint = point;
                }
                break;
            }
        }
        catch (Exception e) { hitName += "trace error " + e.GetType().Name; }
        if (skipped.Count > 0) hitName += $" skipped={skipped.Count}x{skipped[0]}";
        if (!aimed)
        {
            // Nothing solid on the view ray: use the game's own free-throw target, as an LT throw does.
            try
            {
                Vector3 dumb = batarang.GetBatarangDumbTargetLocation(eye, Rotator.FromDirection(gaze));
                float along = Vector3.Dot(dumb - eye, gaze);
                if (Finite(dumb) && along > MinAimDistance * units &&
                    Vector3.Dot(Vector3.Normalize(dumb - eye), gaze) > .97f)
                {
                    aimPoint = dumb;
                    hitName += " (game free-throw point)";
                    aimed = true;
                }
            }
            catch { }
            if (!aimed)
            {
                aimPoint = eye + gaze * (FreeThrowMeters * units);
                hitName += " (default distance)";
            }
        }

        return aimPoint;
    }

    // Living, visible enemy nearest the centre of the headset view. The cone is FocusMinDegrees wide up
    // close and widens so that at distance anything within FocusMissMeters of the view line still counts,
    // capped at FocusMaxDegrees. Line of sight is checked from the eye to the batarang target point.
    private static bool FocusedEnemy(RPawnPlayer self, RBatarang batarang, Vector3 eye, Vector3 gaze, float units,
        out RPawnVillain? best, out Vector3 bestPoint, out float bestDegrees, out float bestMeters)
    {
        best = null;
        bestPoint = default;
        bestDegrees = float.MaxValue;
        bestMeters = 0;
        try
        {
            var world = Game.GetWorldInfo();
            if (world is not { IsValid: true }) return false;
            // Cheap range rejection before asking the game for a skeletal target on each pawn.
            float broadRange = (FocusRangeMeters + 3f) * units;
            int guard = 0;
            for (var p = world.PawnList; p is { IsValid: true } && guard < 512; p = p.NextPawn, guard++)
            {
                if (p is not RPawnVillain villain || villain.bDeleteMe || villain.Health <= 0) continue;
                if (Vector3.DistanceSquared(villain.Location, eye) > broadRange * broadRange) continue;
                try { if (!villain.IsAliveAndWell() || villain.IsIncapacitated()) continue; } catch { }
                Vector3 point;
                try { point = batarang.GetBatarangTargetPoint(villain); } catch { point = default; }
                if (!Finite(point) || point == Vector3.Zero) point = villain.Location;
                Vector3 offset = point - eye;
                float distance = offset.Length();
                if (!float.IsFinite(distance) || distance < 1e-3f || units <= 1e-3f) continue;
                float meters = distance / units;
                if (meters < MinAimDistance || meters > FocusRangeMeters) continue;
                float cos = Vector3.Dot(offset / distance, gaze);
                float degrees = MathF.Acos(Math.Clamp(cos, -1f, 1f)) * 180f / MathF.PI;
                float allowed = Math.Clamp(MathF.Atan(FocusMissMeters / meters) * 180f / MathF.PI,
                    FocusMinDegrees, FocusMaxDegrees);
                if (degrees > allowed || degrees >= bestDegrees) continue;
                bool visible;
                try { visible = self.FastTrace(point, eye, Vector3.Zero, false); } catch { visible = true; }
                if (!visible) continue;
                best = villain;
                bestPoint = point;
                bestDegrees = degrees;
                bestMeters = meters;
            }
        }
        catch (Exception e) { Write("focus error: " + e.Message); }
        return best != null;
    }

    // Rotate the aim direction towards the swing, between CurveMinDegrees and CurveMaxDegrees. Without a
    // usable swing, open towards the throwing hand's side (right hand starts right, left starts left).
    private static Vector3 CurvedLaunch(Vector3 toAim, Vector3 swing, uint side)
    {
        Vector3 sideways = Vector3.Cross(Vector3.UnitZ, toAim); // UE: X forward, Y right, Z up
        if (sideways.LengthSquared() < 1e-4f) return toAim;
        sideways = Vector3.Normalize(sideways) * (side == 0 ? -1f : 1f);
        Vector3 lateral = swing - toAim * Vector3.Dot(swing, toAim);
        lateral.Z *= .3f; // keep the arc mostly horizontal
        Vector3 axisTowards = lateral.LengthSquared() > .01f && Vector3.Dot(swing, toAim) > -.2f
            ? Vector3.Normalize(lateral) : sideways;
        float degrees = lateral.LengthSquared() > .01f
            ? Math.Clamp(MathF.Asin(Math.Clamp(lateral.Length(), 0f, 1f)) * 180f / MathF.PI, CurveMinDegrees, CurveMaxDegrees)
            : CurveMinDegrees;
        float radians = degrees * MathF.PI / 180f;
        return Vector3.Normalize(toAim * MathF.Cos(radians) + axisTowards * MathF.Sin(radians));
    }

    // UE3 rotator units: 65536 per turn.
    private static Vector3 Direction(Rotator r)
    {
        float yaw = r.Yaw * (MathF.PI * 2f / 65536f), pitch = r.Pitch * (MathF.PI * 2f / 65536f);
        return new Vector3(MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch));
    }

    private static bool ReadEnabled()
    {
        try
        {
            string path = Path.Combine(BinariesDirectory(), "akvr_settings.ini");
            if (!File.Exists(path)) return true;
            foreach (string raw in File.ReadLines(path))
            {
                int eq = raw.IndexOf('=');
                if (eq > 0 && raw[..eq].Trim().Equals("batarang_hand_throw", StringComparison.OrdinalIgnoreCase))
                    return raw[(eq + 1)..].Trim() != "0";
            }
        }
        catch { }
        return true;
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static string V(Vector3 v) => $"({v.X:F0},{v.Y:F0},{v.Z:F0})";
    private static string D(Vector3 v) => $"({v.X:F2},{v.Y:F2},{v.Z:F2})";
    private static string ClassName(GameObject? o)
    {
        try { return o is { IsValid: true } ? o.Class?.Name.ToString() ?? "?" : "none"; }
        catch { return "?"; }
    }

    private static string BinariesDirectory()
    {
        using var process = Process.GetCurrentProcess();
        return Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
    }

    private static void Write(string text)
    {
        try
        {
            if (_logFailed) return;
            if (_log == null)
            {
                string dir = Path.Combine(BinariesDirectory(), "akn");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir, "batarang_hand_throw.log");
                string prevPath = Path.Combine(dir, "batarang_hand_throw.prev.log");
                try { if (File.Exists(logPath)) File.Copy(logPath, prevPath, overwrite: true); } catch { }
                _log = new StreamWriter(new FileStream(logPath, FileMode.Create,
                    FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                _start = Environment.TickCount64;
                _log.WriteLine($"AKVR batarang hand throw {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            }
            if (_log.BaseStream.Length > MaxLogBytes) return;
            _log.WriteLine($"{Environment.TickCount64 - _start,8} {text}");
        }
        catch { _logFailed = true; }
    }
}
