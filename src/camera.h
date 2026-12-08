// AKVR — camera capture (Milestone 2)
#pragma once

enum AkvrGazeOption : unsigned {
    AKVR_GAZE_HEAD = 1,
    AKVR_GAZE_GRAPPLE = 2,
    AKVR_GAZE_TRACE = 4,
    AKVR_GAZE_DIRECT_HEAD = 8,
};
unsigned akvr_gaze_options();
void akvr_gaze_set(AkvrGazeOption option, bool enabled);
#include <cstdint>

struct CameraView
{
    bool     valid;                 // true once the hook has fired at least once
    float    x, y, z;               // world position (offsets 0x574/578/57C)
    int32_t  yaw, pitch, roll;      // UE3 rotator units, 65536 = 360deg (0x580/584/588)
    float    fov;                   // degrees (0x58C)
};

// Scan BatmanAK.exe for the camera injection point and install the capture
// hook. Idempotent + thread-safe to call again (e.g. F9 retry). Returns true
// once the hook is in place.
bool         akvr_camera_install();
bool         akvr_camera_installed();
uintptr_t    akvr_camera_target();   // resolved injection address (0 if not found)
uint64_t     akvr_camera_finalize_count(); // # times the camera-finalize fn ran (M4a-0 cadence)
uint64_t     akvr_camera_write_count();    // PAUSESTAMP: finalizes + the pause look's own camera writes
CameraView   akvr_camera_read();     // snapshot of the live camera fields
float        akvr_camera_game_fov(); // ZOOMVIG: the game's own FOV this frame (deg, before the headset lock)
bool         akvr_camera_main_view_live();   // PAUSELOOK: main view still drawn through the player camera
bool         akvr_camera_fp_wheel_held();
bool         akvr_camera_native_pause_open();
const char*  akvr_camera_main_view_diag();   // PAUSEFOV2: what the pause test saw last
bool         akvr_camera_base_axes(float fwd[3], float right[3], float up[3]);   // NEARRAIN: game camera without the head
bool         akvr_camera_live_axes(float fwd[3], float right[3], float up[3]);   // TARGETUP2: the drawn camera now (live fields)
void         akvr_camera_record_rotators();   // NEARRAIN2: once per Present
bool         akvr_camera_pos_delta_ago(int k, float d[3]);   // NEARRAIN3: the head's position offset k Presents ago
bool         akvr_camera_pose_ago(int k, float f[3], float r[3], float u[3], float pos[3]);   // FRAMEPAIR: drawn camera k Presents ago
bool         akvr_arm_camera_center(float position[3]); // fresh, centered first-person camera
bool         akvr_camera_axes_ago(int k, float bf[3], float br[3], float bu[3], float ff[3], float fr[3], float fu[3]);
long         akvr_camera_pause_writes();     // PAUSELOOK: head writes into the paused camera so far
void         akvr_camera_shutdown(); // restore all hand-assembled patches (DLL detach / exit)

// ---- Milestone 3: take control of the camera ----
struct FreecamState
{
    bool  on;
    bool  suppressed;               // are the game's camera writes NOP'd?
    float x, y, z;                  // our commanded position
    float yaw, pitch, roll;         // our commanded rotation (degrees)
    float fov;                      // our commanded FOV
    float speed;                    // units/sec
};
void          akvr_freecam_toggle();   // seed-from-live + apply write-suppression / restore
bool          akvr_freecam_on();
void          akvr_freecam_update();    // call each rendered frame: input -> write fields
FreecamState  akvr_freecam_state();

// ---- Milestone 4a-3: additive head-tracking (VR) ----
// Unlike freecam, this does NOT suppress the game's camera writes. It installs
// a second hook at the camera-finalize EPILOGUE (ModFOV_addr + 6, the
// 'mov rbx,[rsp+0x30]' at VA 0x1401297f7) that ADDS our head-pose delta to the
// rotation fields after the game has written them — so the controller still
// steers and the head only adds a look offset on top (Luke Ross model).
struct HeadTrackState
{
    bool  on;
    bool  installed;                // epilogue additive stub built
    float yaw, pitch, roll;         // current applied rotation delta from recenter (degrees)
    float leanX, leanY, leanZ;      // current head lean from recenter (meters)
    float posScale;                 // world-units-per-meter lean gain (live-tunable)
    float fovDelta;                 // degrees added to the game FOV in VR (live-tunable)
};
bool           akvr_head_install();    // build the epilogue additive stub (lazy, idempotent)
void           akvr_head_toggle();     // on/off; auto-recenters on enable, disables freecam
void           akvr_batmobile_recenter_enabled_set(bool enabled);
bool           akvr_batmobile_recenter_enabled();
unsigned       akvr_batmobile_recenter_remaining();
void           akvr_batmobile_recenter_warning_drawn();
void           akvr_head_recenter();   // set the current head pose as the zero reference
void           akvr_head_update();     // call each Present: pose -> delta -> cave int32 slots
HeadTrackState akvr_head_state();
// HUDSTEADY: the headset orientation (OpenXR quat x,y,z,w) the last finalized camera was built
// from, recovered from the delta the stub applied. False when it cannot be matched.
bool           akvr_head_frame_quat(float q[4], int* age = nullptr);   // age: 0 = newest written
bool           akvr_head_newest_quat(float q[4]);
void           akvr_head_pos_scale_mul(float f);  // multiply the lean gain (live dial)
float          akvr_head_pos_scale();
void           akvr_head_pos_scale_set(float v);  // set lean gain directly (slider)
void           akvr_head_fov_add(float d);        // add to the VR FOV offset (live dial)
float          akvr_head_fov_delta();
void           akvr_head_fov_set(float v);        // set the VR FOV offset directly (slider)
void           akvr_head_set_eye(int e);          // AER: 0=left,1=right (xr sets it each Present)

