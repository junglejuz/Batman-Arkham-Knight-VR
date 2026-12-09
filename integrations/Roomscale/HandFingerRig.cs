using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

internal sealed class HandFingerRig
{
    private const int Joints = 15;
    private const int BlendMs = 100;
    private const float ActiveWeight = .001f;
    private static readonly float[] Relaxed = [12, 20, 12];
    private static readonly float[] Closed = [58, 80, 53];
    private static readonly float[] ThumbOpen = [-18, -7, -6];
    private static readonly float[] ThumbClosed = [28, 31, 25];

    [StructLayout(LayoutKind.Sequential)]
    private struct Pose { public float Grip, Index, Thumb; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Owners { public nint Pawn, Controller, Vehicle, World, Move, Tree, CombatMove; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AnimationSlot { public nint Node; public uint FlagsOffset; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadPose(uint side, out Pose pose);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadEvaluation(nint mesh, out uint calls, out uint applied, out uint wrongThread);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int Bind(nint mesh, nint* controls, uint count, int traversalFlags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int Publish(nint mesh, uint mask, Rotator* rotations, in Owners owners, AnimationSlot* slots, uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int PublishV2(nint mesh, uint mask, Rotator* rotations, in Owners owners,
        AnimationSlot* slots, uint count, uint ladderMask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseNative(nint mesh, uint mask);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    private sealed class Joint(SkelControlSingleBone control, int bone, int parent)
    {
        public readonly SkelControlSingleBone Control = control;
        public readonly int Bone = bone, Parent = parent;
        public Quaternion Neutral;
        public Quaternion Basis;
        public AKVRRoomscale.FingerCaptureSpace.Mapping CaptureSpace = new(Quaternion.Identity, Quaternion.Identity);
        public Vector3 Axis;
        public Vector3 BasePos;
        public Vector3 SegVec;
    }

    private PublishV2? _publishV2;

    private readonly Joint[,] _joints = new Joint[2, Joints];
    private readonly Vector3[] _palmFacingLocal = new Vector3[2];
    private readonly Vector3[] _palmForwardLocal = new Vector3[2];
    private readonly float[] _smokePoseBlend = new float[2];
    private uint _smokePoseReported;
    private uint _customLadderPoseReported;
    private readonly AKVRRoomscale.FingerSurfaceSolver _surfaceSolver = new();
    private readonly int[] _fingerContactEpoch = new int[2];
    private readonly AKVRRoomscale.HandPhysicsGeometry.Capsule[] _ladderFingerSurface = new AKVRRoomscale.HandPhysicsGeometry.Capsule[1];
    private readonly long[] _freeSince = new long[2];
    private readonly float[] _sideHandleWeights = [1f, 1f];
    private long _sideHandleBlendAt;
    private readonly long[] _lastPose = new long[2];
    private readonly Pose[] _poses = new Pose[2];
    internal float LastGrip(int side) => side is 0 or 1 ? _poses[side].Grip : 0f;
    internal Vector3 PalmFacingLocal(int side) => side is 0 or 1 ? _palmFacingLocal[side] : default;
    internal Vector3 PalmForwardLocal(int side) => side is 0 or 1 ? _palmForwardLocal[side] : default;
    internal Vector3 ThumbBaseLocal(int side) => _calibrated && side is 0 or 1 && (_boundHands & (1u << side)) != 0
        ? _joints[side, 0].BasePos : default;
    internal Vector3 PalmCenterLocal(int side) => _calibrated && side is 0 or 1 && (_boundHands & (1u << side)) != 0
        ? _joints[side, 6].BasePos * .65f : default;
    private ReadPose? _read;
    private ReadEvaluation? _readEvaluation;
    private Bind? _bind;
    private Publish? _publish;
    private ReleaseNative? _release;
    private SkeletalMeshComponent? _mesh;
    private AnimTree? _tree;
    private int _lastJointBone;
    private RPawnPlayerAnim? _pawn;
    private RPlayerController? _controller;
    private RInventoryGadget? _gadget;
    private RVehicleBatmobileBase? _vehicle;
    private BatmobileHandles? _cockpit;
    private readonly List<AnimNodeBlendBase> _animationSlots = new();
    private AnimationSlot[] _workerSlots = [];
    private int _meshNodeCount = -1, _treeNodeCount = -1, _pawnSlotCount = -1;
    private bool _animationGraphReady;
    private uint _armed;
    private bool _calibrated;
    private uint _boundHands;
    private readonly Dictionary<FName, uint> _mountSides = new();
    private FName _leftWrist, _rightWrist;
    private bool _checkWeaponMounts;
    private long _nextMountCheck;
    private uint _occupiedHands;

    private uint MountSide(SkeletalMeshComponent mesh, FName bone)
    {
        if (_mountSides.TryGetValue(bone, out var mask)) return mask;
        if (mesh.MatchRefBone(bone) < 0 && mesh.GetSocketByName(bone) is { IsValid: true } socket)
            mask = HandSide(mesh, socket.BoneName);
        else mask = HandSide(mesh, bone);
        _mountSides[bone] = mask;
        return mask;
    }

    private uint HandSide(SkeletalMeshComponent mesh, FName bone) =>
        bone == _leftWrist || mesh.BoneIsChildOf(bone, _leftWrist) ? 1u :
        bone == _rightWrist || mesh.BoneIsChildOf(bone, _rightWrist) ? 2u : 0u;

    private uint OccupiedHands(RPawnPlayerAnim pawn, SkeletalMeshComponent mesh, long now)
    {
        if (!_checkWeaponMounts) return 0;
        if (now < _nextMountCheck) return _occupiedHands;
        _nextMountCheck = now + 80;
        uint mask = 0;
        var parts = mesh.Attachments;
        for (int i = 0, n = CheckedCount(parts); i < n && mask != 3; ++i)
        {
            var part = parts[i];
            if (part.Component is MeshComponent { IsValid: true, HiddenGame: false } && part.BoneName != FName.None)
                mask |= MountSide(mesh, part.BoneName);
        }
        var actors = pawn.Attached;
        for (int i = 0, n = CheckedCount(actors); i < n && mask != 3; ++i)
            if (actors[i] is { IsValid: true, bHidden: false } actor && actor.BaseSkelComponent == mesh &&
                actor.BaseBoneName != FName.None)
                mask |= MountSide(mesh, actor.BaseBoneName);
        return _occupiedHands = mask;
    }
    private long _reportAgain;
    internal static HandFingerRig? Active { get; private set; }
    // GADGETHOLD: set by GadgetPoseOverride while the right hand holds a gadget. HoldRightPose is the game's own
    // holding pose for that gadget (15 parent-space finger rotations, recorded from its native stance); without one
    // the hand takes a full grip.
    internal static bool HoldRight;
    internal static float[]? HoldRightPose;
    // GADGETHOLSTERS: the left hand holds a gadget; its pose is the right-hand recording mirrored through this rig's
    // own joint bases (the same maths as CaptureNativePose's mirrored side), cached per recording.
    internal static bool HoldLeft;
    internal static float[]? HoldLeftSource;
    private float[]? _mirroredFrom, _mirrored;

    private static FName BoneName(int side, int joint)
    {
        string prefix = side == 0 ? "Bip01_L_" : "Bip01_R_";
        if (joint < 0) return new FName(prefix + "Hand");
        int segment = joint % 3;
        return new FName(prefix + $"Finger{joint / 3}" + (segment == 0 ? "" : segment.ToString()));
    }
    private static string ControlName(int side, int joint) => $"AKVRFinger_{side}_{joint}";

    internal static void Prepare(SkeletalMeshComponent mesh, AnimTree tree)
    {
        var module = GetModuleHandleW("AkvrArmRegistration.asi");
        if (module == 0 || GetProcAddress(module, "akvr_finger_evaluation_bind_v3") == 0) return;
        var lists = tree.SkelControlLists;
        if (lists.Count <= 0 || lists.Count > 2048 - 2 * Joints) return;
        for (int side = 0; side < 2; ++side)
        {
            bool valid = true;
            for (int joint = 0; joint < Joints && valid; ++joint)
            {
                var name = BoneName(side, joint);
                valid = mesh.MatchRefBone(name) >= 0 &&
                    mesh.GetParentBone(name) == BoneName(side, joint % 3 == 0 ? -1 : joint - 1);
            }
            if (!valid) continue;
            for (int joint = 0; joint < Joints; ++joint)
            {
                string name = ControlName(side, joint);
                if (tree.FindSkelControl(new FName(name)) != null) continue;
                var control = new SkelControlSingleBone(tree, name)
                {
                    ControlName = new FName(name), ControlStrength = 0, StrengthTarget = 0, BlendTimeToGo = 0,
                    bSetStrengthFromAnimNode = false, bControlledByAnimMetada = false,
                    IgnoreAtOrAboveLOD = int.MaxValue,
                    bApplyTranslation = false, bApplyRotation = false, bAddRotation = false,
                    BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ParentBoneSpace,
                };
                if (!AKVRRoomscale.ArmIkProbe.AppendControl(tree, BoneName(side, joint), control)) break;
            }
        }
    }

    internal void Resolve(nint module)
    {
        var read = GetProcAddress(module, "akvr_read_hand_gesture");
        if (read != 0) _read = Marshal.GetDelegateForFunctionPointer<ReadPose>(read);
    }

    internal unsafe void Verify(SkeletalMeshComponent mesh, AnimTree tree)
    {
        Unbind();
        if (_read == null || _bind != null) return;
        var module = GetModuleHandleW("AkvrArmRegistration.asi");
        var export = module == 0 ? 0 : GetProcAddress(module, "akvr_finger_evaluation_bind_v3");
        if (export == 0) return;
        var publish = GetProcAddress(module, "akvr_finger_pose_publish");
        var release = GetProcAddress(module, "akvr_finger_pose_release");
        if (publish == 0 || release == 0 || sizeof(Rotator) != 12 || sizeof(Owners) != 56 || sizeof(AnimationSlot) != 16) return;
        var bind = Marshal.GetDelegateForFunctionPointer<Bind>(export);
        var evaluation = GetProcAddress(module, "akvr_finger_evaluation_counts");
        _readEvaluation = evaluation == 0 ? null : Marshal.GetDelegateForFunctionPointer<ReadEvaluation>(evaluation);
        var instances = mesh.SkelControlInstances;
        var ticks = mesh.SkelControlTickArray;
        _lastJointBone = -1;
        nint* pointers = stackalloc nint[2 * Joints];
        new Span<nint>(pointers, 2 * Joints).Clear();
        _boundHands = 0;
        for (int side = 0; side < 2; ++side)
        {
            for (int joint = 0; joint < Joints; ++joint)
            {
                int bone = mesh.MatchRefBone(BoneName(side, joint));
                int parent = mesh.MatchRefBone(BoneName(side, joint % 3 == 0 ? -1 : joint - 1));
                if (bone < 0 || parent < 0 || tree.FindSkelControl(new FName(ControlName(side, joint))) is not SkelControlSingleBone control ||
                    !control.IsValid || control.Outer != tree || control.ControlStrength != 0 || control.StrengthTarget != 0 ||
                    control.bApplyRotation || control.bApplyTranslation || !string.IsNullOrEmpty(control.InitErrors.ToString())) break;
                int instancesFound = 0, ticksFound = 0;
                for (int i = 0; i < instances.Count; ++i)
                    if (instances[i].MainBone == bone && instances[i].Control == control) ++instancesFound;
                for (int i = 0; i < ticks.Count; ++i)
                    if (ticks[i] == control) ++ticksFound;
                if (instancesFound != 1 || ticksFound != 1) break;
                pointers[side * Joints + joint] = control.Ptr;
                _lastJointBone = Math.Max(_lastJointBone, Math.Max(bone, parent));
                _joints[side, joint] = new Joint(control, bone, parent);
            }
            if (pointers[(side + 1) * Joints - 1] != 0) _boundHands |= 1u << side;
            else new Span<nint>(pointers + side * Joints, Joints).Clear();
        }
        if (_boundHands == 0) return;
        if (bind(mesh.Ptr, pointers, 2 * Joints, mesh.Outer is RPawnPlayer ? 1 : 0) != 1)
        {
            BmSDK.Framework.Debug.Log("AKVR hand gestures: skeletal evaluation unavailable");
            return;
        }
        _bind = bind;
        _publish = Marshal.GetDelegateForFunctionPointer<Publish>(publish);
        var publishV2 = GetProcAddress(module, "akvr_finger_pose_publish_v2");
        _publishV2 = publishV2 == 0 ? null : Marshal.GetDelegateForFunctionPointer<PublishV2>(publishV2);
        _release = Marshal.GetDelegateForFunctionPointer<ReleaseNative>(release);
        _mesh = mesh;
        _tree = tree;
        BindCaptureSpace(mesh);
        _checkWeaponMounts = mesh.Outer?.Class.GetPathName() != "BmScript.RPawnPlayerBm";
        _leftWrist = BoneName(0, -1);
        _rightWrist = BoneName(1, -1);
        Active = this;
        BmSDK.Framework.Debug.Log($"AKVR hand gestures: verified hand mask={_boundHands}");
    }

    private void BindCaptureSpace(SkeletalMeshComponent mesh)
    {
        if (mesh.SkeletalMesh is not { IsValid: true } asset ||
            asset.GetPathName() == "DLC_Batman_Gold_Symbol.Mesh.Batman_BM3_V2_Skin_Head_Gold_Symbol") return;
        var reference = asset.RefBasesInvMatrix;
        if (reference.Stride != 32 || reference.Count <= _lastJointBone || reference.Count > reference.Capacity) return;
        for (int side = 0; side < 2; ++side)
        {
            if ((_boundHands & (1u << side)) == 0 || !Rotation(reference[_joints[side, 0].Parent], out var wristInverse))
                continue;
            for (int joint = 0; joint < Joints; ++joint)
            {
                var binding = _joints[side, joint];
                if (!Rotation(reference[binding.Parent], out var parentInverse) ||
                    !Rotation(reference[binding.Bone], out var childInverse)) continue;
                binding.CaptureSpace = AKVRRoomscale.FingerCaptureSpace.Resolve(side, joint,
                    wristInverse * Quaternion.Conjugate(parentInverse), wristInverse * Quaternion.Conjugate(childInverse));
            }
        }
    }

    internal void Release(int side)
    {
        _freeSince[side] = _lastPose[side] = 0;
        _customLadderPoseReported &= ~(1u << side);
        _surfaceSolver.Reset(side);
        uint bit = 1u << side;
        if ((_armed & bit) == 0) return;
        _armed &= ~bit;
        if (_mesh != null) _release?.Invoke(_mesh.Ptr, bit);
        for (int joint = 0; joint < Joints; ++joint)
        {
            var control = _joints[side, joint].Control;
            if (!control.IsValid || control.Outer != _tree) continue;
            control.ControlStrength = control.StrengthTarget = 0;
        }
    }

    internal unsafe void Unbind()
    {
        Release(0);
        Release(1);
        if (_bind != null && _bind(0, null, 0, 0) != 1) return;
        _bind = null;
        if (Active == this) Active = null;
        _publish = null;
        _publishV2 = null;
        _release = null;
        _mesh = null;
        _tree = null;
        _controller = null;
        _pawn = null;
        _gadget = null;
        _vehicle = null;
        _cockpit = null;
        ResetSideHandleBlend();
        _animationSlots.Clear();
        _workerSlots = [];
        _meshNodeCount = _treeNodeCount = _pawnSlotCount = -1;
        _animationGraphReady = false;
        _calibrated = false;
        _boundHands = 0;
        _mountSides.Clear();
        _occupiedHands = 0;
        _nextMountCheck = 0;
        _mirroredFrom = _mirrored = null;
        Array.Clear(_poses);
        Array.Clear(_palmFacingLocal);
        Array.Clear(_palmForwardLocal);
        Array.Clear(_smokePoseBlend);
        _reportAgain = 0;
        Array.Clear(_joints);
    }

    internal unsafe void Update(RPlayerController controller, RPawnPlayerAnim pawn, SkeletalMeshComponent mesh,
        RVehicleBatmobileBase? vehicle, BatmobileHandles cockpit, uint tracked, uint free, long now,
        AKVRRoomscale.HandContactSolver? contactSolver = null, uint ladderHands = 0, uint ladderRails = 0,
        AKVRRoomscale.ManualLadder? ladder = null)
    {
        if (_mesh != mesh || _read == null || _publish == null)
        {
            contactSolver?.ResetFingerProbes(0);
            contactSolver?.ResetFingerProbes(1);
            _surfaceSolver.ResetAll();
            return;
        }

        if (HandPoseTuning.NativeAnimation && ladderHands == 0)
        {
            contactSolver?.ResetFingerProbes(0);
            contactSolver?.ResetFingerProbes(1);
            Release(0);
            Release(1);
            ResetSideHandleBlend();
            return;
        }
        if (controller != _controller || pawn != _pawn || vehicle != _vehicle)
        {
            Release(0);
            Release(1);
            ResetSideHandleBlend();
        }
        _controller = controller;
        _pawn = pawn;
        _vehicle = vehicle;
        _cockpit = cockpit;
        if (vehicle != null)
        {
            long elapsed = _sideHandleBlendAt == 0 ? 0 : now - _sideHandleBlendAt;
            _sideHandleBlendAt = now;
            for (int side = 0; side < 2; side++)
                _sideHandleWeights[side] = AdvanceSideHandleWeight(
                    _sideHandleWeights[side], cockpit.IsHoldingSideHandle(side), elapsed);
        }
        uint enemyHoldHands = vehicle == null && AKVRRoomscale.DualTakedownGrab.IsHoldingEnemy ? 3u : 0u;
        uint forcedHands = ladderHands | (HandPoseTuning.NativeAnimation ? 0u : enemyHoldHands);
        uint candidates = tracked & free & ~OccupiedHands(pawn, mesh, now);
        if (HandPoseTuning.NativeAnimation) candidates = 0;
        candidates = (candidates | forcedHands) & _boundHands;
        uint samples = 0;
        Span<Pose> targets = stackalloc Pose[2];
        targets.Clear();
        for (uint side = 0; side < 2; ++side)
            if (_read(side, out targets[(int)side]) == 1) samples |= 1u << (int)side;
        candidates &= samples | forcedHands;
        string? owner = null;
        if (candidates != 0)
        {
            _gadget = controller.GetCurrentGadget();
            RefreshAnimationSlots(mesh, pawn);
            owner = NativeHandOwner();
            if (owner != null) candidates &= forcedHands;
            if (candidates != 0 && !_calibrated) _calibrated = Calibrate(mesh.SpaceBases);
        }
        Rotator* rotations = stackalloc Rotator[2 * Joints];
        new Span<Rotator>(rotations, 2 * Joints).Clear();
        Span<Quaternion> baseRots = stackalloc Quaternion[Joints];
        Span<float> contactBends = stackalloc float[Joints];
        Span<AKVRRoomscale.HandPhysicsGeometry.Capsule> fingerCaps = stackalloc AKVRRoomscale.HandPhysicsGeometry.Capsule[14];
        int preview = HandPoseTuning.PreviewGesture;
        if (contactSolver != null)
        {
            for (int side = 0; side < 2; ++side)
                if (!_calibrated || (candidates & (1u << side)) == 0 || preview >= 0 ||
                    (side == 0 ? HoldLeft : HoldRight))
                    contactSolver.ResetFingerProbes(side);
        }
        uint smokePoseApplied = 0, customLadderPoses = 0;
        for (int side = 0; side < 2; ++side)
        {
            uint bit = 1u << side;
            float weight = _sideHandleWeights[side];
            if (!_calibrated || (candidates & bit) == 0 || weight <= 0f)
            {
                _smokePoseBlend[side] = 0;
                Release(side);
                continue;
            }
            if (_freeSince[side] == 0) _freeSince[side] = now;
            long previous = _lastPose[side];
            _lastPose[side] = now;
            bool holdingSmoke = preview < 0 && AKVRRoomscale.GadgetHolsters.SmokeHeldIn(side);
            int posePreset = preview;
            float elapsed = previous == 0 ? 16 : Math.Clamp(now - previous, 0, 50);
            var blend = _smokePoseBlend[side] = Math.Clamp(_smokePoseBlend[side] +
                (holdingSmoke ? elapsed : -elapsed) / 180f, 0f, 1f);
            if (holdingSmoke) smokePoseApplied |= bit;
            bool nativeHold = side == 1 ? HoldRight : HoldLeft;
            var target = posePreset >= 0 ? Corner(posePreset) : nativeHold && !holdingSmoke ? Corner(7) : targets[side];
            bool ladderGrip = (ladderHands & bit) != 0;
            bool enemyHoldGrip = !ladderGrip && (enemyHoldHands & bit) != 0;
            if (ladderGrip)
            {
                posePreset = (ladderRails & bit) != 0 ? HandPoseLibrary.LadderRail : HandPoseLibrary.LadderRung;
                target = Corner(posePreset);
            }
            else if (preview < 0 && enemyHoldGrip)
            {
                posePreset = HandPoseLibrary.EnemyHold;
                target = Corner(posePreset);
            }
            float t = previous == 0 ? 1 : 1 - MathF.Exp(-Math.Clamp(now - previous, 0, 100) / 45f);
            bool customLadderPose = ladderGrip && HandPoseTuning.Presets[posePreset] != null;
            if (customLadderPose) customLadderPoses |= bit;
            ref var pose = ref _poses[side];
            pose.Grip = Lerp(pose.Grip, target.Grip, t);
            pose.Index = Lerp(pose.Index, target.Index, t);
            pose.Thumb = Lerp(pose.Thumb, target.Thumb, t);
            float strength = Math.Clamp((now - _freeSince[side] + 16) / (float)BlendMs, 0, 1);
            strength *= weight * weight * (3f - 2f * weight);
            _armed |= bit;
            var hold = ladderGrip || posePreset >= 0 || blend > 0 ? null : side == 1 && HoldRight ? HoldRightPose : side == 0 && HoldLeft ? MirroredHold(HoldLeftSource) : null;
            for (int joint = 0; joint < Joints; ++joint)
            {
                var binding = _joints[side, joint];
                baseRots[joint] = hold != null
                    ? Quaternion.Normalize(new Quaternion(hold[joint * 4], hold[joint * 4 + 1], hold[joint * 4 + 2], hold[joint * 4 + 3]))
                    : posePreset >= 0
                    ? PresetRotation(posePreset, side, joint)
                    : HandPoseTuning.HasPresets ? TunedRotation(pose, side, joint) : DefaultRotation(pose, binding, joint);
                if (preview < 0 && !ladderGrip && blend > 0)
                    baseRots[joint] = Quaternion.Slerp(baseRots[joint], PresetRotation(HandPoseLibrary.SmokeBomb, side, joint),
                        blend * blend * (3f - 2f * blend));
            }

            contactBends.Clear();
            bool hasContactBends = false;
            // The default pose conforms to the bar. A saved pose owns its
            // finger joints so the contact solver cannot replace the authored curl.
            if (ladderGrip && !customLadderPose && ladder?.TryFingerContact(side, out var gripWrist, out var gripRotation, out var bar) == true)
            {
                _ladderFingerSurface[0] = bar;
                var input = BuildFingerInput(side, pose, baseRots, gripWrist, gripRotation, true,
                    mesh.LocalToWorldBoneAtom.Scale);
                hasContactBends = _surfaceSolver.SolveHand(side, in input, [], [], _ladderFingerSurface, [],
                    now, contactBends, fingerCaps, out _);
            }
            else if (hold == null && posePreset < 0 && blend == 0 && vehicle == null && contactSolver is { Enabled: true })
            {
                var hState = contactSolver.GetHandState(side);
                if (hState.Active)
                {
                    if (_fingerContactEpoch[side] != hState.FingerContactEpoch)
                    {
                        _surfaceSolver.Reset(side);
                        _fingerContactEpoch[side] = hState.FingerContactEpoch;
                    }
                    var fingerInput = BuildFingerInput(side, pose, baseRots, hState, mesh.LocalToWorldBoneAtom.Scale);
                    contactSolver.ProbeFingerSurfaces(pawn, side, in fingerInput, now);
                    hasContactBends = _surfaceSolver.SolveHand(side, in fingerInput,
                        hState.Planes, contactSolver.SelfCapsules, contactSolver.CharacterCapsules,
                        contactSolver.GetHandState(1 - side).HandCapsules, now, contactBends, fingerCaps, out int capCount);
                    contactSolver.SetHandFingerCapsules(side, fingerCaps[..capCount]);
                }
                else
                {
                    _surfaceSolver.Reset(side);
                }
            }
            else
            {
                _surfaceSolver.Reset(side);
            }

            for (int joint = 0; joint < Joints; ++joint)
            {
                var binding = _joints[side, joint];
                Quaternion finalRot = hasContactBends && MathF.Abs(contactBends[joint]) > 1e-4f
                    ? Quaternion.Normalize(baseRots[joint] * Quaternion.CreateFromAxisAngle(binding.Axis, contactBends[joint]))
                    : baseRots[joint];
                rotations[side * Joints + joint] = ToRotator(finalRot);
                binding.Control.ControlStrength = binding.Control.StrengthTarget = strength;
            }
        }
        if (_armed != 0)
        {
            var owners = new Owners
            {
                Pawn = pawn.Ptr, Controller = controller.Ptr, Vehicle = vehicle?.Ptr ?? 0,
                World = pawn.WorldInfo?.Ptr ?? 0, Move = pawn.CurrentSpecialMove?.Ptr ?? 0,
                Tree = _tree?.Ptr ?? 0, CombatMove = pawn.CombatMove?.Ptr ?? 0,
            };
            fixed (AnimationSlot* slots = _workerSlots)
                if ((_publishV2 != null
                    ? _publishV2(mesh.Ptr, _armed, rotations, in owners, slots, (uint)_workerSlots.Length, ladderHands)
                    : _publish(mesh.Ptr, _armed, rotations, in owners, slots, (uint)_workerSlots.Length)) != 1)
                {
                    smokePoseApplied = customLadderPoses = 0;
                    Release(0);
                    Release(1);
                }
        }
        uint startedLadderPoses = customLadderPoses & ~_customLadderPoseReported;
        _customLadderPoseReported = customLadderPoses;
        for (int side = 0; side < 2; side++)
            if ((startedLadderPoses & (1u << side)) != 0)
                BmSDK.Framework.Debug.Log($"AKVR ladder fingers: side={side} custom={((ladderRails & (1u << side)) != 0 ? "rail" : "rung")}");
        uint startedSmoke = smokePoseApplied & ~_smokePoseReported;
        uint releasedSmoke = _smokePoseReported & ~smokePoseApplied;
        _smokePoseReported = smokePoseApplied;
        if (startedSmoke != 0)
            BmSDK.Framework.Debug.Log($"AKVR smoke hold pose published: left={(startedSmoke & 1) != 0} right={(startedSmoke & 2) != 0}");
        if (releasedSmoke != 0)
            BmSDK.Framework.Debug.Log($"AKVR smoke hold pose released: left={(releasedSmoke & 1) != 0} right={(releasedSmoke & 2) != 0}");
        if ((samples != 0 || (_reportAgain == 0 && tracked != 0)) && now >= _reportAgain)
        {
            _reportAgain = now + 3000;
            uint calls = 0, applied = 0, wrongThread = 0;
            _readEvaluation?.Invoke(mesh.Ptr, out calls, out applied, out wrongThread);
            BmSDK.Framework.Debug.Log($"AKVR hand gestures: samples={samples} tracked={tracked} free={free} " +
                $"owner={owner ?? "free"} calibrated={_calibrated} armed={_armed} " +
                $"evaluations={calls} applied={applied} otherThread={wrongThread} " +
                $"slots={_animationSlots.Count} graph={_meshNodeCount}/{_treeNodeCount}/{_pawnSlotCount} " +
                $"move={pawn.CurrentSpecialMove?.Config?.GetPathName() ?? "none"} " +
                $"L={targets[0].Grip:F2}/{targets[0].Index:F2}/{targets[0].Thumb:F2} " +
                $"R={targets[1].Grip:F2}/{targets[1].Index:F2}/{targets[1].Thumb:F2}");
        }
    }

    // GADGETFP: any gadget aimed or firing on foot. Tracked arms and fingers stay on for these.
    // Note: do NOT include controller.bGadgetButtonHeld alone — crouching (RT / right stick click) runs
    // StealthOrGadgetPressed which sets bGadgetButtonHeld=true without aiming or firing a gadget.
    internal static bool IsUsingGadget(RPlayerController controller, RInventoryGadget? gadget) =>
        controller.bAimingWithBatarang || controller.bAimGadgetPressed ||
        (gadget is { IsValid: true } && (gadget.bAiming || gadget.IsFiring()));

    // GADGETFP: gadget aims that run as a special move. Scripted finishes and minigames stay native.
    internal static bool IsGadgetMove(RSpecialMoveInstance move) =>
        move is RSpecialMoveInstance_LineLauncher or RSpecialMoveInstance_LineLauncherFlipAndAim or
            RSpecialMoveInstance_FireBatClaw or RSpecialMoveInstance_HarpoonFail or RSpecialMoveInstance_PlaceGooMine;

    internal static bool IsFreeCrouch(RPlayerController controller, RPawnPlayerAnim pawn) =>
        controller.Pawn == pawn && controller.CurrentHidePoint == null &&
        pawn.CurrentSpecialMove == null && pawn.DrivenVehicle == null &&
        pawn.Physics is Actor.EPhysics.PHYS_Walking or Actor.EPhysics.PHYS_None &&
        (pawn.bIsCrouched || controller.bForceCrouch);

    private void ResetSideHandleBlend()
    {
        _sideHandleWeights[0] = _sideHandleWeights[1] = 1f;
        _sideHandleBlendAt = 0;
    }

    private static float AdvanceSideHandleWeight(float weight, bool latched, long elapsed)
    {
        float step = Math.Clamp(elapsed, 0, BatmobileHandles.HandBlendMs) / (float)BatmobileHandles.HandBlendMs;
        return Math.Clamp(weight + (latched ? -step : step), 0f, 1f);
    }

    private string? NativeHandOwner()
    {
        if (_controller is not { IsValid: true, bCinematicMode: false } controller ||
            _pawn is not { IsValid: true } pawn || pawn.Health <= 0 || pawn.Mesh != _mesh ||
            _mesh?.Animations != _tree || pawn.WorldInfo is not { IsValid: true, Pauser: null }) return "pawn or world";
        bool keepGadgetIk = _vehicle == null && AKVRRoomscale.GadgetPoseOverride.KeepIkActive;
        // The seated cockpit view hands over when Batman reaches the seat; fingers follow at the same moment
        // instead of waiting for the boarding move's cockpit flag or the transition camera to finish.
        bool cockpitView = _vehicle != null && AKVRRoomscale.BatmobileCamera.IsCockpitView(_vehicle.Ptr);
        if (pawn.CurrentSpecialMove is { } move &&
            !(keepGadgetIk && AKVRRoomscale.GadgetPoseOverride.IsGadgetSpecialMove(move)) &&
            (_vehicle == null || !(cockpitView && move is RSpecialMoveInstance_DriveCar) &&
                move is not RSpecialMoveInstance_DriveCar { bSwitchedControl: true, bInCockpit: true }))
            return "special move";
        // GADGETFP: gadgets no longer hand the fingers back to the game. Their aim pose plays in an animation slot, so the
        // custom-animation checks below are skipped while one is in use.
        bool gadgetInUse = _vehicle == null && IsUsingGadget(controller, _gadget);
        if (_vehicle == null && controller.AttackButtonHeld) return "attack input";
        if (_vehicle == null)
        {
            if (controller.Pawn != pawn || pawn.DrivenVehicle != null ||
                (pawn.Physics != Actor.EPhysics.PHYS_Walking && !IsFreeCrouch(controller, pawn) && !keepGadgetIk) ||
                (pawn is RPawnPlayer traversal && (traversal.IsGrappling || traversal.bGliding ||
                traversal.GoingToHangFromVantagePoint || traversal.ClimbingBackToVantagePoint || traversal.bClimbingToShimmy ||
                traversal.IsHangingFromGarg()))) return "traversal";
            if ((pawn.CombatMove != null || pawn.RemovingCombatMove != null) && pawn.IsAttacking()) return "attack";
        }
        else if (controller.Pawn != _vehicle || _vehicle.Driver != pawn || _vehicle.bRemoteDrive ||
            (_cockpit?.UsesCockpitBattle(_vehicle.Ptr, pawn.Ptr) != true &&
                (_vehicle.ArmouredMode || _vehicle.bBattleModeControlled || controller.bAimingBatmobile ||
                 controller.bShowingBatmobileAim ||
                 (!cockpitView && controller.PlayerCamera is R3rdPersonCamera { ViewTarget.Target: RPlayerTransitionCameraActor }))) ||
            _cockpit is not { ExitPending: false, ExteriorBattle: false }) return "Batmobile";

        // Steering, throttle and brake may drive authored animation slots, but the seated
        // driver's fingers can follow the controllers independently of those animations.
        if (_vehicle != null) return null;
        if (!_animationGraphReady || _tree == null || (_tree.bRebuildAnimTickArray && _meshNodeCount <= 0))
            return "animation graph";
        if (!gadgetInUse) foreach (var slot in _animationSlots)
        {
            if (!slot.IsValid || !float.IsFinite(slot.NodeTotalWeight)) return "slot unavailable";
            if (!slot.bRelevant && slot.NodeTotalWeight <= ActiveWeight) continue;
            if (slot is AnimNodeSlot { bIsPlayingCustomAnim: true } ||
                slot is AnimNodePlayCustomAnim { bIsPlayingCustomAnim: true }) return "custom animation";
            var children = slot.Children;
            if (children.Count < 0 || children.Count > 64 || children.Count > children.Capacity) return "slot children";
            // Child zero is the regular source. Other weighted children include recovery blends.
            for (int j = 1; j < children.Count; ++j)
            {
                var child = children[j];
                if (child.Weight > ActiveWeight && child.Anim is { IsValid: true } animation &&
                    (animation is not AnimNodeSequence sequence || sequence.AnimSeqName != FName.None))
                    return "custom animation blend";
            }
        }
        return null;
    }

    private void RefreshAnimationSlots(SkeletalMeshComponent mesh, RPawnPlayerAnim pawn)
    {
        if (_tree == null) return;
        var meshNodes = mesh.AnimTickArray;
        var treeNodes = _tree.AnimTickArray;
        var pawnSlots = pawn.SlotNodes;
        int meshCount = CheckedCount(meshNodes);
        int treeCount = CheckedCount(treeNodes);
        int pawnCount = CheckedCount(pawnSlots);
        if (_animationGraphReady && !_tree.bRebuildAnimTickArray && meshCount == _meshNodeCount &&
            treeCount == _treeNodeCount && pawnCount == _pawnSlotCount) return;
        _animationSlots.Clear();
        _meshNodeCount = meshCount;
        _treeNodeCount = treeCount;
        _pawnSlotCount = pawnCount;
        var seen = new HashSet<nint>();
        void Add(AnimNode? node)
        {
            if (node is AnimNodeBlendBase blend && (node is AnimNodeSlot || node is AnimNodePlayCustomAnim) && seen.Add(blend.Ptr))
                _animationSlots.Add(blend);
        }
        for (int i = 0; i < meshCount; ++i) Add(meshNodes[i]);
        for (int i = 0; i < treeCount; ++i) Add(treeNodes[i]);
        for (int i = 0; i < pawnCount; ++i) Add(pawnSlots[i]);
        _animationGraphReady = false;

        // Some player meshes keep their custom nodes only in the tree's child graph.
        var pending = new Stack<AnimNode>();
        var visited = new HashSet<nint>();
        pending.Push(_tree);
        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node.Ptr)) continue;
            if (!node.IsValid || visited.Count > 8192) return;
            Add(node);
            if (node is not AnimNodeBlendBase parent) continue;
            var children = parent.Children;
            int count = CheckedCount(children);
            if (count < 0) return;
            for (int i = 0; i < count; ++i)
                if (children[i].Anim is { } child) pending.Push(child);
        }
        if (_animationSlots.Count > 256) return;
        _workerSlots = new AnimationSlot[_animationSlots.Count];
        for (int i = 0; i < _workerSlots.Length; ++i)
        {
            var slot = _animationSlots[i];
            _workerSlots[i] = new AnimationSlot { Node = slot.Ptr, FlagsOffset = slot is AnimNodeSlot ? 304u : 320u };
        }
        _animationGraphReady = visited.Count > 1 || meshCount > 0 || treeCount > 0;
    }

