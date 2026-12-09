using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Game-thread only. Probing a formation never counts as a completed exchange.
internal sealed class ShadowExchange
{
    internal nint First, Second, Group;
    internal float OpensAt;
    internal bool PairActive => Second != 0;
    private nint lastSolo;
    private int solos, usedHands, defendedPawns;
    private bool defendedSolo;

    internal bool AllowsSolo(nint pawn, float now, bool alternatives) =>
        First == 0 && now >= OpensAt &&
        (pawn != lastSolo || !alternatives || now >= OpensAt + .25f);
    internal bool AllowsPair(float now) =>
        First == 0 && now >= OpensAt && solos >= 2 && defendedSolo;
    internal void Start(nint pawn, nint group)
    {
        First = pawn;
        Group = group;
        usedHands = defendedPawns = 0;
    }
    internal bool IsDefended(nint pawn) =>
        pawn != 0 && (pawn == First && (defendedPawns & 1) != 0 || pawn == Second && (defendedPawns & 2) != 0);
    internal bool CanCounter(nint pawn, int hand) =>
        !PairActive || (!IsDefended(pawn) && (pawn == First || pawn == Second) && (usedHands & (1 << hand)) == 0);
    internal void Defend(nint pawn, int hand)
    {
        if (pawn == 0 || (pawn != First && pawn != Second)) return;
        usedHands |= 1 << hand;
        defendedPawns |= pawn == First ? 1 : 2;
    }
    internal void Finish(float now, float interval)
    {
        if (First == 0) return;
        if (PairActive) { solos = 0; defendedSolo = false; }
        else { solos = Math.Min(2, solos + 1); defendedSolo |= usedHands != 0; }
        lastSolo = PairActive ? 0 : First;
        First = Second = Group = 0;
        OpensAt = now + interval;
    }
    internal void Reset()
    {
        First = Second = Group = lastSolo = 0;
        solos = usedHands = defendedPawns = 0;
        OpensAt = 0;
        defendedSolo = false;
    }
}

