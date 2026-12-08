using System.IO;
using System.Numerics;
using BmSDK;
using BmSDK.BmScript;
using BmSDK.Framework;
using BmSDK.Engine;

namespace AKVRRoomscale;

internal sealed class LadderLegPose
{
    private static readonly string[] Bones =
        ["Bip01_L_Thigh", "Bip01_L_Calf", "Bip01_L_Foot", "Bip01_R_Thigh", "Bip01_R_Calf", "Bip01_R_Foot"];
    private readonly SkelControlSingleBone?[] _controls = new SkelControlSingleBone?[Bones.Length];
    private readonly SkelControlLimb?[] _footTargets = new SkelControlLimb?[2];
    private readonly SkelControlSingleBone?[] _bootAngles = new SkelControlSingleBone?[2];
    private readonly int[] _boneIndices = new int[Bones.Length];
    private readonly int[] _toeIndices = new int[2];
    private readonly Vector3[] _entry = new Vector3[2];
    private readonly Vector3[] _bootOffset = new Vector3[2];
    private readonly Quaternion[] _plantedRotation = new Quaternion[2];
    private readonly float[] _bootWeight = new float[2];
    private readonly bool[] _footReady = new bool[2];
    private bool _captured;
    private int _leadingFoot, _firstRung, _direction;
    private Quaternion[,]? _frames;
    private SkeletalMeshComponent? _mesh;
    private AnimTree? _tree;
    private nint _failedTree;
    private bool _read;
    private float _weight;
    private long _lastTick;

    internal void Update(SkeletalMeshComponent mesh, AnimTree tree, ManualLadder? hold,
        TArray<GameObject.FBoneAtom> poses, GameObject.FBoneAtom component, Quaternion rotation, long now)
    {
        float elapsed = _lastTick == 0 ? 16 : Math.Clamp(now - _lastTick, 0, 50);
        _lastTick = now;
        if (hold == null)
        {
            _captured = false;
            if (_mesh == null) return;
            if (_mesh?.IsValid != true || _mesh.Animations?.Ptr != _tree?.Ptr || mesh.Ptr != _mesh.Ptr)
                Unbind();
            else if (_weight > 0)
                SetWeight(Math.Max(0, _weight - elapsed / 100f));
            return;
        }

        if (!_read) ReadTracks();
        if (_frames is not { } frames) return;
        if (_tree?.Ptr != tree.Ptr || _mesh?.Ptr != mesh.Ptr)
        {
            if (_failedTree == tree.Ptr) return;
            Unbind();
            try
            {
                if (!Bind(mesh, tree))
                    throw new InvalidOperationException("ladder leg bones missing from active skeleton");
            }
            catch (InvalidOperationException error)
            {
                _failedTree = tree.Ptr;
                Unbind();
                BmSDK.Framework.Debug.Log($"AKVR ladder: lower-body tracks could not bind: {error.Message}");
                return;
            }
        }

        if (!_captured)
            CaptureMount(hold, poses, component, rotation);
        float travel = hold.LegTravel;
        if (_direction == 0 && MathF.Abs(travel) >= .1f)
            _direction = travel < 0 ? -1 : 1;
        UpdateFootTargets(hold, travel);
        float phase = LadderGripMotion.LegPhase(travel);
        int steps = frames.GetLength(0) - 1;
        float sample = phase * steps;
        int a = Math.Min(steps - 1, (int)sample);
        int b = (a + 1) % steps;
        float motionWeight = Math.Clamp(MathF.Abs(travel) / 12, 0, 1);
        for (int i = 0; i < _controls.Length; ++i)
        {
            var step = Quaternion.Slerp(frames[a + 1, i], frames[b + 1, i], sample - a);
            var pose = Quaternion.Slerp(frames[0, i], step, motionWeight);
            _controls[i]!.BoneRotation = GadgetPoseOverride.ToRotator(pose);
        }
        // A stationary grab keeps the mounting pose at rest. Actual movement
        // kicks off the first step and sets the pace of the animation.
        float startWeight = _direction == 0 ? 0f : Math.Clamp(MathF.Abs(travel) / 4f, 0f, 1f);
        SetWeight(Math.Min(startWeight, _weight + elapsed / 85f));
    }

