#include "../src/input/gameplay_pad.h"
#include "../src/input/movement_intent.h"
#include "../src/input/forearm_wheel_input.h"
#include <cstdio>
#include <cstdlib>
#include <limits>
void require(bool value,int line) { if(!value) { fprintf(stderr,"directional movement line %d\n",line); exit(1); } }
#define CHECK(x) require((x),__LINE__)
bool approx(float a,float b) { return std::fabs(a-b)<1e-4f; }
XrQuaternionf yaw(float angle) { return {0,std::sin(angle/2),0,std::cos(angle/2)}; }
int main() {
    using namespace akvr::input;
    RailExitStick railExit;
    CHECK(!railExit.update(1, false, 0.f));
    CHECK(railExit.update(1, true, 1.57079632679f));
    const auto forwardLookingRight = orient_stick({0.f, 1.f}, 1.57079632679f);
    CHECK(approx(forwardLookingRight.x, 1.f) && approx(forwardLookingRight.y, 0.f));
    CHECK(railExit.update(1, true, 0.f));
    CHECK(approx(railExit.worldYaw, 1.57079632679f));
    CHECK(!railExit.update(1, false, 0.f));
    CHECK(!railExit.update(1, true, 0.f));
    CHECK(railExit.update(2, true, 0.f));
    CHECK(approx(railExit.worldYaw, 0.f));
    for (int hand = 0; hand < 2; ++hand) {
        ForearmWheelInput wheel;
        InputSnapshot raw{};
        raw.ready = raw.focused = true;
        raw.hands[0].stick = {{.25f, -.75f}, true};
        raw.hands[1].stick = {{-.5f, .8f}, true};
        auto routed = raw;
        float x, y;
        wheel.route(routed, 100, true);
        CHECK(wheel.read(hand, 100, &x, &y));
        wheel.route(routed, 101, true);
        CHECK(routed.hands[hand].stick.value.x == 0 && routed.hands[hand].stick.value.y == 0);
        CHECK(routed.hands[1-hand].stick.value.x == raw.hands[1-hand].stick.value.x);
        CHECK(routed.hands[1-hand].stick.value.y == raw.hands[1-hand].stick.value.y);
        CHECK(wheel.read(hand, 101, &x, &y));
        CHECK(x == raw.hands[hand].stick.value.x && y == raw.hands[hand].stick.value.y);
        routed = raw;
        wheel.route(routed, 300, true);
        CHECK(routed.hands[hand].stick.value.x == raw.hands[hand].stick.value.x);
        routed.focused = false;
        wheel.route(routed, 301, true);
        CHECK(!wheel.read(hand, 301, &x, &y));
    }
    for (int hand = 0; hand < 2; ++hand) {
        ForearmWheelInput wheel;
        InputSnapshot raw{};
        raw.ready = raw.focused = true;
        raw.hands[0].stick = {{.25f, -.75f}, true};
        raw.hands[1].stick = {{-.5f, .8f}, true};
        raw.hands[hand].squeeze = {0.f, true};
        raw.hands[hand].trigger = {0.f, true};
        raw.hands[1-hand].trigger = {.7f, true};
        float x, y;
        unsigned click;
        CHECK(!wheel.read_mission(hand, 200, &x, &y, &click));
        auto routed = raw;
        wheel.route(routed, 201, true);
        CHECK(routed.hands[0].stick.value.x == raw.hands[0].stick.value.x);
        CHECK(routed.hands[1].stick.value.x == raw.hands[1].stick.value.x);

        raw.hands[hand].squeeze.value = .8f;
        routed = raw;
        wheel.route(routed, 202, true);
        CHECK(wheel.read_mission(hand, 202, &x, &y, &click));
        CHECK(x == raw.hands[hand].stick.value.x && y == raw.hands[hand].stick.value.y);
        CHECK(routed.hands[0].stick.value.x == 0.f && routed.hands[1].stick.value.x == 0.f);
        const unsigned before = click;
        raw.hands[hand].trigger.value = .8f;
        routed = raw;
        wheel.route(routed, 203, true);
        CHECK(routed.hands[hand].trigger.value == 0.f);
        CHECK(routed.hands[1-hand].trigger.value == .7f);
        CHECK(wheel.read_mission(hand, 203, &x, &y, &click) && click == before + 1);
        routed = raw;
        wheel.route(routed, 204, true);
        CHECK(wheel.read_mission(hand, 204, &x, &y, &click) && click == before + 1);

        raw.hands[hand].squeeze.value = 0.f;
        routed = raw;
        wheel.route(routed, 205, true);
        CHECK(!wheel.read_mission(hand, 205, &x, &y, &click));
        CHECK(routed.hands[0].stick.value.x == raw.hands[0].stick.value.x);
        CHECK(routed.hands[1].stick.value.x == raw.hands[1].stick.value.x);
        CHECK(!wheel.read_mission(-1, 205, nullptr, nullptr, nullptr));
        raw.hands[hand].squeeze.value = .8f;
        routed = raw;
        wheel.route(routed, 206, true);
        CHECK(routed.hands[hand].stick.value.x == raw.hands[hand].stick.value.x);
        CHECK(routed.hands[hand].trigger.value == 0.f);
        raw.hands[hand].trigger.value = 0.f;
        routed = raw;
        wheel.route(routed, 207, true);
        raw.hands[hand].trigger.value = .75f;
        routed = raw;
        wheel.route(routed, 208, true);
        CHECK(routed.hands[hand].trigger.value == .75f);
    }
    constexpr float pi=3.14159265359f;
    float heading=0;
    CHECK(horizontal_heading(yaw(0),0,heading) && approx(heading,0));
    CHECK(horizontal_heading(yaw(-pi/2),0,heading));
    auto stick=orient_stick({0,1},heading); CHECK(approx(stick.x,1) && approx(stick.y,0));
    stick=orient_stick({1,0},heading); CHECK(approx(stick.x,0) && approx(stick.y,-1));
    CHECK(horizontal_heading(yaw(pi/2),0,heading));
    stick=orient_stick({0,1},heading); CHECK(approx(stick.x,-1) && approx(stick.y,0));
    CHECK(horizontal_heading(yaw(pi),0,heading));
    stick=orient_stick({0,1},heading); CHECK(approx(stick.x,0) && approx(stick.y,-1));
    CHECK(horizontal_heading(yaw(pi/2),pi/2,heading));
    stick=orient_stick({0,1},heading); CHECK(approx(stick.x,0) && approx(stick.y,1));
    // Yaw then pitch: leaning/looking up must preserve horizontal heading.
    const float y=-.8f,p=.9f;
    XrQuaternionf tilted{std::cos(y/2)*std::sin(p/2),std::sin(y/2)*std::cos(p/2),
        -std::sin(y/2)*std::sin(p/2),std::cos(y/2)*std::cos(p/2)};
    CHECK(horizontal_heading(tilted,0,heading) && approx(heading,-y));
    for(int degrees=-180;degrees<=180;degrees+=15) {
        const float angle=degrees*pi/180,s=std::sin(angle/2),c=std::cos(angle/2);
        const XrQuaternionf rolled{tilted.x*c+tilted.y*s,tilted.y*c-tilted.x*s,
            tilted.z*c+tilted.w*s,tilted.w*c-tilted.z*s};
        CHECK(horizontal_heading(rolled,0,heading) && approx(heading,-y));
    }
    CHECK(!horizontal_heading({std::sqrt(.5f),0,0,std::sqrt(.5f)},0,heading));
    CHECK(!horizontal_heading({0,0,0,0},0,heading));
    CHECK(!horizontal_heading({0,std::numeric_limits<float>::quiet_NaN(),0,1},0,heading));
    for(int degrees=-720;degrees<=720;++degrees) {
        stick=orient_stick({.3f,.4f},degrees*pi/180);
        CHECK(approx(std::hypot(stick.x,stick.y),.5f));
    }
    GameplayPad pad(true); InputSnapshot snapshot{}; snapshot.ready=snapshot.focused=true;
    snapshot.hands[0].stick={{0,1},true}; snapshot.hands[1].primary={true,true};
    snapshot.hands[1].stick={{.2f,.3f},true}; XINPUT_STATE state{};
    pad.publish(snapshot,10,true,true,pi/2); pad.read(0,&state,10);
    CHECK(state.Gamepad.sThumbLX==32767 && std::abs(state.Gamepad.sThumbLY)<=1);
    CHECK((state.Gamepad.wButtons&(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER))==(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER)); // right A = A + grapple
    CHECK(state.Gamepad.sThumbRX>0);
    pad.publish(snapshot,11,true,false); pad.read(0,&state,11);
    CHECK(!state.Gamepad.sThumbLX && !state.Gamepad.sThumbLY && (state.Gamepad.wButtons&(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER))==(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER));
    pad.publish(snapshot,12,false); pad.read(0,&state,12); // menu/vehicle gate preserves native axes
    CHECK(!state.Gamepad.sThumbLX && state.Gamepad.sThumbLY==32767);
    // Independent model of configured native axis processing: small head turns
    // survive the 0.3 component deadzone, without center drift or speed changes.
    auto native=[](float v) { return std::fabs(v)<=.3f?0.f:std::copysign((std::fabs(v)-.3f)/.7f,v); };
    const float magnitudes[]={.31f,.5f,1.f};
    for(float magnitude : magnitudes) for(int angle=-180;angle<=180;++angle) {
        const auto desired=orient_stick({0,magnitude},angle*pi/180);
        const auto sent=compensate_movement_deadzone(desired,.3f);
        const float effective=(magnitude-.3f)/.7f;
        CHECK(approx(native(sent.x),std::sin(angle*pi/180)*effective));
        CHECK(approx(native(sent.y),std::cos(angle*pi/180)*effective));
    }
    CHECK(approx(compensate_movement_deadzone({0,.2f},.3f).y,0));
    CHECK(approx(compensate_movement_deadzone({0,.5f},.3f).y,.5f));
    const auto slightTurn=compensate_movement_deadzone(orient_stick({0,1},5*pi/180),.3f);
    CHECK(slightTurn.x>.3f && approx(native(slightTurn.x),std::sin(5*pi/180)));
    pad.publish(snapshot,13,true,true,5*pi/180,.3f); pad.read(0,&state,13);
    CHECK(state.Gamepad.sThumbLX>9830 && state.Gamepad.sThumbLY>32000);
    snapshot.hands[0].stick.value={.1f,.8f};
    pad.publish(snapshot,14,false,false,0,.3f); pad.read(0,&state,14);
    CHECK(state.Gamepad.sThumbLX==3277 && state.Gamepad.sThumbLY==26214);
    MovementIntent intent;
    snapshot.hands[0].stick.value={0,1};
    intent.publish(snapshot,1000,7,true,true,true,pi/2,.3f);
    snapshot.hands[0].stick.value={}; // emulate engine clearing axes after input
    XrVector2f retained{};
    CHECK(intent.read(1001,7,retained) && approx(retained.x,1) && approx(retained.y,0));
    CHECK(!intent.read(1101,7,retained));
    CHECK(!intent.read(999,7,retained));
    CHECK(!intent.read(1001,8,retained)); // focus/recenter invalidates immediately
    snapshot.hands[0].stick.value={0,1};
    intent.publish(snapshot,1002,7,true,false,false,0,.3f);
    CHECK(intent.read(1003,7,retained) && approx(retained.x,0) && approx(retained.y,1));
    intent.publish(snapshot,1004,7,true,true,false,0,.3f);
    CHECK(!intent.read(1005,7,retained));
    intent.publish(snapshot,1006,7,false,false,false,0,.3f);
    CHECK(!intent.read(1007,7,retained)); // menu/vehicle
    snapshot.hands[0].stick.value={.1f,.1f};
    intent.publish(snapshot,1008,7,true,false,false,0,.3f);
    CHECK(!intent.read(1009,7,retained));
    CHECK(intent.read_state(1009,7,retained)==MovementState::neutral);
    CHECK(retained.x==0 && retained.y==0);
    CHECK(intent.read_state(1109,7,retained)==MovementState::unavailable);
    CHECK(intent.read_state(1009,8,retained)==MovementState::unavailable);
    snapshot.focused=false;
    intent.publish(snapshot,1010,7,true,false,false,0,.3f);
    CHECK(intent.read_state(1010,7,retained)==MovementState::unavailable);
    puts("Horizontal yaw, recenter, pitch/pole safety, speed preservation and virtual-pad integration passed.");
}
