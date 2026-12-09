#pragma once
#include "two_bone.h"
#include "arm_calibration.h"
#include "../input/openxr_input.h"
#include "../input/roomscale_solver.h"
namespace akvr::ik {
struct Target {
    uint64_t sequence=0; int64_t sampleTime=0; uint64_t tick=0;
    Vec3 headRelative{}; Quat orientation{}; uint32_t flags=0;
    float basisYaw=0;
};
inline bool make_target(const XrSpaceLocation& head,const input::Pose& grip,
    float refYaw,float baseYaw,float units,Target& output) {
    constexpr auto bits=XR_SPACE_LOCATION_POSITION_VALID_BIT|XR_SPACE_LOCATION_POSITION_TRACKED_BIT|
        XR_SPACE_LOCATION_ORIENTATION_VALID_BIT|XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    if(!grip.active || (head.locationFlags&bits)!=bits || (grip.flags&bits)!=bits ||
        !std::isfinite(refYaw)||!std::isfinite(baseYaw)||!std::isfinite(units)||units<1) return false;
    const auto b=roomscale::Basis::from(refYaw,baseYaw,units);
    const Vec3 delta{grip.value.position.x-head.pose.position.x,grip.value.position.y-head.pose.position.y,
        grip.value.position.z-head.pose.position.z};
    Quat q{}; if(!finite(delta)||!unit({grip.value.orientation.x,grip.value.orientation.y,grip.value.orientation.z,grip.value.orientation.w},q)) return false;
    Target result=output;
    result.headRelative={(b.a*delta.x+b.b*delta.z)*units,(b.c*delta.x+b.d*delta.z)*units,delta.y*units};
    // OpenXR RH -> UE LH: axial quaternion vector transforms as det(B)*B*v.
    result.orientation={-(b.a*q.x+b.b*q.z),-(b.c*q.x+b.d*q.z),-q.y,q.w};
    if(!finite(result.headRelative)||!finite(result.orientation)) return false;
    result.basisYaw=std::atan2(-b.a,b.c);
    result.flags=1; output=result; return true;
}
struct RigSample { Vec3 shoulder,elbow,hand,head,pole; };
struct Evaluation { Chain chain; Quat orientation; uint32_t clamped=0; };
struct GripPosition { Vec3 position; uint32_t generation; };
struct GripPose { Vec3 position; Quat orientation; uint32_t generation; };
struct AlignedGripPose { GripPose grip; uint32_t cameraAnchored; };
struct CalibratedGripPose { AlignedGripPose aligned; ArmMeasurements measurements; float unitsPerMeter; };
struct CalibratedGripPoseV2 { CalibratedGripPose pose; Quat neutralGrip; uint32_t hasNeutralGrip; };
struct CalibratedGripPoseV3 { CalibratedGripPoseV2 pose; Vec3 forwardGrip, cameraCenter; };
struct ArmView { Vec3 eye, pawnLocation; uintptr_t pawn; float heading; };
struct CockpitArmView {
    Vec3 eye, vehicleLocation;
    Quat viewBasis, vehicleBasis;
    uintptr_t driver, vehicle;
    uint64_t finalize;
};
inline Quat cockpit_rotation(float yaw, float pitch, float roll) {
    const float y=yaw*.5f, p=-pitch*.5f, r=-roll*.5f;
    const float cy=std::cos(y), sy=std::sin(y), cp=std::cos(p), sp=std::sin(p), cr=std::cos(r), sr=std::sin(r);
    return {cy*cp*sr-sy*sp*cr, cy*sp*cr+sy*cp*sr, sy*cp*cr-cy*sp*sr, cy*cp*cr+sy*sp*sr};
}
struct CalibratedGripPoseV4 { CalibratedGripPoseV3 pose; Vec3 pawnLocation; };
static_assert(sizeof(RigSample)==60 && sizeof(Evaluation)==56,"IK helper ABI layout changed");
static_assert(sizeof(GripPosition) == 16);
static_assert(sizeof(GripPose) == 32);
static_assert(sizeof(AlignedGripPose) == 36);
static_assert(sizeof(CalibratedGripPose) == 52);
static_assert(sizeof(CalibratedGripPoseV2) == 72);
static_assert(sizeof(CalibratedGripPoseV3) == 96);
static_assert(sizeof(CalibratedGripPoseV4) == 108);
struct DualHoldTuning {
    float overallPos[3] = { 7.5f, 3.5f, 5.5f };
    float overallRot[3] = { 0.f, 0.f, 0.f };
    float handPos[2][3] = {};
    float handRot[2][3] = {};
    float standoffCm = 74.f;
};
}
akvr::ik::DualHoldTuning akvr_dual_hold_tuning_get();
void akvr_dual_hold_tuning_set(const akvr::ik::DualHoldTuning& value);
bool akvr_arm_ik_enabled();
void akvr_arm_ik_enable(bool value);
bool akvr_arm_ik_drive_enabled();
bool akvr_hand_gestures_enabled();
void akvr_hand_gestures_enable(bool);
void akvr_hand_gestures_invalidate();
inline constexpr float akvr_wrist_side_bend_limit = 25.f;
float akvr_wrist_side_bend(unsigned side);
void akvr_wrist_side_bend_set(unsigned side, float degrees);
inline constexpr float akvr_close_elbow_swivel_limit = 45.f;
float akvr_close_elbow_swivel(unsigned side);
void akvr_close_elbow_swivel_set(unsigned side, float degrees);
float akvr_arm_forearm_twist(unsigned side);
void akvr_arm_forearm_twist_set(unsigned side, float degrees);
float akvr_arm_upper_roll(unsigned side);
void akvr_arm_upper_roll_set(unsigned side, float degrees);
void akvr_arm_ik_drive_enable(bool value);
void akvr_arm_ik_recenter();
void akvr_arm_ik_publish_cockpit(const akvr::ik::CockpitArmView&);
bool akvr_arm_ik_latest_cockpit(akvr::ik::CockpitArmView& out);
bool akvr_arm_ik_cockpit_current(uint64_t finalize);
int akvr_arm_ik_read_cockpit_grip(unsigned side, uintptr_t driver, uintptr_t vehicle, uint64_t finalize,
    akvr::ik::Vec3 vehicleLocation, akvr::ik::Quat vehicleBasis, akvr::ik::CalibratedGripPoseV3*,
    bool useLastCockpit = false);
