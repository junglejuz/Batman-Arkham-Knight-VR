using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

internal sealed class ManualLadder
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadGrip(uint side, out float height, out float squeeze, out uint generation);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ObserveView(nint pawn, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ObserveMovement(int held);
    internal ObserveMovement? PublishMovement { get; set; }
    internal const int ViewFlag = 256;
    internal ObserveView? PublishView { get; set; }

    private readonly LadderGripMotion _motion = new();
    private readonly bool[] _squeezed = new bool[2];
    private readonly bool[] _approachSqueeze = new bool[2];
    private readonly long[] _latchedAt = new long[2];
    private readonly uint[] _generation = new uint[2];
    private readonly Func<int, Vector3, Vector3, bool> _canReach;
    private RLadder? _ladder;
    private BmSDK.BmGame.RPawnPlayer? _pawn;
    private RPlayerController? _directController;
    private static nint s_directPawn;
    private static ManualLadder? s_activeHold;
    private long _nextTravelLog;
    private long _nextCameraCorrectionLog;
    private long _lastPawnTick;
    private long _lastLateTick;
    private int _ownerThread;
    private float _pendingPull;
    private float _pendingBlend;
    private float _bottomDescent;
    internal float LegTravel { get; private set; }
    internal ReadOnlySpan<LadderGripMotion.Rung> FootRungs => LadderGripMotion.GetStockRungs(_meshName);
    internal Matrix4x4 LadderToWorld => _matrix;
    internal Matrix4x4 WorldToLadder => _inverse;
    internal float LadderSide => _ladderSide;
    private readonly Vector3[] _gripWristPositions = new Vector3[2];
    private readonly Quaternion[] _gripWristRotations = new Quaternion[2];
    private readonly Vector3[] _gripEntryPositions = new Vector3[2];
    private readonly Quaternion[] _gripEntryRotations = new Quaternion[2];
    private readonly long[] _gripEntryLatch = new long[2];
    private readonly bool[] _gripWristsValid = new bool[2];
    private float _lastSettledHeight;
    private bool _hasSettledHeight;
    private SkeletalMeshComponent? _discardMesh;
    private bool _discardBeforeHold;
    private bool _scriptTickSpecialBeforeHold;
    private bool _enabledTickSpecial;
    private float _scriptTickEnd = float.NaN;
    private float _cameraHeight = float.NaN;
    private const float RungSlop = 4;
    private const float ApproachDepth = 12;
    private Matrix4x4 _matrix;
    private Matrix4x4 _inverse;
    private StaticMesh? _mesh;
    private string _meshName = "";
    private Vector3 _mountOffset;
    private float _previousBlend;
    private LadderGripMotion.ClimbHeight _climbHeight;
    private long _tick;
    private FName _walkingState;
    private bool _haveWalkingState;
    private float _ladderSide;
    private readonly record struct FirstGrip(RLadder Ladder, int Side, Vector3 Anchor,
        LadderGripMotion.Rung Surface, float Height, uint Generation);

    public ManualLadder() => _canReach = CanReach;

    public static bool IsHanging(RPlayerController controller, BmSDK.BmGame.RPawnPlayer pawn) =>
        controller.LastLadder is { IsValid: true } ladder &&
        ladder.UsingPlayer?.Ptr == pawn.Ptr && controller.IsInState(new FName("LadderHanging"));

    public bool OwnsHold(RPlayerController controller, BmSDK.BmGame.RPawnPlayer pawn) =>
        _directController?.Ptr == controller.Ptr && _pawn?.Ptr == pawn.Ptr;

    public bool CanWaitForRig(long now) => _directController != null && now - _tick < 250;

    internal static bool ControlsPawn(Pawn? pawn) => s_directPawn != 0 && pawn?.Ptr == s_directPawn;
    internal static bool HasDirectHold => s_directPawn != 0;
    internal static ManualLadder? ForPawn(Pawn pawn) => s_activeHold?._pawn?.Ptr == pawn.Ptr ? s_activeHold : null;

    internal void ObserveCamera(in ArmIkProbe.GripPose grip)
    {
        if (grip.CameraAnchored != 0 && float.IsFinite(grip.CameraCenter.Z))
            _cameraHeight = grip.CameraCenter.Z;
    }

    public void Reset()
    {
        if (_directController != null && _ladder is { IsValid: true } ladder && _pawn != null &&
            ladder.UsingPlayer?.Ptr == _pawn.Ptr)
            ladder.UsingPlayer = null;
        if (_directController != null && ControlsPawn(_pawn))
        {
            s_directPawn = 0;
            PublishView?.Invoke(0, 0);
        }
        if (s_activeHold == this)
        {
            s_activeHold = null;
            PublishMovement?.Invoke(0);
        }
        if (_enabledTickSpecial && _pawn is { IsValid: true } tickPawn)
            tickPawn.bScriptTickSpecial = _scriptTickSpecialBeforeHold;
        _enabledTickSpecial = false;
        RestoreRootMotion();
        _motion.Reset();
        _ladder = null;
        _pawn = null;
        _directController = null;
        _tick = 0;
        _previousBlend = 0;
        _pendingPull = _pendingBlend = _bottomDescent = 0;
        LegTravel = 0;
        Array.Clear(_gripWristsValid);
        Array.Clear(_gripEntryLatch);
        _lastPawnTick = _lastLateTick = _nextTravelLog = 0;
        _nextCameraCorrectionLog = 0;
        _ownerThread = 0;
        _hasSettledHeight = false;
        _scriptTickEnd = float.NaN;
        _cameraHeight = float.NaN;
        Array.Clear(_latchedAt);
    }

    public void Cancel()
    {
        if (_directController is { IsValid: true } controller && _pawn is { IsValid: true } pawn &&
            controller.Pawn?.Ptr == pawn.Ptr && pawn.Health > 0 && pawn.CurrentSpecialMove == null &&
            pawn.Physics == Actor.EPhysics.PHYS_None)
            Drop(controller, pawn, "hold cancelled");
        else
            Reset();
    }

    public void Update(RPlayerController controller, BmSDK.BmGame.RPawnPlayer pawn, ReadGrip reader,
        Span<ArmIkProbe.GripPose> grips, ReadOnlySpan<bool> valid, long now)
    {
        FirstGrip? first = null;
        bool direct = OwnsHold(controller, pawn);
        if (!direct && pawn.Physics == Actor.EPhysics.PHYS_Walking && pawn.CurrentSpecialMove == null)
        {
            if (!_haveWalkingState || _pawn?.Ptr != pawn.Ptr)
            {
                _walkingState = controller.GetStateName();
                _haveWalkingState = true;
            }
            if (pawn.bCollideWorld && pawn.CombatMove == null &&
                !pawn.IsGrappling && !GadgetPoseOverride.GadgetInUse())
                first = TryAttach(controller, pawn, reader, grips, valid);
        }

        RLadder? ladder = first?.Ladder ?? (direct ? _ladder : IsHanging(controller, pawn) ? controller.LastLadder : null);
        if (ladder is not { IsValid: true } ||
            ladder.LadderMesh is not { IsValid: true, StaticMesh: { IsValid: true } mesh } component ||
            pawn.CurrentSpecialMove != null || !pawn.bCollideWorld)
        {
            Cancel();
            return;
        }
        if (_mesh?.Ptr != mesh.Ptr)
        {
            _mesh = mesh;
            _meshName = mesh.Name.ToString();
        }
        var rungs = LadderGripMotion.GetStockGrips(_meshName);
        if (rungs.IsEmpty)
            return;
        if (_ladder?.Ptr != ladder.Ptr)
        {
            Reset();
            _ladder = ladder;
            _pawn = pawn;
        }
        _matrix = ReadMatrix(component.LocalToWorld);
        Vector3 up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, _matrix));
        if (!(Vector3.Dot(up, Vector3.UnitZ) >= .98f) || !Matrix4x4.Invert(_matrix, out _inverse))
        {
            Cancel();
            return;
        }

        float elapsed = _tick == 0 ? 0 : Math.Clamp((now - _tick) * .001f, 0, .05f);
        _tick = now;
        bool wasHolding = IsHolding;
        bool leftHeld = HasGrip(0);
        bool rightHeld = HasGrip(1);
        LadderGripMotion.Frame frame = default;
        if (first is { } attached)
        {
            _directController = controller;
            direct = true;
            ladder.UsingPlayer = pawn;
            if (!controller.HasScriptComponent<ManualLadderWalkHook>())
                controller.AttachScriptComponent<ManualLadderWalkHook>();
            s_directPawn = pawn.Ptr;
            _generation[attached.Side] = attached.Generation;
            _squeezed[attached.Side] = true;
            _motion.BeginGrip(attached.Side, attached.Anchor, new Vector3(0, 0, attached.Height), attached.Surface);
            PreparePawnTick(pawn);
            BmSDK.Framework.Debug.Log($"AKVR ladder attached: side={attached.Side}, mesh={_meshName}, rungZ={attached.Anchor.Z:F1}, physics={pawn.Physics}");
        }
        else
        {
            frame = _motion.Update(Sample(0, reader, grips[0], valid[0]), Sample(1, reader, grips[1], valid[1]),
                rungs, Vector3.UnitZ, 1, RungSlop, elapsed, _canReach, ApproachDepth);
        }
        if (!leftHeld && HasGrip(0)) _latchedAt[0] = now;
        if (!rightHeld && HasGrip(1)) _latchedAt[1] = now;
        if (frame.ReleasedLastGrip)
        {
            Drop(controller, pawn, "last grip released or tracking timed out");
            return;
        }
        if (!IsHolding)
            return;

        Vector3 before = pawn.Location;
        if (!wasHolding)
        {
            Vector3 local = Vector3.Transform(before, _inverse);
            _ladderSide = MathF.CopySign(1, local.Y);
            float standOff = pawn.GetCollisionRadius() + 8;
            Vector3 aligned = Vector3.Transform(new Vector3(
                Math.Clamp(local.X, -12, 12), MathF.CopySign(standOff, local.Y), local.Z), _matrix);
            _mountOffset = aligned - before;
            _mountOffset -= up * Vector3.Dot(_mountOffset, up);
            _previousBlend = 0;
            _climbHeight.Begin(Vector3.Dot(before - _matrix.Translation, up));
            _lastPawnTick = now;
            _ownerThread = Environment.CurrentManagedThreadId;
            if (!pawn.HasScriptComponent<ManualLadderPawnTick>())
                pawn.AttachScriptComponent<ManualLadderPawnTick>();
            s_activeHold = this;
            // Discard locomotion axes sampled before this grip acquired the ladder.
            controller.ResetPlayerMovementInput();
            if (direct)
            {
                if (!pawn.HasScriptComponent<ManualLadderLateTick>())
                    pawn.AttachScriptComponent<ManualLadderLateTick>();
                _scriptTickSpecialBeforeHold = pawn.bScriptTickSpecial;
                _enabledTickSpecial = true;
                pawn.bScriptTickSpecial = true;
                if (controller.PlayerCamera is R3rdPersonCamera { IsValid: true } camera &&
                    !camera.HasScriptComponent<ManualLadderCameraTick>())
                    camera.AttachScriptComponent<ManualLadderCameraTick>();
            }
        }

        if (now - _lastPawnTick > 250)
        {
            Drop(controller, pawn, "pawn tick unavailable");
            return;
        }
        PublishMovement?.Invoke(1);
        _pendingPull += frame.Travel;
        _pendingBlend = frame.MountBlend;
    }

    internal void PreparePawnTick(BmSDK.BmGame.RPawnPlayer pawn)
    {
        if (_directController == null || !IsHolding || pawn.CurrentSpecialMove != null ||
            pawn.Health <= 0 || _directController.bCinematicMode)
            return;

        // Keep the standing capsule-relative eye and torso anchors.
        PublishView?.Invoke(pawn.Ptr, ViewFlag);
        // A held rung supports the pawn. Native flying physics can rewrite
        // the capsule after the script tick even with zero velocity.
        if (pawn.Base != null) pawn.SetBase(null);
        pawn.Velocity = Vector3.Zero;
        pawn.Acceleration = Vector3.Zero;
        if (pawn.Physics != Actor.EPhysics.PHYS_None)
            pawn.SetPhysics(Actor.EPhysics.PHYS_None);
        if (_discardMesh?.Ptr != pawn.Mesh?.Ptr)
        {
            RestoreRootMotion();
            if (pawn.Mesh is { IsValid: true } mesh)
            {
                _discardMesh = mesh;
                _discardBeforeHold = mesh.bForceDiscardRootMotion;
            }
        }
        if (_discardMesh is { IsValid: true } heldMesh && !heldMesh.bForceDiscardRootMotion)
            heldMesh.bForceDiscardRootMotion = true;
    }

    private void RestoreRootMotion()
    {
        if (_discardMesh is { IsValid: true } mesh)
            mesh.bForceDiscardRootMotion = _discardBeforeHold;
        _discardMesh = null;
    }

    internal void RecordPawnTick(BmSDK.BmGame.RPawnPlayer pawn, Vector3 beforeNative)
    {
        _lastPawnTick = Environment.TickCount64;
        _scriptTickEnd = pawn.Location.Z;
        if (_directController == null)
            ApplyQueuedTravel(pawn, beforeNative, "pawn");
    }

    internal void RecordLateTick(BmSDK.BmGame.RPawnPlayer pawn, Vector3 beforeNative)
    {
        if (_directController == null || Environment.CurrentManagedThreadId != _ownerThread)
            return;
        _lastLateTick = Environment.TickCount64;
        ApplyQueuedTravel(pawn, beforeNative, "late pawn");
    }

    internal void BeforeCamera(BmSDK.BmGame.RPawnPlayer pawn)
    {
        if (Environment.CurrentManagedThreadId != _ownerThread ||
            _directController is not { IsValid: true, bCinematicMode: false } ||
            !IsHolding || pawn.CurrentSpecialMove != null || !pawn.bCollideWorld)
            return;

        if (Environment.TickCount64 - _lastLateTick > 100)
            ApplyQueuedTravel(pawn, pawn.Location, "camera fallback");
        else
            ReconcileCameraHeight(pawn, "before camera");
    }

    internal void ReconcileCameraHeight(BmSDK.BmGame.RPawnPlayer pawn, string stage)
    {
        if (Environment.CurrentManagedThreadId != _ownerThread || _directController == null ||
            !IsHolding || pawn.CurrentSpecialMove != null || !pawn.bCollideWorld)
            return;

        float before = pawn.Location.Z;
        RestoreSettledHeight(pawn);
        float after = pawn.Location.Z;
        long now = Environment.TickCount64;
        if (MathF.Abs(after - before) >= .5f && now >= _nextCameraCorrectionLog)
        {
            _nextCameraCorrectionLog = now + 400;
            BmSDK.Framework.Debug.Log($"AKVR ladder camera correction: stage={stage} beforeZ={before:F1} afterZ={after:F1} lastEyeSampleZ={_cameraHeight:F1}");
        }
    }

    private void RestoreSettledHeight(BmSDK.BmGame.RPawnPlayer pawn)
    {
        if (!_hasSettledHeight)
            return;

        Vector3 up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, _matrix));
        Vector3 position = pawn.Location;
        float correction = _lastSettledHeight - Vector3.Dot(position - _matrix.Translation, up);
        if (MathF.Abs(correction) > .05f)
            CommitVerticalMove(pawn, position, up * correction);
    }

    private void ApplyQueuedTravel(BmSDK.BmGame.RPawnPlayer pawn, Vector3 beforeNative, string stage)
    {
        if (_ladder is not { IsValid: true } ladder || !IsHolding ||
            pawn.Controller is not RPlayerController { IsValid: true } controller)
        {
            Cancel();
            return;
        }
        if (pawn.CurrentSpecialMove != null || pawn.Health <= 0 || controller.bCinematicMode || !pawn.bCollideWorld)
        {
            Cancel();
            return;
        }

        long now = Environment.TickCount64;
        bool direct = OwnsHold(controller, pawn);
        Vector3 up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, _matrix));
        float pull = _pendingPull;
        _pendingPull = 0;
        Vector3 incoming = pawn.Location;
        if (direct)
            RestoreSettledHeight(pawn);
        Vector3 before = pawn.Location;
        float height = Vector3.Dot(before - _matrix.Translation, up);
        float nativeTravel = Vector3.Dot(incoming - beforeNative, up);
        float retained = _hasSettledHeight ? Vector3.Dot(incoming - _matrix.Translation, up) - _lastSettledHeight : 0;
        if (direct)
            PreparePawnTick(pawn);
        Vector3 top = direct ? _matrix.Translation + up * ladder.LadderHeight : controller.LadderTop;
        float halfHeight = pawn.GetCollisionHeight();
        float upperHeight = Math.Max(halfHeight, Vector3.Dot(top - _matrix.Translation, up) - halfHeight);
        float travel = _climbHeight.Request(height, pull, halfHeight, upperHeight);
        // A blocked move toward the wall must not discard an otherwise clear vertical pull.
        if (MathF.Abs(travel) > .001f)
        {
            if (direct)
                CommitVerticalMove(pawn, before, up * travel);
            else
                pawn.Move(up * travel);
        }
        float actualTravel = Vector3.Dot(pawn.Location - before, up);
        LegTravel += actualTravel;
        _climbHeight.Accept(height, travel, actualTravel);
        Vector3 step = _mountOffset * (_pendingBlend - _previousBlend);
        _previousBlend = _pendingBlend;
        if (step.LengthSquared() > .0001f)
            pawn.Move(step);
        bool firstStep = !_hasSettledHeight;
        _lastSettledHeight = Vector3.Dot(pawn.Location - _matrix.Translation, up);
        _hasSettledHeight = true;
        if ((firstStep || MathF.Abs(pull) >= .1f || MathF.Abs(retained) >= .5f) && now >= _nextTravelLog)
        {
            _nextTravelLog = now + 400;
            BmSDK.Framework.Debug.Log($"AKVR ladder travel: stage={stage} pull={pull:F2} requested={travel:F2} moved={actualTravel:F2} scriptZ={_scriptTickEnd:F1} incomingZ={incoming.Z:F1} native={nativeTravel:F2} betweenTicks={retained:F2} climb={_lastSettledHeight - _climbHeight.Start:F1} target={_climbHeight.Target - _climbHeight.Start:F1} pawnZ={pawn.Location.Z:F1} eyeSampleZ={_cameraHeight:F1} physics={pawn.Physics}");
        }

        if (pull > 0 &&
            Vector3.Dot(top - pawn.Location, up) <= pawn.GetCollisionHeight() + 1 &&
            (direct ? ladder.LadderTopMove : controller.GetLedgeClimbMove()) is { IsValid: true } exit &&
            controller.EnvironmentChecker is { IsValid: true } checker)
        {
            var locator = checker.FrontBarrier;
            locator.Location = top;
            var previousLadder = controller.LastLadder;
            var previousTop = controller.LadderTop;
            if (direct)
            {
                locator.Normal = Vector3.Normalize(Vector3.TransformNormal(
                    new Vector3(0, _ladderSide, 0), _matrix));
                controller.LastLadder = ladder;
                controller.LadderTop = top;
                RestoreRootMotion();
            }
            controller.TriggerSpecialMove(exit, locator);
            if (direct)
            {
                if (pawn.CurrentSpecialMove != null)
                {
                    BmSDK.Framework.Debug.Log("AKVR ladder hold ended: native top exit");
                    Reset();
                }
                else
                {
                    controller.LastLadder = previousLadder;
                    controller.LadderTop = previousTop;
                    PreparePawnTick(pawn);
                }
            }
        }
        else if (LadderGripMotion.BottomExit(ref _bottomDescent, pull,
            _lastSettledHeight <= halfHeight + 1 && _climbHeight.Target <= halfHeight + 1))
            Drop(controller, pawn, "bottom reached");
    }

    private static void CommitVerticalMove(BmSDK.BmGame.RPawnPlayer pawn, Vector3 start, Vector3 delta)
    {
        float radius = Math.Max(1, pawn.GetCollisionRadius() - .5f);
        float halfHeight = Math.Max(1, pawn.GetCollisionHeight() - 1);
        Vector3 end = start + delta;
        // Slightly inset the sweep so standing floor contact cannot obstruct
        // an upward move. SetLocation still validates the full destination.
        var hit = pawn.Trace(out _, out _, end, start, Component.ECollisionFilter.COF_TraceWorldActors,
            new Vector3(radius, radius, halfHeight), out _, 0);
        if (hit is not { IsValid: true })
            pawn.SetLocation(end);
    }

    public bool IsHolding => _motion.TryGetAnchor(0, out _) || _motion.TryGetAnchor(1, out _);
    public bool HasGrip(int side) => _motion.TryGetAnchor(side, out _);

    public bool IsRailGrip(int side) => _motion.TryGetContact(side, out _, out var surface) && surface.IsRail;

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    internal delegate void ReadPalmOffset(uint surface, uint hand, out Vector3 offset);
    internal ReadPalmOffset? PalmOffset;

    public bool ApplyWristGrip(int side, long now, Vector3 visibleWrist, Quaternion visibleRotation, Vector3 palmFacingLocal, Vector3 palmForwardLocal,
        Vector3 thumbBaseLocal, Vector3 palmCenterLocal, ref Vector3 wristPosition, ref Quaternion wristRotation)
    {
        _gripWristsValid[side] = false;
        if (!_motion.TryGetContact(side, out var anchor, out var surface) ||
            palmCenterLocal.LengthSquared() < 1)
            return false;
        Vector3 outward = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, _ladderSide, 0), _matrix));
        Vector3 up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, _matrix));
        Vector3 palmFacing = surface.IsRail ? -outward : -up;
        Vector3 fingers = surface.IsRail
            ? Vector3.TransformNormal(new(-MathF.CopySign(1, anchor.X), 0, 0), _matrix) : -outward;
        if (!LadderGripMotion.TryPalmRotation(palmFacingLocal, palmForwardLocal, palmFacing, fingers, out var rotation))
            return false;
        if (surface.IsRail && Vector3.Dot(Vector3.Transform(thumbBaseLocal, rotation), up) < 0 &&
            !LadderGripMotion.TryPalmRotation(palmFacingLocal, palmForwardLocal, palmFacing, -fingers, out rotation))
            return false;
        if (_gripEntryLatch[side] != _latchedAt[side])
        {
            _gripEntryLatch[side] = _latchedAt[side];
            _gripEntryPositions[side] = visibleWrist;
            _gripEntryRotations[side] = visibleRotation;
        }
        float t = Math.Clamp((now - _latchedAt[side]) / 110f, 0, 1);
        t *= t * (3 - 2 * t);
        Vector3 localPalm = surface.IsRail
            ? anchor + new Vector3(0, _ladderSide * (surface.DepthRadius + .8f), 0)
            : anchor + new Vector3(0, _ladderSide * 1.5f, surface.Radius + .8f);
        if (PalmOffset is { } read)
        {
            read(surface.IsRail ? 1u : 0u, (uint)side, out var offset);
            localPalm += new Vector3(offset.X * _ladderSide, offset.Y * _ladderSide, offset.Z);
        }
        Vector3 palm = Vector3.Transform(localPalm, _matrix);
        wristPosition = Vector3.Lerp(_gripEntryPositions[side], palm - Vector3.Transform(palmCenterLocal, rotation), t);
        wristRotation = Quaternion.Slerp(_gripEntryRotations[side], rotation, t);
        _gripWristPositions[side] = wristPosition;
        _gripWristRotations[side] = wristRotation;
        _gripWristsValid[side] = true;
        return true;
    }

    internal bool TryGetHeldWrist(int side, out Vector3 wrist)
    {
        wrist = _gripWristPositions[side];
        return _gripWristsValid[side] && HasGrip(side);
    }

    internal bool TryFingerContact(int side, out Vector3 wrist, out Quaternion rotation,
        out HandPhysicsGeometry.Capsule obstacle)
    {
        wrist = _gripWristPositions[side];
        rotation = _gripWristRotations[side];
        obstacle = default;
        if (!_gripWristsValid[side] || !_motion.TryGetContact(side, out var anchor, out var surface))
            return false;
        // A short segment of the measured bar is enough for the fingers and
        // keeps the obstacle independent of UE3's ladder blocker collision.
        Vector3 axis = Vector3.Normalize(surface.End - surface.Start);
        obstacle = new HandPhysicsGeometry.Capsule(
            Vector3.Transform(anchor - axis * 12, _matrix),
            Vector3.Transform(anchor + axis * 12, _matrix), surface.Radius);
        return true;
    }

    private FirstGrip? TryAttach(RPlayerController controller, BmSDK.BmGame.RPawnPlayer pawn, ReadGrip reader,
        ReadOnlySpan<ArmIkProbe.GripPose> grips, ReadOnlySpan<bool> valid)
    {
        for (int side = 0; side < 2; side++)
        {
            bool tracked = reader((uint)side, out float height, out float squeeze, out uint generation) == 1;
            bool pressed = tracked && squeeze >= (_approachSqueeze[side] ? .45f : .65f);
            bool fresh = pressed && !_approachSqueeze[side];
            _approachSqueeze[side] = !tracked || pressed;
            if (!fresh || !valid[side] || grips[side].CameraAnchored == 0)
                continue;
            Vector3 palm = grips[side].Position;
            Vector3 away = palm - pawn.Location;
            away.Z = 0;
            if (away.LengthSquared() < 1)
                continue;
            Vector3 direction = Vector3.Normalize(away);
            Vector3 end = palm + direction * 24;
            Actor? hit = pawn.Trace(out _, out _, end, palm - direction * 6,
                Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
            if (hit is not RLadder)
                hit = pawn.Trace(out _, out _, end, pawn.Location,
                    Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
            if (hit is not RLadder { IsValid: true, bHidden: false } ladder ||
                ladder.UsingPlayer is { IsValid: true } || ladder.IsLadderInuseByAI() ||
                ladder.LadderMesh is not { IsValid: true, StaticMesh: { IsValid: true } mesh } component)
                continue;
            var matrix = ReadMatrix(component.LocalToWorld);
            Vector3 up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, matrix));
            if (!(Vector3.Dot(up, Vector3.UnitZ) >= .98f) || !(ladder.LadderHeight > 0) ||
                !Matrix4x4.Invert(matrix, out var inverse))
                continue;
            Vector3 local = Vector3.Transform(palm, inverse);
            string meshName = mesh.Name.ToString();
            FirstGrip? nearest = null;
            float nearestDistance = float.PositiveInfinity;
            foreach (var rung in LadderGripMotion.GetStockGrips(meshName))
            {
                if (!LadderGripMotion.TryContact(rung, local, RungSlop, out var anchor, ApproachDepth) ||
                    !RungVisible(pawn, ladder, matrix, palm, anchor) || !ladder.IsActive(controller))
                    continue;

                float distance = Vector3.DistanceSquared(local, anchor);
                if (distance >= nearestDistance)
                    continue;
                nearestDistance = distance;
                nearest = new FirstGrip(ladder, side, anchor, rung, height, generation);
            }
            if (nearest.HasValue)
                return nearest;
            BmSDK.Framework.Debug.Log($"AKVR ladder grip missed: side={side}, mesh={meshName}, palmLocal={local}");
        }
        return null;
    }

    private LadderGripMotion.Hand Sample(int side, ReadGrip reader, in ArmIkProbe.GripPose grip, bool valid)
    {
        bool tracked = reader((uint)side, out float height, out float squeeze, out uint generation) == 1 &&
            valid && grip.CameraAnchored != 0 && (_generation[side] == generation || !_squeezed[side]);
        _generation[side] = generation;
        _squeezed[side] = squeeze >= (_squeezed[side] ? .45f : .65f);
        Vector3 palm = tracked ? Vector3.Transform(grip.Position, _inverse) : default;
        return new(tracked, _squeezed[side], palm, new Vector3(0, 0, height));
    }

    private bool CanReach(int side, Vector3 from, Vector3 anchor)
        => RungVisible(_pawn!, _ladder!, _matrix, Vector3.Transform(from, _matrix), anchor);

    private static bool RungVisible(BmSDK.BmGame.RPawnPlayer pawn, RLadder ladder, Matrix4x4 matrix, Vector3 palm,
        Vector3 anchor)
    {
        Vector3 point = Vector3.Transform(anchor, matrix);
        var hit = pawn.Trace(out _, out _, point, palm,
            Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
        return hit is not { IsValid: true } || hit.Ptr == ladder.Ptr;
    }

    private static Matrix4x4 ReadMatrix(GameObject.FMatrix matrix)
    {
        var x = ReadPlane(matrix.XPlane);
        var y = ReadPlane(matrix.YPlane);
        var z = ReadPlane(matrix.ZPlane);
        var w = ReadPlane(matrix.WPlane);
        return new Matrix4x4(x.X, x.Y, x.Z, x.W, y.X, y.Y, y.Z, y.W,
            z.X, z.Y, z.Z, z.W, w.X, w.Y, w.Z, w.W);
    }

    private static unsafe Vector4 ReadPlane(GameObject.FPlane plane) => *(Vector4*)&plane;

    private void Drop(RPlayerController controller, BmSDK.BmGame.RPawnPlayer pawn, string reason)
    {
        if (_directController == null && _haveWalkingState)
            controller.GotoState(_walkingState);
        pawn.Velocity = Vector3.Zero;
        pawn.Acceleration = Vector3.Zero;
        pawn.SetPhysics(Actor.EPhysics.PHYS_Falling);
        controller.RecentlyDroppedOffEdge();
        BmSDK.Framework.Debug.Log($"AKVR ladder hold ended: {reason}");
        Reset();
    }
}

