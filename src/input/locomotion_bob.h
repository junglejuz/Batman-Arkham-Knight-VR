#pragma once

#include <cmath>
#include <cstdint>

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

// The native pair can release while Batman is still crouched. Measure the rise
// relative to his capsule so travel over the ground does not prolong recovery.
struct KickHeadRecovery {
    bool armed = false;
    std::uint64_t lastImpact = 0, lastMotion = 0;
    float heightAtMotion = 0.f;

    bool update(std::uint64_t now, float heightCm, bool impact) {
        if (impact) {
            armed = true;
            lastImpact = lastMotion = now;
            heightAtMotion = heightCm;
            return true;
        }
        if (!armed) return false;
        if (std::fabs(heightCm - heightAtMotion) >= 1.5f) {
            heightAtMotion = heightCm;
            lastMotion = now;
        }
        const auto elapsed = now - lastImpact;
        if (elapsed >= 2000 || (elapsed >= 700 && now - lastMotion >= 180))
            armed = false;
        return armed;
    }
};

// Blend the authored approach viewpoint before the independent stereo/HMD transforms.
struct KickApproachEye {
    float correction[3]{};
    void apply(float eye[3], const float* goal, float dt) {
        const float blend = 1.f - std::exp(-std::fmin(.1f, std::fmax(0.f, dt)) / (goal ? .055f : .085f));
        for (int i = 0; i < 3; ++i) {
            const float desired = goal ? goal[i] - eye[i] : 0.f;
            correction[i] += (desired - correction[i]) * blend;
            eye[i] += correction[i];
        }
    }
};

struct KickLandingEye {
    float previousSide = 0.f, heldSide = 0.f, weight = 0.f;
    bool valid = false, holding = false;

    void apply(float eye[3], const float root[3], float yaw, bool kick, float dt) {
        const float rx = -std::sin(yaw), ry = std::cos(yaw);
        const float side = (eye[0] - root[0]) * rx + (eye[1] - root[1]) * ry;
        if (kick && !holding) heldSide = valid ? previousSide : side;
        holding = kick;
        weight = kick ? 1.f : std::fmax(0.f, weight - std::fmax(0.f, dt) / .22f);
        const float correction = (heldSide - side) * smoothstep01(weight);
        eye[0] += correction * rx;
        eye[1] += correction * ry;
        previousSide = side + correction;
        valid = true;
    }
};

struct LandingEyeBlend {
    void reset() { *this = {}; }

    void apply(float eye[3], const float root[3], bool landing, float dt) {
        if (landing) {
            for (int axis = 0; axis < 3; ++axis) lastOffset_[axis] = eye[axis] - root[axis];
            wasLanding_ = true;
            remaining_ = 0.f;
            return;
        }
        constexpr float seconds = .24f;
        if (wasLanding_) {
            for (int axis = 0; axis < 3; ++axis)
                correction_[axis] = root[axis] + lastOffset_[axis] - eye[axis];
            remaining_ = seconds;
            wasLanding_ = false;
        }
        if (remaining_ <= 0.f) return;
        float weight = smoothstep01(remaining_ / seconds);
        for (int axis = 0; axis < 3; ++axis) eye[axis] += correction_[axis] * weight;
        if (dt > 0.f) remaining_ = std::fmax(0.f, remaining_ - dt);
    }

private:
    float lastOffset_[3] = {}, correction_[3] = {}, remaining_ = 0.f;
    bool wasLanding_ = false;
};

struct LocomotionBob {
    void reset() { hasAnchor_ = false; hasGroundZ_ = false; reset_crouch(); interrupt(); }
    void interrupt() { standingSeconds_ = 0.f; poseWeight_ = 0.f; reset_crouch(); reset_step(); }

