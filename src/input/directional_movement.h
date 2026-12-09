#pragma once
#include <openxr/openxr.h>
#include <cmath>
#include <cstdint>
namespace akvr::input {
struct RailExitStick {
    uint64_t ticket = 0;
    bool moving = false, consumed = false;
    float worldYaw = 0.f;
    bool update(uint64_t exitTicket, bool pressed, float viewYaw) {
        if (ticket != exitTicket) {
            ticket = exitTicket;
            moving = consumed = false;
        }
        if (moving && !pressed) consumed = true;
        if (pressed && !moving && !consumed) worldYaw = viewYaw;
        moving = pressed;
        return pressed && !consumed;
    }
};
// OpenXR's +Y yaw is left. XInput +X is right, +Y is forward.
// Project forward onto the horizontal plane; pitch never changes movement speed.
inline bool horizontal_heading(const XrQuaternionf& q,float referenceYaw,float& rightRadians) {
    const double n=double(q.x)*q.x+double(q.y)*q.y+double(q.z)*q.z+double(q.w)*q.w;
    if(!std::isfinite(n) || n<1e-8 || !std::isfinite(referenceYaw)) return false;
    const double fx=-2*(double(q.x)*q.z+double(q.w)*q.y)/n;
    const double fz=-1+2*(double(q.x)*q.x+double(q.y)*q.y)/n;
    if(fx*fx+fz*fz<.0025) return false; // near vertical: no stable horizontal heading
    rightRadians=static_cast<float>(std::atan2(fx,-fz))+referenceYaw;
    return std::isfinite(rightRadians);
}
inline XrVector2f orient_stick(XrVector2f stick,float rightRadians) {
    if(!std::isfinite(stick.x) || !std::isfinite(stick.y) || !std::isfinite(rightRadians)) return {};
    const float length=std::hypot(stick.x,stick.y);
    if(length>1) { stick.x/=length; stick.y/=length; }
    const float s=std::sin(rightRadians),c=std::cos(rightRadians);
    return {stick.x*c+stick.y*s,stick.y*c-stick.x*s};
}
// Invert the native per-axis deadzone after applying one radial physical-stick
// deadzone. Otherwise small heading changes disappear inside the strafe deadzone.
// The response assumption is UE-style (abs(raw)-d)/(1-d), verified offline and
// exposed as an opt-out/calibration for the actual game acceptance test.
inline XrVector2f compensate_movement_deadzone(XrVector2f oriented,float deadzone) {
    if(!std::isfinite(deadzone) || deadzone<=0) return oriented;
    deadzone=deadzone>.9f?.9f:deadzone;
    const float magnitude=std::hypot(oriented.x,oriented.y);
    if(!std::isfinite(magnitude) || magnitude<=deadzone) return {};
    const float scale=(magnitude-deadzone)/((1-deadzone)*magnitude);
    auto inverse=[&](float value) {
        value*=scale;
        if(std::fabs(value)<1e-6f) return 0.f;
        return std::copysign(deadzone+(1-deadzone)*std::fabs(value),value);
    };
    return {inverse(oriented.x),inverse(oriented.y)};
}
}
