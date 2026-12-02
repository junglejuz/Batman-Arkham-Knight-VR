using System;
using System.Collections.Generic;
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

internal sealed class CapeStunSweep
{
    private const string SweepState = "CapeDistractCloseForward";
    private const float Reach = 245f;
    private const long Duration = 940, Impact = 390, Recovery = 1060;
    private const long SoundAt = 235, ContactStart = 188, ContactEnd = 714, PushDuration = 150;
    private sealed class Target(RPawnVillain pawn)
    {
        internal readonly RPawnVillain Pawn = pawn;
        internal Vector3 PreviousPosition, PushDirection;
        internal long PositionTick, HitTick, PushTick;
        internal bool Attempted, ConfirmPending;
        internal float PushRemaining, PushRate;
    }
    private readonly List<Target> targets = new();
    private readonly Vector3[] previousCloth = new Vector3[CapeStunContact.PointCount];
    private readonly Vector3[] currentCloth = new Vector3[CapeStunContact.PointCount];
    private readonly CapeStunSkin visual = new();
    private RPawnPlayerBm? attacker;
    private RCapeComponent? cape;
    private RCapeStateController? controller;
    private FName previousState, previousAnimation, sweepState, sweepAnimation;
    private bool previousMirrored, mirrored, impactPending, soundPending, visualPlaying, haveTargets;
    private long started, previousClothTick;
    private float aimYaw;
    private int swipeSide; // +1 = left hand sweeping toward Batman's right, -1 = right hand toward his left, 0 = button

    internal void Bind(nint module) => visual.Bind(module);

    internal void Start(RPawnPlayerBm pawn, float viewYaw, int swipe, float velocity, long now, Action<string> log)
    {
        if (attacker != null) return;
        attacker = pawn;
        started = now;
        impactPending = true;
        soundPending = true;
        aimYaw = viewYaw;
        swipeSide = Math.Sign(swipe);
        bool hasView = HeadsetGaze.TryReadView(out var eye, out float gazeYaw, out var gaze) &&
                       Vector3.DistanceSquared(eye, pawn.Location) < 250f * 250f;
        if (hasView) aimYaw = gazeYaw;

        if (pawn.CapeComponent is not { IsValid: true, IsCapeHiddenGame: false } component ||
            component.CapeStateController is not { IsValid: true, IsInitialised: true } state ||
            component.ClothSkeletalMesh is not { IsValid: true } source)
        {
            log($"cape stun direction={swipe} suit cape unavailable");
            return;
        }

        cape = component;
        controller = state;
        previousState = component.GetCurrentCapeStateName();
        previousAnimation = Animation(component, previousState.ToString());
        previousMirrored = component.GetIsCurrentCapeStateMirrored();
        sweepState = new FName(SweepState);
        sweepAnimation = Animation(component, SweepState);
        mirrored = swipe >= 0;
        state.SetCapeState(sweepState, sweepAnimation, AnimPlayRate: 1, bMirrored: mirrored);
        visualPlaying = visual.Begin(pawn, component, source, hasView ? eye : null,
            hasView ? gaze : null, aimYaw, swipe, velocity, log);
        if (visualPlaying) visual.Sample(0f);
        log($"cape stun direction={swipe} velocity={velocity:F2} cape={sweepAnimation} skinGuide={visualPlaying}");
    }

    internal void Tick(RPawnPlayerBm? pawn, bool eligible, long now, Action<string> log)
    {
        if (attacker == null) return;
        long elapsed = now - started;
        if (!eligible || pawn?.Ptr != attacker.Ptr || elapsed >= Recovery)
        {
            Cancel();
            return;
        }

        if (controller != null)
        {
            if (elapsed >= Duration)
            {
                log($"cape sweep ended {visual.Diagnostic}");
                ReleaseCape();
            }
            else if (visualPlaying)
            {
                visual.Sample((float)elapsed / Duration);
            }
        }

        if (soundPending && elapsed >= SoundAt)
        {
            soundPending = false;
            if (attacker.StunSoundEvent is { IsValid: true } sound)
            {
                attacker.StartAudioEvent(sound);
                log($"cape stun sound event={sound.GetPathName()}");
            }
            else
            {
                log("cape stun sound event unavailable");
            }
        }

        bool activeContact = elapsed is >= ContactStart and <= ContactEnd;
        bool haveCloth = activeContact && visualPlaying &&
            visual.TryReadContact(now, started, currentCloth, out _);
        if (haveCloth)
        {
            HitEnemies(attacker, now, contact: true, log);
            currentCloth.CopyTo(previousCloth, 0);
            previousClothTick = now;
        }
        else
        {
            previousClothTick = 0;
        }

        if (impactPending && elapsed >= Impact)
        {
            impactPending = false;
            if (!haveCloth) HitEnemies(attacker, now, contact: false, log);
        }
        foreach (var target in targets)
        {
            var victim = target.Pawn;
            if (!Alive(victim)) continue;
            if (target.PushRemaining > 0f) AdvancePush(target, now, log);
            if (!target.ConfirmPending || now - target.HitTick < 120) continue;
            target.ConfirmPending = false;
            var behaviour = victim.AIController is { IsValid: true } ai ? ai.GetBehaviour() : null;
            log($"stun confirmed target={victim.GetPathName()} stunned={victim.IsStunned()} " +
                $"behaviour={behaviour?.Class.GetPathName()} " +
                $"reactionStunned={(behaviour as RBMBehaviour_HitReaction)?.bStunned}");
        }
    }

