using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace AKVRRoomscale;

// Phase 1: Physical hand collision, surface sliding, self-body contact, and hand-to-hand collision.
// Constrained wrist targets are computed before arm IK solves the limb, while keeping all existing
// systems (gadgets, Batmobile, cape grab/stun, combat, traversal, cinematics) untouched.
//
// The visible hand is a rigid compound proxy (wrist, palm centre, knuckles, fingertips) rather than a
// single wrist point, so palms and fingers stop on surfaces instead of the wrist alone. Capsule contacts
// (other hand, NPCs, own body) resolve first and the world resolves last, so a body push can never shove
// the hand into a wall. Corrections along a contact normal are never smoothed (one-sided), so fast
// impacts do not visibly sink in before easing out.
internal sealed unsafe class HandContactSolver
{
    internal const int SelfOwnerId = -1;
    internal const int LeftHandOwnerId = -2;
    internal const int RightHandOwnerId = -3;

    // ---- Tunable hand proxy (UE3 cm, along the wrist's palm-forward / palm-facing axes) ----
    private const float WristProxyRadius = 4.0f;    // Gauntlet cuff, not the bare wrist.
    private const float PalmCenterForwardCm = 4.5f;
    private const float PalmProxyRadius = 3.0f;
    private const float KnuckleForwardCm = 9.0f;
    private const float KnuckleProxyRadius = 2.6f;
    private const float TipForwardOpenCm = 16.5f;
    private const float TipForwardFistCm = 10.0f;
    private const float TipCurlTowardPalmCm = 3.5f;
    private const float TipProxyRadius = 1.6f;
    private const float TipProbeMaxGrip = 0.75f;   // A closed fist leads with the knuckles; no fingertip probe.
    private const int ProxyCount = 4;              // Fallback: 0 = wrist, 1 = palm centre, 2 = knuckles, 3 = fingertips
    // Finger-following proxy (built from the finger rig's solved chains, like Skyrim VR's Precision Physic Bodies):
    // 0 wrist, 1 palm centre, 2 index knuckle, 3 little knuckle, 4 thumb tip, 5 index tip, 6 middle tip, 7 little tip.
    private const int MaxProxy = 8;
    private const float KnuckleSideRadius = 1.7f;
    private const float FingerTipSkinCm = 0.25f;     // Added to the finger segment radius (armoured glove).
    private const float PalmHalfThicknessCm = 2.2f;  // Palm side of the glove, measured from the palm centre.
    private const float BackHalfThicknessCm = 2.6f;  // Armoured back of the hand.

    // ---- Tunable obstacle sizes ----
    private const float PalmCapsuleRadius = 2.6f;  // Other-hand palm as seen by this hand (flat, not round).
    private const float PalmCapsuleLengthCm = 7.5f;
    private const float ForearmLowerRadius = 4.6f; // Finned gauntlet forearm.
    private const float ForearmPushMaxCm = 12f;     // Max wrist move to clear a forearm-vs-forearm cross.
    private const float ForearmUpperRadius = 4.5f;
    private const float TorsoRadius = 11.5f;
    private const float HeadRadius = 10.5f;

    // ---- Mesh-fitted self body (BatmanBodyCollisionData: capsules fitted offline to Batman's skin mesh) ----
    private const bool LowerBodyContact = false;       // Belt/hips/thighs: Batman is wider there than the player.
    private const bool HeadContact = false;            // Cowl/neck: never visible in first person (camera is inside).
    private const float FrameCheckToleranceCm = 2.0f;  // The live skeleton must match the fitted bind pose this well.
    // Batman is bigger than the player: when the real hand ends up this deep inside his body, stop holding the
    // hand off it (that was the "pushed away" feeling) until the real hand is back out.
    private const float SelfReleaseDepthCm = 10f;
    private const float SelfReleaseExitCm = 1f;
    private const long FrameCheckRetryMs = 2000;
    private const float SelfCullReachCm = 22f;         // Palm centre to the farthest proxy point, with margin.

    // ---- Tunable contact behaviour ----
    private const float TeleportThreshold = 85f;
    private const float SlideGain = 1.0f;
    private const float SlideCatchUpRate = 6f;     // 1/s: while sliding, close lag behind the real hand's surface projection.
    private const float StaticFrictionStepCm = 0.08f;
    private const float MaxCapsuleOffsetCm = 32f;  // Characters/body may not drag the arm further than this.
    private const float ReseedHoldCm = 60f;        // Held this far behind a surface for ReseedAfterMs ...
    private const long ReseedAfterMs = 1500;       // ... the hand gives up and re-seeds at a safe point.
    private const float HandYieldSpeedMargin = 5f; // cm/s: the faster hand yields in hand-vs-hand contact.
    private const float YieldSwitchSpeed = 15f;    // cm/s: while hands touch, the yielding hand only changes past this.
    // Contacts are detected this far before penetration but only resolved on penetration, so a hand resting exactly
    // on a surface keeps its contact every frame instead of losing it, springing back in and shaking.
    private const float ContactSkinCm = 0.4f;
    private const float FingerSegmentSkinCm = 0.1f;
    // Fingers bend (via FingerSurfaceSolver) before the whole hand is stopped: finger segments and fingertips may
    // sink this far into a surface or the other hand, which the finger solver then resolves by flexing/extending.
    private const float FingerComplianceCm = 1.2f;
    // The shown hand follows the solved hand through a critically damped spring (no overshoot, continuous speed).
    // Movement into a surface is never smoothed; only sliding and the return to the real hand are.
    private const float ContactSmoothTime = 0.025f; // s, while touching (tangential only).
    private const float ReleaseSmoothTime = 0.11f;  // s, easing back onto the real hand after a push.
    private const float MaxRestoreSpeed = 600f;     // cm/s cap on the shown hand's catch-up speed.
    private const float SlideCatchUpFullStepCm = 0.5f; // Real-hand step per frame at which lag catch-up is fully on.
    private const int MaxFingerSegments = 14;
    private const int FingerTipFirstPoint = 4;     // Proxy points 4..7 are fingertips (finger-following proxy).
    private const long TouchWindowMs = 95;
    private const int MaxPlanesPerHand = 12;
    private const int MaxContactNormals = 6;
    private const long StaticProbeMemoryMs = 45;

    // World contact uses zero-extent (line) traces: in UE3 an extent trace hits a prop's simplified collision hull,
    // which is often larger than the visible mesh and left hands hovering above tables. The extent box is kept only
    // for the conservative re-seed from the shoulder and for diagnostics.
    private static readonly Vector3 PalmTraceExtent = new(3.0f, 3.0f, 2.4f);
    private static readonly Vector3 ProbeTraceExtent = Vector3.Zero;
    // Palm alignment tilts the wrist so the palm lies flush on what it touches. It fades in with how flat the palm
    // already is (no on/off snap) and is skipped for hand-on-hand contact, where both hands would keep re-tilting.
    private const float MaxPalmAlignRad = 28f * (MathF.PI / 180f);
    private const float PalmAlignStartDot = 0.5f;   // cos 60 deg: no tilt yet.
    private const float PalmAlignFullDot = 0.85f;   // cos 32 deg: full tilt.
    private const float PalmAlignInTime = 0.10f;    // s
    private const float PalmAlignOutTime = 0.14f;   // s
    private const float PropPushMaxMass = 40f;

    // ---- Tunable touch haptics (akvr_combat_haptic: mask, amplitude, seconds, Hz) ----
    private const float TouchPulseMinAmp = 0.08f;
    private const float TouchPulseMaxAmp = 0.35f;
    private const float TouchPulseFullSpeed = 150f; // cm/s approach speed for the strongest tap.
    private const float TouchPulseSec = 0.025f;
    private const float TouchPulseHz = 160f;
    private const float SlideBuzzMinSpeed = 8f;     // cm/s tangential controller speed.
    private const float SlideBuzzAmpPer100 = 0.06f;
    private const float SlideBuzzMaxAmp = 0.12f;
    private const float SlideBuzzSec = 0.05f;
    private const float SlideBuzzHz = 90f;
    private const long SlideBuzzIntervalMs = 50;

