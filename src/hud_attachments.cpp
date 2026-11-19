#include "hud_attachments.h"

#include "imgui.h"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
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
};

std::array<Entry, slot_count> entries;
uint64_t next_identity = 0;
std::mutex state_lock;
std::atomic<bool> available{false};
std::atomic<bool> bones_requested{false};
std::atomic<bool> routes_requested{false};
int selected = -1;
std::string label;
Placement draft;
Placement opened;
bool preview = false;
bool written_during_edit = false;
bool name_dirty = false;

std::mutex rig_lock;
RigPose latest_rig{};
ULONGLONG rig_time = 0;
struct StampedRig { uint64_t stamp; RigPose pose; };
std::array<StampedRig, 32> rig_history{};

int find(std::string_view key, bool create) {
    int free = -1;
    for (int i = 0; i < slot_count; ++i) {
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
    return free;
}

bool conflict(int slot) {
    for (int i = 0; i < slot_count; ++i) {
        if (i != slot && entries[i].saved.anchor != Anchor::Flat && overlaps(entries[i].key, entries[slot].key)) return true;
    }
    return false;
}

void update_bones_requested() {
    bool needed = selected >= 0 && preview && draft.anchor >= Anchor::LeftUpperArm;
    bool routes = selected >= 0;
    for (const auto& entry : entries) {
        needed |= entry.saved.anchor >= Anchor::LeftUpperArm;
        routes |= entry.saved.anchor != Anchor::Flat;
    }
    routes_requested.store(routes, std::memory_order_relaxed);
    bones_requested.store(needed, std::memory_order_relaxed);
}

void compact_unused(int slot) {
    const auto& entry = entries[slot];
    if (entry.saved.anchor == Anchor::Flat && !entry.saved.configured && !entry.name[0]) entries[slot].key.clear();
}

} // namespace

