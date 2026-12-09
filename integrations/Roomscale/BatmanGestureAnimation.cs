using BmSDK.BmGame;
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Stopwatch = System.Diagnostics.Stopwatch;
using BmSDK;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Body-only overlay. Root translation, physical movement, and the camera stay
// on Knight's existing paths. Keep this clip bank separate from enemy tracks.
[Script]
public sealed class BatmanGestureAnimation : Script
{
    // Tunable Arkham Shadow 1-to-1 Dodge (CapeEvade) timing & framing offsets.
    private const float DodgeEaseInSeconds = 0.08f;
    private const float DodgeEaseOutSeconds = 0.27f;
    private const float DodgeArmReturnLeadSeconds = 0.19f;
    private const float DodgeTorsoScale = 0.90f;
    private const float DodgeLeadLegLiftBoostRad = 0.14f;

    // Shadow CapeEvade opening-frame (f0) upper-arm and forearm directions in Batman actor space (+X fwd, +Y right, +Z up).
    // Aligns Knight's bent idle LocalAtoms arm rest pose to Shadow's opening frame so additive deltas (especially
    // CapeEvade_B's straight-arm forward thrust) reproduce Shadow's exact forward hand trajectory 1-to-1.
    private static readonly Vector3 EvadeBLeftUpperF0 = Vector3.Normalize(new(-2f, -7f, -28f));
    private static readonly Vector3 EvadeBLeftForeF0 = Vector3.Normalize(new(9f, -1f, -26f));
    private static readonly Vector3 EvadeBRightUpperF0 = Vector3.Normalize(new(4f, 9f, -27f));
    private static readonly Vector3 EvadeBRightForeF0 = Vector3.Normalize(new(15f, 0f, -23f));
    private static readonly Vector3 EvadeLLeftUpperF0 = Vector3.Normalize(new(-2f, -12f, -26f));
    private static readonly Vector3 EvadeLLeftForeF0 = Vector3.Normalize(new(24f, 9f, -10f));
    private static readonly Vector3 EvadeLRightUpperF0 = Vector3.Normalize(new(-1f, 8f, -28f));
    private static readonly Vector3 EvadeLRightForeF0 = Vector3.Normalize(new(7f, 5f, -26f));
    private static readonly Vector3 EvadeRLeftUpperF0 = Vector3.Normalize(new(-1f, -7f, -28f));
    private static readonly Vector3 EvadeRLeftForeF0 = Vector3.Normalize(new(7f, -6f, -26f));
    private static readonly Vector3 EvadeRRightUpperF0 = Vector3.Normalize(new(-2f, 12f, -26f));
    private static readonly Vector3 EvadeRRightForeF0 = Vector3.Normalize(new(24f, -9f, -10f));

    private sealed record Track(string Name, int Rate, float Duration, string Space, Dictionary<string,float[][]> Bones, Dictionary<string,float[]>? BindDirections = null, Dictionary<string,float[][]>? ComponentDeltas = null, float[][]? EyeFromPelvisCm = null);
    private sealed record Channel(FName Name, SkelControlSingleBone Control, Quaternion From, Quaternion ParentBasis, float[][] Frames,
        Quaternion? Entry, bool IsArm, bool IsFinger = false, bool KickTorso = false);
    private readonly Dictionary<string, Track> dashFingerTracks = new();
    private static BatmanGestureAnimation? instance;
    private readonly List<Channel> channels = new();
    private SkelControlSingleBone? pelvisDropControl;
    private RPawnPlayer? pawn;
    private SkeletalMeshComponent? mesh;
    private AnimTree? tree;
    private BatmanAnimationMask mask;
    private ReactionGesture gesture;
    private float playDuration, sourceDuration;
    private long startedAtTicks;
    private long fadeAtTicks;
    private float fadeStrength;
    private float fadeDuration = 0.12f;
    private const ReactionGesture KickGesture = (ReactionGesture)(-1);
    private float kickSample, appliedKickSample;
    private string? appliedKickClip;
    internal static bool TryAppliedKick(RPawnPlayer pawn, string clip, out float sample)
    {
        if (instance is { } driver && driver.pawn?.Ptr == pawn.Ptr &&
            driver.gesture == KickGesture && driver.appliedKickClip == clip)
        {
            sample = driver.appliedKickSample;
            return true;
        }
        sample = 0;
        return false;
    }
    private static readonly Dictionary<string, Track> kickTracks = new();
    internal static void SetKickPose(RPawnPlayer pawn, string clip, float sample) {
        if (instance is not {} driver) return;
        if (driver.pawn?.Ptr != pawn.Ptr || driver.gesture != KickGesture || driver.kickClip != clip) {
            driver.Start(pawn, KickGesture, clip, BatmanAnimationMask.Legs, false, 0f);
            if (driver.pawn?.Ptr != pawn.Ptr || driver.gesture != KickGesture) return;
            driver.kickClip = clip;
            driver.holdEndPose = true;
        }
        driver.kickSample = sample;
    }
    internal static bool KickLandingOn(RPawnPlayer pawn) => PlayingKickOn(pawn) && instance!.redirectLanding;
    internal static bool PlayingKickOn(RPawnPlayer pawn) => PlayingKick && instance?.pawn?.Ptr == pawn.Ptr;
    internal static bool PlayingKick => instance is { pawn: not null, gesture: KickGesture };
    internal static void ReleaseKick() => Fade(KickGesture, .09f);
    internal static void FadeKick() => Fade(KickGesture, .20f);
    private string? kickClip;
    private bool componentKick;
    private Quaternion kickHeading;
    private float[][]? approachEyes;
    private float approachUnitsPerCm;
    private bool holdEndPose;
    private bool mirror;
    private bool loggedVaultPose;
    private bool redirectLanding;
    private bool stockRedirectRunUp, stockRedirectPushOff;
    private static Track? landingTrack;
    private const string NamePrefix = "CH_Btmn_";
    private const string RunUpClip = "CH_Btmn_010_Redirect_RunUp";
    private const string StepOnClip = "CH_Btmn_010_Redirect_StepOn";
    private const string Space = "BatmanForwardRightUpDeltaV1";
    private const string Bank = "akvr_batman_gesture_clips";

    public override void Main() => instance = this;
    public override void OnLoad() => instance = this;
    public override void OnEnterMenu() => Clear();
    public override void OnUnload() { Clear(); if (instance == this) instance = null; }

    internal static bool OwnsPose(RPawnPlayer pawn) => instance?.pawn?.Ptr == pawn.Ptr;

    internal static bool ClaimsLegs(RPawnPlayer pawn) =>
        instance is { } value && value.pawn?.Ptr == pawn.Ptr && value.mask is (BatmanAnimationMask.Legs or BatmanAnimationMask.FullBody);

    internal static bool ClaimsTorso(RPawnPlayer pawn, out float blendWeight)
    {
        if (instance is { } value && value.pawn?.Ptr == pawn.Ptr &&
            value.mask == BatmanAnimationMask.FullBody && value.IsDodgeGesture)
        {
            blendWeight = value.CurrentStrength();
            return true;
        }
        blendWeight = 0f;
        return false;
    }

