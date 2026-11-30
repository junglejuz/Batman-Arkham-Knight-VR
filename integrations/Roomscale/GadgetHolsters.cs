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

// GADGETHOLSTERS (docs/GADGET_HOLSTERS.md, build step 2): the gadget assigned to each hip holster hangs at that
// holster. The runtime owns the settings (panel: first person > Gadgets > Holsters); this script reads them every
// 250 ms through akvr_holster_config.
//
// Each holster is placed in Batman's body frame (his facing, out to his left or right, up), with the panel's
// offsets, then converted into the pelvis bone's space and attached there - from then on the gadget follows the hips
// one to one. A gadget that is in either hand is left alone; when it is put away it goes back to its holster.
// Holsters off, a gadget unassigned, or Batman not on foot: the gadget is taken off the hip and hidden again
// (the game's AttachToBelt does not detach it from the pelvis - probe, 2026-11-20).
//
// GADGETHOLSTERS steps 3-4: grabbing at a holster with either hand (decisions in docs/GADGET_HOLSTERS.md):
//   press and release the grip in the holster zone            = tap: equip that holster's gadget into this hand,
//                                                                or put it back if it is already in a hand
//   press, then move the hand out of the zone while holding   = hold-equip: the gadget stays in the hand while the
//                                                                grip is held and goes back when it is released
//   press and keep the hand in the zone for WheelMs          = wheel (logged until step 6)
// One gadget out at a time: taking one first puts any other back.
// Log: Binaries\Win64\akn\gadget_holsters.log
[Script]
public sealed unsafe class GadgetHolsters : Script
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private const string Pelvis = "Bip01_Pelvis";
    private const float UnitsPerCm = 1f;   // the probe's 22-unit hip offset sat at the hip

    private delegate* unmanaged<int*, float*, float*, byte*, byte*, int, int> _config;
    private bool _resolved, _on;
    private long _nextConfig, _nextFind;
    private int _generation = -1;
    private readonly float[][] _offset = [new float[6], new float[6]];
    private readonly string[] _assigned = ["", ""];
    private readonly Dictionary<string, RInventoryGadget> _owned = new();

    // what this script has placed at each holster, and for which settings
    private sealed class Placed { public RInventoryGadget? Gadget; public int Generation = -1; }
    private readonly Placed[] _placed = [new(), new()];

    private static StreamWriter? _log;
    private static bool _logFailed;

    // ---- steps 3-4: hand interaction ----
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GripPose
    {
        public Vector3 Position;
        public Quaternion Rotation;
        public uint Generation, CameraAnchored;
        public float Span, GripForearm, WristOffset, UnitsPerMeter;
        public Quaternion NeutralGrip;
        public uint HasNeutralGrip;
        public Vector3 ForwardGrip, CameraCenter;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ViewGripPose { public GripPose Grip; public Vector3 PawnLocation; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FingerPose { public float Grip, Index, Thumb; }

    private const float ZoneMeters = .15f;          // a hand this close to a holster is "at" it
    private const float LeaveFactor = 1.5f;         // and has left it beyond 1.5 x that
    private const float GripOn = .65f, GripOff = .45f;
    private const long WheelMs = 600;               // held at the holster this long = the wheel (step 6)

    private enum Phase { Idle, Pressed, HoldEquip, Wheel }
    private readonly struct ThrowSample { public readonly long Tick; public readonly Vector3 Local; public ThrowSample(long t, Vector3 l) { Tick = t; Local = l; } }
    private sealed class Hand
    {
        public Phase Phase;
        public int Holster = -1;
        public long PressedAt;
        public bool Gripping;
        public readonly Queue<ThrowSample> History = new();
    }
    private readonly Hand[] _hands = [new(), new()];
    private delegate* unmanaged<uint, nint, ViewGripPose*, int> _readViewGrip;
    private delegate* unmanaged<uint, FingerPose*, int> _readFingers;
    private delegate* unmanaged<byte*, int> _throwMode;
    private delegate* unmanaged<void> _throwFire;
    private const float ThrowMinSpeed = 1.5f;   // m/s (matches chest Batarang swing feel)
    private long _throwStowAt;
    // the gadget out of a holster now: which holster it belongs to and which hand holds it
    private int _outHolster = -1, _outHand = -1;
    private bool _outHoldMode;

    private bool IsThrowGadget(RInventoryGadget? gadget)
    {
        if (_throwMode == null || gadget is not { IsValid: true }) return false;
        string name = GName(gadget);
        if (name.Length == 0 || name == "?" || name == "none") return false;
        var bytes = new byte[name.Length + 1];
        for (int i = 0; i < name.Length; i++) bytes[i] = name[i] < 128 ? (byte)name[i] : (byte)'?';
        fixed (byte* p = bytes) return _throwMode(p) != 0;
    }

    private static float PeakSpeed(Queue<ThrowSample> history)
    {
        if (history.Count < 2) return 0f;
        ThrowSample prev = default;
        bool hasPrev = false;
        float peak = 0f;
        foreach (var s in history)
        {
            if (hasPrev)
            {
                float dt = (s.Tick - prev.Tick) / 1000f;
                if (dt > .005f)
                {
                    float v = Vector3.Distance(s.Local, prev.Local) / dt;
                    if (v > peak) peak = v;
                }
            }
            prev = s;
            hasPrev = true;
        }
        return peak;
    }

    private static Vector3 SwingDirection(Queue<ThrowSample> history, RPawnPlayerBm pawn)
    {
        if (history.Count >= 2)
        {
            ThrowSample first = default, last = default;
            bool hasFirst = false;
            foreach (var s in history)
            {
                if (!hasFirst) { first = s; hasFirst = true; }
                last = s;
            }
            var delta = last.Local - first.Local;
            if (delta.LengthSquared() > .0025f) return Vector3.Normalize(delta);
        }
        float yaw = pawn.Rotation.Yaw * (MathF.PI / 180f);
        return new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0f);
    }

    private void Interact(RPlayerController controller, RPawnPlayerBm pawn)
    {
        if (_readViewGrip == null || _readFingers == null) return;
        long now = Environment.TickCount64;
        // the holster gadget may have been put away by something else (vehicle, menu): forget it
        if (_outHolster >= 0 && GadgetPoseOverride.HolsterGadget == null) { _outHolster = _outHand = -1; _throwStowAt = 0; }
        if (_throwStowAt != 0 && now >= _throwStowAt)
        {
            _throwStowAt = 0;
            if (_outHolster >= 0) Stow(pawn, "thrown");
        }
        bool ghostWanted = false;
        for (int side = 0; side < 2; side++)
        {
            var hand = _hands[side];
            ViewGripPose view;
            FingerPose fingers;
            // The wheel pauses the game: hand data is stale when scripts resume, and the result must still be read.
            if (hand.Phase == Phase.Wheel)
            {
                if (WheelDone(controller, pawn, side)) { hand.Phase = Phase.Idle; hand.Gripping = false; }
                continue;
            }
            bool tracked = _readViewGrip((uint)side, pawn.Ptr, &view) == 1 && Finite(view.Grip.Position) && view.Grip.UnitsPerMeter > 0;
            bool hasGrip = _readFingers((uint)side, &fingers) == 1 && float.IsFinite(fingers.Grip);
            if (!tracked || !hasGrip)
            {
                if (hand.Phase == Phase.HoldEquip) Stow(pawn, "hand tracking lost");
                hand.Phase = Phase.Idle; hand.Gripping = false;
                continue;
            }
            bool was = hand.Gripping;
            hand.Gripping = was ? fingers.Grip > GripOff : fingers.Grip > GripOn;
            var carry = pawn.Location - view.PawnLocation;
            var at = view.Grip.Position + (carry.LengthSquared() <= 150f * 150f ? carry : Vector3.Zero);
            var local = (at - pawn.Location) / view.Grip.UnitsPerMeter;
            hand.History.Enqueue(new ThrowSample(now, local));
            while (hand.History.Count > 0 && now - hand.History.Peek().Tick > 150) hand.History.Dequeue();
            float zone = ZoneMeters * view.Grip.UnitsPerMeter;
            int near = NearestHolster(pawn, at, zone, out float distance);
            if (side == _outHand && _outHolster >= 0)
            {
                HolsterWorld(pawn, _outHolster, out var home, out _);
                bool inZone = Vector3.Distance(at, home) < zone;
                if (!inZone) _ghostArmed = true;   // the hand has left the holster since the grab
                ghostWanted |= inZone && _ghostArmed;
            }
            switch (hand.Phase)
            {
                case Phase.Idle:
                    if (!was && hand.Gripping && near >= 0)
                    {
                        hand.Phase = Phase.Pressed; hand.Holster = near; hand.PressedAt = now;
                        Write($"{SideName(side)} hand: grip at the {SideName(near)} holster ({distance / view.Grip.UnitsPerMeter * 100f:F0} cm)");
                    }
                    else if (!was && hand.Gripping && side == _outHand && _outHolster >= 0 && !_outHoldMode &&
                        IsThrowGadget(GadgetPoseOverride.HolsterGadget))
                    {
                        // Tap-equipped throwable gadget: squeezing grip in mid-air arms a swing-and-release throw.
                        hand.Phase = Phase.HoldEquip;
                        hand.Holster = _outHolster;
                        hand.PressedAt = now;
                    }
                    break;
                case Phase.Pressed:
                {
                    HolsterWorld(pawn, hand.Holster, out var holster, out _);
                    float away = Vector3.Distance(at, holster);
                    if (!hand.Gripping)
                    {
                        hand.Phase = Phase.Idle;
                        Tap(pawn, side, hand.Holster);
                    }
                    else if (away > zone * LeaveFactor)
                    {
                        hand.Phase = Phase.HoldEquip;
                        Equip(pawn, side, hand.Holster, holdMode: true);
                    }
                    else if (now - hand.PressedAt >= WheelMs)
                    {
                        hand.Phase = Phase.Wheel;
                        OpenWheel(controller, pawn, side, hand.Holster);
                    }
                    break;
                }
                case Phase.HoldEquip:
                    if (!hand.Gripping)
                    {
                        hand.Phase = Phase.Idle;
                        if (_pending is { } waiting && waiting.Side == side && waiting.Hold) { _pending = null; Write("waiting equip dropped (grip released)"); }
                        if (_outHand == side)
                        {
                            var held = GadgetPoseOverride.HolsterGadget;
                            float speed = PeakSpeed(hand.History);
                            if (IsThrowGadget(held) && speed >= ThrowMinSpeed && _throwFire != null)
                            {
                                var dir = SwingDirection(hand.History, pawn);
                                GadgetPoseOverride.SetThrowAim(at, dir, 480);
                                _throwFire();
                                Write($"throw trigger: {GName(held)} side={SideName(side)} speed={speed:F1}m/s dir=({dir.X:F2},{dir.Y:F2},{dir.Z:F2})");
                                if (_outHoldMode) _throwStowAt = now + 450;
                            }
                            else if (_outHoldMode)
                            {
                                Stow(pawn, "hold-equip released");
                            }
                        }
                    }
                    break;
                case Phase.Wheel:
                    if (WheelDone(controller, pawn, side)) hand.Phase = Phase.Idle;
                    break;
            }
        }
        ShowGhost(pawn, ghostWanted ? GadgetPoseOverride.HolsterGadget : null, _outHolster);
    }

    // ---- step 7: the blue stow marker ----
    // A script-built mesh copy crashed the render thread, and the gadget's detective-mode x-ray mesh does not render
    // outside detective mode (both 2026-11-20). The runtime draws a blue ring at the holster instead (xr.cpp
    // GADGETSTOW), at true depth, while the holding hand is back over its holster after having left it.
    private delegate* unmanaged<int, void> _gadgetHand;
    private delegate* unmanaged<float, float, float, int, void> _stowMarker;
    private delegate* unmanaged<int*, int*, int*, void> _padDiag;
    private bool _ghostArmed, _stowShown;

    private void ShowGhost(RPawnPlayerBm pawn, RInventoryGadget? gadget, int holster)
    {
        if (_stowMarker == null) return;
        if (gadget == null || holster < 0) { HideGhost(); return; }
        HolsterWorld(pawn, holster, out var location, out _);
        _stowMarker(location.X, location.Y, location.Z, 1);
        if (!_stowShown) Write($"stow marker on at the {SideName(holster)} holster for {GName(gadget)}");
        _stowShown = true;
    }

    // GADGETFIRE2 diagnostics: what the virtual pad sends on LT / RT and which gadget hand it applied, next to the
    // game's own aim flag - logged whenever any of them changes.
    private string _lastPad = "";
    private void LogPad(RPlayerController controller)
    {
        if (_padDiag == null) return;
        int lt = 0, rt = 0, hand = -1;
        _padDiag(&lt, &rt, &hand);
        string state = $"LT={(lt > 30 ? "on" : "off")} RT={(rt > 30 ? "on" : "off")} gadgetHand={hand} " +
            $"aimPressed={controller.bAimGadgetPressed} batarangAim={controller.bAimingWithBatarang} current={GName(controller.GetCurrentGadget())}";
        if (state == _lastPad) return;
        _lastPad = state;
        Write("pad " + state);
    }

    // ---- step 6: the gadget wheel from a holster ----
    private delegate* unmanaged<int, void> _wheelRequest;
    private delegate* unmanaged<int> _wheelState;
    private delegate* unmanaged<void> _wheelClear;
    private delegate* unmanaged<int, byte*, void> _assign;
    private int _wheelHolster = -1;
    private long _wheelAt;

    private void OpenWheel(RPlayerController controller, RPawnPlayerBm pawn, int side, int holster)
    {
        if (_wheelRequest == null || _wheelState == null) { Write("wheel: runtime lacks the wheel exports"); return; }
        if (_outHolster >= 0) Stow(pawn, "wheel");
        _wheelHolster = holster;
        _wheelAt = Environment.TickCount64;
        _wheelRequest(side);
        Write($"{SideName(side)} hand: wheel for the {SideName(holster)} holster (current {GName(controller.GetCurrentGadget())}) - pick with this hand's stick, release the grip");
    }

    // The runtime held D-pad Down until the grip was released; the game has selected and closed the wheel. Assign the
    // chosen gadget to the holster (the runtime applies the swap rule) and equip it into this hand.
    private bool WheelDone(RPlayerController controller, RPawnPlayerBm pawn, int side)
    {
        int state = _wheelState != null ? _wheelState() : 0;
        if ((state == 1 || state == 3) && Environment.TickCount64 - _wheelAt < 35000) return false;   // 3 = confirming with A
        if (_wheelClear != null) _wheelClear();
        int holster = _wheelHolster;
        _wheelHolster = -1;
        if (state != 2 || holster < 0) { Write($"{SideName(side)} hand: wheel ended without a choice (state {state})"); return true; }
        var chosen = controller.GetCurrentGadget();
        if (chosen is not { IsValid: true }) { Write("wheel: no gadget selected"); return true; }
        string name = GName(chosen);
        if (_assign != null)
        {
            var bytes = new byte[name.Length + 1];
            for (int i = 0; i < name.Length; i++) bytes[i] = name[i] < 128 ? (byte)name[i] : (byte)'?';
            fixed (byte* b = bytes) _assign(holster, b);
        }
        string before = $"left={_assigned[0]} right={_assigned[1]}";
        _nextConfig = 0;
        ReadConfig();   // the runtime's assignment (with the swap) now
        _owned[name] = chosen;
        Write($"{SideName(side)} hand: wheel chose {name} for the {SideName(holster)} holster ({before} -> left={_assigned[0]} right={_assigned[1]})");
        Equip(pawn, side, holster, holdMode: false);
        return true;
    }

    // ---- step 5: easing between the holster and the hand ----
    private const long EaseMs = 250;
    private sealed class Ease { public RInventoryGadget? Gadget; public bool ToHand; public int Hand, Holster; public long Start; }
    private readonly Ease _ease = new();
    private void StartEase(RInventoryGadget gadget, bool toHand, int hand, int holster)
    {
        _ease.Gadget = gadget; _ease.ToHand = toHand; _ease.Hand = hand; _ease.Holster = holster;
        _ease.Start = Environment.TickCount64;
    }

    private bool Easing(RInventoryGadget gadget) =>
        _ease.Gadget is { IsValid: true } g && g.Ptr == gadget.Ptr && Environment.TickCount64 - _ease.Start <= EaseMs + 400;

    private void ApplyEase(RPawnPlayerBm pawn)
    {
        if (_ease.Gadget is not { IsValid: true } gadget || pawn.Mesh is not { IsValid: true } mesh || gadget.Mesh is not { IsValid: true } part)
        { _ease.Gadget = null; return; }
        long elapsed = Environment.TickCount64 - _ease.Start;
        if (!GadgetPoseOverride.HandPose(gadget, _ease.Hand, out string handBone, out var t, out var q)) { _ease.Gadget = null; return; }
        HolsterWorld(pawn, _ease.Holster, out var holsterAt, out var holsterRot);
        if (_ease.ToHand)
        {
            // wait (up to 400 ms) for the gadget to be in the hand natively, so the game's equip state is right
            if (!InHand(pawn, gadget)) { if (elapsed > 400) _ease.Gadget = null; return; }
            float e = Smooth(elapsed / (float)EaseMs);
            mesh.TransformToBoneSpace(new FName(handBone), holsterAt, holsterRot, out var fromL, out var fromR);
            var l = Vector3.Lerp(fromL, t, e);
            var r = Quaternion.Slerp(GadgetPoseOverride.FromRotator(fromR), q, e);
            Attach(mesh, part, handBone, l, GadgetPoseOverride.ToRotator(r));
        }
        else
        {
            float e = Smooth(elapsed / (float)EaseMs);
            mesh.TransformFromBoneSpace(new FName(handBone), t, GadgetPoseOverride.ToRotator(q), out var handAt, out var handRot);
            mesh.TransformToBoneSpace(new FName(Pelvis), handAt, handRot, out var fromL, out var fromR);
            mesh.TransformToBoneSpace(new FName(Pelvis), holsterAt, holsterRot, out var toL, out var toR);
            var l = Vector3.Lerp(fromL, toL, e);
            var r = Quaternion.Slerp(GadgetPoseOverride.FromRotator(fromR), GadgetPoseOverride.FromRotator(toR), e);
            Attach(mesh, part, Pelvis, l, GadgetPoseOverride.ToRotator(r));
            part.SetHidden(false);
            if (elapsed >= EaseMs)
            {
                _placed[_ease.Holster].Gadget = gadget;
                _placed[_ease.Holster].Generation = -1;   // the placement loop sets the exact holster pose next tick
            }
        }
        if (elapsed >= EaseMs) _ease.Gadget = null;
    }

    private static void Attach(SkeletalMeshComponent mesh, ActorComponent part, string bone, Vector3 location, Rotator rotation)
    {
        mesh.DetachComponent(part);
        mesh.AttachComponent(part, new FName(bone), location, rotation, Vector3.One);
    }

    private static float Smooth(float u)
    {
        u = Math.Clamp(u, 0f, 1f);
        return u * u * (3f - 2f * u);
    }

    private int NearestHolster(RPawnPlayerBm pawn, Vector3 at, float zone, out float distance)
    {
        int best = -1;
        distance = float.MaxValue;
        for (int s = 0; s < 2; s++)
        {
            HolsterWorld(pawn, s, out var holster, out _);
            float d = Vector3.Distance(at, holster);
            if (d < zone && d < distance) { distance = d; best = s; }
        }
        return best;
    }

    private void Tap(RPawnPlayerBm pawn, int side, int holster)
    {
        // the gadget of this holster is out (in either hand): put it back
        if (_outHolster == holster) { Stow(pawn, $"tap at the {SideName(holster)} holster"); return; }
        Equip(pawn, side, holster, holdMode: false);
    }

    private void Equip(RPawnPlayerBm pawn, int side, int holster, bool holdMode)
    {
        if (_assigned[holster].Length == 0)
        {
            Write($"{SideName(side)} hand: the {SideName(holster)} holster is empty (assign with the wheel in step 6, or the panel)");
            return;
        }
        var gadget = Owned(pawn, _assigned[holster]);
        if (gadget is not { IsValid: true })
        {
            Write($"{SideName(side)} hand: {_assigned[holster]} not found in the inventory");
            return;
        }
        if (_outHolster >= 0 && _outHolster != holster) Stow(pawn, "one gadget at a time");
        if (Busy(pawn, out string busy))
        {   // GADGETSTOWQUIET: never take a gadget while the last one still aims or fires (crash, 2026-11-21)
            if (_pending == null) Write($"{SideName(side)} hand: waiting for {busy} to finish before taking {GName(gadget)}");
            _pending = (side, holster, holdMode, _pending?.Until ?? Environment.TickCount64 + 1500);
            Deactivate(pawn, null, "before the next gadget");
            return;
        }
        _pending = null;
        string className = GName(gadget);
        int stage = CrashStage(className);
        if (stage >= 5)
        {
            Write($"{SideName(side)} hand: {className} is not taken from holsters - it crashed the game at every safe stage"
                + " (delete akn\\holster_crash_strikes.txt to start over)");
            return;
        }
        ArmEquipGuard(className);
        if (stage >= 2 && pawn.Mesh is { IsValid: true } hipMesh)
        {   // CRASHHUNT stage 2: the game equips from where it believes the gadget is, not from our hip attachment
            foreach (var part in new[] { gadget.Mesh, gadget.Mesh2 })
                if (part is { IsValid: true } && OnBone(hipMesh, part, Pelvis)) hipMesh.DetachComponent(part);
        }
        GadgetPoseOverride.HolsterSafeStage = stage;
        GadgetPoseOverride.HolsterHold(pawn, gadget, side);
        if (stage == 0) StartEase(gadget, toHand: true, side, holster);
        if (stage > 0) Write($"{className}: crash-guard stage {stage} ({StageText(stage)})");
        _outHolster = holster; _outHand = side; _outHoldMode = holdMode;
        _ghostArmed = false;
        Write($"{SideName(side)} hand: {GName(gadget)} from the {SideName(holster)} holster ({(holdMode ? "hold-equip" : "tap")})");
    }

    // BATARANGCHEST (BatarangHandThrow): the Batarang drawn at the chest takes the shared hand hold
    // (GadgetPoseOverride.HolsterHold). Send a holster gadget home first, so this script never keeps a stale
    // "out" state and later releases the Batarang as if it were its own.
    private static GadgetHolsters? s_instance;
    internal static bool HasDrawnGadget => s_instance is { _outHolster: >= 0 };
    internal static void StowForOther(string why)
    {
        if (s_instance is not { } holsters || holsters._outHolster < 0) return;
        var pawn = Game.GetPlayerController(0) is { IsValid: true } pc ? pc.Pawn as RPawnPlayerBm : null;
        holsters.Stow(pawn is { IsValid: true } ? pawn : null, why, deactivate: false);
    }

    // CRASHFIX2: holster equip crash guard. akn\holster_equip_pending names the gadget being taken from a holster
    // until 3 s later; found at start, that gadget goes into akn\holster_unsafe.txt and is refused from holsters.
    private static string AknPath(string file)
    {
        using var process = Process.GetCurrentProcess();
        return Path.Combine(Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory, "akn", file);
    }
    // CRASHHUNT (2026-11-21): each crash while a gadget comes out of a holster is a strike for that gadget; each strike
    // removes one more of the things the holster equip adds, to find the one the game cannot take:
    //   stage 0  normal: hung at the hip, eased into the hand, re-attached to the hand bone at its recorded offset
    //   stage 1  no easing and no hand-bone re-attach (the game's own equip only)
    //   stage 2  also detached from the hip just before the game's equip
    //   stage 3  also aimed with the controller ray - the gadget model's position and rotation are never read
    //            (every Smoke Bomb crash ended where its model-based barrel ray was built)
    //   stage 4  also not hung at the hip (equipped from where the game keeps it)
    //   stage 5  refused from holsters
    // Strikes live in akn\holster_crash_strikes.txt ("Class count"); the older holster_unsafe.txt counts as one strike.
    private Dictionary<string, int>? _strikes;
    private long _guardClearAt;
    private static string StageText(int stage) => stage switch
    {
        0 => "normal", 1 => "no easing, no hand-bone re-attach", 2 => "also detached from the hip before equipping",
        3 => "also aimed with the controller ray, the gadget model not read", 4 => "also not hung at the hip", _ => "refused",
    };
    internal int CrashStage(string className)
    {
        if (_strikes == null)
        {
            _strikes = new Dictionary<string, int>();
            try
            {
                string pending = AknPath("holster_equip_pending"), file = AknPath("holster_crash_strikes.txt"), legacy = AknPath("holster_unsafe.txt");
                if (File.Exists(file))
                    foreach (var line in File.ReadAllLines(file))
                    {
                        var parts = line.Trim().Split(' ');
                        if (parts.Length == 2 && int.TryParse(parts[1], out int n)) _strikes[parts[0]] = n;
                    }
                if (File.Exists(legacy))
                {
                    foreach (var line in File.ReadAllLines(legacy))
                        if (line.Trim().Length > 0 && !_strikes.ContainsKey(line.Trim())) _strikes[line.Trim()] = 1;
                    File.Move(legacy, legacy + ".migrated", true);
                }
                if (File.Exists(pending))
                {
                    string crashed = File.ReadAllText(pending).Trim();
                    File.Delete(pending);
                    if (crashed.Length > 0)
                    {
                        _strikes[crashed] = (_strikes.TryGetValue(crashed, out int n) ? n : 0) + 1;
                        Write($"crash guard: the game crashed while {crashed} was coming out of a holster - strike {_strikes[crashed]}, " +
                            $"next time stage {Math.Min(_strikes[crashed], 5)} ({StageText(Math.Min(_strikes[crashed], 5))})");
                    }
                }
                var lines = new List<string>();
                foreach (var (name, n) in _strikes) lines.Add($"{name} {n}");
                File.WriteAllLines(file, lines);
                if (_strikes.Count > 0) Write("crash strikes: " + string.Join(", ", lines));
            }
            catch (Exception e) { Write("crash guard error: " + e.Message); }
        }
        return Math.Min(_strikes.TryGetValue(className, out int strikes) ? strikes : 0, 5);
    }
    private void ArmEquipGuard(string className)
    {
        try { File.WriteAllText(AknPath("holster_equip_pending"), className); _guardClearAt = Environment.TickCount64 + 3000; }
        catch { }
    }
    private void ClearEquipGuard()
    {
        if (_guardClearAt == 0 || Environment.TickCount64 < _guardClearAt) return;
        CancelEquipGuard();
    }
    private void CancelEquipGuard()
    {
        _guardClearAt = 0;
        try { File.Delete(AknPath("holster_equip_pending")); } catch { }
    }

    private void Stow(RPawnPlayerBm? pawn, string why, bool deactivate = true)
    {
        if (_outHolster < 0) return;
        if (pawn != null && GadgetPoseOverride.HolsterGadget is { IsValid: true } outGadget && _outHand >= 0)
        {
            // GADGETCANCEL (2026-11-20: some gadgets stayed active after being put back - hacking, remote Batarang,
            // charge-ups): end the gadget's own mode before it goes back to the holster
            try { outGadget.CancelGadget(); } catch (Exception e) { Write("cancel error: " + e.Message); }
            if (CrashStage(GName(outGadget)) == 0) StartEase(outGadget, toHand: false, _outHand, _outHolster);   // CRASHHUNT
        }
        GadgetPoseOverride.HolsterRelease(why);
        if (pawn != null && deactivate) Deactivate(pawn, GadgetPoseOverride.LastHolsterGadget, why);   // not for the chest Batarang taking over
        Write($"{SideName(_outHolster)} holster: gadget back ({why})");
        _outHolster = _outHand = -1;
        _outHoldMode = false;
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // GADGETSTOWQUIET (2026-11-21): a stowed gadget stayed the game's current gadget, so the next LT aimed it again
    // (Smoke Bomb trajectory left on while walking) and grabbing the other holster then crashed. Putting a gadget back
    // now ends it fully: the game's own gadget cancel, the triggers sent released until let go, and the selection
    // moved off it to the Batarang (the game's default), so a plain LT is the normal Batarang again.
    private (int Side, int Holster, bool Hold, long Until)? _pending;
    private delegate* unmanaged<void> _stowed;
    private void Deactivate(RPawnPlayerBm pawn, RInventoryGadget? stowed, string why)
    {
        if (_stowed != null) _stowed();
        var controller = pawn.Controller as RPlayerController;
        try { controller?.CancelGadget(); } catch (Exception e) { Write("controller cancel error: " + e.Message); }
        try
        {
            if (pawn.InvManager is RInventoryManager inv && inv.CurrentGadget is { IsValid: true } current)
            {
                if (current.bAiming || current.IsFiring()) current.CancelGadget();
                // LEFTUSE (2026-11-21): TryToSelectBatarang also told the controller, which equipped the Batarang in the
                // right hand right after a stow; the selection now changes silently (no controller notify).
                if (stowed is { IsValid: true } && current.Ptr == stowed.Ptr && !GName(current).Contains("Batarang") &&
                    Owned(pawn, "RBatarangBm") is { IsValid: true } batarang)
                    inv.SetCurrentGadget(batarang, false);
                Write($"deactivated ({why}): was {GName(current)} aiming={current.bAiming} -> current " +
                    $"{(inv.CurrentGadget is { IsValid: true } now ? GName(now) : "none")} aimPressed={controller?.bAimGadgetPressed}");
            }
        }
        catch (Exception e) { Write("deactivate error: " + e.Message); }
    }
    private static bool Busy(RPawnPlayerBm pawn, out string what)
    {
        what = "";
        try
        {
            if (pawn.Controller is RPlayerController controller && controller.bAimGadgetPressed) { what = "the aim button"; return true; }
            if (pawn.InvManager is RInventoryManager inv && inv.CurrentGadget is { IsValid: true } current &&
                (current.bAiming || current.IsFiring()))
            { what = GName(current); return true; }
        }
        catch { }
        return false;
    }

    public override void OnEnterMenu() { CancelEquipGuard(); ReleaseAll("menu"); }
    public override void OnEnterGame() { CancelEquipGuard(); ReleaseAll("enter game"); _owned.Clear(); }
    public override void OnUnload() { CancelEquipGuard(); ReleaseAll("unload"); try { _log?.Dispose(); } catch { } _log = null; }

    public override void OnTick()
    {
        s_instance = this;
        try
        {
            if (!_resolved) Resolve();
            if (_config == null) return;
            ReadConfig();
            var controller = Game.GetPlayerController(0);
            var pawn = controller is { IsValid: true } ? controller.Pawn as RPawnPlayerBm : null;
            bool onFoot = _on && controller is { IsValid: true, bCinematicMode: false } &&
                pawn is { IsValid: true, Health: > 0, DrivenVehicle: null } && pawn.Mesh is { IsValid: true };
            for (int side = 0; side < 2; side++)
            {
                RInventoryGadget? want = onFoot && _assigned[side].Length > 0 ? Owned(pawn!, _assigned[side]) : null;
                var placed = _placed[side];
                // a different gadget (or none) now belongs here: take the old one off the hip
                if (placed.Gadget is { IsValid: true } old && (want == null || old.Ptr != want.Ptr))
                    TakeOff(pawn, old, side, want == null ? "holster cleared or not on foot" : "reassigned");
                if (placed.Gadget is not { IsValid: true }) placed.Gadget = null;
                if (want == null) continue;
                if (Easing(want)) continue;   // step 5 moves it
                // out of a holster now (the game's equip may not have run yet): never hang it back on the hip
                if (GadgetPoseOverride.HolsterGadget is { } outNow && outNow.Ptr == want.Ptr) { placed.Gadget = want; placed.Generation = -1; continue; }
                if (InHand(pawn!, want)) { placed.Gadget = want; placed.Generation = -1; continue; }   // re-placed when put away
                if (placed.Gadget?.Ptr == want.Ptr && placed.Generation == _generation && OnPelvis(pawn!, want)) continue;
                if (CrashStage(GName(want)) >= 4)
                {   // CRASHHUNT stage 4: this gadget stays where the game keeps it
                    if (OnPelvis(pawn!, want)) TakeOff(pawn, want, side, "crash-guard stage 4");
                    placed.Gadget = want; placed.Generation = _generation;
                    continue;
                }
                PutOn(pawn!, want, side);
                placed.Gadget = want;
                placed.Generation = _generation;
            }
            if (_gadgetHand != null) _gadgetHand(onFoot && _outHolster >= 0 && GadgetPoseOverride.HolsterGadget != null ? _outHand : -1);
            ClearEquipGuard();
            if (onFoot) { ApplyEase(pawn!); LogPad(controller!); }
            if (onFoot && _pending is { } waiting)
            {
                if (Environment.TickCount64 > waiting.Until) { _pending = null; Write("waiting equip dropped (the last gadget stayed busy 1.5 s)"); }
                else if (!Busy(pawn!, out _)) Equip(pawn!, waiting.Side, waiting.Holster, waiting.Hold);
            }
            if (!onFoot) _pending = null;
            if (onFoot) Interact(controller!, pawn!);
            else { HideGhost(); if (_outHolster >= 0) Stow(pawn, "not on foot"); }
        }
        catch (Exception e)
        {
            Write("holster error: " + e.Message);
            ReleaseAll("error");
        }
    }

    private void Resolve()
    {
        _resolved = true;
        var runtime = GetModuleHandleW("dinput8Hooked.dll");
        if (runtime == IntPtr.Zero) runtime = GetModuleHandleW("dinput8.dll");
        if (runtime != IntPtr.Zero)
        {
            _config = (delegate* unmanaged<int*, float*, float*, byte*, byte*, int, int>)GetProcAddress(runtime, "akvr_holster_config");
            if (sizeof(ViewGripPose) == 108)
                _readViewGrip = (delegate* unmanaged<uint, nint, ViewGripPose*, int>)GetProcAddress(runtime, "akvr_arm_ik_read_calibrated_grip_v4");
            _readFingers = (delegate* unmanaged<uint, FingerPose*, int>)GetProcAddress(runtime, "akvr_read_hand_gesture");
            _wheelRequest = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_gadget_wheel_request");
            _wheelState = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_gadget_wheel_state");
            _wheelClear = (delegate* unmanaged<void>)GetProcAddress(runtime, "akvr_gadget_wheel_clear");
            _assign = (delegate* unmanaged<int, byte*, void>)GetProcAddress(runtime, "akvr_holster_assign");
            _gadgetHand = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_gadget_hand_hold");
            _stowMarker = (delegate* unmanaged<float, float, float, int, void>)GetProcAddress(runtime, "akvr_gadget_stow_marker");
            _padDiag = (delegate* unmanaged<int*, int*, int*, void>)GetProcAddress(runtime, "akvr_gadget_pad_diag");
            _stowed = (delegate* unmanaged<void>)GetProcAddress(runtime, "akvr_gadget_stowed");
            _throwMode = (delegate* unmanaged<byte*, int>)GetProcAddress(runtime, "akvr_gadget_throw_mode");
            _throwFire = (delegate* unmanaged<void>)GetProcAddress(runtime, "akvr_gadget_throw_fire");
        }
        Write($"wheel: request={_wheelRequest != null} state={_wheelState != null} assign={_assign != null}");
        Write($"hand input: viewGrip={_readViewGrip != null} fingers={_readFingers != null}");
        Write(_config != null ? "holsters ready" : "holsters off: runtime lacks akvr_holster_config");
    }

    private void ReadConfig()
    {
        long now = Environment.TickCount64;
        if (now < _nextConfig) return;
        _nextConfig = now + 250;
        int on = 0;
        float* left = stackalloc float[6];
        float* right = stackalloc float[6];
        byte* leftName = stackalloc byte[96];
        byte* rightName = stackalloc byte[96];
        int generation = _config(&on, left, right, leftName, rightName, 96);
        if (generation == _generation) return;
        _generation = generation;
        _on = on != 0;
        for (int i = 0; i < 6; i++) { _offset[0][i] = left[i]; _offset[1][i] = right[i]; }
        _assigned[0] = Marshal.PtrToStringAnsi((nint)leftName) ?? "";
        _assigned[1] = Marshal.PtrToStringAnsi((nint)rightName) ?? "";
        Write($"settings: on={_on} left={_assigned[0]} ({Text(_offset[0])}) right={_assigned[1]} ({Text(_offset[1])})");
    }

    private RInventoryGadget? Owned(RPawnPlayerBm pawn, string className)
    {
        if (_owned.TryGetValue(className, out var known) && known is { IsValid: true } && known.Owner?.Ptr == pawn.Ptr) return known;
        long now = Environment.TickCount64;
        if (now < _nextFind) return null;
        _nextFind = now + 2000;
        _owned.Clear();
        foreach (var g in Game.FindObjects<RInventoryGadget>())
            if (g is { IsValid: true } && g.Owner?.Ptr == pawn.Ptr) _owned[GName(g)] = g;
        return _owned.TryGetValue(className, out var found) ? found : null;
    }

    // The holster's transform in the world: Batman's facing, then out to his side, up, and the panel rotation
    // (yaw and roll mirrored for the left side so both holsters are set the same way).
    private void HolsterWorld(RPawnPlayerBm pawn, int side, out Vector3 location, out Rotator rotation)
    {
        var o = _offset[side];
        float sign = side == 0 ? -1f : 1f;
        var mesh = pawn.Mesh!;
        var pelvis = mesh.GetBoneLocation(new FName(Pelvis), 0);
        float yawDeg = pawn.Rotation.Yaw, yaw = yawDeg * (MathF.PI / 180f);
        var forward = new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0);
        var right = new Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0);
        location = pelvis + (forward * o[0] + right * (sign * o[1]) + Vector3.UnitZ * o[2]) * UnitsPerCm;
        rotation = new Rotator(o[3], yawDeg + sign * o[4], sign * o[5]);
    }

    private void PutOn(RPawnPlayerBm pawn, RInventoryGadget gadget, int side)
    {
        var mesh = pawn.Mesh!;
        HolsterWorld(pawn, side, out var location, out var rotation);
        mesh.TransformToBoneSpace(new FName(Pelvis), location, rotation, out var local, out var localRot);
        int parts = 0;
        foreach (var part in new[] { gadget.Mesh, gadget.Mesh2 })
        {
            if (part is not { IsValid: true }) continue;
            mesh.DetachComponent(part);
            mesh.AttachComponent(part, new FName(Pelvis), local, localRot, Vector3.One);
            part.SetHidden(false);
            ++parts;
        }
        Write($"{SideName(side)} holster: {GName(gadget)} at the hip (parts={parts}) offset ({Text(_offset[side])})");
    }

    private void TakeOff(RPawnPlayerBm? pawn, RInventoryGadget gadget, int side, string why)
    {
        _placed[side].Gadget = null;
        _placed[side].Generation = -1;
        try
        {
            if (pawn?.Mesh is { IsValid: true } mesh && !InHand(pawn, gadget))
            {
                foreach (var part in new[] { gadget.Mesh, gadget.Mesh2 })
                {
                    if (part is not { IsValid: true }) continue;
                    if (OnBone(mesh, part, Pelvis)) mesh.DetachComponent(part);
                    part.SetHidden(true);
                }
                gadget.AttachToBelt();
            }
            Write($"{SideName(side)} holster: {GName(gadget)} taken off the hip ({why})");
        }
        catch (Exception e) { Write("take off error: " + e.Message); }
    }

    private void HideGhost()
    {
        if (_stowShown && _stowMarker != null) _stowMarker(0, 0, 0, 0);
        if (_stowShown) Write("stow marker off");
        _stowShown = false;
    }

    private void ReleaseAll(string why)
    {
        HideGhost();
        for (int side = 0; side < 2; side++)
            if (_placed[side].Gadget is { IsValid: true } g)
            {
                RPawnPlayerBm? pawn = null;
                try { pawn = Game.GetPlayerController(0)?.Pawn as RPawnPlayerBm; } catch { }
                TakeOff(pawn, g, side, why);
            }
    }

    // In either hand: the game says so, or a part hangs on a hand or weapon bone (our own re-attach goes to the hand).
    private static bool InHand(RPawnPlayerBm pawn, RInventoryGadget gadget)
    {
        try { if (gadget.IsGadgetAttachedToHand()) return true; } catch { }
        if (pawn.Mesh is not { IsValid: true } mesh) return false;
        var attachments = mesh.Attachments;
        for (int i = 0; i < attachments.Count; i++)
        {
            var a = attachments[i];
            if (a.Component is not { IsValid: true } c || !IsPart(gadget, c)) continue;
            string bone = a.BoneName.ToString();
            if (bone.EndsWith("_Hand", StringComparison.OrdinalIgnoreCase) || bone.StartsWith("Gundummy", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool OnPelvis(RPawnPlayerBm pawn, RInventoryGadget gadget) =>
        pawn.Mesh is { IsValid: true } mesh && gadget.Mesh is { IsValid: true } part && OnBone(mesh, part, Pelvis);

    private static bool OnBone(SkeletalMeshComponent mesh, ActorComponent part, string bone)
    {
        var attachments = mesh.Attachments;
        for (int i = 0; i < attachments.Count; i++)
            if (attachments[i].Component is { IsValid: true } c && c.Ptr == part.Ptr)
                return attachments[i].BoneName.ToString() == bone;
        return false;
    }

    private static bool IsPart(RInventoryGadget gadget, ActorComponent c) =>
        (gadget.Mesh is { IsValid: true } m && m.Ptr == c.Ptr) || (gadget.Mesh2 is { IsValid: true } m2 && m2.Ptr == c.Ptr);

    private static string SideName(int side) => side == 0 ? "left" : "right";
    private static string Text(float[] o) => $"{o[0]:F1},{o[1]:F1},{o[2]:F1} / {o[3]:F0},{o[4]:F0},{o[5]:F0}";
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
            }
            _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [holsters] {text}");
        }
        catch { _logFailed = true; }
    }
}
