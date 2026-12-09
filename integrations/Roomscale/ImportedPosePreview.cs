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
internal sealed class ImportedPosePreview
{
    private const int PreviewKey = 0x77; // F8
    private const string Marker = "akvr_imported_pose_preview.enabled";
    private const string Tracks = "akvr_animation_import_probe.tracks.json";
    private const float BlendSeconds = 0.12f;
    // The tuner places Stand_Idle_Combat in a frame with +X away from Batman
    // and +Y to his right. Its pelvis-to-chest cross shoulder axis points back.
    private const float TunerOpeningBackYaw = 41.00427f * MathF.PI / 180f;
    private static ImportedPosePreview? _instance;
    private static readonly Dictionary<nint, ImportedPosePreview> Active = new();
    private static readonly Dictionary<nint, ImportedPosePreview> PoseClocks = new();
    private static readonly Dictionary<string, (DateTime Stamp, long Length, ExternalAnimationTracks Clip)> DecodedTracks =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<(nint Enemy, ImportedPosePreview Session)> TickSessions = new();
    private const int MaxActive = 8;
    private static int _gameThread;
    private sealed record Binding(int Track, int Bone, int Parent, FName Name, SkelControlSingleBone Control,
        Quaternion? LiveAnchor, Quaternion SourceAnchor, Vector3 LimbAxis, Quaternion? OpeningPose);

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
    private float? _releaseAt;
    private float _startTrim, _endTrim;
    private bool _lockHorizontal;
    private bool _standingContact;
    private bool _pelvisComponentSpace;
    private Vector3 _startPawnLocation;
    private float _maxPawnTravel;
    private bool _fixedPelvis;
    private Vector3 _pelvisAnchorLocal, _pelvisAnchorWorld;
    private Vector3? _openingPelvis;
    private string _recoveryMode = "";
    private RPawnCombat? _koAttacker;
    private Action<RPawnVillain>? _onFloorKnockdown;
    private bool _groundTakedownMode;
    private bool _holdEndPose;
    private float _groundTakedownBlendSeconds = 0.03f;
    private Vector3 _groundTakedownForward = Vector3.UnitX;
    private Vector3? _groundTakedownOpeningPelvis;
    private (Vector3 Point, Vector3 Normal)? _floor;
    private float _floorCorrection;
    private float _floorApplied;
    private float _maxFloorLift;
    private float _maxFloorStep;
    private float _lastPoseTime;
    private bool _vaultContact;
    // Shadow-style root motion: the clip's horizontal travel moves the enemy's capsule (collision-checked)
    // instead of sliding the pelvis away from it, so a reaction that throws the enemy back carries them back.
    private bool _rootToCapsule;
    private bool _savedDiscardRootMotion;
    private bool _hadDiscardRootMotion;
    private bool _savedGlobalAnimRate;
    private float _hadGlobalAnimRate;
    private float _batclawPullTravelScale = 1f;
    private Vector3 _anchorCorrection;
    // Output smoothing: last rotation written per bone and last pelvis position, filtered toward the
    // freshly computed pose so per-frame noise from stacked corrections never reaches the screen.
    private readonly Dictionary<int, Quaternion> _smoothedRotations = new();
    private Vector3? _smoothedPelvis;
    private Vector3 _vaultRootOffset;
    private float _vaultTravel;
    private long _nativePoseTickAt;
    private int _ownerThread;
    private int _nativePoseSamples;
    private int _scriptPoseSamples;
    private nint _poseClockControl;
    private int _predictedFloorSamples;
    private Vector3 _wallCorrection;
    private Vector3 _wallTarget;
    private float _nextWallSample;
    private Vector3 _cueTravel;
    private float _cueTravelApplied, _cueDistance;
    private sealed record SettledBody(RPawnVillain Enemy, SkeletalMeshComponent Mesh, WorldInfo World,
        long QueuedAt, Vector3 Landing, float PelvisAtHandoff, bool Landed, bool KeepLanding)
    {
        public PhysicsAssetInstance? Instance { get; set; }
        public List<RB_BodyInstance> FixedByPreview { get; } = new();
        public AnimTree? PoseTree { get; set; }
        public List<Binding>? PoseBindings { get; set; }
        public long PhysicsAt { get; set; }
        public float PeakTravel { get; set; }
        public float PeakRise { get; set; }
        public float PeakPelvisRise { get; set; }
        public int UpwardCorrections { get; set; }
        public bool LandingHeld { get; set; }
    }
    private readonly List<SettledBody> _settledBodies = new();
    private Vector3? _liveOpeningForward;
    private Quaternion _travelAlignment;
    private Quaternion? _authoredWorldFrame;
    private Quaternion _playerSpace;
    private ClipChoice _choice = ClipChoice.None;
    private readonly List<(int Bone, float Radius)> _floorBones = new();
    private sealed record ContactBone(int Bone, int Parent, Vector3 Translation, Quaternion Rotation, float Radius);
    private readonly List<ContactBone> _contactRig = new();
    private readonly Dictionary<int,Quaternion> _commandedContactRotations = new();
    private (Vector3 Position, Quaternion Rotation)[] _contactPose = [];
    private int _contactPelvis;
    private int _observedBone = -1;
    private Quaternion? _firstObserved;
    private Quaternion? _lastForearmCommand;
    private float _observedDegrees;
    private float _poseErrorSum;
    private int _poseErrorSamples;
    private float _maxDistalStep;
    private string _maxDistalBone = "";
    private int _samples;

    internal static void Load()
    {
        _instance ??= new();
        _gameThread = Environment.CurrentManagedThreadId;
    }

    internal static bool IsImportedName(string name) => name.StartsWith("AKVR_Shadow_", StringComparison.Ordinal);

    internal static bool OwnsReactionPose(RPawnVillain enemy) =>
        Active.TryGetValue(enemy.Ptr, out var preview) && preview._clip is not null;

    internal static void BlendToNative(RPawnVillain enemy)
    {
        if (Active.TryGetValue(enemy.Ptr, out var session) && session._clip is not null &&
            session._koAttacker is null && session._world is { IsValid: true } world)
            session._releaseAt ??= Math.Max(session._lastPoseTime, world.TimeSeconds - session._started);
    }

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

    private static ExternalAnimationTracks ReadTrack(string path)
    {
        var file = new FileInfo(path);
        DateTime stamp = file.LastWriteTimeUtc;
        long length = file.Length;
        if (DecodedTracks.TryGetValue(path, out var cached) && cached.Stamp == stamp && cached.Length == length)
            return cached.Clip;
        var clip = ExternalAnimationTracks.Read(path);
        if (DecodedTracks.Count >= 16)
        {
            using var keys = DecodedTracks.Keys.GetEnumerator();
            if (keys.MoveNext()) DecodedTracks.Remove(keys.Current);
        }
        DecodedTracks[path] = (stamp, length, clip);
        return clip;
    }

    internal static bool IsKoPendingOrSettled(RPawnVillain? enemy) =>
        enemy is { IsValid: true } && _instance is { } preview &&
        ((Active.TryGetValue(enemy.Ptr, out var active) && active._koAttacker is not null) ||
         preview._settledBodies.Exists(body => body.Enemy.Ptr == enemy.Ptr));

    internal static bool CanPlayReaction(RPawnVillain enemy, ClipChoice choice) =>
        _instance is { } preview && !choice.Mirror &&
        enemy is { IsValid: true, bDeleteMe: false } && enemy.Class?.Name.ToString() == "RPawnVillainThug" &&
        (Active.ContainsKey(enemy.Ptr) || Active.Count < MaxActive) &&
        !preview._settledBodies.Exists(body => body.Enemy.Ptr == enemy.Ptr) &&
        enemy.Mesh is { IsValid: true, PhysicsWeight: < 0.05f, Animations: AnimTree } && TrackPath(choice.Clip) is not null;

    internal static bool IsActiveFor(RPawnVillain enemy) =>
        enemy is { IsValid: true } && Active.ContainsKey(enemy.Ptr);