Adjustment defaults(Anchor anchor) {
    Adjustment value;
    if (anchor == Anchor::Headset) value.position[2] = 65.0f;
    if (anchor >= Anchor::LeftUpperArm && anchor < Anchor::Count) value.position[2] = 3.0f;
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
    return !a.empty() && b.substr(0, a.size()) == a && (a.size() == b.size() || b[a.size()] == '.');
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

bool any_routes() { return routes_requested.load(std::memory_order_relaxed); }

void begin(const char* key, const char* name) {
    std::lock_guard lock(state_lock);
    if (selected >= 0) compact_unused(selected);
    selected = find(key, true);
    if (selected < 0) { update_bones_requested(); return; }
    label = name;
    draft = entries[selected].saved;
    opened = draft;
    preview = false;
    written_during_edit = false;
    name_dirty = false;
    update_bones_requested();
}

void cancel() {
    std::lock_guard lock(state_lock);
    if (selected < 0) return;
    compact_unused(selected);
    selected = -1;
    preview = false;
    update_bones_requested();
}

bool close() {
    std::lock_guard lock(state_lock);
    if (selected < 0) return false;
    const bool save_now = preview && (draft.anchor == Anchor::Flat || !conflict(selected));
    if (save_now) entries[selected].saved = draft;
    compact_unused(selected);
    selected = -1;
    preview = false;
    update_bones_requested();
    return save_now || name_dirty;
}

bool panel() {
    std::lock_guard lock(state_lock);
    if (selected < 0) return false;
    ImGui::PushID("hud-attachment");
    ImGui::Separator();
    ImGui::Text("HUD attachment: %s", label.c_str());
    ImGui::TextDisabled("HUD part %s", entries[selected].key.c_str());
    name_dirty |= ImGui::InputTextWithHint("Widget name", "Optional label", entries[selected].name,
        sizeof(entries[selected].name));
    const bool save_name = name_dirty && ImGui::IsItemDeactivatedAfterEdit();
    if (save_name) name_dirty = false;
    int anchor = static_cast<int>(draft.anchor);
    bool save_now = false;
    if (ImGui::Combo("Attach to", &anchor, anchor_names, IM_ARRAYSIZE(anchor_names))) {
        draft.select(static_cast<Anchor>(anchor));
        preview = true;
        save_now = true;
    }
    if (draft.anchor != Anchor::Flat) {
        auto& a = draft.current();
        const float minimum_depth = draft.anchor == Anchor::Headset ? 30.0f : -25.0f;
        const float maximum_depth = draft.anchor == Anchor::Headset ? 200.0f : 50.0f;
        auto adjust = [&](const char* name, float& value, float low, float high, const char* format) {
            preview |= ImGui::SliderFloat(name, &value, low, high, format);
            save_now |= ImGui::IsItemDeactivatedAfterEdit();
        };
        adjust("Right (cm)", a.position[0], -50, 50, "%.1f");
        adjust("Up (cm)", a.position[1], -50, 50, "%.1f");
        adjust(draft.anchor == Anchor::Headset ? "Depth (cm)" : "Out (cm)", a.position[2], minimum_depth, maximum_depth, "%.1f");
        adjust("Pitch", a.rotation[0], -180, 180, "%.0f deg");
        adjust("Yaw", a.rotation[1], -180, 180, "%.0f deg");
        adjust("Roll", a.rotation[2], -180, 180, "%.0f deg");
        adjust("Scale", a.scale, 0.25f, 4.0f, "%.2fx");
        if (ImGui::Button("Reset Adjustments")) { draft.reset(); preview = true; save_now = true; }
    }
    const bool blocked = draft.anchor != Anchor::Flat && conflict(selected);
    const bool incomplete = entries[selected].incomplete.load(std::memory_order_relaxed);
    const bool visible = entries[selected].draws.load(std::memory_order_relaxed) != 0;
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
    if (applied || cancelled) { compact_unused(selected); selected = -1; preview = false; }
    update_bones_requested();
    ImGui::PopID();
    return save_now || save_name || ((applied || cancelled) && name_dirty);
}

void load_line(const char* line) {
    char key[96]{};
    char name[64]{};
    if (sscanf_s(line, "hudpartname=%95[^:]%*1[:]%63[^\r\n]", key, static_cast<unsigned>(sizeof(key)),
        name, static_cast<unsigned>(sizeof(name))) == 2) {
        std::lock_guard lock(state_lock);
        const int slot = find(key, true);
        if (slot >= 0) strcpy_s(entries[slot].name, name);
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
    }
}

int route_keys(RouteKey (&output)[slot_count]) {
    std::lock_guard lock(state_lock);
    int count = 0;
    for (int slot = 0; slot < slot_count; ++slot) {
        const auto& entry = entries[slot];
        if (entry.key.empty() || (entry.saved.anchor == Anchor::Flat && (slot != selected || conflict(slot)))) continue;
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
    if (entry.key.empty() || (!active_selection && entry.saved.anchor == Anchor::Flat)) return false;
    output = {slot, active_selection && preview ? draft : entry.saved, active_selection && !preview, entry.identity};
    return true;
}

void report(int slot, unsigned draws, bool incomplete) {
    if (slot < 0 || slot >= slot_count) return;
    entries[slot].draws.store(draws, std::memory_order_relaxed);
    entries[slot].incomplete.store(incomplete, std::memory_order_relaxed);
}

void allow_detach(int slot, bool allowed) {
    if (slot >= 0 && slot < slot_count) entries[slot].detach.store(allowed, std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) int akvr_hud_attachment_request(int slot) {
    Route active;
    if (!frame_available() || !route(slot, active)) return 0;
    return capture_mode(true, active.placement.anchor, entries[slot].detach.load(std::memory_order_relaxed));
}

extern "C" __declspec(dllexport) int akvr_hud_attachment_key(int slot, char* out, unsigned capacity) {
    if (!out || capacity < 96 || slot < 0 || slot >= slot_count) return 0;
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

void latch_rig(uint64_t stamp) {
    if (!stamp || !bones_requested.load(std::memory_order_relaxed)) return;
    std::lock_guard lock(rig_lock);
    rig_history[stamp % rig_history.size()] = {stamp, GetTickCount64() - rig_time <= 100 ? latest_rig : RigPose{}};
}

extern "C" __declspec(dllexport) void akvr_hud_attachment_latch_rig(uint64_t stamp) { latch_rig(stamp); }

bool read_rig(uint64_t stamp, RigPose& output) {
    if (!stamp) return false;
    std::lock_guard lock(rig_lock);
    const auto& record = rig_history[stamp % rig_history.size()];
    if (record.stamp != stamp || !record.pose.mask) return false;
    output = record.pose;
    return true;
}

} // namespace hud_attachments
