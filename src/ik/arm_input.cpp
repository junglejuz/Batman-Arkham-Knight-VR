#include "arm_input.h"
#include "hand_gestures.h"
#include "hand_pose_tuner.h"
#include <algorithm>
#include "limb_orientation.h"
#include "../core/atomic_snapshot.h"
#include <windows.h>
#include <atomic>
namespace {
struct CameraAnchor { akvr::ik::Vec3 position; uint32_t valid; };
struct Frame { akvr::ik::Target hands[2]; uint32_t generation; CameraAnchor camera; float units, baseYaw;
    akvr::ik::FingerPose fingers[2]; unsigned fingerMask; uint32_t fingerEpoch;
    akvr::ik::Vec3 ladderPosition[2]; float ladderSqueeze[2]; unsigned ladderMask; };
struct ViewSample { akvr::ik::ArmView view; uint64_t tick; uint32_t generation; };
struct CockpitSample { akvr::ik::CockpitArmView view; uint64_t tick; uint32_t generation; };
akvr::AtomicSnapshot<CockpitSample> cockpitView;
akvr::AtomicSnapshot<CockpitSample> lastSeatedCockpit;
akvr::AtomicSnapshot<Frame> frame;
akvr::AtomicSnapshot<ViewSample> armView;
akvr::AtomicSnapshot<akvr::ik::ArmCalibration> calibration;
akvr::ik::ArmCalibrationCapture capture;
uint64_t lastCaptureSequence = 0;
bool calibrationSaved = false;
bool captureTrackingReady = false;
std::atomic<bool> enabled{false};
std::atomic<bool> drive{false};
std::atomic<bool> handGestures{false};
std::atomic<uint32_t> fingerEpoch{0};
std::atomic<float> wristSideBend[2]{};
std::atomic<float> closeElbowSwivel[2]{};
std::atomic<float> forearmTwist[2]{};
std::atomic<float> upperRoll[2]{};
std::atomic<uint32_t> generation{0};
std::atomic<unsigned> rigMask{0},solves{0},clamps{0};
std::atomic<uint64_t> helperTick{0};
akvr::AtomicSnapshot<akvr::ik::DualHoldTuning> dualHoldTuning;
std::atomic<bool> dualHoldTuningSet{false};
}
akvr::ik::DualHoldTuning akvr_dual_hold_tuning_get() {
    akvr::ik::DualHoldTuning out{};
    if (!dualHoldTuningSet.load(std::memory_order_acquire)) return out;
    dualHoldTuning.read(out);
    return out;
}
void akvr_dual_hold_tuning_set(const akvr::ik::DualHoldTuning& value) {
    akvr::ik::DualHoldTuning clamped = value;
    auto clampVec = [](float v[3], float limit) {
        for (int i = 0; i < 3; ++i)
            v[i] = std::isfinite(v[i]) ? std::clamp(v[i], -limit, limit) : 0.f;
    };
    clampVec(clamped.overallPos, 40.f);
    clampVec(clamped.overallRot, 120.f);
    for (int side = 0; side < 2; ++side) {
        clampVec(clamped.handPos[side], 30.f);
        clampVec(clamped.handRot[side], 90.f);
    }
    clamped.standoffCm = std::isfinite(clamped.standoffCm)
        ? std::clamp(clamped.standoffCm, 50.f, 115.f) : 74.f;
    dualHoldTuning.publish(clamped);
    dualHoldTuningSet.store(true, std::memory_order_release);
}
extern "C" __declspec(dllexport) void akvr_dual_hold_tuning_read(float* out19) {
    if (!out19) return;
    const auto t = akvr_dual_hold_tuning_get();
    for (int i = 0; i < 3; ++i) out19[i] = t.overallPos[i];
    for (int i = 0; i < 3; ++i) out19[3 + i] = t.overallRot[i];
    for (int i = 0; i < 3; ++i) out19[6 + i] = t.handPos[0][i];
    for (int i = 0; i < 3; ++i) out19[9 + i] = t.handRot[0][i];
    for (int i = 0; i < 3; ++i) out19[12 + i] = t.handPos[1][i];
    for (int i = 0; i < 3; ++i) out19[15 + i] = t.handRot[1][i];
    out19[18] = t.standoffCm;
}
bool akvr_arm_ik_enabled() { return enabled.load(); }
void akvr_arm_ik_enable(bool value) {
    if (!value) drive.store(false);
    if (enabled.exchange(value) != value) akvr_arm_ik_recenter();
}
bool akvr_arm_ik_drive_enabled() { return drive.load(); }
bool akvr_hand_gestures_enabled() { return handGestures.load(); }

