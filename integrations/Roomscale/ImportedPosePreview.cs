#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;
using Debug = BmSDK.Framework.Debug;

namespace AKVRRoomscale;

// Optional visual test of imported tracks on a live thug. Knight's pose graph
// continues to evaluate; only the named local rotations and the visual lift are overridden.
[Script]
public sealed class ImportedPosePreview : Script
{
    private const int PreviewKey = 0x77; // F8
    private const string Marker = "akvr_imported_pose_preview.enabled";
    private const string Tracks = "akvr_animation_import_probe.tracks.json";
    private const float BlendSeconds = 0.12f;
    private static ImportedPosePreview? _instance;
    private sealed record Binding(int Track, int Bone, int Parent, FName Name, SkelControlSingleBone Control,
        Quaternion? LiveAnchor, Quaternion SourceAnchor, Vector3 LimbAxis);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    private readonly List<Binding> _bindings = new();
    private readonly List<Binding> _distalBindings = new();
    private readonly Dictionary<int, Quaternion> _observedDistal = new();
    private string? _enabledDirectory;
    private long _nextMarkerCheck;
    private bool _keyWasDown;
    private RPawnVillain? _enemy;
    private SkeletalMeshComponent? _mesh;
    private AnimTree? _tree;
    private WorldInfo? _world;
    private ExternalAnimationTracks? _clip;
    private float _started;
    private float _startTrim, _endTrim;
    private bool _lockHorizontal;
    private RPawnCombat? _koAttacker;
    private float? _floorZ;
    private float _floorCorrection;
    private readonly List<(int Bone, float Radius)> _floorBones = new();
    private int _observedBone = -1;
    private Quaternion? _firstObserved;
    private Quaternion? _lastForearmCommand;
    private float _observedDegrees;
    private float _poseErrorSum;
    private int _poseErrorSamples;
    private float _maxDistalStep;
    private string _maxDistalBone = "";
    private int _samples;

    public override void Main() => _instance = this;
    public override void OnLoad() => _instance = this;

    internal static bool IsImportedName(string name) => name.StartsWith("AKVR_Shadow_", StringComparison.Ordinal);

    private static string? TrackPath(string name)
    {
        if (!IsImportedName(name) || name.Length > 63 ||
            name.AsSpan().IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_".AsSpan()) >= 0) return null;
        string? directory = Path.GetDirectoryName(Environment.ProcessPath);
        if (directory is null || !File.Exists(Path.Combine(directory, Marker))) return null;
        string path = name == "AKVR_Shadow_BsAi_Knockout_Uppercut_01"
            ? Path.Combine(directory, Tracks) : Path.Combine(directory, "akvr_imported_enemy_clips", name + ".json");
        return File.Exists(path) ? path : null;
    }

    internal static bool CanPlayReaction(RPawnVillain enemy, ClipChoice choice) =>
        _instance is not null && !choice.Mirror && choice.Turn == 0f && !choice.HasTransform &&
        enemy is { IsValid: true, bDeleteMe: false } && enemy.Class?.Name.ToString() == "RPawnVillainThug" &&
        enemy.Mesh is { IsValid: true, PhysicsWeight: < 0.05f, Animations: AnimTree } && TrackPath(choice.Clip) is not null;

    internal static bool PlayReaction(RPawnVillain enemy, ClipChoice choice, RPawnCombat? koAttacker)
    {
        if (_instance is not { } preview || enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 }) return false;
        try
        {
            if (!CanPlayReaction(enemy, choice) || TrackPath(choice.Clip) is not string path) return false;
            var clip = ExternalAnimationTracks.Read(path);
            if (!string.Equals(clip.Name, choice.Clip, StringComparison.Ordinal))
                throw new InvalidDataException($"Imported track {choice.Clip} is unavailable.");
            preview.Stop();
            preview.Start(enemy, clip, choice);
            preview._koAttacker = koAttacker;
            return true;
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR imported hit pose failed for '{choice.Clip}': {error.Message}");
            if (preview._clip is null) preview.Stop();
            return false;
        }
    }


