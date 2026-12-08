#pragma once
#include <string>
#include <utility>
#include <vector>

// GADGETAIM: where each gadget's aim comes from while LT is held on foot.
// 0 = headset (the game's aim camera keeps the head), 1 = right hand. In hand mode the runtime turns the
// right controller's OpenXR aim pose into a world ray (akvr_gadget_hand_ray), the GadgetPoseOverride
// script traces it and publishes the hit point (akvr_gadget_aim_target), the camera read-back points the
// game's aim camera at that point, and xr.cpp hangs the gadget reticle on it.
// The script also reports the gadget in use, so the panel can offer every gadget it has seen.

// xr.cpp, each frame: the headset and right-hand aim poses in tracking space (OpenXR), with the same
// reference yaw, base yaw (radians) and units per metre the arm IK uses.
struct CockpitSwitchCue {
    float corners[4][3], rear[3], glow;
};
enum { CockpitSwitchCount = 2, CockpitSwitchOffsetCount = 6 };
void akvr_cockpit_switch_offset(unsigned kind, float out[CockpitSwitchOffsetCount]);
void akvr_cockpit_switch_offset_set(unsigned kind, const float offset[CockpitSwitchOffsetCount]);
void akvr_cockpit_switch_preview(unsigned kind);
bool akvr_cockpit_switch_quad(unsigned kind, CockpitSwitchCue& cue, bool menuOpen);
void akvr_cockpit_switch_tracking(const float head[3], bool valid,
    float referenceYaw, float baseYaw, float units);
void akvr_gadget_publish_xr(const float head[3], const float aimPosition[3], const float aimRotation[4], bool valid,
    float referenceYaw, float baseYaw, float unitsPerMeter);
// Fresh hand target (world point) for the current gadget, if it aims with the hand.
bool akvr_gadget_hand_target(float point[3], float& meters);
// xr.cpp reticle: the aim ray's hit point in tracking space while a gadget is in use on foot - along the right
// controller's aim ray in hand mode, along the head's forward in headset mode (headPos / headForward, tracking space).
bool akvr_gadget_reticle_point(const float headPos[3], const float headForward[3], float point[3]);
bool akvr_batarang_focus_point(const float head[3], const float forward[3], float point[3], bool& locked);
bool akvr_batarang_focus_active();

std::string akvr_gadget_current_name();
int akvr_gadget_mode(const std::string& gadget);
void akvr_gadget_mode_set(const std::string& gadget, int mode);
std::vector<std::pair<std::string, int>> akvr_gadget_modes();   // every gadget seen or saved, with its mode

std::string akvr_gadget_aim_serialize();          // "Class:1,Class:0" for akvr_settings.ini (gadget_aim=)
void akvr_clear_character_gadget_modes();
void akvr_gadget_aim_parse(const char* value);

// GADGETKEEPIK: per-gadget trigger behavior: 0 = native animation, 1 = keep tracked IK arms & first-person body.
int akvr_gadget_use_ik(const std::string& gadget);
void akvr_gadget_use_ik_set(const std::string& gadget, int on);
std::string akvr_gadget_use_ik_serialize();       // "Class:1,Class:0" for akvr_settings.ini (gadget_use_ik=)
void akvr_gadget_use_ik_parse(const char* value);
bool akvr_gadget_keep_ik_active();                // fresh heartbeat from GadgetPoseOverride while a keep-IK gadget is active

// GADGETTHROW: per-gadget option to trigger/fire the gadget by swinging and releasing grip (like chest Batarang).
int akvr_gadget_throw(const std::string& gadget);
void akvr_gadget_throw_set(const std::string& gadget, int on);
std::string akvr_gadget_throw_serialize();        // "Class:1,Class:0" for akvr_settings.ini (gadget_throw_trigger=)
void akvr_gadget_throw_parse(const char* value);