    private static int CheckedCount<T>(TArray<T> array) =>
        array.Count >= 0 && array.Count <= 8192 && array.Count <= array.Capacity ? array.Count : -1;

    private bool Calibrate(TArray<GameObject.FBoneAtom> atoms)
    {
        if (atoms.Stride != 32 || atoms.Count <= _lastJointBone || atoms.Count > 8192 || atoms.Count > atoms.Capacity) return false;
        Span<Palm> palms = stackalloc Palm[2];
        Span<Vector3> leftDirections = stackalloc Vector3[Joints];
        Span<Vector3> leftAxes = stackalloc Vector3[Joints];
        Span<Quaternion> corrected = stackalloc Quaternion[Joints];
        for (int side = 0; side < 2; ++side)
        {
            if ((_boundHands & (1u << side)) == 0) continue;
            var wrist = atoms[_joints[side, 0].Parent];
            var thumb = atoms[_joints[side, 0].Bone].Translation - wrist.Translation;
            var fingers = atoms[_joints[side, 6].Bone].Translation - wrist.Translation;
            if (!Unit(fingers, out var forward) || !Unit(thumb - Vector3.Dot(thumb, forward) * forward, out var across)) return false;
            palms[side] = new Palm(forward, across, Vector3.Cross(forward, across));
            for (int joint = 0; joint < Joints; ++joint)
            {
                var binding = _joints[side, joint];
                int segment = joint % 3;
                var atom = atoms[binding.Bone];
                if (!Rotation(atom, out var rotation)) return false;
                Vector3 offset = segment == 2 ? atom.Translation - atoms[binding.Parent].Translation :
                    atoms[_joints[side, joint + 1].Bone].Translation - atom.Translation;
                if (!Unit(offset, out var direction)) return false;
                Vector3 axis;
                if (side == 0 || _boundHands == 2)
                {
                    if (joint < 3)
                    {
                        if (!Unit(Vector3.Cross(direction, forward - palms[side].Normal * (side == 0 ? .55f : -.55f)), out axis)) return false;
                    }
                    else axis = side == 0 ? across : -across;
                    leftDirections[joint] = palms[0].ToPalm(direction);
                    leftAxes[joint] = palms[0].ToPalm(axis);
                }
                else
                {
                    var aligned = palms[1].FromPalm(Reflect(leftDirections[joint]));
                    axis = -palms[1].FromPalm(Reflect(leftAxes[joint]));
                    var cross = Vector3.Cross(direction, aligned);
                    float dot = Vector3.Dot(direction, aligned);
                    if (dot < -.95f) return false;
                    rotation = Quaternion.Normalize(new Quaternion(cross, 1 + dot) * rotation);
                    direction = aligned;
                }
                corrected[joint] = rotation;
                Quaternion parent;
                if (segment == 0) { if (!Rotation(wrist, out parent)) return false; }
                else parent = corrected[joint - 1];
                binding.Neutral = Quaternion.Normalize(Quaternion.Conjugate(parent) * rotation);
                binding.Axis = Vector3.Transform(axis, Quaternion.Conjugate(rotation));
                if (segment == 0 && Rotation(wrist, out var wristRotCal))
                    binding.BasePos = Vector3.Transform(atom.Translation - wrist.Translation, Quaternion.Conjugate(wristRotCal));
                Vector3 segWorld = segment == 2 ? (atom.Translation - atoms[binding.Parent].Translation) * 0.72f
                    : atoms[_joints[side, joint + 1].Bone].Translation - atom.Translation;
                binding.SegVec = Vector3.Transform(segWorld, Quaternion.Conjugate(rotation));
                if (joint == 6 && Rotation(wrist, out var wristRotPalm))
                {
                    // Exact palm-facing normal (direction middle finger curls toward under positive flexion)
                    // and palm-forward axis (wrist toward middle finger) in wrist-bone local space.
                    Quaternion invWrist = Quaternion.Conjugate(wristRotPalm);
                    Vector3 flexDir = Vector3.Cross(axis, direction);
                    if (Unit(flexDir, out flexDir))
                        _palmFacingLocal[side] = Vector3.Transform(flexDir, invWrist);
                    if (Unit(direction, out var fwdDir))
                        _palmForwardLocal[side] = Vector3.Transform(fwdDir, invWrist);
                }
                var localForward = Vector3.Transform(direction, Quaternion.Conjugate(rotation));
                var acrossJoint = binding.Axis * (side == 0 ? 1 : -1);
                if (!Unit(acrossJoint - Vector3.Dot(acrossJoint, localForward) * localForward, out acrossJoint)) return false;
                var normal = Vector3.Cross(localForward, acrossJoint);
                binding.Basis = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                    localForward.X, localForward.Y, localForward.Z, 0,
                    acrossJoint.X, acrossJoint.Y, acrossJoint.Z, 0,
                    normal.X, normal.Y, normal.Z, 0, 0, 0, 0, 1));
            }
        }
        return true;
    }

