#include "gadget_aim.h"
#include "forearm_hologram.h"
#include "roomscale_solver.h"
#include "../core/atomic_snapshot.h"
#include "../ik/arm_input.h"
#include "../ik/limb_orientation.h"
#include <windows.h>
#include <mmsystem.h>
#include <array>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <map>
#include <mutex>

namespace {
struct HandTarget { float point[3]; float meters; uint64_t tick; };
static_assert(sizeof(HandTarget) == 24);
// The right controller's aim pose in tracking space, with the mapping the arm IK uses at the same moment.
struct XrAim { float head[3], position[3], rotation[4]; float referenceYaw, baseYaw, units; uint64_t tick; };
akvr::AtomicSnapshot<HandTarget> target;
struct BatarangFocus { uintptr_t pawn, actor; float point[3], free[3]; uint64_t tick; };
akvr::AtomicSnapshot<BatarangFocus> batarangFocus;
akvr::AtomicSnapshot<XrAim> xrAim;
std::mutex lock;
std::map<std::string, int> modes;   // every gadget seen or saved
std::map<std::string, int> useIk;   // GADGETKEEPIK: 0 = native anim, 1 = keep tracked IK arms/body
std::map<std::string, int> throwTrigger;   // GADGETTHROW: 1 = swing-and-release grip fires the gadget
std::string current;
constexpr uint64_t FreshMs = 250;
std::atomic<bool> poseOn{true};
std::atomic<int> poseMask{17};   // GADGETEQUIP: native equip, then the normal body (1) with the gadget kept in the hand (16)

bool recent(uint64_t tick)
{
    const auto now = GetTickCount64();
    return tick && now >= tick && now - tick <= FreshMs;
}

bool fresh(HandTarget& t)
{
    return target.read(t) && recent(t.tick) && t.meters > 0 &&
        std::isfinite(t.point[0]) && std::isfinite(t.point[1]) && std::isfinite(t.point[2]);
}

bool current_is_hand()
{
    std::lock_guard guard(lock);
    if (current.empty()) return false;
    const auto it = modes.find(current);
    return it != modes.end() && it->second == 1;
}

void rotate(const float q[4], const float v[3], float out[3])
{   // the same formula as quat_rotate in xr.cpp
    const float x = q[0], y = q[1], z = q[2], w = q[3];
    const float tx = 2 * (y * v[2] - z * v[1]), ty = 2 * (z * v[0] - x * v[2]), tz = 2 * (x * v[1] - y * v[0]);
    out[0] = v[0] + w * tx + (y * tz - z * ty);
    out[1] = v[1] + w * ty + (z * tx - x * tz);
    out[2] = v[2] + w * tz + (x * ty - y * tx);
}

bool fresh_aim(XrAim& aim) { return xrAim.read(aim) && recent(aim.tick); }

// Ray along the aim pose's -Z, in tracking space.
void xr_ray(const XrAim& aim, float forward[3])
{
    static const float kForward[3] = {0, 0, -1};
    rotate(aim.rotation, kForward, forward);
}
}

extern "C" __declspec(dllexport) int akvr_gadget_aim_api_version() { return 2; }

void akvr_gadget_publish_xr(const float head[3], const float aimPosition[3], const float aimRotation[4], bool valid,
    float referenceYaw, float baseYaw, float unitsPerMeter)
{
    XrAim aim{};
    if (valid && std::isfinite(referenceYaw) && std::isfinite(baseYaw) && unitsPerMeter >= 1) {
        std::memcpy(aim.head, head, sizeof(aim.head));
        std::memcpy(aim.position, aimPosition, sizeof(aim.position));
        std::memcpy(aim.rotation, aimRotation, sizeof(aim.rotation));
        aim.referenceYaw = referenceYaw;
        aim.baseYaw = baseYaw;
        aim.units = unitsPerMeter;
        aim.tick = GetTickCount64();
    }
    xrAim.publish(aim);
}

// World ray of the right controller (the arm IK's view mapping: eye + view turn * basis * offset).
// origin and dir in world units; pawnLocation is the pawn at the camera pass, so the script can carry the
// ray with the pawn as the arm IK does. Returns 1 when fresh.
extern "C" __declspec(dllexport) int akvr_gadget_hand_ray(float origin[3], float dir[3], float pawnLocation[3], float* unitsPerMeter)
{
    if (!origin || !dir) return 0;
    XrAim aim{};
    akvr::ik::ArmView view{};
    if (!fresh_aim(aim) || !akvr_arm_ik_latest_view(view)) return 0;
    const auto b = akvr::roomscale::Basis::from(aim.referenceYaw, aim.baseYaw, aim.units);
    const float d[3] = {aim.position[0] - aim.head[0], aim.position[1] - aim.head[1], aim.position[2] - aim.head[2]};
    float f[3];
    xr_ray(aim, f);
    // OpenXR (x right, y up, -z ahead) -> game axes, as make_target does
    const float local[3] = {(b.a * d[0] + b.b * d[2]) * aim.units, (b.c * d[0] + b.d * d[2]) * aim.units, d[1] * aim.units};
    const float ray[3] = {b.a * f[0] + b.b * f[2], b.c * f[0] + b.d * f[2], f[1]};
    const float turn = view.heading - aim.baseYaw, c = std::cos(turn), s = std::sin(turn);
    origin[0] = view.eye.x + c * local[0] - s * local[1];
    origin[1] = view.eye.y + s * local[0] + c * local[1];
    origin[2] = view.eye.z + local[2];
    dir[0] = c * ray[0] - s * ray[1];
    dir[1] = s * ray[0] + c * ray[1];
    dir[2] = ray[2];
    if (pawnLocation) { pawnLocation[0] = view.pawnLocation.x; pawnLocation[1] = view.pawnLocation.y; pawnLocation[2] = view.pawnLocation.z; }
    if (unitsPerMeter) *unitsPerMeter = aim.units;
    for (int i = 0; i < 3; ++i) if (!std::isfinite(origin[i]) || !std::isfinite(dir[i])) return 0;
    return 1;
}