void akvr_arm_ik_publish_view(const akvr::ik::ArmView&);
bool akvr_arm_ik_latest_view(akvr::ik::ArmView&);   // GADGETAIM
int akvr_arm_ik_read_view_grip(unsigned side, uintptr_t pawn, akvr::ik::CalibratedGripPoseV4*);
void akvr_arm_calibration_start();
void akvr_arm_calibration_cancel();
akvr::ik::ArmCalibrationCapture::Stage akvr_arm_calibration_stage();
bool akvr_arm_calibration_active();
bool akvr_arm_calibration_saved();
bool akvr_arm_calibration_tracking_ready();
bool akvr_arm_calibration_armed();
float akvr_arm_calibration_progress();
bool akvr_arm_calibration_get(akvr::ik::ArmCalibration&);
void akvr_arm_calibration_set(const akvr::ik::ArmCalibration&);
void akvr_arm_calibration_sample(const akvr::input::InputSnapshot&, const XrSpaceLocation&);
void akvr_arm_ik_publish(const akvr::input::InputSnapshot&,const XrSpaceLocation&,bool allowed,float refYaw,float baseYaw,float units,
    const akvr::ik::Vec3* cameraCenter = nullptr, bool allowGestures = true);
const char* akvr_arm_ik_status();
unsigned akvr_arm_ik_solves();
unsigned akvr_arm_ik_clamps();
unsigned akvr_arm_ik_rig_mask();
bool akvr_arm_ik_target(unsigned side,akvr::ik::Target&);
