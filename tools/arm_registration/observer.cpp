#include <windows.h>
#include <MinHook.h>
#include <intrin.h>

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include "../../src/ik/limb_orientation.h"

namespace {
constexpr uintptr_t initRva = 0x30a0b0;
constexpr uintptr_t callRva = 0x960eb3;
constexpr uintptr_t limbRva = 0x972f70;
constexpr uintptr_t limbReturnRva = 0x304503;
constexpr uint32_t imageSize = 0x4398000;
constexpr uint32_t timestamp = 0x5f8aa2f9;
constexpr std::size_t templateOffset = 0x290;
constexpr std::size_t treeOffset = 0x298;
constexpr std::size_t tickCountOffset = 0x2e8;
constexpr std::size_t instanceCountOffset = 0x2f8;

struct Observation {
    uintptr_t animationTemplate;
    uintptr_t treeAfter;
    uint32_t caller;
    uint32_t thread;
    uint32_t ticksBefore;
    uint32_t instancesBefore;
    uint32_t ticksAfter;
    uint32_t instancesAfter;
    uint32_t otherMeshes;
    uint32_t dropped;
};
static_assert(sizeof(Observation) == 48);

struct Record {
    uintptr_t mesh;
    uintptr_t tree;
    Observation observation;
};

using InitializeControls = void (*)(void*);
using BeforeRegistration = void (*)(uintptr_t, uintptr_t);
InitializeControls original = nullptr;
uintptr_t image = 0;
std::atomic<int> status{0};
std::atomic<uint32_t> dropped{0};
// Bound, called and removed only on the same engine thread.
std::atomic<DWORD> callbackThread{0};
BeforeRegistration beforeRegistration = nullptr;
thread_local bool inCallback = false;
SRWLOCK lock = SRWLOCK_INIT;
std::array<Record, 2048> history{};
std::size_t next = 0;
std::size_t count = 0;

struct BoneAtom {
    akvr::ik::Quat rotation;
    akvr::ik::Vec3 position;
    float scale;
};
struct BoneOutput { BoneAtom* atoms; int count, capacity; };
static_assert(sizeof(BoneAtom) == 32 && sizeof(BoneOutput) == 16);
using EvaluateLimb = void (*)(void*, int, void*, BoneOutput*);
EvaluateLimb originalLimb = nullptr;
std::atomic<bool> orientationReady{false};
SRWLOCK orientationLock = SRWLOCK_INIT;
struct OrientationTarget {
    uintptr_t mesh, control;
    akvr::ik::CalibratedLimbPose pose;
    uint64_t time;
    uint64_t binding;
};
std::array<OrientationTarget, 2> orientations{};
uint64_t nextOrientationBinding = 0;  // guarded by orientationLock

template <class T>
T read(const void* mesh, std::size_t offset) {
    T result;
    std::memcpy(&result, static_cast<const std::byte*>(mesh) + offset, sizeof(result));
    return result;
}

bool treeObservedOnAnotherMesh(uintptr_t mesh, uintptr_t tree) {
    if (!TryAcquireSRWLockShared(&lock))
        return true;
    bool shared = false;
    for (std::size_t i = 0; i < count; ++i) {
        if (history[i].tree == tree && history[i].mesh != mesh) {
            shared = true;
            break;
        }
    }
    ReleaseSRWLockShared(&lock);
    return shared;
}

void observe(void* mesh) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - image;
    Record record{};
    record.mesh = reinterpret_cast<uintptr_t>(mesh);
    record.tree = read<uintptr_t>(mesh, treeOffset);
    auto& result = record.observation;
    result.animationTemplate = read<uintptr_t>(mesh, templateOffset);
    result.caller = caller < imageSize ? static_cast<uint32_t>(caller) : 0;
    result.thread = GetCurrentThreadId();
    result.ticksBefore = read<uint32_t>(mesh, tickCountOffset);
    result.instancesBefore = read<uint32_t>(mesh, instanceCountOffset);

    if (result.caller == callRva + 5 && !result.ticksBefore && !result.instancesBefore &&
        record.tree && result.animationTemplate && record.tree != result.animationTemplate &&
        callbackThread.load(std::memory_order_acquire) == result.thread &&
        beforeRegistration && !inCallback && !treeObservedOnAnotherMesh(record.mesh, record.tree)) {
        inCallback = true;
        beforeRegistration(record.mesh, record.tree);
        inCallback = false;
    }
    original(mesh);

