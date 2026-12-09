using System;
using System.Numerics;

namespace AKVRRoomscale;

// Inputs are in ladder-local world units, except TrackingPosition, which uses
// the fixed tracking frame. Only verified rung geometry should be passed in.
internal sealed class LadderGripMotion
{
    internal readonly record struct Rung(Vector3 Start, Vector3 End, float Radius, float DepthRadius = 0, bool IsRail = false);
    internal readonly record struct Hand(bool Tracked, bool Squeezed, Vector3 Palm, Vector3 TrackingPosition);
    internal readonly record struct Frame(float Travel, bool ReleasedLastGrip, float MountBlend, float SideTravel = 0f, float DepthTravel = 0f);

    internal const float MountBlendSeconds = 0.14f;
    internal const float PullGain = 1f;
    internal static float LegPhase(float travel)
    {
        float cycles = travel / 85.4f; // Two stock rung intervals.
        return cycles - MathF.Floor(cycles);
    }

    internal readonly record struct FootStep(Vector3 Ankle, float Planted);

    internal static FootStep StepFoot(ReadOnlySpan<Rung> rungs, Vector3 entry, Vector3 bootOffset,
        int firstRung, int direction, bool leading, float distance)
    {
        float spacing = (rungs[^1].Start.Z - rungs[0].Start.Z) / (rungs.Length - 1);
        float stride = distance / spacing;
        float firstStart = leading ? 0f : .46f;
        if (stride <= firstStart) return new FootStep(entry, 1f);

        // Let go of the low rung sooner. The support boot is already planted
        // before the lead boot lifts a second time.
        const float swingDuration = .72f;
        float secondStart = leading ? 1.24f : 2.24f;
        int cycle = stride < secondStart ? 0 : 1 + (int)MathF.Floor((stride - secondStart) / 2f);
        int first = firstRung + (leading ? 0 : direction);
        int destination = Math.Clamp(first + direction * 2 * cycle, 0, rungs.Length - 1);
        Vector3 end = RungAnkle(rungs[destination], bootOffset);
        Vector3 start = cycle == 0 ? entry :
            RungAnkle(rungs[Math.Clamp(first + direction * 2 * (cycle - 1), 0, rungs.Length - 1)], bootOffset);
        if (start == end) return new FootStep(end, 1f);

        // Start the mount on the first pull. Later swings begin while the other
        // boot is still on a rung, and spend the rest of the stride planted.
        float startStride = cycle == 0 ? firstStart : secondStart + 2f * (cycle - 1);
        float duration = cycle == 0 ? (leading ? .42f : .54f) : swingDuration;
        float t = Math.Clamp((stride - startStride) / duration, 0f, 1f);
        float eased = t * t * (3f - 2f * t);
        // Lift the boot before moving it toward the rung. The path clears the
        // rung face in either direction, then settles vertically onto contact.
        float reach = Math.Clamp((t - .2f) / .65f, 0f, 1f);
        reach *= reach * (3f - 2f * reach);
        float arch = 4f * t * (1f - t);
        Vector3 ankle = Vector3.Lerp(start, end, reach);
        ankle.Y += MathF.CopySign(6f * arch, bootOffset.Y);
        ankle.Z = float.Lerp(start.Z, end.Z, eased) + (cycle == 0 ? 16f : 12f) * arch;
        return new FootStep(ankle, 1f - 4f * t * (1f - t));
    }

    private static Vector3 RungAnkle(Rung rung, Vector3 offset) =>
        new(Math.Clamp(offset.X, rung.Start.X + 4f, rung.End.X - 4f),
            rung.Start.Y + offset.Y, rung.Start.Z + rung.Radius + offset.Z);

    internal static Vector3 BottomMountOffset(Vector3 local, float standOff, float side)
    {
        float inward = Math.Clamp(MathF.Abs(local.Y) - standOff, 0f, 12f);
        return new Vector3(0f, -side * inward, 0f);
    }

