#pragma once
#include "directional_movement.h"
#include "openxr_input.h"

namespace akvr::input {
// Present-thread recognizer. A positive result is a rightward sweep.
class CapeStunSwipe {
    struct Stroke {
        bool released = false, armed = false;
        XrTime start = 0;
        XrVector3f origin{}, previous{};
        float yaw = 0, peak = 0;
    };
    Stroke strokes_[2]{};
    XrSpace space_ = XR_NULL_HANDLE;
    XrTime previousTime_ = 0;
    uint64_t interruption_ = 0;

public:
    int update(const InputSnapshot& input, const XrSpaceLocation& head,
               bool eligible, uint64_t interruption, float* velocity = nullptr) {
        if (velocity) *velocity = 0.f;
        constexpr auto positionTracked = XR_SPACE_LOCATION_POSITION_VALID_BIT |
                                         XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
        constexpr auto headTracked = positionTracked | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
                                     XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        float yaw;
        const bool valid = eligible && input.ready && input.focused && input.baseSpace &&
                           (head.locationFlags & headTracked) == headTracked &&
                           horizontal_heading(head.pose.orientation, 0, yaw);
        const double dt = (double(input.time) - double(previousTime_)) * 1e-9;
        if (!valid || input.baseSpace != space_ || interruption != interruption_ || dt <= 0 || dt > .075)
            for (auto& stroke : strokes_) stroke = {};
        previousTime_ = input.time;
        space_ = input.baseSpace;
        interruption_ = interruption;
        if (!valid) return 0;

        int direction = 0;
        for (unsigned side = 0; side < 2; ++side) {
            auto& stroke = strokes_[side];
            const auto& hand = input.hands[side];
            const auto& position = hand.grip.value.position;
            const auto& eye = head.pose.position;
            const XrVector3f relative{position.x - eye.x, position.y - eye.y, position.z - eye.z};
            if (!hand.trigger.active || !std::isfinite(hand.trigger.value) || !hand.grip.active ||
                (hand.grip.flags & positionTracked) != positionTracked || !std::isfinite(relative.x) ||
                !std::isfinite(relative.y) || !std::isfinite(relative.z)) {
                stroke = {};
                continue;
            }
            if (hand.trigger.value <= .30f) {
                stroke = {};
                stroke.released = true;
                continue;
            }
            // A clenched boxing fist above hip height is a hook/side punch, not a cape grab!
            const bool clenchedPunchFist = hand.squeeze.active && std::isfinite(hand.squeeze.value) &&
                                           hand.squeeze.value >= .60f && relative.y > -.34f;
            if (clenchedPunchFist) {
                stroke.start = 0;
                continue;
            }
            const int sign = side == 0 ? 1 : -1;
            if (stroke.released && hand.trigger.value >= .65f) {
                stroke.released = false;
                stroke.armed = true;
            }
            if (!stroke.armed) continue;
            if (!stroke.start || input.time - stroke.start > 350'000'000) {
                stroke.start = 0;
                const float right = relative.x * std::cos(yaw) + relative.z * std::sin(yaw);
                const float forward = relative.x * std::sin(yaw) - relative.z * std::cos(yaw);
                if (right * sign > -.08f || forward < .12f || relative.y > -.12f || relative.y < -.65f)
                    continue;
                stroke.start = input.time;
                stroke.origin = stroke.previous = relative;
                stroke.yaw = yaw;
                stroke.peak = 0;
                continue;
            }
            const float c = std::cos(stroke.yaw), s = std::sin(stroke.yaw);
            const float dx = relative.x - stroke.origin.x, dz = relative.z - stroke.origin.z;
            const float lateral = sign * (dx * c + dz * s);
            const float offAxis = std::hypot(dx * s - dz * c, relative.y - stroke.origin.y);
            const float step = sign * ((relative.x - stroke.previous.x) * c + (relative.z - stroke.previous.z) * s);
            stroke.previous = relative;
            const float speed = static_cast<float>(step / dt);
            if (std::fabs(speed) > 8.f) {
                stroke = {};
                continue;
            }
            // Waiting with the trigger held should not run down the stroke window.
            if (stroke.peak < .3f && std::fabs(speed) < .3f &&
                std::hypot(lateral, offAxis) < .03f)
                stroke.start = input.time;
            if (speed > stroke.peak) stroke.peak = speed;
            const float finishRight = relative.x*c + relative.z*s;
            const float finishForward = relative.x*s - relative.z*c;
            const bool crossesChest = finishRight*sign >= -.12f && finishRight*sign <= .56f &&
                finishForward >= .10f && finishForward <= .90f &&
                relative.y >= -.72f && relative.y <= -.08f;
            if (crossesChest && lateral >= .25f && stroke.peak >= 1.2f && lateral > offAxis * 1.5f) {
                stroke.start = 0;
                if (!direction) {
                    direction = sign;
                    if (velocity) *velocity = stroke.peak;
                }
            }
        }
        if (direction)
            for (auto& stroke : strokes_) stroke = {};
        return direction;
    }
};
}
