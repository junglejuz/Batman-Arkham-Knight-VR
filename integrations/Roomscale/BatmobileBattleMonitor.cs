using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

// Opt-in render-path preview. The stock combat reticle is still owned by the game.
internal sealed class BatmobileBattleMonitor
{
    internal static BatmobileBattleMonitor? Active;
    private const string Mk2 = "Batmobile_MK2_Mesh.Mesh.Batmobile_MK2_Skin";
    private static readonly Vector3 DriverEye = new(13.55988f, .06567264f, 53.55224f);
    private SceneCapture2DActor? _actor;
    private SceneCapture2DComponent? _capture;
    private TextureRenderTarget2D? _surface;
    private nint _vehicle;
    private Vector3 _seat;
    private bool _seatedReference, _failed;
    private IsEnabled? _enabled;
    private IsEnabled? _renderActive;
    private IsEnabled? _pursuitCockpit;
    private PublishEye? _publish;
    private ReadStock? _stock;
    private PublishPanel? _panel;
    private IsEnabled? _panelVisible;
    private BodyVisibility? _body;
    private sealed record BodyVisibility(RVehicleBatmobileBase Car, Pawn Driver, SkeletalMeshComponent Mesh,
        R3rdPersonCamera Camera, bool DriverVisible, bool Hidden, bool MeshHidden, bool OwnerNoSee,
        bool IgnoreOwner, bool IgnoreHidden, bool HidePawn, bool HidePlayer, bool TemporaryHidden, bool BattleNoSee);
    private long _lastTick, _captureSince;
    private int _slow;
    private bool _reduced;
    private bool _panelReported;
    private float _fov;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IsEnabled();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PublishEye(nint camera,
        float x, float y, float z, float pitch, float yaw, float roll);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate int ReadStock(nint camera, float* angles);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate void PublishPanel(uint width, uint height, float* corners);

