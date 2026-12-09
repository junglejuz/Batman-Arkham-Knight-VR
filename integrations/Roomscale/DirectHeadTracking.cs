using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

internal sealed class DirectHeadTracking
{
    private const string ControlName = "AKVR_DirectHead";
    private int _headIndex = -1;

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    internal struct Pose
    {
        public ulong Tick, Generation, Recenter;
        public float Pitch, Yaw, Roll, Heading;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadPose(out Pose pose);

    private SkeletalMeshComponent? _mesh;
    private AnimTree? _tree;
    private SkeletalMesh? _asset;
    private SkelControlSingleBone? _control;
    private Quaternion? _neutral;
    private long _nextBind, _calibrateAt, _lastTick;
    private float _strength;
    private bool _fault, _reportedUnready;

    private static bool VerifiedBones(SkeletalMeshComponent mesh, FName head) =>
        mesh.MatchRefBone(head) >= 0 && mesh.GetParentBone(head) == new FName("Bip01_Neck");

    internal static void Prepare(SkeletalMeshComponent mesh, AnimTree tree)
    {
        var head = new FName("Bip01_Head");
        if (!VerifiedBones(mesh, head)) return;
        var name = new FName(ControlName);
        var lists = tree.SkelControlLists;
        if (lists.Count <= 0 || lists.Count >= 2048) return;
        SkelControlBase? tail = null;
        for (int i = 0; i < lists.Count; ++i)
        {
            if (lists[i].BoneName != head) continue;
            if (tail != null || lists[i].ControlHead is not { IsValid: true } start) return;
            tail = start;
            int count = 0;
            while (true)
            {
                if (++count > 32 || !tail.IsValid || tail.Outer != tree || tail.ControlName == name) return;
                if (tail.NextControl is not { } next) break;
                tail = next;
            }
        }

        var control = new SkelControlSingleBone(tree, ControlName)
        {
            ControlName = name,
            ControlStrength = 0f,
            StrengthTarget = 0f,
            BlendTimeToGo = 0f,
            bSetStrengthFromAnimNode = false,
            bControlledByAnimMetada = false,
            bApplyTranslation = false,
            bApplyRotation = true,
            bAddRotation = false,
            bRemoveMeshRotation = false,
            BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
        };
        if (control.Outer != tree || control.NextControl != null) return;
        if (tail == null) lists.Add(new AnimTree.FSkelControlListHead { BoneName = head, ControlHead = control });
        else tail.NextControl = control;
    }

    internal void Tick(RPawnPlayerAnim pawn, SkeletalMeshComponent mesh, ReadPose? read, bool log, bool grapple, bool railExit)
    {
        if (read == null || (_fault && mesh == _mesh && mesh.Animations == _tree && mesh.SkeletalMesh == _asset)) return;
        try { Apply(pawn, mesh, read, log, grapple, railExit); }
        catch (Exception ex)
        {
            _fault = true;
            Release();
            Debug.Log($"AKVR direct head disabled for this session: {ex.Message}");
        }
    }

    private void Apply(RPawnPlayerAnim pawn, SkeletalMeshComponent mesh, ReadPose read, bool log, bool grapple, bool railExit)
    {
        if (read(out Pose sample) == 0 || !mesh.bEnableSkeletalMeshSkelControls ||
            mesh.Animations is not AnimTree tree ||
            pawn.Anim is not { IsValid: true } anim ||
            (!grapple && !railExit && !(pawn is RPawnPlayer batman && (MotionCombat.OwnsGestureView(batman) || BatmanGestureAnimation.OwnsPose(batman))) &&
             anim.IsInAnyNonAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact)))
        {
            Release();
            return;
        }

        long now = Environment.TickCount64;
        if (_mesh != mesh || _tree != tree || _asset != mesh.SkeletalMesh)
        {
            Reset();
            _mesh = mesh;
            _asset = mesh.SkeletalMesh;
            _tree = tree;
            _headIndex = mesh.MatchRefBone(new FName("Bip01_Head"));
        }
        if (_control is not { IsValid: true })
        {
            if (now < _nextBind) return;
            _nextBind = now + 1000;
            _control = FindRegisteredControl(mesh, tree);
            if (_control == null)
            {
                if (!_reportedUnready) Debug.Log("AKVR direct head waiting for a registered Batman head control.");
                _reportedUnready = true;
                return;
            }
            _calibrateAt = now + 250;
            Debug.Log("AKVR direct head registered. Stand still and look straight ahead to calibrate.");
        }

        var poses = mesh.SpaceBases;
        if (_headIndex < 0 || poses.Count <= _headIndex || poses.Count > poses.Capacity ||
            !ReadRotation(poses[_headIndex].Rotation, out var head) ||
            !ReadRotation(mesh.LocalToWorldBoneAtom.Rotation, out var component))
        {
            Release();
            return;
        }
        float bodyYaw = (grapple || railExit) && _neutral != null ? sample.Heading : pawn.Rotation.Yaw;
        if (!float.IsFinite(bodyYaw)) { Release(); return; }
        var body = HeadPoseMath.Rotation(0f, bodyYaw, 0f);
        if (_neutral is not Quaternion neutral)
        {
            if (now < _calibrateAt || pawn.Velocity.LengthSquared() > 25f ||
                MathF.Abs(sample.Pitch) > 8f || MathF.Abs(sample.Yaw) > 8f || MathF.Abs(sample.Roll) > 8f ||
                MathF.Abs(HeadPoseMath.Wrap(sample.Heading - bodyYaw)) > 10f ||
                anim.IsInAnyAutomaticTransition(RAnimUtil.EFuzziness.FUZZ_Exact, out _)) return;
            neutral = Quaternion.Normalize(Quaternion.Conjugate(body) * component * head);
            _neutral = neutral;
            Debug.Log("AKVR direct head neutral captured.");
        }

        float yaw = HeadPoseMath.Wrap(sample.Heading + sample.Yaw - bodyYaw);
        Vector3 target = HeadPoseMath.Target(sample.Pitch, yaw, sample.Roll);
        if (railExit) target.Y = yaw;
        Quaternion world = body * HeadPoseMath.Rotation(target.X, target.Y, target.Z) * neutral;
        Vector3 rotation = HeadPoseMath.Angles(Quaternion.Normalize(Quaternion.Conjugate(component) * world));
        // Start on the first eligible tick and only blend when taking control back.
        const float EngageBlendMs = 40f;
        float elapsed = _lastTick == 0 ? 16f : Math.Clamp(now - _lastTick, 0, 40);
        _strength = MathF.Min(1f, _strength + elapsed / EngageBlendMs);
        _lastTick = now;
        float strength = _strength * (railExit ? 1f : HeadPoseMath.RearInfluence(yaw));
        _control.BoneRotation = new Rotator(rotation.X, rotation.Y, rotation.Z);
        _control.ControlStrength = strength;
        _control.StrengthTarget = strength;
        if (log)
        {
            var measured = HeadPoseMath.Angles(Quaternion.Normalize(Quaternion.Conjugate(body) * component * head * Quaternion.Conjugate(neutral)));
            Debug.Log($"AKVR direct head: sample={sample.Tick}/{sample.Generation}/{sample.Recenter} " +
                $"hmd={sample.Pitch:F1},{sample.Yaw:F1},{sample.Roll:F1} " +
                $"target={target.X:F1},{target.Y:F1},{target.Z:F1} measured={measured.X:F1},{measured.Y:F1},{measured.Z:F1} strength={strength:F2}");
        }
    }

