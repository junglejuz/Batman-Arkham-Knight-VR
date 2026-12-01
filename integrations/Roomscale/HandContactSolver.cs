using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using BmSDK;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace AKVRRoomscale;

// Phase 1: Physical hand collision, surface sliding, self-body contact, and hand-to-hand collision.
// Constrained wrist targets are computed before arm IK solves the limb, while keeping all existing
// systems (gadgets, Batmobile, cape grab/stun, combat, traversal, cinematics) untouched.
internal sealed class HandContactSolver
{
    internal const int SelfOwnerId = -1;
    internal const int LeftHandOwnerId = -2;
    internal const int RightHandOwnerId = -3;

    // UE3 world units (centimeters).
    private const float PalmRadius = 4.2f;
    private const float ForearmLowerRadius = 3.6f;
    private const float ForearmUpperRadius = 4.5f;
    private const float TeleportThreshold = 85f;
    private const float SlideGain = 0.88f;
    private const float StaticFrictionStepCm = 0.08f;
    private const float MaxOffsetCm = 32f;
    private const long TouchWindowMs = 95;
    private const int MaxPlanesPerHand = 12;
    private const long StaticProbeMemoryMs = 45;

    private static readonly Vector3 PalmTraceExtent = new(4.0f, 4.0f, 2.4f);
    private static readonly Vector3 ProbeTraceExtent = new(0.6f, 0.6f, 0.6f);
    private const float MaxPalmAlignRad = 28f * (MathF.PI / 180f);
    private const float PropPushMaxMass = 40f;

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
        public HandPhysicsGeometry.OneEuroFilter3 OffsetFilter;
        public readonly List<HandPhysicsGeometry.SurfacePlane> Planes = new(MaxPlanesPerHand);
        public readonly List<HandPhysicsGeometry.Capsule> HandCapsules = new(18);

