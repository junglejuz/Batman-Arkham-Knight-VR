using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;
using BmSDK.GFxUI;

namespace AKVRRoomscale;

// Discovers Batman Arkham Knight's native RHudModule instances on RPlayerController.ModularHud
// and maps each module's Scaleform DisplayObject node to AKVR's HUD attachment registry via a
// synchronous no-op SetColorTransform probe caught by earlyres.cpp's hkObjSetCxform.
[Script]
public sealed class HudModuleBridge : Script
{
    private const string EquippedGadgetModule = "mod/RadialGadgetSelect";
    private const float EquippedGadgetStageX = 325f;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProbeBegin([MarshalAs(UnmanagedType.LPStr)] string id, [MarshalAs(UnmanagedType.LPStr)] string label, int worldOnly);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProbeEnd();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetVisible([MarshalAs(UnmanagedType.LPStr)] string id, int visible);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClearModules();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void RadialWheelSet(int open);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ModuleIsAttached([MarshalAs(UnmanagedType.LPStr)] string id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IsVrLayout();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetBatmobileRig(IntPtr meshPtr, float lx, float ly, float lz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetOverheadGrapple(int active);

    private ProbeBegin? _probeBegin;
    private ProbeEnd? _probeEnd;
    private SetVisible? _setVisible;
    private ClearModules? _clear;
    private RadialWheelSet? _radialWheelSet;
    private ModuleIsAttached? _isAttached;
    private IsVrLayout? _isVrLayout;
    private SetBatmobileRig? _setBatmobileRig;
    private SetOverheadGrapple? _setOverheadGrapple;

    private long _nextResolve;
    private long _nextPoll;
    private IntPtr _lastHudPtr;
    private IntPtr _lastRadialPtr;
    private long _nextEquippedGadgetLayout;
    private bool _equippedGadgetMoved;
    private IntPtr _lastScorePtr;
    private IntPtr _lastMissionWheelPtr;
    private IntPtr _lastBatmobileMesh;
    private int _lastWheelOpen = -1;
    private readonly Dictionary<string, IntPtr> _probedModules = new();
    private readonly Dictionary<string, bool> _layerIsolated = new();
    private readonly HashSet<IntPtr> _loggedMovies = new();
    private bool _compassProbed;
    private bool _promptsProbed;
    private bool _grandMasterProbed;
    private bool _healthForced;
    private int _lastHealthDiag = -1;
    private bool _lastScreenGrappleVis;
    private long _overheadHoldUntil;
    private bool _lastBatmobileBattle;
    private long _reprobeBatmobileAt;

    public override void OnLoad() => ResetState();
    public override void OnEnterMenu() => ResetState();
    public override void OnEnterGame() => ResetState();
    public override void OnUnload() => ResetState();

    private void ResetState()
    {
        _lastHudPtr = IntPtr.Zero;
        _lastRadialPtr = IntPtr.Zero;
        _nextEquippedGadgetLayout = 0;
        _equippedGadgetMoved = false;
        _lastScorePtr = IntPtr.Zero;
        _lastMissionWheelPtr = IntPtr.Zero;
        _lastBatmobileMesh = IntPtr.Zero;
        _lastWheelOpen = -1;
        _probedModules.Clear();
        _layerIsolated.Clear();
        _loggedMovies.Clear();
        _compassProbed = false;
        _promptsProbed = false;
        _grandMasterProbed = false;
        _healthForced = false;
        _lastHealthDiag = -1;
        _lastScreenGrappleVis = false;
        _overheadHoldUntil = 0;
        _lastBatmobileBattle = false;
        _reprobeBatmobileAt = 0;
        try { _setOverheadGrapple?.Invoke(0); } catch { }
        try { _setBatmobileRig?.Invoke(IntPtr.Zero, 0, 0, 0); } catch { }
        try { _radialWheelSet?.Invoke(0); } catch { }
        try { _clear?.Invoke(); } catch { }
    }

    private void Resolve()
    {
        if (_probeBegin != null || Environment.TickCount64 < _nextResolve) return;
        _nextResolve = Environment.TickCount64 + 1000;
        foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module == IntPtr.Zero) continue;
            var pBegin = GetProcAddress(module, "akvr_hud_module_probe_begin");
            var pEnd = GetProcAddress(module, "akvr_hud_module_probe_end");
            var pVis = GetProcAddress(module, "akvr_hud_module_set_visible");
            var pClr = GetProcAddress(module, "akvr_hud_module_clear");
            if (pBegin == IntPtr.Zero || pEnd == IntPtr.Zero || pVis == IntPtr.Zero || pClr == IntPtr.Zero) continue;
            _probeBegin = Marshal.GetDelegateForFunctionPointer<ProbeBegin>(pBegin);
            _probeEnd = Marshal.GetDelegateForFunctionPointer<ProbeEnd>(pEnd);
            _setVisible = Marshal.GetDelegateForFunctionPointer<SetVisible>(pVis);
            _clear = Marshal.GetDelegateForFunctionPointer<ClearModules>(pClr);
            var pRadial = GetProcAddress(module, "akvr_radial_wheel_set");
            if (pRadial != IntPtr.Zero)
                _radialWheelSet = Marshal.GetDelegateForFunctionPointer<RadialWheelSet>(pRadial);
            var pAttached = GetProcAddress(module, "akvr_hud_module_is_attached");
            if (pAttached != IntPtr.Zero)
                _isAttached = Marshal.GetDelegateForFunctionPointer<ModuleIsAttached>(pAttached);
            var pVrLayout = GetProcAddress(module, "akvr_radial_wheel_vr_layout");
            if (pVrLayout != IntPtr.Zero)
                _isVrLayout = Marshal.GetDelegateForFunctionPointer<IsVrLayout>(pVrLayout);
            var pBmRig = GetProcAddress(module, "akvr_hud_set_batmobile_rig");
            if (pBmRig != IntPtr.Zero)
                _setBatmobileRig = Marshal.GetDelegateForFunctionPointer<SetBatmobileRig>(pBmRig);
            var pOvGrap = GetProcAddress(module, "akvr_hud_set_overhead_grapple");
            if (pOvGrap != IntPtr.Zero)
                _setOverheadGrapple = Marshal.GetDelegateForFunctionPointer<SetOverheadGrapple>(pOvGrap);
            BmSDK.Framework.Debug.Log("AKVR HUD module bridge ready.");
            break;
        }
    }

