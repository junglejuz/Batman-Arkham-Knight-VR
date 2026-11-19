using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// World-tick bridge only. Never SetLocation, change collision flags, resize the
// collider, or move from OnDraw/render callbacks. Native feature defaults off.
[Script]
public sealed unsafe class RoomscaleScript : Script
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet=CharSet.Ansi, ExactSpelling=true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong Prepare(IntPtr actor,int allowed,
        float x,float y,float z,out float dx,out float dy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Complete(ulong token,IntPtr actor,float x,float y,float z);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Report(int gate,int physics);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BodyQuery(IntPtr actor,int allowed,int yaw,out int target,out float dt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BodyReport(int result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BodyObserve(IntPtr actor,float degrees,int transition,int animationsOff);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TraversalObserve(IntPtr actor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CapeObserve(IntPtr actor,CapePawnMode mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CapeObserveV2(IntPtr actor,CapePawnMode mode,int grounded);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CapeLaunchReady(IntPtr actor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CapeDiagnostic(float* hands);
    private enum CapePawnMode { Unavailable=0, OnFoot=1, CanGlide=2, Gliding=3, CanPrepare=4, EdgeLaunch=5 }
    private enum CapePhase { Idle, WaitForLeft, RightGrip, Spread, Ready, Starting, Gliding, ReleaseBoth }
    private Prepare? _prepare;
    private Complete? _complete;
    private Report? _report;
    private BodyQuery? _bodyQuery;
    private BodyReport? _bodyReport;
    private BodyObserve? _bodyObserve;
    private Version? _firstPersonGameplay;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadHeadPose(out float heading);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadMovementIntent(out float right, out float forward);
    private ReadHeadPose? _readHeadPose;
    private ReadMovementIntent? _readMovementIntent;
    private static RoomscaleScript? _locomotion;
    private float? _movementFacing;
    private float? _idleTurnFacing;
    private bool _loggedWalkingDirection;
    private bool _loggedMovementYawGuard;
    private TraversalObserve? _traversalObserve;
    private CapeObserveV2? _capeObserve;
    private Version? _capeGesturePhase;
    private CapeLaunchReady? _capeLaunchReady;
    private CapeDiagnostic? _capeDiagnostic;
    private long _nextCapeDiagnostic;
    private CapePhase _lastCapePhase;
    private IntPtr _capeLaunchPawn;
    private long _capeLaunchAt, _nextCapeEdgeCheck;
    private bool _capeRoofLaunch;
    private string _capeEdgeStatus = "waiting for armed pose";
    private string? _traversalPose;
    private RPawnPlayer? _motorPawn;
    private float _motorVelocity;
    private RAnimNode_Pose? _guardedTurnPose;
    private long _stickTurnUntil;
    private float? _lastGameplayYaw;
    private bool _loggedTurnGuard;
    private RPlayerController? _controller;
    private bool _fault;
    private long _nextResolve;
    private int _lastGate=-1;
    private long _nextGateLog;
    private long _nextBodyTrace;
    private int _bodyTraceCount;
    private float _traceActor=float.NaN,_traceMesh=float.NaN,_traceTarget=float.NaN;

    private void TraceBody(RPawnPlayer pawn,int desired,int request,int result=-1,bool syncHeading=false)
    {
        if(_bodyTraceCount>=32 || Environment.TickCount64<_nextBodyTrace) return;
        _nextBodyTrace=Environment.TickCount64+500;
        float actor=pawn.Rotation.Yaw,mesh=pawn.Mesh!=null?pawn.Mesh.GetRotation().Yaw:float.NaN;
        float target=desired*(360f/65536f);
        if(_bodyTraceCount>0 && MathF.Abs(actor-_traceActor)<1 && MathF.Abs(mesh-_traceMesh)<1 && MathF.Abs(target-_traceTarget)<1) return;
        _traceActor=actor; _traceMesh=mesh; _traceTarget=target; ++_bodyTraceCount;
        var anim=pawn.Anim;
        bool transition=anim!=null && anim.IsValid && anim.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact,out _);
        string clip="none"; float progress=0;
        if(transition && anim!.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact,out var id)) {
            clip=pawn.GetTransitionDominantAnim(id)?.GetPathName() ?? "none";
            progress=pawn.GetTransitionNormalizedTime(id);
        }
        BmSDK.Framework.Debug.Log($"AKVR body trace {_bodyTraceCount}: actor={actor:F2} meshWorld={mesh:F2} query={request} target={target:F2} result={result} transition={transition} clip={clip} progress={progress:F2} animOff={anim?.ForceAnimatedAutomaticTransitionsOff} lock={pawn.bLockDesiredRotation} controller={_controller?.Rotation.Yaw:F2} syncHeading={syncHeading}");
    }

    // Lifecycle notifications are advisory: some worlds never deliver entry.
    // Possessed pawn and native camera gates determine movement eligibility.
    public override void OnLoad() { ClearCape(); _controller=null; _fault=false; _locomotion=this; }

    public override void OnEnterMenu() { ClearCape(); BodyTick(null,false); _controller=null; }
    public override void OnEnterGame() { ClearCape(); BodyTick(null,false); _controller=null; _fault=false; }
    public override void OnUnload() { ClearCape(); BodyTick(null,false); _prepare?.Invoke(IntPtr.Zero,0,0,0,0,out _,out _); if(_locomotion==this) _locomotion=null; }
    private void Resolve()
    {
        if(_prepare!=null || Environment.TickCount64<_nextResolve) return;
        _nextResolve=Environment.TickCount64+1000;
        foreach(var name in new[]{"dinput8Hooked.dll","dinput8.dll","version.dll"}) {
            var module=GetModuleHandleW(name); if(module==IntPtr.Zero) continue;
            var version=GetProcAddress(module,"akvr_roomscale_api_version");
            if(version==IntPtr.Zero || Marshal.GetDelegateForFunctionPointer<Version>(version)()!=2) continue;
            var prepare=GetProcAddress(module,"akvr_roomscale_prepare");
            var complete=GetProcAddress(module,"akvr_roomscale_complete");
            var report=GetProcAddress(module,"akvr_roomscale_helper_report");
            if(prepare==IntPtr.Zero || complete==IntPtr.Zero || report==IntPtr.Zero) continue;
            _prepare=Marshal.GetDelegateForFunctionPointer<Prepare>(prepare);
            _complete=Marshal.GetDelegateForFunctionPointer<Complete>(complete);
            _report=Marshal.GetDelegateForFunctionPointer<Report>(report);
            var movementIntent=GetProcAddress(module,"akvr_gameplay_movement_intent");
            if(movementIntent!=IntPtr.Zero)
                _readMovementIntent=Marshal.GetDelegateForFunctionPointer<ReadMovementIntent>(movementIntent);
            var bodyVersion=GetProcAddress(module,"akvr_body_follow_api_version");
            var query=GetProcAddress(module,"akvr_body_follow_query");
            var bodyReport=GetProcAddress(module,"akvr_body_follow_report");
            var observe=GetProcAddress(module,"akvr_body_follow_observe");
            var traversalObserve=GetProcAddress(module,"akvr_fp_traversal_observe");
            var capeObserve=GetProcAddress(module,"akvr_cape_pawn_state");
            var capeObserveV2=GetProcAddress(module,"akvr_cape_pawn_state_v2");
            if (capeObserveV2 != IntPtr.Zero)
                _capeObserve=Marshal.GetDelegateForFunctionPointer<CapeObserveV2>(capeObserveV2);
            else if (capeObserve != IntPtr.Zero) {
                var legacy=Marshal.GetDelegateForFunctionPointer<CapeObserve>(capeObserve);
                _capeObserve=(actor,mode,_) => legacy(actor,mode);
            }
            var capePhase=GetProcAddress(module,"akvr_cape_gesture_phase");
            if(capePhase!=IntPtr.Zero)
                _capeGesturePhase=Marshal.GetDelegateForFunctionPointer<Version>(capePhase);
            var capeLaunch=GetProcAddress(module,"akvr_cape_launch_ready");
            var capeDiagnostic=GetProcAddress(module,"akvr_cape_input_diagnostic");
            if(capeDiagnostic!=IntPtr.Zero)
                _capeDiagnostic=Marshal.GetDelegateForFunctionPointer<CapeDiagnostic>(capeDiagnostic);
            if(capeLaunch!=IntPtr.Zero) {
                _capeLaunchReady=Marshal.GetDelegateForFunctionPointer<CapeLaunchReady>(capeLaunch);
                BmSDK.Framework.Debug.Log("AKVR cape gesture: edge launch bridge ready");
            }
            if(traversalObserve!=IntPtr.Zero)
                _traversalObserve=Marshal.GetDelegateForFunctionPointer<TraversalObserve>(traversalObserve);
            if(bodyVersion!=IntPtr.Zero && Marshal.GetDelegateForFunctionPointer<Version>(bodyVersion)()==2 && query!=IntPtr.Zero && bodyReport!=IntPtr.Zero && observe!=IntPtr.Zero) {
                _bodyQuery=Marshal.GetDelegateForFunctionPointer<BodyQuery>(query);
                _bodyReport=Marshal.GetDelegateForFunctionPointer<BodyReport>(bodyReport);
                _bodyObserve=Marshal.GetDelegateForFunctionPointer<BodyObserve>(observe);
                var firstPerson=GetProcAddress(module,"akvr_fp_tracked_prompts");
                if(firstPerson!=IntPtr.Zero)
                    _firstPersonGameplay=Marshal.GetDelegateForFunctionPointer<Version>(firstPerson);
                var headPose=GetProcAddress(module,"akvr_body_follow_heading");
                if(headPose!=IntPtr.Zero)
                    _readHeadPose=Marshal.GetDelegateForFunctionPointer<ReadHeadPose>(headPose);
            }
            BmSDK.Framework.Debug.Log("AKVR roomscale helper ready (body follow defaults off).");
            break;
        }
    }

    private void ClearCape()
    {
        _capeLaunchPawn=IntPtr.Zero;
        _capeObserve?.Invoke(IntPtr.Zero,CapePawnMode.Unavailable,0);
    }

    private void TryCapeEdgeLaunch(RPlayerController controller, RPawnPlayer pawn, long now)
    {
        if (_capeLaunchPawn == pawn.Ptr || now < _nextCapeEdgeCheck || _capeLaunchReady?.Invoke(pawn.Ptr) != 1)
            return;
        _nextCapeEdgeCheck = now + 100;
        var rail = controller.IsRailingMode();
        Vector3 direction;
        if (rail) {
            direction = controller.GetRailingJumpDirection();
        } else {
            _capeEdgeStatus = "native special move active";
            if (pawn.CurrentSpecialMove != null) return;
            float yaw = pawn.Rotation.Yaw * (MathF.PI / 180f);
            direction = new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0);
            var start = pawn.Location + direction * 80 + Vector3.UnitZ * 25;
            // Require an open path and a drop past the edge before asking the game to dive.
            _capeEdgeStatus = "path ahead blocked";
            if (!pawn.FastTrace(start, pawn.Location + Vector3.UnitZ * 25)) return;
            _capeEdgeStatus = "drop too close or roof extends ahead";
            if (!pawn.FastTrace(start - Vector3.UnitZ * 230, start)) return;
        }

        var space = controller.CheckSpaceToJump(direction, out var jumpDirection, out _);
        _capeEdgeStatus = $"native jump space={space}, direction={jumpDirection}";
        if (space != RPlayerController.JumpSpaceResult.JSR_OK ||
            !float.IsFinite(jumpDirection.LengthSquared()) || jumpDirection.LengthSquared() < .01f ||
            _capeLaunchReady?.Invoke(pawn.Ptr) != 1) return;

        _capeRoofLaunch = !rail;
        _capeEdgeStatus = "native rooftop drop check rejected";
        if (_capeRoofLaunch && !controller.CheckForDiveOffEdge(jumpDirection)) return;

        _capeLaunchPawn = pawn.Ptr;
        _capeLaunchAt = now;
        if (rail) {
            controller.JumpOffRailing(jumpDirection, false);
            _capeEdgeStatus = "native railing jump requested";
            BmSDK.Framework.Debug.Log("AKVR cape gesture: requested native railing jump");
        } else {
            controller.AllowPlayerToFallOffEdges();
            _capeEdgeStatus = "stock step off requested";
            BmSDK.Framework.Debug.Log("AKVR cape gesture: rooftop drop confirmed, starting step off");
        }
    }

    private void ObserveCape()
    {
        if (_capeObserve == null) return;
        try {
            if (_controller is not { IsValid: true, bCinematicMode: false } controller ||
                controller.Pawn is not BmSDK.BmScript.RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                pawn.Physics == Actor.EPhysics.PHYS_Driving || pawn.DrivenVehicle != null) {
                ClearCape();
                return;
            }

            var mode = CapePawnMode.OnFoot;
            var physics = pawn.Physics;
            var phase = (CapePhase)(_capeGesturePhase?.Invoke() ?? 0);
            var now = Environment.TickCount64;
            if (phase is not (CapePhase.Ready or CapePhase.Starting))
                _capeLaunchPawn = IntPtr.Zero;
            if (!pawn.IsGrappling && !pawn.IsLineLaunching && !controller.bInGlideKickPose) {
                if (pawn.bGliding && physics is Actor.EPhysics.PHYS_Falling or Actor.EPhysics.PHYS_Flying)
                    mode = CapePawnMode.Gliding;
                else if (!controller.bCapeGlideDisabled) {
                    var perch = controller.CurrentHidePoint;
                    if (physics == Actor.EPhysics.PHYS_Falling ||
                        (perch is RHidePoint_GargoyleBase or RHidePointLedgePerch &&
                         !pawn.GoingToHangFromVantagePoint && !pawn.ClimbingBackToVantagePoint && !pawn.IsHangingFromGarg()))
                        mode = CapePawnMode.CanGlide;
                    else if (physics == Actor.EPhysics.PHYS_Walking) {
                        mode = CapePawnMode.CanPrepare;
                        if (phase == CapePhase.Ready && pawn.bCanCapeGlide)
                            TryCapeEdgeLaunch(controller, pawn, now);
                        if (_capeRoofLaunch && _capeLaunchPawn == pawn.Ptr && now - _capeLaunchAt < 300)
                            mode = CapePawnMode.EdgeLaunch;
                    } else if (_capeLaunchPawn == pawn.Ptr && now - _capeLaunchAt < 750) {
                        // The stock rail hop can update physics before it reports a fall.
                        mode = CapePawnMode.CanPrepare;
                    }
                }
            }
            _capeObserve(pawn.Ptr,mode,physics == Actor.EPhysics.PHYS_Walking ? 1 : 0);
            if (_capeDiagnostic != null && now >= _nextCapeDiagnostic) {
                float* hands = stackalloc float[6];
                int flags = _capeDiagnostic(hands);
                if (flags >= 0 && (flags & 48) == 48) {
                    _nextCapeDiagnostic = now + 1000;
                    BmSDK.Framework.Debug.Log($"AKVR cape input: flags={flags:X}, phase={phase}, pawn={mode}, physics={physics}, edge={_capeEdgeStatus}, L={hands[0]:F2}/{hands[1]:F2}/{hands[2]:F2}, R={hands[3]:F2}/{hands[4]:F2}/{hands[5]:F2}");
                }
            }
            if (_capeGesturePhase != null) {
                if (phase != _lastCapePhase && phase >= CapePhase.Spread)
                    BmSDK.Framework.Debug.Log($"AKVR cape gesture: {phase}, pawn={mode}, physics={physics}, canCapeGlide={pawn.bCanCapeGlide}");
                _lastCapePhase = phase;
            }
        } catch (Exception error) {
            ClearCape();
            _capeObserve=null;
            BmSDK.Framework.Debug.Log("AKVR cape input observer stopped: "+error.Message);
        }
    }

    private static float AngleDelta(float a,float b) => MathF.IEEERemainder(a-b,360);
    private bool ObserveTraversal(RPawnPlayer? pawn)
    {
        if(_traversalObserve==null) return false;
        string? pose=null;
        try {
            if(_controller is { IsValid: true, bCinematicMode: false } &&
                pawn is { IsValid: true, Health: > 0 } && pawn.Physics!=Actor.EPhysics.PHYS_Driving) {
                if(_controller.IsRailingMode()) pose="railing balance";
                else if(pawn.GoingToHangFromVantagePoint || pawn.ClimbingBackToVantagePoint ||
                    ((pawn.Physics!=Actor.EPhysics.PHYS_Walking || _controller.CurrentHidePoint!=null) &&
                     pawn.IsHangingFromGarg())) pose="gargoyle hang";
                else if(pawn.Physics is Actor.EPhysics.PHYS_Ladder or Actor.EPhysics.PHYS_Shimmying)
                    pose="ladder or ledge";
            }
        } catch(Exception error) {
            _traversalObserve(IntPtr.Zero);
            _traversalObserve=null;
            BmSDK.Framework.Debug.Log("AKVR traversal pose query stopped: "+error.Message);
            return false;
        }
        bool firstPerson=_traversalObserve(pose!=null ? pawn!.Ptr : IntPtr.Zero)==1;
        if(pose!=_traversalPose) {
            _traversalPose=pose;
            BmSDK.Framework.Debug.Log($"AKVR traversal pose: {pose ?? "released"}");
        }
        return firstPerson && pose!=null;
    }
    private void GuardStickTurn(RAnimNode_Pose? pose)
    {
        if(_guardedTurnPose!=pose) {
            if(_guardedTurnPose is { IsValid: true } previous)
                previous.ForceAnimatedAutomaticTransitionsOff=false;
            _guardedTurnPose=null;
        }
        if(pose==null || pose.ForceAnimatedAutomaticTransitionsOff) return;
        pose.ForceAnimatedAutomaticTransitionsOff=true;
        _guardedTurnPose=pose;
        if(!_loggedTurnGuard) {
            BmSDK.Framework.Debug.Log("AKVR first-person stick turn: deferring animated automatic transitions");
            _loggedTurnGuard=true;
        }
    }

    private void ResetStickTurn()
    {
        _sprintPublish?.Invoke(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        GuardStickTurn(null);
        _stickTurnUntil=0;
        _lastGameplayYaw=null;
        _movementFacing=null;
        _idleTurnFacing=null;
    }

    private bool TryTravelHeading(float controllerYaw, out float heading)
    {
        heading = 0f;
        if (_readMovementIntent == null || _readMovementIntent(out float right, out float forward) != 1 ||
            !float.IsFinite(controllerYaw) || !float.IsFinite(right) || !float.IsFinite(forward) ||
            right * right + forward * forward < .09f) return false;
        heading = BodyFacingPolicy.TravelHeading(controllerYaw, right, forward);
        return true;
    }

    private bool OwnsNeutralStickView(RPlayerController player)
    {
        if (_controller?.Ptr != player.Ptr || _firstPersonGameplay?.Invoke() != 1 ||
            player.bCinematicMode || player.bForceCrouch || player.CurrentHidePoint != null ||
            _traversalPose != null || player.PlayerInput is not RPlayerInput { IsValid: true } input ||
            !(MathF.Abs(input.aRawRHJoyRight) <= .05f) ||
            player.Pawn is not RPawnPlayer { IsValid: true, Health: > 0 } pawn ||
            pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.bIsCrouched || pawn.CurrentSpecialMove != null ||
            pawn.IsGrappling || pawn.IsLineLaunching || pawn.bGliding || pawn.bDoingAutonmousMovement ||
            pawn.bLockDesiredRotation || pawn.bDesiredRotationSet ||
            pawn.Anim is not { IsValid: true } anim || anim.PosePlayer.FaceAtRequest.Target.Active ||
            (_capeLaunchPawn == pawn.Ptr && Environment.TickCount64 - _capeLaunchAt < 750))
            return false;
        return _movementFacing.HasValue || TryTravelHeading(player.Rotation.Yaw, out _);
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.UpdateControllerRotation))]
    private static void UpdateLocomotionControllerRotation(RPlayerController player, float dt, Vector3 movement)
    {
        var helper = _locomotion;
        bool holdYaw = helper?.OwnsNeutralStickView(player) == true;
        float yaw = player.Rotation.Yaw;
        player.UpdateControllerRotation(dt, movement);
        if (holdYaw) helper!.RestoreMovementYaw(player, yaw);
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.WalkingPlayerMovement))]
    private static void WalkWithTrackedView(RPlayerController player, float dt)
    {
        var helper = _locomotion;
        bool holdYaw = helper?.OwnsNeutralStickView(player) == true;
        float yaw = player.Rotation.Yaw;
        player.WalkingPlayerMovement(dt);
        if (holdYaw) helper!.RestoreMovementYaw(player, yaw);
    }

    private void RestoreMovementYaw(RPlayerController player, float yaw)
    {
        if (!OwnsNeutralStickView(player) || player.Rotation.Yaw == yaw) return;
        // Preserve native pitch and roll. The first-person camera adds head
        // rotation to the controller's base after this movement update.
        player.Rotation.Yaw = yaw;
        if (!_loggedMovementYawGuard)
        {
            _loggedMovementYawGuard = true;
            BmSDK.Framework.Debug.Log("AKVR first-person view: discarded native locomotion yaw with right stick neutral");
        }
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.AdjustMovementDirection))]
    private static Vector3 AdjustWalkingMovement(RPawnPlayer pawn, Vector3 direction)
    {
        Vector3 native = pawn.AdjustMovementDirection(direction);
        return _locomotion?.SteerWalk(pawn, native) ?? native;
    }

    private Vector3 SteerWalk(RPawnPlayer pawn, Vector3 native)
    {
        if (_controller is not { IsValid: true, bCinematicMode: false, bForceCrouch: false, CurrentHidePoint: null } player ||
            player.Pawn?.Ptr != pawn.Ptr || _firstPersonGameplay?.Invoke() != 1 || pawn.Health <= 0 ||
            pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.CurrentSpecialMove != null ||
            pawn.bIsCrouched || pawn.bLockDesiredRotation || pawn.bDesiredRotationSet || pawn.bDoingAutonmousMovement ||
            pawn.IsGrappling || pawn.bGliding || pawn.IsLineLaunching || _traversalPose != null ||
            (_capeLaunchPawn == pawn.Ptr && Environment.TickCount64 - _capeLaunchAt < 750) ||
            player.IsActuallyRunning() || pawn.Anim is not { IsValid: true } anim ||
            anim.PosePlayer.FaceAtRequest.Target.Active || anim.IsInAnyTransition(RAnimUtil.EFuzziness.FUZZ_Exact) ||
            !TryTravelHeading(player.Rotation.Yaw, out float heading)) return native;
        Vector3 aligned = BodyFacingPolicy.AlignTravel(native, heading);
        if (!_loggedWalkingDirection && (aligned.X != native.X || aligned.Y != native.Y))
        {
            _loggedWalkingDirection = true;
            BmSDK.Framework.Debug.Log("AKVR walk: retained VR travel applied at AdjustMovementDirection");
        }
        return aligned;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SprintPublish(IntPtr pawn, IntPtr mesh, IntPtr controller);
    private SprintPublish? _sprintPublish;
    private Version? _sprintState;
    private Version? _sprintRootMode;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SprintDiagnostics([Out, MarshalAs(UnmanagedType.LPArray, SizeConst=9)] int[] values);
    private SprintDiagnostics? _sprintDiagnostics;
    private readonly int[] _sprintCounters=new int[9];
    private long _nextSprintDiagnostic;
    private int _sprintDiagnosticCount;
    private long _sprintResolveAt;
    private int _lastSprintState;

    private void PublishSprint(RPawnPlayer? pawn, bool allowed)
    {
        long now = Environment.TickCount64;
        if (_sprintPublish == null && now >= _sprintResolveAt)
        {
            _sprintResolveAt = now + 1000;
            var module = GetModuleHandleW("AkvrSprintSteering.asi");
            if (module != IntPtr.Zero)
            {
                var publish = GetProcAddress(module, "akvr_sprint_physics_publish");
                var state = GetProcAddress(module, "akvr_sprint_physics_state");
                var mode = GetProcAddress(module, "akvr_sprint_physics_root_mode");
                var diagnostics = GetProcAddress(module, "akvr_sprint_physics_diagnostics");
                if (publish != IntPtr.Zero && state != IntPtr.Zero && mode != IntPtr.Zero)
                {
                    _sprintPublish = Marshal.GetDelegateForFunctionPointer<SprintPublish>(publish);
                    _sprintState = Marshal.GetDelegateForFunctionPointer<Version>(state);
                    _sprintRootMode = Marshal.GetDelegateForFunctionPointer<Version>(mode);
                    if (diagnostics != IntPtr.Zero)
                        _sprintDiagnostics = Marshal.GetDelegateForFunctionPointer<SprintDiagnostics>(diagnostics);
                }
            }
        }
        if (_sprintPublish == null) return;
        bool eligible = allowed && pawn is { IsValid: true, Health: > 0, bIsCrouched: false,
            bLockDesiredRotation: false, bDesiredRotationSet: false, bDoingAutonmousMovement: false } &&
            pawn.CurrentSpecialMove == null &&
            _controller is { IsValid: true, bCinematicMode: false, bForceCrouch: false, CurrentHidePoint: null } &&
            _controller.Pawn?.Ptr == pawn.Ptr && _firstPersonGameplay?.Invoke() == 1 &&
            !(_capeLaunchPawn == pawn.Ptr && now - _capeLaunchAt < 750) &&
            _controller.IsActuallyRunning() && pawn.Mesh is { IsValid: true } &&
            pawn.Anim is { IsValid: true } anim && !anim.PosePlayer.FaceAtRequest.Target.Active &&
            !anim.IsInAnyTransition(RAnimUtil.EFuzziness.FUZZ_Exact);
        _sprintPublish(eligible ? pawn!.Ptr : IntPtr.Zero,
            eligible ? pawn!.Mesh.Ptr : IntPtr.Zero, eligible ? _controller!.Ptr : IntPtr.Zero);
        int stateNow = _sprintState!();
        if (stateNow != _lastSprintState)
        {
            _lastSprintState = stateNow;
            BmSDK.Framework.Debug.Log($"AKVR sprint SetVelocity state={stateNow} rootMode={_sprintRootMode!()} (1=CalcVelocity hook ready, 2=direction corrected before native movement)");
        }
        if (pawn is { IsValid: true } && _sprintDiagnostics != null && now >= _nextSprintDiagnostic &&
            _sprintDiagnosticCount < 20 && _controller?.IsActuallyRunning() == true)
        {
            _nextSprintDiagnostic=now+500;
            ++_sprintDiagnosticCount;
            _sprintDiagnostics(_sprintCounters);
            BmSDK.Framework.Debug.Log($"AKVR sprint gates eligible={eligible} desiredRotation={pawn.bDesiredRotationSet} autonomous={pawn.bDoingAutonmousMovement} calls/published/matched/owner/input/mode/corrected/root/previous={string.Join(',',_sprintCounters)}");
        }
    }
    private void BodyTick(RPawnPlayer? pawn,bool allowed)
    {
        if(_bodyQuery==null) return;
        try {
            if(_motorPawn!=pawn) { _motorPawn=pawn; _motorVelocity=0; ResetStickTurn(); }
            if(!allowed || pawn==null) { ResetStickTurn(); _bodyQuery(IntPtr.Zero,0,0,out _,out _); _bodyObserve?.Invoke(IntPtr.Zero,0,0,0); _motorVelocity=0; return; }
            int actual=(int)MathF.Round(pawn.Rotation.Yaw*(65536f/360f));
            int request=_bodyQuery(pawn.Ptr,1,actual,out int desired,out float dt);
            if(request==0) { ResetStickTurn(); _bodyObserve?.Invoke(IntPtr.Zero,0,0,0); _motorVelocity=0; return; }
            var anim=pawn.Anim;
            if(anim==null || !anim.IsValid) { ResetStickTurn(); _bodyReport?.Invoke(0); _motorVelocity=0; return; }
            var current=anim.PosePlayer.FaceAtRequest.Target;
            bool scriptedFacing=pawn.bLockDesiredRotation || pawn.bDesiredRotationSet || current.Active;
            const int MatchStickYaw = 3;
            long now=Environment.TickCount64;
            bool syncHeading=false;
            bool movingView=false;
            float viewHeading=0;
            float controlYaw=0;
            bool groundedLowPose=pawn.Physics==Actor.EPhysics.PHYS_Walking &&
                (pawn.bIsCrouched || _controller?.bForceCrouch==true || _traversalPose=="railing balance");
            if(!scriptedFacing && _firstPersonGameplay?.Invoke()==1 &&
                _controller is { } controller &&
                (controller.CurrentHidePoint==null || groundedLowPose) &&
                float.IsFinite(controlYaw=controller.Rotation.Yaw)) {
                // The game's controller yaw also captures turns below the
                // XInput deadzone. HMD free look does not change this yaw.
                float yawStep=_lastGameplayYaw is float prior ? AngleDelta(controlYaw,prior) : 0f;
                _lastGameplayYaw=controlYaw;
                Vector3 movement=pawn.Velocity;
                if (groundedLowPose)
                {
                    if (request==MatchStickYaw || MathF.Abs(yawStep)>.02f) _stickTurnUntil=now+350;
                    syncHeading=now<_stickTurnUntil;
                    movingView=_readHeadPose?.Invoke(out viewHeading)==1;
                    _movementFacing=null;
                    _idleTurnFacing=null;
                }
                else
                {
                    float speedSquared=movement.X*movement.X+movement.Y*movement.Y;
                    bool deliberateTurn=request==MatchStickYaw ||
                        (controller.PlayerInput is RPlayerInput { IsValid:true } input && MathF.Abs(input.aRawRHJoyRight)>.08f);
                    _stickTurnUntil=0;
                    if (TryTravelHeading(controlYaw, out _))
                    {
                        // Stick direction steers travel. The torso faces the
                        // headset during forward, lateral and backward movement.
                        if (_readHeadPose!=null && _readHeadPose(out float headset)==1 && float.IsFinite(headset))
                            _movementFacing=headset;
                        else _movementFacing=controlYaw;
                    }
                    else
                    {
                        _movementFacing=BodyFacingPolicy.BrakingHeading(_movementFacing,speedSquared);
                        if (deliberateTurn && _movementFacing.HasValue) _movementFacing+=yawStep;
                    }
                    movingView=_movementFacing.HasValue;
                    viewHeading=_movementFacing.GetValueOrDefault();
                    syncHeading=deliberateTurn && !movingView;
                    _idleTurnFacing=syncHeading ? (_idleTurnFacing ?? pawn.Rotation.Yaw)+yawStep : null;
                    if (_idleTurnFacing.HasValue) controlYaw=_idleTurnFacing.Value;
                }
                GuardStickTurn(syncHeading || movingView ? anim : null);
            } else ResetStickTurn();
            bool transition=anim.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact,out _);
            _bodyObserve?.Invoke(pawn.Ptr,pawn.Rotation.Yaw,transition?1:0,anim.ForceAnimatedAutomaticTransitionsOff?1:0);
            if(scriptedFacing || transition) {
                _motorVelocity=0;
                _bodyReport?.Invoke(2); TraceBody(pawn,desired,request,2,syncHeading); return;
            }
            float goal=syncHeading ? controlYaw : desired*(360f/65536f);
            if (movingView) goal=MathF.IEEERemainder(viewHeading,360f);
            if(!movingView && !syncHeading && request==2 && desired==actual) {
                _motorVelocity=0;
                return;
            }
            float before=pawn.Rotation.Yaw;
            bool matchHeading=movingView || syncHeading || (groundedLowPose && request==MatchStickYaw);
            if(matchHeading) _motorVelocity=0;
            float next=matchHeading
                ? (groundedLowPose ? goal : BodyFacingPolicy.Track(before,goal,dt))
                : BodyFacingPolicy.Step(before,goal,dt,ref _motorVelocity);
            int result=0;
            if(MathF.Abs(AngleDelta(next,before))>.0001f) {
                pawn.SetYawRadians(next*(MathF.PI/180));
                float after=pawn.Rotation.Yaw;
                result=MathF.Abs(AngleDelta(after,before))>.0001f && MathF.Abs(AngleDelta(after,next))<.02f?1:0;
                _bodyReport?.Invoke(result);
            }
            _bodyObserve?.Invoke(pawn.Ptr,pawn.Rotation.Yaw,transition?1:0,anim.ForceAnimatedAutomaticTransitionsOff?1:0);
            TraceBody(pawn,matchHeading ? (int)MathF.Round(goal*(65536f/360f)) : desired,request,result,syncHeading);
        } catch(Exception error) {
            ResetStickTurn();
            _bodyReport?.Invoke(-1);
            _bodyObserve?.Invoke(IntPtr.Zero,0,0,0);
            _motorVelocity=0;
            BmSDK.Framework.Debug.Log("AKVR body yaw stopped after error: "+error.Message);
        }
    }
    private void State(int gate,int physics=-1)
    {
        _report?.Invoke(gate,physics);
        if(gate==_lastGate || Environment.TickCount64<_nextGateLog) return;
        _lastGate=gate; _nextGateLog=Environment.TickCount64+1000;
        BmSDK.Framework.Debug.Log($"AKVR roomscale gate={gate}, physics={physics}, controller={_controller?.GetType().Name ?? "none"}");
    }
    public override void OnTick()
    {
        Resolve(); if(_prepare==null) return;
        // No local player during menu/loading is temporary, not a movement
        // fault. SDK GetPlayerController throws if the viewport is not ready.
        if(_controller==null || !_controller.IsValid) {
            try { _controller=Game.GetPlayerController(0); }
            catch(Exception) {
                ClearCape(); _controller=null; BodyTick(null,false); State(3); _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return;
            }
        }
        ObserveCape();
        if(_fault) { BodyTick(null,false); State(2); _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return; }
        try {
            var pawn=_controller?.Pawn as RPawnPlayer;
            int gate=_controller==null || !_controller.IsValid ? 3 : pawn==null || !pawn.IsValid ? 4 :
                _controller.bCinematicMode ? 5 : pawn.Physics!=Actor.EPhysics.PHYS_Walking ? 6 : pawn.Health<=0 ? 7 :
                pawn.CurrentSpecialMove!=null ? 8 : pawn.CollisionComponent==null ? 9 : !pawn.bCollideActors ? 10 :
                !pawn.bBlockActors ? 11 : !pawn.bCollideWorld ? 12 : 0;
            if(gate==0 && pawn!.Base is Actor platform && platform.IsValid && platform.Physics!=Actor.EPhysics.PHYS_None) gate=13;
            if(ObserveTraversal(pawn) && gate==0) gate=14;
            State(gate,pawn!=null && pawn.IsValid?(int)pawn.Physics:-1);
            // Railing balance keeps roomscale translation gated, but grounded
            // first-person facing can still follow the headset.
            bool groundedRailing=gate==14 && _traversalPose=="railing balance";
            BodyTick(pawn,gate==0 || groundedRailing);
            PublishSprint(pawn,gate==0);
            if(gate!=0) { _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return; }
            var before=pawn!.Location;
            var token=_prepare(pawn.Ptr,1,before.X,before.Y,before.Z,out float dx,out float dy);
            if(token==0) return;
            if(!float.IsFinite(dx)||!float.IsFinite(dy)) throw new InvalidOperationException("Invalid roomscale command");
            // Use the installed SDK's public wrapper. It stack-allocates the
            // parameter block and caches managed UObject wrappers by pointer.
            pawn.Move(new Vector3(dx,dy,0));
            // Move can be partially blocked. Measure actual actor translation;
            // never consume the unaccepted portion of the requested movement.
            var after=pawn.Location;
            if(_complete!(token,pawn.Ptr,after.X,after.Y,after.Z)==0) { _fault=true; State(2); }
        } catch(Exception error) {
            _fault=true; _prepare(IntPtr.Zero,-1,0,0,0,out _,out _);
            State(2);
            BmSDK.Framework.Debug.Log("AKVR roomscale helper stopped after error: "+error.Message);
        }
    }
}
