#include "gadget_holsters.h"
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>

namespace {
// Defaults: at the side of the hips, slightly forward and below the belt line, hanging muzzle down.
constexpr float kDefault[HolsterOffsetCount] = {4.0f, 22.0f, -6.0f, -80.0f, 0.0f, 0.0f};
std::mutex lock;
float offsets[2][HolsterOffsetCount] = {
    {kDefault[0], kDefault[1], kDefault[2], kDefault[3], kDefault[4], kDefault[5]},
    {kDefault[0], kDefault[1], kDefault[2], kDefault[3], kDefault[4], kDefault[5]}};
std::string gadgets[2];
std::atomic<bool> enabled{true};
std::atomic<int> generation{1};
SmokeHolsterOffset smokeOffset{};
SmokeHeldTransform smokeHeld{};
std::atomic<float> smokeGlow{.25f};
std::atomic<ULONGLONG> smokePreviewUntil{0};

int side_of(int side) { return side == HolsterLeft ? HolsterLeft : HolsterRight; }
void changed() { generation.fetch_add(1); }
}

bool akvr_holsters_on() { return enabled.load(); }
void akvr_holsters_on_set(bool on) { if (enabled.exchange(on) != on) changed(); }

void akvr_holster_offset(int side, float out[HolsterOffsetCount])
{
    std::lock_guard guard(lock);
    std::memcpy(out, offsets[side_of(side)], sizeof(offsets[0]));
}

void akvr_holster_offset_set(int side, const float value[HolsterOffsetCount])
{
    {
        std::lock_guard guard(lock);
        for (int i = 0; i < HolsterOffsetCount; ++i)
            if (std::isfinite(value[i])) offsets[side_of(side)][i] = value[i];
    }
    changed();
}

void akvr_holster_offset_reset(int side) { akvr_holster_offset_set(side, kDefault); }

std::string akvr_holster_gadget(int side) { std::lock_guard guard(lock); return gadgets[side_of(side)]; }

void akvr_holster_gadget_set(int side, const std::string& gadget)
{
    {
        std::lock_guard guard(lock);
        const int s = side_of(side), other = 1 - s;
        if (!gadget.empty() && gadgets[other] == gadget) gadgets[other] = gadgets[s];   // swap rule
        gadgets[s] = gadget;
    }
    changed();
}

int akvr_holster_generation() { return generation.load(); }

std::string akvr_holster_offset_text(int side)
{
    float o[HolsterOffsetCount];
    akvr_holster_offset(side, o);
    char text[160];
    std::snprintf(text, sizeof(text), "%.1f,%.1f,%.1f,%.1f,%.1f,%.1f", o[0], o[1], o[2], o[3], o[4], o[5]);
    return text;
}

void akvr_holster_offset_parse(int side, const char* text)
{
    float o[HolsterOffsetCount];
    akvr_holster_offset(side, o);
    if (text && std::sscanf(text, "%f,%f,%f,%f,%f,%f", &o[0], &o[1], &o[2], &o[3], &o[4], &o[5]) == 6)
        akvr_holster_offset_set(side, o);
}

// ---- script API ----
// Everything the script needs in one call: on/off, both offsets, both gadget class names, and the generation.
extern "C" __declspec(dllexport) int akvr_holster_config(int* on, float* left6, float* right6,
    char* leftGadget, char* rightGadget, int nameCap)
{
    if (on) *on = enabled.load() ? 1 : 0;
    if (left6) akvr_holster_offset(HolsterLeft, left6);
    if (right6) akvr_holster_offset(HolsterRight, right6);
    std::lock_guard guard(lock);
    if (leftGadget && nameCap > 0) std::snprintf(leftGadget, nameCap, "%s", gadgets[0].c_str());
    if (rightGadget && nameCap > 0) std::snprintf(rightGadget, nameCap, "%s", gadgets[1].c_str());
    return generation.load();
}

// The script assigns a gadget to a holster (from the wheel later); the runtime applies the swap rule and saves.
static std::atomic<bool> saveWanted{false};
extern "C" __declspec(dllexport) void akvr_holster_assign(int side, const char* gadget)
{
    akvr_holster_gadget_set(side, gadget ? gadget : "");
    saveWanted.store(true);
}
bool akvr_holster_save_take() { return saveWanted.exchange(false); }

