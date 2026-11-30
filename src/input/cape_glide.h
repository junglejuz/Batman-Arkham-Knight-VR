#pragma once
#include "directional_movement.h"
#include "openxr_input.h"
#include <algorithm>
#include <cmath>

namespace akvr::input {
// Shared with the RoomscaleScript world-tick export.
enum class CapePawnMode { Unavailable = 0, OnFoot = 1, CanGlide = 2, Gliding = 3, CanPrepare = 4, EdgeLaunch = 5 };

struct CapeFrame {
    XrSpaceLocation head{};
    uintptr_t pawn = 0;
    CapePawnMode mode = CapePawnMode::Unavailable;
    bool grounded = false;
};

struct CapeInput {
    bool holdGlide = false;
    bool gliding = false;
    bool consumeTriggers = false;
    bool stepOff = false;
};

class CapeGlide {
public:
    // Keep enum values aligned with RoomscaleScript.CapePhase.
    enum class Phase { Idle, WaitForLeft, RightGrip, Spread, Ready, Starting, Gliding, ReleaseBoth };
    Phase phase() const { return phase_; }
    bool active() const { return phase_ >= Phase::Ready && phase_ <= Phase::Gliding; }

    void interrupt() {
        if (phase_ != Phase::Idle)
            phase_ = Phase::ReleaseBoth;
    }

    CapeInput sample(const InputSnapshot& input, const CapeFrame& frame,
                     bool leftTrigger, bool rightTrigger, uint64_t now) {
        if ((lastTick_ && (now < lastTick_ || now - lastTick_ > 125)) ||
            frame.pawn != pawn_ || !input.ready || !input.focused)
            interrupt();
        lastTick_ = now;
        pawn_ = frame.pawn;

        const bool triggerValid = valid_trigger(input.hands[0]) && valid_trigger(input.hands[1]);
        if (phase_ == Phase::ReleaseBoth) {
            if (input.ready && input.focused && triggerValid && !leftTrigger && !rightTrigger)
                phase_ = Phase::Idle;
            return {};
        }
        if (!input.ready || !input.focused)
            return {};

        const bool eligible = frame.mode == CapePawnMode::CanGlide;
        const bool edgeLaunch = frame.mode == CapePawnMode::EdgeLaunch;
        const bool preparing = frame.mode == CapePawnMode::CanPrepare;
        const bool gliding = frame.mode == CapePawnMode::Gliding;
        if (!eligible && !gliding && !edgeLaunch && !preparing) {
            phase_ = Phase::Idle;
            return {};
        }

        const bool tracked = triggerValid &&
            valid_pose(frame.head.locationFlags, frame.head.pose.position) &&
            valid_hand(input.hands[0]) && valid_hand(input.hands[1]);
        const bool holdingPose = gliding || phase_ == Phase::Ready || phase_ == Phase::Starting || phase_ == Phase::Gliding;
        const bool posed = tracked && leftTrigger && rightTrigger &&
            arms_raised(input, frame, holdingPose);

        if (!posed) {
            phase_ = Phase::Idle;
            return {};
        }

        if (gliding) {
            phase_ = Phase::Gliding;
            return {true, true, true, false};
        }

        if (eligible) {
            phase_ = Phase::Starting;
            return {true, false, true, false};
        }

        if (edgeLaunch) {
            if (phase_ != Phase::Starting) {
                phase_ = Phase::Starting;
                deadline_ = now + 1500;
            } else if (now >= deadline_) {
                return require_release();
            }
            return {false, false, true, true};
        }

        // CanPrepare: hold arms raised + both triggers at a railing or rooftop edge
        // so RoomscaleScript's TryCapeEdgeLaunch can initiate the drop.
        if (phase_ == Phase::Gliding)
            return require_release();
        phase_ = Phase::Ready;
        return {false, false, true, false};
    }

private:
    static bool valid_trigger(const Hand& hand) {
        return hand.trigger.active && std::isfinite(hand.trigger.value);
    }
    static bool valid_pose(XrSpaceLocationFlags flags, XrVector3f pos) {
        constexpr auto tracked = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
        return (flags & tracked) == tracked && std::isfinite(pos.x) && std::isfinite(pos.y) && std::isfinite(pos.z);
    }
    static bool valid_hand(const Hand& hand) {
        return hand.grip.active && valid_pose(hand.grip.flags, hand.grip.value.position);
    }
    static bool arms_raised(const InputSnapshot& input, const CapeFrame& frame, bool holding) {
        const auto head = frame.head.pose.position;
        const auto left = input.hands[0].grip.value.position;
        const auto right = input.hands[1].grip.value.position;
        const float minY = holding ? -0.54f : -0.46f;
        const float minSpan = holding ? 0.20f : 0.28f;
        const float leftY = left.y - head.y;
        const float rightY = right.y - head.y;
        const float span = std::hypot(right.x - left.x, right.z - left.z);
        return leftY >= minY && rightY >= minY && span >= minSpan;
    }
    CapeInput require_release() {
        phase_ = Phase::ReleaseBoth;
        return {};
    }

    Phase phase_ = Phase::Idle;
    uintptr_t pawn_ = 0;
    uint64_t lastTick_ = 0, deadline_ = 0;
};
}
