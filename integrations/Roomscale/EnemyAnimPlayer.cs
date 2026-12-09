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
        public AnimSequence? EndSequence;
        public ClipChoice EndChoice = ClipChoice.None;
        public AnimSequence? QueuedPromptSequence;
        public ClipChoice QueuedPromptChoice = ClipChoice.None;
        public string QueuedPromptGesture = "";
        public string Gesture = "";
        public long Until, LogUntil, StartedAt, VerifyAt, EndAt;
        public float CutAtSec, BaseFacingYaw, SmoothTurnFromYaw, SmoothTurnToYaw;
        public System.Numerics.Vector3 AnchorPos;
        public Rotator PrevMeshRot;
        public System.Numerics.Vector3 PrevMeshTrans;
        public bool Consumed, Trimmed, Turned, HasBaseFacingYaw, HasAnchor, SmoothTurnActive, HasPrevMeshPose, IsPromptPose, InjectOwnBlend, InjectBlendOut, Replayed;
        public int Logged;
        public RPawnCombat? KoAttacker;
        public Action? WhenPresented;
        public RAnimUtil_PosePlayer.FTransitionId Transition;
    }

    internal readonly record struct Stances(FName Movement, FName Weapon);
    private readonly record struct MeshPose(Rotator Rot, System.Numerics.Vector3 Trans);

    private static readonly Dictionary<nint, Pending> PendingByEnemy = new();
    private static readonly Dictionary<nint, long> HeldStruggleLoopUntil = new();
    private static readonly string[] HeldStruggleClips =
    {
        "CapeHitReaction_Idle", "Group_Stun", "Fear_Takedown_Reaction_Front", "HitReaction_Super_Stun",
    };
    private static readonly Dictionary<nint, (ClipChoice Choice, long Until, RPawnCombat? KoAttacker, Actor? Facing, int CueSide, int TravelSide, Action<RPawnVillain>? OnFloorKnockdown)> PendingImports = new();
    private static readonly HashSet<nint> KoPendingEnemies = new();
    private static readonly Dictionary<nint, (RPawnVillain Enemy, RPawnCombat Attacker, long RetryUntil)> DeferredKoRetries = new();
    private static readonly Dictionary<nint, Stances> LastStances = new();
    private static readonly Dictionary<nint, MeshPose> BaseMeshPose = new();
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

    internal static bool IsKoPending(RPawnVillain? enemy) =>
        enemy is { IsValid: true } &&
        (KoPendingEnemies.Contains(enemy.Ptr) || ImportedPosePreview.IsKoPendingOrSettled(enemy));

    internal static bool CanPlay(RPawnVillain enemy, ReactionProfile profile, int side)
        => CanPlay(enemy, EnemyReactionConfig.AnimationFor(profile, side));

    internal static bool CanPlay(RPawnVillain enemy, ClipChoice choice)
    {
        if (!choice.IsSet || enemy is not { IsValid: true }) return false;
        if (ImportedPosePreview.IsImportedName(choice.Clip))
            return ImportedPosePreview.CanPlayReaction(enemy, choice);
        return FindSequence(choice.Clip) != null;
    }

    // side: -1 = the hit pushes toward Batman's left, +1 = toward his right, 0 = straight (picks the tuner variant).
    internal static void Arm(RPawnVillain enemy, ReactionProfile profile, int side, RPawnCombat? koAttacker = null,
        Actor? faceTarget = null, ClipChoice? selected = null, Action<RPawnVillain>? onFloorKnockdown = null)
    {
        var choice = selected ?? EnemyReactionConfig.AnimationFor(profile, side);
        PendingImports.Remove(enemy.Ptr);
        if (!choice.IsSet) return;
        string gesture = side == 0 ? profile.Gesture : profile.Gesture + (side < 0 ? " to-left" : " to-right");
        try
        {
            if (enemy is not { IsValid: true }) return;
            if (ImportedPosePreview.IsImportedName(choice.Clip))
            {
                int cueSide = profile.Gesture == "DiagUpLeft" ? -1 : profile.Gesture == "DiagUpRight" ? 1 : 0;
                // Directional arrows always throw the enemy toward the side the fist swung.
                int travelSide = EnemyReactionConfig.TravelSideFor(profile.Gesture);
                PendingImports[enemy.Ptr] = (choice, Environment.TickCount64 + WindowMs, koAttacker, faceTarget, cueSide, travelSide, koAttacker == null ? onFloorKnockdown : null);
                return;
            }
            var sequence = FindSequence(choice.Clip);
            if (sequence == null)
            {
                if (Missing.Add(choice.Clip)) Debug.Log($"AKVR enemy anim: '{choice.Clip}' ({gesture}) is not loaded in this area");
                return;
            }
            AnimSequence? endSeq = null;
            var endChoice = ClipChoice.None;
            if (profile.EndAnimation.IsSet)
            {
                endSeq = FindSequence(profile.EndAnimation.Clip);
                if (endSeq != null) endChoice = profile.EndAnimation;
                else if (Missing.Add(profile.EndAnimation.Clip))
                    Debug.Log($"AKVR enemy anim: end clip '{profile.EndAnimation.Clip}' ({gesture}) is not loaded in this area");
            }
            EnsureHooked(enemy);
            bool hasFace = false;
            float faceYaw = 0f;
            if (faceTarget is { IsValid: true })
            {
                float dx = faceTarget.Location.X - enemy.Location.X;
                float dy = faceTarget.Location.Y - enemy.Location.Y;
                if (dx * dx + dy * dy > 1f)
                {
                    faceYaw = MathF.Atan2(dy, dx) * (180f / MathF.PI);
                    hasFace = true;
                }
            }
            long now = Environment.TickCount64;
            PendingByEnemy[enemy.Ptr] = new Pending
            {
                Sequence = sequence, Choice = choice,
                EndSequence = endSeq, EndChoice = endChoice,
                Gesture = gesture, Until = now + WindowMs, LogUntil = now + LogWindowMs,
                KoAttacker = koAttacker,
                HasBaseFacingYaw = hasFace, BaseFacingYaw = faceYaw,
            };
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR enemy anim arm failed for '{choice.Clip}': {error.GetType().Name}: {error.Message}");
        }
    }

    // Plays (or queues after an active hit reaction) the optional pre-hit pose/animation for an upcoming prompt indicator.
    internal static void PlayPromptPose(RPawnVillain enemy, ReactionProfile profile)
    {
        var choice = profile.StartAnimation;
        if (!choice.IsSet) return;
        try
        {
            if (enemy is not { IsValid: true } || enemy.Health <= 0 || ImportedPosePreview.OwnsReactionPose(enemy)) return;
            var sequence = FindSequence(choice.Clip);
            if (sequence == null)
            {
                if (Missing.Add(choice.Clip)) Debug.Log($"AKVR enemy anim: start clip '{choice.Clip}' ({profile.Gesture}) is not loaded in this area");
                return;
            }
            EnsureHooked(enemy);
            long now = Environment.TickCount64;
            if (PendingByEnemy.TryGetValue(enemy.Ptr, out var active) && active.Consumed && !active.IsPromptPose)
            {
                // A hit reaction is already playing — queue this pre-hit pose to play right after it finishes.
                active.QueuedPromptSequence = sequence;
                active.QueuedPromptChoice = choice;
                active.QueuedPromptGesture = profile.Gesture + " (start)";
                if (active.EndAt == 0)
                {
                    float dilation = ReadTimeDilation(enemy);
                    float dur = MathF.Max(0.15f, active.Sequence.SequenceLength - active.Choice.Start);
                    active.EndAt = active.StartedAt + (long)(dur * 1000f / dilation);
                    active.LogUntil = Math.Max(active.LogUntil, active.EndAt + 400);
                }
                return;
            }
            var pending = new Pending
            {
                Sequence = sequence, Choice = choice, Gesture = profile.Gesture + " (start)",
                Until = now, LogUntil = now + LogWindowMs, IsPromptPose = true,
            };
            PendingByEnemy[enemy.Ptr] = pending;
            PlayClipNow(enemy, pending, now);
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR enemy anim start pose failed for '{choice.Clip}': {error.GetType().Name}: {error.Message}");
        }
    }

    private static void EnsureHooked(RPawnVillain enemy)
    {
        Hooked[enemy.Ptr] = enemy;
        if (enemy.Anim is { IsValid: true } node && !NodeOwner.ContainsKey(node.Ptr))
        {
            node.AttachScriptComponent<EnemyPoseNodeHook>();
            NodeOwner[node.Ptr] = enemy.Ptr;
        }
    }

    private static float ReadTimeDilation(RPawnVillain enemy)
    {
        try
        {
            float d = enemy.WorldInfo?.TimeDilation ?? 1f;
            return float.IsFinite(d) ? Math.Clamp(d, 0.1f, 2f) : 1f;
        }
        catch (Exception) { return 1f; }
    }

    private static RAnimConfig.FCustomAnimConfig WithClip(RAnimConfig.FCustomAnimConfig config, AnimSequence sequence)
    {
        config.CustomFullBodyAnim = sequence;
        config.FullBodyAnim = sequence.SequenceName;
        return config;
    }

    private static RAnimUtil.EMirrorChoice MirrorOf(Pending p) =>
        p.Choice.Mirror ? RAnimUtil.EMirrorChoice.MC_Yes : RAnimUtil.EMirrorChoice.MC_No;

    // Align the enemy straight toward Batman (+ optional tuner Turn) before the clip starts so every clip matches the Tuner 1-to-1!
    private static void ApplyTurn(RPawnVillain enemy, Pending p)
    {
        if (p.Turned) return;
        if (!p.HasBaseFacingYaw && p.Choice.Turn == 0f) return;
        p.Turned = true;
        try
        {
            var r = enemy.Rotation;
            r.Yaw = (p.HasBaseFacingYaw ? p.BaseFacingYaw : r.Yaw) + p.Choice.Turn;
            enemy.SetRotation(r);
        }
        catch (Exception) { }
    }

    private static void MarkStarted(RPawnVillain? enemy, Pending p, long now)
    {
        p.Consumed = true;
        p.StartedAt = now;
        p.VerifyAt = now + 150;
        p.Trimmed = false;
        float dilation = enemy != null ? ReadTimeDilation(enemy) : 1f;
        float length = MathF.Max(0.25f, p.Sequence.SequenceLength);
        bool hasFollowUp = p.EndSequence != null || p.QueuedPromptSequence != null;
        if (p.Choice.End > 0f)
        {
            p.CutAtSec = MathF.Min(p.Choice.End, length);
        }
        else if (hasFollowUp)
        {
            // Chain seamlessly into EndAnimation (or queued pre-hit prompt pose) right before the tail freezes.
            p.CutAtSec = MathF.Max(p.Choice.Start + 0.15f, length - 0.12f);
        }
        else if (p.KoAttacker != null)
        {
            // Seamless ragdoll KO handoff right as the enemy hits the floor (no frozen pause or second jolt!)
            p.CutAtSec = MathF.Min(p.Choice.Start + 0.62f, MathF.Max(p.Choice.Start + 0.25f, length - 0.22f));
        }
        else if (!p.IsPromptPose)
        {
            // Proactively blend back to combat stance 0.18s before SequenceLength so static tail frames never freeze!
            p.CutAtSec = MathF.Max(p.Choice.Start + 0.20f, length - 0.18f);
        }
        else
        {
            p.CutAtSec = 0f;
        }

        if (p.CutAtSec > 0f)
        {
            // Wall-clock safety fallback (real UE3 animation clock GetTransitionTimeInSeconds triggers first).
            float dur = MathF.Max(0.08f, p.CutAtSec - p.Choice.Start);
            p.EndAt = now + (long)(dur * 1000f / dilation) + 180;
            p.LogUntil = Math.Max(p.LogUntil, p.EndAt + 400);
        }
        else
        {
            p.EndAt = 0;
        }
        p.LogUntil = Math.Max(p.LogUntil, now + 600);
    }

    private static void PlayClipNow(RPawnVillain enemy, Pending pending, long now)
    {
        FName movement = FName.None, weapon = FName.None;
        if (enemy.Anim is { IsValid: true } node) { movement = node.GetMovementStance(); weapon = node.GetWeaponStance(); }
        if (movement == FName.None && LastStances.TryGetValue(enemy.Ptr, out var seen)) { movement = seen.Movement; weapon = seen.Weapon; }
        pending.AnchorPos = enemy.Location;
        pending.HasAnchor = true;
        ApplyTurn(enemy, pending);
        MarkStarted(enemy, pending, now); // before ChangePose so the node hook passes our own call through
        var custom = default(RPawnCharacter.FCustomTransitionConfig);
        custom.Config = WithClip(custom.Config, pending.Sequence);
        pending.InjectOwnBlend = true;
        RAnimUtil_PosePlayer.FTransitionId id;
        try
        {
            id = enemy.ChangePose(movement, weapon, FName.None, false, custom, default, MirrorOf(pending), 1f);
        }
        finally
        {
            pending.InjectOwnBlend = false;
        }
        // Prevent UE3 from dumping 0..Start root motion onto the pawn on frame 0 when Start > 0 or InPlace is enabled.
        if (pending.Choice.InPlace || pending.Choice.Start > 0f)
        {
            try
            {
                enemy.SetLocation(new System.Numerics.Vector3(pending.AnchorPos.X, pending.AnchorPos.Y, enemy.Location.Z));
            }
            catch (Exception) { }
        }
        pending.Transition = id;
        Debug.Log($"AKVR enemy anim: played {pending.Choice} ({pending.Gesture}) set={pending.Sequence.Outer?.GetPathName()} len={pending.Sequence.SequenceLength:0.00}s move={movement} weapon={weapon} transitionId={id.Id}");
    }

    // Called for every RAnimNode_Pose.ChangePose on a hooked enemy's node: swaps the game's reaction for our clip
    // and enforces smooth skeletal blending (TransitionForceBlend) + frame-0 TransitionStartTime!
    internal static void OnNodeChangePose(nint nodePtr, ref RAnimNode_Pose.FPoseDescription input)
    {
        if (!NodeOwner.TryGetValue(nodePtr, out var enemyPtr)) return;
        LastStances[enemyPtr] = new Stances(input.MovementStance, input.WeaponStance);
        if (!PendingByEnemy.TryGetValue(enemyPtr, out var pending)) return;
        if (pending.InjectBlendOut)
        {
            pending.InjectBlendOut = false;
            input.TransitionForceBlend = true;
            return;
        }
        if (pending.InjectOwnBlend)
        {
            pending.InjectOwnBlend = false;
            input.TransitionForceBlend = true;
            if (pending.Choice.Start > 0f) input.TransitionStartTime = pending.Choice.Start;
            return;
        }
        long now = Environment.TickCount64;
        bool replace = !pending.Consumed && now <= pending.Until;
        if (now <= pending.LogUntil && pending.Logged++ < 6)
            Debug.Log($"AKVR enemy anim: node ChangePose move={input.MovementStance} weapon={input.WeaponStance} " +
                $"transition={input.TransitionName} nativeCustom={input.CustomTransition.CustomFullBodyAnim?.SequenceName} " +
                $"{(replace ? $"-> replaced with {pending.Choice} ({pending.Gesture})" : "(left native)")}");
        if (!replace) return;
        RPawnVillain? enemyRef = Hooked.TryGetValue(enemyPtr, out var enemy) && enemy.IsValid ? enemy : null;
        if (enemyRef != null) ApplyTurn(enemyRef, pending);
        input.CustomTransition = WithClip(input.CustomTransition, pending.Sequence);
        input.TransitionMirrored = MirrorOf(pending);
        input.TransitionForceBlend = true;
        if (pending.Choice.Start > 0f) input.TransitionStartTime = pending.Choice.Start;
        MarkStarted(enemyRef, pending, now);
    }

    // The hit landed. Unless the node hook already swapped the clip in, start it now from the node's real stances.
    // Returns true only when an imported visual pose actually started.
    internal static bool Commit(RPawnVillain enemy, bool vaultContact = false, Action? whenPresented = null)
    {
        if (PendingImports.Remove(enemy.Ptr, out var imported))
        {
            if (imported.KoAttacker != null)
                KoPendingEnemies.Add(enemy.Ptr);
            if (ImportedPosePreview.CanPlayReaction(enemy, imported.Choice))
            {
                PendingByEnemy.Remove(enemy.Ptr);
                RestoreMeshPose(enemy);
            }
            bool started = Environment.TickCount64 <= imported.Until &&
                ImportedPosePreview.PlayReaction(enemy, imported.Choice, imported.KoAttacker, imported.Facing, imported.CueSide, vaultContact, imported.OnFloorKnockdown, imported.TravelSide);
            if (started) whenPresented?.Invoke();
            else ImportedPosePreview.BlendToNative(enemy);
            if (!started && imported.KoAttacker is { IsValid: true } attacker) FinishDeferredKo(enemy, attacker);
            return started;
        }
        if (!PendingByEnemy.TryGetValue(enemy.Ptr, out var pending)) return false;
        pending.WhenPresented = whenPresented;
        if (pending.KoAttacker != null)
            KoPendingEnemies.Add(enemy.Ptr);
        if (pending.Consumed) return false;
        try
        {
            PlayClipNow(enemy, pending, Environment.TickCount64);
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR enemy anim play failed for '{pending.Choice.Clip}': {error.GetType().Name}: {error.Message}");
            if (pending.KoAttacker is { IsValid: true } attacker)
            {
                pending.KoAttacker = null;
                FinishDeferredKo(enemy, attacker);
            }
        }
        return false;
    }

    // The hit didn't land: never play the clip.
    internal static void Cancel(RPawnVillain enemy)
    {
        if (!PendingImports.Remove(enemy.Ptr)) PendingByEnemy.Remove(enemy.Ptr);
    }

    internal static void Tick(long now)
    {
        if (DeferredKoRetries.Count > 0)
        {
            List<nint>? finishedKo = null;
            foreach (var (ptr, entry) in DeferredKoRetries)
            {
                if (!entry.Enemy.IsValid || entry.Enemy.bDeleteMe || entry.Enemy.Health <= 0 ||
                    !entry.Attacker.IsValid || now > entry.RetryUntil)
                {
                    (finishedKo ??= new()).Add(ptr);
                    continue;
                }
                if (FinishDeferredKo(entry.Enemy, entry.Attacker))
                    (finishedKo ??= new()).Add(ptr);
            }
            if (finishedKo != null) foreach (var ptr in finishedKo) DeferredKoRetries.Remove(ptr);
        }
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
        bool ours = OurClipPlaying(enemy, p, out var head, out string dominant);
        if (ours && p.WhenPresented is { } presented)
        {
            p.WhenPresented = null;
            presented();
        }
        float length = MathF.Max(0.01f, p.Sequence.SequenceLength);
        float animSec = ours ? enemy.GetTransitionTimeInSeconds(head) : -1f;

        // If UE3's native hit-reaction ChangePose fired a tick AFTER Commit() and overwrote our clip,
        // re-assert our tuned clip once so beat/gesture animations trigger reliably every time!
        if (!p.IsPromptPose && !ours && !p.Replayed &&
            now >= p.StartedAt + 35 && now <= p.StartedAt + 180 &&
            enemy.Health > 0 && enemy.Physics == Actor.EPhysics.PHYS_Walking)
        {
            p.Replayed = true;
            PlayClipNow(enemy, p, now);
            return;
        }

        // Optional InPlace lock: pin horizontal root position so the animation plays in the exact same spot!
        if (p.Choice.InPlace && p.HasAnchor)
        {
            try
            {
                enemy.SetLocation(new System.Numerics.Vector3(p.AnchorPos.X, p.AnchorPos.Y, enemy.Location.Z));
                enemy.Velocity = new System.Numerics.Vector3(0f, 0f, enemy.Velocity.Z);
            }
            catch (Exception) { }
        }

        // Smooth yaw blend for After-hit stage transitions (no 1-frame rotational jump!).
        if (p.SmoothTurnActive)
        {
            float u = Math.Clamp((now - p.StartedAt) / 140f, 0f, 1f);
            float ease = u * u * (3f - 2f * u);
            float delta = ((p.SmoothTurnToYaw - p.SmoothTurnFromYaw + 540f) % 360f) - 180f;
            try
            {
                var r = enemy.Rotation;
                r.Yaw = p.SmoothTurnFromYaw + delta * ease;
                enemy.SetRotation(r);
            }
            catch (Exception) { }
            if (u >= 1f) p.SmoothTurnActive = false;
        }

        // Apply optional per-clip 3D position & rotation offsets smoothly over 140ms (cross-fading from previous stage if any).
        // Matches the Tuner 1-to-1:
        //  - Pitch/Roll pivot around the PELVIS (Z = +100 cm above feet) so tilting never sinks the enemy through the floor!
        //  - UE3 thug SkeletalMesh has basePose.Rot.Yaw = -90 deg (+Y_mesh = forward, +X_mesh = right), so pawn-space
        //    Pitch maps to -mesh.Roll and pawn-space Roll maps to +mesh.Pitch.
        //  - OffsetX/OffsetY are in Batman-facing space (un-rotated by -Turn) just like the Tuner!
        if (p.Choice.HasTransform && enemy.Mesh is { IsValid: true } mesh)
        {
            if (!BaseMeshPose.TryGetValue(enemy.Ptr, out var basePose))
            {
                basePose = new MeshPose(mesh.Rotation, mesh.Translation);
                BaseMeshPose[enemy.Ptr] = basePose;
                Debug.Log($"AKVR enemy anim: baseMeshRot=({basePose.Rot.Pitch:0.#},{basePose.Rot.Yaw:0.#},{basePose.Rot.Roll:0.#}) baseMeshTrans=({basePose.Trans.X:0.#},{basePose.Trans.Y:0.#},{basePose.Trans.Z:0.#})");
            }
            float u = Math.Clamp((now - p.StartedAt) / 140f, 0f, 1f);
            float ease = u * u * (3f - 2f * u);
            var startRot = p.HasPrevMeshPose ? p.PrevMeshRot : basePose.Rot;
            var startTrans = p.HasPrevMeshPose ? p.PrevMeshTrans : basePose.Trans;

            float pitchDeg = p.Choice.Pitch;
            float rollDeg = p.Choice.Roll;
            float pitchRad = pitchDeg * (MathF.PI / 180f);
            float rollRad = rollDeg * (MathF.PI / 180f);
            float turnRad = p.Choice.Turn * (MathF.PI / 180f);

            // 1. Pawn-space Pitch/Roll mapped onto UE3 mesh (baseYaw ≈ -90 deg: +mesh.Roll = away-tilt = -Pitch, +mesh.Pitch = +Roll).
            var targetRot = basePose.Rot;
            targetRot.Pitch += rollDeg;
            targetRot.Roll -= pitchDeg;

            // 2. Pelvis-pivot compensation (rotate around Z = +100 cm instead of feet Z = 0, so body stays ON TOP of the floor!).
            float cosP = MathF.Cos(pitchRad), sinP = MathF.Sin(pitchRad);
            float cosR = MathF.Cos(rollRad), sinR = MathF.Sin(rollRad);
            float compPawnX = -100f * cosR * sinP;
            float compPawnY = -100f * sinR;
            float compPawnZ = 100f * (1f - cosR * cosP);

            // 3. Batman-facing OffsetX/OffsetY un-rotated by -Turn into pawn local space (+X_pawn = toward Batman, +Y_pawn = Batman's left).
            float cosT = MathF.Cos(turnRad), sinT = MathF.Sin(turnRad);
            float offPawnX = -p.Choice.OffsetX * cosT - p.Choice.OffsetY * sinT;
            float offPawnY = p.Choice.OffsetX * sinT - p.Choice.OffsetY * cosT;

            // Total translation in pawn space (mesh.Translation is in pawn local space: +X = forward, +Y = right, +Z = up).
            var targetTrans = basePose.Trans + new System.Numerics.Vector3(
                offPawnX + compPawnX,
                offPawnY + compPawnY,
                p.Choice.OffsetZ + compPawnZ);

            var rot = startRot;
            rot.Pitch = startRot.Pitch + (targetRot.Pitch - startRot.Pitch) * ease;
            rot.Roll = startRot.Roll + (targetRot.Roll - startRot.Roll) * ease;
            var trans = System.Numerics.Vector3.Lerp(startTrans, targetTrans, ease);
            try { mesh.SetRotation(rot); mesh.SetTranslation(trans); } catch (Exception) { }
        }
        else if (BaseMeshPose.TryGetValue(enemy.Ptr, out var orig) && enemy.Mesh is { IsValid: true } resetMesh)
        {
            float u = Math.Clamp((now - p.StartedAt) / 140f, 0f, 1f);
            float ease = u * u * (3f - 2f * u);
            if (p.HasPrevMeshPose && u < 1f)
            {
                var rot = p.PrevMeshRot;
                rot.Pitch = p.PrevMeshRot.Pitch + (orig.Rot.Pitch - p.PrevMeshRot.Pitch) * ease;
                rot.Roll = p.PrevMeshRot.Roll + (orig.Rot.Roll - p.PrevMeshRot.Roll) * ease;
                var trans = System.Numerics.Vector3.Lerp(p.PrevMeshTrans, orig.Trans, ease);
                try { resetMesh.SetRotation(rot); resetMesh.SetTranslation(trans); } catch (Exception) { }
            }
            else
            {
                BaseMeshPose.Remove(enemy.Ptr);
                p.HasPrevMeshPose = false;
                try { resetMesh.SetRotation(orig.Rot); resetMesh.SetTranslation(orig.Trans); } catch (Exception) { }
            }
        }

        // Start trim verification: TransitionStartTime starts natively at Choice.Start on frame 0;
        // only fall back to TeleportTransitionTime if UE3 started near 0.0s (avoids double-teleport jumps!).
        if (!p.Trimmed && p.Choice.Start > 0f && now >= p.StartedAt)
        {
            if (ours)
            {
                if (animSec >= p.Choice.Start - 0.15f || animSec >= 0.08f)
                {
                    p.Trimmed = true;
                }
                else
                {
                    enemy.TeleportTransitionTime(Math.Clamp(p.Choice.Start / length, 0f, 0.99f), 0, head);
                    p.Trimmed = true;
                }
            }
            else if (now >= p.StartedAt + 450)
            {
                p.Trimmed = true;
            }
        }
        if (p.VerifyAt != 0 && now >= p.VerifyAt)
        {
            p.VerifyAt = 0;
            Debug.Log($"AKVR enemy anim check: '{p.Choice.Clip}' {(ours ? "IS PLAYING" : "replaced")} headAnim={dominant} " +
                $"animTime={animSec:0.00}s/{length:0.00}s stance={(enemy.Anim is { IsValid: true } a ? a.GetMovementStance() : FName.None)} physics={enemy.Physics}");
        }
        // End trim, stage handoff (Main -> EndAnimation -> QueuedPrompt), proactive smooth blend-out, or ragdoll KO:
        bool reachedCut = p.CutAtSec > 0f && ours && animSec >= p.CutAtSec;
        bool reachedWall = p.EndAt != 0 && now >= p.EndAt;
        bool koEarly = p.KoAttacker != null && p.EndSequence == null && now >= p.StartedAt + 220 && !ours;
        if (p.EndAt != 0 && (reachedCut || reachedWall || koEarly))
        {
            p.EndAt = 0;
            p.CutAtSec = 0f;
            // 1. Optional EndAnimation stage right after Main finishes — smooth cross-fade with zero snap/jump!
            if (p.EndSequence != null && p.EndChoice.IsSet)
            {
                if (enemy.Mesh is { IsValid: true } curMesh)
                {
                    p.PrevMeshRot = curMesh.Rotation;
                    p.PrevMeshTrans = curMesh.Translation;
                    p.HasPrevMeshPose = true;
                }
                p.Sequence = p.EndSequence;
                p.Choice = p.EndChoice;
                p.EndSequence = null;
                p.EndChoice = ClipChoice.None;
                // Keep Turned = true so ApplyTurn never snaps Yaw in 1 frame; smoothly interpolate only if EndChoice has a Turn!
                p.Turned = true;
                if (p.Choice.Turn != 0f)
                {
                    p.SmoothTurnFromYaw = enemy.Rotation.Yaw;
                    p.SmoothTurnToYaw = (p.HasBaseFacingYaw ? p.BaseFacingYaw : enemy.Rotation.Yaw) + p.Choice.Turn;
                    p.SmoothTurnActive = true;
                }
                else
                {
                    p.SmoothTurnActive = false;
                }
                p.Gesture += " (end)";
                PlayClipNow(enemy, p, now);
                return;
            }
            // 2. Deferred ragdoll KO handoff after the final stage finishes.
            if (p.KoAttacker is { IsValid: true } attacker && enemy.Health > 0)
            {
                RestoreMeshPose(enemy);
                p.KoAttacker = null;
                FinishDeferredKo(enemy, attacker);
                return;
            }
            // 3. Queued pre-hit StartAnimation for the next indicator.
            if (p.QueuedPromptSequence != null && p.QueuedPromptChoice.IsSet && enemy.Health > 0)
            {
                p.Sequence = p.QueuedPromptSequence;
                p.Choice = p.QueuedPromptChoice;
                p.Gesture = p.QueuedPromptGesture;
                p.QueuedPromptSequence = null;
                p.QueuedPromptChoice = ClipChoice.None;
                p.Turned = false;
                p.IsPromptPose = true;
                PlayClipNow(enemy, p, now);
                return;
            }
            RestoreMeshPose(enemy);
            if (ours && enemy.Anim is { IsValid: true } node)
            {
                p.InjectBlendOut = true;
                try
                {
                    var id = enemy.ChangePose(node.GetMovementStance(), node.GetWeaponStance(), FName.None, false,
                        default, default, RAnimUtil.EMirrorChoice.MC_No, 1f);
                    Debug.Log($"AKVR enemy anim: blended out '{p.Choice.Clip}' at {animSec:0.00}s -> combat stance (transitionId={id.Id})");
                }
                finally
                {
                    p.InjectBlendOut = false;
                }
            }
        }
    }

    internal static bool FinishDeferredKo(RPawnVillain enemy, RPawnCombat attacker, bool settleImportedPose = false)
    {
        if (enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 }) return false;
        try
        {
            var ko = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
            ko.Attacker = attacker;
            ko.DamageType = RDmgType_Ragdoll.StaticClass();
            ko.DamageAmount = enemy.Health + 10f;
            ko.bCanBeBlocked = false;
            ko.bIgnoreBatmanAttackMove = true;
            if (settleImportedPose)
            {
                ko.Impulse = System.Numerics.Vector3.Zero;
                ko.HitReactionHeading = System.Numerics.Vector3.Zero;
                ko.bHeavyHit = false;
                ko.bCritical = false;
                ko.bWillKnockOverOtherPawns = false;
                enemy.Velocity = System.Numerics.Vector3.Zero;
                if (enemy.Mesh is { IsValid: true } mesh)
                {
                    if (!mesh.bHasPhysicsAssetInstance)
                        mesh.SetHasPhysicsAssetInstance(true, true);
                    mesh.UpdateRBBonesFromSpaceBases(true, true);
                }
            }
            var result = enemy.DamagedBy(ko);
            bool accepted = result == RPawnCombat.DamageResult.DMG_KO ||
                enemy is { IsValid: true, Health: <= 0 };
            if (!accepted && enemy is { IsValid: true, Health: > 0 })
            {
                ko.DamageType = RDmgType_BeatDownCriticalEnd.StaticClass();
                ko.DamageAmount = enemy.Health + 100f;
                result = enemy.DamagedBy(ko);
                accepted = result == RPawnCombat.DamageResult.DMG_KO || enemy.Health <= 0;
            }
            if (!accepted && enemy is { IsValid: true, Health: > 0 })
            {
                KoPendingEnemies.Add(enemy.Ptr);
                DeferredKoRetries[enemy.Ptr] = (enemy, attacker, Environment.TickCount64 + 2500);
            }
            if (settleImportedPose && enemy is { IsValid: true, Mesh: { IsValid: true } ragdoll })
            {
                enemy.Velocity = System.Numerics.Vector3.Zero;
                ragdoll.SetRBLinearVelocity(System.Numerics.Vector3.Zero);
                ragdoll.SetRBAngularVelocity(System.Numerics.Vector3.Zero);
                Debug.Log($"AKVR imported KO handoff: result={result}, health={enemy.Health}, physics={enemy.Physics}, weight={ragdoll.PhysicsWeight:0.00}");
            }
            return accepted;
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR deferred animation KO failed: {error.Message}");
            return enemy is { IsValid: true, Health: <= 0 };
        }
    }

    private static void RestoreMeshPose(RPawnVillain enemy)
    {
        if (!BaseMeshPose.Remove(enemy.Ptr, out var orig)) return;
        if (enemy.Mesh is { IsValid: true } mesh)
        {
            try { mesh.SetRotation(orig.Rot); mesh.SetTranslation(orig.Trans); } catch (Exception) { }
        }
    }

    internal static void Reset()
    {
        PendingImports.Clear();
        KoPendingEnemies.Clear();
        DeferredKoRetries.Clear();
        foreach (var (ptr, orig) in BaseMeshPose)
        {
            if (Hooked.TryGetValue(ptr, out var pawn) && pawn.IsValid && pawn.Mesh is { IsValid: true } mesh)
            {
                try { mesh.SetRotation(orig.Rot); mesh.SetTranslation(orig.Trans); } catch (Exception) { }
            }
        }
        BaseMeshPose.Clear();
        PendingByEnemy.Clear();
        HeldStruggleLoopUntil.Clear();
        List<nint>? dead = null;
        foreach (var (ptr, pawn) in Hooked) if (!pawn.IsValid || pawn.bDeleteMe) (dead ??= new()).Add(ptr);
        if (dead == null) return;
        foreach (var ptr in dead) { Hooked.Remove(ptr); LastStances.Remove(ptr); }
        List<nint>? deadNodes = null;
        foreach (var (node, owner) in NodeOwner) if (dead.Contains(owner)) (deadNodes ??= new()).Add(node);
        if (deadNodes != null) foreach (var node in deadNodes) NodeOwner.Remove(node);
    }

    private static int ScoreAnimSet(string setName, string fullPath)
    {
        // Match exact or prefixed/suffixed thug AnimSets from SetPriority, preferring StartupPatch over BmGame
        // (identical to tools/EnemyReactionTuner/build_anim_library.py) and never picking hero/Batman sets over thug sets!
        int patchPenalty = fullPath.Contains("StartupPatch", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        for (int i = 0; i < SetPriority.Length; ++i)
        {
            if (setName.Equals(SetPriority[i], StringComparison.OrdinalIgnoreCase) ||
                setName.StartsWith(SetPriority[i] + "_", StringComparison.OrdinalIgnoreCase) ||
                fullPath.Contains(SetPriority[i], StringComparison.OrdinalIgnoreCase))
                return i * 2 + patchPenalty;
        }
        if (setName.StartsWith("TG", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains("Thug", StringComparison.OrdinalIgnoreCase))
            return SetPriority.Length * 2 + patchPenalty;
        return SetPriority.Length * 2 + 10 + patchPenalty;
    }

    // Finds a Batman (BM_*) AnimSequence by name (e.g. "Redirect", "Evade_Forward_01", "Environment_Evade_Land").
    internal static AnimSequence? FindBatmanSequence(string clip)
    {
        try
        {
            AnimSequence? fallback = null;
            foreach (var seq in Game.FindObjects<AnimSequence>())
            {
                if (seq is not { IsValid: true } || seq.IsClassDefaultObject) continue;
                if (!seq.SequenceName.ToString().Equals(clip, StringComparison.OrdinalIgnoreCase)) continue;
                string setName = seq.Outer?.Name.ToString() ?? "";
                if (setName.StartsWith("BM_", StringComparison.OrdinalIgnoreCase)) return seq;
                fallback ??= seq;
            }
            return fallback;
        }
        catch (Exception) { return null; }
    }

    // Vault contact is visual only. Damage and the optional dive impact are separate.
    // Stage 1 (startStage=true) plays StartAnimation (e.g. ReDirect_Forward_Aerial) during boot plant;
    // Stage 2 (startStage=false) chains into Animation (e.g. ReDirect_Forward_JumpOff) as Batman impulses off.
    internal static bool PlayRedirectStumble(RPawnVillain enemy, Actor player, bool startStage = false)
    {
        try
        {
            if (enemy is not { IsValid: true } || enemy.Health <= 0) return false;
            var profile = EnemyReactionConfig.Get(ReactionGesture.VaultContact);
            var choice = startStage && profile.StartAnimation.IsSet ? profile.StartAnimation : profile.Animation;
            AnimSequence? seq = null;
            if (choice.IsSet)
            {
                if (ImportedPosePreview.IsImportedName(choice.Clip))
                {
                    if (startStage && profile.StartAnimation.IsSet)
                        return ImportedPosePreview.PlayReaction(enemy, choice, null, player, 0, vaultContact: true);
                    Arm(enemy,profile,0,faceTarget:player);
                    if (Commit(enemy, vaultContact: true)) return true;
                }
                else seq = FindSequence(choice.Clip);
            }
            if (seq is null)
            {
                seq = FindSequence("Redirect_Stumble") ?? FindSequence("Combat_Stumble_Left");
                if (seq is null) return false;
                choice = new ClipChoice(seq.SequenceName.ToString(), End: 1.15f);
            }
            EnsureHooked(enemy);
            long now = Environment.TickCount64;
            var pending = new Pending
            {
                Sequence = seq, Choice = choice, Gesture = nameof(ReactionGesture.VaultContact),
                Until = now, LogUntil = now + LogWindowMs,
            };
            PendingByEnemy[enemy.Ptr] = pending;
            PlayClipNow(enemy, pending, now);
        }
        catch (Exception) { }
        return false;
    }

    // Loops a front-facing stunned/struggle animation in place while the player holds the enemy by the shoulders
    // for a Dual / Batmobile Takedown. Stops cleanly via StopHeldStruggle when released or lifted into the takedown.
    internal static bool PlayHeldStruggleLoop(RPawnVillain enemy, Actor player, long now)
    {
        try
        {
            if (enemy is not { IsValid: true } || enemy.Health <= 0) return false;
            if (HeldStruggleLoopUntil.TryGetValue(enemy.Ptr, out long nextAt) && now < nextAt &&
                PendingByEnemy.TryGetValue(enemy.Ptr, out var active) && active.Consumed)
                return true;

            ImportedPosePreview.BlendToNative(enemy);
            AnimSequence? seq = null;
            for (int i = 0; i < HeldStruggleClips.Length && seq == null; ++i)
                seq = FindSequence(HeldStruggleClips[i]);
            if (seq == null) return false;

            EnsureHooked(enemy);
            float faceYaw = enemy.Rotation.Yaw;
            float dx = player.Location.X - enemy.Location.X;
            float dy = player.Location.Y - enemy.Location.Y;
            if (dx * dx + dy * dy > 1f)
                faceYaw = MathF.Atan2(dy, dx) * (180f / MathF.PI);

            float len = MathF.Max(0.6f, seq.SequenceLength);
            float loopEnd = MathF.Max(0.45f, len - 0.28f);
            var choice = new ClipChoice(seq.SequenceName.ToString(), Start: 0f, End: loopEnd, InPlace: true);
            var pending = new Pending
            {
                Sequence = seq,
                Choice = choice,
                Gesture = "DualGrabHold",
                Until = now,
                LogUntil = now + LogWindowMs,
                HasBaseFacingYaw = true,
                BaseFacingYaw = faceYaw,
            };
            PendingByEnemy[enemy.Ptr] = pending;
            PlayClipNow(enemy, pending, now);
            float dilation = ReadTimeDilation(enemy);
            HeldStruggleLoopUntil[enemy.Ptr] = now + (long)(MathF.Max(0.35f, loopEnd - 0.12f) * 1000f / dilation);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal static void StopHeldStruggle(RPawnVillain enemy)
    {
        if (enemy is not { IsValid: true }) return;
        HeldStruggleLoopUntil.Remove(enemy.Ptr);
        if (PendingByEnemy.TryGetValue(enemy.Ptr, out var p) && p.Gesture == "DualGrabHold")
            PendingByEnemy.Remove(enemy.Ptr);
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
            string fullPath = seq.Outer?.GetPathName() ?? setName;
            int r = ScoreAnimSet(setName, fullPath);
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
