using System;
using System.Numerics;
using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class ForearmMapIndicator : Script
{
    private readonly record struct Stroke(Vector2 Start, Vector2 End);
    // Glyph coordinates are forearm-local centimeters. The projector mesh lies in local XY.
    private static readonly Vector3 ScreenMeshCenter = new(0, 10.22783f, 1.97560f);
    private static readonly Vector2 ScreenMeshSize = new(44.39867f, 24.97426f);
    private const float LineWidth = .34f;

    private static readonly Stroke[] LauncherGlyph =
    [
        new(new(-.95f, 0), new(.95f, 0)),
        new(new(0, -.95f), new(0, .95f)),
        new(new(-1.42f, -.30f), new(-1.42f, .30f)),
        new(new(1.42f, -.30f), new(1.42f, .30f))
    ];
    // Folded street map with an inset route.
    private static readonly Stroke[] MapGlyph =
    [
        new(new(-1.36f, -.90f), new(-1.36f, .63f)),
        new(new(-1.36f, .63f), new(-.40f, 1.07f)),
        new(new(-.40f, 1.07f), new(.40f, .72f)),
        new(new(.40f, .72f), new(1.36f, 1.07f)),
        new(new(1.36f, 1.07f), new(1.36f, -.47f)),
        new(new(-1.36f, -.90f), new(-.40f, -.47f)),
        new(new(-.40f, -.47f), new(.40f, -.83f)),
        new(new(.40f, -.83f), new(1.36f, -.47f)),
        new(new(-.40f, .02f), new(.40f, .27f))
    ];
    // Target profile between the edges of an identification frame.
    private static readonly Stroke[] MostWantedGlyph =
    [
        new(new(-1.38f, -.92f), new(-1.38f, 1.03f)),
        new(new(1.38f, -.92f), new(1.38f, 1.03f)),
        new(new(-.26f, .76f), new(.26f, .76f)),
        new(new(-.26f, .46f), new(.26f, .46f)),
        new(new(-.90f, -.66f), new(-.37f, -.12f)),
        new(new(-.37f, -.12f), new(.37f, -.12f)),
        new(new(.37f, -.12f), new(.90f, -.66f))
    ];
    // Diamond reticle with open horizontal range marks.
    private static readonly Stroke[] ArGlyph =
    [
        new(new(-.87f, 0), new(0, .87f)),
        new(new(0, .87f), new(.87f, 0)),
        new(new(.87f, 0), new(0, -.87f)),
        new(new(0, -.87f), new(-.87f, 0)),
        new(new(-1.45f, 0), new(-1.16f, 0)),
        new(new(1.16f, 0), new(1.45f, 0)),
        new(new(0, -.10f), new(0, .10f))
    ];
    // Armored vehicle nose with an arrival chevron above the hood.
    private static readonly Stroke[] CallGlyph =
    [
        new(new(-1.43f, -.86f), new(1.43f, -.86f)),
        new(new(-1.43f, -.86f), new(-.92f, -.08f)),
        new(new(-.92f, -.08f), new(.92f, -.08f)),
        new(new(.92f, -.08f), new(1.43f, -.86f)),
        new(new(-1.02f, -.50f), new(-.68f, -.50f)),
        new(new(.68f, -.50f), new(1.02f, -.50f)),
        new(new(-.69f, 1.04f), new(0, .49f)),
        new(new(0, .49f), new(.69f, 1.04f))
    ];
    // Remote transmitter and its signal marks.
    private static readonly Stroke[] RemoteGlyph =
    [
        new(new(-.58f, -.97f), new(.58f, -.97f)),
        new(new(-.58f, -.97f), new(-.58f, .05f)),
        new(new(.58f, -.97f), new(.58f, .05f)),
        new(new(-.58f, .05f), new(.58f, .05f)),
        new(new(0, .05f), new(0, .80f)),
        new(new(-1.27f, .58f), new(-.89f, 1.12f)),
        new(new(.89f, 1.12f), new(1.27f, .58f))
    ];
    private enum Action { Launcher, Map, MostWanted, ArChallenges, CallBatmobile, BatmobileRemote }
    private readonly record struct Indicator(Vector3 Offset, Stroke[] Glyph, Action Action);
    private static readonly Indicator[] Indicators =
    [
        new(Vector3.Zero, LauncherGlyph, Action.Launcher),
        new(new Vector3(-4.1f, 0, 0), MapGlyph, Action.Map),
        new(new Vector3(-8.2f, 0, 0), MostWantedGlyph, Action.MostWanted),
        new(new Vector3(-12.3f, 0, 0), ArGlyph, Action.ArChallenges),
        new(new Vector3(-16.4f, 0, 0), CallGlyph, Action.CallBatmobile),
        new(new Vector3(-20.5f, 0, 0), RemoteGlyph, Action.BatmobileRemote)
    ];
    private const float TouchRadius = 1.9f;
    private const float ReleaseRadius = 2.5f;
    private const float AnimationSeconds = .24f;
    private readonly StaticMeshComponent?[] _markers =
        new StaticMeshComponent?[2 * (LauncherGlyph.Length + MapGlyph.Length + MostWantedGlyph.Length + ArGlyph.Length + CallGlyph.Length + RemoteGlyph.Length)];
    private readonly record struct MovingMarker(int Arm, int Part, Vector3 Origin, Vector3 Travel, Quaternion Facing, Vector3 Scale);
    private readonly System.Collections.Generic.Dictionary<nint, MovingMarker> _moving = new();
    private readonly float[] _openness = new float[2];
    private readonly bool[] _childrenVisible = new bool[2];
    private int _expandedArm = -1;
    private bool _insideBatmobile;
    private int AvailableIndicators => _insideBatmobile ? (int)Action.CallBatmobile : Indicators.Length;
    private Vector3 _launcherOffset = new(21, 0, 6);
    private Vector3 _launcherTweak;
    private Vector2 _launcherAngles;
    private float _launcherScale = 1f;
    private delegate* unmanaged<float> _readLauncherScale;
    [StructLayout(LayoutKind.Sequential)]
    internal struct AngleAdjustments { public Vector2 Launcher, Panel; }
    private static delegate* unmanaged<AngleAdjustments*, void> _readAngles;
    private delegate* unmanaged<uint, float, float, float, void> _haptic;

    internal static AngleAdjustments ReadAngles()
    {
        AngleAdjustments angles = default;
        if (_readAngles != null) _readAngles(&angles);
        return angles;
    }

    internal static Quaternion ForearmTuningRotation(int arm, Vector2 angles)
    {
        const float radians = MathF.PI / 180f;
        float tilt = (arm == 0 ? -angles.X : angles.X) * radians;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitY, tilt) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, angles.Y * radians);
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct OffsetAdjustments { public Vector3 Launcher, Panel; }
    private static delegate* unmanaged<OffsetAdjustments*, void> _readOffsets;
    private static delegate* unmanaged<int> _beamEnabled;
    private static delegate* unmanaged<int> _previewActive;

    internal static OffsetAdjustments ReadAdjustments()
    {
        OffsetAdjustments offsets = default;
        if (_readOffsets != null) _readOffsets(&offsets);
        return offsets;
    }

    internal static bool BeamEnabled => _beamEnabled == null || _beamEnabled() != 0;
    private readonly FName[] _arms = new FName[2];
    private readonly FName[] _indexMiddle = new FName[2];
    private readonly FName[] _indexDistal = new FName[2];
    private SkeletalMeshComponent? _skeleton;
    private delegate* unmanaged<uint, FingerPose*, int> _readFingers;
    private delegate* unmanaged<int> _callBatmobile;
    private bool _disabled;
    private bool _markersVisible;
    private bool _imageMode, _imagesPublished;
    private delegate* unmanaged<int> _imagesReady;
    private delegate* unmanaged<float*, uint, void> _publishImages;
    private delegate* unmanaged<nint, int> _bindSkinUpload;
    private delegate* unmanaged<nint, float*, int*, uint, void> _publishLocalImages;
    private readonly int[] _armBoneIndices = new int[2];
    private bool _skinUploadBound;
    private long _retrySkinUpload;
    private uint _armed;

    [StructLayout(LayoutKind.Sequential)]
    private struct FingerPose { public float Grip, Index, Thumb; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);

    public override void Main()
    {
        _launcherOffset = ReadOffset("launcher", _launcherOffset);
        _arms[0] = new FName("Bip01_L_Forearm");
        _arms[1] = new FName("Bip01_R_Forearm");
        _indexMiddle[0] = new FName("Bip01_L_Finger11");
        _indexMiddle[1] = new FName("Bip01_R_Finger11");
        _indexDistal[0] = new FName("Bip01_L_Finger12");
        _indexDistal[1] = new FName("Bip01_R_Finger12");
        foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            nint module = GetModuleHandleW(name);
            if (module != 0 && NativeLibrary.TryGetExport(module, "akvr_read_hand_gesture", out nint read))
            {
                _readFingers = (delegate* unmanaged<uint, FingerPose*, int>)read;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_call_batmobile", out nint call))
                    _callBatmobile = (delegate* unmanaged<int>)call;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_read_offsets", out nint offsets))
                    _readOffsets = (delegate* unmanaged<OffsetAdjustments*, void>)offsets;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_read_angles", out nint angles))
                    _readAngles = (delegate* unmanaged<AngleAdjustments*, void>)angles;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_launcher_scale", out nint scale))
                    _readLauncherScale = (delegate* unmanaged<float>)scale;
                if (NativeLibrary.TryGetExport(module, "akvr_combat_haptic", out nint haptic))
                    _haptic = (delegate* unmanaged<uint, float, float, float, void>)haptic;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_beam_enabled", out nint beam))
                    _beamEnabled = (delegate* unmanaged<int>)beam;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_preview_active", out nint preview))
                    _previewActive = (delegate* unmanaged<int>)preview;
                if (NativeLibrary.TryGetExport(module, "akvr_forearm_icons_ready", out nint ready) &&
                    NativeLibrary.TryGetExport(module, "akvr_publish_forearm_icons", out nint publish))
                {
                    _imagesReady = (delegate* unmanaged<int>)ready;
                    _publishImages = (delegate* unmanaged<float*, uint, void>)publish;
                    if (NativeLibrary.TryGetExport(module, "akvr_forearm_skin_bind", out nint bind) &&
                        NativeLibrary.TryGetExport(module, "akvr_publish_forearm_icons_local", out nint local))
                    {
                        _bindSkinUpload = (delegate* unmanaged<nint, int>)bind;
                        _publishLocalImages = (delegate* unmanaged<nint, float*, int*, uint, void>)local;
                    }
                }
                Debug.Log("AKVR animated forearm launcher loaded");
                break;
            }
        }
    }

    public override void OnEnterMenu() => Detach();
    public override void OnEnterGame() => Detach();
    public override void OnUnload() => Detach();

    public override void OnTick()
    {
        if (_disabled || _readFingers == null) return;
        var pc = Game.GetPlayerController(0);
        if (pc is not { IsValid: true, bCinematicMode: false } ||
            WristHologram.ResolveWearer(pc, out bool seated) is not { } pawn ||
            pawn.Mesh is not { IsValid: true } skeleton ||
            pc.IsPaused() || pc.IsLoadingScreenVisible() ||
            pc.BackScreenMovie is { IsValid: true, bMovieIsOpen: true } ||
            pc.PauseMenuMovie is { IsValid: true, bMovieIsOpen: true } ||
            pc.MissionWheelMovie is { IsValid: true, bMovieIsOpen: true } ||
            pc.RadialGadgetSelect is { IsValid: true, bWheelOpen: true } || WristHologram.SelectionActive ||
            pc.GauntletProjector is { IsValid: true } projector && WristHologram.NativeProjectionActive(projector))
        {
            Detach();
            return;
        }

        if (_insideBatmobile != seated)
        {
            Detach();
            _insideBatmobile = seated;
        }
        bool preview = _previewActive != null && _previewActive() != 0;
        FingerPose left = default, right = default;
        if (!preview && (_readFingers(0, &left) != 1 || _readFingers(1, &right) != 1))
        {
            _armed = 0;
            SetMarkersVisible(false);
            ClearImages();
            return;
        }

        try
        {
            bool imageMode = _imagesReady != null && _imagesReady() != 0;
            if (_imageMode != imageMode)
            {
                Detach();
                _imageMode = imageMode;
                if (imageMode) Debug.Log("AKVR forearm shortcut PNG textures ready");
            }
            if (_skeleton?.Ptr != skeleton.Ptr)
            {
                if (_imageMode)
                {
                    Detach();
                    for (int arm = 0; arm < 2; arm++)
                    {
                        _armBoneIndices[arm] = skeleton.MatchRefBone(_arms[arm]);
                        if (_armBoneIndices[arm] < 0 || skeleton.MatchRefBone(_indexMiddle[arm]) < 0 ||
                            skeleton.MatchRefBone(_indexDistal[arm]) < 0) return;
                    }
                    _skeleton = skeleton;
                }
                else Attach(pc, pawn, skeleton);
            }
            if (_skeleton is null) return;
            if (!_imageMode) SetMarkersVisible(true);
            var adjustment = ReadAdjustments().Launcher;
            var angles = ReadAngles().Launcher;
            float scale = _readLauncherScale == null ? 1f : _readLauncherScale();
            bool scaleChanged = scale != _launcherScale;
            bool moved = adjustment != _launcherTweak || angles != _launcherAngles || scaleChanged;
            _launcherTweak = adjustment;
            _launcherAngles = angles;
            _launcherScale = scale;
            float step = Math.Clamp(Game.GetDeltaTime(), 0, .05f) / AnimationSeconds;
            for (int arm = 0; arm < 2; arm++)
                Animate(skeleton, arm, step, moved, scaleChanged, preview);
            if (_imageMode) PublishImages(skeleton);
            if (preview)
            {
                _expandedArm = -1;
                _armed = 0;
                return;
            }

            float touchRadius = TouchRadius * scale;
            float releaseRadius = ReleaseRadius * scale;
            for (int arm = 0; arm < 2; arm++)
            {
                int touchingHand = 1 - arm;
                if (!TryGetTip(skeleton, touchingHand, out var tip))
                {
                    _armed &= ~ArmFlags(arm);
                    continue;
                }
                float indexCurl = touchingHand == 0 ? left.Index : right.Index;
                int count = _expandedArm == arm && _openness[arm] == 1f ? AvailableIndicators : 1;
                for (int i = 0; i < count; i++)
                {
                    var indicator = Indicators[i];
                    skeleton.TransformFromBoneSpace(_arms[arm], Center(arm, indicator), default, out var center, out _);
                    float distanceSquared = Vector3.DistanceSquared(center, tip);
                    uint flag = 1u << (arm * Indicators.Length + i);
                    if (!float.IsFinite(distanceSquared)) { _armed &= ~flag; continue; }
                    if (distanceSquared >= releaseRadius * releaseRadius) _armed |= flag;
                    if ((_armed & flag) == 0 || distanceSquared > touchRadius * touchRadius ||
                        !float.IsFinite(indexCurl) || indexCurl >= .55f) continue;
                    _armed &= ~flag;

                    if (_haptic != null) _haptic(1u << touchingHand, .12f, .018f, 0);
                    PlayTouchSound(pc);
                    Activate(pc, pawn, arm, indicator.Action);
                    return;
                }
            }
        }
        catch (Exception error)
        {
            _disabled = true;
            Detach();
            Debug.Log($"AKVR forearm map indicator disabled: {error.Message}");
        }
    }

    private static void PlayTouchSound(RPlayerController pc)
    {
        // Play the stock gadget-wheel highlight on the same Wwise HUD source as the wheel.
        var wheel = pc.RadialGadgetSelect;
        var sound = wheel is { IsValid: true } ? wheel.WheelHighlightGadgetEvent : null;
        if (sound is not { IsValid: true })
            sound = RGFxMovieRadialGadgetSelect.DefaultObject.WheelHighlightGadgetEvent;
        if (sound is { IsValid: true })
            AkWwise.StartGlobalAudioEvent(sound, AkWwise.EGlobalAudioSourceID.AK_HUD_SOURCE_ID);
    }

    private void Activate(RPlayerController pc, RPawnPlayerBm pawn, int arm, Action action)
    {
        Debug.Log($"AKVR forearm touch: {action} on {(arm == 0 ? "left" : "right")} arm");
        switch (action)
        {
            case Action.Launcher:
                _expandedArm = _expandedArm == arm ? -1 : arm;
                _armed &= 1u | (1u << Indicators.Length);
                WristHologram.CloseMission();
                break;
            case Action.Map when pc.AllowOpenMap():
                WristHologram.CloseMission();
                Detach();
                pc.OpenLevelUpOrMap();
                break;
            case Action.MostWanted:
                WristHologram.ToggleMission(pc, pawn, arm, ForearmMissionMode.MostWanted);
                break;
            case Action.ArChallenges:
                WristHologram.ToggleMission(pc, pawn, arm, ForearmMissionMode.ArChallenges);
                break;
            case Action.CallBatmobile:
                WristHologram.CloseMission();
                if (_callBatmobile != null && _callBatmobile() != 0)
                    Debug.Log("AKVR forearm Batmobile: stock call/board input queued");
                else if (pc.CanCallBatmobile()) pc.CallBatmobileToMe();
                break;
            case Action.BatmobileRemote:
                WristHologram.CloseMission();
                GadgetHolsters.RequestBatmobileRemote(pc, pawn);
                break;
        }
    }

    private bool TryGetTip(SkeletalMeshComponent skeleton, int hand, out Vector3 tip)
    {
        tip = skeleton.GetBoneLocation(_indexDistal[hand]);
        Vector3 distal = tip - skeleton.GetBoneLocation(_indexMiddle[hand]);
        float lengthSquared = distal.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared is < .25f or > 49f) return false;
        tip += distal * .65f;
        return float.IsFinite(tip.LengthSquared());
    }

    private void Attach(RPlayerController pc, RPawnPlayerBm pawn, SkeletalMeshComponent skeleton)
    {
        Detach();
        for (int arm = 0; arm < 2; arm++)
            if (skeleton.MatchRefBone(_arms[arm]) < 0 || skeleton.MatchRefBone(_indexMiddle[arm]) < 0 ||
                skeleton.MatchRefBone(_indexDistal[arm]) < 0) return;
        var screen = pc.GauntletProjectorArchetype?.ScreenHologramMovieMesh;
        if (screen is not { IsValid: true, StaticMesh: { IsValid: true } mesh } || screen.GetNumElements() != 1) return;
        var parent = screen.GetMaterial(0);
        if (parent is not { IsValid: true } ||
            !parent.GetTextureParameterValue(new FName("MovieTexture"), out _)) return;

        var fill = TextureRenderTarget2D.Create(4, 4, Texture.EPixelFormat.PF_A8R8G8B8,
            new GameObject.FLinearColor { R = .12f, G = .74f, B = .85f, A = 1 }, true);
        if (fill is not { IsValid: true }) throw new InvalidOperationException("indicator color texture unavailable");
        var material = new MaterialInstanceConstant(pawn);
        material.SetParent(parent);
        var movieTexture = new FName("MovieTexture");
        material.SetTextureParameterValue(movieTexture, fill);
        if (!material.GetTextureParameterValue(movieTexture, out var bound) || bound?.Ptr != fill.Ptr)
            throw new InvalidOperationException("indicator color texture binding failed");
        material.SetScalarParameterValue(new FName("Transition"), 1f);
        material.SetScalarParameterValue(new FName("TransitionOutAlpha"), 1f);
        material.SetScalarParameterValue(new FName("SecondaryScalar"), 0f);
        material.SetScalarParameterValue(new FName("OpaqueLevel"), 0f);

        _skeleton = skeleton;
        int markerIndex = 0;
        for (int arm = 0; arm < 2; arm++)
            for (int i = 0; i < AvailableIndicators; i++)
            {
                var indicator = Indicators[i];
                AttachGlyph(pawn, skeleton, mesh, material, arm, Mirror(arm, _launcherOffset),
                    Mirror(arm, indicator.Offset), indicator.Glyph, ref markerIndex);
            }
    }

    private void AttachGlyph(RPawnPlayerBm pawn, SkeletalMeshComponent skeleton, StaticMesh mesh,
        MaterialInstanceConstant material, int arm, Vector3 center, Vector3 travel, Stroke[] glyph, ref int markerIndex)
    {
        var facing = LauncherFacing(arm);
        foreach (var stroke in glyph)
        {
            var direction = stroke.End - stroke.Start;
            var midpoint = (stroke.Start + stroke.End) * .5f;
            var rotation = facing * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(direction.Y, direction.X));
            var scale = new Vector3((direction.Length() + LineWidth) / ScreenMeshSize.X,
                LineWidth / ScreenMeshSize.Y, .05f);
            var position = center + Vector3.Transform(new Vector3(midpoint, 0), facing) -
                Vector3.Transform(ScreenMeshCenter * scale, rotation);
            var marker = new StaticMeshComponent(pawn);
            int part = markerIndex++;
            _markers[part] = marker;
            _moving.Add(marker.Ptr, new MovingMarker(arm, part, position, travel, rotation, scale));
            marker.SetHidden(true);
            if (!marker.SetStaticMesh(mesh, true)) throw new InvalidOperationException("indicator mesh unavailable");
            marker.CastShadow = false;
            marker.SetActorCollision(false, false);
            marker.SetMaterial(0, material);
            marker.SetAbsolute(false, false, true);
            var tuning = LauncherTuningRotation(arm, _launcherAngles);
            var tunedPosition = center + Mirror(arm, _launcherTweak) + Vector3.Transform((position - center) * _launcherScale, tuning);
            var tunedScale = scale * _launcherScale;
            skeleton.AttachComponent(marker, _arms[arm], tunedPosition, GadgetPoseOverride.ToRotator(tuning * rotation), tunedScale);
            marker.SetScale3D(tunedScale);
            if (!skeleton.IsComponentAttached(marker))
                throw new InvalidOperationException("indicator did not attach to the forearm");
        }
    }

    private static uint ArmFlags(int arm) => ((1u << Indicators.Length) - 1) << (arm * Indicators.Length);
    // Forearm roll is mirrored, but the anatomical outward axis is -Y on both bones.
    private static Vector3 Mirror(int arm, Vector3 offset) =>
        new(offset.X, -offset.Y, arm == 0 ? -offset.Z : offset.Z);

    private static Quaternion LauncherFacing(int arm)
    {
        var left = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        if (arm == 0) return left;
        var right = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        return right * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI);
    }

    private static Quaternion LauncherTuningRotation(int arm, Vector2 angles) =>
        ForearmTuningRotation(arm, arm == 0 ? angles : new Vector2(angles.X, -angles.Y));
    private Vector3 Center(int arm, Indicator indicator) => Mirror(arm, _launcherOffset + _launcherTweak) +
        Vector3.Transform(Mirror(arm, indicator.Offset) * _launcherScale, LauncherTuningRotation(arm, _launcherAngles));
    private static float Ease(float t) => t * t * (3f - 2f * t);

    private void Animate(SkeletalMeshComponent skeleton, int arm, float step, bool moved, bool scaleChanged, bool preview)
    {
        float before = _openness[arm];
        float next = preview ? 1f : Math.Clamp(before + (_expandedArm == arm ? step : -step), 0, 1);
        if (next == before && !moved) return;
        _openness[arm] = next;
        if (_imageMode) return;
        var attachments = skeleton.Attachments;
        var center = Mirror(arm, _launcherOffset);
        var adjustment = Mirror(arm, _launcherTweak);
        var tuning = LauncherTuningRotation(arm, _launcherAngles);
        for (int i = 0; i < attachments.Count; i++)
        {
            var attachment = attachments[i];
            var component = attachment.Component;
            if (component is null || !_moving.TryGetValue(component.Ptr, out var part) || part.Arm != arm)
                continue;

            attachment.RelativeLocation = center + adjustment +
                Vector3.Transform((part.Origin - center + part.Travel * Ease(next)) * _launcherScale, tuning);
            if (moved) attachment.RelativeRotation = GadgetPoseOverride.ToRotator(tuning * part.Facing);
            if (scaleChanged) attachment.RelativeScale = part.Scale * _launcherScale;
            attachments[i] = attachment;
            if (scaleChanged && component is StaticMeshComponent marker) marker.SetScale3D(attachment.RelativeScale);
        }

        bool visible = next >= .36f;
        if (_childrenVisible[arm] == visible) return;
        _childrenVisible[arm] = visible;
        foreach (var part in _moving.Values)
            if (part.Arm == arm && part.Travel != Vector3.Zero && _markers[part.Part] is { IsValid: true } marker)
                marker.SetHidden(!visible || !_markersVisible);
    }

    private void PublishImages(SkeletalMeshComponent skeleton)
    {
        const int stride = 13;
        float radius = TouchRadius * _launcherScale;
        long now = Environment.TickCount64;
        if (!_skinUploadBound && _bindSkinUpload != null && now >= _retrySkinUpload)
        {
            _retrySkinUpload = now + 1000;
            _skinUploadBound = _bindSkinUpload(skeleton.Ptr) != 0;
            if (_skinUploadBound) Debug.Log("AKVR forearm PNGs bound to the render skin upload");
        }

        float* world = stackalloc float[12 * stride];
        float* local = stackalloc float[12 * stride];
        int* indices = stackalloc int[12];
        int count = 0;
        for (int arm = 0; arm < 2; arm++)
        {
            var face = LauncherFacing(arm);
            var tuning = LauncherTuningRotation(arm, _launcherAngles);
            skeleton.TransformFromBoneSpace(_arms[arm], Vector3.Zero, default, out var boneOrigin, out var boneRotator);
            var boneFacing = GadgetPoseOverride.FromRotator(boneRotator);
            var facing = tuning * face;
            var across = Vector3.Transform(Vector3.UnitX * radius, facing);
            var up = Vector3.Transform(Vector3.UnitY * radius, facing);
            var anchor = Mirror(arm, _launcherOffset + _launcherTweak);
            float openness = _openness[arm];
            int visible = openness >= .36f ? AvailableIndicators : 1;
            float travel = Ease(openness);
            for (int i = 0; i < visible; i++)
            {
                var icon = Indicators[i];
                var center = anchor + Vector3.Transform(Mirror(arm, icon.Offset) * (travel * _launcherScale), tuning);
                if (!float.IsFinite((boneOrigin + Vector3.Transform(center, boneFacing)).LengthSquared())) continue;
                float* localQuad = local + count * stride;
                float* worldQuad = world + count * stride;
                for (int corner = 0; corner < 4; corner++)
                {
                    var point = center + ((corner & 1) == 0 ? -across : across) + (corner < 2 ? up : -up);
                    WriteCorner(localQuad + corner*3, point);
                    WriteCorner(worldQuad + corner*3, boneOrigin + Vector3.Transform(point, boneFacing));
                }
                localQuad[12] = worldQuad[12] = (int)icon.Action;
                indices[count++] = _armBoneIndices[arm];
            }
        }
        if (_skinUploadBound) _publishLocalImages(skeleton.Ptr, local, indices, (uint)count);
        _publishImages(world, (uint)count);
        _imagesPublished = count > 0;
    }

    private static void WriteCorner(float* target, Vector3 point)
    {
        target[0] = point.X;
        target[1] = point.Y;
        target[2] = point.Z;
    }

    private void ClearImages()
    {
        if (!_imagesPublished) return;
        if (_skinUploadBound) _publishLocalImages(0, null, null, 0);
        _publishImages(null, 0);
        _imagesPublished = false;
    }

    private void SetMarkersVisible(bool visible)
    {
        if (visible == _markersVisible) return;
        _markersVisible = visible;
        foreach (var marker in _markers)
            if (marker is { IsValid: true })
                marker.SetHidden(!visible || _moving.TryGetValue(marker.Ptr, out var part) && part.Travel != Vector3.Zero && !_childrenVisible[part.Arm]);
    }

    internal static Vector3 ReadOffset(string name, Vector3 fallback)
    {
        var directory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var path = Path.Combine(directory, "akn", "forearm_offsets.json");
        if (!File.Exists(path)) return fallback;
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(path));
            if (!config.RootElement.TryGetProperty(name, out var value) ||
                value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3) return fallback;
            var offset = new Vector3(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle());
            return float.IsFinite(offset.LengthSquared()) && offset.LengthSquared() <= 3600 ? offset : fallback;
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR forearm offset {name}: {error.Message}");
            return fallback;
        }
    }

    private void Detach()
    {
        ClearImages();
        _armed = 0;
        SetMarkersVisible(false);
        for (int i = 0; i < _markers.Length; i++)
        {
            if (_markers[i] is { IsValid: true } marker &&
                _skeleton is { IsValid: true } skeleton && skeleton.IsComponentAttached(marker))
                skeleton.DetachComponent(marker);
            _markers[i] = null;
        }
        _moving.Clear();
        Array.Clear(_openness);
        Array.Clear(_childrenVisible);
        _expandedArm = -1;
        _skinUploadBound = false;
        _retrySkinUpload = 0;
        _skeleton = null;
    }
}
