#include <windows.h>
#include <MinHook.h>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <initializer_list>

namespace {
struct Direction { float x, y, z; };
struct Sample { uintptr_t pawn, mesh, controller; ULONGLONG tick, ownerGeneration; };
SRWLOCK sampleLock = SRWLOCK_INIT;
Sample sample{};
std::atomic<int> status{0};
std::atomic<unsigned> corrected{0};
std::atomic<int> rootMode{-1};
std::atomic<int> previousRootMode{-1};
std::atomic<unsigned> physicsCalls{0}, eligibleSamples{0}, matchingCalls{0}, ownerGates{0}, inputGates{0}, modeGates{0};
// APawn::CalcVelocity: accel direction, dt, max-speed factor, friction,
// buoyancy, fluid and braking. SetVelocity is resolved here before movement.
using CalculateVelocity = void (*)(void*, Direction*, float, float, float, float, int, int);
CalculateVelocity originalVelocity = nullptr;
using ReadMovement = int (*)(float*,float*);
ReadMovement readMovement = nullptr;
constexpr int kMoving = 1, kNeutral = 2;
// A stock sprint stop in the capture was still consuming root motion at 625 ms.
constexpr ULONGLONG kStopTailMs = 750;
struct RecentMovement { ULONGLONG ownerGeneration, activeAt; };
thread_local RecentMovement recent{};
using ReadViewBase = int (*)(float*);
ReadViewBase readViewBase = nullptr;

template<class T> T& field(uintptr_t object, uintptr_t offset) {
    return *reinterpret_cast<T*>(object + offset);
}

bool align(Direction& value, float x, float y) {
    const float magnitude = std::hypot(value.x, value.y);
    if (!std::isfinite(magnitude) || !std::isfinite(value.z)) return false;
    value.x = magnitude * x;
    value.y = magnitude * y;
    return true;
}

bool correct(uintptr_t pawn, ULONGLONG now) {
    Sample current{};
    AcquireSRWLockShared(&sampleLock);
    current = sample;
    ReleaseSRWLockShared(&sampleLock);
    if (!pawn || current.pawn != pawn) return false;
    if (recent.ownerGeneration != current.ownerGeneration) recent = {current.ownerGeneration, 0};
    if (!current.tick || now < current.tick || now - current.tick > 100) {
        recent.activeAt = 0;
        return false;
    }
    matchingCalls.fetch_add(1, std::memory_order_relaxed);
    __try {
        const auto pc = current.controller, mesh = current.mesh;
        if (!pc || !mesh || field<uintptr_t>(pawn, 700) != pc ||
            field<uintptr_t>(pc, 668) != pawn || field<uintptr_t>(pawn, 908) != mesh ||
            field<uint8_t>(pawn, 283) != 1 || field<int32_t>(pawn, 1144) <= 0 ||
            field<uintptr_t>(pawn, 2768) || field<uintptr_t>(pawn, 812) ||
            (field<uint32_t>(pawn, 936) & 16) ||
            (field<uint32_t>(pawn, 7432) & 32768) ||
            (field<uint32_t>(pc, 1328) & (1u << 16)) || field<uintptr_t>(pc, 2340)) {
            recent.activeAt = 0;
            ownerGates.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
        float forward=0, strafe=0;
        // PlayerInput axes have already been consumed/reset at CalcVelocity.
        // The VR producer retains logical, mode-oriented intent independently.
        const int input = readMovement ? readMovement(&strafe,&forward) : 0;
        const float length = std::hypot(forward, strafe);
        const bool moving = input == kMoving && std::isfinite(length) && length >= .3f;
        const bool stopping = input == kNeutral && recent.activeAt && now >= recent.activeAt &&
            now - recent.activeAt <= kStopTailMs;
        if (!moving && !stopping) {
            recent.activeAt = 0;
            inputGates.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
        float viewDegrees = 0;
        const bool viewValid = readViewBase && readViewBase(&viewDegrees) == 1 && std::isfinite(viewDegrees);
        if (stopping && !viewValid) {
            recent.activeAt = 0;
            return false;
        }
        // SetVelocity reads mesh RootMotionVelocity (7d0), not RootMotionDelta
        // (7c0). The old physWalking hook is not used by the player's run path.
        const auto mode = field<uint8_t>(mesh, 2024);
        rootMode.store(mode, std::memory_order_relaxed);
        const auto previousMode = field<uint8_t>(mesh, 2025);
        previousRootMode.store(previousMode, std::memory_order_relaxed);
        if (mode != 4 || previousMode == 2) {
            recent.activeAt = 0;
            modeGates.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
        Direction rootVelocity = field<Direction>(mesh, 2000);
        Direction velocity = field<Direction>(pawn, 444);
        Direction cached = field<Direction>(pawn, 1168);
        // Cancel the grounded animation's planar contribution on a confirmed
        // release. The native animation, vertical motion and sweep still run.
        float x = 0, y = 0;
        if (moving) {
            const float yaw = viewValid ? viewDegrees * (6.28318530718f / 360.f) :
                static_cast<uint16_t>(field<int32_t>(pc, 212)) * (6.28318530718f / 65536.f);
            const float c = std::cos(yaw), s = std::sin(yaw);
            x = (forward * c - strafe * s) / length;
            y = (forward * s + strafe * c) / length;
        }
        if (!align(rootVelocity, x, y) || !align(velocity, x, y) || !align(cached, x, y)) return false;
        field<Direction>(mesh, 2000) = rootVelocity;
        field<Direction>(pawn, 444) = velocity;
        field<Direction>(pawn, 1168) = cached;
        if (moving) recent.activeAt = now;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { recent.activeAt = 0; return false; }
}

void calculateVelocity(void* actor, Direction* acceleration, float dt, float maxSpeed,
                       float friction, float buoyancy, int fluid, int braking) {
    physicsCalls.fetch_add(1, std::memory_order_relaxed);
    const bool aligned = dt > 0.f && dt <= .1f && correct(reinterpret_cast<uintptr_t>(actor), GetTickCount64());
    originalVelocity(actor, acceleration, dt, maxSpeed, friction, buoyancy, fluid, braking);
    if (aligned) {
        // The original may restore planar root motion before the sweep.
        correct(reinterpret_cast<uintptr_t>(actor), GetTickCount64());
        corrected.fetch_add(1, std::memory_order_relaxed);
    }
}

DWORD WINAPI install(void*) {
    for (const auto name : {L"dinput8Hooked.dll",L"dinput8.dll",L"version.dll"}) {
        if(auto module=GetModuleHandleW(name))
            if(auto entry=GetProcAddress(module,"akvr_gameplay_movement_intent")) {
                const auto state=GetProcAddress(module,"akvr_gameplay_movement_state");
                readMovement=reinterpret_cast<ReadMovement>(state ? state : entry);
                readViewBase=reinterpret_cast<ReadViewBase>(GetProcAddress(module,"akvr_fp_view_base_yaw"));
                break;
            }
    }
    if(!readMovement) { status.store(-5); return 0; }
    const auto image = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(image + dos->e_lfanew);
    const unsigned char expected[] = {0x48,0x8b,0xc4,0x55,0x53,0x57,0x48,0x8d,0x68,0xc1,0x48,0x81,0xec,0xf0,0,0,0};
    const unsigned char consumer[] = {0x8b,0x81,0xd0,0x07,0,0,0x0f,0x57,0xf6,0x89,0x83,0xbc,0x01,0,0};
    auto entry = reinterpret_cast<void*>(image + 0x9fff80);
    if (nt->OptionalHeader.SizeOfImage != 0x4398000 || nt->FileHeader.TimeDateStamp != 0x5f8aa2f9 ||
        std::memcmp(entry, expected, sizeof(expected)) ||
        std::memcmp(reinterpret_cast<void*>(image+0xa0000a),consumer,sizeof(consumer))) { status.store(-1); return 0; }
    const auto initialized = MH_Initialize();
    if (initialized != MH_OK && initialized != MH_ERROR_ALREADY_INITIALIZED) { status.store(-2); return 0; }
    if (MH_CreateHook(entry, reinterpret_cast<void*>(&calculateVelocity), reinterpret_cast<void**>(&originalVelocity)) != MH_OK ||
        MH_EnableHook(entry) != MH_OK) { status.store(-3); return 0; }
    status.store(1);
    return 0;
}
}

extern "C" __declspec(dllexport) int akvr_sprint_physics_state() {
    if (status.load() != 1) return status.load();
    return corrected.load() ? 2 : 1;
}

extern "C" __declspec(dllexport) int akvr_sprint_physics_root_mode() { return rootMode.load(); }

extern "C" __declspec(dllexport) void akvr_sprint_physics_diagnostics(int* values) {
    if (!values) return;
    values[0] = physicsCalls.load(); values[1] = eligibleSamples.load(); values[2] = matchingCalls.load();
    values[3] = ownerGates.load(); values[4] = inputGates.load(); values[5] = modeGates.load();
    values[6] = corrected.load(); values[7] = rootMode.load(); values[8] = previousRootMode.load();
}

extern "C" __declspec(dllexport) void akvr_sprint_physics_publish(uintptr_t pawn, uintptr_t mesh, uintptr_t pc) {
    if (pawn) eligibleSamples.fetch_add(1, std::memory_order_relaxed);
    AcquireSRWLockExclusive(&sampleLock);
    const bool changed = pawn != sample.pawn || mesh != sample.mesh || pc != sample.controller;
    sample = {pawn, mesh, pc, pawn ? GetTickCount64() : 0, sample.ownerGeneration + changed};
    ReleaseSRWLockExclusive(&sampleLock);
}

#ifndef AKVR_SPRINT_TEST
BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(module);
        if (HANDLE worker = CreateThread(nullptr, 0, install, nullptr, 0, nullptr)) CloseHandle(worker);
        else status.store(-4);
    }
    return TRUE;
}
#else
#include <array>
#include <cstdio>
#include <cstdlib>
void check(bool result) { if (!result) std::abort(); }
bool originalReached = false;
float testForward=1, testStrafe=0;
int testIdleState=0;
int testMovement(float* right,float* forward) {
    *right=testStrafe; *forward=testForward;
    return std::hypot(testForward,testStrafe)>.3f?kMoving:testIdleState;
}
int testViewBase(float* heading) {
    *heading = 90;
    return 1;
}
void fakeVelocity(void* actor, Direction* accel, float dt, float maxSpeed, float friction, float buoyancy, int fluid, int braking) {
    const auto p = reinterpret_cast<uintptr_t>(actor);
    const auto d = field<Direction>(field<uintptr_t>(p,908),2000);
    check(accel && accel->x==12 && dt==.016f && maxSpeed==1 && friction==8 && buoyancy==.5f && fluid==0 && braking==1);
    check(std::fabs(d.x)<.001f && std::fabs(d.y-5)<.001f && d.z==7);
    field<Direction>(p,444)={9,12,-3}; // engine output speed must survive
    originalReached = true;
}
void fakeStopVelocity(void* actor, Direction*, float, float, float, float, int, int) {
    const auto p = reinterpret_cast<uintptr_t>(actor);
    const auto mesh = field<uintptr_t>(p,908);
    const auto d = field<Direction>(mesh,2000);
    check(d.x==0 && d.y==0 && d.z==7);
    field<Direction>(p,444)={-31,55,-3};
    field<Direction>(p,1168)={4,-7,1};
    field<Direction>(mesh,2000)={5,4,8};
}
int main() {
    alignas(16) std::array<unsigned char, 0x3000> pawn{}, pc{}, mesh{}, input{};
    const auto p = reinterpret_cast<uintptr_t>(pawn.data()), c = reinterpret_cast<uintptr_t>(pc.data());
    const auto m = reinterpret_cast<uintptr_t>(mesh.data()), i = reinterpret_cast<uintptr_t>(input.data());
    field<uintptr_t>(p,700)=c; field<uintptr_t>(c,668)=p; field<uintptr_t>(p,908)=m;
    field<uintptr_t>(c,1240)=i; field<uint8_t>(p,283)=1; field<int>(p,1144)=100;
    field<uint8_t>(m,2024)=4; field<uint8_t>(m,2025)=4;
    field<float>(i,400)=1;
    readMovement=&testMovement;
    akvr_sprint_physics_publish(p,m,c);
    for (int yaw = -131072; yaw <= 131072; yaw += 1024) {
        field<int>(c,212)=yaw;
        field<Direction>(m,2000)={3,4,7}; field<Direction>(p,444)={0,550,-2};
        field<Direction>(m,1984)={11,22,33};
        field<Direction>(p,1168)={330,440,0};
        check(correct(p, GetTickCount64()));
        const auto d=field<Direction>(m,2000), v=field<Direction>(p,444);
        const float radians=static_cast<uint16_t>(yaw)*6.28318530718f/65536.f;
        check(std::fabs(d.x-5*std::cos(radians))<.001f && std::fabs(d.y-5*std::sin(radians))<.001f);
        check(std::fabs(std::hypot(v.x,v.y)-550)<.001f && d.z==7 && v.z==-2);
        check(field<Direction>(m,1984).x==11 && field<Direction>(m,1984).y==22);
    }
    for (int mode : {0,1,2,3,5}) {
        field<uint8_t>(m,2024)=static_cast<uint8_t>(mode); check(!correct(p,GetTickCount64()));
    }
    field<uint8_t>(m,2024)=4;
    field<uint8_t>(m,2025)=2; check(!correct(p,GetTickCount64())); field<uint8_t>(m,2025)=4;
    field<uint8_t>(p,283)=2; check(!correct(p,GetTickCount64())); field<uint8_t>(p,283)=1;
    field<uintptr_t>(p,2768)=1; check(!correct(p,GetTickCount64())); field<uintptr_t>(p,2768)=0;
    testForward=0; check(!correct(p,GetTickCount64())); testForward=1;
    check(!correct(p+16,GetTickCount64())); check(!correct(p,GetTickCount64()+101));
    field<int>(c,212)=0; field<float>(i,400)=0; field<float>(i,424)=1;
    testForward=0; testStrafe=1;
    // Real failure: engine fields are zero when physics reads them. Retained
    // VR intent must still steer, rather than reject every player call.
    field<float>(i,424)=0;
    field<Direction>(m,2000)={3,4,7};
    originalVelocity=&fakeVelocity;
    Direction accel{12,13,14};
    calculateVelocity(reinterpret_cast<void*>(p),&accel,.016f,1,8,.5f,0,1);
    check(originalReached && corrected.load() == 1);
    check(std::fabs(field<Direction>(p,444).x)<.001f && std::fabs(field<Direction>(p,444).y-15)<.001f && field<Direction>(p,444).z==-3);
    readViewBase=&testViewBase;
    testForward=-1; testStrafe=0;
    for (int nativeYaw : {0, 8192, 32768, 49152}) {
        field<int>(c,212)=nativeYaw;
        check(correct(p,GetTickCount64()));
        const auto v=field<Direction>(p,444);
        check(std::fabs(v.x)<.001f && std::fabs(v.y+15)<.001f && v.z==-3);
    }
    // Sprint, sidestep, release the stick, then restart forward with
    // the native controller still facing away from the headset basis.
    testForward=0; testStrafe=-1;
    check(correct(p,GetTickCount64()));
    check(std::fabs(field<Direction>(p,444).x-15)<.001f);
    testStrafe=0;
    testIdleState=kNeutral;
    originalVelocity=&fakeStopVelocity;
    calculateVelocity(reinterpret_cast<void*>(p),&accel,.016f,1,8,.5f,0,1);
    const auto stopped=field<Direction>(p,444);
    const auto stoppedRoot=field<Direction>(m,2000);
    const auto stoppedCache=field<Direction>(p,1168);
    check(stopped.x==0 && stopped.y==0 && stopped.z==-3);
    check(stoppedRoot.x==0 && stoppedRoot.y==0 && stoppedRoot.z==8);
    check(stoppedCache.x==0 && stoppedCache.y==0 && stoppedCache.z==1);
    testForward=1;
    field<Direction>(p,444)={4,0,0};
    check(correct(p,GetTickCount64()));
    const auto restarted=field<Direction>(p,444);
    check(std::fabs(restarted.x)<.001f && std::fabs(restarted.y-4)<.001f);
    testForward=0;
    testIdleState=0; // Loss of input is distinct from a confirmed release.
    check(!correct(p,GetTickCount64()));
    testIdleState=kNeutral;
    check(!correct(p,GetTickCount64()));
    testForward=1;
    check(correct(p,GetTickCount64()));
    testForward=0;
    recent.activeAt=GetTickCount64()-kStopTailMs-1;
    check(!correct(p,GetTickCount64()));
    testForward=1;
    check(correct(p,GetTickCount64()));
    akvr_sprint_physics_publish(0,0,0); check(!correct(p,GetTickCount64()));
    akvr_sprint_physics_publish(p,m,c);
    testForward=0;
    check(!correct(p,GetTickCount64())); // No stop state crosses a gameplay interruption.
    std::puts("PASS steering, confirmed stick release before and after native velocity, preserved vertical motion, immediate restart and interruption gates");
}
#endif
