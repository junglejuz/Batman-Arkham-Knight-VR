using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[ScriptComponent(AutoAttach = true)]
public sealed class BatmobileCamera : ScriptComponent<R3rdPersonCamera>
{
    private const float SettleTime = .24f;
    // The working Mk II cockpit measured X=90.5 and Z=69.5 in chassis space.
    // Center the lateral axis so the boarding side cannot offset the seat.
    private static readonly Vector3 Mk2Seat = new(90.5f, 0, 69.5f);
    private RVehicleBatmobileBase? _car;
    private RPawnPlayerBm? _driver;
    private Vector3 _seat;
    private Vector3 _entryEye;
    private nint _entryCar, _entryDriver;
    private float _entryYaw, _settled;
    private Vector3? _lastHeadOffset;
    private nint _checkedMove, _checkedCar;
    private bool _checkedDeparture;
    private bool _departing, _manualView;
    private nint _manualCar;
    private bool _restoreHistory;
    private bool _driverHidden, _driverTemporary, _driverVisible, _hidePawn, _hidePlayer, _crazyCamera;
    private int _hidePitch, _hideYaw;
    private readonly List<MeshState> _meshes = new();
    private bool _roofHidden;
    private readonly List<(SkeletalMeshComponent Mesh, FName Bone)> _hiddenRoofBones = new();

    [ComponentRedirect(nameof(R3rdPersonCamera.UpdateCamera))]
    private void UpdateCamera(float dt)
    {
        Owner.UpdateCamera(dt);
        if (_restoreHistory)
        {
            Owner.LastFrameCameraCache = Owner.CameraCache;
            _restoreHistory = false;
        }

        if (Owner.PCOwner is not RPlayerController { IsValid: true } controller ||
            controller.PlayerCamera?.Ptr != Owner.Ptr || controller.bCinematicMode ||
            Owner.ViewTarget.Target is RCinematicCameraActor || !BatmobileCameraNative.Enabled(Owner.Ptr))
        {
            ClearView();
            return;
        }

        var car = BatmobileCameraState.Vehicle(controller, Owner);
        var batman = BatmobileCameraState.Batman(controller, car);
        if (car?.IsValid != true || batman?.IsValid != true || batman.Health <= 0)
        {
            ClearView();
            return;
        }

        bool seated = BatmobileCameraState.IsSeated(controller, car, batman);
        bool transition = Owner.ViewTarget.Target is RPlayerTransitionCameraActor;
        bool sameTransition = _entryCar == car.Ptr && _entryDriver == batman.Ptr;
        if (!sameTransition) _lastHeadOffset = null;
        var move = batman.CurrentSpecialMove?.Config;
        var moveId = move?.Ptr ?? 0;
        if (_checkedMove != moveId || _checkedCar != car.Ptr)
        {
            _checkedMove = moveId;
            _checkedCar = car.Ptr;
            _checkedDeparture = BatmobileCameraState.IsDeparture(move, car);
        }
        bool departure = _checkedDeparture || (sameTransition && transition && _departing);
        if (!seated || car.Ptr != _manualCar) _manualView = false;
        _manualCar = seated ? car.Ptr : 0;

        // Possession transfers while the boarding animation is still running.
        bool cockpitBattle = BatmobileHandles.Active?.UsesCockpitBattle(car.Ptr, batman.Ptr) == true;
        bool waitingForSeat = !seated || (transition && !cockpitBattle);
        if (departure || (waitingForSeat && (BatmobileCameraState.IsBatmobileAnimation(batman, car, false) ||
            (transition && sameTransition))))
        {
            RestoreCockpit();
            _departing = departure;
            if (BatmobileCameraState.TryApplyEye(Owner, batman, departure, ref _lastHeadOffset))
            {
                var eye = Owner.LastFrameCameraCache.POV;
                _entryEye = Inverse(car.Rotation, eye.Location - car.Location);
                _entryYaw = Wrap(eye.Rotation.Yaw - car.Rotation.Yaw);
                _entryCar = car.Ptr;
                _entryDriver = batman.Ptr;
                _restoreHistory = true;
            }
            return;
        }

        if (waitingForSeat || car.bRemoteDrive || (!cockpitBattle && (_manualView || car.ArmouredMode ||
            car.bBattleModeControlled || car.IsInBattleMode() || controller.bAimingBatmobile || controller.bShowingBatmobileAim)))
        {
            ClearView();
            return;
        }

        if (_car?.Ptr != car.Ptr || _driver?.Ptr != batman.Ptr)
        {
            RestoreCockpit();
            if (!BeginCockpit(car, batman, sameTransition && !_departing)) return;
        }
        DrawCockpit(car, batman, dt, cockpitBattle);
    }

