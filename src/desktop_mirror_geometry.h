#pragma once

#include <cstdint>

namespace akvr::desktop {
struct Rect {
    int x{}, y{}, w{}, h{};
};

constexpr Rect fit(int width, int height, int sourceWidth, int sourceHeight)
{
    if (width <= 0 || height <= 0 || sourceWidth <= 0 || sourceHeight <= 0) return {};
    if (int64_t(width) * sourceHeight > int64_t(height) * sourceWidth) {
        const int w = int(int64_t(height) * sourceWidth / sourceHeight);
        return {(width - w) / 2, 0, w > 0 ? w : 1, height};
    }
    const int h = int(int64_t(width) * sourceHeight / sourceWidth);
    return {0, (height - h) / 2, width, h > 0 ? h : 1};
}

constexpr bool map(Rect rect, int x, int y, int width, int height, int& mappedX, int& mappedY)
{
    if (x < rect.x || y < rect.y || x >= rect.x + rect.w || y >= rect.y + rect.h) return false;
    mappedX = int(int64_t(x - rect.x) * width / rect.w);
    mappedY = int(int64_t(y - rect.y) * height / rect.h);
    return true;
}

class Cadence {
public:
    bool tick(double now, int rate)
    {
        if (rate != rate_) {
            rate_ = rate;
            next_ = now;
        }
        if (!rate) return true;
        if (now < next_) return false;
        const double period = 1000.0 / rate;
        next_ += period;
        if (next_ <= now) next_ = now + period;
        return true;
    }

private:
    int rate_ = -1;
    double next_ = 0.0;
};
}
