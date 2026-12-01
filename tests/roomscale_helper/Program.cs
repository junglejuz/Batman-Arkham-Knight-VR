using System.Numerics;
using System.Reflection;
using AKVRRoomscale;
using BmSDK.BmGame;
using BmSDK.Framework;

// Exercise the real helper without loading the game, DLL or SDK. In particular,
// a plain RPlayerController must work without the optional Combat subclass.
internal static class Program {
    static int eligible,gate=-1,completed;
    static bool bodyEnabled=true;
    static int bodyResult=-99;
    static int bodyRequest=1;
    static bool physicalStep = true;
    static int BodyQuery(IntPtr actor,int allowed,int yaw,out int target,out float dt) { target=bodyRequest==2?yaw:16384; dt=.01f; return bodyEnabled && allowed>0?bodyRequest:0; }
    static void BodyReport(int result) { bodyResult=result; }
    static void Bind(RoomscaleScript script,string fieldName,string method) {
        var field=typeof(RoomscaleScript).GetField(fieldName,BindingFlags.NonPublic|BindingFlags.Instance)!;
        field.SetValue(script,Delegate.CreateDelegate(field.FieldType,typeof(Program).GetMethod(method,BindingFlags.NonPublic|BindingFlags.Static)!));
    }
    static ulong Prepare(IntPtr actor,int allowed,float x,float y,float z,out float dx,out float dy) {
        dx=dy=0; if(allowed<=0 || !physicalStep) return 0;
        if(actor==IntPtr.Zero) throw new Exception("missing actor");
        ++eligible; dx=1; return 7;
    }
    static int Complete(ulong token,IntPtr actor,float x,float y,float z) {
        if(token!=7 || x!=1 || y!=0 || z!=0) throw new Exception("invalid actual-move acknowledgement");
        ++completed; return 1;
    }
    static void Report(int value,int physics) { gate=value; }
    static RoomscaleScript NewScript() {
        var script=new RoomscaleScript();
        foreach(var pair in new[]{("_prepare",nameof(Prepare)),("_complete",nameof(Complete)),("_report",nameof(Report))}) {
            var field=typeof(RoomscaleScript).GetField(pair.Item1,BindingFlags.NonPublic|BindingFlags.Instance)!;
            field.SetValue(script,Delegate.CreateDelegate(field.FieldType,typeof(Program).GetMethod(pair.Item2,BindingFlags.NonPublic|BindingFlags.Static)!));
        }
        return script;
    }
    static void Check(bool value) { if(!value) throw new Exception($"helper regression: gate {gate}, eligible {eligible}, complete {completed}"); }
    static void Main() {
        // No coarse target steps; short-way wrap and bounded angular velocity.
        float smoothed=0,velocity=0;
        for(int i=0;i<1000;++i) {
            float previousVelocity=velocity;
            float next=BodyFacingPolicy.Step(smoothed,90,.01f,ref velocity);
            Check(MathF.Abs(velocity)<=180.0001f && MathF.Abs(velocity-previousVelocity)<=7.201f);
            Check(MathF.Abs(BodyFacingPolicy.Delta(next,smoothed))<=1.8001f); smoothed=next;
        }
        Check(MathF.Abs(smoothed-90)<.01f);
        velocity=0; Check(BodyFacingPolicy.Delta(BodyFacingPolicy.Step(179,-179,.01f,ref velocity),179)>0);
        Check(BodyFacingPolicy.Step(0,90,1,ref velocity)==0 && velocity==0);
        velocity=30; Check(BodyFacingPolicy.Step(0,90,0,ref velocity)==0 && velocity==30);
        velocity=0; Check(BodyFacingPolicy.Step(0,1,.01f,ref velocity)>0); // small corrections outside free look
        smoothed=0; velocity=0;
        for(int i=0;i<1000;++i) {
            float oldVelocity=velocity,goal=i<250?90:-90;
            float next=BodyFacingPolicy.Step(smoothed,goal,.01f,ref velocity);
            Check(MathF.Abs(velocity-oldVelocity)<=7.201f && MathF.Abs(BodyFacingPolicy.Delta(next,smoothed))<=1.8001f);
            smoothed=next;
        }
        Check(MathF.Abs(smoothed+90)<.01f);
        Game.Controller=new RPlayerController { Pawn=new RPawnPlayer() };
        var script=NewScript();
        // Real report: ticks arrive but OnEnterGame never did. The live pawn
        // must determine eligibility rather than a latched lifecycle flag.
        script.OnTick();
        Check(eligible==1 && completed==1 && gate==0);
        Game.Controller.bCinematicMode=true; script.OnTick(); Check(eligible==1 && gate==5);
        Game.Controller.bCinematicMode=false;
        ((RPawnPlayer)Game.Controller.Pawn!).bCollideWorld=false; script.OnTick(); Check(eligible==1 && gate==12);
        ((RPawnPlayer)Game.Controller.Pawn!).bCollideWorld=true;
        Game.Controller.Pawn=null; script.OnTick(); Check(eligible==1 && gate==4);
        script.OnEnterMenu(); script.OnTick(); Check(eligible==1 && gate==4);
        Game.Controller.Pawn=new RPawnPlayer();
        script=NewScript(); script.OnLoad(); script.OnTick();
        Check(eligible==2 && completed==2 && gate==0);
        // Missing viewport/player during loading must recover without entry.
        script=NewScript(); Game.MissingPlayer=true; script.OnTick();
        Check(eligible==2 && gate==3);
        Game.MissingPlayer=false; Game.Controller.Pawn=new RPawnPlayer(); script.OnTick();
        Check(eligible==3 && completed==3 && gate==0);
        var bodyPawn=new RPawnPlayer(); Game.Controller.Pawn=bodyPawn;
        script=NewScript(); Bind(script,"_bodyQuery",nameof(BodyQuery)); Bind(script,"_bodyReport",nameof(BodyReport));
        script.OnTick(); Check(bodyResult==1 && bodyPawn.Rotation.Yaw>0 && bodyPawn.Rotation.Yaw<.04f && bodyPawn.FaceCalls==0);
        float firstYaw=bodyPawn.Rotation.Yaw;
        bodyRequest=2; bodyPawn.Location=default; script.OnTick();
        Check(bodyPawn.Rotation.Yaw==firstYaw && bodyPawn.FaceCalls==0); // entering free look stops residual motor velocity
        float heldYaw=bodyPawn.Rotation.Yaw;
        bodyPawn.Anim.Transition=true; bodyPawn.Location=default; script.OnTick(); Check(bodyResult==2 && bodyPawn.Rotation.Yaw==heldYaw);
        bodyPawn.Anim.Transition=false; bodyRequest=1;
        heldYaw=bodyPawn.Rotation.Yaw;
        bodyEnabled=false; bodyPawn.Location=default; script.OnTick(); Check(bodyPawn.Rotation.Yaw==heldYaw && bodyPawn.StopCalls==0);
        bodyEnabled=true; bodyPawn.Location=default; script.OnTick();
        // Another native system takes ownership; disabling must not reset it.
        bodyPawn.DesiredRotation=new BmSDK.Rotator { Yaw=45 }; bodyPawn.bDesiredRotationSet=true; bodyPawn.Location=default;
        script.OnTick(); Check(bodyResult==2 && bodyPawn.DesiredRotation.Yaw==45);
        bodyEnabled=false; bodyPawn.Location=default; script.OnTick(); Check(bodyPawn.bDesiredRotationSet && bodyPawn.DesiredRotation.Yaw==45);
        bodyEnabled=true; bodyPawn.bLockDesiredRotation=true; bodyPawn.Location=default; script.OnTick(); Check(bodyResult==2 && bodyPawn.DesiredRotation.Yaw==45);
        bodyPawn.bLockDesiredRotation=false; bodyPawn.bDesiredRotationSet=false;
        bodyPawn.Anim.PosePlayer.FaceAtRequest.Target=default;
        bodyPawn.Location=default; script.OnTick();
        int stopped=bodyPawn.StopCalls;
        var takeover=bodyPawn.Anim.PosePlayer.FaceAtRequest.Target; takeover.Active=true; takeover.Position=new Vector3(1,0,0); takeover.Description=99;
        bodyPawn.Anim.PosePlayer.FaceAtRequest.Target=takeover;
        heldYaw=bodyPawn.Rotation.Yaw; bodyPawn.Location=default; script.OnTick(); Check(bodyResult==2 && bodyPawn.Rotation.Yaw==heldYaw);
        bodyEnabled=false; bodyPawn.Location=default; script.OnTick();
        Check(bodyPawn.StopCalls==stopped && bodyPawn.Anim.PosePlayer.FaceAtRequest.Target.Description==99);
        physicalStep = false;
        bodyEnabled = true;
        var plantedPawn = new RPawnPlayer { Location = new Vector3(50, 25, 10) };
        Game.Controller.Pawn = plantedPawn;
        var start = plantedPawn.Location;
        for (int i = 0; i < 100; ++i) script.OnTick();
        Check(plantedPawn.Rotation.Yaw > 80 && plantedPawn.Location == start);
        Console.WriteLine("PASS planted turn: yaw changes while the pawn remains at its original location");
        Console.WriteLine("PASS real roomscale helper: missing world entry, base controller, actual movement, cinematic/collision/menu gates, hot reload, loading recovery");
        Console.WriteLine("PASS body helper: continuous motor, bounded acceleration/speed, small headings, native ownership/animation, no face requests, stop on disable");
    }
}
namespace BmSDK { public record struct Rotator { public float Pitch,Yaw,Roll; } }
namespace BmSDK.Framework {
    [AttributeUsage(AttributeTargets.Class)] public sealed class ScriptAttribute:Attribute { }
    [AttributeUsage(AttributeTargets.Method)] public sealed class RedirectAttribute : Attribute {
        public RedirectAttribute(Type owner, string method) { }
    }
    public abstract class Script { public virtual void OnEnterMenu(){} public virtual void OnEnterGame(){} public virtual void OnUnload(){} public virtual void OnTick(){} public virtual void OnLoad(){} }
    public static class Game {
        public static RPlayerController Controller=new();
        public static bool MissingPlayer;
        public static RPlayerController GetPlayerController(int index)=>MissingPlayer?throw new InvalidOperationException("viewport not ready"):Controller;
    }
    public static class Debug { public static void Log(string message) { } }
}
namespace BmSDK.Engine {
    public class Actor {
        public enum EPhysics { PHYS_None,PHYS_Walking,PHYS_Falling,PHYS_Driving,PHYS_Flying,PHYS_Ladder,PHYS_Shimmying }
        public bool IsValid=true,bCollideActors=true,bBlockActors=true,bCollideWorld=true;
        public IntPtr Ptr=new(123);
        public EPhysics Physics=EPhysics.PHYS_Walking;
        public Actor? Base;
        public object? CollisionComponent=new();
        public Vector3 Location;
        public Vector3 Velocity;
        public BmSDK.Rotator Rotation,DesiredRotation;
        public bool IgnoreYaw;
        public void SetYawRadians(float value) { if(!IgnoreYaw) Rotation=new BmSDK.Rotator { Pitch=Rotation.Pitch,Yaw=value*(180/MathF.PI),Roll=Rotation.Roll }; }
        public Actor? Mesh;
        public BmSDK.Rotator GetRotation()=>Rotation;
        public bool bLockDesiredRotation,bDesiredRotationSet;
        public bool SetDesiredRotation(BmSDK.Rotator target,bool locked,bool unlock,float time,bool reset) { DesiredRotation=target; bDesiredRotationSet=true; return true; }
        public void ResetDesiredRotation() { bDesiredRotationSet=false; }
        public float MoveFraction=1;
        public bool Move(Vector3 delta) { Location+=delta*MoveFraction; return MoveFraction==1; }
        public bool FastTrace(Vector3 end, Vector3 start) => false;
    }
}
namespace BmSDK.BmGame {
    public class RPlayerController {
        public enum JumpSpaceResult { JSR_OK, Blocked }
        public bool IsValid=true,bCinematicMode,bForceCrouch,bInGlideKickPose,bCapeGlideDisabled;
        public bool bDisableUseCover,InSoftCover,bAimGadgetPressed,bAimingWithBatarang;
        public IntPtr Ptr = new(456);
        public BmSDK.Engine.Actor? Pawn,CurrentHidePoint;
        public RPlayerInput? PlayerInput;
        public BmSDK.Rotator Rotation;
        public bool IsRailingMode() => false;
        public bool IsActuallyRunning() => false;
        public Vector3 GetRailingJumpDirection() => default;
        public JumpSpaceResult CheckSpaceToJump(Vector3 direction, out Vector3 jump, out Vector3 landing) {
            jump = landing = default;
            return JumpSpaceResult.Blocked;
        }
        public bool CheckForDiveOffEdge(Vector3 direction) => false;
        public void JumpOffRailing(Vector3 direction, bool forced) { }
        public void AllowPlayerToFallOffEdges() { }
        public void UpdateControllerRotation(float dt, Vector3 movement) { }
        public void WalkingPlayerMovement(float dt) { }
        public void DisableCover(float duration) => bDisableUseCover = true;
        public void EnableCover() => bDisableUseCover = false;
    }
    public class RPlayerControllerCombat:RPlayerController { }
    public class RPlayerInput { public bool IsValid=true; public float aRawRHJoyRight; }
    public class RHidePoint_GargoyleBase : BmSDK.Engine.Actor { }
    public class RHidePointLedgePerch : BmSDK.Engine.Actor { }
    public static class RAnimUtil {
        public enum EFuzziness { FUZZ_Exact }
        public record struct FAnimTarget { public bool Active,EnableActor; public BmSDK.Engine.Actor? Actor; public int ActorBoneName,Description,PositionSpace; public Vector3 Position; }
    }
    public struct FaceRequest { public RAnimUtil.FAnimTarget Target; }
    public struct PoseState { public FaceRequest FaceAtRequest; }
    public class RAnimNode_Pose {
        public bool IsValid=true,ForceAnimatedAutomaticTransitionsOff,Transition;
        public PoseState PosePlayer;
        public bool IsInAnyAutomaticTransition(RAnimUtil.EFuzziness fuzz,out int id) { id=1; return Transition; }
        public bool IsInAnyTransition(RAnimUtil.EFuzziness fuzz) => Transition;
    }
    public class RPawnPlayerCombat : BmSDK.Engine.Actor {
        public object? CombatMove,RemovingCombatMove;
    }
    public class RPawnPlayer:RPawnPlayerCombat {
        public int Health=100,FaceCalls,StopCalls; public object? CurrentSpecialMove;
        public bool GoingToHangFromVantagePoint,ClimbingBackToVantagePoint,bIsCrouched,
            IsGrappling,IsLineLaunching,bGliding,bDoingAutonmousMovement;
        public RAnimNode_Pose Anim=new();
        public void FaceInDirection(Vector3 direction) { ++FaceCalls; Anim.PosePlayer.FaceAtRequest.Target=new RAnimUtil.FAnimTarget { Active=true,Position=direction }; }
        public void StopFaceAt() { ++StopCalls; Anim.PosePlayer.FaceAtRequest.Target=default; }
        public FakeAnimation? GetTransitionDominantAnim(int id)=>null;
        public float GetTransitionNormalizedTime(int id)=>0;
        public bool IsHangingFromGarg() => false;
        public Vector3 AdjustMovementDirection(Vector3 direction) => direction;
    }
    public class RCombatMove_BatmanHit { }
    public class FakeAnimation { public string GetPathName()=>"fake"; }
}
namespace BmSDK.BmScript {
    public class RPawnPlayerBm : BmSDK.BmGame.RPawnPlayer {
        public object? DrivenVehicle;
        public bool bCanCapeGlide;
    }
}
