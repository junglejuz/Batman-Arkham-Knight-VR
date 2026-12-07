#pragma once
#include "openxr_input.h"
#include "../core/atomic_snapshot.h"
#include <cmath>

namespace akvr::input {
class ForearmWheelInput {
    struct Axes { uint64_t tick; XrVector2f hands[2]; unsigned valid; };
    AtomicSnapshot<Axes> raw_;
    // Low bit identifies the hand. The lease expires if the managed session stops ticking.
    std::atomic<uint64_t> lease_{0};
    static constexpr uint64_t leaseMs = 150;
    struct MissionAxes { uint64_t tick; XrVector2f stick; unsigned confirm; int hand; };
    AtomicSnapshot<MissionAxes> missionRaw_;
    std::atomic<uint64_t> missionLease_{0};
    unsigned missionConfirm_ = 0;
    int missionHand_ = -1;
    bool missionGrip_ = false, missionTrigger_ = false;
    unsigned blockedTriggers_ = 0;
public:
    void route(InputSnapshot& gameplay, uint64_t now, bool onFoot) {
        Axes sample{};
        sample.tick = now;
        if (gameplay.ready && gameplay.focused && onFoot) {
            for (unsigned hand = 0; hand < 2; ++hand) {
                const auto& stick = gameplay.hands[hand].stick;
                if (stick.active && std::isfinite(stick.value.x) && std::isfinite(stick.value.y)) {
                    sample.valid |= 1u << hand;
                    sample.hands[hand] = stick.value;
                }
            }
            const auto lease = lease_.load();
            if ((lease >> 1) > now) gameplay.hands[lease & 1].stick.value = {};
            route_mission(gameplay, sample, now);
        } else {
            lease_.store(0);
            missionLease_.store(0);
            missionHand_ = -1;
            missionGrip_ = false;
            missionRaw_.publish({});
        }
        for (unsigned hand = 0; hand < 2; ++hand) {
            const unsigned bit = 1u << hand;
            const bool captured = missionGrip_ && missionHand_ == static_cast<int>(hand);
            if (!captured && !(blockedTriggers_ & bit)) continue;
            auto& trigger = gameplay.hands[hand].trigger;
            if (trigger.active && std::isfinite(trigger.value) && trigger.value <= .10f)
                blockedTriggers_ &= ~bit;
            if (captured || (blockedTriggers_ & bit)) trigger.value = 0.f;
        }
        raw_.publish(sample);
    }

    bool read_mission(int hand, uint64_t now, float* x, float* y, unsigned* confirm) {
        if (hand < 0 || hand > 1) { missionLease_.store(0); return false; }
        missionLease_.store(((now + leaseMs) << 1) | static_cast<unsigned>(hand));
        MissionAxes sample{};
        if (!x || !y || !confirm || !missionRaw_.read(sample) || !sample.tick ||
            sample.hand != hand || now < sample.tick || now - sample.tick > leaseMs) return false;
        *x = sample.stick.x;
        *y = sample.stick.y;
        *confirm = sample.confirm;
        return true;
    }

    bool read(int hand, uint64_t now, float* x, float* y) {
        if (hand < 0 || hand > 1) { lease_.store(0); return false; }
        Axes sample{};
        if (!x || !y || !raw_.read(sample) || !(sample.valid & (1u << hand)) ||
            now < sample.tick || now - sample.tick > leaseMs) return false;
        lease_.store(((now + leaseMs) << 1) | static_cast<unsigned>(hand));
        *x = sample.hands[hand].x;
        *y = sample.hands[hand].y;
        return true;
    }

private:
    void route_mission(InputSnapshot& gameplay, const Axes& sample, uint64_t now) {
        const auto lease = missionLease_.load();
        const int hand = (lease >> 1) > now ? static_cast<int>(lease & 1) : -1;
        if (hand < 0) {
            missionHand_ = -1;
            missionGrip_ = false;
            missionRaw_.publish({});
            return;
        }
        auto& control = gameplay.hands[hand];
        if (missionHand_ != hand) {
            missionHand_ = hand;
            missionGrip_ = false;
            missionTrigger_ = false;
        }
        const bool grip = (sample.valid & (1u << hand)) && control.squeeze.active &&
            std::isfinite(control.squeeze.value) && control.squeeze.value >= (missionGrip_ ? .45f : .65f);
        const auto& trigger = control.trigger;
        const bool pulled = trigger.active && std::isfinite(trigger.value) &&
            trigger.value >= (missionTrigger_ ? .40f : .65f);
        if (grip && missionGrip_ && pulled && !missionTrigger_) ++missionConfirm_;
        missionTrigger_ = pulled;
        missionGrip_ = grip;
        if (grip) {
            if (trigger.active && trigger.value > .10f) blockedTriggers_ |= 1u << hand;
            missionRaw_.publish({now, sample.hands[hand], missionConfirm_, hand});
            for (auto& input : gameplay.hands) {
                input.stick.value = {};
                input.stickClick.value = false;
            }
        } else missionRaw_.publish({});
    }
};
}
