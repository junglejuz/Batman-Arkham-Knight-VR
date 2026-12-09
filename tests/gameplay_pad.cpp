#include "../src/input/gameplay_pad.h"
#include <thread>
#include <limits>
#include <cstdio>
#include <cstdlib>

void require(bool value,int line) { if(!value) { fprintf(stderr,"gameplay pad line %d\n",line); exit(1); } }
#define CHECK(x) require((x),__LINE__)
bool neutral(const XINPUT_STATE& state) { const XINPUT_GAMEPAD empty{}; return !memcmp(&empty,&state.Gamepad,sizeof(empty)); }

using namespace akvr::input;

struct CapeReplay {
    GameplayPad pad{true};
    InputSnapshot input{};
    CapeFrame frame{};
    uint64_t tick = 1000;

    CapeReplay() {
        input.ready = input.focused = true;
        constexpr auto position = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
        frame.pawn = 1;
        frame.mode = CapePawnMode::CanGlide;
        frame.head.pose.orientation.w = 1;
        frame.head.locationFlags = position | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
            XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        for (auto& hand : input.hands) {
            hand.grip.active = true;
            hand.grip.flags = position;
            hand.squeeze.active = true;
            hand.trigger.active = true;
        }
        chest();
    }

    void grips(bool left, bool right) {
        input.hands[0].squeeze.value = left ? .8f : 0.f;
        input.hands[1].squeeze.value = right ? .8f : 0.f;
    }

    void triggers(bool left, bool right) {
        input.hands[0].trigger.value = left ? .8f : 0.f;
        input.hands[1].trigger.value = right ? .8f : 0.f;
    }

    void lowered() {
        input.hands[0].grip.value.position = {-.40f, -.72f, -.10f};
        input.hands[1].grip.value.position = {.40f, -.72f, -.10f};
    }

    void chest() {
        input.hands[0].grip.value.position = {-.12f, -.35f, -.26f};
        input.hands[1].grip.value.position = {.12f, -.35f, -.26f};
    }

    void spread(float shift = 0) {
        input.hands[0].grip.value.position = {-.45f + shift, -.28f, -.10f};
        input.hands[1].grip.value.position = {.45f + shift, -.28f, -.10f};
    }

    XINPUT_GAMEPAD step(uint64_t ms = 0, bool cockpit = false, bool menu = false, bool gameplayOnFoot = false) {
        tick += ms;
        pad.publish(input, tick, false, false, 0, 0, cockpit, 0, false, cockpit, .5f, 0, false, frame, 0, 0, 0,
            menu, false, false, false, false, gameplayOnFoot);
        XINPUT_STATE result{};
        CHECK(pad.read(0, &result, tick) == ERROR_SUCCESS);
        return result.Gamepad;
    }
};

