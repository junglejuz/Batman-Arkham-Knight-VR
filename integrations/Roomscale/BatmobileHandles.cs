using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

internal sealed class BatmobileHandles
{
    internal static BatmobileHandles? Active;
    private record struct Grip(Vector3 Position, Quaternion Rotation);
    private record struct Pair(Grip Left, Grip Right)
    {
        public Grip At(int slot) => slot == 0 ? Left : Right;
    }
    private struct Hand
    {
        public int Slot;
        public Grip AttachFrom;
        public Grip LastTarget;
        public float StartHeight;
        public long GrabbedAt;
        public long ReleasedAt;
        public bool Pulled;
    }
    internal const int HandBlendMs = 120;
    private const int WheelSlot = 2;
    private const float PullThreshold = .10f;
    private const float HandleTravel = 6f;
    private readonly float[] _handleLift = new float[WheelSlot];
    private long _lastHandleUpdate;
    private const float Mk2WheelLock = MathF.PI / 3f;
    private const float StockSteeringDeadzone = .30f; // XboxTypeS_LeftX -> aStrafe in BmInput.ini
    private const string Mk2Mesh = "Batmobile_MK2_Mesh.Mesh.Batmobile_MK2_Skin";
    private enum Stage { None, Right, ConfirmRight, Left, ConfirmLeft, Switch, ConfirmSwitch, Roof, ConfirmRoof }
    internal bool ExitPending => _ejectUntil != 0 && Environment.TickCount64 < _ejectUntil;
    internal uint FreeGestureHands { get; private set; }
    internal bool IsHoldingSideHandle(int hand) => _stage == Stage.None && _hands[hand].Slot is >= 0 and < WheelSlot;
    private readonly long[] _gestureResumeAt = new long[2];
    private static readonly string ProfilePath = Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath)!, "akvr_batmobile_handles.txt");
    private readonly Dictionary<string, Pair> _profiles = new(StringComparer.Ordinal);
    private readonly Hand[] _hands = new Hand[2];
    private readonly Grip[] _live = new Grip[2];
    private Stage _stage;
    private bool _calibrateWheel;
    private Pair _draft;
    private string? _meshKey;
    private nint _vehicle;
    private nint _meshIdentity;
    private uint _trackingGeneration;
    private int _previous = -1;
    private bool _armed, _dual, _blocked, _loadAttempted;
    private long _singleAt, _ejectUntil;
    private string? _status;
    private long _statusUntil;
    private ReadButtons? _buttons;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SwitchCue(uint kind, nint car, float x, float y, float z, float glow);
    private SwitchCue? _switchCue;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SwitchPreviewAnchor(uint kind, nint car, float x, float y, float z);
    private SwitchPreviewAnchor? _switchPreviewAnchor;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void HapticPulse(uint hands, float amplitude, float seconds, float frequency);
    private HapticPulse? _switchHaptic;
    private uint _battleTouch, _roofTouch;
    private ReadPanel? _panel;
    private Wizard? _wizard;
    private SetInput? _input;
    private SetWheel? _wheelInput;
    private SetWheelVisual? _wheelVisual;
    private SetHandleVisual? _handleVisual;
    private BattleInput? _battleInput;
    private BattleCamera? _battleCamera;
    private CockpitDriver? _cockpitDriver;
    private ReadBattleRay? _readBattleRay;
    private BattleDepth? _battleDepth;
    private BattleHit? _battleHit;
    private ReadMarkerSetting? _cockpitCurrent;
    private ReadFirstPerson? _firstPerson;
    private nint _battleVehicle, _battleDriver;
    private bool _battleMode, _clickArmed;
    private enum BattleView { Exterior, Cockpit }
    private BattleView _battleView, _requestedView;
    internal bool ExteriorBattle => _battleMode && _battleView == BattleView.Exterior;
    internal bool CockpitBattle => _battleMode && _battleView == BattleView.Cockpit;
    internal bool CockpitViewActive => !ExitPending && !ExteriorBattle &&
        (CockpitBattle || _cockpitCurrent?.Invoke() == 1);
    internal bool UsesCockpitBattle(nint vehicle, nint driver) =>
        _battleVehicle == vehicle && _battleDriver == driver && (CockpitBattle ||
            (!_battleMode && _battleRequest != 0 && _requestedView == BattleView.Cockpit));
    private uint _switchNear;
    private int _previousSwitchInput = -1;
    private uint _switchGeneration;
    private bool _roofOpenWanted;
    private nint _roofVehicle;
    private uint _roofNear;
    private int _previousRoofInput = -1;
    private uint _roofGeneration;
    internal bool ShouldKeepRoofOpen(nint vehicle) => _roofVehicle == vehicle && _roofOpenWanted;
    internal bool RoofPreference(nint vehicle, bool fallback) => _roofVehicle == vehicle ? _roofOpenWanted : fallback;
    private ulong _lastDepthFrame = ulong.MaxValue;
    private long _battleRequest;
    private bool _ejectAfterBattle;
    private bool _reportedCockpitControls;
    private string? _battleSource;
    private readonly float[] _wheelReference = new float[2];
    private int _wheelHands;
    private bool _wheelSampleLost;
    private float _wheelAngle, _wheelBase;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadButtons(out float left, out float right);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadMarkerSetting();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong ReadPanel();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Wizard(int status);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetInput(int command);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetWheel(float steering, uint hands);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetWheelVisual(float angle, int held);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetHandleVisual(float left, float right);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BattleInput(int eligible, uint consumeGrips);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadFirstPerson(nint camera);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BattleCamera(nint camera, int viewpoint);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CockpitDriver(nint controller, nint vehicle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadBattleRay(nint camera,
        out Vector3 eye, out Vector3 direction, out float unitsPerMeter, out ulong frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BattleDepth(nint camera, ulong frame, float meters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BattleHit(nint camera, ulong frame,
        float x, float y, float z, float meters);

    internal void Resolve()
    {
        if (_input != null) return;
        foreach (string name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module == 0) continue;
            _buttons = Export<ReadButtons>(module, "akvr_batmobile_handle_buttons");
            _switchCue = Export<SwitchCue>(module, "akvr_batmobile_switch_cue");
            _switchPreviewAnchor = Export<SwitchPreviewAnchor>(module, "akvr_batmobile_switch_preview_anchor");
            _switchHaptic = Export<HapticPulse>(module, "akvr_combat_haptic");
            _panel = Export<ReadPanel>(module, "akvr_panel_state");
            _wizard = Export<Wizard>(module, "akvr_batmobile_handle_wizard");
            _showMarkers = Export<ReadMarkerSetting>(module, "akvr_batmobile_cockpit_markers");
            _wheelInput = Export<SetWheel>(module, "akvr_batmobile_wheel_input");
            _battleInput = Export<BattleInput>(module, "akvr_batmobile_battle_input");
            _battleCamera = Export<BattleCamera>(module, "akvr_batmobile_battle_camera");
            _cockpitDriver = Export<CockpitDriver>(module, "akvr_batmobile_cockpit_driver");
            _readBattleRay = Export<ReadBattleRay>(module, "akvr_batmobile_battle_ray");
            _battleDepth = Export<BattleDepth>(module, "akvr_batmobile_battle_depth");
            _battleHit = Export<BattleHit>(module, "akvr_batmobile_battle_hit");
            _cockpitCurrent = Export<ReadMarkerSetting>(module, "akvr_batmobile_cockpit_current");
            _firstPerson = Export<ReadFirstPerson>(module, "akvr_batmobile_first_person");
            var input = Export<SetInput>(module, "akvr_batmobile_handle_input");
            if (_buttons == null || _wizard == null || _panel == null || input == null) continue;
            _input = input;
            var stereo = GetModuleHandleW(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "XINPUT9_1_0.dll"));
            if (stereo != 0)
            {
                _wheelVisual = Export<SetWheelVisual>(stereo, "akn_mk2_wheel_pose");
                _handleVisual = Export<SetHandleVisual>(stereo, "akn_mk2_handle_pose");
            }
            Active = this;
            Load();
            break;
        }
    }

    private static T? Export<T>(nint module, string name) where T : Delegate
    {
        nint address = GetProcAddress(module, name);
        return address == 0 ? null : Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    internal void Reset()
    {
        ClearBattle();
        _roofOpenWanted = false;
        _roofVehicle = 0;
        ResetCockpitInputs();
    }

    internal void ResetCockpitInputs()
    {
        _input?.Invoke(0);
        _wizard?.Invoke(0);
        _vehicle = 0;
        _meshIdentity = 0;
        _meshKey = null;
        _stage = Stage.None;
        _ejectUntil = 0;
        ResetBattleSwitch();
        ResetRoofSwitch();
        ResetHands();
    }

    private void ClearBattle()
    {
        if (_battleVehicle != 0)
        {
            _battleInput?.Invoke(0, 0);
            _battleCamera?.Invoke(0, 0);
            _cockpitDriver?.Invoke(0, 0);
        }
        _battleVehicle = _battleDriver = 0;
        _lastDepthFrame = ulong.MaxValue;
        _battleMode = _clickArmed = false;
        ResetBattleSwitch();
        _battleView = _requestedView = BattleView.Exterior;
        _battleRequest = 0;
        _ejectAfterBattle = false;
        _battleSource = null;
    }

    internal void TickBattle(RPlayerController controller, RVehicleBatmobileBase? car)
    {
        if (_battleInput == null || _cockpitCurrent == null || _firstPerson == null || _panel == null || _buttons == null) return;
        if (car is not { IsValid: true, bRemoteDrive: false } || controller.bCinematicMode ||
            car.Driver is not { IsValid: true, Health: > 0 } driver ||
            controller.PlayerCamera is not R3rdPersonCamera { IsValid: true } camera ||
            camera.ViewTarget.Target is RCinematicCameraActor)
        {
            ClearBattle();
            return;
        }
        bool mode = car.ArmouredMode || car.bBattleModeControlled || car.IsInBattleMode();
        bool sameVehicle = _battleVehicle == car.Ptr && _battleDriver == driver.Ptr;
        bool firstPerson = _firstPerson(camera.Ptr) == 1;
        if ((_panel() & 3) == 0 && !firstPerson && !mode)
        {
            ClearBattle();
            return;
        }
        if (_cockpitCurrent() != 1 && !mode && (!sameVehicle || _battleRequest == 0))
        {
            ClearBattle();
            return;
        }
        if (!sameVehicle)
        {
            ClearBattle();
            _battleVehicle = car.Ptr;
            _battleDriver = driver.Ptr;
        }
        long now = Environment.TickCount64;
        if (!firstPerson && _battleView == BattleView.Cockpit)
        {
            _battleView = BattleView.Exterior;
            _lastDepthFrame = ulong.MaxValue;
        }
        if (mode != _battleMode)
        {
            if (_battleRequest != 0)
                Debug.Log($"AKVR Batmobile Battle Mode confirmed: active={mode}, source={_battleSource}");
            _battleView = mode && firstPerson
                ? (_battleRequest != 0 ? _requestedView : _cockpitCurrent() == 1 ? BattleView.Cockpit : BattleView.Exterior)
                : BattleView.Exterior;
            _battleRequest = 0;
            ResetBattleSwitch();
            _battleMode = mode;
            _lastDepthFrame = ulong.MaxValue;
            _ejectUntil = 0;
            _stage = Stage.None;
            ResetHands();
            _input?.Invoke(0);
            _wizard?.Invoke(0);
            if (!mode && _ejectAfterBattle)
            {
                _input?.Invoke(2);
                _ejectUntil = now + 240;
                Debug.Log("Batmobile handles: eject requested after returning to pursuit.");
            }
            _ejectAfterBattle = false;
        }
        if (_battleRequest != 0 && now - _battleRequest >= 2000)
        {
            Debug.Log($"AKVR Batmobile Battle Mode did not change after {_battleSource}");
            _battleRequest = 0;
            _ejectAfterBattle = false;
        }
        int raw = _buttons(out _, out _);
        bool menu = (_panel() & 3) != 0;
        bool notTransition = camera.ViewTarget.Target is not RPlayerTransitionCameraActor;
        bool gameplay = !menu && notTransition;
        // Keep the Battle Mode camera & cannon raycast live while the VR overlay menu is open
        // so Batmobile raycast HUD attachments stay visible and trackable during adjustment.
        bool aim = mode && (notTransition || (firstPerson && CockpitBattle));
        _battleCamera?.Invoke(aim ? camera.Ptr : 0, firstPerson && _battleView == BattleView.Cockpit ? 2 : 1);
        bool cockpitControls = !menu && firstPerson && aim && CockpitBattle;
        int controls = _cockpitDriver?.Invoke(cockpitControls ? controller.Ptr : 0, cockpitControls ? car.Ptr : 0) ?? 0;
        if (cockpitControls && !_reportedCockpitControls)
        {
            Debug.Log(controls == 1 ? "AKVR Batmobile: independent cockpit Battle Mode controls active."
                : "AKVR Batmobile: independent cockpit controls unavailable. Native controls active.");
            _reportedCockpitControls = true;
        }
        if (aim) UpdateBattleDepth(controller, camera, car, driver);
        if (!firstPerson)
        {
            ResetBattleSwitch();
            _battleInput(0, 0);
            _clickArmed = false;
            return;
        }
        bool available = gameplay && _stage == Stage.None;
        if (!available) ResetBattleSwitch();
        _battleInput(1, available ? _switchNear : 0);
        // Build raw release edges even when the corresponding XInput bit is reserved.
        if (!available || raw < 0 || (raw & 128) == 0) { _clickArmed = false; return; }
        if ((raw & 64) == 0) { _clickArmed = true; return; }
        if (!_clickArmed) return;
        _clickArmed = false;
        RequestBattle(controller, BattleView.Exterior, "right-stick click");
    }

    private bool RequestBattle(RPlayerController controller, BattleView view, string source)
    {
        if (_battleRequest != 0 || ExitPending) return false;
        if (_battleMode && _battleView != view)
        {
            _battleView = view;
            _lastDepthFrame = ulong.MaxValue;
            _battleCamera?.Invoke(0, 0);
            ResetBattleSwitch();
            ResetHands();
            _input?.Invoke(0);
            Debug.Log($"AKVR Batmobile Battle Mode view: {view}, source={source}");
            return true;
        }
        _battleRequest = Environment.TickCount64;
        _requestedView = view;
        _battleSource = source;
        Debug.Log($"AKVR Batmobile Battle Mode requested: {source}, previously active={_battleMode}");
        using var command = new FString("ToggleBattleMode");
        using var reply = controller.ConsoleCommand(command);
        if (!string.IsNullOrWhiteSpace(reply.ToString()))
            Debug.Log("AKVR Batmobile Battle Mode command: " + reply);
        return true;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private int _rayDiagCount;
    private long _lastRayDiagMs;

    private static bool TraceProjectile(RVehicleBatmobileBase car, Pawn driver,
        Vector3 origin, Vector3 direction, float maxDistance, float units, out Vector3 hitPoint, out string hitActor)
    {
        Vector3 end = origin + direction * maxDistance;
        Vector3 start = origin;
        hitPoint = end;
        hitActor = "none";
        for (int attempt = 0; attempt < 16; attempt++)
        {
            var hit = driver.Trace(out var point, out _, end, start,
                Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
            if (hit is not { IsValid: true }) return false;
            float distance = Vector3.Dot(point - origin, direction);
            if (!float.IsFinite(distance) || distance >= maxDistance) return false;
            if (hit.Ptr != car.Ptr && hit.Ptr != driver.Ptr && hit is not Volume && distance > .05f * units)
            {
                hitPoint = point;
                hitActor = hit.GetType().Name;
                return true;
            }
            float step = hit.Ptr == car.Ptr || hit.Ptr == driver.Ptr ? .60f * units : .20f * units;
            start += direction * MathF.Max(step, Vector3.Dot(point - start, direction) + step);
            if (Vector3.Dot(start - origin, direction) >= maxDistance) return false;
        }
        return false;
    }

    private static string FormatDir(Vector3 dir)
    {
        float len = dir.Length();
        if (!IsFinite(dir) || len < 1e-4f) return "invalid";
        var n = dir / len;
        float yaw = MathF.Atan2(n.Y, n.X) * (180f / MathF.PI);
        float pitch = MathF.Asin(Math.Clamp(n.Z, -1f, 1f)) * (180f / MathF.PI);
        return $"y={yaw:F1},p={pitch:F1}";
    }

    private void UpdateBattleDepth(RPlayerController controller, R3rdPersonCamera camera, RVehicleBatmobileBase car, Pawn driver)
    {
        if (_readBattleRay == null || (_battleHit == null && _battleDepth == null) ||
            _readBattleRay(camera.Ptr, out var eye, out var direction, out float units, out ulong frame) != 1 ||
            _lastDepthFrame == frame) return;
        bool firstSample = _lastDepthFrame == ulong.MaxValue;
        _lastDepthFrame = frame;
        const float farMeters = 80f;
        float maxDist = farMeters * units;
        bool hitSurface = TraceProjectile(car, driver, eye, direction, maxDist, units, out var hitPoint, out var hitActor);
        float eyeDist = Vector3.Distance(hitPoint, eye);
        float meters = float.IsFinite(eyeDist) ? Math.Clamp(eyeDist / units, .5f, farMeters) : farMeters;
        if (_battleHit != null) _battleHit(camera.Ptr, frame, hitPoint.X, hitPoint.Y, hitPoint.Z, meters);
        else _battleDepth!(camera.Ptr, frame, meters);
        long nowMs = Environment.TickCount64;
        if (firstSample || (_rayDiagCount < 10 && nowMs - _lastRayDiagMs >= 2000))
        {
            _lastRayDiagMs = nowMs;
            _rayDiagCount++;
            var cur = car.CurrentWeapon;
            var chain = car.GetChainGun();
            var pov = camera.CameraCache.POV;
            string chainDir = chain is { IsValid: true } && IsFinite(chain.WorldAimPosition) && chain.WorldAimPosition.LengthSquared() > 1f
                ? $"{FormatDir(chain.WorldAimPosition - eye)}@{Vector3.Distance(chain.WorldAimPosition, eye) / units:F1}m"
                : "zero";
            string chainAimPos = chain is { IsValid: true } ? $"({chain.AimPosition.X:F2},{chain.AimPosition.Y:F2},{chain.AimPosition.Z:F2}) rel={chain.bRelativeAiming}" : "null";
            string curAimPos = cur is { IsValid: true } ? $"({cur.AimPosition.X:F2},{cur.AimPosition.Y:F2},{cur.AimPosition.Z:F2}) rel={cur.bRelativeAiming}" : "null";
            controller.GetPlayerViewPoint(out var vpLoc, out var vpRot);
            float vpOff = Vector3.Distance(vpLoc, eye) / units;
            Debug.Log($"AKVR Batmobile Battle Mode aim diag: view={_battleView}, hit={hitSurface}({hitActor})@{meters:F1}m, " +
                $"ray({FormatDir(direction)}), pov(y={pov.Rotation.Yaw:F1},p={pov.Rotation.Pitch:F1}), " +
                $"vp(y={vpRot.Yaw:F1},p={vpRot.Pitch:F1},dEye={vpOff:F2}m), car(y={car.Rotation.Yaw:F1}), ctrl(y={controller.Rotation.Yaw:F1}), " +
                $"chainWorldAim({chainDir}).");
        }
    }

    private void ResetHands()
    {
        _switchCue?.Invoke(0, 0, 0, 0, 0, 0);
        _switchCue?.Invoke(1, 0, 0, 0, 0, 0);
        FreeGestureHands = 0;
        Array.Clear(_gestureResumeAt);
        StopWheel();
        Array.Clear(_handleLift);
        _lastHandleUpdate = 0;
        _handleVisual?.Invoke(0, 0);
        for (int hand = 0; hand < 2; hand++) _hands[hand] = new Hand { Slot = -1 };
        _previous = -1;
        _armed = _dual = _blocked = false;
        _singleAt = 0;
    }

    private void UpdateFreeGestureHands(uint tracked, long now)
    {
        FreeGestureHands = 0;
        if (_blocked || ExitPending) return;
        // Reserving a grip edge for a switch has no effect on tracked finger curls.
        for (int hand = 0; hand < 2; ++hand)
            if ((tracked & (1u << hand)) != 0 && _hands[hand].Slot < 0 &&
                _hands[hand].ReleasedAt == 0 && now >= _gestureResumeAt[hand])
                FreeGestureHands |= 1u << hand;
    }

    private void ResetBattleSwitch()
    {
        _switchCue?.Invoke(0, 0, 0, 0, 0, 0);
        _switchNear = _battleTouch = 0;
        _previousSwitchInput = -1;
        _switchGeneration = 0;
    }

    internal uint UpdateBattleSwitch(RPlayerController controller, RVehicleBatmobileBase car,
        ReadOnlySpan<Vector3> positions, ReadOnlySpan<bool> valid, ReadOnlySpan<float> scales, uint generation)
    {
        if (_stage != Stage.None || _battleVehicle != car.Ptr || _meshKey == null ||
            !_profiles.TryGetValue(SwitchKey, out var dash) || (_panel!() & 3) != 0 ||
            controller.PlayerCamera is R3rdPersonCamera { ViewTarget.Target: RPlayerTransitionCameraActor } ||
            generation == 0)
        {
            ResetBattleSwitch();
            return 0;
        }
        if (generation != _switchGeneration)
        {
            ResetBattleSwitch();
            _switchGeneration = generation;
        }
        int raw = _buttons!(out _, out _);
        if (raw < 0) { ResetBattleSwitch(); return 0; }
        uint near = SwitchProximity(0, car, dash.Left.Position, positions, valid, scales, raw, out uint touching);
        uint activated = near & _switchNear & (uint)(raw & ~_previousSwitchInput);
        UpdateSwitchTouch(ref _battleTouch, near, touching, raw);
        _previousSwitchInput = raw;
        _switchNear = near;
        _battleInput?.Invoke(1, near);
        if (activated != 0 && RequestBattle(controller, BattleView.Cockpit, "dash switch"))
            _switchHaptic?.Invoke(activated, .24f, .026f, 0f);
        return near;
    }

    private void ResetRoofSwitch()
    {
        _switchCue?.Invoke(1, 0, 0, 0, 0, 0);
        _roofNear = _roofTouch = 0;
        _previousRoofInput = -1;
        _roofGeneration = 0;
    }

    private uint UpdateRoofSwitch(RPlayerController controller, RVehicleBatmobileBase car,
        ReadOnlySpan<Vector3> positions, ReadOnlySpan<bool> valid, ReadOnlySpan<float> scales, uint generation)
    {
        if (_stage != Stage.None || _vehicle != car.Ptr || _meshKey == null ||
            !_profiles.TryGetValue(RoofSwitchKey, out var roofSwitch) || (_panel!() & 3) != 0 ||
            controller.PlayerCamera is R3rdPersonCamera { ViewTarget.Target: RPlayerTransitionCameraActor } ||
            generation == 0)
        {
            ResetRoofSwitch();
            return 0;
        }
        if (generation != _roofGeneration)
        {
            ResetRoofSwitch();
            _roofGeneration = generation;
        }
        int raw = _buttons!(out _, out _);
        if (raw < 0) { ResetRoofSwitch(); return 0; }
        uint near = SwitchProximity(1, car, roofSwitch.Left.Position, positions, valid, scales, raw, out uint touching);
        uint activated = near & _roofNear & (uint)(raw & ~_previousRoofInput);
        UpdateSwitchTouch(ref _roofTouch, near, touching, raw);
        _previousRoofInput = raw;
        _roofNear = near;
        if (activated != 0)
        {
            ToggleRoof(car);
            _switchHaptic?.Invoke(activated, .24f, .026f, 0f);
        }
        return near;
    }

    internal void PublishSwitchPreviewAnchors(RVehicleBatmobileBase car)
    {
        if (_switchPreviewAnchor == null || _panel == null || (_panel() & 2) == 0 ||
            _stage != Stage.None || ExitPending) return;
        var mesh = car.BatmobileViewMesh?.SkeletalMesh;
        if (mesh?.IsValid != true) mesh = car.Mesh?.SkeletalMesh;
        if (mesh?.IsValid != true) return;
        string? key = _meshIdentity == mesh.Ptr ? _meshKey : mesh.GetPathName();
        if (string.IsNullOrEmpty(key)) return;
        for (uint kind = 0; kind < 2; ++kind)
        {
            if (_profiles.TryGetValue(SwitchProfileKey(kind,key),out var profile))
            {
                var point = profile.Left.Position;
                _switchPreviewAnchor(kind,car.Ptr,point.X,point.Y,point.Z);
            }
            else _switchPreviewAnchor(kind,0,0,0,0);
        }
    }

    private uint SwitchProximity(uint kind, RVehicleBatmobileBase car, Vector3 point,
        ReadOnlySpan<Vector3> positions, ReadOnlySpan<bool> valid, ReadOnlySpan<float> scales, int raw,
        out uint touching)
    {
        uint near = 0;
        touching = 0;
        float glow = 0;
        var inverse = Quaternion.Conjugate(Basis(car));
        for (int hand = 0; hand < 2; hand++)
        {
            if (!valid[hand] || (raw & (16 << hand)) == 0 || _hands[hand].Slot >= 0) continue;
            float radius = .08f * scales[hand];
            if (!(radius > 0f)) continue;
            var local = Vector3.Transform(positions[hand] - car.Location, inverse);
            float distance = Vector3.Distance(local, point);
            if (distance <= radius) near |= 1u << hand;
            if (distance <= radius * 1.18f) touching |= 1u << hand;
            if (distance < radius * 1.65f)
                glow = MathF.Max(glow, Math.Clamp((1.65f - distance / radius) / .65f, .04f, 1f));
        }
        _switchCue?.Invoke(kind, glow > 0 ? car.Ptr : 0, point.X, point.Y, point.Z, glow);
        return near;
    }

    private void UpdateSwitchTouch(ref uint latch, uint near, uint touching, int raw)
    {
        // A slightly larger release radius prevents extra taps at the boundary.
        uint entered = near & ~latch & ~(uint)raw;
        latch = (latch & touching) | entered;
        if (entered != 0) _switchHaptic?.Invoke(entered, .13f, .018f, 0f);
    }

    private void ToggleRoof(RVehicleBatmobileBase car)
    {
        _roofVehicle = car.Ptr;
        _roofOpenWanted = !_roofOpenWanted;
        if (AKVRRoomscale.BatmobileCameraNative.HideRoof() ||
            ((AKVRRoomscale.BatmobileCameraNative.RoofOptions() & 1) != 0 && car.IsInBattleMode()))
        {
            return;
        }
        if (_roofOpenWanted)
        {
            car.PlayCockpitOpen();
        }
        else
        {
            car.PlayCockpitClose();
        }
        Debug.Log($"AKVR Batmobile roof toggled: wanted={_roofOpenWanted}, isOpen={car.IsCockpitOpen()}, " +
            $"bCockpitOpen={car.bCockpitOpen}, animSeq={car.CockpitAnimNode?.AnimSeqName}.");
    }

    private void StopWheel()
    {
        if (_wheelHands != 0)
        {
            _wheelInput?.Invoke(0, 0);
            _wheelVisual?.Invoke(0, 0);
        }
        _wheelHands = 0;
        _wheelAngle = 0;
    }

    internal void TrackGeneration(uint left, uint right)
    {
        uint generation = left != 0 ? left : right;
        if (generation == 0 || (right != 0 && generation != right) || generation == _trackingGeneration) return;
        _trackingGeneration = generation;
        ResetBattleSwitch();
        ResetRoofSwitch();
        ResetHands();
        if (!ExitPending) return;
        _input?.Invoke(4);
        _ejectUntil = 0;
    }

    internal void Update(RPlayerController controller, RVehicleBatmobileBase car, ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<Quaternion> rotations, ReadOnlySpan<bool> valid, ReadOnlySpan<float> scales,
        Span<Vector3> targets, Span<Quaternion> angles, Span<bool> latched, Span<bool> nativePose)
    {
        FreeGestureHands = 0;
        if (_input == null) return;
        var mesh = car.BatmobileViewMesh?.SkeletalMesh;
        if (mesh?.IsValid != true) mesh = car.Mesh?.SkeletalMesh;
        if (mesh?.IsValid != true) { Reset(); return; }
        if (_vehicle != car.Ptr || _meshIdentity != mesh.Ptr)
        {
            _vehicle = car.Ptr;
            _meshIdentity = mesh.Ptr;
            _meshKey = mesh.GetPathName();
            _stage = Stage.None;
            _ejectUntil = 0;
            ResetHands();
        }
        int request = _wizard!(_stage == Stage.None ? 1 : (int)_stage + 1);
        if (request == 2) { _stage = Stage.None; ResetHands(); }
        if (request == 1 || (request == 3 && _wheelInput != null))
        {
            _calibrateWheel = request == 3;
            _stage = Stage.Right;
            _draft = default;
            _ejectUntil = 0;
            ResetHands();
        }
        if (request == 4 && _battleInput != null && _battleVehicle == car.Ptr)
        {
            _stage = Stage.Switch;
            _draft = default;
            ResetHands();
        }
        if (request == 5)
        {
            _stage = Stage.Roof;
            _draft = default;
            ResetHands();
        }
        bool calibrated = _profiles.TryGetValue(_meshKey!, out Pair pair);
        Pair wheel = default;
        bool wheelCalibrated = !CockpitBattle && _wheelInput != null && _profiles.TryGetValue(WheelKey, out wheel);
        bool switchCalibration = _stage is Stage.Switch or Stage.ConfirmSwitch or Stage.Roof or Stage.ConfirmRoof;
        bool ownsGrips = calibrated || wheelCalibrated;
        bool menu = (_panel!() & 3) != 0;
        int input = _buttons!(out float leftHeight, out float rightHeight);
        _input(_stage == Stage.None ? (ownsGrips ? 1 : 0) : 3);
        if (menu || input < 0)
        {
            _input(_stage == Stage.None ? (ownsGrips ? 4 : 0) : 3);
            ResetBattleSwitch();
            ResetRoofSwitch();
            _ejectUntil = 0;
            ResetHands();
            return;
        }

        Quaternion basis = Basis(car);
        Quaternion inverse = Quaternion.Conjugate(basis);
        Vector3 origin = car.Location;
        uint tracked = 0;
        for (int hand = 0; hand < 2; hand++)
        {
            if (!valid[hand] || (input & (16 << hand)) == 0) continue;
            tracked |= 1u << hand;
            _live[hand] = new Grip(Vector3.Transform(positions[hand] - origin, inverse),
                Quaternion.Normalize(inverse * rotations[hand]));
        }
        int pressed = _previous < 0 ? 0 : input & ~_previous;
        pressed &= (int)(tracked & ((uint)Math.Max(0, _previous) >> 4)) | ~3;
        _previous = input;
        if (!_armed)
        {
            _armed = (input & 15) == 0;
            if (_stage == Stage.None) UpdateFreeGestureHands(tracked, Environment.TickCount64);
            return;
        }
        if (switchCalibration)
        {
            CalibrateSwitch(pressed);
            return;
        }
        uint battleNear = UpdateBattleSwitch(controller, car, positions, valid, scales, _trackingGeneration);
        uint roofNear = UpdateRoofSwitch(controller, car, positions, valid, scales, _trackingGeneration);
        if ((battleNear | roofNear) != 0 && _battleInput != null)
            _battleInput(1, battleNear | roofNear);
        pressed &= ~(int)(battleNear | roofNear);
        if (_stage == Stage.None) UpdateFreeGestureHands(tracked, Environment.TickCount64);
        if (_battleRequest != 0) return;
        if (_stage == Stage.None && !ownsGrips) return;
        if (tracked != 3)
        {
            _input(_stage == Stage.None ? 4 : 3);
            _ejectUntil = 0;
            ResetHands();
            if (_stage == Stage.None) UpdateFreeGestureHands(tracked, Environment.TickCount64);
            return;
        }
        if (_stage != Stage.None)
        {
            Calibrate(pressed);
            return;
        }

        long now = Environment.TickCount64;
        if (now < _ejectUntil) return;
        bool syncedWheel = _meshKey == Mk2Mesh && _wheelVisual != null;
        bool syncedHandles = _meshKey == Mk2Mesh && _handleVisual != null;
        Span<bool> heldHandles = stackalloc bool[WheelSlot];
        heldHandles.Clear();
        bool released = false;
        for (int hand = 0; hand < 2; hand++)
        {
            int slot = _hands[hand].Slot;
            if (slot < 0 || (input & (1 << hand)) != 0) continue;
            _gestureResumeAt[hand] = now + HandBlendMs;
            if (slot >= WheelSlot)
            {
                if (syncedWheel) BeginRelease(ref _hands[hand], now);
                else _hands[hand] = new Hand { Slot = -1 };
                continue;
            }
            BeginRelease(ref _hands[hand], now);
            released = true;
        }
        if (released)
        {
            _singleAt = 0;
            if (_dual)
            {
                _blocked = true;
                for (int hand = 0; hand < 2; hand++)
                    if (_hands[hand].Slot is >= 0 and < WheelSlot) BeginRelease(ref _hands[hand], now);
            }
        }
        if ((input & 3) == 0 && _blocked) _blocked = _dual = false;
        for (int hand = 0; hand < 2; hand++)
        {
            ref var state = ref _hands[hand];
            float height = hand == 0 ? leftHeight : rightHeight;
            Grip freeTarget = state.ReleasedAt == 0 ? _live[hand] :
                BlendGrip(state.LastTarget, _live[hand], now - state.ReleasedAt);
            if (state.ReleasedAt != 0 && now - state.ReleasedAt >= HandBlendMs)
                state.ReleasedAt = 0;
            if (!_blocked && state.Slot < 0 && (pressed & (1 << hand)) != 0)
            {
                float reach = .12f * scales[hand];
                float nearest = reach * reach;
                int closest = -1;
                for (int slot = 0; slot < 4; slot++)
                {
                    if (slot < WheelSlot ? !calibrated : !wheelCalibrated) continue;
                    if (_hands[1 - hand].Slot == slot) continue;
                    var anchor = slot < WheelSlot ? HandleGrip(pair, slot) :
                        syncedWheel ? WheelGrip(wheel, slot, _wheelAngle) : wheel.At(slot - WheelSlot);
                    float distance = Vector3.DistanceSquared(_live[hand].Position, anchor.Position);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    closest = slot;
                }
                if (closest >= 0)
                    state = new Hand { Slot = closest, AttachFrom = freeTarget, StartHeight = height, GrabbedAt = now };
            }
            if (state.Slot >= WheelSlot)
            {
                nativePose[hand] = true;
                continue;
            }
            Grip target = freeTarget;
            if (state.Slot >= 0)
            {
                // The pull uses physical controller height, independent of the hand blend.
                float pull = height - state.StartHeight;
                state.Pulled |= pull >= PullThreshold;
                if (syncedHandles)
                {
                    heldHandles[state.Slot] = true;
                    _handleLift[state.Slot] = float.IsFinite(pull)
                        ? HandleTravel * Math.Clamp(pull / PullThreshold, 0f, 1f) : 0f;
                }
                target = state.LastTarget = BlendGrip(state.AttachFrom, HandleGrip(pair, state.Slot), now - state.GrabbedAt);
            }
            else if (state.ReleasedAt == 0) continue;
            targets[hand] = origin + Vector3.Transform(target.Position, basis);
            angles[hand] = Quaternion.Normalize(basis * target.Rotation);
            latched[hand] = true;
        }
        if (syncedHandles)
        {
            float returnStep = HandleTravel * Math.Clamp((now - _lastHandleUpdate) / (float)HandBlendMs, 0f, 1f);
            for (int slot = 0; slot < WheelSlot; slot++)
                if (!heldHandles[slot]) _handleLift[slot] = Math.Max(0, _handleLift[slot] - returnStep);
            _lastHandleUpdate = now;
            _handleVisual!(_handleLift[0], _handleLift[1]);
        }
        UpdateWheel(wheel, scales, nativePose, syncedWheel);
        if (syncedWheel)
        {
            for (int hand = 0; hand < 2; hand++)
            {
                if (!nativePose[hand]) continue;
                ref var state = ref _hands[hand];
                // Keep the existing arm IK and move its grip target with the rendered wheel.
                Grip anchor = WheelGrip(wheel, state.Slot, _wheelAngle);
                Grip target = state.LastTarget = BlendGrip(state.AttachFrom, anchor, now - state.GrabbedAt);
                targets[hand] = origin + Vector3.Transform(target.Position, basis);
                angles[hand] = Quaternion.Normalize(basis * target.Rotation);
                latched[hand] = true;
                nativePose[hand] = false;
            }
        }
        UpdateFreeGestureHands(tracked, now);
        if (_blocked) return;
        bool both = _hands[0].Slot is >= 0 and < WheelSlot && _hands[1].Slot is >= 0 and < WheelSlot;
        _dual |= both;
        bool pulled = _hands[0].Pulled || _hands[1].Pulled;
        if (!pulled || both) _singleAt = 0;
        if (both && _hands[0].Pulled && _hands[1].Pulled)
        {
            if (CockpitBattle)
            {
                RequestBattle(controller, BattleView.Cockpit, "exit handles");
                _ejectAfterBattle = _battleRequest != 0;
            }
            else
            {
                _input(2);
                _ejectUntil = now + 240;
                Debug.Log("Batmobile handles: eject requested.");
            }
            ResetHands();
            _blocked = true;
            latched.Clear();
            nativePose.Clear();
        }
        else if (!_dual && pulled)
        {
            if (_singleAt == 0) _singleAt = now;
            if (now - _singleAt >= 150)
            {
                ResetHands();
                _blocked = true;
                latched.Clear();
                nativePose.Clear();
                _ejectUntil = now + 240;
                car.TryToGetOutOfBatmobile();
                Debug.Log("Batmobile handles: normal exit requested.");
            }
        }
    }

    private Grip HandleGrip(Pair pair, int slot)
    {
        var anchor = pair.At(slot);
        return anchor with { Position = anchor.Position + Vector3.UnitZ * _handleLift[slot] };
    }

    private string WheelKey => "wheel:" + _meshKey;
    private static string SwitchProfileKey(uint kind, string? mesh) => (kind == 0 ? "battle:" : "roof:") + mesh;
    private string SwitchKey => SwitchProfileKey(0,_meshKey);
    private string RoofSwitchKey => SwitchProfileKey(1,_meshKey);

    private void CalibrateSwitch(int pressed)
    {
        bool roof = _stage is Stage.Roof or Stage.ConfirmRoof;
        if (_stage is Stage.ConfirmSwitch or Stage.ConfirmRoof && (pressed & 8) != 0)
        {
            _stage = roof ? Stage.Roof : Stage.Switch;
            return;
        }
        if ((pressed & 3) == 0) return;
        if (_stage is Stage.Switch or Stage.Roof)
        {
            Grip point = _live[(pressed & 1) != 0 ? 0 : 1];
            _draft = new Pair(point, point);
            _stage = roof ? Stage.ConfirmRoof : Stage.ConfirmSwitch;
        }
        else if (Save(roof ? RoofSwitchKey : SwitchKey, _draft))
        {
            _stage = Stage.None;
            ResetHands();
            Feedback(roof ? "Batmobile roof switch saved" : "Batmobile Battle Mode switch saved");
        }
    }

    private static Grip WheelGrip(Pair wheel, int slot, float angle)
    {
        Grip grip = wheel.At(slot - WheelSlot);
        var center = (wheel.Left.Position + wheel.Right.Position) * .5f;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -angle);
        return new Grip(center + Vector3.Transform(grip.Position - center, turn),
            Quaternion.Normalize(turn * grip.Rotation));
    }

    private void UpdateWheel(Pair wheel, ReadOnlySpan<float> scales, ReadOnlySpan<bool> holding, bool syncedWheel)
    {
        int hands = (holding[0] ? 1 : 0) | (holding[1] ? 2 : 0);
        if (hands == 0) { StopWheel(); return; }
        var center = (wheel.Left.Position + wheel.Right.Position) * .5f;
        var lateral = wheel.Right.Position - wheel.Left.Position;
        lateral.X = 0;
        if (lateral.LengthSquared() < 1e-6f) { StopWheel(); return; }
        lateral = Vector3.Normalize(lateral);
        var up = Vector3.Cross(Vector3.UnitX, lateral);
        Span<float> angle = stackalloc float[2];
        angle.Clear();
        for (int hand = 0; hand < 2; hand++)
        {
            if (!holding[hand]) continue;
            // With both grips attached, the line between the hands tracks rim
            // rotation even when both controllers shift relative to the seat.
            bool paired = syncedWheel && hands == 3;
            var radial = _live[hand].Position - (paired ? _live[1 - hand].Position : center);
            float x = Vector3.Dot(radial, lateral), y = Vector3.Dot(radial, up);
            float minimum = (paired ? .10f : .05f) * scales[hand];
            if (x * x + y * y < minimum * minimum)
            {
                // Keep the last command while a hand crosses the wheel center.
                if (syncedWheel) { _wheelSampleLost = true; _wheelHands = hands; }
                PublishWheel(hands, syncedWheel);
                return;
            }
            angle[hand] = -MathF.Atan2(y, x);
        }
        if (hands != _wheelHands || _wheelSampleLost)
        {
            _wheelReference[0] = angle[0];
            _wheelReference[1] = angle[1];
            _wheelSampleLost = false;
            _wheelBase = _wheelAngle;
            _wheelHands = hands;
        }
        float total = 0;
        for (int hand = 0; hand < 2; hand++)
            if (holding[hand]) total += MathF.IEEERemainder(angle[hand] - _wheelReference[hand], 2 * MathF.PI);
        float delta = total / (hands == 3 ? 2 : 1);
        if (syncedWheel)
        {
            // Rebase at the stop so reversing immediately moves the rim again.
            _wheelAngle = Math.Clamp(_wheelAngle + delta, -Mk2WheelLock, Mk2WheelLock);
            angle.CopyTo(_wheelReference);
        }
        else _wheelAngle = Math.Clamp(_wheelBase + delta, -MathF.PI / 2, MathF.PI / 2);
        PublishWheel(hands, syncedWheel);
    }

    private void PublishWheel(int hands, bool syncedWheel)
    {
        _wheelInput?.Invoke(syncedWheel ? Mk2Steering(_wheelAngle) : Steering(_wheelAngle), (uint)hands);
        if (syncedWheel)
            _wheelVisual?.Invoke(-_wheelAngle, 1);
    }

    private static float Mk2Steering(float radians)
    {
        float fraction = Math.Clamp(MathF.Abs(radians) / Mk2WheelLock, 0f, 1f);
        if (fraction == 0f) return 0f;
        // Invert the game's axial dead zone. Stick input bypasses this path.
        return MathF.CopySign(StockSteeringDeadzone + (1f - StockSteeringDeadzone) * fraction, radians);
    }

    private static float Steering(float radians)
    {
        const float deadzone = 4 * MathF.PI / 180;
        const float fullLock = 60 * MathF.PI / 180;
        float magnitude = Math.Clamp((MathF.Abs(radians) - deadzone) / (fullLock - deadzone), 0, 1);
        return MathF.CopySign(magnitude, radians);
    }

    private static void BeginRelease(ref Hand hand, long now)
    {
        hand.Slot = -1;
        hand.Pulled = false;
        hand.ReleasedAt = now;
    }

    private static Grip BlendGrip(Grip from, Grip to, long elapsed)
    {
        float t = Math.Clamp(elapsed / (float)HandBlendMs, 0f, 1f);
        float eased = t * t * (3f - 2f * t);
        return new Grip(Vector3.Lerp(from.Position, to.Position, eased),
            Quaternion.Slerp(from.Rotation, to.Rotation, eased));
    }

    private void Calibrate(int pressed)
    {
        switch (_stage)
        {
            case Stage.Right when (pressed & 2) != 0:
                _draft.Right = _live[1];
                _stage = Stage.ConfirmRight;
                break;
            case Stage.Left when (pressed & 1) != 0:
                if (_calibrateWheel ? _draft.Right.Position.Y - _live[0].Position.Y < 10f :
                    Vector3.DistanceSquared(_draft.Right.Position, _live[0].Position) < 100)
                {
                    Feedback(_calibrateWheel ? "Move to the left side of the centered wheel" : "Move to the other handle");
                    break;
                }
                _draft.Left = _live[0];
                _stage = Stage.ConfirmLeft;
                break;
            case Stage.ConfirmRight when (pressed & 8) != 0: _stage = Stage.Right; break;
            case Stage.ConfirmLeft when (pressed & 8) != 0: _stage = Stage.Left; break;
            case Stage.ConfirmRight when (pressed & 2) != 0: _stage = Stage.Left; break;
            case Stage.ConfirmLeft when (pressed & 1) != 0:
                if (Save(_calibrateWheel ? WheelKey : _meshKey!, _draft))
                {
                    _stage = Stage.None;
                    ResetHands();
                    Feedback(_calibrateWheel ? "Batmobile steering wheel saved" : "Batmobile handles saved");
                }
                break;
        }
    }

    private void Feedback(string message)
    {
        _status = message;
        _statusUntil = Environment.TickCount64 + 2500;
        Debug.Log(message);
    }

    internal static Quaternion Basis(RVehicleBatmobileBase car)
    {
        var r = car.Rotation;
        const float radians = MathF.PI / 180;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, r.Yaw * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -r.Pitch * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -r.Roll * radians);
    }

    private void Load()
    {
        if (_loadAttempted) return;
        _loadAttempted = true;
        try
        {
            if (!File.Exists(ProfilePath)) return;
            foreach (var line in File.ReadLines(ProfilePath))
            {
                var f = line.Split('|');
                if (f.Length == 3 && Parse(f[1], out var left) && Parse(f[2], out var right) &&
                    (!f[0].StartsWith("wheel:", StringComparison.Ordinal) || right.Position.Y - left.Position.Y >= 10f))
                    _profiles[f[0]] = new Pair(left, right);
            }
        }
        catch (IOException error) { Debug.Log("Batmobile handles: " + error.Message); }
        catch (UnauthorizedAccessException error) { Debug.Log("Batmobile handles: " + error.Message); }
    }

    private bool Save(string key, Pair value)
    {
        var next = new Dictionary<string, Pair>(_profiles, StringComparer.Ordinal) { [key] = value };
        var lines = new List<string>();
        foreach (var item in next)
            lines.Add($"{item.Key}|{Format(item.Value.Left)}|{Format(item.Value.Right)}");
        try
        {
            string temp = ProfilePath + ".tmp";
            File.WriteAllLines(temp, lines);
            File.Move(temp, ProfilePath, true);
            _profiles[key] = value;
            return true;
        }
        catch (IOException error) { Feedback("Could not save handles: " + error.Message); }
        catch (UnauthorizedAccessException error) { Feedback("Could not save handles: " + error.Message); }
        return false;
    }

    private static string Format(Grip g) => FormattableString.Invariant(
        $"{g.Position.X:R},{g.Position.Y:R},{g.Position.Z:R},{g.Rotation.X:R},{g.Rotation.Y:R},{g.Rotation.Z:R},{g.Rotation.W:R}");

    private static bool Parse(string source, out Grip grip)
    {
        grip = default;
        var fields = source.Split(',');
        if (fields.Length != 7) return false;
        Span<float> f = stackalloc float[7];
        for (int i = 0; i < f.Length; i++)
            if (!float.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out f[i]) ||
                !float.IsFinite(f[i])) return false;
        var q = new Quaternion(f[3], f[4], f[5], f[6]);
        if (q.LengthSquared() < .9f || q.LengthSquared() > 1.1f) return false;
        grip = new Grip(new Vector3(f[0], f[1], f[2]), Quaternion.Normalize(q));
        return true;
    }

    internal void Draw(Canvas canvas, RVehicleBatmobileBase car, Vector3 eye, Rotator look)
    {
        if (car.Ptr != _vehicle) return;
        string? prompt = _stage switch {
            Stage.Right => _calibrateWheel ? "Center wheel. Right hand at 3 o'clock. Squeeze right grip." :
                "Right hand on right handle. Squeeze right grip.",
            Stage.ConfirmRight => "Squeeze right grip again to confirm. B to retry.",
            Stage.Left => _calibrateWheel ? "Left hand at 9 o'clock. Squeeze left grip." :
                "Left hand on left handle. Squeeze left grip.",
            Stage.ConfirmLeft => "Squeeze left grip again to save. B to retry.",
            Stage.Switch => "Reach the Battle Mode switch. Squeeze either grip.",
            Stage.ConfirmSwitch => "Squeeze again to save the switch. B to retry.",
            Stage.Roof => "Reach the Batmobile roof switch. Squeeze either grip.",
            Stage.ConfirmRoof => "Squeeze again to save the roof switch. B to retry.",
            _ => null
        };
        if (Environment.TickCount64 < _statusUntil) prompt = _status;
        var color = canvas.DrawColor;
        float x = canvas.CurX, y = canvas.CurY, height = canvas.CurYL;
        var cyan = new GameObject.FColor { R = 65, G = 235, B = 255, A = 255 };
        try
        {
            if (prompt != null)
            {
                canvas.SetPos(canvas.ClipX * .28f, canvas.ClipY * .25f);
                canvas.DrawColor = cyan;
                using var label = new FString(prompt);
                canvas.DrawText(label, false, 1, 1, out _);
            }
            var marker = ExportMarkerDisplay();
            if (_stage is Stage.ConfirmRight or Stage.Left or Stage.ConfirmLeft)
                Cross(_draft.Right.Position);
            if (_stage == Stage.ConfirmLeft) Cross(_draft.Left.Position);
            if (_stage is Stage.ConfirmSwitch or Stage.ConfirmRoof) Cross(_draft.Left.Position);
            if (_stage == Stage.None && marker && _profiles.TryGetValue(SwitchKey, out var dash)) Cross(dash.Left.Position);
            if (_stage == Stage.None && marker && _profiles.TryGetValue(RoofSwitchKey, out var roofMarker)) Cross(roofMarker.Left.Position);
            if (_stage == Stage.None && marker && _meshKey != null && _profiles.TryGetValue(_meshKey, out var saved))
            {
                Cross(saved.Left.Position);
                Cross(saved.Right.Position);
            }
            if (_stage == Stage.None && marker && _profiles.TryGetValue(WheelKey, out var wheel))
            {
                Cross(wheel.Left.Position);
                Cross(wheel.Right.Position);
            }
        }
        finally { canvas.DrawColor = color; canvas.CurX = x; canvas.CurY = y; canvas.CurYL = height; }

        void Cross(Vector3 local)
        {
            var world = car.Location + Vector3.Transform(local, Basis(car));
            float yaw = look.Yaw * MathF.PI / 180f, pitch = look.Pitch * MathF.PI / 180f;
            var forward = new Vector3(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
            if (Vector3.Dot(world - eye, forward) < 2) return;
            var p = canvas.Project(world);
            if (!(p.X >= 5 && p.X < canvas.ClipX - 5 && p.Y >= 5 && p.Y < canvas.ClipY - 5)) return;
            canvas.Draw2DLine(p.X - 7, p.Y, p.X + 7, p.Y, cyan);
            canvas.Draw2DLine(p.X, p.Y - 7, p.X, p.Y + 7, cyan);
        }
    }

    private ReadMarkerSetting? _showMarkers;
    private bool ExportMarkerDisplay() => _showMarkers?.Invoke() == 1;
}

[ScriptComponent(AutoAttach = true)]
public sealed class BatmobileHandleHud : ScriptComponent<RHUDBase>
{
    [ComponentRedirect(nameof(RHUDBase.PostRender))]
    private void PostRender()
    {
        Owner.PostRender();
        if (Owner.Canvas is { IsValid: true } screen &&
            Owner.PlayerOwner?.Pawn is RVehicleBatmobileBase { IsValid: true } vehicle)
            BatmobileBattleMonitor.Active?.Draw(screen, vehicle);
        if (BatmobileHandles.Active is { } handles && Owner.Canvas is { IsValid: true } canvas &&
            Owner.PlayerOwner is RPlayerController { IsValid: true, bCinematicMode: false } pc &&
            pc.Pawn is RVehicleBatmobileBase { IsValid: true } car &&
            pc.PlayerCamera is R3rdPersonCamera { IsValid: true } camera)
        {
            var pov = camera.CameraCache.POV;
            handles.Draw(canvas, car, pov.Location, pov.Rotation);
        }
    }
}