// The script reports the gadget in use (class name), or null / "" for none.
extern "C" __declspec(dllexport) void akvr_gadget_current(const char* name)
{
    std::lock_guard guard(lock);
    current = name && *name ? name : "";
    if (!current.empty()) modes.try_emplace(current, 0);
}

extern "C" __declspec(dllexport) int akvr_gadget_aim_mode(const char* name)
{
    if (!name || !*name) return 0;
    std::lock_guard guard(lock);
    const auto it = modes.find(name);
    return it == modes.end() ? 0 : it->second;
}

// World hit point of the right-hand ray and its distance in metres from the controller. meters <= 0 clears it.
extern "C" __declspec(dllexport) void akvr_gadget_aim_target(float x, float y, float z, float meters)
{
    target.publish({{x, y, z}, meters, meters > 0 ? GetTickCount64() : 0});
}

bool akvr_gadget_hand_target(float point[3], float& meters)
{
    HandTarget t{};
    if (!current_is_hand() || !fresh(t)) return false;
    std::memcpy(point, t.point, sizeof(t.point));
    meters = t.meters;
    return true;
}

// GADGETALIGN 2026-11-20 (screenshot: the ring sat away from where the gadget aimed): the reticle is placed at the very
// world point the game aims at, converted back into tracking space with the inverse of the arm IK's view mapping
// (world = eye + turn * basis * (tracking - head) * units). Falls back to the old placement when no view is fresh.
static bool world_to_tracking(const float world[3], float out[3],
                              const XrAim& aim, const akvr::ik::ArmView& view)
{
    const auto b = akvr::roomscale::Basis::from(aim.referenceYaw, aim.baseYaw, aim.units);
    const float dx = world[0] - view.eye.x, dy = world[1] - view.eye.y, dz = world[2] - view.eye.z;
    const float turn = view.heading - aim.baseYaw, c = std::cos(turn), s = std::sin(turn);
    const float X = c * dx + s * dy, Y = -s * dx + c * dy;   // undo the view turn
    // undo the basis (a rotation in the floor plane): game X/Y -> OpenXR x/z, game Z -> OpenXR y
    out[0] = aim.head[0] + (b.a * X + b.c * Y) / aim.units;
    out[1] = aim.head[1] + dz / aim.units;
    out[2] = aim.head[2] + (b.b * X + b.d * Y) / aim.units;
    return std::isfinite(out[0]) && std::isfinite(out[1]) && std::isfinite(out[2]);
}

static bool world_to_tracking(const float world[3], float out[3])
{
    XrAim aim{};
    akvr::ik::ArmView view{};
    return fresh_aim(aim) && akvr_arm_ik_latest_view(view) && world_to_tracking(world, out, aim, view);
}

extern "C" __declspec(dllexport) void akvr_batarang_focus_publish(uintptr_t pawn, uintptr_t actor,
    float x, float y, float z, float freeX, float freeY, float freeZ)
{
    batarangFocus.publish({pawn, actor, {x, y, z}, {freeX, freeY, freeZ}, pawn ? GetTickCount64() : 0});
}

bool akvr_batarang_focus_active()
{
    BatarangFocus focus{};
    return batarangFocus.read(focus) && focus.pawn && recent(focus.tick);
}

bool akvr_batarang_focus_point(const float head[3], const float forward[3], float out[3], bool& locked)
{
    // Target selection ticks on the game thread. Use the compositor pose for free-aim direction
    // and use the sampled hit for depth, so slow raycasts never step the reticle across the view.
    static uintptr_t pawn = 0, actor = 0, depthPawn = 0;
    static uint64_t start = 0, lastFrame = 0;
    static float shown[3]{}, offset[3]{};
    static float depth = 0.f;
    BatarangFocus focus{};
    XrAim aim{};
    akvr::ik::ArmView view{};
    if (!batarangFocus.read(focus) || !focus.pawn || !recent(focus.tick)) {
        pawn = depthPawn = 0;
        return false;
    }
    const bool haveView = akvr_arm_ik_latest_view(view);
    if (haveView && focus.pawn != view.pawn) { pawn = depthPawn = 0; return false; }
    if (!haveView || !fresh_aim(aim)) {
        // A missed view sample should move the existing reticle onto the head ray at its last depth.
        const float fallbackDepth = depthPawn == focus.pawn ? depth : 2.f;
        for (int i = 0; i < 3; ++i) out[i] = head[i] + forward[i] * fallbackDepth;
        pawn = 0;
        locked = false;
        return true;
    }

    const uint64_t now = GetTickCount64();
    const bool reset = pawn != focus.pawn || !recent(lastFrame);
    const float hitDepth = std::hypot(focus.free[0] - view.eye.x, focus.free[1] - view.eye.y,
        focus.free[2] - view.eye.z) / aim.units;
    if (!std::isfinite(hitDepth)) { pawn = 0; return false; }
    const float goalDepth = std::clamp(hitDepth, .15f, 80.f);
    const float dt = reset ? 0.f : float(now - lastFrame);
    // Pull forward immediately when a floor or wall is closer; smoothing outward stays on its near side.
    depth = reset || goalDepth < depth ? goalDepth : depth + (goalDepth - depth) * -std::expm1(-dt / 65.f);
    depthPawn = focus.pawn;

    // Invert world_to_tracking for the live free-aim point so lock transitions can still
    // interpolate in world space across both eyes, even as the player turns.
    const auto basis = akvr::roomscale::Basis::from(aim.referenceYaw, aim.baseYaw, aim.units);
    const float x = (head[0] + forward[0] * depth - aim.head[0]) * aim.units;
    const float y = (head[1] + forward[1] * depth - aim.head[1]) * aim.units;
    const float z = (head[2] + forward[2] * depth - aim.head[2]) * aim.units;
    const float localX = basis.a * x + basis.b * z, localY = basis.c * x + basis.d * z;
    const float turn = view.heading - aim.baseYaw, c = std::cos(turn), s = std::sin(turn);
    const float freePoint[3] = {view.eye.x + c * localX - s * localY,
        view.eye.y + s * localX + c * localY, view.eye.z + y};
    const float* goal = focus.actor ? focus.point : freePoint;

    if (reset) {
        pawn = focus.pawn;
        actor = 0;
        start = 0;
        std::copy_n(freePoint, 3, shown);
    }
    if (actor != focus.actor) {
        actor = focus.actor;
        start = now;
        for (int i = 0; i < 3; ++i) offset[i] = shown[i] - goal[i];
    }
    constexpr float glideMs = 140.f;
    const float t = start ? (std::min)(1.f, float(now - start) / glideMs) : 1.f;
    const float remainder = 1.f - t * t * (3.f - 2.f * t);
    for (int i = 0; i < 3; ++i) shown[i] = goal[i] + offset[i] * remainder;
    lastFrame = now;
    locked = actor != 0;
    return world_to_tracking(shown, out, aim, view);
}

