#define DIRECTINPUT_VERSION 0x0800
#include "../src/desktop_mirror.h"
#include "../src/desktop_mirror_geometry.h"
#include "../src/mouse_input_policy.h"

#include <dinput.h>
#include <dwmapi.h>
#include <wrl/client.h>

#include <array>
#include <cstdio>

using namespace akvr::desktop;
using Microsoft::WRL::ComPtr;

void akvr_early_note(const char* message) { std::puts(message); }

namespace {
HWND foreground{};
POINT click{-1, -1};
bool released{};
HWND WINAPI actual_foreground() { return foreground; }

LRESULT CALLBACK game_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (native_message(window, message, wparam, lparam)) return 0;
    if (message == WM_LBUTTONDOWN) click = {LOWORD(lparam), HIWORD(lparam)};
    if (message == WM_KEYUP && wparam == 'W') released = true;
    return DefWindowProcW(window, message, wparam, lparam);
}

void pump()
{
    MSG message{};
    while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&message);
}

BOOL CALLBACK find_mirror(HWND window, LPARAM result)
{
    wchar_t cls[32]{};
    GetClassNameW(window, cls, 32);
    if (lstrcmpW(cls, L"AKVRDesktopMirror") != 0) return TRUE;
    *reinterpret_cast<HWND*>(result) = window;
    return FALSE;
}

bool geometry_and_cadence()
{
    const Rect square = fit(1280, 720, 720, 720);
    const Rect ultrawide = fit(1280, 720, 2560, 1080);
    int x = -1, y = -1;
    if (square.x != 280 || square.w != 720 || ultrawide.y != 90 || ultrawide.h != 540 ||
        map(square, 279, 100, 1440, 1440, x, y) ||
        !map(square, 640, 360, 1440, 1440, x, y) || x != 720 || y != 720 ||
        map({}, 0, 0, 1440, 1440, x, y)) return false;
    Cadence cadence;
    return cadence.tick(0, 30) && !cadence.tick(20, 30) && cadence.tick(34, 30) &&
           cadence.tick(35, 60) && !cadence.tick(50, 60) && cadence.tick(52, 60) &&
           cadence.tick(53, 0) && cadence.tick(53, 0) &&
           cadence.tick(54, 30) && cadence.tick(1000, 30) && !cadence.tick(1001, 30);
}
}

