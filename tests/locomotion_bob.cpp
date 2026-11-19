#include "../src/input/locomotion_bob.h"

#include <cstdio>
#include <cstdlib>

void expect(bool result, int line) {
    if (result) return;
    std::fprintf(stderr, "locomotion bob check failed at line %d\n", line);
    std::exit(1);
}

#define CHECK(result) expect((result), __LINE__)

bool near(float a, float b) { return std::fabs(a - b) < 0.001f; }

int main() {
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
    std::puts("PASS locomotion head bob: stable sprint stop, pawn translation and yaw, and reset");
}
