#pragma once
#include "../input/openxr_input.h"
#include <algorithm>
#include <cmath>

namespace akvr::ik {
struct FingerPose {
    float grip, index, thumb;
};

class HandGesture {
public:
    bool sample(const input::Hand& hand, FingerPose& pose) {
        constexpr auto tracked = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT |
            XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        if (!hand.profile || !hand.grip.active || (hand.grip.flags & tracked) != tracked ||
            (!hand.squeeze.active && !hand.trigger.active && !hand.triggerTouch.active)) {
            *this = {};
            return false;
        }
        if (profile_ != hand.profile) {
            *this = {};
            profile_ = hand.profile;
        }
        const float squeeze = scalar(hand.squeeze), trigger = scalar(hand.trigger);
        gripped_ = squeeze >= (gripped_ ? .45f : .65f);
        pressed_ = trigger >= (pressed_ ? .10f : .17f);
        const bool thumbSensed = hand.primaryTouch.active || hand.secondaryTouch.active ||
            hand.stickTouch.active || hand.thumbrestTouch.active;
        const bool thumbButton = hand.primary.active || hand.secondary.active || hand.stickClick.active;
        const bool thumbDown = down(hand.primaryTouch) || down(hand.secondaryTouch) || down(hand.stickTouch) ||
            down(hand.thumbrestTouch) || down(hand.primary) || down(hand.secondary) || down(hand.stickClick);
        pose.grip = gripped_ ? .82f + .18f * squeeze : .35f * squeeze;
        // Capacitive contact alone can curl the index without sending an aim or fire input.
        pose.index = pressed_ ? .78f + .22f * trigger : down(hand.triggerTouch) ? .78f : 0.f;
        pose.thumb = (thumbDown || (!thumbSensed && !thumbButton && gripped_)) ? 1.f : 0.f;
        return true;
    }
private:
    static bool down(input::Value<bool> value) { return value.active && value.value; }
    static float scalar(input::Value<float> value) {
        return value.active && std::isfinite(value.value) ? std::clamp(value.value, 0.f, 1.f) : 0.f;
    }
    XrPath profile_ = XR_NULL_PATH;
    bool gripped_ = false, pressed_ = false;
};
}
