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
    internal const int CueBatclawCable = 62;     // Braided steel Batclaw grappling cable
    internal const int CueBatclawPullArrow = 63; // Flat 3D cyan Arkham Shadow Pull-Back arrow on top of Batclaw

    internal const int HitStyleNormal = 0;
    internal const int HitStyleCritical = 1;
    internal const int HitStyleCounter = 2;

    private const int MaxCues = 8;

    private readonly bool _enabled = MotionCombat.Enabled || Environment.GetEnvironmentVariable("AKVR_COUNTER_INDICATORS") == "1";
    private RPlayerController? _controller;
    private bool _fault, _hadCue;
    private delegate* unmanaged<float*, uint, void> _publish;
    private readonly nint[] _threatIds = new nint[8];
    private readonly long[] _threatStart = new long[8];
    private readonly long[] _threatSeen = new long[8];

    private static RPawnVillain? reticleTarget;
    private static RPawnVillain? strikeTarget;
    private static ComboPromptStep activeStep;
    private static long strikePromptShownAt;
    private static Vector3 hitPoint;
    private static Vector3 hitDirection;
    private static long hitStartedAt;
    private static long hitDurationMs;
    private static int hitStyle;

    // Live Batclaw 3D steel cable + on-gadget Pull-Back arrow state (Arkham Shadow 1-to-1)
    private static bool batclawCableActive;
    private static bool batclawDrawFallbackCable;
    private static bool batclawShowPullOnHand;
    private static Vector3 batclawCableStart;
    private static Vector3 batclawCableEnd;

    // Tunable Arkham Shadow 1-to-1 Hammer-Down (Batclaw Slam) indicator placement & scale
    private const float HammerDownSizeMult = 1.05f;
    private const float HammerDownBoneOffsetZ = 4f;
    private const float HammerDownTowardEyeOffset = 18f;
    private const float HammerDownMaxReach = 74f;

    internal static void SetBatclawVisual(bool cableActive, bool showPullOnHand, Vector3 startWorld, Vector3 endWorld,
        bool drawFallbackCable = true)
    {
        batclawCableActive = cableActive;
        batclawDrawFallbackCable = drawFallbackCable;
        batclawShowPullOnHand = showPullOnHand;
        batclawCableStart = startWorld;
        batclawCableEnd = endWorld;
    }

    internal static void SetCombatCues(RPawnVillain? lockOnTarget, RPawnVillain? comboTarget,
        ComboPromptStep step, long promptShownAt, Vector3 contact, Vector3 swingDir,
        long flashStartedAt, long flashDurationMs, int style)
    {
        reticleTarget = lockOnTarget;
        strikeTarget = comboTarget;
        activeStep = step;
        strikePromptShownAt = promptShownAt;
        hitPoint = contact;
        hitDirection = swingDir;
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
        batclawCableActive = false;
        batclawShowPullOnHand = false;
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

    private nint _stableTargetPtr;
    private Vector3 _stableAnchor;
    private Vector3 _stableRight;

    private void Clear()
    {
        if (_publish != null && _hadCue) _publish(null, 0);
        _hadCue = false;
        _stableTargetPtr = 0;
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
            if (_controller is not { IsValid: true, bCinematicMode: false, Pawn: RPawnPlayer player } ||
                _controller.IsPaused() || !player.IsValid || player.Health <= 0 ||
                (player.Physics != Actor.EPhysics.PHYS_Walking && !MotionCombat.IsAerialVaulting) ||
                player.CombatManager is not { IsValid: true } manager)
            { Clear(); return; }

            long now = Environment.TickCount64;
            var combatants = manager.UniqueCombatantList;
            float* corners = stackalloc float[MaxCues * 13];
            uint count = 0;

            // 1. 1-to-1 Arkham Shadow Off-Screen Peripheral Threat Cues ONLY (on-screen icons are rendered natively by Arkham Knight!):
            // - ALWAYS horizontal LEFT or RIGHT (never rotating upside down!), bigger, with animated arm extension
            //   and a live timing-fill bar growing from 0% -> 100% over the parry window!
            // - Unblockable / charging off-screen enemy: fast-pulsing RED warning on left/right (no parry arm -> Left Stick vault!).
            Vector3 fwdNorm = Vector3.Normalize(forward);
            Vector3 viewRight = Vector3.Cross(Vector3.UnitZ, fwdNorm);
            if (viewRight.LengthSquared() < 0.001f) viewRight = Vector3.UnitY;
            else viewRight = Vector3.Normalize(viewRight);
            Vector3 viewUp = Vector3.Cross(fwdNorm, viewRight);
            const float inViewCos = 0.8290376f; // cos(34 deg)
            const float edgeAngle = 18f * MathF.PI / 180f;
            float cosEdge = MathF.Cos(edgeAngle), sinEdge = MathF.Sin(edgeAngle);

            bool shownLeft = false, shownRight = false;
            for (int i = 0; i < combatants.Count && count < 4; ++i)
            {
                var enemy = combatants[i].Pawn;
                if (enemy is not { IsValid: true } || enemy.Health <= 0) continue;
                int cueKind = ClassifyThreatCue(enemy, player);
                if (WorldIndicatorCapture.Sampling && (cueKind >= 0 || enemy.bAttackingPSActive))
                    WorldIndicatorCapture.Record("attack", enemy.Ptr,
                        (uint)(cueKind + 1) | (enemy.bAttackingPSActive ? 0x100u : 0u), enemy.Location,
                        enemy.Location + Vector3.UnitZ * (enemy.BaseEyeHeight + 28f));
                if (cueKind < 0) continue;

                Vector3 aboveHead = enemy.Location + Vector3.UnitZ * (enemy.BaseEyeHeight + 28f);
                Vector3 delta = aboveHead - eye;
                float range = delta.Length();
                if (range < 1f) continue;
                float depth = Vector3.Dot(delta, fwdNorm);
                if (depth >= range * inViewCos) continue; // On-screen -> Arkham Knight renders its native icon!

                float side = Vector3.Dot(delta, viewRight);
                bool isRight = side > 0f;
                if (isRight ? shownRight : shownLeft) continue;
                if (isRight) shownRight = true; else shownLeft = true;

                long startAt = TrackThreatStart(enemy.Ptr, now);
                float fill = Math.Clamp((now - startAt) / 750f, 0.08f, 1.0f);
                bool isUnblockable = cueKind == CueCounterOnscreenRed;

                // Fixed horizontal LEFT or RIGHT placement (never upside down!), animated outward reach as timing fills
                Vector3 dirOut = isRight ? viewRight : -viewRight;
                Vector3 center = eye + 82f * (cosEdge * fwdNorm + sinEdge * dirOut) - viewUp * 2.5f + dirOut * (fill * 3.8f);

                if (isUnblockable)
                {
                    float throb = 1.0f + 0.18f * MathF.Sin(now * 0.028f);
                    float redSize = (10.5f + 2.0f * fill) * throb;
                    WriteQuad(corners + count * 13, center, viewRight, viewUp, redSize, CueCounterOnscreenRed);
                    ++count;
                }
                else
                {
                    // 1-to-1 Arkham Shadow 4-frame animated off-screen parry (contracted -> extended arm,
                    // 5 jagged lightning bolts filling from base outward as timing approaches 100%!).
                    // Sprites are authored upright pointing LEFT; flip `across` for RIGHT side — never rotated upside-down!
                    int frameKind = fill < 0.28f ? CueCounterOnscreenCyan
                        : (fill < 0.56f ? CueCounterOnscreenYellow
                        : (fill < 0.82f ? CueCounterOffscreenCyan : CueReticleCapeStun));
                    float throb = 1.0f + 0.08f * MathF.Sin(now * 0.022f);
                    float parrySize = (13.0f + 2.4f * fill) * throb;
                    Vector3 across = isRight ? -viewRight : viewRight;
                    WriteQuad(corners + count * 13, center, across, viewUp, parrySize, frameKind);
                    ++count;
                }
            }

            // 2. 1-to-1 Arkham Shadow Punch-To Reticle: rotating 3-arc hollow tech ring + STATIC upright center fist!
            if (count < MaxCues && !BatarangHandThrow.OwnsCombatReticle && IsStandingTarget(reticleTarget) &&
                (strikeTarget == null || activeStep.Prompt == StrikePrompt.None || reticleTarget!.Ptr != strikeTarget.Ptr))
            {
                float pulse = 1.0f + 0.04f * MathF.Sin(now * 0.007f);
                float rot = (now % 100000L) * 0.0014f;
                Vector3 towardEye = TowardEyeHorizontal(eye, reticleTarget!.Location);
                Vector3 chest = reticleTarget.Location + Vector3.UnitZ * 18f + towardEye * 24f;
                AddWorldQuad(corners, ref count, eye, forward, chest, CueReticlePunchTo, 1.08f * pulse, rot);
                if (count < MaxCues)
                    AddWorldQuad(corners, ref count, eye, forward, chest, CueHitFlash, 1.02f * pulse, 0f);
            }

            // 2.5. Batclaw 3D braided steel cable (2 perpendicular ribbons for full 3D cylinder visibility!)
            //      + 1-to-1 Arkham Shadow flat horizontal cyan Pull-Back arrow lying right on top of the Batclaw barrel!
            if (batclawCableActive && count + 3 <= MaxCues)
            {
                Vector3 seg = batclawCableEnd - batclawCableStart;
                float segLen = seg.Length();
                if (segLen > 8f)
                {
                    Vector3 cableDir = seg / segLen;
                    Vector3 mid = (batclawCableStart + batclawCableEnd) * 0.5f;
                    Vector3 side = Vector3.Cross(cableDir, Vector3.UnitZ);
                    if (side.LengthSquared() < 0.001f) side = viewRight;
                    else side = Vector3.Normalize(side);
                    Vector3 upPerp = Vector3.Normalize(Vector3.Cross(side, cableDir));

                    // Two perpendicular ribbons only as fallback when native RHarpoonGun.HarpoonRope is unavailable!
                    if (batclawDrawFallbackCable)
                    {
                        WriteRectQuad(corners + count++ * 13, mid, cableDir, side, segLen * 0.5f, 2.2f, CueBatclawCable);
                        if (count < MaxCues)
                            WriteRectQuad(corners + count++ * 13, mid, cableDir, upPerp, segLen * 0.5f, 2.2f, CueBatclawCable);
                    }

                    if (batclawShowPullOnHand && count < MaxCues)
                    {
                        // Exact Arkham Shadow flat horizontal cyan arrow lying right above the Batclaw barrel,
                        // angled straight back along the cable toward Batman's chest!
                        float pullPhase = (now % 500L) / 500f;
                        Vector3 backAlongCable = -cableDir;
                        Vector3 arrowPos = batclawCableStart + Vector3.UnitZ * 8.5f + backAlongCable * (pullPhase * 7.5f);
                        WriteRectQuad(corners + count++ * 13, arrowPos, side, backAlongCable, 5.5f, 8.5f, CueBatclawPullArrow);
                    }
                }
            }

            // 3. Active Arkham Shadow multi-layer animated rhythm prompt anchored STABLY in world space!
            if (count < MaxCues && IsPromptTargetValid(strikeTarget, activeStep.Prompt) &&
                activeStep.Prompt != StrikePrompt.None && activeStep.Prompt != StrikePrompt.BatclawPull)
            {
                var target = strikeTarget!;
                float scale = FreeflowContact.PromptScale(now - strikePromptShownAt);

                // World-space stabilization (Arkham Shadow style):
                // Anchor the enemy's base position and facing right-axis when we lock onto them so turning your head
                // or enemy hit-reaction staggers NEVER orbit or jitter the hit marks around!
                Vector3 toTargetHoriz = new(target.Location.X - eye.X, target.Location.Y - eye.Y, 0f);
                Vector3 freshRight = toTargetHoriz.LengthSquared() > 1f
                    ? Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, Vector3.Normalize(toTargetHoriz)))
                    : viewRight;
                if (_stableTargetPtr != target.Ptr)
                {
                    _stableTargetPtr = target.Ptr;
                    _stableAnchor = target.Location;
                    _stableRight = freshRight;
                }
                else
                {
                    // Ignore small hit-stagger jitter (<= 22uu); smoothly follow only genuine enemy relocation.
                    Vector3 drift = target.Location - _stableAnchor;
                    if (drift.LengthSquared() > 22f * 22f)
                        _stableAnchor = Vector3.Lerp(_stableAnchor, target.Location, 0.14f);
                    else
                        _stableAnchor.Z = _stableAnchor.Z + (target.Location.Z - _stableAnchor.Z) * 0.08f;
                    // Only re-orient right-axis slowly if player walked around the enemy.
                    if (Vector3.Dot(_stableRight, freshRight) < 0.92f)
                        _stableRight = Vector3.Normalize(Vector3.Lerp(_stableRight, freshRight, 0.12f));
                }
                Vector3 targetRight = _stableRight;

                if (activeStep.HasPreviewSecond && count + 2 < MaxCues)
                {
                    Vector3 secondPos = FreeflowContact.ProjectWidgetToReach(eye, ZonePosition(_stableAnchor, targetRight, activeStep.SecondZone), 54f);
                    AddWorldQuad(corners, ref count, eye, forward, secondPos, CuePunchRingNext, 0.72f);
                }
                if (activeStep.HasPreviewNext && count + 1 < MaxCues)
                {
                    Vector3 nextPos = FreeflowContact.ProjectWidgetToReach(eye, ZonePosition(_stableAnchor, targetRight, activeStep.NextZone), 54f);
                    AddWorldQuad(corners, ref count, eye, forward, nextPos, CuePunchRingNext, 0.80f);
                }

                // Subtle, rock-steady directional nudge (0..1 over 560ms, +-2.5uu) so arrows stay crisp and static in world!
                float sweepPhase = ((now - strikePromptShownAt) % 560L) / 560f;
                if (sweepPhase < 0f) sweepPhase += 1f;
                float sweep = sweepPhase - 0.5f;
                float arrowPulse = 1.0f + 0.06f * MathF.Sin(sweepPhase * MathF.PI);
                Vector3 promptPos = activeStep.Prompt == StrikePrompt.HammerDown
                    ? HammerDownWorldPosition(target, _stableAnchor, eye, sweep)
                    : PromptWorldPosition(_stableAnchor, eye, targetRight, activeStep, sweep);
                MotionCombat.ActivePromptWorldPos = promptPos;
                MotionCombat.HasActivePromptPos = true;

                int promptKind;
                float sizeMult;
                float promptAngleRad = 0f;
                bool addAnimOverlay = false;
                float overlaySpinSpeed = 0.0024f;
                switch (activeStep.Prompt)
                {
                    case StrikePrompt.SwingLeft:
                        // swing_left.png IS the >> chevron (rightward hook across enemy's jaw)
                        promptKind = CueSwingLeft;
                        sizeMult = 1.38f * scale * arrowPulse;
                        break;
                    case StrikePrompt.SwingRight:
                        // swing_right.png IS the << chevron (leftward hook across enemy's jaw)
                        promptKind = CueSwingRight;
                        sizeMult = 1.38f * scale * arrowPulse;
                        break;
                    case StrikePrompt.Uppercut:
                        promptKind = CueSwingUppercut;
                        sizeMult = 1.42f * scale * arrowPulse;
                        break;
                    case StrikePrompt.HammerDown:
                        promptKind = CueSwingDown;
                        sizeMult = HammerDownSizeMult * scale * arrowPulse;
                        break;
                    case StrikePrompt.DiagUpRight:
                        // Diagonal ↗ (up-right 45 deg, matching Arkham Shadow diagonal swipe!)
                        promptKind = CueSwingUppercut;
                        promptAngleRad = -MathF.PI / 4f;
                        sizeMult = 1.42f * scale * arrowPulse;
                        break;
                    case StrikePrompt.DiagUpLeft:
                        // Diagonal ↖ (up-left 45 deg, matching Arkham Shadow diagonal swipe!)
                        promptKind = CueSwingUppercut;
                        promptAngleRad = MathF.PI / 4f;
                        sizeMult = 1.42f * scale * arrowPulse;
                        break;
                    case StrikePrompt.DiagDownRight:
                        // Diagonal ↘ (down-right 45 deg)
                        promptKind = CueSwingUppercut;
                        promptAngleRad = -3f * MathF.PI / 4f;
                        sizeMult = 1.42f * scale * arrowPulse;
                        break;
                    case StrikePrompt.DiagDownLeft:
                        // Diagonal ↙ (down-left 45 deg)
                        promptKind = CueSwingUppercut;
                        promptAngleRad = 3f * MathF.PI / 4f;
                        sizeMult = 1.42f * scale * arrowPulse;
                        break;
                    case StrikePrompt.BatclawPull:
                        // Batclaw Hooked Pull-Back indicator: chevron + spinning ring pulsing TOWARD Batman in 3D depth!
                        promptKind = CueSwingDown;
                        sizeMult = 1.48f * scale * arrowPulse;
                        addAnimOverlay = true;
                        overlaySpinSpeed = 0.0055f;
                        break;
                    case StrikePrompt.Flurry:
                        int rem = Math.Clamp(activeStep.FlurryRemaining, 1, 5);
                        promptKind = CueFlurry5 + (5 - rem);
                        // 1-to-1 Arkham Shadow Beatdown: 1.5x scale + 0.10s elastic hit-pulse bounce on every punch!
                        float hitBounce = FreeflowContact.BeatdownHitPulse(now - hitStartedAt);
                        sizeMult = 1.55f * scale * hitBounce;
                        addAnimOverlay = true;
                        overlaySpinSpeed = 0.0068f;
                        break;
                    default:
                        promptKind = CuePunchRing;
                        sizeMult = 1.28f * scale;
                        addAnimOverlay = true;
                        break;
                }
                AddWorldQuad(corners, ref count, eye, forward, promptPos, promptKind, sizeMult, promptAngleRad);
                if (addAnimOverlay && count < MaxCues)
                {
                    float spin = (now % 100000L) * overlaySpinSpeed;
                    float breathe = 0.90f + 0.14f * MathF.Sin(now * 0.011f);
                    AddWorldQuad(corners, ref count, eye, forward, promptPos, CuePunchRingAnim, sizeMult * breathe, spin);
                }
            }
            else
            {
                _stableTargetPtr = 0;
                MotionCombat.HasActivePromptPos = false;
            }

            // 4. Volumetric 3-layer spreading Arkham Shadow smoke & impact flash VFX right at the fist contact point!
            long hitAge = now - hitStartedAt;
            if (hitDurationMs > 0 && hitAge >= 0 && hitAge < hitDurationMs && count < MaxCues)
            {
                float progress = Math.Clamp(hitAge / (float)hitDurationMs, 0f, 0.999f);
                float easeOut = 1f - (1f - progress) * (1f - progress);
                int burstFrame = Math.Min(8, (int)(progress * 9f));
                int ringFrame = Math.Min(7, (int)(progress * 8f));
                bool isCrit = hitStyle == HitStyleCritical;
                bool isCounter = hitStyle == HitStyleCounter;

                Vector3 driftDir = hitDirection.LengthSquared() > 0.01f
                    ? Vector3.Normalize(hitDirection)
                    : Vector3.Normalize(forward);
                Vector3 towardEye = TowardEyeHorizontal(eye, hitPoint);
                float baseAngle = (hitStartedAt % 628L) * 0.01f;

                int ringKind = isCounter
                    ? CueCounterRingBase + ringFrame
                    : (isCrit ? CueCritRingBase + ringFrame : CueHitRingBase + ringFrame);
                int burstKind = (isCrit ? CueCritBurstBase : CueHitBurstBase) + burstFrame;

                // Layer 1 (Primary expanding volumetric smoke/shockwave puff — spreads wide along swing direction!)
                Vector3 smokePos1 = hitPoint + driftDir * (easeOut * 24f) + Vector3.UnitZ * (easeOut * 8f);
                float smokeScale1 = (isCrit ? 1.85f : 1.55f) + easeOut * (isCrit ? 2.85f : 2.55f);
                AddWorldQuad(corners, ref count, eye, forward, smokePos1, ringKind, smokeScale1, baseAngle + progress * 0.55f);

                // Layer 2 (3D stereo depth secondary billowing smoke cloud — offset in depth & counter-rotated!)
                if (progress > 0.05f && count < MaxCues)
                {
                    int ringFrame2 = Math.Max(0, ringFrame - 1);
                    int ringKind2 = isCounter
                        ? CueCounterRingBase + ringFrame2
                        : (isCrit ? CueCritRingBase + ringFrame2 : CueHitRingBase + ringFrame2);
                    Vector3 smokePos2 = hitPoint + driftDir * (easeOut * 14f) - towardEye * (8f + easeOut * 8f) + Vector3.UnitZ * (easeOut * 14f);
                    float smokeScale2 = (isCrit ? 1.50f : 1.30f) + easeOut * (isCrit ? 2.45f : 2.15f);
                    AddWorldQuad(corners, ref count, eye, forward, smokePos2, ringKind2, smokeScale2, -baseAngle - progress * 0.45f);
                }

                // Layer 3 (Snappy impact flash core right at the fist contact point during the first 70% of the impact)
                if (progress < 0.72f && count < MaxCues)
                {
                    float coreExpand = 1.45f + easeOut * (isCrit ? 1.45f : 1.15f);
                    AddWorldQuad(corners, ref count, eye, forward, hitPoint + towardEye * 4f, burstKind, coreExpand, baseAngle * 0.5f);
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

    private static Vector3 HammerDownWorldPosition(RPawnVillain target, Vector3 fallbackAnchor, Vector3 eye, float wave)
    {
        // Anchor directly over the tilted enemy's upper chest / sternum (Bip01_Spine2, 1-to-1 Arkham Shadow).
        Vector3 bonePos = fallbackAnchor + Vector3.UnitZ * 44f;
        if (target.Mesh is { IsValid: true } mesh)
        {
            try
            {
                Vector3 chest = mesh.GetBoneLocation(new FName("Bip01_Spine2"), 0);
                if (float.IsFinite(chest.X) && chest.LengthSquared() > 1f)
                {
                    bonePos = chest + Vector3.UnitZ * HammerDownBoneOffsetZ;
                }
                else
                {
                    Vector3 neck = mesh.GetBoneLocation(new FName("Bip01_Neck"), 0);
                    if (float.IsFinite(neck.X) && neck.LengthSquared() > 1f)
                        bonePos = neck - Vector3.UnitZ * 8f;
                }
            }
            catch (Exception) { }
        }
        Vector3 towardEye = TowardEyeHorizontal(eye, bonePos);
        Vector3 rawAnchor = bonePos + towardEye * HammerDownTowardEyeOffset - Vector3.UnitZ * (wave * 3.5f);
        return FreeflowContact.ProjectWidgetToReach(eye, rawAnchor, HammerDownMaxReach);
    }

    private static Vector3 PromptWorldPosition(Vector3 anchor, Vector3 eye, Vector3 targetRight,
        ComboPromptStep step, float wave)
    {
        // Rock-solid world-space placement with subtle +-2.5uu directional nudge along the exact swipe direction!
        Vector3 rawAnchor;
        if (CombatHandMotion.IsDirectionalPrompt(step.Prompt))
        {
            var (dirR, dirU) = CombatHandMotion.DirectionalPromptAxis(step.Prompt);
            Vector3 basePos = step.Prompt switch
            {
                StrikePrompt.SwingLeft or StrikePrompt.DiagUpRight or StrikePrompt.DiagDownRight =>
                    anchor + Vector3.UnitZ * 34f - targetRight * 14f,
                StrikePrompt.SwingRight or StrikePrompt.DiagUpLeft or StrikePrompt.DiagDownLeft =>
                    anchor + Vector3.UnitZ * 34f + targetRight * 14f,
                StrikePrompt.Uppercut => anchor + Vector3.UnitZ * 30f,
                StrikePrompt.HammerDown => anchor + Vector3.UnitZ * 42f,
                _ => anchor + Vector3.UnitZ * 34f,
            };
            rawAnchor = basePos + (targetRight * dirR + Vector3.UnitZ * dirU) * (wave * 5f);
        }
        else if (step.Prompt == StrikePrompt.BatclawPull)
        {
            // Visibly pulls toward Batman in 3D stereo depth so the yank gesture is unmistakable!
            Vector3 toward = TowardEyeHorizontal(eye, anchor);
            rawAnchor = anchor + Vector3.UnitZ * 26f + toward * (18f + (wave + 0.5f) * 20f);
            return FreeflowContact.ProjectWidgetToReach(eye, rawAnchor, 90f);
        }
        else
        {
            rawAnchor = ZonePosition(anchor, targetRight, step.Zone);
        }
        return FreeflowContact.ProjectWidgetToReach(eye, rawAnchor, 54f);
    }

    private static bool IsStandingTarget(RPawnVillain? enemy) =>
        enemy is { IsValid: true, bDeleteMe: false, Health: > 0, Physics: Actor.EPhysics.PHYS_Walking } &&
        !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable() &&
        !EnemyAnimPlayer.IsKoPending(enemy);

    // During Batclaw Slow-Motion Slam (HammerDown), the enemy is floating airborne in knockback state right in front of Batman!
    private static bool IsPromptTargetValid(RPawnVillain? enemy, StrikePrompt prompt) =>
        enemy is { IsValid: true, bDeleteMe: false, Health: > 0 } &&
        !EnemyAnimPlayer.IsKoPending(enemy) &&
        (prompt == StrikePrompt.HammerDown
            ? (enemy.Physics == Actor.EPhysics.PHYS_Walking || enemy.Physics == Actor.EPhysics.PHYS_Falling)
            : (enemy.Physics == Actor.EPhysics.PHYS_Walking &&
               !enemy.IsIncapacitated() && !enemy.IsFloorStrikeable() && !enemy.IsFloorPickupable()));

    // Wide, non-overlapping Arkham Shadow triangular body-zone spacing (matches reference screenshot 1-to-1):
    // - LeftChest:  lower-left ribs (-34uu, Z+10uu)
    // - RightChest: mid-right chest (+32uu, Z+26uu)
    // - Head:       upper-left head (-12uu, Z+52uu)
    private static Vector3 ZonePosition(Vector3 anchor, Vector3 targetRight, StrikeZone zone) => zone switch
    {
        StrikeZone.Head => anchor + Vector3.UnitZ * 52f - targetRight * 12f,
        StrikeZone.LeftChest => anchor + Vector3.UnitZ * 10f - targetRight * 34f,
        StrikeZone.RightChest => anchor + Vector3.UnitZ * 26f + targetRight * 32f,
        _ => anchor + Vector3.UnitZ * 24f,
    };

    internal static bool Eligible(RPawnVillain enemy, RPawnPlayer player)
    {
        var move = enemy.CombatMove;
        if (move is not { IsValid: true } || ShadowEnemyAi.IsDefended(enemy.Ptr)) return false;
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

    private static int ClassifyThreatCue(RPawnVillain enemy, RPawnPlayer player)
    {
        var move = enemy.CombatMove;
        if (move is not { IsValid: true } || ShadowEnemyAi.IsDefended(enemy.Ptr)) return -1;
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

    private long TrackThreatStart(nint enemyPtr, long now)
    {
        int freeSlot = 0;
        long oldestSeen = long.MaxValue;
        for (int i = 0; i < _threatIds.Length; ++i)
        {
            if (_threatIds[i] == enemyPtr && now - _threatSeen[i] < 400)
            {
                _threatSeen[i] = now;
                return _threatStart[i];
            }
            if (_threatSeen[i] < oldestSeen)
            {
                oldestSeen = _threatSeen[i];
                freeSlot = i;
            }
        }
        _threatIds[freeSlot] = enemyPtr;
        _threatStart[freeSlot] = now;
        _threatSeen[freeSlot] = now;
        return now;
    }

    private static void WriteRectQuad(float* vertices, Vector3 center, Vector3 across, Vector3 axis,
        float halfWidth, float halfHeight, int kind)
    {
        for (int corner = 0; corner < 4; ++corner)
        {
            Vector3 point = center + across * ((corner & 1) == 0 ? -halfWidth : halfWidth) +
                axis * (corner < 2 ? halfHeight : -halfHeight);
            vertices[corner * 3] = point.X;
            vertices[corner * 3 + 1] = point.Y;
            vertices[corner * 3 + 2] = point.Z;
        }
        vertices[12] = kind;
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
