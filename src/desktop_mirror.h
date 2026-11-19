#pragma once

#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>

namespace akvr::desktop {
using Foreground = HWND (WINAPI*)();
using HudDraw = void (*)(ID3D11DeviceContext*, ID3D11RenderTargetView*, const D3D11_VIEWPORT&);
using ImportPatch = void* (*)(HMODULE, const char*, const char*, void*);

void install_cursor_hooks(HMODULE executable, ImportPatch patch);
void register_launch_window(HWND window);
void bind(HWND native, Foreground realForeground);
bool native_message(HWND window, UINT message, WPARAM wparam, LPARAM lparam);
bool desktop_focused();
bool mirror_focused();
bool map_panel(float width, float height, float& x, float& y);
bool writing_mirror();

void begin(ID3D11Device* device, bool enabled, bool xrDisplaying, int rate, double nowMs);
bool render(ID3D11Texture2D* source, int eye, HudDraw hud, ID3D11Texture2D* panel);
void capture_flat(IDXGISwapChain* native, bool preferStereo);
void flat_hud(HudDraw hud);
void render_flat(ID3D11Texture2D* panel);
void finish(HRESULT nativeResult, bool xrDisplaying);
bool handed_off();
bool fell_back();

enum class InputDevice { Other, Mouse, Keyboard };
HRESULT input_state(InputDevice device, DWORD bytes, void* data, HRESULT nativeResult, bool blocked);
HRESULT input_data(InputDevice device, DWORD stride, void* data, DWORD* count,
                   DWORD capacity, DWORD flags, HRESULT nativeResult, bool blocked);
}