    internal static float BottomMountBlend(float timedBlend, float acceptedClimb, float previousBlend) =>
        MathF.Max(previousBlend, MathF.Min(timedBlend, Math.Clamp(acceptedClimb / 12f, 0f, 1f)));

    internal const float SideLimit = 28f;
    internal static float SideStep(float position, float pull) => PlanarStep(position, pull, -42f, 42f);

    internal static float PlanarStep(float position, float pull, float minimum, float maximum) =>
        Math.Clamp(position + Math.Clamp(pull, -12f, 12f), Math.Min(minimum, position), Math.Max(maximum, position))
        - position;

    internal static Vector3 ShoulderSupport(Vector3 reach, float armLength)
    {
        Vector3 horizontal = new(reach.X, reach.Y, 0f);
        float distance = horizontal.Length();
        if (!(distance > .01f) || !float.IsFinite(reach.Z)) return default;
        float allowance = armLength + 2f;
        float supportedDistance = MathF.Sqrt(MathF.Max(0f, allowance * allowance - reach.Z * reach.Z));
        return horizontal * (Math.Clamp(distance - supportedDistance, 0f, 14f) / distance);
    }

    internal static bool BottomExit(ref float descent, float pull, bool atBottom)
    {
        if (!atBottom || pull > 0)
            descent = 0;
        else
            descent -= pull;
        return descent >= 6;
    }

    // The target belongs to the hold. Native movement between updates can
    // change the pawn's position without changing the player's requested height.
    internal struct ClimbHeight
    {
        public float Target { get; private set; }
        public float Start { get; private set; }
        private bool _leftMountHeight;

        public void Begin(float height)
        {
            Start = height;
            Target = height;
            _leftMountHeight = false;
        }

        public float Request(float current, float pull, float bottom, float top)
        {
            _leftMountHeight |= current > Start + 3;
            float minimum = !_leftMountHeight && Start <= bottom + 8 ? Start : Math.Min(bottom, Start);
            Target = Math.Clamp(Target + pull * PullGain, minimum, Math.Max(top, Start));
            return Math.Clamp(Target - current, -12, 12);
        }

        public void Rebase(float actual) => Target = actual;

        public void Accept(float current, float requested, float actual)
        {
            if (MathF.Abs(requested - actual) > .05f)
                Target = current + actual;
        }
    }

    // Measured from the cross-rail triangles of the Startup.upk LOD0 meshes.
    // ActorX mirrors Y on export. These coordinates use Unreal's local axes.
    private static readonly Rung[] Ladder384 = BuildRungs(
        [21.36f, 64.18f, 106.91f, 149.44f, 192, 234.88f, 277.38f, 320, 362.75f]);
    private static readonly Rung[] Ladder512 = BuildRungs(
        [21.36f, 64.18f, 106.91f, 149.44f, 192, 234.88f, 277.38f, 320, 362.75f, 405, 447.63f, 490.25f]);
    private static readonly Rung[] Grips384 = AddRails(Ladder384, 385);
    private static readonly Rung[] Grips512 = AddRails(Ladder512, 510);

    public static ReadOnlySpan<Rung> GetStockGrips(string meshName) => meshName switch
    {
        "GAMEPLAY_Ladder_384_Mesh_Ref" => Grips384,
        "GAMEPLAY_Ladder_512_Mesh_Ref" => Grips512,
        _ => [],
    };

    private static Rung[] AddRails(Rung[] rungs, float top) =>
        [.. rungs, new(new(-29.9f, -.1f, 0), new(-29.9f, -.1f, top), 3.4f, 5.56f, true),
            new(new(29.9f, -.1f, 0), new(29.9f, -.1f, top), 3.4f, 5.56f, true)];