    [ComponentRedirect(nameof(R3rdPersonCamera.ToggleDrivingCam))]
    private void ToggleDrivingCamera()
    {
        if (BatmobileHandles.Active?.CockpitBattle == true) return;
        if (_car?.IsValid == true)
        {
            _manualView = true;
            ClearView();
            return;
        }
        Owner.ToggleDrivingCam();
        if (Owner.DrivingCameraSetup == R3rdPersonCamera.EBatmobileDriveCamera.EBDC_Camera1)
            _manualView = false;
    }

    private bool BeginCockpit(RVehicleBatmobileBase car, RPawnPlayerBm driver, bool fromEntry)
    {
        bool mk2 = HasMk2Seat(car);
        if (mk2)
        {
            _seat = Mk2Seat;
        }
        else
        {
            // Capture the driver-relative eye only after the boarding camera has released.
            var restEye = driver.Location + Rotate(driver.Rotation, new Vector3(13.56f, 0, 53.55f));
            _seat = Inverse(car.Rotation, restEye - car.Location);
        }
        if (!float.IsFinite(_seat.LengthSquared()) || _seat.LengthSquared() > 400f * 400f) return false;
        _settled = fromEntry ? 0 : SettleTime;
        _car = car;
        _driver = driver;
        _driverHidden = driver.bHidden;
        _driverTemporary = driver.bIsTemporarilyHidden;
        _driverVisible = car.bDriverIsVisible;
        _hidePitch = car.HideDriverPitch;
        _hideYaw = car.HideDriverYaw;
        _hidePawn = Owner.PawnHiddenByCamera;
        _hidePlayer = Owner.bHidePlayer;
        _crazyCamera = Owner.DoAdamsCrazyCam;
        car.HideDriverPitch = car.HideDriverYaw = int.MaxValue;
        car.SetBatmobileViewMeshVisible(true);
        MakeVisible(car.Mesh);
        MakeVisible(car.BatmobileViewMesh);
        MakeVisible(driver.Mesh);
        var extra = driver.ExtraMeshes;
        if (extra.Count is >= 0 and <= 64)
            for (int i = 0; i < extra.Count; i++) MakeVisible(extra[i]);
        Debug.Log($"AKVR Batmobile: first-person cockpit active. Seat local={_seat}, Mk II={mk2}, boarding={fromEntry}.");
        _roofHidden = false;
        UpdateRoofVisibility(car, BatmobileCameraNative.HideRoof());
        return true;
    }