// ---- Yaw folding (the spin-flicker fix): publish the GAME camera's own heading ----
// The base (controller-driven) camera yaw in degrees, as saved by the epilogue stub
// BEFORE our head rotation is composed in. The display side needs exactly this: the
// runtime already corrects head turns (we hand it each eye's render-time head pose),
// but a STICK turn is invisible to it, so the stale AER eye keeps the old heading.
// Head rotation must NOT be included here or the stale eye would be corrected twice.
// Returns false when there is nothing meaningful to report (stub idle / VR off).
bool           akvr_camera_base_yaw_deg(float& deg);
// Present-thread query: recent positive first-person/on-foot identification,
// with the camera's existing yaw-only OpenXR recenter reference in radians.
bool           akvr_camera_locomotion_reference(float& referenceYaw);
bool           akvr_grapple_rail_exit_heading(float& viewYaw, float& controlYaw, uint64_t& ticket);
bool           akvr_camera_arm_reference(float& referenceYaw);
bool           akvr_camera_cockpit_arm_reference(float& referenceYaw);
bool           akvr_camera_roomscale_allowed();
bool           akvr_cam_aim_head_now(); // existing native head-aim state
bool           akvr_batmobile_battle_active();
bool           akvr_batmobile_exterior_battle_active();
bool           akvr_batmobile_cockpit_controls_active();
bool           akvr_batmobile_battle_reticle_depth(float& meters);
bool           akvr_batmobile_battle_reticle_hit(float hitWorld[3], float eyeWorld[3], float& unitsPerMeter, float& meters);
void           akvr_head_stereo_add(float d);     // dial stereo separation / depth strength
float          akvr_head_stereo();                // current half eye-separation (world units)
void           akvr_head_stereo_set(float v);     // set depth strength directly (slider)

// ---- Shoulder cancel: slide the viewpoint sideways out of AK's over-the-shoulder framing ----
void           akvr_head_shoulder_set(float v);   // world units; + = viewpoint moves RIGHT
float          akvr_head_shoulder();
void           akvr_head_menu_side_set(float v);   // MENUSIDE: main menu only; world units, - = viewpoint moves LEFT
float          akvr_head_menu_side();
void           akvr_head_shoulder_add(float d);
// ---- Decoupled pitch: how much of the game camera's own tilt survives in gameplay ----
void           akvr_head_pitch_keep_set(float v); // 0 = level horizon, 1 = game's full tilt
float          akvr_head_pitch_keep();
void           akvr_head_pitch_unlink_set(int mode); // 0 level, 1 tilt + level horizon, 2 tilt, world tipped
int            akvr_head_pitch_unlink();
void           akvr_head_stick_height_set(float m); // STICKHEIGHT: extra lift, metres at full stick
float          akvr_head_stick_height();
void           akvr_cam_tp_pitch_max_set(float deg);   // TPPITCH: steepest third-person look-down (60 = the game's own)
float          akvr_cam_tp_pitch_max();
long           akvr_cam_tp_pitch_holds();
long           akvr_cam_tp_no_body();
// The other two axes of the same offset. All three ride the FINALIZED camera basis,
// so they stay glued to the camera however it is pitched or rolled.
void           akvr_head_offset_up_set(float v);  // + = viewpoint moves UP
float          akvr_head_offset_up();
void           akvr_head_offset_fwd_set(float v); // + = viewpoint moves FORWARD
float          akvr_head_offset_fwd();
// Master switch for every camera change made on 2026-08-05 (the 3-axis offset here and
// the spin correction in xr.cpp), so ONE tick box reverts the lot for an A/B. OFF = the
// exact pre-2026-08-05 camera arithmetic.
void           akvr_head_camfix_set(bool on);
bool           akvr_head_camfix();
// Camera trace: every finalize is recorded into a ring buffer; this writes the last
// ~48 s to CSV. Returns the number of rows written (0 = nothing recorded yet).
int            akvr_camera_trace_dump(const wchar_t* path);

