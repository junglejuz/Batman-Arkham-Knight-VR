// Arkham Knight VR panel layout (KNIGHTPANEL 2026-12-09, "Knight"). Sections a player uses, the fork's motion controls in their own
// section (only when the version has them), and a quiet TESTS item at the foot of the list. Every setting of the old drawer panels is
// here or, for test switches and numbers, in TESTS (the old full list, unchanged). Labels say what the player SEES (memory
// panel-labels-plain-no-bad-switches). Layout and navigation follow the Assassin's Creed panels (acodysseyvr/src/panel_ui.cpp).
#include "knight_panel_ui.hpp"
#include "knight_panel_look.hpp"
#include <algorithm>
#include <cmath>
#include <cstdio>

namespace ak::panel {
namespace th = ::ak::panel_look;
namespace {
enum Sec { S_View, S_Camera, S_Fp, S_Picture, S_Hud, S_Menus, S_Motion, S_Help, S_Tests };
const char* kSecName[] = {"VIEW", "CAMERA", "FIRST PERSON", "PICTURE & SPEED", "HUD", "MENUS & SCREENS", "MOTION CONTROLS", "HELP", "TESTS"};
int g_sec = S_View; bool g_focus = true;
void focus_next() { if (g_focus) { th::request_focus(); g_focus = false; } }   // FOCUSFIX: the next control claims the cursor
char g_cap[24];
const char* caption(int n) { std::snprintf(g_cap, sizeof g_cap, "SECTION %02d", n); return g_cap; }

bool hasB(PanelApi& a, B id) { return a.has(K_B, id); }
bool tog(PanelApi& a, B id, const char* label, const char* desc) {
    if (!a.has(K_B, id)) return false;
    char wid[16]; std::snprintf(wid, sizeof wid, "##b%d", int(id)); bool v = a.b(id);
    if (th::toggle_row(wid, label, desc, &v)) { a.set_b(id, v); return true; }
    return false;
}
bool sld(PanelApi& a, F id, const char* label, const char* desc, float lo, float hi, const char* fmt) {
    if (!a.has(K_F, id)) return false;
    char wid[16]; std::snprintf(wid, sizeof wid, "##f%d", int(id)); float v = a.f(id);
    if (th::slider_row(wid, label, desc, &v, lo, hi, fmt)) { a.set_f(id, v); return true; }
    return false;
}
bool btn(PanelApi& a, A id, const char* label, const char* desc, const char* action, const char* done = nullptr) {
    if (!a.has(K_A, id)) return false;
    char wid[16]; std::snprintf(wid, sizeof wid, "##a%d", int(id));
    if (th::button_row(wid, label, desc, action)) { a.act(id); if (done) std::snprintf(a.note(), 160, "%s", done); return true; }
    return false;
}
// A choice whose stored values are not 0..n-1. cur = -1 when the value is none of them (no tile lit).
bool pick(PanelApi& a, I id, const char* label, const char* desc, const char* const* names, const char* const* subs, const int* values, int n) {
    if (!a.has(K_I, id)) return false;
    int cur = -1; const int v = a.i(id); for (int k = 0; k < n; ++k) if (values[k] == v) cur = k;
    char wid[16]; std::snprintf(wid, sizeof wid, "##i%d", int(id));
    if (th::choice_row(wid, label, desc, names, subs, n, &cur) && cur >= 0) { a.set_i(id, values[cur]); return true; }
    return false;
}
void raw(PanelApi& a, R id) {
    if (!a.has(K_R, id)) return;
    ImGui::Dummy(ImVec2(0, 4));
    ImGui::PushFont(th::F(), th::kDesc);
    ImGui::PushItemWidth(th::row_w() * 0.45f);
    ImGui::PushTextWrapPos(ImGui::GetCursorPosX() + th::row_w());
    ImGui::Indent(18);
    a.draw_raw(id);
    ImGui::Unindent(18);
    ImGui::PopTextWrapPos(); ImGui::PopItemWidth(); ImGui::PopFont();
    ImGui::Dummy(ImVec2(0, 8));
}

void section_view(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "View", "Where straight ahead is, how the 3D is made, and your size in the world.");
    focus_next();
    btn(a, A_Recentre, "Re-centre", "Look straight ahead, then press.  Key: F12", "Re-centre", "VIEW RE-CENTRED");
    tog(a, B_HeadTracking, "Head tracking", "Off: the game camera ignores the headset.  Key: F11");
    if (a.b(B_EngineStereo) && a.has(K_I, I_Stereo)) {
        const bool mono = a.has(K_I, I_Stereo) && hasB(a, B_MotionPad);   // the fork offers a flat (one picture) mode as well
        static const char* sn[]{"Both drawn", "Warped", "Rebuilt", "Flat"};
        static const char* ss[]{"best picture", "one drawn, one warped", "one drawn, one rebuilt", "no 3D"};
        static const int sv[]{0, 1, 2, 3};
        const int st = a.i(I_Stereo);
        const char* d = st == 1 ? "The game draws one eye per frame and warps it into the other. Smooth only when the game keeps up with the headset." :
                        st == 2 ? "The game draws one eye per frame and the other is rebuilt from it. The map, menus and detective mode switch to both eyes by themselves." :
                        st == 3 ? "Both eyes see the same picture: no 3D, fastest." : "The game draws both eyes for every frame. Changes at once.";
        pick(a, I_Stereo, "3D method", d, sn, ss, sv, mono ? 4 : 3);
        if (st != 0 && st != 3 && !a.b(B_DlssOn)) th::note("Needs DLSS on (any mode, DLAA too). Without it both eyes are drawn as above.");
        if (st == 1) {
            static const char* wn[]{"This frame", "Previous frame", "Both"}; static const char* ws[]{"", "", "best"}; static const int wv[]{1, 2, 3};
            pick(a, I_AfwMode, "Warp from", nullptr, wn, ws, wv, 3);
        }
        if (st == 2) {
            th::group("ONE DRAWN, ONE REBUILT");
            static const char* pn[]{"Custom", "Best picture", "Balanced", "Fastest"}; static const char* ps[]{"your own settings", "both eyes upscaled", "", "softest"}; static const int pv[]{0, 1, 2, 3};
            pick(a, I_ReconPreset, "Rebuilt eye speed", "Best picture: DLSS on both eyes. Balanced: DLSS on the drawn eye only, the other rebuilt from it, edge drawn 0.75. Fastest: also skips the extra sharpening and brightness match, edge drawn 0.50. Edge changes take full effect after a restart.", pn, ps, pv, 4);
            tog(a, B_ReconHistory, "Fill gaps from the eye's last picture", "Behind near objects: real pixels from that eye's previous frame instead of stretched background.");
            tog(a, B_ReconLf, "Match each eye's brightness", "Keeps slow brightness differences between the eyes from flickering.");
            tog(a, B_ReconClean, "Clean edges round close objects", "Batman's arms and anything near you: no ghost copies beside them.");
            sld(a, F_OtherEdge, "Other eye's edge drawn", "1.00 = the drawn eye covers both eyes (sharpest edges). Lower = fewer pixels, faster; the other eye's outer edge then comes from its last picture. 0 = one eye's width. Full effect after a restart.", 0.f, 1.f, "%.2f");
            static const char* dn[]{"Off", "Gaps", "Grey eye"}; static const char* ds[]{"normal picture", "blue / orange tint", "rebuilt eye in grey"}; static const int dv[]{0, 1, 2};
            pick(a, I_ReconDebug, "Show rebuilt areas (test)", "For checking only. Gaps: blue = from the last picture, orange = stretched. Not saved.", dn, ds, dv, 3);
        }
        if (*a.text(T_StereoNote)) th::note("%s", a.text(T_StereoNote));
    }
    th::group("YOUR SIZE IN THE WORLD");
    sld(a, F_WorldScale, "World scale", "1.00 = life size. Higher: the world looks smaller.", 0.5f, 2.0f, "%.2f");
    btn(a, A_WorldScale1, "Life size", nullptr, "1.00", "WORLD SCALE 1.00");
}

void section_camera(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "Camera", "The camera behind Batman, on foot and in the Batmobile.");
    focus_next();
    if (a.b(B_FirstPerson)) th::note("First person is on: these apply when it is off.");
    tog(a, B_KeepLevel, "Keep the view level", "The stick still turns the camera up and down; only your head tilts the view.");
    if (a.b(B_KeepLevel)) sld(a, F_StickHeight, "Rise when the camera looks down", "0 = none.", 0.f, 1.5f, "%.1f m");
    sld(a, F_PitchMax, "Lowest the camera looks down at Batman", "60 = no limit.", 10.f, 60.f, "%.0f\xC2\xB0");
    tog(a, B_CamSwing, "Ease the game's fast camera swings", "Softens sudden camera turns the game makes by itself.");
    th::group("CAMERA POSITION");
    sld(a, F_CamRight, "Left / right", nullptr, -300.f, 300.f, "%.0f cm");
    sld(a, F_CamUp, "Down / up", nullptr, -300.f, 300.f, "%.0f cm");
    sld(a, F_CamFwd, "Back / forward", nullptr, -300.f, 300.f, "%.0f cm");
    btn(a, A_ResetCam, "Camera back to normal", nullptr, "Reset", "CAMERA RESET");
    th::group("ON FOOT");
    tog(a, B_HeadSteer, "Grapple points follow your head", "Test: the pick may jump when you get in or out of the Batmobile.");
    th::group("BATMOBILE");
    tog(a, B_AimHead, "Aim with your head", "While you hold the left trigger.");
    tog(a, B_CockpitRecenter, "Cockpit: re-centre when far from the seat", "First-person cockpit.");
    tog(a, B_CockpitHideHead, "Cockpit: hide the driver's head", nullptr);
    sld(a, F_CockpitFwd, "Cockpit camera back / forward", nullptr, -45.f, 45.f, "%.0f cm");
    sld(a, F_CockpitSide, "Cockpit camera left / right", nullptr, -45.f, 45.f, "%.0f cm");
    sld(a, F_CockpitUp, "Cockpit camera down / up", nullptr, -45.f, 45.f, "%.0f cm");
    btn(a, A_ResetCockpit, "Cockpit camera back to normal", nullptr, "Reset", "COCKPIT CAMERA RESET");
    if (a.has(K_R, R_CockpitIndicators)) { th::group("COCKPIT SWITCHES"); raw(a, R_CockpitIndicators); }
}

