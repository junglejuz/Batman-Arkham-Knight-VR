#nullable enable
using System;
using System.Collections.Generic;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Plays a real Arkham Knight clip (chosen per gesture in the Enemy Reaction Tuner) on an enemy through Rocksteady's
// own animation system. Thugs have no AnimNodeSlots (probe 2026-12-01); their hit reactions are pose transitions
// issued on the animation node (RAnimNode_Pose.ChangePose), not on the pawn.
//
//  1. Arm(enemy, profile, side) runs just BEFORE the hit: resolves the clip and hooks that enemy's node (once).
//  2. If the game's reaction calls the node's ChangePose during the hit, the hook swaps our clip into the transition.
//  3. Otherwise Commit() (right after the hit lands) starts the clip itself from the node's real stances.
//  4. Tick(): applies the clip's start trim, ends it at its end trim (blend back to the stance), and logs what plays.
internal static class EnemyAnimPlayer
{
    private const long WindowMs = 220;
    private const long LogWindowMs = 1500;

    private sealed class Pending
    {
        public AnimSequence Sequence = null!;
        public ClipChoice Choice = ClipChoice.None;
        public string Gesture = "";
        public long Until, LogUntil, StartedAt, VerifyAt, EndAt;
        public bool Consumed, Trimmed, Turned;
        public int Logged;
        public RPawnCombat? KoAttacker;
        public RAnimUtil_PosePlayer.FTransitionId Transition;
    }

    internal readonly record struct Stances(FName Movement, FName Weapon);

    private static readonly Dictionary<nint, Pending> PendingByEnemy = new();
    private static readonly Dictionary<nint, Stances> LastStances = new();
    private static readonly Dictionary<nint, RPawnVillain> Hooked = new();
    private static readonly Dictionary<nint, nint> NodeOwner = new(); // RAnimNode_Pose ptr -> enemy ptr
    private static readonly Dictionary<string, AnimSequence> Index = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Missing = new(StringComparer.Ordinal);
    private static long _nextIndex;

    // Same set priority as tools/EnemyReactionTuner/build_anim_library.py (thug skeleton first).
    private static readonly string[] SetPriority =
    {
        "TG_BM_Beatdown", "TG_BM_Counter", "TG_BM_BatClaw_Slam", "TG_BM_Aerial", "TG_BM_Takedown", "TG_HitReaction",
        "TG_Combat_Knackered", "TG_Combat", "TG_Ragdoll_For_Code", "TGPipe_HitReaction",
    };

    // side: -1 = the hit pushes toward Batman's left, +1 = toward his right, 0 = straight (picks the tuner variant).
    internal static void Arm(RPawnVillain enemy, ReactionProfile profile, int side, RPawnCombat? koAttacker = null)
    {
        var choice = EnemyReactionConfig.AnimationFor(profile, side);
        if (!choice.IsSet) return;
        string gesture = side == 0 ? profile.Gesture : profile.Gesture + (side < 0 ? " to-left" : " to-right");
        try
        {
            if (enemy is not { IsValid: true }) return;
            var sequence = FindSequence(choice.Clip);
            if (sequence == null)
            {
                if (Missing.Add(choice.Clip)) Debug.Log($"AKVR enemy anim: '{choice.Clip}' ({gesture}) is not loaded in this area");
                return;
            }
            Hooked[enemy.Ptr] = enemy;
            if (enemy.Anim is { IsValid: true } node && !NodeOwner.ContainsKey(node.Ptr))
            {
                node.AttachScriptComponent<EnemyPoseNodeHook>();
                NodeOwner[node.Ptr] = enemy.Ptr;
            }
            long now = Environment.TickCount64;
            PendingByEnemy[enemy.Ptr] = new Pending
            {
                Sequence = sequence, Choice = choice, Gesture = gesture, Until = now + WindowMs, LogUntil = now + LogWindowMs,
                KoAttacker = koAttacker,
            };
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR enemy anim arm failed for '{choice.Clip}': {error.GetType().Name}: {error.Message}");
        }
    }

    private static RAnimConfig.FCustomAnimConfig WithClip(RAnimConfig.FCustomAnimConfig config, AnimSequence sequence)
    {
        config.CustomFullBodyAnim = sequence;
        config.FullBodyAnim = sequence.SequenceName;
        return config;
    }

    private static RAnimUtil.EMirrorChoice MirrorOf(Pending p) =>
        p.Choice.Mirror ? RAnimUtil.EMirrorChoice.MC_Yes : RAnimUtil.EMirrorChoice.MC_No;

    // Turn the enemy before the clip so its travel goes where the tuner aimed it.
    private static void ApplyTurn(RPawnVillain enemy, Pending p)
    {
        if (p.Turned || p.Choice.Turn == 0f) return;
        p.Turned = true;
        try
        {
            var r = enemy.Rotation;
            r.Yaw += p.Choice.Turn;
            enemy.SetRotation(r);
        }
        catch (Exception) { }
    }