namespace {
akvr::AtomicSnapshot<akvr::forearm::Settings> forearmOptions;
std::atomic<bool> forearmOptionsReady{false};
std::atomic<bool> forearmBeamEnabled{true};
akvr::AtomicSnapshot<akvr::forearm::Offsets> forearmOffsets;
akvr::AtomicSnapshot<akvr::forearm::Angles> forearmAngles;
std::atomic<float> forearmLauncherScale{1.f};
}

akvr::forearm::Settings akvr::forearm::settings()
{
    Settings value;
    if (forearmOptionsReady.load(std::memory_order_acquire)) forearmOptions.read(value);
    return value;
}

void akvr::forearm::set_settings(Settings value)
{
    forearmOptions.publish(sanitize(value));
    forearmOptionsReady.store(true, std::memory_order_release);
}

extern "C" __declspec(dllexport) void akvr_forearm_settings(akvr::forearm::Settings* value)
{
    if (value) *value = akvr::forearm::settings();
}

akvr::forearm::Offsets akvr::forearm::offsets()
{
    Offsets value{};
    forearmOffsets.read(value);
    return value;
}

void akvr::forearm::set_offsets(Offsets value)
{
    for (auto axes : {value.launcher, value.panel})
        for (int axis = 0; axis < 3; ++axis)
            axes[axis] = std::isfinite(axes[axis]) ? std::clamp(axes[axis], -20.f, 20.f) : 0.f;
    forearmOffsets.publish(value);
}

extern "C" __declspec(dllexport) void akvr_forearm_read_offsets(akvr::forearm::Offsets* value)
{
    if (value) *value = akvr::forearm::offsets();
}

akvr::forearm::Angles akvr::forearm::angles()
{
    Angles value{};
    forearmAngles.read(value);
    return value;
}

void akvr::forearm::set_angles(Angles value)
{
    for (auto pair : {value.launcher, value.panel})
        for (int axis = 0; axis < 2; ++axis)
            pair[axis] = std::isfinite(pair[axis]) ? std::clamp(pair[axis], -60.f, 60.f) : 0.f;
    forearmAngles.publish(value);
}

extern "C" __declspec(dllexport) void akvr_forearm_read_angles(akvr::forearm::Angles* value)
{
    if (value) *value = akvr::forearm::angles();
}

float akvr::forearm::launcher_scale()
{
    return forearmLauncherScale.load(std::memory_order_relaxed);
}

