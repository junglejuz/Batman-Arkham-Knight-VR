#include "../src/input/locomotion_bob.h"

#include <cstdio>
#include <cstdlib>
#include <initializer_list>

void expect(bool result, int line) {
    if (result) return;
    std::fprintf(stderr, "locomotion bob check failed at line %d\n", line);
    std::exit(1);
}

#define CHECK(result) expect((result), __LINE__)

bool near(float a, float b) { return std::fabs(a - b) < 0.001f; }

void check_hard_landing() {
    akvr::body::LocomotionBob bob;
    float root[3] = {};
    float eye[3] = {0.f, 0.f, 170.f};
    CHECK(bob.stabilize(eye, root, 0.f, true, .016f));
    // The native move can remain active after physics has switched to walking.
    for (float height : {72.f, 101.f}) {
        eye[2] = height;
        CHECK(!bob.stabilize(eye, root, 0.f, true, .016f, true, NAN, true, false, true));
        CHECK(near(eye[2], height));
    }
    CHECK(!bob.stabilize(eye, root, 0.f, true, .075f));
    CHECK(near(eye[2], 135.5f));
    CHECK(bob.stabilize(eye, root, 0.f, true, .075f));
    CHECK(near(eye[2], 170.f));

    akvr::body::LandingEyeBlend handoff;
    eye[0] = 15.f;
    eye[2] = 70.f;
    handoff.apply(eye, root, true, .016f);
    // Dropping the landing flag may expose an entirely different standing anchor.
    root[0] = 4.f;
    eye[0] = -20.f;
    eye[2] = 170.f;
    handoff.apply(eye, root, false, .12f);
    CHECK(near(eye[0], 19.f) && near(eye[2], 70.f));
    eye[0] = -20.f;
    eye[2] = 170.f;
    handoff.apply(eye, root, false, .12f);
    CHECK(near(eye[0], -.5f) && near(eye[2], 120.f));
    eye[0] = -20.f;
    eye[2] = 170.f;
    handoff.apply(eye, root, false, .016f);
    CHECK(near(eye[0], -20.f) && near(eye[2], 170.f));
}

