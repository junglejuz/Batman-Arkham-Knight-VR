using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed class HeadsetGaze : Script
{
    private const uint Head = 1, Grapple = 2, Trace = 4, DirectHead = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct Gaze
    {
        public ulong Tick, Generation;
        public Vector3 Position, Direction;
        public int GamePitch, GameYaw;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ReadGaze(out Gaze sample);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string module);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string export);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint address, nuint size, uint protect, out uint previous);

    private static ReadGaze? _read;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void RestoreGameplayView(nint camera);
    private static RestoreGameplayView? _restoreGameplayView;

    internal static void BeforeCameraUpdate(nint camera)
    {
        if (_read == null) Resolve();
        _restoreGameplayView?.Invoke(camera);
    }
    private static DirectHeadTracking.ReadPose? _readDirect;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GrappleBodyActive(nint pawn);
    private static GrappleBodyActive? _grappleBodyActive, _railExitActive;
    internal static bool TracksGrappleBody(nint pawn) => _grappleBodyActive?.Invoke(pawn) == 1;
    private static readonly DirectHeadTracking _direct = new();
    private static RPlayerController? _controller;
    private static RPawnPlayerBm? _pawn;
    private static RPawnPlayerBm? _lookOwner;
    private static ArmIkProbe.ReadViewGrip? _readGrapnelGrip;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ReadGrapnelPress();
    private static ReadGrapnelPress? _readGrapnelPress;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadFirstPerson();
    private static ReadFirstPerson? _firstPerson;
    private static ReadFirstPerson? _firstPersonHead;
    private static ulong _lastGrapnelPress;
    private static int _lastGrapnelHand = 1;
    private static int _shotHand = -1, _pendingGrapnelHand = -1;
    private static long _shotSelectedAt, _pendingGrapnelAt;
    [ThreadStatic] private static RGrappleGun? _firingGrapnel;
    [ThreadStatic] private static FName _firingSocket;
    [ThreadStatic] private static Gaze? _grapnelQueryView;
    private static RGrappleGun? _hookedGun;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeGrappleTargetUpdate(nint gun, float deltaTime);
    private static readonly NativeGrappleTargetUpdate GrappleTargetCallback = UpdateGrappleGunTarget;
    private static NativeGrappleTargetUpdate? _nativeGrappleTargetUpdate;
    private static nint _grappleTargetSlot, _grappleTargetEntry, _grappleTargetCallback;
    private static bool _triedGrappleTargetHook;
    private static int _grappleGameThread;
    private static long _nextResolve, _nextPoseLog;
    private static int _updateCalls, _findCalls, _replacedCalls;
    private static Vector3 _stockConePosition;
    private static Rotator _stockConeRotation;
    private static bool _headFault;
    private static FName _headBone, _chestBone;
    private static bool _namedBones;

    private static void Resolve()
    {
        long now = Environment.TickCount64;
        if (_read != null || now < _nextResolve) return;
        _nextResolve = now + 1000;
        foreach (string name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            IntPtr module = GetModuleHandleW(name);
            if (module == IntPtr.Zero) continue;
            IntPtr export = GetProcAddress(module, "akvr_gaze_read_v1");
            if (export == IntPtr.Zero) continue;
            _read = Marshal.GetDelegateForFunctionPointer<ReadGaze>(export);
            var restore = GetProcAddress(module, "akvr_gameplay_view_before_update_v1");
            if (restore != IntPtr.Zero)
                _restoreGameplayView = Marshal.GetDelegateForFunctionPointer<RestoreGameplayView>(restore);
            IntPtr direct = GetProcAddress(module, "akvr_direct_head_pose_read_v1");
            if (direct != IntPtr.Zero)
                _readDirect = Marshal.GetDelegateForFunctionPointer<DirectHeadTracking.ReadPose>(direct);
            var grip = GetProcAddress(module, "akvr_arm_ik_read_calibrated_grip_v4");
            if (grip != IntPtr.Zero)
                _readGrapnelGrip = Marshal.GetDelegateForFunctionPointer<ArmIkProbe.ReadViewGrip>(grip);
            var firstPerson = GetProcAddress(module, "akvr_fp_tracked_prompts");
            if (firstPerson != IntPtr.Zero)
                _firstPerson = Marshal.GetDelegateForFunctionPointer<ReadFirstPerson>(firstPerson);
            var firstPersonHead = GetProcAddress(module, "akvr_fp_head_hide_active");
            if (firstPersonHead != IntPtr.Zero)
                _firstPersonHead = Marshal.GetDelegateForFunctionPointer<ReadFirstPerson>(firstPersonHead);
            var press = GetProcAddress(module, "akvr_fp_grapple_press_tick");
            if (press != IntPtr.Zero)
                _readGrapnelPress = Marshal.GetDelegateForFunctionPointer<ReadGrapnelPress>(press);
            var grappleBody = GetProcAddress(module, "akvr_fp_grapple_body_active");
            if (grappleBody != IntPtr.Zero)
                _grappleBodyActive = Marshal.GetDelegateForFunctionPointer<GrappleBodyActive>(grappleBody);
            var railExit = GetProcAddress(module, "akvr_fp_rail_exit_active");
            if (railExit != IntPtr.Zero)
                _railExitActive = Marshal.GetDelegateForFunctionPointer<GrappleBodyActive>(railExit);
            Debug.Log($"AKVR gaze helper ready. Direct pose ABI available={_readDirect != null}.");
            break;
        }
    }

    private static bool Eligible(RPawnPlayerBm? pawn, bool direct = false) =>
        _controller is { IsValid: true, bCinematicMode: false } &&
        pawn is { IsValid: true, CurrentSpecialMove: null } &&
        (pawn.Physics == Actor.EPhysics.PHYS_Walking ||
            direct && MotionCombat.IsAerialVaulting && pawn.Physics is Actor.EPhysics.PHYS_Flying or Actor.EPhysics.PHYS_Falling) &&
        _controller.Pawn == pawn && pawn.Health > 0;

    internal static bool TryReadView(out Vector3 eye, out float yaw) =>
        TryReadView(out eye, out yaw, out _);

    internal static bool TryReadView(out Vector3 eye, out float yaw, out Vector3 forward)
    {
        eye = default;
        yaw = default;
        forward = default;
        if (_read == null || _read(out Gaze gaze) == 0 || gaze.Generation == 0 ||
            !float.IsFinite(gaze.Position.X) || !float.IsFinite(gaze.Position.Y) ||
            !float.IsFinite(gaze.Position.Z))
            return false;
        float lengthSquared = gaze.Direction.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < .5f) return false;
        eye = gaze.Position;
        forward = gaze.Direction / MathF.Sqrt(lengthSquared);
        yaw = forward.X * forward.X + forward.Y * forward.Y > 1e-6f
            ? MathF.Atan2(forward.Y, forward.X) * (180f / MathF.PI)
            : gaze.GameYaw * (360f / 65536f);
        return true;
    }

    public override void OnTick()
    {
        Resolve();
        if (_read == null) return;
        uint options = _read(out Gaze gaze);
        if (_controller is not { IsValid: true })
        {
            try { _controller = Game.GetPlayerController(0); }
            catch (Exception) { ReleaseLook(); _direct.Release(); return; }
        }
        _pawn = _controller.Pawn as RPawnPlayerBm;
        bool localPawn = _pawn is { IsValid: true, Health: > 0 } && !_controller.bCinematicMode;
        BindGrapple(localPawn ? _pawn!.GrappleGun : null);
        if (localPawn && gaze.Generation != 0 && _firstPerson?.Invoke() == 1 &&
            _controller.PlayerCamera is { IsValid: true } captureCamera &&
            WorldIndicatorCapture.TryBeginViewSample())
        {
            var pov = captureCamera.CameraCache.POV;
            WorldIndicatorCapture.View(gaze.Position, gaze.Direction, pov.Location, CaptureAngles(pov.Rotation),
                new Vector3(gaze.GamePitch, gaze.GameYaw, 0) * (360f / 65536f));
            if (_hookedGun is { IsValid: true } captureGun)
            {
                bool visible = captureGun.bShowingGrappleIcon;
                WorldIndicatorCapture.Record("grapple_marker", captureGun.Ptr, visible ? 1u : 0u,
                    visible ? captureGun.DesiredGrappleIconPos : default, _pawn!.Location);
            }
        }
        bool grapple = localPawn && TracksGrappleBody(_pawn!.Ptr);
        if (localPawn && (grapple || _firstPerson?.Invoke() == 1 || _shotHand >= 0))
            ObserveGrapnel(_pawn!);
        if (options == 0 || gaze.Generation == 0)
        {
            ReleaseLook();
            _direct.Release();
            return;
        }

        bool direct = (options & DirectHead) != 0;
        grapple &= direct;
        bool railExit = direct && localPawn && _railExitActive?.Invoke(_pawn!.Ptr) == 1;
        if ((!grapple && !railExit && !Eligible(_pawn,direct)) || _pawn?.Mesh is not { IsValid: true } mesh)
        {
            ReleaseLook();
            _direct.Release();
            return;
        }

        bool log = (options & Trace) != 0 && Environment.TickCount64 >= _nextPoseLog;
        bool drive = !direct && (options & Head) != 0 && !_headFault;
        if (!drive) ReleaseLook();
        if (direct) _direct.Tick(_pawn!, mesh, _readDirect, log, grapple, railExit);
        else _direct.Release();
        if (!drive && !log) return;

        if (log)
        {
            _nextPoseLog = Environment.TickCount64 + 250;
            LogGrapple(gaze);
        }

        if (!_namedBones)
        {
            _headBone = new FName("Bip01_Head");
            _chestBone = new FName("Bip01_Spine3");
            _namedBones = true;
        }
        if (mesh.MatchRefBone(_headBone) < 0)
        {
            ReleaseLook();
            return;
        }

        var view = Rotator.FromDirection(gaze.Direction);
        var target = drive ? HeadLookTarget(view, _pawn!.Rotation.Yaw) : view;
        if (log && mesh.MatchRefBone(_chestBone) >= 0)
        {
            var head = ToQuaternion(mesh.GetBoneQuaternion(_headBone));
            var chest = ToQuaternion(mesh.GetBoneQuaternion(_chestBone));
            Quaternion headRelative = Quaternion.Conjugate(chest) * head;
            var game = Rotator.FromRuu(gaze.GamePitch, gaze.GameYaw, 0);
            Debug.Log($"AKVR gaze pose: sample={gaze.Tick}/{gaze.Generation} headDrive={drive} " +
                $"game={game.Pitch:F1},{game.Yaw:F1} view={view.Pitch:F1},{view.Yaw:F1} " +
                $"request={target.Pitch:F1},{target.Yaw:F1} " +
                $"viewOrigin={gaze.Position} headWorld={head} chestWorld={chest} headRelative={headRelative}");
        }

        if (!drive) return;
        if (_lookOwner != _pawn) ReleaseLook();
        Vector3 origin = mesh.GetBoneLocation(_headBone);
        if (!Finite(origin)) { ReleaseLook(); return; }
        try
        {
            // The target is independent of a grapple hit and uses the pawn's native pose request.
            _lookOwner = _pawn;
            _pawn!.LookAt(origin + 1000f * target.ToDirection());
        }
        catch (Exception ex)
        {
            _headFault = true;
            ReleaseLook();
            Debug.Log($"AKVR headset look-at disabled for this session: {ex.Message}");
        }
    }

    private static Rotator HeadLookTarget(Rotator view, float bodyYaw)
    {
        float relativeYaw = MathF.IEEERemainder(view.Yaw - bodyYaw, 360f);
        // The native pose solver attenuates the requested turn. Give it a
        // larger target near forward without adding rotation at extreme angles.
        float pitch = BoostAngle(view.Pitch, 1.35f, 80f);
        float yaw = bodyYaw + BoostAngle(relativeYaw, 1.25f, 85f);
        return new Rotator(pitch, MathF.IEEERemainder(yaw, 360f), 0f);
    }

    private static float BoostAngle(float angle, float gain, float limit)
    {
        float magnitude = MathF.Abs(angle);
        float boost = MathF.Min(magnitude * (gain - 1f), MathF.Max(0f, limit - magnitude));
        return MathF.CopySign(magnitude + boost, angle);
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static Quaternion ToQuaternion(GameObject.FQuat value) =>
        new(value.X, value.Y, value.Z, value.W);

    private static void ReleaseLook()
    {
        var owner = _lookOwner;
        _lookOwner = null;
        if (owner is not { IsValid: true }) return;
        try { owner.StopLookAt(); }
        catch (Exception ex)
        {
            _headFault = true;
            Debug.Log($"AKVR headset look-at release failed: {ex.Message}");
        }
    }

    public override void OnEnterMenu() => ResetPawn();
    public override void OnEnterGame() => ResetPawn();
    public override void OnUnload()
    {
        if (_grappleTargetSlot != 0)
            ReplaceGrappleTargetSlot(_grappleTargetSlot, _grappleTargetCallback, _grappleTargetEntry);
        ResetPawn();
    }

    private static void ResetPawn()
    {
        ReleaseLook();
        _direct.Reset();
        BindGrapple(null);
        _controller = null;
        _pawn = null;
    }

    private static void BindGrapple(RGrappleGun? gun)
    {
        if (gun is not { IsValid: true }) gun = null;
        if (gun != null && !_triedGrappleTargetHook && TryGetGrapnelSearchView(gun, out _))
            BindNativeGrappleTargetUpdate(gun);
        if (_hookedGun == gun) return;
        if (_hookedGun is { IsValid: true } old) old.DetachScriptComponents<HeadsetGrapple>();
        _hookedGun = gun;
        _shotHand = _pendingGrapnelHand = -1;
        _updateCalls = _findCalls = _replacedCalls = 0;
        if (gun != null) gun.AttachScriptComponent<HeadsetGrapple>();
    }

    private static void ObserveGrapnel(RPawnPlayerBm pawn)
    {
        if (pawn.GrappleGun is not { IsValid: true } gun) return;
        long now = Environment.TickCount64;
        ulong press = _readGrapnelPress?.Invoke() ?? 0;
        bool pressBegan = press != _lastGrapnelPress && press != 0 &&
            (ulong)now >= press && (ulong)now - press < 100;
        _lastGrapnelPress = press;
        if (pressBegan || (gun.bPreFire && _shotHand < 0 && _pendingGrapnelHand < 0))
        {
            _pendingGrapnelHand = ChooseGrapnelHand(pawn);
            _pendingGrapnelAt = now;
        }
        if (now - _pendingGrapnelAt > 1600) _pendingGrapnelHand = -1;

        if (pawn.IsGrappling || pawn.IsLineLaunching)
        {
            if (_shotHand >= 0 && gun.IsGadgetAttachedToHand() && AttachGrapnel(gun, _shotHand))
            {
                if (gun.Projectile is { IsValid: true } rope)
                    rope.AttachToBoneName = GrapnelSocket(_shotHand);
                _lastGrapnelHand = _shotHand;
            }
        }
        else if (!gun.bPreFire && now - _shotSelectedAt > 1600)
            _shotHand = -1;
    }

    private static int ChooseGrapnelHand(RPawnPlayerBm pawn)
    {
        if (_readGrapnelGrip == null || pawn.Mesh is not { IsValid: true } mesh) return 1;
        int pointingHand = ReadPointingGrapnelHand(pawn);
        if (pointingHand >= 0) return pointingHand;
        float left = GrapnelReach(pawn, mesh, 0, new FName("Bip01_L_UpperArm"));
        float right = GrapnelReach(pawn, mesh, 1, new FName("Bip01_R_UpperArm"));
        return ChooseGrapnelHand(left, right, _lastGrapnelHand);
    }

    private static int ChooseGrapnelHand(float left, float right, int lastHand)
    {
        const float extended = .38f;
        bool leftExtended = left >= extended;
        bool rightExtended = right >= extended;
        if (leftExtended != rightExtended) return leftExtended ? 0 : 1;
        if (leftExtended && MathF.Abs(left - right) >= .05f) return left > right ? 0 : 1;
        if (left < 0 && right < 0) return 1;
        if (left < 0 || right < 0) return left >= 0 ? 0 : 1;
        return lastHand;
    }

    private static int ReadPointingGrapnelHand(RPawnPlayerBm pawn)
    {
        if (!TryReadView(out _, out _, out Vector3 forward)) return -1;
        return PointingGrapnelHand(GrapnelForwardReach(pawn, 0, forward), GrapnelForwardReach(pawn, 1, forward));
    }

    private static int PointingGrapnelHand(float left, float right)
    {
        const float minimumReach = .24f, lead = .07f;
        if (right >= minimumReach && right - left >= lead) return 1;
        if (left >= minimumReach && left - right >= lead) return 0;
        return -1;
    }

    private static float GrapnelForwardReach(RPawnPlayerBm pawn, uint side, Vector3 forward)
    {
        if (_readGrapnelGrip == null || _readGrapnelGrip(side, pawn.Ptr, out var pose) != 1 ||
            !float.IsFinite(pose.Grip.UnitsPerMeter) || pose.Grip.UnitsPerMeter <= 0)
            return -1f;
        float reach = Vector3.Dot(pose.Grip.Position - pose.Grip.CameraCenter, forward) / pose.Grip.UnitsPerMeter;
        return float.IsFinite(reach) ? reach : -1f;
    }

    private static float GrapnelReach(RPawnPlayerBm pawn, SkeletalMeshComponent mesh, uint side, FName shoulder)
    {
        if (_readGrapnelGrip == null || _readGrapnelGrip(side, pawn.Ptr, out var pose) != 1 ||
            !float.IsFinite(pose.Grip.UnitsPerMeter) || pose.Grip.UnitsPerMeter <= 0 ||
            mesh.MatchRefBone(shoulder) < 0) return -1f;
        Vector3 wrist = pose.Grip.Position + pawn.Location - pose.PawnLocation;
        float reach = Vector3.Distance(wrist, mesh.GetBoneLocation(shoulder)) / pose.Grip.UnitsPerMeter;
        return float.IsFinite(reach) ? reach : -1f;
    }

    private static FName GrapnelSocket(int side) => new(side == 0 ? "Gundummy02" : "Gundummy");

    private static bool AttachGrapnel(RGrappleGun gun, int side)
    {
        if (_pawn?.Mesh is not { IsValid: true } mesh) return false;
        var socket = GrapnelSocket(side);
        if (mesh.MatchRefBone(socket) < 0) return false;
        if (!gun.IsGadgetAttachedToHand() || gun.CurrEquippedBoneName != socket)
            gun.AttachToHand(side == 1 ? default : socket);

        // Native AttachToHand can leave components on the old weapon bone
        // when a second shot reuses the already equipped grapnel.
        bool mainAttached = MoveGrapnelPart(mesh, gun.Mesh, socket);
        if (mainAttached)
        {
            MoveGrapnelPart(mesh, gun.Mesh2, socket);
            gun.CurrEquippedBoneName = socket;
        }
        return mainAttached || gun.CurrEquippedBoneName == socket;
    }

    private static bool MoveGrapnelPart(SkeletalMeshComponent mesh, SkeletalMeshComponent? part, FName socket)
    {
        if (part is not { IsValid: true }) return false;
        var attachments = mesh.Attachments;
        for (int i = 0; i < attachments.Count; ++i)
        {
            var attachment = attachments[i];
            if (attachment.Component?.Ptr != part.Ptr) continue;
            if (attachment.BoneName == socket) return true;
            if (attachment.BoneName != GrapnelSocket(0) && attachment.BoneName != GrapnelSocket(1))
                return false;
            var location = attachment.RelativeLocation;
            var rotation = attachment.RelativeRotation;
            var scale = attachment.RelativeScale;
            mesh.DetachComponent(part);
            mesh.AttachComponent(part, socket, location, rotation, scale == Vector3.Zero ? Vector3.One : scale);
            return true;
        }
        return false;
    }

    internal static FName GrapnelAttachBone(RInventoryGadget gadget, FName original)
    {
        if (_firingGrapnel != null && _firingGrapnel.Ptr == gadget.Ptr)
            return _firingSocket == GrapnelSocket(1) ? default : _firingSocket;
        if (_pendingGrapnelHand >= 0 && _hookedGun is { IsValid: true, bPreFire: true } gun &&
            gun.Ptr == gadget.Ptr && Environment.TickCount64 - _pendingGrapnelAt <= 1600 &&
            _pawn?.Mesh is { IsValid: true } mesh)
        {
            var handSocket = GrapnelSocket(_pendingGrapnelHand);
            if (mesh.MatchRefBone(handSocket) >= 0) return _pendingGrapnelHand == 1 ? default : handSocket;
        }
        return original;
    }

    internal static void FireGrapnel(RGrappleGun gun, Vector3 target)
    {
        if (_pawn is not { IsValid: true, Health: > 0 } pawn || pawn.GrappleGun != gun ||
            _controller is not { IsValid: true, bCinematicMode: false } || _controller.Pawn != pawn ||
            (_firstPerson?.Invoke() != 1 && !TracksGrappleBody(pawn.Ptr) && _pendingGrapnelHand < 0))
        {
            gun.FireProjectile(target);
            return;
        }

        long now = Environment.TickCount64;
        int pointingHand = ReadPointingGrapnelHand(pawn);
        _shotHand = pointingHand >= 0 ? pointingHand :
            _pendingGrapnelHand >= 0 && now - _pendingGrapnelAt <= 1600
                ? _pendingGrapnelHand : ChooseGrapnelHand(pawn);
        _pendingGrapnelHand = -1;
        _shotSelectedAt = now;
        var previousGun = _firingGrapnel;
        var previousSocket = _firingSocket;
        bool attached = AttachGrapnel(gun, _shotHand);
        _firingGrapnel = attached ? gun : null;
        _firingSocket = attached ? GrapnelSocket(_shotHand) : default;
        try
        {
            gun.FireProjectile(target);
            if (attached && gun.Projectile is { IsValid: true } projectile)
            {
                // Stock can reuse the rope projectile between shots.
                projectile.AttachToBoneName = _firingSocket;
                if (Vector3.DistanceSquared(projectile.FireTo, target) <= 8f * 8f)
                    _lastGrapnelHand = _shotHand;
            }
        }
        finally
        {
            _firingGrapnel = previousGun;
            _firingSocket = previousSocket;
        }
    }

    [Redirect(typeof(RProjectileWithRope), nameof(RProjectileWithRope.Initialise))]
    private static void InitialiseGrapnelRope(RProjectileWithRope rope, FName bone, bool socket)
    {
        if (_firingGrapnel is { } gun && gun.Projectile == rope)
        {
            bone = _firingSocket;
            socket = false;
        }
        rope.Initialise(bone, socket);
    }

    private static bool IsPlayerGrapple(RGrappleGun gun) =>
        _controller is { IsValid: true, bCinematicMode: false } controller &&
        _pawn is { IsValid: true, Health: > 0 } pawn && controller.Pawn == pawn &&
        pawn.GrappleGun == gun && (_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1 ||
            TracksGrappleBody(pawn.Ptr));

    [Redirect(typeof(RHudModuleTargets), nameof(RHudModuleTargets.SetFocusDetail))]
    private static void SetWorldFocusDetail(RHudModuleTargets hud)
    {
        if ((_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1) &&
            _controller is { IsValid: true, bCinematicMode: false, Pawn: RPawnPlayerBm { IsValid: true, Health: > 0 } pawn } &&
            _controller.ModularHud?.TargetsModule?.Ptr == hud.Ptr &&
            TryReadView(out var eye, out _, out var forward))
        {
            var targets = hud.ThreeDeeTargetArray;
            int bestIndex = -1;
            float bestDot = .990268f; // 8 degrees from the headset's center ray.
            for (int i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                Vector3 location = target.Location;
                if (location == Vector3.Zero && target.OptionalLinkedActor is { IsValid: true } actor)
                    location = actor.Location;
                if (!TryGetWorldFocusDot(eye, forward, location, out float dot) || dot <= bestDot ||
                    string.IsNullOrEmpty(target.OptionalFocusDetail.ToString()))
                    continue;
                Vector3 direction = Vector3.Normalize(location - eye);
                float distance = Vector3.Distance(location, eye);
                // Native labels may sit just inside the supporting surface.
                if (distance > 20f && !GadgetPoseOverride.SolidAimPathClear(pawn,
                    eye + direction * 4f, location - direction * 16f))
                    continue;
                bestDot = dot;
                bestIndex = i;
            }
            hud.FocusTargetIndex = bestIndex;
            if (bestIndex >= 0) hud.FocusTargetDistSqFromCentre = 0f;
        }
        hud.SetFocusDetail();
    }

    private static bool TryGetWorldFocusDot(Vector3 eye, Vector3 forward, Vector3 target, out float dot)
    {
        var offset = target - eye;
        float distanceSquared = offset.LengthSquared();
        if (!float.IsFinite(distanceSquared) || distanceSquared <= 1f)
        {
            dot = 0f;
            return false;
        }
        dot = Vector3.Dot(offset, forward) / MathF.Sqrt(distanceSquared);
        return float.IsFinite(dot) && dot > 0f;
    }

    private static Vector3 CaptureAngles(Rotator rotation) => new(rotation.Pitch, rotation.Yaw, rotation.Roll);

    internal static void FindGrapplePoint(RGrappleGun gun, float minAngle, Vector3 cameraLocation,
        Rotator cameraRotation, Vector3 playerLocation, bool zoomed)
    {
        uint options = 0;
        Gaze gaze = default;
        if (_read != null) options = _read(out gaze);
        if ((options & (Grapple | Trace)) != 0 && IsPlayerGrapple(gun))
        {
            var originalLocation = cameraLocation;
            var originalRotation = cameraRotation;
            if ((options & Trace) != 0)
            {
                ++_findCalls;
                _stockConePosition = cameraLocation;
                _stockConeRotation = cameraRotation;
            }
            if ((options & Grapple) != 0 && gaze.Generation != 0 && !zoomed)
            {
                var searchView = _grapnelQueryView ?? gaze;
                cameraLocation = searchView.Position;
                cameraRotation = Rotator.FromDirection(searchView.Direction);
                if ((options & Trace) != 0) ++_replacedCalls;
            }
            WorldIndicatorCapture.Record("grapple_cone", gun.Ptr, zoomed ? 1u : 0u,
                originalLocation, CaptureAngles(originalRotation), cameraLocation, CaptureAngles(cameraRotation));
        }
        gun.FindGrapplePoint(minAngle, cameraLocation, cameraRotation, playerLocation, zoomed);
    }

    private static bool TryGetGrapnelSearchView(RGrappleGun gun, out Gaze gaze)
    {
        gaze = default;
        if (_grapnelQueryView is Gaze scoped && IsPlayerGrapple(gun))
        {
            gaze = scoped;
            return true;
        }
        return _read != null && (_read(out gaze) & Grapple) != 0 &&
            gaze.Generation != 0 && IsPlayerGrapple(gun);
    }

    private static unsafe void BindNativeGrappleTargetUpdate(RGrappleGun gun)
    {
        const int updateRva = 0x218b80;
        const int updateSlot = 0x9f8;
        ReadOnlySpan<byte> expected = [0x48, 0x8b, 0xc4, 0x55, 0x56, 0x57, 0x41, 0x54,
            0x41, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x8d, 0xa8, 0xa8, 0xfc, 0xff, 0xff];
        _triedGrappleTargetHook = true;
        var entry = MemUtil.GetIntPointer(updateRva);
        nint vtable = *(nint*)gun.Ptr;
        if (vtable == 0 || *(nint*)(vtable + updateSlot) != entry ||
            !new ReadOnlySpan<byte>((void*)entry, expected.Length).SequenceEqual(expected))
        {
            Debug.Log("AKVR native grapple target hook skipped: unsupported selector.");
            return;
        }

        // Native ticks call the virtual update directly, bypassing the script redirect.
        _grappleGameThread = Environment.CurrentManagedThreadId;
        _nativeGrappleTargetUpdate = Marshal.GetDelegateForFunctionPointer<NativeGrappleTargetUpdate>(entry);
        nint slot = vtable + updateSlot;
        nint callback = Marshal.GetFunctionPointerForDelegate(GrappleTargetCallback);
        if (!ReplaceGrappleTargetSlot(slot, entry, callback))
        {
            Debug.Log("AKVR native grapple target hook skipped: could not replace selector slot.");
            return;
        }
        _grappleTargetSlot = slot;
        _grappleTargetEntry = entry;
        _grappleTargetCallback = callback;
        Debug.Log("AKVR native grapple target hook active.");
    }

    private static unsafe bool ReplaceGrappleTargetSlot(nint slot, nint expected, nint replacement)
    {
        const uint readWrite = 0x04;
        if (!VirtualProtect(slot, (nuint)IntPtr.Size, readWrite, out uint previous))
            return false;
        try
        {
            return Interlocked.CompareExchange(ref *(nint*)slot, replacement, expected) == expected;
        }
        finally
        {
            VirtualProtect(slot, (nuint)IntPtr.Size, previous, out _);
        }
    }

    private static void UpdateGrappleGunTarget(nint gunPtr, float deltaTime)
    {
        if (Environment.CurrentManagedThreadId != _grappleGameThread ||
            _grapnelQueryView.HasValue ||
            _hookedGun is not { IsValid: true } gun || gun.Ptr != gunPtr ||
            !TryGetGrapnelSearchView(gun, out var gaze) ||
            _controller?.PlayerCamera is not R3rdPersonCamera { IsValid: true } camera)
        {
            _nativeGrappleTargetUpdate!(gunPtr, deltaTime);
            return;
        }

        var currentPosition = camera.CurrentCameraPosition;
        var currentRotation = camera.CurrentCameraRotation;
        var actualPosition = camera.ActualCameraPosition;
        var viewRotation = Rotator.FromDirection(gaze.Direction);
        if (WorldIndicatorCapture.Sampling)
            WorldIndicatorCapture.Record("grapple_query", gunPtr, 1,
                currentPosition, CaptureAngles(currentRotation), gaze.Position, CaptureAngles(viewRotation));

        _grapnelQueryView = gaze;
        try
        {
            // The selector reads CurrentCameraRotation and both camera positions
            // when constructing and scoring its search cones.
            camera.CurrentCameraPosition = gaze.Position;
            camera.CurrentCameraRotation = viewRotation;
            camera.ActualCameraPosition = gaze.Position;
            _nativeGrappleTargetUpdate!(gunPtr, deltaTime);
        }
        finally
        {
            _grapnelQueryView = null;
            if (camera.IsValid)
            {
                camera.CurrentCameraPosition = currentPosition;
                camera.CurrentCameraRotation = currentRotation;
                camera.ActualCameraPosition = actualPosition;
            }
        }
        if (_read != null && (_read(out _) & Trace) != 0) ++_updateCalls;
    }

    internal static void RenderGrapple(RGrappleGun gun, Canvas canvas)
    {
        if (!TryGetGrapnelSearchView(gun, out var gaze) ||
            _controller?.PlayerCamera is not R3rdPersonCamera { IsValid: true } camera)
        {
            gun.PreRender(canvas);
            return;
        }

        var stockPosition = camera.ActualCameraPosition;
        var stockRotation = camera.ActualCameraRotation;
        var viewRotation = camera.CameraCache.POV.Rotation;
        if (Vector3.Dot(viewRotation.ToDirection(), gaze.Direction) < .99999f)
            viewRotation = Rotator.FromDirection(gaze.Direction);

        // Grapple PreRender reads these separate camera fields for its
        // on-screen/overhead decision even when CameraCache is already tracked.
        WorldIndicatorCapture.Record("grapple_prerender", gun.Ptr, 1,
            stockPosition, CaptureAngles(stockRotation), gaze.Position, CaptureAngles(viewRotation));
        try
        {
            camera.ActualCameraPosition = gaze.Position;
            camera.ActualCameraRotation = viewRotation;
            gun.PreRender(canvas);
        }
        finally
        {
            if (camera.IsValid)
            {
                camera.ActualCameraPosition = stockPosition;
                camera.ActualCameraRotation = stockRotation;
            }
        }
    }

    private static void LogGrapple(Gaze gaze)
    {
        if (_pawn?.GrappleGun is not { IsValid: true } gun) return;
        bool icon = gun.bShowingGrappleIcon;
        Vector3 target = icon ? gun.GetGrappleTargetPosition() : default;
        string cone = _findCalls == 0 ? "none observed" :
            $"{_stockConePosition} Pitch={_stockConeRotation.Pitch:F1} Yaw={_stockConeRotation.Yaw:F1}";
        Debug.Log($"AKVR gaze grapple: sample={gaze.Tick}/{gaze.Generation} updateCalls={_updateCalls} findCalls={_findCalls} " +
            $"redirected={_replacedCalls} stockCone={cone} icon={icon} target={target}");
        _updateCalls = _findCalls = _replacedCalls = 0;
    }
}

[ScriptComponent]
public sealed class HeadsetGrapple : ScriptComponent<RGrappleGun>
{
    [ComponentRedirect(nameof(RGrappleGun.FindGrapplePoint))]
    private void FindGrapplePoint(float minAngle, Vector3 cameraLocation, Rotator cameraRotation,
        Vector3 playerLocation, bool zoomed) =>
        HeadsetGaze.FindGrapplePoint(Owner, minAngle, cameraLocation, cameraRotation, playerLocation, zoomed);

    [ComponentRedirect(nameof(RGrappleGun.PreRender))]
    private void PreRender(Canvas canvas) => HeadsetGaze.RenderGrapple(Owner, canvas);

    [ComponentRedirect(nameof(RGrappleGun.FireProjectile))]
    private void FireProjectile(Vector3 target) => HeadsetGaze.FireGrapnel(Owner, target);

}