    private void ProbeObject(string id, string label, bool worldOnly, GFxMoviePlayer parentMovie, string path)
    {
        if (string.IsNullOrEmpty(path) || _probeBegin == null || _probeEnd == null) return;
        try
        {
            var obj = parentMovie.GetVariableObject(new FString(path));
            if (obj == null || !obj.IsValid) return;
            var cx = obj.GetColorTransform();
            _probeBegin(id, label, worldOnly ? 1 : 0);
            obj.SetColorTransform(cx);
            int captured = _probeEnd();
            if (captured != 0)
            {
                BmSDK.Framework.Debug.Log($"AKVR HUD module mapped: {id} ({label}) path={path}");
            }
        }
        catch
        {
            try { _probeEnd?.Invoke(); } catch { }
        }
    }

    private void SyncModule(string id, string label, bool worldOnly, RHudModule? module)
    {
        if (module == null || !module.IsValid) return;
        if (!module.bReadyToCallFunctions && !module.bFlashInitialised) return;

        var parentMovie = module.GfxParentMovie;
        if (parentMovie == null || !parentMovie.IsValid) return;

        string rootPath = module.LocalRootString.ToString() ?? "";
        if (string.IsNullOrEmpty(rootPath))
        {
            try { rootPath = module.GetLocalRoot().ToString() ?? ""; } catch { }
        }
        string probePath = rootPath;
        if (!worldOnly && probePath.EndsWith(".Load", StringComparison.OrdinalIgnoreCase))
            probePath = probePath.Substring(0, probePath.Length - 5);

        if (!_probedModules.TryGetValue(id, out var prevPtr) || prevPtr != module.Ptr)
        {
            if (!string.IsNullOrEmpty(probePath))
            {
                ProbeObject(id, label, worldOnly, parentMovie, probePath);
                _probedModules[id] = module.Ptr;
            }
        }

        // Native Scaleform HAL::Draw BundleEntry routing isolates attached modules directly on the
        // Render Thread without needing cacheAsBitmap or blendMode="layer" (which blanked 3D modules
        // and caused StoryMode measurement stalls). Ensure cacheAsBitmap stays off.
        if (_layerIsolated.TryGetValue(id, out var cur) && cur && !string.IsNullOrEmpty(probePath))
        {
            try
            {
                var obj = parentMovie.GetVariableObject(new FString(probePath));
                if (obj != null && obj.IsValid)
                {
                    obj.SetBool(new FString("cacheAsBitmap"), false);
                    obj.SetString(new FString("blendMode"), new FString("normal"));
                    _layerIsolated[id] = false;
                }
            }
            catch { }
        }

        try
        {
            bool visible = module.IsModuleVisible();
            _setVisible?.Invoke(id, visible ? 1 : 0);
            if (string.Equals(id, "mod/HealthBar", StringComparison.OrdinalIgnoreCase))
            {
                int attached = _isAttached != null ? _isAttached(id) : -1;
                var hb = module as RHudModuleHealthBar;
                // The game auto-hides Health & XP outside combat (bHealthBarRequested=false).
                // When the user attaches or edits Health & XP in VR, request the native bar visible
                // so it can be positioned and read on the arm/headset/dashboard at any time.
                if (hb != null && hb.IsValid)
                {
                    if (attached > 0)
                    {
                        if (!hb.bHealthBarRequested) hb.SetHealthBarVisible(true);
                        if (!hb.bXpBarRequested) hb.SetXpBarVisible(true);
                        _healthForced = true;
                    }
                    else if (_healthForced)
                    {
                        hb.SetHealthBarVisible(false);
                        hb.SetXpBarVisible(false);
                        _healthForced = false;
                    }
                }
                int state = (visible ? 1 : 0) | ((attached > 0 ? 1 : 0) << 1)
                    | ((hb != null && hb.bHealthBarRequested ? 1 : 0) << 2)
                    | ((hb != null && hb.bXpBarRequested ? 1 : 0) << 3)
                    | ((hb != null && hb.bCurrentlyVisible ? 1 : 0) << 4)
                    | ((hb != null && hb.suppress_healthbar ? 1 : 0) << 5);
                if (state != _lastHealthDiag)
                {
                    _lastHealthDiag = state;
                    BmSDK.Framework.Debug.Log($"AKVR HUD HealthBar state: visible={visible} attached={attached} reqH={hb?.bHealthBarRequested} reqXp={hb?.bXpBarRequested} curVis={hb?.bCurrentlyVisible} sup={hb?.suppress_healthbar} root={rootPath} probe={probePath}");
                }
            }
        }
        catch { }
    }

