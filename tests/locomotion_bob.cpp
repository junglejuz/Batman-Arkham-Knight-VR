#include "../src/input/locomotion_bob.h"

#include <cstdio>
#include <cstdlib>
#include <limits>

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
    CHECK(!bob.stabilize(center, root, 0, 81, 0.016f));
    CHECK(near(center[2], 170));

    center[2] = 180;
    CHECK(bob.stabilize(center, root, 0, 100, 0.075f));
    CHECK(near(center[2], 175));
    center[2] = 160;
    CHECK(bob.stabilize(center, root, 0, 36, 0.075f));
    CHECK(near(center[2], 170));

    // The pawn climbed and turned. Animation adds sway on every axis.
    root[0] = 125; root[1] = 210; root[2] = 16;
    center[0] = 126; center[1] = 221; center[2] = 193;
    constexpr float quarterTurn = 1.57079632679f;
    CHECK(bob.stabilize(center, root, quarterTurn, 400, 0.016f));
    CHECK(near(center[0], 121) && near(center[1], 218) && near(center[2], 186));

    center[2] = 194;
    CHECK(bob.stabilize(center, root, quarterTurn, 25, 0.075f));
    CHECK(near(center[2], 190));
    center[2] = 195;
    CHECK(!bob.stabilize(center, root, quarterTurn, 36, 0.075f));
    CHECK(near(center[2], 195));

    // A camera/actor change or loss of eligibility discards the last anchor.
    bob.reset();
    center[2] = 184;
    CHECK(bob.stabilize(center, root, 0, 400, 0.15f));
    CHECK(near(center[2], 184));
    center[2] = 179;
    CHECK(!bob.stabilize(center, root, 0, std::numeric_limits<float>::quiet_NaN(), 0.016f));
    CHECK(near(center[2], 179));
    center[2] = 181;
    CHECK(bob.stabilize(center, root, 0, 400, 0.15f));
    CHECK(near(center[2], 181));
    center[2] = 178;
    CHECK(!bob.stabilize(center, root, 0, 400, 0.6f));
    CHECK(near(center[2], 178));
    center[2] = 180;
    CHECK(bob.stabilize(center, root, 0, 400, 0.15f));
    CHECK(near(center[2], 178));
    const float head[3] = {center[0], center[1] + 30, center[2] + 8};
    float eye[3] = {center[0], center[1] + 25, center[2]};
    bob.clear_cowl(eye, center, head, quarterTurn, 1, 25, 0.016f);
    CHECK(near(eye[0], center[0]) && near(eye[1], head[1] + 18) && near(eye[2], center[2]));
    eye[1] = center[1] + 25;
    eye[2] = head[2] - 45;
    bob.clear_cowl(eye, center, head, quarterTurn, 1, 25, 0.016f);
    CHECK(near(eye[1], center[1] + 25) && near(eye[2], head[2] - 45));
    eye[2] = center[2];
    eye[1] = center[1] + 25;
    bob.clear_cowl(eye, center, center, quarterTurn, 1, 25, 0.1f);
    CHECK(near(eye[1], head[1] + 18));
    bob.reset();
    eye[1] = center[1] + 25;
    bob.clear_cowl(eye, center, head, quarterTurn, 1, 25, 0.016f);
    CHECK(near(eye[1], center[1] + 25));
    std::puts("PASS locomotion head bob: stable stride, pawn translation and yaw, hysteresis, blends and reset");
}