    public override void OnTick()
    {
        try
        {
            if (_clip is not null)
            {
                Advance();
                return;
            }
            long now = Environment.TickCount64;
            if (now >= _nextMarkerCheck)
            {
                _nextMarkerCheck = now + 1000;
                string? directory = Path.GetDirectoryName(Environment.ProcessPath);
                _enabledDirectory = directory is not null && File.Exists(Path.Combine(directory, Marker)) ? directory : null;
            }
            if (_enabledDirectory is null) return;

            bool down = (GetAsyncKeyState(PreviewKey) & 0x8000) != 0;
            bool pressed = down && !_keyWasDown;
            _keyWasDown = down;
            if (!pressed || GetWindowThreadProcessId(GetForegroundWindow(), out uint pid) == 0 || pid != Environment.ProcessId) return;
            if (Game.GetPlayerController(0) is not { IsValid: true } controller || controller.IsPaused() ||
                controller.Pawn is not RPawnPlayerBm { IsValid: true } player) return;
            var enemy = FindNearestThug(player);
            if (enemy is null)
            {
                Debug.Log("AKVR imported pose preview: no standard thug within eight meters in front of Batman.");
                return;
            }
            Start(enemy, ExternalAnimationTracks.Read(Path.Combine(_enabledDirectory, Tracks)));
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR imported pose preview failed: {error.GetType().Name}: {error.Message}");
            Stop();
        }
    }

    public override void OnUnload()
    {
        if (_instance == this) _instance = null;
        Stop("script unloaded");
    }

