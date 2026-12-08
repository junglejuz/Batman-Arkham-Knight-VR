#include "../src/ik/arm_input.h"
#include "../src/ik/limb_orientation.h"
#include "../src/ik/hand_gestures.h"
#include "../src/ik/hand_pose_tuner.h"
#include "../src/input/gameplay_pad.h"
#include <windows.h>
#include <cstdlib>
#include <cstdio>
#include <new>
static size_t allocations=0;
void* operator new(size_t n) { ++allocations; if(void* p=std::malloc(n?n:1)) return p; throw std::bad_alloc(); }
void* operator new[](size_t n) { return ::operator new(n); }
void operator delete(void* p) noexcept { std::free(p); }
void operator delete[](void* p) noexcept { std::free(p); }
void operator delete(void* p,size_t) noexcept { std::free(p); }
void operator delete[](void* p,size_t) noexcept { std::free(p); }
extern "C" int akvr_arm_ik_evaluate(unsigned,const akvr::ik::RigSample*,akvr::ik::Evaluation*);
extern "C" int akvr_arm_ik_read_grip(unsigned,akvr::ik::GripPosition*);
extern "C" int akvr_arm_ik_read_grip_pose(unsigned,akvr::ik::GripPose*);
extern "C" int akvr_arm_ik_read_aligned_grip(unsigned,akvr::ik::AlignedGripPose*);
extern "C" int akvr_arm_ik_read_calibrated_grip(unsigned,akvr::ik::CalibratedGripPose*);
extern "C" int akvr_arm_ik_read_calibrated_grip_v2(unsigned,akvr::ik::CalibratedGripPoseV2*);
extern "C" int akvr_read_hand_gesture(unsigned,akvr::ik::FingerPose*);
extern "C" int akvr_read_ladder_grip_v2(unsigned,akvr::ik::Vec3*,float*,uint32_t*,float*);
static void check(bool v) { if(!v) std::abort(); }
static bool nearValue(float a,float b) { return std::fabs(a-b)<.001f; }

extern "C" void akvr_hand_tuner_read_v4(akvr::hand_tuner::EditorV4*);
extern "C" void akvr_hand_tuner_read_v5(akvr::hand_tuner::EditorV5*);
extern "C" void akvr_hand_tuner_read_v6(akvr::hand_tuner::Editor*);
extern "C" void akvr_hand_tuner_family_v6(const float*, unsigned, akvr::hand_tuner::Editor*);
extern "C" void akvr_ladder_palm_offset(unsigned, unsigned, akvr::hand_tuner::PalmOffset*);

static void checkLadderTuner() {
    using namespace akvr::hand_tuner;
    std::array<float, gestures * adjustments> values{};
    values[9 * adjustments] = 12.f;
    values[10 * adjustments] = -34.f;
    values[11 * adjustments] = 27.f;
    Editor previous{};
    akvr_hand_tuner_family_v6(values.data(), (1u << 9) | (1u << 10) | (1u << 11), &previous);
    state.gesture = 11;
    state.mode = Preview;
    Editor current{};
    akvr_hand_tuner_read_v6(&current);
    check(current.degrees[9][0] == 12.f && current.degrees[10][0] == -34.f && current.degrees[11][0] == 27.f && current.mode == Preview);
    struct {
        EditorV5 v5{};
        unsigned sentinel = 99;
    } compatV5;
    akvr_hand_tuner_read_v5(&compatV5.v5);
    check(compatV5.sentinel == 99 && compatV5.v5.degrees[10][0] == -34.f && compatV5.v5.gesture == 0 && compatV5.v5.mode == 0);
    struct {
        EditorV4 old{};
        unsigned sentinel = 42;
    } legacy;
    akvr_hand_tuner_read_v4(&legacy.old);
    check(legacy.sentinel == 42 && legacy.old.gesture == 0 && legacy.old.mode == 0);
    set_palm_offset(1, 0, {2.f, -3.f, 99.f});
    PalmOffset offset{};
    akvr_ladder_palm_offset(1, 0, &offset);
    check(offset == PalmOffset{2.f, -3.f, palmOffsetLimit} && palm_offset(0, 0) == PalmOffset{});
    set_palm_offset(1, 0, {25.f, -35.f, 90.f}, true);
    check(palm_offset(1, 0, true) == PalmOffset{25.f, -35.f, palmAngleLimit});
    check(palm_offset(1, 0) == offset && palm_offset(1, 1, true) == PalmOffset{});
    set_palm_offset(1, 0, {}, true);
    check(palm_offset(1, 0, true) == PalmOffset{} && palm_offset(1, 0) == offset);
}