    internal static bool ClaimsArms(RPawnPlayer pawn) =>
        instance is { } value && value.pawn?.Ptr == pawn.Ptr && value.IsArmPoseActive();

    internal static bool TryReadDodgeCape(RPawnPlayer pawn, out ReactionGesture direction, out float phase, out float weight)
    {
        direction = default;
        phase = weight = 0f;
        if (instance is not { } value || value.pawn?.Ptr != pawn.Ptr || !value.IsDodgeGesture ||
            value.playDuration <= 0f) return false;
        direction = value.gesture;
        long tick = value.fadeAtTicks == 0 ? Stopwatch.GetTimestamp() : value.fadeAtTicks;
        phase = Math.Clamp(value.ElapsedSeconds(tick) / value.playDuration, 0f, 1f);
        weight = value.CurrentStrength();
        return weight > 0f;
    }

    private bool IsDodgeGesture => gesture is ReactionGesture.DodgeLeft or ReactionGesture.DodgeRight or ReactionGesture.DodgeBack;

    private bool IsArmPoseActive()
    {
        if (!IsDodgeGesture || mask is not (BatmanAnimationMask.Arms or BatmanAnimationMask.FullBody) || fadeAtTicks != 0)
            return false;
        float elapsed = ElapsedSeconds(Stopwatch.GetTimestamp());
        return elapsed >= 0f && elapsed < MathF.Max(0.12f, playDuration - DodgeArmReturnLeadSeconds);
    }

    private float ElapsedSeconds(long nowTicks) =>
        (float)((nowTicks - startedAtTicks) / (double)Stopwatch.Frequency);