void akvr::forearm::set_launcher_scale(float value)
{
    forearmLauncherScale.store(std::isfinite(value) ? std::clamp(value, .6f, 1.4f) : 1.f,
        std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) float akvr_forearm_launcher_scale()
{
    return akvr::forearm::launcher_scale();
}

bool akvr::forearm::beam_enabled()
{
    return forearmBeamEnabled.load(std::memory_order_relaxed);
}

void akvr::forearm::set_beam_enabled(bool enabled)
{
    forearmBeamEnabled.store(enabled, std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) int akvr_forearm_beam_enabled()
{
    return akvr::forearm::beam_enabled() ? 1 : 0;
}

// GADGETSTOW (docs/GADGET_HOLSTERS.md step 7): the holster where the held gadget can be put back, published by the
// holster script while the holding hand is over it; drawn by xr.cpp as a blue ring at that depth.
namespace {
struct SwitchPoint { uintptr_t car; float local[3], glow; uint64_t tick; };
akvr::AtomicSnapshot<SwitchPoint> switchPoints[CockpitSwitchCount], switchPreviewAnchors[CockpitSwitchCount];
struct SwitchOffset { float values[CockpitSwitchOffsetCount]; };
akvr::AtomicSnapshot<SwitchOffset> switchOffsets[CockpitSwitchCount];
std::atomic<uint64_t> switchPreviewAt[CockpitSwitchCount]{};
akvr::AtomicSnapshot<XrAim> cockpitTracking;
}

void akvr_cockpit_switch_tracking(const float head[3], bool valid,
    float referenceYaw, float baseYaw, float units)
{
    XrAim pose{};
    if (valid && std::isfinite(referenceYaw) && std::isfinite(baseYaw) && std::isfinite(units) && units > 1.f) {
        std::memcpy(pose.head, head, sizeof(pose.head));
        pose.referenceYaw = referenceYaw;
        pose.baseYaw = baseYaw;
        pose.units = units;
        pose.tick = GetTickCount64();
    }
    cockpitTracking.publish(pose);
}

extern "C" __declspec(dllexport) void akvr_batmobile_switch_cue(
    unsigned kind, uintptr_t car, float x, float y, float z, float glow)
{
    if (kind >= 2) return;
    switchPoints[kind].publish({car, {x,y,z}, glow, car && glow > 0.f ? GetTickCount64() : 0});
}

extern "C" __declspec(dllexport) void akvr_batmobile_switch_preview_anchor(
    unsigned kind, uintptr_t car, float x, float y, float z)
{
    if (kind < CockpitSwitchCount)
        switchPreviewAnchors[kind].publish({car,{x,y,z},1.f,car ? GetTickCount64() : 0});
}

void akvr_cockpit_switch_offset(unsigned kind, float out[CockpitSwitchOffsetCount])
{
    SwitchOffset value{};
    if (kind < CockpitSwitchCount) switchOffsets[kind].read(value);
    std::memcpy(out,value.values,sizeof(value.values));
}

void akvr_cockpit_switch_offset_set(unsigned kind, const float offset[CockpitSwitchOffsetCount])
{
    if (kind >= CockpitSwitchCount) return;
    SwitchOffset value{};
    for (unsigned i = 0; i < CockpitSwitchOffsetCount; ++i) {
        const float limit = i < 3 ? 30.f : 180.f;
        value.values[i] = std::isfinite(offset[i]) ? std::clamp(offset[i],-limit,limit) : 0.f;
    }
    switchOffsets[kind].publish(value);
}

void akvr_cockpit_switch_preview(unsigned kind)
{
    if (kind < CockpitSwitchCount) switchPreviewAt[kind].store(GetTickCount64(),std::memory_order_relaxed);
}

// Short original canopy motor and latch, panned relative to the driver seat.
extern "C" __declspec(dllexport) void akvr_batmobile_roof_sound(uintptr_t vehicle, int opening)
{
    static constexpr unsigned samples = 8400, rate = 24000, bins = 5;
    struct Wave {
        char riff[4] = {'R','I','F','F'};
        uint32_t fileSize = 36 + samples*4;
        char format[8] = {'W','A','V','E','f','m','t',' '};
        uint32_t formatSize = 16;
        uint16_t pcm = 1, channels = 2;
        uint32_t sampleRate = rate, bytesPerSecond = rate*4;
        uint16_t block = 4, bits = 16;
        char data[4] = {'d','a','t','a'};
        uint32_t dataSize = samples*4;
        int16_t values[samples*2]{};
    };
    static_assert(offsetof(Wave,values) == 44);
    static const auto sounds = [] {
        std::array<std::array<Wave,bins>,2> result{};
        for (unsigned move=0; move<2; ++move) {
            for (unsigned bin=0; bin<bins; ++bin) {
                auto& wave=result[move][bin];
                const float pan=(static_cast<float>(bin)/(bins-1)-.5f)*.65f;
                uint32_t noise=0x2a164d13u;
                for (unsigned i=0; i<samples; ++i) {
                    const float t=static_cast<float>(i)/rate;
                    const float envelope=(std::min)(1.f,t*45.f)*std::clamp((.33f-t)*15.f,0.f,1.f);
                    noise=noise*1664525u+1013904223u;
                    const float grit=static_cast<float>(noise>>16)/32768.f-1.f;
                    const float hz=(move ? 105.f : 155.f)*t+(move ? 70.f : -62.f)*t*t;
                    const float motor=.55f*std::sin(6.283185f*hz)+.24f*std::sin(18.849555f*hz)+.13f*grit;
                    const float latch=(std::max)(t-.275f,0.f);
                    const float click=t>=.275f ? std::exp(-75.f*latch)*(.55f*grit+.45f*std::sin(1900.f*latch)) : 0.f;
                    const float sample=4200.f*(motor*envelope+click);
                    wave.values[i*2]=static_cast<int16_t>(sample*std::sqrt(.5f-pan));
                    wave.values[i*2+1]=static_cast<int16_t>(sample*std::sqrt(.5f+pan));
                }
            }
        }
        return result;
    }();
    unsigned bin=bins/2;
    akvr::ik::CockpitArmView view{};
    if (akvr_arm_ik_latest_cockpit(view) && view.vehicle == vehicle) {
        const auto q=view.vehicleBasis;
        const auto local=akvr::ik::rotate({-q.x,-q.y,-q.z,q.w},view.eye-view.vehicleLocation);
        bin=static_cast<unsigned>(std::clamp(.5f+local.y*.015f,0.f,1.f)*(bins-1)+.5f);
    }
    PlaySoundW(reinterpret_cast<LPCWSTR>(&sounds[opening ? 1 : 0][bin]),nullptr,
               SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
}

bool akvr_cockpit_switch_quad(unsigned kind, CockpitSwitchCue& cue, bool menuOpen)
{
    using namespace akvr::ik;
    SwitchPoint point{};
    CockpitArmView view{};
    XrAim pose{};
    const auto now = GetTickCount64();
    if (kind >= CockpitSwitchCount) return false;
    const auto previewAt = switchPreviewAt[kind].load(std::memory_order_relaxed);
    const bool preview = menuOpen && previewAt && now >= previewAt && now-previewAt <= 180;
    if ((menuOpen && !preview) || !(preview ? switchPreviewAnchors[kind] : switchPoints[kind]).read(point) ||
        !point.tick || now < point.tick || now-point.tick > 100 ||
        !akvr_arm_ik_latest_cockpit(view) || view.vehicle != point.car ||
        !cockpitTracking.read(pose) || !pose.tick || now < pose.tick || now - pose.tick > 80) return false;

    const float half = -.5f * pose.baseYaw;
    const auto basis = multiply(view.viewBasis, {0,0,std::sin(half),std::cos(half)});
    const Quat inverse{-basis.x,-basis.y,-basis.z,basis.w};
    const auto room = akvr::roomscale::Basis::from(pose.referenceYaw,pose.baseYaw,pose.units);
    float offset[CockpitSwitchOffsetCount]{};
    akvr_cockpit_switch_offset(kind,offset);
    const float unitsPerCm = .01f * pose.units;
    // Chassis +X is forward, -Y is the visual right of the existing cue, +Z is up.
    const Vec3 center{point.local[0]+offset[0]*unitsPerCm, point.local[1]-offset[1]*unitsPerCm,
                      point.local[2]+offset[2]*unitsPerCm};
    // A shallow mounting angle exposes the sidewalls from the seat.
    const Vec3 front = center + Vec3{-.017f * pose.units, 0, .023f * pose.units};
    auto tracking = [&](Vec3 local, float out[3]) {
        const Vec3 d = akvr::ik::rotate(inverse, view.vehicleLocation +
            akvr::ik::rotate(view.vehicleBasis, local) - view.eye);
        out[0] = pose.head[0] + (room.a*d.x + room.c*d.y)/pose.units;
        out[1] = pose.head[1] + d.z/pose.units;
        out[2] = pose.head[2] + (room.b*d.x + room.d*d.y)/pose.units;
        return finite(Vec3{out[0],out[1],out[2]});
    };
    constexpr float rad = .01745329252f;
    const auto mount = cockpit_rotation(offset[4]*rad,offset[3]*rad,0.f);
    const float cr = std::cos(offset[5]*rad), sr = std::sin(offset[5]*rad);
    // Roll is around the slanted face normal. Tilt and turn are chassis-relative.
    constexpr Vec3 across{0.f,-1.f,0.f};
    constexpr Vec3 up{.5407576f,0.f,.8411785f};
    const Vec3 right = across*cr - up*sr, top = up*cr + across*sr;
    const Vec3 halfWidth = akvr::ik::rotate(mount,right*.036f)*pose.units;
    const Vec3 halfHeight = akvr::ik::rotate(mount,top*.03328663f)*pose.units;
    const Vec3 thickness = akvr::ik::rotate(mount,{.007f,0,-.005f})*pose.units;
    for (int i = 0; i < 4; ++i) {
        const Vec3 local = front + halfWidth*(i & 1 ? 1.f : -1.f) + halfHeight*(i < 2 ? 1.f : -1.f);
        if (!tracking(local,cue.corners[i])) return false;
    }
    float rear[3];
    if (!tracking(front-halfWidth+halfHeight+thickness,rear)) return false;
    for (int i = 0; i < 3; ++i) cue.rear[i] = rear[i] - cue.corners[0][i];
    cue.glow = std::clamp(point.glow, 0.f, 1.f);
    return true;
}

namespace { struct StowMark { float point[3]; uint64_t tick; }; akvr::AtomicSnapshot<StowMark> stowMark; }
extern "C" __declspec(dllexport) void akvr_gadget_stow_marker(float x, float y, float z, int on)
{
    stowMark.publish({{x, y, z}, on ? GetTickCount64() : 0});
}
bool akvr_gadget_stow_point(float point[3])
{
    StowMark m{};
    return stowMark.read(m) && recent(m.tick) && world_to_tracking(m.point, point);
}

namespace {
struct ChestCue { float point[3], yaw, units; uint64_t tick; uintptr_t pawn; };
akvr::AtomicSnapshot<ChestCue> chestCue;
template <unsigned Size>
struct ImageQuads { float corners[Size][4][3]; uint64_t tick; unsigned count; unsigned kinds[Size]; };
akvr::AtomicSnapshot<ImageQuads<8>> counterCues;
akvr::AtomicSnapshot<ImageQuads<12>> forearmIcons;
struct LocalForearmIcons {
    uintptr_t mesh;
    ImageQuads<12> quads;
    int boneIndices[12];
};
struct UploadedForearmBone {
    akvr::ik::Quat rotation;
    akvr::ik::Vec3 translation;
    float scale;
};
static_assert(sizeof(UploadedForearmBone) == 32);
std::atomic<uintptr_t> forearmMesh{};
akvr::AtomicSnapshot<LocalForearmIcons> localForearmIcons;
struct UploadedForearmIcons { uintptr_t mesh; ImageQuads<12> quads; };
akvr::AtomicSnapshot<UploadedForearmIcons> uploadedForearmIcons;
}

template <unsigned Size>
void publish_image_quads(akvr::AtomicSnapshot<ImageQuads<Size>>& destination,
    const float* vertices, unsigned count, unsigned maxKind)
{
    ImageQuads<Size> cues{};
    if (vertices && count <= Size) {
        cues.tick = GetTickCount64();
        unsigned written = 0;
        for (unsigned i = 0; i < count; ++i) {
            const float kind = vertices[i * 13 + 12];
            if (!(kind >= 0 && kind <= static_cast<float>(maxKind))) continue;
            cues.kinds[written] = static_cast<unsigned>(kind);
            for (int corner = 0; corner < 4; ++corner)
                for (int axis = 0; axis < 3; ++axis)
                    cues.corners[written][corner][axis] = vertices[i * 13 + corner * 3 + axis];
            ++written;
        }
        cues.count = written;
    }
    destination.publish(cues);
}

extern "C" __declspec(dllexport) void akvr_publish_combat_cues_v2(const float* vertices, unsigned count)
{
    publish_image_quads(counterCues, vertices, count, 69);
}

extern "C" __declspec(dllexport) void akvr_publish_forearm_icons(const float* vertices, unsigned count)
{
    publish_image_quads(forearmIcons, vertices, count, 5);
}

extern "C" __declspec(dllexport) void akvr_publish_forearm_icons_local(
    uintptr_t mesh, const float* vertices, const int* indices, unsigned count)
{
    if (!mesh || !vertices || !indices || !count || count > 12) {
        forearmMesh.store(0, std::memory_order_release);
        return;
    }

    LocalForearmIcons request{};
    request.mesh = mesh;
    request.quads.tick = GetTickCount64();
    request.quads.count = count;
    for (unsigned i = 0; i < count; ++i) {
        const float kind = vertices[13*i+12];
        if (!(kind >= 0 && kind <= 5)) return;
        request.quads.kinds[i] = static_cast<unsigned>(kind);
        request.boneIndices[i] = indices[i];
        std::memcpy(request.quads.corners[i], vertices + 13*i, 12*sizeof(float));
    }
    localForearmIcons.publish(request);
    forearmMesh.store(mesh, std::memory_order_release);
}

void akvr_forearm_icons_skin_upload(uintptr_t mesh, const void* data, int boneCount, const float* basis)
{
    if (forearmMesh.load(std::memory_order_acquire) != mesh) return;
    LocalForearmIcons request{};
    if (!localForearmIcons.read(request) || request.mesh != mesh || !recent(request.quads.tick)) return;
    const auto* bones = static_cast<const UploadedForearmBone*>(data);
    const auto transform = [basis](akvr::ik::Vec3 v) {
        return akvr::ik::Vec3{
            v.x*basis[0] + v.y*basis[4] + v.z*basis[8] + basis[12],
            v.x*basis[1] + v.y*basis[5] + v.z*basis[9] + basis[13],
            v.x*basis[2] + v.y*basis[6] + v.z*basis[10] + basis[14]};
    };
    ImageQuads<12> world{};
    world.tick = GetTickCount64();
    for (unsigned i = 0; i < request.quads.count; ++i) {
        const int index = request.boneIndices[i];
        if (index < 0 || index >= boneCount) continue;
        const auto& bone = bones[index];
        akvr::ik::Quat rotation{};
        if (!akvr::ik::unit(bone.rotation, rotation) || !akvr::ik::finite(bone.translation) ||
            !std::isfinite(bone.scale) || bone.scale <= 0.f) continue;
        bool valid = true;
        for (unsigned corner = 0; corner < 4; ++corner) {
            const float* in = request.quads.corners[i][corner];
            const auto point = transform(bone.translation + akvr::ik::rotate(rotation,
                akvr::ik::Vec3{in[0],in[1],in[2]} * bone.scale));
            float* out = world.corners[world.count][corner];
            out[0]=point.x; out[1]=point.y; out[2]=point.z;
            valid &= akvr::ik::finite(point);
        }
        if (valid) world.kinds[world.count++] = request.quads.kinds[i];
    }
    if (forearmMesh.load(std::memory_order_acquire) == mesh) uploadedForearmIcons.publish({mesh, world});
}

template <unsigned Size>
unsigned tracking_image_quads(const ImageQuads<Size>& cues,
    float (&corners)[Size][4][3], unsigned (&kinds)[Size])
{
    XrAim aim{};
    akvr::ik::ArmView view{};
    if (!cues.count || !recent(cues.tick) ||
        GetTickCount64() - cues.tick > 100 || !fresh_aim(aim) || !akvr_arm_ik_latest_view(view))
        return 0;
    unsigned written = 0;
    for (unsigned i = 0; i < cues.count; ++i) {
        bool valid = true;
        for (int corner = 0; corner < 4; ++corner)
            valid = world_to_tracking(cues.corners[i][corner], corners[written][corner], aim, view) && valid;
        if (valid) kinds[written++] = cues.kinds[i];
    }
    return written;
}

unsigned akvr_combat_cue_quads(float (&corners)[8][4][3], unsigned (&kinds)[8])
{
    ImageQuads<8> cues{};
    return counterCues.read(cues) ? tracking_image_quads(cues, corners, kinds) : 0;
}

unsigned akvr_forearm_icon_quads(float (&corners)[12][4][3], unsigned (&kinds)[12], bool worldSpace, bool& fromSkin)
{
    ImageQuads<12> world{};
    const auto mesh = forearmMesh.load(std::memory_order_acquire);
    UploadedForearmIcons upload{};
    fromSkin = mesh && uploadedForearmIcons.read(upload) && upload.mesh == mesh &&
        upload.quads.count && GetTickCount64() - upload.quads.tick <= 100;
    if (fromSkin) world = upload.quads;
    else if (!forearmIcons.read(world) || GetTickCount64() - world.tick > 100) return 0;
    if (!worldSpace) return tracking_image_quads(world, corners, kinds);
    std::memcpy(corners, world.corners, sizeof(corners));
    std::memcpy(kinds, world.kinds, sizeof(kinds));
    return world.count;
}

float akvr_combat_units_per_meter()
{
    XrAim aim{};
    if (fresh_aim(aim) && aim.units > 1.0f) return aim.units;
    return 100.0f;
}

extern "C" __declspec(dllexport) void akvr_batarang_chest_cue(
    float x, float y, float z, float yaw, float units, int active)
{
    chestCue.publish({{x, y, z}, yaw, units, active ? GetTickCount64() : 0, 0});
}

extern "C" __declspec(dllexport) void akvr_batarang_chest_cue_v2(
    uintptr_t pawn, float x, float y, float z, float yaw, float units)
{
    // x/y/z are the chest offset from the pawn root sampled by the script.
    chestCue.publish({{x, y, z}, yaw, units, pawn ? GetTickCount64() : 0, pawn});
}

namespace {
    std::atomic<float> nativeBatarangHalfWidth{0.f};
    std::atomic<bool> nativeBatarangHalfWidthDirty{false};
}

float akvr_batarang_native_half_width() { return nativeBatarangHalfWidth.load(std::memory_order_relaxed); }

void akvr_batarang_native_half_width_set(float halfWidth, bool measured)
{
    if (!std::isfinite(halfWidth) || halfWidth < .003f || halfWidth > .3f) return;
    const float old = nativeBatarangHalfWidth.exchange(halfWidth, std::memory_order_relaxed);
    if (measured && std::fabs(halfWidth - old) > old * .02f) nativeBatarangHalfWidthDirty.store(true);
}

bool akvr_batarang_native_half_width_save_take() { return nativeBatarangHalfWidthDirty.exchange(false); }

namespace { akvr::AtomicSnapshot<BatarangEmblemTuning> emblemTuning; }

BatarangEmblemTuning akvr_batarang_emblem_tuning()
{
    BatarangEmblemTuning tuning;
    if (!emblemTuning.read(tuning) || tuning.width <= 0.f) return {};
    return tuning;
}

void akvr_batarang_emblem_tuning_set(BatarangEmblemTuning t)
{
    const BatarangEmblemTuning defaults;
    const auto bound = [](float value, float low, float high, float fallback) {
        return std::isfinite(value) ? (value < low ? low : value > high ? high : value) : fallback;
    };
    t.width = bound(t.width, .08f, .50f, defaults.width);
    t.height = bound(t.height, .035f, .26f, defaults.height);
    t.thickness = bound(t.thickness, 0.f, .07f, defaults.thickness);
    t.pitch = bound(t.pitch, 0.f, 90.f, defaults.pitch);
    t.yaw = bound(t.yaw, -60.f, 60.f, defaults.yaw);
    t.roll = bound(t.roll, -60.f, 60.f, defaults.roll);
    t.forward = bound(t.forward, -.12f, .20f, defaults.forward);
    t.up = bound(t.up, -.20f, .20f, defaults.up);
    t.lateral = bound(t.lateral, -.20f, .20f, defaults.lateral);
    emblemTuning.publish(t);
}

void akvr_batarang_emblem_geometry(const BatarangEmblemTuning& t, float corners[4][3], float rear[3])
{
    constexpr float radians = .01745329252f;
    const float p = t.pitch * radians, y = t.yaw * radians, r = t.roll * radians;
    const float cp = std::cos(p), sp = std::sin(p), cy = std::cos(y), sy = std::sin(y);
    const float cr = std::cos(r), sr = std::sin(r);
    const float right[]{sy, -cy, 0.f}, down[]{sp*cy, sp*sy, -cp};
    const float center[]{t.forward, -t.lateral, t.up};
    for (int i = 0; i < 4; ++i) {
        const float x = ((i & 1) ? .5f : -.5f) * t.width;
        const float v = (i < 2 ? -.5f : .5f) * t.height;
        for (int k = 0; k < 3; ++k)
            corners[i][k] = center[k] + (x*cr-v*sr)*right[k] + (x*sr+v*cr)*down[k];
    }
    rear[0] = -t.thickness * cp * cy;
    rear[1] = -t.thickness * cp * sy;
    rear[2] = -t.thickness * sp;
}

bool akvr_batarang_chest_quad(float corners[4][3], float rear[3])
{
    ChestCue cue{};
    if (!chestCue.read(cue) || !recent(cue.tick) || !(cue.units > 1)) return false;
    XrAim aim{};
    akvr::ik::ArmView view{};
    if (!fresh_aim(aim) || !akvr_arm_ik_latest_view(view) || (cue.pawn && cue.pawn != view.pawn))
        return false;
    // Match the chest sample to the same pawn root used by the current view.
    if (cue.pawn) {
        cue.point[0] += view.pawnLocation.x;
        cue.point[1] += view.pawnLocation.y;
        cue.point[2] += view.pawnLocation.z;
    }
    float local[4][3], thickness[3], rearPoint[3];
    akvr_batarang_emblem_geometry(akvr_batarang_emblem_tuning(), local, thickness);
    const float c = std::cos(cue.yaw), s = std::sin(cue.yaw);
    auto tracking = [&](const float p[3], float out[3]) {
        const float world[]{cue.point[0] + cue.units*(c*p[0]-s*p[1]),
                            cue.point[1] + cue.units*(s*p[0]+c*p[1]),
                            cue.point[2] + cue.units*p[2]};
        return world_to_tracking(world, out, aim, view);
    };
    for (int i = 0; i < 4; ++i)
        if (!tracking(local[i], corners[i])) return false;
    const float back[]{local[0][0]+thickness[0], local[0][1]+thickness[1], local[0][2]+thickness[2]};
    if (!tracking(back, rearPoint)) return false;
    for (int i = 0; i < 3; ++i) rear[i] = rearPoint[i] - corners[0][i];
    return true;
}

bool akvr_gadget_reticle_point(const float headPos[3], const float headForward[3], float point[3])
{
    HandTarget t{};
    if (!fresh(t)) return false;
    if (world_to_tracking(t.point, point)) return true;
    if (current_is_hand()) {
        XrAim aim{};
        if (!fresh_aim(aim)) return false;
        float f[3];
        xr_ray(aim, f);
        for (int i = 0; i < 3; ++i) point[i] = aim.position[i] + f[i] * t.meters;
    } else {
        for (int i = 0; i < 3; ++i) point[i] = headPos[i] + headForward[i] * t.meters;
    }
    return true;
}

std::string akvr_gadget_current_name() { std::lock_guard guard(lock); return current; }

int akvr_gadget_mode(const std::string& gadget)
{
    std::lock_guard guard(lock);
    const auto it = modes.find(gadget);
    return it == modes.end() ? 0 : it->second;
}

void akvr_gadget_mode_set(const std::string& gadget, int mode)
{
    if (gadget.empty()) return;
    std::lock_guard guard(lock);
    modes[gadget] = mode == 1 ? 1 : 0;
}

std::vector<std::pair<std::string, int>> akvr_gadget_modes()
{
    std::lock_guard guard(lock);
    return {modes.begin(), modes.end()};
}

std::string akvr_gadget_aim_serialize()
{
    std::lock_guard guard(lock);
    std::string out;
    for (const auto& [name, mode] : modes) {
        if (!out.empty()) out += ',';
        out += name + ':' + (mode == 1 ? '1' : '0');
    }
    return out;
}

void akvr_clear_character_gadget_modes()
{
    std::lock_guard guard(lock);
    modes.clear();
    useIk.clear();
    throwTrigger.clear();
}

void akvr_gadget_aim_parse(const char* value)
{
    if (!value) return;
    std::lock_guard guard(lock);
    modes.clear();
    std::string item;
    auto take = [&] {
        const auto colon = item.rfind(':');
        if (colon != std::string::npos && colon > 0) {
            std::string name = item.substr(0, colon);
            while (!name.empty() && name.front() == ' ') name.erase(name.begin());
            modes[name] = item.substr(colon + 1).find('1') != std::string::npos ? 1 : 0;
        }
        item.clear();
    };
    for (const char* p = value; ; ++p) {
        if (*p == ',' || *p == '\0' || *p == '\r' || *p == '\n') { take(); if (*p != ',') break; }
        else item += *p;
    }
}

bool akvr_gadget_pose_on() { return poseOn.load(); }
void akvr_gadget_pose_on_set(bool on) { poseOn.store(on); }
int  akvr_gadget_pose_mask() { return poseMask.load(); }
void akvr_gadget_pose_mask_set(int mask) { poseMask.store(mask & 63); }

// The script reads its settings here every half second (the panel can change them live).
extern "C" __declspec(dllexport) void akvr_gadget_pose_config(int* on, int* mask)
{
    if (on) *on = poseOn.load() ? 1 : 0;
    if (mask) *mask = poseMask.load();
}

// HOLSTERPROBE: one test sequence on request (panel button); the script takes the request and reports progress.
static std::atomic<int> holsterProbe{0};
void akvr_holster_probe_start() { holsterProbe.store(1); }
int  akvr_holster_probe_state() { return holsterProbe.load(); }
extern "C" __declspec(dllexport) int akvr_holster_probe_take()
{
    int expected = 1;
    return holsterProbe.compare_exchange_strong(expected, 2) ? 1 : 0;
}
extern "C" __declspec(dllexport) void akvr_holster_probe_done() { holsterProbe.store(0); }

// GADGETAIMING: refreshed by the gadget script every tick while a gadget is aimed on foot (expires after 150 ms).
namespace { std::atomic<uint64_t> g_gadgetAimingTick{0}; std::atomic<uint64_t> g_gadgetKeepIkTick{0}; }
extern "C" __declspec(dllexport) void akvr_gadget_aiming(int on)
{
    g_gadgetAimingTick.store(on ? GetTickCount64() : 0);
}
bool akvr_gadget_aiming_now()
{
    const auto tick = g_gadgetAimingTick.load(), now = GetTickCount64();
    return tick && now >= tick && now - tick < 150;
}

// GADGETKEEPIK: per-gadget option to keep tracked IK arms/fingers and first-person body during gadget triggers.
int akvr_gadget_use_ik(const std::string& gadget)
{
    std::lock_guard guard(lock);
    const auto it = useIk.find(gadget);
    return it == useIk.end() ? 0 : it->second;
}

void akvr_gadget_use_ik_set(const std::string& gadget, int on)
{
    if (gadget.empty()) return;
    std::lock_guard guard(lock);
    modes.try_emplace(gadget, 0);
    useIk[gadget] = on ? 1 : 0;
}

std::string akvr_gadget_use_ik_serialize()
{
    std::lock_guard guard(lock);
    std::string out;
    for (const auto& [name, on] : useIk) {
        if (!out.empty()) out += ',';
        out += name + ':' + (on ? '1' : '0');
    }
    return out;
}

void akvr_gadget_use_ik_parse(const char* value)
{
    if (!value) return;
    std::lock_guard guard(lock);
    useIk.clear();
    std::string item;
    auto take = [&] {
        const auto colon = item.rfind(':');
        if (colon != std::string::npos && colon > 0) {
            std::string name = item.substr(0, colon);
            while (!name.empty() && name.front() == ' ') name.erase(name.begin());
            const int on = item.substr(colon + 1).find('1') != std::string::npos ? 1 : 0;
            modes.try_emplace(name, 0);
            useIk[name] = on;
        }
        item.clear();
    };
    for (const char* p = value; ; ++p) {
        if (*p == ',' || *p == '\0' || *p == '\r' || *p == '\n') { take(); if (*p != ',') break; }
        else item += *p;
    }
}

extern "C" __declspec(dllexport) int akvr_gadget_use_ik_mode(const char* name)
{
    if (!name || !*name) return 0;
    std::lock_guard guard(lock);
    const auto it = useIk.find(name);
    return it == useIk.end() ? 0 : it->second;
}

extern "C" __declspec(dllexport) void akvr_gadget_keep_ik_now(int on)
{
    g_gadgetKeepIkTick.store(on ? GetTickCount64() : 0);
}

bool akvr_gadget_keep_ik_active()
{
    const auto tick = g_gadgetKeepIkTick.load(), now = GetTickCount64();
    return tick && now >= tick && now - tick < 150;
}

// GADGETTHROW: per-gadget option to trigger/fire on grip swing-and-release (like chest Batarang).
int akvr_gadget_throw(const std::string& gadget)
{
    std::lock_guard guard(lock);
    const auto it = throwTrigger.find(gadget);
    return it == throwTrigger.end() ? 0 : it->second;
}

void akvr_gadget_throw_set(const std::string& gadget, int on)
{
    if (gadget.empty()) return;
    std::lock_guard guard(lock);
    modes.try_emplace(gadget, 0);
    throwTrigger[gadget] = on ? 1 : 0;
}

std::string akvr_gadget_throw_serialize()
{
    std::lock_guard guard(lock);
    std::string out;
    for (const auto& [name, on] : throwTrigger) {
        if (!out.empty()) out += ',';
        out += name + ':' + (on ? '1' : '0');
    }
    return out;
}

void akvr_gadget_throw_parse(const char* value)
{
    if (!value) return;
    std::lock_guard guard(lock);
    throwTrigger.clear();
    std::string item;
    auto take = [&] {
        const auto colon = item.rfind(':');
        if (colon != std::string::npos && colon > 0) {
            std::string name = item.substr(0, colon);
            while (!name.empty() && name.front() == ' ') name.erase(name.begin());
            const int on = item.substr(colon + 1).find('1') != std::string::npos ? 1 : 0;
            modes.try_emplace(name, 0);
            throwTrigger[name] = on;
        }
        item.clear();
    };
    for (const char* p = value; ; ++p) {
        if (*p == ',' || *p == '\0' || *p == '\r' || *p == '\n') { take(); if (*p != ',') break; }
        else item += *p;
    }
}

extern "C" __declspec(dllexport) int akvr_gadget_throw_mode(const char* name)
{
    if (!name || !*name) return 0;
    std::lock_guard guard(lock);
    const auto it = throwTrigger.find(name);
    return it == throwTrigger.end() ? 0 : it->second;
}

bool akvr_gadget_reticle_active()
{
    HandTarget t{};
    return fresh(t) || akvr_gadget_aiming_now();
}

bool akvr_gadget_wants_circle_reticle()
{
    return !akvr_gadget_reticle_known() || akvr_batarang_reticle();
}

bool akvr_batarang_reticle()
{
    std::lock_guard guard(lock);
    return current == "RBatarangBm" || current == "RBatarang_Controllable" || current == "RBatarang_MultiTarget";
}

bool akvr_gadget_native_reticle_only()
{
    std::lock_guard guard(lock);
    return current == "RBatarang_MultiTarget";
}