    private static RPawnVillain? FindNearestThug(RPawnPlayerBm player)
    {
        if (player.CombatManager is not { IsValid: true } combat) return null;
        float yaw = player.Rotation.Yaw * (MathF.PI / 180f);
        var forward = new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0);
        var enemies = combat.UniqueCombatantList;
        RPawnVillain? closest = null;
        float distanceSquared = 800f * 800f;
        for (int i = 0; i < enemies.Count; i++)
        {
            if (enemies[i].Pawn is not RPawnVillain { IsValid: true, bDeleteMe: false, Health: > 0 } enemy ||
                enemy.Class?.Name.ToString() != "RPawnVillainThug" || enemy.Mesh is not { IsValid: true, PhysicsWeight: < 0.05f }) continue;
            Vector3 delta = enemy.Location - player.Location;
            float length = delta.LengthSquared();
            if (length >= distanceSquared || Vector3.Dot(delta, forward) <= MathF.Sqrt(length)*0.45f) continue;
            distanceSquared = length;
            closest = enemy;
        }
        return closest;
    }

    private void Start(RPawnVillain enemy, ExternalAnimationTracks clip, ClipChoice? choice = null)
    {
        var mesh = enemy.Mesh;
        if (mesh.Animations is not AnimTree { IsValid: true } tree || tree.Ptr == mesh.AnimTreeTemplate?.Ptr ||
            mesh.bIgnoreControllers != 0 || tree.SkelControlLists.Count > 1024)
            throw new InvalidOperationException("Thug does not expose an eligible runtime skeletal-control tree.");
        var lists = tree.SkelControlLists;
        var pelvis = new FName("Bip01_Pelvis");
        var candidates = new List<(int Track, int Bone, FName Name)>();
        for (int track = 1; track < clip.Bones.Length; track++)
        {
            FName name = new(clip.Bones[track]);
            if (name != pelvis && !HasRotation(clip, track)) continue;
            int bone = mesh.MatchRefBone(name);
            if (bone < 0) throw new InvalidDataException($"Animated bone {name} is missing on the live mesh.");
            for (int i = 0; i < lists.Count; i++)
                if (lists[i].BoneName == name)
                    throw new InvalidOperationException($"A native control already owns {name}.");
            candidates.Add((track, bone, name));
        }
        if (candidates.Count is < 2 or > 64 || clip.Bones[0] != "Bip01" || mesh.MatchRefBone(pelvis) < 0)
            throw new InvalidDataException("The clip is missing the supported thug track structure.");

        _enemy = enemy;
        _tree = tree;
        _mesh = mesh;
        _world = Game.GetWorldInfo();
        _started = _world.TimeSeconds;
        float minDuration = Math.Min(0.01f, clip.Duration);
        _startTrim = Math.Clamp(choice?.Start ?? 0f, 0f, clip.Duration - minDuration);
        _endTrim = choice is { End: > 0f } ? Math.Clamp(choice.End, Math.Min(_startTrim + minDuration, clip.Duration), clip.Duration) : clip.Duration;
        _lockHorizontal = choice?.InPlace ?? false;
        _observedBone = mesh.MatchRefBone(new FName("Bip01_L_Forearm"));
        _firstObserved = null;
        _lastForearmCommand = null;
        _observedDegrees = 0f;
        _samples = 0;
        _poseErrorSum = 0f;
        _poseErrorSamples = 0;
        _maxDistalStep = 0f;
        _maxDistalBone = "";
        PrepareFloor(enemy, mesh);
        foreach (var (track, bone, name) in candidates)
        {
            string controlName = $"AKVRImportedPose_{bone}";
            var control = new SkelControlSingleBone(tree, controlName)
            {
                ControlName = new FName(controlName),
                ControlStrength = 0f,
                StrengthTarget = 0f,
                BlendTimeToGo = 0f,
                bSetStrengthFromAnimNode = false,
                bControlledByAnimMetada = false,
                IgnoreAtOrAboveLOD = int.MaxValue,
                BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ParentBoneSpace,
                BoneTranslationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
                bApplyRotation = true,
                bAddRotation = false,
                bApplyTranslation = name == pelvis,
                bAddTranslation = name == pelvis
            };
            if (control.Outer?.Ptr != tree.Ptr || control.NextControl is not null)
                throw new InvalidOperationException("Unexpected skeletal control ownership.");
            int parent = mesh.MatchRefBone(mesh.GetParentBone(name));
            string boneName = name.ToString();
            // Assembled thug meshes keep their own distal joint rest axes. Carry
            // the source excursion over the live local pose for those joints.
            bool distal = IsDistal(boneName);
            var anchor = !clip.HasAnatomicalBake && distal ? ReadLocalRotation(mesh, bone, parent) : null;
            var source = clip.SampleKey(clip.SampleFrame(_startTrim), track).Rotation;
            var binding = new Binding(track, bone, parent, name, control, anchor, source, DistalAxis(clip, boneName));
            _bindings.Add(binding);
            if (distal) _distalBindings.Add(binding);
            lists.Add(new AnimTree.FSkelControlListHead { BoneName = name, ControlHead = control });
        }
        mesh.InitSkelControls();
        var ticks = mesh.SkelControlTickArray;
        foreach (var binding in _bindings)
        {
            int registered = 0;
            for (int i = 0; i < ticks.Count; i++)
                if (ticks[i]?.Ptr == binding.Control.Ptr) registered++;
            if (registered != 1) throw new InvalidOperationException($"Control registration failed on {binding.Name}.");
        }
        _clip = clip;
        Debug.Log($"AKVR imported pose preview started: {clip.Name}, source={(choice is null ? "F8" : "hit")}, bones={_bindings.Count}, mesh={mesh.SkeletalMesh?.GetPathName()}, posePolicy={clip.PosePolicy}");
    }

    private void Advance()
    {
        if (_clip is not { } clip || _enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 } ||
            _mesh is not { IsValid: true, PhysicsWeight: < 0.05f } mesh || _enemy.Mesh?.Ptr != mesh.Ptr ||
            _tree is not { IsValid: true } tree || mesh.Animations?.Ptr != tree.Ptr ||
            _world is not { IsValid: true } world || Game.GetWorldInfo().Ptr != world.Ptr)
        {
            Stop("actor, rig, physics or world changed");
            return;
        }
        float elapsed = world.TimeSeconds - _started;
        float duration = _endTrim - _startTrim;
        float tail = _koAttacker is null ? BlendSeconds : 0.04f;
        if (!float.IsFinite(elapsed) || elapsed < 0f || elapsed > duration + tail)
        {
            Stop(elapsed > duration + tail ? "finished" : "world clock reset");
            return;
        }
        Observe(mesh);
        var frame = clip.SampleFrame(MathF.Min(elapsed + _startTrim, _endTrim));
        var rootOffset = clip.SampleKey(frame, 0).Position - clip.SampleKey(clip.SampleFrame(_startTrim), 0).Position;
        if (_lockHorizontal) rootOffset = new Vector3(0f, 0f, rootOffset.Z);
        float availableBlend = _koAttacker is not null ? elapsed : MathF.Min(elapsed, duration + BlendSeconds - elapsed);
        float strength = Math.Clamp(availableBlend / BlendSeconds, 0f, 1f);
        rootOffset += GroundCorrection(mesh, strength);
        foreach (var binding in _bindings)
        {
            var control = binding.Control;
            var (_, rotation) = clip.SampleKey(frame, binding.Track);
            if (binding.LiveAnchor is Quaternion anchor)
            {
                var delta = Quaternion.Normalize(Quaternion.Conjugate(binding.SourceAnchor) * rotation);
                rotation = Quaternion.Normalize(anchor * LimitDistalRotation(delta, binding.LimbAxis, binding.Name.ToString()));
            }
            control.BoneRotation = GadgetPoseOverride.ToRotator(rotation);
            if (control.bApplyTranslation) control.BoneTranslation = rootOffset;
            control.ControlStrength = strength;
            control.StrengthTarget = strength;
            if (binding.Bone == _observedBone) _lastForearmCommand = strength >= 0.999f ? rotation : null;
        }
    }

    private void Observe(SkeletalMeshComponent mesh)
    {
        if (_lastForearmCommand is not Quaternion expected) return;
        foreach (var distal in _distalBindings)
        {
            if (ReadLocalRotation(mesh, distal.Bone, distal.Parent) is not Quaternion pose) continue;
            if (_observedDistal.TryGetValue(distal.Bone, out var last))
            {
                float step = AngleBetween(last, pose);
                if (step > _maxDistalStep) { _maxDistalStep = step; _maxDistalBone = distal.Name.ToString(); }
            }
            _observedDistal[distal.Bone] = pose;
        }
        var binding = _bindings.Find(b => b.Bone == _observedBone);
        if (binding is null || ReadLocalRotation(mesh, binding.Bone, binding.Parent) is not Quaternion local) return;
        _firstObserved ??= local;
        _samples++;
        _observedDegrees = Math.Max(_observedDegrees, AngleBetween(_firstObserved.Value, local));
        _poseErrorSum += AngleBetween(expected, local);
        _poseErrorSamples++;
    }

    private static Quaternion? ReadLocalRotation(SkeletalMeshComponent mesh, int bone, int parent)
    {
        var atoms = mesh.SpaceBases;
        if (bone < 0 || bone >= atoms.Count || parent < 0 || parent >= atoms.Count) return null;
        var q = FromQuat(atoms[bone].Rotation);
        var p = FromQuat(atoms[parent].Rotation);
        if (MathF.Abs(q.LengthSquared() - 1f) > 0.02f || MathF.Abs(p.LengthSquared() - 1f) > 0.02f) return null;
        return Quaternion.Normalize(Quaternion.Conjugate(p) * q);
    }

    private static float AngleBetween(Quaternion a, Quaternion b) =>
        MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(a, b)), 0f, 1f)) * (360f / MathF.PI);

    private static bool IsDistal(string bone) => bone is "Bip01_Head" or "Bip01_Neck" or
        "Bip01_L_Hand" or "Bip01_R_Hand" or "Bip01_L_Foot" or "Bip01_R_Foot" or "Bip01_L_Toe0" or "Bip01_R_Toe0";

    private void Stop(string reason = "replaced or interrupted")
    {
        var clip = _clip;
        var enemy = _enemy;
        var attacker = _koAttacker;
        var world = _world;
        _clip = null;
        _koAttacker = null;
        try
        {
            foreach (var binding in _bindings)
                if (binding.Control.IsValid)
                {
                    binding.Control.ControlStrength = 0f;
                    binding.Control.StrengthTarget = 0f;
                }
            if (_tree is { IsValid: true } tree)
            {
                var lists = tree.SkelControlLists;
                for (int i = lists.Count - 1; i >= 0; i--)
                    if (_bindings.Exists(binding => lists[i].ControlHead?.Ptr == binding.Control.Ptr)) lists.RemoveAt(i);
                if (_mesh is { IsValid: true } mesh && mesh.Animations?.Ptr == tree.Ptr) mesh.InitSkelControls();
            }
            if (clip is not null)
                Debug.Log($"AKVR imported pose preview ended: {clip.Name}, samples={_samples}, forearmTravel={_observedDegrees:0.0}deg, " +
                    $"forearmTrackingError={(_poseErrorSamples == 0 ? "unavailable" : $"{_poseErrorSum / _poseErrorSamples:0.0}deg")}, " +
                    $"maxDistalStep={_maxDistalStep:0.0}deg bone={_maxDistalBone}, reason={reason}");
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR imported pose preview cleanup failed: {error.Message}");
        }
        finally
        {
            _bindings.Clear();
            _distalBindings.Clear();
            _observedDistal.Clear();
            _floorBones.Clear();
            _enemy = null;
            _mesh = null;
            _tree = null;
            _world = null;
        }
        if (clip is not null && enemy is { IsValid: true, bDeleteMe: false, Health: > 0 } &&
            attacker is { IsValid: true } && world is { IsValid: true } && Game.GetWorldInfo().Ptr == world.Ptr)
            EnemyAnimPlayer.FinishDeferredKo(enemy, attacker);
    }

    private static bool HasRotation(ExternalAnimationTracks clip, int track)
    {
        Quaternion initial = clip.GetKey(0, track).Rotation;
        for (int i = 1; i < clip.Frames.Length; i++)
            if (MathF.Abs(Quaternion.Dot(initial, clip.GetKey(i, track).Rotation)) < 0.99999f) return true;
        return false;
    }

    private static Vector3 DistalAxis(ExternalAnimationTracks clip, string name)
    {
        string? child = name switch
        {
            "Bip01_Head" => "Bip01_HeadNub",
            "Bip01_Neck" => "Bip01_Head",
            "Bip01_L_Hand" => "Bip01_L_Finger2",
            "Bip01_R_Hand" => "Bip01_R_Finger2",
            "Bip01_L_Foot" => "Bip01_L_Toe0",
            "Bip01_R_Foot" => "Bip01_R_Toe0",
            "Bip01_L_Toe0" => "Bip01_L_Toe0Nub",
            "Bip01_R_Toe0" => "Bip01_R_Toe0Nub",
            _ => null
        };
        int index = child is null ? -1 : Array.IndexOf(clip.Bones, child);
        var axis = index < 0 ? Vector3.UnitX : clip.GetKey(0, index).Position;
        return axis.LengthSquared() > 0.0001f ? Vector3.Normalize(axis) : Vector3.UnitX;
    }

    internal static Quaternion LimitDistalRotation(Quaternion delta, Vector3 axis, string name)
    {
        bool toe = name.EndsWith("Toe0", StringComparison.Ordinal);
        bool foot = name.EndsWith("Foot", StringComparison.Ordinal);
        bool head = name is "Bip01_Head" or "Bip01_Neck";
        float swingLimit = toe ? 24f : foot ? 42f : head ? 38f : 65f;
        float twistLimit = toe ? 8f : foot ? 15f : head ? 27f : 36f;
        var twist = new Quaternion(axis * Vector3.Dot(new Vector3(delta.X, delta.Y, delta.Z), axis), delta.W);
        if (twist.LengthSquared() < 1e-8f) twist = Quaternion.Identity;
        else twist = Quaternion.Normalize(twist);
        var swing = Quaternion.Normalize(delta * Quaternion.Conjugate(twist));
        return Quaternion.Normalize(LimitAngle(swing, swingLimit) * LimitAngle(twist, twistLimit));
    }

    private static Quaternion LimitAngle(Quaternion value, float maxDegrees)
    {
        float angle = AngleBetween(Quaternion.Identity, value);
        return angle <= maxDegrees ? value : Quaternion.Slerp(Quaternion.Identity, value, maxDegrees / angle);
    }

    private void PrepareFloor(RPawnVillain enemy, SkeletalMeshComponent mesh)
    {
        _floorZ = null;
        _floorCorrection = 0f;
        _floorBones.Clear();
        Vector3 start = enemy.Location;
        var hit = enemy.Trace(out Vector3 point, out Vector3 normal, start - 240f * Vector3.UnitZ, start,
            BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
        if (hit is not { IsValid: true } || normal.Z < 0.85f || !float.IsFinite(point.Z)) return;
        _floorZ = point.Z;
        foreach (var (name, radius) in new (string, float)[] {
            ("Bip01_Head", 13f), ("Bip01_Spine2", 14f), ("Bip01_Pelvis", 13f),
            ("Bip01_L_Hand", 4f), ("Bip01_R_Hand", 4f), ("Bip01_L_Calf", 6f),
            ("Bip01_R_Calf", 6f), ("Bip01_L_Toe0Nub", 3f), ("Bip01_R_Toe0Nub", 3f) })
        {
            int bone = mesh.MatchRefBone(new FName(name));
            if (bone >= 0) _floorBones.Add((bone, radius));
        }
    }

    private Vector3 GroundCorrection(SkeletalMeshComponent mesh, float strength)
    {
        if (_floorZ is not float floor || _floorBones.Count == 0) return Vector3.Zero;
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        if (MathF.Abs(rotation.LengthSquared() - 1f) > 0.02f) return Vector3.Zero;
        rotation = Quaternion.Normalize(rotation);
        if (strength < 0.99f)
            return Vector3.Transform(_floorCorrection * Vector3.UnitZ, Quaternion.Conjugate(rotation));
        var atoms = mesh.SpaceBases;
        float lowest = float.PositiveInfinity;
        foreach (var (bone, radius) in _floorBones)
            if (bone < atoms.Count)
                lowest = Math.Min(lowest, component.Translation.Z + Vector3.Transform(atoms[bone].Translation, rotation).Z - radius);
        if (!float.IsFinite(lowest)) return Vector3.Zero;
        // The last evaluated pose includes the previous correction. Subtract
        // it from the measurement before computing the new lift.
        float wanted = Math.Clamp(floor + 1.5f - lowest + _floorCorrection, 0f, 60f);
        _floorCorrection += Math.Clamp(wanted - _floorCorrection, -8f, 15f);
        return Vector3.Transform(_floorCorrection * Vector3.UnitZ, Quaternion.Conjugate(rotation));
    }

    private static Quaternion FromQuat(GameObject.FQuat q) => new(q.X, q.Y, q.Z, q.W);
}