    private static void MarkStarted(Pending p, long now)
    {
        p.Consumed = true;
        p.StartedAt = now;
        p.VerifyAt = now + 150;
        if (p.Choice.End > 0f)
        {
            p.EndAt = now + (long)((p.Choice.End - p.Choice.Start) * 1000f);
            p.LogUntil = Math.Max(p.LogUntil, p.EndAt + 300);
        }
        else if (p.KoAttacker != null)
        {
            float dur = MathF.Max(0.35f, p.Sequence.SequenceLength - p.Choice.Start);
            p.EndAt = now + (long)(MathF.Min(dur, 1.35f) * 1000f);
            p.LogUntil = Math.Max(p.LogUntil, p.EndAt + 300);
        }
        p.LogUntil = Math.Max(p.LogUntil, now + 600);
    }

    // Called for every RAnimNode_Pose.ChangePose on a hooked enemy's node: swaps the game's reaction for our clip.
    internal static void OnNodeChangePose(nint nodePtr, ref RAnimNode_Pose.FPoseDescription input)
    {
        if (!NodeOwner.TryGetValue(nodePtr, out var enemyPtr)) return;
        LastStances[enemyPtr] = new Stances(input.MovementStance, input.WeaponStance);
        if (!PendingByEnemy.TryGetValue(enemyPtr, out var pending)) return;
        long now = Environment.TickCount64;
        bool replace = !pending.Consumed && now <= pending.Until;
        if (now <= pending.LogUntil && pending.Logged++ < 6)
            Debug.Log($"AKVR enemy anim: node ChangePose move={input.MovementStance} weapon={input.WeaponStance} " +
                $"transition={input.TransitionName} nativeCustom={input.CustomTransition.CustomFullBodyAnim?.SequenceName} " +
                $"{(replace ? $"-> replaced with {pending.Choice} ({pending.Gesture})" : "(left native)")}");
        if (!replace) return;
        if (Hooked.TryGetValue(enemyPtr, out var enemy) && enemy.IsValid) ApplyTurn(enemy, pending);
        input.CustomTransition = WithClip(input.CustomTransition, pending.Sequence);
        input.TransitionMirrored = MirrorOf(pending);
        MarkStarted(pending, now);
    }

    // The hit landed. Unless the node hook already swapped the clip in, start it now from the node's real stances.
    internal static void Commit(RPawnVillain enemy)
    {
        if (!PendingByEnemy.TryGetValue(enemy.Ptr, out var pending) || pending.Consumed) return;
        try
        {
            FName movement = FName.None, weapon = FName.None;
            if (enemy.Anim is { IsValid: true } node) { movement = node.GetMovementStance(); weapon = node.GetWeaponStance(); }
            if (movement == FName.None && LastStances.TryGetValue(enemy.Ptr, out var seen)) { movement = seen.Movement; weapon = seen.Weapon; }
            ApplyTurn(enemy, pending);
            MarkStarted(pending, Environment.TickCount64); // before ChangePose so the node hook passes our own call through
            var custom = default(RPawnCharacter.FCustomTransitionConfig);
            custom.Config = WithClip(custom.Config, pending.Sequence);
            var id = enemy.ChangePose(movement, weapon, FName.None, false, custom, default, MirrorOf(pending), 1f);
            pending.Transition = id;
            Debug.Log($"AKVR enemy anim: played {pending.Choice} ({pending.Gesture}) move={movement} weapon={weapon} transitionId={id.Id}");
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR enemy anim play failed for '{pending.Choice.Clip}': {error.GetType().Name}: {error.Message}");
        }
    }

    // The hit didn't land: never play the clip.
    internal static void Cancel(RPawnVillain enemy) => PendingByEnemy.Remove(enemy.Ptr);

    internal static void Tick(long now)
    {
        if (PendingByEnemy.Count == 0) return;
        List<nint>? done = null;
        foreach (var (ptr, p) in PendingByEnemy)
        {
            if (p.Consumed && Hooked.TryGetValue(ptr, out var enemy) && enemy.IsValid)
            {
                try { Advance(enemy, p, now); }
                catch (Exception error) { Debug.Log($"AKVR enemy anim tick failed: {error.Message}"); p.EndAt = 0; p.VerifyAt = 0; }
            }
            if (now > p.LogUntil && p.EndAt == 0) (done ??= new()).Add(ptr);
        }
        if (done != null) foreach (var ptr in done) PendingByEnemy.Remove(ptr);
    }

    private static bool OurClipPlaying(RPawnVillain enemy, Pending p, out RAnimUtil_PosePlayer.FTransitionId head, out string dominant)
    {
        head = enemy.GetHeadTransition();
        dominant = enemy.GetTransitionDominantAnim(head)?.SequenceName.ToString() ?? "none";
        return dominant == p.Choice.Clip;
    }

