#define NOMINMAX
#include <Windows.h>

#include "world_view_trace.h"
#include "camera.h"

#include <array>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <vector>

namespace {
struct Row {
    uint64_t tick, frame, first, second, third;
    WorldTraceKind kind;
    int eye;
    float values[12];
};

std::array<Row, 32768> rows;
uint64_t cursor = 0;
std::atomic<uint64_t> skipped{0};
SRWLOCK lock = SRWLOCK_INIT;
std::atomic<uint64_t> activeUntil{0};
}

void world_view_trace_observe_gameplay(uint64_t tick)
{
    if (!(akvr_gaze_options() & AKVR_GAZE_TRACE)) return;
    static thread_local uint64_t first = 0, last = 0;
    if (!last || tick < last || tick - last > 200) first = tick;
    last = tick;
    if (tick - first >= 750) activeUntil.store(tick + 200, std::memory_order_relaxed);
}

bool world_view_trace_enabled()
{
    return (akvr_gaze_options() & AKVR_GAZE_TRACE) != 0 &&
        GetTickCount64() < activeUntil.load(std::memory_order_relaxed);
}

void world_view_trace(WorldTraceKind kind, uint64_t frame, int eye,
    uint64_t first, uint64_t second, uint64_t third, const float* values)
{
    if (!world_view_trace_enabled()) return;
    if (!TryAcquireSRWLockExclusive(&lock)) {
        skipped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    auto& row = rows[cursor++ % rows.size()];
    row = {GetTickCount64(), frame, first, second, third, kind, eye, {}};
    if (values) std::memcpy(row.values, values, sizeof(row.values));
    ReleaseSRWLockExclusive(&lock);
}

extern "C" __declspec(dllexport) int akvr_world_trace_enabled_v1()
{
    return world_view_trace_enabled() ? 1 : 0;
}

extern "C" __declspec(dllexport) void akvr_world_trace_event_v1(int kind, uint64_t frame, int eye,
    uint64_t first, uint64_t second, uint64_t third, const float* values)
{
    if (kind < static_cast<int>(WorldTraceKind::sticks) || kind > static_cast<int>(WorldTraceKind::delivered_sticks))
        return;
    world_view_trace(static_cast<WorldTraceKind>(kind), frame ? frame : akvr_camera_finalize_count(),
        eye, first, second, third, values);
}

void world_view_trace_dump(const wchar_t* path)
{
    if (!(akvr_gaze_options() & AKVR_GAZE_TRACE)) return;
    std::vector<Row> copy(rows.size());
    AcquireSRWLockShared(&lock);
    const uint64_t end = cursor;
    const uint64_t begin = end > rows.size() ? end - rows.size() : 0;
    for (auto i = begin; i < end; ++i) copy[static_cast<size_t>(i - begin)] = rows[i % rows.size()];
    ReleaseSRWLockShared(&lock);
    FILE* stream = nullptr;
    if (_wfopen_s(&stream, path, L"w") != 0 || !stream) return;
    fprintf(stream, "# overwritten=%llu, lock_skips=%llu\n", static_cast<unsigned long long>(begin),
        static_cast<unsigned long long>(skipped.load(std::memory_order_relaxed)));
    fputs("# sticks=1 camera=2 cache=3 single_cone=4 grapple_target=5 grapple_cache=6 grapple_hud=7 sprite=8 attack=9 punch=10 delivered_sticks=12\n", stream);
    fputs("# camera: eye xyz, forward xyz, stock pitch yaw roll; cache: tracked xyz/pitch yaw roll, stock xyz/pitch yaw roll, second=write accepted\n", stream);
    fputs("# cone and query cache: original xyz/pitch yaw roll, then effective xyz/pitch yaw roll; target: marker xyz, third=visible; hud: screen x/y/depth\n", stream);
    fputs("# sprite: first=VS hash, second=PS hash when available, v0..v8=orientation matrix, v9=mode, v10=eye forward Z\n", stream);
    fputs("tick_ms,frame,kind,eye,first,second,third,v0,v1,v2,v3,v4,v5,v6,v7,v8,v9,v10,v11\n", stream);
    for (uint64_t i = 0; i < end - begin; ++i) {
        const auto& row = copy[static_cast<size_t>(i)];
        fprintf(stream, "%llu,%llu,%d,%d,%llx,%llx,%llx", static_cast<unsigned long long>(row.tick),
            static_cast<unsigned long long>(row.frame), static_cast<int>(row.kind), row.eye,
            static_cast<unsigned long long>(row.first), static_cast<unsigned long long>(row.second),
            static_cast<unsigned long long>(row.third));
        for (const auto v : row.values) fprintf(stream, ",%.7g", static_cast<double>(v));
        fputc('\n', stream);
    }
    fclose(stream);
}
