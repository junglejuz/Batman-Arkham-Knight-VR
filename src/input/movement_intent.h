#pragma once
#include "openxr_input.h"
#include "directional_movement.h"
#include "../core/atomic_snapshot.h"

namespace akvr::input {
enum class MovementState { unavailable, moving, neutral };

// Keep the physical VR movement direction alive across the engine's input
// reset. This is logical input, before per-axis native deadzone compensation.
class MovementIntent {
    struct Sample { uint64_t tick=0, interruption=0; XrVector2f axes{}; MovementState state{}; };
    akvr::AtomicSnapshot<Sample> sample_;
public:
    void publish(const InputSnapshot& input, uint64_t tick, uint64_t interruption,
                 bool gameplay, bool orient, bool headingValid, float heading, float deadzone) {
        XrVector2f axes=input.hands[0].stick.value;
        const float length=std::hypot(axes.x,axes.y);
        const bool valid=gameplay && input.ready && input.focused && input.hands[0].stick.active &&
            std::isfinite(length) && std::isfinite(deadzone) &&
            (!orient || (headingValid && std::isfinite(heading)));
        MovementState state=MovementState::unavailable;
        if(valid) {
            if(length>deadzone && length>1e-6f) {
                state=MovementState::moving;
                axes.x/=length; axes.y/=length;
                if(orient) axes=orient_stick(axes,heading);
            } else state=MovementState::neutral;
        }
        sample_.publish({tick,interruption,state==MovementState::moving ? axes : XrVector2f{},state});
    }
    MovementState read_state(uint64_t now, uint64_t interruption, XrVector2f& axes) const {
        axes={}; Sample s{};
        if(!sample_.read(s) || s.interruption!=interruption || !s.tick ||
           now<s.tick || now-s.tick>100) return MovementState::unavailable;
        axes=s.axes;
        return s.state;
    }
    bool read(uint64_t now, uint64_t interruption, XrVector2f& axes) const {
        return read_state(now,interruption,axes)==MovementState::moving;
    }
};
}
