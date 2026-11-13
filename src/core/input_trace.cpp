#include "input_trace.h"
#include "spsc_queue.h"
#include <windows.h>
#include <atomic>
#include <cerrno>
#include <share.h>

namespace akvr::trace {
namespace {
struct Record { uint32_t generation; uint64_t tick; Frame frame; };
log::SpscQueue<Record, 256> queue;
std::atomic<bool> online{false};
std::atomic<uint32_t> requested{0};
std::atomic<uint32_t> lost{0}, count{0};
std::atomic<int32_t> failure{0};
wchar_t directory[MAX_PATH]{};
uint32_t generation = 0, produced = 0; uint64_t tick = 0; // Present-thread only
FILE* file = nullptr; uint32_t fileGeneration = 0, failedGeneration = 0; // writer only
void close_file() { if (file) { fclose(file); file = nullptr; } }
void fail(uint32_t id) {
    failure.store(errno ? errno : EIO); failedGeneration = id;
    uint32_t expected = id; requested.compare_exchange_strong(expected, 0); close_file();
}
}
void initialize_directory(const wchar_t* path) { wcscpy_s(directory, path); }
void worker_state(bool value) {
    online.store(value, std::memory_order_release);
    if (!value) { requested.store(0); close_file(); }
}
bool enable(bool value) {
    if (!value) { requested.store(0, std::memory_order_release); return true; }
    if (requested.load()) return true;
    if (!online.load(std::memory_order_acquire)) return false;
    if (++generation == 0) ++generation;
    tick = GetTickCount64(); produced = 0; failure.store(0);
    requested.store(generation, std::memory_order_release);
    if (!online.load(std::memory_order_acquire)) { uint32_t expected = generation; requested.compare_exchange_strong(expected, 0); return false; }
    return true;
}
bool enabled() { return requested.load(std::memory_order_acquire) != 0; }
void record(const input::InputSnapshot& snapshot, const XrSpaceLocation& head, bool stage) {
    if (!enabled()) return;
    if (++produced > 10800 || GetTickCount64() - tick >= 120000) { enable(false); return; }
    Record record{generation, tick, encode(snapshot, head, stage)};
    if (!queue.push(record)) lost.fetch_add(1, std::memory_order_relaxed);
}
void drain() {
    Record record{};
    while (queue.pop(record)) {
        if (record.generation == failedGeneration) continue;
        if (!file || fileGeneration != record.generation) {
            close_file();
            wchar_t path[MAX_PATH]{};
            if (_snwprintf_s(path, _TRUNCATE, L"%s\\akvr_input_%lu_%llu_%u.aktrace", directory,
                GetCurrentProcessId(), record.tick, record.generation) < 0) { errno = ENAMETOOLONG; fail(record.generation); continue; }
            file = _wfsopen(path, L"wbx", _SH_DENYWR); fileGeneration = record.generation;
            if (!file || !write_header(file, Source::Runtime)) { fail(record.generation); continue; }
        }
        if (fwrite(&record.frame, sizeof(record.frame), 1, file) != 1) { fail(record.generation); continue; }
        count.fetch_add(1, std::memory_order_relaxed);
    }
    if (file && fflush(file) != 0) fail(fileGeneration);
    if (!enabled()) close_file();
}
uint32_t dropped() { return lost.load(std::memory_order_relaxed); }
uint32_t written() { return count.load(std::memory_order_relaxed); }
int32_t error() { return failure.load(); }
}