    internal static bool PlayReaction(RPawnVillain enemy, ClipChoice choice, RPawnCombat? koAttacker, Actor? facing, int cueSide,
        bool vaultContact = false, Action<RPawnVillain>? onFloorKnockdown = null, int travelSide = 0)
    {
        if (_instance is null || enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 }) return false;
        nint key = enemy.Ptr;
        ImportedPosePreview? preview = null;
        try
        {
            if (!CanPlayReaction(enemy, choice) || TrackPath(choice.Clip) is not string path) return false;
            var clip = ReadTrack(path);
            if (!string.Equals(clip.Name, choice.Clip, StringComparison.Ordinal))
                throw new InvalidDataException($"Imported track {choice.Clip} is unavailable.");
            Dictionary<int, Quaternion>? openingPose = null;
            float? basePelvisHeight = null;
            if (Active.TryGetValue(key, out preview))
            {
                if (preview._mesh is { IsValid: true } mesh && enemy.Mesh?.Ptr == mesh.Ptr)
                {
                    openingPose = new Dictionary<int, Quaternion>();
                    foreach (var binding in preview._bindings)
                        if (binding.Name == Pelvis && preview._pelvisComponentSpace &&
                            binding.Bone >= 0 && binding.Bone < mesh.SpaceBases.Count)
                            openingPose[binding.Bone] = Quaternion.Normalize(FromQuat(mesh.SpaceBases[binding.Bone].Rotation));
                        else if (ReadLocalRotation(mesh,binding.Bone,binding.Parent) is Quaternion pose)
                            openingPose[binding.Bone] = pose;
                    if (preview._fixedPelvis) basePelvisHeight = preview._pelvisAnchorLocal.Z;
                }
                preview.Stop();
            }
            else Active.Add(key, preview = new());
            preview.Start(enemy, clip, choice, facing, cueSide, vaultContact, openingPose, basePelvisHeight, travelSide);
            preview._koAttacker = koAttacker;
            preview._onFloorKnockdown = koAttacker is null ? onFloorKnockdown : null;
            return true;
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR imported hit pose failed for '{choice.Clip}': {error.Message}");
            preview?.Stop();
            if (preview is not null) Active.Remove(key);
            return false;
        }
    }

    internal static bool PlayGroundTakedownClip(RPawnVillain enemy, string clipName, Vector3 playerForward,
        float blendSeconds, bool holdEndPose, RPawnCombat? koAttacker = null)
    {
        if (_instance is null || enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 }) return false;
        var choice = new ClipChoice(clipName, InPlace: true);
        nint key = enemy.Ptr;
        ImportedPosePreview? preview = null;
        try
        {
            if (!CanPlayReaction(enemy, choice) || TrackPath(choice.Clip) is not string path) return false;
            var clip = ReadTrack(path);
            if (!string.Equals(clip.Name, choice.Clip, StringComparison.Ordinal))
                throw new InvalidDataException($"Imported ground-takedown track {choice.Clip} is unavailable.");
            Dictionary<int, Quaternion>? openingPose = null;
            Vector3? openingPelvis = null;
            if (Active.TryGetValue(key, out preview))
            {
                if (preview._mesh is { IsValid: true } mesh && enemy.Mesh?.Ptr == mesh.Ptr)
                {
                    openingPose = new Dictionary<int, Quaternion>();
                    foreach (var binding in preview._bindings)
                        if (binding.Name == Pelvis && preview._pelvisComponentSpace &&
                            binding.Bone >= 0 && binding.Bone < mesh.SpaceBases.Count)
                        {
                            openingPose[binding.Bone] = Quaternion.Normalize(FromQuat(mesh.SpaceBases[binding.Bone].Rotation));
                            var pt = mesh.SpaceBases[binding.Bone].Translation;
                            if (float.IsFinite(pt.X) && float.IsFinite(pt.Y) && float.IsFinite(pt.Z) &&
                                pt.Z is >= -10f and <= 65f && pt.X * pt.X + pt.Y * pt.Y <= 2025f)
                                openingPelvis = pt;
                        }
                        else if (ReadLocalRotation(mesh, binding.Bone, binding.Parent) is Quaternion pose)
                            openingPose[binding.Bone] = pose;
                }
                preview.Stop("ground takedown stage transition");
            }
            else Active.Add(key, preview = new());
            Vector3 horizFwd = new(playerForward.X, playerForward.Y, 0f);
            preview._groundTakedownForward = horizFwd.LengthSquared() > 0.001f ? Vector3.Normalize(horizFwd) : Vector3.UnitX;
            preview._groundTakedownMode = true;
            preview._groundTakedownOpeningPelvis = openingPelvis;
            preview._holdEndPose = holdEndPose && koAttacker is null;
            preview._groundTakedownBlendSeconds = Math.Clamp(blendSeconds, 0.01f, 0.25f);
            float supineRefZ = (clip.RootReferenceZ ?? 105.34778f) - GroundTakedownMath.EnemySupineFloorSinkUu;
            preview.Start(enemy, clip, choice, faceTarget: null, cueSide: 0, vaultContact: false,
                openingPose: openingPose, basePelvisHeight: supineRefZ);
            preview._koAttacker = koAttacker;
            preview._onFloorKnockdown = null;
            return true;
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR ground takedown clip '{clipName}' failed: {error.Message}");
            preview?.Stop("ground takedown failed");
            if (preview is not null) Active.Remove(key);
            return false;
        }
    }

    internal static void StopForEnemy(RPawnVillain enemy, string reason = "stopped")
    {
        if (enemy is not { IsValid: true }) return;
        if (Active.TryGetValue(enemy.Ptr, out var preview))
        {
            preview.Stop(reason);
            Active.Remove(enemy.Ptr);
        }
    }


    internal static void Tick()
    {
        if (_instance is not { } manager) return;
        try { manager.UpdateSettledBodies(); }
        catch (Exception error) { Debug.Log($"AKVR imported landing maintenance failed: {error.Message}"); }
        TickSessions.Clear();
        foreach (var (enemy, session) in Active) TickSessions.Add((enemy, session));
        foreach (var (enemy, session) in TickSessions)
        {
            if (!Active.TryGetValue(enemy, out var current) || current != session) continue;
            try { if (session._clip is not null) session.Advance(); }
            catch (Exception error)
            {
                Debug.Log($"AKVR imported pose playback failed: {error.Message}");
                session.Stop("playback failed");
            }
            if (session._clip is null && Active.TryGetValue(enemy, out current) && current == session)
                Active.Remove(enemy);
        }
        TickSessions.Clear();
        manager.TickPreviewKey();
    }

    private void TickPreviewKey()
    {
        try
        {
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
            if (!pressed || DualTakedownGrab.IsActive || Active.Count != 0 ||
                GetWindowThreadProcessId(GetForegroundWindow(), out uint pid) == 0 || pid != Environment.ProcessId) return;
            if (Game.GetPlayerController(0) is not { IsValid: true } controller || controller.IsPaused() ||
                controller.Pawn is not RPawnPlayerBm { IsValid: true } player) return;
            var enemy = FindNearestThug(player);
            if (enemy is null)
            {
                Debug.Log("AKVR imported pose preview: no standard thug within eight meters in front of Batman.");
                return;
            }
            var clip = ReadTrack(Path.Combine(_enabledDirectory, Tracks));
            var session = new ImportedPosePreview();
            Active.Add(enemy.Ptr, session);
            try { session.Start(enemy, clip); }
            catch { session.Stop("preview failed"); Active.Remove(enemy.Ptr); throw; }
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR imported pose preview failed: {error.GetType().Name}: {error.Message}");
        }
    }

    internal static void Unload()
    {
        if (_instance is not { } manager) return;
        foreach (var session in Active.Values) session.Stop("script unloaded");
        Active.Clear();
        PoseClocks.Clear();
        DecodedTracks.Clear();
        TickSessions.Clear();
        foreach (var body in manager._settledBodies)
            ReleaseSettledBody(body);
        manager._settledBodies.Clear();
        _instance = null;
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

    private void Start(RPawnVillain enemy, ExternalAnimationTracks clip, ClipChoice? choice = null,
        Actor? faceTarget = null, int cueSide = 0, bool vaultContact = false,
        Dictionary<int, Quaternion>? openingPose = null, float? basePelvisHeight = null, int travelSide = 0)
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
            bool required = name == pelvis || HasRotation(clip, track);
            if (!required && name != Spine1) continue;
            int bone = mesh.MatchRefBone(name);
            if (bone < 0)
            {
                if (!required) continue;
                throw new InvalidDataException($"Animated bone {name} is missing on the live mesh.");
            }
            bool owned = false;
            for (int i = 0; i < lists.Count; i++)
                if (lists[i].BoneName == name) { owned = true; break; }
            if (owned)
            {
                if (!required) continue;
                throw new InvalidOperationException($"A native control already owns {name}.");
            }
            candidates.Add((track, bone, name));
        }
        if (candidates.Count is < 2 or > 64 || clip.Bones[0] != "Bip01" || mesh.MatchRefBone(pelvis) < 0)
            throw new InvalidDataException("The clip is missing the supported thug track structure.");

        _enemy = enemy;
        _startPawnLocation = enemy.Location;
        _maxPawnTravel = 0f;
        _tree = tree;
        _mesh = mesh;
        _world = Game.GetWorldInfo();
        _started = _world.TimeSeconds;
        _releaseAt = null;
        _lastPoseTime = 0f;
        _ownerThread = Environment.CurrentManagedThreadId;
        _nativePoseTickAt = 0;
        _nativePoseSamples = _scriptPoseSamples = 0;
        _poseClockControl = 0;
        float minDuration = Math.Min(0.01f, clip.Duration);
        _startTrim = Math.Clamp(choice?.Start ?? 0f, 0f, clip.Duration - minDuration);
        _endTrim = choice is { End: > 0f } ? Math.Clamp(choice.End, Math.Min(_startTrim + minDuration, clip.Duration), clip.Duration) : clip.Duration;
        // ImportedClipRootMotion (akvr_combat_tuning.json, default on) lets Shadow clips carry the enemy with their
        // own root motion even when the tuner variant is flagged inPlace; set it to 0 to honour inPlace again.
        // Batclaw clips always honour inPlace so MotionCombat's pull & slow-mo standoff never fight HoldRootAnchor.
        bool isBatclawClip = IsBatclawClip(clip.Name);
        bool honourInPlace = CombatTuning.Current.ImportedClipRootMotion < 0.5f || isBatclawClip;
        _lockHorizontal = (choice?.InPlace == true && honourInPlace) || clip.IsCueKnockdown;
        _standingContact = !vaultContact && clip.GroundedContact &&
            !clip.IsCueKnockdown && StaysUpright(clip,_startTrim,_endTrim);
        _vaultContact = vaultContact;
        _vaultRootOffset = Vector3.Zero;
        _anchorCorrection = Vector3.Zero;
        _smoothedRotations.Clear();
        _smoothedPelvis = null;
        _vaultTravel = 0f;
        _recoveryMode = "";
        _wallCorrection = Vector3.Zero;
        _wallTarget = Vector3.Zero;
        _nextWallSample = 0;
        _fixedPelvis = TryReadPelvisAnchor(mesh);
        if (_groundTakedownMode)
        {
            // Supine Ground Takedown tracks are authored around component-space XY = (0, 0) with RootReferenceZ.
            // Subtract EnemySupineFloorSinkUu (~SupportFloor 13.53cm) so the supine body rests flush on the asphalt.
            float refZ = (clip.RootReferenceZ ?? 105.34778f) - GroundTakedownMath.EnemySupineFloorSinkUu;
            _pelvisAnchorLocal = new Vector3(0f, 0f, refZ);
            _fixedPelvis = true;
            _lockHorizontal = true;
            _standingContact = false;
            _rootToCapsule = false;
        }
        float clipStartPelvisZ = clip.SampleKey(clip.SampleFrame(_startTrim), 0).Position.Z - GroundTakedownMath.EnemySupineFloorSinkUu;
        _openingPelvis = _groundTakedownMode
            ? (_groundTakedownOpeningPelvis ?? new Vector3(0f, 0f, float.IsFinite(clipStartPelvisZ) ? clipStartPelvisZ : 15.4f))
            : (_fixedPelvis ? _pelvisAnchorLocal : null);
        // Continue from the rendered pelvis while retaining the stance height the first
        // clip started from. Using each previous hit's lowered pelvis as the next base
        // would stack authored crouches over a flurry.
        if (_fixedPelvis && basePelvisHeight is float height) _pelvisAnchorLocal.Z = height;
        _observedBone = mesh.MatchRefBone(new FName("Bip01_L_Forearm"));
        _firstObserved = null;
        _lastForearmCommand = null;
        _observedDegrees = 0f;
        _samples = 0;
        _poseErrorSum = 0f;
        _poseErrorSamples = 0;
        _maxDistalStep = 0f;
        _maxDistalBone = "";
        _liveOpeningForward = clip.OpeningFacing is null ? null : ReadChestForward(mesh);
        _authoredWorldFrame = null;
        _playerSpace = Quaternion.Identity;
        _choice = choice ?? ClipChoice.None;
        if (choice is not null) faceTarget ??= Game.GetPlayerController(0)?.Pawn;
        if (clip.OpeningFacing is { } opening && faceTarget is { IsValid: true })
        {
            Vector3 awayFromPlayer = enemy.Location - faceTarget.Location;
            awayFromPlayer.Z = 0f;
            if (awayFromPlayer.LengthSquared() <= 16f) awayFromPlayer = Vector3.UnitX;
            _playerSpace = HeadingRotation(Vector3.UnitX,Vector3.Normalize(awayFromPlayer));
            var previewBack = Vector3.Transform(Vector3.UnitX,
                _playerSpace * Quaternion.CreateFromAxisAngle(Vector3.UnitZ,TunerOpeningBackYaw));
            // Align vaultContact cleanly to the player->enemy vault axis (previewBack) rather than a stale
            // pre-snap chest bone so AKVR_Shadow_BsAi_ReDirect_Forward_JumpOff always stumbles along the push-off.
            _authoredWorldFrame = HeadingRotation(opening.ComponentVector, previewBack);

            // Directional arrows: make sure the clip's knockback travels to the side the fist swung. Measures the
            // clip's own root travel in the player's frame and, if the tuned turn would send it the other way,
            // mirrors the final throw angle onto the correct side (keeps the tuner's magnitude).
            if (travelSide != 0 && choice is not null)
            {
                var from = clip.SampleKey(clip.SampleFrame(_startTrim), 0).Position;
                var to = clip.SampleKey(clip.SampleFrame(_endTrim), 0).Position;
                Vector3 travel = Vector3.Transform(new Vector3(to.X - from.X, to.Y - from.Y, 0f), _authoredWorldFrame.Value);
                Vector3 away = Vector3.Normalize(awayFromPlayer);
                Vector3 playerRight = new(-away.Y, away.X, 0f);
                float lateral = Vector3.Dot(travel, playerRight), back = Vector3.Dot(travel, away);
                float sidedTurn = EnemyReactionConfig.SidedTurn(lateral, back, _choice.Turn, travelSide);
                if (sidedTurn != _choice.Turn)
                {
                    Debug.Log($"AKVR reaction side fix: {clip.Name} side={(travelSide < 0 ? "left" : "right")} " +
                        $"authored={MathF.Atan2(lateral, back) * 180f / MathF.PI:0}deg turn {_choice.Turn:0} -> {sidedTurn:0}");
                    _choice = _choice with { Turn = sidedTurn };
                }
            }
        }
        bool batclawLaunchClip = clip.Name == BatclawLaunchClip;
        bool batclawPullClip = clip.Name == BatclawPullClip;
        _batclawPullTravelScale = 1f;
        if (batclawPullClip && faceTarget is { IsValid: true })
        {
            float distToPlayer = new Vector2(enemy.Location.X - faceTarget.Location.X, enemy.Location.Y - faceTarget.Location.Y).Length();
            _batclawPullTravelScale = Math.Clamp((distToPlayer - 180f) / 310f, 1.0f, 1.45f);
        }
        if (_groundTakedownMode)
        {
            // Baked supine Ground Takedown clips have Pelvis->Head along Component -Y and face along +Z.
            // Rotate baked Component -Y directly onto world playerForward so the enemy always lies supine
            // with head directly in front of Batman and feet behind, immune to prior ragdoll/mesh yaw.
            _authoredWorldFrame = HeadingRotation(-Vector3.UnitY, _groundTakedownForward);
            _playerSpace = HeadingRotation(Vector3.UnitX, _groundTakedownForward);
        }
        _pelvisComponentSpace = _authoredWorldFrame.HasValue;
        _rootToCapsule = !_groundTakedownMode && !_lockHorizontal && !vaultContact && !clip.IsCueKnockdown && !batclawLaunchClip && _authoredWorldFrame.HasValue;
        _cueTravel = Vector3.Zero;
        _cueTravelApplied = _cueDistance = 0f;
        if (clip.IsCueKnockdown && cueSide != 0 && faceTarget is { IsValid: true })
        {
            Vector3 towardPlayer = faceTarget.Location - enemy.Location;
            towardPlayer.Z = 0f;
            if (towardPlayer.LengthSquared() > 16f)
            {
                towardPlayer = Vector3.Normalize(towardPlayer);
                _cueTravel = new Vector3(towardPlayer.Y, -towardPlayer.X, 0f) * cueSide;
            }
        }
        _travelAlignment = clip.OpeningFacing is { } facing && _liveOpeningForward is Vector3 direction
            ? HeadingRotation(facing.ComponentVector, direction) : Quaternion.Identity;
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
                BoneRotationSpace = name == pelvis && _pelvisComponentSpace
                    ? SkelControlBase.EBoneControlSpace.BCS_ComponentSpace
                    : SkelControlBase.EBoneControlSpace.BCS_ParentBoneSpace,
                BoneTranslationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
                bApplyRotation = true,
                bAddRotation = false,
                bApplyTranslation = name == pelvis,
                bAddTranslation = name == pelvis && !_fixedPelvis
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
            var openingRotation = openingPose is not null && openingPose.TryGetValue(bone, out var prior)
                ? prior
                : (name == pelvis && _pelvisComponentSpace && bone >= 0 && bone < mesh.SpaceBases.Count
                    ? Quaternion.Normalize(FromQuat(mesh.SpaceBases[bone].Rotation))
                    : ReadLocalRotation(mesh,bone,parent));
            var binding = new Binding(track, bone, parent, name, control, anchor, source, DistalAxis(clip, boneName), openingRotation);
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
        PrepareContactRig(mesh);
        _hadDiscardRootMotion = mesh.bForceDiscardRootMotion;
        _savedDiscardRootMotion = true;
        mesh.bForceDiscardRootMotion = true;
        if (batclawLaunchClip || batclawPullClip || _groundTakedownMode)
        {
            _hadGlobalAnimRate = mesh.GlobalAnimRateScale;
            _savedGlobalAnimRate = true;
            mesh.GlobalAnimRateScale = 0f;
        }
        else _savedGlobalAnimRate = false;
        _clip = clip;
        var clock = _bindings.Find(binding => binding.Name == Pelvis)?.Control;
        if (clock is { IsValid: true })
        {
            try
            {
                clock.AttachScriptComponent<ImportedPoseClockHook>();
                _poseClockControl = clock.Ptr;
                PoseClocks[_poseClockControl] = this;
            }
            catch (Exception error)
            {
                Debug.Log($"AKVR imported pose clock using script tick: {error.Message}");
            }
        }
        ApplyVisualPose(clip,mesh,0f);
        float heading = MathF.Atan2(_travelAlignment.Z, _travelAlignment.W) * 360f / MathF.PI;
        Debug.Log($"AKVR imported pose preview started: {clip.Name}, source={(choice is null ? "F8" : "hit")}, bones={_bindings.Count}, mesh={mesh.SkeletalMesh?.GetPathName()}, posePolicy={clip.PosePolicy}, liveHeadingAdjustment={heading:0.0}deg, floorDetected={_floor.HasValue}, pinnedXY={_lockHorizontal && _fixedPelvis}, authoredWorldFacing={_authoredWorldFrame.HasValue}");
        if (_choice.HasTransform || _choice.Turn != 0f)
            Debug.Log($"AKVR imported clip edits: turn={_choice.Turn:0}deg, tilt=({_choice.Pitch:0},{_choice.Roll:0})deg, " +
                $"offset=({_choice.OffsetX:0},{_choice.OffsetY:0},{_choice.OffsetZ:0})cm");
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
        float tail = (_koAttacker is not null || _onFloorKnockdown is not null) ? 0.04f : clip.IsCueKnockdown ? 0.34f : 0.22f;
        if (_releaseAt is float release && elapsed >= release + BlendSeconds)
        {
            Stop("native handoff");
            return;
        }
        if (!float.IsFinite(elapsed) || elapsed < 0f || (!_holdEndPose && elapsed > duration + tail))
        {
            Stop(elapsed > duration + tail ? "finished" : "world clock reset");
            return;
        }
        Observe(mesh);
        var pawnTravel = _enemy.Location - _startPawnLocation;
        _maxPawnTravel = MathF.Max(_maxPawnTravel,new Vector2(pawnTravel.X,pawnTravel.Y).Length());
        if (_releaseAt is null)
        {
            if (_standingContact || _rootToCapsule) HoldRootAnchor(_enemy, clip, elapsed);
            else if (_vaultContact && !_lockHorizontal) MoveVaultContact(_enemy,clip,elapsed);
            MoveIntoCueLane(_enemy, elapsed);
            if (clip.IsCueKnockdown && elapsed >= duration * 0.48f)
                UpdateLandingWallTarget(_enemy,mesh,elapsed);
        }
        if (Environment.TickCount64 - _nativePoseTickAt <= 40 || elapsed <= _lastPoseTime) return;
        _scriptPoseSamples++;
        ApplyVisualPose(clip,mesh,elapsed);
    }

    // Shadow model: while a reaction clip plays, the clip is the ONLY thing that moves the enemy.
    // The capsule follows an anchor = where the hit landed + the clip's own horizontal root travel
    // (zero for in-place clips). Native hit knockback, AI steering or velocity that would carry the
    // enemy elsewhere is cancelled, so the body never drifts away from the pose ("punching air").
    // If collision blocks the path, the anchor accepts where the enemy actually is, so it never
    // lurches through later when the obstacle clears.
    private void HoldRootAnchor(RPawnVillain enemy, ExternalAnimationTracks clip, float elapsed)
    {
        if (enemy.Physics != Actor.EPhysics.PHYS_Walking) return;
        Vector3 rootTravel = Vector3.Zero;
        if (_rootToCapsule && _authoredWorldFrame is Quaternion facing)
        {
            var origin = clip.SampleKey(clip.SampleFrame(_startTrim),0).Position;
            var offset = clip.SampleKey(clip.SampleFrame(Math.Min(_startTrim + elapsed,_endTrim)),0).Position - origin;
            offset.Z = 0f;
            float turnEase = Smooth(Math.Clamp(elapsed / 0.14f, 0f, 1f));
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, _choice.Turn * turnEase * (MathF.PI / 180f));
            rootTravel = Vector3.Transform(offset,turn * facing) * Smooth(Math.Clamp(elapsed / BlendSeconds,0f,1f));
            if (_batclawPullTravelScale > 1.001f) rootTravel *= _batclawPullTravelScale;
            rootTravel.Z = 0f;
        }
        var target = _startPawnLocation + _anchorCorrection + rootTravel;
        var drift = target - enemy.Location;
        drift.Z = 0f;
        float length = drift.Length();
        if (!float.IsFinite(length)) return;
        try
        {
            var velocity = enemy.Velocity;
            if (velocity.X != 0f || velocity.Y != 0f) enemy.Velocity = new Vector3(0f, 0f, velocity.Z);
            // Stop AI steering too: otherwise each physics step nudges the capsule and the anchor pulls it
            // back, a per-frame back-and-forth that reads as jitter.
            var acceleration = enemy.Acceleration;
            if (acceleration.X != 0f || acceleration.Y != 0f) enemy.Acceleration = new Vector3(0f, 0f, acceleration.Z);
            float deadzone = _rootToCapsule ? 0.05f : 0.25f;
            if (length <= deadzone) return;
            float wantedStep = Math.Min(length, 40f);
            var before = enemy.Location;
            enemy.Move(drift * (wantedStep / length));
            var moved = enemy.Location - before;
            float movedLength = new Vector2(moved.X, moved.Y).Length();
            if (_rootToCapsule) _vaultTravel += movedLength;
            if (clip.Name != BatclawPullClip && length > 8f && movedLength < wantedStep * 0.25f)
            {
                var stuck = enemy.Location - target;
                stuck.Z = 0f;
                _anchorCorrection += stuck;
            }
        }
        catch (Exception) { }
    }

    private void MoveVaultContact(RPawnVillain enemy, ExternalAnimationTracks clip, float elapsed)
    {
        if (_authoredWorldFrame is not Quaternion facing || enemy.Physics != Actor.EPhysics.PHYS_Walking) return;
        var velocity = enemy.Velocity;
        var acceleration = enemy.Acceleration;
        if (velocity.X != 0f || velocity.Y != 0f) enemy.Velocity = new Vector3(0f, 0f, velocity.Z);
        if (acceleration.X != 0f || acceleration.Y != 0f) enemy.Acceleration = new Vector3(0f, 0f, acceleration.Z);
        var origin = clip.SampleKey(clip.SampleFrame(_startTrim),0).Position;
        var offset = clip.SampleKey(clip.SampleFrame(Math.Min(_startTrim + elapsed,_endTrim)),0).Position - origin;
        offset.Z = 0f;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ,_choice.Turn * (MathF.PI / 180f));
        Vector3 wanted = Vector3.Transform(offset,turn * facing) * Smooth(Math.Clamp(elapsed / BlendSeconds,0f,1f));
        Vector3 step = wanted - _vaultRootOffset;
        _vaultRootOffset = wanted;
        // Move the capsule with the stumble and discard blocked travel. Catching up
        // later would make the enemy lurch when a wall or another pawn clears.
        float length = step.Length();
        if (!float.IsFinite(length) || length < 0.001f) return;
        var before = enemy.Location;
        enemy.Move(step * (Math.Min(length,18f) / length));
        var moved = enemy.Location - before;
        _vaultTravel += new Vector2(moved.X,moved.Y).Length();
    }

    internal static void AdvanceFromMesh(nint control, SkeletalMeshComponent mesh)
    {
        if (Environment.CurrentManagedThreadId != _gameThread || !PoseClocks.TryGetValue(control, out var preview) ||
            preview._ownerThread != Environment.CurrentManagedThreadId || preview._mesh?.Ptr != mesh.Ptr ||
            preview._clip is not { } clip || preview._world is not { IsValid: true } world ||
            preview._enemy is not { IsValid: true, bDeleteMe: false, Health: > 0 } ||
            mesh is not { IsValid: true, PhysicsWeight: < 0.05f } || preview._tree?.Ptr != mesh.Animations?.Ptr) return;
        float elapsed = world.TimeSeconds - preview._started;
        if (!float.IsFinite(elapsed) || elapsed < 0f) return;
        preview._nativePoseTickAt = Environment.TickCount64;
        if (elapsed <= preview._lastPoseTime || (!preview._holdEndPose && elapsed > preview._endTrim - preview._startTrim + 0.34f)) return;
        preview.ApplyVisualPose(clip,mesh,elapsed);
        preview._nativePoseSamples++;
    }

    internal static void DisableMeshClock(nint control, Exception error)
    {
        if (Environment.CurrentManagedThreadId != _gameThread || !PoseClocks.Remove(control, out var preview)) return;
        preview._poseClockControl = 0;
        preview._nativePoseTickAt = 0;
        Debug.Log($"AKVR imported mesh pose clock reverted to script tick: {error.Message}");
    }

    private void ApplyVisualPose(ExternalAnimationTracks clip, SkeletalMeshComponent mesh, float elapsed)
    {
        float duration = _endTrim - _startTrim;
        float tail = (_koAttacker is not null || _onFloorKnockdown is not null) ? 0.04f : clip.IsCueKnockdown ? 0.34f : 0.22f;
        float poseTime = _holdEndPose ? Math.Min(elapsed, duration) : Math.Min(elapsed, _releaseAt ?? elapsed);
        var frame = clip.SampleFrame(MathF.Min(poseTime + _startTrim, _endTrim));
        var origin = clip.SampleKey(clip.SampleFrame(_startTrim), 0).Position;
        if (!_standingContact && (_groundTakedownMode || clip.PosePolicy == "KnightContactV6") && clip.RootReferenceZ is float floorReference)
            origin.Z = floorReference;
        var rootKey = clip.SampleKey(frame, 0);
        var authoredOffset = rootKey.Position - origin;
        // Success_Pull dips -26cm in Z at f25-f35; clamp pelvis dip so the enemy's legs never sink into the street
        // while PHYS_Walking tracks live ground elevation cleanly (without stale-plane GroundCorrection lifting them into the air).
        if (clip.Name == BatclawPullClip && authoredOffset.Z < -4f)
            authoredOffset.Z = -4f;
        var rootOffset = Vector3.Transform(authoredOffset,_travelAlignment);
        if (_lockHorizontal || _vaultContact || _rootToCapsule) rootOffset = rootOffset.Z * Vector3.UnitZ;
        var pelvisAlignment = PelvisAlignment(mesh, clip.OpeningFacing);
        float manualHeight = 0f;
        Quaternion? componentRot = null;
        Quaternion worldToComponent = Quaternion.Identity;
        if (_authoredWorldFrame is Quaternion worldFrame && mesh.SpaceBases.Count > 0)
        {
            var component = FromQuat(mesh.LocalToWorldBoneAtom.Rotation);
            var liveRoot = FromQuat(mesh.SpaceBases[0].Rotation);
            if (MathF.Abs(component.LengthSquared()-1f) < 0.02f && MathF.Abs(liveRoot.LengthSquared()-1f) < 0.02f)
            {
                var compNorm = Quaternion.Normalize(component);
                componentRot = compNorm;
                worldToComponent = Quaternion.Conjugate(compNorm);
                var originalFrame = worldToComponent * worldFrame;
                if (_lockHorizontal || _vaultContact || _rootToCapsule) authoredOffset = authoredOffset.Z * Vector3.UnitZ;
                var authoredToComponent = originalFrame;
                var positionEdit = Vector3.Zero;
                if (_choice.HasTransform || _choice.Turn != 0f)
                {
                    float editEase = Smooth(Math.Clamp(poseTime / 0.14f,0f,1f));
                    authoredToComponent = worldToComponent * _playerSpace * TunerClipRotation(_choice,editEase) *
                        Quaternion.Conjugate(_playerSpace) * worldFrame;
                    if ((_choice.Turn != 0f || _choice.Pitch != 0f || _choice.Roll != 0f) && clip.Bones[1] == "Bip01_Pelvis")
                    {
                        // Match the tuner's 100 cm pivot when rotating the whole pose.
                        var toPelvis = Vector3.Transform(clip.SampleKey(frame,1).Position,rootKey.Rotation) +
                            (origin.Z - 100f) * Vector3.UnitZ;
                        positionEdit = Vector3.Transform(toPelvis,authoredToComponent) -
                            Vector3.Transform(toPelvis,originalFrame);
                        if (_lockHorizontal || _vaultContact || _rootToCapsule)
                        {
                            // A rotation around the tuner's pivot can also move the hips.
                            // Keep the world-space height change, and apply explicit offsets below.
                            Vector3 worldUp = Vector3.Transform(Vector3.UnitZ,worldToComponent);
                            positionEdit = Vector3.Dot(positionEdit,worldUp) * worldUp;
                        }
                    }
                    manualHeight = _choice.OffsetZ * editEase;
                    var offsets = new Vector3(_choice.OffsetX * editEase,_choice.OffsetY * editEase,manualHeight);
                    positionEdit += Vector3.Transform(offsets,worldToComponent * _playerSpace) /
                        MathF.Max(mesh.LocalToWorldBoneAtom.Scale,0.05f);
                }
                pelvisAlignment = _pelvisComponentSpace
                    ? authoredToComponent * rootKey.Rotation
                    : Quaternion.Conjugate(Quaternion.Normalize(liveRoot)) * authoredToComponent * rootKey.Rotation;
                rootOffset = Vector3.Transform(authoredOffset,authoredToComponent) + positionEdit;
            }
        }
        float entranceSeconds = _groundTakedownMode
            ? _groundTakedownBlendSeconds
            : (clip.Name == BatclawLaunchClip
                ? BatclawLaunchEntranceSeconds
                : Math.Clamp(CombatTuning.Current.ReactionEntranceBlendSeconds, 0.01f, 0.5f));
        float entrance = Math.Clamp(poseTime / entranceSeconds, 0f, 1f);
        float exit = (_koAttacker is not null || _onFloorKnockdown is not null || _holdEndPose)
            ? 1f : 1f - Math.Clamp((elapsed - duration) / tail, 0f, 1f);
        float openingWeight = Smooth(entrance);
        float strength = Smooth(exit);
        if (_releaseAt is float release) strength *= 1f - Smooth(Math.Clamp((elapsed - release) / BlendSeconds, 0f, 1f));
        bool authoredContact = clip.GroundedContact ||
            clip.Name == UppercutClip && _startTrim + elapsed >= 0.98f && _endTrim >= clip.Duration - 0.04f;
        float stepSeconds = Math.Clamp(elapsed - _lastPoseTime,0f,0.033f);
        _lastPoseTime = elapsed;
        var pelvisBase = _fixedPelvis ? PelvisBase(mesh) : Vector3.Zero;
        _commandedContactRotations.Clear();
        // Critically damped output filter (ReactionPoseSmoothing seconds; 0 = off). Blend factor per frame.
        // During BatclawLaunchClip's slow-mo hang (past f08 recoil), slightly higher smoothing keeps the
        // almost-frozen pose silky-smooth (stepSeconds is already world-dilated).
        float smoothingSeconds = CombatTuning.Current.ReactionPoseSmoothing;
        if (clip.Name == BatclawLaunchClip && poseTime >= BatclawLaunchHangStartSeconds)
            smoothingSeconds = MathF.Max(smoothingSeconds, BatclawLaunchHangSmoothing);
        float smoothing = smoothingSeconds <= 0.001f || stepSeconds <= 0f
            ? 1f : 1f - MathF.Exp(-stepSeconds / smoothingSeconds);
        SkelControlSingleBone? pelvisControl = null;
        foreach (var binding in _bindings)
        {
            var control = binding.Control;
            var (_, rotation) = clip.SampleKey(frame, binding.Track);
            if (binding.Name == Pelvis) rotation = Quaternion.Normalize(pelvisAlignment * rotation);
            if (binding.LiveAnchor is Quaternion anchor)
            {
                var delta = Quaternion.Normalize(Quaternion.Conjugate(binding.SourceAnchor) * rotation);
                rotation = Quaternion.Normalize(anchor * LimitDistalRotation(delta, binding.LimbAxis, binding.Name.ToString()));
            }
            float controlWeight = strength;
            if (binding.OpeningPose is Quaternion opening)
                rotation = Quaternion.Normalize(Quaternion.Slerp(opening,rotation,openingWeight));
            else controlWeight *= openingWeight;
            if (binding.Name == Pelvis && _pelvisComponentSpace && componentRot is Quaternion comp)
            {
                var worldRot = SmoothRotation(binding.Bone, Quaternion.Normalize(comp * rotation), smoothing);
                rotation = Quaternion.Normalize(worldToComponent * worldRot);
            }
            else
            {
                rotation = SmoothRotation(binding.Bone, rotation, smoothing);
            }
            control.BoneRotation = GadgetPoseOverride.ToRotator(rotation);
            if (control.bApplyTranslation) pelvisControl = control;
            if (_contactRig.Count > 0) _commandedContactRotations[binding.Bone] = rotation;
            control.ControlStrength = controlWeight;
            control.StrengthTarget = controlWeight;
            if (binding.Bone == _observedBone) _lastForearmCommand = controlWeight >= 0.999f ? rotation : null;
        }
        if (clip.IsCueKnockdown && elapsed >= duration * 0.48f)
            rootOffset += LandingWallOffset(mesh,stepSeconds);
        Vector3 pelvisPosition;
        if (_groundTakedownMode)
        {
            // Blend directly between supine floor pelvis positions (never from standing RootReferenceZ = 105cm!)
            // so punch transitions never pop the enemy upward into Batman's face.
            Vector3 targetPelvis = _pelvisAnchorLocal + rootOffset;
            if (_smoothedPelvis is Vector3 lastPelvis && smoothing < 1f)
                targetPelvis = Vector3.Lerp(lastPelvis, targetPelvis, smoothing);
            _smoothedPelvis = targetPelvis;
            pelvisPosition = Vector3.Lerp(_openingPelvis ?? targetPelvis, targetPelvis, openingWeight);
        }
        else
        {
            var pelvisAnchor = _fixedPelvis
                ? Vector3.Lerp(_openingPelvis ?? _pelvisAnchorLocal, pelvisBase, openingWeight)
                : pelvisBase;
            var pelvisOffset = rootOffset * openingWeight;
            pelvisPosition = pelvisAnchor + pelvisOffset;
            pelvisOffset += GroundCorrection(mesh, strength * openingWeight, authoredContact, manualHeight, pelvisPosition, stepSeconds) *
                openingWeight;
            if (_smoothedPelvis is Vector3 lastPelvis && smoothing < 1f)
                pelvisOffset = Vector3.Lerp(lastPelvis, pelvisOffset, smoothing);
            _smoothedPelvis = pelvisOffset;
            pelvisPosition = pelvisAnchor + pelvisOffset;
        }
        if (pelvisControl is not null) pelvisControl.BoneTranslation = pelvisPosition;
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

    private static readonly FName Pelvis = new("Bip01_Pelvis");
    private static readonly FName Spine1 = new("Bip01_Spine1");
    private const string UppercutClip = "AKVR_Shadow_BsAi_Knockout_Uppercut_01";
    private const string HammerKoClip = "AKVR_Shadow_BsAi_020_Hammer_KO";
    private const string LeftHookKoClip = "AKVR_Shadow_BsAi_Knockout_LeftHook_01";
    private const string BatclawPullClip = "AKVR_Shadow_BsAi_React_BatClaw_Success_Pull";
    private const string BatclawLaunchClip = "AKVR_Shadow_BsAi_Batclaw_Followup_010_PunchTo";
    private const float BatclawLaunchEntranceSeconds = 0.14f;
    private const float BatclawLaunchHangStartSeconds = 0.20f;
    private const float BatclawLaunchHangSmoothing = 0.035f;
    private const string BatclawSlamClip = "AKVR_Shadow_BsAi_Batclaw_Followup_020_KDwn";
    private static bool IsBatclawClip(string name) => name.Contains("Batclaw", StringComparison.OrdinalIgnoreCase);

    private static bool StaysUpright(ExternalAnimationTracks clip, float from, float to)
    {
        float openingHeight = clip.SampleKey(clip.SampleFrame(from),0).Position.Z;
        int first = Math.Max(0,(int)(from * clip.Rate));
        int last = Math.Min(clip.Frames.Length - 1,(int)MathF.Ceiling(to * clip.Rate));
        for (int i = first; i <= last; i++)
            if (openingHeight - clip.GetKey(i,0).Position.Z > 30f) return false;
        return true;
    }

    private static Vector3? ReadChestForward(SkeletalMeshComponent mesh)
    {
        var atoms = mesh.SpaceBases;
        var pelvis = mesh.MatchRefBone(Pelvis);
        var chest = mesh.MatchRefBone(new FName("Bip01_Spine3"));
        var left = mesh.MatchRefBone(new FName("Bip01_L_Clavicle"));
        var right = mesh.MatchRefBone(new FName("Bip01_R_Clavicle"));
        if (Math.Min(Math.Min(pelvis, chest), Math.Min(left, right)) < 0 ||
            Math.Max(Math.Max(pelvis, chest), Math.Max(left, right)) >= atoms.Count) return null;
        var up = atoms[chest].Translation - atoms[pelvis].Translation;
        var side = atoms[right].Translation - atoms[left].Translation;
        if (up.Z < 10f) return null;
        var forward = Vector3.Cross(up, side);
        forward.Z = 0f;
        return float.IsFinite(forward.LengthSquared()) && forward.LengthSquared() > 0.02f ?
            Vector3.Normalize(forward) : null;
    }

    private static float Smooth(float value) => value*value*(3f-2f*value);

    private Quaternion SmoothRotation(int bone, Quaternion target, float blend)
    {
        if (blend < 1f && _smoothedRotations.TryGetValue(bone, out var last))
        {
            if (Quaternion.Dot(last, target) < 0f) target = Quaternion.Negate(target);
            target = Quaternion.Normalize(Quaternion.Slerp(last, target, blend));
        }
        _smoothedRotations[bone] = target;
        return target;
    }

    private void MoveIntoCueLane(RPawnVillain enemy, float elapsed)
    {
        if (_cueTravel == Vector3.Zero || elapsed >= 0.55f || enemy.Physics != Actor.EPhysics.PHYS_Walking) return;
        float desired = 24f * Smooth(Math.Clamp((elapsed - 0.07f) / 0.38f,0f,1f));
        float step = Math.Clamp(desired - _cueTravelApplied,0f,5f);
        if (step < 0.01f) return;
        Vector3 start = enemy.Location;
        // The pawn's native sweep owns actual displacement and wall contact.
        enemy.Move(_cueTravel * step);
        var delta = enemy.Location - start;
        _cueTravelApplied += step;
        if (float.IsFinite(delta.LengthSquared()) && delta.LengthSquared() <= 49f)
        {
            _pelvisAnchorWorld += delta;
            _cueDistance += Vector3.Dot(delta,_cueTravel);
        }
    }

    private bool TryReadPelvisAnchor(SkeletalMeshComponent mesh)
    {
        int pelvis = mesh.MatchRefBone(new FName("Bip01_Pelvis"));
        var atoms = mesh.SpaceBases;
        if (pelvis < 0 || pelvis >= atoms.Count) return false;
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        if (MathF.Abs(rotation.LengthSquared()-1f) > 0.02f || component.Scale < 0.05f) return false;
        _pelvisAnchorLocal = atoms[pelvis].Translation;
        _pelvisAnchorWorld = component.Translation + Vector3.Transform(_pelvisAnchorLocal * component.Scale, rotation);
        return float.IsFinite(_pelvisAnchorWorld.LengthSquared());
    }

    private Vector3 PelvisBase(SkeletalMeshComponent mesh)
    {
        if (_groundTakedownMode || !_lockHorizontal || _standingContact || (_clip is { } active && IsBatclawClip(active.Name)))
            return _pelvisAnchorLocal;
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        if (MathF.Abs(rotation.LengthSquared()-1f) > 0.02f || component.Scale < 0.05f) return _pelvisAnchorLocal;
        var anchor = Vector3.Transform(_pelvisAnchorWorld - component.Translation, Quaternion.Conjugate(rotation)) / component.Scale;
        // Keep the horizontal anchor on short native motion. An external teleport
        // remains authoritative and must never leave the mesh behind.
        if (Vector2.DistanceSquared(new(anchor.X,anchor.Y),new(_pelvisAnchorLocal.X,_pelvisAnchorLocal.Y)) > 10000f)
            return _pelvisAnchorLocal;
        return new Vector3(anchor.X,anchor.Y,_pelvisAnchorLocal.Z);
    }

    private Quaternion PelvisAlignment(SkeletalMeshComponent mesh, ExternalAnimationTracks.Facing? baked)
    {
        if (baked is null || _liveOpeningForward is not Vector3 forward || mesh.SpaceBases.Count == 0)
            return Quaternion.Identity;
        var root = FromQuat(mesh.SpaceBases[0].Rotation);
        if (MathF.Abs(root.LengthSquared() - 1f) > 0.02f) return Quaternion.Identity;
        root = Quaternion.Normalize(root);
        var predicted = Vector3.Transform(baked.RootVector, root);
        return Quaternion.Conjugate(root) * HeadingRotation(predicted, forward) * root;
    }

    private static Quaternion HeadingRotation(Vector3 from, Vector3 to)
    {
        float sine = from.X*to.Y - from.Y*to.X;
        float cosine = from.X*to.X + from.Y*to.Y;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(sine, cosine));
    }

    private static Quaternion TunerClipRotation(ClipChoice choice, float ease)
    {
        const float radians = MathF.PI / 180f;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, choice.Turn * ease * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -choice.Pitch * ease * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, choice.Roll * ease * radians);
    }

    private void Stop(string reason = "replaced or interrupted")
    {
        var clip = _clip;
        var enemy = _enemy;
        var attacker = _koAttacker;
        var floorHandoff = _onFloorKnockdown;
        var world = _world;
        _clip = null;
        if (_poseClockControl != 0) PoseClocks.Remove(_poseClockControl);
        _poseClockControl = 0;
        _koAttacker = null;
        _onFloorKnockdown = null;
        _groundTakedownMode = false;
        _groundTakedownOpeningPelvis = null;
        _holdEndPose = false;
        if (clip is not null && clip.Name == GroundTakedownMath.KoClipName && enemy is { IsValid: true })
            GroundTakedownController.OnKoClipHandoff(enemy);
        try
        {
            if (clip is not null && enemy is { IsValid: true, bDeleteMe: false } &&
                attacker is { IsValid: true } && world is { IsValid: true } && Game.GetWorldInfo().Ptr == world.Ptr)
            {
                bool completed = reason == "finished";
                bool alreadyRagdoll = enemy.Mesh is { IsValid: true, PhysicsWeight: > 0.05f };
                bool landed = completed && HasLandingContact();
                bool accepted = enemy.Health <= 0 || EnemyAnimPlayer.FinishDeferredKo(enemy, attacker, settleImportedPose:true);
                _recoveryMode = "ragdoll handoff";
                if (accepted && reason != "script unloaded" && enemy.Mesh is { IsValid: true } mesh)
                {
                    bool keepLanding = landed && clip.Name is (UppercutClip or HammerKoClip or LeftHookKoClip or "AKVR_Shadow_BsAi_GT_080_KO") &&
                        _endTrim >= clip.Duration - 0.04f;
                    var body = new SettledBody(enemy,mesh,world,Environment.TickCount64,enemy.Location,
                        mesh.GetBoneLocation(Pelvis).Z,landed,keepLanding);
                    // DMG_KO can be accepted while the pawn is still animated. Keep
                    // the completed pose available until native physics reads it.
                    if (completed && !alreadyRagdoll && _mesh?.Ptr == mesh.Ptr && _tree is { IsValid: true } tree)
                    {
                        body.PoseBindings = new List<Binding>(_bindings);
                        body.PoseTree = tree;
                        _bindings.Clear();
                    }
                    _instance?._settledBodies.Add(body);
                    _recoveryMode = landed ? "landed KO guard" : "imported KO guard";
                    Debug.Log($"AKVR imported KO guard: queued clip={clip.Name}, pawn={enemy.Ptr}, landed={landed}, completed={completed}, keepLanding={keepLanding}");
                    GuardKoPhysics(body,body.QueuedAt);
                }
            }
            else if (clip is not null && floorHandoff is not null && reason == "finished" &&
                enemy is { IsValid: true, bDeleteMe: false, Health: > 0 } &&
                world is { IsValid: true } && Game.GetWorldInfo().Ptr == world.Ptr)
            {
                if (enemy.Mesh is { IsValid: true } floorMesh)
                    floorMesh.UpdateRBBonesFromSpaceBases(true, true);
                _recoveryMode = "floor knockdown handoff";
                floorHandoff(enemy);
            }
        }
        catch (Exception error) { Debug.Log($"AKVR imported pose ragdoll handoff: {error.Message}"); }
        try
        {
            if (_savedDiscardRootMotion && _mesh is { IsValid: true } restoreMesh)
                restoreMesh.bForceDiscardRootMotion = _hadDiscardRootMotion;
            _savedDiscardRootMotion = false;
            if (_savedGlobalAnimRate && _mesh is { IsValid: true } restoreRateMesh)
                restoreRateMesh.GlobalAnimRateScale = _hadGlobalAnimRate;
            _savedGlobalAnimRate = false;
            RemovePoseControls(_mesh,_tree,_bindings);
            if (clip is not null)
                Debug.Log($"AKVR imported pose preview ended: {clip.Name}, samples={_samples}, forearmTravel={_observedDegrees:0.0}deg, " +
                    $"forearmTrackingError={(_poseErrorSamples == 0 ? "unavailable" : $"{_poseErrorSum / _poseErrorSamples:0.0}deg")}, " +
                    $"maxDistalStep={_maxDistalStep:0.0}deg bone={_maxDistalBone}, floorLift={_maxFloorLift:0.0}cm, " +
                    $"floorMaxStep={_maxFloorStep:0.00}cm, predictedFloorSamples={_predictedFloorSamples}, nativePoseSamples={_nativePoseSamples}, scriptPoseSamples={_scriptPoseSamples}, " +
                    $"standingContact={_standingContact}, capsuleTravel={_maxPawnTravel:0.0}cm, cueTravel={_cueDistance:0.0}cm, " +
                    $"vaultTravel={_vaultTravel:0.0}cm, recovery={_recoveryMode}, reason={reason}");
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
            _contactRig.Clear();
            _commandedContactRotations.Clear();
            _enemy = null;
            _mesh = null;
            _tree = null;
            _world = null;
        }
    }

    private static void RemovePoseControls(SkeletalMeshComponent? mesh, AnimTree? tree, List<Binding> bindings)
    {
        if (bindings.Count == 0) return;
        foreach (var binding in bindings)
            if (binding.Control.IsValid)
            {
                binding.Control.ControlStrength = 0f;
                binding.Control.StrengthTarget = 0f;
            }
        if (tree is not { IsValid: true }) return;
        var lists = tree.SkelControlLists;
        for (int i = lists.Count - 1; i >= 0; i--)
            if (bindings.Exists(binding => lists[i].ControlHead?.Ptr == binding.Control.Ptr)) lists.RemoveAt(i);
        if (mesh is { IsValid: true } && mesh.Animations?.Ptr == tree.Ptr) mesh.InitSkelControls();
    }

    private bool HasLandingContact() =>
        _mesh is { IsValid: true } mesh && _floor is { } floor &&
        MeasureFloorSupport(mesh,floor) is >= -8f and <= 20f;

    internal static void ReleaseLandingForGrab(Pawn pawn)
    {
        if (_instance is not { } preview) return;
        int index = preview._settledBodies.FindIndex(body => body.KeepLanding && body.Enemy.Ptr == pawn.Ptr);
        if (index < 0) return;
        ReleaseSettledBody(preview._settledBodies[index]);
        preview._settledBodies.RemoveAt(index);
    }

    private void UpdateSettledBodies()
    {
        if (_settledBodies.Count == 0) return;
        long now = Environment.TickCount64;
        var world = Game.GetWorldInfo();
        for (int i = _settledBodies.Count - 1; i >= 0; i--)
        {
            var body = _settledBodies[i];
            if (body.Enemy is not { IsValid: true, bDeleteMe: false } ||
                !body.Mesh.IsValid || body.Enemy.Mesh?.Ptr != body.Mesh.Ptr || world.Ptr != body.World.Ptr)
            {
                ReleaseSettledBody(body);
                _settledBodies.RemoveAt(i);
            }
            else if (!GuardKoPhysics(body,now))
            {
                ReleaseSettledBody(body);
                _settledBodies.RemoveAt(i);
                Debug.Log($"AKVR imported KO guard: ended pawn={body.Enemy.Ptr}, attached={body.PhysicsAt != 0}, " +
                    $"travel={body.PeakTravel:0.0}cm, pawnRise={body.PeakRise:0.0}cm, pelvisRise={body.PeakPelvisRise:0.0}cm, " +
                    $"upwardCorrections={body.UpwardCorrections}");
            }
        }
    }

    private static bool GuardKoPhysics(SettledBody body, long now)
    {
        if (body.Mesh.PhysicsAssetInstance is not { IsValid: true } instance ||
            (body.Enemy.Physics != Actor.EPhysics.PHYS_RigidBody && body.Mesh.PhysicsWeight <= 0.05f))
            return now - body.QueuedAt < 3000;
        if (body.LandingHeld) return body.Instance?.Ptr == instance.Ptr;
        var mesh = body.Mesh;
        var parts = instance.Bodies;
        if (parts.Count == 0) return now - body.QueuedAt < 3000;
        body.PeakTravel = MathF.Max(body.PeakTravel, Vector3.Distance(body.Enemy.Location,body.Landing));
        body.PeakRise = MathF.Max(body.PeakRise, body.Enemy.Location.Z - body.Landing.Z);
        float pelvisRise = mesh.GetBoneLocation(Pelvis).Z - body.PelvisAtHandoff;
        if (float.IsFinite(pelvisRise)) body.PeakPelvisRise = MathF.Max(body.PeakPelvisRise,pelvisRise);
        if (body.Instance?.Ptr != instance.Ptr)
        {
            ReleaseBodyPins(body);
            body.Instance = instance;
            body.PhysicsAt = now;
            if (body.PoseBindings is not null) mesh.UpdateRBBonesFromSpaceBases(true,true);
            ReleaseFinishedPose(body);
            Debug.Log($"AKVR imported KO guard: physics attached pawn={body.Enemy.Ptr}, delayMs={now-body.QueuedAt}, landed={body.Landed}");
        }
        if (now - body.PhysicsAt >= 900 || now - body.QueuedAt >= 4000) return false;
        if (body.Landed && now - body.PhysicsAt < 200)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                if (parts[i] is not { IsValid: true } part || part.IsFixed()) continue;
                part.SetFixed(true);
                if (!body.FixedByPreview.Exists(owned => owned.Ptr == part.Ptr)) body.FixedByPreview.Add(part);
            }
            return true;
        }
        if (body.KeepLanding && body.FixedByPreview.Count != 0)
        {
            body.LandingHeld = true;
            Debug.Log($"AKVR imported KO guard: holding authored landing pawn={body.Enemy.Ptr}, " +
                $"fixedBodies={body.FixedByPreview.Count}, pelvisRise={body.PeakPelvisRise:0.0}cm");
            return true;
        }
        if (body.FixedByPreview.Count != 0)
        {
            ReleaseBodyPins(body);
            mesh.SetRBLinearVelocity(Vector3.Zero);
            mesh.SetRBAngularVelocity(Vector3.Zero);
            mesh.PutRigidBodyToSleep();
        }
        var velocity = mesh.GetRBLinearVelocity();
        if (velocity.Z > 85f)
        {
            velocity.Z = 0f;
            mesh.SetRBLinearVelocity(velocity);
            body.UpwardCorrections++;
        }
        return true;
    }

    private static void ReleaseSettledBody(SettledBody body)
    {
        ReleaseBodyPins(body);
        ReleaseFinishedPose(body);
    }

    private static void ReleaseFinishedPose(SettledBody body)
    {
        if (body.PoseBindings is not { } bindings) return;
        RemovePoseControls(body.Mesh,body.PoseTree,bindings);
        body.PoseBindings = null;
        body.PoseTree = null;
    }

    private static void ReleaseBodyPins(SettledBody body)
    {
        if (body.Instance is { IsValid: true })
            foreach (var part in body.FixedByPreview)
                if (part is { IsValid: true }) part.SetFixed(false);
        body.FixedByPreview.Clear();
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
        _floor = null;
        _floorCorrection = _floorApplied = _maxFloorLift = 0f;
        _maxFloorStep = 0f;
        _predictedFloorSamples = 0;
        _floorBones.Clear();
        Vector3 start = enemy.Location + 35f * Vector3.UnitZ;
        var hit = enemy.Trace(out Vector3 point, out Vector3 normal, start - 300f * Vector3.UnitZ, start,
            BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
        if (hit is { IsValid: true } && normal.Z >= 0.72f && float.IsFinite(point.Z))
            _floor = (point, Vector3.Normalize(normal));
        else if (_clip?.Name == BatclawPullClip || _batclawPullTravelScale > 0f)
            _floor = (new Vector3(enemy.Location.X, enemy.Location.Y, enemy.Location.Z - enemy.GetCollisionHeight()), Vector3.UnitZ);
        else return;
        foreach (var (name, radius) in new (string, float)[] {
            ("Bip01_Head", 13f), ("Bip01_Spine2", 14f), ("Bip01_Pelvis", 13f),
            ("Bip01_L_Hand", 4f), ("Bip01_R_Hand", 4f), ("Bip01_L_Forearm", 5f), ("Bip01_R_Forearm", 5f),
            ("Bip01_L_Calf", 6f), ("Bip01_R_Calf", 6f), ("Bip01_L_Foot", 5f), ("Bip01_R_Foot", 5f),
            ("Bip01_L_Toe0Nub", 3f), ("Bip01_R_Toe0Nub", 3f) })
        {
            int bone = mesh.MatchRefBone(new FName(name));
            if (_standingContact && name is not ("Bip01_L_Foot" or "Bip01_R_Foot" or "Bip01_L_Toe0Nub" or "Bip01_R_Toe0Nub"))
                continue;
            if (bone >= 0) _floorBones.Add((bone, radius));
        }
    }

    private void PrepareContactRig(SkeletalMeshComponent mesh)
    {
        _contactRig.Clear();
        if (!_fixedPelvis || _floorBones.Count == 0 || _bindings.Find(binding => binding.Name == Pelvis) is not { } pelvis)
            return;
        var atoms = mesh.SpaceBases;
        var indices = new Dictionary<int,int>();
        var radii = new Dictionary<int,float>();
        foreach (var (bone,radius) in _floorBones) radii[bone] = radius;
        bool Include(int bone)
        {
            if (indices.ContainsKey(bone)) return true;
            if (bone < 0 || bone >= atoms.Count) return false;
            if (bone == 0)
            {
                indices.Add(0,_contactRig.Count);
                _contactRig.Add(new ContactBone(0,-1,Vector3.Zero,Quaternion.Identity,0f));
                return true;
            }
            int parent = mesh.MatchRefBone(mesh.GetParentBone(mesh.GetBoneName(bone)));
            if (parent < 0 || parent >= bone || !Include(parent) ||
                ReadLocalRotation(mesh,bone,parent) is not Quaternion rotation) return false;
            var parentRotation = Quaternion.Normalize(FromQuat(atoms[parent].Rotation));
            var translation = Vector3.Transform(atoms[bone].Translation-atoms[parent].Translation,Quaternion.Conjugate(parentRotation));
            if (!float.IsFinite(translation.LengthSquared())) return false;
            indices.Add(bone,_contactRig.Count);
            _contactRig.Add(new ContactBone(bone,indices[parent],translation,rotation,radii.GetValueOrDefault(bone)));
            return true;
        }
        foreach (var (bone,_) in _floorBones)
            if (!Include(bone)) { _contactRig.Clear(); return; }
        if (!indices.ContainsKey(pelvis.Bone)) { _contactRig.Clear(); return; }
        _contactPelvis = pelvis.Bone;
        _contactPose = new (Vector3,Quaternion)[_contactRig.Count];
    }

    private float PredictFloorSupport(SkeletalMeshComponent mesh, Vector3 pelvisPosition,
        (Vector3 Point, Vector3 Normal) floor, Vector3 componentOrigin, Quaternion componentRotation, float scale)
    {
        var atoms = mesh.SpaceBases;
        if (atoms.Count == 0) return float.PositiveInfinity;
        var root = FromQuat(atoms[0].Rotation);
        if (MathF.Abs(root.LengthSquared() - 1f) > 0.02f) return float.PositiveInfinity;
        _contactPose[0] = (atoms[0].Translation,Quaternion.Normalize(root));
        float lowest = float.PositiveInfinity;
        for (int i = 1; i < _contactRig.Count; i++)
        {
            var bone = _contactRig[i];
            var (parentPosition,parentRotation) = _contactPose[bone.Parent];
            var localRotation = _commandedContactRotations.GetValueOrDefault(bone.Bone,bone.Rotation);
            var position = bone.Bone == _contactPelvis ? pelvisPosition : parentPosition + Vector3.Transform(bone.Translation,parentRotation);
            var worldRot = bone.Bone == _contactPelvis && _pelvisComponentSpace
                ? Quaternion.Normalize(localRotation)
                : Quaternion.Normalize(parentRotation * localRotation);
            _contactPose[i] = (position, worldRot);
            if (bone.Radius > 0f)
            {
                var world = componentOrigin + Vector3.Transform(position * scale,componentRotation);
                lowest = Math.Min(lowest,Vector3.Dot(world-floor.Point,floor.Normal) - bone.Radius * scale);
            }
        }
        return lowest;
    }

    private Vector3 GroundCorrection(SkeletalMeshComponent mesh, float strength, bool authoredContact, float manualHeight,
        Vector3 pelvisPosition, float stepSeconds)
    {
        bool isBatclawPull = _clip?.Name == BatclawPullClip;
        bool isBatclawSlam = _clip?.Name == BatclawSlamClip;
        if (_clip is { } activeClip && IsBatclawClip(activeClip.Name) && !isBatclawSlam && !isBatclawPull) return Vector3.Zero;
        if (_floorBones.Count == 0) return Vector3.Zero;
        (Vector3 Point, Vector3 Normal) floor;
        if (isBatclawPull && _enemy is { IsValid: true } pullEnemy)
        {
            // Use the enemy's live capsule ground elevation every frame so long pulls across street slopes
            // never use a stale start-position floor plane (no walk-on-air, no leg sinking).
            float liveFloorZ = pullEnemy.Location.Z - pullEnemy.GetCollisionHeight();
            floor = (new Vector3(pullEnemy.Location.X, pullEnemy.Location.Y, liveFloorZ), Vector3.UnitZ);
        }
        else if (_floor is { } sampledFloor)
        {
            floor = sampledFloor;
        }
        else return Vector3.Zero;
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        float scale = component.Scale;
        if (MathF.Abs(rotation.LengthSquared() - 1f) > 0.02f || !float.IsFinite(scale) || scale < 0.05f) return Vector3.Zero;
        rotation = Quaternion.Normalize(rotation);
        float previous = _floorApplied;
        if (strength >= 0.45f)
        {
            float predicted = _contactRig.Count > 0
                ? PredictFloorSupport(mesh,pelvisPosition,floor,component.Translation,rotation,scale)
                : float.PositiveInfinity;
            bool usePrediction = float.IsFinite(predicted);
            // During a standing blend, the mesh still carries parts of the previous
            // pose. Hold the last correction until the new foot prediction is reliable.
            float lowest = usePrediction ? predicted : _standingContact ? float.PositiveInfinity : MeasureFloorSupport(mesh,floor);
            if (float.IsFinite(lowest))
            {
                float needed = (1.5f - lowest) / floor.Normal.Z;
                if (authoredContact) needed += manualHeight * (usePrediction ? 1f : strength);
                if (usePrediction) _predictedFloorSamples++;
                else needed = (needed + _floorApplied) / strength;
                float target = isBatclawPull ? Math.Clamp(needed, 0f, 35f) :
                    _standingContact ? Math.Clamp(needed,-12f,20f) :
                    Math.Clamp(needed,authoredContact ? -35f : 0f,95f);
                _floorCorrection = SmoothClearance(_floorCorrection,target,stepSeconds);
            }
        }
        _floorApplied = _floorCorrection * strength;
        _maxFloorStep = Math.Max(_maxFloorStep,MathF.Abs(_floorApplied-previous));
        _maxFloorLift = Math.Max(_maxFloorLift, _floorApplied);
        return Vector3.Transform((_floorCorrection / scale) * Vector3.UnitZ, Quaternion.Conjugate(rotation));
    }

    private static float SmoothClearance(float current, float target, float seconds)
    {
        float change = (target-current) * (1f-MathF.Exp(-seconds / 0.045f));
        return current + Math.Clamp(change,-160f*seconds,240f*seconds);
    }

    private float MeasureFloorSupport(SkeletalMeshComponent mesh, (Vector3 Point, Vector3 Normal) floor)
    {
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        float scale = component.Scale;
        if (MathF.Abs(rotation.LengthSquared() - 1f) > 0.02f || !float.IsFinite(scale) || scale < 0.05f)
            return float.PositiveInfinity;
        rotation = Quaternion.Normalize(rotation);
        var atoms = mesh.SpaceBases;
        float lowest = float.PositiveInfinity;
        foreach (var (bone, radius) in _floorBones)
            if (bone < atoms.Count)
            {
                var point = component.Translation + Vector3.Transform(atoms[bone].Translation * scale, rotation);
                lowest = Math.Min(lowest, Vector3.Dot(point - floor.Point, floor.Normal) - radius * scale);
            }
        return lowest;
    }

    private void UpdateLandingWallTarget(RPawnVillain enemy, SkeletalMeshComponent mesh, float elapsed)
    {
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        float scale = component.Scale;
        if (MathF.Abs(rotation.LengthSquared() - 1f) > 0.02f || !float.IsFinite(scale) || scale < 0.05f) return;
        if (elapsed >= _nextWallSample && elapsed <= _endTrim - _startTrim)
        {
            _nextWallSample = elapsed + 0.055f;
            var atoms = mesh.SpaceBases;
            Vector3 wanted = Vector3.Zero;
            foreach (var (bone, radius) in _floorBones)
            {
                if (bone >= atoms.Count) continue;
                var point = component.Translation + Vector3.Transform(atoms[bone].Translation * scale,rotation) - _wallCorrection;
                var start = enemy.Location;
                start.Z = point.Z;
                var path = point - start;
                if (path.LengthSquared() < 36f) continue;
                var end = point + Vector3.Normalize(path) * (radius + 3f);
                var hit = enemy.Trace(out Vector3 location, out Vector3 normal, end, start,
                    BmSDK.Component.ECollisionFilter.COF_TraceWorldActors, Vector3.Zero, out _, 0);
                if (hit is not { IsValid: true } || MathF.Abs(normal.Z) > 0.35f) continue;
                normal.Z = 0f;
                if (normal.LengthSquared() < 0.1f) continue;
                normal = Vector3.Normalize(normal);
                float depth = radius + 3f - Vector3.Dot(point - location, normal);
                if (depth > wanted.Length()) wanted = normal * Math.Min(depth, 52f);
            }
            _wallTarget = wanted;
        }
    }

    private Vector3 LandingWallOffset(SkeletalMeshComponent mesh, float stepSeconds)
    {
        var component = mesh.LocalToWorldBoneAtom;
        var rotation = FromQuat(component.Rotation);
        float scale = component.Scale;
        if (MathF.Abs(rotation.LengthSquared() - 1f) > 0.02f || !float.IsFinite(scale) || scale < 0.05f) return Vector3.Zero;
        var step = _wallTarget - _wallCorrection;
        float length = step.Length();
        if (length > 0.001f) _wallCorrection += step * (SmoothClearance(0f,length,stepSeconds)/length);
        return Vector3.Transform(_wallCorrection / scale, Quaternion.Conjugate(rotation));
    }

    private static Quaternion FromQuat(GameObject.FQuat q) => new(q.X, q.Y, q.Z, q.W);
}

[Script]
public sealed class ImportedPosePreviewScript : Script
{
    public override void Main() => ImportedPosePreview.Load();
    public override void OnLoad() => ImportedPosePreview.Load();
    public override void OnTick() => ImportedPosePreview.Tick();
    public override void OnUnload() => ImportedPosePreview.Unload();
}

[ScriptComponent]
public sealed class ImportedPoseClockHook : ScriptComponent<SkelControlBase>
{
    [ComponentRedirect(nameof(SkelControlBase.TickSkelControl))]
    private void TickSkelControl(float deltaSeconds, SkeletalMeshComponent mesh)
    {
        Owner.TickSkelControl(deltaSeconds,mesh);
        try { ImportedPosePreview.AdvanceFromMesh(Owner.Ptr,mesh); }
        catch (Exception error) { ImportedPosePreview.DisableMeshClock(Owner.Ptr,error); }
    }
}