    internal void Cancel()
    {
        ReleaseCape();
        attacker = null;
        impactPending = false;
        soundPending = false;
        haveTargets = false;
        previousClothTick = 0;
        targets.Clear();
    }

    private void ReleaseCape()
    {
        visual.End();
        visualPlaying = false;
        var native = cape;
        var state = controller;
        cape = null;
        controller = null;
        if (attacker is { IsValid: true } && native is { IsValid: true } &&
            attacker.CapeComponent?.Ptr == native.Ptr && state is { IsValid: true, IsInitialised: true } &&
            state.CapeStateName.ToString() == SweepState && previousState.ToString() != SweepState)
            state.SetCapeState(previousState, previousAnimation, AnimPlayRate: 1, bMirrored: previousMirrored);
    }

    private static FName Animation(RCapeComponent component, string name)
    {
        if (component.CapeConfig is not { IsValid: true } config) return default;
        var states = config.StateConfigs;
        for (int i = 0; i < states.Count; ++i)
            if (states[i] is { IsValid: true } entry && entry.CapeStateName.ToString() == name)
                return entry.AnimName;
        return default;
    }

    private static bool Alive(RPawnVillain victim) =>
        victim is { IsValid: true, bDeleteMe: false, Health: > 0 };

    private void FindTargets()
    {
        if (haveTargets || Game.GetWorldInfo() is not { IsValid: true } world) return;
        haveTargets = true;
        var seen = new HashSet<nint>();
        for (var actor = world.PawnList; actor is { IsValid: true } && seen.Count < 512 && seen.Add(actor.Ptr);
             actor = actor.NextPawn)
        {
            if (actor is RPawnVillain victim && Alive(victim))
                targets.Add(new Target(victim));
        }
    }

