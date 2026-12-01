#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>

namespace akvr::forearm {
struct Settings {
    float along = 0.25f;
    float lift = 12.f;
    float side = 0.f;
    int map = 0;
};

inline Settings sanitize(Settings value)
{
    const Settings defaults;
    auto clamp = [](float x, float fallback, float lo, float hi) {
        return std::isfinite(x) ? std::clamp(x, lo, hi) : fallback;
    };
    value.along = clamp(value.along, defaults.along, 0.f, 1.f);
    value.lift = clamp(value.lift, defaults.lift, 4.f, 28.f);
    value.side = clamp(value.side, defaults.side, -18.f, 18.f);
    value.map = value.map != 0;
    return value;
}

Settings settings();
void set_settings(Settings value);
bool beam_enabled();
void set_beam_enabled(bool enabled);
}
