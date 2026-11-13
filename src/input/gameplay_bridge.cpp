#include "gameplay_bridge.h"
#include "gameplay_pad.h"
namespace { akvr::input::GameplayPad pad(true); std::atomic<int> direction{0}; std::atomic<float> deadzone{.3f}; }
bool akvr_gameplay_enabled() { return pad.enabled(); }
void akvr_gameplay_enable(bool value) { pad.enable(value); }
void akvr_gameplay_suspend() { pad.suspend(); }
void akvr_gameplay_publish(const akvr::input::InputSnapshot& snapshot,
    const XrSpaceLocation& head,float referenceYaw,bool onFoot) {
    const bool orient=direction.load()==1 && onFoot;
    float heading=0;
    const bool valid=orient && (head.locationFlags&XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) &&
        akvr::input::horizontal_heading(head.pose.orientation,referenceYaw,heading);
    pad.publish(snapshot,GetTickCount64(),orient,valid,heading,deadzone.load());
}
DWORD akvr_gameplay_read(DWORD slot,XINPUT_STATE* state) { return pad.read(slot,state,GetTickCount64()); }
int akvr_gameplay_direction() { return direction.load(); }
void akvr_gameplay_direction_set(int mode) { direction.store(mode==1?1:0); pad.suspend(); }
float akvr_gameplay_movement_deadzone() { return deadzone.load(); }
void akvr_gameplay_movement_deadzone_set(float value) {
    deadzone.store(std::isfinite(value)?(value<0?0:(value>.9f?.9f:value)):0); pad.suspend();
}
