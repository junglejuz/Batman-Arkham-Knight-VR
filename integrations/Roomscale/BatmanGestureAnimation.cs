using BmSDK.BmGame;
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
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
    private sealed record Track(string Name, int Rate, float Duration, string Space, Dictionary<string,float[][]> Bones);
    private sealed record Channel(FName Name, SkelControlSingleBone Control, Quaternion From, Quaternion ParentBasis, float[][] Frames,
        Quaternion? Entry);
    private static BatmanGestureAnimation? instance;
    private readonly List<Channel> channels = new();
    private RPawnPlayer? pawn;
    private SkeletalMeshComponent? mesh;
    private AnimTree? tree;
    private BatmanAnimationMask mask;
    private ReactionGesture gesture;
    private float playDuration, sourceDuration;
    private long startedAt;
    private long fadeAt;
    private float fadeStrength;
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

    internal static void Stop(ReactionGesture? only = null)
    {
        if (instance is { } player && (only is null || only == player.gesture)) player.Clear();
    }

    internal static void Fade(ReactionGesture only)
    {
        if (instance is { pawn: not null, fadeAt: 0 } player && only == player.gesture)
        {
            long now = Environment.TickCount64;
            player.fadeStrength = player.Strength((now-player.startedAt)/1000f);
            player.fadeAt = now;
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

        StartTrack(player, target, graph, requestedGesture, selectedMask, mirrored, seconds, clip);
    }

    internal static void PlayRedirectLanding(RPawnPlayer player)
    {
        if (instance is not { } driver || player.Mesh is not { IsValid: true } target ||
            target.Animations is not AnimTree { IsValid: true } graph || graph.Ptr == target.AnimTreeTemplate?.Ptr ||
            !target.bEnableSkeletalMeshSkelControls || target.bIgnoreControllers != 0) return;
        try
        {
            landingTrack ??= CreateLandingTrack();
            driver.StartTrack(player, target, graph, ReactionGesture.VaultContact, BatmanAnimationMask.Legs, false,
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
        var previous = steppingOn && gesture == ReactionGesture.VaultRunUp && pawn?.Ptr == player.Ptr &&
            mesh?.Ptr == target.Ptr && tree?.Ptr == graph.Ptr ? channels.ToArray() : [];
        Clear();
        mesh = target;
        tree = graph;
        mask = selectedMask;
        mirror = mirrored;
        fadeAt = 0;
        loggedVaultPose = false;
        redirectLanding = landing;
        stockRedirectRunUp = requestedGesture == ReactionGesture.VaultRunUp && clip.Name == RunUpClip;
        stockRedirectPushOff = requestedGesture == ReactionGesture.VaultContact && clip.Name == StepOnClip;
        var component = ToQuaternion(target.LocalToWorldBoneAtom.Rotation);
        var actorHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitZ,player.Rotation.Yaw * (MathF.PI/180f));
        var lists = graph.SkelControlLists;
        foreach (var (source, frames) in clip.Bones)
        {
            if (!Includes(source,mask)) continue;
            string boneText = source;
            if (mirror && source.StartsWith("Bip01_L_",StringComparison.Ordinal)) boneText = "Bip01_R_"+source[8..];
            if (mirror && source.StartsWith("Bip01_R_",StringComparison.Ordinal)) boneText = "Bip01_L_"+source[8..];
            int expectedFrames = (int)MathF.Round(clip.Duration * clip.Rate) + 1;
            if (frames is null || frames.Length != expectedFrames || Array.Exists(frames,frame =>
                frame is not { Length:4 } || !Array.TrueForAll(frame,float.IsFinite) || MathF.Abs(Rotation(frame).LengthSquared()-1f)>0.01f))
                throw new InvalidDataException($"Invalid player track for {source}");
            FName bone = new(boneText);
            int index = target.MatchRefBone(bone);
            int parent = index > 0 ? target.MatchRefBone(target.GetParentBone(bone)) : -1;
            if (parent < 0 || index >= atoms.Count || parent >= atoms.Count)
                throw new InvalidDataException($"Batman mesh missing {boneText}");
            var parentRotation = ToQuaternion(atoms[parent].Rotation);
            var from = Quaternion.Normalize(Quaternion.Conjugate(parentRotation) * ToQuaternion(atoms[index].Rotation));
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
            channels.Add(new(bone,control,from,parentBasis,frames,entry));
        }
        if (channels.Count == 0) { Clear(); return; }
        target.InitSkelControls();
        pawn = player;
        gesture = requestedGesture;
        sourceDuration = gesture is ReactionGesture.DodgeRight or ReactionGesture.DodgeLeft or ReactionGesture.DodgeBack
            ? Math.Min(1.0f,clip.Duration) : clip.Duration;
        playDuration = seconds > 0f ? seconds : sourceDuration;
        if (stockRedirectRunUp) sourceDuration = Math.Min(sourceDuration, 0.43f);
        else if (gesture == ReactionGesture.VaultRunUp) sourceDuration = Math.Min(sourceDuration,playDuration*1.6f);
        startedAt = Environment.TickCount64;
        MotionCombat.PublishGestureView(player.Ptr);
        Debug.Log($"AKVR Batman gesture animation: {gesture} {clip.Name} bones={channels.Count} mask={mask} mirrored={mirror}");
        if (!landing && gesture is ReactionGesture.VaultRunUp or ReactionGesture.VaultContact)
            LogVaultLegs(target,"start");
    }

    internal static void ApplyBeforeArmIk() => instance?.ApplyPose();

    private void ApplyPose()
    {
        if (pawn is not { } player) return;
        try
        {
            var controller = Game.GetPlayerController(0);
            long now = Environment.TickCount64;
            float elapsed = (now-startedAt)/1000f;
            if (!player.IsValid || player.Health <= 0 || controller.Pawn?.Ptr != player.Ptr || controller.IsPaused() || controller.bCinematicMode ||
                player.Mesh?.Ptr != mesh?.Ptr || mesh?.Animations?.Ptr != tree?.Ptr || mesh is not { IsValid:true } ||
                (fadeAt == 0 ? elapsed >= playDuration + (stockRedirectRunUp ? 0.20f : 0f) : now - fadeAt >= 120))
            { Clear(); return; }
            MotionCombat.PublishGestureView(player.Ptr);
            float observationAt = stockRedirectPushOff ? 0.13f : playDuration * 0.65f;
            if (!redirectLanding && !loggedVaultPose && elapsed >= observationAt &&
                gesture is ReactionGesture.VaultRunUp or ReactionGesture.VaultContact)
            {
                loggedVaultPose = true;
                LogVaultLegs(mesh,"active");
            }
            float strength = fadeAt == 0 ? Strength(elapsed) : fadeStrength * (1f-Smooth((now-fadeAt)/120f));
            if (fadeAt != 0) elapsed = (fadeAt-startedAt)/1000f;
            float sourceTime = Math.Clamp(elapsed / playDuration, 0f, 1f) * sourceDuration;
            if (stockRedirectPushOff)
            {
                const float plantSeconds = 0.20f;
                const float plantSourceSeconds = 0.036f;
                float release = Math.Clamp((elapsed - plantSeconds) / (playDuration - plantSeconds), 0f, 1f);
                sourceTime = elapsed < plantSeconds ? elapsed / plantSeconds * plantSourceSeconds :
                    plantSourceSeconds + release * (sourceDuration - plantSourceSeconds);
            }
            foreach (var channel in channels)
            {
                float frame = Math.Clamp(sourceTime*30f,0,channel.Frames.Length-1);
                int i = (int)frame;
                var q = Quaternion.Slerp(Rotation(channel.Frames[i]),Rotation(channel.Frames[Math.Min(i+1,channel.Frames.Length-1)]),frame-i);
                if (mirror) q = new(-q.X,q.Y,-q.Z,q.W);
                string bone = channel.Name.ToString();
                if (stockRedirectRunUp || stockRedirectPushOff)
                {
                    float reach = stockRedirectRunUp
                        ? Smooth(Math.Clamp((elapsed - 0.11f) / 0.14f, 0f, 1f))
                        : 1f - Smooth(Math.Clamp((elapsed - 0.20f) / 0.24f, 0f, 1f));
                    // Lower the thigh (+0.58rad) with a natural bent knee (-1.18rad) so the boot sole plants
                    // physically onto the enemy's chest/mid-torso in the lower-left FOV rather than kicking eye-high.
                    if (bone == "Bip01_L_Thigh")
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.58f * reach) * q;
                    else if (bone == "Bip01_L_Calf")
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -1.18f * reach) * q;
                    else if (bone == "Bip01_L_Foot")
                        q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.25f * reach) * q;
                    else if (bone == "Bip01_R_Thigh" && stockRedirectRunUp)
                    {
                        float stride = Smooth(Math.Clamp((elapsed - 0.04f) / 0.14f, 0f, 1f)) * (1f - 0.6f * reach);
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
                q = Quaternion.Normalize(basis*q*Quaternion.Conjugate(basis)*channel.From);
                float channelStrength = strength;
                if (channel.Entry is { } entry)
                {
                    q = Quaternion.Slerp(entry, q, Smooth(Math.Clamp(elapsed / 0.08f, 0f, 1f)));
                    channelStrength = Smooth(Math.Clamp((playDuration - elapsed) / 0.12f, 0f, 1f));
                }
                channel.Control.BoneRotation = GadgetPoseOverride.ToRotator(q);
                channel.Control.ControlStrength = channel.Control.StrengthTarget = channelStrength;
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
            channels.Clear();
            tree = null;
            mesh = null;
        }
    }

    private void DetachControls()
    {
        foreach (var channel in channels)
            if (channel.Control.IsValid) channel.Control.ControlStrength = channel.Control.StrengthTarget = 0f;
        if (tree is { IsValid:true } graph)
        {
            var lists = graph.SkelControlLists;
            for (int i=lists.Count-1; i>=0; i--)
            {
                var entry = lists[i];
                var head = entry.ControlHead;
                if (channels.Exists(channel => channel.Control.Ptr==head?.Ptr))
                {
                    var next = head?.NextControl;
                    if (next is null) lists.RemoveAt(i);
                    else lists[i] = new AnimTree.FSkelControlListHead {BoneName=entry.BoneName,ControlHead=next};
                    continue;
                }
                var previous = head;
                for (int link=0; link<64 && previous?.NextControl is { IsValid:true } next; link++)
                {
                    if (channels.Exists(channel => channel.Control.Ptr==next.Ptr))
                    { previous.NextControl=next.NextControl; break; }
                    previous=next;
                }
            }
            if (channels.Count>0 && mesh is { IsValid:true } target && target.Animations?.Ptr==graph.Ptr) target.InitSkelControls();
        }
    }

    private static bool Includes(string bone, BatmanAnimationMask mask)
    {
        if (!bone.StartsWith("Bip01_",StringComparison.Ordinal)) return false;
        string joint = bone.Length > 8 && bone[7]=='_' ? bone[8..] : bone[6..];
        return joint switch {
            "Thigh" or "Calf" or "Foot" or "Toe0" => mask is BatmanAnimationMask.Legs or BatmanAnimationMask.FullBody,
            "Clavicle" => mask is BatmanAnimationMask.Arms or BatmanAnimationMask.FullBody,
            "Pelvis" or "Spine" or "Spine1" or "Spine2" => mask == BatmanAnimationMask.FullBody,
            _ => false
        };
    }
    private static Quaternion Rotation(float[] values) => new(values[0],values[1],values[2],values[3]);
    private static Quaternion ToQuaternion(GameObject.FQuat value) => Quaternion.Normalize(new(value.X,value.Y,value.Z,value.W));
    private static float Smooth(float t) => t*t*(3f-2f*t);
    private float Strength(float elapsed) => Smooth(Math.Clamp(elapsed/(redirectLanding ? 0.04f : 0.10f),0f,1f)) *
        (stockRedirectRunUp ? 1f : Smooth(Math.Clamp((playDuration-elapsed)/0.12f,0f,1f)));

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