    private void HitEnemies(RPawnPlayerBm pawn, long now, bool contact, Action<string> log)
    {
        FindTargets();
        float angle = aimYaw * MathF.PI / 180f;
        var forward = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        var origin = pawn.Location;
        var chestHeight = Vector3.UnitZ * 25f;
        bool canInterpolate = previousClothTick != 0 && now - previousClothTick <= 80;
        int inReach = 0, combatants = 0, inSweep = 0, vulnerable = 0, attempted = 0, landed = 0;
        foreach (var target in targets)
        {
            var victim = target.Pawn;
            if (target.Attempted || !Alive(victim)) continue;
            var location = victim.Location;
            var previous = canInterpolate && target.PositionTick == previousClothTick
                ? target.PreviousPosition : location;
            target.PreviousPosition = location;
            target.PositionTick = now;
            var delta = location - origin;
            var horizontal = new Vector2(delta.X, delta.Y);
            float distance = horizontal.Length();
            float broadReach = contact ? Reach + 100f : Reach;
            if (distance <= 1f || distance > broadReach || MathF.Abs(delta.Z) > (contact ? 160f : 80f)) continue;
            ++inReach;
            if (!victim.bHostile || !victim.bIsValidCombatant || !victim.bCanBeHitInCombat) continue;
            ++combatants;
            float radius = 0f, height = 0f;
            if (contact)
            {
                if (Vector2.Dot(horizontal, forward) < 0f) continue;
                radius = victim.GetCollisionRadius();
                height = victim.GetCollisionHeight();
                if (!float.IsFinite(radius) || !float.IsFinite(height) || radius < 1f || height < 1f) continue;
                if (!CapeStunContact.Swept(canInterpolate ? previousCloth : ReadOnlySpan<Vector3>.Empty,
                        currentCloth, previous, location, radius, height))
                    continue;
            }
            else if (Vector2.Dot(horizontal, forward) < distance * .5f) continue;
            ++inSweep;
            if (!victim.IsVulnerableToStunStrike(pawn)) continue;
            ++vulnerable;
            if (!pawn.FastTrace(location + chestHeight, origin + chestHeight, Vector3.Zero, false)) continue;
            var outward = new Vector3(horizontal / distance, 0f);
            // Copy Knight's hit-reaction defaults, including the behaviour class.
            var hit = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
            hit.Attacker = pawn;
            // Reaction class, damage and stun time are tunable in akvr_enemy_reactions.json (CapeStun).
            var capeReaction = EnemyReactionConfig.Get(ReactionGesture.CapeStun);
            hit.DamageType = MotionCombat.ResolveDamageType(capeReaction.Reaction) ?? RDmgType_BlockBreakerWeak.StaticClass();
            hit.DamageAmount = victim.Health > capeReaction.Damage + 1f ? capeReaction.Damage : 0f;
            hit.StunTime = capeReaction.StunSeconds;
            hit.bCanBeBlocked = false;
            hit.HitReactionHeading = outward;
            target.Attempted = true;
            var capeVillain = (object)victim as RPawnVillain;
            if (capeVillain != null) EnemyAnimPlayer.Arm(capeVillain, capeReaction, swipeSide);
            var result = victim.DamagedBy(hit);
            if (capeVillain != null && result != RPawnCombat.DamageResult.DMG_Hit) EnemyAnimPlayer.Cancel(capeVillain);
            else if (capeVillain != null) EnemyAnimPlayer.Commit(capeVillain);
            ++attempted;
            if (result == RPawnCombat.DamageResult.DMG_Hit)
            {
                ++landed;
                target.HitTick = now;
                MotionCombat.MarkCapeStunned(victim.Ptr, now);
                target.ConfirmPending = true;
                if (contact && Alive(victim) && victim.Physics == Actor.EPhysics.PHYS_Walking)
                {
                    target.PushDirection = outward;
                    target.PushRemaining = CapeStunContact.Clearance(currentCloth, location, outward, radius, height);
                    target.PushRate = target.PushRemaining / PushDuration;
                    target.PushTick = now;
                }
            }
            log($"stun target={victim.GetPathName()} clothContact={contact} distance={distance:F1} " +
                $"push={target.PushRemaining:F1} result={result} " +
                $"reactionClass={hit.HitReactionClass?.GetPathName()} stunned={victim.IsStunned()}");
        }
        if (!contact)
            log($"cape stun fallback villains={targets.Count} nearby={inReach} combatants={combatants} inSweep={inSweep} " +
                $"vulnerable={vulnerable} targets={attempted} landed={landed}");
    }

    private static void AdvancePush(Target target, long now, Action<string> log)
    {
        var victim = target.Pawn;
        long end = target.HitTick + PushDuration;
        if (victim.Physics != Actor.EPhysics.PHYS_Walking || target.PushTick >= end)
        {
            target.PushRemaining = 0f;
            return;
        }
        float step = Math.Min(8f, Math.Min(target.PushRemaining, (Math.Min(now, end) - target.PushTick) * target.PushRate));
        if (step <= 0f) return;
        target.PushTick = now;
        var before = victim.Location;
        var move = target.PushDirection * step;
        var foot = before + move - Vector3.UnitZ * victim.GetCollisionHeight();
        var leadingFoot = foot + target.PushDirection * (victim.GetCollisionRadius() * .65f);
        if (victim.FastTrace(foot - Vector3.UnitZ * 18f, foot + Vector3.UnitZ * 12f) ||
            victim.FastTrace(leadingFoot - Vector3.UnitZ * 18f, leadingFoot + Vector3.UnitZ * 12f))
        {
            target.PushRemaining = 0f;
            log($"cape shove stopped target={victim.GetPathName()} reason=noFloor");
            return;
        }
        victim.Move(move);
        float moved = Vector3.Dot(victim.Location - before, target.PushDirection);
        if (moved < step * .9f)
        {
            target.PushRemaining = 0f;
            log($"cape shove stopped target={victim.GetPathName()} reason=blocked step={step:F1} moved={moved:F1}");
            return;
        }
        target.PushRemaining -= Math.Min(step, moved);
        if (target.PushRemaining <= .1f)
        {
            target.PushRemaining = 0f;
            log($"cape shove completed target={victim.GetPathName()}");
        }
    }
}
