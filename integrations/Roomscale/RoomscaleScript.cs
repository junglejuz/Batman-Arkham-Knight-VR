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
    private Prepare? _prepare;
    private Complete? _complete;
    private Report? _report;
    private BodyQuery? _bodyQuery;
    private BodyReport? _bodyReport;
    private BodyObserve? _bodyObserve;
    private RPawnPlayer? _motorPawn;
    private float _motorVelocity;
    private RPlayerController? _controller;
    private bool _fault;
    private long _nextResolve;
    private int _lastGate=-1;
    private long _nextGateLog;
    private long _nextBodyTrace;
    private int _bodyTraceCount;
    private float _traceActor=float.NaN,_traceMesh=float.NaN,_traceTarget=float.NaN;

    private void TraceBody(RPawnPlayer pawn,int desired,int request,int result=-1)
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
        BmSDK.Framework.Debug.Log($"AKVR body trace {_bodyTraceCount}: actor={actor:F2} meshWorld={mesh:F2} query={request} target={target:F2} result={result} transition={transition} clip={clip} progress={progress:F2} animOff={anim?.ForceAnimatedAutomaticTransitionsOff} lock={pawn.bLockDesiredRotation} controller={_controller?.Rotation.Yaw:F2}");
    }

    // Lifecycle notifications are advisory: some worlds never deliver entry.
    // Possessed pawn and native camera gates determine movement eligibility.
    public override void OnLoad() { _controller=null; _fault=false; }

    public override void OnEnterMenu() { BodyTick(null,false); _controller=null; }
    public override void OnEnterGame() { BodyTick(null,false); _controller=null; _fault=false; }
    public override void OnUnload() { BodyTick(null,false); _prepare?.Invoke(IntPtr.Zero,0,0,0,0,out _,out _); }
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
            var bodyVersion=GetProcAddress(module,"akvr_body_follow_api_version");
            var query=GetProcAddress(module,"akvr_body_follow_query");
            var bodyReport=GetProcAddress(module,"akvr_body_follow_report");
            var observe=GetProcAddress(module,"akvr_body_follow_observe");
            if(bodyVersion!=IntPtr.Zero && Marshal.GetDelegateForFunctionPointer<Version>(bodyVersion)()==2 && query!=IntPtr.Zero && bodyReport!=IntPtr.Zero && observe!=IntPtr.Zero) {
                _bodyQuery=Marshal.GetDelegateForFunctionPointer<BodyQuery>(query);
                _bodyReport=Marshal.GetDelegateForFunctionPointer<BodyReport>(bodyReport);
                _bodyObserve=Marshal.GetDelegateForFunctionPointer<BodyObserve>(observe);
            }
            BmSDK.Framework.Debug.Log("AKVR roomscale helper ready (body follow defaults off).");
            break;
        }
    }
    private static float AngleDelta(float a,float b) => MathF.IEEERemainder(a-b,360);
    private void BodyTick(RPawnPlayer? pawn,bool allowed)
    {
        if(_bodyQuery==null) return;
        try {
            if(_motorPawn!=pawn) { _motorPawn=pawn; _motorVelocity=0; }
            if(!allowed || pawn==null) { _bodyQuery(IntPtr.Zero,0,0,out _,out _); _bodyObserve?.Invoke(IntPtr.Zero,0,0,0); _motorVelocity=0; return; }
            int actual=(int)MathF.Round(pawn.Rotation.Yaw*(65536f/360f));
            int request=_bodyQuery(pawn.Ptr,1,actual,out int desired,out float dt);
            if(request==0) { _bodyObserve?.Invoke(IntPtr.Zero,0,0,0); _motorVelocity=0; return; }
            var anim=pawn.Anim;
            if(anim==null || !anim.IsValid) { _bodyReport?.Invoke(0); _motorVelocity=0; return; }
            bool transition=anim.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact,out var transitionId);
            _bodyObserve?.Invoke(pawn.Ptr,pawn.Rotation.Yaw,transition?1:0,anim.ForceAnimatedAutomaticTransitionsOff?1:0);
            var current=anim.PosePlayer.FaceAtRequest.Target;
            if(pawn.bLockDesiredRotation || pawn.bDesiredRotationSet || current.Active || transition) {
                _motorVelocity=0;
                _bodyReport?.Invoke(2); TraceBody(pawn,desired,request,2); return;
            }
            if(request==2 && desired==actual) {
                _motorVelocity=0;
                return;
            }
            float goal=desired*(360f/65536f);
            float before=pawn.Rotation.Yaw;
            float next=BodyFacingPolicy.Step(before,goal,dt,ref _motorVelocity);
            int result=0;
            if(MathF.Abs(AngleDelta(next,before))>.0001f) {
                pawn.SetYawRadians(next*(MathF.PI/180));
                float after=pawn.Rotation.Yaw;
                result=MathF.Abs(AngleDelta(after,before))>.0001f && MathF.Abs(AngleDelta(after,next))<.02f?1:0;
                _bodyReport?.Invoke(result);
            }
            _bodyObserve?.Invoke(pawn.Ptr,pawn.Rotation.Yaw,0,anim.ForceAnimatedAutomaticTransitionsOff?1:0);
            TraceBody(pawn,desired,request,result);
        } catch(Exception error) {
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
        if(_fault) { BodyTick(null,false); State(2); _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return; }
        // No local player during menu/loading is temporary, not a movement
        // fault. SDK GetPlayerController throws if the viewport is not ready.
        if(_controller==null || !_controller.IsValid) {
            try { _controller=Game.GetPlayerController(0); }
            catch(Exception) {
                _controller=null; BodyTick(null,false); State(3); _prepare(IntPtr.Zero,0,0,0,0,out _,out _); return;
            }
        }
        try {
            var pawn=_controller?.Pawn as RPawnPlayer;
            int gate=_controller==null || !_controller.IsValid ? 3 : pawn==null || !pawn.IsValid ? 4 :
                _controller.bCinematicMode ? 5 : pawn.Physics!=Actor.EPhysics.PHYS_Walking ? 6 : pawn.Health<=0 ? 7 :
                pawn.CurrentSpecialMove!=null ? 8 : pawn.CollisionComponent==null ? 9 : !pawn.bCollideActors ? 10 :
                !pawn.bBlockActors ? 11 : !pawn.bCollideWorld ? 12 : 0;
            if(gate==0 && pawn!.Base is Actor platform && platform.IsValid && platform.Physics!=Actor.EPhysics.PHYS_None) gate=13;
            State(gate,pawn!=null && pawn.IsValid?(int)pawn.Physics:-1);
            BodyTick(pawn,gate==0);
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
