#pragma once
#include <openxr/openxr.h>
#include <cmath>
#include <cstdint>
namespace akvr::body {
constexpr float pi=3.14159265358979323846f;
inline float wrap(float radians) { return std::remainder(radians,2*pi); }
constexpr int freeLookDegrees = 35;
// Follow only the excess yaw, leaving the headset free to look off-center.
inline float free_look_target(float actual, float view) {
    constexpr float range = freeLookDegrees * pi / 180;
    const float delta = wrap(view - actual);
    if (std::fabs(delta) <= range) return actual;
    return wrap(view - std::copysign(range, delta));
}
}
bool akvr_body_follow_enabled();
void akvr_body_follow_enable(bool value);
void akvr_body_follow_publish(const XrSpaceLocation&,bool allowed,float referenceYaw,float baseYaw,bool stickTurning,
                             bool firstPerson = false);
const char* akvr_body_follow_status();
unsigned akvr_body_follow_requests();
unsigned akvr_body_follow_errors();
bool akvr_body_follow_anchor(uintptr_t actor,float& yawRadians);
bool akvr_body_follow_animating();
bool akvr_body_follow_animation_disabled();
extern "C" __declspec(dllexport) int akvr_body_follow_heading(float* degrees);
