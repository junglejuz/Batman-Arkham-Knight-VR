#pragma once
#include "directional_movement.h"
#include "openxr_input.h"
#include <algorithm>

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
    bool rightGrip = false;
    bool holdGlide = false;
    bool steer = false;
    float turn = 0;
    bool stepOff = false;
};

class CapeGlide {
public:
    enum class Phase { Idle, WaitForLeft, RightGrip, Spread, Ready, Starting, Gliding, ReleaseBoth };
    Phase phase() const { return phase_; }

    void interrupt() {
        if (phase_ != Phase::Idle)
            phase_ = phase_ == Phase::RightGrip ? Phase::Idle : Phase::ReleaseBoth;
    }

    CapeInput sample(const InputSnapshot& input, const CapeFrame& frame,
                     bool left, bool right, uint64_t now) {
        if ((lastTick_ && (now < lastTick_ || now - lastTick_ > 125)) ||
            frame.pawn != pawn_ || !input.ready || !input.focused)
            interrupt();
        lastTick_ = now;
        pawn_ = frame.pawn;
        const bool squeezeValid = valid_squeeze(input.hands[0]) && valid_squeeze(input.hands[1]);

        if (phase_ == Phase::ReleaseBoth) {
            if (input.ready && input.focused && squeezeValid && !left && !right)
                phase_ = Phase::Idle;
            return {};
        }
        if (!input.ready || !input.focused)
            return {};
        if (phase_ == Phase::Idle && !right)
            return {};

        const bool eligible = frame.mode == CapePawnMode::CanGlide;
        const bool edgeLaunch = frame.mode == CapePawnMode::EdgeLaunch;
        const bool preparing = frame.mode == CapePawnMode::CanPrepare;
        const bool gliding = frame.mode == CapePawnMode::Gliding;
        constexpr auto orientation = XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
            XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
        const bool tracked = squeezeValid && (frame.head.locationFlags & orientation) == orientation &&
            valid_pose(frame.head.locationFlags, frame.head.pose.position) &&
            valid_hand(input.hands[0]) && valid_hand(input.hands[1]);
        float yaw = 0;
        const bool canGrab = (phase_ == Phase::Idle || phase_ == Phase::WaitForLeft || phase_ == Phase::RightGrip) &&
            tracked && horizontal_heading(frame.head.pose.orientation, 0.f, yaw);
        Hands grabHands{};
        bool atSides = false;
        if (canGrab) {
            rightAxis_ = {std::cos(yaw), 0, std::sin(yaw)};
            grabHands = relative_hands(input, frame);
            atSides = at_side(grabHands.left, -1) && at_side(grabHands.right, 1);
        }

        // Grips are free of the old grapple binding. A held pair can catch the
        // cape when the hands reach the waist, regardless of press order/timing.
        const bool atChest = canGrab && at_chest(grabHands.left) && at_chest(grabHands.right);
        if (canGrab && left && right && ((eligible && (atSides || atChest)) || (preparing && atSides))) {
            grab_ = grabHands;
            liftFromSides_ = atSides;
            launchWasAvailable_ = eligible;
            phase_ = Phase::Spread;
            deadline_ = now + 2500;
            spreadAt_ = 0;
            return {};
        }

        if (phase_ == Phase::RightGrip) {
            if (right || now < pulseUntil_)
                return {true};
            phase_ = Phase::Idle;
            return {};
        }

        if (phase_ == Phase::Idle) {
            if ((!eligible && !(preparing && atSides)) || !squeezeValid) {
                phase_ = Phase::RightGrip;
                pulseUntil_ = 0;
                return {true};
            }
            phase_ = Phase::WaitForLeft;
            deadline_ = now + 100;
        }

        if (phase_ == Phase::WaitForLeft) {
            if (frame.mode == CapePawnMode::Unavailable || !squeezeValid)
                return require_release();
            if ((eligible || (preparing && atSides)) && now < deadline_)
                return {};
            phase_ = Phase::RightGrip;
            // Retain taps that would otherwise have ended before the game saw them.
            pulseUntil_ = now + 65;
            return {true};
        }

        if (squeezeValid && !left && !right) {
            phase_ = Phase::Idle;
            return {};
        }
        if (!tracked || !left || !right ||
            (!eligible && !gliding && !edgeLaunch && !(preparing && !launchWasAvailable_)))
            return require_release();
        const auto hands = relative_hands(input, frame);
        if (phase_ == Phase::Spread) {
            if (gliding || now > deadline_)
                return require_release();
            launchWasAvailable_ |= eligible;
            const bool motion = liftFromSides_
                ? hands.left.y >= -.52f && hands.right.y >= -.52f &&
                  hands.left.y >= grab_.left.y + .12f && hands.right.y >= grab_.right.y + .12f
                : hands.left.x <= grab_.left.x - .10f && hands.right.x >= grab_.right.x + .10f;
            const bool spread = extended(hands, .55f) && motion;
            if (!spread) {
                spreadAt_ = 0;
                return {};
            }
            if (!spreadAt_)
                spreadAt_ = now;
            if (now - spreadAt_ < (liftFromSides_ ? 50u : 80u))
                return {};
            phase_ = Phase::Ready;
        }

        if (!extended(hands, .45f))
            return require_release();
        if (phase_ == Phase::Ready) {
            if (!eligible && !gliding && !edgeLaunch)
                return {};
            neutral_ = midpoint(hands);
            launchWasAvailable_ = true;
            if (!gliding) {
                phase_ = Phase::Starting;
                deadline_ = now + 650;
                return {false, eligible, false, 0, edgeLaunch};
            }
            phase_ = Phase::Gliding;
        }

        if (phase_ == Phase::Starting) {
            if (gliding)
                phase_ = Phase::Gliding;
            else if (now >= deadline_)
                return require_release();
            else
                return {false, eligible, false, 0, edgeLaunch};
        }
        if (!gliding)
            return require_release();
        const float displacement = midpoint(hands) - neutral_;
        constexpr float nativeDeadzone = .30f;
        const float strength = std::clamp((std::fabs(displacement) - .05f) / .15f, 0.f, 1.f);
        const float turn = strength > 0
            ? std::copysign(nativeDeadzone + (1.f - nativeDeadzone) * strength, displacement) : 0.f;
        return {false, true, true, turn};
    }

private:
    struct Hands { XrVector3f left, right; };

