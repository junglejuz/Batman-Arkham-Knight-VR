#include "arm_input.h"
#include "limb_orientation.h"
#include "../core/atomic_snapshot.h"
#include <windows.h>
#include <atomic>
namespace {
struct CameraAnchor { akvr::ik::Vec3 position; uint32_t valid; };
struct Frame { akvr::ik::Target hands[2]; uint32_t generation; CameraAnchor camera; float units; };
akvr::AtomicSnapshot<Frame> frame;
akvr::AtomicSnapshot<akvr::ik::ArmCalibration> calibration;
akvr::ik::ArmCalibrationCapture capture;
uint64_t lastCaptureSequence = 0;
bool calibrationSaved = false;
bool captureTrackingReady = false;
std::atomic<bool> enabled{false};
std::atomic<bool> drive{false};
std::atomic<float> forearmTwist[2]{};
std::atomic<float> upperRoll[2]{};
std::atomic<uint32_t> generation{0};
std::atomic<unsigned> rigMask{0},solves{0},clamps{0};
std::atomic<uint64_t> helperTick{0};
}
bool akvr_arm_ik_enabled() { return enabled.load(); }
void akvr_arm_ik_enable(bool value) {
    if (!value) drive.store(false);
    if (enabled.exchange(value) != value) akvr_arm_ik_recenter();
}
bool akvr_arm_ik_drive_enabled() { return drive.load(); }
float akvr_arm_forearm_twist(unsigned side) { return side < 2 ? forearmTwist[side].load() : 0.f; }
void akvr_arm_forearm_twist_set(unsigned side, float degrees) {
    if (side < 2 && std::isfinite(degrees))
        forearmTwist[side].store(std::clamp(degrees, -akvr::ik::maxArmTrimDeg, akvr::ik::maxArmTrimDeg));
}
extern "C" __declspec(dllexport) float akvr_arm_forearm_twist_deg(unsigned side) {
    return akvr_arm_forearm_twist(side);
}
float akvr_arm_upper_roll(unsigned side) { return side < 2 ? upperRoll[side].load() : 0.f; }
void akvr_arm_upper_roll_set(unsigned side, float degrees) {
    if (side < 2 && std::isfinite(degrees))
        upperRoll[side].store(std::clamp(degrees, -akvr::ik::maxArmTrimDeg, akvr::ik::maxArmTrimDeg));
}
extern "C" __declspec(dllexport) float akvr_arm_upper_roll_deg(unsigned side) {
    return akvr_arm_upper_roll(side);
}
void akvr_arm_ik_drive_enable(bool value) {
    if (value) akvr_arm_ik_enable(true);
    akvr_arm_ik_recenter();
    drive.store(value);
}
void akvr_arm_ik_recenter() { generation.fetch_add(1); }
void akvr_arm_calibration_start() { capture.start(); lastCaptureSequence = 0; captureTrackingReady = false; }
void akvr_arm_calibration_cancel() { capture.cancel(); }
akvr::ik::ArmCalibrationCapture::Stage akvr_arm_calibration_stage() { return capture.stage(); }
bool akvr_arm_calibration_active() { return capture.active(); }
bool akvr_arm_calibration_tracking_ready() { return captureTrackingReady; }
bool akvr_arm_calibration_armed() { return capture.armed(); }
float akvr_arm_calibration_progress() { return capture.progress(); }
bool akvr_arm_calibration_saved() {
    const bool saved = calibrationSaved;
    calibrationSaved = false;
    return saved;
}
bool akvr_arm_calibration_get(akvr::ik::ArmCalibration& result) {
    return calibration.read(result) && akvr::ik::valid_calibration(result);
}
void akvr_arm_calibration_set(const akvr::ik::ArmCalibration& result) {
    calibration.publish(akvr::ik::valid_calibration(result) ? result : akvr::ik::ArmCalibration{});
    akvr_arm_ik_recenter();
}