    public static ReadOnlySpan<Rung> GetStockRungs(string meshName) => meshName switch
    {
        "GAMEPLAY_Ladder_384_Mesh_Ref" => Ladder384,
        "GAMEPLAY_Ladder_512_Mesh_Ref" => Ladder512,
        _ => [],
    };

    private static Rung[] BuildRungs(ReadOnlySpan<float> heights)
    {
        var rungs = new Rung[heights.Length];
        for (int i = 0; i < heights.Length; i++)
        {
            // Keep the palm's center inside the rail junctions. The rung
            // itself is about 7.5 cm deep and 4 cm tall.
            rungs[i] = new Rung(new(-25, -.04f, heights[i]), new(25, -.04f, heights[i]), 2.1f, 3.75f);
        }
        return rungs;
    }

    private struct Grip
    {
        public bool Held;
        public bool WasSqueezed;
        public Vector3 Anchor;
        public Rung Surface;
        public bool TrackingInterrupted;
        public float MissingSeconds;
        public float ReachSeconds;
    }

    private readonly Grip[] _hands = new Grip[2];
    private int _driver = -1;
    private Vector3 _previousTrackingPosition;
    private float _mountElapsed;

    public bool TryGetAnchor(int side, out Vector3 anchor)
    {
        anchor = _hands[side].Anchor;
        return _hands[side].Held;
    }

    public bool TryGetContact(int side, out Vector3 anchor, out Rung surface)
    {
        surface = _hands[side].Surface;
        return TryGetAnchor(side, out anchor);
    }

    public void BeginGrip(int side, Vector3 anchor, Vector3 trackingPosition, Rung surface = default)
    {
        Reset();
        _hands[side] = new Grip { Held = true, WasSqueezed = true, Anchor = anchor, Surface = surface };
        _driver = side;
        _previousTrackingPosition = trackingPosition;
    }

    public void Reset()
    {
        Array.Clear(_hands);
        _driver = -1;
        _mountElapsed = 0;
    }

    public void InterruptTracking()
    {
        for (int side = 0; side < _hands.Length; side++)
        {
            ref var grip = ref _hands[side];
            grip.TrackingInterrupted = true;
            grip.WasSqueezed = true;
            grip.MissingSeconds = 0;
            grip.ReachSeconds = 0;
        }
    }

    // canReach may test the world segment for occlusion and native eligibility.
    public Frame Update(in Hand left, in Hand right, ReadOnlySpan<Rung> rungs,
        Vector3 upInTrackingSpace, float unitsPerTrackingUnit, float contactSlop, float deltaSeconds,
        Func<int, Vector3, Vector3, bool> canReach, float extraDepth = 0, Vector3 acrossInTrackingSpace = default, Vector3 outwardInTrackingSpace = default)
    {
        int previousDriver = _driver;
        float elapsed = float.IsFinite(deltaSeconds) ? Math.Max(deltaSeconds, 0) : 0;
        UpdateHand(0, left, rungs, contactSlop, extraDepth, elapsed, previousDriver >= 0, canReach);
        UpdateHand(1, right, rungs, contactSlop, extraDepth, elapsed, previousDriver >= 0, canReach);

        if (_driver < 0)
        {
            _mountElapsed = 0;
            return new Frame(0, previousDriver >= 0, 0);
        }

        var sample = _driver == 0 ? left : right;
        ref var active = ref _hands[_driver];
        float t = _mountElapsed / MountBlendSeconds;
        if (active.MissingSeconds > 0 || !sample.Tracked || !IsFinite(sample.TrackingPosition))
            return new Frame(0, false, t * t * (3 - 2 * t));

        var delta = sample.TrackingPosition - _previousTrackingPosition;
        _previousTrackingPosition = sample.TrackingPosition;
        if (previousDriver >= 0 && float.IsFinite(deltaSeconds))
            _mountElapsed = Math.Clamp(_mountElapsed + deltaSeconds, 0, MountBlendSeconds);

        // The caller blends the pawn from its captured start to the native
        // ladder stance using swept movement. Apply pull travel independently
        // so slowing the mount animation cannot swallow the first pull.
        t = _mountElapsed / MountBlendSeconds;
        float mountBlend = t * t * (3 - 2 * t);
        bool continuous = _driver == previousDriver && !active.TrackingInterrupted;
        float travel = continuous ? -Vector3.Dot(delta, upInTrackingSpace) * unitsPerTrackingUnit : 0f;
        float sideTravel = continuous ? -Vector3.Dot(delta, acrossInTrackingSpace) * unitsPerTrackingUnit : 0f;
        active.TrackingInterrupted = false;
        float depthTravel = continuous ? -Vector3.Dot(delta, outwardInTrackingSpace) * unitsPerTrackingUnit : 0f;
        return new Frame(travel, false, mountBlend, sideTravel, depthTravel);
    }

