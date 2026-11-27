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
        }
        chest();
    }

    void grips(bool left, bool right) {
        input.hands[0].squeeze.value = left ? .8f : 0.f;
        input.hands[1].squeeze.value = right ? .8f : 0.f;
    }

    void chest() {
        input.hands[0].grip.value.position = {-.12f, -.35f, -.26f};
        input.hands[1].grip.value.position = {.12f, -.35f, -.26f};
    }

    void spread(float shift = 0) {
        input.hands[0].grip.value.position = {-.45f + shift, -.28f, -.10f};
        input.hands[1].grip.value.position = {.45f + shift, -.28f, -.10f};
    }

    XINPUT_GAMEPAD step(uint64_t ms = 0, bool cockpit = false, bool menu = false) {
        tick += ms;
        pad.publish(input, tick, false, false, 0, 0, cockpit, 0, false, cockpit, .5f, 0, false, frame, 0, 0, 0, menu);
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

    CapeReplay missedPose;
    missedPose.spread();
    missedPose.grips(true, true);
    CHECK(missedPose.step().wButtons == 0);
    missedPose.input.hands[1].primary = {true, true};
    CHECK(missedPose.step(100).wButtons == grapple);

    CapeReplay noSweep;
    noSweep.grips(true, true);
    CHECK(noSweep.step().wButtons == 0);
    for (int sample = 0; sample < 16; ++sample)
        CHECK(noSweep.step(100).wButtons == 0);
    noSweep.grips(false, true);
    CHECK(noSweep.step(10).wButtons == 0);
    noSweep.grips(false, false);
    noSweep.step(10);
    noSweep.frame.mode = CapePawnMode::OnFoot;
    noSweep.grips(false, true);
    noSweep.input.hands[1].primary = {true, true};
    CHECK(noSweep.step(10).wButtons == grapple);

    for (const auto initial : {CapePawnMode::CanGlide, CapePawnMode::CanPrepare, CapePawnMode::Gliding,
                               CapePawnMode::EdgeLaunch}) {
        const bool groundGrab = initial != CapePawnMode::CanGlide;
        CapeReplay sides;
        if (groundGrab)
            sides.frame.mode = CapePawnMode::CanPrepare;
        // The low grab is already wide and slightly behind the headset.
        // Lifting both hands is enough without moving them farther apart.
        sides.input.hands[0].grip.value.position = {-.40f, -.71f, .10f};
        sides.input.hands[1].grip.value.position = { .40f, -.72f, .10f};
        sides.grips(false, true);
        CHECK(sides.step().wButtons == 0);
        sides.grips(true, true);
        CHECK(sides.step(70).wButtons == 0);
        for (int sample = 0; sample < 3; ++sample)
            CHECK(sides.step(100).wButtons == 0);
        sides.input.hands[0].grip.value.position.y = -.35f;
        CHECK(sides.step(80).wButtons == 0); // one arm lifted
        sides.input.hands[1].grip.value.position.y = -.33f;
        CHECK(sides.step(10).wButtons == 0);
        CHECK(sides.step(49).wButtons == 0);
        CHECK(sides.step(1).wButtons == (groundGrab ? 0 : glide));
        if (groundGrab) {
            for (int sample = 0; sample < 5; ++sample)
                CHECK(sides.step(100).wButtons == 0);
            if (initial == CapePawnMode::EdgeLaunch) {
                sides.frame.mode = CapePawnMode::EdgeLaunch;
                sides.input.hands[0].stick = {{0, 0}, true};
                const auto edge = sides.step(10);
                CHECK(edge.wButtons == 0 && edge.sThumbLY == 32767);
                sides.input.hands[0].stick.value.y = -.8f;
                CHECK(sides.step(10).sThumbLY < 0);
                sides.input.hands[0].stick.value.y = 0;
            }
            // An engine ledge move can enter glide directly or pass through falling.
            sides.frame.mode = initial == CapePawnMode::Gliding ? initial : CapePawnMode::CanGlide;
            const auto flight = sides.step(10);
            CHECK(flight.wButtons == glide && flight.sThumbLY == 0);
        }
        sides.frame.mode = CapePawnMode::Gliding;
        CHECK(sides.step(15).wButtons == glide);
        sides.frame.mode = CapePawnMode::CanPrepare;
        CHECK(sides.step(15).wButtons == 0);
    }

    CapeReplay groundedGrapple;
    groundedGrapple.frame.mode = CapePawnMode::CanPrepare;
    groundedGrapple.grips(false, true);
    groundedGrapple.input.hands[1].primary = {true, true};
    CHECK(groundedGrapple.step().wButtons == grapple);

    for (bool rightFirst : {false, true}) {
        CapeReplay waist;
        waist.frame.mode = CapePawnMode::CanPrepare;
        // Start holding away from the grab zone, then lower the hands to the waist.
        waist.grips(!rightFirst, rightFirst);
        for (int frame = 0; frame < 7; ++frame)
            CHECK(waist.step(100).wButtons == 0);
        waist.grips(true, true);
        CHECK(waist.step(10).wButtons == 0);
        waist.input.hands[0].grip.value.position = {-.10f, -1.04f, .04f};
        waist.input.hands[1].grip.value.position = {.11f, -1.02f, .04f};
        CHECK(waist.step(10).wButtons == 0);
        CHECK(waist.pad.cape_phase() == CapeGlide::Phase::Spread);
        waist.spread();
        CHECK(waist.step(15).wButtons == 0);
        CHECK(waist.step(50).wButtons == 0);
        CHECK(waist.pad.cape_phase() == CapeGlide::Phase::Ready);
        // Let the held pose wait for takeoff eligibility.
        for (int frame = 0; frame < 10; ++frame)
            CHECK(waist.step(100).wButtons == 0);
        waist.frame.mode = CapePawnMode::CanGlide;
        CHECK(waist.step(10).wButtons == glide);
        waist.frame.mode = CapePawnMode::Gliding;
        CHECK(waist.step(10).wButtons == glide);
    }

    // Replay a different interruption on each run and alternate grip press order.
    for (int interruption = 0; interruption < 9; ++interruption) {
        CapeReplay flight;
        flight.grips(interruption % 2 == 0, interruption % 2 != 0);
        CHECK(flight.step().wButtons == 0);
        flight.grips(true, true);
        CHECK(flight.step(65).wButtons == 0);
        flight.spread();
        CHECK(flight.step(10).wButtons == 0);
        CHECK(flight.step(79).wButtons == 0);
        flight.input.hands[0].stick = {{.5f, -.6f}, true};
        flight.input.hands[1].stick = {{.25f, .45f}, true};
        auto state = flight.step(1);
        CHECK(state.wButtons == glide && state.sThumbLX == 16384);
        flight.frame.mode = CapePawnMode::Gliding;
        // Looking sideways leaves neutral steering and the original pitch axis.
        flight.frame.head.pose.orientation = {0, .7071068f, 0, .7071068f};
        state = flight.step(15);
        CHECK(state.wButtons == glide && state.sThumbLX == 0 && state.sThumbLY == -19661);
        CHECK(state.sThumbRX == 8192 && state.sThumbRY == 14745);
        flight.spread(.04f);
        CHECK(flight.step(15).sThumbLX == 0);
        flight.spread(.20f);
        CHECK(flight.step(15).sThumbLX == 32767);
        flight.spread(-.21f);
        CHECK(flight.step(15).sThumbLX == -32768);
        switch (interruption) {
        case 0: flight.grips(false, true); break;
        case 1: flight.input.hands[0].grip.value.position.x = -.1f; break;
        case 2: flight.frame.mode = CapePawnMode::OnFoot; break;
        case 3: flight.input.hands[0].grip.flags = 0; break;
        case 4: flight.frame = {}; break;
        case 5: flight.pad.suspend(); break;
        case 6: flight.input.focused = false; break;
        case 7: flight.grips(false, false); break;
        case 8: flight.frame.head.locationFlags &= ~XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT; break;
        }
        CHECK(flight.step(10).wButtons == 0);
        flight.input.focused = true;
        flight.frame.pawn = 1;
        flight.frame.mode = CapePawnMode::OnFoot;
        flight.spread();
        if (interruption == 7) {
            flight.grips(false, true);
            flight.input.hands[1].primary = {true, true};
            CHECK(flight.step(10).wButtons == grapple);
            continue;
        }
        CHECK(flight.step(10).wButtons == 0);
        flight.grips(false, false);
        CHECK(flight.step(10).wButtons == 0);
        flight.grips(false, true);
        flight.input.hands[1].primary = {true, true};
        CHECK(flight.step(10).wButtons == grapple);
    }
}

int main() {
    using namespace akvr::input;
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
    test_on_foot_controls();
    test_prompt_bindings();
    test_cape_glide();
    puts("Xbox mapping, grip hysteresis, neutral/stale safety, concurrent publication and cape gesture replays passed.");
}
