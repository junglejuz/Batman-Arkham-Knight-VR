#include "hud_attachments.h"

#include "imgui.h"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <intrin.h>
#include <mutex>
#include <string>

namespace hud_attachments {
namespace {

struct Entry {
    std::string key;
    char name[64]{};
    uint64_t identity = 0;
    Placement saved;
    std::atomic<unsigned> draws{0};
    std::atomic<bool> incomplete{false};
    std::atomic<bool> detach{false};
    std::atomic<int> clusters{0};
    // PIECES: the capture's occupancy grid and the sheet size it was measured on.
    std::atomic<CellRow> cells[grid]{};
    std::atomic<bool> cells_ready{false};
    std::atomic<unsigned> sheet_width{0}, sheet_height{0};
    // PIECES: the one piece this entry attaches (-1 = the whole part). Guarded by state_lock.
    CellRow mask[grid]{};
    int piece = -1;
    LayoutBounds piece_bounds{};   // the piece's cell bounds in sheet pixels, for the card
    // PIECES: the measurement the mask was last matched against. The grid only changes when a new
    // capture is measured, so a failed match is not retried on every frame; a new measurement
    // (resolution change, recaptured part) gives the mask another chance instead of dropping it.
    std::atomic<unsigned> layout_epoch{0};
    unsigned piece_epoch = 0;
};

std::array<Entry, slot_count> entries;
uint64_t next_identity = 0;
std::mutex state_lock;
std::atomic<bool> available{false};
std::atomic<bool> bones_requested{false};
std::atomic<bool> routes_requested{false};
std::atomic<bool> raycast_claimed{false};
std::atomic<bool> raycast_live{false};
int selected = -1;
int hover_slot = -1;
std::string label;
Placement draft;
Placement opened;
bool preview = false;
uint64_t tuning_preview = 0;
uint64_t tuning_preview_generation = 0;
int tuning_preview_slot = -1;
bool tuning_preview_reopened = false;
bool written_during_edit = false;
bool name_dirty = false;
bool solo = false;              // SOLO: diagnostic only, never saved
HudChildAdjustment health_children[kHealthChildSlots];
DetectiveCalloutSettings detective_callout;
constexpr const char* health_child_labels[kHealthChildSlots] = {
    "Vertical meter", "Combo counter", "Health frame accents", "Health fill and backing", "XP strip"
};
constexpr const char* health_child_ini[kHealthChildSlots] = {
    "hudhealthmeter=", "hudhealthcombo=", "hudhealthframe=", "hudhealthfill=", "hudhealthxp="
};
int selected_parts = 0;         // PARTS: subtree size of the selection, for the coverage line
BatmobileRaycastOffset raycast_offset{};
VisorFrameSettings visor_settings{};
std::atomic<bool> visor_panel_open{false};

bool raycast_offset_is_default(const BatmobileRaycastOffset& o) {
    return o.right_deg == 0.0f && o.up_deg == 0.0f && o.depth_m == 0.0f && o.scale == 1.0f;
}

bool draw_raycast_offset_controls_locked() {
    int count = 0;
    for (int i = 0; i < kHealthChildFirstSlot; ++i) {
        if (entries[i].key.empty()) continue;
        const Anchor a = (i == selected) ? draft.anchor : entries[i].saved.anchor;
        if (a == Anchor::BatmobileRaycast) ++count;
    }
    ImGui::PushID("batmobile-raycast-group");
    ImGui::Text("Batmobile raycast adjuster (%d widget%s)", count, count == 1 ? "" : "s");
    if (batmobile_raycast_live())
        ImGui::TextColored(ImVec4(0.3f, 1.0f, 0.55f, 1.0f), "Batmobile raycast tracked");
    else
        ImGui::TextColored(ImVec4(1.0f, 0.7f, 0.25f, 1.0f), "Batmobile raycast waiting (enter Battle Mode)");
    bool save_now = false;
    ImGui::SliderFloat("Horizontal (deg)", &raycast_offset.right_deg, -15.0f, 15.0f, "%.2f deg");
    save_now |= ImGui::IsItemDeactivatedAfterEdit();
    ImGui::SliderFloat("Vertical (deg)", &raycast_offset.up_deg, -15.0f, 15.0f, "%.2f deg");
    save_now |= ImGui::IsItemDeactivatedAfterEdit();
    ImGui::SliderFloat("Depth offset (m)", &raycast_offset.depth_m, -5.0f, 5.0f, "%.2f m");
    save_now |= ImGui::IsItemDeactivatedAfterEdit();
    ImGui::SliderFloat("Group scale", &raycast_offset.scale, 0.25f, 3.0f, "%.2fx");
    save_now |= ImGui::IsItemDeactivatedAfterEdit();
    if (ImGui::SmallButton("Reset raycast offset")) {
        raycast_offset = {};
        save_now = true;
    }
    ImGui::PopID();
    return save_now;
}

std::mutex rig_lock;
RigPose latest_rig{};
ULONGLONG rig_time = 0;
struct StampedRig { uint64_t stamp; RigPose pose; };
std::array<StampedRig, 32> rig_history{};

int find(std::string_view key, bool create) {
    int free = -1;
    for (int i = 0; i < kHealthChildFirstSlot; ++i) {
        if (entries[i].key == key) return i;
        if (free < 0 && entries[i].key.empty()) free = i;
    }
    if (!create || free < 0) return -1;
    entries[free].key = key;
    entries[free].name[0] = 0;
    entries[free].identity = ++next_identity;
    entries[free].draws = 0;
    entries[free].incomplete = false;
    entries[free].detach = false;
    entries[free].clusters = 0;
    entries[free].cells_ready = false;
    memset(entries[free].mask, 0, sizeof(entries[free].mask));
    entries[free].piece = -1;
    entries[free].piece_bounds = {};
    entries[free].layout_epoch = 0;
    entries[free].piece_epoch = 0;
    return free;
}

// PIECES: the grid this entry last measured, copied out so the split can run without the lock.
bool entry_cells(const Entry& entry, CellRow (&cells)[grid]) {
    if (!entry.cells_ready.load(std::memory_order_acquire)) return false;
    for (int y = 0; y < grid; ++y) cells[y] = entry.cells[y].load(std::memory_order_relaxed);
    return true;
}

bool mask_empty(const CellRow (&mask)[grid]) {
    for (int y = 0; y < grid; ++y) if (mask[y]) return false;
    return true;
}

int occupied(CellRow row) {
    return static_cast<int>(__popcnt64(row));
}

// PIECES: a cell bounds in sheet pixels. The grid is coarse (one cell is a chunk of the sheet),
// which is exactly why the piece is re-matched against the live capture instead of trusted blind.
LayoutBounds piece_pixels(const Piece& piece, unsigned width, unsigned height) {
    const auto px = [](int cell, unsigned size) {
        return size ? static_cast<unsigned>(static_cast<long long>(cell) * size / grid) : 0u;
    };
    return {px(piece.left, width), px(piece.top, height), px(piece.right, width), px(piece.bottom, height)};
}

// PIECES: the piece of this capture that best matches the saved mask, or -1 when the layout has
// changed enough that the saved mask would attach the wrong pixels.
int match_piece(const CellRow (&cells)[grid], const CellRow (&mask)[grid], int& overlap, int& filled, Piece& out) {
    Piece found[8];
    const int count = split_pieces(cells, found, 8);
    int best = -1;
    overlap = filled = 0;
    for (int i = 0; i < count && i < 8; ++i) {
        int hit = 0;
        for (int y = 0; y < grid; ++y) hit += occupied(found[i].cells[y] & mask[y]);
        if (hit > overlap) { overlap = hit; best = i; }
    }
    for (int y = 0; y < grid; ++y) filled += occupied(mask[y]);
    if (best >= 0) out = found[best];
    return best;
}

void forget_piece(Entry& entry) {
    memset(entry.mask, 0, sizeof(entry.mask));
    entry.piece = -1;
    entry.piece_bounds = {};
    entry.piece_epoch = entry.layout_epoch.load(std::memory_order_relaxed);
}

// PIECES: match the saved mask against the current measurement. A layout that moved too far leaves
// the entry on the whole part for now, but keeps the mask: the next measurement tries again, so a
// transient change (a rotating compass, a recaptured part) does not silently lose the selection.
void resolve_piece(Entry& entry) {
    const unsigned epoch = entry.layout_epoch.load(std::memory_order_acquire);
    if (entry.piece_epoch == epoch) return;
    entry.piece_epoch = epoch;
    entry.piece = -1;
    entry.piece_bounds = {};
    if (mask_empty(entry.mask)) return;
    CellRow cells[grid]{};
    if (!entry_cells(entry, cells)) return;
    int overlap = 0, filled = 0;
    Piece found;
    const int best = match_piece(cells, entry.mask, overlap, filled, found);
    if (best < 0 || !filled || overlap * 5 < filled * 3) return;
    entry.piece = best;
    entry.piece_bounds = piece_pixels(found, entry.sheet_width.load(std::memory_order_relaxed),
        entry.sheet_height.load(std::memory_order_relaxed));
}

bool conflict(int slot) {
    for (int i = 0; i < slot_count; ++i) {
        if (i != slot && entries[i].saved.anchor != Anchor::Flat && overlaps(entries[i].key, entries[slot].key)) return true;
    }
    return false;
}

void update_bones_requested() {
    auto needs_rig = [](Anchor a) {
        return a >= Anchor::LeftUpperArm && a != Anchor::BatmobileRaycast;
    };
    bool needed = selected >= 0 && preview && needs_rig(draft.anchor);
    bool routes = selected >= 0 || hover_slot >= 0 || tuning_preview_slot >= 0;
    bool claimed = selected >= 0 || hover_slot >= 0;
    for (const auto& entry : entries) {
        needed |= needs_rig(entry.saved.anchor);
        routes |= entry.saved.anchor != Anchor::Flat;
        claimed |= entry.saved.anchor == Anchor::BatmobileRaycast;
    }
    routes_requested.store(routes, std::memory_order_relaxed);
    bones_requested.store(needed, std::memory_order_relaxed);
    raycast_claimed.store(claimed, std::memory_order_relaxed);
}

void compact_unused(int slot) {
    if (slot == tuning_preview_slot) return;
    const auto& entry = entries[slot];
    if (entry.saved.anchor == Anchor::Flat && !entry.saved.configured && !entry.name[0]) entries[slot].key.clear();
}

void clear_tuning_preview_locked() {
    const int old_slot = tuning_preview_slot;
    tuning_preview_slot = -1;
    tuning_preview = 0;
    tuning_preview_reopened = false;
    if (old_slot >= 0 && old_slot != selected) compact_unused(old_slot);
}

void clear_hover_locked() {
    if (hover_slot < 0) return;
    const int old = hover_slot;
    hover_slot = -1;
    if (old != selected) compact_unused(old);
}

// PIECES: make this piece the entry's attachment. Called with state_lock held.
void select_piece(Entry& entry, const Piece& piece, int index) {
    memcpy(entry.mask, piece.cells, sizeof(entry.mask));
    entry.piece = index;
    entry.piece_bounds = piece_pixels(piece, entry.sheet_width.load(std::memory_order_relaxed),
        entry.sheet_height.load(std::memory_order_relaxed));
    entry.piece_epoch = entry.layout_epoch.load(std::memory_order_relaxed);
    preview = true;
}

// PIECES: the wizard's piece list. Called with state_lock held.
bool piece_panel(int slot) {
    Entry& entry = entries[slot];
    CellRow cells[grid]{};
    if (!entry_cells(entry, cells)) return false;
    Piece found[8];
    const int count = split_pieces(cells, found, 8);
    if (count < 2) return false;
    const unsigned width = entry.sheet_width.load(std::memory_order_relaxed);
    const unsigned height = entry.sheet_height.load(std::memory_order_relaxed);
    const auto px = [](int cell, unsigned size) {
        return size ? static_cast<unsigned>(static_cast<long long>(cell) * size / grid) : 0u;
    };
    ImGui::TextWrapped("The capture holds %d separate pieces. Attach one piece to move only it and "
                       "leave the rest of the capture on the flat HUD.", count);
    bool changed = false;
    for (int i = 0; i < count && i < 8; ++i) {
        const Piece& p = found[i];
        char text[192];
        snprintf(text, sizeof(text), "use piece %d  (%upx x %upx at %u,%u)%s", i + 1,
            px(p.right, width) - px(p.left, width), px(p.bottom, height) - px(p.top, height),
            px(p.left, width), px(p.top, height), entry.piece == i ? "  [attached]" : "");
        ImGui::PushID(200 + i);
        if (ImGui::Button(text) && entry.piece != i) { select_piece(entry, p, i); changed = true; }
        ImGui::PopID();
    }
    if (entry.piece >= 0 && ImGui::Button("Use the whole part")) { forget_piece(entry); changed = true; }
    return changed;
}

} // namespace

Adjustment defaults(Anchor anchor) {
    Adjustment value;
    if (anchor == Anchor::Headset) value.position[2] = 65.0f;
    else if (anchor == Anchor::BatmobileDashboard || anchor == Anchor::BatmobileRaycast) {
        // Dashboard and raycast anchors sit directly at their target origin with zero default offset.
        value.position[0] = 0.0f;
        value.position[1] = 0.0f;
        value.position[2] = 0.0f;
    } else if (anchor == Anchor::LeftForearm || anchor == Anchor::RightForearm) {
        value.position[0] = 10.0f;
        value.position[2] = 8.0f;
    } else if (anchor >= Anchor::LeftUpperArm && anchor < Anchor::Count) {
        value.position[2] = 8.0f;
    }
    return value;
}

void Placement::select(Anchor target) {
    anchor = target;
    if (anchor != Anchor::Flat && !(configured & (1u << static_cast<int>(anchor)))) reset();
}

void Placement::reset() {
    current() = defaults(anchor);
    if (anchor != Anchor::Flat) configured |= 1u << static_cast<int>(anchor);
}

bool overlaps(std::string_view a, std::string_view b) {
    if (a.size() > b.size()) std::swap(a, b);
    return !a.empty() && b.substr(0, a.size()) == a &&
        (a.size() == b.size() || b[a.size()] == '.' || b[a.size()] == '/');
}

bool editing(const char* key) {
    std::lock_guard lock(state_lock);
    return selected >= 0 && entries[selected].key == key;
}

bool widget_name(const char* key, char (&name)[64]) {
    std::lock_guard lock(state_lock);
    const int slot = find(key, false);
    if (slot < 0 || !entries[slot].name[0]) return false;
    strcpy_s(name, entries[slot].name);
    return true;
}

Anchor attached_anchor(const char* key) {
    std::lock_guard lock(state_lock);
    const int slot = find(key, false);
    return slot < 0 ? Anchor::Flat : entries[slot].saved.anchor;
}

void set_hover(const char* key) {
    std::lock_guard lock(state_lock);
    if (!key || !key[0]) {
        if (hover_slot >= 0) {
            clear_hover_locked();
            update_bones_requested();
        }
        return;
    }
    if (hover_slot >= 0 && entries[hover_slot].key == key) return;
    clear_hover_locked();
    if (selected >= 0 && entries[selected].key == key) {
        update_bones_requested();
        return;
    }
    const int slot = find(key, true);
    if (slot >= 0) {
        if (!conflict(slot)) hover_slot = slot;
        else compact_unused(slot);
    }
    update_bones_requested();
}

uint32_t tracked_bones_mask() {
    std::lock_guard lock(rig_lock);
    return GetTickCount64() - rig_time <= 250 ? latest_rig.mask : 0u;
}

bool any_routes() { return routes_requested.load(std::memory_order_relaxed); }

void begin(const char* key, const char* name, int parts) {
    std::lock_guard lock(state_lock);
    clear_hover_locked();
    if (tuning_preview_slot >= 0 && entries[tuning_preview_slot].key != key)
        clear_tuning_preview_locked();
    if (selected >= 0) compact_unused(selected);
    selected = find(key, true);
    if (selected < 0) { update_bones_requested(); return; }
    label = name;
    if (selected == tuning_preview_slot) tuning_preview_reopened = true;
    draft = entries[selected].saved;
    opened = draft;
    preview = false;
    written_during_edit = false;
    name_dirty = false;
    solo = false;
    selected_parts = parts;
    resolve_piece(entries[selected]);
    update_bones_requested();
}

void cancel() {
    std::lock_guard lock(state_lock);
    clear_hover_locked();
    clear_tuning_preview_locked();
    if (selected < 0) { update_bones_requested(); return; }
    compact_unused(selected);
    selected = -1;
    preview = false;
    solo = false;
    update_bones_requested();
}

bool close() {
    std::lock_guard lock(state_lock);
    clear_hover_locked();
    if (selected < 0) { update_bones_requested(); return false; }
    if (tuning_preview_reopened) clear_tuning_preview_locked();
    const bool save_now = preview && (draft.anchor == Anchor::Flat || !conflict(selected));
    if (save_now) entries[selected].saved = draft;
    compact_unused(selected);
    selected = -1;
    preview = false;
    solo = false;
    update_bones_requested();
    return save_now || name_dirty;
}

static std::atomic<uint64_t> diagnostic_deadline{};
static std::atomic<bool> detective_capture{};
static std::atomic<uint64_t> health_audit_deadline{};

uint64_t diagnostic_capture_deadline() {
    return diagnostic_deadline.load(std::memory_order_relaxed);
}

bool detective_diagnostic_capture() {
    return detective_capture.load(std::memory_order_relaxed);
}

DetectiveCalloutSettings detective_callout_settings() {
    std::lock_guard lock(state_lock);
    return detective_callout;
}

int health_child_audit_index() {
    const auto deadline = health_audit_deadline.load(std::memory_order_relaxed);
    const auto now = GetTickCount64();
    if (!deadline || now >= deadline) return -1;
    constexpr uint64_t duration = 20000;
    constexpr uint64_t initial_delay = 4000;
    const auto elapsed = now + duration - deadline;
    if (elapsed < initial_delay) return -2;
    // Start with the unresolved siblings and repeat the sweep to give transient art two chances.
    constexpr int scan_order[kHealthAuditCount] = {
        15, 12, 0, 6, 1, 7, 10, 13, 14, 16, 17, 18, 19, 20, 21, 11, 2, 3, 4, 5, 8, 9
    };
    const auto sample = (elapsed - initial_delay) / 350;
    return scan_order[sample % kHealthAuditCount];
}

bool panel() {
    std::lock_guard lock(state_lock);
    if (selected < 0) return false;
    ImGui::PushID("hud-attachment");
    ImGui::Separator();
    ImGui::Text("HUD attachment: %s", label.c_str());
    ImGui::TextDisabled("HUD part %s", entries[selected].key.c_str());
    if (ImGui::Button(tuning_preview ? "Clear tuning preview" : "Show tuning preview")) {
        if (tuning_preview) {
            clear_tuning_preview_locked();
        } else {
            tuning_preview = ++tuning_preview_generation;
            tuning_preview_slot = selected;
        }
        update_bones_requested();
    }
    if (tuning_preview)
        ImGui::TextDisabled("Shows an outline until a live widget frame is available.");
    if (tuning_preview)
        ImGui::TextDisabled("To capture the widget, trigger it once and reopen this assignment.");
    const bool standard_recording = entries[selected].key == "mod/HUD/1" || entries[selected].key == "mod/HUD/2";
    if (standard_recording || entries[selected].key == "mod/DetectiveMode" ||
        entries[selected].key == "mod/CrimeSceneInfo") {
        using ArmCapture = uint64_t (*)();
        using ExportCapture = void (*)();
        const HMODULE native = GetModuleHandleW(L"XINPUT9_1_0.dll");
        const auto arm = native ? reinterpret_cast<ArmCapture>(
            GetProcAddress(native, "akn_hud_widget_capture_arm")) : nullptr;
        const auto arm_detective = native ? reinterpret_cast<ArmCapture>(
            GetProcAddress(native, "akn_hud_detective_capture_arm")) : nullptr;
        const auto export_capture = native ? reinterpret_cast<ExportCapture>(
            GetProcAddress(native, "akn_hud_widget_capture_export")) : nullptr;
        const bool recording = GetTickCount64() < diagnostic_capture_deadline();
        if (standard_recording) {
            ImGui::BeginDisabled(!arm || recording);
            if (ImGui::Button("Record HUD diagnostics (20 seconds)")) {
                detective_capture.store(false, std::memory_order_relaxed);
                health_audit_deadline.store(0, std::memory_order_relaxed);
                diagnostic_deadline.store(arm(), std::memory_order_relaxed);
            }
            if (entries[selected].key == "mod/HUD/1" && ImGui::Button("Record HUD Extra 1 branches (20 seconds)")) {
                detective_capture.store(false, std::memory_order_relaxed);
                const auto deadline = arm();
                health_audit_deadline.store(deadline, std::memory_order_relaxed);
                diagnostic_deadline.store(deadline, std::memory_order_relaxed);
            }
            ImGui::EndDisabled();
        }
        ImGui::BeginDisabled(!arm_detective || recording);
        if (ImGui::Button("Record Detective Mode (20 seconds)")) {
            detective_capture.store(true, std::memory_order_relaxed);
            health_audit_deadline.store(0, std::memory_order_relaxed);
            diagnostic_deadline.store(arm_detective(), std::memory_order_relaxed);
        }
        ImGui::EndDisabled();
        if (recording) ImGui::TextDisabled("Recording HUD previews.");
        if (export_capture && diagnostic_capture_deadline()) {
            ImGui::BeginDisabled(recording);
            if (ImGui::Button("Save recorded HUD previews")) export_capture();
            ImGui::EndDisabled();
        }
    }
    name_dirty |= ImGui::InputTextWithHint("Widget name", "Optional label", entries[selected].name,
        sizeof(entries[selected].name));
    const bool save_name = name_dirty && ImGui::IsItemDeactivatedAfterEdit();
    if (save_name) name_dirty = false;
    int anchor = static_cast<int>(draft.anchor);
    bool save_now = false;
    if (entries[selected].key == kDetectiveLabelId) {
        save_now |= ImGui::Checkbox("Show target bracket", &detective_callout.target_bracket);
        save_now |= ImGui::Checkbox("Show 3D connector", &detective_callout.connector);
        ImGui::TextDisabled("Attach the label to Headset to separate the callout.");
    }
    if (ImGui::Combo("Attach to", &anchor, anchor_names, IM_ARRAYSIZE(anchor_names))) {
        draft.select(static_cast<Anchor>(anchor));
        preview = true;
        save_now = true;
    }
    if (draft.anchor != Anchor::Flat) {
        auto& a = draft.current();
        const bool is_dash = draft.anchor == Anchor::BatmobileDashboard;
        const float xy_range = is_dash ? 150.0f : 50.0f;
        const float minimum_depth = draft.anchor == Anchor::Headset ? 30.0f : (is_dash ? -150.0f : -25.0f);
        const float maximum_depth = draft.anchor == Anchor::Headset ? 200.0f : (is_dash ? 150.0f : 50.0f);
        auto adjust = [&](const char* name, float& value, float low, float high, const char* format) {
            preview |= ImGui::SliderFloat(name, &value, low, high, format);
            save_now |= ImGui::IsItemDeactivatedAfterEdit();
        };
        adjust("Right (cm)", a.position[0], -xy_range, xy_range, "%.1f");
        adjust("Up (cm)", a.position[1], -xy_range, xy_range, "%.1f");
        adjust(draft.anchor == Anchor::Headset ? "Depth (cm)" : (is_dash ? "Forward (cm)" : "Out (cm)"),
            a.position[2], minimum_depth, maximum_depth, "%.1f");
        adjust("Pitch", a.rotation[0], -180, 180, "%.0f deg");
        adjust("Yaw", a.rotation[1], -180, 180, "%.0f deg");
        adjust("Roll", a.rotation[2], -180, 180, "%.0f deg");
        adjust("Scale", a.scale, 0.25f, 4.0f, "%.2fx");
        if (ImGui::Button("Reset Adjustments")) { draft.reset(); preview = true; save_now = true; }
    }
    if (entries[selected].key == "mod/HUD/1" && draft.anchor == Anchor::Headset) {
        for (int i = 0; i < kHealthChildSlots; ++i) {
            if (!ImGui::TreeNode(health_child_labels[i])) continue;
            auto& child = health_children[i];
            save_now |= ImGui::Checkbox("Hide", &child.hidden);
            ImGui::SliderFloat3("Local position (cm)", child.position, -50.0f, 50.0f, "%.1f");
            save_now |= ImGui::IsItemDeactivatedAfterEdit();
            ImGui::SliderFloat3("Local rotation (degrees)", child.rotation, -180.0f, 180.0f, "%.0f");
            save_now |= ImGui::IsItemDeactivatedAfterEdit();
            if (ImGui::Button("Reset")) { child = {}; save_now = true; }
            ImGui::TreePop();
        }
    }
    const bool blocked = draft.anchor != Anchor::Flat && conflict(selected);
    const bool incomplete = entries[selected].incomplete.load(std::memory_order_relaxed);
    const bool visible = entries[selected].draws.load(std::memory_order_relaxed) != 0;
    const int clusters = entries[selected].clusters.load(std::memory_order_relaxed);
    // COVERAGE: a mark captures the whole subtree, so say how much that is before it is applied.
    if (selected_parts > 1) ImGui::TextDisabled("%d parts in this part's subtree", selected_parts);
    if (visible) {
        ImGui::TextDisabled("%u draws captured  (bounds:%s  detach:%s  rig:%02x)",
            entries[selected].draws.load(std::memory_order_relaxed),
            entries[selected].cells_ready.load(std::memory_order_relaxed) ? "ok" : "wait",
            entries[selected].detach.load(std::memory_order_relaxed) ? "ok" : "no",
            tracked_bones_mask());
        if (clusters > 1)
            ImGui::TextWrapped("This selection covers %d separate pieces: it may hold more than one widget. "
                               "Attach one piece below, or narrow it to a child part if only one should move.", clusters);
    }
    // PIECES: resolve a saved piece once its capture is measured, then offer the piece list.
    resolve_piece(entries[selected]);
    if (piece_panel(selected)) save_now = true;
    if (visible && ImGui::SmallButton("Re-measure capture")) {
        entries[selected].identity = ++next_identity;
        entries[selected].cells_ready.store(false, std::memory_order_release);
        entries[selected].clusters.store(0, std::memory_order_relaxed);
    }
    // SOLO draws the captured copy alone and in gold, so a piece the capture missed visibly vanishes.
    ImGui::Checkbox("Solo (show only the captured pixels)", &solo);
    if (draft.anchor >= Anchor::LeftUpperArm) {
        int bone = static_cast<int>(draft.anchor) - static_cast<int>(Anchor::LeftUpperArm);
        if (draft.anchor == Anchor::EquippedGadgetHand) {
            const bool is_left = equipped_gadget_hand() == 0;
            bone = is_left ? 2 : 5;
            const bool tracked = (tracked_bones_mask() & (1u << bone)) != 0;
            if (tracked) ImGui::TextColored(ImVec4(0.3f, 1.0f, 0.55f, 1.0f), "Equipped hand tracked: %s", is_left ? "Left hand (mirrored)" : "Right hand");
            else ImGui::TextColored(ImVec4(1.0f, 0.7f, 0.25f, 1.0f), "Equipped hand not tracked yet (enable tracked arms)");
        } else if (draft.anchor == Anchor::BatmobileDashboard) {
            const bool tracked = (tracked_bones_mask() & (1u << bone)) != 0;
            if (tracked) ImGui::TextColored(ImVec4(0.3f, 1.0f, 0.55f, 1.0f), "Batmobile dashboard tracked");
            else ImGui::TextColored(ImVec4(1.0f, 0.7f, 0.25f, 1.0f), "Batmobile dashboard waiting (enter Batmobile)");
        } else if (draft.anchor == Anchor::BatmobileRaycast) {
            ImGui::Separator();
            if (draw_raycast_offset_controls_locked()) save_now = true;
        } else {
            const bool tracked = (tracked_bones_mask() & (1u << bone)) != 0;
            if (tracked) ImGui::TextColored(ImVec4(0.3f, 1.0f, 0.55f, 1.0f), "Bone tracked: %s", anchor_names[static_cast<int>(draft.anchor)]);
            else ImGui::TextColored(ImVec4(1.0f, 0.7f, 0.25f, 1.0f), "Bone not tracked yet: %s (enable tracked arms)", anchor_names[static_cast<int>(draft.anchor)]);
        }
    }
    if (blocked) ImGui::TextWrapped("A parent or child is already attached. Return it to Flat HUD first.");
    else if (!frame_available()) ImGui::TextDisabled("Preview is available in stereo gameplay.");
    else if (incomplete) ImGui::TextDisabled("This HUD element includes unsupported draws.");
    else if (!visible) ImGui::TextDisabled("Waiting for the selected HUD element to appear.");
    else if (draft.anchor != Anchor::Flat && !entries[selected].detach.load(std::memory_order_relaxed))
        ImGui::TextDisabled("Waiting for the attachment anchor. Using Flat HUD.");
    ImGui::BeginDisabled(blocked);
    const bool applied = ImGui::Button("Apply");
    ImGui::EndDisabled();
    ImGui::SameLine();
    const bool cancelled = ImGui::Button("Cancel");
    save_now = (save_now || applied) && !blocked;
    if (save_now) { entries[selected].saved = draft; written_during_edit = true; }
    if (cancelled && written_during_edit) { entries[selected].saved = opened; save_now = true; }
    if (applied || cancelled) { compact_unused(selected); selected = -1; preview = false; solo = false; }
    update_bones_requested();
    ImGui::PopID();
    return save_now || save_name || ((applied || cancelled) && name_dirty);
}

void load_line(const char* line) {
    if (strncmp(line, "huddetective=", 13) == 0) {
        int bracket = 0, connector = 0;
        if (sscanf_s(line + 13, "%d:%d", &bracket, &connector) == 2 &&
            (bracket == 0 || bracket == 1) && (connector == 0 || connector == 1)) {
            std::lock_guard lock(state_lock);
            detective_callout = {bracket != 0, connector != 0};
        }
        return;
    }
    for (int i = 0; i < kHealthChildSlots; ++i) {
        const auto prefix_length = strlen(health_child_ini[i]);
        if (strncmp(line, health_child_ini[i], prefix_length) != 0) continue;
        HudChildAdjustment child;
        int hidden = 0;
        if (sscanf_s(line + prefix_length, "%d:%f:%f:%f:%f:%f:%f", &hidden,
            &child.position[0], &child.position[1], &child.position[2],
            &child.rotation[0], &child.rotation[1], &child.rotation[2]) != 7 ||
            (hidden != 0 && hidden != 1)) return;
        for (const float value : child.position) if (!std::isfinite(value) || std::abs(value) > 50) return;
        for (const float value : child.rotation) if (!std::isfinite(value) || std::abs(value) > 180) return;
        child.hidden = hidden != 0;
        std::lock_guard lock(state_lock);
        health_children[i] = child;
        return;
    }
    char key[96]{};
    char name[64]{};
    if (sscanf_s(line, "hudpartname=%95[^:]%*1[:]%63[^\r\n]", key, static_cast<unsigned>(sizeof(key)),
        name, static_cast<unsigned>(sizeof(name))) == 2) {
        std::lock_guard lock(state_lock);
        const int slot = find(key, true);
        if (slot >= 0) strcpy_s(entries[slot].name, name);
        return;
    }
    // PIECES: hudpiece=<key>:<row>:<16 hex digits>[:<row>:<16 hex digits>]...
    // The mask is only a selection; it is matched against the live capture before it is used.
    if (strncmp(line, "hudpiece=", 9) == 0) {
        CellRow mask[grid]{};
        const char* p = line + 9;
        const char* colon = strchr(p, ':');
        if (!colon || static_cast<size_t>(colon - p) >= sizeof(key)) return;
        const size_t length = static_cast<size_t>(colon - p);
        memcpy(key, p, length);
        key[length] = '\0';
        p = colon;
        int rows = 0;
        while (*p == ':') {
            char* end = nullptr;
            const long row = strtol(p + 1, &end, 10);
            if (end == p + 1 || *end != ':' || row < 0 || row >= grid) return;
            const char* digits = end + 1;
            const unsigned long long bits = _strtoui64(digits, &end, 16);
            if (end == digits || (*end && *end != ':' && *end != '\r' && *end != '\n')) return;
            mask[row] |= static_cast<CellRow>(bits);
            ++rows;
            p = end;
        }
        if (!rows) return;
        std::lock_guard lock(state_lock);
        const int slot = find(key, true);
        if (slot < 0) return;
        memcpy(entries[slot].mask, mask, sizeof(mask));
        // Force a match against the first measurement of the live capture.
        entries[slot].piece = -1;
        entries[slot].piece_bounds = {};
        entries[slot].piece_epoch = ~0u;
        return;
    }
    if (strncmp(line, "hudraycast=", 11) == 0) {
        BatmobileRaycastOffset o{};
        if (sscanf_s(line + 11, "%f:%f:%f:%f", &o.right_deg, &o.up_deg, &o.depth_m, &o.scale) == 4 &&
            std::isfinite(o.right_deg) && std::abs(o.right_deg) <= 45.0f &&
            std::isfinite(o.up_deg) && std::abs(o.up_deg) <= 45.0f &&
            std::isfinite(o.depth_m) && std::abs(o.depth_m) <= 20.0f &&
            std::isfinite(o.scale) && o.scale >= 0.25f && o.scale <= 4.0f) {
            std::lock_guard lock(state_lock);
            raycast_offset = o;
        }
        return;
    }
    if (strncmp(line, "visorhud=", 9) == 0) {
        VisorFrameSettings v{};
        int en = 1, var = 0, acc = 1, menus = 0;
        if (sscanf_s(line + 9, "%d:%d:%f:%f:%f:%f:%f:%f:%f:%f:%f:%f:%f:%f:%d:%d",
                &en, &var,
                &v.position[0], &v.position[1], &v.position[2],
                &v.rotation[0], &v.rotation[1], &v.rotation[2],
                &v.scale, &v.width_scale, &v.curvature,
                &v.opacity, &v.glow, &v.thickness,
                &acc, &menus) == 16) {
            v.enabled = en != 0;
            v.variant = std::clamp(var, 0, 2);
            v.position[0] = std::clamp(v.position[0], -80.0f, 80.0f);
            v.position[1] = std::clamp(v.position[1], -80.0f, 80.0f);
            v.position[2] = std::clamp(v.position[2], 15.0f, 250.0f);
            v.rotation[0] = std::clamp(v.rotation[0], -60.0f, 60.0f);
            v.rotation[1] = std::clamp(v.rotation[1], -60.0f, 60.0f);
            v.rotation[2] = std::clamp(v.rotation[2], -60.0f, 60.0f);
            v.scale = std::clamp(v.scale, 0.20f, 3.0f);
            v.width_scale = std::clamp(v.width_scale, 0.40f, 2.0f);
            v.curvature = std::clamp(v.curvature, 0.0f, 1.0f);
            v.opacity = std::clamp(v.opacity, 0.05f, 1.0f);
            v.glow = std::clamp(v.glow, 0.0f, 2.0f);
            v.thickness = std::clamp(v.thickness, 0.40f, 2.5f);
            v.accents = acc != 0;
            v.show_in_menus = menus != 0;
            std::lock_guard lock(state_lock);
            visor_settings = v;
        }
        return;
    }
    int active = 0, anchor = 0;
    Adjustment a;
    if (sscanf_s(line, "hudattach=%95[^:]%*[:]%d:%d:%f:%f:%f:%f:%f:%f:%f", key, static_cast<unsigned>(sizeof(key)),
        &active, &anchor, &a.position[0], &a.position[1], &a.position[2], &a.rotation[0], &a.rotation[1], &a.rotation[2], &a.scale) != 10) return;
    if (active < 0 || active >= static_cast<int>(Anchor::Count) || anchor < 1 || anchor >= static_cast<int>(Anchor::Count)) return;
    for (float component : a.position) if (!std::isfinite(component) || std::abs(component) > 200) return;
    for (float component : a.rotation) if (!std::isfinite(component) || std::abs(component) > 180) return;
    if (!std::isfinite(a.scale) || a.scale < 0.25f || a.scale > 4.0f) return;
    std::lock_guard lock(state_lock);
    const int slot = find(key, true);
    if (slot < 0) return;
    entries[slot].saved.anchor = conflict(slot) ? Anchor::Flat : static_cast<Anchor>(active);
    entries[slot].saved.adjustments[anchor] = a;
    entries[slot].saved.configured |= 1u << anchor;
    update_bones_requested();
}

void save(FILE* file) {
    std::lock_guard lock(state_lock);
    if (!detective_callout.target_bracket || !detective_callout.connector)
        fprintf(file, "huddetective=%d:%d\n", detective_callout.target_bracket, detective_callout.connector);
    for (int i = 0; i < kHealthChildSlots; ++i) {
        const auto& child = health_children[i];
        if (!child.adjusted()) continue;
        fprintf(file, "%s%d:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g\n", health_child_ini[i], child.hidden,
            child.position[0], child.position[1], child.position[2],
            child.rotation[0], child.rotation[1], child.rotation[2]);
    }
    for (const auto& e : entries) {
        if (e.key.empty()) continue;
        if (e.name[0]) fprintf(file, "hudpartname=%s:%s\n", e.key.c_str(), e.name);
        for (int i = 1; i < static_cast<int>(Anchor::Count); ++i) {
            const auto& a = e.saved.adjustments[i];
            if (!(e.saved.configured & (1u << i))) continue;
            fprintf(file, "hudattach=%s:%d:%d:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g\n", e.key.c_str(),
                static_cast<int>(e.saved.anchor), i, a.position[0], a.position[1], a.position[2],
                a.rotation[0], a.rotation[1], a.rotation[2], a.scale);
        }
        // PIECES: only the occupied grid rows, so a single piece costs a few short fields. The mask
        // is the identity: it is re-matched against the live capture on load, not trusted blind.
        if (!mask_empty(e.mask)) {
            fprintf(file, "hudpiece=%s", e.key.c_str());
            for (int y = 0; y < grid; ++y)
                if (e.mask[y]) fprintf(file, ":%d:%016llx", y, static_cast<unsigned long long>(e.mask[y]));
            fputc('\n', file);
        }
    }
    if (!raycast_offset_is_default(raycast_offset)) {
        fprintf(file, "hudraycast=%.6g:%.6g:%.6g:%.6g\n",
            raycast_offset.right_deg, raycast_offset.up_deg, raycast_offset.depth_m, raycast_offset.scale);
    }
    fprintf(file, "visorhud=%d:%d:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%.6g:%d:%d\n",
        visor_settings.enabled ? 1 : 0, visor_settings.variant,
        visor_settings.position[0], visor_settings.position[1], visor_settings.position[2],
        visor_settings.rotation[0], visor_settings.rotation[1], visor_settings.rotation[2],
        visor_settings.scale, visor_settings.width_scale, visor_settings.curvature,
        visor_settings.opacity, visor_settings.glow, visor_settings.thickness,
        visor_settings.accents ? 1 : 0, visor_settings.show_in_menus ? 1 : 0);
}

int route_keys(RouteKey (&output)[slot_count]) {
    std::lock_guard lock(state_lock);
    int count = 0;
    for (int slot = 0; slot < slot_count; ++slot) {
        const auto& entry = entries[slot];
        const bool transient = (slot == selected || slot == hover_slot || slot == tuning_preview_slot) && !conflict(slot);
        if (entry.key.empty() || (entry.saved.anchor == Anchor::Flat && !transient)) continue;
        strcpy_s(output[count].key, entry.key.c_str());
        output[count++].slot = slot;
    }
    return count;
}

bool route(int slot, Route& output) {
    if (slot < 0 || slot >= slot_count) return false;
    std::lock_guard lock(state_lock);
    const auto& entry = entries[slot];
    const bool active_selection = slot == selected && !conflict(slot);
    const bool active_hover = slot == hover_slot && !active_selection && !conflict(slot);
    const bool tuning = slot == tuning_preview_slot && !conflict(slot);
    if (entry.key.empty() || (!active_selection && !active_hover && !tuning && entry.saved.anchor == Anchor::Flat)) return false;
    resolve_piece(entries[slot]);
    output = {};
    output.slot = slot;
    output.tuning_preview = tuning ? tuning_preview : 0;
    output.show_tuning_preview = tuning && active_selection;
    output.grapple_segmented_bar = entry.key == "mod/GrappleSegmentedBar";
    output.detective_label = entry.key == kDetectiveLabelId;
    output.gadget_prompt = entry.key == "mod/HUD/2";
    output.health_group = entry.key == "mod/HUD/1";
    if (output.health_group) memcpy(output.health_children, health_children, sizeof(health_children));
    output.diagnostic_widget = entry.key == "mod/HUD/1" || output.gadget_prompt;
    output.placement = active_selection && preview ? draft : entry.saved;
    output.highlight = (active_selection && !preview) || active_hover;
    output.solo = active_selection && solo;
    constexpr std::string_view wheel_key = "mod/RadialGadgetSelect";
    output.gadget_wheel = entry.key.size() >= wheel_key.size() && overlaps(entry.key, wheel_key);
    output.identity = entry.identity;
    // PIECES: only a resolved piece with measured bounds can mask; otherwise the whole part is used.
    const bool masked = entry.piece >= 0 && entry.piece_bounds.right > entry.piece_bounds.left &&
        entry.piece_bounds.bottom > entry.piece_bounds.top;
    output.masked = masked;
    if (masked) {
        memcpy(output.mask, entry.mask, sizeof(output.mask));
        output.piece = entry.piece_bounds;
    }
    return true;
}

void report(int slot, unsigned draws, bool incomplete) {
    if (slot < 0 || slot >= slot_count) return;
    entries[slot].draws.store(draws, std::memory_order_relaxed);
    entries[slot].incomplete.store(incomplete, std::memory_order_relaxed);
}

void report_layout(int slot, const CellRow (&cells)[grid], unsigned width, unsigned height, bool ready) {
    if (slot < 0 || slot >= slot_count) return;
    Entry& entry = entries[slot];
    bool changed = false;
    for (int y = 0; y < grid; ++y) {
        const CellRow value = ready ? cells[y] : CellRow(0);
        if (entry.cells[y].load(std::memory_order_relaxed) != value) changed = true;
        entry.cells[y].store(value, std::memory_order_relaxed);
    }
    entry.sheet_width.store(width, std::memory_order_relaxed);
    entry.sheet_height.store(height, std::memory_order_relaxed);
    // Release: a reader that sees the epoch or the ready flag must also see the rows above.
    if (ready) {
        if (changed) {
            entry.clusters.store(cluster_count(cells), std::memory_order_relaxed);
            entry.layout_epoch.fetch_add(1, std::memory_order_release);
        }
    } else {
        entry.clusters.store(0, std::memory_order_relaxed);
    }
    entry.cells_ready.store(ready, std::memory_order_release);
}

int pieces(const char* key, Piece* output, int capacity) {
    std::lock_guard lock(state_lock);
    const int slot = find(key, false);
    if (slot < 0) return 0;
    CellRow cells[grid]{};
    if (!entry_cells(entries[slot], cells)) return 0;
    return split_pieces(cells, output, capacity);
}

bool use_piece(const char* key, int index) {
    std::lock_guard lock(state_lock);
    const int slot = find(key, false);
    if (slot < 0 || index < 0) return false;
    CellRow cells[grid]{};
    if (!entry_cells(entries[slot], cells)) return false;
    Piece found[8];
    const int count = split_pieces(cells, found, 8);
    if (index >= count || index >= 8) return false;
    select_piece(entries[slot], found[index], index);
    return true;
}

bool use_whole(const char* key) {
    std::lock_guard lock(state_lock);
    const int slot = find(key, false);
    if (slot < 0) return false;
    forget_piece(entries[slot]);
    return true;
}

int piece_index(const char* key) {
    std::lock_guard lock(state_lock);
    const int slot = find(key, false);
    return slot < 0 ? -1 : entries[slot].piece;
}

void allow_detach(int slot, bool allowed) {
    if (slot >= 0 && slot < slot_count) entries[slot].detach.store(allowed, std::memory_order_relaxed);
}

static std::atomic<bool> native_wheel_open{false};
static std::atomic<uint64_t> native_wheel_close_until{0};

void set_native_gadget_wheel(bool open) {
    const bool was_open = native_wheel_open.exchange(open);
    if (open) native_wheel_close_until.store(0);
    else if (was_open) native_wheel_close_until.store(GetTickCount64() + 250);
}

bool native_gadget_wheel() {
    return native_wheel_open.load() || GetTickCount64() < native_wheel_close_until.load();
}

extern "C" __declspec(dllexport) int akvr_hud_attachment_request(int slot) {
    Route active;
    if (!frame_available() || !route(slot, active)) return 0;
    if (active.gadget_wheel && native_gadget_wheel()) return 0;
    return capture_mode(true, active.placement.anchor, entries[slot].detach.load(std::memory_order_relaxed),
        active.solo);
}

extern "C" __declspec(dllexport) int akvr_hud_attachment_key(int slot, char* out, unsigned capacity) {
    if (!out || capacity < 96 || slot < 0 || slot >= slot_count) return 0;
    if (slot == kHealthXpSlot) {
        const int child = health_child_audit_index();
        return child != -1 && sprintf_s(out, capacity, "mod/HUD/1/Child/%d", child) > 0;
    }
    std::lock_guard lock(state_lock);
    if (entries[slot].key.empty()) return 0;
    return strcpy_s(out, capacity, entries[slot].key.c_str()) == 0;
}

void set_frame_available(bool value) { available.store(value, std::memory_order_relaxed); }
bool frame_available() { return available.load(std::memory_order_relaxed); }

extern "C" __declspec(dllexport) int akvr_hud_attachment_frame_available() { return frame_available() && any_routes(); }

extern "C" __declspec(dllexport) int akvr_hud_attachment_bones_requested() {
    return bones_requested.load(std::memory_order_relaxed) ? 1 : 0;
}

extern "C" __declspec(dllexport) void akvr_hud_attachment_publish_rig(const RigPose* pose) {
    std::lock_guard lock(rig_lock);
    latest_rig = pose ? *pose : RigPose{};
    rig_time = GetTickCount64();
    if (!latest_rig.mask) rig_history = {};
}

std::atomic<RigSampler> rig_sampler{nullptr};

std::atomic<int> gadget_hand_side{1}; // 0 = left, 1 = right (default)
void set_equipped_gadget_hand(int hand) {
    gadget_hand_side.store(hand == 0 ? 0 : 1, std::memory_order_relaxed);
}
int equipped_gadget_hand() {
    return gadget_hand_side.load(std::memory_order_relaxed);
}
void set_batmobile_raycast_live(bool live) {
    raycast_live.store(live, std::memory_order_relaxed);
}
bool batmobile_raycast_live() {
    return raycast_live.load(std::memory_order_relaxed);
}
bool batmobile_raycast_claimed() {
    return raycast_claimed.load(std::memory_order_relaxed);
}
BatmobileRaycastOffset batmobile_raycast_offset() {
    std::lock_guard lock(state_lock);
    return raycast_offset;
}
void set_batmobile_raycast_offset(const BatmobileRaycastOffset& offset) {
    std::lock_guard lock(state_lock);
    raycast_offset = offset;
}
bool batmobile_raycast_panel() {
    std::lock_guard lock(state_lock);
    return draw_raycast_offset_controls_locked();
}

VisorFrameSettings visor_frame() {
    std::lock_guard lock(state_lock);
    return visor_settings;
}
void set_visor_frame(const VisorFrameSettings& settings) {
    std::lock_guard lock(state_lock);
    visor_settings = settings;
}
bool visor_frame_editing() {
    return visor_panel_open.load(std::memory_order_relaxed);
}
bool visor_frame_panel() {
    std::lock_guard lock(state_lock);
    bool changed = false;
    ImGui::PushID("visor_hud_frame");
    const bool open = ImGui::TreeNodeEx("Visor HUD Frame (Arkham Shadow)", ImGuiTreeNodeFlags_Framed);
    visor_panel_open.store(open, std::memory_order_relaxed);
    if (open) {
        changed |= ImGui::Checkbox("Enable Visor Frame (Headset-attached)", &visor_settings.enabled);
        if (visor_settings.enabled) {
            static constexpr const char* kVariants[] = { "Default (Clean)", "Dim / Stealth", "Alert / Damage" };
            changed |= ImGui::Combo("Style Variant", &visor_settings.variant, kVariants, 3);
            ImGui::SeparatorText("Position & Depth (cm)");
            changed |= ImGui::SliderFloat("Horizontal (X)", &visor_settings.position[0], -40.0f, 40.0f, "%.1f cm");
            changed |= ImGui::SliderFloat("Vertical (Y)",   &visor_settings.position[1], -40.0f, 40.0f, "%.1f cm");
            changed |= ImGui::SliderFloat("Depth (Z)",      &visor_settings.position[2],  25.0f, 150.0f, "%.1f cm");
            ImGui::SeparatorText("Orientation (deg)");
            changed |= ImGui::SliderFloat("Pitch", &visor_settings.rotation[0], -45.0f, 45.0f, "%.1f deg");
            changed |= ImGui::SliderFloat("Yaw",   &visor_settings.rotation[1], -45.0f, 45.0f, "%.1f deg");
            changed |= ImGui::SliderFloat("Roll",  &visor_settings.rotation[2], -45.0f, 45.0f, "%.1f deg");
            ImGui::SeparatorText("Scale & Shape");
            changed |= ImGui::SliderFloat("Scale",       &visor_settings.scale,       0.30f, 2.50f, "%.2fx");
            changed |= ImGui::SliderFloat("Width Scale", &visor_settings.width_scale, 0.50f, 1.80f, "%.2fx");
            changed |= ImGui::SliderFloat("Curvature",   &visor_settings.curvature,   0.00f, 1.00f, "%.2f");
            ImGui::SeparatorText("Appearance");
            changed |= ImGui::SliderFloat("Opacity",        &visor_settings.opacity,   0.05f, 1.00f, "%.2f");
            changed |= ImGui::SliderFloat("Glow",           &visor_settings.glow,      0.00f, 2.00f, "%.2f");
            changed |= ImGui::SliderFloat("Line Thickness", &visor_settings.thickness, 0.50f, 2.00f, "%.2fx");
            changed |= ImGui::Checkbox("Center Plateau Accents (L3)", &visor_settings.accents);
            changed |= ImGui::Checkbox("Show in Menus", &visor_settings.show_in_menus);
            if (ImGui::Button("Reset Visor Defaults")) {
                visor_settings = VisorFrameSettings{};
                changed = true;
            }
        }
        ImGui::TreePop();
    }
    ImGui::PopID();
    return changed;
}

void set_rig_sampler(RigSampler sampler) {
    rig_sampler.store(sampler, std::memory_order_relaxed);
}

void latch_rig(uint64_t stamp) {
    if (!stamp || !bones_requested.load(std::memory_order_relaxed)) return;
    RigPose sampled{};
    const auto sampler = rig_sampler.load(std::memory_order_relaxed);
    const bool have_live = sampler && sampler(sampled) && sampled.mask != 0;
    std::lock_guard lock(rig_lock);
    if (have_live) {
        rig_history[stamp % rig_history.size()] = {stamp, sampled};
        latest_rig = sampled;
        rig_time = GetTickCount64();
    } else {
        rig_history[stamp % rig_history.size()] = {stamp, GetTickCount64() - rig_time <= 350 ? latest_rig : RigPose{}};
    }
}

extern "C" __declspec(dllexport) void akvr_hud_attachment_latch_rig(uint64_t stamp) { latch_rig(stamp); }

bool read_rig(uint64_t stamp, RigPose& output) {
    std::lock_guard lock(rig_lock);
    // Prefer the exact frame's post-UpdateSkelPose bones latched at hk_RCtor(stamp).
    if (stamp) {
        const auto& record = rig_history[stamp % rig_history.size()];
        if (record.stamp == stamp && record.pose.mask) {
            output = record.pose;
            return true;
        }
    }
    if (latest_rig.mask && GetTickCount64() - rig_time <= 350) {
        output = latest_rig;
        return true;
    }
    return false;
}

} // namespace hud_attachments