static void checkGestures(const XrSpaceLocation& head, akvr::input::InputSnapshot input) {
    using namespace akvr::ik;
    for (auto& hand : input.hands) {
        hand.profile = 9;
        hand.grip.flags = 15;
        hand.squeeze = {0, true};
        hand.trigger = {0, true};
        hand.triggerTouch = {false, true};
        hand.thumbrestTouch = {false, true};
    }
    akvr_arm_ik_drive_enable(true);
    FingerPose left{}, right{};
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(!akvr_read_hand_gesture(0, &left));
    akvr_hand_gestures_enable(true);
    check(!akvr_read_hand_gesture(0, &left));
    for (unsigned mask = 0; mask < 8; ++mask) {
        for (auto& hand : input.hands) {
            hand.squeeze.value = (mask & 1) ? 1.f : 0.f;
            hand.triggerTouch.value = (mask & 2) != 0;
            hand.thumbrestTouch.value = (mask & 4) != 0;
        }
        akvr_arm_ik_publish(input, head, true, 0, 0, 100);
        check(akvr_read_hand_gesture(0, &left) && akvr_read_hand_gesture(1, &right));
        check(left.grip == right.grip && left.index == right.index && left.thumb == right.thumb);
        check(left.grip == ((mask & 1) ? 1.f : 0.f));
        check(left.index == ((mask & 2) ? .78f : 0.f));
        check(left.thumb == ((mask & 4) ? 1.f : 0.f));
    }
    input.hands[0].squeeze.value = input.hands[1].squeeze.value = .55f;
    input.hands[0].profile = 10;
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(akvr_read_hand_gesture(0, &left) && akvr_read_hand_gesture(1, &right));
    check(left.grip < .35f && right.grip > .82f);

    auto& digital = input.hands[0];
    digital.squeeze = {1, true};
    digital.trigger = {1, true};
    digital.triggerTouch = digital.thumbrestTouch = {};
    input.hands[1].grip.flags = 0;
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(akvr_read_hand_gesture(0, &left) && left.grip == 1 && left.index == 1 && left.thumb == 1);
    check(!akvr_read_hand_gesture(1, &right));
    digital.primary = {false, true};
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(akvr_read_hand_gesture(0, &left) && left.thumb == 0);
    digital.squeeze = {};
    digital.trigger.value = .12f;
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(akvr_read_hand_gesture(0, &left) && left.grip == 0 && left.index > .78f);
    digital.trigger.value = .09f;
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(akvr_read_hand_gesture(0, &left) && left.index == 0);

    akvr::input::GameplayPad enabled(true), disabled(true);
    const auto now = GetTickCount64();
    XINPUT_STATE withGestures{}, withoutGestures{};
    enabled.publish(input, now);
    check(enabled.read(0, &withGestures, now) == ERROR_SUCCESS);
    akvr_hand_gestures_enable(false);
    disabled.publish(input, now);
    check(disabled.read(0, &withoutGestures, now) == ERROR_SUCCESS);
    check(std::memcmp(&withGestures.Gamepad, &withoutGestures.Gamepad, sizeof(XINPUT_GAMEPAD)) == 0);
    check(!akvr_read_hand_gesture(0, &left));
    akvr_hand_gestures_enable(true);
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(akvr_read_hand_gesture(0, &left));
    akvr_hand_gestures_invalidate();
    check(!akvr_read_hand_gesture(0, &left));
    akvr_arm_ik_publish(input, head, true, 0, 0, 100, nullptr, false);
    check(!akvr_read_hand_gesture(0, &left));
    input.focused = false;
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    check(!akvr_read_hand_gesture(0, &left));
    input.focused = true;
    akvr_arm_ik_publish(input, head, true, 0, 0, 100);
    Sleep(110);
    check(!akvr_read_hand_gesture(0, &left));
    akvr_hand_gestures_enable(false);
    akvr_arm_ik_drive_enable(false);
}

