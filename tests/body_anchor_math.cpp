#include "../src/input/body_anchor_math.h"
#include <cstdlib>
#include <cstdio>
#include <initializer_list>

static void check(bool value) { if(!value) std::abort(); }
static bool closeEnough(float a,float b) { return std::fabs(a-b)<.0001f; }

int main() {
    using namespace akvr::body;
    constexpr float pi=3.14159265358979323846f;
    const float origin[3]={100,200,300};
    // A fixed local neck offset and forward adjustment must stay fixed in the
    // body's frame even when its heading differs from the native camera yaw.
    float filtered[3]={8,3,170};
    for(float angle:{0.f,90.f,-90.f,180.f,75.f}) {
        const float yaw=angle*pi/180,c=std::cos(yaw),s=std::sin(yaw);
        const float wanted[3]={c*8-s*3,s*8+c*3,174};
        const float previousHeight=filtered[2];
        filter_anchor_offset(filtered,wanted,.25f,true);
        check(closeEnough(filtered[0],wanted[0]) && closeEnough(filtered[1],wanted[1]));
        check(closeEnough(filtered[2],previousHeight+(174-previousHeight)*.25f));
        float eye[3]; anchor_eye(eye,origin,filtered,yaw,25,2,1);
        const float dx=eye[0]-origin[0],dy=eye[1]-origin[1];
        check(closeEnough(c*dx+s*dy,33));
        check(closeEnough(-s*dx+c*dy,3));
        check(closeEnough(eye[2],origin[2]+filtered[2]+2));
    }
    // A stale/disabled/foreign anchor is rejected by the bridge; this helper's
    // fallback must retain the existing smoothing on all three axes.
    float fallback[3]={10,20,30}; const float wanted[3]={20,40,60};
    filter_anchor_offset(fallback,wanted,.25f,false);
    check(closeEnough(fallback[0],12.5f) && closeEnough(fallback[1],25) && closeEnough(fallback[2],37.5f));
    float direct[3]={10,20,30}; filter_anchor_offset(direct,wanted,.25f,true);
    check(closeEnough(direct[0],20) && closeEnough(direct[1],40) && closeEnough(direct[2],37.5f));
    // Disabled-body fallback uses the caller's original native camera yaw.
    float eye[3]; anchor_eye(eye,origin,fallback,0,25,2,1);
    check(closeEnough(eye[0],137.5f) && closeEnough(eye[1],225) && closeEnough(eye[2],339.5f));
    std::puts("PASS body anchor: body-local offset invariance, direct planar attachment, vertical filter and native fallback");
}