void akvr_arm_calibration_sample(const akvr::input::InputSnapshot& input, const XrSpaceLocation& head) {
    using namespace akvr::ik;
    if (!capture.active() || input.sequence == lastCaptureSequence) return;
    lastCaptureSequence = input.sequence;
    constexpr auto tracking = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT |
        XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    Quat heading{};
    const auto q = head.pose.orientation;
    bool valid = input.ready && input.focused && (head.locationFlags & tracking) == tracking &&
        unit({q.x,q.y,q.z,q.w}, heading);
    const auto forward = rotate(heading, {0,0,-1});
    Vec3 level{};
    valid = valid && unit({forward.x,0,forward.z}, level);
    const Vec3 right{-level.z,0,level.x};
    const float yaw = std::atan2(-level.x,-level.z);
    bool held = true, released = true;
    Vec3 hands[2]{};
    Quat rotations[2]{};
    for (unsigned i = 0; i < 2; ++i) {
        const auto& hand = input.hands[i];
        valid = valid && hand.grip.active && (hand.grip.flags & tracking) == tracking && hand.trigger.active &&
            std::isfinite(hand.trigger.value);
        held = held && hand.trigger.value >= .8f;
        released = released && hand.trigger.value < .35f;
        const auto p = hand.grip.value.position, h = head.pose.position;
        const Vec3 offset{p.x-h.x,p.y-h.y,p.z-h.z};
        hands[i] = {dot(offset,right),offset.y,dot(offset,level)};
        Target pose{};
        valid = valid && make_target(head, hand.grip, yaw, 0, 1, pose);
        const float half = .5f * pose.basisYaw;
        rotations[i] = multiply(pose.orientation, {0,0,std::sin(half),std::cos(half)});
    }
    captureTrackingReady = valid;
    ArmCalibration result{};
    if (capture.sample(hands, valid && held, valid && released, GetTickCount64(), result, rotations)) {
        akvr_arm_calibration_set(result);
        calibrationSaved = true;
    }
}
void akvr_arm_ik_publish(const akvr::input::InputSnapshot& in,const XrSpaceLocation& head,bool allowed,float ref,float base,float units,
    const akvr::ik::Vec3* cameraCenter) {
    if(!enabled.load()) return;
    Frame f{};
    f.generation = generation.load();
    f.units = units;
    if (cameraCenter && akvr::ik::finite(*cameraCenter)) f.camera = {*cameraCenter, 1};
    if(allowed&&in.ready&&in.focused) for(unsigned side=0;side<2;++side) {
        auto& target=f.hands[side]; target.sequence=in.sequence; target.sampleTime=in.time; target.tick=GetTickCount64();
        akvr::ik::make_target(head,in.hands[side].grip,ref,base,units,target);
    }
    frame.publish(f);
}
static bool read_target(unsigned side, akvr::ik::Target& out, uint32_t& frameGeneration,
    CameraAnchor* camera = nullptr, float* units = nullptr) {
    out={}; Frame f{}; const auto now=GetTickCount64();
    if(!enabled.load()||side>1||!frame.read(f)||f.generation!=generation.load()) return false;
    const auto& t=f.hands[side];
    if(!t.flags||now<t.tick||now-t.tick>100) return false;
    out=t; frameGeneration=f.generation;
    if (camera) *camera = f.camera;
    if (units) *units = f.units;
    return true;
}
bool akvr_arm_ik_target(unsigned side,akvr::ik::Target& out) {
    uint32_t frameGeneration = 0;
    return read_target(side, out, frameGeneration);
}
const char* akvr_arm_ik_status() {
    if(!enabled.load()) return "off";
    const auto h=helperTick.load(),now=GetTickCount64();
    if(!h||now<h||now-h>1000) return "waiting for rig helper";
    return rigMask.load()==3?"both arm chains mapped":"inventory / missing arm chain";
}
unsigned akvr_arm_ik_solves() { return solves.load(); }
unsigned akvr_arm_ik_clamps() { return clamps.load(); }
unsigned akvr_arm_ik_rig_mask() { return rigMask.load(); }
extern "C" __declspec(dllexport) int akvr_arm_ik_api_version() { return 1; }
extern "C" __declspec(dllexport) int akvr_arm_ik_active() { return enabled.load()?1:0; }
extern "C" __declspec(dllexport) int akvr_arm_ik_drive_active() { return akvr_arm_ik_drive_enabled()?1:0; }
extern "C" __declspec(dllexport) int akvr_arm_ik_read_grip(unsigned side, akvr::ik::GripPosition* position) {
    if (!position) return 0;
    *position = {};
    akvr::ik::Target target{};
    if (!akvr_arm_ik_drive_enabled() || !read_target(side, target, position->generation)) return 0;
    position->position = target.headRelative;
    return 1;
}
static int read_pose(unsigned side, akvr::ik::GripPose& pose, CameraAnchor* camera = nullptr, float* units = nullptr) {
    pose = {};
    akvr::ik::Target target{};
    if (!akvr_arm_ik_drive_enabled() || !read_target(side, target, pose.generation, camera, units)) return 0;
    pose.position = target.headRelative;
    // The diagnostic quaternion changes both axes by the camera basis. Restore
    // the fixed local grip axes so turning the game also turns the grip pose.
    const float half = .5f * target.basisYaw;
    pose.orientation = akvr::ik::multiply(target.orientation, {0,0,std::sin(half),std::cos(half)});
    return 1;
}
extern "C" __declspec(dllexport) int akvr_arm_ik_read_grip_pose(unsigned side, akvr::ik::GripPose* pose) {
    return pose ? read_pose(side, *pose) : 0;
}
extern "C" __declspec(dllexport) int akvr_arm_ik_read_aligned_grip(unsigned side, akvr::ik::AlignedGripPose* pose) {
    if (!pose) return 0;
    *pose = {};
    CameraAnchor camera{};
    if (!read_pose(side, pose->grip, &camera)) return 0;
    if (camera.valid) {
        pose->grip.position = camera.position + pose->grip.position;
        pose->cameraAnchored = 1;
    }
    return 1;
}
static int read_calibrated_grip(unsigned side, akvr::ik::CalibratedGripPose& pose, akvr::ik::ArmCalibration& profile,
    akvr::ik::Vec3* cameraCenter = nullptr) {
    pose = {};
    CameraAnchor camera{};
    if (!read_pose(side, pose.aligned.grip, &camera, &pose.unitsPerMeter)) return 0;
    if (camera.valid) {
        pose.aligned.grip.position = camera.position + pose.aligned.grip.position;
        pose.aligned.cameraAnchored = 1;
        if (cameraCenter) *cameraCenter = camera.position;
    }
    if (akvr_arm_calibration_get(profile)) pose.measurements = profile.arms[side];
    else profile = {};
    return 1;
}
extern "C" __declspec(dllexport) int akvr_arm_ik_read_calibrated_grip(unsigned side, akvr::ik::CalibratedGripPose* pose) {
    akvr::ik::ArmCalibration profile{};
    return pose ? read_calibrated_grip(side, *pose, profile) : 0;
}
extern "C" __declspec(dllexport) int akvr_arm_ik_read_calibrated_grip_v2(unsigned side, akvr::ik::CalibratedGripPoseV2* pose) {
    if (!pose) return 0;
    *pose = {};
    akvr::ik::ArmCalibration profile{};
    if (!read_calibrated_grip(side, pose->pose, profile)) return 0;
    if (profile.hasNeutralGrip) {
        pose->neutralGrip = profile.neutralGrip[side];
        pose->hasNeutralGrip = 1;
    }
    return 1;
}
extern "C" __declspec(dllexport) int akvr_arm_ik_read_calibrated_grip_v3(unsigned side, akvr::ik::CalibratedGripPoseV3* output) {
    if (!output) return 0;
    *output = {};
    akvr::ik::ArmCalibration profile{};
    if (!read_calibrated_grip(side, output->pose.pose, profile, &output->cameraCenter)) return 0;
    if (profile.hasNeutralGrip) {
        output->pose.neutralGrip = profile.neutralGrip[side];
        output->pose.hasNeutralGrip = profile.hasNeutralGrip;
        output->forwardGrip = profile.forwardGrip[side];
    }
    return 1;
}
extern "C" __declspec(dllexport) void akvr_arm_ik_rig_report(unsigned mask) { helperTick.store(GetTickCount64()); rigMask.store(mask&3); }
extern "C" __declspec(dllexport) int akvr_arm_ik_evaluate(unsigned side,const akvr::ik::RigSample* rig,akvr::ik::Evaluation* result) {
    if(!rig||!result) return 0; *result={};
    akvr::ik::Target t{}; akvr::ik::Solution solution{};
    if(!akvr_arm_ik_target(side,t)||!akvr::ik::solve_two_bone({rig->shoulder,rig->elbow,rig->hand},rig->head+t.headRelative,t.orientation,rig->pole,solution)) return 0;
    *result={solution.chain,solution.handOrientation,solution.clamped?1u:0u};
    solves.fetch_add(1); if(solution.clamped) clamps.fetch_add(1); return 1;
}
