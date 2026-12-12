#pragma once
// Arkham Knight VR panel layout (KNIGHTPANEL 2026-12-09, "Knight" look: knight_panel_look.hpp). ONE layout for both versions (JJ's own
// and andyalpa's fork): the layout talks to the game only through PanelApi, so the same code draws the in-headset panel (hooks.cpp,
// GamePanel) and the offline preview (tools/panel_preview: one PNG per section, no game). Settings are named by id; each version maps an
// id to its own variable, exactly as the old drawer widgets did. has() hides what a version does not have (the fork's motion controls,
// JJ's lean-back limit, geo-11-only rows). Big editors (HUD parts tree, gadget / holster / hand-pose tuners) are drawn by the host with
// plain widgets inside a section (draw_raw) - unchanged, so nothing is lost.

namespace ak::panel {

enum B : int {   // on / off settings
    B_HeadTracking, B_FirstPerson, B_FpHead, B_KeepLevel, B_CamSwing, B_HeadSteer, B_AimHead,
    B_HudOnHead, B_MenuFit, B_FloatScreen, B_AudioSync, B_VigPreview, B_ShowTests,
    B_ReconHistory, B_ReconLf, B_ReconClean,
    B_Screen3D, B_ScreenLean,   // BIGSCREEN3D 2026-12-10 (both versions)
    // fork
    B_Mirror, B_PhysxCpu, B_FpHideHead, B_FpNoBob, B_CockpitRecenter, B_CockpitHideHead,
    B_MotionPad, B_PadMerge, B_HeadMoveSmall, B_ArmTrack, B_HandGestures, B_BodyFollow, B_Roomscale, B_GadgetBody, B_Holsters,
    B_ForearmBeam, B_WristWheel, B_RoofAutoHide, B_RoofAnimate, B_RoofHide,
    // read-only states
    B_VrLive, B_EngineStereo, B_Geo11, B_HudLayer, B_DlssOn, B_PadInUse, B_Calibrating, B_InCockpit,
    B_COUNT
};
enum F : int {   // numbers
    F_WorldScale, F_ResScale, F_FovScale,
    F_CamRight, F_CamUp, F_CamFwd, F_StickHeight, F_PitchMax,
    F_FpFwd, F_FpUp, F_FpLeanMin, F_FpSmooth, F_FpTorsoRaise, F_FpTorsoLift,
    F_CockpitFwd, F_CockpitSide, F_CockpitUp,
    F_MarkerSize, F_HudScale, F_HudRaise, F_HudDist, F_VigStrength, F_VigClear,
    F_FloatSize, F_MenuSize, F_MenuSide, F_MenuBack, F_MenuFeather, F_MapSize, F_PauseSize, F_PauseDim,
    F_SplashSize, F_LoadSize, F_LoadUp, F_ScreenDist, F_OtherEdge,
    F_RoomLean, F_WristL, F_WristR,
    F_COUNT
};
enum I : int {   // choices
    I_Stereo,      // 0 both eyes drawn, 1 one warped, 2 one rebuilt, 3 mono (fork)
    I_AfwMode,     // 1 this frame, 2 previous, 3 both
    I_DlssMode,    // 0 off, 1 DLAA, 2 ultra quality, 3 quality, 4 balanced, 5 performance (next start)
    I_DlssModel,   // 0 default, 11 K, 10 J, 13 M, 12 L
    I_MipBias,     // 0 off, 1 full, 2 mild
    I_ResPreset,   // picture height: 2016 2432 2860 3600 4320 5760, or 0 = in between
    I_ReconDebug,  // 0 off, 1 gaps, 2 grey eye
    I_ReconPreset, // RECONPOST presets: 0 custom, 1 best picture, 2 balanced, 3 fastest
    I_MirrorRate,  // 30, 60, 0 = every frame (fork)
    I_MoveDir,     // 0 native, 1 head-oriented (fork)
    I_GrappleAim,  // GRAPPLEAIM 2026-12-13 (TESTS): grapple points found by head - 0 the fork's way, 1 JJ's, 2 neither
    I_COUNT
};
enum A : int {
    A_Recentre, A_Capture, A_CaptureLater, A_ResetCam, A_WorldScale1, A_HudFar, A_FloatScreenToggle,
    A_ChestPreset, A_ResetCockpit, A_CalibrateArms, A_CancelCalib, A_ResetArmCalib,
    A_CalHandles, A_CalWheel, A_CalBattle, A_CalRoof,
    A_RecordSeg,   // MKRREC (JJ 2026-12-10)
    A_COUNT
};
enum T : int {   // live lines the game formats
    T_Status, T_Rate, T_Version, T_ResNow, T_ResNext, T_ResWarn, T_DlssSize, T_FovInfo, T_FpStatus, T_ArmStatus, T_CaptureLast,
    T_StereoNote, T_HudSizeMissing,
    T_COUNT
};
enum R : int {   // blocks the host draws with plain widgets
    R_HudParts, R_FrameRate, R_GazeTest, R_Gadgets, R_Holsters, R_ArmTuning, R_HandTuner, R_ForearmPlace, R_CockpitIndicators, R_MotionDiag,
    R_COUNT
};
// kinds for has()
enum K : int { K_B, K_F, K_I, K_A, K_R };

struct PanelApi {
    virtual ~PanelApi() = default;
    virtual bool has(K kind, int id) = 0;   // false: the row is not drawn (this version / this mode has no such setting)
    virtual bool b(B) = 0;  virtual void set_b(B, bool) = 0;
    virtual float f(F) = 0; virtual void set_f(F, float) = 0;
    virtual int i(I) = 0;   virtual void set_i(I, int) = 0;
    virtual void act(A) = 0;
    virtual const char* text(T) = 0;
    virtual void draw_raw(R) = 0;      // an editor in plain widgets, inside the section
    virtual void draw_classic() = 0;   // TESTS: the old full drawer list (test switches and numbers included)
    virtual float max_res_scale() = 0; // picture size slider limit (headset maximum)
    virtual char* note() = 0;          // a short confirmation line in the footer
    virtual double time() = 0;
};

// Draws the whole panel. tabStep: +1 / -1 from the shoulder buttons (0 = none); tabRequest >= 0 jumps to a section.
void draw(PanelApi& api, int tabStep, int tabRequest);
int section_count();

} // namespace ak::panel
