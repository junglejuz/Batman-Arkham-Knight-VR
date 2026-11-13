#define DIRECTINPUT_VERSION 0x0800
#include <windows.h>
#include <dinput.h>
#include <cstdio>
#include "../native/src/akvr_module.h"

int main()
{
    // Also exercise the startup API path that UAL patches in an imported host.
    STARTUPINFOW info{};
    GetStartupInfoW(&info);
    auto loader = GetModuleHandleW(L"dinput8.dll");
    if (!loader || !GetProcAddress(loader, "IsUltimateASILoader")) return 1;
    auto payload = GetModuleHandleW(L"dinput8Hooked.dll");
    if (!payload || akvr_module() != payload) return 2;
    auto plugin = GetModuleHandleW(L"asi_fixture.asi");
    auto status = plugin ? reinterpret_cast<int(*)()>(GetProcAddress(plugin, "fixture_status")) : nullptr;
    if (!status || status() != 1) return 3;
    IDirectInput8W* input = nullptr;
    auto hr = DirectInput8Create(GetModuleHandleW(nullptr), DIRECTINPUT_VERSION,
        IID_IDirectInput8W, reinterpret_cast<void**>(&input), nullptr);
    if (FAILED(hr) || !input) return 4;
    input->Release();
    std::puts("PASS: real UAL -> VR proxy -> system DirectInput; ASI saw VR at attach.");
    return 0;
}
