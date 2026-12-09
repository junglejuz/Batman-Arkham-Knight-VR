using System;
using System.Buffers.Binary;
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
    internal static bool TracksGrappleBody(nint pawn) => _grappleBodyActive?.Invoke(pawn) == 1;    private static readonly DirectHeadTracking _direct = new();
    private static RPlayerController? _controller;
    private static RPawnPlayer? _pawn;
    private static RPawnPlayer? _lookOwner;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ReadGrapnelPress();
    private static ReadGrapnelPress? _readGrapnelPress;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AcceptGrapnel(nint pawn, uint shot, int sourceRail);
    private static AcceptGrapnel? _acceptGrapnel;
    private static uint _grapnelShot;
    private static nint _acceptedGrapnelPawn;
    private static long _acceptedGrapnelAt;
    private static bool _acceptedGrapnelFromRail;
    internal static uint GrapnelShot => _grapnelShot;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int ReadProcessMemory(nint process, nint address, [Out] byte[] buffer,
        nuint size, out nuint bytesRead);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadFirstPerson();
    private static ReadFirstPerson? _firstPerson;
    private static ReadFirstPerson? _firstPersonHead;
    private static nint _grapnelRailPawn;
    private static long _grapnelRailAt;
    private static nint _lastGrapnelFirstPersonPawn;
    private static long _lastGrapnelFirstPersonAt;
    private static bool _reportedNativeGrapnel;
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
            var firstPerson = GetProcAddress(module, "akvr_fp_tracked_prompts");
            if (firstPerson != IntPtr.Zero)
                _firstPerson = Marshal.GetDelegateForFunctionPointer<ReadFirstPerson>(firstPerson);
            var firstPersonHead = GetProcAddress(module, "akvr_fp_head_hide_active");
            if (firstPersonHead != IntPtr.Zero)
                _firstPersonHead = Marshal.GetDelegateForFunctionPointer<ReadFirstPerson>(firstPersonHead);
            var press = GetProcAddress(module, "akvr_fp_grapple_press_tick");
            if (press != IntPtr.Zero)
                _readGrapnelPress = Marshal.GetDelegateForFunctionPointer<ReadGrapnelPress>(press);
            var accepted = GetProcAddress(module, "akvr_fp_grapple_accepted");
            if (accepted != IntPtr.Zero)
                _acceptGrapnel = Marshal.GetDelegateForFunctionPointer<AcceptGrapnel>(accepted);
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

    private static bool Eligible(RPawnPlayer? pawn, bool direct = false) =>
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
        if (_controller.Pawn is RPawnPlayerFPS fps)
        {
            BindGrapple(null);
            ReleaseLook();
            _pawn = null;
            if ((options & DirectHead) != 0 && gaze.Generation != 0 && fps.IsValid && fps.Health > 0 &&
                !_controller.bCinematicMode && fps.CurrentSpecialMove == null && fps.Mesh is { IsValid: true } fpsMesh)
                _direct.Tick(fps, fpsMesh, _readDirect, false, false, false);
            else _direct.Release();
            return;
        }
        _pawn = _controller.Pawn as RPawnPlayer;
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
        bool grapple = localPawn && (TracksGrappleBody(_pawn!.Ptr) ||
            ((_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1) && RoomscaleScript.IsGrappleMantle(_pawn!)));
        if (localPawn && (_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1 || grapple))
        {
            _lastGrapnelFirstPersonPawn = _pawn!.Ptr;
            _lastGrapnelFirstPersonAt = Environment.TickCount64;
        }
        if (localPawn && _controller.IsRailingMode())
        {
            _grapnelRailPawn = _pawn!.Ptr;
            _grapnelRailAt = Environment.TickCount64;
        }
        if (options == 0 || gaze.Generation == 0)
        {
            ReleaseLook();
            _direct.Release();
            return;
        }

        bool direct = (options & DirectHead) != 0;
        grapple &= direct;
        bool railExit = direct && localPawn && _railExitActive?.Invoke(_pawn!.Ptr) == 1;
        if ((!grapple && !railExit && !(direct && EnemyGlideKick.Owns(_pawn)) && !Eligible(_pawn,direct)) || _pawn?.Mesh is not { IsValid: true } mesh)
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
        _lastGrapnelFirstPersonPawn = 0;
        _lastGrapnelFirstPersonAt = 0;
        _acceptedGrapnelPawn = 0;
        _acceptedGrapnelAt = 0;
        _acceptedGrapnelFromRail = false;
    }

    private static void BindGrapple(RGrappleGun? gun)
    {
        if (gun is not { IsValid: true }) gun = null;
        if (gun != null && !_triedGrappleTargetHook && TryGetGrapnelSearchView(gun, out _))
            BindNativeGrappleTargetUpdate(gun);
        if (_hookedGun == gun) return;
        if (_hookedGun is { IsValid: true } old) old.DetachScriptComponents<HeadsetGrapple>();
        _hookedGun = gun;
        _grapnelRailPawn = 0;
        _grapnelRailAt = 0;
        _updateCalls = _findCalls = _replacedCalls = 0;
        if (gun != null) gun.AttachScriptComponent<HeadsetGrapple>();
    }

    private static bool SawSourceRail(RPawnPlayer pawn) =>
        _grapnelRailPawn == pawn.Ptr && Environment.TickCount64 - _grapnelRailAt is >= 0 and < 300;

    internal static bool AcceptedRailGrapnel(RPawnPlayer pawn) =>
        _acceptedGrapnelFromRail && _acceptedGrapnelPawn == pawn.Ptr &&
        Environment.TickCount64 - _acceptedGrapnelAt is >= 0 and < 1600;

    internal static bool IsStartingGrapnelFromRail(RPawnPlayer pawn) =>
        (SawSourceRail(pawn) || AcceptedRailGrapnel(pawn)) && IsTrackedGrapnelLaunch(pawn);

    internal static bool OwnsRailGrapnel(RPawnPlayer pawn) =>
        IsTrackedGrapnelLaunch(pawn) || TracksGrappleBody(pawn.Ptr) ||
        RoomscaleScript.IsReturningFromGrapple(pawn);

    [Redirect(typeof(RSpecialMoveInstance_FireGrapple), nameof(RSpecialMoveInstance_FireGrapple.TriggerSpecialMove))]
    private static unsafe void TriggerNativeGrapnel(RSpecialMoveInstance_FireGrapple move,
        REnvironmentCheckTicker.FEnvironmentSpecialMoveLocator location)
    {
        if (move.PlayerPawn is not { IsValid: true, GrappleGun: { IsValid: true } gun } pawn ||
            _pawn?.Ptr != pawn.Ptr || !IsGrapnelTransition(gun))
        {
            move.TriggerSpecialMove(location);
            return;
        }

        bool sourceRail = SawSourceRail(pawn) || _controller?.IsRailingMode() == true;
        byte* branch = FindNativeGrapnelBranch();
        if (branch == null)
        {
            if (!_reportedNativeGrapnel)
            {
                _reportedNativeGrapnel = true;
                Debug.Log("AKVR native grapple: bounded stock bytecode signature rejected.");
            }
            move.TriggerSpecialMove(location);
            NoticeAcceptedGrapnel(move, pawn, gun, sourceRail);
            return;
        }

        // Both jump opcodes use the same destination. The stock else block
        // assigns true (EX_True, 0x27). Make that one assignment false so
        // the native pose, attachment and projectile all use the right side.
        byte* mirrorLiteral = branch + 54;
        *mirrorLiteral = 0x28;
        *branch = 0x06;
        try
        {
            move.TriggerSpecialMove(location);
        }
        finally
        {
            *branch = 0x07;
            *mirrorLiteral = 0x27;
        }
        NoticeAcceptedGrapnel(move, pawn, gun, sourceRail);
        GadgetPoseOverride.Seen("Grapnel.NativeTrigger", $"shot={_grapnelShot} mirrored={move.Mirrored} running={move.bRunning}");
    }

    private static void NoticeAcceptedGrapnel(RSpecialMoveInstance_FireGrapple move, RPawnPlayer pawn,
        RGrappleGun gun, bool sourceRail)
    {
        if (!move.IsValid || !pawn.IsValid || !gun.IsValid ||
            !(pawn.IsGrappling || pawn.CurrentSpecialMove == move || gun.bPreFire))
            return;
        if (++_grapnelShot == 0) ++_grapnelShot;
        _acceptedGrapnelPawn = pawn.Ptr;
        _acceptedGrapnelAt = Environment.TickCount64;
        _acceptedGrapnelFromRail = sourceRail;
        _acceptGrapnel?.Invoke(pawn.Ptr, _grapnelShot, sourceRail ? 1 : 0);
        WorldIndicatorCapture.Record("grapple_accept", pawn.Ptr, _grapnelShot, pawn.Location, pawn.Velocity,
            new Vector3(sourceRail ? 1 : 0, move.Mirrored ? 1 : 0, move.bRunning ? 1 : 0));
    }

    private static unsafe byte* FindNativeGrapnelBranch()
    {
        // CallFunction loads FFrame.Code from UFunction+0x6c. The verified
        // unmirrored branch ends at 0x478 in the loaded eight-byte layout.
        const int stockBranch = 0x441;
        const int stockWindow = 0x479;
        try
        {
            var function = GameObject.StaticFindObjectChecked<Function>(Function.StaticClass(), null,
                "BmGame.RSpecialMoveInstance_FireGrapple.TriggerSpecialMove", true);
            nint code = Marshal.ReadIntPtr(function.Ptr, 0x6c);
            if (code == 0) return null;
            var bytes = new byte[stockWindow];
            if (ReadProcessMemory(-1, code, bytes, stockWindow, out var read) == 0 || read != stockWindow)
                return null;
            return FindNativeGrapnelBranch(bytes) == stockBranch ? (byte*)code + stockBranch : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    internal static int FindNativeGrapnelBranch(ReadOnlySpan<byte> code)
    {
        // Match both assignments to the same property and both jump destinations.
        // Use the loaded operands directly instead of resolving UProperty names
        // through StaticFindObject, which can omit inline script properties.
        int found = -1;
        for (int width = 4; width <= 8; width += 4)
        {
            int setTrue = 5 + width;
            int compare = setTrue + 3 + width;
            int zero = compare + 2 + width;
            int skipElse = zero + 6;
            int setFalse = skipElse + 3;
            int branchSize = setFalse + 4 + width;
            for (int i = 0; i <= code.Length - branchSize && i <= ushort.MaxValue - branchSize; ++i)
            {
                var branch = code.Slice(i, branchSize);
                if (branch[0] != 0x07 || branch[3] != 0x2d || branch[4] != 0x01 ||
                    !IsBoolAssignment(branch[setTrue..]) || branch[compare] != 0xb0 || branch[compare + 1] != 0x01 ||
                    branch[zero] != 0x1e || BinaryPrimitives.ReadUInt32LittleEndian(branch[(zero + 1)..]) != 0 ||
                    branch[zero + 5] != 0x16 || branch[skipElse] != 0x06 ||
                    !IsBoolAssignment(branch[setFalse..]) || branch[^1] != 0x27)
                    continue;

                var running = branch.Slice(5, width);
                var mirrored = branch.Slice(setTrue + 3, width);
                var yaw = branch.Slice(compare + 2, width);
                if (BinaryPrimitives.ReadUInt16LittleEndian(branch[1..]) != i + setFalse ||
                    BinaryPrimitives.ReadUInt16LittleEndian(branch[(skipElse + 1)..]) != i + branchSize ||
                    !mirrored.SequenceEqual(branch.Slice(setFalse + 3, width)) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(mirrored) == 0 ||
                    running.SequenceEqual(mirrored) || yaw.SequenceEqual(mirrored) || running.SequenceEqual(yaw))
                    continue;

                if (found >= 0) return -1;
                found = i;
            }
        }
        return found;
    }

    private static bool IsBoolAssignment(ReadOnlySpan<byte> code) =>
        code[0] == 0x14 && code[1] == 0x2d && code[2] == 0x01;

    private static bool RecentlyFirstPerson(RPawnPlayer pawn) =>
        _lastGrapnelFirstPersonPawn == pawn.Ptr &&
        Environment.TickCount64 - _lastGrapnelFirstPersonAt is >= 0 and <= 250;

    internal static bool IsTrackedGrapnelLaunch(RPawnPlayer pawn)
    {
        if (_pawn?.Ptr != pawn.Ptr || pawn.GrappleGun is not { IsValid: true } gun || !IsGrapnelTransition(gun))
            return false;

        if (pawn.IsGrappling ||
            pawn.CurrentSpecialMove is RSpecialMoveInstance_FireGrapple or RSpecialMoveInstance_VantageGrapple ||
            (_acceptedGrapnelPawn == pawn.Ptr && Environment.TickCount64 - _acceptedGrapnelAt is >= 0 and < 180 &&
             gun.bPreFire))
            return true;

        // Input can precede the move and the camera classification on a rail launch.
        if (pawn.CurrentSpecialMove != null && pawn.CurrentSpecialMove is not RSpecialMoveInstance_DiveOverRailing &&
            (_grapnelRailPawn != pawn.Ptr || Environment.TickCount64 - _grapnelRailAt is < 0 or > 300))
            return false;
        ulong now = (ulong)Environment.TickCount64;
        ulong press = _readGrapnelPress?.Invoke() ?? 0;
        return press != 0 && now >= press && now - press <= 180;
    }

    private static bool IsLocalGrapnel(RGrappleGun gun) =>
        _controller is { IsValid: true, bCinematicMode: false } controller &&
        _pawn is { IsValid: true, Health: > 0 } pawn && controller.Pawn == pawn && pawn.GrappleGun == gun;

    private static bool IsPlayerGrapple(RGrappleGun gun) =>
        IsLocalGrapnel(gun) && (_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1 ||
            TracksGrappleBody(_pawn!.Ptr));

    private static bool IsGrapnelTransition(RGrappleGun gun) =>
        IsLocalGrapnel(gun) && (_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1 ||
            TracksGrappleBody(_pawn!.Ptr) || RecentlyFirstPerson(_pawn!));

    [Redirect(typeof(RHudModuleTargets), nameof(RHudModuleTargets.SetFocusDetail))]
    private static void SetWorldFocusDetail(RHudModuleTargets hud)
    {
        if ((_firstPerson?.Invoke() == 1 || _firstPersonHead?.Invoke() == 1) &&
            _controller is { IsValid: true, bCinematicMode: false, Pawn: RPawnPlayer { IsValid: true, Health: > 0 } pawn } &&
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

}