int main()
{
    if (!geometry_and_cadence()) return 1;
    if(!akvr::mouse::isolate_gameplay(true,false,false,false,false) ||
       akvr::mouse::isolate_gameplay(false,false,false,false,false) ||
       akvr::mouse::isolate_gameplay(true,true,false,false,false) ||
       akvr::mouse::isolate_gameplay(true,false,true,false,false) ||
       akvr::mouse::isolate_gameplay(true,false,false,true,false) ||
       akvr::mouse::isolate_gameplay(true,false,false,false,true)) return 17;
    if(!akvr::mouse::window_input(WM_MOUSEMOVE,false) ||
       !akvr::mouse::window_input(WM_RBUTTONDOWN,false) ||
       !akvr::mouse::window_input(WM_MOUSEWHEEL,false) ||
       !akvr::mouse::window_input(WM_INPUT,true) ||
       akvr::mouse::window_input(WM_INPUT,false) ||
       akvr::mouse::window_input(WM_KEYDOWN,false) ||
       akvr::mouse::window_input(WM_SETFOCUS,false)) return 18;
    const HINSTANCE module = GetModuleHandleW(nullptr);
    WNDCLASSW cls{};
    cls.hInstance = module;
    cls.lpfnWndProc = game_proc;
    cls.lpszClassName = L"AKVRMirrorTest";
    if (!RegisterClassW(&cls)) return 2;
    const HWND native = CreateWindowExW(WS_EX_TOOLWINDOW, cls.lpszClassName, L"AKVR mirror fixture",
        WS_OVERLAPPEDWINDOW, 0, 0, 320, 240, nullptr, nullptr, module, nullptr);
    if (!native) return 3;
    SendMessageW(native, WM_SETFOCUS, 0, 0);
    bind(native, actual_foreground);
    ShowWindow(native, SW_SHOWNOACTIVATE);
    pump();
    RECT nativeClient{};
    GetClientRect(native, &nativeClient);

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGISwapChain> chain;
    DXGI_SWAP_CHAIN_DESC swap{};
    swap.BufferDesc.Width = 64;
    swap.BufferDesc.Height = 32;
    swap.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    swap.SampleDesc.Count = 1;
    swap.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    swap.BufferCount = 1;
    swap.OutputWindow = native;
    swap.Windowed = TRUE;
    swap.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;
    if (FAILED(D3D11CreateDeviceAndSwapChain(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0,
        D3D11_SDK_VERSION, &swap, chain.GetAddressOf(), device.GetAddressOf(), nullptr, context.GetAddressOf())))
        return 4;

    begin(device.Get(), true, true, 30, 1.0);
    pump();
    HWND mirror{};
    EnumThreadWindows(GetCurrentThreadId(), find_mirror, reinterpret_cast<LPARAM>(&mirror));
    if (!mirror) return 5;

    const D3D11_TEXTURE2D_DESC desc{128, 64, 1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, {1, 0},
                                   D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE};
    ComPtr<ID3D11Texture2D> eyes;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, eyes.GetAddressOf()))) return 6;
    for (int i = 0; i < 40 && !handed_off(); ++i) {
        begin(device.Get(), true, true, 0, 20.0 * i);
        if (i % 2 == 0) render(eyes.Get(), 0, nullptr, nullptr);
        else {
            capture_flat(chain.Get(), false);
            render_flat(nullptr);
        }
        finish(chain->Present(0, 0), true);
        Sleep(5);
        pump();
    }
    if (!handed_off() || !IsWindowVisible(mirror) || IsWindowVisible(native)) return 7;
    RECT hiddenClient{};
    GetClientRect(native, &hiddenClient);
    const HRESULT hiddenPresent = chain->Present(0, 0);
    std::printf("Native discard Present while hidden: 0x%08lX\n", static_cast<unsigned long>(hiddenPresent));
    if (!EqualRect(&nativeClient, &hiddenClient) || hiddenPresent != S_OK) return 14;
    SetWindowPos(native, nullptr, 0, 0, 0, 0,
                 SWP_SHOWWINDOW | SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    pump();
    if (IsWindowVisible(native) || !IsWindowVisible(mirror)) return 15;
    for (int i = 0; i < 10; ++i) finish(DXGI_STATUS_OCCLUDED, false);
    pump();
    if (fell_back() || !handed_off()) return 16;

    // A square eye inside the 16:9 window must reject a click on the left bar.
    begin(device.Get(), true, true, 0, 1000.0);
    render(eyes.Get(), 0, nullptr, nullptr);
    finish(S_OK, true);
    pump();
    foreground = mirror;
    RECT client{};
    GetClientRect(mirror, &client);
    SendMessageW(mirror, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(5, client.bottom / 2));
    if (click.x != -1) return 8;
    SendMessageW(mirror, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(client.right / 2, client.bottom / 2));
    SendMessageW(mirror, WM_KEYDOWN, 'W', LPARAM(0x00110001));
    std::array<BYTE, 256> keys{};
    if (click.x <= 0 || click.y <= 0 ||
        FAILED(input_state(InputDevice::Keyboard, DWORD(keys.size()), keys.data(), DIERR_NOTACQUIRED, false)) ||
        keys[DIK_W] != 0x80) return 9;
    DIMOUSESTATE2 mouse{};
    if (FAILED(input_state(InputDevice::Mouse, sizeof(mouse), &mouse, DIERR_NOTACQUIRED, false)) ||
        mouse.rgbButtons[0] != 0x80) return 10;
    mouse.lX=100; mouse.lY=-50; mouse.lZ=120;
    if(FAILED(input_state(InputDevice::Mouse,sizeof(mouse),&mouse,DI_OK,true)) ||
       mouse.lX || mouse.lY || mouse.lZ || mouse.rgbButtons[0]) return 19;
    DWORD eventCount=8;
    std::array<DIDEVICEOBJECTDATA,8> events{};
    if(FAILED(input_data(InputDevice::Mouse,sizeof(DIDEVICEOBJECTDATA),events.data(),&eventCount,8,DIGDD_PEEK,DI_OK,true)) || eventCount) return 20;
    // Closing VR gameplay / opening a native menu must not replay held input.
    if(FAILED(input_state(InputDevice::Mouse,sizeof(mouse),&mouse,DI_OK,false)) || mouse.rgbButtons[0]) return 21;
    if(FAILED(input_state(InputDevice::Keyboard,DWORD(keys.size()),keys.data(),DI_OK,false)) || keys[DIK_W]!=0x80) return 22;

    foreground = nullptr;
    SendMessageW(mirror, WM_KILLFOCUS, 0, 0);
    if (!released || FAILED(input_state(InputDevice::Mouse, sizeof(mouse), &mouse, DI_OK, false)) ||
        mouse.rgbButtons[0]) return 11;
    ShowWindow(mirror, SW_SHOWMINNOACTIVE);
    begin(device.Get(), true, true, 0, 1100.0);
    if (render(eyes.Get(), 0, nullptr, nullptr) || !handed_off()) return 12;
    for (int i = 0; i < 8; ++i) finish(DXGI_ERROR_DEVICE_REMOVED, true);
    pump();
    if (handed_off() || !fell_back() || !IsWindowVisible(native) || IsWindowVisible(mirror)) return 13;
    DestroyWindow(native);
    return 0;
}
