#include "../src/input/gameplay_pad.h"
#include <thread>
#include <limits>
#include <cstdio>
#include <cstdlib>

void require(bool value,int line) { if(!value) { fprintf(stderr,"gameplay pad line %d\n",line); exit(1); } }
#define CHECK(x) require((x),__LINE__)
bool neutral(const XINPUT_STATE& state) { const XINPUT_GAMEPAD empty{}; return !memcmp(&empty,&state.Gamepad,sizeof(empty)); }
int main() {
    using namespace akvr::input;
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
    CHECK(state.Gamepad.wButtons==(XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_B|XINPUT_GAMEPAD_X|XINPUT_GAMEPAD_Y|
        XINPUT_GAMEPAD_LEFT_THUMB|XINPUT_GAMEPAD_RIGHT_THUMB|XINPUT_GAMEPAD_LEFT_SHOULDER|XINPUT_GAMEPAD_RIGHT_SHOULDER));
    CHECK(state.Gamepad.bLeftTrigger==255 && state.Gamepad.bRightTrigger==128);
    CHECK(state.Gamepad.sThumbLX==-32768 && state.Gamepad.sThumbLY==32767);
    CHECK(state.Gamepad.sThumbRX==16384 && state.Gamepad.sThumbRY==-16384);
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
    puts("Xbox mapping, grip hysteresis, neutral/stale safety, packet stability and concurrent publication passed.");
}
