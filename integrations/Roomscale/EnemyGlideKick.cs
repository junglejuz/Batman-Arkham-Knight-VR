#nullable enable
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
public sealed class EnemyGlideKick : Script
{
    private enum Stage { Idle, Approach, Impact, Follow }
    private static readonly string[,] Clips = {
        {"CH_Btmn_GlideKick_In","CH_Btmn_GlideKick_Idle","CH_Btmn_GlideKick_Kick"},
        {"CH_Btmn_GlideKick_SteepAngle_In","CH_Btmn_GlideKick_SteepAngle_Idle","CH_Btmn_GlideKick_SteepAngle_Kick"},
        {"CH_Btmn_GlideKick_Drop_In","CH_Btmn_GlideKick_Drop_Idle","CH_Btmn_GlideKick_Drop_Kick"}
    };
    private static readonly FName GlidingState = new("CapeGlide");
    private static readonly FName Foot = new("Bip01_L_Foot"), Toe = new("Bip01_L_Toe0");
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Input(int targeting);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    private static Input? read;
    private static EnemyGlideKick? active;
    private static CombatTuningValues Tune => CombatTuning.Current;
    private Stage stage;
    private RPawnPlayer? owner;
    private RPawnVillain? target, preview;
    private RSpecialMoveInstance_GlideKick? move;
    private static nint cancelledMove;
    [Redirect(typeof(RSpecialMoveInstance_GlideKick), nameof(RSpecialMoveInstance_GlideKick.TriggerSpecialMove))]
    private static void BeginNative(RSpecialMoveInstance_GlideKick self, REnvironmentCheckTicker.FEnvironmentSpecialMoveLocator Loc)
    {
        if (self.Ptr == cancelledMove) cancelledMove = 0;
        self.TriggerSpecialMove(Loc);
    }
    [Redirect(typeof(RSpecialMoveInstance_GlideKick), nameof(RSpecialMoveInstance_GlideKick.GlideKickDone))]
    private static void EndNative(RSpecialMoveInstance_GlideKick self)
    {
        self.GlideKickDone();
        if (active is { } k && k.move?.Ptr == self.Ptr) k.Mark("native kick done");
    }
    private uint acceptedPress;
    private bool ownsCue, pending, fired, hit, feedback, swept, missed, prepared;
    private int variant;
    private long started, impactStart, nextSearch;
    private float clock, airborneApproachTime, prepTime, lostSight, brakeSpeed;
    private bool braking, landed;
    private Vector3 previousEnemy;
    private Vector3 heel, toe, effect, approach, impactOrigin, nativeTargetCorrection;
    private ulong lastSteeringFrame = ulong.MaxValue;
    private RObjectPool? feedbackPool;
    private ParticleSystem? impactFx;
    private Rotator fxRotation;
    private int fxPriority;
    private float fxScale;
    private AkEvent? impactAudio;
    private Actor? audioActor;
    private static readonly FName NativeFx = new("fx_GlideKick1_p"), NativeAudio = new("Play_Player_FlyKick");
    private bool loggedIdle, loggedWindup, sampled, requestedAirStrike, perchLaunch, sawAirborne;
    private uint observedPress;
    internal static bool StabilizeLanding(RPawnPlayer pawn) =>
        active is { } k && k.owner?.Ptr == pawn.Ptr && k.stage is Stage.Impact or Stage.Follow ||
        BatmanGestureAnimation.KickLandingOn(pawn);
    internal static bool TryApproachYaw(RPawnPlayer pawn, out float radians)
    {
        radians = 0;
        if (active is not { } k || k.owner?.Ptr != pawn.Ptr) return false;
        radians = MathF.Atan2(k.approach.Y, k.approach.X);
        return true;
    }
    private static bool OrdinaryConfig(RPawnPlayer pawn, nint config) =>
        config != 0 && (pawn.GlideKickMove?.Ptr == config || pawn.ShortGlideKickMove?.Ptr == config ||
            pawn.LowGlideKickMove?.Ptr == config || pawn.BoostGlideKickMove?.Ptr == config);
    private ulong lastFrame;
    private float lastPhase;
    private RPlayerController? controller;
    internal static bool Owns(RPawnPlayerAnim? p) => p != null && active?.owner?.Ptr == p.Ptr;
    private void Mark(string name)
    {
        if (Tune.KickTimeline > 0) Debug.Log($"AKVR glide kick {name} elapsedMs={Environment.TickCount64 - started} impact={clock:F3} target={(target ?? preview)?.Ptr:X} variant={variant}");
    }
    public override void OnLoad() => active = this;
    public override void Main() => active = this;
    public override void OnEnterMenu() => Reset();
    public override void OnEnterGame() => Reset();
    public override void OnUnload() { Reset(); if (active == this) active = null; }

