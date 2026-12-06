#include "batarang_aim.h"
#include <windows.h>
#include <atomic>

namespace {
std::atomic<uint64_t> holdTick{0};
std::atomic<uint64_t> remoteCameraTick{0};
constexpr uint64_t HoldTimeoutMs = 150;
}

extern "C" __declspec(dllexport) void akvr_batarang_remote_camera(int active)
{
    remoteCameraTick.store(active ? GetTickCount64() : 0);
}

bool akvr_batarang_remote_camera_active()
{
    const auto tick = remoteCameraTick.load();
    const auto now = GetTickCount64();
    return tick && now >= tick && now - tick < 250;
}

extern "C" __declspec(dllexport) int akvr_batarang_aim_api_version() { return 1; }

extern "C" __declspec(dllexport) void akvr_batarang_aim_hold(int hold)
{
    holdTick.store(hold ? GetTickCount64() : 0);
}

bool akvr_batarang_aim_held(uint64_t now)
{
    const auto tick = holdTick.load();
    return tick && now >= tick && now - tick < HoldTimeoutMs;
}