    private void UpdateHand(int side, in Hand hand, ReadOnlySpan<Rung> rungs, float contactSlop, float extraDepth,
        float elapsed, bool otherHoldAvailable,
        Func<int, Vector3, Vector3, bool> canReach)
    {
        ref var grip = ref _hands[side];
        bool tracked = hand.Tracked && IsFinite(hand.TrackingPosition) && IsFinite(hand.Palm);
        bool pressed = tracked && hand.Squeezed && !grip.WasSqueezed;
        // An invalid sample cannot establish that the user let go.
        grip.WasSqueezed = !tracked || hand.Squeezed;
        if (grip.Held && !tracked)
        {
            grip.TrackingInterrupted = true;
            grip.MissingSeconds += elapsed;
            if (grip.MissingSeconds < .10f)
                return;
        }
        grip.MissingSeconds = 0;
        if (grip.Held && (!tracked || !hand.Squeezed))
        {
            grip.Held = false;
            if (_driver == side)
                _driver = _hands[1 - side].Held ? 1 - side : -1;
        }

        // A hand reaching for the next rung can close slightly before contact.
        // Only allow this during an existing hold and require a fresh squeeze.
        if (pressed)
            grip.ReachSeconds = otherHoldAvailable ? .18f : 0;
        else
            grip.ReachSeconds = tracked && hand.Squeezed ? Math.Max(grip.ReachSeconds - elapsed, 0) : 0;
        if (grip.Held || (!pressed && grip.ReachSeconds <= 0))
            return;

        float nearest = float.PositiveInfinity;
        foreach (var rung in rungs)
        {
            if (!TryContact(rung, hand.Palm, contactSlop, out var anchor, extraDepth))
                continue;
            float distance = Vector3.DistanceSquared(hand.Palm, anchor);
            if (distance >= nearest || !canReach(side, hand.Palm, anchor))
                continue;

            nearest = distance;
            grip.Anchor = anchor;
            grip.Surface = rung;
            grip.Held = true;
            grip.TrackingInterrupted = false;
            grip.ReachSeconds = 0;
        }

        if (grip.Held)
            _driver = side;
    }

    public static bool TryContact(in Rung rung, Vector3 palm, float slop, out Vector3 anchor, float extraDepth = 0)
    {
        anchor = default;
        Vector3 along = rung.End - rung.Start;
        float lengthSquared = along.LengthSquared();
        if (!(rung.Radius > 0) || !(lengthSquared > 0))
            return false;
        float fraction = Vector3.Dot(palm - rung.Start, along) / lengthSquared;
        if (!(fraction >= 0 && fraction <= 1))
            return false;
        anchor = rung.Start + along * fraction;
        Vector3 offset = palm - anchor;
        if (rung.IsRail)
            return MathF.Abs(offset.X) <= rung.Radius + slop &&
                MathF.Abs(offset.Y) <= rung.DepthRadius + slop + extraDepth;
        return MathF.Abs(offset.Z) <= rung.Radius + slop &&
            new Vector2(offset.X, offset.Y).Length() <=
                (rung.DepthRadius > 0 ? rung.DepthRadius : rung.Radius) + slop + extraDepth;
    }

