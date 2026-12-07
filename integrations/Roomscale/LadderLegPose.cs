using System.IO;
using System.Numerics;
using BmSDK;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

public sealed class LadderLegPose : Script
{
    private static readonly string[] Bones =
        ["Bip01_L_Thigh", "Bip01_L_Calf", "Bip01_L_Foot", "Bip01_R_Thigh", "Bip01_R_Calf", "Bip01_R_Foot"];
    private readonly SkelControlSingleBone?[] _controls = new SkelControlSingleBone?[Bones.Length];
    private Quaternion[,]? _frames;
    private SkeletalMeshComponent? _mesh;
    private AnimTree? _tree;
    private bool _read;
    private float _weight;
    private long _lastTick;

    public override void OnEnterMenu() => Unbind();
    public override void OnUnload() => Unbind();

    public override void OnTick()
    {
        try { UpdatePose(); }
        catch (InvalidOperationException) { Unbind(); }
    }

    private void UpdatePose()
    {
        var controller = Game.GetPlayerController(0);
        var pawn = controller.Pawn as BmSDK.BmGame.RPawnPlayer;
        var hold = pawn is { IsValid: true } && !controller.bCinematicMode &&
            pawn.CurrentSpecialMove == null ? ManualLadder.ForPawn(pawn) : null;
        long now = Environment.TickCount64;
        float elapsed = _lastTick == 0 ? 16 : Math.Clamp(now - _lastTick, 0, 50);
        _lastTick = now;
        if (hold == null || pawn?.Mesh is not { IsValid: true, Animations: AnimTree { IsValid: true } tree } mesh ||
            mesh.AnimTreeTemplate?.Ptr == tree.Ptr || !mesh.bEnableSkeletalMeshSkelControls)
        {
            if (_mesh == null) return;
            if (_mesh?.IsValid != true || _mesh?.Animations?.Ptr != _tree?.Ptr || pawn?.Mesh?.Ptr != _mesh?.Ptr)
                Unbind();
            else if (_weight > 0)
                SetWeight(Math.Max(0, _weight - elapsed / 100f));
            return;
        }

        if (!_read) ReadTracks();
        if (_frames is not { } frames) return;
        if (_tree?.Ptr != tree.Ptr || _mesh?.Ptr != mesh.Ptr)
        {
            Unbind();
            if (!Bind(mesh, tree)) return;
        }

        float travel = hold.LegTravel;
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
        SetWeight(Math.Min(1, _weight + elapsed / 140f));
    }

    private void SetWeight(float weight)
    {
        _weight = weight;
        float eased = weight * weight * (3 - 2 * weight);
        foreach (var control in _controls)
            if (control is { IsValid: true })
                control.ControlStrength = control.StrengthTarget = eased;
    }

    private void ReadTracks()
    {
        _read = true;
        string? folder = Path.GetDirectoryName(Environment.ProcessPath);
        if (folder == null) return;
        string path = Path.Combine(folder, "akvr_ladder_legs.bin");
        if (!File.Exists(path)) return;
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadUInt32() != 0x4C4C4B41) return;
            int steps = reader.ReadInt32();
            if (steps is < 2 or > 120 || reader.BaseStream.Length != 8 + (steps + 1) * Bones.Length * 16)
                return;
            var frames = new Quaternion[steps + 1, Bones.Length];
            for (int f = 0; f <= steps; ++f)
            for (int i = 0; i < Bones.Length; ++i)
            {
                var q = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                if (!(q.LengthSquared() is >= .99f and <= 1.01f)) return;
                frames[f, i] = Quaternion.Normalize(q);
            }
            _frames = frames;
        }
        catch (IOException error)
        {
            BmSDK.Framework.Debug.Log($"AKVR ladder leg track unavailable: {error.Message}");
        }
    }

    private bool Bind(SkeletalMeshComponent mesh, AnimTree tree)
    {
        foreach (string name in Bones)
            if (mesh.MatchRefBone(new FName(name)) < 0) return false;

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
        }
        mesh.InitSkelControls();
        BmSDK.Framework.Debug.Log("AKVR ladder: installed native lower-body ladder tracks");
        return true;
    }

    private void Unbind()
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
                    if (previous != null) previous.NextControl = control.NextControl;
                    else if (control.NextControl is { } next)
                        lists[i] = new AnimTree.FSkelControlListHead { BoneName = entry.BoneName, ControlHead = next };
                    else lists.RemoveAt(i);
                    break;
                }
            }
            if (_mesh is { IsValid: true } mesh && mesh.Animations?.Ptr == tree.Ptr)
                mesh.InitSkelControls();
        }
        Array.Clear(_controls);
        _tree = null;
        _mesh = null;
    }
}
