using System.Numerics;

namespace BmSDK
{
    public class GameObject
    {
        private static int next;
        public nint Ptr { get; } = ++next;
        public bool IsValid = true;
    }
    public class Class : GameObject { public GameObject? DefaultObject; }
}
namespace BmSDK.Framework
{
    public class ScriptAttribute : Attribute { }
    public class RedirectAttribute(Type type, string name) : Attribute { public string Target => type.Name + "." + name; }
    public class Script { public virtual void Main() {} public virtual void OnTick() {} public virtual void OnUnload() {} }
    public static class Game { public static BmGame.RPlayerControllerCombat Controller = new(); public static object GetPlayerController(int index) => Controller; }
}
namespace BmSDK.BmGame
{
    public class RPawnCombat : GameObject { public enum SimultaneousCounterBehaviourType { SCBT_Thug, SCBT_ThugPipe, Other } }
    public class RPawnPlayerCombat : RPawnCombat {}
    public class RPlayerControllerCombat : GameObject { public bool bCinematicMode; public bool Combat = true; public RPawnPlayerCombat? Pawn; public bool IsInCombat() => Combat; }
    public class Clock { public float TimeSeconds; }
    public class RBMCombatManager : GameObject
    {
        public record struct Combatant(RPawnVillain Pawn);
        public List<Combatant> UniqueCombatantList = new();
        public int GetMaxSimCounterers() => 3;
        public bool IsOtherCombatantInCombatRange(RPawnPlayerCombat player) => false;
    }
    public class RPawnVillain : RPawnCombat
    {
        public int Health = 10;
        public float BaseEyeHeight;
        public Vector3 Location = Vector3.UnitX;
        public bool Boss, Predator, Counterable = true;
        public SimultaneousCounterBehaviourType Weapon;
        public bool IsBoss() => Boss;
        public bool IsInPredatorAttack() => Predator;
        public RPawnPlayerCombat? Target;
        public RPawnPlayerCombat? GetTargetPawn() => Target;
        public GameObject? CombatMove;
        public void SpawnMove(Class? move)
        {
            if (move?.DefaultObject is RCombatMove_VillainAttack) CombatMove = new RCombatMove_VillainAttack { Target = Target };
        }
        public bool CanBeInSimultaneousAttack(RPawnPlayerCombat player) => Counterable;
        public SimultaneousCounterBehaviourType GetSimultaneousCounterBehaviourType() => Weapon;
    }
    public class RCombatMove_VillainAttack : GameObject { public RPawnPlayerCombat? Target; }
    public class RCombatMove_VillainSimultaneousAttack : GameObject
    {
        public RPawnPlayerCombat? Target;
        public List<RPawnVillain> VillainList = new();
        public void AddVillain(RPawnVillain pawn) { VillainList.Add(pawn); pawn.CombatMove = this; }
    }
    public class DebugData { public bool Debug_Combat_CanAttack = true; }
    public class Host { public DebugData? GetPDD() => null; }
    public class RBMBehaviour_Combat
    {
        public Host? HostPawn;
        public RPawnVillain Villain = new();
        public Class GetAttackMoveClass() => new() { DefaultObject = new RCombatMove_VillainAttack() };
        public bool AttackTargetPawnWithClass(Class? move) => move != null;
        public bool AttackTargetPawn() => true;
    }
    public class RCombatMove_PredAttack : RCombatMove_VillainAttack {}
    public class MCombatMove_BlackMaskGunShot : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainRifleAttack : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainRifleBatmobileAttack : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainRobotRifleAttack : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainThrowHeavyObject : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainSmokeBombReaction : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainUseJammedGun : RCombatMove_VillainAttack {}
    public class MCombatMove_VillainStickyConcussionGrenadeReaction : RCombatMove_VillainAttack {}
    public class RCombatMove_VillainMultiCleaverThrow : RCombatMove_VillainAttack {}
}
namespace BmSDK.BmScript
{
    public class RPawnPlayerBm : BmSDK.BmGame.RPawnPlayerCombat
    {
        public Vector3 Location; public int Health = 100; public BmSDK.BmGame.Clock WorldInfo = new(); public BmSDK.BmGame.RBMCombatManager CombatManager = new();
    }
}
namespace AKVRRoomscale
{
    internal static class HeadsetGaze
    {
        internal static bool TryReadView(out Vector3 eye, out float yaw, out Vector3 forward)
        { eye = Vector3.Zero; yaw = 0; forward = Vector3.UnitX; return true; }
    }
}
