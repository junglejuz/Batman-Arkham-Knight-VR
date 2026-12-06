using System;
using System.Numerics;
using System.Runtime.InteropServices;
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

    private static ReadGaze? _read;
    private static DirectHeadTracking.ReadPose? _readDirect;
    private static readonly DirectHeadTracking _direct = new();
    private static RPlayerController? _controller;
    private static RPawnPlayerBm? _pawn;
    private static RPawnPlayerBm? _lookOwner;
    private static RGrappleGun? _hookedGun;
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
            IntPtr direct = GetProcAddress(module, "akvr_direct_head_pose_read_v1");
            if (direct != IntPtr.Zero)
                _readDirect = Marshal.GetDelegateForFunctionPointer<DirectHeadTracking.ReadPose>(direct);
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
        var horizontal = new Vector2(gaze.Direction.X, gaze.Direction.Y);
        float length = horizontal.LengthSquared();
        if (!float.IsFinite(length) || length <= .0025f || !float.IsFinite(gaze.Direction.Z)) return false;
        eye = gaze.Position;
        yaw = MathF.Atan2(horizontal.Y, horizontal.X) * (180f / MathF.PI);
        forward = Vector3.Normalize(gaze.Direction);
        return true;
    }

    public override void OnTick()
    {
        Resolve();
        if (_read == null) return;
        uint options = _read(out Gaze gaze);
        if (options == 0 || gaze.Generation == 0)
        {
            ReleaseLook();
            _direct.Release();
            BindGrapple(null);
            if (options == 0) _pawn = null;
            return;
        }

        if (_controller is not { IsValid: true })
        {
            try { _controller = Game.GetPlayerController(0); }
            catch (Exception) { ReleaseLook(); _direct.Release(); return; }
        }
        _pawn = _controller.Pawn as RPawnPlayerBm;
        bool direct = (options & DirectHead) != 0;
        if (!Eligible(_pawn,direct) || _pawn?.Mesh is not { IsValid: true } mesh)
        {
            ReleaseLook();
            _direct.Release();
            BindGrapple(null);
            return;
        }
        BindGrapple((options & (Grapple | Trace)) != 0 ? _pawn.GrappleGun : null);

        bool log = (options & Trace) != 0 && Environment.TickCount64 >= _nextPoseLog;
        bool drive = !direct && (options & Head) != 0 && !_headFault;
        if (!drive) ReleaseLook();
        if (direct) _direct.Tick(_pawn!, mesh, _readDirect, log);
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
    public override void OnUnload() => ResetPawn();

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
        if (_hookedGun == gun) return;
        if (_hookedGun is { IsValid: true } old) old.DetachScriptComponents<HeadsetGrapple>();
        _hookedGun = gun;
        _updateCalls = _findCalls = _replacedCalls = 0;
        if (gun != null) gun.AttachScriptComponent<HeadsetGrapple>();
    }

    private static bool IsPlayerGrapple(RGrappleGun gun) =>
        Eligible(_pawn) && _pawn!.GrappleGun == gun;

    internal static void FindGrapplePoint(RGrappleGun gun, float minAngle, Vector3 cameraLocation,
        Rotator cameraRotation, Vector3 playerLocation, bool zoomed)
    {
        uint options = 0;
        Gaze gaze = default;
        if (_read != null) options = _read(out gaze);
        if ((options & (Grapple | Trace)) != 0 && IsPlayerGrapple(gun))
        {
            if ((options & Trace) != 0)
            {
                ++_findCalls;
                _stockConePosition = cameraLocation;
                _stockConeRotation = cameraRotation;
            }
            if ((options & Grapple) != 0 && gaze.Generation != 0 && !zoomed)
            {
                cameraLocation = gaze.Position;
                cameraRotation = Rotator.FromDirection(gaze.Direction);
                if ((options & Trace) != 0) ++_replacedCalls;
            }
        }
        gun.FindGrapplePoint(minAngle, cameraLocation, cameraRotation, playerLocation, zoomed);
    }

    internal static void UpdateGrappleGunTarget(RGrappleGun gun, float deltaTime)
    {
        gun.UpdateGrappleGunTarget(deltaTime);
        if (_read != null && (_read(out _) & Trace) != 0 && IsPlayerGrapple(gun)) ++_updateCalls;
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

    [ComponentRedirect(nameof(RGrappleGun.UpdateGrappleGunTarget))]
    private void UpdateGrappleGunTarget(float deltaTime) =>
        HeadsetGaze.UpdateGrappleGunTarget(Owner, deltaTime);
}