    private void TryProbeCompass(RHudModuleTargets? targets)
    {
        if (_compassProbed || targets == null || !targets.IsValid) return;
        if (!targets.bReadyToCallFunctions && !targets.bFlashInitialised) return;
        var parentMovie = targets.GfxParentMovie;
        if (parentMovie == null || !parentMovie.IsValid) return;

        string rootPath = targets.LocalRootString.ToString();
        if (string.IsNullOrEmpty(rootPath))
        {
            try { rootPath = targets.GetLocalRoot().ToString(); } catch { }
        }
        if (string.IsNullOrEmpty(rootPath)) return;

        _compassProbed = true;
        foreach (var suffix in new[] { ".compass", ".Compass", ".compass_mc", ".CompassMC", ".CompassHolder", ".compassHolder", ".CompassBar", ".compassBar" })
        {
            string path = rootPath + suffix;
            try
            {
                var obj = parentMovie.GetVariableObject(new FString(path));
                if (obj == null || !obj.IsValid) continue;
                var cx = obj.GetColorTransform();
                _probeBegin!("mod/Compass", "Compass", 0);
                obj.SetColorTransform(cx);
                if (_probeEnd!() != 0)
                {
                    BmSDK.Framework.Debug.Log($"AKVR HUD compass sub-clip mapped: {path}");
                    _setVisible?.Invoke("mod/Compass", 1);
                    break;
                }
            }
            catch
            {
                try { _probeEnd?.Invoke(); } catch { }
            }
        }
        foreach (var suffix in new[] { ".ScreenGrapple", ".screenGrapple", ".Grapple", ".grapple", ".GrappleTarget", ".GrappleArrow", ".OffscreenGrapple", ".GrappleCursor", ".MainCursor", ".Grapple2D", ".ScreenGrappleMC", ".grapple_mc" })
        {
            string path = rootPath + suffix;
            try
            {
                var obj = parentMovie.GetVariableObject(new FString(path));
                if (obj == null || !obj.IsValid) continue;
                BmSDK.Framework.Debug.Log($"AKVR HUD Targets sub-clip FOUND: {path}");
            }
            catch { }
        }
    }