    result.treeAfter = read<uintptr_t>(mesh, treeOffset);
    result.ticksAfter = read<uint32_t>(mesh, tickCountOffset);
    result.instancesAfter = read<uint32_t>(mesh, instanceCountOffset);
    if (!TryAcquireSRWLockExclusive(&lock)) {
        dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    history[next] = record;
    next = (next + 1) % history.size();
    if (count < history.size())
        ++count;
    else
        dropped.fetch_add(1, std::memory_order_relaxed);
    ReleaseSRWLockExclusive(&lock);
}

void orientLimb(void* control, int bone, void* mesh, BoneOutput* output) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - image;
    const int originalCount = output ? output->count : -1;
    originalLimb(control, bone, mesh, output);
    if (caller != limbReturnRva || (bone != 106 && bone != 163) || originalCount != 0 ||
        !output || output->count != 3 || output->capacity < 3 || !output->atoms ||
        !TryAcquireSRWLockShared(&orientationLock))
        return;

    const auto target = orientations[bone == 106 ? 0 : 1];
    ReleaseSRWLockShared(&orientationLock);
    const auto now = GetTickCount64();
    if (target.mesh != reinterpret_cast<uintptr_t>(mesh) ||
        target.control != reinterpret_cast<uintptr_t>(control) ||
        now < target.time || now - target.time > 100)
        return;

    auto& forearm = output->atoms[1];
    auto& hand = output->atoms[2];
    auto& upper = output->atoms[0];
    using ForearmTwist = float (*)(unsigned);
    const auto resolveTrim = [](const char* exportName) -> ForearmTwist {
        for (const auto* name : {L"dinput8Hooked.dll", L"dinput8.dll", L"version.dll"}) {
            if (const HMODULE module = GetModuleHandleW(name))
                if (const FARPROC getter = GetProcAddress(module, exportName))
                    return reinterpret_cast<ForearmTwist>(getter);
        }
        return nullptr;
    };
    static const auto twist = resolveTrim("akvr_arm_forearm_twist_deg");
    static const auto roll = resolveTrim("akvr_arm_upper_roll_deg");
    const unsigned side = bone == 106 ? 0u : 1u;
    struct RollHistory { uint64_t binding; akvr::ik::LimbTwist twist; };
    thread_local RollHistory histories[2]{};
    auto& history = histories[side];
    if (history.binding != target.binding) history = {target.binding, {}};
    if (!akvr::ik::orient_limb(hand.position - forearm.position, target.pose.orientation, forearm.rotation, hand.rotation,
                              twist ? twist(side) : 0.f, &history.twist)) return;
    const float upperFollowDeg = akvr::ik::upper_arm_follow_degrees(history.twist.continuous);
    akvr::ik::roll_segment(forearm.position - upper.position, upperFollowDeg + (roll ? roll(side) : 0.f),
                          upper.rotation);
}

DWORD WINAPI install(void* module) {
    HMODULE pinned = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                           static_cast<LPCWSTR>(module), &pinned)) {
        status.store(-1);
        return 0;
    }
    image = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(image + dos->e_lfanew);
    constexpr unsigned char prologue[] = {0x48,0x89,0x4c,0x24,0x08,0x55,0x53,0x56,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41};
    constexpr unsigned char call[] = {0xe8,0xf8,0x91,0x9a,0xff};
    auto* entry = reinterpret_cast<void*>(image + initRva);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->FileHeader.TimeDateStamp != timestamp || nt->OptionalHeader.SizeOfImage != imageSize ||
        std::memcmp(entry, prologue, sizeof(prologue)) != 0 ||
        std::memcmp(reinterpret_cast<const void*>(image + callRva), call, sizeof(call)) != 0) {
        status.store(-2);
        return 0;
    }
    if (MH_Initialize() != MH_OK ||
        MH_CreateHook(entry, reinterpret_cast<void*>(&observe), reinterpret_cast<void**>(&original)) != MH_OK) {
        status.store(-3);
        return 0;
    }
    if (MH_EnableHook(entry) != MH_OK) {
        MH_RemoveHook(entry);
        status.store(-4);
        return 0;
    }
    status.store(1);
    constexpr unsigned char limbPrologue[] = {0x48,0x8b,0xc4,0x89,0x50,0x10,0x55,0x53,0x56,0x57,0x41,0x54,0x41,0x55,0x41,0x56};
    constexpr unsigned char limbCall[] = {0xff,0x90,0xc0,0x02,0x00,0x00};
    auto* limb = reinterpret_cast<void*>(image + limbRva);
    if (std::memcmp(limb, limbPrologue, sizeof(limbPrologue)) == 0 &&
        std::memcmp(reinterpret_cast<const void*>(image + limbReturnRva - sizeof(limbCall)), limbCall, sizeof(limbCall)) == 0 &&
        MH_CreateHook(limb, reinterpret_cast<void*>(&orientLimb), reinterpret_cast<void**>(&originalLimb)) == MH_OK) {
        if (MH_EnableHook(limb) == MH_OK)
            orientationReady.store(true);
        else
            MH_RemoveHook(limb);
    }
    return 0;
}
}