    internal float[]? CaptureNativePose(int side, bool forPreset = true, bool useTracking = false)
    {
        if (side is < 0 or > 1 || !_calibrated || _boundHands != 3 ||
            _mesh is not { IsValid: true } mesh || mesh.Animations != _tree) return null;
        var controller = BmSDK.Framework.Game.GetPlayerController(0);
        var pawn = (controller.Pawn as RVehicleBatmobileBase)?.Driver ?? controller.Pawn;
        if (pawn is not RPawnPlayerAnim { IsValid: true } batman || batman.Mesh != mesh ||
            batman.WorldInfo?.Pauser != null) return null;
        Pose tracked = default;
        if (useTracking && _read?.Invoke((uint)side, out tracked) != 1) return null;
        // Local animation atoms are parent-relative. SpaceBases includes the skeletal controls.
        var atoms = mesh.LocalAtoms;
        if (atoms.Stride != 32 || atoms.Count <= _lastJointBone || atoms.Count > 8192 || atoms.Count > atoms.Capacity) return null;
        var captures = new float[2 * Joints * 4];
        for (int joint = 0; joint < Joints; ++joint)
        {
            var source = _joints[side, joint];
            var other = _joints[1 - side, joint];
            Quaternion local;
            if (useTracking) local = DefaultRotation(tracked, source, joint);
            else if (!Rotation(atoms[source.Bone], out local)) return null;
            var delta = Quaternion.Conjugate(source.Neutral) * local;
            var anatomical = Quaternion.Conjugate(source.Basis) * delta * source.Basis;
            var mirrored = other.Neutral * other.Basis * Mirror(anatomical) * Quaternion.Conjugate(other.Basis);
            WriteCapture(captures, side, joint, forPreset ? source.CaptureSpace.ToReference(local) : local);
            WriteCapture(captures, 1 - side, joint, forPreset ? other.CaptureSpace.ToReference(Quaternion.Normalize(mirrored)) : Quaternion.Normalize(mirrored));
        }
        return captures;
    }