    private void TryProbePrompts(RGFxMovieModularHud hud)
    {
        if (_promptsProbed || !hud.bPromptSystemAvailable) return;
        _promptsProbed = true;
        string[] candidates =
        {
            "_root.ShakeMasterMovie.GrandMasterMovie.Prompts",
            "_root.ShakeMasterMovie.GrandMasterMovie.Prompt",
            "_root.ShakeMasterMovie.GrandMasterMovie.PromptHolder",
            "_root.ShakeMasterMovie.GrandMasterMovie.PromptsHolder",
            "_root.ShakeMasterMovie.GrandMasterMovie.ButtonPrompts",
            "_root.ShakeMasterMovie.GrandMasterMovie.HelpPrompts",
            "_root.ShakeMasterMovie.GrandMasterMovie.HelpText",
            "_root.ShakeMasterMovie.GrandMasterMovie.MainPrompt",
            "_root.ShakeMasterMovie.GrandMasterMovie.PromptSystem",
            "_root.ShakeMasterMovie.GrandMasterMovie.PromptContainer",
            "_root.ShakeMasterMovie.GrandMasterMovie.PromptsMC",
            "_root.Prompts",
            "_root.PromptHolder",
            "_root.PromptsHolder",
            "_root.ButtonPrompts",
            "_root.HelpPrompts"
        };
        foreach (var path in candidates)
        {
            try
            {
                var obj = hud.GetVariableObject(new FString(path));
                if (obj == null || !obj.IsValid) continue;
                var cx = obj.GetColorTransform();
                _probeBegin!("mod/Prompts", "Button Prompts", 0);
                obj.SetColorTransform(cx);
                if (_probeEnd!() != 0)
                {
                    BmSDK.Framework.Debug.Log($"AKVR HUD prompts mapped: {path}");
                    _setVisible?.Invoke("mod/Prompts", 1);
                    return;
                }
            }
            catch
            {
                try { _probeEnd?.Invoke(); } catch { }
            }
        }
        BmSDK.Framework.Debug.Log("AKVR HUD prompts: no direct Scaleform clip matched candidate names.");
    }

    private void SyncBatmobileRig(RPlayerController? rpc)
    {
        if (_setBatmobileRig == null) return;
        try
        {
            var bm = rpc?.Pawn as RVehicleBatmobileBase;
            var mesh = (bm != null && bm.IsValid) ? bm.Mesh : null;
            if (bm != null && bm.IsValid && mesh != null && mesh.IsValid)
            {
                // Fixed constant local offset in bm.Mesh space so the dashboard anchor stays
                // 100% rigidly bolted to the Batmobile chassis with zero drift or orbiting.
                const float lx = 60.0f, ly = 0.0f, lz = 110.0f;
                if (_lastBatmobileMesh != mesh.Ptr)
                {
                    _lastBatmobileMesh = mesh.Ptr;
                    _setBatmobileRig(mesh.Ptr, lx, ly, lz);
                    BmSDK.Framework.Debug.Log($"AKVR HUD Batmobile dashboard rig active: mesh=0x{mesh.Ptr:X} local=({lx:F1},{ly:F1},{lz:F1})");
                }
                bool battle = bm.ArmouredMode || bm.bBattleModeControlled || bm.IsInBattleMode();
                if (battle != _lastBatmobileBattle)
                {
                    _lastBatmobileBattle = battle;
                    if (battle) _reprobeBatmobileAt = Environment.TickCount64 + 600;
                }
                if (_reprobeBatmobileAt != 0 && Environment.TickCount64 >= _reprobeBatmobileAt)
                {
                    _reprobeBatmobileAt = 0;
                    _probedModules.Remove("mod/Batmobile");
                }
            }
            else if (_lastBatmobileMesh != IntPtr.Zero)
            {
                _lastBatmobileMesh = IntPtr.Zero;
                _lastBatmobileBattle = false;
                _reprobeBatmobileAt = 0;
                _setBatmobileRig(IntPtr.Zero, 0, 0, 0);
            }
        }
        catch { }
    }

    private void FitEquippedGadgetSource(RGFxMovieRadialGadgetSelect movie)
    {
        long now = Environment.TickCount64;
        if (now < _nextEquippedGadgetLayout) return;
        _nextEquippedGadgetLayout = now + 125;
        bool attached = _isVrLayout?.Invoke() == 1 && _isAttached?.Invoke(EquippedGadgetModule) == 1;
        if (!attached && !_equippedGadgetMoved) return;

        using var path = new FString("_root.GrandLeftParent");
        var clip = movie.GetVariableObject(path);
        if (clip is not { IsValid: true } || !clip.GetPosition(out float x, out float y) ||
            !float.IsFinite(x) || !float.IsFinite(y)) return;

        // The stock aspect callback subtracts a widescreen band from this clip.
        // Use its unshifted position as the capture source, away from the eye texture's left edge.
        if (attached && x < EquippedGadgetStageX - 0.5f)
        {
            clip.SetPosition(EquippedGadgetStageX, y);
            _equippedGadgetMoved = true;
        }
        else if (!attached)
        {
            if (MathF.Abs(x - EquippedGadgetStageX) < 0.5f)
            {
                using var band = new FString("_root.GFxWidescreenAdjustBand");
                float shift = movie.GetVariableNumber(band);
                if (float.IsFinite(shift)) clip.SetPosition(EquippedGadgetStageX - shift, y);
            }
            _equippedGadgetMoved = false;
        }
    }