int main(int argc, char**) {
    {
        akvr::body::KickLandingEye anchor;
        float root[3] = {0,0,0}, eye[3] = {14,2,80};
        anchor.apply(eye,root,0,false,.016f);
        root[1] += 25;
        eye[0] = 20; eye[1] = 10; eye[2] = 65;
        anchor.apply(eye,root,0,true,.016f);
        CHECK(near(eye[0],20) && near(eye[1],27) && near(eye[2],65));
        eye[1] = 10;
        anchor.apply(eye,root,0,false,.22f);
        CHECK(near(eye[1],10));
    }
    {
        akvr::body::KickApproachEye blend;
        float eye[3]{}, goal[3]{};
        for (int frame = 0; frame < 90; ++frame) {
            eye[0] = frame * 4.f; eye[1] = -10; eye[2] = 171;
            goal[0] = eye[0] - 30; goal[1] = 2; goal[2] = 145;
            blend.apply(eye, goal, 1.f/90);
        }
        for (int i = 0; i < 3; ++i) CHECK(near(eye[i],goal[i]));
        for (int frame = 0; frame < 100; ++frame) {
            eye[0] = 100; eye[1] = 2; eye[2] = 171;
            blend.apply(eye, nullptr, 1.f/90);
        }
        CHECK(near(eye[0],100) && near(eye[1],2) && near(eye[2],171));
    }
    {
        akvr::body::KickHeadRecovery recovery;
        CHECK(!recovery.update(0, 170.f, false));
        CHECK(recovery.update(100, 90.f, true));
        for (int ms = 120; ms <= 1200; ms += 20)
            CHECK(recovery.update(ms, 90.f + (ms - 100) * .06f, false));
        CHECK(!recovery.update(1400, 156.f, false));
        CHECK(recovery.update(1500, 90.f, true));
        CHECK(!recovery.update(3500, 135.f, false));
    }
    check_hard_landing();
    if (argc > 1) return 0;
    akvr::body::LocomotionBob bob;
    float root[3] = {100, 200, 0};
    float center[3] = {108, 204, 170};
    CHECK(!bob.stabilize(center, root, 0, false, .1f));
    CHECK(!bob.stabilize(center, root, 0, true, .1f));
    bob.interrupt();
    CHECK(!bob.stabilize(center, root, 0, true, .1f));
    CHECK(bob.stabilize(center, root, 0, true, .1f));
    CHECK(near(center[0], 108) && near(center[1], 204) && near(center[2], 170));

    // A moving pawn carries the view one-for-one, regardless of the sprint pose.
    root[0] += 12;
    center[0] = 146; center[1] = 196; center[2] = 180;
    CHECK(bob.stabilize(center, root, 0, false, .016f));
    CHECK(near(center[0], 120) && near(center[1], 204) && near(center[2], 170));

    // When the pawn stops, the head can recover over several frames without
    // introducing any movement at the camera.
    for (int forward = 146; forward >= 120; --forward) {
        center[0] = static_cast<float>(forward);
        center[1] = 208; center[2] = 166;
        CHECK(bob.stabilize(center, root, 0, false, .016f));
        CHECK(near(center[0], 120) && near(center[1], 204) && near(center[2], 170));
    }

    // Pawn yaw and elevation still move the view.
    root[0] = 125; root[1] = 210; root[2] = 16;
    CHECK(bob.stabilize(center, root, 1.57079632679f, false, .016f));
    CHECK(near(center[0], 121) && near(center[1], 218) && near(center[2], 186));
    // A downhill step and interruption cannot teach the anchor a low pose.
    bob.interrupt();
    root[2] = -20;
    center[2] = 105;
    CHECK(bob.stabilize(center, root, 1.57079632679f, false, .016f));
    CHECK(near(center[2], 150));

    // Rebase the same sample after a 180-degree turn and downhill step.
    float torso[3];
    root[0] += 18; root[2] -= 12;
    akvr::body::place_body_offset(torso, root, bob.local_offset(), 3.14159265359f);
    CHECK(bob.stabilize(center, root, 3.14159265359f, false, .016f));
    CHECK(near(torso[0], 135) && near(torso[1], 206) && near(torso[2], 138));
    CHECK(near(torso[0], center[0]) && near(torso[1], center[1]) && near(torso[2], center[2]));

    // Blend toward the animated head while withholding the standing torso
    // anchor. The low pose follows the current head and cannot replace the seed.
    for (int i = 0; i < 3; ++i) {
        center[0] = 165; center[1] = 224; center[2] = 78;
        CHECK(!bob.stabilize(center, root, 3.14159265359f, true, .075f, true));
        CHECK(near(center[0], i == 0 ? 150 : 165) && near(center[2], i == 0 ? 108 : 78));
    }
    center[2] = 88;
    CHECK(!bob.stabilize(center, root, 3.14159265359f, false, .075f));
    CHECK(near(center[2], 113));
    CHECK(bob.stabilize(center, root, 3.14159265359f, false, .075f));
    CHECK(near(center[0], 135) && near(center[1], 206) && near(center[2], 138));

    // A new rig must wait for a settled pose before capturing its offset.
    bob.reset();
    center[2] = 78;
    for (int i = 0; i < 3; ++i) CHECK(!bob.stabilize(center, root, 0, true, .1f, true));
    CHECK(near(center[2], 78));
    center[0] = 130; center[1] = 214; center[2] = 181;
    CHECK(!bob.stabilize(center, root, 0, false, .1f));
    CHECK(!bob.stabilize(center, root, 0, true, .1f));
    CHECK(bob.stabilize(center, root, 0, true, .1f));
    CHECK(near(center[0], 130) && near(center[1], 214) && near(center[2], 181));

    // When groundZ is supplied, UE3's instantaneous crouch capsule drop on
    // pawn root Z must not teleport the blended camera Z on frame 1 of crouch.
    bob.reset();
    float groundRoot[3] = {100, 200, 86};
    float groundZ = 0;
    float crouchCenter[3] = {108, 204, 170};
    CHECK(!bob.stabilize(crouchCenter, groundRoot, 0, true, .1f, false, groundZ));
    CHECK(bob.stabilize(crouchCenter, groundRoot, 0, true, .1f, false, groundZ));
    // First frame of crouch: capsule root drops 30 UU instantly, while groundZ
    // and the animated head stay near standing height.
    groundRoot[2] = 56;
    crouchCenter[2] = 168;
    CHECK(!bob.stabilize(crouchCenter, groundRoot, 0, true, .016f, true, groundZ));
    // Must stay smoothly between 168 and 170 (no 30-unit jump down to ~140).
    CHECK(crouchCenter[2] >= 167.9f && crouchCenter[2] <= 170.1f);

    // A shallow step affects the camera and its published torso anchor
    // together. Cuts and low-pose transitions discard the correction.
    bob.reset();
    float stepRoot[3] = {0, 0, 80};
    float stepCenter[3] = {0, 0, 160};
    CHECK(!bob.stabilize(stepCenter, stepRoot, 0, true, .1f, false, 0, true));
    CHECK(bob.stabilize(stepCenter, stepRoot, 0, true, .1f, false, 0, true));
    stepRoot[2] -= 16;
    CHECK(bob.stabilize(stepCenter, stepRoot, 0, false, .016f, false, -16, true));
    CHECK(stepCenter[2] > 155 && stepCenter[2] < 160);
    CHECK(near(stepCenter[2], 144 + bob.step_offset()));
    for (int i = 0; i < 25; ++i)
        CHECK(bob.stabilize(stepCenter, stepRoot, 0, false, .016f, false, -16, true));
    CHECK(std::fabs(stepCenter[2] - 144) < .05f);
    stepRoot[2] += 16;
    CHECK(bob.stabilize(stepCenter, stepRoot, 0, false, .016f, false, 0, true));
    CHECK(stepCenter[2] > 144 && stepCenter[2] < 149);
    CHECK(near(stepCenter[2], 160 + bob.step_offset()));
    stepRoot[2] -= 55;
    CHECK(bob.stabilize(stepCenter, stepRoot, 0, false, .016f, false, -55, true));
    CHECK(near(stepCenter[2], 105) && near(bob.step_offset(), 0.f));
    CHECK(!bob.stabilize(stepCenter, stepRoot, 0, false, .016f, true, -55, true));
    CHECK(near(bob.step_offset(), 0.f));

    // Grounded crouch stabilization eliminates crouch-walking head bob once settled.
    bob.reset();
    float cRoot[3] = {100, 200, 86};
    float cCenter[3] = {108, 204, 170};
    CHECK(!bob.stabilize(cCenter, cRoot, 0, true, .1f, false, 0, true, false));
    CHECK(bob.stabilize(cCenter, cRoot, 0, true, .1f, false, 0, true, false));
    // Transition into crouch over 0.15s, then ramp crouch anchor over 0.10s.
    cRoot[2] = 56;
    for (int i = 0; i < 6; ++i) {
        cCenter[0] = 108; cCenter[1] = 204; cCenter[2] = 115;
        CHECK(!bob.stabilize(cCenter, cRoot, 0, true, .05f, true, 0, true, true));
    }
    // Now walk while crouched: animated head bobs +/-8 UU, stabilized eye stays steady.
    cRoot[0] += 20;
    cCenter[0] = 136; cCenter[1] = 212; cCenter[2] = 123;
    CHECK(!bob.stabilize(cCenter, cRoot, 0, false, .016f, true, 0, true, true));
    CHECK(near(cCenter[0], 128) && near(cCenter[1], 204) && near(cCenter[2], 115));

    // CrouchOffsetBlender ramps smoothly between standing (0) and crouched (1).
    akvr::body::CrouchOffsetBlender crouchBlend;
    CHECK(near(crouchBlend.step(false, .016f), 0.f));
    float mid = crouchBlend.step(true, .09f);
    CHECK(near(mid, .5f));
    CHECK(near(crouchBlend.step(true, .09f), 1.f));
    CHECK(near(crouchBlend.step(false, .09f), .5f));
    crouchBlend.reset();
    CHECK(near(crouchBlend.step(false, .016f), 0.f));

    std::puts("PASS locomotion head bob: stable sprint stop, pawn translation and yaw, ground-Z crouch, and reset");
}