    private float[]? MirroredHold(float[]? right)
    {
        if (right is not { Length: Joints * 4 } || !_calibrated || _boundHands != 3) return null;
        if (ReferenceEquals(right, _mirroredFrom) && _mirrored != null) return _mirrored;
        var left = new float[Joints * 4];
        for (int joint = 0; joint < Joints; ++joint)
        {
            var source = _joints[1, joint];
            var other = _joints[0, joint];
            var local = Quaternion.Normalize(new Quaternion(right[joint * 4], right[joint * 4 + 1], right[joint * 4 + 2], right[joint * 4 + 3]));
            var delta = Quaternion.Conjugate(source.Neutral) * local;
            var anatomical = Quaternion.Conjugate(source.Basis) * delta * source.Basis;
            var mirrored = Quaternion.Normalize(other.Neutral * other.Basis * Mirror(anatomical) * Quaternion.Conjugate(other.Basis));
            left[joint * 4] = mirrored.X; left[joint * 4 + 1] = mirrored.Y; left[joint * 4 + 2] = mirrored.Z; left[joint * 4 + 3] = mirrored.W;
        }
        _mirroredFrom = right;
        _mirrored = left;
        return left;
    }

    // GADGETHOLD: the right hand's animated finger rotations right now (parent space, before our finger controls).
    internal float[]? CaptureRightHold()
    {
        var both = CaptureNativePose(1, forPreset: false);
        if (both == null) return null;
        var right = new float[Joints * 4];
        Array.Copy(both, Joints * 4, right, 0, Joints * 4);
        return right;
    }

