// AKVR - the game's DirectInput MOUSE is still while the VR panel is open (PANELMOUSE, ported from Batman City
// 2026-10-13, JJ: "Arkham City's mouse works now in the overlay, port it to ... Arkham Knight"). The game reads the mouse
// through DirectInput, so moving it over the open panel also turned the camera. While the panel or VR gameplay owns input, a mouse read
// returns no movement and no buttons and buffered mouse events are dropped; keyboards and pads are never touched (the
// pad has its own block in gamepad.cpp). The panel itself reads the cursor and the buttons through the window.
#include "mouse_block.h"
#include "desktop_mirror.h"
#include "mouse_input_policy.h"

#define DIRECTINPUT_VERSION 0x0800
#include <windows.h>
#include <dinput.h>
#include <MinHook.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>

#pragma comment(lib, "dxguid.lib")

void akvr_early_note(const char* s); // earlyres.cpp: one line into the startup transcript

namespace {
void note(const char* fmt, ...) {
    char b[192];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(b, sizeof(b), fmt, ap);
    va_end(ap);
    akvr_early_note(b);
}
} // namespace

namespace {

using GetDeviceStateFn = HRESULT(STDMETHODCALLTYPE*)(IDirectInputDevice8W*, DWORD, LPVOID);
using GetDeviceDataFn = HRESULT(STDMETHODCALLTYPE*)(IDirectInputDevice8W*, DWORD, LPDIDEVICEOBJECTDATA, LPDWORD, DWORD);
GetDeviceStateFn g_stateOrig = nullptr;
GetDeviceDataFn g_dataOrig = nullptr;
bool (*g_blocked)() = nullptr;

using akvr::desktop::InputDevice;
struct Dev { void* ptr = nullptr; InputDevice type = InputDevice::Other; };
Dev g_devs[16];
std::mutex g_mutex;
std::atomic<unsigned> g_blockedReads{0};
std::atomic<unsigned> g_windowReads{0},g_rawReads{0};

InputDevice device_type(void* dev) {
    std::lock_guard<std::mutex> lk(g_mutex);
    for (Dev& d : g_devs)
        if (d.ptr == dev) return d.type;
    for (Dev& d : g_devs) {
        if (d.ptr) continue;
        d.ptr = dev;
        DIDEVCAPS caps{};
        caps.dwSize = sizeof(caps);
        if (SUCCEEDED(static_cast<IDirectInputDevice8W*>(dev)->GetCapabilities(&caps))) {
            const DWORD type = GET_DIDEVICE_TYPE(caps.dwDevType);
            if (type == DI8DEVTYPE_MOUSE) d.type = InputDevice::Mouse;
            if (type == DI8DEVTYPE_KEYBOARD) d.type = InputDevice::Keyboard;
        }
        if (d.type == InputDevice::Mouse) note("PANELMOUSE: DirectInput mouse detected");
        return d.type;
    }
    return InputDevice::Other;
}

HRESULT STDMETHODCALLTYPE state_detour(IDirectInputDevice8W* self, DWORD cb, LPVOID data) {
    const HRESULT hr = g_stateOrig(self, cb, data);
    const InputDevice device = device_type(self);
    const bool blocked = device == InputDevice::Mouse && g_blocked && g_blocked();
    if (blocked && g_blockedReads.fetch_add(1, std::memory_order_relaxed)==0)
        note("VRMOUSE: first DirectInput mouse read suppressed");
    return akvr::desktop::input_state(device, cb, data, hr, blocked);
}

HRESULT STDMETHODCALLTYPE data_detour(IDirectInputDevice8W* self, DWORD cbObj, LPDIDEVICEOBJECTDATA rg, LPDWORD inOut,
                                      DWORD flags) {
    const DWORD capacity = inOut ? *inOut : 0;
    const InputDevice device = device_type(self);
    const bool blocked = device == InputDevice::Mouse && g_blocked && g_blocked();
    // Drain even a PEEK/query read while blocked so movement cannot replay on
    // entering a menu. Other devices retain the original call and flags.
    DWORD discard=INFINITE;
    const HRESULT hr = blocked ? g_dataOrig(self,cbObj,nullptr,&discard,0)
                               : g_dataOrig(self,cbObj,rg,inOut,flags);
    if (blocked)
        g_blockedReads.fetch_add(1, std::memory_order_relaxed);
    return akvr::desktop::input_data(device, cbObj, rg, inOut, capacity, flags, hr, blocked);
}

} // namespace

