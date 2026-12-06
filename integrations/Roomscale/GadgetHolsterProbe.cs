using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// HOLSTERPROBE (docs/GADGET_HOLSTERS.md, build step 1): one scripted test, started from the panel (Gadgets > run holster
// probe), that answers what the holster design depends on. Logs to Binaries\Win64\akn\gadget_holsters.log:
//   A  the gadget inventory (wheel directions, names, gadget objects, where each mesh hangs)
//   B  a non-current gadget's model hung at the right hip for 5 s (can a holster show a gadget that is not equipped?)
//   C  the current gadget equipped into the right hand with no LT, then back on the belt
//   D  the native gadget wheel opened from script for 6 s (move the right stick), what it selects, then closed
//   E  the game's own gadget highlight on the current gadget (a blue copy-mesh candidate)
//   F  the left-hand bones and the equip bones the game picks
// Every gadget is put back on the belt at the end.
[Script]
public sealed unsafe class GadgetHolsterProbe : Script
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private delegate* unmanaged<int> _take;
    private delegate* unmanaged<void> _done;
    private bool _resolved;
    private long _start, _nextPoll, _nextWheelLog;
    private int _step = -1;
    private RInventoryGadget? _hipGadget, _equipGadget, _highlightGadget;
    private RGFxMovieRadialGadgetSelect? _wheel;
    private string _lastWheel = "";
    private static StreamWriter? _log;
    private static bool _logFailed;

    public override void OnEnterMenu() => Abort("menu");
    public override void OnUnload() { Abort("unload"); try { _log?.Dispose(); } catch { } _log = null; }

    public override void OnTick()
    {
        try
        {
            if (!_resolved) Resolve();
            long now = Environment.TickCount64;
            if (_step < 0)
            {
                if (_take == null || now < _nextPoll) return;
                _nextPoll = now + 250;
                if (_take() != 1) return;
                _step = 0;
                _start = now;
                Write("=== holster probe started ===");
            }
            var controller = Game.GetPlayerController(0);
            if (controller is not { IsValid: true, bCinematicMode: false } ||
                controller.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0, DrivenVehicle: null } pawn)
            {
                Abort("Batman is not on foot");
                return;
            }
            Run(controller, pawn, now - _start);
        }
        catch (Exception e) { Write("probe error: " + e); Abort("error"); }
    }

    private void Resolve()
    {
        _resolved = true;
        var runtime = GetModuleHandleW("dinput8Hooked.dll");
        if (runtime == IntPtr.Zero) runtime = GetModuleHandleW("dinput8.dll");
        if (runtime == IntPtr.Zero) return;
        _take = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_holster_probe_take");
        _done = (delegate* unmanaged<void>)GetProcAddress(runtime, "akvr_holster_probe_done");
    }

    private void Run(RPlayerController controller, RPawnPlayerBm pawn, long t)
    {
        var inv = pawn.InvManager as RInventoryManager;
        switch (_step)
        {
            case 0:   // A: inventory
                Inventory(controller, pawn, inv);
                _step = 1;
                break;
            case 1 when t >= 500:   // B: a non-current gadget at the right hip
                _hipGadget = FirstOwned(pawn, g => g.Ptr != controller.GetCurrentGadget()?.Ptr && g.Mesh is { IsValid: true });
                if (_hipGadget != null) HangAtHip(pawn, _hipGadget);
                else Write("B: no non-current gadget with a mesh");
                _step = 2;
                break;
            case 2 when t >= 2500:
                if (_hipGadget is { IsValid: true }) Write($"B: after 2 s {Where(pawn, _hipGadget)}");
                _step = 3;
                break;
            case 3 when t >= 5500:
                if (_hipGadget is { IsValid: true }) { _hipGadget.AttachToBelt(); Write($"B: back on the belt: {Where(pawn, _hipGadget)}"); }
                _step = 4;
                break;
            case 4 when t >= 6000:   // C: equip with no LT
                _equipGadget = controller.GetCurrentGadget();
                if (_equipGadget is { IsValid: true } g)
                {
                    Write($"C: equip {GName(g)} with no LT: before inHand={g.IsGadgetAttachedToHand()} {Where(pawn, g)}");
                    controller.EquipGadget();
                    Write($"C: after EquipGadget inHand={g.IsGadgetAttachedToHand()} bone={g.CurrEquippedBoneName}");
                    if (!g.IsGadgetAttachedToHand()) { g.AttachToHand(default); Write($"C: after AttachToHand inHand={g.IsGadgetAttachedToHand()}"); }
                }
                else Write("C: no current gadget");
                _step = 5;
                break;
            case 5 when t >= 7000:
                if (_equipGadget is { IsValid: true } held) Write($"C: 1 s later inHand={held.IsGadgetAttachedToHand()} {Where(pawn, held)}");
                _step = 6;
                break;
            case 6 when t >= 9000:
                if (_equipGadget is { IsValid: true } back) { back.AttachToBelt(); Write($"C: back on the belt inHand={back.IsGadgetAttachedToHand()}"); }
                _step = 7;
                break;
            case 7 when t >= 10000:   // D: the native wheel from script
                _wheel = null;
                foreach (var movie in Game.FindObjects<RGFxMovieRadialGadgetSelect>())
                    if (movie is { IsValid: true }) { _wheel = movie; break; }
                Write($"D: wheel movie {(_wheel != null ? _wheel.GetPathName() : "not found")} current={GName(controller.GetCurrentGadget())}");
                if (_wheel != null)
                {
                    try { Write($"D: CheckGadgetWheel before={_wheel.CheckGadgetWheel()}"); } catch (Exception e) { Write("D: CheckGadgetWheel error " + e.Message); }
                    _wheel.OpenWheel();
                    Write("D: OpenWheel called - move the right stick now");
                }
                _lastWheel = "";
                _step = 8;
                break;
            case 8:
                if (t < 16000)
                {
                    if (_wheel != null && Environment.TickCount64 >= _nextWheelLog)
                    {
                        _nextWheelLog = Environment.TickCount64 + 250;
                        string state = $"check={SafeCheck()} current={GName(controller.GetCurrentGadget())} " +
                            $"invCurrent={GName(inv?.CurrentGadget)} index={inv?.CurrentGadgetIndex} dir={inv?.CurrentGadgetDir} " +
                            $"displayed={GName(inv?.DisplayedGadget)} stickR=({(controller.PlayerInput as RPlayerInput)?.aRawRHJoyRight:F2})";
                        if (state != _lastWheel) { _lastWheel = state; Write($"D: t={t / 1000f:F1}s {state}"); }
                    }
                    break;
                }
                if (_wheel != null) { _wheel.CloseWheel(); Write($"D: CloseWheel called, current={GName(controller.GetCurrentGadget())}"); }
                _step = 9;
                break;
            case 9 when t >= 17000:   // E: the game's own highlight
                _highlightGadget = controller.GetCurrentGadget();
                if (_highlightGadget is { IsValid: true } h)
                {
                    h.ShowHighlightGadget();
                    Write($"E: ShowHighlightGadget on {GName(h)}: selectMaterial={h.GadgetSelectMaterial?.GetPathName() ?? "none"} " +
                        $"bForceShowGadget={h.bForceShowGadget}");
                }
                _step = 10;
                break;
            case 10 when t >= 18000:
                if (_highlightGadget is { IsValid: true } hl) Write($"E: 1 s later {Where(pawn, hl)} - is anything blue or highlighted on the belt?");
                _step = 11;
                break;
            case 11 when t >= 21000:   // F: left-hand bones
                LeftHand(pawn, controller.GetCurrentGadget());
                _step = 12;
                break;
            case 12 when t >= 21500:
                Finish(pawn);
                break;
        }
    }

    private void Inventory(RPlayerController controller, RPawnPlayerBm pawn, RInventoryManager? inv)
    {
        Write($"A: current={GName(controller.GetCurrentGadget())} invManager={GName(inv)} invCurrent={GName(inv?.CurrentGadget)} " +
            $"index={inv?.CurrentGadgetIndex} dir={inv?.CurrentGadgetDir}");
        if (inv != null)
            for (int d = 0; d < 4; d++)
            {
                var names = inv.AvailableGadgets[d].SelectableGadgets;
                var list = new List<string>();
                for (int i = 0; i < names.Count; i++)
                {
                    var g = inv.GetGadgetByName(names[i], true);
                    list.Add($"{names[i]}={(g is { IsValid: true } ? GName(g) : "none")}");
                }
                Write($"A: wheel direction {d}: {string.Join(", ", list)}");
            }
        foreach (var g in Game.FindObjects<RInventoryGadget>())
            if (g is { IsValid: true } && g.Owner?.Ptr == pawn.Ptr)
                Write($"A: owned {GName(g)} {Where(pawn, g)} equipBones={g.EquipBoneName}/{g.EquipBoneName2}");
    }

    private void HangAtHip(RPawnPlayerBm pawn, RInventoryGadget gadget)
    {
        var mesh = pawn.Mesh;
        var part = gadget.Mesh;
        if (mesh is not { IsValid: true } || part is not { IsValid: true }) return;
        // 22 cm to Batman's right of the pelvis, at pelvis height (Batman's facing from the pawn's yaw)
        const string pelvis = "Bip01_Pelvis";
        var at = mesh.GetBoneLocation(new FName(pelvis), 0);
        float yaw = pawn.Rotation.Yaw * (MathF.PI / 180f);
        var right = new Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0);
        var target = at + right * 22f;
        mesh.TransformToBoneSpace(new FName(pelvis), target, pawn.Rotation, out var local, out var localRot);
        Write($"B: hang {GName(gadget)} at the right hip: before {Where(pawn, gadget)} hidden={part.HiddenGame} pelvis={At(at)} target={At(target)}");
        mesh.DetachComponent(part);
        mesh.AttachComponent(part, new FName(pelvis), local, localRot, Vector3.One);
        part.SetHidden(false);
        Write($"B: attached: {Where(pawn, gadget)} hidden={part.HiddenGame} world={At(part.GetPosition())} - can you see it at the right hip?");
    }

    private void LeftHand(RPawnPlayerBm pawn, RInventoryGadget? gadget)
    {
        var mesh = pawn.Mesh;
        if (mesh is not { IsValid: true }) return;
        foreach (var bone in new[] { "Bip01_R_Hand", "Bip01_L_Hand", "Gundummy", "Gundummy02" })
            Write($"F: bone {bone} index={mesh.MatchRefBone(new FName(bone))} parent={mesh.GetParentBone(new FName(bone))}");
        if (gadget is not { IsValid: true }) return;
        try
        {
            gadget.CalculateEquipBoneName(out var b1, out var b2, out var rot, default);
            Write($"F: {GName(gadget)} default equip bones {b1}/{b2} rotation={rot.Pitch:F0},{rot.Yaw:F0},{rot.Roll:F0}");
            gadget.CalculateEquipBoneName(out b1, out b2, out rot, new FName("Gundummy02"));
            Write($"F: {GName(gadget)} with Gundummy02: {b1}/{b2} rotation={rot.Pitch:F0},{rot.Yaw:F0},{rot.Roll:F0}");
        }
        catch (Exception e) { Write("F: CalculateEquipBoneName error " + e.Message); }
    }

    private void Finish(RPawnPlayerBm pawn)
    {
        foreach (var g in Game.FindObjects<RInventoryGadget>())
            if (g is { IsValid: true } && g.Owner?.Ptr == pawn.Ptr && g.IsGadgetAttachedToHand()) g.AttachToBelt();
        Write("=== holster probe finished ===");
        _step = -1;
        if (_done != null) _done();
    }

    private void Abort(string why)
    {
        if (_step < 0) return;
        try { if (_wheel is { IsValid: true }) _wheel.CloseWheel(); } catch { }
        try { if (_hipGadget is { IsValid: true }) _hipGadget.AttachToBelt(); } catch { }
        try { if (_equipGadget is { IsValid: true }) _equipGadget.AttachToBelt(); } catch { }
        Write($"=== holster probe stopped: {why} ===");
        _step = -1;
        if (_done != null) _done();
    }

    private int SafeCheck() { try { return _wheel?.CheckGadgetWheel() ?? -1; } catch { return -2; } }

    private static RInventoryGadget? FirstOwned(RPawnPlayerBm pawn, Func<RInventoryGadget, bool> match)
    {
        foreach (var g in Game.FindObjects<RInventoryGadget>())
            if (g is { IsValid: true } && g.Owner?.Ptr == pawn.Ptr && match(g)) return g;
        return null;
    }

    private static string Where(RPawnPlayerBm pawn, RInventoryGadget gadget)
    {
        var parts = new List<string>();
        if (pawn.Mesh is { IsValid: true } mesh)
        {
            var attachments = mesh.Attachments;
            for (int i = 0; i < attachments.Count; i++)
            {
                var a = attachments[i];
                if (a.Component is { IsValid: true } c &&
                    ((gadget.Mesh is { IsValid: true } m && m.Ptr == c.Ptr) || (gadget.Mesh2 is { IsValid: true } m2 && m2.Ptr == c.Ptr)))
                    parts.Add($"{a.BoneName}");
            }
        }
        return $"on=[{string.Join(",", parts)}]";
    }

    private static string At(Vector3 v) => $"({v.X:F0},{v.Y:F0},{v.Z:F0})";
    private static string GName(GameObject? o)
    {
        try { return o is { IsValid: true } ? o.Class?.Name.ToString() ?? "?" : "none"; } catch { return "?"; }
    }

    private static void Write(string text)
    {
        try
        {
            if (_logFailed) return;
            if (_log == null)
            {
                using var process = Process.GetCurrentProcess();
                string dir = Path.Combine(Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory, "akn");
                Directory.CreateDirectory(dir);
                _log = new StreamWriter(new FileStream(Path.Combine(dir, "gadget_holsters.log"), FileMode.Append,
                    FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                _log.WriteLine($"AKVR gadget holsters {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            }
            _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {text}");
        }
        catch { _logFailed = true; }
    }
}