    private void Cue(RPawnVillain? next, RPlayerController? pc)
    {
        if (next?.Ptr == preview?.Ptr) return;
        if (ownsCue && preview is { IsValid: true }) preview.StopGlideKickFX();
        preview = next;
        ownsCue = next != null && !next.bGlideKickPSActive && pc != null;
        if (ownsCue) next!.StartGlideKickFX(null!, pc!);
        if (next != null) Mark("preview");
    }
    private void Reset()
    {
        if (owner != null) { if (!landed) BatmanGestureAnimation.FadeKick(); Mark("recovery"); }
        Cue(null, null);
        owner = null; target = null; move = null; controller = null; stage = Stage.Idle;
        deliveredDamage = pending = fired = hit = feedback = swept = missed = sampled = prepared = false;
        feedbackPool = null; impactFx = null; impactAudio = null; audioActor = null;
        loggedIdle = loggedWindup = false; braking = landed = false; brakeSpeed = 0;
        clock = airborneApproachTime = prepTime = lostSight = lastPhase = 0; lastFrame = ulong.MaxValue;
        read?.Invoke(0);
    }
    private static bool Ordinary(RPlayerController pc, RPawnPlayer pawn) =>
        pawn is RPawnPlayerBm && !pc.bAimGadgetPressed &&
        (pc.CapeGlideGadgetSpecialMove == null || OrdinaryConfig(pawn, pc.CapeGlideGadgetSpecialMove.Ptr)) && !pc.bCapeGlideTargetRobinControlled && pawn.DrivenVehicle == null &&
        !pawn.IsGrappling && !pawn.IsLineLaunching && !pc.bCinematicMode;