void akvr_mouse_block_install(bool (*blocked)()) {
    static bool s_done = false;
    if (s_done) return;
    s_done = true;
    g_blocked = blocked;
    // The SYSTEM dinput8 (this DLL may itself be the dinput8 proxy): a throwaway keyboard device yields the shared
    // device implementation (vtable slot 9 = GetDeviceState, 10 = GetDeviceData).
    wchar_t path[MAX_PATH];
    GetSystemDirectoryW(path, MAX_PATH);
    wcscat_s(path, L"\\dinput8.dll");
    HMODULE di8 = LoadLibraryW(path);
    using CreateFn = HRESULT(WINAPI*)(HINSTANCE, DWORD, REFIID, LPVOID*, LPUNKNOWN);
    auto create = di8 ? reinterpret_cast<CreateFn>(GetProcAddress(di8, "DirectInput8Create")) : nullptr;
    IDirectInput8W* di = nullptr;
    IDirectInputDevice8W* dev = nullptr;
    if (!create || FAILED(create(GetModuleHandleW(nullptr), DIRECTINPUT_VERSION, IID_IDirectInput8W,
                                 reinterpret_cast<void**>(&di), nullptr)) || !di ||
        FAILED(di->CreateDevice(GUID_SysKeyboard, &dev, nullptr)) || !dev) {
        if (di) di->Release();
        note("PANELMOUSE: DirectInput not reachable - the game's mouse is not blocked under the panel");
        return;
    }
    void** vt = *reinterpret_cast<void***>(dev);
    MH_Initialize(); // idempotent
    int hooked = 0;
    for (int i = 0; i < 2; ++i) {
        void* target = vt[9 + i];
        void* detour = i == 0 ? reinterpret_cast<void*>(&state_detour) : reinterpret_cast<void*>(&data_detour);
        void** orig = i == 0 ? reinterpret_cast<void**>(&g_stateOrig) : reinterpret_cast<void**>(&g_dataOrig);
        if (MH_CreateHook(target, detour, orig) == MH_OK && MH_EnableHook(target) == MH_OK) ++hooked;
    }
    dev->Release();
    di->Release();
    note("PANELMOUSE: DirectInput mouse block armed (%d of 2 hooks)", hooked);
}

unsigned akvr_mouse_block_reads() { return g_blockedReads.load(std::memory_order_relaxed); }

bool akvr_mouse_block_window_message(unsigned message,long long parameter) {
    if(!g_blocked || !g_blocked()) return false;
    bool rawMouse=false;
    if(message==WM_INPUT) {
        RAWINPUTHEADER header{}; UINT size=sizeof(header);
        rawMouse=GetRawInputData(reinterpret_cast<HRAWINPUT>(parameter),RID_HEADER,&header,&size,sizeof(header))==sizeof(header) && header.dwType==RIM_TYPEMOUSE;
    }
    if(!akvr::mouse::window_input(message,rawMouse)) return false;
    auto& count=rawMouse?g_rawReads:g_windowReads;
    if(count.fetch_add(1,std::memory_order_relaxed)==0)
        note("VRMOUSE: first %s mouse message suppressed",rawMouse?"raw":"window");
    return true;
}

extern "C" __declspec(dllexport) void akvr_mouse_isolation_diagnostics(unsigned* counts) {
    if(!counts) return;
    counts[0]=g_blockedReads.load(); counts[1]=g_windowReads.load(); counts[2]=g_rawReads.load();
}
