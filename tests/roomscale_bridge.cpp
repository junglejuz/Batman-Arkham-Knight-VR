#include "../src/input/roomscale_bridge.h"
#include <windows.h>
#include <cstdlib>
#include <cmath>
#include <cstdio>
extern "C" unsigned long long akvr_roomscale_prepare(void*,int,float,float,float,float*,float*);
extern "C" int akvr_roomscale_complete(unsigned long long,void*,float,float,float);
static void check(bool value) { if(!value) std::abort(); }
static bool closeEnough(float a,float b) { return std::fabs(a-b)<.001f; }
int main() {
    void* actor=reinterpret_cast<void*>(123);
    XrSpaceLocation head{XR_TYPE_SPACE_LOCATION};
    head.locationFlags=XR_SPACE_LOCATION_POSITION_VALID_BIT|XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
    head.pose.orientation.w=1;
    float dx=0,dy=0;
    akvr_roomscale_enable(true);
    akvr_roomscale_publish(head,true,0,0,100);
    check(!akvr_roomscale_prepare(actor,1,0,0,0,&dx,&dy));
    head.pose.position.x=.3f;
    Sleep(20);
    akvr_roomscale_publish(head,true,0,0,100);
    akvr_roomscale_camera_latch(0,0,100,{});
    auto token=akvr_roomscale_prepare(actor,1,0,0,0,&dx,&dy);
    check(token && closeEnough(dx,0) && dy>0 && dy<=2.001f);
    // Only half the requested displacement passed collision.
    check(akvr_roomscale_complete(token,actor,dx*.5f,dy*.5f,0)==1);
    const auto used=akvr_roomscale_offset();
    check(closeEnough(used.x,dy*.005f) && closeEnough(used.z,0));
    auto correction=akvr_roomscale_camera_correction();
    check(closeEnough(correction.x,0) && closeEnough(correction.z,dy*.5f));
    akvr_roomscale_camera_latch(0,0,100,used);
    check(closeEnough(akvr_roomscale_camera_correction().z,0));
    akvr_roomscale_enable(false);
    check(closeEnough(akvr_roomscale_offset().x,used.x));
    check(!akvr_roomscale_prepare(actor,1,dx*.5f,dy*.5f,0,&dx,&dy));
    akvr_roomscale_enable(true);
    akvr_roomscale_recenter();
    check(closeEnough(akvr_roomscale_offset().x,0));
    head.pose.position.x=0;
    akvr_roomscale_publish(head,true,0,0,100);
    check(!akvr_roomscale_prepare(actor,1,0,0,0,&dx,&dy));
    Sleep(20); head.pose.position.x=.3f;
    akvr_roomscale_publish(head,true,0,0,100);
    token=akvr_roomscale_prepare(actor,1,0,0,0,&dx,&dy); check(token!=0);
    akvr_roomscale_recenter();
    check(akvr_roomscale_complete(token,actor,dx,dy,0)==2);
    check(akvr_roomscale_enabled() && akvr_roomscale_errors()==0);
    akvr_roomscale_prepare(nullptr,-1,0,0,0,&dx,&dy);
    check(!akvr_roomscale_enabled() && akvr_roomscale_errors()==1);
    check(akvr_roomscale_heartbeat_age()<1000);
    std::puts("roomscale partial collision compensation, camera latch, disable, recenter and fault gates passed");
}
