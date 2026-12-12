// KNIGHTPANEL 2026-12-09 (JJ: "redesign it to make it more like the Assassin's Creed ones ... uniquely suited to Arkham Knight").
// The game side of the new panel for the FORK (andyalpa's motion-control version, AKVR-Fork-Launch-VR.bat) (included inside hooks.cpp's namespace, after draw_panel): every id of
// src/panel/knight_panel_ui.hpp mapped to the same setter and the same saving the old drawer rows used. The old drawers are the
// TESTS page (draw_panel(true)), which also keeps the fine-tuning editors (gadgets, holsters, hand poses, cockpit switches).
namespace kp = ::ak::panel;

bool kp_step_f(const char* id, float* v, float lo, float hi, const char* fmt) { return SliderStep(id, v, lo, hi, fmt, ImGuiSliderFlags_AlwaysClamp); }
bool kp_step_i(const char* id, int* v, int lo, int hi, const char* fmt)
{
    float f = (float)*v; const bool ch = SliderStep(id, &f, (float)lo, (float)hi, "%.0f", ImGuiSliderFlags_AlwaysClamp);
    *v = (int)lroundf(f); (void)fmt; return ch;
}
void kp_style(ImGuiIO& io) { ::ak::panel_look::style(io, &kp_step_f, &kp_step_i); }