    private void DrawCockpit(RVehicleBatmobileBase car, RPawnPlayerBm driver, float dt, bool cockpitBattle)
    {
        Owner.DoAdamsCrazyCam = Owner.PawnHiddenByCamera = Owner.bHidePlayer = false;
        car.bDriverIsVisible = true;
        if (driver.bHidden) driver.SetHidden(false);
        driver.bIsTemporarilyHidden = false;
        if (driver.Mesh is { IsValid: true, HiddenGame: true } mesh) mesh.SetHidden(false);
        if (cockpitBattle)
        {
            car.SetBatmobileViewMeshVisible(true);
            car.HideDriverPitch = car.HideDriverYaw = int.MaxValue;
            foreach (var state in _meshes) ShowMesh(state.Mesh);
        }

        var rot = car.Rotation;
        float step = Math.Clamp(float.IsFinite(dt) ? dt : 0, 0, .05f);
        float t = Math.Clamp(_settled / SettleTime, 0, 1);
        float blend = t * t * (3 - 2 * t);
        // The headset supplies cockpit look. The driving stick still goes to the game.
        var baseRotation = new Rotator(0, rot.Yaw + _entryYaw * (1 - blend), rot.Roll * blend);
        var current = Owner.CameraCache;
        var history = Owner.LastFrameCameraCache;
        var pose = current.POV;
        pose.Location = car.Location + Rotate(rot, Vector3.Lerp(_entryEye, _seat, blend));
        pose.Rotation = baseRotation;
        var next = current;
        next.POV = pose;
        Owner.CameraCache = next;
        var previous = history;
        previous.POV = pose;
        Owner.LastFrameCameraCache = previous;
        if (!BatmobileCameraNative.Draw(Owner.Ptr, driver.Ptr, car.Ptr, car.Location, rot, blend))
        {
            Owner.CameraCache = current;
            Owner.LastFrameCameraCache = history;
        }
        else if (cockpitBattle)
        {
            // Keep secondary camera pose fields synced to the cockpit eye so Battle Mode
            // weapons (Vulcan/60mm) trace from the cockpit instead of the background 3rd-person camera.
            var finalPov = Owner.CameraCache.POV;
            Owner.ViewTarget.POV = finalPov;
            Owner.CurrentCameraPosition = finalPov.Location;
            Owner.ActualCameraPosition = finalPov.Location;
            Owner.Location = finalPov.Location;
            Owner.Rotation = finalPov.Rotation;
        }
        _settled = Math.Min(SettleTime, _settled + step);
        UpdateRoofVisibility(car, BatmobileCameraNative.HideRoof());
    }

    private void ClearView()
    {
        RestoreCockpit();
        _entryCar = _entryDriver = 0;
        _lastHeadOffset = null;
        _departing = false;
    }

    public override void OnDetach()
    {
        RestoreCockpit(restoreCamera: false);
    }

    private void RestoreCockpit(bool restoreCamera = true)
    {
        if (_car == null) return;
        if (restoreCamera)
        {
            Owner.PawnHiddenByCamera = _hidePawn;
            Owner.bHidePlayer = _hidePlayer;
            Owner.DoAdamsCrazyCam = _crazyCamera;
            _restoreHistory = true;
        }
        if (_car.IsValid)
        {
            _car.HideDriverPitch = _hidePitch;
            _car.HideDriverYaw = _hideYaw;
            _car.bDriverIsVisible = _driverVisible;
            if (restoreCamera)
                _car.SetBatmobileViewMeshVisible(Owner.DrivingCameraSetup ==
                    R3rdPersonCamera.EBatmobileDriveCamera.EBDC_BonnetCamera);
        }
        if (_driver?.IsValid == true)
        {
            if (_driver.bHidden != _driverHidden) _driver.SetHidden(_driverHidden);
            _driver.bIsTemporarilyHidden = _driverTemporary;
        }
        RestoreRoofBones();
        foreach (var mesh in _meshes) mesh.Restore();
        _meshes.Clear();
        _car = null;
        _driver = null;
    }

    private static bool IsRoofBone(string name)
    {
        string lower = name.ToLowerInvariant();
        if (lower.Contains("seat") || lower.Contains("dash") || lower.Contains("wheel") ||
            lower.Contains("steer") || lower.Contains("console") || lower.Contains("screen") ||
            lower.Contains("panel") || lower.Contains("monitor") || lower.Contains("handle") ||
            lower.Contains("root") || lower.Contains("chassis"))
            return false;
        return lower.Contains("canopy") || lower.Contains("roof") || lower.Contains("hatch") ||
            lower.Contains("windshield") || lower.Contains("windscreen") || lower.Contains("cockpit_door") ||
            lower.Contains("cockpit_lid") || lower.Contains("cockpit_top") || lower.Contains("cockpit_glass") ||
            lower.Contains("cockpit_cover") || lower.Contains("cockpit");
    }