    private void Resolve()
    {
        if (_publish != null) return;
        var dll = GetModuleHandleW("dinput8Hooked.dll");
        if (dll == 0) return;
        nint flag = GetProcAddress(dll, "akvr_battle_monitor_preview");
        nint publish = GetProcAddress(dll, "akvr_battle_monitor_eye");
        nint render = GetProcAddress(dll, "akvr_battle_monitor_render_active");
        nint cockpit = GetProcAddress(dll, "akvr_batmobile_cockpit_current");
        nint stock = GetProcAddress(dll, "akvr_battle_monitor_stock_angles");
        nint renderer = GetModuleHandleW(System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Environment.ProcessPath)!, "XINPUT9_1_0.dll"));
        if (renderer == 0 || flag == 0 || publish == 0 || render == 0 || cockpit == 0 || stock == 0) return;
        nint panel = GetProcAddress(renderer, "akn_battle_panel_world");
        nint visible = GetProcAddress(renderer, "akn_battle_panel_visible");
        if (panel == 0 || visible == 0) return;
        _enabled = Marshal.GetDelegateForFunctionPointer<IsEnabled>(flag);
        _renderActive = Marshal.GetDelegateForFunctionPointer<IsEnabled>(render);
        _pursuitCockpit = Marshal.GetDelegateForFunctionPointer<IsEnabled>(cockpit);
        _publish = Marshal.GetDelegateForFunctionPointer<PublishEye>(publish);
        _stock = Marshal.GetDelegateForFunctionPointer<ReadStock>(stock);
        _panel = Marshal.GetDelegateForFunctionPointer<PublishPanel>(panel);
        _panelVisible = Marshal.GetDelegateForFunctionPointer<IsEnabled>(visible);
        Active = this;
    }

    internal void Tick(RPlayerController controller, RVehicleBatmobileBase? car, bool battle)
    {
        try { TickCapture(controller, car, battle); }
        catch (Exception error)
        {
            Debug.Log("AKVR Battle monitor preview: " + error.Message);
            Fail();
        }
    }

    private unsafe void TickCapture(RPlayerController controller, RVehicleBatmobileBase? car, bool battle)
    {
        Resolve();
        if (_publish == null) return;
        if (_enabled?.Invoke() != 1 || car is not { IsValid: true, bRemoteDrive: false } ||
            controller.bCinematicMode || controller.PlayerCamera is not R3rdPersonCamera { IsValid: true } camera ||
            car.Driver is not { IsValid: true, Health: > 0 } driver)
        {
            Reset();
            return;
        }
        if (_vehicle != car.Ptr)
        {
            Reset();
            var mesh = car.BatmobileViewMesh?.SkeletalMesh;
            if (mesh?.IsValid != true) mesh = car.Mesh?.SkeletalMesh;
            if (mesh?.IsValid != true || mesh.GetPathName() != Mk2) return;
            _vehicle = car.Ptr;
        }
        Quaternion basis = Basis(car.Rotation);
        if (!battle)
        {
            Stop();
            _failed = _reduced = false;
            _seatedReference = false;
            if (_pursuitCockpit?.Invoke() != 1) return;
            _seat = Vector3.Transform(driver.Location + Vector3.Transform(DriverEye, Basis(driver.Rotation)) -
                car.Location, Quaternion.Conjugate(basis));
            _seatedReference = float.IsFinite(_seat.LengthSquared()) && _seat.LengthSquared() < 500 * 500;
            return;
        }
        if (!_seatedReference || _failed) return;

        long now = Environment.TickCount64;
        var pov = camera.CameraCache.POV;
        if (!float.IsFinite(pov.Location.LengthSquared()) || pov.FOV is < 15f or > 150f ||
            Vector3.DistanceSquared(pov.Location, car.Location) < 150f * 150f) return;
        float* stock = stackalloc float[4];
        if (_stock?.Invoke(camera.Ptr, stock) != 1) return;
        var orbit = new Rotator { Pitch = stock[0], Yaw = stock[1], Roll = stock[2] };
        float fov = stock[3];
        if (_capture == null && !Start(pov.Location, orbit, fov)) { Fail(); return; }
        if (_capture?.IsValid != true || _surface?.IsValid != true) { Fail(); return; }
        if (now - _captureSince > 1500 && (_renderActive?.Invoke() != 1 || _panelVisible?.Invoke() != 1)) { Fail(); return; }
        if (!_panelReported && _panelVisible?.Invoke() == 1)
        {
            _panelReported = true;
            Debug.Log("AKVR Battle monitor: per-eye dash panel active");
        }

        if (_lastTick != 0 && now - _captureSince > 1500)
        {
            _slow = now - _lastTick > 34 ? _slow + 1 : Math.Max(0, _slow - 2);
            if (_slow >= 24)
            {
                if (_reduced) Fail();
                else { Stop(); _reduced = true; }
                return;
            }
        }
        _lastTick = now;
        if (MathF.Abs(fov - _fov) >= .25f)
        {
            _capture.SetCaptureParameters(_surface, fov, 10f, 0f);
            _fov = fov;
        }
        _capture.SetView(pov.Location, orbit);
        var eye = car.Location + Vector3.Transform(_seat, basis);
        var chassis = car.Rotation;
        var center = _seat + new Vector3(65, 0, 16);
        float* corners = stackalloc float[12];
        for (int corner = 0; corner < 4; corner++)
        {
            var local = center + new Vector3(0, (corner & 1) == 0 ? -23 : 23, corner < 2 ? 12.9375f : -12.9375f);
            var world = car.Location + Vector3.Transform(local, basis);
            corners[corner * 3] = world.X;
            corners[corner * 3 + 1] = world.Y;
            corners[corner * 3 + 2] = world.Z;
        }
        _panel?.Invoke(_reduced ? 640u : 960u, _reduced ? 360u : 540u, corners);
        _publish(camera.Ptr, eye.X, eye.Y, eye.Z, chassis.Pitch, chassis.Yaw, chassis.Roll);
        KeepBody(car, driver, camera);
    }

    private bool Start(Vector3 position, Rotator rotation, float fov)
    {
        _actor = new SceneCapture2DActor(position, rotation);
        if (_actor?.IsValid != true || _actor.SceneCapture is not SceneCapture2DComponent { IsValid: true } capture)
            return false;
        _capture = capture;
        _surface = TextureRenderTarget2D.Create(_reduced ? 640 : 960, _reduced ? 360 : 540,
            Texture.EPixelFormat.PF_A8R8G8B8, new GameObject.FLinearColor { A = 1 });
        if (_surface?.IsValid != true) return false;
        capture.bSkipUpdateIfOwnerOccluded = false;
        capture.bSkipUpdateIfTextureUsersOccluded = false;
        capture.SetCaptureParameters(_surface, fov, 10f, 0f);
        _fov = fov;
        capture.SetFrameRate(30);
        capture.SetEnabled(true);
        _captureSince = Environment.TickCount64;
        Debug.Log($"AKVR Battle monitor preview: capture created ({(_reduced ? "640x360" : "960x540")})");
        return true;
    }

    private void Fail()
    {
        Stop();
        _failed = true;
        Debug.Log("AKVR Battle monitor preview: returned to stock exterior view");
    }

    internal void Reset()
    {
        Stop();
        _vehicle = 0;
        _seatedReference = _failed = _reduced = false;
    }

    private unsafe void Stop()
    {
        if (_capture == null && _actor == null) return;
        _publish?.Invoke(0, 0, 0, 0, 0, 0, 0);
        _panel?.Invoke(0, 0, null);
        RestoreBody();
        try { if (_capture?.IsValid == true) _capture.SetEnabled(false); }
        catch (Exception error) { Debug.Log("AKVR Battle monitor capture cleanup: " + error.Message); }
        try { if (_actor?.IsValid == true) _actor.Destroy(); }
        catch (Exception error) { Debug.Log("AKVR Battle monitor actor cleanup: " + error.Message); }
        _capture = null;
        _actor = null;
        _surface = null;
        _captureSince = _lastTick = 0;
        _slow = 0;
        _panelReported = false;
    }

    internal void Draw(Canvas canvas, RVehicleBatmobileBase car)
    {
        try { DrawPanel(canvas, car); }
        catch (Exception error)
        {
            Debug.Log("AKVR Battle monitor panel: " + error.Message);
            Fail();
        }
    }

    private void DrawPanel(Canvas canvas, RVehicleBatmobileBase car)
    {
        if (_enabled?.Invoke() != 1 || _renderActive?.Invoke() != 1 || car.Ptr != _vehicle ||
            _surface is not { IsValid: true } surface || _lastTick == 0 ||
            Environment.TickCount64 - _lastTick > 100) return;
        float x = canvas.CurX, y = canvas.CurY, h = canvas.CurYL;
        try
        {
            // The renderer consumes this texture binding before the Canvas draw.
            canvas.SetPos(2, 2);
            canvas.DrawTile(surface, 32, 18, 0, 0, 1, 1,
                new GameObject.FLinearColor { R = 1, G = 1, B = 1, A = 1 });
        }
        finally { canvas.CurX = x; canvas.CurY = y; canvas.CurYL = h; }
    }

    private void KeepBody(RVehicleBatmobileBase car, Pawn driver, R3rdPersonCamera camera)
    {
        if (driver.Mesh is not { IsValid: true } mesh) return;
        if (_body?.Mesh.Ptr != mesh.Ptr || _body.Camera.Ptr != camera.Ptr)
        {
            RestoreBody();
            _body = new BodyVisibility(car, driver, mesh, camera, car.bDriverIsVisible, driver.bHidden,
                mesh.HiddenGame, mesh.bOwnerNoSee, mesh.bIgnoreOwnerHidden, mesh.bIgnoreHiddenActorsMembership,
                camera.PawnHiddenByCamera, camera.bHidePlayer,
                driver is RPawnCombat { bIsTemporarilyHidden: true }, mesh.bBatmobileViewNoSee);
            mesh.SetHidden(false);
        }
        car.bDriverIsVisible = true;
        camera.PawnHiddenByCamera = false;
        camera.bHidePlayer = false;
        if (driver.bHidden) driver.SetHidden(false);
        if (driver is RPawnCombat combat) combat.bIsTemporarilyHidden = false;
        if (mesh.HiddenGame) mesh.SetHidden(false);
        mesh.bBatmobileViewNoSee = false;
        mesh.bOwnerNoSee = false;
        mesh.bIgnoreOwnerHidden = true;
        mesh.bIgnoreHiddenActorsMembership = true;
    }

    private void RestoreBody()
    {
        if (_body is not { } body) return;
        _body = null;
        if (body.Car.IsValid) body.Car.bDriverIsVisible = body.DriverVisible;
        if (body.Driver.IsValid && body.Driver.bHidden != body.Hidden) body.Driver.SetHidden(body.Hidden);
        if (body.Driver is RPawnCombat { IsValid: true } combat) combat.bIsTemporarilyHidden = body.TemporaryHidden;
        if (body.Mesh.IsValid)
        {
            body.Mesh.bBatmobileViewNoSee = body.BattleNoSee;
            body.Mesh.bOwnerNoSee = body.OwnerNoSee;
            body.Mesh.bIgnoreOwnerHidden = body.IgnoreOwner;
            body.Mesh.bIgnoreHiddenActorsMembership = body.IgnoreHidden;
            if (body.Mesh.HiddenGame != body.MeshHidden) body.Mesh.SetHidden(body.MeshHidden);
        }
        if (body.Camera.IsValid)
        {
            body.Camera.PawnHiddenByCamera = body.HidePawn;
            body.Camera.bHidePlayer = body.HidePlayer;
        }
    }

    private static Quaternion Basis(Rotator r)
    {
        const float radians = MathF.PI / 180;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, r.Yaw * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -r.Pitch * radians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -r.Roll * radians);
    }
}