    private static void Advance(RPawnVillain enemy, Pending p, long now)
    {
        // Start trim: jump into the clip once it's the head transition.
        if (!p.Trimmed && p.Choice.Start > 0f && now >= p.StartedAt + 16)
        {
            p.Trimmed = true;
            float length = p.Sequence.SequenceLength;
            if (length > 0.01f && OurClipPlaying(enemy, p, out var head, out _))
                enemy.TeleportTransitionTime(Math.Clamp(p.Choice.Start / length, 0f, 0.99f), 0, head);
        }
        if (p.VerifyAt != 0 && now >= p.VerifyAt)
        {
            p.VerifyAt = 0;
            bool ours = OurClipPlaying(enemy, p, out _, out string dominant);
            Debug.Log($"AKVR enemy anim check: '{p.Choice.Clip}' {(ours ? "IS PLAYING" : "replaced")} headAnim={dominant} " +
                $"stance={(enemy.Anim is { IsValid: true } a ? a.GetMovementStance() : FName.None)} physics={enemy.Physics}");
        }
        // End trim (or deferred lethal KO after playing the full tuned clip):
        if (p.EndAt != 0 && now >= p.EndAt)
        {
            p.EndAt = 0;
            if (p.KoAttacker is { IsValid: true } attacker && enemy.Health > 0)
            {
                p.KoAttacker = null;
                try
                {
                    var ko = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
                    ko.Attacker = attacker;
                    ko.DamageType = RDmgType_BeatDownCriticalEnd.StaticClass();
                    ko.DamageAmount = enemy.Health + 10f;
                    ko.bCanBeBlocked = false;
                    ko.bIgnoreBatmanAttackMove = true;
                    enemy.DamagedBy(ko);
                }
                catch (Exception) { }
                return;
            }
            if (OurClipPlaying(enemy, p, out _, out _) && enemy.Anim is { IsValid: true } node)
            {
                var id = enemy.ChangePose(node.GetMovementStance(), node.GetWeaponStance(), FName.None, false,
                    default, default, RAnimUtil.EMirrorChoice.MC_No, 1f);
                Debug.Log($"AKVR enemy anim: cut '{p.Choice.Clip}' at {p.Choice.End:0.##}s -> back to stance (transitionId={id.Id})");
            }
        }
    }

    internal static void Reset()
    {
        PendingByEnemy.Clear();
        List<nint>? dead = null;
        foreach (var (ptr, pawn) in Hooked) if (!pawn.IsValid || pawn.bDeleteMe) (dead ??= new()).Add(ptr);
        if (dead == null) return;
        foreach (var ptr in dead) { Hooked.Remove(ptr); LastStances.Remove(ptr); }
        List<nint>? deadNodes = null;
        foreach (var (node, owner) in NodeOwner) if (dead.Contains(owner)) (deadNodes ??= new()).Add(node);
        if (deadNodes != null) foreach (var node in deadNodes) NodeOwner.Remove(node);
    }

    private static AnimSequence? FindSequence(string clip)
    {
        if (Index.TryGetValue(clip, out var cached) && cached.IsValid) return cached;
        long now = Environment.TickCount64;
        if (now < _nextIndex) return null;
        _nextIndex = now + 5000; // re-index at most every 5 s (areas stream sets in and out)
        Index.Clear();
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var seq in Game.FindObjects<AnimSequence>())
        {
            if (seq is not { IsValid: true } || seq.IsClassDefaultObject) continue;
            string setName = seq.Outer?.Name.ToString() ?? "";
            int r = Array.IndexOf(SetPriority, setName);
            if (r < 0) r = setName.StartsWith("TG", StringComparison.Ordinal) ? SetPriority.Length : SetPriority.Length + 1;
            string name = seq.SequenceName.ToString();
            if (!rank.TryGetValue(name, out int best) || r < best)
            {
                rank[name] = r;
                Index[name] = seq;
            }
        }
        Debug.Log($"AKVR enemy anim: indexed {Index.Count} loaded animations");
        return Index.TryGetValue(clip, out var found) ? found : null;
    }
}

// Attached to the animation node of enemies hit while a tuner clip is set: thug hit reactions call this ChangePose.
[ScriptComponent]
public sealed class EnemyPoseNodeHook : ScriptComponent<RAnimNode_Pose>
{
    [ComponentRedirect(nameof(RAnimNode_Pose.ChangePose))]
    private RAnimUtil_PosePlayer.FTransitionId ChangePose(RAnimNode_Pose.FPoseDescription input,
        RAnimNode_Pose.FPreviousPoseDescription previousInput)
    {
        try { EnemyAnimPlayer.OnNodeChangePose(Owner.Ptr, ref input); }
        catch (Exception error) { Debug.Log($"AKVR enemy anim node hook error: {error.Message}"); }
        return Owner.ChangePose(input, previousInput);
    }
}