    private SkelControlSingleBone? FindRegisteredControl(SkeletalMeshComponent mesh, AnimTree tree)
    {
        if (!VerifiedBones(mesh, new FName("Bip01_Head"))) return null;
        var instances = mesh.SkelControlInstances;
        var ticks = mesh.SkelControlTickArray;
        if (instances.Count <= 0 || instances.Count > 2048 || ticks.Count > 2048) return null;
        var name = new FName(ControlName);
        for (int i = 0; i < instances.Count; ++i)
        {
            var entry = instances[i];
            if (entry.MainBone != _headIndex || entry.Control is not SkelControlSingleBone control ||
                !control.IsValid || control.Outer != tree || control.ControlName != name ||
                !string.IsNullOrEmpty(control.InitErrors.ToString())) continue;
            int count = 0;
            for (int j = 0; j < ticks.Count; ++j)
                if (ticks[j] == control) ++count;
            if (count == 1) return control;
        }
        return null;
    }

    private static bool ReadRotation(GameObject.FQuat value, out Quaternion rotation)
    {
        rotation = new(value.X, value.Y, value.Z, value.W);
        float length = rotation.LengthSquared();
        if (!float.IsFinite(length) || length < .9f || length > 1.1f) return false;
        rotation = Quaternion.Normalize(rotation);
        return true;
    }

    internal void Release()
    {
        if (_lastTick != 0 && _control is { IsValid: true } control &&
            _tree is { IsValid: true } && control.Outer == _tree)
        {
            control.StrengthTarget = 0f;
            control.ControlStrength = 0f;
            control.BoneRotation = default;
        }
        _lastTick = 0;
        _strength = 0f;
    }

    internal void Reset()
    {
        Release();
        _mesh = null;
        _tree = null;
        _control = null;
        _neutral = null;
        _nextBind = 0;
        _fault = false;
        _reportedUnready = false;
    }
}