void section_fp(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "First person", "See through Batman's eyes. Quick shortcut: click both sticks twice.");
    focus_next();
    tog(a, B_FirstPerson, "First person", "Off: the usual camera behind Batman.");
    if (!a.b(B_FirstPerson)) { th::note("Turn first person on for its settings."); return; }
    th::group("CAMERA IN FIRST PERSON");
    sld(a, F_FpFwd, "In front of his face", nullptr, a.has(K_B, B_FpNoBob) ? -40.f : -20.f, 80.f, "%.0f cm");
    sld(a, F_FpUp, "Up / down", nullptr, a.has(K_B, B_FpNoBob) ? -60.f : -40.f, 40.f, "%.0f cm");
    sld(a, F_FpLeanMin, "Closest when you lean back", "Stops the view going inside his head.", 0.f, 40.f, "%.0f cm");
    btn(a, A_ChestPreset, "Chest framing", "Camera a little forward and lower, to see more of the body.", "Use", "CHEST FRAMING");
    sld(a, F_FpTorsoRaise, "Crouch and perch: raise the body", nullptr, 0.f, 100.f, "%.0f %%");
    sld(a, F_FpTorsoLift, "Crouch and perch: lift the body", nullptr, -10.f, 20.f, "%.0f cm");
    tog(a, B_FpHead, "Camera follows his head", "During gliding and animations.");
    if (a.b(B_FpHead)) sld(a, F_FpSmooth, "Head smoothing", "Higher: steadier, but lags more.", 0.f, .5f, "%.2f s");
    tog(a, B_FpNoBob, "No head bob when walking", nullptr);
    tog(a, B_FpHideHead, "Hide his head (test)", "Gold-symbol suit only.");
    if (*a.text(T_FpStatus)) th::info_row("Now", a.text(T_FpStatus));
    if (a.has(K_R, R_GazeTest)) { th::group("HEADSET GAZE (TEST)"); raw(a, R_GazeTest); }
}

