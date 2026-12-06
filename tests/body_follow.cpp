#include "../src/input/body_follow.h"
#include "../src/input/directional_movement.h"
#include <windows.h>
#include <cstdlib>
#include <cstdio>
#include <initializer_list>
extern "C" int akvr_body_follow_query(void*,int,int,int*,float*);
extern "C" void akvr_body_follow_report(int);
extern "C" void akvr_body_follow_observe(void*,float,int,int);
extern "C" int akvr_body_follow_heading(float*);
static void check(bool value) { if(!value) std::abort(); }
int main() {
    using namespace akvr::body;
    constexpr float d=pi/180;
    check(free_look_target(0, 34*d) == 0);
    check(free_look_target(0, -35*d) == 0);
    check(std::fabs(free_look_target(0, 45*d) - 10*d) < .00001f);
    check(std::fabs(free_look_target(0, -45*d) + 10*d) < .00001f);
    check(free_look_target(179*d, -179*d) == 179*d);
    check(std::fabs(wrap(free_look_target(170*d, -140*d) - 185*d)) < .00001f);
    // HMD rotation and existing right-stick base are composed exactly once.
    XrSpaceLocation head{XR_TYPE_SPACE_LOCATION};
    head.locationFlags=XR_SPACE_LOCATION_ORIENTATION_VALID_BIT|XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    head.pose.orientation={0,-std::sin(20*d/2),0,std::cos(20*d/2)};
    float heading=0; check(akvr::input::horizontal_heading(head.pose.orientation,0,heading));
    check(std::fabs(heading-20*d)<.00001f);
    void* actor=reinterpret_cast<void*>(123);
    int target=0; float dt=0;
    akvr_body_follow_enable(true);
    akvr_body_follow_publish(head,true,0,0,false);
    float viewHeading=0;
    check(akvr_body_follow_heading(&viewHeading)==1 && std::fabs(viewHeading-20)<.0001f);
    check(!akvr_body_follow_query(actor,1,0,&target,&dt));
    Sleep(20);
    check(akvr_body_follow_query(actor,1,0,&target,&dt)==2 && target==0);
    akvr_body_follow_publish(head,true,0,70*d,false);
    check(akvr_body_follow_query(actor,1,0,&target,&dt)==1);
    check(std::abs(target-10012)<=1); // 90 degree view minus 35 degrees of free look
    akvr_body_follow_publish(head,true,0,20*d,true);
    check(akvr_body_follow_query(actor,1,0,&target,&dt)==1);
    check(std::abs(target-3641)<=1); // stick follows the camera base even inside the range
    akvr_body_follow_publish(head,true,0,20*d,false);
    check(akvr_body_follow_query(actor,1,target,&target,&dt)==2); // release while still looking 20 degrees aside
    // Replay both turn directions above the animation motor's 180 degrees/s
    // limit. The game-paced target stays exact through repeated yaw wraparound.
    for (int direction : {-1, 1}) {
        for (int frame=0; frame<260; ++frame) {
            const float baseYaw=(20+direction*frame*3.5f)*d;
            akvr_body_follow_publish(head,true,0,baseYaw,true,true);
            check(akvr_body_follow_heading(&viewHeading)==1);
            check(std::fabs(wrap(viewHeading*d-baseYaw-20*d))<.00001f);
            const int request=akvr_body_follow_query(actor,1,target,&target,&dt);
            check(request==3 || (frame==0 && request==2));
            check(std::fabs(wrap(target*(2*pi/65536)-baseYaw))<pi/65536+.00001f);
        }
    }
    const float releasedYaw=target*(2*pi/65536);
    akvr_body_follow_publish(head,true,0,releasedYaw,false,true);
    check(akvr_body_follow_query(actor,1,target,&target,&dt)==2);
    akvr_body_follow_publish(head,true,0,70*d,false);
    float yaw=0;
    akvr_body_follow_observe(actor,75,1,0);
    check(akvr_body_follow_anchor(123,yaw) && std::fabs(yaw-75*d)<.0001f);
    check(!akvr_body_follow_anchor(124,yaw));
    check(akvr_body_follow_animating() && !akvr_body_follow_animation_disabled());
    check(akvr_body_follow_query(actor,1,0,&target,&dt)==1 && dt>0 && dt<.1f);
    akvr_body_follow_report(1); check(akvr_body_follow_requests()==1);
    akvr_body_follow_publish(head,false,0,70*d,false);
    check(!akvr_body_follow_heading(&viewHeading));
    check(!akvr_body_follow_query(actor,1,0,&target,&dt));
    akvr_body_follow_publish(head,true,0,70*d,false);
    check(!akvr_body_follow_query(actor,1,0,&target,&dt)); // rebase after focus gate
    Sleep(110);
    check(!akvr_body_follow_heading(&viewHeading));
    check(!akvr_body_follow_query(actor,1,0,&target,&dt)); // stale, no catch-up
    check(!akvr_body_follow_anchor(123,yaw));
    akvr_body_follow_observe(actor,NAN,0,0); check(!akvr_body_follow_anchor(123,yaw));
    akvr_body_follow_report(-1); check(!akvr_body_follow_enabled() && akvr_body_follow_errors()==1);
    std::puts("PASS body yaw: neck freedom, wrap, full animation target, HMD+stick, focus, stale, matching anchor and fault");
}
