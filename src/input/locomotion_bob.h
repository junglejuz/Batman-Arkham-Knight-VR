#pragma once

#include <cmath>

namespace akvr::body {

inline void place_body_offset(float position[3], const float root[3], const float offset[3], float yaw) {
    const float c = std::cos(yaw), s = std::sin(yaw);
    position[0] = root[0] + c * offset[0] - s * offset[1];
    position[1] = root[1] + s * offset[0] + c * offset[1];
    position[2] = root[2] + offset[2];
}

struct LocomotionBob {
    void reset() { hasAnchor_ = false; interrupt(); }
    void interrupt() { standingSeconds_ = 0.f; poseWeight_ = 0.f; }

    // Use the same pawn-relative offset throughout grounded movement and idle.
    // Low poses follow the animation and cannot seed the standing offset.
    // Return true only when the matching standing torso anchor can be applied.
    bool stabilize(float center[3], const float root[3], float yaw, bool standing, float dt,
                   bool lowPose = false) {
        if (!hasAnchor_) {
            if (lowPose || !standing || !(dt > 0.f && dt <= .1f)) interrupt();
            else standingSeconds_ += dt;
            if (standingSeconds_ < .2f) return false;
            const float c = std::cos(yaw), s = std::sin(yaw);
            const float dx = center[0] - root[0], dy = center[1] - root[1];
            local_[0] = c * dx + s * dy;
            local_[1] = -s * dx + c * dy;
            local_[2] = center[2] - root[2];
            hasAnchor_ = true;
            return true;
        }

        if (dt > 0.f && dt <= .1f) {
            constexpr float kPoseTransitionSeconds = .15f;
            const float step = dt / kPoseTransitionSeconds;
            poseWeight_ = lowPose ? std::fmin(1.f, poseWeight_ + step) : std::fmax(0.f, poseWeight_ - step);
        } else {
            poseWeight_ = lowPose ? 1.f : 0.f;
        }
        float upright[3];
        place_body_offset(upright, root, local_, yaw);
        for (int axis = 0; axis < 3; ++axis)
            center[axis] += (upright[axis] - center[axis]) * (1.f - poseWeight_);
        return !lowPose && poseWeight_ == 0.f;
    }

    const float* local_offset() const { return local_; }

private:
    float local_[3] = {};
    float standingSeconds_ = 0.f;
    float poseWeight_ = 0.f;
    bool hasAnchor_ = false;
};

}
