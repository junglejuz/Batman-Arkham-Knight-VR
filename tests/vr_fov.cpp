#include "../src/vr_fov.h"
#include <cmath>
#include <cstdio>
#include <limits>

int main()
{
    int failed = 0;
    auto check = [&](bool ok, const char* label) {
        if (!ok) { std::fprintf(stderr, "FAIL: %s\n", label); ++failed; }
    };
    auto near = [](float a, float b, float eps = 0.0005f) {
        return std::fabs(a - b) < eps;
    };

    constexpr float kDegToRad = 3.14159265f / 180.0f;
    constexpr float kRadToDeg = 180.0f / 3.14159265f;

    // Quest 3-like asymmetric per-eye frusta (left and mirrored right).
    const AkvrFovAngles left{
        -49.34f * kDegToRad, 35.36f * kDegToRad,
         39.43f * kDegToRad, -50.57f * kDegToRad
    };
    const AkvrFovAngles right{
        -35.36f * kDegToRad, 49.34f * kDegToRad,
         39.43f * kDegToRad, -50.57f * kDegToRad
    };

    // 1. Scale clamping and identity.
    check(near(akvr_clamp_fov_scale(1.25f), 1.0f), "clamp upper bound");
    check(near(akvr_clamp_fov_scale(0.30f), 0.65f), "clamp lower bound");
    check(near(akvr_clamp_fov_scale(std::numeric_limits<float>::quiet_NaN()), 1.0f), "clamp NaN");

    const AkvrFovAngles id = akvr_scale_fov_tangents(left, 1.0f);
    check(near(id.left, left.left) && near(id.right, left.right) &&
          near(id.up, left.up) && near(id.down, left.down), "scale 1.0 is identity");

    // 2. Uniform tangent scaling preserves exact aspect ratio (square pixels).
    const float origAspect = (std::tan(left.right) - std::tan(left.left)) /
                             (std::tan(left.up) - std::tan(left.down));
    const float scales[] = {0.95f, 0.90f, 0.85f, 0.75f, 0.65f};
    for (float s : scales)
    {
        const AkvrFovAngles sc = akvr_scale_fov_tangents(left, s);
        const float scaledAspect = (std::tan(sc.right) - std::tan(sc.left)) /
                                   (std::tan(sc.up) - std::tan(sc.down));
        check(near(scaledAspect, origAspect, 0.0001f), "tangent scaling preserves aspect ratio");
        check((sc.right - sc.left) < (left.right - left.left), "scaling narrows horizontal FOV");
        check((sc.up - sc.down) < (left.up - left.down), "scaling narrows vertical FOV");
    }

    // 3. Engine stereo true eye half-FOV does NOT inflate to outer edge (49.34 deg).
    float hH2 = 0.0f, hV2 = 0.0f;
    check(akvr_engine_stereo_eye_half_fov(left, 2, hH2, hV2), "lensmode 2 eye half-FOV valid");
    check(near(hH2 * kRadToDeg, 42.35f, 0.01f), "lensmode 2 halfH matches true eye half-angle");
    check(near(hV2 * kRadToDeg, 45.00f, 0.01f), "lensmode 2 halfV matches true eye half-angle");

    float hH1 = 0.0f, hV1 = 0.0f;
    check(akvr_engine_stereo_eye_half_fov(left, 1, hH1, hV1), "lensmode 1 eye half-FOV valid");
    check(hH1 * kRadToDeg < 44.0f && hH1 * kRadToDeg > 42.5f, "lensmode 1 halfH uses tangent mean, not outer");

    // 4. Engine stereo HUD frustum matches eye horizontal span and preserves vertical asymmetry.
    AkvrFovAngles hud{};
    check(akvr_engine_stereo_hud_fov(left, right, 2, hud), "HUD frustum valid");
    check(near(hud.left, -hud.right), "HUD frustum horizontally symmetric");
    check(near(hud.right * kRadToDeg, 42.35f, 0.01f), "HUD horizontal extent matches eye half-FOV");
    check(near(hud.up * kRadToDeg, 39.43f, 0.01f), "HUD top edge preserves headset up angle");
    check(near(hud.down * kRadToDeg, -50.57f, 0.01f), "HUD bottom edge preserves headset down angle");

    // 5. PPD increases when FOV scale decreases at fixed eye resolution.
    float ppdH100 = 0.0f, ppdV100 = 0.0f;
    float ppdH85 = 0.0f, ppdV85 = 0.0f;
    const AkvrFovAngles left85 = akvr_scale_fov_tangents(left, 0.85f);
    check(akvr_ppd_estimate(2624, 2860, left, ppdH100, ppdV100), "PPD at 100%");
    check(akvr_ppd_estimate(2624, 2860, left85, ppdH85, ppdV85), "PPD at 85%");
    check(ppdH85 > ppdH100 * 1.10f && ppdV85 > ppdV100 * 1.10f, "85% FOV scale boosts PPD > 10%");
    check(!akvr_ppd_estimate(0, 2860, left, ppdH100, ppdV100), "zero width rejected");

    return failed ? 1 : 0;
}