[ScriptComponent]
public sealed class ManualLadderPawnTick : ScriptComponent<BmSDK.BmGame.RPawnPlayer>
{
    [ComponentRedirect(nameof(BmSDK.BmGame.RPawnPlayer.Tick))]
    private void Tick(float deltaTime)
    {
        var hold = ManualLadder.ForPawn(Owner);
        Vector3 before = hold == null ? default : Owner.Location;
        hold?.PreparePawnTick(Owner);
        Owner.Tick(deltaTime);
        if (hold != null && ManualLadder.ForPawn(Owner) == hold)
            hold.RecordPawnTick(Owner, before);
    }
}

[ScriptComponent]
public sealed class ManualLadderLateTick : ScriptComponent<Pawn>
{
    [ComponentRedirect(nameof(Pawn.TickSpecial))]
    private void TickSpecial(float deltaTime)
    {
        var hold = ManualLadder.ForPawn(Owner);
        Vector3 before = hold == null ? default : Owner.Location;
        Owner.TickSpecial(deltaTime);
        if (Owner is BmSDK.BmGame.RPawnPlayer pawn && hold != null && ManualLadder.ForPawn(pawn) == hold)
            hold.RecordLateTick(pawn, before);
    }
}

[ScriptComponent]
public sealed class ManualLadderCameraTick : ScriptComponent<R3rdPersonCamera>
{
    [ComponentRedirect(nameof(R3rdPersonCamera.UpdateCamera))]
    private void UpdateCamera(float deltaTime)
    {
        var pawn = Owner.PCOwner?.Pawn as BmSDK.BmGame.RPawnPlayer;
        if (pawn is not { IsValid: true })
        {
            Owner.UpdateCamera(deltaTime);
            return;
        }
        var hold = ManualLadder.ForPawn(pawn);
        hold?.BeforeCamera(pawn);
        Owner.UpdateCamera(deltaTime);
        if (hold != null && ManualLadder.ForPawn(pawn) == hold)
            hold.ReconcileCameraHeight(pawn, "after camera");
    }
}

[ScriptComponent]
public sealed class ManualLadderWalkHook : ScriptComponent<RPlayerController>
{
    [ComponentRedirect(nameof(RPlayerController.WalkingPlayerMovement))]
    private void WalkingPlayerMovement(float deltaTime)
    {
        if (!ManualLadder.ControlsPawn(Owner.Pawn))
        {
            Owner.WalkingPlayerMovement(deltaTime);
            return;
        }

        Owner.ResetPlayerMovementInput();
        if (Owner.Pawn is { IsValid: true } pawn)
        {
            pawn.Acceleration = Vector3.Zero;
            pawn.Velocity = Vector3.Zero;
        }
    }
}