    private static void WriteCapture(float[] capture, int side, int joint, Quaternion rotation)
    {
        int i = (side * Joints + joint) * 4;
        capture[i] = rotation.X;
        capture[i + 1] = rotation.Y;
        capture[i + 2] = rotation.Z;
        capture[i + 3] = rotation.W;
    }

    private static Quaternion Mirror(Quaternion q) => new(-q.X, -q.Y, q.Z, q.W);
    private static Pose Corner(int mask) => mask switch
    {
        HandPoseLibrary.SmokeBomb => new Pose { Index = .32f, Thumb = .55f, Grip = .64f },
        HandPoseLibrary.LadderRail => new Pose { Grip = .76f, Index = .72f, Thumb = .88f },
        HandPoseLibrary.LadderRung => new Pose { Grip = .86f, Index = .82f, Thumb = .70f },
        HandPoseLibrary.EnemyHold => new Pose { Grip = .84f, Index = .78f, Thumb = .55f },
        _ => new Pose
        {
            Index = (mask & 1) != 0 ? 1 : 0,
            Thumb = (mask & 2) != 0 ? 1 : 0,
            Grip = (mask & 4) != 0 ? 1 : 0
        }
    };
    private static Quaternion DefaultRotation(Pose pose, Joint joint, int index) =>
        joint.Neutral * Quaternion.CreateFromAxisAngle(joint.Axis, JointAngle(pose, index) * (MathF.PI / 180f));

