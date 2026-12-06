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
        } else lease_.store(0);
        raw_.publish(sample);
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
};
}