void section_picture(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "Picture & speed", "Sharpness, smoothness, and how hard your PC works.");
    focus_next();
    if (a.b(B_EngineStereo)) {
        static const char* dn[]{"Off", "DLAA", "Ultra Q.", "Quality", "Balanced", "Perf."};
        static const char* ds[]{"game's own AA", "full size", "", "", "", "fastest"}; static const int dv[]{0, 1, 2, 3, 4, 5};
        if (pick(a, I_DlssMode, "NVIDIA DLSS", "Left: sharpest. Right: most pictures per second. Changes at the next start.", dn, ds, dv, 6))
            std::snprintf(a.note(), 160, "DLSS CHANGES AT THE NEXT START");
        if (*a.text(T_DlssSize)) th::note("%s", a.text(T_DlssSize));
        if (a.i(I_DlssMode) > 0) {
            static const char* mn[]{"Default", "K", "J", "M", "L"}; static const char* ms[]{"model K", "", "", "", ""}; static const int mv[]{0, 11, 10, 13, 12};
            pick(a, I_DlssModel, "DLSS model", "Changes at once.", mn, ms, mv, 5);
            static const char* tn[]{"Full", "Mild", "Off"}; static const char* ts[]{"recommended", "", ""}; static const int tv[]{1, 2, 0};
            pick(a, I_MipBias, "Sharper textures", "Changes at once.", tn, ts, tv, 3);
        }
    }
    th::group("PICTURE SIZE PER EYE");
    static const char* rn[]{"Low", "Medium", "High", "Very high", "Ultra", "Max"}; static const char* rs[]{"2016", "2432", "2860", "3600", "4320", "5760"};
    static const int rv[]{2016, 2432, 2860, 3600, 4320, 5760};
    if (pick(a, I_ResPreset, "Picture size", "Higher is sharper and slower. From the next start.", rn, rs, rv, 6)) std::snprintf(a.note(), 160, "PICTURE SIZE: NEXT START");
    if (sld(a, F_ResScale, "Fine adjust", "x High.", 0.5f, std::max(0.6f, a.max_res_scale()), "%.2f")) std::snprintf(a.note(), 160, "PICTURE SIZE: NEXT START");
    th::info_row("Now", a.text(T_ResNow));
    th::info_row("Next start", a.text(T_ResNext));
    if (*a.text(T_ResWarn)) th::note("%s", a.text(T_ResWarn));
    if (a.has(K_F, F_FovScale)) {
        th::group("FIELD OF VIEW");
        sld(a, F_FovScale, "Field of view", "Lower: a narrower view, but sharper (more pixels per degree). Changes at once.", .65f, 1.f, "%.2f");
        if (*a.text(T_FovInfo)) th::info_row("Now", a.text(T_FovInfo));
    }
    if (a.has(K_R, R_FrameRate)) { th::group("FRAME RATE"); raw(a, R_FrameRate); }
    if (hasB(a, B_Mirror)) {
        th::group("DESKTOP WINDOW");
        tog(a, B_Mirror, "Extra 16:9 desktop window", "A copy of the game for streaming. Switches at once; the headset picture is the same either way.");
        if (a.b(B_Mirror)) { static const char* mn[]{"30", "60", "Every frame"}; static const char* ms[]{"per second", "per second", ""}; static const int mv[]{30, 60, 0};
            pick(a, I_MirrorRate, "Copy rate", nullptr, mn, ms, mv, 3); }
    }
    if (hasB(a, B_PhysxCpu)) {
        th::group("STABILITY");
        tog(a, B_PhysxCpu, "PhysX on the processor", "Prevents graphics-card PhysX freezes and crashes. From the next start.");
    }
    th::group("NOW");
    th::info_row("Pictures per second", a.text(T_Rate));
}

