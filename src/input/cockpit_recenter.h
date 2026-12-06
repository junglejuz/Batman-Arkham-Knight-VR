#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>

namespace akvr::input {

struct CockpitRecenterSample {
    float forward, right;
    unsigned remainingMs;
    bool recentered;
};

class CockpitRecenter {
public:
    CockpitRecenterSample sample(uintptr_t vehicle, uint64_t generation, uint64_t now,
                                 float forward, float right, bool allowed, bool warningVisible)
    {
        if (vehicle != vehicle_ || generation != generation_) {
            *this = {};
            vehicle_ = vehicle;
            generation_ = generation;
        }
        if (!allowed || !std::isfinite(forward) || !std::isfinite(right)) {
            warning_ = activeSince_ = movingSince_ = 0;
            return {forward-centerForward_,right-centerRight_,0,false};
        }
        if (!activeSince_ || now < lastTick_ || now-lastTick_ > 180) {
            activeSince_ = now;
            warning_ = movingSince_ = 0;
        }
        lastTick_ = now;

        if (movingSince_) {
            const float t = (std::min)(1.f, static_cast<float>(now-movingSince_)/260.f);
            const float ease = t*t*(3.f-2.f*t);
            centerForward_ = startForward_+(targetForward_-startForward_)*ease;
            centerRight_ = startRight_+(targetRight_-startRight_)*ease;
            if (t >= 1.f) { movingSince_ = 0; activeSince_ = now; }
            return {forward-centerForward_,right-centerRight_,0,t >= 1.f};
        }
        const float x = forward-centerForward_, y = right-centerRight_;
        const float distanceSq = x*x+y*y;
        if (distanceSq <= .34f*.34f) warning_ = 0;
        if (!warning_ && now-activeSince_ >= 750 && distanceSq >= .45f*.45f) warning_ = now;
        if (!warning_) return {x,y,0,false};
        if (now-warning_ < 3000) return {x,y,static_cast<unsigned>(3000-(now-warning_)),false};
        warning_ = 0;
        // A return into the soft margin before zero cancels rather than moving the camera.
        if (distanceSq < .45f*.45f || !warningVisible) {
            activeSince_ = now;
            return {x,y,0,false};
        }
        movingSince_ = now;
        startForward_ = centerForward_;
        startRight_ = centerRight_;
        targetForward_ = forward;
        targetRight_ = right;
        return {x,y,0,false};
    }

    void leave() { *this = {}; }

private:
    uintptr_t vehicle_ = 0;
    uint64_t generation_ = 0, lastTick_ = 0, warning_ = 0, activeSince_ = 0, movingSince_ = 0;
    float centerForward_ = 0, centerRight_ = 0, startForward_ = 0, startRight_ = 0;
    float targetForward_ = 0, targetRight_ = 0;
};

}
