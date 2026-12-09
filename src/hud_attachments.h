#pragma once

#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <string_view>

struct ID3D11Texture2D;

namespace hud_attachments {

enum class Anchor : int { Flat, Headset, LeftUpperArm, LeftForearm, LeftHand, RightUpperArm, RightForearm, RightHand, BatmobileDashboard, EquippedGadgetHand, BatmobileRaycast, Count };
inline constexpr const char* anchor_names[] = {
    "Flat HUD", "Headset", "Left upper arm", "Left forearm", "Left hand",
    "Right upper arm", "Right forearm", "Right hand", "Batmobile dashboard", "Equipped gadget hand", "Batmobile raycast"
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

inline constexpr int rig_bone_count = 7;
struct BonePose { float position[3]; float rotation[4]; };
struct RigPose { BonePose bones[rig_bone_count]; uint32_t mask; };
static_assert(sizeof(RigPose) == 200);

// Separate from the room and world marker tags. All values are binary fractions.
inline constexpr int slot_count = 64;
inline constexpr int kGadgetReticleSlot = slot_count - 1;   // reserved for HAL::Draw-isolated on-foot gadget reticle
inline constexpr int kHealthXpSlot = slot_count - 2;
inline constexpr int kHealthFillSlot = kHealthXpSlot - 1;
inline constexpr int kHealthFrameSlot = kHealthFillSlot - 1;
inline constexpr int kHealthComboSlot = kHealthFrameSlot - 1;
inline constexpr int kHealthMeterSlot = kHealthComboSlot - 1;
inline constexpr int kHealthChildFirstSlot = kHealthMeterSlot;
inline constexpr int kHealthChildSlots = kHealthXpSlot - kHealthChildFirstSlot + 1;
inline constexpr int kHealthAuditInnerCount = 10;
inline constexpr int kHealthAuditBranchCount = 12;
inline constexpr int kHealthAuditCount = kHealthAuditInnerCount + kHealthAuditBranchCount;
inline constexpr char kDetectiveLabelId[] = "mod/DetectiveScanLabel";

struct DetectiveCalloutSettings {
    bool target_bracket = true;
    bool connector = true;
};
DetectiveCalloutSettings detective_callout_settings();
inline constexpr float tag(int slot) { return -(6400.0f + 4.0f * slot) / 4194304.0f; }
inline bool is_tag(float value) {
    const float slot = (-value * 4194304.0f - 6400.0f) / 4.0f;
    return slot >= 0 && slot < slot_count && slot == static_cast<int>(slot);
}

struct LayoutBounds { unsigned left, top, right, bottom; };

struct GadgetPromptLayout {
    LayoutBounds crop{};
    // Normal prompt center measured on the 3296 × 3596 gameplay sheet.
    float normal_u = 1678.5f / 3296.0f;
    float normal_v = 2246.5f / 3596.0f;
    bool remote = false;

    void sample(LayoutBounds bounds, unsigned width, unsigned height) {
        if (bounds.left >= bounds.right || bounds.top >= bounds.bottom ||
            bounds.right > width || bounds.bottom > height) return;
        crop = bounds;
        const float u = 0.5f * (bounds.left + bounds.right) / width;
        const float v = 0.5f * (bounds.top + bounds.bottom) / height;
        // Exit Remote Control is authored in the lower-right prompt region.
        remote = u > 0.72f && v > 0.70f;
        if (!remote) {
            normal_u = u;
            normal_v = v;
        }
    }
};

struct HudChildAdjustment {
    float position[3]{};
    float rotation[3]{};
    bool hidden = false;

    bool adjusted() const {
        return hidden || position[0] || position[1] || position[2] ||
            rotation[0] || rotation[1] || rotation[2];
    }
};

// PIECES: the bounds pass also builds an occupancy grid of the captured sheet, one bit per cell.
// A tag can only separate by part, so one part that draws two widgets (the compass draw that also
// carries the grapple icon) lands in one capture. Splitting the grid into 4-connected pieces lets
// the wizard hand a single piece to an attachment; the rest of the capture stays on the flat HUD.
inline constexpr int grid = 64;
using CellRow = uint64_t;   // one bit per column

struct Route {
    bool detective_label = false;
    bool health_group = false;
    HudChildAdjustment health_children[kHealthChildSlots]{};
    uint64_t tuning_preview = 0;
    bool show_tuning_preview = false;
    bool grapple_segmented_bar = false;
    bool diagnostic_widget = false;
    bool gadget_prompt = false;
    int slot = -1;
    Placement placement{};
    bool highlight = false;
    bool solo = false;      // SOLO: draw only the captured copy, in place, while the wizard is open
    bool gadget_wheel = false;
    uint64_t identity = 0;
    // PIECES: when this entry owns only one piece of its part, that piece's grid cells. The renderer
    // keeps its pixels in the capture and returns every other captured pixel to the flat sheet.
    bool masked = false;
    CellRow mask[grid]{};
    LayoutBounds piece{};   // PIECES: the piece's cell bounds, scaled to sheet pixels by the renderer
};

struct Image {
    ID3D11Texture2D* texture = nullptr;
    unsigned draws = 0;
    int detached = 0;
    int incomplete = 0;
};

struct FilterProvenance {
    long sequence = -1;
    uint64_t written_by = 0;
    bool unknown = false;

    void clear(long current) { *this = {current, 0, false}; }
    void record(long current, uint64_t owner) {
        if (sequence < 0) return;
        unknown |= owner == 0;
        written_by |= owner;
        if (sequence != current && owner != 0 && !(written_by & (written_by - 1)))
            sequence = current;
    }
    uint64_t owner(long current) const {
        return sequence == current && !unknown && written_by && !(written_by & (written_by - 1)) ? written_by : 0;
    }
    uint64_t cached_owner() const {
        return sequence >= 0 && !unknown && written_by && !(written_by & (written_by - 1)) ? written_by : 0;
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

inline bool radial_gadget_widget_bounds(LayoutBounds bounds, unsigned width, unsigned height) {
    // A fragment touching the capture edge would be enlarged to the entire hand card.
    return bounds.left > 0 && bounds.top > 0 && bounds.right < width && bounds.bottom < height &&
           bounds.right > bounds.left && bounds.bottom > bounds.top &&
           bounds.right - bounds.left <= width / 2 && bounds.bottom - bounds.top <= height / 2;
}

inline bool clip_point(const float* matrix, float x, float y, float z, float* clip) {
    for (int k : {0, 1, 3}) clip[k] = x * matrix[k] + y * matrix[k + 4] + z * matrix[k + 8] + matrix[k + 12];
    clip[2] = 0.5f * clip[3];
    return clip[3] > 0.001f && std::isfinite(clip[0]) && std::isfinite(clip[1]) && std::isfinite(clip[3]);
}

// The measured bounds size the card. Project its entire isolated texture so a
// late glyph, icon, or animation can extend outside the previous measurement.
inline void orient_left_gadget_card(float (&corners)[2][20]) {
    // Judge the visible face in projected space and keep one UV orientation for both eyes.
    const auto winding = [](const float* eye) {
        const float x = eye[0] / eye[3], y = eye[1] / eye[3];
        const float right_x = eye[4] / eye[7] - x, right_y = eye[5] / eye[7] - y;
        const float down_x = eye[8] / eye[11] - x, down_y = eye[9] / eye[11] - y;
        return right_x * down_y - right_y * down_x;
    };
    const float left = winding(corners[0]), right = winding(corners[1]);
    if ((std::abs(left) >= std::abs(right) ? left : right) <= 0.0f) return;
    for (auto& eye : corners)
        for (int axis = 0; axis < 4; ++axis) {
            std::swap(eye[axis], eye[4 + axis]);
            std::swap(eye[8 + axis], eye[12 + axis]);
        }
}

inline void expand_clip_to_sheet(float* corners, float left, float top, float right, float bottom) {
    for (int component = 0; component < 4; ++component) {
        const float x = (corners[4 + component] - corners[component]) / (right - left);
        const float y = (corners[8 + component] - corners[component]) / (bottom - top);
        const float origin = corners[component] - left * x - top * y;
        for (int i = 0; i < 4; ++i)
            corners[i * 4 + component] = origin + ((i & 1) ? x : 0) + ((i & 2) ? y : 0);
    }
}

// SOLO: a flat selection can also be taken off the sheet once its layout is measured, so the
// wizard can show the captured pixels alone (a missing piece then visibly disappears).
inline int capture_mode(bool available, Anchor anchor, bool prepared, bool solo = false) {
    if (!available) return 0;
    if (anchor != Anchor::Flat) return prepared ? 2 : 1;
    return solo && prepared ? 2 : 1;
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

struct Piece {
    CellRow cells[grid]{};
    int left = grid, top = grid, right = -1, bottom = -1;   // cell bounds, right/bottom exclusive
    int filled = 0;                                         // occupied cells
    bool empty() const { return right <= left || bottom <= top; }
};

// Splits the grid into 4-connected pieces, largest first, and returns how many there are (which is
// also how many are stored when capacity leaves room). Pass no output array to only count.
inline int split_pieces(const CellRow (&cells)[grid], Piece* pieces, int capacity) {
    if (capacity > 8) capacity = 8;
    bool visited[grid][grid]{};
    int stack[grid * grid][2]{};
    Piece found[8];
    int count = 0, stored = 0;
    for (int y = 0; y < grid; ++y)
        for (int x = 0; x < grid; ++x) {
            if (visited[y][x] || !(cells[y] & (CellRow(1) << x))) continue;
            ++count;
            Piece piece;
            int top = 0;
            stack[top][0] = x; stack[top][1] = y; ++top;
            visited[y][x] = true;
            while (top) {
                --top;
                const int cx = stack[top][0], cy = stack[top][1];
                piece.cells[cy] |= CellRow(1) << cx;
                ++piece.filled;
                if (cx < piece.left) piece.left = cx;
                if (cy < piece.top) piece.top = cy;
                if (cx + 1 > piece.right) piece.right = cx + 1;
                if (cy + 1 > piece.bottom) piece.bottom = cy + 1;
                const int nx[4] = {cx - 1, cx + 1, cx, cx};
                const int ny[4] = {cy, cy, cy - 1, cy + 1};
                for (int k = 0; k < 4; ++k) {
                    if (nx[k] < 0 || nx[k] >= grid || ny[k] < 0 || ny[k] >= grid) continue;
                    if (visited[ny[k]][nx[k]] || !(cells[ny[k]] & (CellRow(1) << nx[k]))) continue;
                    visited[ny[k]][nx[k]] = true;
                    stack[top][0] = nx[k]; stack[top][1] = ny[k]; ++top;
                }
            }
            if (stored < capacity) { found[stored++] = piece; continue; }
            if (!capacity) continue;
            // More pieces than room for: keep the largest, so index 0 is always the biggest
            // thing the selection captured.
            int smallest = 0;
            for (int i = 1; i < capacity; ++i) if (found[i].filled < found[smallest].filled) smallest = i;
            if (piece.filled > found[smallest].filled) found[smallest] = piece;
        }
    for (int i = 1; i < stored; ++i) {
        const Piece key = found[i];
        int j = i - 1;
        while (j >= 0 && found[j].filled < key.filled) { found[j + 1] = found[j]; --j; }
        found[j + 1] = key;
    }
    if (pieces)
        for (int i = 0; i < stored; ++i) pieces[i] = found[i];
    return count;
}

inline int cluster_count(const CellRow (&cells)[grid]) { return split_pieces(cells, nullptr, 0); }

Adjustment defaults(Anchor anchor);
bool overlaps(std::string_view a, std::string_view b);
bool editing(const char* key);
bool widget_name(const char* key, char (&name)[64]);
Anchor attached_anchor(const char* key);
void set_hover(const char* key);
uint32_t tracked_bones_mask();
bool any_routes();
// parts = how many parts the selection's subtree holds (0 when unknown); shown as coverage.
void begin(const char* key, const char* label, int parts = 0);
void cancel();
bool close();
bool panel();
void load_line(const char* line);
void save(FILE* file);
int route_keys(RouteKey (&output)[slot_count]);
uint64_t diagnostic_capture_deadline();
bool detective_diagnostic_capture();
int health_child_audit_index();
bool route(int slot, Route& output);
void report(int slot, unsigned draws, bool incomplete);
// COVERAGE + PIECES: the capture's occupancy grid and the sheet size it maps to. This is also what
// feeds the cluster count, so "N separate pieces" always comes from the same measurement.
void report_layout(int slot, const CellRow (&cells)[grid], unsigned width, unsigned height, bool ready);
// The pieces inside this key's capture, largest first. Returns how many there are.
int pieces(const char* key, Piece* output, int capacity);
// PIECES: attach only one piece of this key's capture (index from pieces()).
bool use_piece(const char* key, int index);
bool use_whole(const char* key);
int piece_index(const char* key);   // -1 = the whole part
void allow_detach(int slot, bool allowed);
void set_native_gadget_wheel(bool open);
bool native_gadget_wheel();
void set_frame_available(bool available);
bool frame_available();
bool read_rig(uint64_t stamp, RigPose& output);
void latch_rig(uint64_t stamp);
using RigSampler = bool (*)(RigPose&);
void set_rig_sampler(RigSampler sampler);
void set_equipped_gadget_hand(int hand);
int equipped_gadget_hand();
struct BatmobileRaycastOffset {
    float right_deg = 0.0f;
    float up_deg = 0.0f;
    float depth_m = 0.0f;
    float scale = 1.0f;
};
void set_batmobile_raycast_live(bool live);
bool batmobile_raycast_live();
bool batmobile_raycast_claimed();
BatmobileRaycastOffset batmobile_raycast_offset();
void set_batmobile_raycast_offset(const BatmobileRaycastOffset& offset);
bool batmobile_raycast_panel();

struct VisorFrameSettings {
    bool enabled = true;
    int variant = 0;            // 0 = Default (Clean), 1 = Dim / Stealth, 2 = Alert / Damage
    float position[3] = { 0.0f, 18.0f, 65.0f };   // cm: X (right), Y (up), Z (depth forward)
    float rotation[3] = { 8.0f, 0.0f, 0.0f };     // deg: Pitch, Yaw, Roll
    float scale = 1.0f;
    float width_scale = 1.0f;
    float curvature = 0.35f;    // 0 = flat, 1 = curved helmet wrap
    float opacity = 0.90f;
    float glow = 1.0f;
    float thickness = 1.0f;
    bool accents = true;        // L3 center plateau / trim accents
    bool show_in_menus = false;
};
VisorFrameSettings visor_frame();
void set_visor_frame(const VisorFrameSettings& settings);
bool visor_frame_panel();
bool visor_frame_editing();

} // namespace hud_attachments

// Copies protected status and identity from the existing discovered HUD tree.
bool akvr_hud_attachment_part(int index, char (&key)[96]);