    internal static bool TryPalmRotation(Vector3 localNormal, Vector3 localForward,
        Vector3 worldNormal, Vector3 worldForward, out Quaternion rotation)
    {
        rotation = Quaternion.Identity;
        if (!TryPalmBasis(localNormal, localForward, out var local) ||
            !TryPalmBasis(worldNormal, worldForward, out var world))
            return false;
        rotation = Quaternion.Normalize(world * Quaternion.Conjugate(local));
        return true;
    }

    internal static Vector3 AlignContactAlong(Rung surface, Vector3 grabbed, Vector3 displayedPalm)
    {
        Vector3 segment = surface.End - surface.Start;
        float length = segment.Length();
        if (!(length > .01f) || !IsFinite(displayedPalm)) return grabbed;
        Vector3 axis = segment / length;
        float at = Vector3.Dot(grabbed - surface.Start, axis);
        float adjust = Math.Clamp(Vector3.Dot(displayedPalm - grabbed, axis), -12f, 12f);
        return surface.Start + axis * Math.Clamp(at + adjust, 0f, length);
    }

    internal static Quaternion RailWristRotation(Quaternion entry, Vector3 localNormal,
        Vector3 localForward, Vector3 towardRail)
    {
        // Swing the palm toward the contact without rolling the fingers to a
        // chosen side of a vertical bar. Both thumb orientations are valid.
        Vector3 normal = Vector3.Normalize(Vector3.Transform(localNormal, entry));
        float dot = Math.Clamp(Vector3.Dot(normal, towardRail), -1f, 1f);
        Vector3 axis = Vector3.Cross(normal, towardRail);
        if (axis.LengthSquared() < .0001f)
        {
            if (dot > 0f) return entry;
            Vector3 forward = Vector3.Transform(localForward, entry);
            axis = Vector3.Cross(normal, forward);
            if (axis.LengthSquared() < .0001f) return entry;
        }
        const float maxSwing = 65f * (MathF.PI / 180f);
        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis),
            MathF.Min(MathF.Acos(dot), maxSwing)) * entry);
    }

    internal static Quaternion TuneWrist(Quaternion pose, Vector3 palmNormal, Vector3 fingers, Vector3 degrees)
    {
        if (degrees == Vector3.Zero || !TryPalmBasis(palmNormal, fingers, out var basis)) return pose;
        const float radians = MathF.PI / 180f;
        // In the hand basis, X is finger-forward and Z is the palm normal.
        Quaternion correction = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees.Y * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees.X * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, degrees.Z * radians);
        return Quaternion.Normalize(pose * basis * correction * Quaternion.Conjugate(basis));
    }

    internal static Vector3 WristAtPalm(Vector3 palm, Vector3 palmCenterLocal, Quaternion rotation) =>
        palm - Vector3.Transform(palmCenterLocal, rotation);

    private static bool TryPalmBasis(Vector3 normal, Vector3 forward, out Quaternion basis)
    {
        basis = Quaternion.Identity;
        if (!IsFinite(normal) || !IsFinite(forward) || normal.LengthSquared() < .25f)
            return false;
        normal = Vector3.Normalize(normal);
        forward -= Vector3.Dot(forward, normal) * normal;
        if (forward.LengthSquared() < .25f)
            return false;
        forward = Vector3.Normalize(forward);
        Vector3 side = Vector3.Cross(normal, forward);
        basis = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            forward.X, forward.Y, forward.Z, 0, side.X, side.Y, side.Z, 0,
            normal.X, normal.Y, normal.Z, 0, 0, 0, 0, 1));
        return true;
    }

    private static bool IsFinite(Vector3 vector) =>
        float.IsFinite(vector.X) && float.IsFinite(vector.Y) && float.IsFinite(vector.Z);
}