        public bool IsTouching(long now) => now < TouchUntil;
        public bool IsOnWorld(long now) => now < WorldTouchUntil;
    }

    private readonly HandState[] _hands = [new(), new()];
    private readonly List<HandPhysicsGeometry.Capsule> _selfCapsules = new(6);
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
        h.OffsetFilter.Reset(Vector3.Zero);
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

        BuildSelfCapsules(poses, component, componentRot);
    }

    // Resolve one hand against world geometry, dynamic props, nearby characters, self-body, and opposite hand.
    // `desiredPos` and `desiredWorldRot` are in WORLD SPACE.
    // Returns true if the desired wrist pose was modified.
    internal bool ResolveHand(int side, RPawnPlayerBm pawn, Vector3 shoulder, Vector3 elbow,
        ref Vector3 desiredPos, ref Quaternion desiredWorldRot,
        Vector3 palmFacingLocal, Vector3 palmForwardLocal, bool allowSelfBody, long now)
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

        if (!h.Active || Vector3.DistanceSquared(h.ConstrainedPos, desiredPos) > TeleportThreshold * TeleportThreshold)
        {
            h.ConstrainedPos = desiredPos;
            h.LastDesiredPos = desiredPos;
            h.ConstrainedRot = desiredWorldRot;
            h.AlignOffset = Quaternion.Identity;
            h.Velocity = Vector3.Zero;
            h.Offset = Vector3.Zero;
            h.Settle = 1f;
            h.Active = true;
            ResetFingerProbes(side);
            ++h.FingerContactEpoch;
            h.OffsetFilter.Reset(Vector3.Zero);
            UpdateHandCapsules(side, h, palmForwardLocal);
            return false;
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
                    stepDelta = ctrlTangent * ((ctrlTangentLen - StaticFrictionStepCm) / ctrlTangentLen * SlideGain);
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
        h.LastAskSpeed = askSpeed;

        Vector3 candidate = h.ConstrainedPos + stepDelta;
        bool hitAny = false;
        bool hitWorld = false;
        Vector3 accumulatedNormal = Vector3.Zero;

        // 1. World & dynamic prop swept trace (only when actually moving, or verifying contact if resting).
        Vector3 handSpeedEst = controllerStep / dt;
        if (stepDelta.LengthSquared() > 1e-5f)
        {
            if (SweepWorld(pawn, h.ConstrainedPos, ref candidate, handSpeedEst, out var worldNormal))
            {
                hitAny = true;
                hitWorld = true;
                accumulatedNormal += worldNormal;
            }
        }
        else if (wasTouching && h.ContactNormal.LengthSquared() > 0.5f)
        {
            // Confirm surface is still present right behind the resting palm without moving the wrist.
            Vector3 checkEnd = h.ConstrainedPos - h.ContactNormal * 1.5f;
            Actor? stillHit = pawn.Trace(out _, out var hitNorm, checkEnd, h.ConstrainedPos,
                BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, PalmTraceExtent, out _, 0);
            if (stillHit != null && stillHit.IsValid && stillHit.Ptr != pawn.Ptr && HandPhysicsGeometry.Unit(hitNorm, out var n))
            {
                hitAny = true;
                hitWorld = true;
                accumulatedNormal += n;
            }
        }

        // 2. Self-body capsules (torso, cowl/head, opposite upper arm).
        byte sideBit = (byte)(1 << side);
        if (allowSelfBody)
        {
            for (int i = 0; i < _selfCapsules.Count; ++i)
            {
                var cap = _selfCapsules[i];
                if ((cap.SideMask & sideBit) == 0) continue;
                var contact = HandPhysicsGeometry.SphereVsCapsule(candidate, PalmRadius, cap);
                if (contact.Hit && contact.Depth > 0.05f)
                {
                    candidate += contact.PushOutNormal * contact.Depth;
                    hitAny = true;
                    accumulatedNormal += contact.PushOutNormal;
                }
            }
        }

        // 3. Nearby character (NPC) capsules.
        for (int i = 0; i < _characterCapsules.Count; ++i)
        {
            var cap = _characterCapsules[i];
            var contact = HandPhysicsGeometry.SphereVsCapsule(candidate, PalmRadius, cap);
            if (contact.Hit && contact.Depth > 0.05f)
            {
                candidate += contact.PushOutNormal * contact.Depth;
                hitAny = true;
                accumulatedNormal += contact.PushOutNormal;
            }
        }

        // 4. Opposite hand palm & forearm capsules (resolved inline with damped separation to avoid ping-pong).
        var other = _hands[1 - side];
        if (other.Active && other.HandCapsules.Count > 0)
        {
            int otherBase = Math.Min(other.HandCapsules.Count, 2);
            for (int i = 0; i < otherBase; ++i)
            {
                var contact = HandPhysicsGeometry.SphereVsCapsule(candidate, PalmRadius, other.HandCapsules[i]);
                if (contact.Hit && contact.Depth > 0.05f)
                {
                    candidate += contact.PushOutNormal * (contact.Depth * 0.5f);
                    hitAny = true;
                    accumulatedNormal += contact.PushOutNormal;
                }
            }
        }

        // Clamp maximum lag offset so an arm caught on a corner cannot stretch indefinitely.
        Vector3 rawOffset = candidate - desiredPos;
        float offsetLen = rawOffset.Length();
        if (offsetLen > MaxOffsetCm)
            rawOffset *= MaxOffsetCm / offsetLen;

        // Apply 1-Euro smoothing to the offset (rock-steady when resting/sliding on a surface, zero lag in free air).
        Vector3 filteredOffset = rawOffset.LengthSquared() < 0.01f && h.Offset.LengthSquared() < 0.01f
            ? Vector3.Zero
            : h.OffsetFilter.Filter(rawOffset, dt, minCutoff: hitAny ? 1.8f : 6.0f, beta: 0.04f);

        Vector3 finalPos = desiredPos + filteredOffset;

        // If resting on a surface with static friction (zero step), hold exact planted position.
        if (hitAny && stepDelta.LengthSquared() < 1e-5f)
            finalPos = Vector3.Lerp(h.ConstrainedPos, candidate, 0.20f);

        h.Velocity = (finalPos - h.ConstrainedPos) / dt;
        h.ConstrainedPos = finalPos;
        h.Offset = finalPos - desiredPos;

        if (hitAny)
        {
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

        // Gentle surface-normal palm alignment: when pressing palm-first onto a wall, table, or ledge,
        // smoothly rotate the wrist up to 28 deg so the palm and fingers lay flush against the surface.
        Quaternion targetAlign = Quaternion.Identity;
        if (h.IsOnWorld(now) && h.ContactNormal.LengthSquared() > 0.5f && palmFacingLocal.LengthSquared() > 0.25f)
        {
            Vector3 palmFacingWorld = Vector3.Transform(palmFacingLocal, desiredWorldRot);
            if (HandPhysicsGeometry.Unit(palmFacingWorld, out palmFacingWorld))
            {
                Vector3 targetDir = -h.ContactNormal;
                float alignDot = Vector3.Dot(palmFacingWorld, targetDir);
                if (alignDot > 0.50f && alignDot < 0.9995f)
                {
                    Vector3 cross = Vector3.Cross(palmFacingWorld, targetDir);
                    if (HandPhysicsGeometry.Unit(cross, out var axis))
                    {
                        float angle = MathF.Acos(Math.Clamp(alignDot, -1f, 1f));
                        float clampedAngle = MathF.Min(angle * 0.85f, MaxPalmAlignRad);
                        targetAlign = Quaternion.CreateFromAxisAngle(axis, clampedAngle);
                    }
                }
            }
        }
        float rotAlpha = 1f - MathF.Exp(-dt / (targetAlign == Quaternion.Identity ? 0.080f : 0.055f));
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

    // Resolve symmetric hand-to-hand collision after both hands have resolved world/body contacts.
    internal bool ResolveHandToHand(ref Vector3 leftPos, ref Vector3 rightPos, bool leftActive, bool rightActive, long now)
    {
        if (_disabled || !leftActive || !rightActive) return false;
        var lh = _hands[0];
        var rh = _hands[1];
        if (!lh.Active || !rh.Active) return false;

        // Palm-to-palm and palm-to-opposite-forearm separation with predictive clearance.
        Vector3 diff = leftPos - rightPos;
        float distSq = diff.LengthSquared();
        float minDist = PalmRadius * 2.0f;
        bool moved = false;

        if (distSq < minDist * minDist && distSq > 1e-4f)
        {
            float dist = MathF.Sqrt(distSq);
            Vector3 normal = diff / dist;
            float push = (minDist - dist) * 0.5f;
            leftPos += normal * push;
            rightPos -= normal * push;
            lh.ConstrainedPos = leftPos;
            rh.ConstrainedPos = rightPos;
            lh.Offset = leftPos - lh.DesiredPos;
            rh.Offset = rightPos - rh.DesiredPos;
            lh.TouchUntil = rh.TouchUntil = now + TouchWindowMs;
            lh.ContactNormal = normal;
            rh.ContactNormal = -normal;
            moved = true;
        }

        // Check left palm against right forearm and right palm against left forearm.
        if (HandPhysicsGeometry.IsFinite(rh.ElbowPos) &&
            HandPhysicsGeometry.TryMakeCapsule(rh.ElbowPos, rightPos, ForearmLowerRadius, RightHandOwnerId, 1, out var rightForearm))
        {
            var c = HandPhysicsGeometry.SphereVsCapsule(leftPos, PalmRadius, rightForearm);
            if (c.Hit && c.Depth > 0.05f)
            {
                leftPos += c.PushOutNormal * c.Depth;
                lh.ConstrainedPos = leftPos;
                lh.Offset = leftPos - lh.DesiredPos;
                lh.TouchUntil = now + TouchWindowMs;
                lh.ContactNormal = c.PushOutNormal;
                moved = true;
            }
        }
        if (HandPhysicsGeometry.IsFinite(lh.ElbowPos) &&
            HandPhysicsGeometry.TryMakeCapsule(lh.ElbowPos, leftPos, ForearmLowerRadius, LeftHandOwnerId, 2, out var leftForearm))
        {
            var c = HandPhysicsGeometry.SphereVsCapsule(rightPos, PalmRadius, leftForearm);
            if (c.Hit && c.Depth > 0.05f)
            {
                rightPos += c.PushOutNormal * c.Depth;
                rh.ConstrainedPos = rightPos;
                rh.Offset = rightPos - rh.DesiredPos;
                rh.TouchUntil = now + TouchWindowMs;
                rh.ContactNormal = c.PushOutNormal;
                moved = true;
            }
        }

        if (moved)
        {
            UpdateHandCapsules(0, lh);
            UpdateHandCapsules(1, rh);
        }
        return moved;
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
                BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, PalmTraceExtent, out var hitInfo, 0);

            if (hit == null || !hit.IsValid || hit.Ptr == pawn.Ptr || !HandPhysicsGeometry.Unit(hitNorm, out var n))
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
        if (hit is { IsValid: true } && hit.Ptr != pawn.Ptr && HandPhysicsGeometry.Unit(normal, out var n) &&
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

    private void UpdateHandCapsules(int side, HandState h, Vector3 palmForwardLocal = default)
    {
        int owner = side == 0 ? LeftHandOwnerId : RightHandOwnerId;
        byte otherMask = (byte)(side == 0 ? 2 : 1);
        Vector3 palmDir = palmForwardLocal.LengthSquared() > 0.25f
            ? Vector3.Transform(palmForwardLocal, h.ConstrainedRot)
            : Vector3.Transform(side == 0 ? Vector3.UnitX : -Vector3.UnitX, h.ConstrainedRot);
        Vector3 palmEnd = h.ConstrainedPos + palmDir * 7.5f;

        if (h.HandCapsules.Count == 0)
        {
            h.HandCapsules.Add(new HandPhysicsGeometry.Capsule(h.ConstrainedPos, palmEnd, PalmRadius, owner, otherMask));
            Vector3 foreStart = HandPhysicsGeometry.IsFinite(h.ElbowPos) ? h.ElbowPos : h.ConstrainedPos - palmDir * 24f;
            h.HandCapsules.Add(new HandPhysicsGeometry.Capsule(foreStart, h.ConstrainedPos, ForearmLowerRadius, owner, otherMask));
        }
        else
        {
            h.HandCapsules[0] = new HandPhysicsGeometry.Capsule(h.ConstrainedPos, palmEnd, PalmRadius, owner, otherMask);
            Vector3 foreStart = HandPhysicsGeometry.IsFinite(h.ElbowPos) ? h.ElbowPos : h.ConstrainedPos - palmDir * 24f;
            if (h.HandCapsules.Count > 1)
                h.HandCapsules[1] = new HandPhysicsGeometry.Capsule(foreStart, h.ConstrainedPos, ForearmLowerRadius, owner, otherMask);
        }
    }

    private void BuildSelfCapsules(TArray<GameObject.FBoneAtom> poses, GameObject.FBoneAtom component, Quaternion compRot)
    {
        _selfCapsules.Clear();
        if (poses.Stride != 32 || poses.Count < 170) return;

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
                        if (HandPhysicsGeometry.TryMakeCapsule(a, b, 11.5f, SelfOwnerId, 3, out var torsoCap))
                            _selfCapsules.Add(torsoCap);
                    }
                }
            }
        }

        // Cowl / head capsule.
        if (HandPhysicsGeometry.TryMakeCapsule(head, head + Vector3.UnitZ * 8f, 10.5f, SelfOwnerId, 3, out var headCap))
            _selfCapsules.Add(headCap);

        // Opposite upper arm capsules (left arm blocks right hand = mask 2; right arm blocks left hand = mask 1).
        if (HandPhysicsGeometry.TryMakeCapsule(leftShoulder, leftElbow, ForearmUpperRadius + 1.0f, SelfOwnerId, 2, out var lArmCap))
            _selfCapsules.Add(lArmCap);
        if (HandPhysicsGeometry.TryMakeCapsule(rightShoulder, rightElbow, ForearmUpperRadius + 1.0f, SelfOwnerId, 1, out var rArmCap))
            _selfCapsules.Add(rArmCap);
    }

    private static Vector3 WorldPos(GameObject.FBoneAtom bone, GameObject.FBoneAtom component, Quaternion compRot) =>
        component.Translation + Vector3.Transform(bone.Translation * component.Scale, compRot);
}
