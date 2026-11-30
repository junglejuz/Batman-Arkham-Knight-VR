using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class CounterIndicators : Script
{
    // Exact Arkham Shadow cue texture IDs (matching src/xr.cpp combat_cue_srv 0..18)
    internal const int CueCounterOnscreenCyan = 0;
    internal const int CuePunchRing = 1;
    internal const int CueSwingLeft = 2;
    internal const int CueSwingRight = 3;
    internal const int CueCounterOffscreenCyan = 4;
    internal const int CueHitFlash = 5;
    internal const int CueReticlePunchTo = 6;
    internal const int CueSwingUppercut = 7;
    internal const int CueHitFlashCrit = 8;
    internal const int CueCounterOnscreenYellow = 9;
    internal const int CueCounterOnscreenRed = 10;
    internal const int CueReticleCapeStun = 11;
    internal const int CuePunchRingNext = 12;
    internal const int CueSwingDown = 13;
    internal const int CueFlurry5 = 14;
    internal const int CueFlurry4 = 15;
    internal const int CueFlurry3 = 16;
    internal const int CueFlurry2 = 17;
    internal const int CueFlurry1 = 18;
    internal const int CueHitBurstBase = 19;     // 19..27 (9 frames)
    internal const int CueCritBurstBase = 28;    // 28..36 (9 frames)
    internal const int CueHitRingBase = 37;      // 37..44 (8 frames)
    internal const int CueCritRingBase = 45;     // 45..52 (8 frames)
    internal const int CueCounterRingBase = 53;  // 53..60 (8 frames)
    internal const int CuePunchRingAnim = 61;    // Rotating/breathing thin ring + shimmer cross overlay

    internal const int HitStyleNormal = 0;
    internal const int HitStyleCritical = 1;
    internal const int HitStyleCounter = 2;

    private const int MaxCues = 8;

    private readonly bool _enabled = MotionCombat.Enabled || Environment.GetEnvironmentVariable("AKVR_COUNTER_INDICATORS") == "1";
    private RPlayerController? _controller;
    private bool _fault, _hadCue;
    private delegate* unmanaged<float*, uint, void> _publish;

    private static RPawnVillain? reticleTarget;
    private static RPawnVillain? strikeTarget;
    private static ComboPromptStep activeStep;
    private static long strikePromptShownAt;
    private static Vector3 hitPoint;
    private static long hitStartedAt;
    private static long hitDurationMs;
    private static int hitStyle;

    internal static void SetCombatCues(RPawnVillain? lockOnTarget, RPawnVillain? comboTarget,
        ComboPromptStep step, long promptShownAt, Vector3 contact, long flashStartedAt, long flashDurationMs, int style)
    {
        reticleTarget = lockOnTarget;
        strikeTarget = comboTarget;
        activeStep = step;
        strikePromptShownAt = promptShownAt;
        hitPoint = contact;
        hitStartedAt = flashStartedAt;
        hitDurationMs = flashDurationMs;
        hitStyle = style;
    }

    internal static void ClearCombatCues()
    {
        reticleTarget = null;
        strikeTarget = null;
        activeStep = default;
        hitStartedAt = 0;
        hitDurationMs = 0;
        hitStyle = 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    public override void Main()
    {
        if (!_enabled) return;
        nint module = GetModuleHandleW("dinput8Hooked.dll");
        if (module == 0) module = GetModuleHandleW("dinput8.dll");
        if (module != 0)
            _publish = (delegate* unmanaged<float*, uint, void>)GetProcAddress(module, "akvr_publish_combat_cues_v2");
        Debug.Log($"AKVR counter stereo cue bridge ready={_publish != null}");
    }

    public override void OnEnterMenu() { Clear(); _controller = null; }
    public override void OnEnterGame() { _hadCue = false; _fault = false; _controller = null; }
    public override void OnUnload() => Clear();

    private void Clear()
    {
        if (_publish != null && _hadCue) _publish(null, 0);
        _hadCue = false;
    }

    public override void OnTick()
    {
        if (_publish == null || _fault || !HeadsetGaze.TryReadView(out var eye, out _, out var forward))
        { Clear(); return; }
        if (_controller is not { IsValid: true })
        {
            try { _controller = Game.GetPlayerController(0); }
            catch (Exception) { return; }
        }
        try
        {
            if (_controller is not { IsValid: true, bCinematicMode: false, Pawn: RPawnPlayerBm player } ||
                _controller.IsPaused() || !player.IsValid || player.Health <= 0 ||
                player.Physics != Actor.EPhysics.PHYS_Walking ||
                player.CombatManager is not { IsValid: true } manager)
            { Clear(); return; }

            long now = Environment.TickCount64;
            var combatants = manager.UniqueCombatantList;
            float* corners = stackalloc float[MaxCues * 13];
            uint count = 0;

            // 1. Enemy counter / blade / unblockable warning arcs (up to 3 simultaneous threats).
            for (int i = 0; i < combatants.Count && count < 3; ++i)
            {
                var enemy = combatants[i].Pawn;
                if (enemy is not { IsValid: true } || enemy.Health <= 0) continue;
                int cueKind = ClassifyThreatCue(enemy, player);
                if (cueKind < 0) continue;

                Vector3 aboveHead = enemy.Location + Vector3.UnitZ * (enemy.BaseEyeHeight + 28f);
                if (CounterCueGeometry.TryPlace(eye, forward, aboveHead, out var center,
                    out var across, out var axis, out var size))
                {
                    bool peripheral = Vector3.DistanceSquared(center, aboveHead) > 1f;
                    int finalKind = peripheral ? CueCounterOffscreenCyan : cueKind;
                    float throb = 1.0f + 0.10f * MathF.Sin(now * 0.018f);
                    float finalSize = (peripheral ? size * 1.40f : size * 1.35f) * throb;
                    WriteQuad(corners + count * 13, center, across, axis, finalSize, finalKind);
                    ++count;
                }
            }

            // 2. Crisp white Arkham Shadow Punch-To Reticle (placed slightly in front of enemy chest, gently rotating!).
            if (count < MaxCues && IsStandingTarget(reticleTarget) &&
                (strikeTarget == null || activeStep.Prompt == StrikePrompt.None || reticleTarget!.Ptr != strikeTarget.Ptr))
            {
                float pulse = 1.0f + 0.05f * MathF.Sin(now * 0.007f);
                float rot = (now % 100000L) * 0.0009f;
                Vector3 towardEye = TowardEyeHorizontal(eye, reticleTarget!.Location);
                Vector3 chest = reticleTarget.Location + Vector3.UnitZ * 18f + towardEye * 24f;
                AddWorldQuad(corners, ref count, eye, forward, chest, CueReticlePunchTo, 0.95f * pulse, rot);
            }

            // 3. Active Arkham Shadow multi-layer animated rhythm prompt placed IN FRONT of the enemy at punching reach!
            if (count < MaxCues && IsStandingTarget(strikeTarget) && activeStep.Prompt != StrikePrompt.None)
            {
                var target = strikeTarget!;
                float scale = FreeflowContact.PromptScale(now - strikePromptShownAt);
                Vector3 targetRight = Vector3.Cross(Vector3.UnitZ, Vector3.Normalize(new Vector3(forward.X, forward.Y, 0f)));
                if (targetRight.LengthSquared() < .001f) targetRight = Vector3.UnitY;
                else targetRight = Vector3.Normalize(targetRight);
                Vector3 towardEye = TowardEyeHorizontal(eye, target.Location);
                // Pull all combo indicators 32 uu (~32 cm) in front of the enemy's center so you can physically punch them!
                Vector3 frontOffset = towardEye * 32f;

                if (activeStep.HasPreviewNext && count + 1 < MaxCues)
                {
                    Vector3 nextPos = ZonePosition(target, targetRight, activeStep.NextZone) + frontOffset;
                    AddWorldQuad(corners, ref count, eye, forward, nextPos, CuePunchRingNext, 0.85f);
                }

                float wave = MathF.Sin(now * 0.012f);
                Vector3 promptPos = PromptWorldPosition(target, eye, targetRight, activeStep, wave);
                MotionCombat.ActivePromptWorldPos = promptPos;
                MotionCombat.HasActivePromptPos = true;

                int promptKind;
                float sizeMult;
                bool addAnimOverlay = false;
                float overlaySpinSpeed = 0.0022f;
                switch (activeStep.Prompt)
                {
                    case StrikePrompt.SwingLeft:
                        promptKind = CueSwingLeft;
                        sizeMult = 1.25f * scale;
                        break;
                    case StrikePrompt.SwingRight:
                        promptKind = CueSwingRight;
                        sizeMult = 1.25f * scale;
                        break;
                    case StrikePrompt.Uppercut:
                        promptKind = CueSwingUppercut;
                        sizeMult = 1.25f * scale;
                        break;
                    case StrikePrompt.HammerDown:
                        promptKind = CueSwingDown;
                        sizeMult = 1.35f * scale;
                        break;
                    case StrikePrompt.Flurry:
                        int rem = Math.Clamp(activeStep.FlurryRemaining, 1, 5);
                        promptKind = CueFlurry5 + (5 - rem);
                        sizeMult = 1.45f * scale;
                        addAnimOverlay = true;
                        overlaySpinSpeed = 0.0055f;
                        break;
                    default:
                        promptKind = CuePunchRing;
                        sizeMult = 1.30f * scale;
                        addAnimOverlay = true;
                        break;
                }
                AddWorldQuad(corners, ref count, eye, forward, promptPos, promptKind, sizeMult);
                if (addAnimOverlay && count < MaxCues)
                {
                    float spin = (now % 100000L) * overlaySpinSpeed;
                    float breathe = 0.90f + 0.14f * MathF.Sin(now * 0.011f);
                    AddWorldQuad(corners, ref count, eye, forward, promptPos, CuePunchRingAnim, sizeMult * breathe, spin);
                }
            }
            else
            {
                MotionCombat.HasActivePromptPos = false;
            }

            // 4. Animated Arkham Shadow hit impact flipbooks (3x3 burst + 4x4 expanding shockwave ring!).
            long hitAge = now - hitStartedAt;
            if (hitDurationMs > 0 && hitAge >= 0 && hitAge < hitDurationMs && count < MaxCues)
            {
                float progress = Math.Clamp(hitAge / (float)hitDurationMs, 0f, 0.999f);
                int burstFrame = (int)(progress * 9f);
                int ringFrame = (int)(progress * 8f);
                bool isCrit = hitStyle == HitStyleCritical;
                bool isCounter = hitStyle == HitStyleCounter;

                int ringKind = isCounter
                    ? CueCounterRingBase + ringFrame
                    : (isCrit ? CueCritRingBase + ringFrame : CueHitRingBase + ringFrame);
                float ringScale = isCrit ? 2.55f : 2.15f;
                AddWorldQuad(corners, ref count, eye, forward, hitPoint, ringKind, ringScale);

                if (count < MaxCues)
                {
                    int burstKind = (isCrit ? CueCritBurstBase : CueHitBurstBase) + burstFrame;
                    float burstScale = isCrit ? 2.35f : 1.90f;
                    AddWorldQuad(corners, ref count, eye, forward, hitPoint, burstKind, burstScale);
                }
            }

            if (count == 0) Clear();
            else
            {
                _publish(corners, count);
                if (!_hadCue) Debug.Log("AKVR Freeflow cue queued for stereo");
                _hadCue = true;
            }
        }
        catch (Exception error)
        {
            Clear();
            _fault = true;
            Debug.Log($"AKVR counter indicators suspended until next game entry: {error.Message}");
        }
    }

    private static Vector3 TowardEyeHorizontal(Vector3 eye, Vector3 targetLoc)
    {
        Vector3 d = eye - targetLoc;
        d.Z = 0f;
        return d.LengthSquared() > 1f ? Vector3.Normalize(d) : Vector3.UnitX;
    }

    private static Vector3 PromptWorldPosition(RPawnVillain target, Vector3 eye, Vector3 targetRight,
        ComboPromptStep step, float wave)
    {
        Vector3 front = TowardEyeHorizontal(eye, target.Location) * 32f;
        return step.Prompt switch
        {
            StrikePrompt.SwingLeft => target.Location + front + Vector3.UnitZ * 26f - targetRight * (24f - wave * 4.5f),
            StrikePrompt.SwingRight => target.Location + front + Vector3.UnitZ * 26f + targetRight * (24f - wave * 4.5f),
            StrikePrompt.Uppercut => target.Location + front + Vector3.UnitZ * (38f + wave * 4.0f),
            StrikePrompt.HammerDown => target.Location + front + Vector3.UnitZ * (44f - MathF.Abs(wave) * 5.0f),
            _ => ZonePosition(target, targetRight, step.Zone) + front,
        };
    }

    private static bool IsStandingTarget(RPawnVillain? enemy) =>
        enemy is { IsValid: true, bDeleteMe: false, Health: > 0, Physics: Actor.EPhysics.PHYS_Walking } &&
        !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable();

    private static Vector3 ZonePosition(RPawnVillain target, Vector3 targetRight, StrikeZone zone) => zone switch
    {
        StrikeZone.Head => target.Location + Vector3.UnitZ * 44f,
        StrikeZone.LeftChest => target.Location + Vector3.UnitZ * 22f - targetRight * 18f,
        StrikeZone.RightChest => target.Location + Vector3.UnitZ * 22f + targetRight * 18f,
        _ => target.Location + Vector3.UnitZ * 22f,
    };

    internal static bool Eligible(RPawnVillain enemy, RPawnPlayerBm player)
    {
        var move = enemy.CombatMove;
        if (move is not { IsValid: true }) return false;
        if (move is RCombatMove_VillainSimultaneousAttack group)
        {
            if (group.Target != player || !group.bCounterPromptOn) return false;
            var villains = group.VillainList;
            for (int i = 0; i < villains.Count; ++i)
            {
                var entry = villains[i];
                if (entry.Pawn == enemy) return entry.bCanCounter && !entry.bCountered;
            }
            return false;
        }
        return move is RCombatMove_VillainAttack attack && attack.Target == player &&
            attack.bCanCounter && (attack.bCounterIconOn || attack.bCounterPromptOn);
    }

    private static int ClassifyThreatCue(RPawnVillain enemy, RPawnPlayerBm player)
    {
        var move = enemy.CombatMove;
        if (move is not { IsValid: true }) return -1;
        if (move is RCombatMove_VillainSimultaneousAttack group)
        {
            if (group.Target != player || !group.bCounterPromptOn) return -1;
            var villains = group.VillainList;
            for (int i = 0; i < villains.Count; ++i)
            {
                var entry = villains[i];
                if (entry.Pawn == enemy && entry.bCanCounter && !entry.bCountered)
                    return CueCounterOnscreenCyan;
            }
            return -1;
        }
        if (move is RCombatMove_VillainAttack attack && attack.Target == player)
        {
            if (attack.bCanCounter && (attack.bCounterIconOn || attack.bCounterPromptOn))
            {
                string typeName = move.Class?.Name.ToString() ?? string.Empty;
                if (typeName.Contains("Knife", StringComparison.OrdinalIgnoreCase) ||
                    typeName.Contains("Blade", StringComparison.OrdinalIgnoreCase) ||
                    typeName.Contains("Sword", StringComparison.OrdinalIgnoreCase))
                    return CueCounterOnscreenYellow;
                return CueCounterOnscreenCyan;
            }
            if (!attack.bCanCounter && (attack.bCounterIconOn || attack.bCounterPromptOn))
                return CueCounterOnscreenRed;
        }
        return -1;
    }

    private static void AddWorldQuad(float* corners, ref uint count, Vector3 eye, Vector3 forward,
        Vector3 position, int kind, float sizeMultiplier, float angleRad = 0f)
    {
        if (count >= MaxCues) return;
        if (CounterCueGeometry.TryPlace(eye, forward, position, out var center, out var across, out var axis,
            out var size) && Vector3.DistanceSquared(center, position) <= 1f)
        {
            if (angleRad != 0f)
            {
                float c = MathF.Cos(angleRad), s = MathF.Sin(angleRad);
                Vector3 rotAcross = across * c + axis * s;
                Vector3 rotAxis = -across * s + axis * c;
                across = rotAcross;
                axis = rotAxis;
            }
            WriteQuad(corners + count++ * 13, center, across, axis, size * sizeMultiplier, kind);
        }
    }

    private static void WriteQuad(float* vertices, Vector3 center, Vector3 across, Vector3 axis, float size, int kind)
    {
        for (int corner = 0; corner < 4; ++corner)
        {
            Vector3 point = center + across * ((corner & 1) == 0 ? -size : size) +
                axis * (corner < 2 ? size : -size);
            vertices[corner * 3] = point.X;
            vertices[corner * 3 + 1] = point.Y;
            vertices[corner * 3 + 2] = point.Z;
        }
        vertices[12] = kind;
    }
}
