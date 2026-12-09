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
constexpr uintptr_t skelControlsRva = 0x304340;
constexpr std::size_t spaceBasesOffset = 0x3f4;
constexpr std::size_t localAtomsOffset = 0x404;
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
EvaluateLimb originalSingleBone = nullptr;
void* singleBoneEntry = nullptr;
using ApplySkelControls = void (*)(void*, int);
ApplySkelControls originalSkelControls = nullptr;
std::atomic<bool> bodyHoldHookReady{false};
SRWLOCK bodyHoldLock = SRWLOCK_INIT;
std::atomic<uintptr_t> bodyHoldMesh{0};
std::atomic<uint64_t> bodyHoldUntil{0};
std::array<BoneAtom, 512> savedLocalAtoms{};
std::array<BoneAtom, 512> savedSpaceBases{};
int savedBoneCount = 0;
std::atomic<uint32_t> bodyHoldApplied{0};
std::atomic<uintptr_t> fingerMesh{0};
std::array<uintptr_t, 30> fingerControls{};
SRWLOCK fingerLock = SRWLOCK_INIT;
struct FingerRotation { int32_t pitch, yaw, roll; };
struct FingerOwners { uintptr_t pawn, controller, vehicle, world, move, tree, combatMove; };
struct FingerSlot { uintptr_t node; uint32_t flagsOffset; };
struct FingerFrame {
    std::array<FingerRotation, 30> rotations;
    std::array<FingerSlot, 256> slots;
    FingerOwners owners;
    uint64_t tick;
    unsigned mask, slotCount, ladderMask;
};
static_assert(sizeof(FingerRotation) == 12 && sizeof(FingerSlot) == 16 && sizeof(FingerOwners) == 56);
FingerFrame fingerFrame{};
using ReadFingerInput = int (*)(unsigned, float*);
ReadFingerInput readFingerInput = nullptr; // guarded by fingerLock
std::atomic<uint32_t> fingerCalls{0}, fingerApplied{0}, fingerOtherThread{0};
// GADGETHOLD 2026-11-20: the gadget script holds a gadget in the right hand with its recorded native finger hold.
// The controller's gadget-aim flags (below) are set for the whole hold, so the finger pose was never applied.
// While this is refreshed (every tick, expires after 150 ms) those flags alone do not block the fingers.
std::atomic<uint64_t> gadgetHoldTick{0};
bool gadgetHoldActive() {
    const auto tick = gadgetHoldTick.load(std::memory_order_relaxed), now = GetTickCount64();
    return tick && now >= tick && now - tick < 150;
}
std::atomic<bool> orientationReady{false};
SRWLOCK orientationLock = SRWLOCK_INIT;
std::array<std::atomic<uintptr_t>, 2> orientedControls{};
struct OrientationTarget {
    uintptr_t mesh, control;
    akvr::ik::CalibratedLimbPose pose;
    uint64_t time;
    uint64_t binding;
    float meshZ = NAN;
    akvr::ik::Quat meshRot{};
    bool hasMeshRot = false, hasMeshOrigin = false;
    akvr::ik::Vec3 meshOrigin{};
    uintptr_t pawn = 0;
    akvr::ik::Vec3 pawnOrigin{};
    uintptr_t ladderPawn = 0;
    akvr::ik::Vec3 ladderMeshOffset{};
};
struct LadderRoot {
    uintptr_t pawn;
    akvr::ik::Vec3 settled;
    uint64_t time;
};
LadderRoot ladderRoot{}; // guarded by orientationLock
std::array<OrientationTarget, 2> orientations{};
std::array<std::atomic<unsigned>, 2> stepRebases{};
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
    const auto address = reinterpret_cast<uintptr_t>(control);
    if (caller != limbReturnRva || originalCount != 0 ||
        (address != orientedControls[0].load(std::memory_order_relaxed) &&
         address != orientedControls[1].load(std::memory_order_relaxed)) ||
        !TryAcquireSRWLockShared(&orientationLock)) {
        originalLimb(control, bone, mesh, output);
        return;
    }

    const unsigned side = orientations[0].control == reinterpret_cast<uintptr_t>(control) ? 0u : 1u;
    const auto target = orientations[side];
    ReleaseSRWLockShared(&orientationLock);
    const auto now = GetTickCount64();
    if (target.mesh != reinterpret_cast<uintptr_t>(mesh) ||
        target.control != reinterpret_cast<uintptr_t>(control) ||
        now < target.time || now - target.time > 100) {
        originalLimb(control, bone, mesh, output);
        return;
    }
    // Reflected SkeletalMeshComponent.LocalToWorldBoneAtom and the limb's
    // EffectorLocation/Space for the executable checked in install().
    auto* effector = static_cast<std::byte*>(control) + 248;
    bool adjusted = false;
    akvr::ik::Vec3 originalTarget{}, correctedTarget{};
    akvr::ik::Quat desiredWrist = target.pose.orientation;
    const bool wantsRebase = std::isfinite(target.meshZ) || target.hasMeshRot || target.hasMeshOrigin;
    const bool locked = wantsRebase && now - target.time <= 45 &&
        TryAcquireSRWLockExclusive(&orientationLock);
    if (locked && orientations[side].time == target.time &&
        orientations[side].binding == target.binding &&
        read<uint8_t>(control, 260) == 2) {
        originalTarget = read<akvr::ik::Vec3>(control, 248);
        if (std::memcmp(&originalTarget, &target.pose.target, sizeof(originalTarget)) == 0) {
            const auto body = read<BoneAtom>(mesh, 2320);
            correctedTarget = originalTarget;
            if (target.hasMeshRot) {
                akvr::ik::Quat bodyRot{};
                if (akvr::ik::unit(body.rotation, bodyRot)) {
                    const akvr::ik::Quat invBody{-bodyRot.x, -bodyRot.y, -bodyRot.z, bodyRot.w};
                    akvr::ik::Quat deltaRot{};
                    if (akvr::ik::unit(akvr::ik::multiply(invBody, target.meshRot), deltaRot) &&
                        std::fabs(deltaRot.w) > 0.707f &&
                        1.f - std::fabs(deltaRot.w) > 1e-7f) {
                        correctedTarget = akvr::ik::rotate(deltaRot, correctedTarget);
                        akvr::ik::Quat rebasedWrist{};
                        if (akvr::ik::unit(akvr::ik::multiply(deltaRot, desiredWrist), rebasedWrist))
                            desiredWrist = rebasedWrist;
                    }
                }
            }
            if (target.hasMeshOrigin) {
                auto origin = body.position;
                if (target.pawn) {
                    // Remove animation motion relative to the pawn while carrying
                    // the wrist along with the pawn's actual cable travel.
                    const auto owner = read<uintptr_t>(mesh, 108);
                    origin = owner == target.pawn
                        ? origin - read<akvr::ik::Vec3>(reinterpret_cast<const void*>(owner), 196) + target.pawnOrigin
                        : target.meshOrigin;
                }
                correctedTarget = correctedTarget +
                    akvr::ik::planted_effector_delta(target.meshOrigin, origin, body.scale, body.rotation);
            }
            else if (std::isfinite(target.meshZ))
                correctedTarget = correctedTarget +
                    akvr::ik::step_effector_delta(body.position.z - target.meshZ, body.scale, body.rotation);
            adjusted = std::memcmp(&originalTarget, &correctedTarget, sizeof(originalTarget)) != 0;
            if (adjusted) std::memcpy(effector, &correctedTarget, sizeof(correctedTarget));
        }
    }
    // UE3 evaluates the world effector against the input mesh. Near the
    // ladder base the camera pass restores the settled root after that solve.
    if (locked && target.hasMeshOrigin && !target.pawn && target.hasMeshRot &&
        orientations[side].time == target.time && orientations[side].binding == target.binding &&
        read<uint8_t>(control, 260) == 0) {
        const auto body = read<BoneAtom>(mesh, 2320);
        if (target.ladderPawn && ladderRoot.pawn == target.ladderPawn &&
            now >= ladderRoot.time && now - ladderRoot.time <= 180 &&
            read<uintptr_t>(mesh, 108) == target.ladderPawn) {
            originalTarget = read<akvr::ik::Vec3>(control, 248);
            if (std::memcmp(&originalTarget, &target.pose.target, sizeof(originalTarget)) == 0) {
                correctedTarget = originalTarget + akvr::ik::held_world_effector_delta(
                    body.position, target.ladderMeshOffset, body.scale, body.rotation, ladderRoot.settled);
                adjusted = std::memcmp(&originalTarget, &correctedTarget, sizeof(originalTarget)) != 0;
                if (adjusted) std::memcpy(effector, &correctedTarget, sizeof(correctedTarget));
            }
        }
        akvr::ik::Quat live{}, delta{}, rebased{};
        if (akvr::ik::unit(body.rotation, live) &&
            akvr::ik::unit(akvr::ik::multiply({-live.x, -live.y, -live.z, live.w}, target.meshRot), delta) &&
            std::fabs(delta.w) > 0.707f &&
            akvr::ik::unit(akvr::ik::multiply(delta, desiredWrist), rebased))
            desiredWrist = rebased;
    }
    originalLimb(control, bone, mesh, output);
    if (adjusted && std::memcmp(effector, &correctedTarget, sizeof(correctedTarget)) == 0)
        std::memcpy(effector, &originalTarget, sizeof(originalTarget));
    if (locked) ReleaseSRWLockExclusive(&orientationLock);
    if (!output || output->count != 3 || output->capacity < 3 || !output->atoms) return;
    if (adjusted) stepRebases[side].fetch_add(1, std::memory_order_relaxed);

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
    struct RollHistory { uint64_t binding; akvr::ik::LimbTwist twist; };
    thread_local RollHistory histories[2]{};
    auto& history = histories[side];
    if (history.binding != target.binding) history = {target.binding, {}};
    if (!akvr::ik::orient_limb(hand.position - forearm.position, desiredWrist, forearm.rotation, hand.rotation,
                              twist ? twist(side) : 0.f, &history.twist)) return;
    const float upperFollowDeg = akvr::ik::upper_arm_follow_degrees(history.twist.continuous);
    akvr::ik::roll_segment(forearm.position - upper.position, upperFollowDeg + (roll ? roll(side) : 0.f),
                          upper.rotation);
}