    // Raised once per new contact: (side, contact point, surface normal). For layered VR features.
    internal event Action<int, Vector3, Vector3>? Touched;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);
    private delegate* unmanaged<uint, float, float, float, void> _haptic;
    private long _nextHapticResolve;

    // Optional contact diagnostics: create akn/hand_physics_debug.txt to log what each hand touches (5 Hz per hand).
    private static readonly string DebugFlagPath = Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        "akn", "hand_physics_debug.txt");
    private bool _debug;
    private int _handYielder = -1;
    private nint _dumpedAsset;
    private long _handContactUntil;

    private static readonly string DisableFlagPath = Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        "akn", "hand_physics_off.txt");

    internal sealed class HandState
    {
        public bool Active;
        public Vector3 DesiredPos;
        public Vector3 LastDesiredPos;
        public Vector3 ConstrainedPos;
        public Quaternion DesiredRot = Quaternion.Identity;
        public Quaternion ConstrainedRot = Quaternion.Identity;
        public Vector3 ElbowPos;
        public Vector3 ShoulderPos;
        public Vector3 Velocity;
        public Vector3 ContactNormal;
        public Vector3 Offset;
        public Vector3 PalmOffset;
        public long DeepSince;
        public long NextSlideBuzz;
        public bool HapticTouching;
        public long NextDebugLog;
        public readonly Vector3[] ShapeLocal = new Vector3[MaxProxy];
        public readonly float[] ShapeRadius = new float[MaxProxy];
        public int ShapeCount;
        public readonly Vector3[] ShapeSegA = new Vector3[MaxFingerSegments];
        public readonly Vector3[] ShapeSegB = new Vector3[MaxFingerSegments];
        public readonly float[] ShapeSegR = new float[MaxFingerSegments];
        public Quaternion AlignOffset = Quaternion.Identity;
        public float Settle = 1f;
        public float LastAskSpeed;
        public long TouchUntil;
        public long WorldTouchUntil;
        public long LastTick;
        public long LastFingerProbe;
        public int FingerContactEpoch;
        public readonly Vector3[] PreviousFingerTips = new Vector3[5];
        public readonly HandPhysicsGeometry.SurfacePlane[] StaticProbeHits = new HandPhysicsGeometry.SurfacePlane[MaxPlanesPerHand];
        public Vector3 OffsetVelocity;
        public Vector3 LastDesiredVel;   // Real-hand velocity last frame, to convert OffsetVelocity to world velocity.
        public bool SelfReleased;
        public bool HandOnlyContact;
        public string LastSelfBone = "-";
        public readonly List<HandPhysicsGeometry.SurfacePlane> Planes = new(MaxPlanesPerHand);
        public readonly List<HandPhysicsGeometry.Capsule> HandCapsules = new(18);

        public bool IsTouching(long now) => now < TouchUntil;
        public bool IsOnWorld(long now) => now < WorldTouchUntil;
    }

    private readonly HandState[] _hands = [new(), new()];
    private readonly List<HandPhysicsGeometry.Capsule> _selfCapsules = new(BatmanBodyCollisionData.Capsules.Length + 8);
    private int[]? _bodyBones;      // Live bone index per fitted body capsule.
    private readonly List<int> _selfSource = new(BatmanBodyCollisionData.Capsules.Length); // Data index per self capsule.
    private nint _bodyMeshPtr;
    private int _bodyFit;           // 1 = fitted body in use, -1 = skeleton mismatch (hand-made capsules), 0 = unchecked.
    private bool _bodyMirrorY;
    private bool _bodyFitLogged;
    private long _bodyRetryAt;
    private readonly List<HandPhysicsGeometry.Capsule> _characterCapsules = new(48);
    private Vector3 _lastPawnLocation;
    private bool _hasPawnLocation;
    private nint _lastPawnPtr;
    private long _nextFlagCheck;
    private bool _disabled;

    internal bool Enabled => !_disabled;
    internal HandState GetHandState(int side) => _hands[side];
    internal IReadOnlyList<HandPhysicsGeometry.Capsule> SelfCapsules => _selfCapsules;
    internal IReadOnlyList<HandPhysicsGeometry.Capsule> CharacterCapsules => _characterCapsules;

    internal void SetCharacterCapsules(IReadOnlyList<HandPhysicsGeometry.Capsule> capsules)
    {
        _characterCapsules.Clear();
        for (int i = 0; i < capsules.Count && _characterCapsules.Count < 48; ++i)
            _characterCapsules.Add(capsules[i]);
    }

    internal void Reset()
    {
        for (int s = 0; s < 2; ++s) ResetHand(s);
        _selfCapsules.Clear();
        _characterCapsules.Clear();
        _hasPawnLocation = false;
        _lastPawnPtr = 0;
    }

    internal void ResetHand(int side)
    {
        var h = _hands[side];
        h.Active = false;
        h.Velocity = Vector3.Zero;
        h.Offset = Vector3.Zero;
        h.PalmOffset = Vector3.Zero;
        h.DeepSince = 0;
        h.NextSlideBuzz = 0;
        h.HapticTouching = false;
        h.AlignOffset = Quaternion.Identity;
        h.ContactNormal = Vector3.Zero;
        h.Settle = 1f;
        h.LastAskSpeed = 0f;
        h.TouchUntil = 0;
        h.WorldTouchUntil = 0;
        h.LastTick = 0;
        h.Planes.Clear();
        h.LastFingerProbe = 0;
        Array.Clear(h.StaticProbeHits);
        ++h.FingerContactEpoch;
        h.HandCapsules.Clear();
        h.OffsetVelocity = Vector3.Zero;
        h.LastDesiredVel = Vector3.Zero;
        h.SelfReleased = false;
    }

    // Call once per tick before resolving left/right hands.
    // Performs locomotion frame-riding and updates Batman's self-body capsules.
    internal void BeginFrame(RPawnPlayerBm pawn, TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion componentRot, long now)
    {
        if (now >= _nextFlagCheck)
        {
            _nextFlagCheck = now + 250;
            _disabled = File.Exists(DisableFlagPath);
            _debug = File.Exists(DebugFlagPath);
            if (_debug) DumpPhysicsAsset(pawn);
        }
        if (_disabled)
        {
            Reset();
            return;
        }

        Vector3 pawnPos = pawn.Location;
        if (_hasPawnLocation && _lastPawnPtr == pawn.Ptr && HandPhysicsGeometry.IsFinite(pawnPos))
        {
            Vector3 ride = pawnPos - _lastPawnLocation;
            if (ride.LengthSquared() < TeleportThreshold * TeleportThreshold)
            {
                for (int s = 0; s < 2; ++s)
                {
                    if (!_hands[s].Active) continue;
                    _hands[s].ConstrainedPos += ride;
                    _hands[s].DesiredPos += ride;
                    _hands[s].LastDesiredPos += ride;
                }
            }
            else
            {
                for (int s = 0; s < 2; ++s) ResetHand(s);
            }
        }
        else if (_lastPawnPtr != pawn.Ptr)
        {
            Reset();
        }
        _lastPawnLocation = pawnPos;
        _lastPawnPtr = pawn.Ptr;
        _hasPawnLocation = HandPhysicsGeometry.IsFinite(pawnPos);

        BuildSelfCapsules(pawn, poses, component, componentRot, now);
    }

    // Resolve one hand against the opposite hand, nearby characters, its own body, and then world geometry.
    // `desiredPos` and `desiredWorldRot` are in WORLD SPACE. `grip` (0..1) sets how far the fingertips reach.
    // Returns true if the desired wrist pose was modified.
    internal bool ResolveHand(int side, RPawnPlayerBm pawn, Vector3 shoulder, Vector3 elbow,
        ref Vector3 desiredPos, ref Quaternion desiredWorldRot,
        Vector3 palmFacingLocal, Vector3 palmForwardLocal, bool allowSelfBody, long now, float grip = 0f,
        Vector3 renderedWrist = default)
    {
        var h = _hands[side];
        if (_disabled || !HandPhysicsGeometry.IsFinite(desiredPos) || !HandPhysicsGeometry.IsFinite(shoulder))
        {
            ResetHand(side);
            return false;
        }

        float dt = h.LastTick > 0 ? Math.Clamp((now - h.LastTick) / 1000f, 0.004f, 0.05f) : 0.011f;
        h.LastTick = now;
        h.ShoulderPos = shoulder;
        h.ElbowPos = elbow;
        h.DesiredPos = desiredPos;
        h.DesiredRot = desiredWorldRot;

        Vector3 previousConstrained = h.ConstrainedPos;
        Span<Vector3> proxy = stackalloc Vector3[MaxProxy];
        Span<float> radii = stackalloc float[MaxProxy];
        Span<Vector3> segA = stackalloc Vector3[MaxFingerSegments];
        Span<Vector3> segB = stackalloc Vector3[MaxFingerSegments];
        Span<float> segR = stackalloc float[MaxFingerSegments];
        int proxyCount = BuildProxy(h, Quaternion.Normalize(h.AlignOffset * desiredWorldRot), side,
            palmForwardLocal, palmFacingLocal, grip, proxy, radii, segA, segB, segR, out int segCount, out var palmFacing);
        int sources = 0;
        Vector3 palmOffset = proxy[1];

        // Re-seed when first engaged, when held deep behind a surface for too long, or when the real hand has
        // moved far away along a clear path. A far target behind a wall keeps the hand on the surface instead.
        bool reseed = !h.Active || (h.DeepSince != 0 && now - h.DeepSince >= ReseedAfterMs);
        if (!reseed && Vector3.DistanceSquared(h.ConstrainedPos, desiredPos) > TeleportThreshold * TeleportThreshold)
            reseed = PathClear(pawn, h.ConstrainedPos + h.PalmOffset, desiredPos + palmOffset);
        if (reseed)
        {
            Vector3 seed = SafeSeed(pawn, shoulder, desiredPos, palmOffset);
            h.ConstrainedPos = seed;
            h.LastDesiredPos = desiredPos;
            h.ConstrainedRot = desiredWorldRot;
            h.AlignOffset = Quaternion.Identity;
            h.Velocity = Vector3.Zero;
            h.Offset = seed - desiredPos;
            h.PalmOffset = palmOffset;
            h.ContactNormal = Vector3.Zero;
            h.TouchUntil = 0;
            h.WorldTouchUntil = 0;
            h.DeepSince = 0;
            h.HapticTouching = false;
            h.Settle = 1f;
            h.Active = true;
            ResetFingerProbes(side);
            ++h.FingerContactEpoch;
            h.OffsetVelocity = Vector3.Zero;
            h.LastDesiredVel = Vector3.Zero;
            UpdateHandCapsules(side, h, palmForwardLocal);
            if (h.Offset.LengthSquared() <= 0.0025f) return false;
            desiredPos = seed;
            return true;
        }

        // True static-friction contact steering:
        // When pressed into a surface, tangential sliding is driven ONLY by the controller's own
        // frame-to-frame motion (`controllerStep`), NEVER by the deep penetration vector (`desiredPos - ConstrainedPos`).
        // That way holding your real hand still against a wall, corner, or curved object keeps the arm
        // 100% planted in place instead of drifting around the object.
        Vector3 controllerStep = desiredPos - h.LastDesiredPos;
        h.LastDesiredPos = desiredPos;
        Vector3 rawDelta = desiredPos - h.ConstrainedPos;
        Vector3 stepDelta = rawDelta;
        bool wasTouching = h.IsTouching(now);
        float askSpeed = controllerStep.Length() / dt;

        if (wasTouching && h.ContactNormal.LengthSquared() > 0.5f)
        {
            Vector3 n = h.ContactNormal;
            float alongNormal = Vector3.Dot(rawDelta, n);
            if (alongNormal <= 0f)
            {
                // Pressing into or resting on a surface: stay planted if the real hand is still,
                // and slide tangentially 1:1 with the real hand's actual motion.
                h.Settle = askSpeed > h.LastAskSpeed + 1.5f
                    ? MathF.Min(1f, h.Settle + 3.0f * dt)
                    : MathF.Max(0.25f, h.Settle - 5.0f * dt);

                Vector3 ctrlTangent = controllerStep - n * Vector3.Dot(controllerStep, n);
                float ctrlTangentLen = ctrlTangent.Length();
                if (ctrlTangentLen <= StaticFrictionStepCm)
                {
                    // Static friction holds the hand rock-solid when the real hand isn't moving.
                    stepDelta = Vector3.Zero;
                }
                else
                {
                    // Slide with the real hand and, while moving, close any tangential lag so the visible hand tracks
                    // the real hand's projection on the surface instead of drifting behind it and snapping back.
                    // The catch-up scales smoothly with real-hand speed, so tracking noise while pulling back cannot
                    // switch it on and off and make the hand creep in bursts.
                    Vector3 lag = rawDelta - n * alongNormal;
                    float moving = Math.Clamp(ctrlTangentLen / SlideCatchUpFullStepCm, 0f, 1f);
                    stepDelta = ctrlTangent * ((ctrlTangentLen - StaticFrictionStepCm) / ctrlTangentLen * SlideGain) +
                        lag * ((1f - MathF.Exp(-SlideCatchUpRate * dt)) * moving * moving);
                }
            }
            else
            {
                // Lifting away from surface: instant full-speed release so hands never feel sticky.
                h.Settle = 1f;
                stepDelta = rawDelta;
            }
        }
        else
        {
            h.Settle = 1f;
        }
        float otherAskSpeed = _hands[1 - side].LastAskSpeed;
        h.LastAskSpeed = askSpeed;

        Vector3 candidate = h.ConstrainedPos + stepDelta;
        bool hitAny = false;
        bool hitWorld = false;
        Vector3 accumulatedNormal = Vector3.Zero;
        Span<Vector3> normals = stackalloc Vector3[MaxContactNormals];
        int normalCount = 0;
        ReadOnlySpan<Vector3> proxyPoints = proxy[..proxyCount];
        ReadOnlySpan<float> proxyRadii = radii[..proxyCount];
        var shape = new HandShape(proxyPoints, proxyRadii, segA[..segCount], segB[..segCount], segR[..segCount]);
        byte sideBit = (byte)(1 << side);

        // 1. Capsules: opposite hand, nearby characters (NPCs), own body. Two passes settle stacked obstacles.
        var other = _hands[1 - side];
        bool otherHand = other.Active && other.HandCapsules.Count > 0;
        // Only the hand moving into the other yields to its palm and fingers, so two touching hands never
        // ping-pong. The other forearm always blocks (it hangs off the body like a self-body part).
        bool yieldToOther = otherHand && (askSpeed > otherAskSpeed + HandYieldSpeedMargin ||
            (MathF.Abs(askSpeed - otherAskSpeed) <= HandYieldSpeedMargin && side == 1));
        // While the hands are in contact, keep the same hand yielding unless the other clearly moves faster,
        // so speed noise cannot flip the roles every frame and shake both hands.
        if (otherHand && now < _handContactUntil && _handYielder >= 0)
        {
            bool switchRoles = _handYielder == side
                ? otherAskSpeed > askSpeed + YieldSwitchSpeed
                : askSpeed > otherAskSpeed + YieldSwitchSpeed;
            yieldToOther = switchRoles ? _handYielder != side : _handYielder == side;
        }
        bool selfBody = allowSelfBody;
        if (selfBody && _bodyFit > 0)
        {
            float realDepth = SelfBodyDepth(desiredPos, shape, sideBit, palmOffset);
            if (realDepth > SelfReleaseDepthCm) h.SelfReleased = true;
            else if (realDepth <= SelfReleaseExitCm) h.SelfReleased = false;
            selfBody = !h.SelfReleased;
        }
        for (int pass = 0; pass < 2; ++pass)
        {
            bool pushed = false;
            if (otherHand)
            {
                // A hand/arm pair is resolved by exactly one side (the yielding hand); the other ignores the pair.
                // Resolving it from both sides, one frame apart, made a hand resting on the other forearm jump.
                for (int i = 0; i < other.HandCapsules.Count && yieldToOther; ++i)
                {
                    if (i == 1 && allowSelfBody && _bodyFit > 0) continue;
                    if (PushOut(ref candidate, shape, other.HandCapsules[i], sideBit,
                        normals, ref normalCount, ref accumulatedNormal))
                    {
                        pushed = true;
                        sources |= i == 1 ? 2 : 1;
                        _handYielder = side;
                        _handContactUntil = now + TouchWindowMs;
                    }
                }
                // Crossed forearms: this forearm (elbow to wrist) against the other forearm.
                if (yieldToOther && other.HandCapsules.Count > 1 && HandPhysicsGeometry.IsFinite(elbow) &&
                    PushForearm(ref candidate, elbow, other.HandCapsules[1], sideBit, normals, ref normalCount, ref accumulatedNormal))
                {
                    pushed = true;
                    sources |= 4;
                    _handYielder = side;
                    _handContactUntil = now + TouchWindowMs;
                }
            }
            for (int i = 0; i < _characterCapsules.Count; ++i)
                if (PushOut(ref candidate, shape, _characterCapsules[i], sideBit,
                    normals, ref normalCount, ref accumulatedNormal))
                {
                    pushed = true;
                    sources |= 8;
                }
            if (selfBody)
            {
                Vector3 palmCentre = candidate + palmOffset;
                for (int i = 0; i < _selfCapsules.Count; ++i)
                {
                    var cap = _selfCapsules[i];
                    float reach = SelfCullReachCm + cap.Radius;
                    if (Vector3.DistanceSquared(palmCentre,
                        HandPhysicsGeometry.ClosestPointOnSegment(palmCentre, cap.A, cap.B)) > reach * reach)
                        continue;
                    if (PushOut(ref candidate, shape, cap, sideBit,
                        normals, ref normalCount, ref accumulatedNormal))
                    {
                        pushed = true;
                        sources |= 16;
                        h.LastSelfBone = i < _selfSource.Count
                            ? BatmanBodyCollisionData.Capsules[_selfSource[i]].Bone : "handmade";
                    }
                }
            }
            hitAny |= pushed;
            if (!pushed) break;
        }

        // 2. World last, so no body push can enter a wall. Sweep the palm centre from where it was last frame,
        // which also catches wrist rotation swinging the hand into a surface.
        Vector3 handSpeedEst = controllerStep / dt;
        Vector3 palmStart = h.ConstrainedPos + h.PalmOffset;
        Vector3 palmEnd = candidate + palmOffset;
        if (Vector3.DistanceSquared(palmStart, palmEnd) > 1e-5f)
        {
            if (SweepWorld(pawn, palmStart, ref palmEnd, handSpeedEst, out var worldNormal))
            {
                candidate = palmEnd - palmOffset;
                hitAny = true;
                hitWorld = true;
                sources |= 32;
                AddNormal(worldNormal, normals, ref normalCount, ref accumulatedNormal);
            }
        }
        else if (wasTouching && h.ContactNormal.LengthSquared() > 0.5f)
        {
            // Confirm surface is still present right behind the resting palm without moving the wrist.
            Vector3 checkEnd = palmEnd - h.ContactNormal * (BackHalfThicknessCm + 1.5f);
            Actor? stillHit = pawn.Trace(out _, out var hitNorm, checkEnd, palmEnd,
                BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, ProbeTraceExtent, out _, 0);
            if (IsWorldBlock(stillHit, pawn) && HandPhysicsGeometry.Unit(hitNorm, out var n))
            {
                hitAny = true;
                hitWorld = true;
                AddNormal(n, normals, ref normalCount, ref accumulatedNormal);
            }
        }

        // 3. Glove thickness: line traces out of both faces of the palm keep the glove itself on the surface.
        if (palmFacing != Vector3.Zero)
        {
            for (int face = 0; face < 2; ++face)
            {
                Vector3 dir = face == 0 ? palmFacing : -palmFacing;
                float thickness = face == 0 ? PalmHalfThicknessCm : BackHalfThicknessCm;
                Vector3 palmNow = candidate + palmOffset;
                if (ReachProbe(pawn, palmNow - dir * 0.5f, palmNow + dir * (thickness - 0.5f), 0.5f, out var push, out var n))
                {
                    candidate += push;
                    hitAny = true;
                    hitWorld = true;
                    sources |= 64;
                    AddNormal(n, normals, ref normalCount, ref accumulatedNormal);
                }
            }
        }

        // 4. Wrist, knuckles and fingertips: the rigid hand stops when any of them reaches a surface,
        // not only when the palm does. Finger curling then refines the pose on top of this.
        for (int i = 0; i < proxyCount; ++i)
        {
            if (i == 1) continue;
            if (ReachProbe(pawn, candidate + palmOffset, candidate + proxy[i], radii[i], out var push, out var n))
            {
                // Fingertips bend first; only what exceeds the finger compliance stops the hand.
                if (proxyCount == MaxProxy && i >= FingerTipFirstPoint)
                {
                    float depth = push.Length();
                    push = depth > FingerComplianceCm ? push * ((depth - FingerComplianceCm) / depth) : Vector3.Zero;
                }
                candidate += push;
                hitAny = true;
                hitWorld = true;
                sources |= 128 << i;
                AddNormal(n, normals, ref normalCount, ref accumulatedNormal);
            }
        }

        Vector3 rawOffset = candidate - desiredPos;
        float offsetLen = rawOffset.Length();
        // Characters and the body may not drag the arm indefinitely; the world holds the hand on its surface.
        if (!hitWorld && offsetLen > MaxCapsuleOffsetCm)
            rawOffset *= MaxCapsuleOffsetCm / offsetLen;
        h.DeepSince = hitWorld && offsetLen > ReseedHoldCm ? (h.DeepSince == 0 ? now : h.DeepSince) : 0;

        // Every frame goes through one critically damped spring from the shown offset to the solved one, so the
        // hand never changes speed abruptly: not at the skin boundary, and not when the real hand is pulled back
        // out of a wall and the arm restores onto it (release uses the slower smoothing from its first frame).
        Vector3 shownOffset;
        Vector3 desiredVel = controllerStep / dt;
        if (hitAny || wasTouching)
        {
            // In contact the spring runs in world space toward the solved position. Smoothing the offset instead
            // let every movement of the real hand behind the surface (pulling back, tracking noise) leak into the
            // shown hand, which crept off the surface, lost contact and caught it again: the pull-back jitter.
            // This holds for the whole touch window, not only frames with a fresh hit: a hand resting within the
            // skin (fingertip compliance) misses every other frame, and switching springs on those frames shook it.
            // The velocity is carried as world velocity, so switching to the release spring stays continuous.
            Vector3 worldVel = h.OffsetVelocity + h.LastDesiredVel;
            Vector3 shownPos = HandPhysicsGeometry.SmoothDamp(h.ConstrainedPos, candidate, ref worldVel,
                hitAny ? ContactSmoothTime : ReleaseSmoothTime, MaxRestoreSpeed, dt);
            shownOffset = shownPos - desiredPos;
            // One-sided: along each contact normal the shown hand is never deeper than the solved push-out, and it
            // loses any world speed into that surface so it cannot bounce off it.
            if (hitAny)
            {
                for (int iter = 0; iter < 2; ++iter)
                    for (int i = 0; i < normalCount; ++i)
                        ConstrainShown(rawOffset, ref shownOffset, ref worldVel, normals[i]);
            }
            else if (h.ContactNormal.LengthSquared() > 0.5f)
            {
                ConstrainShown(rawOffset, ref shownOffset, ref worldVel, h.ContactNormal);
            }
            h.OffsetVelocity = worldVel - desiredVel;
        }
        else if (rawOffset.LengthSquared() < 0.01f && h.Offset.LengthSquared() < 0.01f && h.OffsetVelocity.LengthSquared() < 1f)
        {
            shownOffset = Vector3.Zero;
            h.OffsetVelocity = Vector3.Zero;
        }
        else
        {
            shownOffset = HandPhysicsGeometry.SmoothDamp(h.Offset, rawOffset, ref h.OffsetVelocity, ReleaseSmoothTime,
                MaxRestoreSpeed, dt);
        }
        h.LastDesiredVel = desiredVel;

        Vector3 finalPos = desiredPos + shownOffset;
        h.Velocity = (finalPos - h.ConstrainedPos) / dt;
        h.ConstrainedPos = finalPos;
        h.Offset = shownOffset;
        h.PalmOffset = palmOffset;

        if (hitAny)
        {
            h.HandOnlyContact = (sources & 7) != 0 && (sources & ~7) == 0;
            h.TouchUntil = now + TouchWindowMs;
            if (hitWorld) h.WorldTouchUntil = now + TouchWindowMs;
            if (HandPhysicsGeometry.Unit(accumulatedNormal, out var unitN))
            {
                // Smooth contact normal slightly so corner/triangle seam transitions don't snap the slide plane.
                h.ContactNormal = h.ContactNormal.LengthSquared() > 0.5f && Vector3.Dot(h.ContactNormal, unitN) > 0.3f
                    ? Vector3.Normalize(Vector3.Lerp(h.ContactNormal, unitN, 0.45f))
                    : unitN;
            }
        }
        TouchFeedback(side, h, hitAny, finalPos + palmOffset, handSpeedEst, now);
        if (_debug)
            DebugContact(side, h, pawn, finalPos + palmOffset, sources, proxyCount, grip, renderedWrist, previousConstrained, now);

        // Gentle surface-normal palm alignment: when pressing palm-first onto a wall, table, ledge, body or the
        // other hand, smoothly rotate the wrist so the palm and fingers lay flush against the surface.
        Quaternion targetAlign = Quaternion.Identity;
        if (h.IsTouching(now) && !h.HandOnlyContact && h.ContactNormal.LengthSquared() > 0.5f &&
            palmFacingLocal.LengthSquared() > 0.25f)
        {
            Vector3 palmFacingWorld = Vector3.Transform(palmFacingLocal, desiredWorldRot);
            if (HandPhysicsGeometry.Unit(palmFacingWorld, out palmFacingWorld))
            {
                Vector3 targetDir = -h.ContactNormal;
                float alignDot = Vector3.Dot(palmFacingWorld, targetDir);
                if (alignDot > PalmAlignStartDot && alignDot < 0.9995f)
                {
                    Vector3 cross = Vector3.Cross(palmFacingWorld, targetDir);
                    if (HandPhysicsGeometry.Unit(cross, out var axis))
                    {
                        float angle = MathF.Acos(Math.Clamp(alignDot, -1f, 1f));
                        float w = Math.Clamp((alignDot - PalmAlignStartDot) / (PalmAlignFullDot - PalmAlignStartDot), 0f, 1f);
                        w = w * w * (3f - 2f * w);
                        float clampedAngle = MathF.Min(angle * 0.85f, MaxPalmAlignRad) * w;
                        targetAlign = Quaternion.CreateFromAxisAngle(axis, clampedAngle);
                    }
                }
            }
        }
        float rotAlpha = 1f - MathF.Exp(-dt / (targetAlign == Quaternion.Identity ? PalmAlignOutTime : PalmAlignInTime));
        h.AlignOffset = Quaternion.Normalize(Quaternion.Slerp(h.AlignOffset, targetAlign, rotAlpha));
        Quaternion finalRot = Quaternion.Normalize(h.AlignOffset * desiredWorldRot);
        h.ConstrainedRot = finalRot;

        UpdateHandCapsules(side, h, palmForwardLocal);

        bool modified = false;
        if (h.Offset.LengthSquared() > 0.0025f)
        {
            desiredPos = finalPos;
            modified = true;
        }
        if (MathF.Abs(h.AlignOffset.W) < 0.9999f)
        {
            desiredWorldRot = finalRot;
            modified = true;
        }
        return modified;
    }

    // Rigid hand proxy offsets from the wrist in world space. Uses the finger rig's last solved hand shape when
    // available (real knuckles and fingertips, including hand width); otherwise a calibrated-axis fallback.
    private static int BuildProxy(HandState h, Quaternion rot, int side, Vector3 palmForwardLocal, Vector3 palmFacingLocal,
        float grip, Span<Vector3> offsets, Span<float> radii, Span<Vector3> segA, Span<Vector3> segB, Span<float> segR,
        out int segCount, out Vector3 facing)
    {
        segCount = 0;
        facing = palmFacingLocal.LengthSquared() > 0.25f &&
            HandPhysicsGeometry.Unit(Vector3.Transform(palmFacingLocal, rot), out var f) ? f : Vector3.Zero;
        if (h.ShapeCount == MaxProxy)
        {
            for (int i = 0; i < MaxProxy; ++i)
            {
                offsets[i] = Vector3.Transform(h.ShapeLocal[i], rot);
                radii[i] = h.ShapeRadius[i];
            }
            for (int i = 0; i < MaxFingerSegments; ++i)
            {
                segA[i] = Vector3.Transform(h.ShapeSegA[i], rot);
                segB[i] = Vector3.Transform(h.ShapeSegB[i], rot);
                segR[i] = h.ShapeSegR[i];
            }
            segCount = MaxFingerSegments;
            return MaxProxy;
        }

        Vector3 forward = palmForwardLocal.LengthSquared() > 0.25f
            ? Vector3.Transform(palmForwardLocal, rot)
            : Vector3.Transform(side == 0 ? Vector3.UnitX : -Vector3.UnitX, rot);
        if (!HandPhysicsGeometry.Unit(forward, out forward)) forward = Vector3.UnitX;
        grip = float.IsFinite(grip) ? Math.Clamp(grip, 0f, 1f) : 0f;

        offsets[0] = Vector3.Zero;
        radii[0] = WristProxyRadius;
        offsets[1] = forward * PalmCenterForwardCm;
        radii[1] = PalmProxyRadius;
        offsets[2] = forward * KnuckleForwardCm;
        radii[2] = KnuckleProxyRadius;
        if (grip >= TipProbeMaxGrip) return 3;
        offsets[3] = forward * (TipForwardOpenCm + (TipForwardFistCm - TipForwardOpenCm) * grip) +
            facing * (TipCurlTowardPalmCm * grip);
        radii[3] = TipProxyRadius;
        return ProxyCount;
    }

    // This forearm (elbow to the wrist candidate) against the other forearm. Moves the wrist so the crossing
    // point clears, scaled by how far along the forearm the crossing is (the elbow stays put).
    private static bool PushForearm(ref Vector3 candidate, Vector3 elbow, in HandPhysicsGeometry.Capsule otherForearm,
        byte sideBit, Span<Vector3> normals, ref int normalCount, ref Vector3 accumulatedNormal)
    {
        if ((otherForearm.SideMask & sideBit) == 0) return false;
        Vector3 segment = candidate - elbow;
        float lengthSq = segment.LengthSquared();
        if (lengthSq < 25f) return false;
        var own = new HandPhysicsGeometry.Capsule(elbow, candidate, ForearmLowerRadius);
        var contact = HandPhysicsGeometry.CapsuleVsCapsule(own, otherForearm);
        if (!contact.Hit || contact.Depth <= 0.05f) return false;
        float t = Math.Clamp(Vector3.Dot(contact.ContactPoint - elbow, segment) / lengthSq, 0f, 1f);
        if (t < 0.25f) return false;
        candidate += contact.PushOutNormal * MathF.Min(contact.Depth / t, ForearmPushMaxCm);
        AddNormal(contact.PushOutNormal, normals, ref normalCount, ref accumulatedNormal);
        return true;
    }

    internal readonly ref struct HandShape
    {
        public readonly ReadOnlySpan<Vector3> Points;
        public readonly ReadOnlySpan<float> Radii;
        public readonly ReadOnlySpan<Vector3> SegA;
        public readonly ReadOnlySpan<Vector3> SegB;
        public readonly ReadOnlySpan<float> SegR;

        public HandShape(ReadOnlySpan<Vector3> points, ReadOnlySpan<float> radii,
            ReadOnlySpan<Vector3> segA, ReadOnlySpan<Vector3> segB, ReadOnlySpan<float> segR)
        {
            Points = points;
            Radii = radii;
            SegA = segA;
            SegB = segB;
            SegR = segR;
        }
    }

    // Returns true while any part of the hand is within the contact skin of the capsule (touching); the hand is
    // only moved by the part that actually penetrates.
    // How deep the real (unconstrained) hand is inside Batman's own body.
    private float SelfBodyDepth(Vector3 wrist, in HandShape shape, byte sideBit, Vector3 palmOffset)
    {
        float deepest = 0f;
        Vector3 palmCentre = wrist + palmOffset;
        for (int i = 0; i < _selfCapsules.Count; ++i)
        {
            var cap = _selfCapsules[i];
            if ((cap.SideMask & sideBit) == 0) continue;
            float reach = SelfCullReachCm + cap.Radius;
            if (Vector3.DistanceSquared(palmCentre,
                HandPhysicsGeometry.ClosestPointOnSegment(palmCentre, cap.A, cap.B)) > reach * reach)
                continue;
            float depth = HandPhysicsGeometry.DeepestHandContact(wrist, shape.Points, shape.Radii,
                shape.SegA, shape.SegB, shape.SegR, cap, 0f, out _);
            if (depth > deepest) deepest = depth;
        }
        return deepest;
    }

    private static void ConstrainShown(Vector3 raw, ref Vector3 shown, ref Vector3 velocity, Vector3 normal)
    {
        Vector3 constrained = HandPhysicsGeometry.ConstrainOffset(raw, shown, normal);
        if (constrained == shown) return;
        shown = constrained;
        float into = Vector3.Dot(velocity, normal);
        if (into < 0f) velocity -= normal * into;
    }

    private static bool PushOut(ref Vector3 candidate, in HandShape shape,
        in HandPhysicsGeometry.Capsule capsule, byte sideBit, Span<Vector3> normals, ref int normalCount,
        ref Vector3 accumulatedNormal)
    {
        if ((capsule.SideMask & sideBit) == 0) return false;
        float depth = HandPhysicsGeometry.DeepestHandContact(candidate, shape.Points, shape.Radii,
            shape.SegA, shape.SegB, shape.SegR, capsule, ContactSkinCm, out var n,
            shape.SegA.Length > 0 ? FingerTipFirstPoint : int.MaxValue, FingerComplianceCm);
        if (depth <= 0f) return false;
        if (depth > ContactSkinCm) candidate += n * (depth - ContactSkinCm);
        AddNormal(n, normals, ref normalCount, ref accumulatedNormal);
        return true;
    }

    private static void AddNormal(Vector3 n, Span<Vector3> normals, ref int count, ref Vector3 accumulated)
    {
        accumulated += n;
        for (int i = 0; i < count; ++i)
            if (Vector3.Dot(normals[i], n) > 0.995f) return;
        if (count < normals.Length) normals[count++] = n;
    }

    // Short trace from the palm centre out to a proxy point; returns the push that puts the point's sphere
    // back on the surface it reached.
    private static bool ReachProbe(RPawnPlayerBm pawn, Vector3 palm, Vector3 point, float radius,
        out Vector3 push, out Vector3 normal)
    {
        push = Vector3.Zero;
        normal = Vector3.Zero;
        Vector3 dir = point - palm;
        if (!HandPhysicsGeometry.Unit(dir, out var unitDir)) return false;
        Vector3 end = point + unitDir * (radius + ContactSkinCm);
        if (!HandPhysicsGeometry.IsFinite(end)) return false;
        Actor? hit = pawn.Trace(out var loc, out var hitNorm, end, palm,
            BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, ProbeTraceExtent, out _, 0);
        if (!IsWorldBlock(hit, pawn) || !HandPhysicsGeometry.Unit(hitNorm, out var n) ||
            Vector3.Dot(unitDir, n) >= 0f || !HandPhysicsGeometry.IsFinite(loc))
            return false;
        Vector3 surface = loc - n * BoxSupportRadius(n, ProbeTraceExtent);
        float depth = radius - Vector3.Dot(point - surface, n);
        if (depth <= -ContactSkinCm) return false;
        // Within the skin counts as touching (keeps the contact alive); only real penetration moves the hand.
        push = depth > 0f ? n * depth : Vector3.Zero;
        normal = n;
        return true;
    }

    // Characters are handled by their bone capsules; their movement cylinders would hold hands far off the body.
    private static bool IsWorldBlock(Actor? hit, RPawnPlayerBm pawn) =>
        hit is { IsValid: true } && hit.Ptr != pawn.Ptr && hit is not Pawn;

    private static bool PathClear(RPawnPlayerBm pawn, Vector3 from, Vector3 to)
    {
        if (!HandPhysicsGeometry.IsFinite(from) || !HandPhysicsGeometry.IsFinite(to)) return true;
        Actor? hit = pawn.Trace(out _, out _, to, from,
            BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, ProbeTraceExtent, out _, 0);
        return !IsWorldBlock(hit, pawn);
    }

    // Seed position that never starts inside geometry: stop the palm where the shoulder-to-hand line meets a surface.
    private static Vector3 SafeSeed(RPawnPlayerBm pawn, Vector3 shoulder, Vector3 desired, Vector3 palmOffset)
    {
        Vector3 palm = desired + palmOffset;
        Actor? hit = pawn.Trace(out var loc, out var hitNorm, palm, shoulder,
            BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, PalmTraceExtent, out _, 0);
        if (!IsWorldBlock(hit, pawn) || !HandPhysicsGeometry.Unit(hitNorm, out var n) ||
            !HandPhysicsGeometry.IsFinite(loc))
            return desired;
        return loc + n * 0.5f - palmOffset;
    }

    // Light tap when a hand first touches something (scaled by approach speed) and a faint buzz while it
    // slides along a surface (scaled by the real hand's tangential speed).
    private void TouchFeedback(int side, HandState h, bool hitAny, Vector3 palm, Vector3 controllerVelocity, long now)
    {
        bool wasTouching = h.HapticTouching;
        h.HapticTouching = h.IsTouching(now);
        if (!hitAny || h.ContactNormal.LengthSquared() < 0.5f) return;
        Vector3 n = h.ContactNormal;
        if (!wasTouching)
        {
            float approach = MathF.Max(0f, -Vector3.Dot(controllerVelocity, n));
            float t = Math.Clamp(approach / TouchPulseFullSpeed, 0f, 1f);
            Haptic(side, TouchPulseMinAmp + (TouchPulseMaxAmp - TouchPulseMinAmp) * t, TouchPulseSec, TouchPulseHz, now);
            h.NextSlideBuzz = now + SlideBuzzIntervalMs;
            Touched?.Invoke(side, palm - n * PalmProxyRadius, n);
            return;
        }
        if (now < h.NextSlideBuzz) return;
        h.NextSlideBuzz = now + SlideBuzzIntervalMs;
        Vector3 tangent = controllerVelocity - n * Vector3.Dot(controllerVelocity, n);
        float speed = tangent.Length();
        if (speed >= SlideBuzzMinSpeed)
            Haptic(side, MathF.Min(SlideBuzzMaxAmp, speed * (SlideBuzzAmpPer100 / 100f)), SlideBuzzSec, SlideBuzzHz, now);
    }

    private void Haptic(int side, float amplitude, float seconds, float hz, long now)
    {
        if (_haptic == null && now >= _nextHapticResolve)
        {
            _nextHapticResolve = now + 2000;
            nint module = GetModuleHandleW("dinput8Hooked.dll");
            if (module == 0) module = GetModuleHandleW("dinput8.dll");
            if (module != 0)
                _haptic = (delegate* unmanaged<uint, float, float, float, void>)GetProcAddress(module, "akvr_combat_haptic");
        }
        if (_haptic != null) _haptic(1u << side, amplitude, seconds, hz);
    }

    // Update a hand's finger capsules from the finger rig so the opposite hand's fingers can collide with them.
    internal void ResetFingerProbes(int side)
    {
        var hand = _hands[side];
        hand.LastFingerProbe = 0;
        Array.Clear(hand.StaticProbeHits);
        hand.Planes.Clear();
        SetHandFingerCapsules(side, ReadOnlySpan<HandPhysicsGeometry.Capsule>.Empty);
    }

    internal void SetHandFingerCapsules(int side, ReadOnlySpan<HandPhysicsGeometry.Capsule> fingerCapsules)
    {
        var h = _hands[side];
        // Keep the first 2 capsules (palm + forearm), replace trailing finger capsules.
        int baseCount = Math.Min(h.HandCapsules.Count, 2);
        while (h.HandCapsules.Count > baseCount)
            h.HandCapsules.RemoveAt(h.HandCapsules.Count - 1);
        for (int i = 0; i < fingerCapsules.Length && h.HandCapsules.Count < 18; ++i)
            h.HandCapsules.Add(fingerCapsules[i]);
        UpdateHandShape(h, fingerCapsules);
    }

    // Capture the solved hand in wrist-local space (capsule order from FingerSurfaceSolver: thumb 2, then 3 per finger).
    private static void UpdateHandShape(HandState h, ReadOnlySpan<HandPhysicsGeometry.Capsule> caps)
    {
        h.ShapeCount = 0;
        if (caps.Length != 14 || !HandPhysicsGeometry.IsFinite(h.ConstrainedPos)) return;
        Quaternion inverse = Quaternion.Conjugate(Quaternion.Normalize(h.ConstrainedRot));
        Vector3 origin = h.ConstrainedPos;

        Span<Vector3> p = stackalloc Vector3[MaxProxy];
        Span<float> r = stackalloc float[MaxProxy];
        p[0] = Vector3.Zero; r[0] = WristProxyRadius;
        p[1] = Vector3.Transform(caps[5].A - origin, inverse) * 0.5f; r[1] = PalmProxyRadius;
        p[2] = Vector3.Transform(caps[2].A - origin, inverse); r[2] = KnuckleSideRadius;
        p[3] = Vector3.Transform(caps[11].A - origin, inverse); r[3] = KnuckleSideRadius;
        p[4] = Vector3.Transform(caps[1].B - origin, inverse); r[4] = caps[1].Radius + FingerTipSkinCm;
        p[5] = Vector3.Transform(caps[4].B - origin, inverse); r[5] = caps[4].Radius + FingerTipSkinCm;
        p[6] = Vector3.Transform(caps[7].B - origin, inverse); r[6] = caps[7].Radius + FingerTipSkinCm;
        p[7] = Vector3.Transform(caps[13].B - origin, inverse); r[7] = caps[13].Radius + FingerTipSkinCm;
        for (int i = 0; i < MaxProxy; ++i)
            if (!HandPhysicsGeometry.IsFinite(p[i]) || p[i].LengthSquared() > 30f * 30f || !float.IsFinite(r[i])) return;
        for (int i = 0; i < MaxFingerSegments; ++i)
        {
            Vector3 a = Vector3.Transform(caps[i].A - origin, inverse);
            Vector3 b = Vector3.Transform(caps[i].B - origin, inverse);
            if (!HandPhysicsGeometry.IsFinite(a) || !HandPhysicsGeometry.IsFinite(b) || b.LengthSquared() > 30f * 30f) return;
            h.ShapeSegA[i] = a;
            h.ShapeSegB[i] = b;
            h.ShapeSegR[i] = caps[i].Radius + FingerSegmentSkinCm;
        }
        p.CopyTo(h.ShapeLocal);
        r.CopyTo(h.ShapeRadius);
        h.ShapeCount = MaxProxy;
    }

    private static bool SweepWorld(RPawnPlayerBm pawn, Vector3 start, ref Vector3 target, Vector3 handVelocity,
        out Vector3 lastNormal)
    {
        lastNormal = Vector3.Zero;
        Vector3 current = start;
        Vector3 remaining = target - start;
        bool anyHit = false;

        for (int iter = 0; iter < 3; ++iter)
        {
            if (remaining.LengthSquared() < 0.0025f) break;
            Vector3 end = current + remaining;
            Actor? hit = pawn.Trace(out var hitLoc, out var hitNorm, end, current,
                BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, ProbeTraceExtent, out var hitInfo, 0);

            if (!IsWorldBlock(hit, pawn) || !HandPhysicsGeometry.Unit(hitNorm, out var n))
            {
                current = end;
                break;
            }

            // Light dynamic props yield to hand pushes (e.g., brushing bottles/cones off a surface).
            if ((hit is KActor || hit is RigidBodyBase) && hitInfo.HitComponent is { IsValid: true } comp &&
                comp.BodyInstance is { IsValid: true })
            {
                float mass = comp.GetRBMass();
                if (float.IsFinite(mass) && mass > 0.05f && mass <= PropPushMaxMass)
                {
                    float pushSpeed = Vector3.Dot(handVelocity, -n);
                    if (pushSpeed > 15f)
                    {
                        try
                        {
                            comp.WakeRigidBody();
                            Vector3 impulse = -n * MathF.Min(pushSpeed * 0.55f, 350f);
                            comp.AddImpulse(impulse, hitLoc, default, bVelChange: true, bAffectAllBodies: false);
                        }
                        catch { }
                    }
                }
            }

            anyHit = true;
            lastNormal = n;
            // Advance to impact with minimal skin clearance, then slide remaining movement along the hit plane.
            Vector3 toHit = hitLoc - current;
            float hitFrac = remaining.LengthSquared() > 1e-6f
                ? Math.Clamp(Vector3.Dot(toHit, remaining) / remaining.LengthSquared(), 0f, 1f)
                : 0f;
            current += remaining * MathF.Max(0f, hitFrac - 0.01f) + n * 0.05f;
            Vector3 leftover = remaining * (1f - hitFrac);
            float into = Vector3.Dot(leftover, n);
            if (into < 0f) leftover -= n * into;
            remaining = leftover;
        }

        if (anyHit) target = current;
        return anyHit;
    }

    private static float BoxSupportRadius(Vector3 normal, Vector3 extent) =>
        MathF.Abs(normal.X) * extent.X + MathF.Abs(normal.Y) * extent.Y + MathF.Abs(normal.Z) * extent.Z;

    internal void ProbeFingerSurfaces(RPawnPlayerBm pawn, int side, in FingerSurfaceSolver.HandInput input, long now)
    {
        var hand = _hands[side];
        hand.Planes.Clear();
        if (!HandPhysicsGeometry.Unit(input.PalmFacingWorld, out var facing) ||
            !HandPhysicsGeometry.Unit(input.PalmForwardWorld, out var forward))
        {
            ResetFingerProbes(side);
            return;
        }

        float scale = input.Scale;
        Vector3 palm = input.WristPos + forward * (4.5f * scale);
        TraceFingerSurface(pawn, hand, 0, palm, palm - facing * (2f * scale), palm + facing * (6f * scale), 3.4f * scale, now);
        Vector3 knuckles = palm + forward * (3f * scale);
        TraceFingerSurface(pawn, hand, 1, knuckles, knuckles - facing * (2f * scale), knuckles + facing * (6f * scale), 3.4f * scale, now);

        bool consecutive = hand.LastFingerProbe > 0 && now - hand.LastFingerProbe <= 70;
        Span<float> unbent = stackalloc float[3];
        unbent.Clear();
        Span<Vector3> joints = stackalloc Vector3[4];
        for (int finger = 0; finger < 5; ++finger)
        {
            var chain = input.GetFinger(finger);
            FingerSurfaceSolver.PoseFingerWorld(chain, input.WristPos, input.WristRot, scale, unbent, joints);
            Vector3 middle = (joints[1] + joints[2]) * 0.5f;
            Vector3 tip = joints[3];
            TraceFingerSurface(pawn, hand, 2 + finger * 2, middle, middle - facing * (3f * scale), middle + facing * (3f * scale), 2.2f * scale, now);

            // When advancing, start the pad probe at its previous position to catch a thin surface between updates.
            Vector3 direction = HandPhysicsGeometry.Unit(tip - joints[2], out var distal) ? distal : forward;
            if (!HandPhysicsGeometry.Unit(direction + facing, out direction)) direction = facing;
            Vector3 start = tip - direction * (3f * scale);
            Vector3 movement = tip - hand.PreviousFingerTips[finger];
            float moved = movement.Length();
            if (consecutive && moved >= scale && moved <= 12f * scale)
            {
                Vector3 approach = movement / moved;
                start = hand.PreviousFingerTips[finger] - approach * scale;
                direction = approach;
            }
            TraceFingerSurface(pawn, hand, 3 + finger * 2, tip, start, tip + direction * (3f * scale), 2.2f * scale, now);
            hand.PreviousFingerTips[finger] = tip;
        }
        hand.LastFingerProbe = now;
    }

    private static void TraceFingerSurface(RPawnPlayerBm pawn, HandState hand, int probe, Vector3 sample,
        Vector3 start, Vector3 end, float halfExtent, long now)
    {
        ref var previous = ref hand.StaticProbeHits[probe];
        if (!HandPhysicsGeometry.IsFinite(start) || !HandPhysicsGeometry.IsFinite(end))
        {
            previous = default;
            return;
        }

        Actor? hit = pawn.Trace(out var loc, out var normal, end, start,
            BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, ProbeTraceExtent, out _, 0);
        if (IsWorldBlock(hit, pawn) && HandPhysicsGeometry.Unit(normal, out var n) &&
            Vector3.Dot(end - start, n) < 0f && HandPhysicsGeometry.IsFinite(loc))
        {
            // The swept box reports its center at impact. Keep each hit at its own surface position.
            Vector3 point = loc - n * BoxSupportRadius(n, ProbeTraceExtent);
            var plane = new HandPhysicsGeometry.SurfacePlane(point, n, halfExtent, now + StaticProbeMemoryMs,
                (int)(hit.Ptr & 0x7FFFFFFF));
            hand.Planes.Add(plane);
            previous = hit.bStatic ? plane : default;
            return;
        }

        // A sweep that starts inside a surface can miss. Briefly keep the last static hit while
        // the same sample remains pressed into its footprint, dropping it immediately on lift or slide off.
        if (now >= previous.ExpiresAt) return;
        Vector3 offset = sample - previous.Point;
        float distance = Vector3.Dot(offset, previous.Normal);
        Vector3 tangent = offset - previous.Normal * distance;
        if (distance <= 0f && distance >= -halfExtent * 2f && tangent.LengthSquared() <= halfExtent * halfExtent)
            hand.Planes.Add(previous);
    }

    // One-time log of the character's authored collision bodies (per-bone sphyls/boxes/spheres/convex hulls) and
    // per-poly collision bones, to size exact body collision from the game's own data.
    private void DumpPhysicsAsset(RPawnPlayerBm pawn)
    {
        try
        {
            var mesh = pawn.Mesh;
            if (mesh is not { IsValid: true }) return;
            var asset = mesh.PhysicsAsset;
            if (asset is not { IsValid: true } || asset.Ptr == _dumpedAsset) return;
            _dumpedAsset = asset.Ptr;
            var skel = mesh.SkeletalMesh;
            var perPoly = new System.Text.StringBuilder();
            if (skel is { IsValid: true })
            {
                var bones = skel.PerPolyCollisionBones;
                for (int i = 0; i < bones.Count; ++i) perPoly.Append(bones[i].ToString()).Append(' ');
            }
            var bodies = asset.BodySetup;
            BmSDK.Framework.Debug.Log("AKVR physics asset: bodies=" + bodies.Count + " perPolyBones=[" + perPoly + "]");
            for (int b = 0; b < bodies.Count; ++b)
            {
                var body = bodies[b];
                if (body is not { IsValid: true }) continue;
                ref var geom = ref body.AggGeom;
                var line = new System.Text.StringBuilder("AKVR physics body: " + body.BoneName);
                var sphyls = geom.SphylElems;
                for (int i = 0; i < sphyls.Count; ++i)
                {
                    var e = sphyls[i];
                    var o = e.TM.WPlane;
                    line.Append(" sphyl(r=" + e.Radius.ToString("F1") + " len=" + e.Length.ToString("F1") +
                        " at=" + PlaneOrigin(o) + ")");
                }
                var boxes = geom.BoxElems;
                for (int i = 0; i < boxes.Count; ++i)
                {
                    var e = boxes[i];
                    var o = e.TM.WPlane;
                    line.Append(" box(" + e.X.ToString("F1") + "x" + e.Y.ToString("F1") + "x" + e.Z.ToString("F1") +
                        " at=" + PlaneOrigin(o) + ")");
                }
                var spheres = geom.SphereElems;
                for (int i = 0; i < spheres.Count; ++i)
                    line.Append(" sphere(r=" + spheres[i].Radius.ToString("F1") + ")");
                var convex = geom.ConvexElems;
                for (int i = 0; i < convex.Count; ++i)
                    line.Append(" convex(verts=" + convex[i].VertexData.Count + ")");
                BmSDK.Framework.Debug.Log(line.ToString());
            }
        }
        catch (Exception error)
        {
            BmSDK.Framework.Debug.Log("AKVR physics asset dump failed: " + error.Message);
        }
    }

    // FPlane exposes only W in the SDK; X, Y, Z are the first three floats.
    private static string PlaneOrigin(GameObject.FPlane plane)
    {
        float* f = (float*)&plane;
        return f[0].ToString("F1") + "," + f[1].ToString("F1") + "," + f[2].ToString("F1");
    }

    private static void DebugContact(int side, HandState h, RPawnPlayerBm pawn, Vector3 palm, int sources,
        int proxyCount, float grip, Vector3 renderedWrist, Vector3 previousConstrained, long now)
    {
        bool touching = h.IsTouching(now);
        if (now < h.NextDebugLog) return;
        h.NextDebugLog = now + (touching ? 200 : 1000);
        string world = "";
        if (h.IsOnWorld(now) && h.ContactNormal.LengthSquared() > 0.5f)
        {
            // Compare the visible (line) surface with the simplified (extent) hull under the palm.
            Vector3 end = palm - h.ContactNormal * 20f;
            Actor? line = pawn.Trace(out var lineLoc, out _, end, palm,
                BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
            Actor? box = pawn.Trace(out var boxLoc, out _, end, palm,
                BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, PalmTraceExtent, out _, 0);
            bool lineHit = line is { IsValid: true } && line.Ptr != pawn.Ptr;
            bool boxHit = box is { IsValid: true } && box.Ptr != pawn.Ptr;
            float lineDist = lineHit ? Vector3.Distance(palm, lineLoc) : -1f;
            float boxDist = boxHit
                ? Vector3.Dot(palm - boxLoc, h.ContactNormal) + BoxSupportRadius(h.ContactNormal, PalmTraceExtent) : -1f;
            world = " line=" + lineDist.ToString("F1") + "cm(" + (lineHit ? line!.GetType().Name : "-") + ")" +
                " hull=" + boxDist.ToString("F1") + "cm(" + (boxHit ? box!.GetType().Name : "-") + ")";
        }
        float renderGap = renderedWrist != default && HandPhysicsGeometry.IsFinite(renderedWrist)
            ? Vector3.Distance(renderedWrist, previousConstrained) : -1f;
        BmSDK.Framework.Debug.Log("AKVR hand contact: side=" + side + " touching=" + touching +
            " sources=0x" + sources.ToString("X") + " proxy=" + (proxyCount == MaxProxy ? "fingers" : "axis") +
            " grip=" + grip.ToString("F2") + " selfReleased=" + h.SelfReleased + " selfBone=" + h.LastSelfBone + " offset=" + h.Offset.Length().ToString("F1") + "cm normal=" +
            h.ContactNormal + " renderGap=" + renderGap.ToString("F1") + "cm" + world);
    }

    private void UpdateHandCapsules(int side, HandState h, Vector3 palmForwardLocal = default)
    {
        int owner = side == 0 ? LeftHandOwnerId : RightHandOwnerId;
        byte otherMask = (byte)(side == 0 ? 2 : 1);
        Vector3 palmDir = palmForwardLocal.LengthSquared() > 0.25f
            ? Vector3.Transform(palmForwardLocal, h.ConstrainedRot)
            : Vector3.Transform(side == 0 ? Vector3.UnitX : -Vector3.UnitX, h.ConstrainedRot);
        Vector3 palmEnd = h.ConstrainedPos + palmDir * PalmCapsuleLengthCm;

        if (h.HandCapsules.Count == 0)
        {
            h.HandCapsules.Add(new HandPhysicsGeometry.Capsule(h.ConstrainedPos, palmEnd, PalmCapsuleRadius, owner, otherMask));
            Vector3 foreStart = HandPhysicsGeometry.IsFinite(h.ElbowPos) ? h.ElbowPos : h.ConstrainedPos - palmDir * 24f;
            h.HandCapsules.Add(new HandPhysicsGeometry.Capsule(foreStart, h.ConstrainedPos, ForearmLowerRadius, owner, otherMask));
        }
        else
        {
            h.HandCapsules[0] = new HandPhysicsGeometry.Capsule(h.ConstrainedPos, palmEnd, PalmCapsuleRadius, owner, otherMask);
            Vector3 foreStart = HandPhysicsGeometry.IsFinite(h.ElbowPos) ? h.ElbowPos : h.ConstrainedPos - palmDir * 24f;
            if (h.HandCapsules.Count > 1)
                h.HandCapsules[1] = new HandPhysicsGeometry.Capsule(foreStart, h.ConstrainedPos, ForearmLowerRadius, owner, otherMask);
        }
    }

    private void BuildSelfCapsules(RPawnPlayerBm pawn, TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion compRot, long now)
    {
        _selfCapsules.Clear();
        _selfSource.Clear();
        if (poses.Stride != 32 || poses.Count < 170) return;
        if (BuildFittedBody(pawn, poses, component, compRot, now)) return;

        // Batman skeleton indices (matching ArmIkProbe):
        // 3 = Spine, 6 = Neck, 7 = Head, 104 = L_UpperArm, 105 = L_Forearm, 161 = R_UpperArm, 162 = R_Forearm.
        Vector3 spine = WorldPos(poses[3], component, compRot);
        Vector3 neck = WorldPos(poses[6], component, compRot);
        Vector3 head = WorldPos(poses[7], component, compRot);
        Vector3 leftShoulder = WorldPos(poses[104], component, compRot);
        Vector3 leftElbow = WorldPos(poses[105], component, compRot);
        Vector3 rightShoulder = WorldPos(poses[161], component, compRot);
        Vector3 rightElbow = WorldPos(poses[162], component, compRot);

        if (HandPhysicsGeometry.Unit(neck - spine, out var up) &&
            HandPhysicsGeometry.Unit(rightShoulder - leftShoulder, out var lat))
        {
            lat -= up * Vector3.Dot(lat, up);
            if (HandPhysicsGeometry.Unit(lat, out lat))
            {
                Vector3 fwd = Vector3.Cross(lat, up);
                if (HandPhysicsGeometry.Unit(fwd, out fwd))
                {
                    // Two side-by-side chest/torso capsules (armored Batsuit thickness).
                    for (int s = -1; s <= 1; s += 2)
                    {
                        Vector3 a = spine + lat * (s * 6.5f) + fwd * 4.5f;
                        Vector3 b = neck - up * 6f + lat * (s * 7.0f) + fwd * 4.5f;
                        if (HandPhysicsGeometry.TryMakeCapsule(a, b, TorsoRadius, SelfOwnerId, 3, out var torsoCap))
                            _selfCapsules.Add(torsoCap);
                    }
                }
            }
        }

        // Cowl / head capsule.
        if (HandPhysicsGeometry.TryMakeCapsule(head, head + Vector3.UnitZ * 8f, HeadRadius, SelfOwnerId, 3, out var headCap))
            _selfCapsules.Add(headCap);

        // Opposite upper arm capsules (left arm blocks right hand = mask 2; right arm blocks left hand = mask 1).
        if (HandPhysicsGeometry.TryMakeCapsule(leftShoulder, leftElbow, ForearmUpperRadius + 1.0f, SelfOwnerId, 2, out var lArmCap))
            _selfCapsules.Add(lArmCap);
        if (HandPhysicsGeometry.TryMakeCapsule(rightShoulder, rightElbow, ForearmUpperRadius + 1.0f, SelfOwnerId, 1, out var rArmCap))
            _selfCapsules.Add(rArmCap);
    }

    // Batman's own body as capsules fitted to his skin mesh (tools/body_collision), moved with the live pose.
    // Falls back to the hand-made capsules when the live skeleton does not match the fitted bind pose.
    private bool BuildFittedBody(RPawnPlayerBm pawn, TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion compRot, long now)
    {
        if (pawn.Mesh is not { IsValid: true } mesh) return false;
        if (mesh.Ptr != _bodyMeshPtr)
        {
            _bodyMeshPtr = mesh.Ptr;
            _bodyBones = null;
            _bodyFit = 0;
            _bodyFitLogged = false;
        }
        if (_bodyFit == 0 || (_bodyFit < 0 && now >= _bodyRetryAt))
            CheckBodyFit(mesh, poses, now);
        if (_bodyFit <= 0 || _bodyBones == null) return false;

        var data = BatmanBodyCollisionData.Capsules;
        float scale = component.Scale;
        float ySign = _bodyMirrorY ? -1f : 1f;
        for (int i = 0; i < data.Length; ++i)
        {
            var d = data[i];
            int bone = _bodyBones[i];
            if ((d.Region == 1 && !LowerBodyContact) || (d.Region == 2 && !HeadContact) ||
                bone < 0 || bone >= poses.Count ||
                !ReadBone(poses[bone], out var t, out var q))
                continue;
            Vector3 a = component.Translation +
                Vector3.Transform((t + Vector3.Transform(new Vector3(d.Ax, d.Ay * ySign, d.Az), q)) * scale, compRot);
            Vector3 b = component.Translation +
                Vector3.Transform((t + Vector3.Transform(new Vector3(d.Bx, d.By * ySign, d.Bz), q)) * scale, compRot);
            if (HandPhysicsGeometry.TryMakeCapsule(a, b, d.Radius * scale, SelfOwnerId, d.Mask, out var capsule))
            {
                _selfCapsules.Add(capsule);
                _selfSource.Add(i);
            }
        }
        return _selfCapsules.Count > 0;
    }

    // Child-in-parent bone offsets never change with animation, so they show whether the live skeleton (and its
    // handedness) matches the bind pose the capsules were fitted in.
    private void CheckBodyFit(SkeletalMeshComponent mesh, TArray<GameObject.FBoneAtom> poses, long now)
    {
        _bodyRetryAt = now + FrameCheckRetryMs;
        var data = BatmanBodyCollisionData.Capsules;
        if (_bodyBones == null)
        {
            var bones = new int[data.Length];
            var byName = new Dictionary<string, int>();
            for (int i = 0; i < data.Length; ++i)
            {
                if (!byName.TryGetValue(data[i].Bone, out int index))
                    byName[data[i].Bone] = index = mesh.MatchRefBone(new FName(data[i].Bone));
                bones[i] = index;
            }
            _bodyBones = bones;
        }

        float error = 0f, mirrored = 0f;
        bool complete = true;
        foreach (var check in BatmanBodyCollisionData.FrameChecks)
        {
            int child = mesh.MatchRefBone(new FName(check.Child));
            int parent = mesh.MatchRefBone(new FName(check.Parent));
            if (child < 0 || parent < 0 || child >= poses.Count || parent >= poses.Count ||
                !ReadBone(poses[child], out var childPos, out _) || !ReadBone(poses[parent], out var parentPos, out var parentRot))
            {
                complete = false;
                break;
            }
            Vector3 live = Vector3.Transform(childPos - parentPos, Quaternion.Conjugate(parentRot));
            error += Vector3.Distance(live, new Vector3(check.X, check.Y, check.Z));
            mirrored += Vector3.Distance(live, new Vector3(check.X, -check.Y, check.Z));
        }
        int count = BatmanBodyCollisionData.FrameChecks.Length;
        error /= count;
        mirrored /= count;
        bool ok = complete && MathF.Min(error, mirrored) <= FrameCheckToleranceCm;
        _bodyFit = ok ? 1 : -1;
        _bodyMirrorY = ok && mirrored < error;
        if (!_bodyFitLogged || ok)
        {
            _bodyFitLogged = true;
            BmSDK.Framework.Debug.Log("AKVR body collision: " + (ok ? "fitted mesh capsules" : "hand-made capsules (skeleton mismatch)") +
                " mesh=" + (mesh.SkeletalMesh?.GetPathName() ?? "?") + " bindError=" + (complete ? error.ToString("F2") : "n/a") +
                "cm mirroredError=" + (complete ? mirrored.ToString("F2") : "n/a") + "cm mirror=" + _bodyMirrorY);
        }
    }

    private static bool ReadBone(GameObject.FBoneAtom atom, out Vector3 translation, out Quaternion rotation)
    {
        var r = atom.Rotation;
        rotation = new Quaternion(r.X, r.Y, r.Z, r.W);
        translation = atom.Translation;
        float lengthSquared = rotation.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 0.98f || lengthSquared > 1.02f ||
            !HandPhysicsGeometry.IsFinite(translation))
            return false;
        rotation = Quaternion.Normalize(rotation);
        return true;
    }

    private static Vector3 WorldPos(GameObject.FBoneAtom bone, GameObject.FBoneAtom component, Quaternion compRot) =>
        component.Translation + Vector3.Transform(bone.Translation * component.Scale, compRot);
}