    private Quaternion PresetRotation(int gesture, int side, int joint)
    {
        var binding = _joints[side, joint];
        var preset = HandPoseTuning.Presets[gesture];
        int finger = joint / 3;
        var rotation = DefaultRotation(Corner(preset?.BaseGestures?[finger] ?? gesture), binding, joint);
        if (preset == null) return rotation;
        if (preset.HasCapture(finger) && preset.Capture is { } capture)
        {
            int i = (side * Joints + joint) * 4;
            rotation = binding.CaptureSpace.FromReference(new Quaternion(capture[i], capture[i + 1], capture[i + 2], capture[i + 3]));
        }
        int offset = joint * 3;
        const float radians = MathF.PI / 180f;
        var adjust = Quaternion.CreateFromAxisAngle(Vector3.UnitY, preset.Degrees[offset] * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, preset.Degrees[offset + 1] * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, preset.Degrees[offset + 2] * radians);
        if (side == 1) adjust = Mirror(adjust);
        return Quaternion.Normalize(rotation * binding.Basis * adjust * Quaternion.Conjugate(binding.Basis));
    }

    private Quaternion TunedRotation(Pose pose, int side, int joint)
    {
        float index = Math.Clamp(pose.Index / .78f, 0, 1);
        float grip = Math.Clamp(pose.Grip / .93f, 0, 1);
        Quaternion result = Quaternion.Identity;
        float total = 0;
        for (int mask = 0; mask < 8; ++mask)
        {
            float weight = ((mask & 1) != 0 ? index : 1 - index) *
                ((mask & 2) != 0 ? pose.Thumb : 1 - pose.Thumb) *
                ((mask & 4) != 0 ? grip : 1 - grip);
            if (weight <= .00001f) continue;
            result = Quaternion.Slerp(result, PresetRotation(mask, side, joint), weight / (total + weight));
            total += weight;
        }
        return result;
    }