SmokeHolsterOffset akvr_smoke_holster_offset()
{
    std::lock_guard guard(lock);
    return smokeOffset;
}

void akvr_smoke_holster_offset_set(SmokeHolsterOffset value)
{
    if (!std::isfinite(value.along) || !std::isfinite(value.outward) || !std::isfinite(value.underside)) return;
    std::lock_guard guard(lock);
    smokeOffset = {std::clamp(value.along, 0.f, 1.f), std::clamp(value.outward, -15.f, 15.f),
                   std::clamp(value.underside, -15.f, 20.f)};
}

extern "C" __declspec(dllexport) void akvr_read_smoke_holster_offset(SmokeHolsterOffset* out)
{
    if (out) *out = akvr_smoke_holster_offset();
}

void akvr_smoke_holster_preview_set(bool visible)
{
    smokePreviewUntil.store(visible ? GetTickCount64() + 250 : 0);
}

extern "C" __declspec(dllexport) int akvr_smoke_holster_preview_active()
{
    return GetTickCount64() < smokePreviewUntil.load() ? 1 : 0;
}

float akvr_smoke_holster_glow() { return smokeGlow.load(); }

void akvr_smoke_holster_glow_set(float strength)
{
    if (std::isfinite(strength)) smokeGlow.store(std::clamp(strength, 0.f, 1.f));
}

extern "C" __declspec(dllexport) float akvr_read_smoke_holster_glow()
{
    return akvr_smoke_holster_glow();
}

SmokeHeldTransform akvr_smoke_held_transform()
{
    std::lock_guard guard(lock);
    return smokeHeld;
}

void akvr_smoke_held_transform_set(SmokeHeldTransform value)
{
    if (!std::isfinite(value.forward) || !std::isfinite(value.across) ||
        !std::isfinite(value.palm) || !std::isfinite(value.scale)) return;
    std::lock_guard guard(lock);
    smokeHeld = {std::clamp(value.forward, -10.f, 18.f), std::clamp(value.across, -10.f, 10.f),
                 std::clamp(value.palm, -10.f, 10.f), std::clamp(value.scale, .25f, 2.5f)};
}

extern "C" __declspec(dllexport) void akvr_read_smoke_held_transform(SmokeHeldTransform* out)
{
    if (out) *out = akvr_smoke_held_transform();
}

// ---- step 8: left-hand fine-tune ----
namespace { float leftAdjust[HolsterOffsetCount] = {}; std::atomic<int> leftAdjustGeneration{1}; }
void akvr_left_hand_adjust(float out[HolsterOffsetCount]) { std::lock_guard guard(lock); std::memcpy(out, leftAdjust, sizeof(leftAdjust)); }
void akvr_left_hand_adjust_set(const float value[HolsterOffsetCount])
{
    {
        std::lock_guard guard(lock);
        for (int i = 0; i < HolsterOffsetCount; ++i) if (std::isfinite(value[i])) leftAdjust[i] = value[i];
    }
    leftAdjustGeneration.fetch_add(1);
}
std::string akvr_left_hand_adjust_text()
{
    float o[HolsterOffsetCount];
    akvr_left_hand_adjust(o);
    char text[160];
    std::snprintf(text, sizeof(text), "%.1f,%.1f,%.1f,%.1f,%.1f,%.1f", o[0], o[1], o[2], o[3], o[4], o[5]);
    return text;
}
void akvr_left_hand_adjust_parse(const char* text)
{
    float o[HolsterOffsetCount] = {};
    if (text && std::sscanf(text, "%f,%f,%f,%f,%f,%f", &o[0], &o[1], &o[2], &o[3], &o[4], &o[5]) == 6) akvr_left_hand_adjust_set(o);
}
// The gadget script reads it (and re-attaches a left-held gadget when the generation changes).
extern "C" __declspec(dllexport) int akvr_left_hand_adjust_read(float* six)
{
    if (six) akvr_left_hand_adjust(six);
    return leftAdjustGeneration.load();
}
