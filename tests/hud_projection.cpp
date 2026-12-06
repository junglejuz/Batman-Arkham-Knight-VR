#include "../src/hud_projection.h"
#include "../src/input/forearm_hologram.h"
#include <cstdio>
#include <limits>

int main()
{
    int failed = 0;
    auto check = [&](bool ok, const char* label) {
        if (!ok) { std::fprintf(stderr, "%s\n", label); ++failed; }
    };
    auto near = [](float a, float b) { return std::fabs(a-b) < 0.0001f; };
    const float h = 42.35f * 3.14159265f / 180.0f;
    const float v = 45.0f * 3.14159265f / 180.0f;
    const float correction = akvr_hud_pixel_aspect(2560, 1440, h, v);
    // A 100x100 authored element: corrected vertical extent and horizontal
    // extent must subtend the same tangent distance after lens projection.
    check(near(100.0f * correction / 1440 * std::tan(v),
               100.0f / 2560 * std::tan(h)), "projected circle stays circular");
    check(near(akvr_hud_pixel_aspect(1024,1024,v,v),1), "square projection identity");
    check(near(akvr_hud_pixel_aspect(0,1440,h,v),1), "invalid dimensions");
    check(near(akvr_hud_pixel_aspect(2560,1440,std::numeric_limits<float>::quiet_NaN(),v),1), "invalid FOV");
    float w = 1920.0f, y = 1080.0f;
    const float menu_aspect = 3304.0f / 3604.0f;
    akvr_fit_hud_aspect(w, y, menu_aspect);
    check(near(w / y, menu_aspect) && near(y, 1080.0f), "desktop menu preserves HUD aspect");
    w = 1.0f; y = 2.0f;
    akvr_fit_hud_aspect(w, y, 16.0f / 9.0f);
    check(near(w, 1.0f) && near(y, 9.0f / 16.0f), "portrait bounds fit the menu by width");
    akvr_fit_hud_aspect(w, y, 16.0f / 9.0f);
    check(near(w, 1.0f) && near(y, 9.0f / 16.0f), "quad aspect fitting does not compound");
    constexpr float clientHeights[] = {1421.0f, 2088.0f, 2600.0f};
    for (const float clientHeight : clientHeights) {
        w = 1912.0f; y = 2088.0f;
        const float outputPixelAspect = y / clientHeight;
        akvr_fit_hud_aspect(w, y, menu_aspect, outputPixelAspect);
        check(near(w * outputPixelAspect / y, menu_aspect),
            "native client resizing preserves the headset menu proportions");
    }
    AkvrHudAspectState state;
    float aspect = state.apply(1.2f, correction);
    for (int i=0;i<1000;++i) aspect=state.apply(aspect,correction);
    check(near(aspect,1.2f*correction), "repeated Get/Set does not compound");
    check(near(state.apply(aspect,1),1.2f), "disabling restores authored aspect");
    aspect=state.apply(1.2f,correction);
    aspect=state.apply(0.9f,correction);
    check(near(state.apply(aspect,1),0.9f), "new authored aspect is retained");
    using namespace akvr::forearm;
    const auto adjusted = sanitize({2.f, std::numeric_limits<float>::quiet_NaN(), -60.f, 5});
    check(near(adjusted.along, 1.f) && near(adjusted.lift, 12.f) &&
        near(adjusted.side, -18.f) && adjusted.map == 1, "forearm placement clamps mixed input");
    const auto reset = sanitize({});
    check(near(reset.along, 0.25f) && near(reset.lift, 12.f) &&
        near(reset.side, 0.f) && reset.map == 0, "forearm defaults leave map off near elbow");
    return failed ? 1 : 0;
}