    public override void OnTick()
    {
        Resolve();
        if (_probeBegin == null) return;

        // Publish radial gadget wheel open state and Batmobile dashboard rig every tick.
        try
        {
            var rpcFast = Game.GetPlayerController(0) as RPlayerController;
            SyncBatmobileRig(rpcFast);
            var tgtFast = rpcFast?.ModularHud?.TargetsModule;
            if (tgtFast != null && tgtFast.IsValid)
            {
                bool sgVis = tgtFast.ScreenGrappleVisible;
                string sgStr = tgtFast.ScreenGrappleString.ToString() ?? "";
                bool isOffscreen = sgStr.IndexOf("OffScreen", StringComparison.OrdinalIgnoreCase) >= 0;
                long tickNow = Environment.TickCount64;
                if (sgVis && isOffscreen)
                    _overheadHoldUntil = tickNow + 45;
                else if (sgVis && !isOffscreen)
                    _overheadHoldUntil = 0;
                bool overhead = (sgVis && isOffscreen) || (!sgVis && tickNow < _overheadHoldUntil);
                if (overhead != _lastScreenGrappleVis)
                {
                    _lastScreenGrappleVis = overhead;
                    _setOverheadGrapple?.Invoke(overhead ? 1 : 0);
                }
            }
            else if (_lastScreenGrappleVis)
            {
                _lastScreenGrappleVis = false;
                _overheadHoldUntil = 0;
                _setOverheadGrapple?.Invoke(0);
            }
            var radial = rpcFast?.RadialGadgetSelect;
            int wheelOpen = (radial != null && radial.IsValid && radial.bWheelOpen) ? 1 : 0;
            if (wheelOpen != _lastWheelOpen)
            {
                _lastWheelOpen = wheelOpen;
                _radialWheelSet?.Invoke(wheelOpen);
            }
            if (radial != null && radial.IsValid && radial.bMovieIsOpen)
            {
                if (radial.Ptr != _lastRadialPtr)
                {
                    _lastRadialPtr = radial.Ptr;
                    _nextEquippedGadgetLayout = 0;
                    _equippedGadgetMoved = false;
                    ProbeObject(EquippedGadgetModule, "Equipped Gadget & Wheel", false, radial, "_root");
                }
                if (wheelOpen == 0) FitEquippedGadgetSource(radial);
                _setVisible?.Invoke(EquippedGadgetModule, 1);
            }
            else if (_lastRadialPtr != IntPtr.Zero)
            {
                _setVisible?.Invoke(EquippedGadgetModule, 0);
            }
        }
        catch { }

        long now = Environment.TickCount64;
        if (now < _nextPoll) return;
        _nextPoll = now + 750;

        try
        {
            var rpc = Game.GetPlayerController(0) as RPlayerController;
            var hud = rpc?.ModularHud;
            if (hud == null || !hud.IsValid)
            {
                if (_lastHudPtr != IntPtr.Zero) ResetState();
                return;
            }

            if (hud.Ptr != _lastHudPtr)
            {
                ResetState();
                _lastHudPtr = hud.Ptr;
            }

            SyncModule("mod/HealthBar", "Health & XP", false, hud.HealthBarModule);
            foreach (var gs in Game.FindObjects<RHudModuleGadgetSelect>())
            {
                if (gs != null && gs.IsValid && (gs.bReadyToCallFunctions || gs.bFlashInitialised))
                {
                    SyncModule("mod/GadgetSelect", "Equipped Gadget", false, gs);
                    break;
                }
            }
            SyncModule("mod/Objectives", "Objectives", false, hud.ObjectivesModule);
            SyncModule("mod/StoryMode", "Story Mode HUD", false, hud.StoryModeModule);
            SyncModule("mod/AlertsAndSurveillance", "Alerts & Surveillance", false, hud.AlertsAndSurveillanceModule);
            SyncModule("mod/Batmobile", "Batmobile HUD", false, hud.BatmobileModule);
            SyncModule("mod/DetectiveMode", "Detective Mode", false, hud.DetectiveModeModule);
            SyncModule("mod/LocalRadar", "Local Radar", false, hud.LocalRadarModule);
            SyncModule("mod/Boss", "Boss Health Bar", false, hud.BossModule);
            SyncModule("mod/ChallengeMode", "Challenge / Combo", false, hud.ChallengeModeModule);
            SyncModule("mod/RoomName", "Location / Room Name", false, hud.RoomNameModule);
            SyncModule("mod/Scanner", "Scanner", false, hud.ScannerModule);
            SyncModule("mod/CrimeSceneInfo", "Crime Scene Info", false, hud.CrimeSceneInfoModule);
            SyncModule("mod/DownloadProgress", "Download Progress", false, hud.DownloadProgressModule);
            SyncModule("mod/DetectiveJamming", "Detective Jamming", false, hud.DetectiveModeJammingModule);
            SyncModule("mod/HackingMode", "Hacking Mode", false, hud.HackingModeModule);
            SyncModule("mod/ForensicDetail", "Forensic Detail", false, hud.ForensicDetailModule);
            SyncModule("mod/ForensicBeacon", "Forensic Beacon", false, hud.ForensicBeaconModule);
            SyncModule("mod/ExtraSequence", "Extra Sequence", false, hud.ExtraSequenceModule);
            SyncModule("mod/Bespoke", "Mission / Bespoke HUD", false, hud.BespokeModule);
            SyncModule("mod/HeavyTankScan", "Tank Scan", false, hud.HeavyTankScanModule);
            SyncModule("mod/SuicideCars", "Pursuit / Drones", false, hud.SuicideCarsModule);
            SyncModule("mod/Firefly", "Firefly Pursuit", false, hud.FireflyModule);
            SyncModule("mod/Targets", "Targets & Grapple (World)", true, hud.TargetsModule);
            TryProbeCompass(hud.TargetsModule);
            TryProbePrompts(hud);

            if (!_grandMasterProbed)
            {
                _grandMasterProbed = true;
                ProbeObject("mod/GrandMaster", "GrandMaster (Container)", true, hud, "_root.ShakeMasterMovie.GrandMasterMovie");
                ProbeObject("mod/HudRoot", "HUD Root (Container)", true, hud, "_root");
                BmSDK.Framework.Debug.Log($"AKVR HUD MinimalHudMode={hud.MinimalHudMode} bPromptSystemAvailable={hud.bPromptSystemAvailable}");
            }

            // Log any newly opened GFxMoviePlayer instances so we can identify movies hosting
            // equipped-gadget or button-prompt widgets if they live outside ModularHud.
            foreach (var mov in Game.FindObjects<GFxMoviePlayer>())
            {
                if (mov == null || !mov.IsValid || !mov.bMovieIsOpen) continue;
                if (_loggedMovies.Add(mov.Ptr))
                    BmSDK.Framework.Debug.Log($"AKVR HUD open GFxMovie: {mov.GetType().Name} name={mov.Name} ptr=0x{mov.Ptr:X}");
            }

            var scoreHud = rpc?.HudMovieScore;
            if (scoreHud != null && scoreHud.IsValid && scoreHud.bMovieIsOpen)
            {
                if (scoreHud.Ptr != _lastScorePtr)
                {
                    _lastScorePtr = scoreHud.Ptr;
                    ProbeObject("mod/ScoreHUD", "Challenge Score HUD", false, scoreHud, "_root");
                }
                _setVisible?.Invoke("mod/ScoreHUD", 1);
            }
            else if (_lastScorePtr != IntPtr.Zero)
            {
                _setVisible?.Invoke("mod/ScoreHUD", 0);
            }

            var missionWheel = rpc?.MissionWheelMovie;
            if (missionWheel != null && missionWheel.IsValid && missionWheel.bMovieIsOpen)
            {
                if (missionWheel.Ptr != _lastMissionWheelPtr)
                {
                    _lastMissionWheelPtr = missionWheel.Ptr;
                    ProbeObject("mod/MissionWheel", "Mission Wheel", false, missionWheel, "_root");
                }
                _setVisible?.Invoke("mod/MissionWheel", 1);
            }
            else if (_lastMissionWheelPtr != IntPtr.Zero)
            {
                _setVisible?.Invoke("mod/MissionWheel", 0);
            }
        }
        catch { }
    }
}