void section_hud(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "HUD", "Where health, the gadget read-outs and prompts float, and the zoom edges.");
    focus_next();
    if (*a.text(T_HudSizeMissing)) th::note("%s", a.text(T_HudSizeMissing));
    sld(a, F_HudScale, "HUD size", nullptr, .25f, 2.f, "%.2f");
    sld(a, F_HudRaise, "HUD up / down", "Share of your view's height.", -30.f, 30.f, "%.0f %%");
    sld(a, F_HudDist, "HUD distance", "0 = far away.", 0.f, 20.f, "%.1f m");
    btn(a, A_HudFar, "HUD far away", nullptr, "Far", "HUD FAR AWAY");
    if (a.b(B_HudLayer)) tog(a, B_HudOnHead, "HUD moves with your head", "Off: it hangs in the room; F12 hangs it in front of you again.");
    sld(a, F_MarkerSize, "Distance marker and reticle size", nullptr, .5f, 3.f, "%.2f");
    th::group("ZOOM EDGES");
    sld(a, F_VigStrength, "Dark edges while zoomed", "0 = off.", 0.f, 1.f, "%.1f");
    sld(a, F_VigClear, "Clear centre", nullptr, 5.f, 60.f, "%.0f\xC2\xB0");
    tog(a, B_VigPreview, "Show the edges now", "To judge them here. Not saved.");
    if (a.has(K_R, R_HudParts)) { th::group("SINGLE HUD PARTS"); raw(a, R_HudParts); }
}

