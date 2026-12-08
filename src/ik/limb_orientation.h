#pragma once
#include "two_bone.h"

namespace akvr::ik {

inline constexpr float maxArmTrimDeg = 180.f;

inline Quat multiply(Quat a, Quat b) noexcept {
    const Vec3 av{a.x, a.y, a.z}, bv{b.x, b.y, b.z};
    const Vec3 xyz = av*b.w + bv*a.w + cross(av, bv);
    return {xyz.x, xyz.y, xyz.z, a.w*b.w - dot(av, bv)};
}

// Rebase a submitted wrist for a small elevation change only. Component X/Y
// still ride with the pawn, so normal walking does not inherit world-space lag.
inline Vec3 step_effector_delta(float elevation, float scale, Quat component) noexcept {
    Quat rotation{};
    if (!std::isfinite(elevation) || std::fabs(elevation) < .05f || std::fabs(elevation) > 24.f ||
        !std::isfinite(scale) || scale < .25f || scale > 4.f || !unit(component, rotation))
        return {};
    const Vec3 axis{-rotation.x, -rotation.y, -rotation.z};
    // Match LocomotionBob's first-frame step smoothing (exp(-16ms / 65ms) ~= 0.78) so
    // the wrist does not overshoot the smoothed camera Z by 22% on floor steps/curbs.
    const Vec3 vertical{0.f, 0.f, -(elevation * 0.78f) / scale};
    const Vec3 twice = cross(axis, vertical) * 2.f;
    return vertical + twice * rotation.w + cross(axis, twice);
}

inline Vec3 planted_effector_delta(Vec3 authoredOrigin, Vec3 liveOrigin, float scale, Quat component) noexcept {
    const Vec3 delta = authoredOrigin - liveOrigin;
    Quat rotation{};
    if (!finite(delta) || dot(delta, delta) > 100.f * 100.f ||
        !std::isfinite(scale) || scale < .25f || scale > 4.f || !unit(component, rotation))
        return {};
    return rotate({-rotation.x, -rotation.y, -rotation.z, rotation.w}, delta * (1.f / scale));
}

inline Vec3 held_world_effector_delta(Vec3 meshOrigin, Vec3 meshOffset, float scale,
                                     Quat component, Vec3 settledPawnRoot) noexcept {
    Quat rotation{};
    if (!std::isfinite(scale) || scale < .25f || scale > 4.f || !unit(component, rotation))
        return {};
    const Vec3 evaluateRoot = meshOrigin - rotate(rotation, meshOffset * scale);
    const Vec3 delta = evaluateRoot - settledPawnRoot;
    // Bound mismatches from stale or discontinuous transforms.
    return finite(delta) && dot(delta, delta) <= 160.f * 160.f ? delta : Vec3{};
}

inline bool roll_segment(Vec3 segment, float degrees, Quat& rotation) noexcept {
    Vec3 axis{};
    if (!std::isfinite(degrees) || degrees == 0.f || !unit(segment, axis)) return false;
    const float half = std::remainder(degrees, 360.f) * .00872664626f;
    const float sine = std::sin(half);
    return unit(multiply({axis.x*sine, axis.y*sine, axis.z*sine, std::cos(half)}, rotation), rotation);
}

struct LimbTwist {
    float previous = 0.f;
    float continuous = 0.f;
    bool valid = false;

    float update(float axial, float scalar) noexcept {
        // Swing perpendicular to the segment can leave no measurable twist.
        if (axial * axial + scalar * scalar < .0025f) return continuous;
        constexpr float turn = 6.28318530718f;
        const float angle = std::remainder(2.f * std::atan2(axial, scalar), turn);
        continuous = valid ? continuous + std::remainder(angle - previous, turn) : angle;
        previous = angle;
        valid = true;
        return continuous;
    }
};

// Follow wrist roll around the shoulder-to-elbow axis. Bound the automatic
// part independently so even a large manual trim leaves room for movement.
inline float upper_arm_follow_degrees(float wristRollRadians) noexcept {
    return 55.f * std::tanh(wristRollRadians * .52f / .959931089f);
}

// Component-space orientations. Share only axial roll with the forearm so
// the solved elbow and wrist positions and their bend plane stay intact.
inline bool orient_limb(Vec3 forearmAxis, Quat desiredHand, Quat& forearm, Quat& hand,
                        float twistDegrees = 0.f, LimbTwist* tracking = nullptr) noexcept {
    Vec3 axis{};
    Quat desired{}, solvedHand{}, solvedForearm{};
    if (!unit(forearmAxis, axis) || !unit(desiredHand, desired) ||
        !unit(hand, solvedHand) || !unit(forearm, solvedForearm))
        return false;
    auto delta = multiply(desired, {-solvedHand.x, -solvedHand.y, -solvedHand.z, solvedHand.w});
    LimbTwist singleSample;
    const float roll = (tracking ? *tracking : singleSample).update(dot({delta.x, delta.y, delta.z}, axis), delta.w);
    const float trim = std::isfinite(twistDegrees) ?
        std::clamp(twistDegrees, -maxArmTrimDeg, maxArmTrimDeg) * .0174532925199433f : 0.f;
    const float distributed = tracking ? 1.05f * std::tanh(roll * .4f / 1.05f)
                                       : std::clamp(roll * .4f, -.65f, .65f);
    const float half = .5f * (distributed + trim);
    const float sine = std::sin(half);
    if (!unit(multiply({axis.x*sine, axis.y*sine, axis.z*sine, std::cos(half)}, solvedForearm), forearm))
        return false;
    hand = desired;
    return true;
}

struct CalibratedLimbPose {
    Quat orientation;
    Vec3 target, pole;
    float upperLength, lowerLength;
};
static_assert(sizeof(CalibratedLimbPose) == 48);

inline bool limb_skin_scales(const Chain& native, const CalibratedLimbPose& pose,
    float& upperScale, float& lowerScale) noexcept {
    const float upperLength = length(native.elbow - native.shoulder);
    const float lowerLength = length(native.hand - native.elbow);
    if (!std::isfinite(upperLength) || !std::isfinite(lowerLength) || upperLength < .01f || lowerLength < .01f)
        return false;
    const float upperRatio = pose.upperLength / upperLength;
    const float lowerRatio = pose.lowerLength / lowerLength;
    if (!(upperRatio >= .65f && upperRatio <= 1.80f && lowerRatio >= .65f && lowerRatio <= 1.80f))
        return false;
    upperScale = upperRatio;
    lowerScale = lowerRatio;
    return true;
}

inline bool fit_limb(const Chain& native, const CalibratedLimbPose& pose, Solution& result) noexcept {
    Vec3 upper{}, lower{};
    if (!std::isfinite(pose.upperLength) || !std::isfinite(pose.lowerLength) ||
        pose.upperLength <= 0 || pose.lowerLength <= 0 ||
        !unit(native.elbow - native.shoulder, upper) || !unit(native.hand - native.elbow, lower))
        return false;

    const Vec3 elbow = native.shoulder + upper * pose.upperLength;
    const Chain fitted{native.shoulder, elbow, elbow + lower * pose.lowerLength};
    return solve_two_bone(fitted, pose.target, pose.orientation, pose.pole - native.shoulder, result);
}

}