    private void CaptureMount(ManualLadder hold, TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion rotation)
    {
        _captured = true;
        _direction = 0;
        _leadingFoot = hold.HasGrip(1) ? 0 : 1;
        var worldToLadder = hold.WorldToLadder;
        Vector3 inward = Vector3.Normalize(Vector3.TransformNormal(new(0, -hold.LadderSide, 0), hold.LadderToWorld));
        Vector3 World(Vector3 point) =>
            component.Translation + Vector3.Transform(point * component.Scale, rotation);

        float ankleHeight = 0f;
        int count = 0;
        for (int side = 0; side < 2; side++)
        {
            int i = side * 3;
            _footReady[side] = false;
            if ((uint)_boneIndices[i] >= (uint)poses.Count || (uint)_boneIndices[i + 1] >= (uint)poses.Count ||
                (uint)_boneIndices[i + 2] >= (uint)poses.Count || (uint)_toeIndices[side] >= (uint)poses.Count ||
                _footTargets[side] is not { IsValid: true } limb)
                continue;

            var ankle = poses[_boneIndices[i + 2]];
            if (!ArmIkProbe.TryGetLimbAxis(poses[_boneIndices[i]], poses[_boneIndices[i + 1]], ankle,
                    out var axis, out bool inverted))
                continue;
            Vector3 ankleWorld = World(ankle.Translation);
            Vector3 toe = World(poses[_toeIndices[side]].Translation) - ankleWorld;
            Vector3 heading = new(toe.X, toe.Y, 0);
            if (!(heading.LengthSquared() > 4f)) continue;
            float yaw = MathF.Atan2(Vector3.Cross(heading, inward).Z, Vector3.Dot(heading, inward));
            if (!ArmIkProbe.TryReadPose(ankle, out var ankleRotation)) continue;
            _plantedRotation[side] = Quaternion.Normalize(
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw) * rotation * ankleRotation);
            _entry[side] = Vector3.Transform(ankleWorld, worldToLadder);
            Vector3 localToe = Vector3.TransformNormal(toe, worldToLadder);
            Vector3 localHeading = Vector3.TransformNormal(heading, worldToLadder);
            _bootOffset[side] = new(hold.LadderSide * (side == 0 ? -12f : 12f),
                hold.LadderSide * Math.Clamp(localHeading.Length(), 8f, 22f), Math.Clamp(4f - localToe.Z, 6f, 16f));
            limb.BoneAxis = axis;
            limb.bInvertBoneAxis = inverted;
            _footReady[side] = true;
            ankleHeight += _entry[side].Z - _bootOffset[side].Z;
            count++;
        }

