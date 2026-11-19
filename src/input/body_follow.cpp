#include "body_follow.h"
#include "directional_movement.h"
#include <chrono>
#include "../core/atomic_snapshot.h"
#include <windows.h>
#include <atomic>
namespace {
struct Sample { uint64_t tick=0; float yaw=0, baseYaw=0; bool allowed=false, stickTurning=false, syncStick=false; };
struct Anchor { uint64_t actor=0,tick=0; float yaw=0; bool turn=false,animationsOff=false; };
akvr::AtomicSnapshot<Sample> sample;
akvr::AtomicSnapshot<Anchor> anchor;
std::atomic<bool> enabled{false};
std::atomic<int> state{0};
std::atomic<unsigned> requests{0},errors{0};
uint64_t lastActor=0; // single engine-thread reader
using MotorClock = std::chrono::steady_clock;
MotorClock::time_point lastMotorTick{};
}
bool akvr_body_follow_enabled() { return enabled.load(); }
void akvr_body_follow_enable(bool value) { enabled.store(value); }
void akvr_body_follow_publish(const XrSpaceLocation& head,bool allowed,float referenceYaw,float baseYaw,bool stickTurning,
                             bool firstPerson) {
    if(!enabled.load()) return;
    float heading=0;
    const bool valid=allowed && (head.locationFlags&XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) &&
        (head.locationFlags&XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT) && std::isfinite(baseYaw) &&
        akvr::input::horizontal_heading(head.pose.orientation,referenceYaw,heading);
    sample.publish({GetTickCount64(),akvr::body::wrap(baseYaw+heading),akvr::body::wrap(baseYaw),
                    valid,stickTurning,stickTurning && firstPerson});
}
const char* akvr_body_follow_status() {
    static constexpr const char* names[]={"off","gated / stale","rebasing","holding body heading","turning body","native animation owns facing","yaw change not verified","helper fault"};
    const int s=state.load(); return !enabled.load()?"off":s>=0&&s<8?names[s]:"unknown";
}
unsigned akvr_body_follow_requests() { return requests.load(); }
unsigned akvr_body_follow_errors() { return errors.load(); }
bool akvr_body_follow_anchor(uintptr_t actor,float& yawRadians) {
    Anchor a{}; const auto now=GetTickCount64();
    if(!enabled.load()||!actor||!anchor.read(a)||a.actor!=actor||now<a.tick||now-a.tick>100||!std::isfinite(a.yaw)) return false;
    yawRadians=a.yaw; return true;
}
bool akvr_body_follow_animating() { Anchor a{}; float yaw=0; return anchor.read(a)&&akvr_body_follow_anchor(a.actor,yaw)&&a.turn; }
bool akvr_body_follow_animation_disabled() { Anchor a{}; float yaw=0; return anchor.read(a)&&akvr_body_follow_anchor(a.actor,yaw)&&a.animationsOff; }
extern "C" __declspec(dllexport) void akvr_body_follow_observe(void* actor,float degrees,int turn,int animationsOff) {
    anchor.publish({reinterpret_cast<uint64_t>(actor),GetTickCount64(),degrees*(akvr::body::pi/180),turn!=0,animationsOff!=0});
}
extern "C" __declspec(dllexport) int akvr_body_follow_api_version() { return 2; }
// Shared locomotion heading is independent of the optional skeletal head driver.
extern "C" __declspec(dllexport) int akvr_body_follow_heading(float* degrees) {
    if (!degrees) return 0;
    *degrees = 0;
    Sample s{}; const auto now = GetTickCount64();
    if (!enabled.load() || !sample.read(s) || !s.allowed || now < s.tick || now-s.tick > 100 || !std::isfinite(s.yaw)) return 0;
    *degrees = s.yaw * (180/akvr::body::pi);
    return 1;
}
extern "C" __declspec(dllexport) int akvr_body_follow_query(void* actor,int allowed,int yaw,int* target,float* dt) {
    if(!target||!dt) return 0;
    *target=yaw; *dt=0;
    const auto now=GetTickCount64(),id=reinterpret_cast<uint64_t>(actor);
    Sample s{};
    if(!enabled.load()||!allowed||!id||!sample.read(s)||!s.allowed||now<s.tick||now-s.tick>100) {
        lastActor=0; state.store(1); return 0;
    }
    const auto motorNow = MotorClock::now();
    const float elapsed = std::chrono::duration<float>(motorNow - lastMotorTick).count();
    lastMotorTick = motorNow;
    if(lastActor!=id || elapsed<0 || elapsed>.1f) {
        lastActor=id; state.store(2); return 0;
    }
    *dt=elapsed;
    constexpr float units=65536/(2*akvr::body::pi);
    const float actual=std::remainder(float(yaw),65536.f)/units;
    const float goal = s.stickTurning ? s.baseYaw : akvr::body::free_look_target(actual, s.yaw);
    if (std::fabs(akvr::body::wrap(goal - actual)) < .5f / units) { state.store(3); return 2; }
    *target=static_cast<int>(std::lround(goal*units));
    state.store(4);
    // Stick yaw is already paced by the game. A second motor can fall behind
    // indefinitely when the game's turn rate exceeds its speed limit.
    return s.syncStick ? 3 : 1;
}
extern "C" __declspec(dllexport) void akvr_body_follow_report(int result) {
    if(result==1) requests.fetch_add(1);
    else if(result==2) state.store(5);
    else if(result==0) state.store(6);
    else { state.store(7); errors.fetch_add(1); enabled.store(false); }
}