extern "C" __declspec(dllexport) int akvr_arm_calibrated_pose_publish(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose) {
    if (side >= orientations.size() || !orientationReady.load())
        return 0;
    if ((mesh || control) && (!mesh || !control || !pose))
        return 0;

    OrientationTarget next{};
    if (mesh && control) {
        next.pose = *pose;
        if (!akvr::ik::unit(pose->orientation, next.pose.orientation) || !akvr::ik::finite(pose->target) ||
            !akvr::ik::finite(pose->pole) || !std::isfinite(pose->upperLength) || !std::isfinite(pose->lowerLength))
            return 0;
        next.mesh = mesh;
        next.control = control;
        next.time = GetTickCount64();
    }
    AcquireSRWLockExclusive(&orientationLock);
    if (next.mesh) {
        const auto& previous = orientations[side];
        next.binding = next.mesh == previous.mesh && next.control == previous.control &&
            next.time >= previous.time && next.time - previous.time <= 100
            ? previous.binding : ++nextOrientationBinding;
    }
    orientations[side] = next;
    ReleaseSRWLockExclusive(&orientationLock);
    return 1;
}

extern "C" __declspec(dllexport) int akvr_arm_orientation_publish(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::Quat* rotation) {
    const akvr::ik::CalibratedLimbPose pose{rotation ? *rotation : akvr::ik::Quat{}, {}, {}, 0, 0};
    return akvr_arm_calibrated_pose_publish(side, mesh, control, rotation ? &pose : nullptr);
}

extern "C" __declspec(dllexport) int akvr_arm_registration_set_callback(BeforeRegistration callback) {
    const DWORD thread = GetCurrentThreadId();
    const DWORD owner = callbackThread.load(std::memory_order_acquire);
    if (owner && owner != thread)
        return 0;
    if (callback) {
        beforeRegistration = callback;
        callbackThread.store(thread, std::memory_order_release);
    } else if (owner == thread) {
        callbackThread.store(0, std::memory_order_release);
        beforeRegistration = nullptr;
    }
    return 1;
}

extern "C" __declspec(dllexport) int akvr_arm_registration_lookup(
    uintptr_t mesh, uintptr_t tree, Observation* output, uint32_t bytes) {
    if (!output || bytes != sizeof(Observation) || !mesh || !tree)
        return -5;
    *output = {};
    const int state = status.load();
    if (state != 1)
        return state;
    if (!TryAcquireSRWLockShared(&lock))
        return 0;

    bool found = false;
    uint32_t otherMeshes = 0;
    for (std::size_t i = 0; i < count; ++i) {
        const auto& record = history[(next + history.size() - 1 - i) % history.size()];
        if (record.tree != tree)
            continue;
        if (record.mesh != mesh)
            ++otherMeshes;
        else if (!found) {
            *output = record.observation;
            found = true;
        }
    }
    ReleaseSRWLockShared(&lock);
    output->otherMeshes = otherMeshes;
    output->dropped = dropped.load(std::memory_order_relaxed);
    return found ? 1 : 0;
}

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(module);
        if (HANDLE worker = CreateThread(nullptr, 0, install, module, 0, nullptr))
            CloseHandle(worker);
        else
            status.store(-1);
    }
    return TRUE;
}