int main() {
    using namespace akvr::ik;
    XrSpaceLocation head{XR_TYPE_SPACE_LOCATION};
    head.locationFlags=15; head.pose.orientation.w=1;
    akvr::input::InputSnapshot input{}; input.ready=input.focused=true; input.sequence=7; input.time=99;
    for(auto& hand:input.hands) { hand.grip.active=true; hand.grip.flags=15; hand.grip.value.position={.2f,-.1f,-.3f}; }
    checkGestures(head, input);
    Target t{};
    check(make_target(head,input.hands[0].grip,0,0,100,t));
    check(nearValue(t.headRelative.x,30)&&nearValue(t.headRelative.y,20)&&nearValue(t.headRelative.z,-10));
    check(make_target(head,input.hands[0].grip,0,1.57079632679f,100,t));
    check(nearValue(t.headRelative.x,-20)&&nearValue(t.headRelative.y,30));
    // Quaternion conversion must commute with the RH->LH basis transformation.
    input.hands[0].grip.value.orientation={0,.70710678f,0,.70710678f};
    check(make_target(head,input.hands[0].grip,0,0,100,t));
    const Vec3 transformed=rotate(t.orientation,{1,0,0});
    check(nearValue(transformed.x,0)&&nearValue(transformed.y,-1));
    input.hands[0].grip.value.orientation={0,0,0,1};
    akvr_arm_ik_enable(true); akvr_arm_ik_publish(input,head,true,0,0,100);
    check(akvr_arm_ik_target(0,t)&&t.sequence==7&&t.sampleTime==99);
    RigSample rig{{0,-10,-10},{20,-20,-10},{40,-10,-10},{0,0,0},{0,-1,-1}};
    Evaluation result{}; check(akvr_arm_ik_evaluate(0,&rig,&result)==1);
    const size_t before=allocations;
    for(int i=0;i<10000;++i) {
        akvr_arm_ik_publish(input,head,true,0,0,100);
        check(akvr_arm_ik_evaluate(0,&rig,&result)==1);
    }
    check(allocations==before);
    input.hands[0].grip.flags=XR_SPACE_LOCATION_POSITION_VALID_BIT;
    akvr_arm_ik_publish(input,head,true,0,0,100);
    check(!akvr_arm_ik_target(0,t)&&akvr_arm_ik_target(1,t));
    GripPosition grip{};
    check(akvr_arm_ik_read_grip(1,&grip)==0);
    akvr_arm_ik_drive_enable(true);
    check(akvr_arm_ik_read_grip(1,&grip)==0);
    akvr_arm_ik_publish(input,head,true,0,0,100);
    check(akvr_arm_ik_read_grip(0,&grip)==0 && akvr_arm_ik_read_grip(1,&grip)==1);
    check(nearValue(grip.position.x,30)&&nearValue(grip.position.y,20)&&nearValue(grip.position.z,-10));
    auto movedHead = head;
    movedHead.pose.position = {.13f, .3f, -.12f};
    input.hands[1].squeeze = {.8f, true};
    akvr_arm_ik_publish(input,movedHead,true,0,1.57079632679f,100);
    Vec3 ladderPosition{};
    float ladderSqueeze = 0.f, ladderHeading = 0.f;
    uint32_t ladderEpoch = 0;
    check(akvr_read_ladder_grip_v2(1,&ladderPosition,&ladderSqueeze,&ladderEpoch,&ladderHeading)==1);
    check(nearValue(ladderPosition.x,30) && nearValue(ladderPosition.y,20) &&
        nearValue(ladderPosition.z,-10) && nearValue(ladderSqueeze,.8f) && ladderEpoch==grip.generation);
    input.hands[1].squeeze = {};
    const auto generation=grip.generation;
    akvr_arm_ik_recenter();
    check(akvr_arm_ik_read_grip(1,&grip)==0);
    akvr_arm_ik_publish(input,head,true,0,0,100);
    check(akvr_arm_ik_read_grip(1,&grip)==1 && grip.generation!=generation);
    GripPose pose{};
    check(akvr_arm_ik_read_grip_pose(0,&pose)==0 && akvr_arm_ik_read_grip_pose(1,&pose)==1);
    check(nearValue(pose.orientation.w,1));
    akvr_arm_ik_publish(input,head,true,0,1.57079632679f,100);
    check(akvr_arm_ik_read_grip_pose(1,&pose)==1);
    const auto turned=rotate(pose.orientation,{1,0,0});
    check(nearValue(turned.x,0)&&nearValue(turned.y,1));
    AlignedGripPose aligned{};
    check(akvr_arm_ik_read_aligned_grip(1,&aligned)==1 && aligned.cameraAnchored==0);
    const Vec3 camera{100,200,300};
    akvr_arm_ik_publish(input,head,true,0,0,100,&camera);
    check(akvr_arm_ik_read_aligned_grip(0,&aligned)==0 && aligned.cameraAnchored==0);
    check(akvr_arm_ik_read_aligned_grip(1,&aligned)==1 && aligned.cameraAnchored==1);
    check(nearValue(aligned.grip.position.x,130)&&nearValue(aligned.grip.position.y,220)&&nearValue(aligned.grip.position.z,290));
    CalibratedGripPoseV4 viewGrip{};
    constexpr uintptr_t pawn = 123;
    akvr_arm_ik_publish_view({camera, {90, 195, 130}, pawn, 1.57079632679f});
    check(akvr_arm_ik_read_view_grip(1, pawn + 1, &viewGrip) == 0);
    check(akvr_arm_ik_read_view_grip(0, pawn, &viewGrip) == 0);
    check(akvr_arm_ik_read_view_grip(1, pawn, &viewGrip) == 1);
    const auto& tracked = viewGrip.pose.pose.pose.aligned.grip;
    check(nearValue(tracked.position.x, 80) && nearValue(tracked.position.y, 230) &&
          nearValue(tracked.position.z, 290) && nearValue(viewGrip.pawnLocation.z, 130));
    check(nearValue(rotate(tracked.orientation, {1,0,0}).y, 1));
    akvr_arm_ik_recenter();
    check(akvr_arm_ik_read_aligned_grip(1,&aligned)==0 && aligned.cameraAnchored==0);
    akvr_arm_ik_publish(input,head,true,0,0,100,&camera);
    check(akvr_arm_ik_read_view_grip(1, pawn, &viewGrip) == 0);

    constexpr uintptr_t vehicle = 456;
    constexpr uint64_t cockpitFrame = 100;
    const Quat chassis{0, 0, 0, 1};
    const Vec3 vehicleLocation{80, 190, 280};
    CockpitArmView cockpit{};
    cockpit.driver = pawn;
    cockpit.vehicle = vehicle;
    cockpit.finalize = cockpitFrame;
    cockpit.eye = camera;
    cockpit.vehicleLocation = vehicleLocation;
    cockpit.vehicleBasis = cockpit.viewBasis = chassis;
    akvr_arm_ik_publish_cockpit(cockpit);
    CalibratedGripPoseV3 cockpitGrip{};
    check(akvr_arm_ik_read_cockpit_grip(1, pawn, vehicle, cockpitFrame, vehicleLocation, chassis, &cockpitGrip) == 1);
    const Vec3 movedVehicle{180, 190, 280};
    akvr_arm_ik_publish_cockpit({});
    check(!akvr_arm_ik_read_cockpit_grip(1, pawn, vehicle, cockpitFrame + 1, movedVehicle, chassis, &cockpitGrip));
    check(!akvr_arm_ik_read_cockpit_grip(1, pawn, vehicle + 1, cockpitFrame + 1, movedVehicle, chassis, &cockpitGrip, true));
    check(!akvr_arm_ik_read_cockpit_grip(0, pawn, vehicle, cockpitFrame + 1, movedVehicle, chassis, &cockpitGrip, true));
    check(akvr_arm_ik_read_cockpit_grip(1, pawn, vehicle, cockpitFrame + 1, movedVehicle, chassis, &cockpitGrip, true) == 1);
    const auto& switchGrip = cockpitGrip.pose.pose.aligned.grip;
    check(nearValue(switchGrip.position.x, 230) && nearValue(switchGrip.position.y, 220) &&
          nearValue(switchGrip.position.z, 290));
    akvr_arm_ik_publish(input,head,false,0,0,100);
    check(!akvr_arm_ik_read_cockpit_grip(1, pawn, vehicle, cockpitFrame + 1, movedVehicle, chassis, &cockpitGrip, true));

    Quat forearm{}, wrist{};
    constexpr Quat wristRoll{.70710678f,0,0,.70710678f};
    check(orient_limb({1,0,0},wristRoll,forearm,wrist));
    check(nearValue(wrist.x,wristRoll.x)&&nearValue(wrist.w,wristRoll.w));
    check(nearValue(forearm.x,std::sin(.314159265f))&&nearValue(forearm.y,0));
    const auto unchangedAxis=rotate(forearm,{1,0,0});
    check(nearValue(unchangedAxis.x,1)&&nearValue(unchangedAxis.y,0));
    forearm=wrist={};
    check(orient_limb({1,0,0},{0,.70710678f,0,.70710678f},forearm,wrist));
    check(nearValue(forearm.w,1)&&nearValue(wrist.y,.70710678f));
    check(!orient_limb({},wristRoll,forearm,wrist));
    for (float direction : {-1.f, 1.f}) {
        LimbTwist tracking;
        float previousForearm = 0.f;
        for (int degrees = 160; degrees <= 200; ++degrees) {
            const float halfAngle = direction * degrees * .00872664626f;
            const float sign = degrees % 2 ? -1.f : 1.f;
            forearm = wrist = {};
            check(orient_limb({1,0,0},{sign*std::sin(halfAngle),0,0,sign*std::cos(halfAngle)},
                              forearm,wrist,0.f,&tracking));
            check(nearValue(tracking.continuous,2.f*halfAngle));
            if (degrees > 160) check(std::fabs(forearm.x - previousForearm) < .01f);
            previousForearm = forearm.x;
        }
        const float beforeSingularity = tracking.continuous;
        check(nearValue(tracking.update(0.f,0.f),beforeSingularity));
    }
    for (float trim : {-45.f, 45.f}) {
        forearm = wrist = {};
        check(orient_limb({1,0,0},{},forearm,wrist,trim));
        check(nearValue(forearm.x,std::sin(trim * .00872664626f)));
        check(nearValue(wrist.w,1) && nearValue(rotate(forearm,{1,0,0}).x,1));
    }
    akvr_arm_forearm_twist_set(0, 25.f);
    akvr_arm_forearm_twist_set(1, -200.f);
    check(nearValue(akvr_arm_forearm_twist(0),25) && nearValue(akvr_arm_forearm_twist(1),-180));
    akvr_arm_upper_roll_set(1, 140.f);
    check(nearValue(akvr_arm_upper_roll(1),140));
    const float follow = upper_arm_follow_degrees(1.57079633f);
    check(follow > 35.f && follow < 55.f);
    check(nearValue(upper_arm_follow_degrees(-1.57079633f), -follow));
    Quat atLimit{}, withFollow{};
    check(roll_segment({0,1,0}, 180.f, atLimit));
    check(roll_segment({0,1,0}, 180.f + follow, withFollow));
    check(std::fabs(atLimit.w - withFollow.w) > .2f);
    Quat upperRoll{};
    check(roll_segment({0,1,0}, 30.f, upperRoll));
    check(nearValue(upperRoll.y,std::sin(.261799388f)) && nearValue(rotate(upperRoll,{0,1,0}).y,1));
    const Vec3 straight[2]{{-.76f,-.19f,0},{.80f,-.20f,0}};
    ArmCalibration profile{};
    ArmCalibrationCapture capture;
    const Quat neutral[2]{{0,0,.70710678f,.70710678f},{0,.70710678f,0,.70710678f}};
    using Stage=ArmCalibrationCapture::Stage;
    capture.start();
    for (unsigned i=0;i<40;++i) check(!capture.sample(straight,true,false,i*20,profile));
    check(capture.stage()==Stage::Straight);
    capture.sample(straight,false,true,800,profile);
    bool saved=false;
    for (unsigned i=1;i<=34;++i) saved=capture.sample(straight,true,false,800+i*20,profile,neutral)||saved;
    check(saved && capture.stage()==Stage::Complete && profile.hasNeutralGrip==1);
    check(nearValue(profile.arms[0].span,.76f) && nearValue(profile.arms[1].span,.8f));
    check(nearValue(profile.neutralGrip[0].z,.70710678f));
    const Vec3 crossed[2]{straight[1],straight[0]};
    capture.start();
    capture.sample(crossed,false,true,1600,profile);
    for (unsigned i=1;i<=34;++i) check(!capture.sample(crossed,true,false,1600+i*20,profile,neutral));
    check(capture.stage()==Stage::Retry && nearValue(profile.arms[0].span,.76f));

    akvr_arm_calibration_set(profile);
    akvr_arm_ik_publish(input,head,true,0,0,100,&camera);
    CalibratedGripPose calibrated{};
    check(akvr_arm_ik_read_calibrated_grip(1,&calibrated)==1 && nearValue(calibrated.measurements.span,.8f));
    check(nearValue(calibrated.unitsPerMeter,100) && nearValue(calibrated.aligned.grip.position.x,130));
    CalibratedGripPoseV2 calibratedV2{};
    check(akvr_arm_ik_read_calibrated_grip_v2(1,&calibratedV2)==1 && calibratedV2.hasNeutralGrip &&
        nearValue(calibratedV2.neutralGrip.y,.70710678f));
    Solution fitted{};
    float upperSkinScale=0, lowerSkinScale=0;
    check(limb_skin_scales({{0,0,0},{20,0,0},{40,0,0}},
        {{},{45,5,0},{0,1,0},27,24}, upperSkinScale, lowerSkinScale));
    check(nearValue(upperSkinScale*20,27) && nearValue(lowerSkinScale*20,24));
    check(!limb_skin_scales({{0,0,0},{20,0,0},{40,0,0}},
        {{},{45,5,0},{0,1,0},200,24}, upperSkinScale, lowerSkinScale));
    check(fit_limb({{0,0,0},{20,0,0},{40,0,0}},
        {{},{45,5,0},{0,1,0},27,24}, fitted));
    check(nearValue(length(fitted.chain.elbow-fitted.chain.shoulder),27) &&
        nearValue(length(fitted.chain.hand-fitted.chain.elbow),24) && nearValue(fitted.chain.hand.x,45));
    input.focused=false; akvr_arm_ik_publish(input,head,true,0,0,100); check(!akvr_arm_ik_target(1,t));
    input.focused=true; akvr_arm_ik_publish(input,head,true,0,0,100); Sleep(110); check(!akvr_arm_ik_target(1,t));
    akvr_arm_ik_enable(false); check(!akvr_arm_ik_target(1,t) && !akvr_arm_ik_drive_enabled());
    checkLadderTuner();
    std::puts("PASS IK bridge: axes, handedness, independent tracking, focus/stale, solver ABI and zero steady-state allocations");
}