    public override void OnTick()
    {
        active = this;
        if (read == null)
        {
            nint module = GetModuleHandleW("dinput8Hooked.dll");
            if (module == 0 || !NativeLibrary.TryGetExport(module, "akvr_glide_kick_input", out var fn)) return;
            read = Marshal.GetDelegateForFunctionPointer<Input>(fn);
        }
        RPlayerController pc;
        try { pc = Game.GetPlayerController(0); }
        catch (InvalidOperationException) { Reset(); return; }
        if (pc is not { IsValid: true } || pc.IsPaused() || pc.Pawn is not RPawnPlayer { IsValid: true, Health: > 0 } pawn ||
            pawn.DrivenVehicle != null || pc.bCinematicMode || (owner == null && !Ordinary(pc, pawn))) { if (owner != null || preview != null) Reset(); else read(0); return; }
        if (owner != null)
        {
            if (owner.Ptr != pawn.Ptr) { Mark("pawn changed"); Reset(); return; }
            if (target is not { IsValid: true }) { Mark("target invalid"); Cancel(pc, pawn); return; }
            read(0);
            Update(pc, pawn, target);
            return;
        }
        bool perched = pc.CurrentHidePoint is RHidePoint_GargoyleBase or RHidePointLedgePerch || pc.IsRailingMode();
        bool airborne = pawn.bGliding || pc.IsInState(GlidingState);
        var enemy = pc.CapeGlideTarget as RPawnVillain;
        bool standingDrop = pawn.Physics == Actor.EPhysics.PHYS_Walking && enemy is { IsValid: true } &&
            pawn.Location.Z - enemy.Location.Z > pawn.GetCollisionHeight();
        bool ledge = standingDrop;
        if (!ledge && !perched && !airborne && pawn.Physics == Actor.EPhysics.PHYS_Walking &&
            HeadsetGaze.TryReadView(out _, out float yaw, out _))
        {
            float angle = yaw * MathF.PI / 180;
            var top = pawn.Location + Vector3.UnitZ * 25;
            var edge = top + new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0) * 80;
            ledge = pawn.FastTrace(edge, top) && pawn.FastTrace(edge - Vector3.UnitZ * 230, edge);
        }
        bool context = (perched || airborne || ledge) && !pc.bCapeGlideDisabled && !pc.AttackGlide &&
            pawn.CurrentSpecialMove == null;
        if (context && pc.CapeGlideTarget is null or RPawnVillain &&
            HeadsetGaze.TryReadView(out var origin, out _, out var direction) &&
            (enemy is not { IsValid: true } || !InGaze(origin, direction, enemy)) && Environment.TickCount64 >= nextSearch)
        {
            nextSearch = Environment.TickCount64 + 80;
            var actor = pawn.Trace(out _, out _, origin + direction * 4000, origin,
                Component.ECollisionFilter.COF_Projectile, Vector3.Zero, out _, 0);
            if (actor is RPawnVillain { IsValid: true, Health: > 0 } candidate && candidate.CanBeGlideKicked())
            {
                pc.CheckForGlideAttackTarget(pawn.Location, candidate, RPlayerController.EGlideAttackTargettingType.GATT_GlideAttackOnly);
                enemy = pc.CapeGlideTarget as RPawnVillain;
                standingDrop = enemy is { IsValid: true } && pawn.Location.Z - enemy.Location.Z > pawn.GetCollisionHeight();
            }
        }
        bool previous = preview != null && preview.Ptr == enemy?.Ptr;
        if (!context || (!airborne && !perched && !standingDrop) || enemy is not { IsValid: true, Health: > 0 } || !enemy.CanBeGlideKicked() ||
            !HeadsetGaze.TryReadView(out var eye, out _, out var look) ||
            !InGaze(eye, look, enemy) || !pawn.FastTrace(enemy.GetGlideKickEffectLocation(), eye)) enemy = null;
        Cue(enemy, pc);
        uint buttons = read(context ? 1 : 0);
        if (Tune.KickTimeline > 0 && observedPress != buttons >> 2)
        {
            observedPress = buttons >> 2;
            Debug.Log($"AKVR glide kick Y airborne={airborne} perched={perched} eligible={context} candidate={enemy?.Ptr:X} move={pawn.CurrentSpecialMove?.GetType().Name}");
        }
        if (acceptedPress == (buttons >> 2) || enemy == null || !((buttons & 2) != 0 || (previous && (buttons & 1) != 0))) return;
        acceptedPress = buttons >> 2; owner = pawn; target = enemy; controller = pc;
        requestedAirStrike = false; sawAirborne = airborne;
        perchLaunch = perched || ledge;
        stage = Stage.Approach; started = Environment.TickCount64;
        Vector3 delta = enemy.Location - pawn.Location;
        float planar = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
        approach = planar > .01f ? new Vector3(delta.X / planar, delta.Y / planar, 0) : Vector3.UnitX;
        float fromDown = MathF.Atan2(planar, -delta.Z) * 180f / MathF.PI;
        variant = !airborne && fromDown <= 30 ? 2 : fromDown <= 60 ? 1 : 0;
        Mark(perched ? "commit perch/rail" : airborne ? "commit mid-glide" : "commit ledge");
        // Resolve the active UnrealScript state. The generated base TriggerQuickStrike is an empty stub.
        using var command = new FString("TriggerQuickStrike");
        using var reply = pc.ConsoleCommand(command);
    }
    private static bool InGaze(Vector3 eye, Vector3 forward, RPawnVillain enemy)
    {
        var ray = enemy.GetGlideKickEffectLocation() - eye;
        float length = ray.Length();
        return length > 1 && Vector3.Dot(ray, forward) >= length * .9659258f;
    }
    private void Prepare(RPawnPlayer pawn)
    {
        if (prepared) return;
        prepared = true;
        BatmanGestureAnimation.SetKickPose(pawn, Clips[variant, 0], 0);
        Mark("prepare");
    }
    private bool Match(RSpecialMoveInstance_GlideKick m) =>
        owner is { IsValid: true } pawn && target != null &&
        (m.PlayerPawn?.Ptr == pawn.Ptr || pawn.CurrentSpecialMove?.Ptr == m.Ptr) &&
        m.CurrentMoveLocator.ActorInstance?.Ptr == target.Ptr && m.WindowVillainTarget == null &&
        (OrdinaryConfig(pawn, m.Config?.Ptr ?? 0) ||
         (m.CurrentMoveLocator.SecondaryTarget == null && controller?.CapeGlideGadgetSpecialMove == null));
    private void Cancel(RPlayerController pc, RPawnPlayer pawn)
    {
        if (move is { IsValid: true } current && pawn.CurrentSpecialMove?.Ptr == current.Ptr && !fired)
        {
            cancelledMove = current.Ptr;
            current.bKickFailed = true;
        }
        if (owner?.Ptr == pawn.Ptr && pc.AttackGlide && !fired) pc.CancelCapeGlide();
        Mark("cancel"); Reset();
    }
    // Mean target-minus-sole error at the contact marker in the two steep headset traces.
    private Vector3 SteepAnchorBias => variant == 1
        ? -138f * approach + 18.5f * Vector3.Cross(Vector3.UnitZ, approach) + 159f * Vector3.UnitZ
        : Vector3.Zero;
    private Vector3 steepAnchorApplied;
    private Vector3 Placement(RPawnVillain enemy)
    {
        var t = Tune;
        float back = variant == 0 ? t.KickStandardShort : variant == 1 ? t.KickSteepShort : t.KickDropShort;
        float up = variant == 0 ? t.KickStandardAbove : variant == 1 ? t.KickSteepAbove : t.KickDropAbove;
        float right = variant == 0 ? t.KickStandardRight : variant == 1 ? t.KickSteepRight : t.KickDropRight;
        return enemy.GetGlideKickEffectLocation() + Vector3.Cross(Vector3.UnitZ, approach) * Math.Clamp(right, -300, 300)
            - approach * Math.Clamp(back, 0, 300) + Vector3.UnitZ * Math.Clamp(up, 0, 300);
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.GetGlideKickPosition))]
    private static Vector3 KickPosition(RPlayerController pc, RBMPawnAI DesiredKickTarget)
    {
        // Knight computes the animation's ideal START from its native locator.
        var nativeStart = pc.GetGlideKickPosition(DesiredKickTarget);
        var k = active;
        if (k?.controller?.Ptr != pc.Ptr || k.stage != Stage.Approach ||
            k.target is not { IsValid: true } enemy || enemy.Ptr != DesiredKickTarget?.Ptr) return nativeStart;
        var tune = Tune;
        return nativeStart - k.approach * Math.Clamp(tune.KickApproachShort, 0, 300)
            + Vector3.Cross(Vector3.UnitZ, k.approach) * Math.Clamp(tune.KickApproachRight, -300, 300)
            + Vector3.UnitZ * Math.Clamp(tune.KickApproachAbove, 0, 300);
    }
    private void Impact(RPawnPlayer pawn)
    {
        if (stage != Stage.Approach) return;
        stage = Stage.Impact; impactStart = Environment.TickCount64;
        steepAnchorApplied = Vector3.Zero; impactOrigin = pawn.Location; nativeTargetCorrection = Vector3.Zero; lastSteeringFrame = ulong.MaxValue;
        BatmanGestureAnimation.SetKickPose(pawn, Clips[variant, 2], 0);
        Mark("impact start");
    }
    private static float Scale(float seconds) => seconds < .05f ? 1 - .85f * Math.Clamp(seconds / .05f, 0, 1) :
        seconds <= .15f ? .15f : .15f + .85f * Math.Clamp((seconds - .15f) / .20f, 0, 1);
    private void Update(RPlayerController pc, RPawnPlayer pawn, RPawnVillain enemy)
    {
        long now = Environment.TickCount64;
        float dt = Math.Clamp(pawn.WorldInfo.DeltaSeconds, 0, .1f);
        var current = pawn.CurrentSpecialMove;
        bool paired = current is RSpecialMoveInstance_GlideKick kick && Match(kick);
        if (paired && move?.Ptr != current!.Ptr) { move = (RSpecialMoveInstance_GlideKick)current; Mark("native pair"); }
        if (stage is Stage.Approach or Stage.Impact)
        {
            bool interrupted = pawn.IsGrappling || pawn.IsLineLaunching ||
                current is RSpecialMoveInstance_FireGrapple or RSpecialMoveInstance_VantageGrapple;
            bool grounded = pawn.Physics == Actor.EPhysics.PHYS_Walking && !pawn.bGliding;
            if (interrupted || (!fired && stage == Stage.Approach && !paired && ((sawAirborne && grounded) ||
                (now - started > 1500 && !pawn.bGliding && !pc.AttackGlide))))
            {
                Mark(interrupted ? "interrupted by traversal" : "approach ended before pairing");
                Reset();
                return;
            }
            if (stage == Stage.Impact && !paired)
            {
                missed = !hit;
                Mark(hit ? "native pair released after hit" : pending ? "native pair released before contact" : "native pair released without pending hit");
                pending = false;
                BatmanGestureAnimation.ReleaseKick();
                stage = Stage.Follow;
            }
            sawAirborne |= pawn.bGliding || pawn.Physics == Actor.EPhysics.PHYS_Falling;
        }
        if (!fired && stage != Stage.Follow)
        {
            bool foreignRequest = pc.CapeGlideGadgetSpecialMove is { } request && !OrdinaryConfig(pawn, request.Ptr);
            if (enemy.Health <= 0 || foreignRequest || (current is RSpecialMoveInstance_GlideKick && !paired))
            {
                if (Tune.KickTimeline > 0)
                    Mark($"native handoff rejected health={enemy.Health} gadget={foreignRequest} locator={(current as RSpecialMoveInstance_GlideKick)?.CurrentMoveLocator.ActorInstance?.Ptr:X}");
                Cancel(pc, pawn); return;
            }
            // Native aim is recomputed during a perch hop and while the player turns their head.
            if (stage == Stage.Approach && current == null && pc.CapeGlideTarget is null or RPawnVillain)
                pc.CapeGlideTarget = enemy;
            var delta = enemy.GetGlideKickEffectLocation() - pawn.Location;
            if (stage == Stage.Approach && delta.LengthSquared() > 1)
            {
                var step = Vector3.Normalize(delta) * Math.Min(delta.Length(), Math.Clamp(Tune.KickHomingSpeed, 100, 4000) * dt);
                float radius = Math.Max(1, pawn.GetCollisionRadius() * .65f);
                var extent = new Vector3(radius, radius, radius);
                if (!pawn.FastTrace(pawn.Location + step, pawn.Location, extent) &&
                    !(perchLaunch && now - started < 500 && !pawn.FastTrace(pawn.Location, pawn.Location, extent) &&
                      pawn.FastTrace(pawn.Location + step, pawn.Location)))
                {
                    Mark("route blocked"); Cancel(pc, pawn); return;
                }
                var horizontal = new Vector3(delta.X, delta.Y, 0);
                if (horizontal.LengthSquared() > 1) approach = Vector3.Normalize(horizontal);
            }
            lostSight = pawn.FastTrace(enemy.GetGlideKickEffectLocation(), pawn.Location) ? 0 : lostSight + dt;
            if (stage == Stage.Approach && pawn.bGliding && !pc.AttackGlide && current == null && !requestedAirStrike &&
                (perchLaunch || now - started >= 100))
            {
                // The perch command may only start the hop. Dispatch once in CapeGlide state.
                requestedAirStrike = true;
                using var command = new FString("TriggerQuickStrike");
                using var reply = pc.ConsoleCommand(command);
            }
            if (lostSight > .5f) { Mark("lost sight"); Cancel(pc, pawn); return; }
        }
        if (stage == Stage.Approach)
        {
            float distance = Vector3.Distance(pawn.Location, enemy.GetGlideKickEffectLocation());
            if (paired && (pending || distance <= Math.Clamp(Tune.KickImpactRange, 50, 500))) Impact(pawn);
            else
            {
                if (pc.AttackGlide && current == null) pc.CapeGlideSpeed = Math.Clamp(Tune.KickHomingSpeed, 100, 4000) * (variant == 2 ? 2 : 1);
                if (!prepared)
                {
                    bool inFlight = pawn.bGliding || pawn.Physics is Actor.EPhysics.PHYS_Falling or Actor.EPhysics.PHYS_Flying;
                    airborneApproachTime = inFlight ? airborneApproachTime + dt : 0;
                    float impactRange = Math.Clamp(Tune.KickImpactRange, 50, 500);
                    if (airborneApproachTime >= .30f && distance <= Math.Max(impactRange, Tune.KickPrepareRange))
                        Prepare(pawn);
                }
                else
                {
                    prepTime += dt;
                    const float idleDuration = 29f / 30f;
                    float duration = variant == 2 ? idleDuration : .8f;
                    BatmanGestureAnimation.SetKickPose(pawn, Clips[variant, prepTime < duration ? 0 : 1], prepTime < duration ? prepTime : (prepTime - duration) % idleDuration);
                }
            }
        }
        if (stage == Stage.Impact)
        {
            var bearing = enemy.Location - impactOrigin;
            var planar = new Vector3(bearing.X, bearing.Y, 0);
            if (!fired && planar.LengthSquared() > 1) approach = Vector3.Normalize(planar);
            clock += dt * Scale((now - impactStart) * .001f);
            BatmanGestureAnimation.SetKickPose(pawn, Clips[variant, 2], Math.Clamp(clock / .50f, 0, 1) * (variant == 0 ? 1 : .8f));
            if (pending && !missed && clock >= ContactTime &&
                move is { IsValid: true } m && current?.Ptr == m.Ptr && Match(m)) Dispatch(m);
            if (hit && !feedback && clock >= .30f) PlayFeedback();
            if (clock >= .50f)
            {
                missed = !fired; if (missed && move is { IsValid: true } m2) { cancelledMove = m2.Ptr; m2.bKickFailed = true; }
                BatmanGestureAnimation.ReleaseKick();
                stage = Stage.Follow; Mark("follow-through");
            }
        }
        if (hit && pawn.Physics != Actor.EPhysics.PHYS_Walking)
        {
            var velocity = pawn.Velocity;
            float speed = MathF.Sqrt(velocity.X * velocity.X + velocity.Y * velocity.Y);
            if (!braking) { brakeSpeed = speed; braking = true; Mark("braking"); }
            brakeSpeed = 150 + (brakeSpeed - 150) * MathF.Exp(-5 * dt);
            if (speed > brakeSpeed && speed > 1)
            {
                float factor = brakeSpeed / speed;
                pawn.Velocity = new Vector3(velocity.X * factor, velocity.Y * factor, velocity.Z);
            }
        }
        if (stage == Stage.Follow)
        {
            if (!landed && pawn.Physics == Actor.EPhysics.PHYS_Walking) {
                landed = true;
                Mark("touchdown");
            }
            if (hit && !feedback) PlayFeedback();
            if (current != null && current.Ptr == move?.Ptr && now - started < 8000) return;
            if (landed) { Reset(); return; }
            if (pawn.bGliding) { Reset(); return; }
        }
        if (now - started > 8000) { Mark("timeout"); Cancel(pc, pawn); }
    }
    [Redirect(typeof(RSpecialMoveInstance_GlideKick), nameof(RSpecialMoveInstance_GlideKick.UpdateSpecialMove))]
    private static bool AdvanceMove(RSpecialMoveInstance_GlideKick self, float DeltaTime)
    {
        if (active is not { } k || !k.Match(self)) return self.UpdateSpecialMove(DeltaTime);
        if (k.stage == Stage.Impact) DeltaTime *= Scale((Environment.TickCount64 - k.impactStart) * .001f);
        k.steering = true;
        try { return self.UpdateSpecialMove(DeltaTime); } finally { k.steering = false; }
    }
    // The packaged UpdateSpecialMove calls this node with its computed world target each tick.
    private bool steering;
    [Redirect(typeof(RAnimNode_Pose), nameof(RAnimNode_Pose.SetRelativeTargetPosition))]
    private static void SteerToTarget(RAnimNode_Pose self, Vector3 NewPosition)
    {
        // The native target is the enemy cylinder's FLOOR anchor. Feed back measured
        // pawn error into the existing relative move and keep native root travel singular.
        if (active is { steering: true, owner: { IsValid: true } pawn, target: { IsValid: true } enemy } k &&
            k.stage is Stage.Impact or Stage.Follow)
        {
            if (k.lastSteeringFrame != pawn.TickedFrame)
            {
                k.lastSteeringFrame = pawn.TickedFrame;
                float dt = Math.Clamp(pawn.WorldInfo.DeltaSeconds, 0, .1f);
                if (k.variant == 1)
                {
                    // Shift the native trajectory before the contact window opens. Sweep each
                    // increment and keep the residual boot feedback independent of this baseline.
                    float phase = Math.Clamp(k.clock / (ContactTime - .075f), 0, 1);
                    var goal = k.SteepAnchorBias * (phase * phase * (3 - 2 * phase));
                    if (k.stage == Stage.Follow) goal = Vector3.Zero;
                    var step = (goal - k.steepAnchorApplied) * (1 - MathF.Exp(-24 * dt));
                    if (pawn.FastTrace(pawn.Location + step, pawn.Location, new Vector3(pawn.GetCollisionRadius() * .6f)))
                        k.steepAnchorApplied += step;
                }
                if (k.clock <= ContactTime && !k.fired)
                {
                    float progress = Math.Clamp(k.clock / ContactTime, 0, 1);
                    var desired = Vector3.Lerp(k.impactOrigin, k.Placement(enemy), progress) + k.steepAnchorApplied;
                    var correction = desired - pawn.Location;
                    if (k.sampled && k.lastPhase < ContactTime && k.clock - k.lastPhase < .06f)
                    {
                        // Close the measured sole-to-target gap as the authored extension peaks.
                        // Keep the native swept movement as the sole owner of player travel.
                        var bootGap = enemy.GetGlideKickEffectLocation() - (k.heel + k.toe) * .5f;
                        correction = Vector3.Lerp(correction, bootGap, progress * progress);
                    }
                    float length = correction.Length();
                    if (length > .01f)
                    {
                        var step = correction * (Math.Min(length, 650 * dt) / length);
                        if (pawn.FastTrace(pawn.Location + step, pawn.Location, new Vector3(pawn.GetCollisionRadius() * .6f)))
                            k.nativeTargetCorrection += step;
                    }
                    float offset = k.nativeTargetCorrection.Length();
                    if (offset > 150) k.nativeTargetCorrection *= 150 / offset;
                }
                else k.nativeTargetCorrection *= MathF.Exp(-dt * 9);
            }
            NewPosition += k.steepAnchorApplied + k.nativeTargetCorrection;
        }
        self.SetRelativeTargetPosition(NewPosition);
    }
    private static float ContactTime => .5f * Math.Clamp(Tune.KickContactPhase, .25f, .75f);
    [Redirect(typeof(GameViewportClient), nameof(GameViewportClient.PostRender))]
    private static void AfterRender(GameViewportClient self, Canvas Canvas)
    {
        self.PostRender(Canvas);
        active?.SampleBoot();
    }
    private void SampleBoot()
    {
        bool idleSample = loggedWindup && !loggedIdle && prepTime >= 1.1f;
        bool windup = stage == Stage.Approach && prepared && ((!loggedWindup && prepTime >= .35f) || idleSample) && Tune.KickTimeline > 0;
        if ((!windup && stage != Stage.Impact) || missed || feedback || owner is not { IsValid: true } pawn ||
            target is not { IsValid: true } enemy ||
            (!windup && (move is not { IsValid: true } paired || pawn.CurrentSpecialMove?.Ptr != paired.Ptr)) || controller?.IsPaused() != false ||
            pawn.Mesh is not { IsValid: true } mesh || lastFrame == pawn.TickedFrame) return;
        lastFrame = pawn.TickedFrame;
        float sample = 0;
        if (!windup && !BatmanGestureAnimation.TryAppliedKick(pawn, Clips[variant,2], out sample)) {
            sampled = false;
            return;
        }
        float renderedClock = .5f * sample / (variant == 0 ? 1f : .8f);
        int footIndex = mesh.MatchRefBone(Foot), toeIndex = mesh.MatchRefBone(Toe);
        var pose = mesh.SpaceBases;
        if (pose.Stride != 32 || pose.Count > pose.Capacity || footIndex < 0 || toeIndex < 0 ||
            footIndex >= pose.Count || toeIndex >= pose.Count || enemy.CollisionComponent is not { IsValid: true } collider)
        { sampled = false; return; }
        var foot = pose[footIndex];
        var toePosition = pose[toeIndex].Translation;
        var component = mesh.LocalToWorldBoneAtom;
        var c = component.Rotation;
        var f = foot.Rotation;
        var worldRotation = new Quaternion(c.X, c.Y, c.Z, c.W);
        var footRotation = new Quaternion(f.X, f.Y, f.Z, f.W);
        if (worldRotation.LengthSquared() is not (> .9f and < 1.1f) ||
            footRotation.LengthSquared() is not (> .9f and < 1.1f) ||
            !float.IsFinite(component.Scale) || component.Scale <= 0)
        { sampled = false; return; }
        worldRotation = Quaternion.Normalize(worldRotation);
        var h = component.Translation + Vector3.Transform(foot.Translation * component.Scale, worldRotation);
        var t = component.Translation + Vector3.Transform(toePosition * component.Scale, worldRotation);
        if (!float.IsFinite(h.LengthSquared()) || !float.IsFinite(t.LengthSquared())) { sampled = false; return; }
        if (windup)
        {
            if (HeadsetGaze.TryReadView(out var eye, out _, out var gaze))
            {
                var footFromEye = t - eye;
                Mark($"{(idleSample ? "idle" : "windup")} boot depth={Vector3.Dot(footFromEye,gaze):F0} belowEye={-footFromEye.Z:F0} approachForward={Vector3.Dot(footFromEye,approach):F0}");
                if (idleSample) loggedIdle = true; else loggedWindup = true;
            }
            return;
        }
        effect = h + Vector3.Transform(new Vector3(0, 10, 17.5f), worldRotation * Quaternion.Normalize(footRotation));
        if (!fired && sampled && !swept && renderedClock > lastPhase && renderedClock >= ContactTime - .075f && lastPhase <= ContactTime + .075f)
        {
            for (int i = 0; i < 3; i++)
            {
                var old = Vector3.Lerp(heel, toe, i * .5f);
                var current = Vector3.Lerp(h, t, i * .5f);
                float begin = Math.Clamp((ContactTime - .075f - lastPhase) / (renderedClock - lastPhase), 0, 1);
                float end = Math.Clamp((ContactTime + .075f - lastPhase) / (renderedClock - lastPhase), 0, 1);
                var from = Vector3.Lerp(old, current, begin);
                var to = Vector3.Lerp(old, current, end);
                var enemyTravel = enemy.Location - previousEnemy;
                if (enemyTravel.LengthSquared() > 100*100 || Vector3.DistanceSquared(old,current) > 150*150) break;
                var extent = new Vector3(5, 5, 4);
                if (pawn.FastTrace(to, from, extent) && pawn.TraceComponent(out _, out _, collider, to + enemyTravel*(1-end), from + enemyTravel*(1-begin), extent, out _, false))
                {
                    swept = true; Mark("boot sweep contact"); break;
                }
            }
            if (!swept && lastPhase < ContactTime && renderedClock >= ContactTime && Tune.KickTimeline > 0)
            {
                var sole = (h+t)*.5f;
                var gap = enemy.GetGlideKickEffectLocation() - sole;
                var cross = Vector3.Cross(Vector3.UnitZ, approach);
                Mark($"boot sweep miss forwardGap={Vector3.Dot(gap,approach):F0} sideGap={Vector3.Dot(gap,cross):F0} verticalGap={gap.Z:F0} appliedAnchor={steepAnchorApplied.Length():F0}");
                if (HeadsetGaze.TryReadView(out var eye, out _, out var gaze))
                    Mark($"boot relative to headset depth={Vector3.Dot(sole-eye,gaze):F0} belowEye={eye.Z-sole.Z:F0}");
            }
        }
        sampled = true; heel = h; toe = t; lastPhase = renderedClock; previousEnemy = enemy.Location;
    }
    [Redirect(typeof(RSpecialMoveInstance_GlideKick), nameof(RSpecialMoveInstance_GlideKick.TriggerGlideKick))]
    private static void Trigger(RSpecialMoveInstance_GlideKick self)
    {
        if (self.Ptr == cancelledMove) return;
        if (active is not { } k || !k.Match(self)) { self.TriggerGlideKick(); return; }
        if (k.dispatching) { self.TriggerGlideKick(); return; }
        if (k.fired || k.missed || self.bKickFailed || k.stage == Stage.Follow) return;
        // Change pose controls only on the world tick, outside the native animation notify.
        if (!k.pending) k.Mark("native impact request");
        k.move = self; k.pending = true;
        // Resolve on the world tick while this actor pair is still active.
    }
    private bool dispatching, deliveredDamage;
    // The ordinary native trigger ignores both return values. Capture only its specific
    // effect and callback-free fly-kick event; other callers keep their native result.
    [Redirect(typeof(RObjectPool), nameof(RObjectPool.SpawnEmitter))]
    private static Emitter SpawnFx(RObjectPool self, ParticleSystem Template, Vector3 SpawnLocation, Rotator SpawnRotation, int TranslucencySortPriority, float DrawScale)
    {
        if (active is { dispatching: true, swept: true } k && Template?.Name == NativeFx)
        {
            k.feedbackPool = self; k.impactFx = Template; k.fxRotation = SpawnRotation;
            k.fxPriority = TranslucencySortPriority; k.fxScale = DrawScale;
            return null!;
        }
        return self.SpawnEmitter(Template!, SpawnLocation, SpawnRotation, TranslucencySortPriority, DrawScale);
    }
    [Redirect(typeof(Actor), nameof(Actor.StartAudioEvent))]
    private static AkWwise.FAkSoundHandle ImpactSound(Actor self, AkEvent AudioEvent, nint SoundCallbackDelegate, int SoundCallbackFlags)
    {
        if (active is { dispatching: true, swept: true } k && self.Ptr == k.owner?.Ptr && AudioEvent?.Name == NativeAudio &&
            SoundCallbackDelegate == 0 && SoundCallbackFlags == 0)
        {
            k.audioActor = self; k.impactAudio = AudioEvent;
            return default;
        }
        return self.StartAudioEvent(AudioEvent!, SoundCallbackDelegate, SoundCallbackFlags);
    }
    private void PlayFeedback()
    {
        feedback = true;
        Actor? anchor = null;
        if (feedbackPool is { IsValid: true } && impactFx is { IsValid: true })
            anchor = feedbackPool.SpawnEmitter(impactFx, effect, fxRotation, fxPriority, fxScale);
        if (impactAudio is { IsValid: true } && (anchor ?? audioActor) is { IsValid: true } soundOwner)
            soundOwner.StartAudioEvent(impactAudio);
        MotionCombat.GlideKickFeedback();
        Mark("feedback");
    }
    [Redirect(typeof(RBMPawnAI), nameof(RBMPawnAI.GetGlideKickEffectLocation))]
    private static Vector3 EffectLocation(RBMPawnAI self) =>
        active is { dispatching: true, hit: true, swept: true } k && k.target?.Ptr == self.Ptr ? k.effect : self.GetGlideKickEffectLocation();

    [Redirect(typeof(RPawnVillain), nameof(RPawnVillain.DamagedBy))]
    private static RPawnCombat.DamageResult Damage(RPawnVillain self, RPawnCombat.FDamageInfo DmgInfo)
    {
        if (active is not { dispatching: true } k || DmgInfo.Attacker?.Ptr != k.owner?.Ptr)
            return self.DamagedBy(DmgInfo);
        if (self.Ptr != k.target?.Ptr || k.deliveredDamage) return RPawnCombat.DamageResult.DMG_None;
        k.deliveredDamage = true;
        float previousHealth = self.Health;
        var result = self.DamagedBy(DmgInfo);
        if (Tune.KickTimeline > 0) k.Mark($"native damage result={result} health={previousHealth}->{self.Health}");
        k.hit = result is RPawnCombat.DamageResult.DMG_Hit or RPawnCombat.DamageResult.DMG_KO;
        if (k.hit)
        {
            if (Tune.KickTimeline > 0)
            {
                float yaw = self.Rotation.Yaw * MathF.PI / 180;
                var incoming = -k.approach;
                k.Mark($"accepted hit enemyLocalForward={Vector3.Dot(incoming, new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0)):F2} enemyLocalRight={Vector3.Dot(incoming, new Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0)):F2}");
            }
            k.Cue(null, null);
        }
        return result;
    }
    private void Dispatch(RSpecialMoveInstance_GlideKick m)
    {
        // Knight has already accepted this target and emitted its impact notify. The acquisition
        // query may now reject a villain occupied by that same paired move.
        if (fired || !pending || m.bKickFailed || !Match(m) || target is not { IsValid: true, Health: > 0 } enemy ||
            !owner!.FastTrace(enemy.GetGlideKickEffectLocation(), owner.Location)) return;
        // The native notify is Knight's hit request. A retargeted visual sole can
        // miss after the paired actors have already crossed at close range.
        float range = Math.Clamp(Tune.KickImpactRange, 50, 500);
        if (!swept && Vector3.DistanceSquared(owner.Location, enemy.Location) > range * range) return;
        Mark(swept ? "dispatch boot contact" : "dispatch native paired impact");
        fired = true; pending = false;
        dispatching = true;
        try { m.TriggerGlideKick(); } finally { dispatching = false; }
    }
    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.DidGlideKick))]
    private static void DidHit(RPawnPlayer self, RPawnCombat DamageReceiver)
    {
        self.DidGlideKick(DamageReceiver);
        if (active is { } k && k.dispatching && !k.deliveredDamage && !k.hit && k.owner?.Ptr == self.Ptr && k.target?.Ptr == DamageReceiver?.Ptr)
        {
            k.hit = true; k.Mark("accepted hit via DidGlideKick"); k.Cue(null, null);
        }
    }
}
