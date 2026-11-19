#pragma once

#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <string_view>

struct ID3D11Texture2D;

namespace hud_attachments {

enum class Anchor : int { Flat, Headset, LeftUpperArm, LeftForearm, LeftHand, RightUpperArm, RightForearm, RightHand, Count };
inline constexpr const char* anchor_names[] = {
    "Flat HUD", "Headset", "Left upper arm", "Left forearm", "Left hand",
    "Right upper arm", "Right forearm", "Right hand"
};

struct Adjustment {
    float position[3]{};
    float rotation[3]{};
    float scale = 1.0f;
};

struct Placement {
    Anchor anchor = Anchor::Flat;
    std::array<Adjustment, static_cast<int>(Anchor::Count)> adjustments{};
    unsigned configured = 0;
    Adjustment& current() { return adjustments[static_cast<int>(anchor)]; }
    const Adjustment& current() const { return adjustments[static_cast<int>(anchor)]; }
    void select(Anchor target);
    void reset();
};

struct BonePose { float position[3]; float rotation[4]; };
struct RigPose { BonePose bones[6]; uint32_t mask; };
static_assert(sizeof(RigPose) == 172);

// Separate from the room and world marker tags. All values are binary fractions.
inline constexpr int slot_count = 64;
inline constexpr float tag(int slot) { return -(6400.0f + 4.0f * slot) / 4194304.0f; }
inline bool is_tag(float value) {
    const float slot = (-value * 4194304.0f - 6400.0f) / 4.0f;
    return slot >= 0 && slot < slot_count && slot == static_cast<int>(slot);
}

struct Route {
    int slot = -1;
    Placement placement{};
    bool highlight = false;
    uint64_t identity = 0;
};

struct Image {
    ID3D11Texture2D* texture = nullptr;
    unsigned draws = 0;
    int detached = 0;
    int incomplete = 0;
};

struct LayoutBounds { unsigned left, top, right, bottom; };

struct FilterProvenance {
    long sequence = -1;
    uint64_t written_by = 0;
    bool unknown = false;

    void clear(long current) { *this = {current, 0, false}; }
    void record(long current, uint64_t owner) {
        if (sequence != current) return;
        unknown |= owner == 0;
        written_by |= owner;
    }
    uint64_t owner(long current) const {
        return sequence == current && !unknown && written_by && !(written_by & (written_by - 1)) ? written_by : 0;
    }
};

struct LayoutReference {
    LayoutBounds bounds{};
    unsigned samples = 0;
    bool ready() const { return samples >= 3; }

    void sample(LayoutBounds next) {
        if (ready()) return;
        if (next.left >= next.right || next.top >= next.bottom) { samples = 0; return; }
        const auto close = [](unsigned a, unsigned b) { return a > b ? a - b <= 4 : b - a <= 4; };
        const bool same = samples && close(bounds.left, next.left) && close(bounds.top, next.top) &&
            close(bounds.right, next.right) && close(bounds.bottom, next.bottom);
        if (same) {
            ++samples;
        } else {
            bounds = next;
            samples = 1;
        }
    }
};

inline bool clip_point(const float* matrix, float x, float y, float z, float* clip) {
    for (int k : {0, 1, 3}) clip[k] = x * matrix[k] + y * matrix[k + 4] + z * matrix[k + 8] + matrix[k + 12];
    clip[2] = 0.5f * clip[3];
    return clip[3] > 0.001f && std::isfinite(clip[0]) && std::isfinite(clip[1]) && std::isfinite(clip[3]);
}

// The measured bounds size the card. Project its entire isolated texture so a
// late glyph, icon, or animation can extend outside the previous measurement.
inline void expand_clip_to_sheet(float* corners, float left, float top, float right, float bottom) {
    for (int component = 0; component < 4; ++component) {
        const float x = (corners[4 + component] - corners[component]) / (right - left);
        const float y = (corners[8 + component] - corners[component]) / (bottom - top);
        const float origin = corners[component] - left * x - top * y;
        for (int i = 0; i < 4; ++i)
            corners[i * 4 + component] = origin + ((i & 1) ? x : 0) + ((i & 2) ? y : 0);
    }
}

inline int capture_mode(bool available, Anchor anchor, bool prepared) {
    if (!available) return 0;
    return anchor != Anchor::Flat && prepared ? 2 : 1;
}

struct DrawLayout {
    int add, multiply, x, y, stride, pieces;
    bool filter_paste = false;
    explicit operator bool() const { return add >= 0; }
    const float* add_row(const float* constants, int piece) const { return constants + (add + piece * stride) * 4; }
};

// Original Scaleform DXBC signatures from GlobalShaderCache-PC-D3D-SM5.bin.
// Each entry names the color add/multiply inputs consumed by that shader.
inline DrawLayout draw_layout(uint64_t shader) {
    switch (shader) {
    case 0x9938094af96353c0ull:
    case 0x9689d605c06946bfull:
    case 0xfd60f2d764b91756ull: return {12, 13, 6, 7, 0, 1};
    case 0x91e2b2225bf3ea04ull: return {8, 9, 6, 7, 0, 1};
    case 0xc9b47e60935f3f03ull: return {6, 7, 8, 9, 0, 1, true};
    case 0xef1c1604346331e2ull:
    case 0x4b432a87d072f988ull: return {10, 11, 12, 13, 4, 24};
    case 0x54cd897e5ce3b8b3ull: return {14, 15, 16, 17, 4, 48};
    case 0x05154232f7872d0dull: return {14, 15, 16, 17, 6, 32};
    default: return {-1, -1, -1, -1, 0, 0};
    }
}

struct RouteKey { char key[96]; int slot; };

Adjustment defaults(Anchor anchor);
bool overlaps(std::string_view a, std::string_view b);
bool editing(const char* key);
bool widget_name(const char* key, char (&name)[64]);
bool any_routes();
void begin(const char* key, const char* label);
void cancel();
bool close();
bool panel();
void load_line(const char* line);
void save(FILE* file);
int route_keys(RouteKey (&output)[slot_count]);
bool route(int slot, Route& output);
void report(int slot, unsigned draws, bool incomplete);
void allow_detach(int slot, bool allowed);
void set_frame_available(bool available);
bool frame_available();
bool read_rig(uint64_t stamp, RigPose& output);
void latch_rig(uint64_t stamp);

} // namespace hud_attachments

// Copies protected status and identity from the existing discovered HUD tree.
bool akvr_hud_attachment_part(int index, char (&key)[96]);