    private float CurrentStrength()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        if (fadeAtTicks != 0)
        {
            float fadeElapsed = (float)((nowTicks - fadeAtTicks) / (double)Stopwatch.Frequency);
            return fadeStrength * (1f - Smooth(Math.Clamp(fadeElapsed / MathF.Max(0.02f, fadeDuration), 0f, 1f)));
        }
        return Strength(ElapsedSeconds(nowTicks));
    }

    internal static void Stop(ReactionGesture? only = null)
    {
        if (instance is { } player && (only is null || only == player.gesture)) player.Clear();
    }

    internal static void Fade(ReactionGesture only, float durationSeconds = 0.12f)
    {
        if (instance is { pawn: not null, fadeAtTicks: 0 } player && only == player.gesture)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            player.fadeStrength = player.Strength(player.ElapsedSeconds(nowTicks));
            player.fadeDuration = Math.Clamp(durationSeconds, 0.04f, 1.0f);
            player.fadeAtTicks = nowTicks;
        }
    }

    internal static void PlayHeld(RPawnPlayer pawn, ReactionGesture gesture, string? clipOverride = null)
    {
        if (instance is not { } player) return;
        var profile = EnemyReactionConfig.Get(gesture);
        string name = !string.IsNullOrEmpty(clipOverride) ? clipOverride : profile.BatmanAnimation;
        if (name.Length == 0) return;
        try
        {
            player.Start(pawn, gesture, name, profile.BatmanMask, mirrored: false, seconds: 0f);
            player.holdEndPose = true;
        }
        catch (Exception error)
        {
            player.Clear();
            Debug.Log($"AKVR Batman held gesture animation unavailable: {error.Message}");
        }
    }

    internal static void Play(RPawnPlayer pawn, ReactionGesture gesture, float seconds = 0f)
    {
        if (instance is not { } player) return;
        var profile = EnemyReactionConfig.Get(gesture);
        bool mirror = gesture == ReactionGesture.DodgeLeft && profile.BatmanAnimation.Length == 0;
        if (mirror) profile = EnemyReactionConfig.Get(ReactionGesture.DodgeRight);
        string name = profile.BatmanAnimation;
        if (gesture == ReactionGesture.VaultRunUp && name.Length == 0)
        {
            var contact = EnemyReactionConfig.Get(ReactionGesture.VaultContact);
            if (contact.BatmanAnimation == RunUpClip) { profile = contact; name = RunUpClip; }
        }
        if (gesture == ReactionGesture.VaultContact && name == RunUpClip) name = StepOnClip;
        if (name.Length == 0) return;
        try { player.Start(pawn, gesture, name, profile.BatmanMask, mirror, seconds); }
        catch (Exception error)
        {
            player.Clear();
            Debug.Log($"AKVR Batman gesture animation unavailable: {error.Message}");
        }
    }

    private void Start(RPawnPlayer player, ReactionGesture requestedGesture, string name,
        BatmanAnimationMask selectedMask, bool mirrored, float seconds)
    {
        if (!name.StartsWith(NamePrefix,StringComparison.Ordinal) || !EnemyReactionConfig.IsValidAnimationName(name) ||
            player.Mesh is not { IsValid: true } target || target.Animations is not AnimTree { IsValid: true } graph ||
            graph.Ptr == target.AnimTreeTemplate?.Ptr || !target.bEnableSkeletalMeshSkelControls || target.bIgnoreControllers != 0)
            return;
        if (requestedGesture == KickGesture && kickTracks.TryGetValue(name, out var cached)) {
            StartTrack(player,target,graph,requestedGesture,selectedMask,mirrored,seconds,cached);
            return;
        }
        string? folder = Path.GetDirectoryName(Environment.ProcessPath);
        if (folder is null) return;
        string path = Path.Combine(folder,Bank,name+".json");
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is < 2 or > 2_000_000) return;
        using var stream = info.OpenRead();
        var clip = JsonSerializer.Deserialize<Track>(stream);
        if (clip is null || clip.Space != Space || clip.Name != name || clip.Rate != 30 ||
            clip.Bones is not { Count: > 0 and <= 24 } || !float.IsFinite(clip.Duration) || clip.Duration is <= 0f or > 10f)
            throw new InvalidDataException("Unsupported player animation track");

        if (requestedGesture == KickGesture) kickTracks[name] = clip;
        StartTrack(player, target, graph, requestedGesture, selectedMask, mirrored, seconds, clip);
    }

    internal static void PlayRedirectLanding(RPawnPlayer player, bool fromGlideKick = false)
    {
        if (instance is not { } driver || player.Mesh is not { IsValid: true } target ||
            target.Animations is not AnimTree { IsValid: true } graph || graph.Ptr == target.AnimTreeTemplate?.Ptr ||
            !target.bEnableSkeletalMeshSkelControls || target.bIgnoreControllers != 0) return;
        try
        {
            landingTrack ??= CreateLandingTrack();
            driver.StartTrack(player, target, graph, fromGlideKick ? KickGesture : ReactionGesture.VaultContact, BatmanAnimationMask.Legs, false,
                FreeflowContact.RedirectLandingMs / 1000f, landingTrack, landing: true);
        }
        catch (Exception error)
        {
            driver.Clear();
            Debug.Log($"AKVR redirect landing pose unavailable: {error.Message}");
        }
    }

    private static Track CreateLandingTrack()
    {
        // Deep Arkham Shadow landing crouch: forward thigh, bent knee, and counter-rotated ankle.
        // The pose is additive around Batman's lateral axis.
        Dictionary<string, float[][]> bones = new();
        foreach (string side in new[] { "L", "R" })
            foreach (var (joint, pitch) in new[] { ("Thigh", -34f), ("Calf", 66f), ("Foot", -30f) })
            {
                float[][] frames = new float[14][];
                for (int i = 0; i < frames.Length; ++i)
                {
                    float weight = i <= 3 ? Smooth(i / 3f) : 1f - Smooth((i - 3) / 10f);
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, pitch * weight * MathF.PI / 180f);
                    frames[i] = [q.X, q.Y, q.Z, q.W];
                }
                bones[$"Bip01_{side}_{joint}"] = frames;
            }
        return new("Redirect landing", 30, 13f / 30f, Space, bones);
    }

    private void StartTrack(RPawnPlayer player, SkeletalMeshComponent target, AnimTree graph, ReactionGesture requestedGesture,
        BatmanAnimationMask selectedMask, bool mirrored, float seconds, Track clip, bool landing = false)
    {
        var atoms = target.SpaceBases;
        bool steppingOn = !landing && requestedGesture == ReactionGesture.VaultContact;
        var previous = ((steppingOn && gesture == ReactionGesture.VaultRunUp) || (requestedGesture == KickGesture && gesture == KickGesture)) && pawn?.Ptr == player.Ptr &&
            mesh?.Ptr == target.Ptr && tree?.Ptr == graph.Ptr ? channels.ToArray() : [];
        Clear();
        mesh = target;
        tree = graph;
        mask = selectedMask;
        mirror = mirrored;
        fadeAtTicks = 0;
        fadeDuration = 0.12f;
        holdEndPose = false;
        loggedVaultPose = false;
        redirectLanding = landing;
        stockRedirectRunUp = requestedGesture == ReactionGesture.VaultRunUp && clip.Name == RunUpClip;
        stockRedirectPushOff = requestedGesture == ReactionGesture.VaultContact && clip.Name == StepOnClip;
        // Keep the upper body/pelvis/clavicles out of the vault gesture track so Batman's torso never
        // pitches forward or fights ArmIkProbe.TickTorso() during the jump-up; only the legs animate.
        if (stockRedirectRunUp || stockRedirectPushOff) mask = BatmanAnimationMask.Legs;
        bool includeFullArms = requestedGesture is ReactionGesture.DodgeLeft or ReactionGesture.DodgeRight or ReactionGesture.DodgeBack;
        var component = ToQuaternion(target.LocalToWorldBoneAtom.Rotation);
        // For vault run-up/push-off and stick-dodges, derive basis yaw from the mesh's own current
        // component rotation (not player.Rotation.Yaw, which AlignRedirectBody just snapped this tick
        // before LocalToWorld updated) so parentBasis matches component on the exact start tick.
        float basisYaw = player.Rotation.Yaw * (MathF.PI / 180f);
        if (stockRedirectRunUp || stockRedirectPushOff || includeFullArms)
        {
            Vector3 meshFwd = Vector3.Transform(Vector3.UnitX, component);
            if (meshFwd.X * meshFwd.X + meshFwd.Y * meshFwd.Y > 0.001f)
                basisYaw = MathF.Atan2(meshFwd.Y, meshFwd.X);
        }
        if (requestedGesture == KickGesture && EnemyGlideKick.TryApproachYaw(player, out float approachYaw))
            basisYaw = approachYaw;
        var actorHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, basisYaw);
        componentKick = requestedGesture == KickGesture && !landing && clip.ComponentDeltas != null;
        if (componentKick) kickHeading = actorHeading;
        approachEyes = null;
        var localAtoms = target.LocalAtoms;
        bool hasLocalAtoms = localAtoms.Stride == 32 && localAtoms.Count > 0 && localAtoms.Count <= localAtoms.Capacity;
        if (componentKick && !clip.Name.EndsWith("_Kick", StringComparison.Ordinal) &&
            clip.EyeFromPelvisCm is { } eyes && eyes.Length == (int)MathF.Round(clip.Duration * clip.Rate) + 1 &&
            Array.TrueForAll(eyes, v => v is { Length: 3 } && Array.TrueForAll(v, float.IsFinite)) && hasLocalAtoms)
        {
            int knee = target.MatchRefBone(new FName("Bip01_L_Calf"));
            if (knee >= 0 && knee < localAtoms.Count)
            {
                // Shadow's bind-pose hip-to-knee length is 45.615 cm.
                approachUnitsPerCm = localAtoms[knee].Translation.Length() * target.LocalToWorldBoneAtom.Scale / 45.615f;
                if (approachUnitsPerCm is > .25f and < 4f) approachEyes = eyes;
            }
        }
        Dictionary<string, (Quaternion ParentRot, Quaternion From)>? restOverrides = null;
        if (includeFullArms && hasLocalAtoms)
        {
            restOverrides = BuildDodgeArmRestOverrides(target, localAtoms, component, actorHeading, requestedGesture);
        }
        if (requestedGesture == KickGesture && !landing && hasLocalAtoms && clip.BindDirections is { } directions)
        {
            restOverrides = new(StringComparer.Ordinal);
            foreach (var joints in new[] {
                new[] { "Pelvis", "Spine", "Spine1", "Spine2", "Neck" },
                new[] { "L_Thigh", "L_Calf", "L_Foot", "L_Toe0" },
                new[] { "R_Thigh", "R_Calf", "R_Foot", "R_Toe0" } })
            {
                var parentBone = target.GetParentBone(new FName("Bip01_" + joints[0]));
                if (!TryAnimComponentRotation(target, localAtoms, parentBone, out var parent)) continue;
                for (int j = 0; j < joints.Length - 1; j++)
                {
                    string bone = "Bip01_" + joints[j];
                    int idx = target.MatchRefBone(new FName(bone));
                    int child = target.MatchRefBone(new FName("Bip01_" + joints[j+1]));
                    if (idx < 0 || child < 0 || idx >= localAtoms.Count || child >= localAtoms.Count ||
                        !directions.TryGetValue(bone, out var axis) || axis.Length != 3) break;
                    var local = ToQuaternion(localAtoms[idx].Rotation);
                    var basis = Quaternion.Normalize(Quaternion.Conjugate(component * parent) * actorHeading);
                    var segment = Vector3.Transform(localAtoms[child].Translation, local);
                    var desired = Vector3.Transform(new Vector3(axis[0], axis[1], axis[2]), basis);
                    var aligned = Quaternion.Normalize(FromToRotation(segment, desired) * local);
                    restOverrides[bone] = (parent, aligned);
                    parent = Quaternion.Normalize(parent * aligned);
                    // The toe has no child direction of its own. Its component-space
                    // delta still needs the same aligned foot basis as the boot.
                    if (j == joints.Length - 2 && joints[j + 1].EndsWith("_Toe0", StringComparison.Ordinal))
                        restOverrides["Bip01_" + joints[j + 1]] = (parent, ToQuaternion(localAtoms[child].Rotation));
                }
            }
        }
        foreach (var (source, frames) in (componentKick ? clip.ComponentDeltas! : clip.Bones))
        {
            bool kickTorso = componentKick && source is ("Bip01_Pelvis" or "Bip01_Spine" or "Bip01_Spine1" or "Bip01_Spine2") &&
                restOverrides?.ContainsKey(source) == true;
            if (!kickTorso && !Includes(source, mask, includeFullArms)) continue;
            string boneText = source;
            if (mirror && source.StartsWith("Bip01_L_",StringComparison.Ordinal)) boneText = "Bip01_R_"+source[8..];
            if (mirror && source.StartsWith("Bip01_R_",StringComparison.Ordinal)) boneText = "Bip01_L_"+source[8..];
            int expectedFrames = (int)MathF.Round(clip.Duration * clip.Rate) + 1;
            if (frames is null || frames.Length != expectedFrames || Array.Exists(frames,frame =>
                frame is not { Length:4 } || !Array.TrueForAll(frame,float.IsFinite) || MathF.Abs(Rotation(frame).LengthSquared()-1f)>0.01f))
                throw new InvalidDataException($"Invalid player track for {source}");
            FName bone = new(boneText);
            int index = target.MatchRefBone(bone);
            FName parentName = index > 0 ? target.GetParentBone(bone) : FName.None;
            int parent = index > 0 ? target.MatchRefBone(parentName) : -1;
            if (parent < 0 || index >= atoms.Count || parent >= atoms.Count)
                throw new InvalidDataException($"Batman mesh missing {boneText}");
            bool isArm = IsArmBone(boneText);
            Quaternion parentRotation, from;
            if (restOverrides != null && restOverrides.TryGetValue(boneText, out var alignedBone))
            {
                parentRotation = alignedBone.ParentRot;
                from = alignedBone.From;
            }
            else if ((includeFullArms || isArm || requestedGesture == KickGesture) && hasLocalAtoms && index < localAtoms.Count &&
                TryAnimComponentRotation(target, localAtoms, parentName, out var animParentRot))
            {
                // Capture pure AnimTree rest pose from LocalAtoms across all dodge bones so neither VR torso
                // counter-rotation on Spine nor VR arm IK on frame 0 contaminates or splits the delta basis.
                parentRotation = animParentRot;
                from = ToQuaternion(localAtoms[index].Rotation);
            }
            else
            {
                parentRotation = ToQuaternion(atoms[parent].Rotation);
                from = Quaternion.Normalize(Quaternion.Conjugate(parentRotation) * ToQuaternion(atoms[index].Rotation));
            }
            var parentBasis = Quaternion.Normalize(Quaternion.Conjugate(component * parentRotation) * actorHeading);
            Quaternion? entry = null;
            foreach (var last in previous)
                if (last.Name == bone)
                {
                    entry = from;
                    from = last.From;
                    parentBasis = last.ParentBasis;
                    break;
                }
            var control = AttachGestureControl(graph, bone);
            if (componentKick)
            {
                control.BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace;
                entry = ToQuaternion(atoms[index].Rotation);
            }
            channels.Add(new(bone, control, from, parentBasis, frames, entry, isArm, KickTorso: kickTorso));
        }
        if (channels.Count == 0) { Clear(); return; }
        if (includeFullArms && mask is (BatmanAnimationMask.Arms or BatmanAnimationMask.FullBody))
            AttachDashFingers(target, graph, clip, mirror);
        if (requestedGesture == ReactionGesture.GroundTakedownPose)
            pelvisDropControl = AttachPelvisDropControl(graph);
        target.InitSkelControls();
        pawn = player;
        gesture = requestedGesture;
        sourceDuration = gesture is ReactionGesture.DodgeRight or ReactionGesture.DodgeLeft or ReactionGesture.DodgeBack
            ? Math.Min(1.0f, clip.Duration) : clip.Duration;
        playDuration = seconds > 0f ? seconds : (IsDodgeGesture ? FreeflowContact.StickDodgeAnimSeconds : sourceDuration);
        if (stockRedirectRunUp) sourceDuration = Math.Min(sourceDuration, 0.43f);
        else if (gesture == ReactionGesture.VaultRunUp) sourceDuration = Math.Min(sourceDuration, playDuration * 1.6f);
        startedAtTicks = Stopwatch.GetTimestamp();
        if (requestedGesture != ReactionGesture.GroundTakedownPose)
            MotionCombat.PublishGestureView(player.Ptr);
        Debug.Log($"AKVR Batman gesture animation: {gesture} {clip.Name} bones={channels.Count} mask={mask} mirrored={mirror}");
        if (!landing && gesture is ReactionGesture.VaultRunUp or ReactionGesture.VaultContact)
            LogVaultLegs(target, "start");
    }

    private void AttachDashFingers(SkeletalMeshComponent target, AnimTree graph, Track bodyClip, bool mirrored)
    {
        if (bodyClip.Name is not ("CH_Btmn_CapeEvade_L" or "CH_Btmn_CapeEvade_R" or "CH_Btmn_CapeEvade_B") ||
            target.SkeletalMesh is not { IsValid: true } asset) return;
        try
        {
            if (!dashFingerTracks.TryGetValue(bodyClip.Name, out var fingers))
            {
                string? game = Path.GetDirectoryName(Environment.ProcessPath);
                if (game is null) return;
                var file = new FileInfo(Path.Combine(game, Bank, bodyClip.Name + ".dash-fingers.json"));
                if (!file.Exists || file.Length is < 2 or > 500_000) return;
                using var stream = file.OpenRead();
                fingers = JsonSerializer.Deserialize<Track>(stream);
                int expected = (int)MathF.Round(bodyClip.Duration * 30f) + 1;
                if (fingers is null || fingers.Name != bodyClip.Name || fingers.Space != "BatmanDashPalmDeltaV1" ||
                    fingers.Rate != 30 || fingers.Duration != bodyClip.Duration || fingers.Bones is not { Count: 30 } ||
                    fingers.Bones.Values.Any(frames => frames is null || frames.Length != expected ||
                        Array.Exists(frames, frame => frame is not { Length: 4 } || !Array.TrueForAll(frame, float.IsFinite) ||
                            MathF.Abs(Rotation(frame).LengthSquared() - 1f) > 0.01f))) return;
                dashFingerTracks.Add(bodyClip.Name, fingers);
            }
            var reference = asset.RefBasesInvMatrix;
            if (reference.Stride != 32 || reference.Count > reference.Capacity) return;
            var pending = new List<(FName Bone, Quaternion Neutral, Quaternion Basis, float[][] Frames)>(30);
            foreach (char side in "LR")
            {
                string prefix = $"Bip01_{side}_";
                int wrist = target.MatchRefBone(new FName(prefix + "Hand"));
                int thumb = target.MatchRefBone(new FName(prefix + "Finger0"));
                int middle = target.MatchRefBone(new FName(prefix + "Finger2"));
                if (wrist < 0 || thumb < 0 || middle < 0 || Math.Max(wrist, Math.Max(thumb, middle)) >= reference.Count) return;
                Vector3 origin = ReferencePosition(reference[wrist]);
                Vector3 forward = Vector3.Normalize(ReferencePosition(reference[middle]) - origin);
                Vector3 thumbOffset = ReferencePosition(reference[thumb]) - origin;
                Vector3 across = Vector3.Normalize(thumbOffset - Vector3.Dot(thumbOffset, forward) * forward);
                Vector3 normal = Vector3.Cross(forward, across);
                if (!float.IsFinite(normal.LengthSquared()) || normal.LengthSquared() < 0.95f) return;
                Quaternion palm = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                    forward.X, forward.Y, forward.Z, 0, across.X, across.Y, across.Z, 0,
                    normal.X, normal.Y, normal.Z, 0, 0, 0, 0, 1));
                char sourceSide = mirrored ? (side == 'L' ? 'R' : 'L') : side;
                for (int digit = 0; digit < 5; digit++)
                for (int segment = 0; segment < 3; segment++)
                {
                    string suffix = "Finger" + digit + (segment == 0 ? "" : segment.ToString());
                    FName bone = new(prefix + suffix);
                    int joint = target.MatchRefBone(bone);
                    int parent = joint < 0 ? -1 : target.MatchRefBone(target.GetParentBone(bone));
                    if (joint < 0 || parent < 0 || Math.Max(joint, parent) >= reference.Count ||
                        !fingers.Bones.TryGetValue($"Bip01_{sourceSide}_{suffix}", out var frames)) return;
                    Quaternion parentInverse = ToQuaternion(reference[parent].Rotation);
                    Quaternion neutral = Quaternion.Normalize(parentInverse * Quaternion.Conjugate(ToQuaternion(reference[joint].Rotation)));
                    Quaternion basis = Quaternion.Normalize(parentInverse * palm);
                    if (!float.IsFinite(neutral.LengthSquared()) || !float.IsFinite(basis.LengthSquared())) return;
                    pending.Add((bone, neutral, basis, frames));
                }
            }
            foreach (var finger in pending)
                channels.Add(new(finger.Bone, AttachGestureControl(graph, finger.Bone), finger.Neutral, finger.Basis,
                    finger.Frames, null, IsArm: true, IsFinger: true));
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR dash finger pose unavailable: {error.Message}");
        }
    }

    private static Vector3 ReferencePosition(GameObject.FBoneAtom inverse)
    {
        var rotation = Quaternion.Conjugate(ToQuaternion(inverse.Rotation));
        return Vector3.Transform(-inverse.Translation, rotation) / inverse.Scale;
    }

    private static SkelControlSingleBone AttachGestureControl(AnimTree graph, FName bone)
    {
        var lists = graph.SkelControlLists;
        string boneText = bone.ToString();
        int slot = -1;
        for (int i=0; i<lists.Count; i++) if (lists[i].BoneName==bone) { slot=i; break; }
        var existing = slot < 0 ? null : lists[slot].ControlHead;
        var control = new SkelControlSingleBone(graph,"AKVRBatmanGesture_"+boneText) {
            ControlName = new FName("AKVRBatmanGesture_"+boneText),
            bApplyRotation = true, bAddRotation = false, bApplyTranslation = false,
            BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ParentBoneSpace,
            IgnoreAtOrAboveLOD = int.MaxValue, ControlStrength = 0f, StrengthTarget = 0f,
            bSetStrengthFromAnimNode = false, bControlledByAnimMetada = false
        };
        if (slot < 0) lists.Add(new AnimTree.FSkelControlListHead {BoneName=bone,ControlHead=control});
        else if (existing is null) lists[slot] = new AnimTree.FSkelControlListHead {BoneName=bone,ControlHead=control};
        else
        {
            var tail = existing;
            for (int link=0; tail.NextControl is { IsValid:true } next; link++)
            {
                if (link==64) throw new InvalidDataException("Batman skeletal-control chain did not end");
                tail = next;
            }
            tail.NextControl = control;
        }
        return control;
    }

    private static SkelControlSingleBone AttachPelvisDropControl(AnimTree graph)
    {
        var bone = new FName("Bip01_Pelvis");
        var lists = graph.SkelControlLists;
        int slot = -1;
        for (int i = 0; i < lists.Count; i++) if (lists[i].BoneName == bone) { slot = i; break; }
        var existing = slot < 0 ? null : lists[slot].ControlHead;
        var control = new SkelControlSingleBone(graph, "AKVRBatmanGesture_PelvisDrop")
        {
            ControlName = new FName("AKVRBatmanGesture_PelvisDrop"),
            bApplyRotation = false,
            bAddRotation = false,
            bApplyTranslation = true,
            bAddTranslation = true,
            BoneTranslationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
            IgnoreAtOrAboveLOD = int.MaxValue,
            ControlStrength = 0f,
            StrengthTarget = 0f,
            bSetStrengthFromAnimNode = false,
            bControlledByAnimMetada = false,
        };
        if (slot < 0) lists.Add(new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control });
        else if (existing is null) lists[slot] = new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control };
        else
        {
            var tail = existing;
            for (int link = 0; tail.NextControl is { IsValid: true } next; link++)
            {
                if (link == 64) throw new InvalidDataException("Batman pelvis skeletal-control chain did not end");
                tail = next;
            }
            tail.NextControl = control;
        }
        return control;
    }

    internal static void ApplyBeforeArmIk() => instance?.ApplyPose();

    private void ApplyPose()
    {
        if (pawn is not { } player) return;
        try
        {
            var controller = Game.GetPlayerController(0);
            long nowTicks = Stopwatch.GetTimestamp();
            float elapsed = ElapsedSeconds(nowTicks);
            float fadeElapsed = fadeAtTicks != 0 ? (float)((nowTicks - fadeAtTicks) / (double)Stopwatch.Frequency) : 0f;
            if (!player.IsValid || player.Health <= 0 || controller.Pawn?.Ptr != player.Ptr || controller.IsPaused() || controller.bCinematicMode ||
                player.Mesh?.Ptr != mesh?.Ptr || mesh?.Animations?.Ptr != tree?.Ptr || mesh is not { IsValid:true } ||
                (fadeAtTicks == 0 ? (!holdEndPose && elapsed >= playDuration + (stockRedirectRunUp ? 0.20f : 0f)) : fadeElapsed >= fadeDuration))
            { Clear(); return; }
            if (gesture != ReactionGesture.GroundTakedownPose)
                MotionCombat.PublishGestureView(player.Ptr);
            float observationAt = stockRedirectPushOff ? 0.13f : playDuration * 0.65f;
            if (!redirectLanding && !loggedVaultPose && elapsed >= observationAt &&
                gesture is ReactionGesture.VaultRunUp or ReactionGesture.VaultContact)
            {
                loggedVaultPose = true;
                LogVaultLegs(mesh,"active");
            }
            float strength = fadeAtTicks == 0 ? Strength(elapsed) : fadeStrength * (1f - Smooth(Math.Clamp(fadeElapsed / MathF.Max(0.02f, fadeDuration), 0f, 1f)));
            if (fadeAtTicks != 0) elapsed = (float)((fadeAtTicks - startedAtTicks) / (double)Stopwatch.Frequency);
            float sourceTime = Math.Clamp(elapsed / playDuration, 0f, 1f) * sourceDuration;
            if (gesture == KickGesture && !redirectLanding) sourceTime = kickSample;
            if (stockRedirectPushOff)
            {
                const float plantSeconds = 0.20f;
                const float plantSourceSeconds = 0.036f;
                float release = Math.Clamp((elapsed - plantSeconds) / (playDuration - plantSeconds), 0f, 1f);
                sourceTime = elapsed < plantSeconds ? elapsed / plantSeconds * plantSourceSeconds :
                    plantSourceSeconds + release * (sourceDuration - plantSourceSeconds);
            }
            bool isDodge = IsDodgeGesture;
            bool isGroundKneel = gesture == ReactionGesture.GroundTakedownPose;
            if (isGroundKneel && pelvisDropControl is { IsValid: true } pDrop)
            {
                float dropCm = Math.Clamp(CombatTuning.Current.GroundTakedownCrouchDropCm, 10f, 70f);
                pDrop.BoneTranslation = new Vector3(0f, 0f, -dropCm * strength);
                pDrop.ControlStrength = pDrop.StrengthTarget = strength;
            }
            Quaternion kickToMesh = Quaternion.Identity;
            if (componentKick)
            {
                if (EnemyGlideKick.TryApproachYaw(player, out float yaw))
                    kickHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw);
                if (approachEyes is { } eyes && fadeAtTicks == 0 && EnemyGlideKick.Owns(player))
                {
                    float frame = Math.Clamp(sourceTime * 30f, 0, eyes.Length - 1);
                    int i = (int)frame;
                    var a = eyes[i]; var b = eyes[Math.Min(i + 1, eyes.Length - 1)];
                    var offset = Vector3.Lerp(new(a[0],a[1],a[2]), new(b[0],b[1],b[2]), frame - i);
                    MotionCombat.PublishKickApproachEye(player.Ptr, mesh.Ptr, Vector3.Transform(offset * approachUnitsPerCm, kickHeading));
                }
                kickToMesh = Quaternion.Normalize(Quaternion.Conjugate(ToQuaternion(mesh.LocalToWorldBoneAtom.Rotation)) * kickHeading);
            }
            bool armsOwned = !isDodge || IsArmPoseActive();
            foreach (var channel in channels)
            {
                if (channel.IsArm && !armsOwned)
                {
                    // Hand arm ownership back to ArmIkProbe.ArmTrackingReturn with zero fighting on Hand/Forearm/UpperArm.
                    channel.Control.ControlStrength = channel.Control.StrengthTarget = 0f;
                    continue;
                }
                float frame = Math.Clamp(sourceTime*30f,0,channel.Frames.Length-1);
                int i = (int)frame;
                var q = Quaternion.Slerp(Rotation(channel.Frames[i]),Rotation(channel.Frames[Math.Min(i+1,channel.Frames.Length-1)]),frame-i);
                if (mirror) q = channel.IsFinger ? new(-q.X,-q.Y,q.Z,q.W) : new(-q.X,q.Y,-q.Z,q.W);
                if (channel.IsFinger)
                {
                    var fingerBasis = channel.ParentBasis;
                    var rotation = Quaternion.Normalize(fingerBasis * q * Quaternion.Conjugate(fingerBasis) * channel.From);
                    float remaining = MathF.Max(0.12f, playDuration - DodgeArmReturnLeadSeconds) - elapsed;
                    channel.Control.BoneRotation = GadgetPoseOverride.ToRotator(rotation);
                    channel.Control.ControlStrength = channel.Control.StrengthTarget =
                        strength * Smooth(Math.Clamp(remaining / 0.11f, 0f, 1f));
                    continue;
                }
                string bone = gesture == KickGesture ? string.Empty : channel.Name.ToString();
                if (isDodge)
                {
                    if (bone is "Bip01_Pelvis" or "Bip01_Spine" or "Bip01_Spine1" or "Bip01_Spine2")
                        q = Quaternion.Slerp(Quaternion.Identity, q, DodgeTorsoScale);
                    else if ((gesture == ReactionGesture.DodgeLeft && bone == "Bip01_L_Thigh") ||
                             (gesture == ReactionGesture.DodgeRight && bone == "Bip01_R_Thigh") ||
                             (gesture == ReactionGesture.DodgeBack && bone == "Bip01_L_Thigh"))
                    {
                        float liftCurve = MathF.Sin(Math.Clamp(sourceTime / Math.Max(0.1f, sourceDuration), 0f, 1f) * MathF.PI);
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -DodgeLeadLegLiftBoostRad * liftCurve) * q;
                    }
                }
                if (isGroundKneel)
                {
                    // CH_Btmn_010_GroundTakedownPose is authored over a 45 deg forward-pitched kneeling pelvis.
                    // Because Legs-only keeps the upright torso clean for VR HMD/ArmIkProbe, use a grounded
                    // kneeling leg bend matching the pelvis drop so Batman's knees stay down on the floor.
                    q = bone switch
                    {
                        "Bip01_L_Thigh" => Quaternion.CreateFromAxisAngle(Vector3.UnitY, -52f * MathF.PI / 180f),
                        "Bip01_L_Calf" => Quaternion.CreateFromAxisAngle(Vector3.UnitY, 96f * MathF.PI / 180f),
                        "Bip01_L_Foot" => Quaternion.CreateFromAxisAngle(Vector3.UnitY, -40f * MathF.PI / 180f),
                        "Bip01_R_Thigh" => Quaternion.CreateFromAxisAngle(Vector3.UnitY, -14f * MathF.PI / 180f),
                        "Bip01_R_Calf" => Quaternion.CreateFromAxisAngle(Vector3.UnitY, 92f * MathF.PI / 180f),
                        "Bip01_R_Foot" => Quaternion.CreateFromAxisAngle(Vector3.UnitY, -42f * MathF.PI / 180f),
                        _ => Quaternion.Identity,
                    };
                }
                if (stockRedirectRunUp || stockRedirectPushOff)
                {
                    // Fluent 240ms leg rise during run-up (40..280ms), firm 220ms boot-plant hold on contact,
                    // then smooth 340ms leg retraction as Batman impulses up and over the enemy.
                    float reach = stockRedirectRunUp
                        ? Smooth(Math.Clamp((elapsed - 0.04f) / 0.24f, 0f, 1f))
                        : 1f - Smooth(Math.Clamp((elapsed - 0.22f) / 0.34f, 0f, 1f));
                    // Compensate for the neutral upright pelvis (Legs-only mask) so the knee and boot sole keep
                    // the exact same chest-level plant (+66cm forward) without tilting the torso into the camera.
                    if (bone == "Bip01_L_Thigh")
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.10f * reach) * q;
                    else if (bone == "Bip01_L_Calf")
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -1.18f * reach) * q;
                    else if (bone == "Bip01_L_Foot")
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.25f * reach) * q;
                    else if (bone == "Bip01_R_Thigh" && stockRedirectRunUp)
                    {
                        float stride = Smooth(Math.Clamp((elapsed - 0.03f) / 0.16f, 0f, 1f)) * (1f - 0.6f * reach);
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -0.18f * stride) * q;
                    }
                }
                if (bone.Contains("Clavicle",StringComparison.Ordinal))
                {
                    float angle = 2f*MathF.Acos(Math.Clamp(MathF.Abs(q.W),0f,1f));
                    const float limit = 20f*MathF.PI/180f;
                    if (angle > limit) q = Quaternion.Slerp(Quaternion.Identity,q,limit/angle);
                }
                var basis = channel.ParentBasis;
                // Shadow component deltas include every animated ancestor. Apply them to the
                // aligned rest bone in approach space, then into the currently rendered mesh.
                q = componentKick
                    ? Quaternion.Normalize(kickToMesh * q * Quaternion.Conjugate(basis) * channel.From)
                    : Quaternion.Normalize(basis*q*Quaternion.Conjugate(basis)*channel.From);
                float channelStrength = strength;
                if (channel.Entry is { } entry)
                {
                    q = Quaternion.Slerp(entry, q, Smooth(Math.Clamp(elapsed / 0.08f, 0f, 1f)));
                    channelStrength = gesture == KickGesture ? (componentKick && fadeAtTicks == 0 ? 1f : strength) : Smooth(Math.Clamp((playDuration - elapsed) / 0.12f, 0f, 1f));
                }
                if (channel.KickTorso && kickClip?.EndsWith("_Kick", StringComparison.Ordinal) == true)
                    channelStrength *= 1f - Smooth(Math.Clamp(sourceTime / .15f, 0f, 1f));
                channel.Control.BoneRotation = GadgetPoseOverride.ToRotator(q);
                channel.Control.ControlStrength = channel.Control.StrengthTarget = channelStrength;
            }
            if (gesture == KickGesture && !redirectLanding && strength > .01f) {
                appliedKickClip = kickClip;
                appliedKickSample = sourceTime;
            }
        }
        catch (Exception error) { Debug.Log($"AKVR Batman gesture animation cleared: {error.Message}"); Clear(); }
    }

    private void Clear()
    {
        try { DetachControls(); }
        catch (Exception error) { Debug.Log($"AKVR Batman gesture cleanup: {error.Message}"); }
        finally
        {
            if (pawn is { } oldPawn && !MotionCombat.OwnsGestureView(oldPawn))
                MotionCombat.PublishGestureView(0);
            pawn = null;
            if (approachEyes != null) MotionCombat.PublishKickApproachEye(0, 0, Vector3.Zero);
            approachEyes = null;
            kickClip = appliedKickClip = null;
            pelvisDropControl = null;
            channels.Clear();
            tree = null;
            mesh = null;
        }
    }

    private void DetachControls()
    {
        if (pelvisDropControl is { IsValid: true } pDrop)
            pDrop.ControlStrength = pDrop.StrengthTarget = 0f;
        foreach (var channel in channels)
            if (channel.Control.IsValid) channel.Control.ControlStrength = channel.Control.StrengthTarget = 0f;
        if (tree is { IsValid:true } graph)
        {
            var lists = graph.SkelControlLists;
            for (int i=lists.Count-1; i>=0; i--)
            {
                var entry = lists[i];
                var head = entry.ControlHead;
                bool headMatches = head is not null && (channels.Exists(channel => channel.Control.Ptr == head.Ptr) ||
                    (pelvisDropControl is not null && head.Ptr == pelvisDropControl.Ptr));
                if (headMatches)
                {
                    var next = head?.NextControl;
                    if (next is null) lists.RemoveAt(i);
                    else lists[i] = new AnimTree.FSkelControlListHead {BoneName=entry.BoneName,ControlHead=next};
                    continue;
                }
                var previous = head;
                for (int link=0; link<64 && previous?.NextControl is { IsValid:true } next; link++)
                {
                    if (channels.Exists(channel => channel.Control.Ptr == next.Ptr) ||
                        (pelvisDropControl is not null && next.Ptr == pelvisDropControl.Ptr))
                    { previous.NextControl=next.NextControl; break; }
                    previous=next;
                }
            }
            if ((channels.Count > 0 || pelvisDropControl is not null) && mesh is { IsValid:true } target && target.Animations?.Ptr==graph.Ptr) target.InitSkelControls();
        }
    }

    private static bool IsArmBone(string bone)
    {
        if (!bone.StartsWith("Bip01_", StringComparison.Ordinal)) return false;
        string joint = bone.Length > 8 && bone[7] == '_' ? bone[8..] : bone[6..];
        return joint is "Clavicle" or "UpperArm" or "Forearm" or "Hand";
    }

    private static bool Includes(string bone, BatmanAnimationMask mask, bool includeFullArms)
    {
        if (!bone.StartsWith("Bip01_", StringComparison.Ordinal)) return false;
        string joint = bone.Length > 8 && bone[7] == '_' ? bone[8..] : bone[6..];
        return joint switch {
            "Thigh" or "Calf" or "Foot" or "Toe0" => mask is BatmanAnimationMask.Legs or BatmanAnimationMask.FullBody,
            "Clavicle" => mask is BatmanAnimationMask.Arms or BatmanAnimationMask.FullBody,
            "UpperArm" or "Forearm" or "Hand" => includeFullArms && mask is BatmanAnimationMask.Arms or BatmanAnimationMask.FullBody,
            "Pelvis" or "Spine" or "Spine1" or "Spine2" => mask == BatmanAnimationMask.FullBody,
            _ => false
        };
    }

    private static Dictionary<string, (Quaternion ParentRot, Quaternion From)> BuildDodgeArmRestOverrides(
        SkeletalMeshComponent target, TArray<GameObject.FBoneAtom> localAtoms,
        Quaternion component, Quaternion actorHeading, ReactionGesture requestedGesture)
    {
        var result = new Dictionary<string, (Quaternion, Quaternion)>(6, StringComparer.Ordinal);
        (Vector3 lu, Vector3 lf, Vector3 ru, Vector3 rf) = requestedGesture switch
        {
            ReactionGesture.DodgeLeft => (EvadeLLeftUpperF0, EvadeLLeftForeF0, EvadeLRightUpperF0, EvadeLRightForeF0),
            ReactionGesture.DodgeRight => (EvadeRLeftUpperF0, EvadeRLeftForeF0, EvadeRRightUpperF0, EvadeRRightForeF0),
            _ => (EvadeBLeftUpperF0, EvadeBLeftForeF0, EvadeBRightUpperF0, EvadeBRightForeF0)
        };
        AddSideArmRestOverride(result, target, localAtoms, component, actorHeading, "L", lu, lf);
        AddSideArmRestOverride(result, target, localAtoms, component, actorHeading, "R", ru, rf);
        return result;
    }

    private static void AddSideArmRestOverride(
        Dictionary<string, (Quaternion ParentRot, Quaternion From)> result,
        SkeletalMeshComponent target, TArray<GameObject.FBoneAtom> localAtoms,
        Quaternion component, Quaternion actorHeading, string side,
        Vector3 targetUpperF0, Vector3 targetForeF0)
    {
        string clavText = $"Bip01_{side}_Clavicle";
        string upperText = $"Bip01_{side}_UpperArm";
        string foreText = $"Bip01_{side}_Forearm";
        string handText = $"Bip01_{side}_Hand";
        int upperIdx = target.MatchRefBone(new FName(upperText));
        int foreIdx = target.MatchRefBone(new FName(foreText));
        int handIdx = target.MatchRefBone(new FName(handText));
        if (upperIdx < 0 || foreIdx < 0 || handIdx < 0 ||
            upperIdx >= localAtoms.Count || foreIdx >= localAtoms.Count || handIdx >= localAtoms.Count)
            return;
        if (!TryAnimComponentRotation(target, localAtoms, new FName(clavText), out var rotClav))
            return;
        var localUpper = ToQuaternion(localAtoms[upperIdx].Rotation);
        var localFore = ToQuaternion(localAtoms[foreIdx].Rotation);
        var localHand = ToQuaternion(localAtoms[handIdx].Rotation);
        var rotUpper = Quaternion.Normalize(rotClav * localUpper);
        var rotFore = Quaternion.Normalize(rotUpper * localFore);
        Vector3 upperOffset = localAtoms[foreIdx].Translation;
        Vector3 foreOffset = localAtoms[handIdx].Translation;
        if (upperOffset.LengthSquared() < 1f || foreOffset.LengthSquared() < 1f)
            return;

        var worldToActor = Quaternion.Conjugate(actorHeading);
        Vector3 upperActor = Vector3.Transform(upperOffset, Quaternion.Normalize(worldToActor * component * rotUpper));
        Vector3 foreActor = Vector3.Transform(foreOffset, Quaternion.Normalize(worldToActor * component * rotFore));

        var alignUpper = FromToRotation(upperActor, targetUpperF0);
        var alignFore = FromToRotation(Vector3.Transform(foreActor, alignUpper), targetForeF0);

        var basisUpper = Quaternion.Normalize(Quaternion.Conjugate(component * rotClav) * actorHeading);
        var fromUpperAligned = Quaternion.Normalize(basisUpper * alignUpper * Quaternion.Conjugate(basisUpper) * localUpper);
        var rotUpperAligned = Quaternion.Normalize(rotClav * fromUpperAligned);

        var basisFore = Quaternion.Normalize(Quaternion.Conjugate(component * rotUpperAligned) * actorHeading);
        var fromForeAligned = Quaternion.Normalize(basisFore * alignFore * Quaternion.Conjugate(basisFore) * localFore);
        var rotForeAligned = Quaternion.Normalize(rotUpperAligned * fromForeAligned);

        result[upperText] = (rotClav, fromUpperAligned);
        result[foreText] = (rotUpperAligned, fromForeAligned);
        result[handText] = (rotForeAligned, localHand);
    }

    private static Quaternion FromToRotation(Vector3 fromDir, Vector3 toDir)
    {
        float fl2 = fromDir.LengthSquared(), tl2 = toDir.LengthSquared();
        if (fl2 < 1e-6f || tl2 < 1e-6f) return Quaternion.Identity;
        Vector3 u = fromDir / MathF.Sqrt(fl2);
        Vector3 v = toDir / MathF.Sqrt(tl2);
        float d = Math.Clamp(Vector3.Dot(u, v), -1f, 1f);
        if (d > 0.9999f) return Quaternion.Identity;
        if (d < -0.9999f)
        {
            Vector3 ortho = MathF.Abs(u.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(u, ortho)), MathF.PI);
        }
        Vector3 c = Vector3.Cross(u, v);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }

    private static bool TryAnimComponentRotation(SkeletalMeshComponent mesh, TArray<GameObject.FBoneAtom> localAtoms,
        FName boneName, out Quaternion componentRotation)
    {
        componentRotation = Quaternion.Identity;
        Span<int> chain = stackalloc int[64];
        int count = 0;
        var current = boneName;
        for (int depth = 0; depth < chain.Length; depth++)
        {
            int idx = mesh.MatchRefBone(current);
            if (idx < 0 || idx >= localAtoms.Count) return false;
            chain[count++] = idx;
            var parent = mesh.GetParentBone(current);
            if (parent == FName.None || parent == current) break;
            current = parent;
        }
        Quaternion q = Quaternion.Identity;
        for (int i = count - 1; i >= 0; i--)
        {
            var r = localAtoms[chain[i]].Rotation;
            var local = new Quaternion(r.X, r.Y, r.Z, r.W);
            if (!float.IsFinite(local.LengthSquared()) || local.LengthSquared() < 0.5f) return false;
            q = Quaternion.Normalize(q * Quaternion.Normalize(local));
        }
        componentRotation = q;
        return true;
    }

    private static Quaternion Rotation(float[] values) => new(values[0],values[1],values[2],values[3]);
    private static Quaternion ToQuaternion(GameObject.FQuat value) => Quaternion.Normalize(new(value.X,value.Y,value.Z,value.W));
    private static float Smooth(float t) => t*t*(3f-2f*t);
    private float Strength(float elapsed)
    {
        float easeIn = redirectLanding ? 0.04f : (holdEndPose ? 0.14f : (IsDodgeGesture ? DodgeEaseInSeconds : 0.10f));
        float easeOut = IsDodgeGesture ? DodgeEaseOutSeconds : 0.12f;
        return Smooth(Math.Clamp(elapsed / easeIn, 0f, 1f)) *
            ((stockRedirectRunUp || holdEndPose) ? 1f : Smooth(Math.Clamp((playDuration - elapsed) / easeOut, 0f, 1f)));
    }

    private void LogVaultLegs(SkeletalMeshComponent target, string stage)
    {
        var head = target.GetBoneLocation(new FName("Bip01_Head"));
        var left = target.GetBoneLocation(new FName("Bip01_L_Foot")) - head;
        var right = target.GetBoneLocation(new FName("Bip01_R_Foot")) - head;
        float bootViewAngle = -1f;
        if (HeadsetGaze.TryReadView(out var eye, out _, out var forward))
        {
            var boot = head + left - eye;
            if (boot.LengthSquared() > 1f)
                bootViewAngle = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(boot),forward),-1f,1f)) * (180f / MathF.PI);
        }
        Debug.Log($"AKVR vault pose: {gesture} {stage} headToLeftFoot={left} headToRightFoot={right} leadBootViewAngle={bootViewAngle:F1}");
    }
}