extern "C" __declspec(dllexport) void akvr_hand_tuner_read_v4(akvr::hand_tuner::EditorV4* editor) {
    if (editor) *editor = akvr::hand_tuner::legacy_editor(akvr::hand_tuner::read());
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_read_v5(akvr::hand_tuner::EditorV5* editor) {
    if (editor) *editor = akvr::hand_tuner::v5_editor(akvr::hand_tuner::read());
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_read_v6(akvr::hand_tuner::Editor* editor) {
    if (editor) *editor = akvr::hand_tuner::read();
}
extern "C" __declspec(dllexport) void akvr_ladder_palm_offset(
    unsigned surface, unsigned hand, akvr::hand_tuner::PalmOffset* offset) {
    if (offset) *offset = akvr::hand_tuner::palm_offset(surface, hand);
}
extern "C" __declspec(dllexport) void akvr_ladder_palm_angles(
    unsigned surface, unsigned hand, akvr::hand_tuner::PalmOffset* angles) {
    if (angles) *angles = akvr::hand_tuner::palm_offset(surface, hand, true);
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_clipboard(
    unsigned request, unsigned status, unsigned gesture, const float* degrees, unsigned customBases) {
    using namespace akvr::hand_tuner;
    const std::lock_guard lock(mutex);
    if (request != state.clipboardRequest || !state.clipboardAction) return;
    if (degrees && gesture < gestures)
        std::copy_n(degrees, adjustments, state.degrees[gesture].begin());
    state.captured = customBases;
    state.clipboardAction = 0;
    state.clipboardStatus = status;
}
// The family swap and outgoing revisions belong to the same UI snapshot.
static auto exchange_hand_tuner_family(const float* angles, unsigned captured, unsigned count) {
    using namespace akvr::hand_tuner;
    const std::lock_guard lock(mutex);
    Editor outgoing = state;
    state = {};
    state.mode = outgoing.mode & NativeAnimation;
    state.captured = captured;
    for (unsigned g = 0; g < count; ++g)
        std::copy_n(angles + g * adjustments, adjustments, state.degrees[g].begin());
    ready.store(true);
    return outgoing;
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_family(const float* angles, unsigned captured,
    akvr::hand_tuner::EditorV4* outgoing) {
    if (angles && outgoing)
        *outgoing = akvr::hand_tuner::legacy_editor(exchange_hand_tuner_family(
            angles, captured, akvr::hand_tuner::legacyGestures));
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_family_v5(const float* angles, unsigned captured,
    akvr::hand_tuner::EditorV5* outgoing) {
    if (angles && outgoing)
        *outgoing = akvr::hand_tuner::v5_editor(exchange_hand_tuner_family(
            angles, captured, akvr::hand_tuner::v5Gestures));
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_family_v6(const float* angles, unsigned captured,
    akvr::hand_tuner::Editor* outgoing) {
    if (angles && outgoing)
        *outgoing = exchange_hand_tuner_family(angles, captured, akvr::hand_tuner::gestures);
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_clipboard_state(unsigned status, unsigned finger) {
    using namespace akvr::hand_tuner;
    const std::lock_guard lock(mutex);
    state.clipboardStatus = status;
    state.clipboardFinger = finger;
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_load(
    unsigned preset, const float* degrees, unsigned captured) {
    using namespace akvr::hand_tuner;
    if (preset >= gestures || !degrees) return;
    const std::lock_guard lock(mutex);
    if (!state.revisions[preset])
        std::copy_n(degrees, adjustments, state.degrees[preset].begin());
    if (captured) state.captured |= 1u << preset;
    ready.store(true);
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_result(unsigned request, unsigned result, unsigned preset) {
    using namespace akvr::hand_tuner;
    const std::lock_guard lock(mutex);
    if (request != state.capture || state.status != Waiting || preset >= gestures) return;
    state.status = result;
    if (result == Captured) state.captured |= 1u << preset;
}
extern "C" __declspec(dllexport) void akvr_hand_tuner_captured(unsigned mask) {
    using namespace akvr::hand_tuner;
    const std::lock_guard lock(mutex);
    state.captured = mask;
}
void akvr_hand_gestures_invalidate() { fingerEpoch.fetch_add(1); }
void akvr_hand_gestures_enable(bool value) {
    if (value != handGestures.load()) {
        akvr_hand_gestures_invalidate();
        handGestures.store(value);
    }
}
float akvr_wrist_side_bend(unsigned side) { return side < 2 ? wristSideBend[side].load() : 0.f; }
void akvr_wrist_side_bend_set(unsigned side, float degrees) {
    if (side < 2 && std::isfinite(degrees))
        wristSideBend[side].store(std::clamp(degrees, -akvr_wrist_side_bend_limit, akvr_wrist_side_bend_limit));
}
extern "C" __declspec(dllexport) float akvr_wrist_side_bend_deg(unsigned side) {
    return akvr_wrist_side_bend(side);
}
float akvr_close_elbow_swivel(unsigned side) { return side < 2 ? closeElbowSwivel[side].load() : 0.f; }
void akvr_close_elbow_swivel_set(unsigned side, float degrees) {
    if (side < 2 && std::isfinite(degrees))
        closeElbowSwivel[side].store(std::clamp(degrees, -akvr_close_elbow_swivel_limit, akvr_close_elbow_swivel_limit));
}
extern "C" __declspec(dllexport) float akvr_close_elbow_swivel_deg(unsigned side) {
    return akvr_close_elbow_swivel(side);
}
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
    const akvr::ik::Vec3* cameraCenter, bool allowGestures) {
    static akvr::ik::HandGesture gestures[2];
    static uint32_t gestureGeneration = 0;
    static uint32_t lastFingerEpoch = 0;
    if(!enabled.load()) return;
    Frame f{};
    f.generation = generation.load();
    f.fingerEpoch = fingerEpoch.load();
    const bool gesturesAllowed = allowed && allowGestures && in.ready && in.focused && drive.load() && handGestures.load();
    if (!gesturesAllowed || gestureGeneration != f.generation || f.fingerEpoch != lastFingerEpoch) {
        for (auto& gesture : gestures) gesture = {};
        gestureGeneration = f.generation;
        lastFingerEpoch = f.fingerEpoch;
    }
    f.units = units;
    f.baseYaw = base;
    const auto ladderBasis = akvr::roomscale::Basis::from(ref, 0.f, units);
    if (cameraCenter && akvr::ik::finite(*cameraCenter)) f.camera = {*cameraCenter, 1};
    if(allowed&&in.ready&&in.focused) for(unsigned side=0;side<2;++side) {
        auto& target=f.hands[side]; target.sequence=in.sequence; target.sampleTime=in.time; target.tick=GetTickCount64();
        akvr::ik::make_target(head,in.hands[side].grip,ref,base,units,target);
        const auto& hand = in.hands[side];
        if (target.flags && hand.squeeze.active && std::isfinite(hand.squeeze.value)) {
            const auto& raw = hand.grip.value.position;
            const auto planar = ladderBasis.world({raw.x, raw.z});
            f.ladderPosition[side] = {planar.x, planar.z, raw.y * units};
            f.ladderSqueeze[side] = hand.squeeze.value;
            if (akvr::ik::finite(f.ladderPosition[side])) f.ladderMask |= 1u << side;
        }
        if (gesturesAllowed && gestures[side].sample(in.hands[side], f.fingers[side]) && target.flags)
            f.fingerMask |= 1u << side;
    }
    frame.publish(f);
}
extern "C" __declspec(dllexport) int akvr_read_ladder_grip(unsigned side, float* height, float* squeeze,
    uint32_t* epoch) {
    Frame f{};
    if (!height || !squeeze || !epoch || side > 1 || !drive.load() || !frame.read(f) ||
        f.generation != generation.load() || !(f.ladderMask & (1u << side))) return 0;
    const auto now = GetTickCount64(), tick = f.hands[side].tick;
    if (now < tick || now - tick > 100) return 0;
    *height = f.ladderPosition[side].z;
    *squeeze = f.ladderSqueeze[side];
    *epoch = f.generation;
    return 1;
}
extern "C" __declspec(dllexport) int akvr_read_ladder_grip_v2(unsigned side, akvr::ik::Vec3* position,
    float* squeeze, uint32_t* epoch, float* heading) {
    Frame f{};
    if (!position || !squeeze || !epoch || !heading || side > 1 || !drive.load() || !frame.read(f) ||
        f.generation != generation.load() || !(f.ladderMask & (1u << side))) return 0;
    const auto now = GetTickCount64(), tick = f.hands[side].tick;
    if (now < tick || now - tick > 100) return 0;
    ViewSample view{};
    *heading = armView.read(view) && view.generation == f.generation &&
        now >= view.tick && now - view.tick <= 100 ? view.view.heading : NAN;
    *position = f.ladderPosition[side];
    *squeeze = f.ladderSqueeze[side];
    *epoch = f.generation;
    return 1;
}
extern "C" __declspec(dllexport) int akvr_read_hand_gesture(unsigned side, akvr::ik::FingerPose* pose) {
    Frame f{};
    if (!pose || side > 1 || !handGestures.load() || !drive.load() || !frame.read(f) ||
        f.generation != generation.load() || f.fingerEpoch != fingerEpoch.load() ||
        !(f.fingerMask & (1u << side))) return 0;
    const auto now = GetTickCount64(), tick = f.hands[side].tick;
    if (now < tick || now - tick > 100) return 0;
    *pose = f.fingers[side];
    return 1;
}
static bool read_target(unsigned side, akvr::ik::Target& out, uint32_t& frameGeneration,
    CameraAnchor* camera = nullptr, float* units = nullptr, float* baseYaw = nullptr) {
    out={}; Frame f{}; const auto now=GetTickCount64();
    if(!enabled.load()||side>1||!frame.read(f)||f.generation!=generation.load()) return false;
    const auto& t=f.hands[side];
    if(!t.flags||now<t.tick||now-t.tick>100) return false;
    out=t; frameGeneration=f.generation;
    if (camera) *camera = f.camera;
    if (units) *units = f.units;
    if (baseYaw) *baseYaw = f.baseYaw;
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
static int read_pose(unsigned side, akvr::ik::GripPose& pose, CameraAnchor* camera = nullptr, float* units = nullptr,
    float* baseYaw = nullptr) {
    pose = {};
    akvr::ik::Target target{};
    if (!akvr_arm_ik_drive_enabled() || !read_target(side, target, pose.generation, camera, units, baseYaw)) return 0;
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
void akvr_arm_ik_publish_cockpit(const akvr::ik::CockpitArmView& view) {
    const CockpitSample sample{view, GetTickCount64(), generation.load()};
    cockpitView.publish(sample);
    if (view.driver && view.vehicle) lastSeatedCockpit.publish(sample);
}

static bool read_cockpit(uint64_t finalize, CockpitSample& sample) {
    const auto now = GetTickCount64();
    return cockpitView.read(sample) && sample.view.driver && sample.view.vehicle &&
        sample.view.finalize == finalize && sample.generation == generation.load() &&
        now >= sample.tick && now - sample.tick <= 80;
}

bool akvr_arm_ik_latest_cockpit(akvr::ik::CockpitArmView& out) {
    CockpitSample sample{};
    const auto now = GetTickCount64();
    if (!cockpitView.read(sample) || !sample.view.driver || !sample.view.vehicle ||
        sample.generation != generation.load() || now < sample.tick || now - sample.tick > 80) return false;
    out = sample.view;
    return true;
}

bool akvr_arm_ik_cockpit_current(uint64_t finalize) {
    CockpitSample sample{};
    return akvr_arm_ik_drive_enabled() && read_cockpit(finalize, sample);
}

int akvr_arm_ik_read_cockpit_grip(unsigned side, uintptr_t driver, uintptr_t vehicle, uint64_t finalize,
    akvr::ik::Vec3 vehicleLocation, akvr::ik::Quat vehicleBasis, akvr::ik::CalibratedGripPoseV3* output,
    bool useLastCockpit) {
    using namespace akvr::ik;
    if (!output) return 0;
    *output = {};
    CockpitSample sample{};
    const bool available = useLastCockpit ? lastSeatedCockpit.read(sample) && sample.tick : read_cockpit(finalize, sample);
    if (!available || !driver || !vehicle || sample.view.driver != driver ||
        sample.view.vehicle != vehicle || !finite(vehicleLocation) || !finite(vehicleBasis)) return 0;
    auto& pose = output->pose.pose;
    float baseYaw = 0;
    if (!read_pose(side, pose.aligned.grip, nullptr, &pose.unitsPerMeter, &baseYaw) ||
        (!useLastCockpit && sample.generation != pose.aligned.grip.generation)) return 0;

    const auto& view = sample.view;
    const auto& previous = view.vehicleBasis;
    const Quat carry = multiply(vehicleBasis, {-previous.x, -previous.y, -previous.z, previous.w});
    const float half = -.5f * baseYaw;
    const Quat basis = multiply(carry, multiply(view.viewBasis, {0, 0, std::sin(half), std::cos(half)}));
    output->cameraCenter = vehicleLocation + rotate(carry, view.eye - view.vehicleLocation);
    auto& grip = pose.aligned.grip;
    grip.position = output->cameraCenter + rotate(basis, grip.position);
    grip.orientation = multiply(basis, grip.orientation);
    pose.aligned.cameraAnchored = 1;
    ArmCalibration profile{};
    if (akvr_arm_calibration_get(profile)) {
        pose.measurements = profile.arms[side];
        output->pose.neutralGrip = profile.neutralGrip[side];
        output->pose.hasNeutralGrip = profile.hasNeutralGrip;
        output->forwardGrip = profile.forwardGrip[side];
    }
    return 1;
}

// GADGETAIM: the latest on-foot camera view (eye, heading, pawn), fresh within 80 ms.
bool akvr_arm_ik_latest_view(akvr::ik::ArmView& out) {
    ViewSample sample{};
    const auto now = GetTickCount64();
    if (!armView.read(sample) || !sample.view.pawn || now < sample.tick || now - sample.tick > 80) return false;
    out = sample.view;
    return true;
}

void akvr_arm_ik_publish_view(const akvr::ik::ArmView& view) {
    armView.publish({view, GetTickCount64(), generation.load()});
}

int akvr_arm_ik_read_view_grip(
    unsigned side, uintptr_t pawn, akvr::ik::CalibratedGripPoseV4* output) {
    using namespace akvr::ik;
    if (!output) return 0;
    *output = {};
    auto& result = output->pose;
    auto& pose = result.pose.pose;
    float baseYaw = 0;
    if (!pawn || !read_pose(side, pose.aligned.grip, nullptr, &pose.unitsPerMeter, &baseYaw)) return 0;
    ViewSample sample{};
    const auto now = GetTickCount64();
    if (!armView.read(sample) || sample.view.pawn != pawn || sample.generation != pose.aligned.grip.generation ||
        now < sample.tick || now - sample.tick > 80 ||
        !finite(sample.view.eye) || !finite(sample.view.pawnLocation) || !std::isfinite(sample.view.heading))
        return 0;

    const float half = .5f * (sample.view.heading - baseYaw);
    const Quat turn{0, 0, std::sin(half), std::cos(half)};
    auto& grip = pose.aligned.grip;
    grip.position = sample.view.eye + rotate(turn, grip.position);
    grip.orientation = multiply(turn, grip.orientation);
    pose.aligned.cameraAnchored = 1;
    result.cameraCenter = sample.view.eye;
    output->pawnLocation = sample.view.pawnLocation;
    ArmCalibration profile{};
    if (akvr_arm_calibration_get(profile)) {
        pose.measurements = profile.arms[side];
        result.pose.neutralGrip = profile.neutralGrip[side];
        result.pose.hasNeutralGrip = profile.hasNeutralGrip;
        result.forwardGrip = profile.forwardGrip[side];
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