    static bool valid_squeeze(const Hand& hand) {
        return hand.squeeze.active && std::isfinite(hand.squeeze.value);
    }
    static bool valid_pose(XrSpaceLocationFlags flags, XrVector3f pos) {
        constexpr auto tracked = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
        return (flags & tracked) == tracked && std::isfinite(pos.x) && std::isfinite(pos.y) && std::isfinite(pos.z);
    }
    static bool valid_hand(const Hand& hand) {
        return hand.grip.active && valid_pose(hand.grip.flags, hand.grip.value.position);
    }
    Hands relative_hands(const InputSnapshot& input, const CapeFrame& frame) const {
        const auto head = frame.head.pose.position;
        auto relative = [&](XrVector3f hand) -> XrVector3f {
            const float x = hand.x - head.x, z = hand.z - head.z;
            return {x * rightAxis_.x + z * rightAxis_.z, hand.y - head.y,
                    x * rightAxis_.z - z * rightAxis_.x};
        };
        return {relative(input.hands[0].grip.value.position), relative(input.hands[1].grip.value.position)};
    }
    static bool at_chest(XrVector3f hand) {
        return std::fabs(hand.x) <= .25f && hand.y >= -.62f && hand.y <= -.14f &&
            hand.z >= .06f && hand.z <= .55f;
    }
    static bool at_side(XrVector3f hand, float side) {
        const float lateral = side * hand.x;
        return lateral >= .08f && lateral <= .65f && hand.y >= -1.15f && hand.y <= -.40f &&
            hand.z >= -.45f && hand.z <= .55f;
    }
    static bool extended(const Hands& hands, float span) {
        return hands.left.x <= -.12f && hands.right.x >= .12f && hands.right.x - hands.left.x >= span &&
            hands.left.y >= -.62f && hands.right.y >= -.62f && hands.left.y <= .25f && hands.right.y <= .25f;
    }
    static float midpoint(const Hands& hands) { return (hands.left.x + hands.right.x) * .5f; }
    CapeInput require_release() {
        phase_ = Phase::ReleaseBoth;
        return {};
    }

    Phase phase_ = Phase::Idle;
    uintptr_t pawn_ = 0;
    uint64_t lastTick_ = 0, deadline_ = 0, spreadAt_ = 0, pulseUntil_ = 0;
    XrVector3f rightAxis_{};
    Hands grab_{};
    float neutral_ = 0;
    bool liftFromSides_ = false, launchWasAvailable_ = false;
};
}