// ---- RE02: make the game's own viewport SQUARE instead of 16:9 ----
// The game paints a centred 16:9 rect inside its client area (that's the mail-slot;
// see camera.cpp for the located function and the verified arithmetic). This patches
// that computation to emit a centred SQUARE instead, so the game genuinely renders
// square with a square projection. Applied at startup, before the first frame.
// Returns false if the pattern isn't found (then nothing is changed).
bool      akvr_vp_square_install();
bool      akvr_vp_square_on();
uintptr_t akvr_vp_square_addr();

// ---- RE02: wide-render / centre-crop to escape the 16:9 mail-slot ----
bool  akvr_head_wide_render();      // true = render wider than headset HFOV, then crop to it
void  akvr_head_wide_render_set(bool on);
float akvr_head_render_hfov();    // HFOV the game is currently being forced to render at

// ---- RE04 Win 1: projection convergence (NDC X offset per eye) ----
void           akvr_head_convergence_add(float d); // dial convergence
float          akvr_head_convergence();            // current NDC X convergence offset
void           akvr_head_convergence_set(float v); // set convergence directly (slider)

// ---- projVR: rewrite the game projection to the Quest FOV (engine-level square) ----
bool           akvr_projvr_install();   // MinHook BuildProjectionMatrix (call once, at install)
bool           akvr_projvr_ok();        // hook installed?
uint64_t       akvr_projection_observation_count(); // matched builds, even with projVR off
const char*    akvr_projection_seen();              // every distinct projection shape built (diagnostic)
bool           akvr_projvr();           // rewrite currently ON?
void           akvr_projvr_set(bool on);// toggle the projection rewrite (+ present side)
void           akvr_projvr_diag(float& ratio, int& hits, float& farp);  // diagnostics
// Both projection axes before/after the rewrite, plus the ones we rejected.
void           akvr_projvr_diag2(float& origH, float& origV, float& postH, float& postV,
                                 int& skips, float& skipFov, float& skipRatio);

// FIRSTPERSON 2026-10-11 (camera.cpp): the camera at Batman's head, like Batman City
void        akvr_fp_set(bool on);
bool        akvr_fp();
void        akvr_dual_takedown_third_person_set(bool on);
bool        akvr_dual_takedown_third_person();
bool        akvr_fp_active();          // applied at the last camera update (Batman on foot, not a menu)
bool        akvr_fp_level_view();      // fresh, ordinary first-person gameplay
long        akvr_gadget_hand_frames();  // GADGETAIM: read-backs aimed at the hand ray
void        akvr_fp_fwd_set(float cm); // camera in front of his face
inline constexpr float kAkvrFpForwardMinCm = -40.0f, kAkvrFpForwardMaxCm = 80.0f;
inline constexpr float kAkvrFpUpMinCm = -60.0f, kAkvrFpUpMaxCm = 40.0f;
inline constexpr float kAkvrFpCrouchOffsetMinCm = -30.0f, kAkvrFpCrouchOffsetMaxCm = 30.0f;
float       akvr_fp_fwd();
void        akvr_fp_side_set(float cm);
float       akvr_fp_side();
void        akvr_fp_up_set(float cm);
float       akvr_fp_up();
void        akvr_fp_crouch_fwd_set(float cm); // optional camera delta when crouched / perched
float       akvr_fp_crouch_fwd();
void        akvr_fp_crouch_up_set(float cm);
float       akvr_fp_crouch_up();
void        akvr_fp_crouch_torso_upright_set(float fraction); // 0..1 spine straighten toward upright while crouched / perched / on rails
float       akvr_fp_crouch_torso_upright();
void        akvr_fp_crouch_torso_lift_set(float cm);          // -10..20 cm vertical spine lift while crouched / perched / on rails
float       akvr_fp_crouch_torso_lift();
void        akvr_fp_head_set(bool on); // camera follows his head (off = steady point above the body)
bool        akvr_fp_head();
void        akvr_fp_remove_locomotion_bob_set(bool on);
bool        akvr_fp_remove_locomotion_bob();
void        akvr_fp_smooth_set(float s);
float       akvr_fp_smooth();
void        akvr_fp_lean_min_set(float cm); // LEANBACK: closest to his face when you lean back (cm, 0-40)
float       akvr_fp_lean_min();
const char* akvr_fp_status();
