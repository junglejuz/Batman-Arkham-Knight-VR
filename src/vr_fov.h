#pragma once
#include <cmath>
#include <cstdint>

struct AkvrFovAngles
{
    float left = 0.0f;
    float right = 0.0f;
    float up = 0.0f;
    float down = 0.0f;
};

inline float akvr_clamp_fov_scale(float scale)
{
    if (!std::isfinite(scale)) return 1.0f;
    if (scale < 0.65f) return 0.65f;
    if (scale > 1.0f) return 1.0f;
    return scale;
}

inline bool akvr_fov_valid(const AkvrFovAngles& f)
{
    return std::isfinite(f.left) && std::isfinite(f.right) &&
           std::isfinite(f.up) && std::isfinite(f.down) &&
           f.right > f.left + 0.05f && f.up > f.down + 0.05f &&
           f.left > -1.55f && f.right < 1.55f &&
           f.down > -1.55f && f.up < 1.55f;
}

// Uniformly scale all four frustum edge tangents by `scale` (0.65..1.00).
// Preserves the horizontal-to-vertical tangent aspect ratio so eye pixels stay square.
inline AkvrFovAngles akvr_scale_fov_tangents(const AkvrFovAngles& in, float scale)
{
    if (!akvr_fov_valid(in)) return in;
    const float s = akvr_clamp_fov_scale(scale);
    if (s >= 0.9999f) return in;
    return AkvrFovAngles{
        std::atan(std::tan(in.left) * s),
        std::atan(std::tan(in.right) * s),
        std::atan(std::tan(in.up) * s),
        std::atan(std::tan(in.down) * s)
    };
}

// True per-eye half-FOV (radians) for engine stereo, matching the lens actually rendered.
// lensMode 2 = centred turned-eye lens; lensMode 1 = off-axis asymmetric lens.
inline bool akvr_engine_stereo_eye_half_fov(const AkvrFovAngles& eye, int lensMode,
                                            float& outHalfH, float& outHalfV)
{
    if (!akvr_fov_valid(eye)) return false;
    float hH = 0.0f, hV = 0.0f;
    if (lensMode == 2)
    {
        hH = 0.5f * (eye.right - eye.left);
        hV = 0.5f * (eye.up - eye.down);
    }
    else
    {
        hH = std::atan(0.5f * (std::tan(eye.right) - std::tan(eye.left)));
        hV = std::atan(0.5f * (std::tan(eye.up) - std::tan(eye.down)));
    }
    if (!std::isfinite(hH) || !std::isfinite(hV) || hH <= 0.05f || hV <= 0.05f ||
        hH >= 1.55f || hV >= 1.55f)
        return false;
    outHalfH = hH;
    outHalfV = hV;
    return true;
}

// Cyclopean HUD frustum for engine stereo: matches each eye's actual horizontal span
// (rather than inflating both sides to the outer edge) and preserves the headset's
// real vertical asymmetry (up/down) so the HUD stays centered in the visible lens.
inline bool akvr_engine_stereo_hud_fov(const AkvrFovAngles& leftEye, const AkvrFovAngles& rightEye,
                                       int lensMode, AkvrFovAngles& outHud)
{
    float hL = 0.0f, vL = 0.0f, hR = 0.0f, vR = 0.0f;
    if (!akvr_engine_stereo_eye_half_fov(leftEye, lensMode, hL, vL) ||
        !akvr_engine_stereo_eye_half_fov(rightEye, lensMode, hR, vR))
        return false;
    const float hH = 0.5f * (hL + hR);
    outHud.left = -hH;
    outHud.right = hH;
    outHud.up = 0.5f * (leftEye.up + rightEye.up);
    outHud.down = 0.5f * (leftEye.down + rightEye.down);
    return akvr_fov_valid(outHud);
}

// Average pixels-per-degree (PPD) across an eye's rendered image and angular span.
inline bool akvr_ppd_estimate(uint32_t eyeW, uint32_t eyeH, const AkvrFovAngles& eye,
                              float& outPpdH, float& outPpdV)
{
    if (eyeW == 0 || eyeH == 0 || !akvr_fov_valid(eye)) return false;
    constexpr float kRadToDeg = 180.0f / 3.14159265f;
    const float degH = (eye.right - eye.left) * kRadToDeg;
    const float degV = (eye.up - eye.down) * kRadToDeg;
    if (degH <= 1.0f || degV <= 1.0f) return false;
    outPpdH = static_cast<float>(eyeW) / degH;
    outPpdV = static_cast<float>(eyeH) / degV;
    return std::isfinite(outPpdH) && std::isfinite(outPpdV);
}
