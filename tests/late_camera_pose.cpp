#include "../src/late_camera_pose.h"
#include "../src/input/cockpit_recenter.h"
#include <cstdio>
#include <cstdlib>
#include <initializer_list>
using namespace late_camera;
int32_t units(float d) { return static_cast<int32_t>(d*65536.0f/360.0f); }
float degrees(int32_t r) { return r*360.0f/65536.0f; }
void near(float actual,float wanted,const char* why,float tolerance=0.025f) {
    if(std::fabs(actual-wanted)>tolerance) { std::printf("FAIL %s: %f != %f\n",why,actual,wanted); std::exit(1); }
}
int main() {
    ViewYaw heading;
    near(degrees(heading.update(units(90),units(88),true,false)),90,"seed from rendered heading");
    for (int nativeYaw : {95,120,175,235,270}) {
        const auto base=heading.update(units(float(nativeYaw)),units(float(nativeYaw)),false,false);
        near(degrees(on_foot_rotation(base,{30*pi/180,0,0,{}}).yaw),120,
             "native backward turn never rotates the headset");
    }
    near(degrees(heading.update(units(275),units(275),false,true)),95,"stick turn after a native half turn");
    heading.update(units(357),units(359),true,false);
    near(degrees(heading.update(units(1),units(3),false,true)),1,"stick crosses yaw wrap");
    near(degrees(heading.update(units(170),units(170),true,false)),170,"new camera reseeds");
    const float rad=pi/180;
    Head head{30*rad,-15*rad,0,{10,0,0}};
    const auto walking = on_foot_rotation(units(90), head);
    near(degrees(walking.yaw),120,"on-foot HMD yaw plus stick heading");
    near(degrees(walking.pitch),15,"on-foot pitch from HMD");
    const auto turned = on_foot_rotation(units(-45), {30*rad,-15*rad,12*rad,{}});
    near(degrees(turned.yaw),-15,"on-foot turning with the stick");
    near(degrees(turned.pitch),15,"on-foot pitch independent of heading");
    near(degrees(turned.roll),12,"on-foot roll from HMD");
    Pose raw{{100,200,300},{units(25),units(90),0}};
    auto level=driving(raw,{0,units(90),0},head,false);
    near(degrees(level.tracked.rotation.yaw),120,"head yaw on top of stick yaw");
    near(degrees(level.tracked.rotation.pitch),40,"independent HMD and stick pitch");
    near(degrees(level.tracked.rotation.roll),0,"looking up does not roll horizontal head turns");
    near(level.tracked.position.x,100,"lean follows body heading X");
    near(level.tracked.position.y,210,"lean follows body heading Y");
    near(degrees(level.untracked.pitch),25,"restore base excludes headset pitch");
    near(degrees(level.untracked.yaw),90,"restore base excludes headset yaw");
    Pose straight{{0,0,0},{0,0,0}};
    Head neutral{0,0,0,{10,0,0}};
    auto jump=driving(straight,{units(30),0,units(12)},neutral,false);
    near(degrees(jump.tracked.rotation.pitch),30,"real jump pitch retained");
    near(degrees(jump.tracked.rotation.roll),12,"real vehicle bank retained");
    near(jump.tracked.position.z,5,"lean follows tilted physical vehicle");
    auto battle=driving(level.tracked,{0,units(90),0},head,true);
    near(degrees(battle.tracked.rotation.yaw),degrees(level.tracked.rotation.yaw),"battle rotation not doubled",0);
    near(degrees(battle.tracked.rotation.pitch),degrees(level.tracked.rotation.pitch),"battle pitch not doubled",0);
    // Recompute from the fresh script POV each frame: no accumulating HMD offset.
    auto again=driving(raw,{0,units(90),0},head,false);
    near(degrees(again.tracked.rotation.pitch),degrees(level.tracked.rotation.pitch),"no frame-to-frame drift",0);
    Pose lookUp{{0,0,0},{units(65),0,0}};
    for(float yaw : {-65.0f,0.0f,65.0f}) {
        auto p=driving(lookUp,{0,0,0},{yaw*rad,0,0,{0,0,0}},false);
        near(degrees(p.tracked.rotation.roll),0,"decoupled pitch at steep mouse look");
        near(degrees(p.tracked.rotation.pitch),65,"head yaw does not change look elevation");
    }
    using akvr::input::CockpitRecenter;
    CockpitRecenter recenter;
    constexpr uintptr_t vehicle = 1;
    auto tick = [&](uint64_t time, float x, bool visible = true, bool active = true) {
        return recenter.sample(vehicle,1,time,x,0.f,active,visible);
    };
    auto keep = [&](uint64_t first, uint64_t end, float x, bool visible = true) {
        for (auto time=first; time<=end; time+=50) tick(time,x,visible);
    };
    keep(100,800,.50f);
    near((float)tick(850,.50f).remainingMs,3000,"seat countdown starts outside radius",0);
    near((float)tick(900,.30f).remainingMs,0,"returning to the seat cancels countdown",0);
    keep(950,3950,.50f,false);
    near(tick(4000,.50f,false).forward,.50f,"no shift without a rendered warning");
    recenter.leave();
    keep(100,3850,.50f);
    near(tick(3950,.50f).forward,.50f*(1.f-(100.f/260.f)*(100.f/260.f)*(3.f-2.f*(100.f/260.f))),
        "seat correction eases rather than snapping");
    tick(4050,.50f);
    near(tick(4110,.50f).forward,0.f,"correction centers on the physical seated position");
    near(recenter.sample(2,1,4160,.50f,0.f,true,true).forward,.50f,"another vehicle gets a fresh seat center");
    near((float)tick(4210,.50f,true,false).remainingMs,0,"menus clear the warning");
    std::puts("PASS: decoupled look pitch, chassis jump/bank, lean, pure restore base, Battle Mode and no accumulated head pose.");
}