    private readonly record struct Palm(Vector3 Forward, Vector3 Across, Vector3 Normal)
    {
        public Vector3 ToPalm(Vector3 v) => new(Vector3.Dot(v, Forward), Vector3.Dot(v, Across), Vector3.Dot(v, Normal));
        public Vector3 FromPalm(Vector3 v) => Forward * v.X + Across * v.Y + Normal * v.Z;
    }
    private static Vector3 Reflect(Vector3 v) => new(v.X, v.Y, -v.Z);
    private static bool Unit(Vector3 v, out Vector3 unit)
    {
        float length = v.LengthSquared();
        unit = float.IsFinite(length) && length > .0001f ? v / MathF.Sqrt(length) : default;
        return unit != default;
    }
    private static bool Rotation(GameObject.FBoneAtom atom, out Quaternion rotation)
    {
        var q = atom.Rotation;
        rotation = new Quaternion(q.X, q.Y, q.Z, q.W);
        if (rotation.LengthSquared() is not (>= .98f and <= 1.02f)) return false;
        rotation = Quaternion.Normalize(rotation);
        return true;
    }
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float JointAngle(Pose p, int joint)
    {
        int segment = joint % 3;
        if (joint < 3) return Lerp(p.Grip * ThumbOpen[segment], ThumbClosed[segment], p.Thumb);
        float curl = joint < 6 ? p.Index : p.Grip;
        float rest = joint < 6 ? Relaxed[segment] * (1 - p.Grip) : Relaxed[segment];
        return Lerp(rest, Closed[segment], curl);
    }
    private AKVRRoomscale.FingerSurfaceSolver.FingerChainInput MakeFingerChain(
        int side, int f, Pose pose, ReadOnlySpan<Quaternion> baseRots)
    {
        const float degToRad = MathF.PI / 180f;
        int j0 = f * 3, j1 = j0 + 1, j2 = j0 + 2;
        var b0 = _joints[side, j0];
        var b1 = _joints[side, j1];
        var b2 = _joints[side, j2];
        return new AKVRRoomscale.FingerSurfaceSolver.FingerChainInput
        {
            BasePos = b0.BasePos,
            BaseRot = Quaternion.Identity,
            Seg0 = b0.SegVec,
            Seg1 = b1.SegVec,
            Seg2 = b2.SegVec,
            Q0 = baseRots[j0],
            Q1 = baseRots[j1],
            Q2 = baseRots[j2],
            Axis0 = b0.Axis,
            Axis1 = b1.Axis,
            Axis2 = b2.Axis,
            Flex0 = JointAngle(pose, j0) * degToRad,
            Flex1 = JointAngle(pose, j1) * degToRad,
            Flex2 = JointAngle(pose, j2) * degToRad,
            Moves0 = f != 0, // Thumb CMC stays in the palm
            Moves1 = true,
            Moves2 = true,
        };
    }

