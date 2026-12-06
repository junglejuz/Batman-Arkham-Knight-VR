#pragma once

namespace akvr::input {

// A captured squeeze stays reserved until a tracked release, even if the
// physics hold has already ended. Otherwise it could turn into a grapple.
class CapeGrabInput {
public:
    void interrupt() {
        active_ = 0;
        released_ = 0;
    }

    void sample(unsigned valid, unsigned held, unsigned eligible, unsigned nearby) {
        const unsigned up = valid & ~held;
        reserved_ &= ~up;
        active_ &= valid & held & eligible;
        const unsigned caught = valid & held & eligible & nearby & released_ & ~reserved_;
        active_ |= caught;
        reserved_ |= caught;
        released_ = up;
    }

    unsigned active() const { return active_; }
    unsigned reserved() const { return reserved_; }

private:
    unsigned active_ = 0, reserved_ = 0, released_ = 0;
};

} // namespace akvr::input
