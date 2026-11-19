#pragma once
#include "cape_glide.h"

namespace akvr::input {

class OnFootControls {
public:
    static constexpr WORD crouchButton = XINPUT_GAMEPAD_RIGHT_THUMB;

    void reset() {
        crouched_ = false;
        clickReleased_ = false;
        gripReleased_ = 0;
        pulseAt_ = 0;
        lastTick_ = 0;
        pawn_ = 0;
    }

    void sample(const InputSnapshot& input, const CapeFrame& frame, bool onFoot,
                bool aiming, bool capeBusy, unsigned held, unsigned reserved, uint64_t now) {
        if (!onFoot || frame.pawn != pawn_ || (lastTick_ && (now < lastTick_ || now - lastTick_ > 125)))
            reset();
        if (!onFoot) return;
        pawn_ = frame.pawn;
        lastTick_ = now;

        const auto click = input.hands[1].stickClick;
        if (!frame.grounded || !click.active) crouched_ = false;
        if (frame.grounded && !aiming && click.active && click.value && clickReleased_)
            crouched_ = !crouched_;
        clickReleased_ = frame.grounded && click.active && !click.value;

        if (capeBusy) {
            gripReleased_ = 0;
            pulseAt_ = 0;
            return;
        }
        float yaw = 0;
        constexpr auto position = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
        constexpr auto headTracking = position | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
            XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        if ((frame.head.locationFlags & headTracking) != headTracking ||
            !horizontal_heading(frame.head.pose.orientation, 0, yaw)) {
            gripReleased_ = 0;
            pulseAt_ = 0;
            return;
        }
        for (unsigned i = 0; i < 2; ++i) {
            const unsigned bit = 1u << i;
            const auto& hand = input.hands[i];
            const auto grip = hand.grip.value.position;
            const auto head = frame.head.pose.position;
            const float x = grip.x - head.x, y = grip.y - head.y, z = grip.z - head.z;
            const bool valid = !(reserved & bit) && hand.squeeze.active && std::isfinite(hand.squeeze.value) &&
                hand.grip.active && (hand.grip.flags & position) == position &&
                std::isfinite(x) && std::isfinite(y) && std::isfinite(z);
            if (!valid || (held & bit)) {
                const float sideways = x * std::cos(yaw) + z * std::sin(yaw);
                if (valid && (gripReleased_ & bit) && std::abs(sideways) >= .10f &&
                    y >= -.13f && y <= .20f && x*x + y*y + z*z <= .31f*.31f &&
                    (!pulseAt_ || now - pulseAt_ >= 350))
                    pulseAt_ = now;
                gripReleased_ &= ~bit;
            } else if (hand.squeeze.value < .45f) {
                gripReleased_ |= bit;
            }
        }
    }

    bool crouched() const { return crouched_; }
    bool detective_pulse(uint64_t now) const { return pulseAt_ && now - pulseAt_ < 65; }

private:
    bool crouched_ = false, clickReleased_ = false;
    unsigned gripReleased_ = 0;
    uint64_t pulseAt_ = 0, lastTick_ = 0;
    uintptr_t pawn_ = 0;
};

} // namespace akvr::input