// GADGETPOSE settings, owned here so the panel saves them; the script reads them through
// akvr_gadget_pose_config. on: normal body while a gadget is out. mask: which overrides run.
bool akvr_gadget_pose_on();
void akvr_gadget_pose_on_set(bool on);
int  akvr_gadget_pose_mask();
void akvr_gadget_pose_mask_set(int mask);

// GADGETRETICLE (earlyres.cpp): the on-foot gadget reticle's HUD parts, learned once and saved as gadget_reticle=.
void akvr_gadget_reticle_learn_start();   // then hold LT with a gadget for a second and let go
int  akvr_gadget_reticle_learning();      // 0 idle, 1 waiting for the LT hold, 2 waiting for the release
const char* akvr_gadget_reticle_msg();
const char* akvr_gadget_reticle_keys();    // "key;key"
void akvr_gadget_reticle_keys_set(const char* list);
bool akvr_gadget_reticle_learned_take();
bool akvr_gadget_reticle_known();           // a native gadget reticle part is learned: no stand-in ring   // true once after a learn found parts (hooks.cpp saves the settings)
void akvr_gadget_reticle_learn_tick();      // once per frame (hooks.cpp, Present)

// HOLSTERPROBE (docs/GADGET_HOLSTERS.md step 1): the panel asks the GadgetHolsterProbe script to run its test sequence.
void akvr_holster_probe_start();
int  akvr_holster_probe_state();           // 0 idle, 1 requested, 2 running (set by the script)

// GADGETSTOW: the holster to put the held gadget back into (tracking space), while the hand is over it.
bool akvr_gadget_stow_point(float point[3]);

struct BatarangEmblemTuning {
    float width = .30f, height = .127f, thickness = .022f;
    float pitch = 64.f, yaw = 0.f, roll = 0.f;
    float forward = 0.f, up = 0.f, lateral = 0.f;
};
BatarangEmblemTuning akvr_batarang_emblem_tuning();
void akvr_batarang_emblem_tuning_set(BatarangEmblemTuning tuning);
void akvr_batarang_emblem_geometry(const BatarangEmblemTuning& tuning, float corners[4][3], float rear[3]);
void akvr_batarang_emblem_menu_preview(const BatarangEmblemTuning& tuning);
bool akvr_batarang_chest_quad(float corners[4][3], float rear[3]);
unsigned akvr_combat_cue_quads(float (&corners)[8][4][3], unsigned (&kinds)[8]);
unsigned akvr_forearm_icon_quads(float (&corners)[12][4][3], unsigned (&kinds)[12], bool worldSpace, bool& fromSkin);
void akvr_forearm_icons_skin_upload(uintptr_t mesh, const void* bones, int boneCount, const float* basis);
float akvr_combat_units_per_meter();
bool akvr_batarang_reticle();
bool akvr_gadget_native_reticle_only();
// Measured native Batarang reticle half-width (radians-ish, per metre of distance), kept in akvr_settings.ini so the
// first equip of a session starts at the right size. 0 = never measured.
float akvr_batarang_native_half_width();
void akvr_batarang_native_half_width_set(float halfWidth, bool measured);   // measured: request a settings save
bool akvr_batarang_native_half_width_save_take();

// GADGETAIMING 2026-11-20 ("why hold left trigger when we use the holsters?"): the gadget script reports every tick
// whether a gadget is aimed (the game's own aim flags), however the aim was started - LT, the holster draw or the
// trigger mapping. The camera aim, the reticle placement and the reticle learn accept it alongside the left trigger.
bool akvr_gadget_aiming_now();
// True for the entire time an on-foot gadget is held, aimed, or firing (keeps HAL::Draw reticle isolation and depth
// reticle active continuously without snapping back to the flat HUD plane between trigger presses).
bool akvr_gadget_reticle_active();
// True when the current gadget should show our stand-in circle reticle (chest Batarangs, which do not hold LT for a
// native reticle, or before any native reticle is known). Gadgets with native reticles use only their native reticle.
bool akvr_gadget_wants_circle_reticle();
