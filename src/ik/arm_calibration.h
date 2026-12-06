#pragma once
#include "two_bone.h"

#include <cstdint>

namespace akvr::ik {

struct ArmMeasurements {
    float span = 0;     // Horizontal HMD-to-grip distance in the T-pose, metres.
    float gripForearm = 0; // Legacy estimate retained for saved profiles.
    float wristOffset = .05f; // Grip-to-wrist correction, metres.
};

struct ArmCalibration {
    ArmMeasurements arms[2]{};
    Quat neutralGrip[2]{};
    uint32_t hasNeutralGrip = 0;
    Vec3 forwardGrip[2]{}; // HMD-relative right/up/forward in metres.
};

inline bool valid_calibration(const ArmCalibration& profile) {
    for (auto arm : profile.arms)
        if (!std::isfinite(arm.span) || !std::isfinite(arm.gripForearm) ||
            arm.span < .42f || arm.span > 1.10f ||
            arm.gripForearm < .16f || arm.gripForearm > .55f ||
            arm.gripForearm > arm.span - .12f || !std::isfinite(arm.wristOffset) ||
            arm.wristOffset < 0 || arm.wristOffset > .12f)
            return false;
    if (profile.hasNeutralGrip) {
        for (auto q : profile.neutralGrip) {
            const float norm = q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w;
            if (!std::isfinite(norm) || norm < .98f || norm > 1.02f) return false;
        }
    }
    if (profile.hasNeutralGrip > 2) return false;
    if (profile.hasNeutralGrip == 2)
        for (auto p : profile.forwardGrip)
            if (!finite(p) || p.z < .35f || p.z > 1.f || std::fabs(p.x) > .45f || std::fabs(p.y) > .65f)
                return false;
    return true;
}

class ArmCalibrationCapture {
public:
    enum class Stage { Idle, Straight, Complete, Retry };

    void start() { *this = {}; stage_ = Stage::Straight; }
    void cancel() { *this = {}; }
    Stage stage() const { return stage_; }
    bool active() const { return stage_ == Stage::Straight; }
    bool armed() const { return armed_; }
    float progress() const { return progress_; }

    // Each pose requires release, then a fresh hold with at least 12 samples.
    bool sample(const Vec3 (&hands)[2], bool held, bool released, uint64_t now, ArmCalibration& result,
        const Quat* orientations = nullptr) {
        if (!active()) return false;
        if (lastSample_ && (now < lastSample_ || now - lastSample_ > 125)) samples_ = 0;
        lastSample_ = now;
        if (released) armed_ = true;
        if (!armed_ || !held || !finite(hands[0]) || !finite(hands[1])) {
            samples_ = 0;
            progress_ = 0;
            return false;
        }
        bool moved = length(hands[0] - first_[0]) > .035f || length(hands[1] - first_[1]) > .035f;
        if (orientations)
            for (unsigned i = 0; i < 2; ++i) moved = moved || std::fabs(quat_dot(orientations[i], firstRotation_[i])) < .995f;
        if (!samples_ || moved) {
            started_ = now;
            samples_ = 0;
            for (unsigned i = 0; i < 2; ++i) {
                first_[i] = hands[i];
                sum_[i] = {};
                firstRotation_[i] = orientations ? orientations[i] : Quat{};
                sumRotation_[i] = {0,0,0,0};
            }
        }
        for (unsigned i = 0; i < 2; ++i) {
            sum_[i] = sum_[i] + hands[i];
            if (orientations) {
                const auto q = orientations[i];
                const float sign = quat_dot(q, firstRotation_[i]) < 0 ? -1.f : 1.f;
                auto& sum = sumRotation_[i];
                sum = {sum.x + sign*q.x, sum.y + sign*q.y, sum.z + sign*q.z, sum.w + sign*q.w};
            }
        }
        ++samples_;
        progress_ = std::clamp(float(now - started_) / 650.f, 0.f, 1.f);
        if (now - started_ < 650 || samples_ < 12) return false;

        Vec3 mean[2]{sum_[0] * (1.f/samples_), sum_[1] * (1.f/samples_)};
        samples_ = 0;
        armed_ = false;
        ArmCalibration resultPose{};
        resultPose.hasNeutralGrip = orientations ? 1 : 0;
        bool accepted = true;
        for (unsigned i = 0; i < 2; ++i) {
            const float span = (i ? 1.f : -1.f) * mean[i].x;
            resultPose.arms[i] = {span, span * .45f};
            accepted = accepted && std::fabs(mean[i].z) <= .30f &&
                (!orientations || unit(sumRotation_[i], resultPose.neutralGrip[i]));
        }
        accepted = accepted && valid_calibration(resultPose);
        if (accepted) result = resultPose;
        stage_ = accepted ? Stage::Complete : Stage::Retry;
        return accepted;
    }

private:
    static float quat_dot(Quat a, Quat b) { return a.x*b.x + a.y*b.y + a.z*b.z + a.w*b.w; }
    Stage stage_ = Stage::Idle;
    bool armed_ = false;
    float progress_ = 0;
    uint64_t started_ = 0, lastSample_ = 0;
    unsigned samples_ = 0;
    Vec3 first_[2]{}, sum_[2]{};
    Quat firstRotation_[2]{}, sumRotation_[2]{};
};

}