void section_menus(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "Menus & screens", "The title screen, pause menu, map, loading screens and the big screen.");
    focus_next();
    tog(a, B_FloatScreen, "Play on a big screen now", "The game on a screen in the room.  Key: Pause");
    sld(a, F_FloatSize, "Big screen size", nullptr, 10.f, 100.f, "%.0f %%");
    tog(a, B_Screen3D, "3D picture on the big screen", "Each eye sees its own picture: the screen has depth.");
    tog(a, B_ScreenLean, "Lean to look around", "Move your head to look around the screen; turning your head never moves the camera.");
    tog(a, B_MenuFit, "Pop-up menus keep their shape", "Gadget wheel, challenges.");
    th::group("MAIN MENU");
    sld(a, F_MenuSize, "Main menu size", nullptr, 10.f, 100.f, "%.0f %%");
    sld(a, F_MenuSide, "Camera left / right", "Minus: Batman further right. 0 = the game's own.", -400.f, 400.f, "%.0f");
    sld(a, F_MenuBack, "Dark background behind the items", "100 = the game's own.", 0.f, 100.f, "%.0f %%");
    sld(a, F_MenuFeather, "Soften the background's edges", nullptr, 0.f, 100.f, "%.0f %%");
    tog(a, B_AudioSync, "Hold the sound while the menu loads", "At start-up.");
    th::group("PAUSE AND MAP");
    sld(a, F_MapSize, "Map size", nullptr, 10.f, 100.f, "%.0f %%");
    sld(a, F_PauseSize, "Pause menu size", nullptr, 20.f, 100.f, "%.0f %%");
    sld(a, F_PauseDim, "Darken the world when paused", nullptr, 0.f, 90.f, "%.0f %%");
    th::group("START-UP AND LOADING SCREENS");
    sld(a, F_SplashSize, "Start-up screens size", nullptr, 10.f, 100.f, "%.0f %%");
    sld(a, F_LoadSize, "Loading screens size", nullptr, 10.f, 100.f, "%.0f %%");
    sld(a, F_LoadUp, "Loading screens up / down", nullptr, -30.f, 30.f, "%.0f\xC2\xB0");
    sld(a, F_ScreenDist, "Distance", "0 = far away.", 0.f, 20.f, "%.1f m");
}