    private void UpdateRoofVisibility(RVehicleBatmobileBase car, bool hide)
    {
        if (hide == _roofHidden) return;
        if (!hide)
        {
            RestoreRoofBones();
            return;
        }
        RestoreRoofBones();
        foreach (var comp in new[] { car.Mesh, car.BatmobileViewMesh })
        {
            if (comp?.IsValid != true) continue;
            for (int i = 0; i < 256; i++)
            {
                var bone = comp.GetBoneName(i);
                string s = bone.ToString();
                if (string.IsNullOrEmpty(s) || s == "None") break;
                if (!IsRoofBone(s)) continue;
                comp.HideBoneByName(bone, SkeletalMeshComponent.EPhysBodyOp.PBO_None);
                _hiddenRoofBones.Add((comp, bone));
            }
        }
        _roofHidden = true;
    }

    private void RestoreRoofBones()
    {
        foreach (var (comp, bone) in _hiddenRoofBones)
            if (comp.IsValid) comp.UnHideBoneByName(bone);
        _hiddenRoofBones.Clear();
        _roofHidden = false;
    }

    private void MakeVisible(SkeletalMeshComponent? mesh)
    {
        if (mesh?.IsValid != true) return;
        foreach (var state in _meshes)
            if (state.Mesh.Ptr == mesh.Ptr) return;
        _meshes.Add(new(mesh, mesh.HiddenGame, mesh.bOwnerNoSee, mesh.bIgnoreOwnerHidden,
            mesh.bIgnoreHiddenActorsMembership, mesh.bBatmobileViewNoSee, mesh.bOnlyBatmobileViewSee,
            mesh.bUpdateSkelWhenNotRendered, mesh.bTickAnimNodesWhenNotRendered));
        ShowMesh(mesh);
    }

    private static void ShowMesh(SkeletalMeshComponent mesh)
    {
        if (!mesh.IsValid) return;
        if (mesh.HiddenGame) mesh.SetHidden(false);
        mesh.bOwnerNoSee = mesh.bBatmobileViewNoSee = mesh.bOnlyBatmobileViewSee = false;
        mesh.bIgnoreOwnerHidden = mesh.bIgnoreHiddenActorsMembership = true;
        mesh.bUpdateSkelWhenNotRendered = mesh.bTickAnimNodesWhenNotRendered = true;
    }

    private readonly record struct MeshState(SkeletalMeshComponent Mesh, bool Hidden, bool OwnerNoSee,
        bool IgnoreOwnerHidden, bool IgnoreHiddenActors, bool VehicleNoSee, bool VehicleOnly,
        bool UpdateSkeleton, bool TickAnimation)
    {
        internal void Restore()
        {
            if (!Mesh.IsValid) return;
            Mesh.HiddenGame = Hidden;
            Mesh.bOwnerNoSee = OwnerNoSee;
            Mesh.bIgnoreOwnerHidden = IgnoreOwnerHidden;
            Mesh.bIgnoreHiddenActorsMembership = IgnoreHiddenActors;
            Mesh.bBatmobileViewNoSee = VehicleNoSee;
            Mesh.bOnlyBatmobileViewSee = VehicleOnly;
            Mesh.bUpdateSkelWhenNotRendered = UpdateSkeleton;
            Mesh.bTickAnimNodesWhenNotRendered = TickAnimation;
        }
    }

    private static float Wrap(float angle) => MathF.IEEERemainder(angle, 360);
    private static bool HasMk2Seat(RVehicleBatmobileBase car)
    {
        var interior = car.BatmobileViewMesh?.SkeletalMesh;
        if (interior?.IsValid == true && IsMk2Mesh(interior)) return true;
        return car.Mesh?.SkeletalMesh is { IsValid: true } exterior && IsMk2Mesh(exterior);
    }

    private static bool IsMk2Mesh(SkeletalMesh mesh) =>
        mesh.GetPathName().StartsWith("Batmobile_MK2_Mesh.", StringComparison.OrdinalIgnoreCase);