        var rungs = hold.FootRungs;
        _firstRung = 0;
        BmSDK.Framework.Debug.Log($"AKVR ladder mount: calibrated {count}/2 boot contacts");
        if (count == 0) return;
        ankleHeight /= count;
        for (int i = 1; i < rungs.Length; i++)
            if (MathF.Abs(rungs[i].Start.Z - ankleHeight) < MathF.Abs(rungs[_firstRung].Start.Z - ankleHeight))
                _firstRung = i;
    }

    private void UpdateFootTargets(ManualLadder hold, float travel)
    {
        var rungs = hold.FootRungs;
        if (rungs.Length < 2 || _direction == 0) return;
        var matrix = hold.LadderToWorld;
        int direction = travel * _direction >= 0f ? _direction : -_direction;
        Vector3 toeLiftAxis = Vector3.Normalize(Vector3.Cross(-hold.LadderOutward, Vector3.UnitZ));
        for (int side = 0; side < 2; side++)
        {
            if (!_footReady[side] || _footTargets[side] is not { IsValid: true } limb ||
                _bootAngles[side] is not { IsValid: true } boot)
                continue;
            var step = LadderGripMotion.StepFoot(rungs, _entry[side], _bootOffset[side],
                _firstRung, direction, side == _leadingFoot, MathF.Abs(travel));
            limb.EffectorLocation = Vector3.Transform(step.Ankle, matrix);
            // Knees bend toward the ladder. A small lateral offset separates
            // the two knees when both feet are on neighboring rungs.
            var kneePole = (step.Ankle + new Vector3(hold.LadderSide * (side == 0 ? -8f : 8f), -hold.LadderSide * 39f, 28f));
            limb.JointTargetLocation = Vector3.Transform(kneePole, matrix);
            float toeLift = (1f - step.Planted) * (10f * MathF.PI / 180f);
            Quaternion bootRotation = Quaternion.CreateFromAxisAngle(toeLiftAxis, toeLift) * _plantedRotation[side];
            boot.BoneRotation = GadgetPoseOverride.ToRotator(bootRotation);
            _bootWeight[side] = float.Lerp(.7f, 1f, step.Planted);
        }
    }

    private void SetWeight(float weight)
    {
        _weight = weight;
        float eased = weight * weight * (3 - 2 * weight);
        foreach (var control in _controls)
            if (control is { IsValid: true })
                control.ControlStrength = control.StrengthTarget = eased;
        for (int side = 0; side < 2; side++)
        {
            float contact = _footReady[side] ? eased : 0f;
            if (_footTargets[side] is { IsValid: true } limb)
                limb.ControlStrength = limb.StrengthTarget = contact;
            if (_bootAngles[side] is { IsValid: true } boot)
                boot.ControlStrength = boot.StrengthTarget = contact * _bootWeight[side];
        }
    }

    private void ReadTracks()
    {
        _read = true;
        string? folder = Path.GetDirectoryName(Environment.ProcessPath);
        if (folder == null) return;
        string path = Path.Combine(folder, "akvr_ladder_legs.bin");
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadUInt32() != 0x4C4C4B41) throw new InvalidDataException("invalid ladder track signature");
            int steps = reader.ReadInt32();
            if (steps is < 2 or > 120 || reader.BaseStream.Length != 8 + (steps + 1) * Bones.Length * 16)
                throw new InvalidDataException("invalid ladder frame count");
            var frames = new Quaternion[steps + 1, Bones.Length];
            for (int f = 0; f <= steps; ++f)
            for (int i = 0; i < Bones.Length; ++i)
            {
                var q = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                if (!(q.LengthSquared() is >= .99f and <= 1.01f)) throw new InvalidDataException("invalid ladder bone rotation");
                frames[f, i] = Quaternion.Normalize(q);
            }
            _frames = frames;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            BmSDK.Framework.Debug.Log($"AKVR ladder leg track unavailable: {error.Message}");
        }
    }

    private bool Bind(SkeletalMeshComponent mesh, AnimTree tree)
    {
        for (int i = 0; i < Bones.Length; i++)
        {
            _boneIndices[i] = mesh.MatchRefBone(new FName(Bones[i]));
            if (_boneIndices[i] < 0) return false;
        }
        _toeIndices[0] = mesh.MatchRefBone(new FName("Bip01_L_Toe0"));
        _toeIndices[1] = mesh.MatchRefBone(new FName("Bip01_R_Toe0"));

        _mesh = mesh;
        _tree = tree;
        var lists = tree.SkelControlLists;
        for (int i = 0; i < Bones.Length; ++i)
        {
            var bone = new FName(Bones[i]);
            string name = "AKVRLadder_" + Bones[i];
            var control = new SkelControlSingleBone(tree, name)
            {
                ControlName = new FName(name),
                bApplyRotation = true,
                bAddRotation = false,
                bApplyTranslation = false,
                BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ParentBoneSpace,
                IgnoreAtOrAboveLOD = int.MaxValue,
                ControlStrength = 0,
                StrengthTarget = 0,
                bSetStrengthFromAnimNode = false,
                bControlledByAnimMetada = false
            };
            int slot = 0;
            while (slot < lists.Count && lists[slot].BoneName != bone) ++slot;
            if (slot == lists.Count)
                lists.Add(new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control });
            else if (lists[slot].ControlHead is { IsValid: true } head)
            {
                var tail = head;
                for (int link = 0; tail.NextControl is { IsValid: true } next; ++link)
                {
                    if (link == 64) throw new InvalidOperationException("Ladder leg control chain did not end");
                    tail = next;
                }
                tail.NextControl = control;
            }
            else lists[slot] = new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control };
            _controls[i] = control;
            if (i % 3 != 2) continue;

            int side = i / 3;
            var limb = new SkelControlLimb(tree, name + "_Contact")
            {
                ControlName = new FName(name + "_Contact"),
                ControlStrength = 0f,
                StrengthTarget = 0f,
                IgnoreAtOrAboveLOD = int.MaxValue,
                bSetStrengthFromAnimNode = false,
                bControlledByAnimMetada = false,
                EffectorLocationSpace = SkelControlBase.EBoneControlSpace.BCS_WorldSpace,
                JointTargetLocationSpace = SkelControlBase.EBoneControlSpace.BCS_WorldSpace,
                bTakeRotationFromEffectorSpace = false,
                bMaintainEffectorRelRot = false,
                bAllowStretching = false,
                StretchRollBoneName = FName.None,
            };
            var boot = new SkelControlSingleBone(tree, name + "_Plant")
            {
                ControlName = new FName(name + "_Plant"),
                ControlStrength = 0f,
                StrengthTarget = 0f,
                IgnoreAtOrAboveLOD = int.MaxValue,
                bSetStrengthFromAnimNode = false,
                bControlledByAnimMetada = false,
                bApplyRotation = true,
                bAddRotation = false,
                bApplyTranslation = false,
                BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_WorldSpace
            };
            control.NextControl = limb;
            limb.NextControl = boot;
            _footTargets[side] = limb;
            _bootAngles[side] = boot;
        }
        mesh.InitSkelControls();
        BmSDK.Framework.Debug.Log("AKVR ladder: installed native lower-body ladder tracks");
        return true;
    }

    internal void Unbind()
    {
        SetWeight(0);
        if (_tree is { IsValid: true } tree)
        {
            var lists = tree.SkelControlLists;
            for (int i = lists.Count - 1; i >= 0; --i)
            {
                var entry = lists[i];
                SkelControlBase? previous = null;
                for (var control = entry.ControlHead; control is { IsValid: true }; control = control.NextControl)
                {
                    if (!Array.Exists(_controls, owned => owned?.Ptr == control.Ptr))
                    {
                        previous = control;
                        continue;
                    }
                    var nextControl = control.NextControl;
                    if (Array.Exists(_footTargets, owned => owned?.Ptr == nextControl?.Ptr && owned != null))
                        nextControl = nextControl!.NextControl?.NextControl;
                    if (previous != null) previous.NextControl = nextControl;
                    else if (nextControl is { } next)
                        lists[i] = new AnimTree.FSkelControlListHead { BoneName = entry.BoneName, ControlHead = next };
                    else lists.RemoveAt(i);
                    break;
                }
            }
            if (_mesh is { IsValid: true } mesh && mesh.Animations?.Ptr == tree.Ptr)
                mesh.InitSkelControls();
        }
        Array.Clear(_controls);
        Array.Clear(_footTargets);
        Array.Clear(_bootAngles);
        Array.Clear(_footReady);
        _captured = false;
        _tree = null;
        _mesh = null;
    }
}