void section_motion(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "Motion controls", "Quest controllers: play with your hands, arms and body.");
    focus_next();
    tog(a, B_MotionPad, "Controllers work as a gamepad", "Xbox layout on the Quest controllers.");
    tog(a, B_PadMerge, "A gamepad works too", "Your Xbox pad as well as the controllers.");
    if (hasB(a, B_PadMerge) && a.b(B_PadMerge)) th::info_row("Gamepad", a.b(B_PadInUse) ? "in use" : "idle");
    static const char* dn[]{"The game's own", "Where you look"}; static const char* ds[]{"stick moves as usual", "first person, on foot"}; static const int dv[]{0, 1};
    pick(a, I_MoveDir, "Walking direction", nullptr, dn, ds, dv, 2);
    if (a.i(I_MoveDir) == 1) tog(a, B_HeadMoveSmall, "Follow small head turns", "Responds to small turns of your head as well.");
    th::group("ARMS AND HANDS");
    tog(a, B_ArmTrack, "Track both arms", "Batman's arms follow the controllers.");
    tog(a, B_HandGestures, "Hand gestures", "Fingers follow your grip. Needs arm tracking.");
    if (a.b(B_Calibrating)) btn(a, A_CancelCalib, "Calibrating arms", "Follow the steps in the headset.", "Cancel");
    else btn(a, A_CalibrateArms, "Calibrate arms", "Stand straight, arms down; follow the steps.", "Start", "ARM CALIBRATION");
    sld(a, F_WristL, "Left wrist offset", nullptr, 0.f, 12.f, "%.1f cm");
    sld(a, F_WristR, "Right wrist offset", nullptr, 0.f, 12.f, "%.1f cm");
    btn(a, A_ResetArmCalib, "Arm calibration back to normal", nullptr, "Reset", "ARM CALIBRATION RESET");
    if (*a.text(T_ArmStatus)) th::info_row("Now", a.text(T_ArmStatus));
    th::group("ROOM-SCALE");
    tog(a, B_BodyFollow, "Body faces where you face", "Test: the body turns with the headset and stick.");
    tog(a, B_Roomscale, "Body follows your steps", "Test: walking in the room moves Batman.");
    sld(a, F_RoomLean, "Lean zone", "How far you can lean before the body steps.", 0.f, 50.f, "%.0f cm");
    th::group("GADGETS AND FOREARM");
    tog(a, B_GadgetBody, "Normal body while a gadget is out", "No gadget stance; the gadget sits in your hand.");
    tog(a, B_Holsters, "Hip holsters", "Take gadgets from your hips.");
    tog(a, B_ForearmBeam, "Forearm projector rays", nullptr);
    tog(a, B_WristWheel, "Gadget wheel on the forearm (preview)", "Close this panel and raise the right wrist, on foot.");
    th::group("BATMOBILE ROOF");
    tog(a, B_RoofAutoHide, "Hide the roof in Battle Mode", nullptr);
    tog(a, B_RoofAnimate, "Animate the roof hiding", nullptr);
    tog(a, B_RoofHide, "Hide the roof always", nullptr);
    th::group("BATMOBILE CALIBRATION");
    if (!a.b(B_InCockpit)) th::note("Sit in the first-person cockpit with arm tracking on.");
    btn(a, A_CalHandles, "Handles", "Closes this panel.", "Calibrate");
    btn(a, A_CalWheel, "Steering wheel", "Closes this panel.", "Calibrate");
    btn(a, A_CalBattle, "Battle Mode switch", "Closes this panel.", "Calibrate");
    btn(a, A_CalRoof, "Roof switch", "Closes this panel.", "Calibrate");
    th::group("FINE TUNING");
    raw(a, R_Gadgets); raw(a, R_Holsters); raw(a, R_ForearmPlace); raw(a, R_ArmTuning); raw(a, R_HandTuner);
    if (a.has(K_R, R_MotionDiag)) { th::group("CONTROLLER READINGS (TEST)"); raw(a, R_MotionDiag); }
}

void section_help(PanelApi& a, int n) {
    th::begin_card(th::card_w(), th::card_h(), caption(n), "Help", "Pictures for Claude when something looks wrong.");
    focus_next();
    btn(a, A_Capture, "Save a capture now", "Both eyes, the HUD and the settings, into the captures folder.  Key: F2", "Save", "CAPTURE SAVED");
    btn(a, A_CaptureLater, "Save a capture in 3 seconds", "Close the panel and look at the problem.", "In 3 s", "CAPTURE IN 3 S");
    btn(a, A_RecordSeg, "Record 3 seconds of a flicker", "Starts in 3 s: close the panel and look at it. A capture at the start and at the end.", "Record", "RECORDING IN 3 S");
    if (*a.text(T_CaptureLast)) th::info_row("Last capture", a.text(T_CaptureLast));
    th::group("CONTROLS");
    th::info_row("Open or close this panel", "Hold both sticks  /  F8");
    th::info_row("First person on or off", "Click both sticks twice");
    th::info_row("Next or previous section", "LB  RB");
    th::info_row("Move  /  choose  /  back", "D-pad  /  A  /  B");
    th::info_row("Change a slider", "D-pad left or right");
    th::info_row("Re-centre  /  head tracking  /  capture", "F12  /  F11  /  F2");
    th::info_row("Big screen on or off", "Pause");
    th::info_row("Let go of the pad (if stuck)  /  keep focus", "F4  /  F3");
    th::group("VERSION");
    th::info_row("Build", a.text(T_Version));
    th::info_row("VR", a.text(T_Status));
}