    private static Quaternion Basis(Rotator rot) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rot.Yaw * (MathF.PI / 180)) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, -rot.Pitch * (MathF.PI / 180)) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, -rot.Roll * (MathF.PI / 180));
    private static Vector3 Rotate(Rotator rot, Vector3 value) => Vector3.Transform(value, Basis(rot));
    private static Vector3 Inverse(Rotator rot, Vector3 value) => Vector3.Transform(value, Quaternion.Conjugate(Basis(rot)));
}

internal static class BatmobileCameraNative
{
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FirstPerson(nint camera);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Eye(nint camera, float x, float y, float z, float yaw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Seat(nint camera, nint driver, nint car, float x, float y, float z,
        float pitch, float yaw, float roll, float physicalPitch, float physicalRoll);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Flag();

    private static FirstPerson? _enabled;
    private static Eye? _eye;
    private static Seat? _seat;
    private static Flag? _hideRoof;
    private static bool _resolved;

    internal static bool Enabled(nint camera)
    {
        if (!_resolved)
        {
            _resolved = true;
            foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
            {
                var module = GetModuleHandleW(name);
                if (module == 0) continue;
                _enabled = Export<FirstPerson>(module, "akvr_batmobile_first_person");
                _eye = Export<Eye>(module, "akvr_batmobile_animation_eye");
                _seat = Export<Seat>(module, "akvr_batmobile_cockpit_finalize");
                _hideRoof = Export<Flag>(module, "akvr_batmobile_hide_roof");
                if (_enabled != null && _eye != null && _seat != null) break;
            }
        }
        return _eye != null && _seat != null && _enabled?.Invoke(camera) == 1;
    }

    internal static bool HideRoof() => _hideRoof?.Invoke() == 1;

    private static T? Export<T>(nint module, string name) where T : Delegate =>
        GetProcAddress(module, name) is var address && address != 0 ?
            Marshal.GetDelegateForFunctionPointer<T>(address) : null;

    internal static bool AnimationEye(nint camera, Vector3 head, float yaw) =>
        _eye?.Invoke(camera, head.X, head.Y, head.Z, yaw) == 1;

    internal static bool Draw(nint camera, nint driver, nint car, Vector3 location, Rotator rot, float blend) =>
        _seat?.Invoke(camera, driver, car, location.X, location.Y, location.Z,
            rot.Pitch * blend, rot.Yaw, rot.Roll * blend, rot.Pitch, rot.Roll) == 1;
}

[ScriptComponent(AutoAttach = true)]
public sealed class BatmobileCockpitDodge : ScriptComponent<RVehicleBatmobileBase>
{
    [ComponentRedirect(nameof(RVehicleBatmobileBase.BattleDodge))]
    private void BattleDodge(Vector3 direction)
    {
        if (BatmobileHandles.Active?.CockpitBattle == true && Owner.IsValid)
        {
            Vector3 desired = default;
            if (Owner.SimObj is RVehicleSimBatmobile { IsValid: true } sim)
            {
                var move = sim.AbsoluteMoveDirection;
                move.Z = 0f;
                if (float.IsFinite(move.LengthSquared()) && move.LengthSquared() > 1e-4f)
                    desired = Vector3.Normalize(move);
            }
            if (desired.LengthSquared() <= 1e-4f)
            {
                float yawRad = Owner.Rotation.Yaw * (MathF.PI / 180f);
                desired = new Vector3(MathF.Cos(yawRad), MathF.Sin(yawRad), 0f);
            }
            Owner.BattleDodge(desired);
            return;
        }
        Owner.BattleDodge(direction);
    }

    [ComponentRedirect(nameof(RVehicleBatmobileBase.PlayCockpitClose))]
    private void PlayCockpitClose()
    {
        if (BatmobileHandles.Active?.ShouldKeepRoofOpen(Owner.Ptr) == true)
            return;
        Owner.PlayCockpitClose();
    }
}