void test_on_foot_controls() {
    CapeReplay replay;
    replay.frame.grounded = true;
    replay.frame.mode = CapePawnMode::CanPrepare;
    auto& right = replay.input.hands[1];
    right.stickClick.active = true;
    right.trigger = {1.f, true};
    CHECK(replay.step().bRightTrigger == 0);
    CHECK(replay.pad.prompt_button(PromptAction::Crouch, replay.tick) == XINPUT_GAMEPAD_RIGHT_THUMB);
    right.stickClick.value = true;
    auto state = replay.step(10);
    CHECK(state.bRightTrigger == 255 && !(state.wButtons & XINPUT_GAMEPAD_RIGHT_THUMB));
    CHECK(replay.step(10).bRightTrigger == 255);
    right.stickClick.value = false;
    CHECK(replay.step(10).bRightTrigger == 255);
    right.stickClick.value = true;
    CHECK(replay.step(10).bRightTrigger == 0);
    replay.input.hands[0].trigger = {1.f, true};
    CHECK(replay.step(10).bRightTrigger == 255);
    replay.input.hands[0].trigger = {};
    replay.frame.grounded = false;
    CHECK(replay.step(10).bRightTrigger == 255);
    replay.frame.grounded = true;
    replay.step(10, false, true);
    CHECK(replay.step(10).bRightTrigger == 0);
    right.stickClick.value = false;

    // A held grip emits a single short pulse, and either side can start it.
    right.grip.value.position = {.20f, -.02f, -.06f};
    replay.input.hands[0].grip.value.position = {-.20f, -.02f, -.06f};
    CHECK(!(replay.step(10).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    replay.grips(false, true);
    CHECK(replay.step(10).wButtons & XINPUT_GAMEPAD_DPAD_UP);
    CHECK(!(replay.step(70).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    CHECK(!(replay.step(100).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    replay.grips(true, true);
    CHECK(!(replay.step(100).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    replay.grips(false, true);
    replay.step(100);
    replay.grips(true, true);
    CHECK(replay.step(10).wButtons & XINPUT_GAMEPAD_DPAD_UP);
    replay.input.focused = false;
    CHECK(!(replay.step(10).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    replay.input.focused = true;
    CHECK(!(replay.step(10).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    replay.chest();
    replay.grips(false, false);
    replay.step(10);
    replay.grips(true, true);
    CHECK(!(replay.step(10).wButtons & XINPUT_GAMEPAD_DPAD_UP));
    replay.frame = {};
    CHECK(replay.step(10, true).bRightTrigger == 255);
}

void test_forearm_batmobile_button() {
    CapeReplay replay;
    replay.pad.request_batmobile(replay.tick);
    CHECK(replay.step().wButtons == XINPUT_GAMEPAD_LEFT_SHOULDER);
    CHECK(replay.step(114).wButtons == XINPUT_GAMEPAD_LEFT_SHOULDER);
    CHECK(replay.step(1).wButtons == 0);
    replay.pad.request_batmobile(replay.tick);
    CHECK(replay.step(1, false, true).wButtons == 0);
    replay.pad.suspend();
    CHECK(replay.step(1).wButtons == 0);
}

void test_prompt_bindings() {
    CapeReplay replay;
    replay.input.hands[1].primary.active = true;
    replay.input.hands[0].primary.active = true;
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == 0);
    CHECK(replay.step().wButtons == 0);
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == XINPUT_GAMEPAD_A);
    CHECK(replay.pad.prompt_button(PromptAction::CallBatmobile, replay.tick) == XINPUT_GAMEPAD_X);
    replay.input.hands[1].primary.value = true;
    replay.input.hands[0].primary.value = true;
    CHECK(replay.step().wButtons == (XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_RIGHT_SHOULDER | XINPUT_GAMEPAD_LEFT_SHOULDER));
    CHECK(replay.pad.prompt_button(PromptAction::CallBatmobile, replay.tick + 251) == 0);
    replay.step(1, true);
    CHECK(replay.pad.prompt_button(PromptAction::CallBatmobile, replay.tick) == 0);
    replay.step(1, false, true);
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == 0);
    CHECK(replay.pad.prompt_button(PromptAction::CallBatmobile, replay.tick) == 0);
    replay.input.hands[0].primary = {};
    replay.step(1);
    CHECK(replay.pad.prompt_button(PromptAction::CallBatmobile, replay.tick) == 0);
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == XINPUT_GAMEPAD_A);
    replay.pad.enable(false);
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == 0);
    replay.pad.enable(true);
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == 0);
    replay.input.focused = false;
    replay.step(1);
    CHECK(replay.pad.prompt_button(PromptAction::Grapnel, replay.tick) == 0);
}

void test_batmobile_tap_and_hold() {
    CapeReplay replay;
    replay.frame.mode = CapePawnMode::OnFoot;
    auto& x = replay.input.hands[0].primary;
    x = {false, true};
    const auto held = [&] { return replay.pad.poll_batmobile_hold(replay.tick); };
    const auto call = [&](uint64_t advance) {
        return (replay.step(advance).wButtons & XINPUT_GAMEPAD_LEFT_SHOULDER) != 0;
    };
    CHECK(!held());
    CHECK(!call(10));
    x.value = true;
    CHECK(!call(10));
    CHECK(!held());
    CHECK(!call(200));
    CHECK(!held());
    x.value = false;
    CHECK(call(200));
    CHECK(!held());
    CHECK(!call(100));
    x.value = true;
    CHECK(!call(10));
    CHECK(!held());
    CHECK(!call(200));
    CHECK(!held());
    CHECK(!call(200));
    CHECK(!held());
    CHECK(!call(100));
    CHECK(held());
    CHECK(!held());
    x.value = false;
    CHECK(!call(10));
    CHECK(!held());
    x.value = true;
    CHECK(!call(10));
    replay.pad.suspend();
    CHECK(!call(200));
    CHECK(!held());
    x.value = false;
    CHECK(!call(10));
}

void test_batmobile_hold_without_cape_sample() {
    CapeReplay replay;
    replay.frame = {};
    auto& x = replay.input.hands[0].primary;
    x = {false, true};
    CHECK(!replay.pad.poll_batmobile_hold(replay.tick));
    replay.step(10, false, false, true);
    x.value = true;
    CHECK(replay.step(10, false, false, true).wButtons == 0);
    for (int i = 0; i < 4; ++i) {
        replay.step(100, false, false, true);
        CHECK(!replay.pad.poll_batmobile_hold(replay.tick));
    }
    replay.step(100, false, false, true);
    CHECK(replay.pad.poll_batmobile_hold(replay.tick));
    CHECK(!replay.pad.poll_batmobile_hold(replay.tick));
}

void test_batarang_cycle_trigger_reservation() {
    CapeReplay replay;
    replay.frame.mode = CapePawnMode::OnFoot;
    auto& trigger = replay.input.hands[0].trigger;
    replay.step();
    CHECK(!replay.pad.take_gadget_cycle_trigger(0, replay.tick));
    trigger.value = .3f;
    CHECK(replay.step(10).bLeftTrigger == 0);
    trigger.value = .8f;
    CHECK(replay.step(10).bLeftTrigger == 0);
    CHECK(replay.pad.take_gadget_cycle_trigger(0, replay.tick));
    CHECK(replay.step(150).bLeftTrigger == 0);
    trigger.value = 0;
    CHECK(replay.step(10).bLeftTrigger == 0);
    trigger.value = .8f;
    CHECK(replay.step(10).bLeftTrigger > 0);
}

void test_smoke_swing_fire() {
    CapeReplay replay;
    replay.frame.mode = CapePawnMode::OnFoot;
    replay.pad.set_gadget_hand(1, replay.tick, true);
    CHECK(replay.step().bLeftTrigger == 0);
    replay.pad.set_gadget_hand(1, replay.tick, true, true);
    CHECK(replay.step().bLeftTrigger > 0);
    auto held = replay.step(160);
    CHECK(held.bLeftTrigger > 0 && held.bRightTrigger == 0);
    replay.pad.set_gadget_hand(1, replay.tick, true, true);
    held = replay.step(140);
    CHECK(held.bLeftTrigger > 0 && held.bRightTrigger == 0);
    replay.pad.set_gadget_hand(1, replay.tick, true);
    replay.pad.request_throw_fire(replay.tick);
    CHECK(replay.step(139).bRightTrigger == 0);
    CHECK(replay.step(1).bRightTrigger > 0);
    replay.pad.set_gadget_hand(1, replay.tick, true);
    CHECK(replay.step(150).bRightTrigger == 0);
    replay.pad.set_gadget_hand(1, replay.tick, true);
    CHECK(replay.step(91).bRightTrigger == 0);
}

void test_holster_aim_on_draw() {
    CapeReplay replay;
    replay.frame.mode = CapePawnMode::OnFoot;
    auto& trigger = replay.input.hands[0].trigger;
    trigger = {.85f, true};
    replay.pad.set_gadget_hand(0, replay.tick, false, true);
    auto drawn = replay.step();
    CHECK(drawn.bLeftTrigger > 0 && drawn.bRightTrigger == 0);
    drawn = replay.step(160);
    CHECK(drawn.bLeftTrigger > 0 && drawn.bRightTrigger == 0);
    trigger.value = 0;
    replay.pad.set_gadget_hand(0, replay.tick, false, true);
    drawn = replay.step(10);
    CHECK(drawn.bLeftTrigger > 0 && drawn.bRightTrigger == 0);
    trigger.value = .85f;
    CHECK(replay.step(10).bRightTrigger > 0);
    trigger.value = 0;
    replay.pad.set_gadget_hand(-1, replay.tick);
    CHECK(replay.step(10).bLeftTrigger == 0);
}

void test_cape_glide() {
    // Right A keeps the game's A action and adds grapple on RB.
    constexpr WORD grapple = XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_RIGHT_SHOULDER;
    constexpr WORD glide = XINPUT_GAMEPAD_A;
    constexpr WORD batmobile = XINPUT_GAMEPAD_LEFT_SHOULDER;
    constexpr WORD punch = XINPUT_GAMEPAD_X;

    CapeReplay ground;
    ground.frame.mode = CapePawnMode::OnFoot;
    ground.grips(true, true);
    ground.input.hands[1].primary = {true, true};   // grapple is on right A, not right grip
    CHECK(ground.step().wButtons == grapple);
    ground.input.hands[0].primary = {true, true};
    CHECK(ground.step(10).wButtons == (grapple | batmobile));
    ground.input.hands[1].primary.value = false;
    ground.frame = {};
    CHECK(ground.step(10, true).wButtons == 0);
    ground.input.hands[0].primary.value = false;
    ground.grips(false, false);
    ground.step(10, true);
    ground.input.hands[0].primary.value = true;
    ground.grips(true, true);
    const auto cockpit = ground.step(10, true);
    CHECK(cockpit.wButtons == punch && cockpit.sThumbLX == 16384);

    CapeReplay solo;
    solo.grips(false, true);
    CHECK(solo.step().wButtons == 0);
    CHECK(solo.step(99).wButtons == 0);
    solo.input.hands[1].primary = {true, true};
    CHECK(solo.step(1).wButtons == grapple);
    CHECK(solo.step(70).wButtons == grapple);
    solo.input.hands[1].primary.value = false;
    solo.grips(false, false);
    CHECK(solo.step(1).wButtons == 0);

    CapeReplay tap;
    tap.grips(false, true);
    CHECK(tap.step().wButtons == 0);
    tap.grips(false, false);
    CHECK(tap.step(20).wButtons == 0);
    tap.input.hands[1].primary = {true, true};
    CHECK(tap.step(80).wButtons == grapple);
    CHECK(tap.step(64).wButtons == grapple);
    tap.input.hands[1].primary.value = false;
    CHECK(tap.step(1).wButtons == 0);
    tap.input.hands[1].primary.value = true;
    CHECK(tap.step(1).wButtons == grapple);

    // Grips alone never trigger glide; both triggers + raised arms do.
    CapeReplay gripsOnly;
    gripsOnly.spread();
    gripsOnly.grips(true, true);
    CHECK(gripsOnly.step().wButtons == 0);

    // Mid-air and perch launches accept both triggers at a relaxed hand height.
    CapeReplay armsDown;
    armsDown.lowered();
    armsDown.triggers(true, true);
    CHECK(armsDown.step().wButtons == glide);
    armsDown.chest(); // span 0.24 < 0.35
    CHECK(armsDown.step(10).wButtons == glide);

    // Only one trigger held does not trigger glide even with arms raised.
    CapeReplay singleTrigger;
    singleTrigger.spread();
    singleTrigger.triggers(false, true);
    CHECK(singleTrigger.step().wButtons == 0);
    singleTrigger.triggers(true, false);
    CHECK(singleTrigger.step(10).wButtons == 0);

    // Raising arms and holding both triggers immediately starts glide when CanGlide,
    // and suppresses LT/RT so triggers cannot cause dive bomb or gadget aim.
    for (const auto initial : {CapePawnMode::CanGlide, CapePawnMode::CanPrepare, CapePawnMode::Gliding,
                               CapePawnMode::EdgeLaunch}) {
        const bool groundGrab = initial != CapePawnMode::CanGlide;
        CapeReplay glideTest;
        if (groundGrab)
            glideTest.frame.mode = CapePawnMode::CanPrepare;
        glideTest.lowered();
        glideTest.triggers(true, true);
        CHECK(glideTest.step().wButtons == (groundGrab ? 0 : glide));
        // Ground preparation still requires the spread pose.
        glideTest.input.hands[0].grip.value.position.y = -.05f;
        CHECK(glideTest.step(10).wButtons == (groundGrab ? 0 : glide));
        // Raising both arms enters Ready on ground or Starting (holding A) in air.
        glideTest.input.hands[1].grip.value.position.y = -.05f;
        const auto armed = glideTest.step(10);
        CHECK(armed.wButtons == (groundGrab ? 0 : glide));
        CHECK(armed.bLeftTrigger == 0 && armed.bRightTrigger == 0);
        if (groundGrab) {
            CHECK(glideTest.pad.cape_phase() == CapeGlide::Phase::Ready);
            if (initial == CapePawnMode::EdgeLaunch) {
                glideTest.frame.mode = CapePawnMode::EdgeLaunch;
                glideTest.input.hands[0].stick = {{0, 0}, true};
                const auto edge = glideTest.step(10);
                CHECK(edge.wButtons == 0 && edge.sThumbLY == 32767);
                glideTest.input.hands[0].stick.value.y = -.8f;
                CHECK(glideTest.step(10).sThumbLY < 0);
                glideTest.input.hands[0].stick.value.y = 0;
            }
            glideTest.frame.mode = initial == CapePawnMode::Gliding ? initial : CapePawnMode::CanGlide;
            const auto flight = glideTest.step(10);
            CHECK(flight.wButtons == glide && flight.sThumbLY == 0);
            CHECK(flight.bLeftTrigger == 0 && flight.bRightTrigger == 0);
        }
        glideTest.frame.mode = CapePawnMode::Gliding;
        const auto flying = glideTest.step(15);
        CHECK(flying.wButtons == glide && flying.bLeftTrigger == 0 && flying.bRightTrigger == 0);
        // Landing stops gliding cleanly.
        glideTest.frame.mode = CapePawnMode::CanPrepare;
        CHECK(glideTest.step(15).wButtons == 0);
    }

    // While gliding: arms preserved regardless of head orientation, right stick rotates (drives sThumbLX),
    // left stick Y still pitches (sThumbLY), and breaking the pose stops gliding.
    for (int interruption = 0; interruption < 9; ++interruption) {
        CapeReplay flight;
        flight.spread();
        flight.input.hands[0].grip.value.position.y = -.04f;
        flight.input.hands[1].grip.value.position.y = -.04f;
        flight.triggers(true, true);
        flight.input.hands[0].stick = {{0.f, -.6f}, true};
        flight.input.hands[1].stick = {{.5f, .45f}, true};
        auto state = flight.step(10);
        CHECK(state.wButtons == glide && state.bLeftTrigger == 0 && state.bRightTrigger == 0);
        flight.frame.mode = CapePawnMode::Gliding;
        // Turning head 90 degrees keeps the pose valid; right stick X steers glide yaw on sThumbLX
        // while keeping sThumbRX/sThumbRY zeroed so the camera does not orbit.
        flight.frame.head.pose.orientation = {0, .7071068f, 0, .7071068f};
        state = flight.step(15);
        CHECK(state.wButtons == glide && state.bLeftTrigger == 0 && state.bRightTrigger == 0);
        CHECK(state.sThumbLX == 16384 && state.sThumbLY == -19661);
        CHECK(state.sThumbRX == 0 && state.sThumbRY == 0);
        flight.input.hands[1].stick = {{-.75f, 0.f}, true};
        state = flight.step(15);
        CHECK(state.wButtons == glide && state.sThumbLX == -24576 && state.sThumbRX == 0);
        // Extended arms angled slightly downward smoothly pitch glide downward (without Dive Bomb).
        flight.input.hands[0].stick = {{0.f, 0.f}, true};
        flight.input.hands[0].grip.value.position.y = -.04f;
        flight.input.hands[1].grip.value.position.y = -.04f;
        CHECK(flight.step(10).sThumbLY == 0);
        flight.input.hands[0].grip.value.position.y = -.16f;
        flight.input.hands[1].grip.value.position.y = -.16f;
        const auto mildDown = flight.step(10);
        CHECK(mildDown.wButtons == glide && mildDown.bRightTrigger == 0 && mildDown.sThumbLY > 16000);
        flight.input.hands[0].grip.value.position.y = -.30f;
        flight.input.hands[1].grip.value.position.y = -.30f;
        const auto steepDown = flight.step(10);
        CHECK(steepDown.wButtons == glide && steepDown.bRightTrigger == 0 && steepDown.sThumbLY > mildDown.sThumbLY);
        // Raising arms back up from downward glide triggers level-out pull-up, then settles to 0.
        flight.input.hands[0].grip.value.position.y = -.02f;
        flight.input.hands[1].grip.value.position.y = -.02f;
        CHECK(flight.step(10).sThumbLY < -20000);
        // After 400 ms level-out pulse expires, returns to steady level glide (0).
        for (int k = 0; k < 5; ++k) flight.step(100);
        CHECK(flight.step(10).sThumbLY == 0);
        // Raising arms high pulls nose upward continuously.
        flight.input.hands[0].grip.value.position.y = .12f;
        flight.input.hands[1].grip.value.position.y = .12f;
        CHECK(flight.step(10).sThumbLY < -18000);
        flight.spread();
        flight.input.hands[0].grip.value.position.y = -.02f;
        flight.input.hands[1].grip.value.position.y = -.02f;
        switch (interruption) {
        case 0: flight.triggers(false, true); break;
        case 1:
            flight.input.hands[0].grip.value.position.y = -.40f;
            flight.input.hands[1].grip.value.position.y = -.40f;
            break; // lowered arms -> dive bomb
        case 2: flight.frame.mode = CapePawnMode::OnFoot; break;
        case 3: flight.input.hands[0].grip.flags = 0; break;
        case 4: flight.frame = {}; break;
        case 5: flight.pad.suspend(); break;
        case 6: flight.input.focused = false; break;
        case 7: flight.triggers(false, false); break;
        case 8:
            flight.input.hands[0].grip.value.position = {-.16f, -.20f, -.10f};
            flight.input.hands[1].grip.value.position = { .16f, -.20f, -.10f};
            break; // hands tucked in (span 0.32 <= 0.42) -> dive bomb
        }
        if (interruption == 1 || interruption == 8) {
            const auto diving = flight.step(10);
            CHECK(diving.wButtons == glide && diving.bRightTrigger == 255 && diving.bLeftTrigger == 0);
            CHECK(flight.pad.cape_phase() == CapeGlide::Phase::Diving);
            // Raising arms back up returns cleanly to normal gliding (releases RT) with pull-up swoop.
            flight.spread();
            flight.input.hands[0].grip.value.position.y = -.02f;
            flight.input.hands[1].grip.value.position.y = -.02f;
            const auto resumed = flight.step(10);
            CHECK(resumed.wButtons == glide && resumed.bRightTrigger == 0 && resumed.bLeftTrigger == 0);
            CHECK(resumed.sThumbLY == -32768);
            CHECK(flight.pad.cape_phase() == CapeGlide::Phase::Gliding);
            // Releasing a trigger while diving stops both glide and dive.
            flight.lowered();
            CHECK(flight.step(10).bRightTrigger == 255);
            flight.triggers(false, true);
            const auto stopped = flight.step(10);
            CHECK(stopped.wButtons == 0 && flight.pad.cape_phase() == CapeGlide::Phase::Idle);
            flight.triggers(false, false);
            const auto released = flight.step(10);
            CHECK(released.wButtons == 0 && released.bRightTrigger == 0);
            continue;
        }
        CHECK(flight.step(10).wButtons == 0);
        // Re-raising arms in CanGlide after breaking pose immediately catches glide again (except interrupt cases needing trigger release).
        flight.input.focused = true;
        flight.frame.pawn = 1;
        flight.frame.mode = CapePawnMode::CanGlide;
        flight.frame.head.locationFlags = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT |
            XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        flight.input.hands[0].grip.flags = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
        flight.spread();
        if (interruption == 4 || interruption == 5 || interruption == 6) {
            flight.triggers(false, false);
            CHECK(flight.step(10).wButtons == 0);
        }
        flight.triggers(true, true);
        CHECK(flight.step(10).wButtons == glide);
    }
}

static void check_ladder_movement_lock() {
    LadderMovementLock lock;
    const XINPUT_STATE walking{17, {XINPUT_GAMEPAD_LEFT_THUMB, 23, 42, -12000, 23000, 10000, 3200}};
    auto input = walking;
    lock.observe(true, 1000);
    lock.filter(input, 1000);
    CHECK(input.Gamepad.sThumbLX == 0 && input.Gamepad.sThumbLY == 0);
    CHECK(input.Gamepad.sThumbRX == 10000 && input.Gamepad.sThumbRY == 3200);
    CHECK(input.Gamepad.wButtons == XINPUT_GAMEPAD_LEFT_THUMB);
    CHECK(input.Gamepad.bLeftTrigger == 23 && input.Gamepad.bRightTrigger == 42);
    CHECK(input.dwPacketNumber != walking.dwPacketNumber);
    lock.observe(false, 1010);
    input = walking;
    lock.filter(input, 1010);
    CHECK(input.Gamepad.sThumbLX == -12000 && input.dwPacketNumber == walking.dwPacketNumber);
    lock.observe(true, 1030);
    lock.filter(input, 1281);
    CHECK(input.Gamepad.sThumbLY == 23000 && input.dwPacketNumber == walking.dwPacketNumber);
}

static void check_glide_kick_input() {
    CapeReplay r;
    auto& y = r.input.hands[0].secondary;
    y.active = true;
    r.step();
    r.pad.glide_kick_input(true,r.tick);
    y.value = true;
    CHECK(!(r.step(10).wButtons & XINPUT_GAMEPAD_Y));
    unsigned press = r.pad.glide_kick_input(true,r.tick);
    CHECK((press & 3) == 3 && (press >> 2) != 0);
    CHECK((r.pad.glide_kick_input(true,r.tick) & 3) == 2);
    r.pad.glide_kick_input(false,r.tick);
    CHECK(!(r.step(10).wButtons & XINPUT_GAMEPAD_Y));
    CHECK(r.pad.glide_kick_input(true,r.tick) == ((press & ~3u) | 2u));
    y.value = false; r.step(10);
    y.value = true; r.step(10); y.value = false; r.step(10);
    unsigned tap = r.pad.glide_kick_input(true,r.tick);
    CHECK((tap & 3) == 1 && (tap >> 2) != (press >> 2));
    r.pad.glide_kick_input(false,r.tick);
    y.value = true;
    CHECK(r.step(10).wButtons & XINPUT_GAMEPAD_Y);
    CHECK((r.pad.glide_kick_input(true,r.tick) & 3) == 0);
    CHECK(r.step(10).wButtons & XINPUT_GAMEPAD_Y);
    y.value = false; r.step(10); y.value = true;
    CHECK(r.step(210).wButtons & XINPUT_GAMEPAD_Y);
    CHECK((r.pad.glide_kick_input(true,r.tick) & 3) == 0);
}
int main(int argc, char** argv) {
    check_glide_kick_input();
    if (argc == 2 && std::strcmp(argv[1], "--glide-kick") == 0) return 0;
    if (argc == 2 && std::strcmp(argv[1], "--cape-glide") == 0) {
        test_cape_glide();
        return 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "--ladder-movement") == 0) {
        check_ladder_movement_lock();
        return 0;
    }
    check_ladder_movement_lock();
    if (argc == 2 && std::strcmp(argv[1], "--forearm-batmobile") == 0) {
        test_forearm_batmobile_button();
        return 0;
    }
    using namespace akvr::input;
    {
        CapeReplay replay;
        auto& menu = replay.input.hands[0].menu;
        menu = {true, false};
        CHECK(replay.step().wButtons == 0);
        menu.active = true;
        CHECK(replay.step(10).wButtons == XINPUT_GAMEPAD_START);
        CHECK(replay.step(10, false, true).wButtons == XINPUT_GAMEPAD_START);
        replay.input.focused = false;
        CHECK(replay.step(10).wButtons == 0);
        replay.input.focused = true;
        menu.value = false;
        CHECK(replay.step(10).wButtons == 0);
    }
    {
        GameplayPad grabPad(true);
        InputSnapshot hands{};
        hands.ready = hands.focused = true;
        hands.hands[0].squeeze = hands.hands[1].squeeze = {0.f, true};
        CapeFrame grounded{};
        grounded.pawn = 1;
        grounded.mode = CapePawnMode::OnFoot;
        XINPUT_STATE grabState{};
        auto sample = [&](uint64_t tick, unsigned eligible, unsigned nearby, unsigned tracking) {
            grabPad.publish(hands, tick, false, false, 0, 0, false, 0, false, false, 0,
                0, false, grounded, eligible, nearby, tracking);
            grabPad.read(0, &grabState, tick);
        };
        sample(10, 3, 3, 3);
        hands.hands[1].squeeze.value = .9f;
        sample(11, 3, 3, 3);
        CHECK(grabPad.cape_grab_hands() == 2);
        CHECK(!(grabState.Gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_SHOULDER));
        hands.hands[0].squeeze.value = .9f;
        sample(12, 3, 1, 3);
        CHECK(grabPad.cape_grab_hands() == 3); // grabbed independently, right can leave the pickup zone
        hands.hands[0].squeeze.value = 0.f;
        sample(13, 3, 0, 3);
        CHECK(grabPad.cape_grab_hands() == 2);
        sample(14, 3, 0, 1); // tracking lost with right squeeze still down
        CHECK(grabPad.cape_grab_hands() == 0);
        CHECK(!(grabState.Gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_SHOULDER));
        grabPad.suspend();
        sample(15, 3, 3, 3);
        CHECK(grabPad.cape_grab_hands() == 0);
        CHECK(!(grabState.Gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_SHOULDER));
        hands.hands[1].squeeze.value = 0.f;
        sample(16, 3, 0, 3);
        hands.hands[1].squeeze.value = .9f;
        hands.hands[1].primary = {true, true};   // right A = A + grapple
        sample(17, 0, 0, 3);
        CHECK(grabState.Gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_SHOULDER);
        sample(18, 3, 3, 3);
        CHECK(grabPad.cape_grab_hands() == 0); // entering the zone with a held grip does not catch
    }
    GameplayPad pad; InputSnapshot input{}; XINPUT_STATE state{};
    GameplayPad defaultOn(true); CHECK(defaultOn.enabled());
    defaultOn.read(0,&state,1); CHECK(neutral(state)); // enabled still awaits a fresh sample
    CHECK(!pad.enabled()); pad.enable(true); CHECK(pad.read(0,&state,1)==ERROR_SUCCESS && neutral(state));
    CHECK(pad.read(1,&state,1)==ERROR_DEVICE_NOT_CONNECTED);
    CHECK(pad.read(0,nullptr,1)==ERROR_BAD_ARGUMENTS);
    input.ready=input.focused=true;
    input.hands[0].primary={true,true}; input.hands[1].primary={true,true};
    input.hands[0].secondary={true,true}; input.hands[1].secondary={true,true};
    input.hands[0].stickClick={true,true}; input.hands[1].stickClick={true,true};
    input.hands[0].trigger={1,true}; input.hands[1].trigger={.5f,true};
    input.hands[0].stick={{-1,1},true}; input.hands[1].stick={{.5f,-.5f},true};
    input.hands[0].squeeze={.7f,true}; input.hands[1].squeeze={.7f,true};
    pad.publish(input,100); CHECK(pad.read(0,&state,100)==ERROR_SUCCESS);
    // Right A emits both A and RB; left stick click toggles A (run) and hides L3.
    CHECK(state.Gamepad.wButtons==(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_B|XINPUT_GAMEPAD_X|XINPUT_GAMEPAD_Y|
        XINPUT_GAMEPAD_RIGHT_THUMB|XINPUT_GAMEPAD_LEFT_SHOULDER|XINPUT_GAMEPAD_RIGHT_SHOULDER));
    CHECK(state.Gamepad.bLeftTrigger==255 && state.Gamepad.bRightTrigger==128);
    CHECK(state.Gamepad.sThumbLX==-32768 && state.Gamepad.sThumbLY==32767);
    CHECK(state.Gamepad.sThumbRX==16384 && state.Gamepad.sThumbRY==-16384);
    {
        GameplayPad battlePad(true);
        InputSnapshot battleInput{};
        battleInput.ready = battleInput.focused = true;
        battleInput.hands[0].stick = {{-.5f, .75f}, true};
        battleInput.hands[1].stick = {{.75f, -.5f}, true};
        battleInput.hands[1].primary = {true, true};
        auto readBattle = [&](uint64_t tick, bool cockpit, int eject = 0) {
            battlePad.publish(battleInput, tick, false, false, 0, 0, cockpit, eject, false,
                false, 0, 0, true, {}, 0, 0, 0, false, false, false, true, cockpit);
            XINPUT_STATE result{};
            CHECK(battlePad.read(0, &result, tick) == ERROR_SUCCESS);
            return result.Gamepad;
        };
        const auto cockpit = readBattle(10, true);
        CHECK(cockpit.sThumbLX == -16384 && cockpit.sThumbLY == 24575);
        CHECK(cockpit.sThumbRX == 0 && cockpit.sThumbRY == 0);
        CHECK(cockpit.wButtons == XINPUT_GAMEPAD_A);
        const auto exterior = readBattle(11, false);
        CHECK(exterior.sThumbRX == 24575 && exterior.sThumbRY == -16384);
        CHECK(exterior.wButtons == XINPUT_GAMEPAD_A);
        CHECK(readBattle(12, true, 2).wButtons == 0);
        battleInput.hands[1].primary.value = false;
        CHECK(readBattle(13, true, 1).wButtons == XINPUT_GAMEPAD_A);
    }
    const auto packet=state.dwPacketNumber; pad.publish(input,101); pad.read(0,&state,101); CHECK(state.dwPacketNumber==packet);
    input.hands[0].squeeze.value=.5f; pad.publish(input,102); pad.read(0,&state,102);
    CHECK(state.Gamepad.wButtons&XINPUT_GAMEPAD_LEFT_SHOULDER);
    input.hands[0].squeeze.value=.4f; pad.publish(input,103); pad.read(0,&state,103);
    CHECK(!(state.Gamepad.wButtons&XINPUT_GAMEPAD_LEFT_SHOULDER));
    input.hands[0].squeeze.value=.5f; pad.publish(input,104); pad.read(0,&state,104);
    CHECK(!(state.Gamepad.wButtons&XINPUT_GAMEPAD_LEFT_SHOULDER));
    input.hands[0].trigger.active=false; input.hands[1].stick.active=false;
    input.hands[0].stick.value.x=std::numeric_limits<float>::quiet_NaN();
    pad.publish(input,105); pad.read(0,&state,105);
    CHECK(state.Gamepad.bLeftTrigger==0 && state.Gamepad.sThumbLX==0 && state.Gamepad.sThumbRX==0);
    pad.read(0,&state,356); CHECK(neutral(state)); // stale => neutral, never emulator fallback
    input.focused=false; pad.publish(input,357); pad.read(0,&state,357); CHECK(neutral(state));
    input.focused=true; pad.publish(input,358); pad.suspend(); pad.read(0,&state,358); CHECK(neutral(state));
    pad.publish(input,359); pad.enable(false); pad.read(0,&state,359); CHECK(neutral(state));
    pad.enable(true); pad.read(0,&state,359); CHECK(neutral(state)); // await fresh publication
    input.hands[1].primary.value = false;   // isolate shoulder bits from grip handling
    constexpr WORD shoulders = XINPUT_GAMEPAD_LEFT_SHOULDER | XINPUT_GAMEPAD_RIGHT_SHOULDER;
    input.hands[0].squeeze = input.hands[1].squeeze = {.8f, true};
    pad.publish(input, 360, false, false, 0, 0, true, 0, true);
    pad.read(0, &state, 360);
    CHECK(!(state.Gamepad.wButtons & (shoulders | XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_B)));
    pad.publish(input, 361, false, false, 0, 0, true, 1);
    pad.read(0, &state, 361);
    CHECK((state.Gamepad.wButtons & XINPUT_GAMEPAD_A) && !(state.Gamepad.wButtons & shoulders));
    pad.publish(input, 362, false, false, 0, 0, true, 2);
    pad.read(0, &state, 362);
    CHECK(!(state.Gamepad.wButtons & XINPUT_GAMEPAD_A));
    pad.publish(input, 363);
    pad.read(0, &state, 363);
    CHECK(!(state.Gamepad.wButtons & shoulders));
    input.hands[0].squeeze.value = input.hands[1].squeeze.value = 0;
    pad.publish(input, 364);
    input.hands[0].squeeze.value = input.hands[1].squeeze.value = .8f;
    pad.publish(input, 365);
    pad.read(0, &state, 365);
    CHECK((state.Gamepad.wButtons & shoulders) == XINPUT_GAMEPAD_LEFT_SHOULDER);   // right grip no longer grapples
    pad.publish(input, 366, false, false, 0, 0, true, 0, false, true, .75f);
    pad.read(0, &state, 366);
    CHECK(state.Gamepad.sThumbLX == 24575 && state.Gamepad.sThumbLY == 32767);
    CHECK(state.Gamepad.bRightTrigger == 128 && !(state.Gamepad.wButtons & shoulders));
    input.hands[0].stick.value.x = -.5f;
    pad.publish(input, 367, false, false, 0, 0, true);
    pad.read(0, &state, 367);
    CHECK(state.Gamepad.sThumbLX == -16384);
    input.hands[0].squeeze.value = input.hands[1].squeeze.value = 0;
    input.hands[1].stickClick = {false, true};
    pad.publish(input, 368);
    input.hands[0].squeeze.value = input.hands[1].squeeze.value = .8f;
    input.hands[1].stickClick.value = true;
    pad.publish(input, 369, false, false, 0, 0, false, 0, false, false, 0, 2, true);
    pad.read(0, &state, 369);
    CHECK((state.Gamepad.wButtons & shoulders) == XINPUT_GAMEPAD_LEFT_SHOULDER);
    CHECK(!(state.Gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_THUMB));
    pad.publish(input, 370);
    pad.read(0, &state, 370);
    CHECK(!(state.Gamepad.wButtons & (XINPUT_GAMEPAD_RIGHT_SHOULDER | XINPUT_GAMEPAD_RIGHT_THUMB)));
    input.hands[1].squeeze.value = 0;
    input.hands[1].stickClick.value = false;
    pad.publish(input, 371);
    input.hands[1].squeeze.value = .8f;
    input.hands[1].stickClick.value = true;
    input.hands[1].primary = {true, true};   // A + RB both sourced from right A
    pad.publish(input, 372);
    pad.read(0, &state, 372);
    CHECK((state.Gamepad.wButtons & (XINPUT_GAMEPAD_RIGHT_SHOULDER | XINPUT_GAMEPAD_RIGHT_THUMB)) ==
        (XINPUT_GAMEPAD_RIGHT_SHOULDER | XINPUT_GAMEPAD_RIGHT_THUMB));

    {
        GameplayPad menuPad(true);
        InputSnapshot menuInput{};
        menuInput.ready = menuInput.focused = true;
        auto menuButtons = [&](uint64_t tick) {
            menuPad.publish(menuInput, tick, false, false, 0, 0, false, 0, false,
                false, 0, 0, false, {}, 0, 0, 0, true);
            XINPUT_STATE result{};
            CHECK(menuPad.read(0, &result, tick) == ERROR_SUCCESS);
            return result.Gamepad.wButtons;
        };
        menuInput.hands[0].squeeze = {.8f, true};
        CHECK(menuButtons(380) == XINPUT_GAMEPAD_LEFT_SHOULDER);
        menuInput.hands[1].squeeze = {.8f, true};
        CHECK(menuButtons(381) == shoulders);
        menuInput.hands[0].squeeze.value = .4f;
        menuInput.hands[1].squeeze.value = .5f;
        CHECK(menuButtons(382) == XINPUT_GAMEPAD_RIGHT_SHOULDER);
        menuPad.request_wheel(1);
        CHECK(menuButtons(383) == XINPUT_GAMEPAD_DPAD_DOWN);
        menuInput.hands[0].stick = {{0.f, .8f}, true};
        CHECK(menuButtons(384) == XINPUT_GAMEPAD_DPAD_DOWN);
        XINPUT_STATE wheel{};
        CHECK(menuPad.read(0, &wheel, 384) == ERROR_SUCCESS);
        CHECK(wheel.Gamepad.sThumbLX == 0 && wheel.Gamepad.sThumbRX == 0);
        CHECK(wheel.Gamepad.sThumbLY > 24000 && wheel.Gamepad.sThumbRY == wheel.Gamepad.sThumbLY);
        menuInput.hands[1].stick = {{.6f, -.8f}, true};
        CHECK(menuButtons(385) == XINPUT_GAMEPAD_DPAD_DOWN);
        CHECK(menuPad.read(0, &wheel, 385) == ERROR_SUCCESS);
        CHECK(wheel.Gamepad.sThumbLX > 18000 && wheel.Gamepad.sThumbRX == wheel.Gamepad.sThumbLX);
        CHECK(wheel.Gamepad.sThumbLY < -24000 && wheel.Gamepad.sThumbRY == wheel.Gamepad.sThumbLY);
        menuInput.hands[1].squeeze.value = .4f;
        menuInput.hands[0].stick.active = menuInput.hands[1].stick.active = false;
        CHECK(menuButtons(386) == XINPUT_GAMEPAD_A);
        CHECK(menuPad.read(0, &wheel, 386) == ERROR_SUCCESS);
        CHECK(wheel.Gamepad.sThumbRX > 18000 && wheel.Gamepad.sThumbRY < -24000);
        menuInput.hands[1].squeeze.active = false;
        CHECK(menuButtons(487) == 0);
    }

    // Focused checks for the L3 run latch and right-A (A + grapple).
    {
        GameplayPad toggle(true);
        InputSnapshot t{};
        t.ready = t.focused = true;
        XINPUT_STATE ts{};
        auto sample = [&](uint64_t tick) {
            toggle.publish(t, tick);
            toggle.read(0, &ts, tick);
        };
        sample(1000);
        CHECK(!(ts.Gamepad.wButtons & XINPUT_GAMEPAD_A));
        CHECK(!(ts.Gamepad.wButtons & XINPUT_GAMEPAD_LEFT_THUMB));
        t.hands[0].stickClick = {true, true};
        sample(1001);
        CHECK(ts.Gamepad.wButtons & XINPUT_GAMEPAD_A);
        CHECK(!(ts.Gamepad.wButtons & XINPUT_GAMEPAD_LEFT_THUMB));
        t.hands[0].stickClick.value = false;
        sample(1002);
        CHECK(ts.Gamepad.wButtons & XINPUT_GAMEPAD_A);   // persists until the next press
        t.hands[0].stickClick.value = true;
        sample(1003);
        CHECK(!(ts.Gamepad.wButtons & XINPUT_GAMEPAD_A));
        t.hands[0].stickClick.value = false;
        toggle.suspend();
        sample(1005);
        CHECK(!(ts.Gamepad.wButtons & XINPUT_GAMEPAD_A));   // resume with run off

        t.hands[1].primary = {true, true};
        sample(1007);
        constexpr WORD rightA = XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_RIGHT_SHOULDER;
        CHECK((ts.Gamepad.wButtons & rightA) == rightA);   // right A = interact + grapple
        t.hands[1].squeeze = {.9f, true};
        sample(1008);
        CHECK((ts.Gamepad.wButtons & rightA) == rightA);
        t.hands[1].primary.value = false;
        sample(1009);
        CHECK(!(ts.Gamepad.wButtons & rightA));   // grip alone is neither A nor grapple
    }

    // Native sprint feel: the run latch releases after movement stops, but a brief
    // pause while turning does not drop it.
    {
        GameplayPad latch(true);
        InputSnapshot s{};
        s.ready = s.focused = true;
        XINPUT_STATE ls{};
        auto sample = [&](uint64_t tick) { latch.publish(s, tick); latch.read(0, &ls, tick); };
        sample(2000);
        s.hands[0].stickClick = {true, true};
        sample(2001);
        CHECK(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A);
        s.hands[0].stickClick.value = false;
        sample(2100);
        CHECK(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A);   // short pause while turning
        sample(2252);
        CHECK(!(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A));   // idle -> run released

        s.hands[0].stick = {{.8f, 0.f}, true};
        s.hands[0].stickClick.value = true;
        sample(3000);   // fresh press re-engages run
        CHECK(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A);
        s.hands[0].stickClick.value = false;
        sample(5000);
        CHECK(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A);   // held while moving
        s.hands[0].stick.value = {0.f, 0.f};
        sample(5251);
        CHECK(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A);   // idle timer starts here
        sample(5502);
        CHECK(!(ls.Gamepad.wButtons & XINPUT_GAMEPAD_A));
    }

    // A held by sprint must release and then create a physical interaction
    // edge while the left stick keeps moving. A quick tap is not lost.
    {
        GameplayPad running(true);
        InputSnapshot s{}; s.ready=s.focused=true;
        s.hands[0].stick={{0,1},true};
        s.hands[0].stickClick={true,true};
        s.hands[1].primary={false,true};
        XINPUT_STATE out{};
        CapeFrame onFoot{}; onFoot.pawn=123; onFoot.mode=CapePawnMode::OnFoot;
        auto poll=[&](uint64_t tick,bool menu=false) {
            running.publish(s,tick,false,false,0,0,false,0,false,false,0,0,false,onFoot,0,0,0,menu);
            running.read(0,&out,tick);
        };
        poll(7000); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A);
        s.hands[0].stickClick.value=false;
        s.hands[1].primary.value=true;
        poll(7010); CHECK(!(out.Gamepad.wButtons&(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER)));
        CHECK(out.Gamepad.sThumbLY==32767); // no forced movement stop
        s.hands[1].primary.value=false;
        poll(7040); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        poll(7070); CHECK((out.Gamepad.wButtons&(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER))==(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER));
        poll(7130); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A);
        poll(7170); CHECK(!(out.Gamepad.wButtons&(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER)));
        s.hands[1].primary.value=true;
        poll(7180); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A); // next ordinary press is immediate
        s.hands[1].primary.value=false;
        s.hands[0].stickClick.value=true;
        poll(7200); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A);
        s.hands[0].stickClick.value=false; s.hands[1].primary.value=true;
        poll(7210); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        s.hands[1].primary.value=false;
        poll(7230,true); // menu opening cancels a pending interaction
        poll(7280); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        s.hands[0].stickClick.value=true; poll(7300);
        s.hands[0].stickClick.value=false; s.hands[1].primary.value=true;
        poll(7310); running.suspend(); s.hands[1].primary.value=false;
        poll(7380); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        s.hands[0].stickClick.value=true; poll(7400);
        s.hands[0].stickClick.value=false; s.hands[1].primary.value=true;
        poll(7410); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        poll(7480); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A);
        poll(7700); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A); // native hold prompts still work
        s.hands[1].primary.value=false;
        poll(7710); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));

        // On foot, left-stick click in a lateral, rear, or neutral dodge direction must not
        // latch sprint (A) and must clear any existing sprint latch so side-dashes never run-on.
        s.hands[0].stick={{0,1},true};
        s.hands[0].stickClick.value=true;
        poll(7800); CHECK(out.Gamepad.wButtons&XINPUT_GAMEPAD_A);
        s.hands[0].stickClick.value=false; poll(7820);
        s.hands[0].stick={{-1,0},true};
        s.hands[0].stickClick.value=true;
        poll(7840); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        s.hands[0].stickClick.value=false; poll(7860);
        s.hands[0].stick={{0,-1},true};
        s.hands[0].stickClick.value=true;
        poll(7880); CHECK(!(out.Gamepad.wButtons&XINPUT_GAMEPAD_A));
        s.hands[0].stickClick.value=false;
    }
    // Menus read this same XINPUT state: right A still carries A + grapple, and a
    // gameplay run latch must not leak into a menu as an extra held A.
    {
        GameplayPad menuPad(true);
        InputSnapshot s{};
        s.ready = s.focused = true;
        s.hands[0].stickClick = {true, true};
        s.hands[1].primary = {true, true};
        XINPUT_STATE ms{};
        menuPad.publish(s, 6000, false, false, 0, 0, false, 0, false, false, 0, 0, false,
            {}, 0, 0, 0, true);
        menuPad.read(0, &ms, 6000);
        constexpr WORD rightA = XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_RIGHT_SHOULDER;
        CHECK((ms.Gamepad.wButtons & rightA) == rightA);
        CHECK(!(ms.Gamepad.wButtons & XINPUT_GAMEPAD_LEFT_THUMB));
    }

    // Concurrent polls may get either complete input or neutral under contention,
    // never a torn mix of left/right stick fields. No ordinary non-atomic payload.
    std::atomic<bool> done{false}; pad.enable(true);
    input={}; input.ready=input.focused=true;
    input.hands[0].stick.active=input.hands[1].stick.active=true;
    std::thread producer([&] {
        for(unsigned i=0;i<100000;++i) {
            const float value=(i&1)?1.f:-1.f;
            input.hands[0].stick.value={value,value}; input.hands[1].stick.value={value,value};
            pad.publish(input,1000);
        }
        done.store(true);
    });
    unsigned reads=0;
    do {
        pad.read(0,&state,1000); const auto v=state.Gamepad.sThumbLX;
        CHECK(v==0 || v==32767 || v==-32768);
        CHECK(state.Gamepad.sThumbLY==v && state.Gamepad.sThumbRX==v && state.Gamepad.sThumbRY==v); ++reads;
    } while(!done.load());
    producer.join(); CHECK(reads>0);
    test_batmobile_tap_and_hold();
    test_batmobile_hold_without_cape_sample();
    test_batarang_cycle_trigger_reservation();
    test_smoke_swing_fire();
    test_holster_aim_on_draw();
    test_on_foot_controls();
    test_prompt_bindings();
    test_forearm_batmobile_button();
    test_cape_glide();
    puts("Xbox mapping, grip hysteresis, neutral/stale safety, concurrent publication and cape gesture replays passed.");
}