    // Use the same pawn-relative offset throughout grounded movement and idle.
    // Low poses follow the animation and cannot seed the standing offset.
    // When groundZ (e.g. mesh world origin Z) is provided, use it for the
    // upright Z reference so UE3's instantaneous crouch capsule-height shift on
    // pawn Location.Z does not teleport the camera during crouch transitions.
    // When stabilizeLowPose is true (grounded crouch), once the crouch transition
    // completes, anchor the crouched eye to a pawn-relative offset to eliminate
    // crouch-walking head bob while preserving smooth stand/crouch transitions.
    // Return true only when the matching standing torso anchor can be applied.
    bool stabilize(float center[3], const float root[3], float yaw, bool standing, float dt,
                   bool lowPose = false, float groundZ = NAN, bool smoothSteps = false,
                   bool stabilizeLowPose = false, bool snapToLowPose = false) {
        const bool validGroundZ = std::isfinite(groundZ);
        if (!hasAnchor_) {
            if (lowPose || !(dt > 0.f && dt <= .1f)) { interrupt(); return false; }
            // Seed the upright anchor immediately (even if already moving at combat-challenge start)
            // so head-bob stabilization and g_fpTorsoAnchor are active from frame 1, then gently
            // refine to the exact standing height once standing still.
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

        if (lowPose && snapToLowPose) {
            poseWeight_ = 1.f;
        } else if (dt > 0.f && dt <= .1f) {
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

        if (!stabilizeLowPose && (lowPose || poseWeight_ <= 0.f)) {
            reset_crouch();
        }
        if (lowPose && stabilizeLowPose && poseWeight_ >= 0.999f) {
            const float c = std::cos(yaw), s = std::sin(yaw);
            const float dx = center[0] - root[0], dy = center[1] - root[1];
            const float sampleLocal[3] = {c * dx + s * dy, -s * dx + c * dy, center[2] - root[2]};
            if (!hasCrouchAnchor_) {
                for (int axis = 0; axis < 3; ++axis) crouchLocal_[axis] = sampleLocal[axis];
                if (validGroundZ) {
                    crouchGroundZOffset_ = center[2] - groundZ;
                    hasCrouchGroundZ_ = true;
                } else {
                    hasCrouchGroundZ_ = false;
                }
                hasCrouchAnchor_ = true;
                crouchWeight_ = 0.f;
                if (smoothSteps && validGroundZ) previousStepZ_ = center[2];
            } else if (standing && dt > 0.f && dt <= .1f) {
                const float a = 1.f - std::exp(-dt / .25f);
                for (int axis = 0; axis < 3; ++axis)
                    crouchLocal_[axis] += (sampleLocal[axis] - crouchLocal_[axis]) * a;
                if (validGroundZ && hasCrouchGroundZ_)
                    crouchGroundZOffset_ += ((center[2] - groundZ) - crouchGroundZOffset_) * a;
            }
            if (dt > 0.f && dt <= .1f)
                crouchWeight_ = std::fmin(1.f, crouchWeight_ + dt / .10f);
            else
                crouchWeight_ = 1.f;
        } else if (!lowPose && poseWeight_ <= 0.f) {
            reset_crouch();
        }

        if (hasCrouchAnchor_ && (lowPose || poseWeight_ > 0.f)) {
            float crouchedPos[3];
            place_body_offset(crouchedPos, root, crouchLocal_, yaw);
            if (validGroundZ && hasCrouchGroundZ_) {
                crouchedPos[2] = groundZ + crouchGroundZOffset_;
            }
            if (smoothSteps && validGroundZ && lowPose && poseWeight_ >= 0.999f && dt > 0.f && dt <= .1f) {
                if (!std::isfinite(previousStepZ_)) previousStepZ_ = crouchedPos[2];
                const float change = crouchedPos[2] - previousStepZ_;
                stepOffset_ = std::fabs(change) <= 24.f
                    ? std::fmax(-16.f, std::fmin(16.f, stepOffset_ - change)) * std::exp(-dt / .065f) : 0.f;
                previousStepZ_ = crouchedPos[2];
                crouchedPos[2] += stepOffset_;
            } else if (lowPose) {
                reset_step();
            }
            const float crouchBlend = smoothstep01(crouchWeight_);
            for (int axis = 0; axis < 3; ++axis)
                center[axis] += (crouchedPos[axis] - center[axis]) * crouchBlend;
        }

        if (validGroundZ && !lowPose && poseWeight_ == 0.f && dt > 0.f && dt <= .1f) {
            if (smoothSteps) {
                if (!std::isfinite(previousStepZ_)) previousStepZ_ = upright[2];
                const float change = upright[2] - previousStepZ_;
                // Ease small elevation changes in either direction. Rebase at cuts
                // and keep the vertical offset bounded on consecutive steps.
                stepOffset_ = std::fabs(change) <= 24.f
                    ? std::fmax(-16.f, std::fmin(16.f, stepOffset_ - change)) * std::exp(-dt / .065f) : 0.f;
                previousStepZ_ = upright[2];
            } else {
                // Smoothly decay any remaining step offset when airborne and clear previousStepZ_
                // so the first frame of landing re-seeds cleanly instead of bouncing as a curb step.
                stepOffset_ *= std::exp(-dt / .065f);
                if (std::fabs(stepOffset_) < 0.05f) stepOffset_ = 0.f;
                previousStepZ_ = NAN;
            }
            upright[2] += stepOffset_;
        } else if (!hasCrouchAnchor_) {
            reset_step();
        }
        const float blend = smoothstep01(poseWeight_);
        for (int axis = 0; axis < 3; ++axis)
            center[axis] += (upright[axis] - center[axis]) * (1.f - blend);
        return !lowPose && poseWeight_ == 0.f;
    }

    const float* local_offset() const { return local_; }
    float step_offset() const { return stepOffset_; }

private:
    void reset_step() { previousStepZ_ = NAN; stepOffset_ = 0.f; }
    void reset_crouch() { hasCrouchAnchor_ = false; hasCrouchGroundZ_ = false; crouchWeight_ = 0.f; }
    float local_[3] = {};
    float groundZOffset_ = 0.f;
    float crouchLocal_[3] = {};
    float crouchGroundZOffset_ = 0.f;
    float crouchWeight_ = 0.f;
    float standingSeconds_ = 0.f;
    float poseWeight_ = 0.f;
    float previousStepZ_ = NAN;
    float stepOffset_ = 0.f;
    bool hasAnchor_ = false;
    bool hasGroundZ_ = false;
    bool hasCrouchAnchor_ = false;
    bool hasCrouchGroundZ_ = false;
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