void section_tests(PanelApi& a) {
    th::begin_card(th::card_w(), th::card_h(), "TESTS", "Tests", "Only when Claude asks. Below: the full classic list of every switch.");
    focus_next();
    tog(a, B_ShowTests, "Show test options", "Adds the test switches and numbers to the list below.");
    {   // GRAPPLEAIM 2026-12-13 (JJ: swap between the fork's and JJ's grapple aim here)
        static const char* gn[]{"Fork's way", "JJ's", "Neither"};
        static const char* gs[]{"best", "older", "stick only"};
        static const int gv[]{0, 1, 2};
        pick(a, I_GrappleAim, "Grapple points found by head",
             "Finds grapple points where you look. Fork's way: steadier, markers read correctly. Kept for the next start.", gn, gs, gv, 3);
    }
    ImGui::Dummy(ImVec2(0, 8));
    ImGui::PushFont(th::F(), th::kDesc);
    ImGui::PushItemWidth(ImGui::GetContentRegionAvail().x * 0.42f);
    ImGui::PushTextWrapPos(ImGui::GetCursorPosX() + th::row_w());
    a.draw_classic();
    ImGui::PopTextWrapPos(); ImGui::PopItemWidth();
    ImGui::PopFont();
}
} // namespace

int section_count() { return 9; }

void draw(PanelApi& a, int tabStep, int tabRequest) {
    int secs[9], n = 0;
    for (int s = S_View; s <= S_Tests; ++s) if (s != S_Motion || a.has(K_B, B_MotionPad)) secs[n++] = s;
    const char* tabs[9]; for (int k = 0; k < n; ++k) tabs[k] = kSecName[secs[k]];
    int tab = 0; for (int k = 0; k < n; ++k) if (secs[k] == g_sec) tab = k;
    if (tabStep) { tab = (tab + tabStep + n) % n; g_focus = true; }
    if (tabRequest >= 0) { tab = tabRequest % n; g_focus = true; }
    static const char* kDl[]{"NO DLSS", "DLAA", "DLSS ULTRA QUALITY", "DLSS QUALITY", "DLSS BALANCED", "DLSS PERFORMANCE"};
    const int dl = std::clamp(a.i(I_DlssMode), 0, 5);
    static const char* kSt[]{"3D: BOTH EYES", "3D: WARPED", "3D: REBUILT", "FLAT"};
    const int st = std::clamp(a.i(I_Stereo), 0, 3);
    th::Chip chips[3] = {{a.b(B_VrLive) ? "VR ON" : "VR OFF", a.b(B_VrLive)}, {kSt[st], st != 3}, {kDl[dl], dl > 0}};
    bool changed = false;
    th::begin("BATMAN: ARKHAM KNIGHT  \xC2\xB7  VR SETTINGS", "ARKHAM KNIGHT VR", chips, a.b(B_EngineStereo) ? 3 : 1, tabs, n, n - 1, tab, changed, a.time());
    if (changed) g_focus = true;
    g_sec = secs[tab];
    switch (g_sec) {
    case S_View: section_view(a, tab + 1); break;
    case S_Camera: section_camera(a, tab + 1); break;
    case S_Fp: section_fp(a, tab + 1); break;
    case S_Picture: section_picture(a, tab + 1); break;
    case S_Hud: section_hud(a, tab + 1); break;
    case S_Menus: section_menus(a, tab + 1); break;
    case S_Motion: section_motion(a, tab + 1); break;
    case S_Help: section_help(a, tab + 1); break;
    default: section_tests(a); break;
    }
    th::end(a.note());
}

} // namespace ak::panel
