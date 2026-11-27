#pragma once

#include <cmath>

namespace akvr::body {

inline void place_body_offset(float position[3], const float root[3], const float offset[3], float yaw) {
    const float c = std::cos(yaw), s = std::sin(yaw);
    position[0] = root[0] + c * offset[0] - s * offset[1];
    position[1] = root[1] + s * offset[0] + c * offset[1];
    position[2] = root[2] + offset[2];
}

inline float smoothstep01(float t) {
    if (t <= 0.f) return 0.f;
    if (t >= 1.f) return 1.f;
    return t * t * (3.f - 2.f * t);
}

struct LocomotionBob {
    void reset() { hasAnchor_ = false; hasGroundZ_ = false; interrupt(); }
    void interrupt() { standingSeconds_ = 0.f; poseWeight_ = 0.f; reset_step(); }

    // Use the same pawn-relative offset throughout grounded movement and idle.
    // Low poses follow the animation and cannot seed the standing offset.
    // When groundZ (e.g. mesh world origin Z) is provided, use it for the
    // upright Z reference so UE3's instantaneous crouch capsule-height shift on
    // pawn Location.Z does not teleport the camera during crouch transitions.
    // Return true only when the matching standing torso anchor can be applied.
    bool stabilize(float center[3], const float root[3], float yaw, bool standing, float dt,
                   bool lowPose = false, float groundZ = NAN, bool smoothSteps = false) {
        const bool validGroundZ = std::isfinite(groundZ);
        if (!hasAnchor_) {
            if (lowPose || !standing || !(dt > 0.f && dt <= .1f)) interrupt();
            else standingSeconds_ += dt;
            if (standingSeconds_ < .2f) return false;
            const float c = std::cos(yaw), s = std::sin(yaw);
            const float dx = center[0] - root[0], dy = center[1] - root[1];
            local_[0] = c * dx + s * dy;
            local_[1] = -s * dx + c * dy;
            local_[2] = center[2] - root[2];
            if (validGroundZ) {
                groundZOffset_ = center[2] - groundZ;
                hasGroundZ_ = true;
            } else {
                hasGroundZ_ = false;
            }
            hasAnchor_ = true;
            if (smoothSteps && validGroundZ) previousStepZ_ = center[2];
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
        if (validGroundZ && hasGroundZ_) {
            upright[2] = groundZ + groundZOffset_;
        }
        if (smoothSteps && validGroundZ && !lowPose && poseWeight_ == 0.f && dt > 0.f && dt <= .1f) {
            const float change = upright[2] - previousStepZ_;
            // Ease small elevation changes in either direction. Rebase at cuts
            // and keep the vertical offset bounded on consecutive steps.
            stepOffset_ = std::fabs(change) <= 24.f
                ? std::fmax(-16.f, std::fmin(16.f, stepOffset_ - change)) * std::exp(-dt / .065f) : 0.f;
            previousStepZ_ = upright[2];
            upright[2] += stepOffset_;
        } else reset_step();
        const float blend = smoothstep01(poseWeight_);
        for (int axis = 0; axis < 3; ++axis)
            center[axis] += (upright[axis] - center[axis]) * (1.f - blend);
        return !lowPose && poseWeight_ == 0.f;
    }

    const float* local_offset() const { return local_; }
    float step_offset() const { return stepOffset_; }

private:
    void reset_step() { previousStepZ_ = NAN; stepOffset_ = 0.f; }
    float local_[3] = {};
    float groundZOffset_ = 0.f;
    float standingSeconds_ = 0.f;
    float poseWeight_ = 0.f;
    float previousStepZ_ = NAN;
    float stepOffset_ = 0.f;
    bool hasAnchor_ = false;
    bool hasGroundZ_ = false;
};

struct CrouchOffsetBlender {
    void reset() { weight_ = 0.f; }

    float step(bool active, float dt) {
        if (dt > 0.f && dt <= .1f) {
            constexpr float kTransitionSeconds = .18f;
            const float delta = dt / kTransitionSeconds;
            weight_ = active ? std::fmin(1.f, weight_ + delta) : std::fmax(0.f, weight_ - delta);
        } else {
            weight_ = active ? 1.f : 0.f;
        }
        return smoothstep01(weight_);
    }

private:
    float weight_ = 0.f;
};

}
