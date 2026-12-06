#include "roomscale_bridge.h"
#include "../core/atomic_snapshot.h"
#include <windows.h>
#include <atomic>
namespace {
using namespace akvr::roomscale;
struct Compensation { uint64_t epoch=0; V2 offset{}; };
struct CameraLatch { Compensation used{}; Basis basis{}; };
akvr::AtomicSnapshot<Sample> input;
akvr::AtomicSnapshot<Compensation> compensation;
akvr::AtomicSnapshot<CameraLatch> camera;
std::atomic<uint64_t> epoch{1},heartbeat{0};
std::atomic<bool> enabled{false}; std::atomic<float> radius{.25f};
std::atomic<bool> haveCompensation{false};
std::atomic<unsigned> moves{0},errors{0};
std::atomic<int> helperGate{-1},helperPhysics{-1},sampleGate{0};
std::atomic<int> solverGate{0}; std::atomic<float> leanCm{0};
Solver solver; // game-thread only
float pendingZ=0; uint64_t pendingActor=0,pendingEpoch=0;
}
bool akvr_roomscale_enabled() { return enabled.load(); }
void akvr_roomscale_enable(bool value) { enabled.store(value); }
float akvr_roomscale_radius() { return radius.load(); }
void akvr_roomscale_radius_set(float value) { if(std::isfinite(value)) radius.store(value<0?0:(value>.5f?.5f:value)); }
void akvr_roomscale_recenter() { epoch.fetch_add(1); }
void akvr_roomscale_publish(const XrSpaceLocation& head,bool allowed,float refYaw,float baseYaw,float units) {
    if(!enabled.load()&&!haveCompensation.load()) return;
    Sample sample{}; sample.epoch=epoch.load(); sample.tick=GetTickCount64();
    sample.head={head.pose.position.x,head.pose.position.z}; sample.basis=Basis::from(refYaw,baseYaw,units);
    sample.allowed=allowed && (head.locationFlags&XR_SPACE_LOCATION_POSITION_VALID_BIT) &&
        (head.locationFlags&XR_SPACE_LOCATION_POSITION_TRACKED_BIT) && std::isfinite(refYaw) && std::isfinite(baseYaw);
    sampleGate.store(!allowed?1:!(head.locationFlags&XR_SPACE_LOCATION_POSITION_VALID_BIT)?2:
        !(head.locationFlags&XR_SPACE_LOCATION_POSITION_TRACKED_BIT)?3:!sample.allowed?4:5);
    input.publish(sample);
}
akvr::roomscale::V2 akvr_roomscale_offset() {
    if(!haveCompensation.load()) return {};
    Compensation value{}; return compensation.read(value)&&value.epoch==epoch.load()?value.offset:V2{};
}
void akvr_roomscale_camera_latch(float refYaw,float baseYaw,float units,V2 used) {
    if(!enabled.load()&&!haveCompensation.load()) return;
    camera.publish({{epoch.load(),used},Basis::from(refYaw,baseYaw,units)});
}
akvr::roomscale::V2 akvr_roomscale_camera_correction() {
    if(!haveCompensation.load()) return {};
    CameraLatch latch{}; Compensation current{};
    if(!camera.read(latch)||!compensation.read(current)||latch.used.epoch!=current.epoch||current.epoch!=epoch.load()) return {};
    return latch.basis.world(current.offset-latch.used.offset);
}
unsigned long long akvr_roomscale_heartbeat_age() { const auto tick=heartbeat.load(),now=GetTickCount64(); return tick&&now>=tick?now-tick:~0ull; }
unsigned akvr_roomscale_moves() { return moves.load(); }
unsigned akvr_roomscale_errors() { return errors.load(); }
const char* akvr_roomscale_helper_gate() {
    static constexpr const char* names[]={"ready","waiting for world entry","helper fault","no controller","no possessed player pawn",
        "cinematic","not walking","not alive","special move active","no collision component","actor collision off",
        "actor blocking off","world collision off","moving platform","first-person traversal"};
    const int gate=helperGate.load(); return gate>=0&&gate<15?names[gate]:"no report (check helper version)";
}
int akvr_roomscale_physics() { return helperPhysics.load(); }
const char* akvr_roomscale_sample_gate() {
    static constexpr const char* names[]={"not sampled","camera/focus gate (expected while menu open)","position invalid","position untracked","invalid basis","tracked and eligible"};
    return sampleGate.load()>=0&&sampleGate.load()<6?names[sampleGate.load()]:"unknown";
}
const char* akvr_roomscale_solver_gate() {
    static constexpr const char* names[]={"not sampled","gated or stale","rebasing","within lean zone / waiting for tick","movement requested"};
    const int gate=solverGate.load(); return gate>=0&&gate<5?names[gate]:"unknown";
}
float akvr_roomscale_lean_cm() { return leanCm.load(); }
extern "C" __declspec(dllexport) int akvr_roomscale_api_version() { return 2; }
extern "C" __declspec(dllexport) void akvr_roomscale_helper_report(int gate,int physics) { helperGate.store(gate); helperPhysics.store(physics); }
extern "C" __declspec(dllexport) unsigned long long akvr_roomscale_prepare(void* actor,int allowed,
    float x,float y,float z,float* dx,float* dy) {
    const auto now=GetTickCount64(); heartbeat.store(now);
    if(!dx||!dy) return 0; *dx=*dy=0;
    // Negative permission is an explicit helper fault; zero is a normal gate.
    if(allowed<0) { enabled.store(false); errors.fetch_add(1); }
    Sample sample{};
    if(!input.read(sample)) return 0;
    sample.allowed=sample.allowed&&enabled.load();
    const auto id=reinterpret_cast<uint64_t>(actor);
    const auto request=solver.prepare(sample,id,{x,y},allowed>0 && std::isfinite(z),now,radius.load());
    solverGate.store(solver.status()); leanCm.store(solver.lean()*100);
    pendingZ=z; pendingActor=id; pendingEpoch=sample.epoch;
    *dx=request.world.x; *dy=request.world.z; return request.token;
}
extern "C" __declspec(dllexport) int akvr_roomscale_complete(unsigned long long token,void* actor,float x,float y,float z) {
    const auto id=reinterpret_cast<uint64_t>(actor);
    // A concurrent recenter invalidates this old-space acknowledgement normally.
    if(pendingEpoch!=epoch.load()) return 2;
    if(id!=pendingActor||!std::isfinite(z)||std::fabs(z-pendingZ)>2 ||
        !solver.commit(token,id,pendingEpoch,{x,y})) { errors.fetch_add(1); enabled.store(false); return 0; }
    compensation.publish({solver.epoch(),solver.consumed()}); haveCompensation.store(true); moves.fetch_add(1); return 1;
}