// PANELLOG 2026-12-10 (JJ: "I can't seem to change the 3D method"): every choice the panel makes, the row the controller cursor
// is on and each A / left / right press, in akvr_panel_log.txt beside the settings (rewritten each launch; a few lines a second).
void kp_log(const char* fmt, ...)
{
    static FILE* f = nullptr; static bool tried = false;
    if (!tried)
    {
        tried = true;
        std::wstring p = settings_path();
        if (!p.empty()) { p = p.substr(0, p.find_last_of(L"\\/") + 1) + L"akvr_panel_log.txt"; f = _wfsopen(p.c_str(), L"w", 0x40 /* _SH_DENYNO: readable while the game runs */); }
    }
    if (!f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%02u:%02u:%02u.%03u ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    va_list ap; va_start(ap, fmt); vfprintf(f, fmt, ap); va_end(ap);
    fputc('\n', f); fflush(f);
}

struct GamePanel final : kp::PanelApi {
    static constexpr int kHigh = 2860;
    char nt[160] = "";
    char buf[kp::T_COUNT][200] = {};
    int reconDebug = 0; bool vigPrev = false;

    static const std::wstring& wrist_marker()
    {
        static const std::wstring marker = [] {
            const auto path = settings_path();
            if (path.empty()) return std::wstring{};
            return path.substr(0, path.find_last_of(L"\\/")) + L"\\akn\\wrist_hologram.enable";
        }();
        return marker;
    }
    void set_h(int h)
    {
        const int maxH = akvr_early_max_height();
        if (maxH > 0 && h > maxH) h = maxH;
        akvr_engine_res_set(h);
        if (akvr_engine_res() > 0) akvr_early_size_set(akvr_engine_res());
        g_sliderDirty = true;
    }
    bool has(kp::K k, int id) override
    {
        switch (k)
        {
        case kp::K_B:
            if (id == kp::B_FpHideHead) return akn_query("akn_cowl_test_state") >= 0;
            if (id == kp::B_Screen3D || id == kp::B_ScreenLean) return akvr_engine_stereo();   // BIGSCREEN3D: engine stereo only
            return true;
        case kp::K_F:
            if (id == kp::F_MarkerSize || id == kp::F_FovScale) return akvr_engine_stereo();
            if (id == kp::F_WristL || id == kp::F_WristR) { akvr::ik::ArmCalibration pr{}; return akvr_arm_calibration_get(pr); }
            return true;
        case kp::K_I: return true;
        case kp::K_A:
            if (id == kp::A_ResetArmCalib) { akvr::ik::ArmCalibration pr{}; return akvr_arm_calibration_get(pr); }
            if (id == kp::A_RecordSeg) return akvr_engine_stereo();   // MKRREC: engine stereo only (the marker census lives in AKN)
            return true;
        case kp::K_R: return id == kp::R_HudParts || (id == kp::R_FrameRate && akvr_xr_native());
        }
        return false;
    }
    bool b(kp::B k) override
    {
        switch (k)
        {
        case kp::B_HeadTracking: return akvr_head_state().on;
        case kp::B_FirstPerson: return akvr_fp();
        case kp::B_FpHead: return akvr_fp_head();
        case kp::B_KeepLevel: return akvr_head_pitch_unlink() != 2;
        case kp::B_CamSwing: return akvr_cam_swing();
        case kp::B_HeadSteer: return akvr_cam_head_steer();
        case kp::B_AimHead: return akvr_cam_aim_head();
        case kp::B_HudOnHead: return akvr_xr_hud_space() == 1;
        case kp::B_MenuFit: return akvr_menu_fit();
        case kp::B_FloatScreen: return akvr_xr_screen_mode();
        case kp::B_AudioSync: return akvr_audiosync();
        case kp::B_VigPreview: return vigPrev;
        case kp::B_ShowTests: return g_showAdvanced;
        case kp::B_ReconHistory: return g_reconHist != 0;
        case kp::B_ReconLf: return g_reconLf != 0;
        case kp::B_ReconClean: return g_reconClean != 0;
        case kp::B_Screen3D: return akvr_xr_screen3d();      // BIGSCREEN3D
        case kp::B_ScreenLean: return akvr_xr_screen_lean();
        case kp::B_VrLive: return akvr_xr_session_running() && akvr_xr_displaying();
        case kp::B_EngineStereo: return akvr_engine_stereo();
        case kp::B_Geo11: return akvr_xr_native() && !akvr_engine_stereo();
        case kp::B_HudLayer: return akvr_hudsplit_layer();
        case kp::B_DlssOn: return akvr_dlss_mode() > 0;
        case kp::B_Mirror: return g_desktopMirror;
        case kp::B_PhysxCpu: return akvr_physx_cpu();
        case kp::B_FpHideHead: return g_fpHideHead;
        case kp::B_FpNoBob: return akvr_fp_remove_locomotion_bob();
        case kp::B_CockpitRecenter: return akvr_batmobile_recenter_enabled();
        case kp::B_CockpitHideHead: return g_batmobileHideDriverHead.load();
        case kp::B_MotionPad: return akvr_gameplay_enabled();
        case kp::B_PadMerge: return akvr_pad_merge_on();
        case kp::B_HeadMoveSmall: return akvr_gameplay_movement_deadzone() > 0;
        case kp::B_ArmTrack: return akvr_arm_ik_drive_enabled();
        case kp::B_HandGestures: return akvr_hand_gestures_enabled();
        case kp::B_BodyFollow: return akvr_body_follow_enabled();
        case kp::B_Roomscale: return akvr_roomscale_enabled();
        case kp::B_GadgetBody: return akvr_gadget_pose_on();
        case kp::B_Holsters: return akvr_holsters_on();
        case kp::B_ForearmBeam: return akvr::forearm::beam_enabled();
        case kp::B_WristWheel: { const std::wstring& m = wrist_marker(); if (m.empty()) return false; const DWORD at = GetFileAttributesW(m.c_str()); return at != INVALID_FILE_ATTRIBUTES && !(at & FILE_ATTRIBUTE_DIRECTORY); }
        case kp::B_RoofAutoHide: return (akvr_batmobile_roof_options() & 1) != 0;
        case kp::B_RoofAnimate: return (akvr_batmobile_roof_options() & 2) != 0;
        case kp::B_RoofHide: return akvr_batmobile_hide_roof() != 0;
        case kp::B_PadInUse: return akvr_pad_merge_real_age_ms() < 2000;
        case kp::B_Calibrating: return akvr_arm_calibration_active();
        case kp::B_InCockpit: return InterlockedCompareExchange(&g_handleWizardStatus, 0, 0) == 1;
        default: return false;
        }
    }
    void set_b(kp::B k, bool v) override
    {
        kp_log("switch %d -> %s", int(k), v ? "on" : "off");
        char c[48];
        switch (k)
        {
        case kp::B_HeadTracking: if (akvr_head_state().on != v) akvr_head_toggle(); return;
        case kp::B_FirstPerson: akvr_fp_set(v); break;
        case kp::B_FpHead: akvr_fp_head_set(v); break;
        case kp::B_KeepLevel: akvr_head_pitch_unlink_set(v ? 0 : 2); break;
        case kp::B_CamSwing: akvr_cam_swing_set(v); break;
        case kp::B_HeadSteer: akvr_cam_head_steer_set(v); break;
        case kp::B_AimHead: akvr_cam_aim_head_set(v); break;
        case kp::B_HudOnHead: akvr_xr_hud_space_set(v ? 1 : 2); break;
        case kp::B_MenuFit: akvr_menu_fit_set(v); break;
        case kp::B_FloatScreen: if (akvr_xr_screen_mode() != v) akvr_xr_screen_mode_toggle(); return;
        case kp::B_Screen3D: akvr_xr_screen3d_set(v); break;      // BIGSCREEN3D (saved below)
        case kp::B_ScreenLean: akvr_xr_screen_lean_set(v); break;
        case kp::B_AudioSync: akvr_audiosync_set(v); break;
        case kp::B_VigPreview: vigPrev = v; akvr_xr_vig_preview(v); return;
        case kp::B_ShowTests: g_showAdvanced = v; return;   // session only, as advancedpanel= is never written back
        case kp::B_ReconHistory: g_reconHist = v; snprintf(c, sizeof(c), "recon history %d", v ? 1 : 0); akn_command(c); break;
        case kp::B_ReconLf: g_reconLf = v; snprintf(c, sizeof(c), "recon lf %d", v ? 1 : 0); akn_command(c); break;
        case kp::B_Mirror: g_desktopMirror = v; break;
        case kp::B_PhysxCpu: akvr_physx_cpu_set(v); break;
        case kp::B_FpHideHead: g_fpHideHead = v; akn_command(v ? "cowltest 1" : "cowltest 0"); break;
        case kp::B_FpNoBob: akvr_fp_remove_locomotion_bob_set(v); break;
        case kp::B_CockpitRecenter: akvr_batmobile_recenter_enabled_set(v); break;
        case kp::B_CockpitHideHead: g_batmobileHideDriverHead.store(v); break;
        case kp::B_MotionPad: if (v) akvr_xr_input_enable(true); akvr_gameplay_enable(v); break;
        case kp::B_PadMerge: akvr_pad_merge_set(v); break;
        case kp::B_HeadMoveSmall: akvr_gameplay_movement_deadzone_set(v ? .3f : 0.f); break;
        case kp::B_ArmTrack: if (v) akvr_xr_input_enable(true); akvr_arm_ik_drive_enable(v); break;
        case kp::B_HandGestures: akvr_hand_gestures_enable(v); break;
        case kp::B_BodyFollow: akvr_body_follow_enable(v); break;
        case kp::B_Roomscale: akvr_roomscale_enable(v); break;
        case kp::B_GadgetBody: akvr_gadget_pose_on_set(v); break;
        case kp::B_Holsters: akvr_holsters_on_set(v); break;
        case kp::B_ForearmBeam: akvr::forearm::set_beam_enabled(v); break;
        case kp::B_WristWheel:
        {   // WristHologram.cs polls this marker file during gameplay (same as the old panel's checkbox)
            const std::wstring& m = wrist_marker(); if (m.empty()) return;
            if (v) { HANDLE h = CreateFileW(m.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr); if (h != INVALID_HANDLE_VALUE) CloseHandle(h); else snprintf(nt, sizeof(nt), "Could not change the wrist test (Windows error %lu).", GetLastError()); }
            else DeleteFileW(m.c_str());
            return;
        }
        case kp::B_RoofAutoHide: InterlockedExchange(&g_batmobileAutoHideRoof, v ? 1 : 0); break;
        case kp::B_RoofAnimate: InterlockedExchange(&g_batmobileAnimateRoof, v ? 1 : 0); break;
        case kp::B_RoofHide: InterlockedExchange(&g_batmobileHideRoof, v ? 1 : 0); break;
        case kp::B_ReconClean:
            g_reconClean = v;
            snprintf(c, sizeof(c), "recon nearcm %d", v ? 15 : 0); akn_command(c);
            snprintf(c, sizeof(c), "recon moved %d", v ? 1 : 0); akn_command(c);
            snprintf(c, sizeof(c), "recon shine %d", v ? 1 : 0); akn_command(c);
            break;
        default: return;
        }
        settings_save();
    }
    float world_scale()
    {
        if (akvr_engine_stereo()) return akvr_head_pos_scale() / kLeanAt1;
        if (akvr_xr_native()) return akvr_geo11conv_scale();
        return akvr_head_stereo() / kStereoAt1;
    }
    void set_world_scale(float v)
    {
        if (akvr_engine_stereo()) akvr_head_pos_scale_set(v * kLeanAt1);
        else if (akvr_xr_native()) akvr_geo11conv_scale_set(v);
        else akvr_head_stereo_set(v * kStereoAt1);
    }
    float f(kp::F k) override
    {
        switch (k)
        {
        case kp::F_WorldScale: return world_scale();
        case kp::F_ResScale: { const int cur = akvr_engine_res(); return (float)(cur > 0 ? cur : kHigh) / (float)kHigh; }
        case kp::F_CamRight: return akvr_head_shoulder();
        case kp::F_CamUp: return akvr_head_offset_up();
        case kp::F_CamFwd: return akvr_head_offset_fwd();
        case kp::F_StickHeight: return akvr_head_stick_height();
        case kp::F_PitchMax: return akvr_cam_tp_pitch_max();
        case kp::F_FpFwd: return akvr_fp_fwd();
        case kp::F_FpUp: return akvr_fp_up();
        case kp::F_FpLeanMin: return akvr_fp_lean_min();
        case kp::F_FpSmooth: return akvr_fp_smooth();
        case kp::F_MarkerSize: return akvr_xr_marker_scale();
        case kp::F_HudScale: return akvr_hud_scale();
        case kp::F_HudRaise: return akvr_hud_raise() * 100.0f;
        case kp::F_HudDist: return akvr_geo11_hud_dist();
        case kp::F_VigStrength: return akvr_xr_vig_strength();
        case kp::F_VigClear: return akvr_xr_vig_clear();
        case kp::F_FloatSize: return akvr_xr_float_screen_scale() * 100.0f;
        case kp::F_MenuSize: return akvr_xr_menu_zoom() * 100.0f;
        case kp::F_MenuSide: return akvr_head_menu_side();
        case kp::F_MenuBack: return akvr_xr_menu_back_opacity() * 100.0f;
        case kp::F_MenuFeather: return akvr_xr_menu_back_feather() * 100.0f;
        case kp::F_MapSize: return akvr_xr_pause_zoom() * 100.0f;
        case kp::F_PauseSize: return akvr_xr_pause_menu_size() * 100.0f;
        case kp::F_PauseDim: return akvr_xr_pause_dim() * 100.0f;
        case kp::F_SplashSize: return akvr_xr_splash_zoom() * 100.0f;
        case kp::F_LoadSize: return akvr_xr_load_zoom() * 100.0f;
        case kp::F_LoadUp: return akvr_xr_load_up();
        case kp::F_ScreenDist: return akvr_xr_screen_near();
        case kp::F_OtherEdge: return akvr_xr_other_edge();   // OTHEREDGE
        case kp::F_FovScale: return akvr_xr_fov_scale();
        case kp::F_FpTorsoRaise: return akvr_fp_crouch_torso_upright() * 100.0f;
        case kp::F_FpTorsoLift: return akvr_fp_crouch_torso_lift();
        case kp::F_CockpitFwd: return g_batmobileSeatCm[0].load();
        case kp::F_CockpitSide: return g_batmobileSeatCm[1].load();
        case kp::F_CockpitUp: return g_batmobileSeatCm[2].load();
        case kp::F_RoomLean: return akvr_roomscale_radius() * 100.0f;
        case kp::F_WristL: case kp::F_WristR:
        { akvr::ik::ArmCalibration pr{}; if (!akvr_arm_calibration_get(pr)) return 0.0f; return pr.arms[k == kp::F_WristR ? 1 : 0].wristOffset * 100.0f; }
        default: return 0.0f;
        }
    }
    // Every slider change already marks g_sliderDirty (SliderStep); the panel saves once nothing is being dragged.
    void set_f(kp::F k, float v) override
    {
        switch (k)
        {
        case kp::F_WorldScale: set_world_scale(v); break;
        case kp::F_ResScale: set_h(((int)lroundf(v * (float)kHigh) + 2) & ~3); break;   // steps of 4, so 1.00 stays exactly High
        case kp::F_CamRight: akvr_head_shoulder_set(v); break;
        case kp::F_CamUp: akvr_head_offset_up_set(v); break;
        case kp::F_CamFwd: akvr_head_offset_fwd_set(v); break;
        case kp::F_StickHeight: akvr_head_stick_height_set(v); break;
        case kp::F_PitchMax: akvr_cam_tp_pitch_max_set(v); break;
        case kp::F_FpFwd: akvr_fp_fwd_set(v); break;
        case kp::F_FpUp: akvr_fp_up_set(v); break;
        case kp::F_FpLeanMin: akvr_fp_lean_min_set(v); break;
        case kp::F_FpSmooth: akvr_fp_smooth_set(v); break;
        case kp::F_MarkerSize: akvr_xr_marker_scale_set(v); break;
        case kp::F_HudScale: akvr_hud_scale_set(v); break;
        case kp::F_HudRaise: akvr_hud_raise_set(v / 100.0f); break;
        case kp::F_HudDist: akvr_geo11_hud_dist_set(v); break;
        case kp::F_VigStrength: akvr_xr_vig_strength_set(v); break;
        case kp::F_VigClear: akvr_xr_vig_clear_set(v); break;
        case kp::F_FloatSize: akvr_xr_float_screen_scale_set(v / 100.0f); break;
        case kp::F_MenuSize: akvr_xr_menu_zoom_set(v / 100.0f); break;
        case kp::F_MenuSide: akvr_head_menu_side_set(v); break;
        case kp::F_MenuBack: akvr_xr_menu_back_opacity_set(v / 100.0f); break;
        case kp::F_MenuFeather: akvr_xr_menu_back_feather_set(v / 100.0f); break;
        case kp::F_MapSize: akvr_xr_pause_zoom_set(v / 100.0f); break;
        case kp::F_PauseSize: akvr_xr_pause_menu_size_set(v / 100.0f); break;
        case kp::F_PauseDim: akvr_xr_pause_dim_set(v / 100.0f); break;
        case kp::F_SplashSize: akvr_xr_splash_zoom_set(v / 100.0f); break;
        case kp::F_LoadSize: akvr_xr_load_zoom_set(v / 100.0f); break;
        case kp::F_LoadUp: akvr_xr_load_up_set(v); break;
        case kp::F_ScreenDist: akvr_xr_screen_near_set(v); break;
        case kp::F_OtherEdge: akvr_xr_other_edge_set(v); break;   // OTHEREDGE
        case kp::F_FovScale: akvr_xr_fov_scale_set(v); break;
        case kp::F_FpTorsoRaise: akvr_fp_crouch_torso_upright_set(v / 100.0f); break;
        case kp::F_FpTorsoLift: akvr_fp_crouch_torso_lift_set(v); break;
        case kp::F_CockpitFwd: g_batmobileSeatCm[0].store(v); break;
        case kp::F_CockpitSide: g_batmobileSeatCm[1].store(v); break;
        case kp::F_CockpitUp: g_batmobileSeatCm[2].store(v); break;
        case kp::F_RoomLean: akvr_roomscale_radius_set(v * .01f); break;
        case kp::F_WristL: case kp::F_WristR:
        { akvr::ik::ArmCalibration pr{}; if (!akvr_arm_calibration_get(pr)) return; pr.arms[k == kp::F_WristR ? 1 : 0].wristOffset = v * .01f; akvr_arm_calibration_set(pr); break; }
        default: return;
        }
        g_sliderDirty = true;
    }
    int i(kp::I k) override
    {
        switch (k)
        {
        case kp::I_Stereo:
        {
            const int st = akn_query("akn_afw_state");   // AKN's live state (command.txt tests change it too)
            if (st >= 0) { g_afwSet = (st & 2) ? 2 : (st & 1); g_afwModeSet = (st >> 4) & 15; }
            return g_monoRendering ? 3 : g_afwSet;
        }
        case kp::I_AfwMode: return g_afwModeSet;
        case kp::I_DlssMode: return akvr_dlss_mode();
        case kp::I_DlssModel: return DlssPresets[g_dlssModelSetting < 0 || g_dlssModelSetting > 4 ? 0 : g_dlssModelSetting];
        case kp::I_MipBias: return g_textureSharpnessSetting;
        case kp::I_MirrorRate: return g_desktopMirrorRate;
        case kp::I_MoveDir: return akvr_gameplay_direction();
        case kp::I_ResPreset: return akvr_engine_res();
        case kp::I_ReconDebug: return reconDebug;
        case kp::I_ReconPreset:   // RECONPOST: AKN's live preset; Custom when the edge slider no longer matches it
        {
            static const float edge[4]{1.0f, 1.0f, 0.75f, 0.50f};
            const int p = akn_query("akn_recon_preset");
            if (p < 1 || p > 3) return 0;
            const float m = akvr_xr_other_edge();
            return (m > edge[p] - 0.005f && m < edge[p] + 0.005f) ? p : 0;
        }
        default: return 0;
        }
    }
    void set_i(kp::I k, int v) override
    {
        kp_log("choice %d -> %d%s", int(k), v, k == kp::I_Stereo ? "  (3D method: 0 both drawn, 1 warped, 2 rebuilt, 3 flat)" : "");
        char c[40];
        switch (k)
        {
        case kp::I_Stereo:
            select_rendering(v == 3 ? 2 : v == 2 ? 3 : v);   // the fork's own switch (adds the flat picture); 2 = rebuilt is its 3
            settings_save(); return;
        case kp::I_AfwMode: g_afwModeSet = v; snprintf(c, sizeof(c), "afwmode %d", v); akn_command(c); settings_save(); return;
        case kp::I_DlssMode: akvr_dlss_mode_set(v); settings_save(); return;
        case kp::I_DlssModel: for (int q = 0; q < 5; ++q) if (DlssPresets[q] == v) select_dlss_model(q); settings_save(); return;
        case kp::I_MipBias: select_texture_sharpness(v); settings_save(); return;
        case kp::I_MirrorRate: g_desktopMirrorRate = v; settings_save(); return;
        case kp::I_MoveDir: akvr_gameplay_direction_set(v); settings_save(); return;
        case kp::I_ResPreset: set_h(v); settings_save(); return;
        case kp::I_ReconDebug: reconDebug = v; snprintf(c, sizeof(c), "recon debug %d", v); akn_command(c); return;
        case kp::I_ReconPreset:   // RECONPOST: AKN sets its own keys; the edge slider is ours (doc 9.15: 1.00 / 0.75 / 0.50)
        {
            static const float edge[4]{1.0f, 1.0f, 0.75f, 0.50f};
            const int p = v < 0 ? 0 : (v > 3 ? 3 : v);
            snprintf(c, sizeof(c), "recon preset %d", p); akn_command(c);
            if (p >= 1) akvr_xr_other_edge_set(edge[p]);
            if (p >= 1) { g_reconHist = 1; g_reconLf = p == 3 ? 0 : 1; }   // what the preset sets in AKN, so the toggles and the ini agree
            settings_save(); return;
        }
        default: return;
        }
    }
    void act(kp::A a) override
    {
        kp_log("button %d", int(a));
        switch (a)
        {
        case kp::A_Recentre: akvr_head_recenter(); break;
        case kp::A_Capture: capture_all(); break;
        case kp::A_CaptureLater: g_capLaterAt = GetTickCount64() + 3000; break;
        case kp::A_RecordSeg: g_recSegAt = GetTickCount64() + 3000; g_recSegEnd = 0; break;   // MKRREC
        case kp::A_ResetCam: akvr_head_shoulder_set(0.0f); akvr_head_offset_up_set(0.0f); akvr_head_offset_fwd_set(0.0f); settings_save(); break;
        case kp::A_WorldScale1: set_world_scale(1.0f); if (akvr_xr_native() && !akvr_engine_stereo()) akvr_geo11conv_commit(); settings_save(); break;
        case kp::A_HudFar: akvr_geo11_hud_dist_set(0.0f); settings_save(); break;
        case kp::A_FloatScreenToggle: akvr_xr_screen_mode_toggle(); break;
        case kp::A_ChestPreset: akvr_fp_fwd_set(24.0f); akvr_fp_up_set(-8.0f); settings_save(); break;
        case kp::A_ResetCockpit: for (int ax = 0; ax < 3; ++ax) g_batmobileSeatCm[ax].store(0.f); settings_save(); break;
        case kp::A_CalibrateArms: akvr_xr_input_enable(true); akvr_gamepad_set_menu(true); akvr_arm_calibration_start(); break;
        case kp::A_CancelCalib: akvr_arm_calibration_cancel(); break;
        case kp::A_ResetArmCalib: akvr_arm_calibration_set({}); akvr_arm_calibration_cancel(); settings_save(); break;
        case kp::A_CalHandles: case kp::A_CalWheel: case kp::A_CalBattle: case kp::A_CalRoof:
            if (InterlockedCompareExchange(&g_handleWizardStatus, 0, 0) != 1) { snprintf(nt, sizeof(nt), "Sit in the first-person cockpit with arm tracking on first."); break; }
            InterlockedExchange(&g_handleWizardRequest, a == kp::A_CalHandles ? 1 : a == kp::A_CalWheel ? 3 : a == kp::A_CalBattle ? 4 : 5);
            InterlockedExchange(&g_panelCmd, 2);   // closes the panel, as the old buttons did
            break;
        default: break;
        }
    }
    const char* text(kp::T k) override
    {
        char* o = buf[k]; o[0] = 0;
        const size_t n = sizeof(buf[k]);
        switch (k)
        {
        case kp::T_Status:
            snprintf(o, n, "%s", (akvr_xr_session_running() && akvr_xr_displaying()) ? "on" : (akvr_xr_session_running() ? "connected, not showing yet" : "not connected"));
            break;
        case kp::T_Rate: snprintf(o, n, "%.0f", ImGui::GetIO().Framerate); break;
        case kp::T_Version: snprintf(o, n, "motion-control version  (" __DATE__ ")"); break;
        case kp::T_FovInfo: snprintf(o, n, "%.0f %% of the headset's view", akvr_xr_fov_scale() * 100.0f); break;
        case kp::T_ArmStatus:
        {
            if (akvr_arm_calibration_active())
                snprintf(o, n, "%s", !akvr_arm_calibration_tracking_ready() ? "Waiting for the headset and both controllers" :
                    !akvr_arm_calibration_armed() ? "Let go of both triggers to begin this pose" : "Hold both triggers and stay still");
            else { akvr::ik::ArmCalibration pr{};
                if (akvr_arm_calibration_get(pr)) snprintf(o, n, "Arms measured: left %.0f cm, right %.0f cm%s", pr.arms[0].span * 100, pr.arms[1].span * 100, pr.hasNeutralGrip ? "" : " (calibrate again for the wrists)");
                else snprintf(o, n, "Not calibrated: Batman's own arm lengths."); }
            break;
        }
        case kp::T_ResNow: { uint32_t bw = 0, bh = 0; akvr_xr_backbuffer_size(bw, bh); snprintf(o, n, "%u x %u per eye", bw, bh); break; }
        case kp::T_ResNext:
        {
            const int h = akvr_engine_res();
            const int w = ((akvr_xr_native() && !akvr_engine_stereo()) ? (h * akvr_geo11_shape()) / 1000 : (h * akvr_engine_shape()) / 1000) & ~7;
            if (h) snprintf(o, n, "%d x %d  (%.1f million pixels per eye)", w, h, (float)w * (float)h / 1e6f);
            else snprintf(o, n, "the game picks its own size");
            break;
        }
        case kp::T_ResWarn:
        {
            const int h = akvr_engine_res();
            const int w = ((akvr_xr_native() && !akvr_engine_stereo()) ? (h * akvr_geo11_shape()) / 1000 : (h * akvr_engine_shape()) / 1000) & ~7;
            uint32_t rw = 0, rh = 0, mw = 0, mh = 0; akvr_xr_recommended_size(rw, rh, mw, mh);
            if (h && mw && mh && ((uint32_t)w > mw || (uint32_t)h > mh))
                snprintf(o, n, "Bigger than this headset accepts (%u x %u per eye): it may show black. Pick a smaller size.", mw, mh);
            else if (h > kHigh)
                snprintf(o, n, "Above High: for sharper headsets and faster graphics cards than the tested RTX 4070 Ti.");
            break;
        }
        case kp::T_DlssSize:
        {
            static const float kSc[] = { 1.0f, 1.0f, 0.77f, 0.667f, 0.58f, 0.5f };
            const int dm = akvr_dlss_mode(), oh = akvr_engine_res(), ow = (oh * akvr_engine_shape() / 1000) & ~7;
            const float sc = kSc[dm < 0 || dm > 5 ? 0 : dm];
            if (dm > 0) snprintf(o, n, "The game draws about %d x %d per eye; DLSS builds %d x %d.", (int)(ow * sc) & ~7, (int)(oh * sc) & ~7, ow, oh);
            else snprintf(o, n, "Off: the game draws %d x %d per eye with its own smoothing.", ow, oh);
            break;
        }
        case kp::T_FpStatus: snprintf(o, n, "%s", akvr_fp_status()); break;
        case kp::T_CaptureLast: if (!g_capDir.empty()) { size_t c = 0; wcstombs_s(&c, o, n, g_capDir.c_str(), _TRUNCATE); } break;
        case kp::T_HudSizeMissing: if (!akvr_hud_scale_found()) snprintf(o, n, "HUD size control not found in this game build."); break;
        default: break;
        }
        return o;
    }
    void draw_raw(kp::R r) override
    {
        if (r == kp::R_HudParts) draw_hud_parts();
        else if (r == kp::R_FrameRate) draw_frame_rate();
    }
    void draw_classic() override { draw_panel(true); }
    float max_res_scale() override { const int maxH = akvr_early_max_height(); return maxH > 0 ? (float)maxH / (float)kHigh : 2.0f; }
    char* note() override { return nt; }
    double time() override { return (double)GetTickCount64() / 1000.0; }
};

// The panel frame: LB / RB (and Page Up / Down) step sections; saves slider changes once nothing is held, as before.
void draw_knight_panel()
{
    static GamePanel api;
    int step = 0;
    if (ImGui::IsKeyPressed(ImGuiKey_GamepadR1, false) || ImGui::IsKeyPressed(ImGuiKey_PageDown, false)) step = 1;
    if (ImGui::IsKeyPressed(ImGuiKey_GamepadL1, false) || ImGui::IsKeyPressed(ImGuiKey_PageUp, false)) step = -1;
    {   // the first controller press after opening moves the cursor at once
        static bool s_wasMenu = false; const bool menu = akvr_gamepad_menu();
        if (menu && !s_wasMenu) { ImGui::SetWindowFocus("VR panel"); ::vrpanel::request_focus(); }
        s_wasMenu = menu;
    }
    static ULONGLONG s_noteAt = 0; static char s_last[160] = "";
    if (strcmp(api.nt, s_last)) { strcpy_s(s_last, api.nt); s_noteAt = GetTickCount64(); }
    if (api.nt[0] && GetTickCount64() - s_noteAt > 4000) { api.nt[0] = 0; s_last[0] = 0; }   // footer note fades after 4 s
    ::vrpanel::dbg_hot()[0] = 0;
    kp::draw(api, step, -1);
    {   // PANELLOG: cursor row, presses, and what ImGui thinks is focused / active
        static char s_row[96] = "";
        const char* row = ::vrpanel::dbg_hot();
        if (strcmp(row, s_row)) { strcpy_s(s_row, row); kp_log("cursor on: %s", row[0] ? row : "(nothing)"); }
        ImGuiContext& g = *ImGui::GetCurrentContext();
        struct { ImGuiKey k; const char* n; } keys[] = { { ImGuiKey_GamepadFaceDown, "A" }, { ImGuiKey_GamepadDpadLeft, "left" },
            { ImGuiKey_GamepadDpadRight, "right" }, { ImGuiKey_GamepadDpadUp, "up" }, { ImGuiKey_GamepadDpadDown, "down" },
            { ImGuiKey_GamepadL1, "LB" }, { ImGuiKey_GamepadR1, "RB" } };
        for (auto& e : keys)
            if (ImGui::IsKeyPressed(e.k, false))
                kp_log("press %s on: %s  (nav %08x active %08x, 3D method now %d)", e.n, row[0] ? row : "(nothing)", g.NavId, g.ActiveId, api.i(kp::I_Stereo));
        if (ImGui::IsMouseClicked(ImGuiMouseButton_Left))
            kp_log("mouse click at %.0f, %.0f  (hovered %08x)", ImGui::GetIO().MousePos.x, ImGui::GetIO().MousePos.y, g.HoveredId);
    }
    if (g_sliderDirty && !ImGui::IsAnyItemActive())
    {
        g_sliderDirty = false;
        if (akvr_xr_native()) akvr_geo11conv_commit();
        settings_save();
    }
}
