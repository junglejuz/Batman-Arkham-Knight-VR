#pragma once
#include <cstdint>

enum class WorldTraceKind : int {
    sticks = 1, camera = 2, cache = 3, single_cone = 4, grapple_target = 5,
    grapple_cache = 6, grapple_hud = 7, sprite = 8, attack = 9, punch = 10,
    delivered_sticks = 12
};

void world_view_trace_observe_gameplay(uint64_t tick);
bool world_view_trace_enabled();
void world_view_trace(WorldTraceKind kind, uint64_t frame, int eye,
    uint64_t first, uint64_t second, uint64_t third, const float* values);
void world_view_trace_dump(const wchar_t* path);
