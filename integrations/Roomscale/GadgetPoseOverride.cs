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

// GADGETPOSE: keep Batman's normal idle and locomotion while a gadget is out, without forcing bones.
// The game picks the gadget stance in script; these redirects stop that choice at the source, so the
// native locomotion animation is untouched. Arm IK still drives the arms on top.
//
// Redirects are per object (ScriptComponents) and attached only while Batman is on foot, so nothing is
// intercepted in vehicles, cutscenes or menus. Settings in akvr_settings.ini:
//   gadget_native_pose=1        0 = stock gadget stances, 1 = normal body (default)
//   gadget_pose_overrides=0     which overrides run (bits below, 16 = attach to the hand ourselves). Logged either way.
//     1  RPlayerController.GetGadgetPose   -> false (no gadget pose)
//     2  RInventoryGadget.UseGadgetPose     -> false
//     4  PlayWeaponOverlay (pawn and pose node) skipped while a gadget is in use
//     8  ChangePose*: keep the last normal weapon stance while a gadget is in use (off by default)
// Log: Binaries\Win64\akn\gadget_pose.log (first calls of each function, then a summary per second).
//
// GADGETAIM: the same script reports the gadget in use to the runtime (panel: Gadgets) and, for a gadget set
// to aim with the right hand, traces along that hand while the gadget is in use and publishes the hit point.
// The runtime then points the game's aim camera at it (camera.cpp) and hangs the reticle on it (xr.cpp).
// The settings live in the runtime (it saves akvr_settings.ini) and are read here through exports.
[Script]
public sealed unsafe class GadgetPoseOverride : Script
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Gaze { public ulong Tick, Generation; public Vector3 Position, Direction; public int GamePitch, GameYaw; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private const float AimRange = 10000f;    // world units (about 100 m)
    private const float MinAimMeters = 1.0f;  // nearer hits (own arm, gadget) are skipped
    private const int MaxAimSteps = 12;
    private delegate* unmanaged<int*, int*, void> _config;
    private delegate* unmanaged<int*, int> _aimDiag;
    private delegate* unmanaged<byte*, int, int> _reticleStatus;
    private delegate* unmanaged<int> _reticleDraws;
    private string _lastReticle = "";
    private long _nextReticle;
    private void LogReticle()
    {
        long now = Environment.TickCount64;
        if (_reticleStatus == null || now < _nextReticle) return;
        _nextReticle = now + 250;
        byte* buffer = stackalloc byte[512];
        int state = _reticleStatus(buffer, 512);
        string text = $"state={state} {Marshal.PtrToStringAnsi((nint)buffer)}";
        if (text == _lastReticle) return;
        _lastReticle = text;
        Write("reticle learn " + text);
    }
    private delegate* unmanaged<byte*, void> _current;
    private delegate* unmanaged<byte*, int> _mode;
    private delegate* unmanaged<byte*, int> _useIkMode;
    private delegate* unmanaged<int, void> _keepIkNow;
    private delegate* unmanaged<float, float, float, float, void> _target;
    private delegate* unmanaged<Vector3*, Vector3*, Vector3*, float*, int> _handRay;
    private delegate* unmanaged<Gaze*, uint> _readGaze;
    private bool _resolved, _targetLive;
    private long _nextConfig, _nextAimLog;
    private string _reported = "";
    internal const int MaskGetGadgetPose = 1, MaskUseGadgetPose = 2, MaskOverlay = 4, MaskChangePose = 8, MaskHold = 16;
    internal const int MaskNoNativeEquip = 32;   // GADGETEQUIP2: set = attach with AttachToHand only (no native equip call)
    private const long HoldAfterUseMs = 600;
    private const int LogFirstCalls = 40;
    private const long MaxLogBytes = 2L * 1024 * 1024;

    internal static bool Enabled = true;
    // GADGETEQUIP: native equip, then the normal body (bit 1 after the gadget is in the hand) with the gadget kept there (16).
    internal static int Mask = MaskGetGadgetPose | MaskHold;
    private const long EquipSettleMs = 300;   // in the hand and in its stance this long before the hold is recorded
    private const long CaptureGiveUpMs = 1500;
    private static long _captureSince;
    private static GadgetHolds? _holds;
    private const string HoldsFile = "gadget_holds.json";

    private static int _holdsFamily = -1;
    private static string HoldsDirectory()
    {
        string root = HandPoseFiles.DirectoryFor(BinariesDirectory());
        return _holdsFamily <= 0 ? root : Path.Combine(root, PlayableCharacterProfile.Names[_holdsFamily]);
    }

    private static void SelectLibrary()
    {
        int family = PlayableCharacterProfile.Family;
        if (_holdsFamily == family) return;
        _holdsFamily = family;
        _holds = null;
        BodyOverride = false;
        _axisLoaded = false;
        _axisSum = default;
        _axisSamples = 0;
        _captureSince = _inHandSince = 0;
    }
    private static bool HandMount(SkeletalMeshComponent mesh, string name)
    {
        if (name is "Bip01_R_Hand" or "Bip01_L_Hand") return true;
        var bone = new FName(name);
        return mesh.MatchRefBone(bone) >= 0 && (name.StartsWith("Gundummy", StringComparison.OrdinalIgnoreCase) ||
            mesh.BoneIsChildOf(bone, new FName("Bip01_R_Hand")) ||
            mesh.BoneIsChildOf(bone, new FName("Bip01_L_Hand")));
    }

    internal static FName EquipBone(RPawnPlayer pawn, int side)
    {
        var mount = new FName(side == 0 ? "Gundummy02" : "Gundummy");
        return pawn.Mesh is { IsValid: true } mesh && mesh.MatchRefBone(mount) < 0
            ? new FName(side == 0 ? "Bip01_L_Hand" : "Bip01_R_Hand") : mount;
    }

    private static void LoadHolds()
    {
        if (_holds != null) return;
        _holds = HandPoseFiles.Read<GadgetHolds>(HoldsDirectory(), HoldsFile) ?? new GadgetHolds();
        if (_holdsFamily == 0) return;
        // Older captures included belt attachments while the native equip was still in progress.
        foreach (var list in _holds.Offsets.Values)
            list.RemoveAll(o => o.Bone == "Bip01_Pelvis" || o.Bone.Contains("belt", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HaveHold(string gadget)
    {
        SelectLibrary();
        LoadHolds();
        return _holds!.Holds.TryGetValue(gadget, out var hold) && hold is { Length: 60 } &&
            (_holdsFamily == 0 || (_holds.Offsets.TryGetValue(gadget, out var mounts) && mounts.Count > 0));
    }
    internal static float[]? HoldFor(string gadget) =>
        HaveHold(gadget) ? _holds!.Holds[gadget] : null;
    private static void SaveHold(string gadget, float[] hold, List<HoldOffset> offsets, string stance)
    {
        _holds ??= new GadgetHolds();
        _holds.Holds[gadget] = hold;
        _holds.Offsets[gadget] = offsets;
        var where = new List<string>();
        foreach (var o in offsets) where.Add($"{o.Bone}->{o.Hand} ({o.T[0]:F1},{o.T[1]:F1},{o.T[2]:F1})");
        try { HandPoseFiles.Write(HoldsDirectory(), HoldsFile, _holds); Write($"native hold recorded for {gadget} (stance {stance}) offsets: {string.Join(", ", where)}"); }
        catch (Exception e) { Write($"hold save error for {gadget}: {e.Message}"); }
    }
    private static long _inHandSince;
    internal static bool BodyOverride;          // the gadget stance is being replaced by the normal body right now
    private static long _lastGadgetUse;
    private static RPlayerController? _controller;
    private static RPawnPlayer? _pawn;
    private static RInventoryGadget? _gadget;
    internal static FName LastNormalWeaponStance;

    private readonly ControllerPose _controllerPose = new();
    private readonly PawnPose _pawnPose = new();
    private readonly PoseNodeOverlay _poseNode = new();
    private readonly GadgetUsePose _gadgetPose = new();
    private RPlayerController? _attachedController;
    private RPawnCharacter? _attachedPawn;
    private RAnimNode_Pose? _attachedNode;
    private RInventoryGadget? _attachedGadget;
    private bool _settingsRead;
    private long _nextSummary;

    private static readonly Dictionary<string, int> s_calls = new();
    private static StreamWriter? _log;
    private static bool _logFailed;
    private static long _start;

    public override void OnEnterGame() { DetachAll(); ReadSettings(); _reported = "?"; }
    public override void OnEnterMenu() => DetachAll();
    public override void OnUnload()
    {
        DetachAll();
        try { _log?.Dispose(); } catch { }
        _log = null;
    }

    public override void OnTick()
    {
        try
        {
            SelectLibrary();
            if (!_settingsRead) ReadSettings();
            if (!_resolved) Resolve();
            ReadConfig();
            var controller = Game.GetPlayerController(0);
            var pawn = controller is { IsValid: true } ? controller.Pawn as RPawnPlayer : null;
            bool onFoot = controller is { IsValid: true, bCinematicMode: false } &&
                pawn is { IsValid: true, Health: > 0, DrivenVehicle: null };
            _controller = onFoot ? controller : null;
            _pawn = onFoot ? pawn : null;
            _gadget = onFoot ? controller!.GetCurrentGadget() : null;
            if (onFoot && HandFingerRig.IsUsingGadget(controller!, _gadget)) _lastGadgetUse = Environment.TickCount64;
            bool pose = onFoot && Enabled;
            // GADGETEQUIP (capture 2026-11-19): the gadget stance (RHDIdle, HarpoonAim, FreezeBlastIdle ...) is one full-body
            // pose that also plays the equip animation and sound and puts the gadget in the hand ~0.2 s in. Let it run until
            // the gadget is in the hand, then answer "no gadget pose" so the body returns to the normal idle / walk; the
            // gadget stays in the right hand (HoldInHand). GetGadgetPose's out values cannot pass through a redirect, so
            // the redirect is attached only for that second phase.
            // GADGETHOLD (2026-11-19: "override any native animations ... the hand only using the native holding pose"):
            // a gadget whose native hold is recorded gets no gadget stance at all, from the first frame. The first use of a
            // gadget without one lets its stance play until the gadget is in the hand, records the right hand's fingers
            // from the animation, saves them, and switches the stance off. A capture that cannot finish gives up after
            // CaptureGiveUpMs and the hand takes a full grip.
            bool inHand = false;
            string stanceNow = "";
            try
            {
                inHand = pose && _gadget is { IsValid: true } g && g.IsGadgetAttachedToHand();
                stanceNow = pose && pawn!.Anim is { IsValid: true } a ? a.GetMovementStance().ToString() : "";
            }
            catch { }
            long nowMs = Environment.TickCount64;
            string gadgetName = ClassName(_gadget);
            bool active = pose && ActiveUse();
            if (!active) { _inHandSince = 0; _captureSince = 0; BodyOverride = false; }
            else if (HaveHold(gadgetName)) BodyOverride = true;
            else if (!BodyOverride)
            {
                if (_captureSince == 0) _captureSince = nowMs;
                bool gadgetStance = stanceNow is not ("" or "Standing" or "Crouching" or "None");
                if (_holdsFamily != 0 && (!inHand || !gadgetStance)) _inHandSince = 0;
                if (inHand && gadgetStance && _inHandSince == 0) _inHandSince = nowMs;
                if (_inHandSince != 0 && nowMs - _inHandSince >= EquipSettleMs)
                {
                    var hold = HandFingerRig.Active?.CaptureRightHold();
                    var offsets = CaptureOffsets(pawn!, _gadget!);
                    if (hold != null && (_holdsFamily == 0 || offsets.Count != 0)) SaveHold(gadgetName, hold, offsets, stanceNow);
                    else Write($"hold capture failed for {gadgetName} (finger rig not ready)");
                    BodyOverride = _holdsFamily == 0 || HaveHold(gadgetName);
                    if (!BodyOverride) _inHandSince = nowMs;
                }
                else if (nowMs - _captureSince >= CaptureGiveUpMs)
                {
                    _captureSince = nowMs;
                    Write($"hold capture gave up for {gadgetName}: inHand={inHand} stance={stanceNow}");
                    BodyOverride = _holdsFamily == 0;
                }
            }
            // GADGETRELEASE (log 2026-11-20: 15 ms after LT was released the stance came back as StandingBatarang and the
            // game re-attached the gadget - its own put-away runs through the gadget stance). A recorded gadget keeps its
            // stance blocked the whole time on foot; only a gadget's one-time recording lets the stance through.
            bool blockStance = BodyOverride || (pose && HaveHold(gadgetName));
            Sync(pose && On(MaskGetGadgetPose) && blockStance ? controller : null, pose ? pawn : null, pose ? pawn!.Anim : null, pose ? _gadget : null);
            if (onFoot && !GadgetInUse() && pawn!.GetWeaponStance() is var stance) LastNormalWeaponStance = stance;
            ReportGadget(onFoot ? ClassName(_gadget) : "none");
            UpdateKeepIk(onFoot ? pawn : null, onFoot ? _gadget : null);
            HoldInHand(onFoot ? pawn : null);
            MirrorLeftGadgetAnim(onFoot ? pawn : null, onFoot ? _gadget : null);
            LogState(onFoot ? controller : null, onFoot ? pawn : null);
            AimTarget(onFoot ? controller : null, onFoot ? pawn : null);
            // GADGETAIM3: the controller is no longer turned toward the aim point (it is the game's own view and body
            // facing); hand aim answers the game's aim questions through the redirects below instead.
            PublishAiming(onFoot ? controller : null);
            LogReticle();
            if (!_soundsMapped && onFoot) MapSounds();
            Summary();
        }
        catch (Exception e)
        {
            Write("tick error, overrides detached: " + e.Message);
            DetachAll();
        }
    }

    private void Resolve()
    {
        _resolved = true;
        var runtime = GetModuleHandleW("dinput8Hooked.dll");
        if (runtime == IntPtr.Zero) runtime = GetModuleHandleW("dinput8.dll");
        if (runtime == IntPtr.Zero) { Write("hand aim off: runtime not loaded"); return; }
        _config = (delegate* unmanaged<int*, int*, void>)GetProcAddress(runtime, "akvr_gadget_pose_config");
        _current = (delegate* unmanaged<byte*, void>)GetProcAddress(runtime, "akvr_gadget_current");
        _gadgetHudHand = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_gadget_hud_hand");
        _mode = (delegate* unmanaged<byte*, int>)GetProcAddress(runtime, "akvr_gadget_aim_mode");
        _useIkMode = (delegate* unmanaged<byte*, int>)GetProcAddress(runtime, "akvr_gadget_use_ik_mode");
        _keepIkNow = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_gadget_keep_ik_now");
        _target = (delegate* unmanaged<float, float, float, float, void>)GetProcAddress(runtime, "akvr_gadget_aim_target");
        _handRay = (delegate* unmanaged<Vector3*, Vector3*, Vector3*, float*, int>)GetProcAddress(runtime, "akvr_gadget_hand_ray");
        _aimDiag = (delegate* unmanaged<int*, int>)GetProcAddress(runtime, "akvr_gadget_aim_diag");
        _reticleStatus = (delegate* unmanaged<byte*, int, int>)GetProcAddress(runtime, "akvr_gadget_reticle_status");
        _reticleDraws = (delegate* unmanaged<int>)GetProcAddress(runtime, "akvr_gadget_reticle_draws");
        _readGaze = (delegate* unmanaged<Gaze*, uint>)GetProcAddress(runtime, "akvr_gaze_read_v1");
        Write($"runtime exports config={_config != null} current={_current != null} mode={_mode != null} " +
            $"target={_target != null} handRay={_handRay != null} gaze={_readGaze != null}");
    }

    // The runtime owns these settings (its panel saves them); the ini read above is only the start-up value.
    private void ReadConfig()
    {
        long now = Environment.TickCount64;
        if (_config == null || now < _nextConfig) return;
        _nextConfig = now + 500;
        int on = 1, mask = Mask;
        _config(&on, &mask);
        if (on != 0 != Enabled || mask != Mask)
            Write($"config gadget_native_pose={on} gadget_pose_mask={mask}");
        Enabled = on != 0;
        Mask = mask;
    }

    private static byte[] Ansi(string text)
    {
        var bytes = new byte[text.Length + 1];
        for (int i = 0; i < text.Length; i++) bytes[i] = text[i] < 128 ? (byte)text[i] : (byte)'?';
        return bytes;
    }

    private void ReportGadget(string name)
    {
        if (name == "?" ) return;
        if (name == "none") name = "";
        if (name == _reported || _current == null) return;
        _reported = name;
        fixed (byte* p = Ansi(name)) _current(p);
    }

    private int ModeFor(string name)
    {
        if (_mode == null || name.Length == 0) return 0;
        fixed (byte* p = Ansi(name)) return _mode(p);
    }

    // GADGETKEEPIK: per-gadget choice (panel: Gadgets -> native anim / keep IK). When on, tracked arms, fingers,
    // torso and first-person level view stay active through the gadget's trigger special moves instead of pausing.
    internal static bool KeepIkActive { get; private set; }
    internal static bool KeepIkBodyHold { get; private set; }
    private bool _lastKeepIk;
    private bool _lastBodyHold;
    private static long _keepIkFireLatchUntil;
    private static long _keepIkPostHoldUntil;
    private static long _keepIkMaxTransitionUntil;
    private static Rotator? _keepIkSavedRot;
    private static delegate* unmanaged<nint, int, int> _bodyPoseHold;
    private static delegate* unmanaged<uint> _bodyPoseHoldCount;
    private static long _nextBodyHoldResolve;
    private static uint _bodyHoldStartCount;

    private static void ResolveBodyPoseHold()
    {
        if (_bodyPoseHold != null || Environment.TickCount64 < _nextBodyHoldResolve) return;
        _nextBodyHoldResolve = Environment.TickCount64 + 2000;
        var module = GetModuleHandleW("AkvrArmRegistration.asi");
        if (module == IntPtr.Zero) return;
        _bodyPoseHold = (delegate* unmanaged<nint, int, int>)GetProcAddress(module, "akvr_body_pose_hold");
        _bodyPoseHoldCount = (delegate* unmanaged<uint>)GetProcAddress(module, "akvr_body_pose_hold_count");
    }

    internal static void EngageKeepIkFireHold()
    {
        if (!KeepIkActive || _pawn is not { IsValid: true } pawn || pawn.Mesh is not { IsValid: true } mesh) return;
        _keepIkFireLatchUntil = Environment.TickCount64 + 350;
        _keepIkSavedRot ??= pawn.Rotation;
        ResolveBodyPoseHold();
        if (_bodyPoseHold != null) _bodyPoseHold(mesh.Ptr, 1);
    }

    private bool UseIkFor(string name)
    {
        if (_useIkMode == null || name.Length == 0) return false;
        fixed (byte* p = Ansi(name)) return _useIkMode(p) != 0;
    }

    private void UpdateKeepIk(RPawnPlayer? pawn, RInventoryGadget? gadget)
    {
        bool on = false;
        bool bodyHold = false;
        bool gadgetMove = false;
        if (pawn is { IsValid: true } && Enabled && gadget is { IsValid: true })
        {
            string name = ClassName(gadget);
            if (UseIkFor(name))
            {
                var move = pawn.CurrentSpecialMove;
                gadgetMove = move is { IsValid: true } && IsGadgetSpecialMove(move);
                bool otherMove = move is { IsValid: true } && !gadgetMove;
                bool firing = SafeIsFiring(gadget);
                long now = Environment.TickCount64;
                bool latched = now < _keepIkFireLatchUntil;
                string moveStance = "";
                bool inTransition = false;
                try
                {
                    if (pawn.Anim is { IsValid: true } a)
                    {
                        moveStance = a.GetMovementStance().ToString();
                        inTransition = a.IsInAnyTransition() || a.PosePlayer.Changes.Count > 1;
                    }
                }
                catch { }
                // Only treat a non-normal movement stance (e.g. RHDIdle, HarpoonAim) as a gadget
                // stance when a gadget is actually in use; otherwise traversal stances like
                // railing balance, ladders, perches, or combat knockdowns would freeze the body.
                bool nonNormalStance = GadgetInUse() &&
                    moveStance is not ("" or "Standing" or "Crouching" or "Falling" or "None");
                bool coreHold = gadgetMove || firing || nonNormalStance || latched;
                if (coreHold)
                {
                    _keepIkPostHoldUntil = now + 450;
                    _keepIkMaxTransitionUntil = now + 1800;
                }
                bool walking = pawn.Velocity.LengthSquared() > 25f;
                bool tailHold = !walking && (now < _keepIkPostHoldUntil || (inTransition && now < _keepIkMaxTransitionUntil));
                if (!otherMove && !pawn.IsGrappling && !pawn.bGliding &&
                    (ActiveUse() || coreHold || tailHold))
                {
                    on = true;
                    bodyHold = coreHold || tailHold;
                    try
                    {
                        if (pawn.Anim is { IsValid: true } anim)
                        {
                            if (anim.WeaponOverlays.PlayingOverlays.Count > 0 || anim.AdditiveOverlays.PlayingOverlays.Count > 0)
                                anim.StopAllOverlaysInstantly();
                            if (bodyHold)
                            {
                                anim.OverrideYawVelocity(0f);
                                anim.OverrideTranslationVelocity(Vector3.Zero);
                            }
                        }
                    }
                    catch { }
                    if (bodyHold && !walking)
                    {
                        _keepIkSavedRot ??= pawn.Rotation;
                        try { pawn.SetRotation(_keepIkSavedRot.Value); } catch { }
                    }
                    else if (!bodyHold) _keepIkSavedRot = null;
                }
            }
        }
        if (!bodyHold) _keepIkSavedRot = null;
        KeepIkActive = on;
        KeepIkBodyHold = bodyHold;
        if (_keepIkNow != null) _keepIkNow(on ? 1 : 0);
        ResolveBodyPoseHold();
        if (_bodyPoseHold != null)
        {
            nint meshPtr = pawn is { IsValid: true } && pawn.Mesh is { IsValid: true } m ? m.Ptr : 0;
            _bodyPoseHold(meshPtr, bodyHold ? 1 : 0);
        }
        if (bodyHold != _lastBodyHold)
        {
            _lastBodyHold = bodyHold;
            uint count = _bodyPoseHoldCount != null ? _bodyPoseHoldCount() : 0;
            if (bodyHold)
            {
                _bodyHoldStartCount = count;
                Write($"body pose hold on ({ClassName(gadget)} move={ClassName(pawn?.CurrentSpecialMove)} hook={(_bodyPoseHold != null)})");
            }
            else
            {
                Write($"body pose hold off (applied={count - _bodyHoldStartCount} frames)");
            }
        }
        if (on != _lastKeepIk)
        {
            _lastKeepIk = on;
            Write($"gadget keep-IK {(on ? "on" : "off")} ({ClassName(gadget)})");
        }
    }

    // GADGETAIM: the aim ray while a gadget is in use - the right controller in hand mode, the headset view in
    // headset mode - traced into the world. The hit point drives the game's aim camera (hand mode only) and the
    // reticle's depth (both modes).
    private void AimTarget(RPlayerController? controller, RPawnPlayer? pawn)
    {
        if (_target == null) return;
        if (controller == null || pawn == null || !GadgetInUse())
        {
            if (_targetLive) { _target(0, 0, 0, 0); _targetLive = false; }
            return;
        }
        int mode = ModeFor(_reported);
        _aimMode = mode;
        Vector3 origin = default, ray = default, pawnAtView = default;
        float units = 0;
        bool handRay = _handRay != null && _handRay(&origin, &ray, &pawnAtView, &units) == 1 && Finite(origin) &&
            Finite(ray) && units > 0 && ray.LengthSquared() > .5f;
        Vector3 start, dir;
        string source;
        if (!(_gadget is RSmokeBomb && mode == 0) &&
            Environment.TickCount64 < _throwAimUntil && Finite(_throwOrigin) && Finite(_throwDir) && _throwDir.LengthSquared() > .5f)
        {
            start = _throwOrigin;
            dir = Vector3.Normalize(_throwDir);
            source = "throw swing";
            if (!handRay) units = 100f;
            _aimMode = 1;
        }
        else if (mode == 1)
        {
            // GADGETALIGN: the gadget in the hand aims along its own muzzle (a socket of its mesh), which is where it
            // visibly points; the controller's aim ray is only the fallback.
            // CRASHFIX2 (2026-11-20: three crashes right after the Smoke Bomb left a holster, last line "barrel axis
            // loaded"): a gadget ray is used only when it starts near Batman and is finite, else the controller ray.
            // CRASHHUNT stage 3: never read the gadget model for its aim (controller ray only)
            bool modelRay = _gadget is not RSmokeBomb && !(HolsterHeld() && HolsterSafeStage >= 3);
            if (modelRay && MuzzleRay(_gadget!, out start, out dir, out string socket) && SaneRay(pawn, start, dir, "muzzle"))
            {
                source = "gadget " + socket;
                if (!handRay) units = 100f;
                if (handRay && Environment.TickCount64 >= _nextAimLog)
                    source += $" ({MathF.Acos(Math.Clamp(Vector3.Dot(dir, Vector3.Normalize(ray)), -1f, 1f)) * 180f / MathF.PI:F0}deg from the controller ray)";
            }
            else if (modelRay && BarrelRay(_gadget!, out start, out dir) && SaneRay(pawn, start, dir, "barrel"))
            {
                source = $"gadget barrel axis ({_axisSamples} muzzle samples)";
                if (!handRay) units = 100f;
            }
            else if (handRay)
            {
                // The view is from the camera pass; carry the ray with the pawn as the arm IK does.
                Vector3 carry = pawn.Location - pawnAtView;
                start = origin + (carry.LengthSquared() <= 150f * 150f ? carry : Vector3.Zero);
                dir = Vector3.Normalize(ray);
                source = "hand";
            }
            else
            {
                if (_targetLive) { _target(0, 0, 0, 0); _targetLive = false; }
                return;
            }
        }
        else
        {
            Gaze g;
            if (_readGaze != null && _readGaze(&g) != 0 && Finite(g.Position) && Finite(g.Direction) && g.Direction.LengthSquared() > .5f)
            {
                start = g.Position;
                dir = Vector3.Normalize(g.Direction);
                source = "headset gaze";
            }
            else
            {
                // While LT is held the game's camera keeps the head's rotation (AIMTRIGGER).
                controller.GetPlayerViewPoint(out start, out Rotator view);
                float yaw = view.Yaw * (MathF.PI / 180f), pitch = view.Pitch * (MathF.PI / 180f);
                dir = new Vector3(MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch));
                source = "game view";
            }
            if (!handRay) units = 100f;
        }
        // FastTrace sees only solid world geometry (the scene trace kept stopping on huge audio volumes). It answers
        // "is the way clear", so the hit distance is found by halving: 14 steps over 100 m is under 1 cm.
        Vector3 point = start + dir * AimRange;
        string hitName = "nothing";
        float near = MinAimMeters * units, far = AimRange;
        try
        {
            if (!SolidAimPathClear(pawn, start + dir * near, start + dir * far))
            {
                for (int step = 0; step < 14; step++)
                {
                    float mid = .5f * (near + far);
                    if (SolidAimPathClear(pawn, start + dir * near, start + dir * mid)) near = mid;
                    else far = mid;
                }
                point = start + dir * far;
                hitName = "world";
            }
        }
        catch (Exception e) { hitName = "trace error " + e.GetType().Name; }
        float meters = Vector3.Distance(start, point) / units;
        _aimPoint = point;
        _aimPointTick = Environment.TickCount64;
        _target(point.X, point.Y, point.Z, meters);
        _targetLive = true;
        long now = Environment.TickCount64;
        if (now >= _nextAimLog)
        {
            _nextAimLog = now + 1000;
            int headInAim = -1, handReadbacks = -1;
            if (_aimDiag != null) handReadbacks = _aimDiag(&headInAim);
            Write($"aim {_reported} from={source} dir=({dir.X:F2},{dir.Y:F2},{dir.Z:F2}) hit={hitName} {meters:F1}m attached={AttachedByUs} " +
                $"headInGameAim={headInAim} handAimedReadbacks={handReadbacks} reticleDraws={(_reticleDraws != null ? _reticleDraws() : -1)}");
        }
    }

    internal static bool SolidAimPathClear(Actor source, Vector3 start, Vector3 end) =>
        source.FastTrace(end, start, Vector3.Zero, false);

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static readonly HashSet<string> s_insaneLogged = new();
    private static bool SaneRay(RPawnPlayer pawn, Vector3 start, Vector3 dir, string kind)
    {
        bool ok = Finite(start) && Finite(dir) && dir.LengthSquared() > .5f && dir.LengthSquared() < 1.5f &&
            Vector3.DistanceSquared(start, pawn.Location) < 250f * 250f;   // within ~2.5 m of Batman
        if (!ok && s_insaneLogged.Add(ClassName(_gadget) + kind))
            Write($"{kind} ray of {ClassName(_gadget)} rejected: start=({start.X:F0},{start.Y:F0},{start.Z:F0}) " +
                $"pawn=({pawn.Location.X:F0},{pawn.Location.Y:F0},{pawn.Location.Z:F0}) dir=({dir.X:F2},{dir.Y:F2},{dir.Z:F2}) - using the controller ray");
        return ok;
    }

    // GADGETALIGN2 (2026-11-20: gadgets without a muzzle socket aimed along the controller ray, not along the gadget):
    // every gadget model hangs from the same weapon bone (Gundummy), which the native aim animations line up with the
    // target, so the barrel points the same way in every gadget model's own frame. The muzzle gadgets (Batclaw, Magnetic
    // Blast) measure that direction each time they are aimed; gadgets without a muzzle aim along it from their model.
    // Saved in akn\hand-poses\gadget_aim_axis.json.
    private static Vector3 _axisSum;
    private static int _axisSamples;
    private static bool _axisLoaded;
    private static long _nextAxisSave, _nextAxisLog;
    private const string AxisFile = "gadget_aim_axis.json";

    private static void LoadAxis()
    {
        if (_axisLoaded) return;
        _axisLoaded = true;
        var saved = HandPoseFiles.Read<GadgetAimAxis>(HoldsDirectory(), AxisFile);
        if (saved is { Samples: > 0 } && saved.Axis is { Length: 3 })
        {
            _axisSum = new Vector3(saved.Axis[0], saved.Axis[1], saved.Axis[2]) * Math.Min(saved.Samples, 200);
            _axisSamples = Math.Min(saved.Samples, 200);
            Write($"barrel axis loaded: ({saved.Axis[0]:F2},{saved.Axis[1]:F2},{saved.Axis[2]:F2}) from {saved.Samples} samples");
        }
    }

    private static void LearnBarrelAxis(string gadget, SkeletalMeshComponent mesh, Vector3 muzzleDir)
    {
        LoadAxis();
        var q = FromRotator(mesh.GetRotation());
        var local = Vector3.Normalize(Vector3.Transform(muzzleDir, Quaternion.Conjugate(q)));
        if (!Finite(local)) return;
        if (_axisSamples >= 200) { _axisSum *= 199f / 200f; _axisSamples = 199; }
        _axisSum += local;
        ++_axisSamples;
        long now = Environment.TickCount64;
        if (now >= _nextAxisLog)
        {
            _nextAxisLog = now + 2000;
            var avg = Vector3.Normalize(_axisSum);
            Write($"barrel axis sample from {gadget}: ({local.X:F2},{local.Y:F2},{local.Z:F2}) average ({avg.X:F2},{avg.Y:F2},{avg.Z:F2}) n={_axisSamples}");
        }
        if (now >= _nextAxisSave)
        {
            _nextAxisSave = now + 5000;
            var avg = Vector3.Normalize(_axisSum);
            try { HandPoseFiles.Write(HoldsDirectory(), AxisFile, new GadgetAimAxis { Axis = [avg.X, avg.Y, avg.Z], Samples = _axisSamples }); }
            catch (Exception e) { Write("barrel axis save error: " + e.Message); }
        }
    }

    private static bool BarrelRay(RInventoryGadget gadget, out Vector3 start, out Vector3 dir)
    {
        start = dir = default;
        LoadAxis();
        if (_axisSamples < 5 || gadget.Mesh is not { IsValid: true } mesh) return false;
        var local = Vector3.Normalize(_axisSum);
        dir = Vector3.Normalize(Vector3.Transform(local, FromRotator(mesh.GetRotation())));
        start = mesh.GetPosition();
        return Finite(start) && Finite(dir);
    }

    // GADGETALIGN: each gadget's muzzle socket, chosen once from its mesh's sockets by name (all listed in the log).
    private static readonly string[] s_muzzleWords = ["Muzzle", "Barrel", "Nozzle", "Fire", "Launch", "Shoot", "Tip", "Spray", "Projectile", "Front", "Claw", "Hook"];
    private static readonly Dictionary<string, (string socket, bool mesh2)> s_muzzles = new();
    internal static bool MuzzleRay(RInventoryGadget gadget, out Vector3 start, out Vector3 dir, out string socket)
    {
        start = dir = default; socket = "";
        string name = ClassName(gadget);
        try
        {
            if (!s_muzzles.TryGetValue(name, out var chosen))
            {
                chosen = ("", false);
                var all = new List<string>();
                int best = int.MaxValue;
                foreach (var (mesh, second) in new[] { (gadget.Mesh, false), (gadget.Mesh2, true) })
                {
                    if (mesh is not { IsValid: true } || mesh.SkeletalMesh is not { IsValid: true } skeletal) continue;
                    var sockets = skeletal.Sockets;
                    for (int i = 0; i < sockets.Count; i++)
                    {
                        if (sockets[i] is not { IsValid: true } s) continue;
                        string n = s.SocketName.ToString();
                        all.Add((second ? "Mesh2:" : "") + n + "@" + s.BoneName);
                        int rank = Array.FindIndex(s_muzzleWords, w => n.Contains(w, StringComparison.OrdinalIgnoreCase));
                        if (rank >= 0 && rank < best) { best = rank; chosen = (n, second); }
                    }
                }
                s_muzzles[name] = chosen;
                Write($"sockets of {name}: {(all.Count > 0 ? string.Join(", ", all) : "none")} -> muzzle {(chosen.socket.Length > 0 ? chosen.socket : "none (controller ray)")}");
            }
            if (chosen.socket.Length == 0) return false;
            var part = chosen.mesh2 ? gadget.Mesh2 : gadget.Mesh;
            if (part is not { IsValid: true } m ||
                !m.GetSocketWorldLocationAndRotation(new FName(chosen.socket), out start, out Rotator r, 0)) return false;
            float yaw = r.Yaw * (MathF.PI / 180f), pitch = r.Pitch * (MathF.PI / 180f);
            dir = new Vector3(MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch));
            socket = chosen.socket;
            if (!Finite(start) || !Finite(dir)) return false;
            if (chosen.socket == "Muzzle") LearnBarrelAxis(name, m, dir);
            return true;
        }
        catch (Exception e) { Write($"muzzle error {name}: {e.Message}"); s_muzzles[name] = ("", false); return false; }
    }

    // GADGETHOLD: with the gadget stance off, the game's equip animation (which attaches the gadget to the hand)
    // never plays. Attach it to the right hand ourselves while it is used, and give the right hand a holding grip
    // (HandFingerRig.HoldRight); put it back on the belt afterwards. The Batarang has its own script.
    private static RInventoryGadget? _held;
    private static long _nextAttach;
    private static bool _equipCalled;   // the native equip call was made for this hold

    // GADGETOFFSET: AttachToHand puts the gadget on a weapon bone (Gundummy / Gundummy02) that the gadget stance
    // animation moves into the palm. Without the stance that bone stays by the forearm. The recording keeps where the
    // weapon bone sits relative to the nearer hand, in the animation itself (LocalAtoms, before any IK); here the
    // gadget's meshes are re-attached straight to that hand bone at that offset, so they follow the tracked hand.
    private static bool Reroute(RPawnPlayer pawn, RInventoryGadget gadget, int side = 1)
    {
        var recorded = _holds != null && _holds.Offsets.TryGetValue(ClassName(gadget), out var list) ? list : null;
        if (recorded == null || recorded.Count == 0 || pawn.Mesh is not { IsValid: true } mesh) return false;
        string gadgetName = ClassName(gadget);
        var offsets = side == 0 ? recorded.ConvertAll(o => MirrorOffset(o, gadgetName)) : recorded;
        var moves = new List<(ActorComponent component, HoldOffset offset, Vector3 location, Rotator rotation, Vector3 scale)>();
        var attachments = mesh.Attachments;
        for (int i = 0; i < attachments.Count; i++)
        {
            var a = attachments[i];
            if (a.Component is not { IsValid: true } component || !IsGadgetPart(component, gadget)) continue;
            var bone = a.BoneName.ToString();
            var offset = offsets.Find(o => o.Bone == bone);
            if (offset?.Hand == bone) continue;
            // LEFTUSE (2026-11-21: a left-hand gadget jumped to the right hand when used - the game's use/fire moves
            // (LineLauncherLoop) re-attach it to the right weapon bone Gundummy): a part on the other hand's weapon
            // bone goes to the holding hand at that hand's offset.
            if (offset == null && bone == (side == 0 ? "Gundummy" : "Gundummy02"))
                offset = offsets.Find(o => o.Bone == (side == 0 ? "Gundummy02" : "Gundummy"));
            if (offset == null) continue;   // already on a hand bone, or a part that does not follow a weapon bone
            moves.Add((component, offset, a.RelativeLocation, a.RelativeRotation, a.RelativeScale));
        }
        foreach (var (component, offset, location, rotation, scale) in moves)
        {
            var q = Quaternion.Normalize(new Quaternion(offset.Q[0], offset.Q[1], offset.Q[2], offset.Q[3]));
            var t = new Vector3(offset.T[0], offset.T[1], offset.T[2]);
            var newLocation = t + Vector3.Transform(location, q);
            var newRotation = ToRotator(q * FromRotator(rotation));
            mesh.DetachComponent(component);
            mesh.AttachComponent(component, new FName(offset.Hand), newLocation, newRotation,
                scale == Vector3.Zero ? Vector3.One : scale);
        }
        if (moves.Count > 0) Write($"gadget moved onto the hand: {ClassName(gadget)} parts={moves.Count}");
        return moves.Count > 0;
    }

    // GADGETHOLSTERS: the recorded right-hand offset seen from the left hand. The Biped hands are mirror images
    // across their local XY plane (the finger rig mirrors rotations the same way: -x, -y, z, w), so the weapon bone
    // and hand swap sides and the offset flips z. Panel fine-tuning comes later (docs step 8).
    // GADGETHOLSTERS step 5: where the gadget's main part sits in a hand (right recorded, left mirrored).
    internal static bool HandPose(RInventoryGadget gadget, int side, out string handBone, out Vector3 t, out Quaternion q)
    {
        handBone = ""; t = default; q = Quaternion.Identity;
        SelectLibrary();
        LoadHolds();
        if (!_holds.Offsets.TryGetValue(ClassName(gadget), out var list)) return false;
        var right = list.Find(o => o.Bone == "Gundummy") ?? (_holdsFamily == 0 ? null : list.Find(o => o.Hand == "Bip01_R_Hand"));
        if (right == null) return false;
        var o = side == 0 ? MirrorOffset(right, ClassName(gadget)) : right;
        handBone = o.Hand;
        t = new Vector3(o.T[0], o.T[1], o.T[2]);
        q = Quaternion.Normalize(new Quaternion(o.Q[0], o.Q[1], o.Q[2], o.Q[3]));
        return true;
    }

    // GADGETHOLSTERS step 8 (2026-11-20: left-hand gadgets were upside down): a rigid gadget cannot be mirrored, so
    // the mirrored rotation leaves it flipped about its barrel. The barrel is the gadget's local +X (learned axis
    // (1,0,0), gadget_aim_axis.json), so a half-turn about local X puts it upright; then the panel fine-tune.
    private static readonly float[] s_leftAdjust = new float[6];
    private static int _leftAdjustGeneration;
    private static long _nextLeftAdjust;
    private static bool _leftAdjustChanged;
    private static delegate* unmanaged<float*, int> _readLeftAdjust;
    private static bool _leftAdjustResolved;
    private static void ReadLeftAdjust()
    {
        long now = Environment.TickCount64;
        if (now < _nextLeftAdjust) return;
        _nextLeftAdjust = now + 250;
        if (!_leftAdjustResolved)
        {
            _leftAdjustResolved = true;
            var runtime = GetModuleHandleW("dinput8Hooked.dll");
            if (runtime == IntPtr.Zero) runtime = GetModuleHandleW("dinput8.dll");
            if (runtime != IntPtr.Zero) _readLeftAdjust = (delegate* unmanaged<float*, int>)GetProcAddress(runtime, "akvr_left_hand_adjust_read");
        }
        if (_readLeftAdjust == null) return;
        float* six = stackalloc float[6];
        int generation = _readLeftAdjust(six);
        if (generation == _leftAdjustGeneration) return;
        _leftAdjustGeneration = generation;
        for (int i = 0; i < 6; i++) s_leftAdjust[i] = six[i];
        _leftAdjustChanged = true;
        Write($"left-hand fine-tune: shift ({six[0]:F1},{six[1]:F1},{six[2]:F1}) rotate ({six[3]:F0},{six[4]:F0},{six[5]:F0})");
    }

    // BATARANGLEFT (2026-11-20: the left-hand Batarang was flipped compared to the right): the mirrored rotation
    // reflects the gadget across its own local Z. A gun is symmetric across its local Y instead, so it needs the
    // half-turn about the barrel (X) to come out upright. A Batarang is a flat, mirror-symmetric blade, and that
    // half-turn turns it over, so it takes the straight mirror. Other gadgets keep the barrel half-turn.
    private static readonly HashSet<string> s_noLeftFlip = new() { "RBatarangBm", "RBatarang_Controllable", "RBatarang_MultiTarget" };

    private static HoldOffset MirrorOffset(HoldOffset o, string gadget)
    {
        var mirrored = new Quaternion(-o.Q[0], -o.Q[1], o.Q[2], o.Q[3]);
        var flip = s_noLeftFlip.Contains(gadget)
            ? Quaternion.Identity
            : new Quaternion(1, 0, 0, 0);   // 180 degrees about the gadget's local X (its barrel)
        var adjust = FromRotator(new Rotator(s_leftAdjust[3], s_leftAdjust[4], s_leftAdjust[5]));
        var q = Quaternion.Normalize(mirrored * flip * adjust);
        return new HoldOffset
        {
            Bone = o.Bone == "Gundummy" ? "Gundummy02" : o.Bone == "Gundummy02" ? "Gundummy" : o.Bone,
            Hand = o.Hand == "Bip01_R_Hand" ? "Bip01_L_Hand" : o.Hand == "Bip01_L_Hand" ? "Bip01_R_Hand" : o.Hand,
            T = [o.T[0] + s_leftAdjust[0], o.T[1] + s_leftAdjust[1], -o.T[2] + s_leftAdjust[2]],
            Q = [q.X, q.Y, q.Z, q.W],
        };
    }

    private static bool IsGadgetPart(ActorComponent component, RInventoryGadget gadget)
    {
        if (component.Owner?.Ptr == gadget.Ptr) return true;
        nint ptr = component.Ptr;
        if (gadget is RBatarang_MultiTarget multi &&
            (multi.ExtraBatarangMeshes_0?.Ptr == ptr || multi.ExtraBatarangMeshes_1?.Ptr == ptr)) return true;
        return (gadget.Mesh is { IsValid: true } m && m.Ptr == ptr) || (gadget.Mesh2 is { IsValid: true } m2 && m2.Ptr == ptr);
    }

    // GADGETLINK: how the gadget's meshes follow the pawn - attached to a bone, or sharing the pawn's bones
    // (ParentAnimComponent). Logged once per gadget, to choose how the weapon bone offset is applied.
    private static readonly HashSet<string> s_described = new();
    private static void DescribeLink(SkeletalMeshComponent pawnMesh, RInventoryGadget gadget)
    {
        string name = ClassName(gadget);
        if (!s_described.Add(name)) return;
        try
        {
            var parts = new List<string>();
            foreach (var (label, m) in new[] { ("Mesh", gadget.Mesh), ("Mesh2", gadget.Mesh2) })
            {
                if (m is not { IsValid: true }) { parts.Add($"{label}=none"); continue; }
                string parent = m.ParentAnimComponent is { IsValid: true } pa ? (pa.Ptr == pawnMesh.Ptr ? "pawn mesh" : ClassName(pa)) : "none";
                parts.Add($"{label}: owner={ClassName(m.Owner)} parentAnim={parent} mode={m.ParentAnimComponentMode} hidden={m.HiddenGame}");
            }
            var attached = new List<string>();
            var attachments = pawnMesh.Attachments;
            for (int i = 0; i < attachments.Count; i++)
            {
                var a = attachments[i];
                if (a.Component is { IsValid: true } c)
                    attached.Add($"{ClassName(c)}/{ClassName(c.Owner)}@{a.BoneName}{(IsGadgetPart(c, gadget) ? "*" : "")}");
            }
            string bone = gadget.CurrEquippedBoneName.ToString();
            Write($"link {name}: {string.Join("; ", parts)} | equipped={bone}/{gadget.CurrEquippedBoneName2} " +
                $"boneParent={pawnMesh.GetParentBone(gadget.CurrEquippedBoneName)} boneIndex={pawnMesh.MatchRefBone(gadget.CurrEquippedBoneName)} " +
                $"handIndex={pawnMesh.MatchRefBone(new FName("Bip01_R_Hand"))} | pawn attachments ({attached.Count}): {string.Join(", ", attached)}");
        }
        catch (Exception e) { Write($"link {name}: error {e.Message}"); }
    }

    private static List<HoldOffset> CaptureOffsets(RPawnPlayer pawn, RInventoryGadget gadget)
    {
        var result = new List<HoldOffset>();
        try
        {
            if (pawn.Mesh is not { IsValid: true } mesh) return result;
            var bones = new HashSet<string>();
            foreach (var equipped in new[] { gadget.CurrEquippedBoneName, gadget.CurrEquippedBoneName2 })
                if (equipped != FName.None) bones.Add(equipped.ToString());
            var attachments = mesh.Attachments;
            for (int i = 0; i < attachments.Count; i++)
                if (attachments[i].Component is { IsValid: true } c && IsGadgetPart(c, gadget))
                    bones.Add(attachments[i].BoneName.ToString());
            DescribeLink(mesh, gadget);
            if (!AnimTransform(mesh, "Bip01_R_Hand", out var rightT, out var rightQ) ||
                !AnimTransform(mesh, "Bip01_L_Hand", out var leftT, out var leftQ)) return result;
            foreach (var bone in bones)
            {
                if (_holdsFamily != 0 && !HandMount(mesh, bone)) continue;
                if ((_holdsFamily == 0 && bone.EndsWith("_Hand", StringComparison.OrdinalIgnoreCase)) || !AnimTransform(mesh, bone, out var t, out var q)) continue;
                bool right = Vector3.DistanceSquared(t, rightT) <= Vector3.DistanceSquared(t, leftT);
                if (_holdsFamily != 0)
                {
                    var mount = new FName(bone);
                    if (bone is "Gundummy" or "Bip01_R_Hand" || mesh.BoneIsChildOf(mount, new FName("Bip01_R_Hand"))) right = true;
                    else if (bone is "Gundummy02" or "Bip01_L_Hand" || mesh.BoneIsChildOf(mount, new FName("Bip01_L_Hand"))) right = false;
                }
                var handT = right ? rightT : leftT;
                var handQ = right ? rightQ : leftQ;
                var inverse = Quaternion.Conjugate(handQ);
                var relT = Vector3.Transform(t - handT, inverse);
                var relQ = Quaternion.Normalize(inverse * q);
                result.Add(new HoldOffset
                {
                    Bone = bone, Hand = right ? "Bip01_R_Hand" : "Bip01_L_Hand",
                    T = [relT.X, relT.Y, relT.Z], Q = [relQ.X, relQ.Y, relQ.Z, relQ.W],
                });
            }
        }
        catch (Exception e) { Write("offset capture error: " + e.Message); }
        return result;
    }

    // The bone's transform from the animation alone (parent-space LocalAtoms chained to the root).
    private static bool AnimTransform(SkeletalMeshComponent mesh, string boneName, out Vector3 t, out Quaternion q)
    {
        t = default; q = Quaternion.Identity;
        var atoms = mesh.LocalAtoms;
        if (atoms.Stride != 32 || atoms.Count <= 0 || atoms.Count > atoms.Capacity) return false;
        var chain = new List<int>();
        var name = new FName(boneName);
        for (int depth = 0; depth < 96; depth++)
        {
            int index = mesh.MatchRefBone(name);
            if (index < 0 || index >= atoms.Count) return false;
            chain.Add(index);
            var parent = mesh.GetParentBone(name);
            if (parent == FName.None || parent.ToString() == name.ToString()) break;
            name = parent;
        }
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var atom = atoms[chain[i]];
            var r = atom.Rotation;
            var local = new Quaternion(r.X, r.Y, r.Z, r.W);
            if (local.LengthSquared() is not (>= .98f and <= 1.02f)) return false;
            float scale = float.IsFinite(atom.Scale) && atom.Scale > 0 ? atom.Scale : 1f;
            t += Vector3.Transform(atom.Translation * scale, q);
            q = Quaternion.Normalize(q * Quaternion.Normalize(local));
        }
        return Finite(t);
    }

    // The same rotator conventions the arm IK and finger rig use.
    internal static Quaternion FromRotator(Rotator r)
    {
        const float toRadians = MathF.PI / 180f;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, r.Yaw * toRadians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -r.Pitch * toRadians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -r.Roll * toRadians);
    }
    internal static Rotator ToRotator(Quaternion q)
    {
        var x = Vector3.Transform(Vector3.UnitX, q);
        var y = Vector3.Transform(Vector3.UnitY, q);
        var z = Vector3.Transform(Vector3.UnitZ, q);
        float yaw = MathF.Atan2(x.Y, x.X);
        float pitch = MathF.Atan2(x.Z, MathF.Sqrt(x.X * x.X + x.Y * x.Y));
        float roll = -MathF.Atan2(y.Z, z.Z);
        const float degrees = 180f / MathF.PI;
        return new Rotator(pitch * degrees, yaw * degrees, roll * degrees);
    }
    internal static bool AttachedByUs => _held is { IsValid: true };
    private void HoldInHand(RPawnPlayer? pawn)
    {
        var gadget = _gadget;
        bool want = pawn != null && Enabled && On(MaskHold) && BodyOverride && gadget is { IsValid: true } && ActiveUse();
        // Put the previous gadget back when it is no longer used (or another gadget is selected).
        if (_held is { IsValid: true } held && (!want || held.Ptr != gadget!.Ptr))
        {
            try
            {
                if (held.IsGadgetAttachedToHand() || (pawn?.Mesh is { IsValid: true } m && PartsOnHand(m, held) > 0))
                {
                    // parts we re-attached to a hand bone: AttachToBelt does not move components it did not attach
                    // (probe 2026-11-20), so take them off first; the holster script re-hangs holster gadgets
                    if (pawn?.Mesh is { IsValid: true } pm) DetachHandParts(pm, held);
                    held.AttachToBelt();
                    if (pawn != null) PlayGadgetSound(pawn, held, false);
                }
                Write($"gadget back on the belt: {ClassName(held)}");
            }
            catch (Exception e) { Write("belt error: " + e.Message); }
            _held = null;
        }
        if (_held is not { IsValid: true }) _held = null;
        if (!want) _equipCalled = false;
        if (want && pawn!.Mesh is { IsValid: true } mesh)
        {
            try
            {
                // GADGETHOLD2 (log 2026-11-19: after the first recording no gadget reached the hand - a global "moved"
                // flag stayed set): look at where the gadget's parts are every tick instead.
                long now = Environment.TickCount64;
                bool onHand = PartsOnHand(mesh, gadget!) > 0;
                if (!onHand && !gadget!.IsGadgetAttachedToHand() && now >= _nextAttach)
                {
                    // GADGETEQUIP2 (2026-11-20: "there is a sound that triggers when we equip ... it isn't happening"): the
                    // equip animation calls the controller's EquipGadget at the moment the gadget reaches the hand. Call it
                    // once ourselves; if the gadget is still not in the hand 150 ms later, attach it directly.
                    int side = HoldSide;
                    if (side == 0)
                    {   // left hand: the game's left weapon bone (probe F: Gundummy02, child of Bip01_L_Hand)
                        _nextAttach = now + 250;
                        gadget.AttachToHand(EquipBone(pawn, 0));
                        if (!_equipCalled) { _equipCalled = true; PlayGadgetSound(pawn, gadget, true); }
                        if (_held == null) Write($"gadget put in the left hand: {ClassName(gadget)} bone={gadget.CurrEquippedBoneName}");
                    }
                    else if (!On(MaskNoNativeEquip) && !_equipCalled && _controller is { IsValid: true } controller)
                    {
                        _equipCalled = true;
                        _nextAttach = now + 150;
                        controller.EquipGadget();
                        // Guard against a mirrored PosePlayer stance attaching a right-hand gadget to Gundummy02.
                        if (gadget.CurrEquippedBoneName.ToString() == "Gundummy02")
                            gadget.AttachToHand(EquipBone(pawn, 1));
                        PlayGadgetSound(pawn, gadget, true);
                        Write($"native equip call: {ClassName(gadget)} inHand={gadget.IsGadgetAttachedToHand()} bone={gadget.CurrEquippedBoneName}");
                    }
                    else
                    {
                        _nextAttach = now + 250;
                        gadget.AttachToHand(default);
                        if (On(MaskNoNativeEquip)) PlayGadgetSound(pawn, gadget, true);
                        if (_held == null) Write($"gadget put in the right hand: {ClassName(gadget)} bone={gadget.CurrEquippedBoneName} hold={(HoldFor(ClassName(gadget)) != null ? "native" : "grip")}");
                    }
                }
                _held = gadget;
                if (!(HolsterHeld() && HolsterSafeStage >= 1))   // CRASHHUNT stage 1+: the game's own equip only
                    Reroute(pawn, gadget!, HoldSide);   // parts still on a weapon bone move onto the hand at the recorded offset
            }
            catch (Exception e) { Write("hand attach error: " + e.Message); }
        }
        int holdSide = HoldSide;
        ReadLeftAdjust();
        if (_leftAdjustChanged)
        {
            _leftAdjustChanged = false;
            if (want && holdSide == 0 && pawn?.Mesh is { IsValid: true } lm && gadget is { IsValid: true })
                foreach (var part in new[] { gadget.Mesh, gadget.Mesh2 })
                    if (part is { IsValid: true } && OnHandBone(lm, part)) lm.DetachComponent(part);   // re-attached next tick
        }
        var holdPose = want ? HoldFor(ClassName(gadget)) : null;
        HandFingerRig.HoldRight = want && holdSide == 1;
        HandFingerRig.HoldRightPose = HandFingerRig.HoldRight ? holdPose : null;
        HandFingerRig.HoldLeft = want && holdSide == 0;
        HandFingerRig.HoldLeftSource = HandFingerRig.HoldLeft ? holdPose : null;   // mirrored inside the rig
        FingerGadgetHold(want);
    }

    // GADGETHOLD: the finger plugin (AkvrArmRegistration.asi) refuses finger poses while the game's gadget-aim flags are
    // set. Tell it, every tick, that the gadget is held with our own hand pose.
    private delegate* unmanaged<int, void> _fingerGadgetHold;
    private long _nextFingerResolve;
    private bool _fingerHoldOn, _fingerHoldMissingLogged;
    private void FingerGadgetHold(bool on)
    {
        if (_fingerGadgetHold == null && Environment.TickCount64 >= _nextFingerResolve)
        {
            _nextFingerResolve = Environment.TickCount64 + 2000;
            var module = GetModuleHandleW("AkvrArmRegistration.asi");
            if (module != IntPtr.Zero)
                _fingerGadgetHold = (delegate* unmanaged<int, void>)GetProcAddress(module, "akvr_finger_gadget_hold");
            if (_fingerGadgetHold == null && on && !_fingerHoldMissingLogged)
            {
                _fingerHoldMissingLogged = true;
                Write("finger plugin has no akvr_finger_gadget_hold: the native hold cannot apply while aiming");
            }
        }
        if (_fingerGadgetHold == null) return;
        if (on || _fingerHoldOn) _fingerGadgetHold(on ? 1 : 0);
        if (on != _fingerHoldOn) Write($"finger plugin gadget hold {(on ? "on" : "off")}");
        _fingerHoldOn = on;
    }

    internal static void DetachHandParts(SkeletalMeshComponent mesh, RInventoryGadget gadget)
    {
        if (gadget.Mesh is { IsValid: true } primary && OnHandBone(mesh, primary)) mesh.DetachComponent(primary);
        if (gadget.Mesh2 is { IsValid: true } secondary && OnHandBone(mesh, secondary)) mesh.DetachComponent(secondary);
        if (gadget is RBatarang_MultiTarget multi)
            foreach (var part in multi.ExtraBatarangMeshes)
                if (part is { IsValid: true } && OnHandBone(mesh, part)) mesh.DetachComponent(part);
    }

    private static bool OnHandBone(SkeletalMeshComponent mesh, ActorComponent part)
    {
        var attachments = mesh.Attachments;
        for (int i = 0; i < attachments.Count; i++)
            if (attachments[i].Component is { IsValid: true } c && c.Ptr == part.Ptr)
                return attachments[i].BoneName.ToString().EndsWith("_Hand", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static int PartsOnHand(SkeletalMeshComponent mesh, RInventoryGadget gadget)
    {
        int count = 0;
        var attachments = mesh.Attachments;
        for (int i = 0; i < attachments.Count; i++)
        {
            var a = attachments[i];
            if (a.Component is { IsValid: true } c && IsGadgetPart(c, gadget) &&
                a.BoneName.ToString().EndsWith("_Hand", StringComparison.OrdinalIgnoreCase)) ++count;
        }
        return count;
    }

    // GADGETAIM2 (log 2026-11-20: the aim camera write ran thousands of times but gadgets still did not follow): on foot
    // the game rebuilds its gadget aim camera from the controller's rotation every tick, so the controller is turned
    // toward the aim point (headset or right-hand ray) while a gadget is aimed, and its facing is put back after. In first
    // person the view turns only with the stick, so this does not turn what you see.
    private static Vector3 _aimPoint;
    private static long _aimPointTick;
    private static int _aimMode;
    private static Vector3 _throwOrigin, _throwDir;
    private static long _throwAimUntil;
    private static Vector3 _smokeRelease;
    private static Vector3 _smokeReleaseTarget;
    private static bool _smokeReleaseTargetValid;
    private static long _smokeReleaseUntil;
    private static bool _launchingForearmSmoke;
    internal static void SetSmokeRelease(Vector3 position, long durationMs)
    {
        if (!Finite(position)) return;
        _throwAimUntil = 0;
        _smokeRelease = position;
        _smokeReleaseTargetValid = _gadget is RSmokeBomb && _aimMode == 0 &&
            Environment.TickCount64 - _aimPointTick < 150 && Finite(_aimPoint);
        if (_smokeReleaseTargetValid) _smokeReleaseTarget = _aimPoint;
        _smokeReleaseUntil = Environment.TickCount64 + durationMs;
    }
    internal static void SetThrowAim(Vector3 origin, Vector3 dir, long durationMs = 480)
    {
        if (!Finite(origin) || !Finite(dir) || dir.LengthSquared() < .01f) return;
        _throwOrigin = origin;
        _throwDir = Vector3.Normalize(dir);
        _throwAimUntil = Environment.TickCount64 + durationMs;
    }

    // GADGETAIM3 2026-11-21 ("moving the controller also moves my head ... the character spinning or blocking rotation"):
    // turning the player controller toward the hand turned the game's own view, Batman's head and the body facing. The
    // aim questions a gadget asks are answered instead: where its shot goes (GetAdjustedAimFor), its aim-at rotation and
    // its aim-camera target. Only for a gadget set to the right hand, on foot, with a fresh hand target; everything else
    // gets the game's own answer. Each is logged, to see which ones the gadgets use.
    private static bool HandAimPoint(out Vector3 point)
    {
        point = _aimPoint;
        bool forearmSmoke = _gadget is RSmokeBomb smoke && GadgetHolsters.IsForearmSmokeHeld(smoke);
        if (forearmSmoke && _aimMode == 0 && _smokeReleaseTargetValid && Environment.TickCount64 < _smokeReleaseUntil)
        {
            point = _smokeReleaseTarget;
            return true;
        }
        return (_aimMode == 1 || forearmSmoke) && Enabled && _controller is { IsValid: true } && GadgetInUse() &&
            Environment.TickCount64 - _aimPointTick < 150 && Finite(point);
    }

    private static Rotator Toward(Vector3 from, Vector3 point, Rotator fallback)
    {
        var d = point - from;
        return Finite(d) && d.LengthSquared() > 1f ? Rotator.FromDirection(Vector3.Normalize(d)) : fallback;
    }

    [Redirect(typeof(PlayerController), nameof(PlayerController.GetAdjustedAimFor))]
    private static Rotator ControllerAimFor(PlayerController self, Weapon w, Vector3 startFireLoc)
    {
        var stock = self.GetAdjustedAimFor(w, startFireLoc);
        if (_controller?.Ptr != self.Ptr || !HandAimPoint(out var point)) return stock;
        var aim = Toward(startFireLoc, point, stock);
        Seen("GetAdjustedAimFor(controller)", $"from={V(startFireLoc)} stock yaw={stock.Yaw:F1} pitch={stock.Pitch:F1} -> yaw={aim.Yaw:F1} pitch={aim.Pitch:F1}");
        return aim;
    }

    [Redirect(typeof(Pawn), nameof(Pawn.GetAdjustedAimFor))]
    private static Rotator PawnAimFor(Pawn self, Weapon w, Vector3 startFireLoc)
    {
        var stock = self.GetAdjustedAimFor(w, startFireLoc);
        if (_pawn?.Ptr != self.Ptr || !HandAimPoint(out var point)) return stock;
        var aim = Toward(startFireLoc, point, stock);
        Seen("GetAdjustedAimFor(pawn)", $"from={V(startFireLoc)} -> yaw={aim.Yaw:F1} pitch={aim.Pitch:F1}");
        return aim;
    }

    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.GetAimAtRotation))]
    private static Rotator GadgetAimAtRotation(RInventoryGadget self)
    {
        var stock = self.GetAimAtRotation();
        if (_gadget?.Ptr != self.Ptr || !HandAimPoint(out var point) || _pawn is not { IsValid: true } pawn) return stock;
        var aim = Toward(pawn.Location, point, stock);
        Seen("GetAimAtRotation", $"{ClassName(self)} stock yaw={stock.Yaw:F1} -> yaw={aim.Yaw:F1} pitch={aim.Pitch:F1}");
        return aim;
    }

    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.GetFarAimCameraTarget))]
    private static Vector3 GadgetFarAimTarget(RProjectileGadgetBase self)
    {
        var stock = self.GetFarAimCameraTarget();
        if (_gadget?.Ptr != self.Ptr || !HandAimPoint(out var point)) return stock;
        Seen("GetFarAimCameraTarget", $"{ClassName(self)} stock={V(stock)} -> {V(point)}");
        return point;
    }

    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.GetLowAimCameraTarget))]
    private static Vector3 GadgetLowAimTarget(RProjectileGadgetBase self)
    {
        var stock = self.GetLowAimCameraTarget();
        if (_gadget?.Ptr != self.Ptr || !HandAimPoint(out var point)) return stock;
        Seen("GetLowAimCameraTarget", $"{ClassName(self)} stock={V(stock)} -> {V(point)}");
        return point;
    }

    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.GetProjectileTargetLocation))]
    private static Vector3 SmokeProjectileTarget(RProjectileGadgetBase self) =>
        GadgetHolsters.IsForearmSmokeHeld(self) && _gadget?.Ptr == self.Ptr && HandAimPoint(out var point)
            ? point : self.GetProjectileTargetLocation();

    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.GetLaunchLocation))]
    private static Vector3 SmokeLaunchLocation(RProjectileGadgetBase self) =>
        _launchingForearmSmoke && GadgetHolsters.IsForearmSmokeHeld(self) &&
        Environment.TickCount64 < _smokeReleaseUntil ? _smokeRelease : self.GetLaunchLocation();

    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.GetThrowStartLocation))]
    private static Vector3 SmokeThrowStart(RProjectileGadgetBase self) =>
        _launchingForearmSmoke && GadgetHolsters.IsForearmSmokeHeld(self) &&
        Environment.TickCount64 < _smokeReleaseUntil ? _smokeRelease : self.GetThrowStartLocation();

    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.ServerThrowProjectile))]
    private static void DispatchSmokeProjectile(RProjectileGadgetBase self, Vector3 origin, Vector3 target,
        Vector3 velocity, bool secondary, Actor actor, Vector3 actualTarget)
    {
        self.ServerThrowProjectile(origin, target, velocity, secondary, actor, actualTarget);
        if (_launchingForearmSmoke && GadgetHolsters.IsForearmSmokeHeld(self))
            Seen("forearm smoke projectile dispatched", $"from={V(origin)} target={V(actualTarget)}");
    }

    private static string V(Vector3 v) => $"({v.X:F0},{v.Y:F0},{v.Z:F0})";

    // GADGETAIM4 2026-11-21 (log: the gadgets never call GetAdjustedAimFor or the aim-camera targets - they take the
    // player's view inside their own aim and fire code): for a gadget set to the right hand, the controller and the
    // camera cache point at the hand's hit point only for the length of those calls, and are put back right after, so
    // the head, the body facing, locomotion and the rendered view never see it. Where a fire call takes the target as a
    // parameter, the target itself is replaced.
    private static int _aimWrapDepth;
    private static T WithHandAim<T>(RInventoryGadget gadget, string what, Func<T> call)
    {
        if (what.StartsWith("Fire", StringComparison.Ordinal)) EngageKeepIkFireHold();
        if (_aimWrapDepth > 0 || _gadget?.Ptr != gadget.Ptr || !HandAimPoint(out var point) ||
            _controller is not { IsValid: true } pc) return call();
        var camera = pc.PlayerCamera is { IsValid: true } c ? c : null;
        var savedRotation = pc.Rotation;
        Camera.FTCameraCache savedCache = default;
        Vector3 from = camera != null ? camera.CameraCache.POV.Location : (_pawn?.Location ?? Vector3.Zero);
        var aim = Toward(from, point, savedRotation);
        ++_aimWrapDepth;
        try
        {
            pc.SetRotation(aim);
            if (camera != null)
            {
                savedCache = camera.CameraCache;
                var cache = savedCache;
                var pov = cache.POV;
                pov.Rotation = aim;
                cache.POV = pov;
                camera.CameraCache = cache;
            }
            Seen(what, $"{ClassName(gadget)} view yaw={savedRotation.Yaw:F1} pitch={savedRotation.Pitch:F1} -> hand yaw={aim.Yaw:F1} pitch={aim.Pitch:F1}");
            return call();
        }
        finally
        {
            pc.SetRotation(savedRotation);
            if (camera != null && camera.IsValid) camera.CameraCache = savedCache;
            --_aimWrapDepth;
        }
    }

    // per-frame aim (target lock, line preview, reticle)
    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.AimGadget))]
    private static bool AimGadgetHand(RInventoryGadget self) => WithHandAim(self, "AimGadget", () => self.AimGadget());
    [Redirect(typeof(RRHD), nameof(RRHD.AimGadget))]
    private static bool AimRhdHand(RRHD self) => WithHandAim(self, "AimGadget(RHD)", () => self.AimGadget());
    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.AimAndDrawHUD))]
    private static void AimProjectileHand(RProjectileGadgetBase self) => WithHandAim(self, "AimAndDrawHUD", () => { self.AimAndDrawHUD(); return 0; });
    [Redirect(typeof(RFreezeSpray), nameof(RFreezeSpray.AimAndDrawHUD))]
    private static void AimFreezeHand(RFreezeSpray self) => WithHandAim(self, "AimAndDrawHUD(Freeze)", () => { self.AimAndDrawHUD(); return 0; });

    // fire entry points
    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.FireGadgetCombat))]
    private static bool FireBaseHand(RInventoryGadget self) => WithHandAim(self, "FireGadgetCombat", () => self.FireGadgetCombat());
    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.FireGadgetCombat))]
    private static bool FireProjectileGadgetHand(RProjectileGadgetBase self) => WithHandAim(self, "FireGadgetCombat(projectile)", () => self.FireGadgetCombat());
    [Redirect(typeof(RProjectileGadgetBase), nameof(RProjectileGadgetBase.PlayThrowAnim))]
    private static void PlayProjectileThrowAnim(RProjectileGadgetBase self)
    {
        if (!GadgetHolsters.IsForearmSmokeHeld(self))
        {
            self.PlayThrowAnim();
            return;
        }
        WithHandAim(self, "forearm smoke launch", () =>
        {
            try
            {
                _launchingForearmSmoke = true;
                if (HandAimPoint(out _) && self.UpdateTrajectory(out var velocity, false, false) &&
                    Finite(velocity) && velocity.LengthSquared() > 1f)
                {
                    self.InitialVelocity = velocity;
                    Seen("forearm smoke trajectory", $"mode={(_aimMode == 0 ? "headset" : "controller")} target={V(self.TargetLocation)}");
                }
                self.ThrowProjectile();
                self.ThrowFinished();
                GadgetHolsters.SmokeLaunched();
            }
            finally
            {
                _launchingForearmSmoke = false;
                _smokeReleaseUntil = 0;
            }
            return 0;
        });
    }
    [Redirect(typeof(RHarpoonGun), nameof(RHarpoonGun.FireGadgetCombat))]
    private static bool FireHarpoonCombatHand(RHarpoonGun self) => WithHandAim(self, "FireGadgetCombat(Batclaw)", () => self.FireGadgetCombat());
    [Redirect(typeof(RMagneticBlast), nameof(RMagneticBlast.FireGadgetCombat))]
    private static bool FireMagneticHand(RMagneticBlast self) => WithHandAim(self, "FireGadgetCombat(Magnetic)", () => self.FireGadgetCombat());
    [Redirect(typeof(RRHD), nameof(RRHD.FireGadgetCombat))]
    private static bool FireRhdCombatHand(RRHD self) => WithHandAim(self, "FireGadgetCombat(RHD)", () => self.FireGadgetCombat());
    [Redirect(typeof(RGooSpray), nameof(RGooSpray.FireGadgetCombat))]
    private static bool FireGooHand(RGooSpray self) => WithHandAim(self, "FireGadgetCombat(Gel)", () => self.FireGadgetCombat());
    [Redirect(typeof(RRHD), nameof(RRHD.Fire))]
    private static void FireRhdHand(RRHD self, bool secondary) => WithHandAim(self, "Fire(RHD)", () => { self.Fire(secondary); return 0; });
    [Redirect(typeof(RVoiceSynthesiser), nameof(RVoiceSynthesiser.Fire))]
    private static void FireVoiceHand(RVoiceSynthesiser self, bool secondary) => WithHandAim(self, "Fire(Voice)", () => { self.Fire(secondary); return 0; });
    [Redirect(typeof(RHarpoonGun), nameof(RHarpoonGun.FireHarpoon))]
    private static bool FireHarpoonHand(RHarpoonGun self) => WithHandAim(self, "FireHarpoon", () => self.FireHarpoon());

    // fire calls that carry the target: the target is the hand's hit point
    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.FireProjectile))]
    private static void FireProjectileAtHand(RInventoryGadget self, Vector3 target)
    {
        if (_gadget?.Ptr == self.Ptr && HandAimPoint(out var point))
        {
            Seen("FireProjectile", $"{ClassName(self)} target {V(target)} -> {V(point)}");
            target = point;
        }
        self.FireProjectile(target);
    }
    internal static bool SuppressNextHarpoonAimRedirect;
    [Redirect(typeof(RHarpoonGun), nameof(RHarpoonGun.FireHarpoonProjectile))]
    private static void FireHarpoonProjectileAtHand(RHarpoonGun self, int index, Vector3 target)
    {
        if (SuppressNextHarpoonAimRedirect)
        {
            SuppressNextHarpoonAimRedirect = false;
            self.FireHarpoonProjectile(index, target);
            return;
        }
        if (_gadget?.Ptr == self.Ptr && HandAimPoint(out var point))
        {
            Seen("FireHarpoonProjectile", $"{ClassName(self)} #{index} target {V(target)} -> {V(point)}");
            target = point;
        }
        self.FireHarpoonProjectile(index, target);
    }

    // GADGETAIMING: tell the runtime every tick whether a gadget is aimed, from the game's own flags, so the aim camera,
    // the reticle and the reticle learn work however the aim was started (holster draw, trigger mapping or LT).
    private delegate* unmanaged<int, void> _gadgetAiming;
    private bool _aimingResolved;
    private void PublishAiming(RPlayerController? controller)
    {
        if (!_aimingResolved)
        {
            _aimingResolved = true;
            var runtime = GetModuleHandleW("dinput8Hooked.dll");
            if (runtime == IntPtr.Zero) runtime = GetModuleHandleW("dinput8.dll");
            if (runtime != IntPtr.Zero) _gadgetAiming = (delegate* unmanaged<int, void>)GetProcAddress(runtime, "akvr_gadget_aiming");
        }
        if (_gadgetAiming == null) return;
        bool aiming = controller != null && _gadget is { IsValid: true } gadget &&
            (controller.bAimGadgetPressed || controller.bAimingWithBatarang || gadget.bAiming);
        _gadgetAiming(aiming ? 1 : 0);
    }
    private Rotator? _savedRotation;
    private long _nextAimTurnLog;
    private void AimController(RPlayerController? controller)
    {
        bool aiming = controller != null && _gadget is { IsValid: true } gadget && Enabled &&
            (controller.bAimGadgetPressed || controller.bAimingWithBatarang || gadget.bAiming) &&
            Environment.TickCount64 - _aimPointTick < 150;
        if (!aiming)
        {
            if (_savedRotation is Rotator saved && controller is { IsValid: true })
            {
                controller.SetRotation(saved);
                Write($"aim turn released: facing back to yaw {saved.Yaw:F1}");
            }
            _savedRotation = null;
            return;
        }
        controller!.GetPlayerViewPoint(out Vector3 viewFrom, out _);
        Vector3 toward = _aimPoint - viewFrom;
        if (toward.LengthSquared() < 1f || !Finite(toward)) return;
        _savedRotation ??= controller.Rotation;
        var want = Rotator.FromDirection(Vector3.Normalize(toward));
        controller.SetRotation(want);
        long now = Environment.TickCount64;
        if (now >= _nextAimTurnLog)
        {
            _nextAimTurnLog = now + 1000;
            Write($"aim turn {_reported}: controller yaw={controller.Rotation.Yaw:F1} pitch={controller.Rotation.Pitch:F1} toward yaw={want.Yaw:F1} pitch={want.Pitch:F1}");
        }
    }

    // GADGETSOUND2: the equip sound lives in the gadget equip animation as a sound notify, and the animation no longer
    // plays. Every sound notify is listed once (akn\gadget_sound_notifies.txt: animation -> event); each gadget's equip
    // and put-away events are picked from animations named after it, and played on Batman when the gadget goes into
    // or leaves the hand.
    // GADGETSOUND3 (notify list 2026-11-20): the equip and put-away events of each gadget's own animations
    // (Anim_Batman_Gadget.Code.BM_*). Gadgets without their own equip event play the belt foley the equip clips use.
    private const string BeltFoley = "Ww_CHR_BatmanFoleyBelt.Play_BM_GEAR_RandomFoley";
    private static readonly Dictionary<string, (string equip, string putAway)> s_soundNames = new()
    {
        ["RBatarangBm"] = ("Ww_CHR_BatmanBatarang.Play_Batarang_Draw", "Ww_CHR_BatmanBatarang.Play_Batarang_PutAway"),
        ["RBatarang_Controllable"] = ("Ww_CHR_BatmanBatarang.Play_Batarang_Draw", "Ww_CHR_BatmanBatarang.Play_Batarang_PutAway"),
        ["RRHDBm"] = ("Ww_CHR_RemoteHackingDevice.Play_RHD_Draw", "Ww_CHR_RemoteHackingDevice.Play_RHD_Put_Away"),
        ["RGooSprayBm"] = ("Ww_CHR_BatmanBatgel.Play_Batgel_Equip", "Ww_CHR_BatmanBatgel.Play_BatGel_Unequip"),
        ["RSmokeBombBm"] = ("Ww_CHR_SmokePellet.Play_Smoke_Equip", "Ww_CHR_SmokePellet.Play_Smoke_Unequip"),
        ["RVoiceSynthesiserBm"] = ("Ww_CHR_VoiceSynthesizer.Play_Gadget_VoiceSynth_Equip", "Ww_CHR_VoiceSynthesizer.Play_Gadget_VoiceSynth_UnEquip"),
        ["RDisruptorSniperBm"] = ("ww_chr_batmandisruptor.Play_Gadget_Disruptor_Equip", "ww_chr_batmandisruptor.Play_Gadget_Disruptor_UnEquip"),
        ["RMagneticBlastBm"] = ("Ww_CHR_BatmanREC.Play_Rec_Reload", "Ww_CHR_BatmanREC.Play_Rec_Unequip"),
        ["RLineLauncherBm"] = (BeltFoley, "Ww_CHR_BatmanLineLauncher.Play_LineLauncher_PutAway"),
        ["RFreezeSprayBm"] = (BeltFoley, "Ww_DVC_FreezeGrenade.Play_Freeze_Grenade_UnEquip"),
        ["RHarpoonGunBm"] = (BeltFoley, BeltFoley),
    };
    private static readonly Dictionary<string, (AkEvent? equip, AkEvent? putAway)> s_sounds = new();
    private static List<(string anim, AkEvent ev)>? s_notifies;
    private bool _soundsMapped;
    private void MapSounds()
    {
        _soundsMapped = true;
        try
        {
            s_notifies = new List<(string, AkEvent)>();
            var lines = new List<string>();
            foreach (var notify in Game.FindObjects<RAnimNotify_SoundBase>())
            {
                if (notify is not { IsValid: true } || notify.EventName is not { IsValid: true } ev) continue;
                string anim = notify.Outer?.GetPathName() ?? notify.GetPathName();
                try { if (notify.Outer is AnimSequence sequence && sequence.IsValid) anim += " [" + sequence.SequenceName + "]"; } catch { }
                s_notifies.Add((anim, ev));
                lines.Add($"{anim} -> {ev.GetPathName()}");
            }
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            string dir = Path.Combine(BinariesDirectory(), "akn");
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "gadget_sound_notifies.txt"), lines);
            Write($"sound notifies listed: {lines.Count} (akn\\gadget_sound_notifies.txt)");
        }
        catch (Exception e) { Write("sound notify list error: " + e.Message); }
    }

    private static AkEvent? FindEvent(string path)
    {
        if (s_notifies != null)
            foreach (var (_, ev) in s_notifies)
                if (ev.GetPathName().Equals(path, StringComparison.OrdinalIgnoreCase)) return ev;
        try { return Game.FindObject<AkEvent>(path); } catch { return null; }
    }

    private static (AkEvent? equip, AkEvent? putAway) SoundsFor(string gadget)
    {
        if (s_sounds.TryGetValue(gadget, out var known)) return known;
        AkEvent? equip = null, putAway = null;
        if (s_soundNames.TryGetValue(gadget, out var names))
        {
            equip = FindEvent(names.equip);
            putAway = FindEvent(names.putAway);
        }
        s_sounds[gadget] = (equip, putAway);
        Write($"sounds for {gadget}: equip={equip?.GetPathName() ?? "not found"} putAway={putAway?.GetPathName() ?? "not found"}");
        return (equip, putAway);
    }

    internal static void PlayGadgetSound(RPawnPlayer pawn, RInventoryGadget gadget, bool equip)
    {
        try
        {
            var (equipEvent, putAwayEvent) = SoundsFor(ClassName(gadget));
            var ev = equip ? equipEvent : putAwayEvent;
            if (ev is not { IsValid: true }) return;
            pawn.StartAudioEvent(ev);
        }
        catch (Exception e) { Write("gadget sound error: " + e.Message); }
    }

    // GADGETSOUND probe: these only log and pass through (none has out parameters), to show which native call an equip
    // makes and which plays the equip sound.
    [Redirect(typeof(RPlayerController), nameof(RPlayerController.EquipGadget))]
    private static void EquipGadgetSeen(RPlayerController self)
    {
        Seen("EquipGadget", "");
        self.EquipGadget();
    }

    [Redirect(typeof(RPawnPlayer), nameof(RPawnPlayer.NotifyGadgetEquip))]
    private static void NotifyGadgetEquipSeen(RPawnPlayer self, bool equip)
    {
        Seen("NotifyGadgetEquip", $"equip={equip}");
        self.NotifyGadgetEquip(equip);
    }

    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.PlayGadgetSound))]
    private static AkWwise.FAkSoundHandle PlayGadgetSoundSeen(RInventoryGadget self, AkEvent audioEvent, bool looping)
    {
        string name = "none";
        try { name = audioEvent is { IsValid: true } e ? e.GetPathName() : "none"; } catch { }
        Seen("PlayGadgetSound", $"{ClassName(self)} event={name} looping={looping}");
        return self.PlayGadgetSound(audioEvent, looping);
    }

    internal static bool AlreadyOnTargetHand(SkeletalMeshComponent mesh, RInventoryGadget gadget, int side)
    {
        try
        {
            if (!gadget.IsGadgetAttachedToHand()) return false;
            string wantHand = side == 0 ? "Bip01_L_Hand" : "Bip01_R_Hand";
            if (gadget.Mesh is not { IsValid: true } main || main.HiddenGame) return false;
            bool mainOk = false;
            bool mesh2Found = gadget.Mesh2 is not { IsValid: true };
            var attachments = mesh.Attachments;
            for (int i = 0; i < attachments.Count; i++)
            {
                var a = attachments[i];
                if (a.Component is not { IsValid: true } c) continue;
                string bone = a.BoneName.ToString();
                if (c.Ptr == main.Ptr && bone.Equals(wantHand, StringComparison.OrdinalIgnoreCase)) mainOk = true;
                if (gadget.Mesh2 is { IsValid: true } m2 && c.Ptr == m2.Ptr && bone.EndsWith("_Hand", StringComparison.OrdinalIgnoreCase)) mesh2Found = true;
            }
            return mainOk && mesh2Found;
        }
        catch { return false; }
    }

    internal static void HandleAttachToHand(RInventoryGadget self, FName customBone, Action<FName> callOriginal)
    {
        if (HeadsetGaze.TryGetGrapnelAttachBone(self, out var socket))
        {
            HeadsetGaze.AttachGrapnelWithoutMirroring(self, socket, callOriginal);
            return;
        }
        Seen("AttachToHand", $"{ClassName(self)} bone={customBone}");
        bool canHold = _pawn is { IsValid: true } && _gadget is { IsValid: true } current && self.Ptr == current.Ptr &&
            Enabled && On(MaskHold) && BodyOverride && !(HolsterHeld() && HolsterSafeStage >= 1);
        if (canHold && _pawn!.Mesh is { IsValid: true } mesh && AlreadyOnTargetHand(mesh, self, HoldSide))
            return;
        callOriginal(customBone);
        if (canHold && _pawn is { IsValid: true } pawn)
        {
            try { Reroute(pawn, self, HoldSide); } catch { }
        }
    }

    [Redirect(typeof(RInventoryGadget), nameof(RInventoryGadget.AttachToHand))]
    private static void AttachToHandSeen(RInventoryGadget self, FName customBone) =>
        HandleAttachToHand(self, customBone, b => self.AttachToHand(b));

    // GADGETSTATE: log the game's own gadget state whenever it changes, so a test shows which pose and stance names
    // the native equip uses and what takes the camera out of first person.
    [DllImport("dinput8Hooked.dll", EntryPoint = "akvr_fp_tracked_prompts", ExactSpelling = true)]
    private static extern int FirstPersonLevel();
    private string _lastState = "";
    private bool _levelExport = true;
    private void LogState(RPlayerController? controller, RPawnPlayer? pawn)
    {
        if (controller == null || pawn == null || _gadget is not { IsValid: true } gadget) { _lastState = ""; return; }
        string state;
        try
        {
            string stock = "overridden";
            if (!On(MaskGetGadgetPose))
            {
                bool has = controller.GetGadgetPose(out var pose, out var mirror, out var cape, out var capeTransition);
                stock = has ? $"{pose}/{mirror}/cape={cape}/{capeTransition}" : "none";
            }
            var anim = pawn.Anim;
            string stances = anim is { IsValid: true }
                ? $"move={anim.GetMovementStance()} weapon={anim.GetWeaponStance()} idle={anim.GetIdleStance()}" : "anim=none";
            int level = -1;
            if (_levelExport) { try { level = FirstPersonLevel(); } catch { _levelExport = false; } }
            state = $"gadget={ClassName(gadget)} aiming={gadget.bAiming} firing={gadget.IsFiring()} usePose={gadget.UseGadgetPose()} " +
                $"inHand={gadget.IsGadgetAttachedToHand()} bone={gadget.CurrEquippedBoneName} gadgetPose={stock} {stances} " +
                $"move={ClassName(pawn.CurrentSpecialMove)} camera={gadget.GetGadgetCamera(false, default)} " +
                $"aimPressed={controller.bAimGadgetPressed} held={controller.bGadgetButtonHeld} fpLevel={level}";
        }
        catch (Exception e) { state = "state error " + e.Message; }
        if (state == _lastState) return;
        _lastState = state;
        Write("state " + state);
    }

    // Aimed, held or firing now, or within the last HoldAfterUseMs (not counting our own attachment).
    private static bool ActiveUse() =>
        _controller is { IsValid: true } controller &&
        (HolsterHeld() || HandFingerRig.IsUsingGadget(controller, _gadget) || Environment.TickCount64 - _lastGadgetUse < HoldAfterUseMs);

    // GADGETHOLSTERS (docs/GADGET_HOLSTERS.md steps 3-4): a gadget taken from a holster stays in the chosen hand
    // (0 left, 1 right) with no LT held, until the holster script releases it. Only one gadget at a time.
    private static RInventoryGadget? _holsterGadget;
    private static delegate* unmanaged<int, void> _gadgetHudHand;
    private static int _holsterSide = 1;
    internal static int HoldSide => _gadget is not RGrappleGun && _holsterGadget is { IsValid: true }
        ? _holsterSide : 1;
    internal static RInventoryGadget? LastHolsterGadget;   // the one just put back (GadgetHolsters deactivates it)
    internal static int HolsterSafeStage;   // CRASHHUNT (GadgetHolsters): 0 normal, 1+ no hand-bone re-attach
    internal static RInventoryGadget? HolsterGadget => _holsterGadget is { IsValid: true } g ? g : null;
    private static bool HolsterHeld() =>
        _holsterGadget is { IsValid: true } g && _gadget is { IsValid: true } current && g.Ptr == current.Ptr;
    internal static void HolsterHold(RPawnPlayer pawn, RInventoryGadget gadget, int side)
    {
        if (pawn.Mesh is { IsValid: true } mesh)
            foreach (var part in new[] { gadget.Mesh, gadget.Mesh2 })
                if (part is { IsValid: true } && OnHandBone(mesh, part)) mesh.DetachComponent(part);
        _equipCalled = false;
        _nextAttach = 0;
        _holsterGadget = gadget;
        _holsterSide = side == 0 ? 0 : 1;
        if (_gadgetHudHand != null) _gadgetHudHand(_holsterSide);
        if (_holsterSide == 1) { _leftAnimLatchUntil = 0; _leftMovePtr = 0; }
        if (pawn.InvManager is RInventoryManager inv && (inv.CurrentGadget is not { IsValid: true } c || c.Ptr != gadget.Ptr))
            inv.SetCurrentGadget(gadget, true);
        _gadget = gadget;
        Write($"holster hold: {ClassName(gadget)} in the {(_holsterSide == 0 ? "left" : "right")} hand");
    }
    internal static void HolsterRelease(string why)
    {
        if (_holsterGadget == null) return;
        Write($"holster release: {ClassName(_holsterGadget)} ({why})");
        if (_holsterSide == 0 && why.Contains("thrown", StringComparison.OrdinalIgnoreCase))
            _leftAnimLatchUntil = Environment.TickCount64 + 800;
        LastHolsterGadget = _holsterGadget;
        _holsterGadget = null;
        _holsterSide = 1;
        if (_gadgetHudHand != null) _gadgetHudHand(-1);
        HolsterSafeStage = 0;
        _lastGadgetUse = 0;   // no LT-use grace period: the gadget goes back now
    }

    // LEFTANIM: mirror Batman's native gadget-use animations (fire/pull/zip/spray/throw transitions, special moves,
    // and weapon overlays) when triggered from the left hand so the body matches the left-hand gadget instead of
    // playing the right-handed pose. Plain standing/crouching locomotion is left untouched unless a weapon overlay is
    // actively playing on it (in which case its mirror bit is restored as soon as the overlay finishes).
    private const int StanceChangeSize = 1584;
    private const int OffsetPoseMirrored = 156;         // FStanceChange.Pose.Input.Mirrored (bit 0)
    private const int OffsetTransInputMirrored = 872;   // FStanceChange.Transition.Input.Mirrored (EMirrorChoice byte)
    private const int OffsetTransMirrored = 1176;       // FStanceChange.Transition.Mirrored (bit 0)
    private static long _leftAnimLatchUntil;
    private static nint _leftMovePtr;
    private static int _overlayMirroredId;
    private static string _lastMirrorLog = "";

    internal static bool LeftAnimActive =>
        Enabled && !KeepIkActive && ((_holsterGadget is { IsValid: true } && _holsterSide == 0) || Environment.TickCount64 < _leftAnimLatchUntil);

    internal static bool IsGadgetSpecialMove(RSpecialMoveInstance move) =>
        move is RSpecialMoveInstance_FireBatClaw or RSpecialMoveInstance_HarpoonBase or
            RSpecialMoveInstance_LineLauncher or RSpecialMoveInstance_LineLauncherFlipAndAim or
            RSpecialMoveInstance_LineLauncherRescueFinish or RSpecialMoveInstance_LineLauncherTakedownFinish or
            RSpecialMoveInstance_PlaceGooMine or RSpecialMoveInstance_SmokeBombGrapple;

    private static bool SafeIsFiring(RInventoryGadget gadget)
    {
        try { return gadget.IsFiring(); } catch { return false; }
    }

    private static void ClearNormalMirror(TArray<RAnimUtil_PosePlayer.FStanceChange> changes)
    {
        try
        {
            if (changes.Stride != StanceChangeSize || changes.Count <= 0 || changes.Count > changes.Capacity || changes.Count > 64) return;
            nint data = *(nint*)changes.Ptr;
            if (data == 0) return;
            for (int i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                string moveStance = c.Pose.Input.MovementStance.ToString();
                string weaponStance = c.Pose.Input.WeaponStance.ToString();
                bool normalPose = (moveStance is "Standing" or "Crouching" or "Falling" or "None") &&
                    (weaponStance is "Relaxed" or "None");
                if (!normalPose && c.Id.Id != _overlayMirroredId) continue;
                nint elem = data + i * StanceChangeSize;
                int mask = *(int*)(elem + OffsetPoseMirrored);
                if (((mask & 1) != 0) == c.Pose.Input.Mirrored && (mask & 1) != 0)
                    *(int*)(elem + OffsetPoseMirrored) = mask & ~1;
            }
        }
        catch { }
        _overlayMirroredId = 0;
    }

    private static void RestoreOverlayMirror(TArray<RAnimUtil_PosePlayer.FStanceChange> changes) =>
        ClearNormalMirror(changes);

    private static void MirrorLeftGadgetAnim(RPawnPlayer? pawn, RInventoryGadget? gadget)
    {
        if (pawn is not { IsValid: true } || pawn.Anim is not { IsValid: true } anim)
        {
            _leftAnimLatchUntil = 0;
            _leftMovePtr = 0;
            _overlayMirroredId = 0;
            return;
        }
        try
        {
            var changes = anim.PosePlayer.Changes;
            var queue = anim.PosePlayer.Queue.Change;
            var weaponOverlays = anim.WeaponOverlays.PlayingOverlays;
            long now = Environment.TickCount64;

            bool leftHeld = _holsterGadget is { IsValid: true } && _holsterSide == 0;
            bool rightHeld = _holsterGadget is { IsValid: true } && _holsterSide == 1;
            if (rightHeld) { _leftAnimLatchUntil = 0; _leftMovePtr = 0; }

            var move = pawn.CurrentSpecialMove;
            bool hasMove = move is { IsValid: true };
            bool gadgetMove = hasMove && IsGadgetSpecialMove(move!);
            bool firing = gadget is { IsValid: true } && SafeIsFiring(gadget);
            bool hasOverlay = weaponOverlays.Count > 0 && weaponOverlays.Count <= 32;

            if (leftHeld)
            {
                if (gadgetMove) { _leftMovePtr = move!.Ptr; _leftAnimLatchUntil = now + 400; }
                else if (firing || hasOverlay) _leftAnimLatchUntil = now + 400;
            }
            else if (_leftMovePtr != 0)
            {
                if (hasMove && (move!.Ptr == _leftMovePtr || gadgetMove))
                {
                    _leftMovePtr = move.Ptr;
                    _leftAnimLatchUntil = now + 350;
                }
                else _leftMovePtr = 0;
            }
            if (!leftHeld && firing && now < _leftAnimLatchUntil)
                _leftAnimLatchUntil = now + 300;

            bool leftUse = Enabled && !KeepIkActive && (leftHeld || now < _leftAnimLatchUntil);
            if (!leftUse)
            {
                RestoreOverlayMirror(changes);
                ClearNormalMirror(queue);
                return;
            }

            // Do not mirror unrelated traversal moves (Jump, RunningRelativeAnimMove, etc.) while simply carrying a gadget.
            bool nonGadgetMove = hasMove && !gadgetMove && !firing;
            if (nonGadgetMove)
            {
                RestoreOverlayMirror(changes);
                return;
            }

            if (!hasOverlay && !gadgetMove && !firing && _overlayMirroredId != 0)
                RestoreOverlayMirror(changes);

            MirrorStanceArray(changes, "active", gadgetMove, firing, hasOverlay, weaponOverlays, move);
            MirrorStanceArray(queue, "queued", gadgetMove, firing, false, weaponOverlays, move);
        }
        catch (Exception e) { Write("left-anim mirror error: " + e.Message); }
    }

    private static void MirrorStanceArray(
        TArray<RAnimUtil_PosePlayer.FStanceChange> array,
        string bucket,
        bool gadgetMove,
        bool firing,
        bool hasOverlay,
        TArray<RAnimUtil_OverlayPlayer.FPlayingOverlay> weaponOverlays,
        RSpecialMoveInstance? move)
    {
        if (array.Stride != StanceChangeSize || array.Count <= 0 || array.Count > array.Capacity || array.Count > 64) return;
        nint data = *(nint*)array.Ptr;
        if (data == 0) return;

        for (int i = 0; i < array.Count; i++)
        {
            var c = array[i];
            string moveStance = c.Pose.Input.MovementStance.ToString();
            string weaponStance = c.Pose.Input.WeaponStance.ToString();
            string transName = c.Transition.Input.Name.ToString();
            var ct = c.Transition.Input.CustomAnim;
            var ci = c.Pose.Input.CustomIdle;
            bool hasCustomTrans = ct.FullBodyAnim != FName.None || ct.UpperBodyAnim != FName.None ||
                ct.CustomFullBodyAnim is { IsValid: true } || ct.CustomUpperBodyAnim is { IsValid: true };
            bool hasCustomIdle = ci.FullBodyAnim != FName.None || ci.UpperBodyAnim != FName.None ||
                ci.CustomFullBodyAnim is { IsValid: true } || ci.CustomUpperBodyAnim is { IsValid: true };
            bool normalPose = (moveStance is "Standing" or "Crouching" or "Falling" or "None") &&
                (weaponStance is "Relaxed" or "None") && !hasCustomIdle;
            bool hasTransition = (transName is not ("" or "None")) || hasCustomTrans;
            bool isGadgetAnim = gadgetMove || firing || !normalPose || hasTransition;

            nint elem = data + i * StanceChangeSize;
            int poseBits = *(int*)(elem + OffsetPoseMirrored);
            int transBits = *(int*)(elem + OffsetTransMirrored);
            // Sanity-check layout against managed view before mutating native memory.
            if (((poseBits & 1) != 0) != c.Pose.Input.Mirrored || ((transBits & 1) != 0) != c.Transition.Mirrored)
                continue;

            if (isGadgetAnim)
            {
                bool changed = false;
                if ((transBits & 1) == 0)
                {
                    *(int*)(elem + OffsetTransMirrored) = transBits | 1;
                    *(byte*)(elem + OffsetTransInputMirrored) = (byte)RAnimUtil.EMirrorChoice.MC_Yes;
                    changed = true;
                }
                if ((!normalPose || gadgetMove || firing) && (poseBits & 1) == 0)
                {
                    *(int*)(elem + OffsetPoseMirrored) = poseBits | 1;
                    if (normalPose) _overlayMirroredId = c.Id.Id;
                    changed = true;
                }
                if (changed)
                {
                    string sig = $"{bucket} id={c.Id.Id} move={moveStance} weapon={weaponStance} trans={transName} " +
                        $"customTrans={ct.FullBodyAnim}/{ct.UpperBodyAnim} customIdle={ci.FullBodyAnim}/{ci.UpperBodyAnim} " +
                        $"specialMove={ClassName(move)} firing={firing}";
                    if (sig != _lastMirrorLog) { _lastMirrorLog = sig; Write("left-anim mirrored: " + sig); }
                }
            }
            else if (hasOverlay && (poseBits & 1) == 0)
            {
                bool matchesOverlay = i == array.Count - 1;
                string overlayName = "";
                for (int j = 0; j < weaponOverlays.Count; j++)
                {
                    var ov = weaponOverlays[j];
                    if (ov.PoseId.Id == c.Id.Id) { matchesOverlay = true; overlayName = ov.Name.ToString(); break; }
                    if (overlayName.Length == 0) overlayName = ov.Name.ToString();
                }
                if (matchesOverlay)
                {
                    *(int*)(elem + OffsetPoseMirrored) = poseBits | 1;
                    _overlayMirroredId = c.Id.Id;
                    string sig = $"overlay id={c.Id.Id} name={overlayName} move={moveStance} weapon={weaponStance}";
                    if (sig != _lastMirrorLog) { _lastMirrorLog = sig; Write("left-anim mirrored: " + sig); }
                }
            }
        }
    }

    // A gadget is aimed, held or firing, or was within the last HoldAfterUseMs (covers the fire and recover).
    internal static bool GadgetInUse()
    {
        if (_controller is not { IsValid: true } controller) return false;
        if (HolsterHeld()) return true;
        if (HandFingerRig.IsUsingGadget(controller, _gadget)) return true;
        try { if (_gadget is { IsValid: true } gadget && gadget.IsGadgetAttachedToHand()) return true; } catch { }
        return Environment.TickCount64 - _lastGadgetUse < HoldAfterUseMs;
    }

    internal static bool On(int bit) => Enabled && (Mask & bit) != 0;

    private void Sync(RPlayerController? controller, RPawnCharacter? pawn, RAnimNode_Pose? node, RInventoryGadget? gadget)
    {
        if (!Same(_attachedController, controller))
        {
            if (_attachedController is { IsValid: true } old && _controllerPose.HasOwner()) old.DetachScriptComponent(_controllerPose);
            _attachedController = null;
            if (controller is { IsValid: true }) { controller.AttachScriptComponent(_controllerPose); _attachedController = controller; Write($"attached controller {ClassName(controller)}"); }
        }
        if (!Same(_attachedPawn, pawn))
        {
            if (_attachedPawn is { IsValid: true } old && _pawnPose.HasOwner()) old.DetachScriptComponent(_pawnPose);
            _attachedPawn = null;
            if (pawn is { IsValid: true }) { pawn.AttachScriptComponent(_pawnPose); _attachedPawn = pawn; Write($"attached pawn {ClassName(pawn)}"); }
        }
        if (!Same(_attachedNode, node))
        {
            if (_attachedNode is { IsValid: true } old && _poseNode.HasOwner()) old.DetachScriptComponent(_poseNode);
            _attachedNode = null;
            if (node is { IsValid: true }) { node.AttachScriptComponent(_poseNode); _attachedNode = node; }
        }
        if (!Same(_attachedGadget, gadget))
        {
            if (_attachedGadget is { IsValid: true } old && _gadgetPose.HasOwner()) old.DetachScriptComponent(_gadgetPose);
            _attachedGadget = null;
            if (gadget is { IsValid: true }) { gadget.AttachScriptComponent(_gadgetPose); _attachedGadget = gadget; Write($"current gadget {ClassName(gadget)}"); }
        }
    }

    private void DetachAll()
    {
        try { if (_held is { IsValid: true } held) held.AttachToBelt(); } catch { }
        _held = null;
        HandFingerRig.HoldRight = false;
        HandFingerRig.HoldRightPose = null;
        HandFingerRig.HoldLeft = false;
        HandFingerRig.HoldLeftSource = null;
        _holsterGadget = null;
        _holsterSide = 1;
        HolsterSafeStage = 0;
        KeepIkActive = false;
        KeepIkBodyHold = false;
        _lastKeepIk = false;
        _lastBodyHold = false;
        _keepIkFireLatchUntil = 0;
        _keepIkPostHoldUntil = 0;
        _keepIkMaxTransitionUntil = 0;
        _keepIkSavedRot = null;
        if (_keepIkNow != null) _keepIkNow(0);
        if (_bodyPoseHold != null) _bodyPoseHold(0, 0);
        _leftAnimLatchUntil = 0;
        _leftMovePtr = 0;
        _overlayMirroredId = 0;
        _lastMirrorLog = "";
        try { FingerGadgetHold(false); } catch { }
        try { Sync(null, null, null, null); } catch { }
        _attachedController = null; _attachedPawn = null; _attachedNode = null; _attachedGadget = null;
        _controller = null; _pawn = null; _gadget = null;
    }

    private static bool Same(GameObject? a, GameObject? b) =>
        a is { IsValid: true } ? b is { IsValid: true } && a.Ptr == b.Ptr : b is not { IsValid: true };

    private void ReadSettings()
    {
        _settingsRead = true;
        try
        {
            string path = Path.Combine(BinariesDirectory(), "akvr_settings.ini");
            if (File.Exists(path))
                foreach (string raw in File.ReadLines(path))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw[..eq].Trim(), value = raw[(eq + 1)..].Trim();
                    if (key.Equals("gadget_native_pose", StringComparison.OrdinalIgnoreCase)) Enabled = value != "0";
                    else if (key.Equals("gadget_pose_overrides", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out int m)) Mask = m;
                }
        }
        catch { }
        Write($"settings gadget_native_pose={(Enabled ? 1 : 0)} gadget_pose_mask={Mask}");
    }

    // Logs the first calls of each function, then counts them for the per-second summary.
    internal static void Seen(string function, string detail)
    {
        s_calls.TryGetValue(function, out int count);
        s_calls[function] = count + 1;
        if (count < LogFirstCalls) Write($"{function} #{count + 1} gadget={ClassName(_gadget)} inUse={GadgetInUse()} {detail}");
    }

    private void Summary()
    {
        long now = Environment.TickCount64;
        if (now < _nextSummary || s_calls.Count == 0) return;
        _nextSummary = now + 1000;
        var parts = new List<string>();
        foreach (var (k, v) in s_calls) parts.Add($"{k}={v}");
        Write($"calls since start: {string.Join(' ', parts)} | gadget={ClassName(_gadget)} inUse={GadgetInUse()} stance={SafeStance()}");
    }

    private static string SafeStance()
    {
        try { return _pawn is { IsValid: true } pawn ? pawn.GetWeaponStance().ToString() : "-"; } catch { return "?"; }
    }

    internal static string ClassName(GameObject? o)
    {
        try { return o is { IsValid: true } ? o.Class?.Name.ToString() ?? "?" : "none"; }
        catch { return "?"; }
    }

    private static string BinariesDirectory()
    {
        using var process = Process.GetCurrentProcess();
        return Path.GetDirectoryName(process.MainModule?.FileName) ?? AppContext.BaseDirectory;
    }

    internal static void Write(string text)
    {
        try
        {
            if (_logFailed) return;
            if (_log == null)
            {
                string dir = Path.Combine(BinariesDirectory(), "akn");
                Directory.CreateDirectory(dir);
                // keep the previous session's log (a crash leaves its last steps there)
                try { File.Copy(Path.Combine(dir, "gadget_pose.log"), Path.Combine(dir, "gadget_pose.prev.log"), true); } catch { }
                _log = new StreamWriter(new FileStream(Path.Combine(dir, "gadget_pose.log"), FileMode.Create,
                    FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                _start = Environment.TickCount64;
                _log.WriteLine($"AKVR gadget pose {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            }
            if (_log.BaseStream.Length > MaxLogBytes) return;
            _log.WriteLine($"{Environment.TickCount64 - _start,8} {text}");
        }
        catch { _logFailed = true; }
    }
}

// Attached only while Batman is on foot and bit 1 is on. GetGadgetPose has out parameters that a redirect
// cannot hand back to the game, so it never passes through: while attached it always answers "no gadget
// pose" and logs what the stock answer would have been.
[ScriptComponent]
public sealed class ControllerPose : ScriptComponent<RPlayerController>
{
    [ComponentRedirect(nameof(RPlayerController.GetGadgetPose))]
    private bool GetGadgetPose(FName poseName, RAnimUtil.EMirrorChoice mirrored, FName capeState, FName capeTransition)
    {
        bool stock = Owner.GetGadgetPose(out var pose, out _, out var cape, out _);
        GadgetPoseOverride.Seen("GetGadgetPose", $"stock={stock} pose={pose} cape={cape}");
        return false;
    }

    [ComponentRedirect(nameof(RPlayerController.GotoStanceWithGadgetOverride))]
    private void GotoStanceWithGadgetOverride(FName stanceName, FName capeState, bool relativeTurn)
    {
        GadgetPoseOverride.Seen("GotoStanceWithGadgetOverride", $"stance={stanceName} cape={capeState}");
        Owner.GotoStanceWithGadgetOverride(stanceName, capeState, relativeTurn);
    }
}

[ScriptComponent]
public sealed class GadgetUsePose : ScriptComponent<RInventoryGadget>
{
    [ComponentRedirect(nameof(RInventoryGadget.UseGadgetPose))]
    private bool UseGadgetPose()
    {
        bool stock = Owner.UseGadgetPose();
        GadgetPoseOverride.Seen("UseGadgetPose", $"stock={stock}");
        return GadgetPoseOverride.On(GadgetPoseOverride.MaskUseGadgetPose) ? false : stock;
    }

    [ComponentRedirect(nameof(RInventoryGadget.AttachToHand))]
    private void AttachToHand(FName customBone) =>
        GadgetPoseOverride.HandleAttachToHand(Owner, customBone, b => Owner.AttachToHand(b));
}

[ScriptComponent]
public sealed class PawnPose : ScriptComponent<RPawnCharacter>
{
    private static bool Rewrite() =>
        GadgetPoseOverride.On(GadgetPoseOverride.MaskChangePose) && GadgetPoseOverride.GadgetInUse() &&
        GadgetPoseOverride.LastNormalWeaponStance != FName.None;

    [ComponentRedirect(nameof(RPawnCharacter.PlayWeaponOverlay))]
    private RAnimUtil_OverlayPlayer.FOverlayId PlayWeaponOverlay(FName overlayName)
    {
        bool skip = (GadgetPoseOverride.On(GadgetPoseOverride.MaskOverlay) && GadgetPoseOverride.GadgetInUse()) ||
            GadgetPoseOverride.KeepIkActive;
        GadgetPoseOverride.Seen("Pawn.PlayWeaponOverlay", $"overlay={overlayName} skipped={skip}");
        return skip ? default : Owner.PlayWeaponOverlay(overlayName);
    }

    private static readonly FName StandingStance = new("Standing");

    private static FName RewriteCombatStance(FName movementStance) =>
        movementStance.ToString().Equals("Combat", StringComparison.OrdinalIgnoreCase)
            ? StandingStance
            : movementStance;

    [ComponentRedirect(nameof(RPawnCharacter.EndChangePose))]
    private RAnimUtil_PosePlayer.FTransitionId EndChangePose()
    {
        ref var pose = ref Owner.Pose;
        if (HeadsetGaze.UsesRightGrapnelPose(Owner, pose.MovementStance))
        {
            // FireGrapple also uses its mirror flag for trajectory math. Change only the pose.
            pose.Mirrored = false;
            pose.TransitionMirrored = RAnimUtil.EMirrorChoice.MC_No;
            GadgetPoseOverride.Seen("Grapnel.RightPose", $"move={pose.MovementStance} transition={pose.TransitionName}");
        }
        return Owner.EndChangePose();
    }

    [ComponentRedirect(nameof(RPawnCharacter.ChangePose))]
    private RAnimUtil_PosePlayer.FTransitionId ChangePose(FName movementStance, FName weaponStance, FName transitionName,
        bool mirrored, RPawnCharacter.FCustomTransitionConfig customTransition, RPawnCharacter.FCustomIdleConfig customIdle,
        RAnimUtil.EMirrorChoice transitionMirrored, float durationScale)
    {
        if (HeadsetGaze.UsesRightGrapnelPose(Owner, movementStance))
            return Owner.ChangePose(movementStance, weaponStance, transitionName, false, customTransition,
                customIdle, RAnimUtil.EMirrorChoice.MC_No, durationScale);

        movementStance = RewriteCombatStance(movementStance);
        bool rewrite = Rewrite() && weaponStance != GadgetPoseOverride.LastNormalWeaponStance;
        bool mirrorLeft = GadgetPoseOverride.LeftAnimActive && (transitionName != FName.None || weaponStance != GadgetPoseOverride.LastNormalWeaponStance);
        if (mirrorLeft) { mirrored = true; transitionMirrored = RAnimUtil.EMirrorChoice.MC_Yes; }
        GadgetPoseOverride.Seen("ChangePose", $"move={movementStance} weapon={weaponStance} transition={transitionName} rewritten={rewrite} mirrorLeft={mirrorLeft}");
        return Owner.ChangePose(movementStance, rewrite ? GadgetPoseOverride.LastNormalWeaponStance : weaponStance,
            transitionName, mirrored, customTransition, customIdle, transitionMirrored, durationScale);
    }

    [ComponentRedirect(nameof(RPawnCharacter.ChangePoseWeapon))]
    private RAnimUtil_PosePlayer.FTransitionId ChangePoseWeapon(FName movementStance, FName weaponStance, Inventory newWeapon,
        Inventory newTransitionWeapon, FName transitionName, bool mirrored, RPawnCharacter.FCustomTransitionConfig customTransition,
        RPawnCharacter.FCustomIdleConfig customIdle, RAnimUtil.EMirrorChoice transitionMirrored)
    {
        if (HeadsetGaze.UsesRightGrapnelPose(Owner, movementStance))
            return Owner.ChangePoseWeapon(movementStance, weaponStance, newWeapon, newTransitionWeapon,
                transitionName, false, customTransition, customIdle, RAnimUtil.EMirrorChoice.MC_No);

        movementStance = RewriteCombatStance(movementStance);
        bool rewrite = Rewrite() && weaponStance != GadgetPoseOverride.LastNormalWeaponStance;
        bool mirrorLeft = GadgetPoseOverride.LeftAnimActive && (transitionName != FName.None || weaponStance != GadgetPoseOverride.LastNormalWeaponStance);
        if (mirrorLeft) { mirrored = true; transitionMirrored = RAnimUtil.EMirrorChoice.MC_Yes; }
        GadgetPoseOverride.Seen("ChangePoseWeapon", $"move={movementStance} weapon={weaponStance} new={GadgetPoseOverride.ClassName(newWeapon)} rewritten={rewrite} mirrorLeft={mirrorLeft}");
        return Owner.ChangePoseWeapon(movementStance, rewrite ? GadgetPoseOverride.LastNormalWeaponStance : weaponStance,
            newWeapon, newTransitionWeapon, transitionName, mirrored, customTransition, customIdle, transitionMirrored);
    }

    [ComponentRedirect(nameof(RPawnCharacter.ChangeIdleStance))]
    private void ChangeIdleStance(FName newIdleStance)
    {
        if (newIdleStance.ToString().Equals("Combat", StringComparison.OrdinalIgnoreCase))
            newIdleStance = FName.None;
        Owner.ChangeIdleStance(newIdleStance);
    }

    [ComponentRedirect(nameof(RPawnCharacter.ChangeIdleStanceWithoutTransition))]
    private void ChangeIdleStanceWithoutTransition(FName newIdleStance)
    {
        if (newIdleStance.ToString().Equals("Combat", StringComparison.OrdinalIgnoreCase))
            newIdleStance = FName.None;
        Owner.ChangeIdleStanceWithoutTransition(newIdleStance);
    }

    [ComponentRedirect(nameof(RPawnCharacter.ChangePoseWeaponSimple))]
    private RAnimUtil_PosePlayer.FTransitionId ChangePoseWeaponSimple(Inventory newWeapon, Inventory newTransitionWeapon, bool force)
    {
        GadgetPoseOverride.Seen("ChangePoseWeaponSimple", $"new={GadgetPoseOverride.ClassName(newWeapon)} force={force}");
        return Owner.ChangePoseWeaponSimple(newWeapon, newTransitionWeapon, force);
    }
}

[ScriptComponent]
public sealed class PoseNodeOverlay : ScriptComponent<RAnimNode_Pose>
{
    private static readonly FName StandingStance = new("Standing");

    [ComponentRedirect(nameof(RAnimNode_Pose.ChangePose))]
    private RAnimUtil_PosePlayer.FTransitionId ChangePose(RAnimNode_Pose.FPoseDescription input,
        RAnimNode_Pose.FPreviousPoseDescription previousInput)
    {
        if (input.IdleStance.ToString().Equals("Combat", StringComparison.OrdinalIgnoreCase))
            input.IdleStance = FName.None;
        if (input.MovementStance.ToString().Equals("Combat", StringComparison.OrdinalIgnoreCase))
            input.MovementStance = StandingStance;
        return Owner.ChangePose(input, previousInput);
    }

    [ComponentRedirect(nameof(RAnimNode_Pose.PlayWeaponOverlay))]
    private RAnimUtil_OverlayPlayer.FOverlayId PlayWeaponOverlay(FName overlayName, RAnimConfig.FCustomAnimConfig customAnim)
    {
        bool skip = (GadgetPoseOverride.On(GadgetPoseOverride.MaskOverlay) && GadgetPoseOverride.GadgetInUse()) ||
            GadgetPoseOverride.KeepIkActive;
        GadgetPoseOverride.Seen("Node.PlayWeaponOverlay", $"overlay={overlayName} skipped={skip}");
        return skip ? default : Owner.PlayWeaponOverlay(overlayName, customAnim);
    }
}

// GADGETHOLD: recorded native right-hand holds, per gadget class (akn\hand-poses\gadget_holds.json).
// Delete an entry (or the file) to record it again on the next use.
internal sealed class GadgetHolds
{
    public int Format { get; set; } = 2;
    public Dictionary<string, float[]> Holds { get; set; } = new();
    // GADGETOFFSET: where each weapon bone sits relative to the hand in the native stance
    public Dictionary<string, List<HoldOffset>> Offsets { get; set; } = new();
}

internal sealed class HoldOffset
{
    public string Bone { get; set; } = "";
    public string Hand { get; set; } = "";
    public float[] T { get; set; } = new float[3];
    public float[] Q { get; set; } = new float[4];
}

// GADGETALIGN2: the barrel direction in a gadget model's own frame, learned from the muzzle gadgets.
internal sealed class GadgetAimAxis
{
    public float[] Axis { get; set; } = new float[3];
    public int Samples { get; set; }
}
