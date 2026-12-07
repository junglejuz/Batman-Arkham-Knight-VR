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
    private const string SmokeClass = "RSmokeBombBm";
    private const int SmokeHolster = 2;
    private Vector3 _smokeOffset = new(.5f, 0, 7f);
    private static readonly FName[] ForearmBones = [new("Bip01_L_Forearm"), new("Bip01_R_Forearm")];
    private static readonly FName[] WristBones = [new("Bip01_L_Hand"), new("Bip01_R_Hand")];
    private static readonly FName[] SmokePalmBones = [new("Bip01_L_Finger2"), new("Bip01_R_Finger2")];
    private static readonly FName[] SmokeIndexMiddle = [new("Bip01_L_Finger11"), new("Bip01_R_Finger11")];
    private static readonly FName[] SmokeIndexDistal = [new("Bip01_L_Finger12"), new("Bip01_R_Finger12")];
    private static readonly FName[] SmokeThumbMiddle = [new("Bip01_L_Finger01"), new("Bip01_R_Finger01")];
    private static readonly FName[] SmokeThumbDistal = [new("Bip01_L_Finger02"), new("Bip01_R_Finger02")];
    private delegate* unmanaged<int> _remoteHold;
    private delegate* unmanaged<float*, void> _readSmokeOffset;
    private delegate* unmanaged<int> _smokePreviewActive;
    private delegate* unmanaged<float> _readSmokeGlow;
    private delegate* unmanaged<float*, void> _readSmokeHeld;
    private SkeletalMeshComponent? _heldSmoke, _heldSmokeParent;
    private RPawnPlayer? _heldSmokePawn;
    private bool _searchedSmokeAsset;
    private SkeletalMesh? _smokeAsset;
    private Vector4 _appliedSmokeTransform;
    private Vector4 _smokeTransform = new(7f, 0f, 2f, 1f);
    private int _smokeVisualHand = -1;
    private long _smokeVisualStarted;
    private bool _smokeReturning, _smokeConsumed;
    private float _smokeReturnGrip = 1f;
    private const long SmokeEaseMs = 180;
    private static readonly byte[] SmokeClassBytes = "RSmokeBombBm\0"u8.ToArray();
    private readonly SkeletalMeshComponent?[] _forearmPellet = new SkeletalMeshComponent?[2];
    private readonly Vector3[] _forearmPelletOffset = new Vector3[2];
    private readonly float[] _forearmPelletScale = new float[2];
    private readonly bool[] _forearmPelletVisible = new bool[2];
    private RPawnPlayer? _forearmPelletPawn;
    private SkeletalMeshComponent? _forearmPelletParent;
    private delegate* unmanaged<int> _driveActive;
    private nint _compactWheel;
    private delegate* unmanaged<int> _wheelVrLayout;
    private delegate* unmanaged<int, void> _radialWheelSet;
    private const float UnitsPerCm = 1f;   // the probe's 22-unit hip offset sat at the hip

    private delegate* unmanaged<int*, float*, float*, byte*, byte*, int, int> _config;
    private bool _resolved, _on;
    private long _nextConfig, _nextFind, _nextAssignment;
    private RPawnPlayer? _assignmentPawn;
    private readonly string[] _configured = ["", ""];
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
    private const long SmokeTapMs = 260;

    private enum Phase { Idle, Pressed, HoldEquip, Wheel }
    private readonly struct ThrowSample { public readonly long Tick; public readonly Vector3 Local; public ThrowSample(long t, Vector3 l) { Tick = t; Local = l; } }
    private sealed class Hand
    {
        public Phase Phase;
        public int Holster = -1;
        public long PressedAt;
        public bool Gripping;
        public bool DirectSmokeGrab;
        public readonly Queue<ThrowSample> History = new();
        public readonly Queue<ThrowSample> ClosedGripHistory = new();
    }
    private readonly Hand[] _hands = [new(), new()];
    private delegate* unmanaged<uint, nint, ViewGripPose*, int> _readViewGrip;
    private delegate* unmanaged<uint, FingerPose*, int> _readFingers;
    private delegate* unmanaged<byte*, int> _throwMode;
    private delegate* unmanaged<void> _throwFire;
    private const float ThrowMinSpeed = 1.5f;   // m/s (matches chest Batarang swing feel)
    private const float SmokeThrowFullGrip = .90f, SmokeThrowTravel = .08f;
    private const long ThrowSampleWindowMs = 150;
    private long _throwStowAt;
    private long _smokeLaunchPendingUntil;
    private long _smokePrimeStarted, _smokeFireAt;
    private const long SmokeAimLeadMs = 300, ThrowPulseTimeoutMs = 480;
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

    private static Vector3 SwingDirection(Queue<ThrowSample> history, RPawnPlayer pawn)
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

    private void Interact(RPlayerController controller, RPawnPlayer pawn, bool smokePreview)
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
        bool smokeOwned = Owned(pawn, SmokeClass) is { IsValid: true };
        uint smokeMask = smokePreview ? 3u : 0u;
        for (int side = 0; side < 2; side++)
        {
            var hand = _hands[side];
            ViewGripPose view;
            FingerPose fingers;
            // The opening hand owns this gesture until release or interruption.
            if (hand.Phase == Phase.Wheel)
            {
                if (WheelDone(controller, pawn, side)) { hand.Phase = Phase.Idle; }
                continue;
            }
            bool tracked = _readViewGrip((uint)side, pawn.Ptr, &view) == 1 && Finite(view.Grip.Position) && view.Grip.UnitsPerMeter > 0;
            bool hasGrip = _readFingers((uint)side, &fingers) == 1 && float.IsFinite(fingers.Grip);
            if (!tracked || !hasGrip)
            {
                if (hand.Phase == Phase.HoldEquip) Stow(pawn, "hand tracking lost");
                hand.Phase = Phase.Idle; hand.Gripping = false;
                hand.ClosedGripHistory.Clear();
                if (side == _outHand) _smokePrimeStarted = 0;
                continue;
            }
            bool was = hand.Gripping;
            hand.Gripping = was ? fingers.Grip > GripOff : fingers.Grip > GripOn;
            if (!was && hand.Gripping) hand.ClosedGripHistory.Clear();
            var carry = pawn.Location - view.PawnLocation;
            var at = view.Grip.Position + (carry.LengthSquared() <= 150f * 150f ? carry : Vector3.Zero);
            var local = (at - pawn.Location) / view.Grip.UnitsPerMeter;
            hand.History.Enqueue(new ThrowSample(now, local));
            while (hand.History.Count > 0 && now - hand.History.Peek().Tick > ThrowSampleWindowMs) hand.History.Dequeue();
            if (hand.Phase == Phase.HoldEquip && _outHolster == SmokeHolster &&
                _outHand == side && fingers.Grip >= SmokeThrowFullGrip)
            {
                hand.ClosedGripHistory.Enqueue(new ThrowSample(now, local));
                if (_smokePrimeStarted == 0) _smokePrimeStarted = now;
            }
            while (hand.ClosedGripHistory.Count > 0 && now - hand.ClosedGripHistory.Peek().Tick > ThrowSampleWindowMs)
                hand.ClosedGripHistory.Dequeue();
            float zone = ZoneMeters * view.Grip.UnitsPerMeter;
            float distance = float.MaxValue;
            int near = _on ? NearestHolster(pawn, at, zone, out distance) : -1;
            if (smokeOwned && (_outHolster != SmokeHolster || _outHand == side) &&
                TrySmokePosition(pawn, 1 - side, out var smokeCenter, out _))
            {
                float wristDistance = Vector3.Distance(at, smokeCenter);
                float smokeDistance = SmokeHandDistance(pawn.Mesh!, side, smokeCenter, wristDistance);
                float reach = 5.4f * _smokeTransform.W + 2.4f;
                if (wristDistance < zone * 1.2f || smokeDistance <= reach)
                    smokeMask |= 1u << (1 - side);
                if (smokeDistance <= reach && smokeDistance < distance)
                {
                    near = SmokeHolster;
                    distance = smokeDistance;
                }
            }
            if (side == _outHand && _outHolster >= 0 && _outHolster != SmokeHolster)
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
                        hand.Holster = near;
                        hand.PressedAt = now;
                        hand.DirectSmokeGrab = near == SmokeHolster && _outHolster != SmokeHolster;
                        hand.Phase = hand.DirectSmokeGrab ? Phase.HoldEquip : Phase.Pressed;
                        Write($"{SideName(side)} hand: grip at the {SideName(near)} holster ({distance / view.Grip.UnitsPerMeter * 100f:F0} cm)");
                        if (hand.DirectSmokeGrab) Equip(pawn, side, SmokeHolster, holdMode: true);
                    }
                    else if (!was && hand.Gripping && side == _outHand && _outHolster >= 0 && !_outHoldMode &&
                        IsThrowGadget(GadgetPoseOverride.HolsterGadget))
                    {
                        // Tap-equipped throwable gadget: squeezing grip in mid-air arms a swing-and-release throw.
                        hand.Phase = Phase.HoldEquip;
                        hand.Holster = _outHolster;
                        hand.PressedAt = now;
                        hand.DirectSmokeGrab = false;
                    }
                    break;
                case Phase.Pressed:
                {
                    if (hand.Holster == SmokeHolster)
                    {
                        // A new pellet draws on squeeze. A squeeze at the source with
                        // the pellet already in this hand still stows it on release.
                        if (!hand.Gripping)
                        {
                            hand.Phase = Phase.Idle;
                            Tap(pawn, side, SmokeHolster);
                        }
                        break;
                    }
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
                        bool smokeTap = hand.DirectSmokeGrab && now - hand.PressedAt <= SmokeTapMs;
                        hand.DirectSmokeGrab = false;
                        if (_pending is { } waiting && waiting.Side == side && waiting.Hold)
                        {
                            _pending = smokeTap && waiting.Holster == SmokeHolster
                                ? (waiting.Side, waiting.Holster, false, waiting.Until) : null;
                            if (_pending == null) Write("waiting equip dropped (grip released)");
                        }
                        if (_outHand == side)
                        {
                            var held = GadgetPoseOverride.HolsterGadget;
                            bool smoke = _outHolster == SmokeHolster;
                            var history = smoke ? hand.ClosedGripHistory : hand.History;
                            float speed = PeakSpeed(history);
                            bool qualifyingSmokeSwing = !smoke || (now >= _smokeLaunchPendingUntil &&
                                history.Count >= 2 &&
                                Vector3.DistanceSquared(history.Peek().Local, history.Last().Local) >= SmokeThrowTravel * SmokeThrowTravel);
                            if (qualifyingSmokeSwing && IsThrowGadget(held) && speed >= ThrowMinSpeed && _throwFire != null)
                            {
                                var dir = SwingDirection(history, pawn);
                                if (smoke)
                                {
                                    _smokeFireAt = Math.Max(now, _smokePrimeStarted + SmokeAimLeadMs);
                                    _smokeLaunchPendingUntil = _smokeFireAt + ThrowPulseTimeoutMs;
                                    long aimWindow = _smokeLaunchPendingUntil - now;
                                    GadgetPoseOverride.SetSmokeRelease(at, aimWindow);
                                    GadgetPoseOverride.SetThrowAim(at, dir, aimWindow);
                                    if (_outHoldMode) _throwStowAt = _smokeLaunchPendingUntil;
                                    Write($"smoke grip release accepted: side={SideName(side)} speed={speed:F1}m/s aimWait={_smokeFireAt - now}ms");
                                }
                                else
                                {
                                    GadgetPoseOverride.SetThrowAim(at, dir, 480);
                                    _throwFire();
                                    Write($"throw trigger: {GName(held)} side={SideName(side)} speed={speed:F1}m/s dir=({dir.X:F2},{dir.Y:F2},{dir.Z:F2})");
                                    if (_outHoldMode) _throwStowAt = now + 450;
                                }
                            }
                            else if (smoke && smokeTap)
                            {
                                _outHoldMode = false;
                            }
                            else if (_outHoldMode)
                            {
                                Stow(pawn, "hold-equip released");
                            }
                            if (smoke) _smokePrimeStarted = 0;
                        }
                        hand.ClosedGripHistory.Clear();
                    }
                    break;
                case Phase.Wheel:
                    if (WheelDone(controller, pawn, side)) hand.Phase = Phase.Idle;
                    break;
            }
        }
        if (_smokeFireAt != 0 && now >= _smokeFireAt && _outHolster == SmokeHolster && _throwFire != null)
        {
            _smokeFireAt = 0;
            _throwFire();
            Write("smoke swing fired after grip aim");
        }
        if (_outHolster == SmokeHolster && _outHand >= 0) smokeMask &= 1u << (1 - _outHand);
        if (_smokeReturning && _smokeVisualHand >= 0) smokeMask &= ~(1u << (1 - _smokeVisualHand));
        UpdateForearmPellets(pawn, smokeMask);
        if (_outHolster == SmokeHolster && !_smokeConsumed && GadgetPoseOverride.HolsterGadget is RSmokeBomb { IsValid: true })
            ShowHeldSmoke(pawn, _outHand, now);
        else if (_smokeReturning && _smokeVisualHand >= 0 && now - _smokeVisualStarted < SmokeEaseMs)
            ShowHeldSmoke(pawn, _smokeVisualHand, now);
        else HideHeldSmoke();
        ShowGhost(pawn, ghostWanted ? GadgetPoseOverride.HolsterGadget : null, _outHolster);
    }

    private void ReadSmokePlacement()
    {
        _smokeGlow = _readSmokeGlow != null ? _readSmokeGlow() : .25f;
        if (_readSmokeOffset != null)
        {
            float* offset = stackalloc float[3];
            _readSmokeOffset(offset);
            _smokeOffset = new Vector3(offset[0], offset[1], offset[2]);
        }
        if (_readSmokeHeld != null)
        {
            float* values = stackalloc float[4];
            _readSmokeHeld(values);
            _smokeTransform = new Vector4(values[0], values[1], values[2], values[3]);
        }
    }

    private void ShowHeldSmoke(RPawnPlayer pawn, int hand, long now)
    {
        if ((uint)hand >= 2 || pawn.Mesh is not { IsValid: true } parent) return;
        Vector4 transform = _smokeTransform;
        float progress = Smooth((now - _smokeVisualStarted) / (float)SmokeEaseMs);
        float grip = _smokeReturning ? _smokeReturnGrip * (1f - progress) : progress;
        if (_heldSmoke is { IsValid: true } attached)
        {
            if (transform != _appliedSmokeTransform || grip != _appliedSmokeGrip || grip < 1f)
            {
                parent.DetachComponent(attached);
                AttachHeldSmoke(pawn, parent, attached, hand, transform, grip);
                _appliedSmokeTransform = transform;
                _appliedSmokeGrip = grip;
            }
            return;
        }
        if (CreateSmokeMesh(pawn) is not { } held) return;
        AttachHeldSmoke(pawn, parent, held, hand, transform, grip);
        held.SetHidden(false);
        pawn.ForceUpdateComponents();
        _heldSmoke = held;
        _heldSmokeParent = parent;
        _heldSmokePawn = pawn;
        _appliedSmokeTransform = transform;
        _appliedSmokeGrip = grip;
        Write($"held smoke mesh registered on the {SideName(hand)} hand (material={held.GetMaterial(0)?.GetPathName() ?? "none"})");
    }

    private SkeletalMeshComponent? CreateSmokeMesh(RPawnPlayer pawn)
    {
        if (!_searchedSmokeAsset)
        {
            _searchedSmokeAsset = true;
            foreach (var mesh in Game.FindObjects<SkeletalMesh>())
                if (mesh is { IsValid: true } && mesh.GetPathName().EndsWith(".Equipment_Smokebomb", StringComparison.OrdinalIgnoreCase))
                {
                    _smokeAsset = mesh;
                    Write($"held smoke asset: {mesh.GetPathName()}");
                    break;
                }
            if (_smokeAsset == null) Write("held smoke asset: Equipment_Smokebomb is unavailable");
        }
        if (_smokeAsset is not { IsValid: true } asset) return null;
        // A cosmetic component keeps the visible pellet separate from the native smoke gadget and muzzle.
        var held = GameObject.ConstructObject<SkeletalMeshComponent>(pawn);
        held.SetSkeletalMesh(asset);
        held.CastShadow = false;
        held.bAcceptsLights = true;
        held.bOnlyOwnerSee = false;
        held.SetOwnerNoSee(false);
        held.SetActorCollision(false, false);
        pawn.AttachComponent(held);
        return held;
    }

    private static readonly FName SmokeGlowAlpha = new("Alpha");
    private static readonly FName SmokeGlowColor = new("metalColour");
    private const float SmokeGlowMaxAlpha = .5f;
    private readonly SkeletalMeshComponent?[] _forearmGlowShell = new SkeletalMeshComponent?[2];
    private readonly Vector3[] _forearmPelletLocal = new Vector3[2];
    private MaterialInstanceConstant? _forearmPelletMaterial;
    private bool _searchedForearmPelletMaterial;
    private float _smokeGlow = .25f;
    private float _appliedSmokeGlow = -1f;

    private void UpdateSmokeGlow(RPawnPlayer pawn, SkeletalMeshComponent parent, int arm, bool placementChanged)
    {
        var shell = _forearmGlowShell[arm];
        if (_smokeGlow <= 0f)
        {
            if (shell is { IsValid: true, HiddenGame: false }) shell.SetHidden(true);
            return;
        }
        if (!_searchedForearmPelletMaterial)
        {
            _searchedForearmPelletMaterial = true;
            using var path = new FString("VFX_Forensics.CatVision.CatVision_InfoHighlight_Master");
            var stock = GameObject.DynamicLoadObject(path, Material.StaticClass(), true) as Material;
            if (stock is { IsValid: true, bUsedWithSkeletalMesh: true,
                    BlendMode: EngineTypes.EBlendMode.BLEND_Additive,
                    LightingModel: EngineTypes.EMaterialLightingModel.MLM_Unlit } &&
                stock.GetScalarParameterValue(SmokeGlowAlpha, out _) &&
                stock.GetVectorParameterValue(SmokeGlowColor, out var color) && color.B > 4f)
            {
                _forearmPelletMaterial = new MaterialInstanceConstant(pawn);
                _forearmPelletMaterial.SetParent(stock);
                Write($"forearm smoke additive blue shader ready (blue={color.B:F1}, max alpha={SmokeGlowMaxAlpha:F2})");
            }
            else Write("forearm smoke additive material unavailable; using stock pellet");
        }
        if (_forearmPelletMaterial is not { IsValid: true } material) return;
        if (_appliedSmokeGlow != _smokeGlow)
        {
            material.SetScalarParameterValue(SmokeGlowAlpha, _smokeGlow * SmokeGlowMaxAlpha);
            _appliedSmokeGlow = _smokeGlow;
        }
        if (shell is not { IsValid: true })
        {
            if (CreateSmokeMesh(pawn) is not { } created) return;
            shell = created;
            shell.SetMaterial(0, material);
            shell.bAcceptsLights = false;
            _forearmGlowShell[arm] = shell;
            placementChanged = true;
        }
        if (placementChanged)
        {
            // The additive draw follows the entire pellet surface. A small scale separation
            // keeps its depth stable while the stock shaded mesh supplies the texture below it.
            if (parent.IsComponentAttached(shell)) parent.DetachComponent(shell);
            parent.AttachComponent(shell, ForearmBones[arm], _forearmPelletLocal[arm], default,
                new Vector3(_smokeTransform.W * 1.025f));
        }
        if (shell.HiddenGame) shell.SetHidden(false);
    }

    private void UpdateForearmPellets(RPawnPlayer pawn, uint mask)
    {
        if (pawn.Mesh is not { IsValid: true } parent) return;
        if (_forearmPelletParent?.Ptr != parent.Ptr)
        {
            ClearForearmPellets();
            _forearmPelletParent = parent;
            _forearmPelletPawn = pawn;
        }
        for (int arm = 0; arm < 2; arm++)
        {
            if ((mask & (1u << arm)) == 0)
            {
                if (_forearmPelletVisible[arm] && _forearmPellet[arm] is { IsValid: true } hidden)
                    hidden.SetHidden(true);
                if (_forearmGlowShell[arm] is { IsValid: true, HiddenGame: false } shell) shell.SetHidden(true);
                _forearmPelletVisible[arm] = false;
                continue;
            }
            var pellet = _forearmPellet[arm];
            bool placementChanged = pellet is not { IsValid: true } || _forearmPelletOffset[arm] != _smokeOffset ||
                _forearmPelletScale[arm] != _smokeTransform.W;
            if (placementChanged)
            {
                if (!TrySmokePosition(pawn, arm, out var center, out _)) continue;
                var bone = ForearmBones[arm];
                parent.TransformFromBoneSpace(bone, default, default, out _, out var boneRotation);
                parent.TransformToBoneSpace(bone, center, boneRotation, out var local, out _);
                if (pellet is { IsValid: true }) parent.DetachComponent(pellet);
                else
                {
                    pellet = CreateSmokeMesh(pawn);
                    if (pellet == null) continue;
                    _forearmPellet[arm] = pellet;
                }
                parent.AttachComponent(pellet, bone, local, default, new Vector3(_smokeTransform.W));
                _forearmPelletLocal[arm] = local;
                _forearmPelletOffset[arm] = _smokeOffset;
                _forearmPelletScale[arm] = _smokeTransform.W;
                _forearmPelletVisible[arm] = false;
                pawn.ForceUpdateComponents();
            }
            if (!_forearmPelletVisible[arm])
            {
                pellet!.SetHidden(false);
                _forearmPelletVisible[arm] = true;
            }
            UpdateSmokeGlow(pawn, parent, arm, placementChanged);
        }
    }

    private void ClearForearmPellets()
    {
        for (int arm = 0; arm < 2; arm++)
        {
            if (_forearmPellet[arm] is { IsValid: true } pellet)
            {
                pellet.SetHidden(true);
                if (_forearmPelletParent is { IsValid: true } parent) parent.DetachComponent(pellet);
                if (_forearmPelletPawn is { IsValid: true } pawn) pawn.DetachComponent(pellet);
            }
            if (_forearmGlowShell[arm] is { IsValid: true } shell)
            {
                shell.SetHidden(true);
                if (_forearmPelletParent is { IsValid: true } skeleton) skeleton.DetachComponent(shell);
                if (_forearmPelletPawn is { IsValid: true } owner) owner.DetachComponent(shell);
            }
            _forearmGlowShell[arm] = null;
            _forearmPellet[arm] = null;
            _forearmPelletVisible[arm] = false;
        }
        _forearmPelletParent = null;
        _forearmPelletPawn = null;
        _forearmPelletMaterial = null;
        _searchedForearmPelletMaterial = false;
        _appliedSmokeGlow = -1f;
    }

    private float _appliedSmokeGrip = 1f;
    private void AttachHeldSmoke(RPawnPlayer pawn, SkeletalMeshComponent parent, SkeletalMeshComponent held,
        int hand, Vector4 transform, float grip)
    {
        var wrist = WristBones[hand];
        var weapon = new FName(hand == 0 ? "Gundummy02" : "Gundummy");
        parent.TransformFromBoneSpace(weapon, default, default, out var weaponPosition, out var weaponRotation);
        parent.TransformToBoneSpace(wrist, weaponPosition, weaponRotation, out var position, out var rotation);
        Vector3 forward = HandFingerRig.Active?.PalmForwardLocal(hand) ?? Vector3.Zero;
        Vector3 normal = HandFingerRig.Active?.PalmFacingLocal(hand) ?? Vector3.Zero;
        if (forward.LengthSquared() < .25f) forward = Vector3.UnitX;
        if (normal.LengthSquared() < .25f) normal = -Vector3.UnitZ;
        var across = Vector3.Cross(normal, forward) * (hand == 0 ? -1 : 1);
        position += forward * transform.X + across * transform.Y + normal * transform.Z;
        if (grip < 1f && TrySmokePosition(pawn, 1 - hand, out var anchor, out _))
        {
            parent.TransformFromBoneSpace(ForearmBones[1 - hand], default, default, out _, out var anchorRotation);
            parent.TransformToBoneSpace(wrist, anchor, anchorRotation, out var fromPosition, out var fromRotation);
            position = Vector3.Lerp(fromPosition, position, grip);
            rotation = GadgetPoseOverride.ToRotator(Quaternion.Slerp(GadgetPoseOverride.FromRotator(fromRotation),
                GadgetPoseOverride.FromRotator(rotation), grip));
        }
        parent.AttachComponent(held, wrist, position, rotation, new Vector3(transform.W));
    }

    private void HideHeldSmoke()
    {
        if (_heldSmoke is { IsValid: true } held)
        {
            held.SetHidden(true);
            if (_heldSmokeParent is { IsValid: true } parent) parent.DetachComponent(held);
            if (_heldSmokePawn is { IsValid: true } pawn) pawn.DetachComponent(held);
        }
        _heldSmoke = _heldSmokeParent = null;
        _heldSmokePawn = null;
        _smokeReturning = false;
        _smokeVisualHand = -1;
    }

    // ---- step 7: the blue stow marker ----
    // A script-built mesh copy crashed the render thread, and the gadget's detective-mode x-ray mesh does not render
    // outside detective mode (both 2026-11-20). The runtime draws a blue ring at the holster instead (xr.cpp
    // GADGETSTOW), at true depth, while the holding hand is back over its holster after having left it.
    private delegate* unmanaged<int, void> _gadgetHand;
    private delegate* unmanaged<int, int, void> _gadgetHandV2;
    private delegate* unmanaged<int, int, int, void> _gadgetHandV3;
    private delegate* unmanaged<float, float, float, int, void> _stowMarker;
    private delegate* unmanaged<int*, int*, int*, void> _padDiag;
    private bool _ghostArmed, _stowShown;

    private void ShowGhost(RPawnPlayer pawn, RInventoryGadget? gadget, int holster)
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
    private delegate* unmanaged<int, float*, float*, int> _panelStick;
    private delegate* unmanaged<int, byte*, void> _assign;
    private int _wheelHolster = -1, _wheelHand = -1;

    private void OpenWheel(RPlayerController controller, RPawnPlayer pawn, int side, int holster)
    {
        if (_panelStick == null || _wheelHand >= 0 || !WristHologram.OpenSelection(controller, pawn, side)) return;
        _wheelHolster = holster;
        _wheelHand = side;
        if (_outHolster >= 0) Stow(pawn, "forearm wheel");
    }

    private void CancelWheel()
    {
        if (_wheelHand < 0) return;
        WristHologram.EndSelection(_wheelHand, false);
        if (_panelStick != null) _panelStick(-1, null, null);
        _wheelHolster = _wheelHand = -1;
    }

    private bool WheelDone(RPlayerController controller, RPawnPlayer pawn, int side)
    {
        if (side != _wheelHand) return true;
        ViewGripPose view;
        FingerPose fingers;
        float x, y;
        if (!_on || _readViewGrip((uint)side, pawn.Ptr, &view) != 1 || !Finite(view.Grip.Position) ||
            _readFingers((uint)side, &fingers) != 1 || !float.IsFinite(fingers.Grip) ||
            _panelStick(side, &x, &y) == 0 || !WristHologram.UpdateSelection(pawn, side, x, y))
        {
            CancelWheel();
            return true;
        }
        if (fingers.Grip > GripOff) return false;
        int holster = _wheelHolster;
        var chosen = WristHologram.EndSelection(side, true);
        _panelStick(-1, null, null);
        _wheelHolster = _wheelHand = -1;
        if (chosen is not { IsValid: true }) return true;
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

    private void ApplyEase(RPawnPlayer pawn)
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

    private int NearestHolster(RPawnPlayer pawn, Vector3 at, float zone, out float distance)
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

    private void Tap(RPawnPlayer pawn, int side, int holster)
    {
        // the gadget of this holster is out (in either hand): put it back
        if (holster == SmokeHolster && _outHolster == holster && _outHand != side) return;
        if (_outHolster == holster) { Stow(pawn, $"tap at the {SideName(holster)} holster"); return; }
        Equip(pawn, side, holster, holdMode: false);
    }

    private void Equip(RPawnPlayer pawn, int side, int holster, bool holdMode)
    {
        string assigned = holster == SmokeHolster ? SmokeClass : _assigned[holster];
        if (assigned.Length == 0)
        {
            Write($"{SideName(side)} hand: the {SideName(holster)} holster is empty (assign with the wheel in step 6, or the panel)");
            return;
        }
        var gadget = Owned(pawn, assigned);
        if (gadget is not { IsValid: true })
        {
            Write($"{SideName(side)} hand: {assigned} not found in the inventory");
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
        if (holster == SmokeHolster) stage = Math.Max(stage, 4);
        GadgetPoseOverride.HolsterSafeStage = stage;
        GadgetPoseOverride.HolsterHold(pawn, gadget, side);
        if (pawn.Controller is RPlayerController { RadialGadgetSelect: { IsValid: true, bMovieIsOpen: true, bWheelOpen: false } radial })
            radial.ShowCurrentGadget(gadget.HudSlot);
        if (stage == 0 && holster != SmokeHolster) StartEase(gadget, toHand: true, side, holster);
        if (stage > 0) Write($"{className}: crash-guard stage {stage} ({StageText(stage)})");
        _outHolster = holster; _outHand = side; _outHoldMode = holdMode;
        if (holster == SmokeHolster)
        {
            HideHeldSmoke();
            _smokeConsumed = false;
            _smokeLaunchPendingUntil = 0;
            _smokePrimeStarted = _smokeFireAt = 0;
            _smokeVisualHand = side;
            _smokeVisualStarted = Environment.TickCount64;
        }
        _ghostArmed = false;
        Write($"{SideName(side)} hand: {GName(gadget)} from the {SideName(holster)} holster ({(holdMode ? "hold-equip" : "tap")})");
    }

    // BATARANGCHEST (BatarangHandThrow): the Batarang drawn at the chest takes the shared hand hold
    // (GadgetPoseOverride.HolsterHold). Send a holster gadget home first, so this script never keeps a stale
    // "out" state and later releases the Batarang as if it were its own.
    private static GadgetHolsters? s_instance;
    internal static bool HasDrawnGadget => s_instance is { _outHolster: >= 0 };
    internal static bool SmokeHeldIn(int side) => s_instance is { _outHolster: SmokeHolster } holsters &&
        holsters._outHand == side && !holsters._smokeConsumed && GadgetPoseOverride.HolsterGadget is RSmokeBomb { IsValid: true };
    internal static bool IsForearmSmokeHeld(RProjectileGadgetBase gadget) => gadget is RSmokeBomb &&
        (SmokeHeldIn(0) || SmokeHeldIn(1)) && GadgetPoseOverride.HolsterGadget?.Ptr == gadget.Ptr;
    internal static void SmokeLaunched()
    {
        if (s_instance is not { _outHolster: SmokeHolster } holsters) return;
        holsters._smokeConsumed = true;
        holsters._smokeLaunchPendingUntil = 0;
        holsters._smokePrimeStarted = holsters._smokeFireAt = 0;
        holsters.HideHeldSmoke();
        holsters._throwStowAt = Environment.TickCount64;
        Write("forearm smoke released; held pellet hidden");
    }

    private bool SmokeGestureOnly()
    {
        if (_throwMode == null) return false;
        fixed (byte* key = SmokeClassBytes) return _throwMode(key) != 0;
    }
    internal static void StowForOther(string why)
    {
        if (s_instance is not { } holsters || holsters._outHolster < 0) return;
        var pawn = Game.GetPlayerController(0) is { IsValid: true } pc ? pc.Pawn as RPawnPlayer : null;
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

    private void Stow(RPawnPlayer? pawn, string why, bool deactivate = true)
    {
        if (_outHolster < 0) return;
        if (_outHolster == SmokeHolster)
        {
            _smokePrimeStarted = _smokeFireAt = _smokeLaunchPendingUntil = 0;
            if (!_smokeConsumed && pawn is { IsValid: true } && _heldSmoke is { IsValid: true } &&
                (why.StartsWith("tap at", StringComparison.Ordinal) || why == "hold-equip released"))
            {
                _smokeReturning = true;
                _smokeReturnGrip = _appliedSmokeGrip;
                _smokeVisualHand = _outHand;
                _smokeVisualStarted = Environment.TickCount64;
            }
            else HideHeldSmoke();
        }
        if (pawn != null && GadgetPoseOverride.HolsterGadget is { IsValid: true } outGadget && _outHand >= 0)
        {
            // GADGETCANCEL (2026-11-20: some gadgets stayed active after being put back - hacking, remote Batarang,
            // charge-ups): end the gadget's own mode before it goes back to the holster
            try { outGadget.CancelGadget(); } catch (Exception e) { Write("cancel error: " + e.Message); }
            if (_outHolster != SmokeHolster && CrashStage(GName(outGadget)) == 0)
                StartEase(outGadget, toHand: false, _outHand, _outHolster);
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
    private void Deactivate(RPawnPlayer pawn, RInventoryGadget? stowed, string why)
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
    private static bool Busy(RPawnPlayer pawn, out string what)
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
    public override void OnEnterGame()
    {
        CancelEquipGuard();
        ReleaseAll("enter game");
        _owned.Clear();
        _searchedSmokeAsset = false;
        _smokeAsset = null;
    }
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
            var pawn = controller is { IsValid: true } ? controller.Pawn as RPawnPlayer : null;
            if (pawn != _assignmentPawn)
            {
                CancelWheel();
                Stow(null, "player changed", deactivate: false);
                for (int side = 0; side < 2; ++side)
                {
                    if (_assignmentPawn is { IsValid: true } previous && _placed[side].Gadget is { IsValid: true } old)
                        TakeOff(previous, old, side, "player changed");
                    _placed[side].Gadget = null;
                    _hands[side] = new Hand();
                }
                _ease.Gadget = null;
                _pending = null;
                _owned.Clear();
                _nextAssignment = _nextFind = _nextConfig = 0;
                _generation = -1;
                _assignmentPawn = pawn;
                ReadConfig();
            }
            bool playerOnFoot = PlayableCharacterProfile.SettingsReady && controller is { IsValid: true, bCinematicMode: false } &&
                pawn is { IsValid: true, Health: > 0, DrivenVehicle: null } && pawn.Mesh is { IsValid: true };
            if (_remoteHold != null && _remoteHold() != 0)
            {
                if (playerOnFoot && RequestBatmobileRemote(controller!, pawn!))
                    Write($"left X hold: native Batmobile Remote requested, remoteDrive={controller!.IsBatmobileUnderRemoteControl()}");
                else Write($"left X hold: Batmobile Remote unavailable (onFoot={playerOnFoot})");
            }
            if (playerOnFoot) RefreshAssignments(controller!, pawn!);
            bool onFoot = _on && playerOnFoot;
            bool manualGadgets = playerOnFoot && _driveActive != null && _driveActive() != 0;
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
            ClearEquipGuard();
            if (onFoot) { ApplyEase(pawn!); LogPad(controller!); }
            if (_pending is { } waiting && (onFoot || (manualGadgets && waiting.Holster == SmokeHolster)))
            {
                if (Environment.TickCount64 > waiting.Until) { _pending = null; Write("waiting equip dropped (the last gadget stayed busy 1.5 s)"); }
                else if (!Busy(pawn!, out _)) Equip(pawn!, waiting.Side, waiting.Holster, waiting.Hold);
            }
            else _pending = null;
            if (!onFoot && _outHolster >= 0 && _outHolster != SmokeHolster) Stow(pawn, "hip holsters disabled");
            bool smokePreview = playerOnFoot && _smokePreviewActive != null && _smokePreviewActive() != 0 && Owned(pawn!, SmokeClass) != null;
            if (onFoot || manualGadgets || smokePreview) ReadSmokePlacement();
            if (onFoot || manualGadgets) Interact(controller!, pawn!, smokePreview);
            else
            {
                CancelWheel();
                HideGhost();
                if (smokePreview) UpdateForearmPellets(pawn!, 3u);
                else ClearForearmPellets();
                if (_outHolster >= 0) Stow(pawn, "not on foot");
            }
            var drawn = GadgetPoseOverride.HolsterGadget;
            int gadgetHand = (onFoot || manualGadgets) && _outHolster >= 0 && drawn != null ? _outHand : -1;
            bool swingSmoke = gadgetHand >= 0 && _outHolster == SmokeHolster && SmokeGestureOnly();
            bool aimOnHold = gadgetHand >= 0 && drawn is not (RBatarang or RSmokeBomb or RBatmobileRemote);
            bool primeSmoke = swingSmoke && (_smokePrimeStarted != 0 || _smokeFireAt != 0);
            if (_gadgetHandV3 != null) _gadgetHandV3(gadgetHand, swingSmoke ? 1 : 0, aimOnHold || primeSmoke ? 1 : 0);
            else if (_gadgetHandV2 != null) _gadgetHandV2(gadgetHand, swingSmoke ? 1 : 0);
            else if (_gadgetHand != null) _gadgetHand(gadgetHand);
        }
        catch (Exception e)
        {
            Write("holster error: " + e.Message);
            ReleaseAll("error");
        }
    }

    internal static bool RequestBatmobileRemote(RPlayerController controller, RPawnPlayer pawn)
    {
        if (controller.Pawn?.Ptr != pawn.Ptr || pawn.DrivenVehicle is not null ||
            pawn.InvManager is not RInventoryManager { IsValid: true } inventory ||
            inventory.GetGadgetByName(new FName("RBatmobileRemoteBm"), false) is not RBatmobileRemote { IsValid: true } remote)
            return false;

        StowForOther("Batmobile Remote requested");
        GadgetPoseOverride.HolsterRelease("Batmobile Remote requested");
        if (inventory.CurrentGadget?.Ptr != remote.Ptr)
            inventory.SetCurrentGadget(remote, true);
        remote.OnGadgetWheelSelected();
        return true;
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
            _panelStick = (delegate* unmanaged<int, float*, float*, int>)GetProcAddress(runtime, "akvr_forearm_select_stick");
            _assign = (delegate* unmanaged<int, byte*, void>)GetProcAddress(runtime, "akvr_holster_assign");
            _gadgetHand = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_gadget_hand_hold");
            _gadgetHandV2 = (delegate* unmanaged<int, int, void>)GetProcAddress(runtime, "akvr_gadget_hand_hold_v2");
            _gadgetHandV3 = (delegate* unmanaged<int, int, int, void>)GetProcAddress(runtime, "akvr_gadget_hand_hold_v3");
            _stowMarker = (delegate* unmanaged<float, float, float, int, void>)GetProcAddress(runtime, "akvr_gadget_stow_marker");
            _padDiag = (delegate* unmanaged<int*, int*, int*, void>)GetProcAddress(runtime, "akvr_gadget_pad_diag");
            _stowed = (delegate* unmanaged<void>)GetProcAddress(runtime, "akvr_gadget_stowed");
            _throwMode = (delegate* unmanaged<byte*, int>)GetProcAddress(runtime, "akvr_gadget_throw_mode");
            _throwFire = (delegate* unmanaged<void>)GetProcAddress(runtime, "akvr_gadget_throw_fire");
            _remoteHold = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_batmobile_remote_hold");
            _readSmokeOffset = (delegate* unmanaged<float*, void>)GetProcAddress(runtime, "akvr_read_smoke_holster_offset");
            _smokePreviewActive = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_smoke_holster_preview_active");
            _readSmokeGlow = (delegate* unmanaged<float>)GetProcAddress(runtime, "akvr_read_smoke_holster_glow");
            _readSmokeHeld = (delegate* unmanaged<float*, void>)GetProcAddress(runtime, "akvr_read_smoke_held_transform");
            _wheelVrLayout = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_radial_wheel_vr_layout");
            _radialWheelSet = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_radial_wheel_set");
            _driveActive = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_arm_ik_drive_active");
        }
        Write($"forearm wheel: stick={_panelStick != null} assign={_assign != null}");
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
        _configured[0] = Marshal.PtrToStringAnsi((nint)leftName) ?? "";
        _configured[1] = Marshal.PtrToStringAnsi((nint)rightName) ?? "";
        Array.Copy(_configured, _assigned, 2);
        _nextAssignment = 0;
        Write($"settings: on={_on} left={_assigned[0]} ({Text(_offset[0])}) right={_assigned[1]} ({Text(_offset[1])})");
    }

    private void RefreshAssignments(RPlayerController controller, RPawnPlayer pawn)
    {
        if (PlayableCharacterProfile.Family == 0 || Environment.TickCount64 < _nextAssignment) return;
        _nextAssignment = Environment.TickCount64 + 2000;
        if (pawn.InvManager is not RInventoryManager { IsValid: true } inventory ||
            controller.GetCharacterData() is not { IsValid: true } data) return;
        var slots = data.GadgetsForGadgetWheel;
        int count = Math.Clamp(data.GadgetWheelMaxSlots, 0, 12);
        Array.Copy(_configured, _assigned, 2);
        for (int side = 0; side < 2; ++side)
        {
            if (_configured[side].Length == 0 || Owned(pawn, _configured[side]) != null) continue;
            _assigned[side] = "";
            for (int i = 0; i < count; ++i)
            {
                var item = inventory.GetGadgetByName(slots[i], true);
                if (item is not { IsValid: true } || item is RBatmobileRemote or RSmokeBomb or RBatarang) continue;
                string name = GName(item);
                if (name == _assigned[1 - side] || name == _configured[1 - side]) continue;
                _assigned[side] = name;
                _owned[name] = item;
                break;
            }
        }
    }

    private RInventoryGadget? Owned(RPawnPlayer pawn, string className)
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
    private void HolsterWorld(RPawnPlayer pawn, int side, out Vector3 location, out Rotator rotation)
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

    private static float SmokeHandDistance(SkeletalMeshComponent mesh, int side, Vector3 pellet, float wristFallback)
    {
        // Read the posed skeleton so collision corrections are reflected in the grab.
        // Each distance is to the glove surface, in the same units as the pellet mesh.
        Vector3 wrist = mesh.GetBoneLocation(WristBones[side]);
        Vector3 knuckle = mesh.GetBoneLocation(SmokePalmBones[side]);
        float palmLength = Vector3.DistanceSquared(wrist, knuckle);
        if (!Finite(wrist) || !Finite(knuckle) || palmLength is < 4f or > 225f)
            return MathF.Max(0f, wristFallback - 4f);

        float distance = DistanceFromHandSegment(pellet, wrist, knuckle, 2.2f);
        distance = MathF.Min(distance, SmokeFingerDistance(mesh, wrist, pellet, SmokeIndexMiddle[side], SmokeIndexDistal[side]));
        return MathF.Min(distance, SmokeFingerDistance(mesh, wrist, pellet, SmokeThumbMiddle[side], SmokeThumbDistal[side]));
    }

    private static float SmokeFingerDistance(SkeletalMeshComponent mesh, Vector3 wrist, Vector3 pellet, FName middle, FName distal)
    {
        Vector3 start = mesh.GetBoneLocation(middle);
        Vector3 joint = mesh.GetBoneLocation(distal);
        Vector3 endSegment = joint - start;
        if (!Finite(start) || !Finite(joint) || endSegment.LengthSquared() is < .25f or > 49f ||
            Vector3.DistanceSquared(wrist, joint) > 625f) return float.MaxValue;
        return DistanceFromHandSegment(pellet, start, joint + endSegment * .65f, .9f);
    }

    private static float DistanceFromHandSegment(Vector3 pellet, Vector3 start, Vector3 end, float thickness)
    {
        Vector3 closest = HandPhysicsGeometry.ClosestPointOnSegment(pellet, start, end);
        return MathF.Max(0f, Vector3.Distance(pellet, closest) - thickness);
    }

    private bool TrySmokePosition(RPawnPlayer pawn, int arm, out Vector3 position, out Vector3 axis)
    {
        position = axis = default;
        if (pawn.Mesh is not { IsValid: true } mesh ||
            mesh.MatchRefBone(ForearmBones[arm]) < 0 || mesh.MatchRefBone(WristBones[arm]) < 0) return false;
        var elbow = mesh.GetBoneLocation(ForearmBones[arm]);
        var wrist = mesh.GetBoneLocation(WristBones[arm]);
        if (!Finite(wrist - elbow) || Vector3.DistanceSquared(wrist, elbow) < 1f) return false;
        axis = Vector3.Normalize(wrist - elbow);
        // The right forearm's roll axis has the opposite sign on this rig.
        mesh.TransformFromBoneSpace(ForearmBones[arm], arm == 0 ? -Vector3.UnitZ : Vector3.UnitZ,
            default, out var downPoint, out _);
        Vector3 down = downPoint - elbow;
        down -= axis * Vector3.Dot(axis, down);
        if (!Finite(down) || down.LengthSquared() < .001f) return false;
        down = Vector3.Normalize(down);
        Vector3 outward = Vector3.Cross(axis, down) * (arm == 0 ? -1 : 1);
        position = Vector3.Lerp(elbow, wrist, _smokeOffset.X) + outward * _smokeOffset.Y + down * _smokeOffset.Z;
        return Finite(position);
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.SendGadgetsToFlash))]
    private static void SendManualGadgetWheel(RGFxMovieRadialGadgetSelect wheel)
    {
        var self = s_instance;
        bool projected = ForearmWheelPanel.IsPrivateMovie(wheel);
        if (!projected && self != null) self._compactWheel = 0;
        var pc = Game.GetPlayerController(0);
        if ((!projected && (self == null || self._driveActive == null || self._driveActive() == 0)) ||
            pc is not { IsValid: true, Pawn: RPawnPlayer { IsValid: true } pawn } ||
            (!projected && pc.RadialGadgetSelect?.Ptr != wheel.Ptr) || pawn.InvManager is not RInventoryManager { IsValid: true } inventory ||
            pc.GetCharacterData() is not { IsValid: true } data)
        {
            wheel.SendGadgetsToFlash();
            return;
        }

        // The stock function reads these fields together, computes the angular spacing,
        // and caches the names it uses for highlight and equip when the wheel closes.
        var slots = data.GadgetsForGadgetWheel;
        int count = data.GadgetWheelMaxSlots;
        if (count <= 0 || count > 12)
        {
            wheel.SendGadgetsToFlash();
            return;
        }
        Span<FName> original = stackalloc FName[count];
        for (int i = 0; i < count; i++) original[i] = slots[i];
        try
        {
            int visible = 0;
            for (int i = 0; i < count; i++)
            {
                FName name = original[i];
                if (name.ToString().Equals("None", StringComparison.OrdinalIgnoreCase)) continue;
                var gadget = inventory.GetGadgetByName(name, true);
                if (gadget is not { IsValid: true } ||
                    gadget is RSmokeBomb or RBatmobileRemote || (gadget is RBatarang && PlayableCharacterProfile.Family == 0)) continue;
                slots[visible++] = name;
            }
            // The game's population function divides by the slot count.
            if (visible == 0) slots[visible++] = new FName("None");
            data.GadgetWheelMaxSlots = visible;
            wheel.SendGadgetsToFlash();
            if (!projected) self!._compactWheel = wheel.Ptr;
        }
        finally
        {
            for (int i = 0; i < count; i++) slots[i] = original[i];
            data.GadgetWheelMaxSlots = count;
        }
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.DXI_UpdateSelectedGadgetIndex))]
    private static void ReceiveWheelIndex(RGFxMovieRadialGadgetSelect wheel, FString index)
    {
        if (!ForearmWheelPanel.IsPrivateMovie(wheel)) wheel.DXI_UpdateSelectedGadgetIndex(index);
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.OnClose))]
    private static void OnRadialMovieClosed(RGFxMovieRadialGadgetSelect wheel)
    {
        // The stock notification clears RPC.RadialGadgetSelect, which belongs to the HUD.
        if (!ForearmWheelPanel.IsPrivateMovie(wheel)) wheel.OnClose();
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.ForceFocus))]
    private static void SetWheelFocus(RGFxMovieRadialGadgetSelect wheel, bool focus)
    {
        if (!ForearmWheelPanel.IsPrivateMovie(wheel)) wheel.ForceFocus(focus);
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.OpenWheel))]
    private static void OpenManualGadgetWheel(RGFxMovieRadialGadgetSelect wheel)
    {
        var self = s_instance;
        if (self != null && self._radialWheelSet != null && UseWheelVrLayout())
            self._radialWheelSet(1);
        try { OpenCompactWheel(wheel); }
        finally { PublishWheelState(wheel); }
    }

    private static void OpenCompactWheel(RGFxMovieRadialGadgetSelect wheel)
    {
        var self = s_instance;
        if (wheel.bWheelOpen || self == null || self._driveActive == null || self._driveActive() == 0)
        {
            wheel.OpenWheel();
            return;
        }
        wheel.SendGadgetsToFlash();
        if (self._compactWheel != wheel.Ptr ||
            Game.GetPlayerController(0)?.Pawn?.InvManager is not RInventoryManager { CurrentGadget: { IsValid: true } current } inventory)
        {
            wheel.OpenWheel();
            return;
        }

        // Opening uses the equipped gadget's legacy HUD slot. Later selection and confirmation
        // use the cached wheel names, so only the open call needs this inventory-to-wheel mapping.
        byte saved = current.HudSlot;
        byte index = byte.MaxValue;
        for (byte i = 0; i < wheel.NumWheelSlots && i < 12; i++)
            if (inventory.GetGadgetByName(wheel.CurrentlyLoadedGadgets[i], true)?.Ptr == current.Ptr)
            {
                index = i;
                break;
            }
        // Scaleform reads the starting sector during the native open animation. A hidden
        // current gadget has no compact sector, so seed the presentation with the first visible one.
        bool preview = index == byte.MaxValue && wheel.NumWheelSlots > 0 &&
            inventory.GetGadgetByName(wheel.CurrentlyLoadedGadgets[0], true) is { IsValid: true };
        try
        {
            current.HudSlot = preview ? (byte)0 : index;
            wheel.OpenWheel();
            if (preview && wheel.bWheelOpen)
            {
                // Keep a neutral close from equipping the preview. The first stick move
                // selects a real index through the stock path, including sector zero.
                if (wheel.SelectedGadgetIndex == 0) wheel.SelectedGadgetIndex = -1;
                if (wheel.SelectedGadgetIndex_Inventory == 0) wheel.SelectedGadgetIndex_Inventory = -1;
            }
        }
        finally { if (current.IsValid) current.HudSlot = saved; }
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.CloseWheel))]
    private static void CloseNativeGadgetWheel(RGFxMovieRadialGadgetSelect wheel)
    {
        nint previous = s_closingRadialWheel;
        s_closingRadialWheel = wheel.Ptr;
        try { wheel.CloseWheel(); }
        finally
        {
            s_closingRadialWheel = previous;
            PublishWheelState(wheel);
        }
    }

    private static nint s_closingRadialWheel;

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.ShowCurrentGadget))]
    private static void ShowEquippedGadget(RGFxMovieRadialGadgetSelect wheel, int gadgetIndex)
    {
        // Native close already supplies a compact index. Outside that path the equipped
        // gadget's original slot must be resolved against the list loaded in this movie.
        if (s_instance?._compactWheel != wheel.Ptr || s_closingRadialWheel == wheel.Ptr || wheel.bWheelOpen ||
            Game.GetPlayerController(0)?.Pawn?.InvManager is not RInventoryManager { CurrentGadget: { IsValid: true } current } inventory ||
            current.HudSlot != gadgetIndex)
        {
            wheel.ShowCurrentGadget(gadgetIndex);
            return;
        }
        for (int slot = 0; slot < wheel.NumWheelSlots && slot < 12; slot++)
        {
            if (inventory.GetGadgetByName(wheel.CurrentlyLoadedGadgets[slot], true)?.Ptr != current.Ptr) continue;
            wheel.ShowCurrentGadget(slot);
            return;
        }
        wheel.HideCurrentGadget();
    }

    private static void PublishWheelState(RGFxMovieRadialGadgetSelect wheel)
    {
        if (s_instance is { } self && self._radialWheelSet != null)
            self._radialWheelSet(wheel.IsValid && wheel.bWheelOpen ? 1 : 0);
    }

    private static bool UseWheelVrLayout() =>
        s_instance is { } self && self._wheelVrLayout != null && self._wheelVrLayout() != 0;

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.XI_GetScreenSize))]
    private static void GetGadgetWheelScreenSize(RGFxMovieRadialGadgetSelect wheel, FString targetPath,
        FString widthName, FString heightName)
    {
        if (!UseWheelVrLayout())
        {
            wheel.XI_GetScreenSize(targetPath, widthName, heightName);
            return;
        }
        using var widthPath = new FString($"{targetPath}.{widthName}");
        using var heightPath = new FString($"{targetPath}.{heightName}");
        wheel.SetVariableNumber(widthPath, 1920);
        wheel.SetVariableNumber(heightPath, 1080);
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.OnAspectRatioChanged))]
    private static void SetGadgetWheelAspect(RGFxMovieRadialGadgetSelect wheel, float aspect) =>
        wheel.OnAspectRatioChanged(UseWheelVrLayout() ? 16f / 9f : aspect);

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.SyncInventoryGadget))]
    private static void SyncManualGadgetWheel(RGFxMovieRadialGadgetSelect wheel)
    {
        if (s_instance?._compactWheel != wheel.Ptr ||
            (uint)wheel.SelectedGadgetIndex < (uint)wheel.NumWheelSlots)
            wheel.SyncInventoryGadget();
    }

    [Redirect(typeof(RGFxMovieRadialGadgetSelect), nameof(RGFxMovieRadialGadgetSelect.PostCloseGadgetAction))]
    private static void CloseManualGadgetAction(RGFxMovieRadialGadgetSelect wheel)
    {
        if (s_instance?._compactWheel == wheel.Ptr &&
            (uint)wheel.SelectedGadgetIndex >= (uint)wheel.NumWheelSlots)
            wheel.PostCloseGadgetActionQueued = false;
        else wheel.PostCloseGadgetAction();
    }

    private void PutOn(RPawnPlayer pawn, RInventoryGadget gadget, int side)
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

    private void TakeOff(RPawnPlayer? pawn, RInventoryGadget gadget, int side, string why)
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
        CancelWheel();
        HideGhost();
        HideHeldSmoke();
        ClearForearmPellets();
        for (int side = 0; side < 2; side++)
            if (_placed[side].Gadget is { IsValid: true } g)
            {
                RPawnPlayer? pawn = null;
                try { pawn = Game.GetPlayerController(0)?.Pawn as RPawnPlayer; } catch { }
                TakeOff(pawn, g, side, why);
            }
    }

    // In either hand: the game says so, or a part hangs on a hand or weapon bone (our own re-attach goes to the hand).
    private static bool InHand(RPawnPlayer pawn, RInventoryGadget gadget)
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

    private static bool OnPelvis(RPawnPlayer pawn, RInventoryGadget gadget) =>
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

    private static string SideName(int side) => side == SmokeHolster ? "forearm" : side == 0 ? "left" : "right";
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
