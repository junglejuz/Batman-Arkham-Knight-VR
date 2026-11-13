#pragma once

#include <algorithm>
#include <cmath>

namespace akvr::body {

struct LocomotionBob {
    void reset() { *this = {}; }

    // Center excludes the user's face/height offsets and headset displacement.
    // Only the bone-driven part of the camera should be held during a stride.
    bool stabilize(float center[3], const float root[3], float yaw, float speedSquared, float dt) {
        if (!(dt > 0.0f && dt <= 0.5f)) {
            reset();
            dt = 0.0f;
        }
        if (!std::isfinite(speedSquared)) {
            reset();
            return false;
        }

        const bool wasMoving = moving_;
        moving_ = wasMoving ? speedSquared > 25.0f : speedSquared >= 100.0f;
        const float c = std::cos(yaw), s = std::sin(yaw);
        if (!hasAnchor_ || (!moving_ && blend_ == 0.0f)) {
            const float dx = center[0] - root[0], dy = center[1] - root[1];
            local_[0] = c * dx + s * dy;
            local_[1] = -s * dx + c * dy;
            local_[2] = center[2] - root[2];
            hasAnchor_ = true;
        }

        const float step = dt / 0.15f;
        blend_ = std::clamp(blend_ + (moving_ ? step : -step), 0.0f, 1.0f);
        if (blend_ == 0.0f) {
            clearance_ = holdSeconds_ = 0.0f;
            return false;
        }

        const float stable[3] = {
            root[0] + c * local_[0] - s * local_[1],
            root[1] + s * local_[0] + c * local_[1],
            root[2] + local_[2]
        };
        for (int axis = 0; axis < 3; ++axis) center[axis] += (stable[axis] - center[axis]) * blend_;
        return true;
    }

    // Preserve room for the animated cowl when a running pose leans into the
    // stabilized view. Hold the peak briefly so clearance does not follow each stride.
    void clear_cowl(float eye[3], const float center[3], const float head[3], float pawnYaw, float unitsPerCm,
                    float forwardCm, float dt) {
        if (blend_ == 0.0f || !(unitsPerCm > 0.0f) || !(dt > 0.0f && dt <= 0.5f)) {
            clearance_ = holdSeconds_ = 0.0f;
            return;
        }
        const float c = std::cos(pawnYaw), s = std::sin(pawnYaw);
        const float ahead = ((eye[0] - head[0]) * c + (eye[1] - head[1]) * s) / unitsPerCm;
        const float lean = ((head[0] - center[0]) * c + (head[1] - center[1]) * s) / unitsPerCm;
        const float margin = std::clamp(forwardCm, 0.0f, 18.0f);
        const float needed = std::clamp(margin - ahead, 0.0f, std::clamp(lean, 0.0f, 35.0f));
        if (needed >= clearance_) {
            clearance_ = needed;
            holdSeconds_ = 0.25f;
        } else if (holdSeconds_ > 0.0f) {
            holdSeconds_ -= dt;
        } else {
            clearance_ = (std::max)(needed, clearance_ - 18.0f * dt);
        }
        // A lowered viewpoint can sit below the cowl. Fade the push out as
        // the eye moves from 20 to 40 cm below the animated head.
        const float below = (head[2] - eye[2]) / unitsPerCm;
        const float nearCowl = std::clamp((40.0f - below) / 20.0f, 0.0f, 1.0f);
        const float push = clearance_ * blend_ * nearCowl * unitsPerCm;
        eye[0] += c * push;
        eye[1] += s * push;
    }

private:
    float local_[3] = {};
    float blend_ = 0.0f;
    float clearance_ = 0.0f;
    float holdSeconds_ = 0.0f;
    bool hasAnchor_ = false;
    bool moving_ = false;
};

}
