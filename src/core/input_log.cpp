#include "input_log.h"
#include "spsc_queue.h"
#include "input_trace.h"
#include <windows.h>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <share.h>

namespace akvr::log {
namespace {
constexpr unsigned Capacity = 256;
struct Record { ULONGLONG tick; int32_t result; char operation[80]; };
SpscQueue<Record, Capacity> records;
std::atomic<unsigned> lost{0};
static_assert(std::atomic<unsigned>::is_always_lock_free, "Render-thread counters must be lock-free");
std::atomic<bool> online{false};
FILE* output = nullptr;
DWORD WINAPI writer(void*) {
    trace::worker_state(true);
    for (;;) {
        Record r{};
        while (records.pop(r)) {
            if (fprintf(output, "%llu %s result=%d\n", r.tick, r.operation, r.result) < 0) {
                trace::worker_state(false); online.store(false, std::memory_order_release); fclose(output); return 0;
            }
        }
        trace::drain();
        if (fflush(output) != 0) {
            trace::worker_state(false); online.store(false, std::memory_order_release); fclose(output); return 0;
        }
        Sleep(100);
    }
}
}
bool start() {
    // Only called by the startup worker; never concurrently.
    static bool attempted = false;
    if (attempted) return online.load(std::memory_order_acquire);
    attempted = true;
    // The injected runtime already lives until process exit. Pin explicitly so
    // this worker can never execute code from an unloaded DLL. No detach joins.
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
        reinterpret_cast<LPCWSTR>(&start), &module)) return false;
    wchar_t path[MAX_PATH]{};
    const DWORD length = GetModuleFileNameW(nullptr, path, MAX_PATH);
    if (!length || length >= MAX_PATH) return false;
    wchar_t* slash = wcsrchr(path, L'\\');
    if (!slash) return false;
    slash[1] = 0;
    if (wcscat_s(path, L"akvr_captures") != 0) return false;
    CreateDirectoryW(path, nullptr);
    trace::initialize_directory(path);
    if (wcscat_s(path, L"\\akvr_input.txt") != 0) return false;
    // Permit diagnostic readers while retaining a single file writer.
    output = _wfsopen(path, L"a", _SH_DENYWR);
    if (!output) return false;
    fprintf(output, "--- controller diagnostics start (uptime_ms, operation, XrResult) ---\n");
    if (fflush(output) != 0) { fclose(output); output = nullptr; return false; }
    online.store(true, std::memory_order_release);
    HANDLE thread = CreateThread(nullptr, 0, writer, nullptr, 0, nullptr);
    if (!thread) { online.store(false, std::memory_order_release); fclose(output); output = nullptr; return false; }
    CloseHandle(thread);
    return true;
}
void event(const char* operation, int32_t result) {
    if (!online.load(std::memory_order_acquire)) return;
    Record r{};
    r.tick = GetTickCount64(); r.result = result;
    strncpy_s(r.operation, operation, _TRUNCATE);
    if (!records.push(r)) lost.fetch_add(1, std::memory_order_relaxed);
}
uint32_t dropped() { return lost.load(std::memory_order_relaxed); }
bool available() { return online.load(std::memory_order_acquire); }
}
