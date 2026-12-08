using System;
using System.IO;
using System.Runtime.InteropServices;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class CapeStunTrace : Script
{
    private static CapeStunTrace? active;
    private delegate* unmanaged<nint, void> offer;
    private delegate* unmanaged<nint, ulong*, int> read;
    private delegate* unmanaged<nint, ulong*, float*, int> readVelocity;
    private delegate* unmanaged<int> vrContext;
    private readonly CapeStunSweep sweep = new();
    private string? path;
    private long nextEnableCheck;
    private ulong lastGesture;
    private long lastVrContext;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        if (offer == null || read == null || vrContext == null)
        {
            if (now < nextEnableCheck) return;
            nextEnableCheck = now + 1000;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var dir = Path.Combine(Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory, "akn");
            if (!File.Exists(Path.Combine(dir, "cape_stun_preview.enable"))) return;
            var module = GetModuleHandleW("dinput8Hooked.dll");
            if (module == 0) return;
            offer = (delegate* unmanaged<nint, void>)GetProcAddress(module, "akvr_cape_stun_offer");
            read = (delegate* unmanaged<nint, ulong*, int>)GetProcAddress(module, "akvr_cape_stun_read");
            readVelocity = (delegate* unmanaged<nint, ulong*, float*, int>)GetProcAddress(module, "akvr_cape_stun_read_v2");
            vrContext = (delegate* unmanaged<int>)GetProcAddress(module, "akvr_cape_stun_context");
            if (offer == null || read == null || vrContext == null) return;
            path = Path.Combine(dir, "cape_stun_trace.log");
            active = this;
            sweep.Bind(module);
            Write("VR cape physics sweep ready: trigger swipe or Cape Stun button");
        }

        var controller = Game.GetPlayerController(0) as RPlayerControllerCombat;
        var pawn = controller is { IsValid: true } ? controller.Pawn as RPawnPlayerBm : null;
        bool eligible = Eligible(controller, pawn);
        offer(eligible ? pawn!.Ptr : 0);
        if (vrContext() != 0) lastVrContext = now;
        bool gameplay = controller is { IsValid: true, bCinematicMode: false } && now - lastVrContext <= 170 &&
                        pawn?.WorldInfo is { IsValid: true, Pauser: null };
        try { sweep.Tick(pawn, gameplay && eligible, now, Write); }
        catch (Exception error)
        {
            sweep.Cancel();
            Write($"cape sweep stopped: {error.GetType().Name}: {error.Message}");
        }
        if (!eligible) return;

        // The OpenXR bridge has already checked on-foot gameplay, focus and tracking.
        ulong tick = lastGesture;
        float velocity = 2.2f;
        int direction = readVelocity != null ? readVelocity(pawn!.Ptr, &tick, &velocity) : read(pawn!.Ptr, &tick);
        lastGesture = tick;
        if (direction != 0) Start(pawn, controller!.Rotation.Yaw, direction, velocity, now);
    }

    public override void OnUnload()
    {
        if (offer != null) offer(0);
        sweep.Cancel();
        if (active == this) active = null;
    }

    public override void OnEnterMenu() => sweep.Cancel();
    public override void OnEnterGame() => sweep.Cancel();

    private static bool Eligible(RPlayerControllerCombat? controller, RPawnPlayerBm? pawn) =>
        controller is { IsValid: true, bCinematicMode: false, bCapeStunDisabled: false } &&
        pawn is { IsValid: true, Health: > 0, Physics: Actor.EPhysics.PHYS_Walking, DrivenVehicle: null,
            bCanDoStun: true, CurrentSpecialMove: null, CombatMove: null, RemovingCombatMove: null } &&
        !GadgetPoseOverride.GadgetInUse() &&
        !EnemyGrabHandler.IsPlayerGrabbed &&
        !DualTakedownGrab.IsActive;

    [Redirect(typeof(RPlayerControllerCombat), nameof(RPlayerControllerCombat.DoCapeStun))]
    private static void DoCapeStun(RPlayerControllerCombat self)
    {
        var script = active;
        var local = Game.GetPlayerController(0);
        long now = Environment.TickCount64;
        if (script == null || script.vrContext == null ||
            (script.vrContext() == 0 && now - script.lastVrContext > 170) ||
            local is not { IsValid: true } || local.Ptr != self.Ptr || self.Pawn is not RPawnPlayerBm pawn)
        {
            self.DoCapeStun();
            return;
        }

        if (Eligible(self, pawn))
            script.Start(pawn, self.Rotation.Yaw, 0, 2.2f, now);
    }

    private void Start(RPawnPlayerBm pawn, float yaw, int direction, float velocity, long now)
    {
        try { sweep.Start(pawn, yaw, direction, velocity, now, Write); }
        catch (Exception error)
        {
            sweep.Cancel();
            Write($"cape sweep declined: {error.GetType().Name}: {error.Message}");
        }
    }

    private void Write(string line)
    {
        if (path == null) return;
        try { File.AppendAllText(path, $"{Environment.TickCount64} {line}{Environment.NewLine}"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
