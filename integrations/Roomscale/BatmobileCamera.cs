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
    private static nint _cockpitCar;
    // True once the seated first-person cockpit view is drawn for this car (boarding has handed over).
    internal static bool IsCockpitView(nint car) => car != 0 && _cockpitCar == car;
    private Vector3 _seat;
    private Vector3 _entryEye;
    private nint _entryCar, _entryDriver;
    private float _entryYaw, _settled, _entrySeatBlend;
    private Vector3? _lastHeadOffset;
    private nint _checkedMove, _checkedCar;
    private bool _checkedDeparture;
    private bool _departing, _manualView;
    private nint _manualCar;
    private bool _restoreHistory;
    private bool _driverHidden, _driverTemporary, _driverVisible, _hidePawn, _hidePlayer, _crazyCamera;
    private int _hidePitch, _hideYaw;
    private readonly List<MeshState> _meshes = new();
    private bool _roofHidden, _roofDemand, _roofStockOwned, _roofPreferCustom, _roofStartsOpen;
    private long _roofAt, _roofDeadline;
    private nint _roofCar, _roofMainMesh, _roofViewMesh;
    private enum RoofMotion { None, StockOpen, StockClose, CustomOpen, CustomClose }
    private RoofMotion _roofMotion;
    private float _roofProgress, _roofStartProgress;
    private readonly List<RoofControl> _roofControls = new();
    private readonly List<(SkeletalMeshComponent Mesh, FName Bone, Vector3 Start)> _roofWatch = new();
    private sealed record RoofControl(SkeletalMeshComponent Mesh, AnimTree Tree, SkelControlSingleBone Control);
    private static readonly HashSet<string> RetractionRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "canopy", "roof", "hatch", "cockpit_door", "cockpit_lid", "cockpit_top", "cockpit_cover"
    };
    private readonly List<(SkeletalMeshComponent Mesh, FName Bone)> _hiddenRoofBones = new();

    [ComponentRedirect(nameof(R3rdPersonCamera.UpdateCamera))]
    private void UpdateCamera(float dt)
    {
        HeadsetGaze.BeforeCameraUpdate(Owner.Ptr);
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
        if (!sameTransition)
        {
            _lastHeadOffset = null;
            _entrySeatBlend = 0f;
        }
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
        // The transition camera keeps blending after Batman owns the seat. Hand over to the
        // cockpit (and tracked hands) once possession moved and the boarding eye reached the seat.
        bool inSeat = seated && sameTransition && _entrySeatBlend >= 1f;
        bool waitingForSeat = !seated || (transition && !cockpitBattle && !inSeat);
        if (departure || (waitingForSeat && (BatmobileCameraState.IsBatmobileAnimation(batman, car, false) ||
            (transition && sameTransition))))
        {
            RestoreCockpit();
            _departing = departure;
            if (BatmobileCameraState.TryGetAnimatedHead(batman, departure, ref _lastHeadOffset, out var head) &&
                ApplyAnimationEye(car, batman, head, departure, dt))
            {
                var eye = Owner.LastFrameCameraCache.POV;
                _entryEye = Inverse(car.Rotation, eye.Location - car.Location);
                _entryYaw = Wrap(eye.Rotation.Yaw - car.Rotation.Yaw);
                _entryCar = car.Ptr;
                _entryDriver = batman.Ptr;
                _ = BatmobileCameraNative.SeatAdjust(out bool hideHead);
                BatmobileCameraNative.ReportHeadHide(hideHead);
                _restoreHistory = true;
            }
            return;
        }

        bool exterior = !cockpitBattle && (_manualView || car.ArmouredMode || car.bBattleModeControlled ||
            car.IsInBattleMode() || controller.bAimingBatmobile || controller.bShowingBatmobileAim);
        if (!waitingForSeat && !car.bRemoteDrive &&
            (!exterior || (BatmobileCameraNative.RoofOptions() & 1) != 0 || _roofCar == car.Ptr && _roofStockOwned))
        {
            nint mainMesh = car.Mesh?.Ptr ?? 0, viewMesh = car.BatmobileViewMesh?.Ptr ?? 0;
            if (_roofCar != car.Ptr || _roofMainMesh != mainMesh || _roofViewMesh != viewMesh)
            {
                bool sameRoofCar = _roofCar == car.Ptr;
                bool owned = sameRoofCar && _roofStockOwned, wasOpen = _roofStartsOpen;
                ReleaseRoof();
                _roofCar = car.Ptr;
                _roofMainMesh = mainMesh;
                _roofViewMesh = viewMesh;
                _roofStockOwned = owned;
                _roofStartsOpen = wasOpen;
            }
            UpdateRoofVisibility(car, applyFullHide: !exterior || (BatmobileCameraNative.RoofOptions() & 1) != 0);
        }
        else if (_roofCar != 0)
            ReleaseRoof();

        if (waitingForSeat || car.bRemoteDrive || exterior)
        {
            ClearView(preserveRoof: _roofCar == car.Ptr);
            return;
        }

        if (_car?.Ptr != car.Ptr || _driver?.Ptr != batman.Ptr)
        {
            RestoreCockpit(preserveRoof: true);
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

    private static Vector3 CockpitSeat(RVehicleBatmobileBase car, RPawnPlayerBm driver)
    {
        if (HasMk2Seat(car)) return Mk2Seat;
        var restEye = driver.Location + Rotate(driver.Rotation, new Vector3(13.56f, 0, 53.55f));
        return Inverse(car.Rotation, restEye - car.Location);
    }

    private bool ApplyAnimationEye(RVehicleBatmobileBase car, RPawnPlayerBm driver, Vector3 head,
        bool departure, float dt)
    {
        if (departure)
            return BatmobileCameraNative.AnimationEye(Owner.Ptr, head, driver.Rotation.Yaw);

        var rot = car.Rotation;
        Vector3 seat = CockpitSeat(car, driver);
        if (!float.IsFinite(seat.LengthSquared()) || seat.LengthSquared() > 400f * 400f)
            return BatmobileCameraNative.AnimationEye(Owner.Ptr, head, driver.Rotation.Yaw);
        // Board normally until the animated head is near the seat. The calibrated offset
        // moves the endpoint without shifting the point where the blend starts.
        float distance = Vector3.Distance(Inverse(rot, head - car.Location), seat);
        float approach = Math.Clamp((56f - distance) / 40f, 0f, 1f);
        if (!HasMk2Seat(car))
        {
            // A non-Mk II seat is derived from the driver root. Start blending only
            // once the root itself arrives in the cockpit and possession is transferring.
            if (car.Driver?.Ptr != driver.Ptr) approach = 0f;
        }
        float step = Math.Clamp(float.IsFinite(dt) ? dt : 0f, 0f, .05f) / .18f;
        _entrySeatBlend = MathF.Max(_entrySeatBlend, MathF.Min(approach, _entrySeatBlend + step));
        float blend = _entrySeatBlend * _entrySeatBlend * (3f - 2f * _entrySeatBlend);
        Vector3 calibrated = car.Location + Rotate(rot, seat + BatmobileCameraNative.SeatAdjust(out _));
        return BatmobileCameraNative.BoardingEye(Owner.Ptr, head, Vector3.Lerp(head, calibrated, blend),
            driver.Rotation.Yaw, rot, blend);
    }

    private bool BeginCockpit(RVehicleBatmobileBase car, RPawnPlayerBm driver, bool fromEntry)
    {
        bool mk2 = HasMk2Seat(car);
        _seat = CockpitSeat(car, driver);
        if (!float.IsFinite(_seat.LengthSquared()) || _seat.LengthSquared() > 400f * 400f) return false;
        _settled = fromEntry && _entrySeatBlend < 1f ? 0f : SettleTime;
        _car = car;
        _cockpitCar = car.Ptr;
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
        Vector3 seatAdjust = BatmobileCameraNative.SeatAdjust(out bool hideHead);
        pose.Location = car.Location + Rotate(rot, Vector3.Lerp(_entryEye, _seat + seatAdjust, blend));
        pose.Rotation = baseRotation;
        var next = current;
        next.POV = pose;
        Owner.CameraCache = next;
        var previous = history;
        previous.POV = pose;
        Owner.LastFrameCameraCache = previous;
        bool drawn = BatmobileCameraNative.Draw(Owner.Ptr, driver.Ptr, car.Ptr, car.Location, rot, blend);
        if (drawn) BatmobileHandles.Active?.PublishSwitchPreviewAnchors(car);
        BatmobileCameraNative.ReportHeadHide(drawn && hideHead);
        if (!drawn)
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
    }

    private void ClearView(bool preserveRoof = false)
    {
        RestoreCockpit(preserveRoof: preserveRoof);
        _entryCar = _entryDriver = 0;
        _lastHeadOffset = null;
        _departing = false;
    }

    public override void OnDetach()
    {
        RestoreCockpit(restoreCamera: false);
    }

    private void RestoreCockpit(bool restoreCamera = true, bool preserveRoof = false)
    {
        if (!preserveRoof) ReleaseRoof();
        BatmobileCameraNative.ReportHeadHide(false);
        if (_car == null) return;
        BatmobileCameraNative.LeaveSeat();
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
        foreach (var mesh in _meshes) mesh.Restore();
        _meshes.Clear();
        _car = null;
        _cockpitCar = 0;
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

    private static IEnumerable<(SkeletalMeshComponent Mesh, FName Bone, int Index)> RoofBones(RVehicleBatmobileBase car)
    {
        var seen = new HashSet<nint>();
        foreach (var mesh in new[] { car.Mesh, car.BatmobileViewMesh })
        {
            if (mesh?.IsValid != true || !seen.Add(mesh.Ptr)) continue;
            for (int i = 0; i < 256; i++)
            {
                var bone = mesh.GetBoneName(i);
                string name = bone.ToString();
                if (string.IsNullOrEmpty(name) || name == "None") break;
                if (IsRoofBone(name)) yield return (mesh, bone, i);
            }
        }
    }

    private static Vector3 RoofPoint(RVehicleBatmobileBase car, SkeletalMeshComponent mesh, FName bone) =>
        Vector3.Transform(mesh.GetBoneLocation(bone) - car.Location, Quaternion.Conjugate(BatmobileHandles.Basis(car)));

    private static bool IsBelow(SkeletalMeshComponent mesh, FName bone, FName root)
    {
        for (int i = 0; i < 64; ++i)
        {
            var parent = mesh.GetParentBone(bone);
            if (parent == root) return true;
            if (parent == bone || parent.ToString() is "" or "None") return false;
            bone = parent;
        }
        return false;
    }

    private bool PrepareRoofRetraction(RVehicleBatmobileBase car)
    {
        if (_roofControls.Count != 0)
            return _roofControls.TrueForAll(c => c.Mesh.IsValid && c.Tree.IsValid && c.Control.IsValid &&
                c.Mesh.Animations?.Ptr == c.Tree.Ptr);

        // Translate only dedicated roof root assemblies with roof-only descendants.
        var candidates = new List<(SkeletalMeshComponent Mesh, AnimTree Tree, FName Bone)>();
        var bones = new List<(SkeletalMeshComponent Mesh, FName Bone, int Index)>(RoofBones(car));
        foreach (var (mesh, bone, _) in bones)
        {
            if (!RetractionRoots.Contains(bone.ToString()) || mesh.Animations is not AnimTree { IsValid: true } tree ||
                tree.IsClassDefaultObject || tree.Ptr == mesh.AnimTreeTemplate?.Ptr ||
                tree.SkelControlLists.Count is < 1 or > 2048) continue;
            if (bones.Exists(b => b.Mesh.Ptr == mesh.Ptr && b.Bone != bone &&
                RetractionRoots.Contains(b.Bone.ToString()) && IsBelow(mesh, bone, b.Bone))) continue;

            bool valid = true;
            for (int i = 0; i < tree.SkelControlLists.Count; i++)
                if (tree.SkelControlLists[i].BoneName == bone) { valid = false; break; }
            for (int i = 0; valid && i < 256; i++)
            {
                var child = mesh.GetBoneName(i);
                string name = child.ToString();
                if (string.IsNullOrEmpty(name) || name == "None") break;
                if (child != bone && IsBelow(mesh, child, bone) && !IsRoofBone(name)) valid = false;
            }
            if (valid) candidates.Add((mesh, tree, bone));
        }
        if (candidates.Count == 0 || bones.Exists(b => !candidates.Exists(c => c.Mesh.Ptr == b.Mesh.Ptr &&
            (c.Bone == b.Bone || IsBelow(b.Mesh,b.Bone,c.Bone))))) return false;

        foreach (var (mesh, tree, bone) in candidates)
        {
            string name = "AKVR_Roof_" + bone;
            var control = new SkelControlSingleBone(tree, name)
            {
                ControlName = new FName(name),
                bApplyTranslation = true,
                bAddTranslation = true,
                BoneTranslationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
                ControlStrength = 0f,
                StrengthTarget = 0f
            };
            tree.SkelControlLists.Add(new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control });
            _roofControls.Add(new(mesh, tree, control));
        }
        foreach (var c in _roofControls) c.Mesh.InitSkelControls();
        Debug.Log($"AKVR Batmobile roof: visual controls attached to {_roofControls.Count} dedicated roof roots.");
        return true;
    }

    private void SetRoofProgress(float progress)
    {
        _roofProgress = progress;
        foreach (var c in _roofControls)
        {
            if (!c.Control.IsValid || !c.Mesh.IsValid || c.Mesh.Animations?.Ptr != c.Tree.Ptr) continue;
            c.Control.BoneTranslation = new Vector3(-42f, 0f, -17f) * progress;
            c.Control.ControlStrength = progress > 0f ? 1f : 0f;
            c.Control.StrengthTarget = c.Control.ControlStrength;
        }
    }

    private void StartCustom(RVehicleBatmobileBase car, bool open, long now, bool playSound)
    {
        if (!PrepareRoofRetraction(car))
        {
            Debug.Log("AKVR Batmobile roof: roof assembly is unsupported for visual retraction. Using visibility toggle.");
            SetRoofHidden(car, open);
            SetRoofProgress(0);
            if (!open && _roofStockOwned)
                RestoreStockRoof(car, BatmobileHandles.Active?.RoofPreference(car.Ptr, _roofStartsOpen) ?? _roofStartsOpen);
            _roofMotion = RoofMotion.None;
            return;
        }
        if (!open)
        {
            if (_roofHidden) SetRoofProgress(1);
            RestoreRoofBones();
        }
        _roofMotion = open ? RoofMotion.CustomOpen : RoofMotion.CustomClose;
        _roofAt = now;
        _roofStartProgress = _roofProgress;
        if (playSound) BatmobileCameraNative.RoofSound(car.Ptr, open);
    }

    private void UpdateRoofVisibility(RVehicleBatmobileBase car, bool applyFullHide)
    {
        int options = BatmobileCameraNative.RoofOptions();
        bool battle = car.IsInBattleMode();
        bool hide = (applyFullHide && BatmobileCameraNative.HideRoof()) || (options & 1) != 0 && battle;
        var handles = BatmobileHandles.Active;
        long now = Environment.TickCount64;
        if (hide != _roofDemand)
        {
            _roofDemand = hide;
            if (hide && _roofMotion == RoofMotion.None && !_roofStockOwned)
                _roofStartsOpen = (handles?.ShouldKeepRoofOpen(car.Ptr) == true) || car.IsCockpitOpen();
            bool keepOpen = handles?.RoofPreference(car.Ptr, _roofStartsOpen) ?? _roofStartsOpen;
            if ((options & 2) == 0)
            {
                SetRoofProgress(0);
                SetRoofHidden(car, hide);
                _roofMotion = RoofMotion.None;
                if (!hide && (_roofStockOwned || keepOpen != _roofStartsOpen)) RestoreStockRoof(car, keepOpen);
            }
            else if (_roofMotion is RoofMotion.CustomOpen or RoofMotion.CustomClose || _roofPreferCustom)
            {
                StartCustom(car, hide, now, hide || !_roofStockOwned);
            }
            else if (hide && !car.IsCockpitOpen())
            {
                RestoreRoofBones();
                _roofWatch.Clear();
                foreach (var (mesh, bone, _) in RoofBones(car))
                    _roofWatch.Add((mesh, bone, RoofPoint(car, mesh, bone)));
                car.PlayCockpitOpen();
                _roofStockOwned = true;
                _roofMotion = RoofMotion.StockOpen;
                _roofAt = now;
                _roofDeadline = now + RoofDuration(car);
            }
            else
            {
                SetRoofHidden(car, hide);
                if (!hide)
                {
                    RestoreStockRoof(car, keepOpen);
                    _roofMotion = RoofMotion.StockClose;
                    _roofDeadline = now + RoofDuration(car);
                }
                else _roofMotion = RoofMotion.None;
            }
        }
        if (!hide && _roofMotion == RoofMotion.None && _roofStockOwned)
            RestoreStockRoof(car, handles?.RoofPreference(car.Ptr, _roofStartsOpen) ?? _roofStartsOpen);

        if ((options & 2) == 0 && _roofMotion != RoofMotion.None)
        {
            SetRoofProgress(0);
            SetRoofHidden(car, hide);
            _roofMotion = RoofMotion.None;
            if (!hide && _roofStockOwned) RestoreStockRoof(car, handles?.RoofPreference(car.Ptr, _roofStartsOpen) ?? _roofStartsOpen);
        }

        if (_roofMotion == RoofMotion.StockOpen && now - _roofAt >= 90 &&
            (now >= _roofDeadline || car.CockpitAnimNode is not { IsValid: true, bPlaying: true, bLooping: false }))
        {
            bool moved = _roofWatch.Count > 0 && _roofWatch.TrueForAll(w =>
                w.Mesh.IsValid && Vector3.DistanceSquared(RoofPoint(car,w.Mesh,w.Bone),w.Start) > 16f);
            Debug.Log($"AKVR Batmobile roof: native open complete. Roof pieces sampled={_roofWatch.Count}, all moved={moved}.");
            if (moved)
            {
                SetRoofHidden(car, true);
                _roofMotion = RoofMotion.None;
            }
            else
            {
                _roofPreferCustom = true;
                StartCustom(car, true, now, false); // The stock call may already have emitted its sound.
            }
            _roofWatch.Clear();
        }
        else if (_roofMotion == RoofMotion.StockClose && now >= _roofDeadline)
            _roofMotion = RoofMotion.None;
        else if (_roofMotion is RoofMotion.CustomOpen or RoofMotion.CustomClose)
        {
            bool open = _roofMotion == RoofMotion.CustomOpen;
            float t = Math.Clamp((now - _roofAt) / 350f, 0f, 1f);
            float eased = t * t * (3f - 2f * t);
            SetRoofProgress(_roofStartProgress + ((open ? 1f : 0f) - _roofStartProgress) * eased);
            if (t >= 1f)
            {
                SetRoofHidden(car, open);
                if (!open && _roofStockOwned)
                    RestoreStockRoof(car, handles?.RoofPreference(car.Ptr, _roofStartsOpen) ?? _roofStartsOpen);
                _roofMotion = RoofMotion.None;
            }
        }
    }

    private static long RoofDuration(RVehicleBatmobileBase car)
    {
        var node = car.CockpitAnimNode;
        float seconds = node?.AnimSeq?.SequenceLength ?? .45f;
        float rate = MathF.Abs(node?.Rate ?? 1f);
        return float.IsFinite(seconds) && float.IsFinite(rate) && rate > .01f
            ? (long)(Math.Clamp(seconds / rate, .12f, 2f) * 1000f) : 450;
    }

    private void RestoreStockRoof(RVehicleBatmobileBase car, bool keepOpen)
    {
        _roofStockOwned = false;
        if (keepOpen)
        {
            if (!car.IsCockpitOpen()) car.PlayCockpitOpen();
        }
        else if (car.IsCockpitOpen() || car.CockpitAnimNode is { IsValid: true, bPlaying: true })
            car.PlayCockpitClose();
    }

    private void SetRoofHidden(RVehicleBatmobileBase car, bool hide)
    {
        if (hide == _roofHidden) return;
        if (!hide) { RestoreRoofBones(); return; }
        foreach (var (mesh, bone, index) in RoofBones(car))
        {
            var states = mesh.BoneVisibilityStates;
            if (index < states.Count && states[index] != (byte)SkeletalMeshComponent.EBoneVisibilityStatus.BVS_Visible)
                continue;
            mesh.HideBoneByName(bone, SkeletalMeshComponent.EPhysBodyOp.PBO_None);
            _hiddenRoofBones.Add((mesh, bone));
        }
        _roofHidden = true;
    }

    private void RestoreRoofBones()
    {
        // Restore parents before children so visibility updates preserve their hierarchy.
        foreach (var (comp, bone) in _hiddenRoofBones)
            if (comp.IsValid) comp.UnHideBoneByName(bone);
        _hiddenRoofBones.Clear();
        _roofHidden = false;
    }

    private void ReleaseRoof()
    {
        RestoreRoofBones();
        SetRoofProgress(0);
        foreach (var c in _roofControls)
        {
            if (!c.Tree.IsValid || !c.Mesh.IsValid || c.Mesh.Animations?.Ptr != c.Tree.Ptr || !c.Control.IsValid) continue;
            var lists = c.Tree.SkelControlLists;
            for (int i = lists.Count - 1; i >= 0; i--)
                if (lists[i].ControlHead?.Ptr == c.Control.Ptr) lists.RemoveAt(i);
            c.Mesh.InitSkelControls();
        }
        _roofControls.Clear();
        _roofWatch.Clear();
        // A vehicle transition owns the native canopy from this point onward.
        _roofCar = _roofMainMesh = _roofViewMesh = 0;
        _roofDemand = _roofStockOwned = _roofPreferCustom = _roofStartsOpen = false;
        _roofMotion = RoofMotion.None;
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
    private static Flag? _hideRoof, _roofOptions;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadSeatAdjust(out float forward, out float right, out float up);
    private static ReadSeatAdjust? _seatAdjust;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Boarding(nint camera, float x, float y, float z, float entryYaw,
        float chassisYaw, float pitch, float roll, float blend);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReportHead(int active);
    private static Boarding? _boarding;
    private static ReportHead? _headHide;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RecenterLeave();
    private static RecenterLeave? _leaveSeat;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PlayRoofSound(nint vehicle, int opening);
    private static PlayRoofSound? _roofSound;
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
                _roofOptions = Export<Flag>(module, "akvr_batmobile_roof_options");
                _seatAdjust = Export<ReadSeatAdjust>(module, "akvr_batmobile_seat_adjust");
                _boarding = Export<Boarding>(module, "akvr_batmobile_boarding_eye");
                _headHide = Export<ReportHead>(module, "akvr_batmobile_head_hide_report");
                _leaveSeat = Export<RecenterLeave>(module, "akvr_batmobile_recenter_leave");
                _roofSound = Export<PlayRoofSound>(module, "akvr_batmobile_roof_sound");
                if (_enabled != null && _eye != null && _seat != null) break;
            }
        }
        return _eye != null && _seat != null && _enabled?.Invoke(camera) == 1;
    }

    internal static Vector3 SeatAdjust(out bool hideHead)
    {
        hideHead = false;
        if (_seatAdjust == null) return default;
        hideHead = _seatAdjust(out float forward, out float right, out float up) != 0;
        return new Vector3(forward, right, up);
    }

    internal static bool HideRoof() => _hideRoof?.Invoke() == 1;
    internal static int RoofOptions() => _roofOptions?.Invoke() ?? 0;
    internal static void RoofSound(nint vehicle, bool opening) => _roofSound?.Invoke(vehicle, opening ? 1 : 0);

    private static T? Export<T>(nint module, string name) where T : Delegate =>
        GetProcAddress(module, name) is var address && address != 0 ?
            Marshal.GetDelegateForFunctionPointer<T>(address) : null;

    internal static void LeaveSeat() => _leaveSeat?.Invoke();

    internal static bool DriverHeadView { get; private set; }
    internal static void ReportHeadHide(bool hide)
    {
        DriverHeadView = hide;
        _headHide?.Invoke(hide ? 1 : 0);
    }

    internal static bool BoardingEye(nint camera, Vector3 head, Vector3 eye, float entryYaw, Rotator chassis, float blend) =>
        _boarding?.Invoke(camera, eye.X, eye.Y, eye.Z, entryYaw, chassis.Yaw,
            chassis.Pitch * blend, chassis.Roll * blend, blend) == 1 || AnimationEye(camera, head, entryYaw);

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
