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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TraversalObserveV2(IntPtr actor,int flags);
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadMovementStick(out float right, out float forward, out uint clicks);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FlagReport(int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void WorldReset();
    private ReadHeadPose? _readHeadPose;
    private ReadHeadPose? _readViewBaseYaw;
    private ReadMovementIntent? _readMovementIntent;
    private ReadMovementStick? _readRailStick;
    private nint _railDropPawn;
    private long _railDropSince, _railDropLastSample;
    private Vector3 _railDropDirection;
    private bool _railDropIssued;
    private long _nextRailDropLog;
    private bool _hardLandingObserved;
    private nint _landingPawn;
    private long _lastFastFall;
    private float _fallTop = float.NaN;
    private RAnimUtil_PosePlayer.FTransitionId? _landingTransition;
    private long _landingReleaseAt, _landingUprightSince, _nextStandingHeadSample;
    private float _standingHeadHeight = float.NaN;
    private FName? _landingHeadBone;
    private static nint _landingPosePawn;
    private static long _landingPoseSampleAt;
    private const int GrappleArrivalFlag = 1024;
    private const int GrappleMantleFlag = 4096;
    private nint _grappleArrivalOwner;
    private long _lastGrapplePull, _lastGrappleArrival;
    private static nint _trackedGrappleArrivalPawn;
    private static long _trackedGrappleArrivalAt;

    internal static bool IsFollowingLanding(RPawnPlayer pawn) =>
        _landingPosePawn == pawn.Ptr && Environment.TickCount64 - _landingPoseSampleAt < 100;

    internal static bool IsGrappleMantle(RPawnPlayer pawn)
    {
        if (pawn.CurrentSpecialMove is not RSpecialMoveInstance_RelativeAnimMove
            { Config: { IsValid: true } config })
            return false;
        // Grapple_End_Climb_Flat owns the relative move config. Rail arrivals
        // and ordinary vaults use other configs on the same native move class.
        var parent = config.Outer;
        return parent is { IsValid: true } &&
            parent.Name.ToString().StartsWith("Grapple_End_Climb_", StringComparison.Ordinal) &&
            parent.Outer?.Name.ToString() == "GrappleGun";
    }

    internal static bool IsReturningFromGrapple(RPawnPlayer pawn) =>
        _trackedGrappleArrivalPawn == pawn.Ptr &&
        Environment.TickCount64 - _trackedGrappleArrivalAt is >= 0 and < 100;
    private FlagReport? _reportFrontend;
    private FlagReport? _reportChallengeDefer;
    private WorldReset? _worldReset;
    private bool _challengeCombatStarted;
    private IntPtr _challengePawnPtr;
    private Vector3 _challengeSpawnPos;
    private bool _challengeHaveSpawn;
    private bool _lastChallengeDefer;
    private int _challengeRound = -1;
    private long _challengeOutOfCombatSince;
    private float? _movementFacing;
    private bool _ownDesiredRotation;
    private IntPtr _patchedPoseStancesPawn;
    private IntPtr _hookedCombatController;
    private long _nextCombatWalkDiagAt;
    private int _combatWalkDiagCount;
    private IntPtr _lastPoseWeaponPtr;
    private IntPtr _lastCombatPoseConfigPtr;
    private string? _lastIdleStanceSeen;
    private readonly System.Collections.Generic.HashSet<IntPtr> _patchedPoseConfigs = new();
    private long _lastGroundedBodyAt;
    private bool _fpCoverDisabled;
    private long _nextCoverDisableAt;

    private void UpdateFirstPersonCover(RPawnPlayer? pawn, long now)
    {
        bool disableCover = _controller is { IsValid: true, bCinematicMode: false } &&
            _firstPersonGameplay?.Invoke() == 1 &&
            pawn is { IsValid: true, Health: > 0 } &&
            pawn.Physics == Actor.EPhysics.PHYS_Walking;
        if (disableCover)
        {
            var ctrl = _controller!;
            if (!ctrl.bDisableUseCover) ctrl.bDisableUseCover = true;
            if (ctrl.InSoftCover) ctrl.InSoftCover = false;
            if (!_fpCoverDisabled || now >= _nextCoverDisableAt)
            {
                _nextCoverDisableAt = now + 400;
                ctrl.DisableCover(1.0f);
            }
            _fpCoverDisabled = true;
        }
        else if (_fpCoverDisabled)
        {
            if (_controller is { IsValid: true } ctrl)
            {
                ctrl.bDisableUseCover = false;
                ctrl.EnableCover();
            }
            _fpCoverDisabled = false;
        }
    }
    private float? _standingFacing;
    private float? _appliedStandingFacing;
    private long _stopFacingUntil;
    private float? _crouchFacing;
    private bool? _lastFacingTravel, _lastFacingAim;
    private long _nextFacingOwnershipLog;
    private int _facingOwnershipLogs;
    private long _nextRailBodyLog;
    private TraversalObserveV2? _traversalObserve;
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

    private void ResetChallengeState()
    {
        _challengeCombatStarted = false;
        _challengePawnPtr = IntPtr.Zero;
        _challengeHaveSpawn = false;
        _lastChallengeDefer = false;
        _challengeRound = -1;
        _challengeOutOfCombatSince = 0;
    }

    private static int CountLivingHostiles(RBMCombatManager? manager)
    {
        if (manager is not { IsValid: true }) return -1;
        try
        {
            var list = manager.UniqueCombatantList;
            int count = 0;
            for (int i = 0; i < list.Count; ++i)
            {
                var enemy = list[i].Pawn;
                if (enemy is RPawnVillain { IsValid: true, bDeleteMe: false, Health: > 0, bHostile: true } v &&
                    !v.IsIncapacitated())
                    ++count;
            }
            return count;
        }
        catch (Exception) { return -1; }
    }

    private void UpdateWorldAndChallengeState(RPlayerController? controller, RPawnPlayer? pawn)
    {
        try
        {
            var world = Game.GetWorldInfo();
            if (world is not { IsValid: true } || world.Game is not RGameInfo { IsValid: true } game)
                return;

            if (game.IsFrontend())
            {
                _reportFrontend?.Invoke(1);
                if (_lastChallengeDefer) _reportChallengeDefer?.Invoke(0);
                ResetChallengeState();
                return;
            }

            _reportFrontend?.Invoke(0);

            bool isCombatChallenge = false;
            int currentRound = -1;
            if (game.IsChallengeMode() && game.ChallengeManager is { IsValid: true } cm)
            {
                int cid = cm.GetCurrentChallengeId();
                var group = cm.GetFrontendGroupByID(cid);
                isCombatChallenge = group == RGameInfo.EChallengeFrontendGroup.ECFrontendGroup_Combat &&
                    pawn is { IsValid: true, DrivenVehicle: null };
                if (isCombatChallenge) currentRound = cm.GetCurrentRound();
            }

            if (!isCombatChallenge)
            {
                if (_lastChallengeDefer || _challengeCombatStarted)
                {
                    _reportChallengeDefer?.Invoke(0);
                    ResetChallengeState();
                }
                return;
            }

            if (pawn!.Ptr != _challengePawnPtr || (_challengeRound >= 0 && currentRound != _challengeRound))
            {
                if (_challengeRound >= 0 && currentRound != _challengeRound)
                    BmSDK.Framework.Debug.Log($"AKVR combat challenge: round {_challengeRound}->{currentRound}, returning to third person with head visible");
                _challengePawnPtr = pawn.Ptr;
                _challengeRound = currentRound;
                _challengeCombatStarted = false;
                _challengeHaveSpawn = false;
                _challengeOutOfCombatSince = 0;
            }
            else if (_challengeRound < 0)
            {
                _challengeRound = currentRound;
            }

            if (controller is not { IsValid: true } || controller.bCinematicMode)
            {
                _challengeCombatStarted = false;
                _challengeHaveSpawn = false;
                _challengeOutOfCombatSince = 0;
                _reportChallengeDefer?.Invoke(1);
                _lastChallengeDefer = true;
                return;
            }

            bool inCombat = controller is RPlayerControllerCombat pc && pc.IsInCombat();
            bool combatActive = pawn.CombatMove != null || MotionCombat.IsMidCombo;
            bool enemyEngaged = pawn.CombatManager is { IsValid: true } mgr &&
                (mgr.bPlayerIsTargetted || mgr.GetNumAttackers() > 0);
            int hostiles = CountLivingHostiles(pawn.CombatManager);
            long now = Environment.TickCount64;

            if (!_challengeCombatStarted)
            {
                if (!_challengeHaveSpawn)
                {
                    _challengeSpawnPos = pawn.Location;
                    _challengeHaveSpawn = true;
                }

                bool movedToFight = hostiles != 0 &&
                    (Vector3.DistanceSquared(pawn.Location, _challengeSpawnPos) > 60f * 60f ||
                     pawn.Velocity.LengthSquared() > 25f * 25f);

                if (inCombat || combatActive || enemyEngaged || movedToFight)
                {
                    _challengeCombatStarted = true;
                    _challengeOutOfCombatSince = 0;
                    _reportChallengeDefer?.Invoke(0);
                    _lastChallengeDefer = false;
                    BmSDK.Framework.Debug.Log($"AKVR combat challenge: round {currentRound} fight started, transitioning smoothly to first person");
                }
                else
                {
                    if (hostiles == 0) _challengeSpawnPos = pawn.Location;
                    _reportChallengeDefer?.Invoke(1);
                    _lastChallengeDefer = true;
                }
            }
            else
            {
                if (!inCombat && !combatActive && !enemyEngaged && hostiles == 0)
                {
                    if (_challengeOutOfCombatSince == 0) _challengeOutOfCombatSince = now;
                    else if (now - _challengeOutOfCombatSince >= 600)
                    {
                        _challengeCombatStarted = false;
                        _challengeHaveSpawn = false;
                        _challengeOutOfCombatSince = 0;
                        _reportChallengeDefer?.Invoke(1);
                        _lastChallengeDefer = true;
                        BmSDK.Framework.Debug.Log($"AKVR combat challenge: round {currentRound} ended, returning to third person with head visible");
                        return;
                    }
                }
                else
                {
                    _challengeOutOfCombatSince = 0;
                }

                if (_lastChallengeDefer)
                {
                    _reportChallengeDefer?.Invoke(0);
                    _lastChallengeDefer = false;
                }
            }
        }
        catch (Exception)
        {
            // Transient world/menu load state; retry next tick without faulting roomscale.
        }
    }

    // Lifecycle notifications are advisory: some worlds never deliver entry.
    // Possessed pawn and native camera gates determine movement eligibility.
    public override void OnLoad() { ClearCape(); ResetChallengeState(); _controller=null; _fault=false; }

    public override void OnEnterMenu()
    {
        ClearCape();
        BodyTick(null,false);
        _controller=null;
        ResetChallengeState();
        _reportChallengeDefer?.Invoke(0);
        _worldReset?.Invoke();
        _reportFrontend?.Invoke(1);
    }
    public override void OnEnterGame()
    {
        ClearCape();
        BodyTick(null,false);
        _controller=null;
        _fault=false;
        ResetChallengeState();
        _reportChallengeDefer?.Invoke(0);
        _worldReset?.Invoke();
    }
    public override void OnUnload()
    {
        ClearCape();
        BodyTick(null,false);
        ResetChallengeState();
        _reportChallengeDefer?.Invoke(0);
        _prepare?.Invoke(IntPtr.Zero,0,0,0,0,out _,out _);
    }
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
            var viewBaseYaw=GetProcAddress(module,"akvr_fp_view_base_yaw");
            if(viewBaseYaw!=IntPtr.Zero)
                _readViewBaseYaw=Marshal.GetDelegateForFunctionPointer<ReadHeadPose>(viewBaseYaw);
            var movementIntent=GetProcAddress(module,"akvr_gameplay_movement_intent");
            if(movementIntent!=IntPtr.Zero)
                _readMovementIntent=Marshal.GetDelegateForFunctionPointer<ReadMovementIntent>(movementIntent);
            var railStick = GetProcAddress(module, "akvr_combat_evade_read");
            if (railStick != IntPtr.Zero)
                _readRailStick = Marshal.GetDelegateForFunctionPointer<ReadMovementStick>(railStick);
            var frontendReport=GetProcAddress(module,"akvr_xr_frontend_report");
            if(frontendReport!=IntPtr.Zero)
                _reportFrontend=Marshal.GetDelegateForFunctionPointer<FlagReport>(frontendReport);
            var challengeDefer=GetProcAddress(module,"akvr_fp_challenge_defer");
            if(challengeDefer!=IntPtr.Zero)
                _reportChallengeDefer=Marshal.GetDelegateForFunctionPointer<FlagReport>(challengeDefer);
            var worldReset=GetProcAddress(module,"akvr_world_reset");
            if(worldReset!=IntPtr.Zero)
                _worldReset=Marshal.GetDelegateForFunctionPointer<WorldReset>(worldReset);
            var bodyVersion=GetProcAddress(module,"akvr_body_follow_api_version");
            var query=GetProcAddress(module,"akvr_body_follow_query");
            var bodyReport=GetProcAddress(module,"akvr_body_follow_report");
            var observe=GetProcAddress(module,"akvr_body_follow_observe");
            var traversalObserve=GetProcAddress(module,"akvr_fp_traversal_observe");
            var traversalObserveV2=GetProcAddress(module,"akvr_fp_traversal_observe_v2");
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
            if(traversalObserveV2!=IntPtr.Zero)
                _traversalObserve=Marshal.GetDelegateForFunctionPointer<TraversalObserveV2>(traversalObserveV2);
            else if(traversalObserve!=IntPtr.Zero) {
                var legacyTraversal=Marshal.GetDelegateForFunctionPointer<TraversalObserve>(traversalObserve);
                _traversalObserve=(actor,_) => legacyTraversal(actor);
            }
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
            if (HeadsetGaze.OwnsRailGrapnel(pawn)) return;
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

    private void UpdateRailDrop(RPlayerController? controller, RPawnPlayer? pawn, long now)
    {
        if (_readRailStick == null || _readRailStick(out float right, out float forward, out _) != 1)
        {
            _railDropSince = 0;
            return;
        }
        if (!(forward >= .70f) || !float.IsFinite(right) || !float.IsFinite(forward))
        {
            _railDropSince = 0;
            _railDropIssued = false;
            return;
        }

        if (pawn is not { IsValid: true, Health: > 0 } ||
            controller is not { IsValid: true, bCinematicMode: false } || controller.IsPaused() ||
            _traversalPose != "railing balance" || !controller.IsRailingMode() ||
            HeadsetGaze.OwnsRailGrapnel(pawn) || pawn.IsLineLaunching || pawn.bGliding || pawn.CombatMove != null ||
            _capeLaunchPawn == pawn.Ptr || pawn.CurrentSpecialMove is RSpecialMoveInstance_DiveOverRailing ||
            _firstPersonGameplay?.Invoke() != 1)
        {
            _railDropSince = 0;
            return;
        }

        pawn.GetRailingTop(out Vector3 railStart, out Vector3 railEnd);
        Vector3 rail = railEnd - railStart;
        var normal = new Vector3(-rail.Y, rail.X, 0f);
        float lengthSquared = normal.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < .01f)
        {
            normal = controller.GetRailingJumpDirection();
            normal.Z = 0f;
            lengthSquared = normal.LengthSquared();
        }
        if (!float.IsFinite(lengthSquared) || lengthSquared < .01f)
        {
            _railDropSince = 0;
            return;
        }
        normal /= MathF.Sqrt(lengthSquared);
        if (!HeadsetGaze.TryReadView(out _, out float yaw)) yaw = controller.Rotation.Yaw;
        float radians = yaw * (MathF.PI / 180f);
        var viewForward = new Vector3(MathF.Cos(radians), MathF.Sin(radians), 0f);
        var viewRight = new Vector3(-viewForward.Y, viewForward.X, 0f);
        var movement = Vector3.Normalize(viewForward * forward + viewRight * right);
        float across = Vector3.Dot(movement, normal);
        if (MathF.Abs(across) < .70710678f)
        {
            if (now >= _nextRailDropLog)
            {
                _nextRailDropLog = now + 1000;
                BmSDK.Framework.Debug.Log($"AKVR rail drop: forward={forward:F2} across={across:F2}, input along rail");
            }
            _railDropSince = 0;
            return;
        }
        Vector3 direction = across >= 0f ? normal : -normal;
        if (_railDropSince == 0 || _railDropPawn != pawn.Ptr ||
            now - _railDropLastSample > 125 || Vector3.Dot(direction, _railDropDirection) < .5f)
        {
            _railDropPawn = pawn.Ptr;
            _railDropDirection = direction;
            _railDropSince = now;
        }
        _railDropLastSample = now;
        if (_railDropIssued || now - _railDropSince < 300) return;
        _railDropIssued = true;

        var start = pawn.Location + Vector3.UnitZ * 30f;
        bool clear = pawn.FastTrace(start + direction * 75f, start);
        BmSDK.Framework.Debug.Log($"AKVR rail drop: forward={forward:F2} across={across:F2} clear={clear} move={pawn.CurrentSpecialMove?.GetType().Name ?? "none"}");
        WorldIndicatorCapture.Record("grapple_rail_drop", pawn.Ptr, HeadsetGaze.GrapnelShot,
            pawn.Location, pawn.Velocity, direction, new Vector3(clear ? 1 : 0, forward, across));
        if (clear) controller.JumpOffRailing(direction, false);
    }

    private bool ObserveHardLanding(RPawnPlayer pawn, long now)
    {
        if (_landingPawn != pawn.Ptr)
        {
            _landingPawn = pawn.Ptr;
            _standingHeadHeight = float.NaN;
            _fallTop = float.NaN;
            _lastFastFall = 0;
            ClearLandingRecovery();
        }
        if (pawn.IsGrappling || pawn.IsLineLaunching || pawn.bGliding ||
            MotionCombat.IsAerialVaulting || pawn.CombatMove != null || pawn.RemovingCombatMove != null)
        {
            _lastFastFall = 0;
            _fallTop = float.NaN;
            ClearLandingRecovery();
            return false;
        }
        float heightAtPawn = pawn.Location.Z;
        if (pawn.Physics == Actor.EPhysics.PHYS_Falling &&
            pawn.CurrentSpecialMove is not RSpecialMoveInstance_Land)
        {
            ClearLandingRecovery();
            _fallTop = float.IsFinite(_fallTop) ? MathF.Max(_fallTop, heightAtPawn) : heightAtPawn;
            if (pawn.Velocity.Z < -850f) _lastFastFall = now;
            return false;
        }
        float fallDistance = _fallTop - heightAtPawn;
        bool highImpact = _lastFastFall != 0 && now - _lastFastFall is >= 0 and < 180 &&
            fallDistance >= 800f;
        if (pawn.CurrentSpecialMove is RSpecialMoveInstance_Land land)
        {
            if (_landingReleaseAt == 0 && !highImpact)
            {
                _lastFastFall = 0;
                _fallTop = float.NaN;
                return false;
            }
            if (_landingReleaseAt == 0)
                BmSDK.Framework.Debug.Log($"AKVR hard landing impact: fall={fallDistance:F0}cm");
            var transition = land.GetTransitionId();
            if (transition.Id != RAnimNode_Pose.GetNullTransitionId().Id) _landingTransition = transition;
            _landingReleaseAt = now;
            _landingUprightSince = 0;
            return true;
        }
        if (pawn.CurrentSpecialMove != null || pawn.Physics != Actor.EPhysics.PHYS_Walking)
        {
            _lastFastFall = 0;
            _fallTop = float.NaN;
            ClearLandingRecovery();
            return false;
        }
        if ((_landingTransition is { } active && pawn.IsInTransition(active, RAnimUtil.EFuzziness.FUZZ_BlendingOut)) ||
            (highImpact && pawn.IsFallingOrLanding()))
        {
            if (_landingTransition == null)
            {
                var transition = pawn.GetHeadTransition();
                if (transition.Id != RAnimNode_Pose.GetNullTransitionId().Id) _landingTransition = transition;
            }
            _landingReleaseAt = now;
            _landingUprightSince = 0;
            return true;
        }

        _lastFastFall = 0;
        _fallTop = float.NaN;
        if (_landingReleaseAt == 0)
        {
            if (highImpact || now < _nextStandingHeadSample || pawn.bIsCrouched || _controller?.CurrentHidePoint != null)
                return false;
            _nextStandingHeadSample = now + 80;
        }
        _landingHeadBone ??= new FName("Bip01_Head");
        float height = pawn.Mesh is { IsValid: true } mesh
            ? mesh.GetBoneLocation(_landingHeadBone.Value).Z - pawn.Location.Z : float.NaN;
        if (_landingReleaseAt != 0)
        {
            const int minimumRecoveryMs = 140, maximumRecoveryMs = 2400, uprightSettleMs = 80;
            bool upright = float.IsFinite(height) && float.IsFinite(_standingHeadHeight) &&
                MathF.Abs(height - _standingHeadHeight) <= 8f;
            _landingUprightSince = upright ? (_landingUprightSince == 0 ? now : _landingUprightSince) : 0;
            long elapsed = now - _landingReleaseAt;
            if (elapsed < maximumRecoveryMs && (elapsed < minimumRecoveryMs ||
                _landingUprightSince == 0 || now - _landingUprightSince < uprightSettleMs)) return true;
            BmSDK.Framework.Debug.Log($"AKVR landing recovery: {elapsed}ms, upright={upright}, head={height:F1}, standing={_standingHeadHeight:F1}");
            ClearLandingRecovery();
            _lastFastFall = 0;
            _nextStandingHeadSample = now + 500;
            return false;
        }
        if (float.IsFinite(height) && height is > 45f and < 215f && !pawn.bIsCrouched &&
            _controller?.CurrentHidePoint == null)
            _standingHeadHeight = float.IsFinite(_standingHeadHeight) ?
                _standingHeadHeight + Math.Clamp(height - _standingHeadHeight, -6f, 6f) * .05f : height;
        return false;
    }

    private void ClearLandingRecovery()
    {
        _landingTransition = null;
        _landingReleaseAt = _landingUprightSince = 0;
    }

    private void ObserveCape()
    {
        if (_capeObserve == null) return;
        try {
            if (_controller is not { IsValid: true, bCinematicMode: false } controller ||
                controller.Pawn is not BmSDK.BmGame.RPawnPlayer { IsValid: true, Health: > 0 } pawn ||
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
            if (!pawn.IsLineLaunching && !EnemyGlideKick.Owns(pawn) && !controller.AttackGlide &&
                pawn.CurrentSpecialMove is not RSpecialMoveInstance_GlideKick) {
                bool launchMove = pawn.CurrentSpecialMove is { } move &&
                    (move.GetType().Name.Contains("Eject", StringComparison.OrdinalIgnoreCase) ||
                     move.GetType().Name.Contains("Glide", StringComparison.OrdinalIgnoreCase) ||
                     move.GetType().Name.Contains("Grapple", StringComparison.OrdinalIgnoreCase));
                if (pawn.bGliding)
                    mode = CapePawnMode.Gliding;
                else if (MotionCombat.IsAerialVaulting)
                    mode = CapePawnMode.OnFoot;
                else if (physics is Actor.EPhysics.PHYS_Falling or Actor.EPhysics.PHYS_Flying || launchMove)
                    mode = CapePawnMode.CanGlide;
                else if (!pawn.IsGrappling && !controller.bCapeGlideDisabled) {
                    var perch = controller.CurrentHidePoint;
                    if (controller.IsRailingMode()) {
                        mode = CapePawnMode.CanGlide;
                        if (phase == CapePhase.Starting) TryCapeEdgeLaunch(controller, pawn, now);
                    } else if (perch is RHidePoint_GargoyleBase or RHidePointLedgePerch &&
                         !pawn.GoingToHangFromVantagePoint && !pawn.ClimbingBackToVantagePoint && !pawn.IsHangingFromGarg())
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
    private bool ObserveGrappleArrival(RPawnPlayer pawn, RPlayerController controller, long now, bool mantle)
    {
        if (_grappleArrivalOwner != pawn.Ptr)
        {
            _grappleArrivalOwner = pawn.Ptr;
            _lastGrapplePull = _lastGrappleArrival = 0;
        }
        if (pawn.IsLineLaunching || pawn.bGliding || pawn.CombatMove != null ||
            pawn.RemovingCombatMove != null || ManualLadder.ControlsPawn(pawn))
        {
            _lastGrapplePull = _lastGrappleArrival = 0;
            return false;
        }

        var move = pawn.CurrentSpecialMove;
        if (!mantle && (pawn.IsGrappling || move is RSpecialMoveInstance_FireGrapple or RSpecialMoveInstance_VantageGrapple))
        {
            _lastGrapplePull = now;
            _lastGrappleArrival = 0;
            return false;
        }
        bool grounded = pawn.Physics == Actor.EPhysics.PHYS_Walking;
        bool arriving = mantle;
        if (move is RSpecialMoveInstance_SwingToVantagePoint swing)
        {
            var transition = swing.LandTransition;
            arriving = transition.Id != RAnimNode_Pose.GetNullTransitionId().Id &&
                pawn.IsInTransition(transition, RAnimUtil.EFuzziness.FUZZ_Fuzzy);
        }
        else if (!arriving && grounded && ((_lastGrapplePull != 0 && now - _lastGrapplePull < 650) ||
            (_lastGrappleArrival != 0 && now - _lastGrappleArrival < 150)) &&
            move is RSpecialMoveInstance_RelativeAnimMove)
        {
            arriving = controller.IsRailingMode() || controller.CurrentHidePoint != null ||
                MathF.Abs(pawn.Velocity.Z) < 100f;
        }

        if (arriving)
        {
            if (_lastGrappleArrival == 0 || now - _lastGrappleArrival > 150)
                BmSDK.Framework.Debug.Log($"AKVR grapple arm return: native arrival {move!.GetType().Name}, physics={pawn.Physics}");
            _lastGrappleArrival = now;
            return true;
        }
        return grounded && move == null && _lastGrappleArrival != 0 && now - _lastGrappleArrival < 150;
    }

    private static bool IsTakedownMove(RCombatMove? move) =>
        move is RCombatMove_BatmanComboTakedown or RCombatMove_BatmanFloorTakedown or
            RCombatMove_BatmanGroupFloorTakedown or RCombatMove_FailedFloorTakedown ||
        DualTakedownGrab.IsNativeDualTakedownMove(move);

    private bool ObserveTraversal(RPawnPlayer? pawn)
    {
        if(_traversalObserve==null) return false;
        string? pose=null;
        int actionFlags = 0;
        try {
            if(_controller is { IsValid: true, bCinematicMode: false } &&
                pawn is { IsValid: true, Health: > 0 } && pawn.Physics!=Actor.EPhysics.PHYS_Driving) {
                if (pawn.IsGrappling) actionFlags |= 4;
                if (pawn.IsLineLaunching) actionFlags |= 8;
                if (pawn.bGliding) actionFlags |= 16;
                if (EnemyGlideKick.Owns(pawn) || BatmanGestureAnimation.PlayingKickOn(pawn) ||
                    pawn.CurrentSpecialMove is RSpecialMoveInstance_GlideKick ||
                    pawn.CurrentStealthTakeDown != null || GroundTakedownController.IsActive || DualTakedownGrab.IsActive ||
                    IsTakedownMove(pawn.CombatMove) || IsTakedownMove(pawn.RemovingCombatMove))
                    actionFlags |= 8192; // Follow the animated head through the paired move.
                long now = Environment.TickCount64;
                if (EnemyGlideKick.StabilizeLanding(pawn)) actionFlags |= 16384;
                if (ObserveHardLanding(pawn, now)) actionFlags |= 512;
                else
                {
                    bool mantle = IsGrappleMantle(pawn);
                    if (ObserveGrappleArrival(pawn, _controller, now, mantle))
                        actionFlags |= mantle ? GrappleArrivalFlag | GrappleMantleFlag : GrappleArrivalFlag;
                }
                if (pawn.CurrentSpecialMove is RSpecialMoveInstance_Slide) actionFlags |= 32;
                if (pawn.CurrentSpecialMove is RSpecialMoveInstance_DiveOverRailing)
                    actionFlags |= 64 | 128;
                else if (pawn.CurrentSpecialMove is RSpecialMoveInstance_CatchLedge or
                    RSpecialMoveInstance_JumpToPerchLedge or RSpecialMoveInstance_SwingToLedge)
                    actionFlags |= 64;
                if(ManualLadder.ControlsPawn(pawn)) pose="ladder or ledge";
                else if(_controller.IsRailingMode()) pose="railing balance";
                else if(pawn.GoingToHangFromVantagePoint || pawn.ClimbingBackToVantagePoint ||
                    ((pawn.Physics!=Actor.EPhysics.PHYS_Walking || _controller.CurrentHidePoint!=null) &&
                     pawn.IsHangingFromGarg())) pose="gargoyle hang";
                else if(pawn.Physics is Actor.EPhysics.PHYS_Ladder or Actor.EPhysics.PHYS_Shimmying)
                    pose="ladder or ledge";
            }
        } catch(Exception error) {
            _traversalObserve(IntPtr.Zero,0);
            _traversalObserve=null;
            BmSDK.Framework.Debug.Log("AKVR traversal pose query stopped: "+error.Message);
            return false;
        }
        bool landing = (actionFlags & 512) != 0;
        bool grappleArrival = (actionFlags & GrappleArrivalFlag) != 0;
        _trackedGrappleArrivalPawn = grappleArrival ? pawn!.Ptr : 0;
        _trackedGrappleArrivalAt = grappleArrival ? Environment.TickCount64 : 0;
        _landingPosePawn = landing ? pawn!.Ptr : 0;
        _landingPoseSampleAt = landing ? Environment.TickCount64 : 0;
        if (_hardLandingObserved != landing)
        {
            _hardLandingObserved = landing;
            BmSDK.Framework.Debug.Log(landing ? "AKVR hard landing camera: following native animation" :
                "AKVR hard landing camera: native animation released");
        }
        int traversalFlags=ManualLadder.ControlsPawn(pawn) ? ManualLadder.ViewFlag :
            pose=="railing balance" ? 1 : (pose=="gargoyle hang" ? 2 : 0);
        bool firstPerson=_traversalObserve(pose!=null || actionFlags!=0 ? pawn!.Ptr : IntPtr.Zero,
            traversalFlags | actionFlags)==1;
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
        _ownDesiredRotation=false;
        _standingFacing=null;
        _appliedStandingFacing=null;
        _stopFacingUntil=0;
        _crouchFacing=null;
    }

    private bool HasTravelIntent() =>
        _readMovementIntent != null && _readMovementIntent(out float right, out float forward) == 1 &&
        float.IsFinite(right) && float.IsFinite(forward) && right * right + forward * forward >= .09f;

    private bool TryViewBaseYaw(out float yaw)
    {
        if (_readViewBaseYaw != null && _readViewBaseYaw(out yaw) == 1 && float.IsFinite(yaw)) return true;
        yaw = 0f;
        return false;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SprintPublish(IntPtr pawn, IntPtr mesh, IntPtr controller);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CombatPosePublish(IntPtr playerAnim, int combatNameIndex, int enabled);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CombatPoseStats(out int hookState, out int playerCalls, out int blocked);
    private SprintPublish? _sprintPublish;
    private CombatPosePublish? _combatPosePublish;
    private CombatPoseStats? _combatPoseStats;
    private int _combatFNameIndex;
    private int _lastCombatPoseHookState;
    private int _lastCombatPoseBlocked;
    private Version? _sprintState;
    private Version? _sprintRootMode;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SprintDiagnostics([Out, MarshalAs(UnmanagedType.LPArray, SizeConst=9)] int[] values);
    private SprintDiagnostics? _sprintDiagnostics;
    private readonly int[] _sprintCounters=new int[9];
    private long _nextSprintDiagnostic;
    private int _sprintDiagnosticCount;
    private long _sprintResolveAt;
    private int _lastSprintState;

    private void PublishLocomotion(RPawnPlayer? pawn, bool allowed)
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
                var yawStats = GetProcAddress(module, "akvr_yaw_guard_stats");
                if (publish != IntPtr.Zero && state != IntPtr.Zero && mode != IntPtr.Zero)
                {
                    _sprintPublish = Marshal.GetDelegateForFunctionPointer<SprintPublish>(publish);
                    _sprintState = Marshal.GetDelegateForFunctionPointer<Version>(state);
                    _sprintRootMode = Marshal.GetDelegateForFunctionPointer<Version>(mode);
                    if (diagnostics != IntPtr.Zero)
                        _sprintDiagnostics = Marshal.GetDelegateForFunctionPointer<SprintDiagnostics>(diagnostics);
                    if (yawStats != IntPtr.Zero)
                        _combatPoseStats = Marshal.GetDelegateForFunctionPointer<CombatPoseStats>(yawStats);
                }
            }
        }
        if (_sprintPublish == null) return;
        // Both gait speeds use the same root-motion consumer. Keep ownership
        // through ordinary start/stop transitions and let physics check the mode.
        bool eligible = allowed && pawn is { IsValid: true, Health: > 0, bIsCrouched: false,
            bLockDesiredRotation: false, bDoingAutonmousMovement: false } &&
            (!pawn.bDesiredRotationSet || _ownDesiredRotation) &&
            pawn.CurrentSpecialMove == null &&
            _controller is { IsValid: true, bCinematicMode: false, bForceCrouch: false, CurrentHidePoint: null } &&
            _controller.Pawn?.Ptr == pawn.Ptr && _firstPersonGameplay?.Invoke() == 1 && TryViewBaseYaw(out _) &&
            !(_capeLaunchPawn == pawn.Ptr && now - _capeLaunchAt < 750) &&
            pawn.Mesh is { IsValid: true } &&
            pawn.Anim is { IsValid: true } anim && !anim.PosePlayer.FaceAtRequest.Target.Active &&
            (!anim.IsInAnyTransition(RAnimUtil.EFuzziness.FUZZ_Exact) ||
             anim.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact, out _));
        _sprintPublish(eligible ? pawn!.Ptr : IntPtr.Zero,
            eligible ? pawn!.Mesh.Ptr : IntPtr.Zero, eligible ? _controller!.Ptr : IntPtr.Zero);
        if (_combatPoseStats != null)
        {
            _combatPoseStats(out int hs, out int rmBlk, out int frBlk);
            if (hs != _lastCombatPoseHookState || ((rmBlk + frBlk) > 0 && _lastCombatPoseBlocked == 0))
            {
                _lastCombatPoseHookState = hs;
                _lastCombatPoseBlocked = rmBlk + frBlk;
                BmSDK.Framework.Debug.Log($"AKVR native yaw guard: state={hs} (1=RMRM,2=FaceRot,3=both) rmrmBlocked={rmBlk} faceRotBlocked={frBlk}");
            }
        }
        int stateNow = _sprintState!();
        if (stateNow != _lastSprintState)
        {
            _lastSprintState = stateNow;
            BmSDK.Framework.Debug.Log($"AKVR locomotion SetVelocity state={stateNow} rootMode={_sprintRootMode!()} (1=CalcVelocity hook ready, 2=direction corrected before native movement)");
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
    private void PatchCombatPoseConfigs(RPawnPlayer pawn, RAnimNode_Pose anim)
    {
        try
        {
            var curWeapon = anim.PosePlayer.CurrentWeapon;
            var combatCfg = pawn.PoseConfig_Combat;
            string curIdle = anim.GetIdleStance().ToString();
            IntPtr curWeaponPtr = curWeapon is { IsValid: true } ? curWeapon.Ptr : IntPtr.Zero;
            IntPtr combatCfgPtr = combatCfg is { IsValid: true } ? combatCfg.Ptr : IntPtr.Zero;
            if (curWeaponPtr == _lastPoseWeaponPtr &&
                combatCfgPtr == _lastCombatPoseConfigPtr &&
                curIdle == _lastIdleStanceSeen)
                return;
            _lastPoseWeaponPtr = curWeaponPtr;
            _lastCombatPoseConfigPtr = combatCfgPtr;
            _lastIdleStanceSeen = curIdle;

            var visitedWeapons = new System.Collections.Generic.HashSet<IntPtr>();
            var configs = new System.Collections.Generic.List<RPoseConfig>();
            var seenConfigs = new System.Collections.Generic.HashSet<IntPtr>();

            void CollectWeapon(RWeaponConfig? w)
            {
                if (w is not { IsValid: true } || !visitedWeapons.Add(w.Ptr))
                    return;
                var list = w.PoseConfigs;
                for (int i = 0; i < list.Count; i++)
                {
                    var c = list[i];
                    if (c is { IsValid: true } && seenConfigs.Add(c.Ptr))
                        configs.Add(c);
                }
                var ext = w.Extends;
                for (int i = 0; i < ext.Count; i++)
                    CollectWeapon(ext[i]);
            }

            if (curWeapon is RBMWeapon curBmWeapon)
                CollectWeapon(curBmWeapon.WeaponConfig);
            CollectWeapon(pawn.UnarmedWeaponConfig);
            CollectWeapon(pawn.OverrideUnarmedWeaponConfig);
            if (combatCfg is { IsValid: true } && seenConfigs.Add(combatCfg.Ptr))
                configs.Add(combatCfg);

            // Also scan all loaded RPoseConfigs for Batman's combat pose configs
            // (which may live on a separate RPoseConfig not attached to UnarmedWeaponConfig).
            foreach (var cfg in Game.FindObjects<RPoseConfig>())
            {
                if (cfg is { IsValid: true } && seenConfigs.Add(cfg.Ptr))
                    configs.Add(cfg);
            }

            bool haveTemplate = false;
            RPoseConfig.FPose template = default;
            int bestTemplateAnims = -1;
            string templateSource = "none";

            foreach (var cfg in configs)
            {
                string cfgName = cfg.Name.ToString();
                if (!cfgName.Contains("Bm", StringComparison.OrdinalIgnoreCase) &&
                    !cfgName.Contains("Batman", StringComparison.OrdinalIgnoreCase) &&
                    !cfgName.Contains("Player", StringComparison.OrdinalIgnoreCase))
                    continue;
                var poses = cfg.Poses;
                for (int i = 0; i < poses.Count; i++)
                {
                    var p = poses[i];
                    if (p.MovementStance.ToString().Equals("Standing", StringComparison.OrdinalIgnoreCase) &&
                        p.WeaponStance.ToString().Equals("Relaxed", StringComparison.OrdinalIgnoreCase) &&
                        p.IdleStance.ToString().Equals("None", StringComparison.OrdinalIgnoreCase))
                    {
                        int animCount = p.Movement.Anims.Count;
                        if (!haveTemplate || animCount > bestTemplateAnims)
                        {
                            template = p;
                            haveTemplate = true;
                            bestTemplateAnims = animCount;
                            templateSource = $"{cfgName}[{i}](style={p.Movement.Style},anims={animCount},strafe={p.Movement.StrafeAnims.Count},forceStrafe={p.Movement.ForceAllowStrafe})";
                        }
                    }
                }
            }

            int totalPatched = 0;
            // Disable StrafeAnims on PoseConfig_BmStanding[0] so UE3 never switches to forward-locked strafe.
            if (haveTemplate)
            {
                foreach (var cfg in configs)
                {
                    string cfgName = cfg.Name.ToString();
                    if (!cfgName.Equals("PoseConfig_BmStanding", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (_patchedPoseConfigs.Contains(cfg.Ptr)) continue;
                    var poses = cfg.Poses;
                    for (int i = 0; i < poses.Count; i++)
                    {
                        var p = poses[i];
                        if (p.MovementStance.ToString().Equals("Standing", StringComparison.OrdinalIgnoreCase) &&
                            (p.WeaponStance.ToString().Equals("Relaxed", StringComparison.OrdinalIgnoreCase) ||
                             p.WeaponStance.ToString().Equals("None", StringComparison.OrdinalIgnoreCase)))
                        {
                            var mov = p.Movement;
                            mov.ForceAllowStrafe = false;
                            var strafes = mov.StrafeAnims;
                            for (int s = 0; s < strafes.Count; s++)
                            {
                                var st = strafes[s];
                                st.Disabled = true;
                                strafes[s] = st;
                            }
                            mov.StrafeAnims = strafes;
                            p.Movement = mov;
                            poses[i] = p;
                            totalPatched++;
                        }
                    }
                    _patchedPoseConfigs.Add(cfg.Ptr);
                }
            }

            if (totalPatched > 0)
                BmSDK.Framework.Debug.Log($"AKVR PoseConfig_BmStanding strafe disabled: patched={totalPatched} idle={curIdle}");
        }
        catch (Exception ex)
        {
            BmSDK.Framework.Debug.Log($"AKVR PatchCombatPoseConfigs error: {ex.Message}");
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
            bool onRailing=_traversalPose=="railing balance" || _controller?.CurrentHidePoint is RHidePointLedgePerch;
            // On railings, native balance keeps FaceAtRequest active to hold
            // an outward facing; allow the HMD +-35 deg deadzone to steer yaw
            // unless rotation is hard-locked.
            bool hitReaction = pawn is RPawnPlayerCombat bm && bm.CombatMove is RCombatMove_BatmanHit;
            bool inFirstPerson = _firstPersonGameplay?.Invoke() == 1;
            bool gadgetAimNow = _controller is { IsValid: true } cAim && (cAim.bAimGadgetPressed || cAim.bAimingWithBatarang);
            // In first-person gameplay, cancel FaceAtRequest (which locks yaw to enemies).
            if (inFirstPerson && !onRailing && !pawn.bLockDesiredRotation && !gadgetAimNow && current.Active)
            {
                anim.StopFaceAt();
                current = anim.PosePlayer.FaceAtRequest.Target;
            }
            // In first-person gameplay, NEVER yield torso yaw to UE3's FaceAtRequest or bDesiredRotationSet
            // (which backward-walk and combat transitions use to spin Batman 180 deg to face the camera!).
            // Only yield for hard-locked scripted moves (bLockDesiredRotation).
            bool scriptedFacing = hitReaction
                ? false
                : (onRailing || inFirstPerson
                    ? pawn.bLockDesiredRotation
                    : (pawn.bLockDesiredRotation || pawn.bDesiredRotationSet || current.Active));
            const int MatchStickYaw = 3;
            long now=Environment.TickCount64;
            bool syncHeading=false;
            bool movingView=false;
            bool settleFacing=false;
            bool deliberateTurn=false;
            float viewHeading=0;
            float controlYaw=0;
            bool groundedCrouch=pawn.Physics==Actor.EPhysics.PHYS_Walking &&
                (pawn.bIsCrouched || _controller?.bForceCrouch==true || onRailing);
            if(!scriptedFacing && _firstPersonGameplay?.Invoke()==1 &&
                _controller is { } controller &&
                (controller.CurrentHidePoint==null || groundedCrouch) &&
                float.IsFinite(controlYaw=!groundedCrouch && TryViewBaseYaw(out float viewBaseYaw) ? viewBaseYaw : controller.Rotation.Yaw)) {
                // The on-foot base changes only for deliberate stick turns.
                float yawStep=_lastGameplayYaw is float prior ? AngleDelta(controlYaw,prior) : 0f;
                _lastGameplayYaw=controlYaw;
                Vector3 movement=pawn.Velocity;
                float speedSquared=movement.X*movement.X+movement.Y*movement.Y;
                bool travelIntent=HasTravelIntent();
                deliberateTurn=request==MatchStickYaw ||
                    (controller.PlayerInput is RPlayerInput { IsValid:true } input && MathF.Abs(input.aRawRHJoyRight)>.08f);
                bool ordinary=!groundedCrouch && !onRailing && !controller.bAimGadgetPressed && !controller.bAimingWithBatarang;
                if (!ordinary || travelIntent || deliberateTurn) _stopFacingUntil=0;
                else if (_lastFacingTravel==true && _appliedStandingFacing.HasValue) _stopFacingUntil=now+180;
                settleFacing=now<_stopFacingUntil;
                _stickTurnUntil=0;
                if (travelIntent && !onRailing)
                {
                    // Stick direction steers travel. The torso faces the
                    // headset during forward, lateral and backward movement
                    // (both standing and crouched).
                    if (_readHeadPose!=null && _readHeadPose(out float headset)==1 && float.IsFinite(headset))
                        _movementFacing=headset;
                    else _movementFacing=controlYaw;
                }
                else
                {
                    bool releasing = !onRailing && !groundedCrouch && !deliberateTurn && _movementFacing.HasValue;
                    _movementFacing=onRailing ? null : BodyFacingPolicy.BrakingHeading(_movementFacing,speedSquared);
                    if (deliberateTurn && _movementFacing.HasValue) _movementFacing+=yawStep;
                    // Keep the visible facing when travel stops. A queued
                    // headset target may be several frames ahead of the mesh.
                    if (settleFacing) {
                        _movementFacing=null;
                        _standingFacing=_appliedStandingFacing;
                    } else if (releasing && !_movementFacing.HasValue) _standingFacing = _appliedStandingFacing ?? pawn.Rotation.Yaw;
                }
                if(_movementFacing.HasValue) _standingFacing=_movementFacing.Value;
                else {
                    // Use the same +-35 deg headset deadzone while crouched or
                    // on a railing as while standing so looking around does not
                    // spin the body, while preventing the view from turning into it.
                    float standingHead=float.NaN;
                    if(_readHeadPose!=null && _readHeadPose(out float freshHead)==1) standingHead=freshHead;
                    _standingFacing=BodyFacingPolicy.StandingHeading(_standingFacing ?? pawn.Rotation.Yaw,
                        standingHead,deliberateTurn?yawStep:0);
                }
                movingView=true;
                viewHeading=_movementFacing ?? _standingFacing!.Value;
                syncHeading=false;
                if (!groundedCrouch)
                {
                    _crouchFacing=null;
                    bool gadgetAim=controller.bAimGadgetPressed || controller.bAimingWithBatarang;
                    bool changed=_lastFacingTravel!=travelIntent || _lastFacingAim!=gadgetAim;
                    float nativeError=MathF.Abs(AngleDelta(pawn.Rotation.Yaw,viewHeading));
                    if(_facingOwnershipLogs<96 && (changed || (nativeError>10 && now>=_nextFacingOwnershipLog))) {
                        ++_facingOwnershipLogs; _nextFacingOwnershipLog=now+1000;
                        BmSDK.Framework.Debug.Log($"AKVR body ownership: travel={travelIntent} aim={gadgetAim} actor={pawn.Rotation.Yaw:F2} held={viewHeading:F2} base={controlYaw:F2} controller={controller.Rotation.Yaw:F2} nativeError={nativeError:F2} guard={anim.ForceAnimatedAutomaticTransitionsOff}");
                    }
                    _lastFacingTravel=travelIntent; _lastFacingAim=gadgetAim;
                }
                GuardStickTurn(!onRailing && (syncHeading || movingView) ? anim : null);
            } else {
                if(scriptedFacing && _facingOwnershipLogs<96 && now>=_nextFacingOwnershipLog) {
                    ++_facingOwnershipLogs; _nextFacingOwnershipLog=now+1000;
                    BmSDK.Framework.Debug.Log($"AKVR body ownership yielded: lock={pawn.bLockDesiredRotation} desired={pawn.bDesiredRotationSet} faceAt={current.Active} actor={pawn.Rotation.Yaw:F2} held={_standingFacing} controller={_controller?.Rotation.Yaw:F2}");
                }
                ResetStickTurn();
            }
            bool transition=anim.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact,out _);
            _bodyObserve?.Invoke(pawn.Ptr,pawn.Rotation.Yaw,transition?1:0,anim.ForceAnimatedAutomaticTransitionsOff?1:0);
            // In first-person gameplay, do NOT yield to UE3 automatic turn transitions (e.g. backward-walk 180 turn
            // or vault-landing Combat stance transition) — otherwise UE3 spins the torso to face the camera!
            if(scriptedFacing || (!onRailing && !inFirstPerson && transition)) {
                if (onRailing && now >= _nextRailBodyLog) {
                    _nextRailBodyLog = now + 500;
                    BmSDK.Framework.Debug.Log($"AKVR rail body yielded: req={request} lock={pawn.bLockDesiredRotation} desiredSet={pawn.bDesiredRotationSet} faceAt={current.Active} trans={transition} actor={pawn.Rotation.Yaw:F1} ctrl={_controller?.Rotation.Yaw:F1}");
                }
                _motorVelocity=0;
                _bodyReport?.Invoke(2); TraceBody(pawn,desired,request,2,syncHeading); return;
            }
            float goal=syncHeading ? controlYaw : desired*(360f/65536f);
            if (movingView) goal=MathF.IEEERemainder(viewHeading,360f);
            // Hard anti-camera-face safeguard in first-person: preserves the full +-35 deg head deadzone,
            // while guaranteeing Batman's torso can NEVER remain flipped > 55 deg away from the headset!
            if (inFirstPerson && !onRailing && _readHeadPose != null && _readHeadPose(out float liveHead) == 1 && float.IsFinite(liveHead))
            {
                float headErr = AngleDelta(goal, liveHead);
                if (MathF.Abs(headErr) > 55f)
                {
                    goal = MathF.IEEERemainder(liveHead + MathF.Sign(headErr) * 35f, 360f);
                    _standingFacing = goal;
                }
            }
            if(!movingView && !syncHeading && request==2 && desired==actual) {
                _motorVelocity=0;
                return;
            }
            float before=pawn.Rotation.Yaw;
            bool matchHeading=movingView || syncHeading || (groundedCrouch && request==MatchStickYaw);
            if(matchHeading) _motorVelocity=0;
            float next;
            if (matchHeading && groundedCrouch)
            {
                // Integrate from our own smoothed crouch heading instead of
                // pawn.Rotation.Yaw so native backward crouch-walk rotation
                // cannot fight the yaw override and shake the body/hands.
                _crouchFacing = BodyFacingPolicy.Track(_crouchFacing ?? before, goal, dt);
                next = _crouchFacing.Value;
            }
            else if (matchHeading && inFirstPerson && !onRailing)
            {
                // Integrate from our own applied standing heading (not UE3's pawn.Rotation.Yaw,
                // which backward-walk PhysicsRotation corrupts every frame before OnTick!).
                // Always smooth through BodyFacingPolicy.Track so stick turns stay responsive
                // without passing raw 1-frame HMD jitter into the torso/hands.
                float startHeading = _appliedStandingFacing ?? before;
                if (MathF.Abs(AngleDelta(goal, startHeading)) > 65f) startHeading = goal;
                next = BodyFacingPolicy.Track(startHeading, goal, dt);
            }
            else
            {
                next = matchHeading
                    ? BodyFacingPolicy.Track(settleFacing ? _appliedStandingFacing ?? before : before, goal, dt)
                    : BodyFacingPolicy.Step(before, goal, dt, ref _motorVelocity);
            }
            int result=0;
            if(MathF.Abs(AngleDelta(next,before))>.0001f || (inFirstPerson && matchHeading && !onRailing)) {
                pawn.SetYawRadians(next*(MathF.PI/180));
                if ((groundedCrouch || (inFirstPerson && matchHeading)) && !onRailing) {
                    // Set bDesiredRotationSet = true with DesiredRotation.Yaw = next so UE3's
                    // PhysicsRotation agrees with our VR heading instead of pulling pawnYaw +-1 deg
                    // sideways/backward every alternating frame! Track _ownDesiredRotation so
                    // PublishLocomotion (AkvrSprintSteering) stays eligible for 1:1 stick locomotion.
                    pawn.bDesiredRotationSet = true;
                    _ownDesiredRotation = true;
                    var desiredRot = pawn.DesiredRotation;
                    desiredRot.Yaw = next;
                    pawn.DesiredRotation = desiredRot;
                    // Cancel RAnimNode_Pose's native MovementOutput.YawVelocity (-6.0 rad/s in combat!)
                    // while VR owns the torso heading so UE3 stops fighting pawn.Rotation.Yaw by +-5.7 deg/frame!
                    anim.OverrideYawVelocity(0f);
                }
                float after=pawn.Rotation.Yaw;
                result=MathF.Abs(AngleDelta(after,before))>.0001f && MathF.Abs(AngleDelta(after,next))<.02f?1:0;
                _bodyReport?.Invoke(result);
            }
            if (onRailing && now >= _nextRailBodyLog) {
                _nextRailBodyLog = now + 500;
                BmSDK.Framework.Debug.Log($"AKVR rail body: req={request} movingView={movingView} before={before:F1} goal={goal:F1} next={next:F1} after={pawn.Rotation.Yaw:F1} ctrl={_controller?.Rotation.Yaw:F1} desiredSet={pawn.bDesiredRotationSet} trans={transition}");
            }
            _appliedStandingFacing=matchHeading && !groundedCrouch && !onRailing ? pawn.Rotation.Yaw : null;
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
                UpdateWorldAndChallengeState(null, null);
                ClearCape(); _controller=null; BodyTick(null,false); State(3); _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return;
            }
        }
        UpdateWorldAndChallengeState(_controller, _controller?.Pawn as RPawnPlayer);
        ObserveCape();
        if(_fault) { BodyTick(null,false); State(2); _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return; }
        try {
            var pawn=_controller?.Pawn as RPawnPlayer;
            int gate=_controller==null || !_controller.IsValid ? 3 : pawn==null || !pawn.IsValid ? 4 :
                _controller.bCinematicMode ? 5 : pawn.Physics!=Actor.EPhysics.PHYS_Walking ? 6 : pawn.Health<=0 ? 7 :
                pawn.CurrentSpecialMove!=null || pawn.CombatMove!=null || pawn.RemovingCombatMove!=null ? 8 :
                pawn.CollisionComponent==null ? 9 : !pawn.bCollideActors ? 10 :
                !pawn.bBlockActors ? 11 : !pawn.bCollideWorld ? 12 : 0;
            if(gate==0 && ManualLadder.ControlsPawn(pawn)) gate=6;
            if(gate==0 && pawn!.Base is Actor platform && platform.IsValid && platform.Physics!=Actor.EPhysics.PHYS_None) gate=13;
            if(ObserveTraversal(pawn) && gate==0) gate=14;
            State(gate,pawn!=null && pawn.IsValid?(int)pawn.Physics:-1);
            // On railings, FaceAtRequest owns actor yaw while ArmIkProbe rotates
            // Bip01_Spine with the HMD +-35 deg deadzone. Do not fight actor yaw here.
            long now=Environment.TickCount64;
            UpdateRailDrop(_controller, pawn, now);
            UpdateFirstPersonCover(pawn, now);
            if (gate==0) _lastGroundedBodyAt=now;
            // A curb may report Falling for a few frames. Pause the facing
            // motor until landing while retaining its previous heading.
            bool shallowDrop=gate==6 && pawn==_motorPawn && _standingFacing.HasValue &&
                now-_lastGroundedBodyAt<=120 && pawn is { Health: > 0, CurrentSpecialMove: null } &&
                pawn.Physics==Actor.EPhysics.PHYS_Falling && pawn.Velocity.Z is <=0f and >=-250f &&
                !pawn.IsGrappling && !pawn.IsLineLaunching && !pawn.bGliding &&
                _controller?.CurrentHidePoint==null && _traversalPose==null && TryViewBaseYaw(out _);
            bool hitReactionGate = gate == 8 && pawn is RPawnPlayerCombat bmHit &&
                (bmHit.CombatMove is RCombatMove_BatmanHit || bmHit.RemovingCombatMove is RCombatMove_BatmanHit);
            if (MotionCombat.IsAerialVaulting && pawn is { IsValid: true })
            {
                // MotionCombat drives yaw in 1-to-1 lockstep with the camera during the Aerial Vault.
                // Keep _bodyObserve & _standingFacing fed so C++ akvr_body_follow_anchor NEVER drops
                // and landing resumes seamlessly from the exact vault yaw with zero snap!
                _standingFacing = pawn.Rotation.Yaw;
                _appliedStandingFacing = pawn.Rotation.Yaw;
                _movementFacing = null;
                _bodyObserve?.Invoke(pawn.Ptr, pawn.Rotation.Yaw, 0, 1);
            }
            else if (!shallowDrop)
            {
                BodyTick(pawn, (gate==0 || hitReactionGate) && _traversalPose!="railing balance");
            }
            PublishLocomotion(pawn,gate==0);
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

[ScriptComponent]
public sealed class FirstPersonPlayerPoseHook : ScriptComponent<RPawnPlayer>
{
    [ComponentRedirect(nameof(RPawnPlayer.GetDesiredPoseType))]
    private RPawnPlayer.EBatmanPoseType GetDesiredPoseType()
    {
        var desired = Owner.GetDesiredPoseType();
        return (int)desired == 1 ? (RPawnPlayer.EBatmanPoseType)0 : desired;
    }
}

[ScriptComponent]
public sealed class FirstPersonCombatWalkHook : ScriptComponent<RPlayerControllerCombat>
{
    internal static bool FakeOutOfCombat;
    private static int _intercepted;

    [ComponentRedirect(nameof(RPlayerControllerCombat.IsInCombat))]
    private bool IsInCombat(bool bForceCheck)
    {
        if (FakeOutOfCombat)
        {
            if (++_intercepted == 1 || _intercepted == 100)
                BmSDK.Framework.Debug.Log($"AKVR IsInCombat spoofed false while walking (count={_intercepted})");
            return false;
        }
        return Owner.IsInCombat(bForceCheck);
    }
}
