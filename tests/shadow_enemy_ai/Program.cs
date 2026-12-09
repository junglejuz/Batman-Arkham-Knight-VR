using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AKVRRoomscale;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Framework;

internal static unsafe class Program
{
    private static int shadow = 1, fp = 1, suppressed;
    [UnmanagedCallersOnly] private static int Mode() => shadow;
    [UnmanagedCallersOnly] private static int Fp() => fp;
    [UnmanagedCallersOnly] private static int Suppress() => suppressed;
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "mode")]
    private static extern ref delegate* unmanaged<int> ModeReader(ShadowEnemyAi script);
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "firstPerson")]
    private static extern ref delegate* unmanaged<int> CameraReader(ShadowEnemyAi script);
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "suppress")]
    private static extern ref delegate* unmanaged<int> OverrideReader(ShadowEnemyAi script);
    private static object? Call(string fn, params object[] args) =>
        typeof(ShadowEnemyAi).GetMethod(fn, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);
    private static void Check(bool ok, string check)
    {
        if (!ok) throw new InvalidOperationException(check);
    }
    public static void Main()
    {
        var script = new ShadowEnemyAi();
        ModeReader(script) = &Mode; CameraReader(script) = &Fp; OverrideReader(script) = &Suppress;
        var player = new RPawnPlayerBm();
        Game.Controller.Pawn = player;
        var manager = player.CombatManager;
        var a = new RPawnVillain { Target = player };
        var b = new RPawnVillain { Target = player };
        var c = new RPawnVillain { Target = player };
        foreach (var pawn in new[] { a, b, c }) manager.UniqueCombatantList.Add(new(pawn));
        var melee = new Class { DefaultObject = new RCombatMove_VillainAttack() };
        void Spawn(RPawnVillain pawn) => Call("Spawn", pawn, melee);
        bool Candidate(RPawnVillain pawn) => (bool)Call("Candidate", pawn, player)!;
        void Tick(float time) { player.WorldInfo.TimeSeconds = time; script.OnTick(); }
        void End() { a.CombatMove = b.CombatMove = c.CombatMove = null; script.OnTick(); }
        foreach (int fps in new[] { 45, 72, 90, 120 })
        {
            fp = 0; script.OnTick(); fp = 1; Tick(0);
            Check(!Candidate(a), "starts solo");
            Spawn(a); Spawn(b); Spawn(c);
            Check(a.CombatMove != null && b.CombatMove == null && c.CombatMove == null, "three same-frame solo requests");
            Check(!ShadowEnemyAi.SampleMovement(Environment.TickCount64) &&
                ShadowEnemyAi.SampleMovement(Environment.TickCount64 + 161), "unscaled motion sampling gate");
            ShadowEnemyAi.Defended(a.Ptr, 0); End();
            for (int i = 1; i < fps; i++) { Tick(i/(float)fps); Spawn(b); Check(b.CombatMove == null, "recovery before one second"); }
            Tick(2.01f); Spawn(b); Check(b.CombatMove != null && !Candidate(a), "second solo takes its turn"); End();
            Tick(5);
            c.Location = -System.Numerics.Vector3.UnitX;
            Check(!Candidate(c), "rear candidate");
            c.Location = System.Numerics.Vector3.UnitX; c.Counterable = false;
            Check(!Candidate(c), "native counter eligibility"); c.Counterable = true;
            Check(Candidate(a) && Candidate(b) && !Candidate(c), "two front candidates, no third");
            var group = new RCombatMove_VillainSimultaneousAttack { Target = player };
            Call("Join", group, a); Call("Join", group, b); Call("Join", group, c); Spawn(c);
            Check(group.VillainList.Count == 2 && c.CombatMove == null && ShadowEnemyAi.PairActive, "native triple and competing solo");
            int hand = fps % 3 == 0 ? 1 : 0;
            var defender = fps == 72 ? b : a;
            var partner = defender == a ? b : a;
            ShadowEnemyAi.Defended(defender.Ptr, hand);
            Check(!ShadowEnemyAi.HandCanCounter(partner.Ptr, hand) && ShadowEnemyAi.HandCanCounter(partner.Ptr, 1-hand)
                && !ShadowEnemyAi.HandCanCounter(defender.Ptr, 1-hand), "independent hands and attackers");
            // A missed second parry also releases both slots on the native attack's end.
            if (fps != 45) ShadowEnemyAi.Defended(partner.Ptr, 1-hand);
            End(); Tick(8);
            Check(!Candidate(a), "two fresh solos required after pair");
        }
        var weapon = new Class { DefaultObject = new RCombatMove_VillainRifleAttack() };
        Spawn(a); Call("Spawn", b, weapon); Check(b.CombatMove != null, "gun bypass during occupied slot"); End();
        fp = 0; Tick(9); Spawn(a); Spawn(b); Spawn(c);
        Check(a.CombatMove != null && b.CombatMove != null && c.CombatMove != null, "third-person parity");
        fp = 1; Tick(9);
        var inherited = a.CombatMove;
        Spawn(a);
        Check(a.CombatMove == inherited && (int)Call("GroupLimit", manager)! == 1, "existing moves finish on mode change");
        End(); Tick(12);
        Spawn(a);
        var behaviour = new RBMBehaviour_Combat { Villain = b };
        Check(!(bool)Call("Attack", behaviour)! && !(bool)Call("AttackWithClass", behaviour, melee)!,
            "denied attacks report failure before the move callback");
        b.Boss = true; Spawn(b); Check(b.CombatMove != null, "authored boss bypass"); b.Boss = false;
        c.Predator = true; Spawn(c); Check(c.CombatMove != null, "predator bypass"); c.Predator = false;
        End();
        Game.Controller.Combat = false; Tick(12.1f); Game.Controller.Combat = true;
        Spawn(c); Check(c.CombatMove != null, "a new fight can start before the next tick");
        End();
        var replacement = new RPawnPlayerBm();
        Game.Controller.Pawn = replacement; a.Target = replacement; Spawn(a);
        Check(a.CombatMove is RCombatMove_VillainAttack { Target: var target } && target == replacement, "replacement pawn");
        a.CombatMove = null; a.Target = player; Game.Controller.Pawn = player;
        shadow = 0; script.OnTick(); Check((int)Call("GroupLimit", manager)! == 3, "Knight restores stock limit");
        shadow = 1; suppressed = 1; script.OnTick();
        Check((int)Call("GroupLimit", manager)! == 3, "testing override owns suppression");
        script.OnUnload();
        Console.WriteLine("Shadow attack admission and counter replays passed at 45, 72, 90 and 120 Hz.");
    }
}