    private AKVRRoomscale.FingerSurfaceSolver.HandInput BuildFingerInput(
        int side, Pose pose, ReadOnlySpan<Quaternion> baseRots,
        AKVRRoomscale.HandContactSolver.HandState handState, float scale) =>
        BuildFingerInput(side, pose, baseRots, handState.ConstrainedPos, handState.ConstrainedRot,
            handState.IsTouching(handState.LastTick), scale);

    private AKVRRoomscale.FingerSurfaceSolver.HandInput BuildFingerInput(
        int side, Pose pose, ReadOnlySpan<Quaternion> baseRots, Vector3 wristPos,
        Quaternion wristRot, bool touching, float scale)
    {
        Vector3 palmFacingWorld = _palmFacingLocal[side].LengthSquared() > 0.25f
            ? Vector3.Transform(_palmFacingLocal[side], wristRot)
            : Vector3.Transform(side == 0 ? -Vector3.UnitZ : Vector3.UnitZ, wristRot);
        Vector3 palmForwardWorld = _palmForwardLocal[side].LengthSquared() > 0.25f
            ? Vector3.Transform(_palmForwardLocal[side], wristRot)
            : Vector3.Transform(side == 0 ? Vector3.UnitX : -Vector3.UnitX, wristRot);

        return new AKVRRoomscale.FingerSurfaceSolver.HandInput
        {
            WristPos = wristPos,
            WristRot = wristRot,
            PalmFacingWorld = palmFacingWorld,
            PalmForwardWorld = palmForwardWorld,
            Scale = scale > 0.01f ? scale : 1f,
            Touching = touching,
            Gripping = pose.Grip > 0.55f,
            HoldingEdge = false,
            F0 = MakeFingerChain(side, 0, pose, baseRots),
            F1 = MakeFingerChain(side, 1, pose, baseRots),
            F2 = MakeFingerChain(side, 2, pose, baseRots),
            F3 = MakeFingerChain(side, 3, pose, baseRots),
            F4 = MakeFingerChain(side, 4, pose, baseRots),
        };
    }

    private static Rotator ToRotator(Quaternion q)
    {
        var x = Vector3.Transform(Vector3.UnitX, q);
        var y = Vector3.Transform(Vector3.UnitY, q);
        var z = Vector3.Transform(Vector3.UnitZ, q);
        float yaw = MathF.Atan2(x.Y, x.X);
        float pitch = MathF.Atan2(x.Z, MathF.Sqrt(x.X * x.X + x.Y * x.Y));
        float roll = -MathF.Atan2(y.Z, z.Z);
        const float degrees = 180f / MathF.PI;
        return new Rotator(pitch * degrees, yaw * degrees, roll * degrees);
    }
}
