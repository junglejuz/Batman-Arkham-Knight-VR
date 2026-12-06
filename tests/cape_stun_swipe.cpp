#include "../src/input/cape_stun_swipe.h"
#include <cstdlib>
#include <iostream>

using namespace akvr::input;

static void expect(int actual, int expected, const char* name)
{
    if (actual == expected) return;
    std::cerr << name << ": expected " << expected << ", got " << actual << '\n';
    std::exit(1);
}

struct Replay {
    CapeStunSwipe swipe;
    InputSnapshot input;
    XrSpaceLocation head{XR_TYPE_SPACE_LOCATION};
    bool eligible = true;
    float velocity = 0.f;
    uint64_t interruption = 0;
    static constexpr auto positionTracked = XR_SPACE_LOCATION_POSITION_VALID_BIT |
                                           XR_SPACE_LOCATION_POSITION_TRACKED_BIT;

    Replay() {
        input.ready = input.focused = true;
        input.baseSpace = reinterpret_cast<XrSpace>(1);
        head.pose.orientation.w = 1;
        head.locationFlags = positionTracked | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
                             XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        for (auto& hand : input.hands) {
            hand.trigger.active = hand.grip.active = true;
            hand.grip.flags = positionTracked;
        }
        input.hands[0].grip.value.position = {-.24f, -.32f, -.30f};
        input.hands[1].grip.value.position = {.24f, -.32f, -.30f};
    }

    int frame(int ms = 40) {
        input.time += XrTime(ms) * 1'000'000;
        return swipe.update(input, head, eligible, interruption, &velocity);
    }

    void start(unsigned side) {
        frame();
        input.hands[side].trigger.value = .7f;
        expect(frame(), 0, "press alone");
    }
};

int main()
{
    for (unsigned side = 0; side < 2; ++side) {
        Replay replay;
        replay.start(side);
        for (int i = 0; i < 25; ++i) expect(replay.frame(), 0, "wait with trigger held");
        auto& position = replay.input.hands[side].grip.value.position;
        position.x = 0;
        expect(replay.frame(), 0, "sub-threshold displacement");
        position.x = side == 0 ? .10f : -.10f;
        expect(replay.frame(), side == 0 ? 1 : -1, "mirrored swipe");
        expect(replay.velocity >= 1.2f, true, "observed stroke speed");
        position.x *= -3;
        expect(replay.frame(), 0, "held trigger");
    }
    {
        Replay replay;
        replay.start(0);
        auto& position = replay.input.hands[0].grip.value.position;
        for (int i = 0; i < 8; ++i) {
            position.x += .035f;
            expect(replay.frame(), 0, "slow reach");
        }
    }
    {
        Replay replay;
        replay.start(0);
        auto& position = replay.input.hands[0].grip.value.position;
        position.z -= .25f;
        expect(replay.frame(), 0, "forward punch");
        position.x += .30f;
        expect(replay.frame(), 0, "forward-dominant stroke");
    }
    {
        Replay replay;
        replay.start(0);
        replay.input.hands[0].grip.value.position = {.02f, -.32f, -.09f};
        expect(replay.frame(), 0, "fast swipe outside front chest depth");
        expect(replay.velocity == 0.f, true, "rejected swipe has no velocity");
    }
    {
        Replay replay;
        replay.start(0);
        replay.head.pose.orientation = {0, .6f, 0, .8f};
        expect(replay.frame(), 0, "head turn without hand movement");
        replay.input.hands[0].grip.flags = 0;
        expect(replay.frame(), 0, "tracking loss");
        replay.input.hands[0].grip.flags = Replay::positionTracked;
        replay.input.hands[0].grip.value.position.x += .30f;
        expect(replay.frame(), 0, "reacquisition while held");
    }
    for (int mode = 0; mode < 3; ++mode) {
        Replay replay;
        replay.start(0);
        if (mode == 0) ++replay.interruption;
        if (mode == 1) replay.eligible = false;
        if (mode == 2) replay.input.baseSpace = reinterpret_cast<XrSpace>(2);
        replay.input.hands[0].grip.value.position.x += .30f;
        expect(replay.frame(), 0, "interrupted stroke");
    }
    {
        Replay replay;
        replay.frame();
        for (auto& hand : replay.input.hands) hand.trigger.value = .7f;
        replay.frame();
        for (auto& hand : replay.input.hands) hand.grip.value.position.x *= -.3f;
        expect(replay.frame(), 1, "simultaneous stroke emits once");
        expect(replay.frame(), 0, "second candidate discarded");
    }
}
