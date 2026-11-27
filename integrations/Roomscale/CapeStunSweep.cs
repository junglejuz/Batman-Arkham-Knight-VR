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
    private readonly List<RPawnVillain> hitVictims = new();
    private readonly CapeStunSkin visual = new();
    private RPawnPlayerBm? attacker;
    private RCapeComponent? cape;
    private RCapeStateController? controller;
    private FName previousState, previousAnimation, sweepState, sweepAnimation;
    private bool previousMirrored, mirrored, impactPending, visualPlaying;
    private long started;
    private float aimYaw;

    internal void Bind(nint module) => visual.Bind(module);

    internal void Start(RPawnPlayerBm pawn, float viewYaw, int swipe, float velocity, long now, Action<string> log)
    {
        if (attacker != null) return;
        attacker = pawn;
        started = now;
        impactPending = true;
        aimYaw = viewYaw;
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

        if (impactPending && elapsed >= Impact)
        {
            impactPending = false;
            HitEnemies(attacker, aimYaw, cape?.GetCurrentCapeStateName().ToString() ?? "none", log);
        }
        if (elapsed >= Impact + 120 && hitVictims.Count != 0)
        {
            foreach (var victim in hitVictims)
            {
                if (!victim.IsValid || victim.bDeleteMe || victim.Health <= 0) continue;
                var behaviour = victim.AIController is { IsValid: true } ai ? ai.GetBehaviour() : null;
                log($"stun confirmed target={victim.GetPathName()} stunned={victim.IsStunned()} " +
                    $"behaviour={behaviour?.Class.GetPathName()} " +
                    $"reactionStunned={(behaviour as RBMBehaviour_HitReaction)?.bStunned}");
            }
            hitVictims.Clear();
        }
    }

    internal void Cancel()
    {
        ReleaseCape();
        attacker = null;
        impactPending = false;
        hitVictims.Clear();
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

    private void HitEnemies(RPawnPlayerBm pawn, float yaw, string capeState, Action<string> log)
    {
        if (Game.GetWorldInfo() is not { IsValid: true } world) return;
        float angle = yaw * MathF.PI / 180f;
        var forward = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        Vector3 origin = pawn.Location;
        // Knight's UnrealScript damage locals inherit these struct defaults.
        // PlayHitReaction uses HitReactionClass to spawn and initialise the stun.
        var hitTemplate = RBMBehaviour_HitReaction.DefaultObject.HitDmgInfo;
        hitTemplate.Attacker = pawn;
        hitTemplate.DamageType = RDmgType_BlockBreakerWeak.StaticClass();
        hitTemplate.DamageAmount = 0f;
        hitTemplate.StunTime = 2f;
        hitTemplate.bCanBeBlocked = false;
        var seen = new HashSet<nint>();
        var targets = new List<RPawnVillain>();
        for (var actor = world.PawnList; actor is { IsValid: true } && seen.Count < 512 && seen.Add(actor.Ptr);
             actor = actor.NextPawn)
        {
            if (actor is RPawnVillain { Health: > 0, bDeleteMe: false } victim)
                targets.Add(victim);
        }
        int inReach = 0, combatants = 0, inSweep = 0, vulnerable = 0, attempted = 0, landed = 0;
        foreach (var victim in targets)
        {
            if (!victim.IsValid || victim.Health <= 0) continue;
            Vector3 delta = victim.Location - origin;
            var horizontal = new Vector2(delta.X, delta.Y);
            float distance = horizontal.Length();
            if (distance <= 1f || distance > Reach || MathF.Abs(delta.Z) > 80f) continue;
            ++inReach;
            if (!victim.bHostile || !victim.bIsValidCombatant || !victim.bCanBeHitInCombat) continue;
            ++combatants;
            if (Vector2.Dot(horizontal, forward) < distance * .5f) continue;
            ++inSweep;
            if (!victim.IsVulnerableToStunStrike(pawn)) continue;
            ++vulnerable;
            var chestHeight = Vector3.UnitZ * 25f;
            if (!pawn.FastTrace(victim.Location + chestHeight, origin + chestHeight, Vector3.Zero, false)) continue;
            var hit = hitTemplate;
            hit.HitReactionHeading = new Vector3(horizontal / distance, 0);
            var result = victim.DamagedBy(hit);
            ++attempted;
            if (result == RPawnCombat.DamageResult.DMG_Hit)
            {
                ++landed;
                hitVictims.Add(victim);
            }
            log($"stun target={victim.GetPathName()} distance={distance:F1} result={result} " +
                $"reactionClass={hit.HitReactionClass?.GetPathName()} stunned={victim.IsStunned()}");
        }
        log($"cape stun impact cape={capeState} villains={targets.Count} nearby={inReach} combatants={combatants} inSweep={inSweep} " +
            $"vulnerable={vulnerable} targets={attempted} landed={landed}");
    }
}
