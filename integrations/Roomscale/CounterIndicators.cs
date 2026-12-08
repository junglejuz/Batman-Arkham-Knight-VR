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
    internal const int CueGrabBreakArc = 64;     // Arkham Shadow-style golden curved both-arms side-arc breakout cue
    internal const int CueDualGrabBorder = 65;   // Arkham Shadow StealthTakedown bat-wing cyan border ring for Dual Grab
    internal const int CueDualGrabHand = 66;     // Arkham Shadow Pull_Hand (Fill+Outline+Glow+Shadow) for open-hand reach
    internal const int CueDualLiftUp = 67;       // Dual-hand upward lift chevrons + gripping hands for Team Takedown trigger
    internal const int CueBeatdownRing = 68;     // Arkham Shadow Beatdown outer double ring + inner thin ring (fill-up phase)
    internal const int CueBeatdownFill = 69;     // Arkham Shadow Beatdown expanding golden center fill disc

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

    // Tunable Arkham Shadow 1-to-1 Beatdown fill-up & countdown indicator scale & animation
    private const float BeatdownSizeMult = 1.55f;
    private const float BeatdownOverlaySpinSpeed = 0.0068f;

    // Tunable Enemy Grab Break-Free (both-arms side-arc shake) indicator placement & motion
    private const float GrabBreakForwardUu = 78f;
    private const float GrabBreakVerticalOffsetUu = -7f;
    private const float GrabBreakHalfSizeUu = 16.5f;
    private const float GrabBreakRockAmplitudeUu = 3.2f;
    private const float GrabBreakRockAngleRad = 0.085f;

    private static bool grabBreakActive;
    private static int grabBreakLastDir;
    private static long grabBreakLastImpulseAt;

    // Tunable Dual / Batmobile Takedown Grab & Upward Lift indicator spatial offsets
    private const float DualGrabVerticalOffsetUu = 20f;
    private const float DualGrabTowardEyeUu = 26f;
    private const float DualGrabBorderSizeMult = 1.24f;
    private const float DualGrabHandSizeMult = 0.62f;
    private const float DualGrabHandSpreadUu = 8.4f;
    private const float DualGrabHandDropUu = 2.6f;
    private const float DualGrabHandInwardPulseUu = 1.2f;
    private const float DualLiftVerticalOffsetUu = 36f;
    private const float DualLiftTowardEyeUu = 26f;
    private const float DualLiftMaxReachUu = 62f;
    private const float DualLiftSizeMult = 1.32f;
    private const float DualLiftCycleRiseUu = 7.5f;
    private const float DualLiftProgressRiseUu = 11.0f;

    // Tunable Arkham Shadow Combat Ground Takedown indicator placement, scale, and pulse
    private const float GroundReticleTowardEyeUu = 18f;
    private const float GroundReticleRingSizeMult = 1.06f;
    private const float GroundReticleFistSizeMult = 1.00f;
    private const float GroundMultiTowardEyeUu = 14f;
    private const float GroundMultiMaxReachUu = 64f;
    private const float GroundMultiSizeMult = 1.48f;
    private const float GroundHammerTowardEyeUu = 14f;
    private const float GroundHammerMaxReachUu = 64f;
    private const float GroundHammerSizeMult = 1.12f;
    private const float GroundHammerPulseDropUu = 4.5f;
    private const float GroundHammerLatchedScale = 0.82f;

    private static bool dualGrabReady;
    private static bool dualGrabHolding;
    private static RPawnVillain? dualGrabTarget;
    private static float dualLiftProgress;
    private static float dualStickBreakProgress;

    internal static void SetDualTakedownCue(bool ready, bool holding, RPawnVillain? target,
        float liftProgress, float stickBreakProgress)
    {
        dualGrabReady = ready;
        dualGrabHolding = holding;
        dualGrabTarget = target;
        dualLiftProgress = Math.Clamp(liftProgress, 0f, 1f);
        dualStickBreakProgress = Math.Clamp(stickBreakProgress, 0f, 1f);
    }

    internal static void SetGrabBreakCue(bool active, int lastDir, long lastImpulseAt)
    {
        grabBreakActive = active;
        grabBreakLastDir = lastDir;
        grabBreakLastImpulseAt = lastImpulseAt;
    }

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

    internal static void TriggerHitFlash(Vector3 contact, Vector3 swingDir, long startedAt, long durationMs, int style)
    {
        hitPoint = contact;
        hitDirection = swingDir;
        hitStartedAt = startedAt;
        hitDurationMs = durationMs;
        hitStyle = style;
    }

    internal static void ClearStandingPrompts()
    {
        reticleTarget = null;
        strikeTarget = null;
        activeStep = default;
        batclawCableActive = false;
        batclawShowPullOnHand = false;
        grabBreakActive = false;
        dualGrabReady = false;
        dualGrabHolding = false;
        dualGrabTarget = null;
        dualLiftProgress = 0f;
        dualStickBreakProgress = 0f;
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
        grabBreakActive = false;
        dualGrabReady = false;
        dualGrabHolding = false;
        dualGrabTarget = null;
        dualLiftProgress = 0f;
        dualStickBreakProgress = 0f;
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
    private nint _beatdownTargetPtr;
    private int _beatdownLastRemaining;
    private float _beatdownFillFrom;
    private float _beatdownFillTo;
    private long _beatdownFillChangedAt;

    private void Clear()
    {
        if (_publish != null && _hadCue) _publish(null, 0);
        _hadCue = false;
        _stableTargetPtr = 0;
        _beatdownTargetPtr = 0;
        _beatdownLastRemaining = 0;
        _beatdownFillFrom = 0f;
        _beatdownFillTo = 0f;
        _beatdownFillChangedAt = 0;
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
                (player.Physics != Actor.EPhysics.PHYS_Walking && !MotionCombat.IsAerialVaulting && !EnemyGrabHandler.IsPlayerGrabbed && !DualTakedownGrab.IsActive && !GroundTakedownController.IsActive) ||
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
                {
                    var headFx = enemy.HeadPSC;
                    uint flags = (uint)(cueKind + 1) | (enemy.bAttackingPSActive ? 0x100u : 0u);
                    if (headFx is { IsValid: true })
                        flags |= 0x200u | (headFx.bIsActive ? 0x400u : 0u) | (headFx.HiddenGame ? 0x800u : 0u);
                    var actualForward = _controller.PlayerCamera is R3rdPersonCamera { IsValid: true } camera
                        ? camera.ActualCameraRotation.ToDirection() : Vector3.Zero;
                    WorldIndicatorCapture.Record("attack", enemy.Ptr,
                        flags, enemy.Location, enemy.Location + Vector3.UnitZ * (enemy.BaseEyeHeight + 28f),
                        fwdNorm, actualForward, _controller.Rotation.ToDirection());
                }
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
            //    Suppressed on a target currently showing the Dual / Batmobile Takedown open-hand Pull_Hand indicator.
            bool showDualGrabOnReticle = dualGrabReady && !dualGrabHolding && IsStandingTarget(dualGrabTarget);
            if (count < MaxCues && !BatarangHandThrow.OwnsCombatReticle && IsStandingTarget(reticleTarget) &&
                !(showDualGrabOnReticle && reticleTarget!.Ptr == dualGrabTarget!.Ptr) &&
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

            // 2.1. Grounded Enemy Punch-To Reticle (Arkham Shadow Ground Takedown acquisition prompt on floored enemy)
            if (!GroundTakedownController.IsActive && count < MaxCues && !BatarangHandThrow.OwnsCombatReticle &&
                !IsStandingTarget(reticleTarget) && !showDualGrabOnReticle &&
                GroundTakedownController.FloorReticleTarget is { IsValid: true, bDeleteMe: false, Health: > 0 } floorTarget &&
                floorTarget.IsFloorStrikeable())
            {
                float pulse = 1.0f + 0.04f * MathF.Sin(now * 0.007f);
                float rot = (now % 100000L) * 0.0014f;
                Vector3 chestBone = GroundTakedownController.SampleEnemyChestWorld(floorTarget);
                Vector3 towardEye = TowardEyeHorizontal(eye, chestBone);
                Vector3 reticlePos = chestBone + towardEye * GroundReticleTowardEyeUu;
                AddWorldQuad(corners, ref count, eye, forward, reticlePos, CueReticlePunchTo, GroundReticleRingSizeMult * pulse, rot);
                if (count < MaxCues)
                    AddWorldQuad(corners, ref count, eye, forward, reticlePos, CueHitFlash, GroundReticleFistSizeMult * pulse, 0f);
            }

            // 2.2. Dual / Batmobile Takedown Predator-Style Reach Indicator (exact Arkham Shadow StealthTakedown arc + open hands)
            if (showDualGrabOnReticle && count < MaxCues)
            {
                float pulse = 1.0f + 0.04f * MathF.Sin(now * 0.008f);
                float inwardWave = 0.5f + 0.5f * MathF.Sin(now * 0.009f);
                Vector3 towardEye = TowardEyeHorizontal(eye, dualGrabTarget!.Location);
                Vector3 center = dualGrabTarget.Location + Vector3.UnitZ * DualGrabVerticalOffsetUu + towardEye * DualGrabTowardEyeUu;
                // Keep top/bottom open-arc ring upright (angle = 0) matching Arkham Shadow's Stealth Takedown reticle.
                AddWorldQuad(corners, ref count, eye, forward, center, CueDualGrabBorder, DualGrabBorderSizeMult * pulse, 0f);
                if (count + 2 <= MaxCues && CounterCueGeometry.TryPlace(eye, forward, center,
                    out var placedCenter, out var across, out var axis, out var baseSize) &&
                    Vector3.DistanceSquared(placedCenter, center) <= 1f)
                {
                    float scaleFactor = baseSize / 16f;
                    float spread = MathF.Max(4f, DualGrabHandSpreadUu - inwardWave * DualGrabHandInwardPulseUu) * scaleFactor;
                    float drop = DualGrabHandDropUu * scaleFactor;
                    float handHalfSize = baseSize * DualGrabHandSizeMult * (1.0f + 0.03f * inwardWave);
                    Vector3 handCenter = placedCenter - axis * drop;
                    // Left open hand (mirrored via -across) and right open hand (+across) tucked inside the open-arc ring
                    WriteQuad(corners + count++ * 13, handCenter - across * spread, -across, axis, handHalfSize, CueDualGrabHand);
                    WriteQuad(corners + count++ * 13, handCenter + across * spread, across, axis, handHalfSize, CueDualGrabHand);
                }
            }

            // 2.3. Dual / Batmobile Takedown Upward Lift Indicator (while holding enemy's shoulders from the front)
            if (dualGrabHolding && IsStandingTarget(dualGrabTarget) && count < MaxCues)
            {
                float cycle = (now % 760L) / 760f;
                float smoothCycle = cycle * cycle * (3f - 2f * cycle);
                float pulse = (1.0f + 0.08f * MathF.Sin(cycle * MathF.PI) + 0.22f * dualLiftProgress) *
                    (1.0f - 0.18f * dualStickBreakProgress);
                Vector3 towardEye = TowardEyeHorizontal(eye, dualGrabTarget!.Location);
                Vector3 liftRaw = dualGrabTarget.Location
                    + Vector3.UnitZ * (DualLiftVerticalOffsetUu + smoothCycle * DualLiftCycleRiseUu + dualLiftProgress * DualLiftProgressRiseUu)
                    + towardEye * DualLiftTowardEyeUu;
                Vector3 liftPos = FreeflowContact.ProjectWidgetToReach(eye, liftRaw, DualLiftMaxReachUu);
                AddWorldQuad(corners, ref count, eye, forward, liftPos, CueDualLiftUp, DualLiftSizeMult * pulse, 0f);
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

            // 2.7. Enemy Grab Break-Free indicator (both-arms side-arc shake, Arkham Shadow golden style)
            if (grabBreakActive && count < MaxCues)
            {
                float wave = MathF.Sin(now * 0.011f);
                long impulseAge = now - grabBreakLastImpulseAt;
                float impulsePop = (grabBreakLastImpulseAt != 0 && impulseAge >= 0 && impulseAge < 160)
                    ? 1f - impulseAge / 160f
                    : 0f;
                float pulse = 1.0f + 0.06f * MathF.Abs(wave) + 0.24f * impulsePop;
                float rockShift = wave * GrabBreakRockAmplitudeUu + grabBreakLastDir * (impulsePop * 4.5f);
                float rockAngle = -wave * GrabBreakRockAngleRad;
                float c = MathF.Cos(rockAngle), s = MathF.Sin(rockAngle);
                Vector3 arcAcross = viewRight * c + viewUp * s;
                Vector3 arcUp = -viewRight * s + viewUp * c;
                Vector3 center = eye + fwdNorm * GrabBreakForwardUu + viewUp * GrabBreakVerticalOffsetUu + viewRight * rockShift;
                WriteQuad(corners + count * 13, center, arcAcross, arcUp, GrabBreakHalfSizeUu * pulse, CueGrabBreakArc);
                ++count;
            }

            // 2.8. Arkham Shadow Combat Ground Takedown active cues:
            //      - 5 -> 4 -> 3 -> 2 -> 1 MultiPunch countdown over the downed enemy's head
            //      - Two mirrored downward Hammer cues (Left +170 deg roll, Right -170 deg roll) with independent offsets
            if (GroundTakedownController.IsActive &&
                GroundTakedownController.ActiveTarget is { IsValid: true, bDeleteMe: false } gtTarget &&
                count < MaxCues)
            {
                Vector3 headWorld = GroundTakedownController.SampleEnemyHeadWorld(gtTarget);
                Vector3 comboFwd = GroundTakedownController.ActiveComboForward;
                Vector3 comboRight = GroundTakedownController.ActiveComboRight;

                if (GroundTakedownController.MultiPromptVisible && GroundTakedownController.RemainingHits > 0)
                {
                    int rem = Math.Clamp(GroundTakedownController.RemainingHits, 1, 5);
                    int cueKind = CueFlurry5 + (5 - rem);
                    float scale = FreeflowContact.PromptScale(now - GroundTakedownController.PromptShownAt);
                    float hitBounce = FreeflowContact.BeatdownHitPulse(now - GroundTakedownController.LastHitAt);
                    float sizeMult = GroundMultiSizeMult * scale * hitBounce;
                    Vector3 rawPos = GroundTakedownMath.ComputeMultiPunchWidgetWorld(headWorld, comboFwd, comboRight);
                    Vector3 towardEye = TowardEyeHorizontal(eye, rawPos);
                    Vector3 multiPos = FreeflowContact.ProjectWidgetToReach(eye, rawPos + towardEye * GroundMultiTowardEyeUu, GroundMultiMaxReachUu);
                    MotionCombat.ActivePromptWorldPos = multiPos;
                    MotionCombat.HasActivePromptPos = true;
                    AddGroundWorldQuad(corners, ref count, eye, forward, multiPos, cueKind, sizeMult, 0f);
                    if (count < MaxCues)
                    {
                        float spin = (now % 100000L) * 0.0068f;
                        float breathe = 0.90f + 0.14f * MathF.Sin(now * 0.011f);
                        AddGroundWorldQuad(corners, ref count, eye, forward, multiPos, CuePunchRingAnim, sizeMult * breathe, spin);
                    }
                }
                else if (GroundTakedownController.CurrentPhase == GroundTakedownPhase.DualHammer)
                {
                    float cycle = ((now - GroundTakedownController.PromptShownAt) % 560L) / 560f;
                    if (cycle < 0f) cycle += 1f;
                    float arrowPulse = 1.0f + 0.06f * MathF.Sin(cycle * MathF.PI);
                    float popScale = FreeflowContact.PromptScale(now - GroundTakedownController.PromptShownAt);
                    Vector3 dropOffset = -Vector3.UnitZ * (cycle * GroundHammerPulseDropUu);

                    Vector3 leftRaw = GroundTakedownMath.ComputeHammerWidgetWorld(false, headWorld, comboFwd, comboRight) + dropOffset;
                    Vector3 leftPos = FreeflowContact.ProjectWidgetToReach(eye,
                        leftRaw + TowardEyeHorizontal(eye, leftRaw) * GroundHammerTowardEyeUu, GroundHammerMaxReachUu);
                    float leftScale = GroundHammerSizeMult * popScale * arrowPulse *
                        (GroundTakedownController.LeftHammerLatched ? GroundHammerLatchedScale : 1f);
                    float leftTilt = GroundTakedownMath.HammerRollToDownwardTiltRad(GroundTakedownMath.LeftHammerCueRollDeg);
                    AddGroundWorldQuad(corners, ref count, eye, forward, leftPos, CueSwingDown, leftScale, leftTilt, mirrorHorizontal: false);

                    if (count < MaxCues)
                    {
                        Vector3 rightRaw = GroundTakedownMath.ComputeHammerWidgetWorld(true, headWorld, comboFwd, comboRight) + dropOffset;
                        Vector3 rightPos = FreeflowContact.ProjectWidgetToReach(eye,
                            rightRaw + TowardEyeHorizontal(eye, rightRaw) * GroundHammerTowardEyeUu, GroundHammerMaxReachUu);
                        float rightScale = GroundHammerSizeMult * popScale * arrowPulse *
                            (GroundTakedownController.RightHammerLatched ? GroundHammerLatchedScale : 1f);
                        float rightTilt = GroundTakedownMath.HammerRollToDownwardTiltRad(GroundTakedownMath.RightHammerCueRollDeg);
                        AddGroundWorldQuad(corners, ref count, eye, forward, rightPos, CueSwingDown, rightScale, rightTilt, mirrorHorizontal: true);
                    }
                }
            }

            // 3. Active Arkham Shadow multi-layer animated rhythm prompt anchored STABLY in world space!
            bool dualOwnsStrikeTarget = (showDualGrabOnReticle || dualGrabHolding) &&
                dualGrabTarget != null && strikeTarget != null && strikeTarget.Ptr == dualGrabTarget.Ptr;
            if (count < MaxCues && !dualOwnsStrikeTarget && IsPromptTargetValid(strikeTarget, activeStep.Prompt) &&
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
                        // 1-to-1 Arkham Shadow Beatdown: 1.5x scale + 0.10s elastic hit-pulse bounce on every punch!
                        // Fill-up phase (hits 1..4): golden center disc expands progressively inside the concentric ring;
                        // Countdown phase (4->3->2->1): full luminous golden fill behind the countdown numeral!
                        float hitBounce = FreeflowContact.BeatdownHitPulse(now - hitStartedAt);
                        sizeMult = BeatdownSizeMult * scale * hitBounce;
                        float targetFill = FreeflowContact.BeatdownFillTargetScale(activeStep);
                        bool hasFillPhase = targetFill > 0f;
                        bool inFillPhase = hasFillPhase && activeStep.FlurryRemaining > activeStep.FlurryCountdownStart;
                        if (hasFillPhase)
                        {
                            if (_beatdownTargetPtr != target.Ptr)
                            {
                                _beatdownTargetPtr = target.Ptr;
                                _beatdownLastRemaining = activeStep.FlurryRemaining;
                                _beatdownFillFrom = targetFill;
                                _beatdownFillTo = targetFill;
                                _beatdownFillChangedAt = now;
                            }
                            else if (_beatdownLastRemaining != activeStep.FlurryRemaining)
                            {
                                _beatdownFillFrom = FreeflowContact.BeatdownFillAnimatedScale(
                                    _beatdownFillFrom, _beatdownFillTo, now - _beatdownFillChangedAt);
                                _beatdownFillTo = targetFill;
                                _beatdownLastRemaining = activeStep.FlurryRemaining;
                                _beatdownFillChangedAt = now;
                            }
                            float fillScale = FreeflowContact.BeatdownFillAnimatedScale(
                                _beatdownFillFrom, _beatdownFillTo, now - _beatdownFillChangedAt);
                            if (fillScale > 0.01f && count < MaxCues)
                                AddWorldQuad(corners, ref count, eye, forward, promptPos, CueBeatdownFill, sizeMult * fillScale, 0f);
                        }
                        else
                        {
                            _beatdownTargetPtr = 0;
                            _beatdownLastRemaining = 0;
                        }
                        if (inFillPhase)
                        {
                            promptKind = CueBeatdownRing;
                        }
                        else
                        {
                            int rem = Math.Clamp(activeStep.FlurryRemaining, 1, 5);
                            promptKind = CueFlurry5 + (5 - rem);
                        }
                        addAnimOverlay = true;
                        overlaySpinSpeed = BeatdownOverlaySpinSpeed;
                        break;
                    default:
                        promptKind = CuePunchRing;
                        sizeMult = 1.28f * scale;
                        addAnimOverlay = true;
                        break;
                }
                if (activeStep.Prompt != StrikePrompt.Flurry)
                {
                    _beatdownTargetPtr = 0;
                    _beatdownLastRemaining = 0;
                }
                AddWorldQuad(corners, ref count, eye, forward, promptPos, promptKind, sizeMult, promptAngleRad);
                if (addAnimOverlay && count < MaxCues)
                {
                    float spin = (now % 100000L) * overlaySpinSpeed;
                    float breathe = 0.90f + 0.14f * MathF.Sin(now * 0.011f);
                    AddWorldQuad(corners, ref count, eye, forward, promptPos, CuePunchRingAnim, sizeMult * breathe, spin);
                }
            }
            else if (!GroundTakedownController.IsActive)
            {
                _stableTargetPtr = 0;
                _beatdownTargetPtr = 0;
                _beatdownLastRemaining = 0;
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
            ? (enemy.Physics == Actor.EPhysics.PHYS_Walking || enemy.Physics == Actor.EPhysics.PHYS_Falling || enemy.Physics == Actor.EPhysics.PHYS_None)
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

    // Wide-angle world quad placement for floor-level Ground Takedown cues (visible across full ~80 deg VR vertical FOV
    // instead of being dropped by CounterCueGeometry's 34 deg standing-combat cone when looking down over a floored enemy).
    private static void AddGroundWorldQuad(float* corners, ref uint count, Vector3 eye, Vector3 forward,
        Vector3 position, int kind, float sizeMultiplier, float angleRad = 0f, bool mirrorHorizontal = false)
    {
        if (count >= MaxCues) return;
        Vector3 delta = position - eye;
        float range = delta.Length();
        if (!float.IsFinite(range) || range < 5f || forward.LengthSquared() < 0.5f) return;
        Vector3 fwd = Vector3.Normalize(forward);
        float depth = Vector3.Dot(delta, fwd);
        if (depth < 8f) return;
        Vector3 toPos = delta / range;
        Vector3 across = Vector3.Cross(Vector3.UnitZ, toPos);
        if (across.LengthSquared() < 0.001f)
            across = Vector3.Cross(Vector3.UnitZ, fwd);
        if (across.LengthSquared() < 0.001f) return;
        across = Vector3.Normalize(across);
        Vector3 axis = Vector3.Normalize(Vector3.Cross(toPos, across));
        float size = Math.Clamp(range * 0.065f, 10f, 22f);
        if (angleRad != 0f)
        {
            float c = MathF.Cos(angleRad), s = MathF.Sin(angleRad);
            Vector3 rotAcross = across * c + axis * s;
            Vector3 rotAxis = -across * s + axis * c;
            across = rotAcross;
            axis = rotAxis;
        }
        if (mirrorHorizontal)
            across = -across;
        WriteQuad(corners + count++ * 13, position, across, axis, size * sizeMultiplier, kind);
    }

    private static void AddWorldQuad(float* corners, ref uint count, Vector3 eye, Vector3 forward,
        Vector3 position, int kind, float sizeMultiplier, float angleRad = 0f, bool mirrorHorizontal = false)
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
            if (mirrorHorizontal)
                across = -across;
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
