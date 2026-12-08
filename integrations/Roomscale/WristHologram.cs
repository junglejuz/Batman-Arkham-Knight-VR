using System;
using System.IO;
using System.Numerics;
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
    private static readonly string Marker = Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        "akn", "wrist_hologram.enable");

    private long _nextMarkerPoll;
    private bool _enabled;
    private bool _failed;
    private static WristHologram? _instance;
    private ForearmWheelPanel? _panel;
    private int _selectingHand = -1;
    private (ForearmMissionMode Mode, int Hand)? _mission;
    private WristHologramPause? _pause;
    internal static bool SelectionActive => _instance is { _selectingHand: >= 0 };

    public override void Main()
    {
        _instance = this;
        Log("native forearm wheel projector loaded");
    }

    public override void OnLoad() => Main();
    public override void OnEnterMenu() => Reset();
    public override void OnEnterGame()
    {
        Reset();
        _failed = false;
    }
    public override void OnUnload()
    {
        Reset();
        if (_instance == this) _instance = null;
    }

    internal static bool OpenSelection(RPlayerController pc, RPawnPlayer pawn, int hand)
    {
        if (_instance is not { } self || self._selectingHand >= 0 || IsMenuOpen(pc) ||
            pc.GauntletProjector is { IsValid: true } live && NativeProjectionActive(live)) return false;
        self.Close();
        try
        {
            self.Observe(pc);
            self._panel = ForearmWheelPanel.Open(pc, pawn, hand);
            self._selectingHand = hand;
            return true;
        }
        catch (Exception e) { self.Fail(e); return false; }
    }

    internal static bool UpdateSelection(RPawnPlayer pawn, int side, float x, float y)
    {
        var self = _instance;
        if (self?._selectingHand != side || self._panel is not { } panel || !panel.CanSelect(pawn)) return false;
        panel.Highlight(x, y);
        return true;
    }

    internal static RInventoryGadget? EndSelection(int side, bool commit)
    {
        if (_instance is not { } self || self._selectingHand != side) return null;
        var chosen = commit ? self._panel?.Chosen : null;
        self.Close();
        return chosen;
    }

    internal static void ToggleMission(RPlayerController pc, RPawnPlayer pawn, int hand, ForearmMissionMode mode)
    {
        if (_instance is not { } self || SelectionActive || IsMenuOpen(pc) ||
            pc.GauntletProjector is { IsValid: true } live && NativeProjectionActive(live))
        {
            if (pc.Pawn is RVehicleBatmobileBase)
                Log($"cockpit {mode} request blocked by an active menu or projector");
            return;
        }

        bool closing = self._mission == (mode, hand);
        self.Close();
        if (closing) return;
        try
        {
            self.Observe(pc);
            self._panel = ForearmWheelPanel.Open(pc, pawn, hand, mode);
            self._mission = (mode, hand);
        }
        catch (Exception error) { self.Fail(error); }
    }

    internal static RPawnPlayer? ResolveWearer(RPlayerController controller, out bool seated)
    {
        seated = false;
        if (controller.Pawn is RVehicleBatmobileBase { IsValid: true, bRemoteDrive: false,
            Driver: RPawnPlayer { IsValid: true, Health: > 0, bDeleteMe: false } driver } &&
            BatmobileHandles.Active is { CockpitViewActive: true })
        {
            seated = true;
            return driver;
        }
        return controller.Pawn as RPawnPlayer is
            { IsValid: true, Health: > 0, DrivenVehicle: null, bDeleteMe: false } pawn ? pawn : null;
    }

    internal static void CloseMission()
    {
        if (_instance is { _mission: not null } self) self.Close();
    }

    public override void OnTick()
    {
        try
        {
            PollMarker();
            if (_selectingHand < 0 && _mission is null && (_failed || !_enabled))
            {
                StopObserving();
                return;
            }

            var controller = Game.GetPlayerController(0);
            if (controller is not { IsValid: true })
            {
                Reset();
                return;
            }
            Observe(controller);
            if (controller.bCinematicMode ||
                ResolveWearer(controller, out _) is not { } pawn ||
                pawn.Mesh is not { IsValid: true } || IsMenuOpen(controller) ||
                controller.IsLoadingScreenVisible())
            {
                Close();
                return;
            }

            var live = controller.GauntletProjector;
            if (live is { IsValid: true } && NativeProjectionActive(live))
            {
                Close();
                return;
            }

            _panel ??= ForearmWheelPanel.Open(controller, pawn, 1);
            if (!_panel.CanSelect(pawn)) { Close(); return; }
            _panel.Tick(pawn.WorldInfo.TimeSeconds);
            if (_mission is { } mission)
            {
                var choice = _panel.ReadMissionInput(mission.Hand);
                if (choice.Wheel is { } wheel)
                {
                    Close();
                    _panel = ForearmWheelPanel.Open(controller, pawn, mission.Hand, mission.Mode, wheel);
                    _mission = mission;
                }
                else if (choice.Mission is { } selected)
                {
                    _panel.SelectMission(selected, choice.Extra);
                    Close();
                }
            }
        }
        catch (Exception error)
        {
            Fail(error);
        }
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

    private void Reset()
    {
        try { Close(); }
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
        Log(enabled ? "enabled" : "disabled");
        if (!enabled && _selectingHand < 0 && _mission is null) Close();
    }

    private static bool IsMenuOpen(RPlayerController controller) =>
        controller.IsPaused() ||
        controller.BackScreenMovie is { IsValid: true, bMovieIsOpen: true } ||
        controller.PauseMenuMovie is { IsValid: true, bMovieIsOpen: true } ||
        controller.MissionWheelMovie is { IsValid: true, bMovieIsOpen: true };

    internal static bool NativeProjectionActive(RGauntletProjector projector) =>
        projector.ScreenOn || projector.ScreenOverLayOn ||
        (projector.transProportion > 0 &&
         projector.transState is RGauntletProjector.transitionState.eTransIn or RGauntletProjector.transitionState.eTransOut);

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

    private void Close()
    {
        _selectingHand = -1;
        _mission = null;
        var panel = _panel;
        _panel = null;
        panel?.Dispose();
    }

    private void WhilePaused()
    {
        try { Close(); }
        catch (Exception error) { Fail(error); }
    }

    private void Fail(Exception error)
    {
        _failed = true;
        Log($"test disabled until marker is toggled: {error}");
        try { Close(); }
        catch (Exception cleanup) { Log($"cleanup error: {cleanup}"); }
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

// Private projector and movie. The controller's call projector and radial HUD movie stay available to gameplay.
internal sealed class ForearmWheelPanel : IDisposable
{
    private readonly RPlayerController _controller;
    private readonly RPawnPlayer _pawn;
    private readonly nint _possession;
    private readonly bool _cockpit;
    private readonly RInventoryGadget?[] _slots = new RInventoryGadget?[12];
    private RGauntletProjector? _projector;
    private RGFxMovie? _movie;
    private LocalPlayer? _player;
    private bool _previousProjection, _initialized;
    private int _count, _selected = -1;
    private float _lastTime, _worldTimeAtOpen, _lastAngle = -1;
    private bool _reportedLiveTime;
    private static SkeletalMeshComponent? _mountSkeleton;
    private static Vector3 _rightMountPosition;
    private static Quaternion _rightMountRotation;
    private static readonly Vector3 PanelOffset = ForearmMapIndicator.ReadOffset("panel", Vector3.Zero);
    private readonly record struct PanelMount(Vector3 Position, Quaternion Facing);
    private readonly System.Collections.Generic.Dictionary<nint, PanelMount> _panelMounts = new();
    private Vector3 _panelTweak;
    private Vector2 _panelAngles;
    private static readonly Vector3 ScreenMeshCenter = new(0f, 10.22783f, 1.97560f);
    private Vector3 _screenCenter;
    private bool _loggedRay;
    private MaterialInstanceConstant? _nativeRayMaterial;
    private readonly FName _transition = new("Transition");
    private readonly FName _transitionOutAlpha = new("TransitionOutAlpha");
    private int _hand;
    private const float WheelProjectionFadeSeconds = 2f;
    internal static bool IsPrivateMovie(RGFxMovieRadialGadgetSelect movie) => movie.Outer is RGauntletProjector;
    internal RInventoryGadget? Chosen => _selected >= 0 ? _slots[_selected] : null;
    private ForearmWheelPanel(RPlayerController controller, RPawnPlayer pawn)
    {
        _controller = controller;
        _pawn = pawn;
        var possessed = controller.Pawn;
        _possession = possessed?.Ptr ?? 0;
        _cockpit = possessed is RVehicleBatmobileBase { IsValid: true, bRemoteDrive: false };
    }

    internal static ForearmWheelPanel Open(RPlayerController controller, RPawnPlayer pawn, int hand,
        ForearmMissionMode? mission = null, string? wheel = null)
    {
        var panel = new ForearmWheelPanel(controller, pawn);
        try { panel.Initialize(hand, mission, wheel); return panel; }
        catch { panel.Dispose(); throw; }
    }

    private void Initialize(int hand, ForearmMissionMode? mission, string? wheel)
    {
        var template = _controller.GauntletProjectorArchetype;
        var hud = _controller.RadialGadgetSelect;
        var skeleton = _pawn.Mesh;
        var swf = mission.HasValue ? ForearmMissionWheel.FindMovie(pc: _controller)
            : hud?.MovieInfo ?? RGFxMovieRadialGadgetSelect.DefaultObject.MovieInfo;
        if (template is not { IsValid: true } || swf is not { IsValid: true } ||
            skeleton is not { IsValid: true } || _controller.Player is not LocalPlayer { IsValid: true } player)
            throw new InvalidOperationException("projector archetype, radial movie, or local pawn unavailable");
        var stockBone = new FName("Bip01_Point_Gauntlet_Screen");
        var bone = hand == 1 ? stockBone : new FName("Bip01_L_Forearm");
        var attachBone = stockBone;
        bool forearmFallback = _cockpit && skeleton.MatchRefBone(stockBone) < 0;
        if (forearmFallback)
        {
            attachBone = new FName("Bip01_R_Forearm");
            if (hand == 1) bone = attachBone;
        }
        if (skeleton.MatchRefBone(bone) < 0 || skeleton.MatchRefBone(attachBone) < 0)
            throw new InvalidOperationException($"missing projector attachment {bone}");

        var p = new RGauntletProjector(_controller, Template: template);
        p.AddToRoot();
        _projector = p;
        // Never initialize shared template components. The initializer changes all six attachments.
        p.ScreenHologram = PrivateComponent(p, p.ScreenHologram, template.ScreenHologram);
        p.ScreenHologramMesh = PrivateComponent(p, p.ScreenHologramMesh, template.ScreenHologramMesh);
        p.ScreenHologramMovieMesh = PrivateComponent(p, p.ScreenHologramMovieMesh, template.ScreenHologramMovieMesh);
        p.ScreenLight = PrivateComponent(p, p.ScreenLight, template.ScreenLight);
        if (template.XrayHighlightMaskMesh is { IsValid: true } highlight)
            p.XrayHighlightMaskMesh = PrivateComponent(p, p.XrayHighlightMaskMesh, highlight);
        if (template.XrayWorldMaskMesh is { IsValid: true } mask)
            p.XrayWorldMaskMesh = PrivateComponent(p, p.XrayWorldMaskMesh, mask);
        p.Initialise(_controller);
        var target = TextureRenderTarget2D.Create(1024, 576, Texture.EPixelFormat.PF_A8R8G8B8, default, true);
        if (target is not { IsValid: true } || p.HologramMovieMaterial is not { IsValid: true })
            throw new InvalidOperationException("projector movie target unavailable");
        p.PrimaryRenderTarget = target;
        var parameter = new FName("MovieTexture");
        p.HologramMovieMaterial.SetTextureParameterValue(parameter, target);
        if (!p.HologramMovieMaterial.GetTextureParameterValue(parameter, out var bound) || bound?.Ptr != target.Ptr)
            throw new InvalidOperationException("projector did not accept the movie target");

        RGFxMovie movie = mission.HasValue ? new RGFxMovieMissionWheel(p) : new RGFxMovieRadialGadgetSelect(p);
        movie.AddToRoot();
        _movie = movie;
        movie.RPC = _controller;
        movie.MovieInfo = swf;
        movie.RenderTexture = target;
        movie.bWorldRendered = movie.bDepthTested = true;
        movie.bPauseGameWhileActive = movie.bCaptureInput = movie.bCaptureMouseInput = false;
        movie.bAllowInput = movie.bAllowFocus = movie.bHideLesserMovies = movie.bBlurLesserMovies = false;
        _player = player;
        _previousProjection = player.IsGauntletProjectionEnabled;
        _initialized = true;
        p._InitializeHologram(movie, skeleton, attachBone, new FName("None"));
        if (_cockpit && (!skeleton.IsComponentAttached(p.ScreenHologramMesh, attachBone) ||
                         !skeleton.IsComponentAttached(p.ScreenHologramMovieMesh, attachBone)))
            AttachCockpitProjector(p, skeleton, attachBone);
        if (!HasPanelMeshes(p, skeleton))
            throw new InvalidOperationException($"native projector could not attach both meshes to {attachBone} (cockpit={_cockpit})");
        Mount(p, skeleton, attachBone, bone, hand, forearmFallback);
        if (_cockpit && (!skeleton.IsComponentAttached(p.ScreenHologramMesh, bone) ||
                        !skeleton.IsComponentAttached(p.ScreenHologramMovieMesh, bone)))
            throw new InvalidOperationException($"cockpit projector did not reach final arm bone {bone}");
        PrepareNativeRay(p, template, target, parameter);
        if (_cockpit)
        {
            ShowInCockpit(p.ScreenHologram);
            ShowInCockpit(p.ScreenHologramMovieMesh);
            ShowInCockpit(p.ScreenHologramMesh);
            player.IsGauntletProjectionEnabled = true;
        }
        p.HologramMovieMaterial.SetScalarParameterValue(new FName("SecondaryScalar"), 0f);
        p.HologramMovieMaterial.SetScalarParameterValue(new FName("OpaqueLevel"), 0f);
        if (movie is RGFxMovieMissionWheel missionMovie)
            ForearmMissionWheel.Initialize(missionMovie, _controller, mission!.Value);
        if (!movie.Start()) throw new InvalidOperationException("forearm movie failed to start");
        movie.SetViewport(0, 0, 1024, 576);
        if (mission.HasValue)
        {
            movie.SetViewScaleMode(BmSDK.GFxUI.GFxMoviePlayer.GFxScaleMode.SM_ShowAll);
            movie.SetAlignment(BmSDK.GFxUI.GFxMoviePlayer.GFxAlign.Align_Center);
        }
        movie.Advance(0);
        if (movie is RGFxMovieRadialGadgetSelect radial)
        {
            Populate(radial);
            radial.OpenWheelPrivate(0);
        }
        else if (movie is RGFxMovieMissionWheel preview)
        {
            ForearmMissionWheel.Open(preview, mission!.Value, wheel);
        }
        p.ScreenLight.SetEnabled(true);
        p.ScreenOn = true;
        p.transState = RGauntletProjector.transitionState.eTransIn;
        p.transProportion = 0;
        p.transInDuration = WheelProjectionFadeSeconds;
        // StartVideoProjection initializes both material branches before PlayerTick.
        p.HologramMaterial?.SetScalarParameterValue(_transition, p.transProportion);
        p.HologramMovieMaterial.SetScalarParameterValue(_transition, p.transProportion);
        _nativeRayMaterial?.SetScalarParameterValue(_transitionOutAlpha, 1f);
        _lastTime = _worldTimeAtOpen = _pawn.WorldInfo.TimeSeconds;
        BmSDK.Framework.Debug.Log($"AKVR forearm native projector attached to {bone}, " +
            $"{(mission.HasValue ? mission.Value.ToString() : $"{_count} gadget slots")}, " +
            $"movie={swf.GetPathName()}, ray={p.ScreenHologramMesh.StaticMesh?.GetPathName()}, target={target.Ptr:X}, " +
            $"cockpit={_cockpit}, forearmFallback={forearmFallback}");
    }

    private static bool HasPanelMeshes(RGauntletProjector p, SkeletalMeshComponent skeleton) =>
        skeleton.IsComponentAttached(p.ScreenHologramMesh) &&
        skeleton.IsComponentAttached(p.ScreenHologramMovieMesh);

    private static void AttachCockpitProjector(RGauntletProjector p, SkeletalMeshComponent skeleton, FName bone)
    {
        // Stock chooses a vehicle mount while the controller possesses the car.
        // Bind the private projection to the same driver skeleton used by the touch launcher.
        void AttachToDriver(ActorComponent? component)
        {
            if (component is not { IsValid: true }) return;
            if (skeleton.IsComponentAttached(component, bone)) return;
            component.DetachFromAny();
            skeleton.AttachComponent(component, bone, Vector3.Zero, default, Vector3.One);
        }

        AttachToDriver(p.ScreenHologram);
        AttachToDriver(p.ScreenHologramMesh);
        AttachToDriver(p.ScreenHologramMovieMesh);
        AttachToDriver(p.ScreenLight);
        AttachToDriver(p.XrayHighlightMaskMesh);
        AttachToDriver(p.XrayWorldMaskMesh);
        BmSDK.Framework.Debug.Log($"AKVR cockpit projector: bound private components to driver bone {bone}, " +
            $"screen={skeleton.IsComponentAttached(p.ScreenHologramMovieMesh, bone)}, " +
            $"ray={skeleton.IsComponentAttached(p.ScreenHologramMesh, bone)}");
    }

    private static void ShowInCockpit(PrimitiveComponent component)
    {
        component.SetOnlyOwnerSee(false);
        component.SetOwnerNoSee(false);
        component.bIgnoreHiddenActorsMembership = true;
        component.SetIgnoreOwnerHidden(true);
        component.SetHidden(false);
    }

    private void PrepareNativeRay(RGauntletProjector p, RGauntletProjector template, TextureRenderTarget2D target, FName movieTexture)
    {
        var cone = p.ScreenHologramMesh;
        var stockRays = template.ScreenHologramMesh.GetMaterial(0);
        if (stockRays is not { IsValid: true } ||
            stockRays.GetMaterial() is not { IsValid: true } stockMaterial ||
            stockMaterial.Name.ToString() != "Display_rays") return;

        // The cone's compiled variant carries the stock fade switches. Keep the material private to this wheel.
        var rays = new MaterialInstanceConstant(cone);
        rays.SetParent(stockRays);
        if (rays.GetTextureParameterValue(movieTexture, out _))
            rays.SetTextureParameterValue(movieTexture, target);
        p.HologramMaterial = rays;
        cone.SetMaterial(0, rays);
        cone.SetOnlyOwnerSee(false);
        cone.SetOwnerNoSee(false);
        cone.bIgnoreHiddenActorsMembership = true;
        cone.SetIgnoreOwnerHidden(true);
        _nativeRayMaterial = rays;
    }

    private static T PrivateComponent<T>(RGauntletProjector owner, T component, T original) where T : ActorComponent
    {
        if (component is { IsValid: true } && component.Outer?.Ptr == owner.Ptr) return component;
        if (original is not { IsValid: true }) throw new InvalidOperationException("missing projector component");
        return (T)GameObject.ConstructObject(original.Class, owner, Template: original);
    }

    private void Mount(RGauntletProjector p, SkeletalMeshComponent skeleton, FName stockBone, FName mountBone,
        int hand, bool forearmFallback)
    {
        var rightBone = new FName("Bip01_R_Forearm");
        if (skeleton.MatchRefBone(rightBone) < 0) throw new InvalidOperationException("missing right forearm reference");
        if (_mountSkeleton is not { IsValid: true } || _mountSkeleton.Ptr != skeleton.Ptr)
        {
            skeleton.TransformFromBoneSpace(stockBone, Vector3.Zero, default, out var world, out var rotation);
            skeleton.TransformToBoneSpace(rightBone, world, rotation, out _rightMountPosition, out var relative);
            _rightMountRotation = GadgetPoseOverride.FromRotator(relative);
            _mountSkeleton = skeleton;
        }

        _hand = hand;
        var rightOffset = forearmFallback ? new Vector3(18f, 0f, 6f) : _rightMountPosition;
        var leftOffset = new Vector3(rightOffset.X, rightOffset.Y, -rightOffset.Z);
        var q = _rightMountRotation;
        var leftFacing = new Quaternion(-q.X, -q.Y, q.Z, q.W);
        var leftScreenTurn = Quaternion.Identity;
        void Remember(ActorComponent? component)
        {
            if (component is not { IsValid: true }) return;
            var attachments = skeleton.Attachments;
            for (int i = 0; i < attachments.Count; i++)
            {
                var attachment = attachments[i];
                if (attachment.Component?.Ptr != component.Ptr) continue;
                // Keep the stock attach point and relative transforms on the right.
                var origin = attachment.RelativeLocation;
                var orientation = GadgetPoseOverride.FromRotator(attachment.RelativeRotation);
                var scale = attachment.RelativeScale;
                if (hand == 0)
                {
                    origin = leftOffset + Vector3.Transform(origin, leftFacing);
                    orientation = leftFacing * orientation;
                }
                else if (forearmFallback) origin += rightOffset;
                if (component.Ptr == p.ScreenHologramMovieMesh.Ptr)
                {
                    var center = ScreenMeshCenter * (scale == Vector3.Zero ? Vector3.One : scale);
                    _screenCenter = origin + Vector3.Transform(center, orientation);
                    if (hand == 0)
                    {
                        var panelTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
                        leftScreenTurn = orientation * panelTurn * Quaternion.Conjugate(orientation);
                        orientation *= panelTurn;
                        origin = _screenCenter - Vector3.Transform(center, orientation);
                    }
                }
                if (hand == 0 && component.Ptr == p.ScreenHologramMesh.Ptr)
                {
                    // Turn the stock cone around the display's center so its mouth stays on the screen.
                    origin = _screenCenter + Vector3.Transform(origin - _screenCenter, leftScreenTurn);
                    orientation = leftScreenTurn * orientation;
                }
                _panelMounts.Add(component.Ptr, new PanelMount(origin, orientation));
                if (hand == 0 || forearmFallback)
                {
                    skeleton.DetachComponent(component);
                    skeleton.AttachComponent(component, mountBone, origin, GadgetPoseOverride.ToRotator(orientation), scale);
                }
                return;
            }
        }
        Remember(p.ScreenHologramMovieMesh); Remember(p.ScreenHologramMesh); Remember(p.ScreenHologram);
        Remember(p.XrayHighlightMaskMesh); Remember(p.XrayWorldMaskMesh); Remember(p.ScreenLight);
        UpdatePanelTransform(skeleton, true);
    }

    private void UpdatePanelTransform(SkeletalMeshComponent skeleton, bool initialize = false)
    {
        var tweak = ForearmMapIndicator.ReadAdjustments().Panel;
        var angles = ForearmMapIndicator.ReadAngles().Panel;
        if (!initialize && _panelTweak == tweak && _panelAngles == angles) return;
        _panelTweak = tweak;
        _panelAngles = angles;
        var adjustment = PanelOffset + tweak;
        var tuning = ForearmMapIndicator.ForearmTuningRotation(_hand, angles);
        if (_hand == 0)
        {
            adjustment = new Vector3(adjustment.X, -adjustment.Y, -adjustment.Z);
        }
        else
        {
            var toStock = Quaternion.Conjugate(_rightMountRotation);
            adjustment = Vector3.Transform(adjustment, toStock);
            tuning = toStock * tuning * _rightMountRotation;
        }
        if (initialize && adjustment == Vector3.Zero && angles == Vector2.Zero) return;

        var attachments = skeleton.Attachments;
        for (int i = 0; i < attachments.Count; i++)
        {
            var attachment = attachments[i];
            if (attachment.Component is not { } component || !_panelMounts.TryGetValue(component.Ptr, out var mount))
                continue;
            attachment.RelativeLocation = _screenCenter + adjustment + Vector3.Transform(mount.Position - _screenCenter, tuning);
            attachment.RelativeRotation = GadgetPoseOverride.ToRotator(tuning * mount.Facing);
            attachments[i] = attachment;
        }
    }

    internal ForearmMissionWheel.Selection ReadMissionInput(int hand) =>
        _movie is RGFxMovieMissionWheel mission ? ForearmMissionWheel.Sample(mission, hand) : default;

    internal void SelectMission(string name, int extra)
    {
        if (_movie is not RGFxMovieMissionWheel { IsValid: true } mission) return;
        using var key = new FString(name);
        ForearmMissionWheel.Commit(mission, key, extra);
    }

    private void Populate(RGFxMovieRadialGadgetSelect movie)
    {
        movie.SendGadgetsToFlash();
        if (movie.NumWheelSlots is < 1 or > 12 || _pawn.InvManager is not RInventoryManager inventory)
            throw new InvalidOperationException("wheel inventory unavailable");
        _count = movie.NumWheelSlots;
        bool any = false;
        for (int i = 0; i < _count; i++)
        {
            _slots[i] = inventory.GetGadgetByName(movie.CurrentlyLoadedGadgets[i], true);
            any |= _slots[i] is { IsValid: true };
        }
        if (!any) throw new InvalidOperationException("no assignable gadgets");
    }

    internal bool CanSelect(RPawnPlayer pawn) => pawn.Ptr == _pawn.Ptr && _controller.IsValid &&
        _controller.Pawn?.Ptr == _possession &&
        !_controller.bCinematicMode && !_controller.IsPaused() && !_controller.IsLoadingScreenVisible() &&
        _controller.BackScreenMovie is not { IsValid: true, bMovieIsOpen: true } &&
        _controller.PauseMenuMovie is not { IsValid: true, bMovieIsOpen: true } &&
        !CallActive() &&
        _movie is { IsValid: true, bMovieIsOpen: true };

    private bool CallActive() => _controller.GauntletProjector is { IsValid: true } live && WristHologram.NativeProjectionActive(live);

    internal void Tick(float time)
    {
        float delta = Math.Clamp(time - _lastTime, 0f, .1f);
        _lastTime = time;
        if (_pawn.Mesh is { IsValid: true } skeleton) UpdatePanelTransform(skeleton);
        var projector = _projector!;
        if (_cockpit && _player is { IsValid: true, IsGauntletProjectionEnabled: false } player)
            player.IsGauntletProjectionEnabled = true;
        if (delta > 0) projector.PlayerTick(delta);
        if (projector.ScreenHologramMesh is { IsValid: true } ray)
        {
            bool hidden = !ForearmMapIndicator.BeamEnabled;
            if (ray.HiddenGame != hidden) ray.SetHidden(hidden);
            if (!_loggedRay && time - _worldTimeAtOpen >= .5f)
            {
                _loggedRay = true;
                float transition = -1, opacity = -1;
                var material = ray.GetMaterial(0);
                material?.GetScalarParameterValue(_transition, out transition);
                material?.GetScalarParameterValue(_transitionOutAlpha, out opacity);
                BmSDK.Framework.Debug.Log($"AKVR stock projector ray: enabled={!hidden}, hidden={ray.HiddenGame}, " +
                    $"screenOn={projector.ScreenOn}, transition={transition:F2}, transitionOutAlpha={opacity:F2}, " +
                    $"bounds={ray.Bounds.SphereRadius:F1}cm, material={material?.GetPathName()}");
            }
        }
        if (!_reportedLiveTime && time - _worldTimeAtOpen >= .5f)
        {
            _reportedLiveTime = true;
            BmSDK.Framework.Debug.Log("AKVR forearm native projector: world advanced with radial movie open");
        }
    }

    internal void Highlight(float x, float y)
    {
        int sector = Sector(x, y, _count, out float angle);
        if (sector < 0 || _movie is not RGFxMovieRadialGadgetSelect radial) return;
        if (MathF.Abs(angle - _lastAngle) > .005f)
        {
            _lastAngle = angle;
            radial.SetWheelArrowAngle(angle * (180f / MathF.PI));
        }
        if (sector == _selected) return;
        _selected = sector;
        radial.SelectWheelGadgetPrivate(sector, true);
    }

    private static int Sector(float x, float y, int slots, out float angle)
    {
        angle = 0;
        if (slots is < 1 or > 12 || !float.IsFinite(x) || !float.IsFinite(y) || x * x + y * y < .25f)
            return -1;
        angle = MathF.Atan2(x, y);
        if (angle < 0) angle += MathF.Tau;
        // UpdateGadgetSelect uses Core.Round (native token 0xC7) and wraps the last sector.
        return (int)MathF.Floor(angle * slots / MathF.Tau + .5f) % slots;
    }

    public void Dispose()
    {
        var p = _projector;
        try
        {
            if (_initialized && p is { IsValid: true })
            {
                p.ScreenLight.SetEnabled(false);
                p.ScreenLight.DetachFromAny();
                p.ScreenHologram.DetachFromAny();
                p.ScreenHologramMovieMesh.DetachFromAny();
                p.ScreenHologramMesh.DetachFromAny();
                p.XrayHighlightMaskMesh?.DetachFromAny();
                p.XrayWorldMaskMesh?.DetachFromAny();
                if (p.GauntletConvLightingRig is { IsValid: true } rig) rig.Destroy();
                if (_player is { IsValid: true } && _controller.IsValid &&
                    !CallActive())
                    _player.IsGauntletProjectionEnabled = _previousProjection;
            }
        }
        finally
        {
            try
            {
                if (_movie is RGFxMovieMissionWheel mission) ForearmMissionWheel.Close(mission);
                if (_movie is { IsValid: true, bMovieIsOpen: true }) _movie.Close(true);
            }
            finally
            {
                if (_movie is { IsValid: true }) _movie.RemoveFromRoot();
                if (p is { IsValid: true }) p.RemoveFromRoot();
                _projector = null;
                _movie = null;
            }
        }
    }
}
