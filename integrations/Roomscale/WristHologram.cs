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

namespace AKVRRoomscale;

[Script]
public sealed unsafe class WristHologram : Script
{
    private static readonly Vector3 ScreenCenter = new(0f, 10.23f, 1.976f);
    private static readonly Vector3 RayTip = new(0.12f, 18.11f, -6.45f);
    private static readonly Vector3 RayMouth = new(0.07f, 10.23f, 1.976f);
    // Retained for rollback while the overhead map experiment is paused.
    private static readonly bool MapExperimentAvailable = false;

    private static readonly string Marker = Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        "akn", "wrist_hologram.enable");

    private readonly HashSet<string> _reported = new();
    private long _nextMarkerPoll;
    private long _nextProbe;
    private long _nextMapView;
    private bool _enabled;
    private bool _failed;
    private bool _mapEnabled;
    private SceneCapture2DActor? _mapCamera;
    private SceneCapture2DComponent? _mapCapture;
    private SkeletalMeshComponent? _attachedTo;
    private StaticMeshComponent? _card;
    private StaticMeshComponent? _beam;
    private WristHologramPause? _pause;
    private delegate* unmanaged[Cdecl]<Settings*, void> _readSettings;
    private delegate* unmanaged[Cdecl]<int> _beamEnabled;
    private FName _forearmBone, _wristBone;
    private FName _mountBone;
    private Vector3 _mountOffset;
    private Rotator _stockRotation;
    private float _screenScale;

    [StructLayout(LayoutKind.Sequential)]
    private struct Settings
    {
        public float Along, Lift, Side;
        public int Map;
    }

    public override void Main()
    {
        foreach (string name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandle(name);
            if (module == 0 || !NativeLibrary.TryGetExport(module, "akvr_forearm_settings", out var settings) ||
                !NativeLibrary.TryGetExport(module, "akvr_forearm_beam_enabled", out var beam)) continue;
            _readSettings = (delegate* unmanaged[Cdecl]<Settings*, void>)settings;
            _beamEnabled = (delegate* unmanaged[Cdecl]<int>)beam;
            break;
        }
        _forearmBone = new FName("Bip01_R_Forearm");
        _wristBone = new FName("Bip01_R_Hand");
        Log("forearm hologram loaded");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandle(string name);

    public override void OnLoad() => Main();
    public override void OnEnterMenu() => Reset("main menu");
    public override void OnEnterGame()
    {
        Reset("world changed");
        _failed = false;
        _nextProbe = 0;
        _reported.Clear();
    }
    public override void OnUnload() => Reset("script unload");

    public override void OnTick()
    {
        try
        {
            PollMarker();
            var settings = ReadSettings();
            if (!MapExperimentAvailable) settings.Map = 0;
            bool map = settings.Map != 0;
            if (map != _mapEnabled)
            {
                Close("display source changed");
                _mapEnabled = map;
                _failed = false;
                _nextProbe = 0;
                Log(map ? "overhead map requested" : "overhead map disabled");
            }
            if (_failed || (!_enabled && !map))
            {
                StopObserving();
                return;
            }

            var controller = Game.GetPlayerController(0);
            if (controller is not { IsValid: true })
            {
                Reset("no player controller");
                return;
            }
            Observe(controller);
            if (controller.bCinematicMode ||
                controller.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0, DrivenVehicle: null, bDeleteMe: false } pawn ||
                pawn.Mesh is not { IsValid: true } skeleton || IsMenuOpen(controller) ||
                controller.IsLoadingScreenVisible())
            {
                Close("left on-foot gameplay");
                return;
            }

            var live = controller.GauntletProjector;
            if (live is { IsValid: true } && NativeProjectionActive(live))
            {
                Close("stock projector active");
                return;
            }

            if (_card is { IsValid: true, bAttached: true } card && _attachedTo?.Ptr == skeleton.Ptr)
            {
                if (map) UpdateMapView(pawn.Location);
                FaceHeadset(controller, skeleton, card, settings);
                return;
            }
            Close("attachment changed");

            long now = Environment.TickCount64;
            if (now < _nextProbe) return;
            _nextProbe = now + 2000;
            var archetype = controller.GauntletProjectorArchetype;
            if (TryResolve(live, out var source) || TryResolve(archetype, out source) ||
                TryResolve(RGauntletProjector.DefaultObject, out source))
            {
                Attach(controller, pawn, skeleton, source, settings);
            }
            else
            {
                ReportOnce("waiting for a native screen with a verifiable render-target binding");
            }
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private Settings ReadSettings()
    {
        var settings = new Settings { Along = 0.25f, Lift = 12f };
        if (_readSettings != null) _readSettings(&settings);
        return settings;
    }

    private void Observe(RPlayerController controller)
    {
        if (_pause?.HasOwner() == true && _pause.Owner.Ptr == controller.Ptr) return;
        StopObserving();
        _pause = new WristHologramPause(WhilePaused);
        controller.AttachScriptComponent(_pause);
    }

    private void StopObserving()
    {
        if (_pause?.HasOwner() == true) _pause.Detach();
        _pause = null;
    }

    private void Reset(string reason)
    {
        try { Close(reason); }
        finally { StopObserving(); }
    }

    private void PollMarker()
    {
        long now = Environment.TickCount64;
        if (now < _nextMarkerPoll) return;
        _nextMarkerPoll = now + 500;
        bool enabled = File.Exists(Marker);
        if (enabled == _enabled) return;

        _enabled = enabled;
        _failed = false;
        _nextProbe = 0;
        _reported.Clear();
        Log(enabled ? "enabled" : "disabled");
        if (!enabled && !_mapEnabled) Close("marker removed");
    }

    private static bool IsMenuOpen(RPlayerController controller) =>
        controller.IsPaused() ||
        controller.BackScreenMovie is { IsValid: true, bMovieIsOpen: true } ||
        controller.PauseMenuMovie is { IsValid: true, bMovieIsOpen: true };

    private static bool NativeProjectionActive(RGauntletProjector projector) =>
        projector.ScreenOn || projector.ScreenOverLayOn ||
        (projector.transProportion > 0 &&
         projector.transState is RGauntletProjector.transitionState.eTransIn or RGauntletProjector.transitionState.eTransOut);

    private readonly record struct ScreenSource(RGauntletProjector Projector, StaticMeshComponent Screen,
        MaterialInterface Material);

    private bool TryResolve(RGauntletProjector? projector, out ScreenSource source)
    {
        source = default;
        if (projector is not { IsValid: true }) return false;
        var screen = projector.ScreenHologramMovieMesh;
        if (screen is not { IsValid: true, StaticMesh: { IsValid: true } mesh } || screen.GetNumElements() != 1)
        {
            ReportOnce($"no single-material movie screen on {projector.GetPathName()}");
            return false;
        }

        // BmGame.upk's Display_hologram material binds MovieTexture to ProjectionPrimary_RT.
        var material = projector.HologramMovieMaterial as MaterialInterface;
        if (material is not { IsValid: true }) material = screen.GetMaterial(0);
        if (material is not { IsValid: true } ||
            !material.GetTextureParameterValue(new FName("MovieTexture"), out var texture) ||
            texture is not TextureRenderTarget2D { IsValid: true } target ||
            target.Ptr != projector.PrimaryRenderTarget?.Ptr)
        {
            ReportOnce($"screen {mesh.GetPathName()}: {material?.GetPathName() ?? "missing material"} has no verified MovieTexture binding");
            return false;
        }

        source = new ScreenSource(projector, screen, material);
        return true;
    }

    private void Attach(RPlayerController controller, RPawnPlayerBm pawn, SkeletalMeshComponent skeleton, ScreenSource source, Settings settings)
    {
        // The stock StartVideoProjection passes this bone to _InitializeHologram.
        var stockBone = new FName("Bip01_Point_Gauntlet_Screen");
        var wrist = new FName("Bip01_R_Hand");
        bool stockMount = skeleton.MatchRefBone(stockBone) >= 0;
        if (!stockMount && skeleton.MatchRefBone(wrist) < 0)
        {
            ReportOnce("right wrist attachment missing");
            return;
        }

        var clear = new GameObject.FLinearColor { R = 0.05f, G = 0.9f, B = 1f, A = 1f };
        bool map = settings.Map != 0;
        var texture = map ? CreateMap(pawn.Location) :
            TextureRenderTarget2D.Create(128, 128, Texture.EPixelFormat.PF_A8R8G8B8, clear, true);
        if (texture is not { IsValid: true }) throw new InvalidOperationException("forearm texture creation failed");

        var card = new StaticMeshComponent(pawn);
        _card = card;
        if (!card.SetStaticMesh(source.Screen.StaticMesh, true))
            throw new InvalidOperationException("native screen mesh assignment failed");

        var material = new MaterialInstanceConstant(card);
        material.SetParent(source.Material);
        var movieTexture = new FName("MovieTexture");
        material.SetTextureParameterValue(movieTexture, texture);
        if (!material.GetTextureParameterValue(movieTexture, out var bound) || bound?.Ptr != texture.Ptr)
            throw new InvalidOperationException("test-card texture binding failed");
        material.SetScalarParameterValue(new FName("Transition"), 1f);
        material.SetScalarParameterValue(new FName("TransitionOutAlpha"), 1f);
        material.SetScalarParameterValue(new FName("SecondaryScalar"), 0f);
        material.SetScalarParameterValue(new FName("OpaqueLevel"), 0f);
        card.SetMaterial(0, material);
        // The local player can see the map surface. The overhead capture must not
        // see a screen sampling its own render target.
        if (map) card.SetOnlyOwnerSee(true);
        _mountBone = stockMount ? stockBone : wrist;
        _mountOffset = stockMount ? source.Projector.ScreenToMeshOffset_Bone : new Vector3(0, 0, 12);
        float stockScale = source.Screen.Scale;
        _screenScale = float.IsFinite(stockScale) && stockScale > 0f ? stockScale : 1f;
        _stockRotation = source.Screen.Rotation;
        _attachedTo = skeleton;
        Mount(skeleton, card);
        if (!skeleton.IsComponentAttached(card))
            throw new InvalidOperationException("test card did not attach to the skeletal mesh");
        TryMountBeam(pawn, skeleton, source.Projector);
        FaceHeadset(controller, skeleton, card, settings);
        Log($"{(map ? "live city map" : "cyan card")} attached to {_mountBone} using {source.Projector.GetPathName()}, " +
            $"{source.Screen.StaticMesh.GetPathName()}, {source.Material.GetPathName()}.MovieTexture");
    }

    // Keep nearby city meshes large enough to survive distance and screen-size culling.
    private const float MapHeight = 3200f;
    private const float MapFov = 84f;
    private static readonly Rotator MapRotation = new(-89.9f, 0f, 0f);

    private TextureRenderTarget2D CreateMap(Vector3 player)
    {
        var position = player + new Vector3(0f, 0f, MapHeight);
        _mapCamera = new SceneCapture2DActor(position, MapRotation);
        if (_mapCamera is not { IsValid: true, SceneCapture: SceneCapture2DComponent { IsValid: true } capture })
            throw new InvalidOperationException("city capture camera unavailable");
        _mapCapture = capture;
        var target = TextureRenderTarget2D.Create(512, 288, Texture.EPixelFormat.PF_A8R8G8B8,
            new GameObject.FLinearColor { B = 0.35f, A = 1f }, true);
        if (target is not { IsValid: true }) throw new InvalidOperationException("city capture target unavailable");

        capture.SetEnabled(false);
        capture.bEnablePostProcess = false;
        capture.bUseMainScenePostProcessSettings = false;
        capture.bEnableFog = false;
        capture.bSkipUpdateIfOwnerOccluded = false;
        capture.bSkipUpdateIfTextureUsersOccluded = false;
        capture.bSkipRenderingDepthPrepass = false;
        capture.ViewMode = SceneCaptureComponent.ESceneCaptureViewMode.SceneCapView_Unlit;
        capture.MaxUpdateDist = 0f;
        capture.MaxViewDistanceOverride = 0f;
        // Use the same clip-plane convention as the independent Batmobile capture.
        capture.SetCaptureParameters(target, MapFov, 10f, 0f);
        if (capture.TextureTarget?.Ptr != target.Ptr)
            throw new InvalidOperationException("city capture did not retain its render target");
        capture.SetFrameRate(5f);
        _nextMapView = 0;
        UpdateMapView(player);
        capture.SetEnabled(true);
        Log($"nearby overhead Gotham capture configured (512x288, 5 Hz, height {MapHeight}, FOV {MapFov})");
        return target;
    }

    private void UpdateMapView(Vector3 player)
    {
        long now = Environment.TickCount64;
        if (now < _nextMapView || !float.IsFinite(player.LengthSquared())) return;
        if (_mapCapture is not { IsValid: true } capture) throw new InvalidOperationException("city capture was lost");
        _nextMapView = now + 150;
        capture.SetView(player + new Vector3(0f, 0f, MapHeight), MapRotation);
    }

    private void CloseMap()
    {
        var capture = _mapCapture;
        var camera = _mapCamera;
        _mapCapture = null;
        _mapCamera = null;
        try
        {
            if (capture is { IsValid: true }) capture.SetEnabled(false);
        }
        finally
        {
            if (camera is { IsValid: true }) camera.Destroy();
        }
    }

    private void Mount(SkeletalMeshComponent skeleton, StaticMeshComponent component)
    {
        component.SetHidden(true);
        component.CastShadow = false;
        component.bUseAsOccluder = false;
        component.SetActorCollision(false, false);
        component.SetBlockRigidBody(false);
        component.SetScale(_screenScale);
        skeleton.AttachComponent(component, _mountBone, _mountOffset, _stockRotation, Vector3.One);
    }

    private void TryMountBeam(RPawnPlayerBm pawn, SkeletalMeshComponent skeleton, RGauntletProjector projector)
    {
        if (projector.ScreenHologramMesh is not { IsValid: true, StaticMesh: { IsValid: true } mesh } stock ||
            stock.GetNumElements() != 1 || stock.GetMaterial(0) is not { IsValid: true } parent ||
            parent.GetMaterial() is not { IsValid: true, bDisableDepthTest: false } rays ||
            rays.Name.ToString() != "Display_rays")
        {
            ReportOnce("depth-tested native projection rays unavailable");
            return;
        }

        try
        {
            var beam = new StaticMeshComponent(pawn);
            _beam = beam;
            if (!beam.SetStaticMesh(mesh, true)) throw new InvalidOperationException("ray mesh assignment failed");
            var material = new MaterialInstanceConstant(beam);
            material.SetParent(parent);
            material.SetScalarParameterValue(new FName("Transition"), 1f);
            material.SetScalarParameterValue(new FName("TransitionOutAlpha"), 1f);
            material.SetScalarParameterValue(new FName("OverrideTransition"), 1f);
            beam.SetMaterial(0, material);
            Mount(skeleton, beam);
            beam.SetAbsolute(true, true, true);
            if (!skeleton.IsComponentAttached(beam)) throw new InvalidOperationException("ray mesh attach failed");
            ReportOnce($"native ray component mounted using {mesh.GetPathName()} and {rays.GetPathName()}");
        }
        catch (Exception error)
        {
            ReportOnce("native ray component failed: " + error.Message);
            Unmount(skeleton, _beam);
            _beam = null;
        }
    }

    private void FaceHeadset(RPlayerController controller, SkeletalMeshComponent skeleton, StaticMeshComponent card, Settings settings)
    {
        Vector3 eye;
        float yaw;
        if (!HeadsetGaze.TryReadView(out eye, out yaw))
        {
            if (controller.PlayerCamera is not { IsValid: true } camera)
            {
                HideProjection(card);
                return;
            }
            var cameraPose = camera.CameraCache.POV;
            eye = cameraPose.Location;
            yaw = cameraPose.Rotation.Yaw;
        }

        Vector3 elbow = skeleton.GetBoneLocation(_forearmBone);
        Vector3 wrist = skeleton.GetBoneLocation(_wristBone);
        var dorsal = skeleton.GetBoneAxis(_forearmBone, GameObject.EAxis.AXIS_Z);
        if (!TryPanelPose(elbow, wrist, dorsal, settings.Along, settings.Lift, settings.Side, eye, yaw, _screenScale,
            out var screenCenter, out var facing, out var screenOrigin))
        {
            HideProjection(card);
            return;
        }
        Place(card, screenOrigin, facing);
        if (card.HiddenGame) card.SetHidden(false);
        if (_beam is { IsValid: true } beam)
        {
            var emitter = skeleton.GetBoneLocation(_mountBone);
            if (_beamEnabled != null && _beamEnabled() != 0 &&
                TryRayPose(emitter, screenCenter, facing, _screenScale, out var position, out var rotation, out var scale))
            {
                beam.SetScale3D(scale);
                Place(beam, position, rotation);
                if (beam.HiddenGame) beam.SetHidden(false);
            }
            else if (!beam.HiddenGame) beam.SetHidden(true);
        }
    }

    private static bool TryPanelPose(Vector3 elbow, Vector3 wrist, Vector3 dorsal,
        float along, float lift, float side, Vector3 eye, float yaw, float scale,
        out Vector3 center, out Quaternion facing, out Vector3 origin)
    {
        facing = default;
        origin = default;
        if (!TryPanelCenter(elbow, wrist, dorsal, along, lift, side, out center) ||
            !TryFacing(eye - center, yaw, out facing)) return false;
        origin = center - Vector3.Transform(ScreenCenter * scale, facing);
        return true;
    }

    private static bool TryPanelCenter(Vector3 elbow, Vector3 wrist, Vector3 dorsal,
        float along, float lift, float side, out Vector3 center)
    {
        center = default;
        var arm = wrist - elbow;
        float length = arm.LengthSquared();
        if (!float.IsFinite(length) || length < 4f || length > 3600f) return false;
        var forward = arm / MathF.Sqrt(length);
        var up = dorsal - forward * Vector3.Dot(dorsal, forward);
        float upLength = up.LengthSquared();
        if (!float.IsFinite(upLength) || upLength < .01f) return false;
        up /= MathF.Sqrt(upLength);
        center = Vector3.Lerp(elbow, wrist, along) + up * lift + Vector3.Cross(up, forward) * side;
        return float.IsFinite(center.LengthSquared());
    }

    private static bool TryRayPose(Vector3 emitter, Vector3 center, Quaternion facing, float screenScale,
        out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        position = default;
        rotation = default;
        scale = new Vector3(0.75f, 0.7f, 1f);
        var span = center - emitter;
        var localSpan = (RayMouth - RayTip) * scale * screenScale;
        float lengthSquared = span.LengthSquared();
        float lateralSquared = localSpan.X * localSpan.X + localSpan.Y * localSpan.Y;
        if (!float.IsFinite(lengthSquared) || lengthSquared <= lateralSquared + 1f) return false;
        scale.Z = MathF.Sqrt(lengthSquared - lateralSquared) / localSpan.Z;
        localSpan.Z *= scale.Z;
        rotation = Frame(Vector3.Normalize(span), Vector3.Transform(Vector3.UnitX, facing)) *
            Quaternion.Conjugate(Frame(Vector3.Normalize(localSpan), Vector3.UnitX));
        position = emitter - Vector3.Transform(RayTip * scale * screenScale, rotation);
        return true;
    }

    private void HideProjection(StaticMeshComponent card)
    {
        if (!card.HiddenGame) card.SetHidden(true);
        if (_beam is { IsValid: true, HiddenGame: false } beam) beam.SetHidden(true);
    }

    private static bool TryFacing(Vector3 towardEye, float yaw, out Quaternion facing)
    {
        facing = default;
        float distanceSquared = towardEye.LengthSquared();
        if (!float.IsFinite(distanceSquared) || distanceSquared < 1f || !float.IsFinite(yaw)) return false;
        var normal = towardEye / MathF.Sqrt(distanceSquared);
        // The stock screen is flat in local XY, with the rays on its -Z side.
        // Derive its horizontal axis from head yaw so looking straight down stays stable.
        float radians = yaw * (MathF.PI / 180f);
        var horizontal = new Vector3(MathF.Sin(radians), -MathF.Cos(radians), 0f);
        facing = Frame(normal, horizontal);
        return true;
    }

    private static Quaternion Frame(Vector3 normal, Vector3 horizontal)
    {
        horizontal -= normal * Vector3.Dot(horizontal, normal);
        if (horizontal.LengthSquared() < 0.01f)
            horizontal = Vector3.Cross(MathF.Abs(normal.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitY, normal);
        horizontal = Vector3.Normalize(horizontal);
        var up = Vector3.Cross(normal, horizontal);
        return Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            horizontal.X, horizontal.Y, horizontal.Z, 0f,
            up.X, up.Y, up.Z, 0f,
            normal.X, normal.Y, normal.Z, 0f,
            0f, 0f, 0f, 1f));
    }

    private static void Place(StaticMeshComponent component, Vector3 position, Quaternion rotation)
    {
        if (!component.AbsoluteTranslation) component.SetAbsolute(true, true, false);
        component.SetTranslation(position);
        component.SetRotation(GadgetPoseOverride.ToRotator(rotation));
    }

    private void Close(string reason)
    {
        var card = _card;
        var beam = _beam;
        var skeleton = _attachedTo;
        _card = null;
        _beam = null;
        _attachedTo = null;
        try
        {
            try { Unmount(skeleton, beam); }
            finally { Unmount(skeleton, card); }
        }
        finally { CloseMap(); }
        if (card != null) Log("card closed: " + reason);
    }

    private static void Unmount(SkeletalMeshComponent? skeleton, StaticMeshComponent? component)
    {
        if (component is not { IsValid: true }) return;
        try { component.SetHidden(true); }
        finally
        {
            if (skeleton is { IsValid: true } && skeleton.IsComponentAttached(component))
                skeleton.DetachComponent(component);
        }
    }

    private void WhilePaused()
    {
        try { Close("pause"); }
        catch (Exception error) { Fail(error); }
    }

    private void Fail(Exception error)
    {
        _failed = true;
        Log($"test disabled until marker is toggled: {error}");
        try { Close("error"); }
        catch (Exception cleanup) { Log($"cleanup error: {cleanup}"); }
    }

    private void ReportOnce(string message)
    {
        if (_reported.Add(message)) Log(message);
    }

    private static void Log(string message) => BmSDK.Framework.Debug.Log("AKVR wrist hologram: " + message);
}

[ScriptComponent]
public sealed class WristHologramPause(Action update) : ScriptComponent<RPlayerController>
{
    [ComponentRedirect(nameof(RPlayerController.PausedTick))]
    private void PausedTick(float deltaTime)
    {
        Owner.PausedTick(deltaTime);
        update();
    }
}
