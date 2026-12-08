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
    bool diveBomb = false;
    float glidePitch = 0.f;
};

class CapeGlide {
public:
    // Keep enum values aligned with RoomscaleScript.CapePhase (0..7) and CapeGlideSkin (Diving=8).
    enum class Phase { Idle, WaitForLeft, RightGrip, Spread, Ready, Starting, Gliding, ReleaseBoth, Diving };
    Phase phase() const { return phase_; }
    bool active() const { return (phase_ >= Phase::Ready && phase_ <= Phase::Gliding) || phase_ == Phase::Diving; }

    void interrupt() {
        pullUpUntil_ = 0;
        wasPitchingDown_ = false;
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
        const bool triggersHeld = tracked && leftTrigger && rightTrigger;
        const bool wasFlying = phase_ == Phase::Gliding || phase_ == Phase::Diving;
        if (!wasFlying) diveArmed_ = triggersHeld && arms_raised(input, frame, false);
        if (wasFlying && triggersHeld) {
            if (gliding || eligible) {
                if (arms_raised(input, frame, false)) diveArmed_ = true;
                const bool diving = diveArmed_ && dive_pose(input, frame, phase_ == Phase::Diving);
                if (diving) {
                    phase_ = Phase::Diving;
                    pullUpUntil_ = 0;
                    wasPitchingDown_ = false;
                    return {true, true, true, false, true, 0.f};
                }
                if (phase_ == Phase::Diving) {
                    // Exiting Dive Bomb: apply a strong pull-up pulse so Batman swoops
                    // cleanly back into level gliding instead of continuing downward.
                    pullUpUntil_ = now + 550;
                    pullUpStrength_ = -1.f;
                    wasPitchingDown_ = false;
                }
                phase_ = gliding ? Phase::Gliding : Phase::Starting;
                const float pitch = gliding ? glide_pitch(input, frame, now) : 0.f;
                return {true, gliding, true, false, false, pitch};
            }
            // Landed while still holding triggers (gliding or dive-bombing); release cleanly.
            return require_release();
        }

        const bool holdingPose = gliding || phase_ == Phase::Ready || phase_ == Phase::Starting;
        const bool posed = triggersHeld && (eligible || edgeLaunch || gliding || arms_raised(input, frame, holdingPose));

        if (!posed) {
            phase_ = Phase::Idle;
            pullUpUntil_ = 0;
            wasPitchingDown_ = false;
            return {};
        }

        if (gliding) {
            phase_ = Phase::Gliding;
            return {true, true, true, false, false, glide_pitch(input, frame, now)};
        }

        if (eligible) {
            phase_ = Phase::Starting;
            return {true, false, true, false, false};
        }

        if (edgeLaunch) {
            if (phase_ != Phase::Starting) {
                phase_ = Phase::Starting;
                deadline_ = now + 1500;
            } else if (now >= deadline_) {
                return require_release();
            }
            return {false, false, true, true, false};
        }

        // CanPrepare: hold arms raised + both triggers at a railing or rooftop edge
        // so RoomscaleScript's TryCapeEdgeLaunch can initiate the drop.
        phase_ = Phase::Ready;
        return {false, false, true, false, false};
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
    // Dive Bomb pose while already gliding with both triggers held:
    // enter when arms lower toward lap/waist (avgY <= -0.35 m) or tuck in (span <= 0.42 m);
    // exit back to gliding when both arms raise back out (y >= -0.28 m, span >= 0.50 m).
    static bool dive_pose(const InputSnapshot& input, const CapeFrame& frame, bool currentlyDiving) {
        const float headY = frame.head.pose.position.y;
        const auto left = input.hands[0].grip.value.position;
        const auto right = input.hands[1].grip.value.position;
        const float leftY = left.y - headY;
        const float rightY = right.y - headY;
        const float avgY = (leftY + rightY) * 0.5f;
        const float span = std::hypot(right.x - left.x, right.z - left.z);
        if (currentlyDiving)
            return !(leftY >= -0.28f && rightY >= -0.28f && span >= 0.50f);
        return avgY <= -0.35f || span <= 0.42f;
    }
    // Proportional glide pitch:
    // - Arms dipped slightly below -0.08 m -> pitch downward (+0.35..+1.0).
    // - Raising arms back up from a downward dip -> brief automatic pull-up (-0.80 for 400 ms)
    //   so Batman levels back out into normal gliding instead of staying nose-down.
    // - Raising arms above +0.04 m -> smooth upward pull (-0.35..-1.0).
    // - Exiting Dive Bomb -> 550 ms full pull-up (-1.0) to swoop back into gliding.
    float glide_pitch(const InputSnapshot& input, const CapeFrame& frame, uint64_t now) {
        const float headY = frame.head.pose.position.y;
        const float avgY = ((input.hands[0].grip.value.position.y - headY) +
                            (input.hands[1].grip.value.position.y - headY)) * 0.5f;
        if (avgY < -0.08f) {
            wasPitchingDown_ = true;
            pullUpUntil_ = 0;
            const float t = std::clamp((-0.08f - avgY) / 0.27f, 0.f, 1.f);
            return 0.35f + 0.65f * t;
        }
        if (wasPitchingDown_) {
            wasPitchingDown_ = false;
            pullUpUntil_ = now + 400;
            pullUpStrength_ = -0.80f;
        }
        float upPitch = 0.f;
        if (avgY >= 0.04f) {
            const float t = std::clamp((avgY - 0.04f) / 0.16f, 0.f, 1.f);
            upPitch = -(0.35f + 0.65f * t);
        }
        if (pullUpUntil_ && now < pullUpUntil_)
            return (std::min)(upPitch, pullUpStrength_);
        pullUpUntil_ = 0;
        return upPitch;
    }
    CapeInput require_release() {
        pullUpUntil_ = 0;
        wasPitchingDown_ = false;
        phase_ = Phase::ReleaseBoth;
        return {};
    }

    Phase phase_ = Phase::Idle;
    uintptr_t pawn_ = 0;
    uint64_t lastTick_ = 0, deadline_ = 0, pullUpUntil_ = 0;
    float pullUpStrength_ = 0.f;
    bool wasPitchingDown_ = false;
    bool diveArmed_ = false;
};
}