[Script]
public sealed unsafe class ShadowEnemyAi : Script
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    private static delegate* unmanaged<int> mode, firstPerson, suppress;
    private static readonly ShadowExchange exchange = new();
    private static RPawnPlayerBm? player;
    private static RBMCombatManager? manager;
    private static RPawnVillain? first, second;
    private static nint firstMove;
    private static long movementStartsAt;
    // Shadow build 350961: StartEnemyAttack stamps unscaled time. AC_Tick at
    // 0x1F55550 waits 0.16 s before integrating hand travel for either attacker.
    internal static bool SampleMovement(long now) => exchange.First == 0 || now >= movementStartsAt || !Enabled;
    internal static bool IsDefended(nint pawn) => exchange.IsDefended(pawn) && Enabled;
    internal static Func<nint, bool>? IsEnemyHeld { get; set; }
    internal static Func<bool>? IsPlayerHoldingEnemy { get; set; }
    internal static Func<nint, bool>? IsEnemyGrounded { get; set; }
    internal static Func<bool>? IsPlayerGroundTakedown { get; set; }
    private static bool Held(nint pawn) => pawn != 0 &&
        (IsEnemyHeld?.Invoke(pawn) == true || IsEnemyGrounded?.Invoke(pawn) == true);
    private static bool PlayerHolding() => IsPlayerHoldingEnemy?.Invoke() == true || IsPlayerGroundTakedown?.Invoke() == true;
    private static bool draining, spawning, checkingFormation;
    private static RPawnVillain? candidate1, candidate2;
    private static float probeTime = -1;

    public override void Main()
    {
        var mod = GetModuleHandleW("dinput8Hooked.dll");
        if (mod == 0 || !NativeLibrary.TryGetExport(mod, "akvr_shadow_enemy_ai", out var m) ||
            !NativeLibrary.TryGetExport(mod, "akvr_fp_tracked_prompts", out var fp) ||
            !NativeLibrary.TryGetExport(mod, "akvr_combat_no_enemy_attacks", out var off)) return;
        mode = (delegate* unmanaged<int>)m;
        firstPerson = (delegate* unmanaged<int>)fp;
        suppress = (delegate* unmanaged<int>)off;
    }
    private static bool Enabled => mode != null && mode() == 1 && firstPerson() == 1 && suppress() == 0;
    internal static bool PairActive => exchange.PairActive && Enabled;
    internal static bool HandCanCounter(nint pawn, int hand) => !PairActive || exchange.CanCounter(pawn, hand);
    internal static void Defended(nint pawn, int hand) => exchange.Defend(pawn, hand);

    private static void Clear()
    {
        player = null;
        manager = null;
        first = second = null;
        firstMove = 0;
        candidate1 = candidate2 = null;
        draining = spawning = false;
        probeTime = -1;
        exchange.Reset();
    }
    public override void OnUnload()
    {
        Clear();
        mode = null;
    }
    public override void OnTick()
    {
        if (!Enabled || Game.GetPlayerController(0) is not RPlayerControllerCombat { IsValid: true, bCinematicMode: false } pc ||
            pc.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } local ||
            local.CombatManager is not { IsValid: true } combat ||
            (!pc.IsInCombat() && !combat.IsOtherCombatantInCombatRange(local)))
        {
            if (player != null) Clear();
            return;
        }
        Bind(local, combat);
        Refresh(local.WorldInfo.TimeSeconds);
    }
    private static void Bind(RPawnPlayerBm local, RBMCombatManager combat)
    {
        if (player?.Ptr != local.Ptr || manager?.Ptr != combat.Ptr)
        {
            Clear();
            player = local;
            manager = combat;
            draining = true;
        }
    }
    private static bool Melee(GameObject? move) => move is RCombatMove_VillainAttack &&
        move is not (RCombatMove_PredAttack or MCombatMove_BlackMaskGunShot or
            RCombatMove_VillainRifleAttack or RCombatMove_VillainRifleBatmobileAttack or
            RCombatMove_VillainRobotRifleAttack or RCombatMove_VillainThrowHeavyObject or
            RCombatMove_VillainSmokeBombReaction or RCombatMove_VillainUseJammedGun or
            MCombatMove_VillainStickyConcussionGrenadeReaction or RCombatMove_VillainMultiCleaverThrow);

    private static bool IsActiveMove(RPawnVillain? pawn, nint move) =>
        move != 0 && pawn is { IsValid: true, Health: > 0 } && pawn.CombatMove?.Ptr == move;
    private static void Refresh(float now)
    {
        if (draining && manager is { IsValid: true } combat)
        {
            var actors = combat.UniqueCombatantList;
            for (int i = 0; i < actors.Count; i++)
            {
                var move = actors[i].Pawn?.CombatMove;
                if (move is RCombatMove_VillainSimultaneousAttack group && group.Target == player ||
                    move is RCombatMove_VillainAttack attack && attack.Target == player && Melee(attack)) return;
            }
            draining = false;
        }
        if (!spawning && exchange.First != 0 && !IsActiveMove(first, firstMove) && !IsActiveMove(second, exchange.Group))
        {
            exchange.Finish(now, 1f + Random.Shared.NextSingle());
            first = second = null;
            firstMove = 0;
        }
    }
    private static bool CanStartSolo(RPawnVillain pawn, float now)
    {
        Refresh(now);
        return !draining && exchange.AllowsSolo(pawn.Ptr, now, manager!.UniqueCombatantList.Count > 1);
    }

    // The stock implicit-class path first checks GetPDD, selects the attack class once,
    // then uses the same SpawnMove/OnSpawnMove sequence as AttackTargetPawnWithClass.
    [Redirect(typeof(RBMBehaviour_Combat), nameof(RBMBehaviour_Combat.AttackTargetPawn))]
    private static bool Attack(RBMBehaviour_Combat self)
    {
        if (self.Villain is { IsValid: true } held &&
            (Held(held.Ptr) || (PlayerHolding() && held.GetTargetPawn() is RPawnPlayerCombat)))
            return false;
        if (!Enabled || self.Villain is not { IsValid: true } pawn ||
            !Applies(pawn, pawn.GetTargetPawn()) || CanStartSolo(pawn, player!.WorldInfo.TimeSeconds))
            return self.AttackTargetPawn();
        if (self.HostPawn?.GetPDD() is { Debug_Combat_CanAttack: false }) return false;
        var chosen = self.GetAttackMoveClass();
        return chosen != null && !Melee(chosen.DefaultObject) && self.AttackTargetPawnWithClass(chosen);
    }

    // WithClass returns a success flag to the director. Refuse a denied request before OnSpawnMove.
    [Redirect(typeof(RBMBehaviour_Combat), nameof(RBMBehaviour_Combat.AttackTargetPawnWithClass))]
    private static bool AttackWithClass(RBMBehaviour_Combat self, Class AttackMoveClass)
    {
        if (self.Villain is { IsValid: true } held &&
            (Held(held.Ptr) || (PlayerHolding() && held.GetTargetPawn() is RPawnPlayerCombat)))
            return false;
        if (Enabled && Melee(AttackMoveClass?.DefaultObject) &&
            self.Villain is { IsValid: true } pawn && Applies(pawn, pawn.GetTargetPawn()) &&
            !CanStartSolo(pawn, player!.WorldInfo.TimeSeconds)) return false;
        return self.AttackTargetPawnWithClass(AttackMoveClass);
    }

    [Redirect(typeof(RBMCombatManager), nameof(RBMCombatManager.GetMaxSimCounterers))]
    private static int GroupLimit(RBMCombatManager self)
    {
        int limit = self.GetMaxSimCounterers();
        if (!Enabled || self.Ptr != manager?.Ptr || player is not { IsValid: true }) return limit;
        float now = player!.WorldInfo.TimeSeconds;
        Refresh(now);
        // The manager also serves authored encounters and allied combatants.
        var roster = self.UniqueCombatantList;
        for (int i = 0; i < roster.Count; ++i)
        {
            if (roster[i].Pawn is { IsValid: true, Health: > 0 } member &&
                (member.IsBoss() || member.GetTargetPawn() is RPawnPlayerCombat other && other.Ptr != player.Ptr))
                return limit;
        }
        return Math.Min(limit, CanFormPair(now) ? 2 : 1);
    }

    private static bool Applies(RPawnVillain pawn, RPawnCombat? target)
    {
        if (!Enabled || target is not RPawnPlayerBm { IsValid: true, Health: > 0 } local ||
            pawn.IsBoss() || pawn.IsInPredatorAttack()) return false;
        // Selection can start a fight before the next script tick.
        if (player?.Ptr != local.Ptr || manager?.Ptr != local.CombatManager?.Ptr)
        {
            if (Game.GetPlayerController(0) is not RPlayerControllerCombat { IsValid: true, bCinematicMode: false } pc ||
                pc.Pawn?.Ptr != local.Ptr || local.CombatManager is not { IsValid: true } combat) return false;
            Bind(local, combat);
        }
        return true;
    }

    // Both stock AttackTargetPawn variants reach SpawnMove before initialising the attack.
    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.SpawnMove))]
    private static void Spawn(RPawnVillain self, Class MoveClass)
    {
        if ((Held(self.Ptr) || (PlayerHolding() && self.GetTargetPawn() is RPawnPlayerCombat)) &&
            MoveClass?.DefaultObject is RCombatMove_VillainAttack or RCombatMove_VillainSimultaneousAttack)
            return;
        if (!Enabled || !Melee(MoveClass?.DefaultObject) || !Applies(self, self.GetTargetPawn()))
        {
            self.SpawnMove(MoveClass);
            return;
        }
        float now = player!.WorldInfo.TimeSeconds;
        if (!CanStartSolo(self, now)) return;
        spawning = true;
        exchange.Start(self.Ptr, 0);
        movementStartsAt = Environment.TickCount64 + 160;
        first = self;
        try { self.SpawnMove(MoveClass); }
        finally
        {
            spawning = false;
            if (self.CombatMove is RCombatMove_VillainAttack attack && attack.Target == player)
                firstMove = attack.Ptr;
            else { exchange.First = 0; first = null; }
        }
    }
    private static bool PairCandidate(RPawnVillain pawn)
    {
        if (Held(pawn.Ptr) || PlayerHolding()) return false;
        var type = pawn.GetSimultaneousCounterBehaviourType();
        if (type is not (RPawnCombat.SimultaneousCounterBehaviourType.SCBT_Thug or
            RPawnCombat.SimultaneousCounterBehaviourType.SCBT_ThugPipe)) return false;
        return HeadsetGaze.TryReadView(out var eye, out _, out var forward) &&
            Vector3.Dot(Vector3.Normalize(pawn.Location + Vector3.UnitZ * pawn.BaseEyeHeight - eye), forward) >= .81915204f;
    }
    private static bool CanFormPair(float now)
    {
        if (draining || !exchange.AllowsPair(now) || player == null || manager == null) return false;
        if (now == probeTime) return candidate2 != null;
        probeTime = now;
        candidate1 = candidate2 = null;
        float nearest = float.PositiveInfinity, next = float.PositiveInfinity;
        // Select the whole formation before the native manager allocates a shared move.
        var roster = manager.UniqueCombatantList;
        checkingFormation = true;
        try
        {
            for (int i = 0; i < roster.Count; ++i)
            {
                var pawn = roster[i].Pawn;
                if (pawn is not { IsValid: true, Health: > 0 } || pawn.GetTargetPawn()?.Ptr != player.Ptr ||
                    pawn.IsBoss() || pawn.IsInPredatorAttack() || !PairCandidate(pawn) ||
                    !pawn.CanBeInSimultaneousAttack(player)) continue;
                float distance = Vector3.DistanceSquared(pawn.Location, player.Location);
                if (distance < nearest)
                {
                    candidate2 = candidate1; next = nearest;
                    candidate1 = pawn; nearest = distance;
                }
                else if (distance < next && pawn.Ptr != candidate1?.Ptr)
                {
                    candidate2 = pawn; next = distance;
                }
            }
        }
        finally { checkingFormation = false; }
        return candidate2 != null;
    }

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.CanBeInSimultaneousAttack))]
    private static bool Candidate(RPawnVillain self, RPawnPlayerCombat AttackingPlayer)
    {
        if (!self.CanBeInSimultaneousAttack(AttackingPlayer)) return false;
        if (checkingFormation || !Applies(self, AttackingPlayer)) return true;
        float now = player!.WorldInfo.TimeSeconds;
        Refresh(now);
        if (exchange.Group != 0 && exchange.Second == 0)
            return (self.Ptr == candidate1?.Ptr || self.Ptr == candidate2?.Ptr) && PairCandidate(self);
        return CanFormPair(now) && (self.Ptr == candidate1?.Ptr || self.Ptr == candidate2?.Ptr);
    }
    [Redirect(typeof(RCombatMove_VillainSimultaneousAttack), nameof(RCombatMove_VillainSimultaneousAttack.AddVillain))]
    private static void Join(RCombatMove_VillainSimultaneousAttack self, RPawnVillain Villain)
    {
        if (!Applies(Villain, self.Target ?? Villain.GetTargetPawn()) ||
            (draining && self.VillainList.Count > 0))
        {
            self.AddVillain(Villain);
            return;
        }
        float now = player!.WorldInfo.TimeSeconds;
        if (exchange.Group != self.Ptr)
        {
            Refresh(now);
            if (!CanFormPair(now) ||
                candidate1 is not { IsValid: true } a || candidate2 is not { IsValid: true } b ||
                (Villain.Ptr != a.Ptr && Villain.Ptr != b.Ptr) || !PairCandidate(a) || !PairCandidate(b)) return;
            first = Villain;
            firstMove = self.Ptr;
            exchange.Start(Villain.Ptr, self.Ptr);
            movementStartsAt = Environment.TickCount64 + 160;
        }
        else
        {
            if (Villain.Ptr == exchange.First || exchange.Second != 0 ||
                (Villain.Ptr != candidate1?.Ptr && Villain.Ptr != candidate2?.Ptr)) return;
            second = Villain;
            exchange.Second = Villain.Ptr;
        }
        spawning = true;
        try { self.AddVillain(Villain); }
        finally { spawning = false; }
    }
}