// BmSDK field offsets for the executable fingerprint checked by install().
bool fingerHasTraversalFlags = false; // Protected by fingerLock.
bool fingerOwnersStillFree(const void* mesh, const FingerFrame& frame, bool ladderGrip) {
    __try {
        const auto& owners = frame.owners;
        const auto* pawn = reinterpret_cast<const void*>(owners.pawn);
        const auto* controller = reinterpret_cast<const void*>(owners.controller);
        const bool hold = gadgetHoldActive();
        if (read<uintptr_t>(mesh, treeOffset) != owners.tree ||
            read<uintptr_t>(controller, 668) != (owners.vehicle ? owners.vehicle : owners.pawn) ||
            read<uintptr_t>(pawn, 156) != owners.world || (!hold && read<uintptr_t>(pawn, 2768) != owners.move) ||
            read<uintptr_t>(pawn, 2680) != owners.combatMove || read<int32_t>(pawn, 1144) <= 0 ||
            (!ladderGrip && read<uintptr_t>(reinterpret_cast<const void*>(owners.world), 1396)) ||
            (read<uint32_t>(controller, 1328) & 65536)) return false;
        // A held ladder hand can use its published curl through the mount,
        // traversal flags and menu pause. A new move still invalidates it.
        if (ladderGrip)
            return !owners.vehicle && !owners.move && !owners.combatMove &&
                !read<uintptr_t>(pawn, 2768);
        // Batarang / gadget aim and gadget-button flags: the game's hand belongs to the gadget, unless the gadget script
        // is holding the gadget with its own finger pose (GADGETHOLD).
        if (!owners.vehicle && !hold &&
            ((read<uint32_t>(controller, 3448) & (8 | 128 | 512)) || (read<uint32_t>(controller, 3452) & 16777216))) return false;
        if (owners.vehicle) {
            const auto* car = reinterpret_cast<const void*>(owners.vehicle);
            // Managed publication already identifies a locally seated cockpit driver.
            // Pursuit throttle/brake and cockpit Battle Mode do not change finger ownership.
            return read<uintptr_t>(car, 1480) == owners.pawn &&
                !(read<uint32_t>(car, 4568) & 16777216) &&
                (!owners.move || (read<uint32_t>(reinterpret_cast<const void*>(owners.move), 992) & 17) == 17);
        } else {
            const auto physics = read<uint8_t>(pawn, 283);
            const bool stationaryCrouch = physics == 0 && !owners.move && !read<uintptr_t>(controller, 2340) &&
                ((read<uint32_t>(pawn, 936) & (1u << 4)) || (read<uint32_t>(controller, 3448) & (1u << 11)));
            if ((physics != 1 && !stationaryCrouch && !hold) || read<uintptr_t>(pawn, 812) ||
                (fingerHasTraversalFlags && ((read<uint32_t>(pawn, 7428) & (1048576 | 2097152)) ||
                (read<uint32_t>(pawn, 7432) & (64 | 128)) || (read<uint32_t>(pawn, 7436) & 0x80000000u)))) return false;
        }
        if (!hold) {
            for (unsigned i = 0; i < frame.slotCount; ++i) {
                const auto& slot = frame.slots[i];
                const auto* node = reinterpret_cast<const void*>(slot.node);
                if ((read<uint32_t>(node, slot.flagsOffset) & 1) &&
                    ((read<uint32_t>(node, 128) & 1) || read<float>(node, 152) > .001f)) return false;
            }
        }
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool applyFingerPose(void* control, int bone, void* mesh, BoneOutput* output) {
    constexpr std::size_t flagsOffset = 248;
    constexpr std::size_t rotationOffset = 276;
    constexpr uint32_t applyRotation = 2;
    const auto meshAddress = reinterpret_cast<uintptr_t>(mesh);
    AcquireSRWLockExclusive(&fingerLock);
    for (unsigned i = 0; i < fingerControls.size(); ++i) {
        if (meshAddress != fingerMesh.load(std::memory_order_relaxed) ||
            fingerControls[i] != reinterpret_cast<uintptr_t>(control)) continue;
        fingerCalls.fetch_add(1, std::memory_order_relaxed);
        if (callbackThread.load(std::memory_order_relaxed) != GetCurrentThreadId())
            fingerOtherThread.fetch_add(1, std::memory_order_relaxed);
        const auto now = GetTickCount64();
        const unsigned side = i / 15;
        float currentInput[3]{};
        const bool ladderGrip = (fingerFrame.ladderMask & (1u << side)) != 0;
        if (!(fingerFrame.mask & (1u << side)) || now < fingerFrame.tick || now - fingerFrame.tick > 100 ||
            (!ladderGrip && (!readFingerInput || readFingerInput(side, currentInput) != 1)) ||
            !fingerOwnersStillFree(mesh, fingerFrame, ladderGrip)) break;
        auto* flags = static_cast<std::byte*>(control) + flagsOffset;
        auto* rotation = static_cast<std::byte*>(control) + rotationOffset;
        const auto previous = read<uint32_t>(control, flagsOffset);
        const auto previousRotation = read<FingerRotation>(control, rotationOffset);
        // Only the worker evaluating this registered control can see the temporary pose.
        const auto enabledFlags = previous | applyRotation;
        std::memcpy(flags, &enabledFlags, sizeof(enabledFlags));
        std::memcpy(rotation, &fingerFrame.rotations[i], sizeof(FingerRotation));
        originalSingleBone(control, bone, mesh, output);
        std::memcpy(rotation, &previousRotation, sizeof(previousRotation));
        std::memcpy(flags, &previous, sizeof(previous));
        if (output && output->count == 1) fingerApplied.fetch_add(1, std::memory_order_relaxed);
        ReleaseSRWLockExclusive(&fingerLock);
        return true;
    }
    ReleaseSRWLockExclusive(&fingerLock);
    return false;
}

void evaluateSingleBone(void* control, int bone, void* mesh, BoneOutput* output) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - image;
    const auto meshAddress = reinterpret_cast<uintptr_t>(mesh);
    if (caller == limbReturnRva && meshAddress && meshAddress == fingerMesh.load(std::memory_order_acquire) &&
        applyFingerPose(control, bone, mesh, output)) return;
    originalSingleBone(control, bone, mesh, output);
}

// GADGETKEEPIK: snapshot Batman's unmodified LocalAtoms + SpaceBases at entry to USkeletalMeshComponent::ApplySkelControls
// (after RAnimNode_Pose has already ticked AnimNotifies, and BEFORE any VR SkelControls run). While a Keep-IK gadget
// trigger is active, restore that clean idle pose before calling originalSkelControls so legs/pelvis/spine remain in the
// normal idle pose while tracked arms, torso lean, fingers, and head tracking still run cleanly on top.
void applyBodyHoldProtected(void* mesh) {
    __try {
        const auto localAtoms = read<BoneOutput>(mesh, localAtomsOffset);
        const auto spaceBases = read<BoneOutput>(mesh, spaceBasesOffset);
        if (localAtoms.atoms && spaceBases.atoms &&
            localAtoms.count > 0 && localAtoms.count == spaceBases.count &&
            localAtoms.count <= static_cast<int>(savedLocalAtoms.size()) &&
            localAtoms.count <= localAtoms.capacity &&
            spaceBases.count <= spaceBases.capacity) {
            const uint64_t until = bodyHoldUntil.load(std::memory_order_acquire);
            const uint64_t now = GetTickCount64();
            const bool holdNow = until != 0 && now <= until;
            AcquireSRWLockExclusive(&bodyHoldLock);
            if (holdNow) {
                if (savedBoneCount == localAtoms.count) {
                    std::memcpy(localAtoms.atoms, savedLocalAtoms.data(),
                                static_cast<std::size_t>(savedBoneCount) * sizeof(BoneAtom));
                    std::memcpy(spaceBases.atoms, savedSpaceBases.data(),
                                static_cast<std::size_t>(savedBoneCount) * sizeof(BoneAtom));
                    bodyHoldApplied.fetch_add(1, std::memory_order_relaxed);
                }
            } else {
                std::memcpy(savedLocalAtoms.data(), localAtoms.atoms,
                            static_cast<std::size_t>(localAtoms.count) * sizeof(BoneAtom));
                std::memcpy(savedSpaceBases.data(), spaceBases.atoms,
                            static_cast<std::size_t>(spaceBases.count) * sizeof(BoneAtom));
                savedBoneCount = localAtoms.count;
            }
            ReleaseSRWLockExclusive(&bodyHoldLock);
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        bodyHoldMesh.store(0, std::memory_order_release);
        bodyHoldUntil.store(0, std::memory_order_release);
    }
}

void applySkelControlsHook(void* mesh, int arg2) {
    const auto meshAddress = reinterpret_cast<uintptr_t>(mesh);
    if (meshAddress && meshAddress == bodyHoldMesh.load(std::memory_order_acquire)) {
        applyBodyHoldProtected(mesh);
    }
    originalSkelControls(mesh, arg2);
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
    constexpr unsigned char skelPrologue[] = {0x48,0x8b,0xc4,0x89,0x50,0x10,0x48,0x89,0x48,0x08,0x55,0x53,0x56,0x57,0x41,0x54};
    auto* skelControls = reinterpret_cast<void*>(image + skelControlsRva);
    if (std::memcmp(skelControls, skelPrologue, sizeof(skelPrologue)) == 0 &&
        MH_CreateHook(skelControls, reinterpret_cast<void*>(&applySkelControlsHook),
                      reinterpret_cast<void**>(&originalSkelControls)) == MH_OK) {
        if (MH_EnableHook(skelControls) == MH_OK)
            bodyHoldHookReady.store(true);
        else
            MH_RemoveHook(skelControls);
    }
    return 0;
}
}

extern "C" __declspec(dllexport) int akvr_finger_evaluation_bind_v3(uintptr_t mesh,
    const uintptr_t* controls, unsigned count, int traversalFlags) {
    if (callbackThread.load(std::memory_order_acquire) != GetCurrentThreadId()) return 0;
    if (!mesh && !controls && !count) {
        AcquireSRWLockExclusive(&fingerLock);
        fingerMesh = 0;
        fingerControls.fill(0);
        fingerFrame.mask = 0;
        ReleaseSRWLockExclusive(&fingerLock);
        return 1;
    }
    if (!mesh || !controls || count != fingerControls.size() || !orientationReady.load()) return 0;
    ReadFingerInput readInput = nullptr;
    for (const auto* name : {L"dinput8Hooked.dll", L"dinput8.dll", L"version.dll"}) {
        const HMODULE module = GetModuleHandleW(name);
        if (!module) continue;
        readInput = reinterpret_cast<ReadFingerInput>(GetProcAddress(module, "akvr_read_hand_gesture"));
        if (readInput) break;
    }
    if (!readInput) return 0;
    constexpr std::size_t calculateTransformsSlot = 0x2c0;
    std::array<uintptr_t, 30> verified{};
    void* entry = nullptr;
    for (unsigned i = 0; i < count; ++i) {
        if (!controls[i]) continue; // An entire unavailable hand has zero entries.
        const auto vtable = read<uintptr_t>(reinterpret_cast<void*>(controls[i]), 0);
        if (vtable < image || vtable - image > imageSize - calculateTransformsSlot - sizeof(void*)) return 0;
        const auto function = read<void*>(reinterpret_cast<void*>(vtable), calculateTransformsSlot);
        if (entry && entry != function) return 0;
        entry = function;
        verified[i] = controls[i];
    }
    const auto address = reinterpret_cast<uintptr_t>(entry);
    if (address < image || address - image >= imageSize || address == image + limbRva) return 0;
    MEMORY_BASIC_INFORMATION region{};
    if (!VirtualQuery(entry, &region, sizeof(region)) || region.AllocationBase != reinterpret_cast<void*>(image) ||
        region.Protect != PAGE_EXECUTE_READ) return 0;
    if (!singleBoneEntry) {
        if (MH_CreateHook(entry, reinterpret_cast<void*>(&evaluateSingleBone),
                          reinterpret_cast<void**>(&originalSingleBone)) != MH_OK) return 0;
        if (MH_EnableHook(entry) != MH_OK) {
            MH_RemoveHook(entry);
            return 0;
        }
        singleBoneEntry = entry;
    }
    if (singleBoneEntry != entry) return 0;
    AcquireSRWLockExclusive(&fingerLock);
    fingerHasTraversalFlags = traversalFlags != 0;
    fingerControls = verified;
    readFingerInput = readInput;
    fingerFrame.mask = 0;
    fingerCalls.store(0, std::memory_order_relaxed);
    fingerApplied.store(0, std::memory_order_relaxed);
    fingerOtherThread.store(0, std::memory_order_relaxed);
    fingerMesh.store(mesh, std::memory_order_release);
    ReleaseSRWLockExclusive(&fingerLock);
    return 1;
}

extern "C" __declspec(dllexport) int akvr_finger_evaluation_bind_v2(uintptr_t mesh,
    const uintptr_t* controls, unsigned count) {
    return akvr_finger_evaluation_bind_v3(mesh, controls, count, 1);
}

extern "C" __declspec(dllexport) void akvr_finger_gadget_hold(int on) {
    gadgetHoldTick.store(on ? GetTickCount64() : 0, std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) int akvr_finger_pose_publish_v2(uintptr_t mesh, unsigned mask,
    const FingerRotation* rotations, const FingerOwners* owners, const FingerSlot* slots, unsigned count,
    unsigned ladderMask) {
    if (!mesh || mask > 3 || callbackThread.load(std::memory_order_acquire) != GetCurrentThreadId() ||
        (mask && (!rotations || !owners || !owners->pawn || !owners->controller || !owners->world || !owners->tree ||
            count > fingerFrame.slots.size() || (count && !slots)))) return 0;
    AcquireSRWLockExclusive(&fingerLock);
    const bool bound = mesh == fingerMesh.load(std::memory_order_relaxed);
    if (bound) {
        fingerFrame.mask = mask;
        fingerFrame.ladderMask = ladderMask & mask;
        if (mask) {
            std::memcpy(fingerFrame.rotations.data(), rotations, sizeof(fingerFrame.rotations));
            if (count) std::memcpy(fingerFrame.slots.data(), slots, count * sizeof(FingerSlot));
            fingerFrame.owners = *owners;
            fingerFrame.slotCount = count;
            fingerFrame.tick = GetTickCount64();
        }
    }
    ReleaseSRWLockExclusive(&fingerLock);
    return bound ? 1 : 0;
}

extern "C" __declspec(dllexport) int akvr_finger_pose_publish(uintptr_t mesh, unsigned mask,
    const FingerRotation* rotations, const FingerOwners* owners, const FingerSlot* slots, unsigned count) {
    return akvr_finger_pose_publish_v2(mesh, mask, rotations, owners, slots, count, 0);
}

extern "C" __declspec(dllexport) void akvr_finger_pose_release(uintptr_t mesh, unsigned mask) {
    if (callbackThread.load(std::memory_order_acquire) != GetCurrentThreadId()) return;
    AcquireSRWLockExclusive(&fingerLock);
    if (mesh == fingerMesh.load(std::memory_order_relaxed)) {
        fingerFrame.mask &= ~mask;
        fingerFrame.ladderMask &= ~mask;
    }
    ReleaseSRWLockExclusive(&fingerLock);
}

extern "C" __declspec(dllexport) int akvr_finger_evaluation_counts(uintptr_t mesh,
    uint32_t* calls, uint32_t* applied, uint32_t* otherThread) {
    if (!mesh || mesh != fingerMesh.load(std::memory_order_acquire) || !calls || !applied || !otherThread) return 0;
    *calls = fingerCalls.load(std::memory_order_relaxed);
    *applied = fingerApplied.load(std::memory_order_relaxed);
    *otherThread = fingerOtherThread.load(std::memory_order_relaxed);
    return 1;
}

static int publishCalibratedPose(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose,
    float meshZ, const akvr::ik::Quat* meshRot, const akvr::ik::Vec3* meshOrigin, uintptr_t pawn = 0,
    uintptr_t ladderPawn = 0, const akvr::ik::Vec3* ladderMeshOffset = nullptr) {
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
        next.meshZ = meshZ;
        if (meshOrigin && akvr::ik::finite(*meshOrigin)) {
            next.hasMeshOrigin = true;
            next.meshOrigin = *meshOrigin;
            if (pawn && read<uintptr_t>(reinterpret_cast<const void*>(mesh), 108) == pawn) {
                const auto root = read<akvr::ik::Vec3>(reinterpret_cast<const void*>(pawn), 196);
                if (akvr::ik::finite(root)) {
                    next.pawn = pawn;
                    next.pawnOrigin = root;
                }
            }
            if (pawn && !next.pawn) next.hasMeshOrigin = false;
        }
        if (meshRot && akvr::ik::unit(*meshRot, next.meshRot))
            next.hasMeshRot = true;
        if (ladderPawn && ladderMeshOffset && akvr::ik::finite(*ladderMeshOffset)) {
            next.ladderPawn = ladderPawn;
            next.ladderMeshOffset = *ladderMeshOffset;
        }
    }
    AcquireSRWLockExclusive(&orientationLock);
    if (next.mesh) {
        const auto& previous = orientations[side];
        next.binding = next.mesh == previous.mesh && next.control == previous.control &&
            next.time >= previous.time && next.time - previous.time <= 100
            ? previous.binding : ++nextOrientationBinding;
        if (std::isfinite(next.meshZ) || next.hasMeshRot || next.hasMeshOrigin)
            if (!next.ladderPawn && read<uint8_t>(reinterpret_cast<const void*>(control), 260) == 2)
                std::memcpy(reinterpret_cast<std::byte*>(control) + 248, &next.pose.target, sizeof(next.pose.target));
    }
    orientations[side] = next;
    orientedControls[side].store(next.control, std::memory_order_relaxed);
    ReleaseSRWLockExclusive(&orientationLock);
    return 1;
}

extern "C" __declspec(dllexport) void akvr_arm_ladder_root_observe(
    uintptr_t pawn, const akvr::ik::Vec3* settled) {
    if (pawn && (!settled || !akvr::ik::finite(*settled))) return;
    AcquireSRWLockExclusive(&orientationLock);
    ladderRoot = pawn ? LadderRoot{pawn, *settled, GetTickCount64()} : LadderRoot{};
    ReleaseSRWLockExclusive(&orientationLock);
}

extern "C" __declspec(dllexport) int akvr_arm_ladder_pose_publish(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose,
    const akvr::ik::Vec3* meshOrigin, const akvr::ik::Quat* meshRot, uintptr_t pawn,
    const akvr::ik::Vec3* meshOffset) {
    if (!pawn || !meshOffset || !akvr::ik::finite(*meshOffset)) return 0;
    return publishCalibratedPose(side, mesh, control, pose, NAN, meshRot, meshOrigin, 0, pawn, meshOffset);
}

extern "C" __declspec(dllexport) int akvr_arm_grapple_pose_publish(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose,
    const akvr::ik::Vec3* meshOrigin, const akvr::ik::Quat* meshRot, uintptr_t pawn) {
    return publishCalibratedPose(side, mesh, control, pose, NAN, meshRot, meshOrigin, pawn);
}

extern "C" __declspec(dllexport) int akvr_arm_calibrated_pose_publish_v4(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose,
    const akvr::ik::Vec3* meshOrigin, const akvr::ik::Quat* meshRot) {
    return publishCalibratedPose(side, mesh, control, pose, NAN, meshRot, meshOrigin);
}

extern "C" __declspec(dllexport) int akvr_arm_calibrated_pose_publish_v3(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose,
    float meshZ, const akvr::ik::Quat* meshRot) {
    return publishCalibratedPose(side, mesh, control, pose, meshZ, meshRot, nullptr);
}

extern "C" __declspec(dllexport) int akvr_arm_calibrated_pose_publish_v2(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose, float meshZ) {
    return akvr_arm_calibrated_pose_publish_v3(side, mesh, control, pose, meshZ, nullptr);
}

extern "C" __declspec(dllexport) int akvr_arm_effector_matches(uintptr_t control, const akvr::ik::Vec3* target) {
    if (!control || !target) return 0;
    AcquireSRWLockShared(&orientationLock);
    const bool matches = std::memcmp(reinterpret_cast<const std::byte*>(control) + 248, target, sizeof(*target)) == 0;
    ReleaseSRWLockShared(&orientationLock);
    return matches ? 1 : 0;
}

extern "C" __declspec(dllexport) unsigned akvr_arm_step_rebases(unsigned side) {
    return side < stepRebases.size() ? stepRebases[side].load(std::memory_order_relaxed) : 0;
}

extern "C" __declspec(dllexport) int akvr_arm_calibrated_pose_publish(
    unsigned side, uintptr_t mesh, uintptr_t control, const akvr::ik::CalibratedLimbPose* pose) {
    return akvr_arm_calibrated_pose_publish_v2(side, mesh, control, pose, NAN);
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

extern "C" __declspec(dllexport) int akvr_body_pose_hold(uintptr_t mesh, int hold) {
    if (!bodyHoldHookReady.load(std::memory_order_acquire)) return 0;
    const uintptr_t prev = bodyHoldMesh.exchange(mesh, std::memory_order_acq_rel);
    if (prev != mesh) {
        AcquireSRWLockExclusive(&bodyHoldLock);
        savedBoneCount = 0;
        ReleaseSRWLockExclusive(&bodyHoldLock);
    }
    bodyHoldUntil.store(hold ? GetTickCount64() + 180 : 0, std::memory_order_release);
    return 1;
}

extern "C" __declspec(dllexport) uint32_t akvr_body_pose_hold_count() {
    return bodyHoldApplied.load(std::memory_order_relaxed);
}

// Clear per-world object pointer caches (history, orientations, finger owners, body hold)
// across level/menu transitions so recycled UE3 UObject addresses never suppress registration
// or dereference freed world objects.
extern "C" __declspec(dllexport) void akvr_arm_registration_reset_world() {
    AcquireSRWLockExclusive(&lock);
    next = 0;
    count = 0;
    ReleaseSRWLockExclusive(&lock);

    AcquireSRWLockExclusive(&orientationLock);
    orientations[0] = {};
    orientations[1] = {};
    for (auto& control : orientedControls) control.store(0, std::memory_order_relaxed);
    ReleaseSRWLockExclusive(&orientationLock);

    AcquireSRWLockExclusive(&fingerLock);
    fingerMesh.store(0, std::memory_order_release);
    fingerControls.fill(0);
    fingerFrame.mask = 0;
    fingerFrame.slotCount = 0;
    fingerFrame.owners = {};
    fingerFrame.tick = 0;
    ReleaseSRWLockExclusive(&fingerLock);

    gadgetHoldTick.store(0, std::memory_order_release);

    AcquireSRWLockExclusive(&bodyHoldLock);
    bodyHoldMesh.store(0, std::memory_order_release);
    bodyHoldUntil.store(0, std::memory_order_release);
    savedBoneCount = 0;
    ReleaseSRWLockExclusive(&bodyHoldLock);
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
