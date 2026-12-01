#define NOMINMAX
#define DIRECTINPUT_VERSION 0x0800
#include "desktop_mirror.h"
#include "desktop_mirror_geometry.h"

#include <d3dcompiler.h>
#include <dinput.h>
#include <dwmapi.h>
#include <dxgi1_3.h>
#include <windowsx.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstddef>
#include <cstring>
#include <mutex>
#include <type_traits>

void akvr_early_note(const char*);

namespace akvr::desktop {
namespace {
using Microsoft::WRL::ComPtr;
constexpr UINT controlMessage = WM_APP + 0x4B1;
enum Control { Create = 1, HandOff, Restore, LaunchFocus, Rehide };
constexpr UINT watchdog = 0x4B1;
std::atomic<HWND> gameWindow{}, mirrorWindow{};
std::atomic<HWND> launchWindow{};
std::atomic<Foreground> foreground{};
std::atomic<bool> active{}, requested{}, failed{};
std::atomic<bool> launchFocusAttempted{};
std::atomic<ULONGLONG> healthyAt{};
std::atomic<int> videoWidth{}, videoHeight{};
std::atomic<bool> clipped{};
std::atomic<HWND> captured{};
bool nativeWasVisible = false;         // window thread
bool nativeCloaked = false;            // window thread
bool nativeEverFocused = false;        // window thread
bool launchLostFocus = false;          // window thread

decltype(&::ClipCursor) realClip = ::ClipCursor;
decltype(&::SetCursorPos) realWarp = ::SetCursorPos;
decltype(&::GetCursorPos) realCursor = ::GetCursorPos;
decltype(&::GetCursorInfo) realCursorInfo = ::GetCursorInfo;
decltype(&::GetClipCursor) realGetClip = ::GetClipCursor;
decltype(&::GetKeyState) realKeyState = ::GetKeyState;
decltype(&::SetCapture) realCapture = ::SetCapture;
decltype(&::ReleaseCapture) realRelease = ::ReleaseCapture;
decltype(&::GetCapture) realGetCapture = ::GetCapture;
decltype(&::ShowWindow) realShow = ::ShowWindow;

struct DeviceEvents {
    std::array<DIDEVICEOBJECTDATA, 128> events{};
    size_t size{};
};
struct DesktopInput {
    DIMOUSESTATE2 mouse{};
    std::array<BYTE, 256> keys{};
    DeviceEvents mouseEvents, keyEvents;
    DWORD sequence{};
};
std::mutex inputLock;
DesktopInput input;

HWND actual_foreground()
{
    const auto get = foreground.load();
    return get ? get() : ::GetForegroundWindow();
}

Rect content(HWND window)
{
    RECT client{};
    if (!window || !GetClientRect(window, &client)) return {};
    return fit(client.right, client.bottom, videoWidth.load(), videoHeight.load());
}

void record(DeviceEvents& queue, DWORD offset, DWORD value)
{
    if (queue.size == queue.events.size()) {
        std::move(queue.events.begin() + 1, queue.events.end(), queue.events.begin());
        --queue.size;
    }
    queue.events[queue.size++] = {offset, value, GetTickCount(), ++input.sequence, 0};
}

void release_desktop()
{
    if (clipped.exchange(false)) realClip(nullptr);
    if (const HWND capture = captured.exchange(nullptr); capture && realGetCapture() == capture)
        realRelease();
}

void clear_input(HWND game)
{
    std::array<BYTE, 256> keys;
    DIMOUSESTATE2 mouse;
    {
        std::lock_guard<std::mutex> lock(inputLock);
        keys = input.keys;
        mouse = input.mouse;
        input.keys.fill(0);
        input.mouse = {};
        input.mouseEvents.size = input.keyEvents.size = 0;
    }
    // Let the existing game and ImGui window paths see releases for buttons they saw pressed.
    for (size_t i = 0; i < keys.size(); ++i) {
        if (!keys[i]) continue;
        const UINT scan = UINT(i & 0x7f) | ((i & 0x80) ? 0xe000 : 0);
        const UINT key = MapVirtualKeyW(scan, MAPVK_VSC_TO_VK_EX);
        if (key) SendMessageW(game, WM_KEYUP, key, LPARAM(0xc0000001u | (DWORD(i) << 16)));
    }
    constexpr UINT mouseUp[]{WM_LBUTTONUP, WM_RBUTTONUP, WM_MBUTTONUP, WM_XBUTTONUP, WM_XBUTTONUP};
    for (size_t i = 0; i < std::size(mouseUp); ++i)
        if (mouse.rgbButtons[i]) SendMessageW(game, mouseUp[i], i < 3 ? 0 : MAKEWPARAM(0, i - 2), 0);
    release_desktop();
}

bool to_game_client(HWND mirror, POINT& point)
{
    RECT native{};
    if (!GetClientRect(gameWindow.load(), &native)) return false;
    int x{}, y{};
    if (!map(content(mirror), point.x, point.y, native.right, native.bottom, x, y)) return false;
    point = {x, y};
    return true;
}

POINT to_mirror_screen(POINT point)
{
    HWND game = gameWindow.load();
    HWND mirror = mirrorWindow.load();
    ScreenToClient(game, &point);
    RECT native{};
    const Rect rect = content(mirror);
    if (GetClientRect(game, &native) && native.right > 0 && native.bottom > 0) {
        point.x = rect.x + LONG(int64_t(point.x) * rect.w / native.right);
        point.y = rect.y + LONG(int64_t(point.y) * rect.h / native.bottom);
    }
    ClientToScreen(mirror, &point);
    return point;
}

BOOL WINAPI clip_cursor(const RECT* rect)
{
    if (!gameWindow.load()) {
        const BOOL result = realClip(rect);
        if (result) clipped = rect != nullptr;
        return result;
    }
    if (!rect) {
        if (clipped.exchange(false)) return realClip(nullptr);
        return TRUE;
    }
    if (!desktop_focused()) return TRUE;
    RECT mapped = *rect;
    if (mirror_focused()) {
        const POINT lt = to_mirror_screen({rect->left, rect->top});
        const POINT rb = to_mirror_screen({rect->right, rect->bottom});
        mapped = {lt.x, lt.y, rb.x, rb.y};
    }
    // CLIPONCE 2026-12-01 (CPU trace: the game clips the cursor every frame = one kernel call per frame): the same
    // rectangle is re-applied only every 250 ms (in case Windows or another program released the clip meanwhile).
    static thread_local RECT lastClip{};
    static thread_local ULONGLONG lastClipAt = 0;
    const ULONGLONG now = GetTickCount64();
    if (clipped && EqualRect(&mapped, &lastClip) && now - lastClipAt < 250) return TRUE;
    const BOOL result = realClip(&mapped);
    if (result) {
        clipped = true;
        lastClip = mapped; lastClipAt = now;
        if (!desktop_focused()) release_desktop();
    }
    return result;
}

BOOL WINAPI set_cursor_pos(int x, int y)
{
    if (!gameWindow.load()) return realWarp(x, y);
    if (!desktop_focused()) return TRUE;
    const POINT p = mirror_focused() ? to_mirror_screen({x, y}) : POINT{x, y};
    return realWarp(p.x, p.y);
}

void map_cursor_to_game(POINT& point)
{
    if (!mirror_focused()) return;
    HWND mirror = mirrorWindow.load();
    ScreenToClient(mirror, &point);
    if (!to_game_client(mirror, point)) point = {-1, -1};
    ClientToScreen(gameWindow.load(), &point);
}

BOOL WINAPI get_cursor_pos(POINT* point)
{
    if (!realCursor(point)) return FALSE;
    map_cursor_to_game(*point);
    return TRUE;
}

BOOL WINAPI get_cursor_info(CURSORINFO* info)
{
    if (!realCursorInfo(info)) return FALSE;
    map_cursor_to_game(info->ptScreenPos);
    return TRUE;
}

BOOL WINAPI get_clip_cursor(RECT* rect)
{
    if (!realGetClip(rect)) return FALSE;
    if (!mirror_focused() || !clipped) return TRUE;
    const HWND mirror = mirrorWindow.load(), game = gameWindow.load();
    const Rect image = content(mirror);
    RECT native{};
    if (!image.w || !image.h || !GetClientRect(game, &native)) return TRUE;
    const auto convert = [&](POINT point) {
        ScreenToClient(mirror, &point);
        point.x = LONG(int64_t(point.x - image.x) * native.right / image.w);
        point.y = LONG(int64_t(point.y - image.y) * native.bottom / image.h);
        ClientToScreen(game, &point);
        return point;
    };
    const POINT lt = convert({rect->left, rect->top}), rb = convert({rect->right, rect->bottom});
    *rect = {lt.x, lt.y, rb.x, rb.y};
    return TRUE;
}

HWND WINAPI set_capture(HWND window)
{
    if (window != gameWindow.load()) return realCapture(window);
    if (!desktop_focused()) return nullptr;
    const HWND target = mirror_focused() ? mirrorWindow.load() : window;
    const HWND previous = realCapture(target);
    if (realGetCapture() == target) captured = target;
    return previous == mirrorWindow.load() ? window : previous;
}

BOOL WINAPI release_capture()
{
    if (!desktop_focused()) return TRUE;
    captured = nullptr;
    return realRelease();
}

HWND WINAPI get_capture()
{
    const HWND window = realGetCapture();
    return window && window == mirrorWindow.load() ? gameWindow.load() : window;
}

SHORT WINAPI get_key_state(int key)
{
    return !gameWindow.load() || desktop_focused() ? realKeyState(key) : 0;
}

void activate(HWND window)
{
    if (actual_foreground() == window) return;
    SetForegroundWindow(window);
    if (actual_foreground() != window) {
        FLASHWINFO flash{sizeof(flash), window, FLASHW_TRAY, 3, 0};
        FlashWindowEx(&flash);
        akvr_early_note("desktop mirror: Windows denied foreground activation");
    }
}

void try_launch_focus(HWND window)
{
    if (!IsWindowVisible(window) || IsIconic(window) || launchFocusAttempted.exchange(true)) return;
    activate(window);
}

BOOL WINAPI show_window(HWND window, int command)
{
    const BOOL result = realShow(window, command);
    if (command != SW_HIDE && window && window == launchWindow.load()) try_launch_focus(window);
    return result;
}

void restore_native(HWND game, bool focus)
{
    const HWND mirror = mirrorWindow.load();
    active = false;
    clear_input(game);
    if (mirror) ShowWindow(mirror, SW_HIDE);
    if (nativeCloaked) {
        const BOOL cloak = FALSE;
        DwmSetWindowAttribute(game, DWMWA_CLOAK, &cloak, sizeof(cloak));
    }
    if (nativeWasVisible && !IsWindowVisible(game)) ShowWindow(game, SW_SHOWNOACTIVATE);
    nativeCloaked = false;
    nativeWasVisible = false;
    if (focus && IsWindowVisible(game)) activate(game);
}

bool key_message(UINT message)
{
    return message == WM_KEYDOWN || message == WM_KEYUP || message == WM_CHAR ||
           message == WM_SYSKEYDOWN || message == WM_SYSKEYUP || message == WM_SYSCHAR;
}

bool system_shortcut(UINT message, WPARAM key)
{
    return message == WM_SYSKEYDOWN &&
           (key == VK_F4 || key == VK_TAB || key == VK_ESCAPE || key == VK_SPACE);
}

void track_key(UINT message, LPARAM lparam, bool buffered)
{
    if (message == WM_CHAR || message == WM_SYSCHAR) return;
    const BYTE scan = BYTE((lparam >> 16) & 0x7f) | ((lparam & (1L << 24)) ? 0x80 : 0);
    const BYTE value = message == WM_KEYUP || message == WM_SYSKEYUP ? 0 : 0x80;
    if (!scan) return;
    std::lock_guard<std::mutex> lock(inputLock);
    if (input.keys[scan] != value) {
        input.keys[scan] = value;
        if (buffered) record(input.keyEvents, scan, value);
    }
}

void raw_mouse(HRAWINPUT handle)
{
    RAWINPUT raw{};
    UINT size = sizeof(raw);
    if (GetRawInputData(handle, RID_INPUT, &raw, &size, sizeof(RAWINPUTHEADER)) == UINT(-1) ||
        raw.header.dwType != RIM_TYPEMOUSE || (raw.data.mouse.usFlags & MOUSE_MOVE_ABSOLUTE)) return;

    std::lock_guard<std::mutex> lock(inputLock);
    if (raw.data.mouse.lLastX) {
        input.mouse.lX += raw.data.mouse.lLastX;
        record(input.mouseEvents, DIMOFS_X, DWORD(raw.data.mouse.lLastX));
    }
    if (raw.data.mouse.lLastY) {
        input.mouse.lY += raw.data.mouse.lLastY;
        record(input.mouseEvents, DIMOFS_Y, DWORD(raw.data.mouse.lLastY));
    }
}

bool route_mouse(HWND mirror, HWND game, UINT message, WPARAM wparam, LPARAM lparam)
{
    POINT p{GET_X_LPARAM(lparam), GET_Y_LPARAM(lparam)};
    const bool wheel = message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL;
    if (wheel) ScreenToClient(mirror, &p);
    const bool inside = to_game_client(mirror, p);
    const int button = (message >= WM_LBUTTONDOWN && message <= WM_LBUTTONDBLCLK) ? 0 :
                       (message >= WM_RBUTTONDOWN && message <= WM_RBUTTONDBLCLK) ? 1 :
                       (message >= WM_MBUTTONDOWN && message <= WM_MBUTTONDBLCLK) ? 2 :
                       (message >= WM_XBUTTONDOWN && message <= WM_XBUTTONDBLCLK) ?
                           (GET_XBUTTON_WPARAM(wparam) == XBUTTON1 ? 3 : 4) : -1;
    const bool release = message == WM_LBUTTONUP || message == WM_RBUTTONUP ||
                         message == WM_MBUTTONUP || message == WM_XBUTTONUP;
    {
        std::lock_guard<std::mutex> lock(inputLock);
        if (button >= 0) {
            BYTE& held = input.mouse.rgbButtons[button];
            if (release ? !held : !inside) return false;
            held = release ? 0 : 0x80;
            record(input.mouseEvents, DIMOFS_BUTTON0 + button, held);
        } else if (!inside) return false;
        else if (message == WM_MOUSEWHEEL) {
            const int delta = GET_WHEEL_DELTA_WPARAM(wparam);
            input.mouse.lZ += delta;
            record(input.mouseEvents, DIMOFS_Z, DWORD(delta));
        }
    }
    if (!inside) p = {-1, -1};
    if (wheel) ClientToScreen(game, &p);
    SendMessageW(game, message, wparam, MAKELPARAM(p.x, p.y));
    return true;
}

LRESULT CALLBACK mirror_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    const HWND game = gameWindow.load();
    switch (message) {
    case WM_ERASEBKGND: return 1;
    case WM_CLOSE:
        failed = true;
        restore_native(game, actual_foreground() == window);
        return 0;
    case WM_KILLFOCUS:
    case WM_CANCELMODE:
        clear_input(game);
        break;
    case WM_SIZE:
        if (wparam == SIZE_MINIMIZED) clear_input(game);
        break;
    case WM_CAPTURECHANGED:
        if (captured.load() == window) captured = nullptr;
        SendMessageW(game, message, 0, lparam == LPARAM(window) ? LPARAM(game) : lparam);
        break;
    }
    if (mirror_focused()) {
        if (message == WM_INPUT) raw_mouse(reinterpret_cast<HRAWINPUT>(lparam));
        else if (message >= WM_MOUSEFIRST && message <= WM_MOUSELAST) {
            route_mouse(window, game, message, wparam, lparam);
            return 0;
        } else if (key_message(message) && !system_shortcut(message, wparam)) {
            track_key(message, lparam, true);
            SendMessageW(game, message, wparam, lparam);
            return 0;
        }
    }
    return DefWindowProcW(window, message, wparam, lparam);
}

HWND create_window(HWND game)
{
    const HINSTANCE instance = GetModuleHandleW(nullptr);
    const wchar_t* name = L"AKVRDesktopMirror";
    WNDCLASSW cls{};
    cls.hInstance = instance;
    cls.lpszClassName = name;
    cls.style = CS_DBLCLKS;
    cls.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
    cls.lpfnWndProc = mirror_proc;
    if (!RegisterClassW(&cls) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS) return nullptr;
    MONITORINFO monitor{sizeof(monitor)};
    GetMonitorInfoW(MonitorFromWindow(game, MONITOR_DEFAULTTONEAREST), &monitor);
    RECT bounds{0, 0, 1280, 720};
    AdjustWindowRectEx(&bounds, WS_OVERLAPPEDWINDOW, FALSE, WS_EX_APPWINDOW);
    const int w = bounds.right - bounds.left, h = bounds.bottom - bounds.top;
    const RECT area = monitor.rcWork;
    const HWND window = CreateWindowExW(WS_EX_APPWINDOW, name, L"Batman: Arkham Knight VR",
        WS_OVERLAPPEDWINDOW, area.left + std::max(0L, (area.right - area.left - w) / 2),
        area.top + std::max(0L, (area.bottom - area.top - h) / 2), w, h, nullptr, nullptr, instance, nullptr);
    if (window) {
        const RAWINPUTDEVICE mouse{1, 2, 0, window}; // foreground legacy messages plus relative motion
        if (!RegisterRawInputDevices(&mouse, 1, sizeof(mouse))) {
            DestroyWindow(window);
            return nullptr;
        }
    }
    return window;
}

struct CachedSource {
    ComPtr<ID3D11Texture2D> source, copy;
    ComPtr<ID3D11ShaderResourceView> view;
    UINT w{}, h{};
    DXGI_FORMAT format{};
};

struct Graphics {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11DeviceContext> immediate;
    ComPtr<IDXGISwapChain1> swap;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11BlendState> alpha;
    std::array<CachedSource, 3> sources;
    ComPtr<ID3D11Texture2D> flat;
    HudDraw flatHud{};
    HANDLE latency{};
    UINT width{}, height{};
    bool due{}, drew{}, stereo{}, lastStereo{}, wasEnabled{}, flatReady{}, latencyReady{};
    Cadence cadence;
};
Graphics graphics;
thread_local bool inMirror = false;

bool initialize(ID3D11Device* device, HWND window)
{
    auto& g = graphics;
    g.device = device;
    ComPtr<IDXGIDevice> dxgi;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    device->GetImmediateContext(g.immediate.GetAddressOf());
    if (FAILED(device->CreateDeferredContext(0, g.context.GetAddressOf())) ||
        FAILED(g.device.As(&dxgi)) || FAILED(dxgi->GetAdapter(adapter.GetAddressOf())) ||
        FAILED(adapter->GetParent(IID_PPV_ARGS(factory.GetAddressOf())))) return false;

    constexpr char shader[] = R"(
        cbuffer Region : register(b0) { float4 region; }
        Texture2D image : register(t0);
        SamplerState linearSampler : register(s0);
        struct Vertex { float4 pos : SV_Position; float2 uv : TEXCOORD; };
        Vertex vs(uint id : SV_VertexID) {
            Vertex v;
            v.uv = float2((id << 1) & 2, id & 2);
            v.pos = float4(v.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return v;
        }
        float4 ps(Vertex v) : SV_Target {
            return image.Sample(linearSampler, float2(clamp(v.uv.x * region.x + region.y,
                region.z, region.w), v.uv.y));
        }
    )";
    ComPtr<ID3DBlob> vs, ps;
    if (FAILED(D3DCompile(shader, sizeof(shader) - 1, nullptr, nullptr, nullptr, "vs", "vs_4_0", 0, 0,
                          vs.GetAddressOf(), nullptr)) ||
        FAILED(D3DCompile(shader, sizeof(shader) - 1, nullptr, nullptr, nullptr, "ps", "ps_4_0", 0, 0,
                          ps.GetAddressOf(), nullptr)) ||
        FAILED(device->CreateVertexShader(vs->GetBufferPointer(), vs->GetBufferSize(), nullptr, g.vs.GetAddressOf())) ||
        FAILED(device->CreatePixelShader(ps->GetBufferPointer(), ps->GetBufferSize(), nullptr, g.ps.GetAddressOf()))) return false;
    const D3D11_BUFFER_DESC constantDesc{16, D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER};
    D3D11_SAMPLER_DESC sampler{};
    sampler.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
    sampler.MaxLOD = D3D11_FLOAT32_MAX;
    D3D11_BLEND_DESC alpha{};
    alpha.RenderTarget[0] = {TRUE, D3D11_BLEND_ONE, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD,
                             D3D11_BLEND_ONE, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD, D3D11_COLOR_WRITE_ENABLE_ALL};
    if (FAILED(device->CreateBuffer(&constantDesc, nullptr, g.constants.GetAddressOf())) ||
        FAILED(device->CreateSamplerState(&sampler, g.sampler.GetAddressOf())) ||
        FAILED(device->CreateBlendState(&alpha, g.alpha.GetAddressOf()))) return false;

    DXGI_SWAP_CHAIN_DESC1 desc{};
    desc.Width = 1280;
    desc.Height = 720;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.BufferCount = 2;
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
    desc.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    inMirror = true;
    const HRESULT created = factory->CreateSwapChainForHwnd(device, window, &desc, nullptr, nullptr, g.swap.GetAddressOf());
    inMirror = false;
    if (FAILED(created)) return false;
    ComPtr<IDXGISwapChain2> swap2;
    if (FAILED(g.swap.As(&swap2)) || FAILED(swap2->SetMaximumFrameLatency(1))) return false;
    g.latency = swap2->GetFrameLatencyWaitableObject();
    factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
    g.width = desc.Width;
    g.height = desc.Height;
    return true;
}

DXGI_FORMAT view_format(DXGI_FORMAT format)
{
    switch (format) {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: return DXGI_FORMAT_B8G8R8A8_UNORM;
    default: return format;
    }
}

bool blit(ID3D11Texture2D* texture, CachedSource& cache, int eye, Rect rect, bool alpha)
{
    auto& g = graphics;
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    const UINT width = eye < 0 ? desc.Width : desc.Width / 2;
    const UINT left = eye == 1 ? width : 0;
    if (!width || !desc.Height || desc.ArraySize != 1 || desc.SampleDesc.Count != 1) return false;
    const DXGI_FORMAT format = view_format(desc.Format);
    // Native swapchain buffers are only borrowed for this draw. Keep no references that block ResizeBuffers.
    ComPtr<ID3D11ShaderResourceView> direct;
    ID3D11ShaderResourceView* view = nullptr;
    UINT viewWidth = width, viewLeft = 0;
    if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) && (eye >= 0 || alpha) &&
        cache.source.Get() == texture) {
        view = cache.view.Get();
        viewWidth = desc.Width;
        viewLeft = left;
    } else if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) && format != DXGI_FORMAT_UNKNOWN) {
        D3D11_SHADER_RESOURCE_VIEW_DESC sv{};
        sv.Format = format;
        sv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        sv.Texture2D.MipLevels = 1;
        g.device->CreateShaderResourceView(texture, &sv, direct.GetAddressOf());
        view = direct.Get();
        if (view) {
            viewWidth = desc.Width;
            viewLeft = left;
            if (eye >= 0 || alpha) {
                cache = {};
                cache.source = texture;
                cache.view = direct;
            }
        }
    }
    if (!view) {
        if (!cache.copy || cache.w != width || cache.h != desc.Height || cache.format != format) {
            cache = {};
            const D3D11_TEXTURE2D_DESC td{width, desc.Height, 1, 1, format, {1, 0},
                                            D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE};
            if (FAILED(g.device->CreateTexture2D(&td, nullptr, cache.copy.GetAddressOf())) ||
                FAILED(g.device->CreateShaderResourceView(cache.copy.Get(), nullptr, cache.view.GetAddressOf()))) {
                cache = {};
                return false;
            }
            cache.w = width;
            cache.h = desc.Height;
            cache.format = format;
        }
        const D3D11_BOX box{left, 0, 0, left + width, desc.Height, 1};
        g.context->CopySubresourceRegion(cache.copy.Get(), 0, 0, 0, 0, texture, 0, &box);
        view = cache.view.Get();
    }
    auto* c = g.context.Get();
    const float inv = 1.0f / float(viewWidth);
    const float uv[]{width * inv, viewLeft * inv, (viewLeft + 0.5f) * inv, (viewLeft + width - 0.5f) * inv};
    c->UpdateSubresource(g.constants.Get(), 0, nullptr, uv, 0, 0);
    ID3D11RenderTargetView* target = g.target.Get();
    c->OMSetRenderTargets(1, &target, nullptr);
    c->OMSetBlendState(alpha ? g.alpha.Get() : nullptr, nullptr, 0xffffffff);
    c->OMSetDepthStencilState(nullptr, 0);
    c->RSSetState(nullptr);
    const D3D11_VIEWPORT viewport{float(rect.x), float(rect.y), float(rect.w), float(rect.h), 0, 1};
    c->RSSetViewports(1, &viewport);
    c->IASetInputLayout(nullptr);
    c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    c->VSSetShader(g.vs.Get(), nullptr, 0);
    c->PSSetShader(g.ps.Get(), nullptr, 0);
    ID3D11Buffer* constant = g.constants.Get();
    c->PSSetConstantBuffers(0, 1, &constant);
    ID3D11SamplerState* sampler = g.sampler.Get();
    c->PSSetSamplers(0, 1, &sampler);
    c->PSSetShaderResources(0, 1, &view);
    c->Draw(3, 0);
    ID3D11ShaderResourceView* none = nullptr;
    c->PSSetShaderResources(0, 1, &none);
    return true;
}

void fail(const char* why)
{
    if (!failed.exchange(true)) {
        akvr_early_note(why);
        if (const HWND game = gameWindow.load()) PostMessageW(game, controlMessage, Restore, 0);
    }
}
}

void install_cursor_hooks(HMODULE executable, ImportPatch patch)
{
    const auto hook = [=](const char* name, auto detour, auto& original) {
        if (void* old = patch(executable, "USER32.dll", name, reinterpret_cast<void*>(detour)))
            original = reinterpret_cast<std::remove_reference_t<decltype(original)>>(old);
    };
    hook("ClipCursor", clip_cursor, realClip);
    hook("SetCursorPos", set_cursor_pos, realWarp);
    hook("GetCursorPos", get_cursor_pos, realCursor);
    hook("GetCursorInfo", get_cursor_info, realCursorInfo);
    hook("GetClipCursor", get_clip_cursor, realGetClip);
    hook("SetCapture", set_capture, realCapture);
    hook("ReleaseCapture", release_capture, realRelease);
    hook("GetCapture", get_capture, realGetCapture);
    hook("GetKeyState", get_key_state, realKeyState);
    hook("ShowWindow", show_window, realShow);
}

void register_launch_window(HWND window)
{
    if (launchFocusAttempted || GetWindow(window, GW_OWNER)) return;
    wchar_t title[128]{};
    GetWindowTextW(window, title, int(std::size(title)));
    if (!wcsstr(title, L"Arkham Knight")) return;
    launchWindow = window;
    try_launch_focus(window);
}

void bind(HWND game, Foreground realForeground)
{
    foreground = realForeground ? realForeground : ::GetForegroundWindow;
    if (gameWindow.exchange(game) != game) PostMessageW(game, controlMessage, LaunchFocus, 0);
}

bool native_message(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (active && message == WM_WINDOWPOSCHANGING && lparam) {
        auto& position = *reinterpret_cast<WINDOWPOS*>(lparam);
        // Keep the original client area and prevent later game-driven show requests.
        position.flags &= ~SWP_SHOWWINDOW;
    }
    if (active && (message == WM_SHOWWINDOW || message == WM_WINDOWPOSCHANGED) &&
        IsWindowVisible(window))
        PostMessageW(window, controlMessage, Rehide, 0);
    if (message == WM_SETFOCUS || (message == WM_ACTIVATE && LOWORD(wparam) != WA_INACTIVE))
        nativeEverFocused = true;
    if (message == WM_KILLFOCUS || (message == WM_ACTIVATEAPP && !wparam) ||
        (message == WM_SIZE && wparam == SIZE_MINIMIZED)) {
        if (nativeEverFocused && !active) launchLostFocus = true;
        clear_input(window);
    }
    if (!active && key_message(message) && desktop_focused()) track_key(message, lparam, false);
    if (message == WM_TIMER && wparam == watchdog) {
        if (active && GetTickCount64() - healthyAt.load() > 5000) fail("desktop mirror: game Present stalled, restoring native window");
        else if (active && IsWindowVisible(window)) ShowWindow(window, SW_HIDE);
        return true;
    }
    if (message == WM_DESTROY) {
        KillTimer(window, watchdog);
        active = false;
        release_desktop();
        if (HWND mirror = mirrorWindow.exchange(nullptr)) DestroyWindow(mirror);
    }
    if (message != controlMessage) return false;
    switch (wparam) {
    case LaunchFocus:
        if (!launchLostFocus && !nativeEverFocused) try_launch_focus(window);
        break;
    case Create:
        if (!mirrorWindow.load() && requested && !failed) {
            mirrorWindow = create_window(window);
            if (!mirrorWindow.load()) fail("desktop mirror: window or raw input initialization failed");
        }
        break;
    case HandOff:
        if (const HWND mirror = mirrorWindow.load(); mirror && requested && !failed && !active) {
            const bool focus = actual_foreground() == window;
            nativeWasVisible = IsWindowVisible(window);
            active = true;
            ShowWindow(mirror, SW_SHOWNOACTIVATE);
            if (focus) activate(mirror);
            // Cloaking also covers the interval before Windows processes the hide.
            // Hide explicitly to remove the native surface from the desktop and taskbar.
            const BOOL cloak = TRUE;
            nativeCloaked = SUCCEEDED(DwmSetWindowAttribute(window, DWMWA_CLOAK, &cloak, sizeof(cloak)));
            ShowWindow(window, SW_HIDE);
            healthyAt = GetTickCount64();
            SetTimer(window, watchdog, 1000, nullptr);
            akvr_early_note("desktop mirror: native desktop window hidden at handoff");
        }
        break;
    case Restore:
        restore_native(window, actual_foreground() == mirrorWindow.load());
        KillTimer(window, watchdog);
        break;
    case Rehide:
        if (active && IsWindowVisible(window)) ShowWindow(window, SW_HIDE);
        break;
    }
    return true;
}

bool mirror_focused()
{
    const HWND mirror = mirrorWindow.load();
    return active && mirror && actual_foreground() == mirror && !IsIconic(mirror);
}

bool desktop_focused()
{
    if (mirror_focused()) return true;
    const HWND game = gameWindow.load();
    return game && actual_foreground() == game && !IsIconic(game);
}

bool map_panel(float width, float height, float& x, float& y)
{
    const HWND mirror = mirrorWindow.load();
    POINT p{};
    if (!mirror_focused() || !realCursor(&p) || !ScreenToClient(mirror, &p)) return false;
    const Rect image = content(mirror);
    Rect panel = fit(image.w, image.h, int(width), int(height));
    panel.x += image.x;
    panel.y += image.y;
    int localX{}, localY{};
    if (!map(panel, p.x, p.y, int(width), int(height), localX, localY)) return false;
    x = float(localX);
    y = float(localY);
    return true;
}

bool handed_off() { return active; }
bool fell_back() { return failed; }
bool writing_mirror() { return inMirror; }

void begin(ID3D11Device* device, bool enabled, bool xrDisplaying, int rate, double now)
{
    auto& g = graphics;
    g.drew = g.due = g.stereo = false;
    g.flatReady = false;
    g.flatHud = nullptr;
    const bool want = enabled && xrDisplaying;
    const bool wasRequested = requested.exchange(want);
    if (!enabled && g.wasEnabled) failed = false;
    g.wasEnabled = enabled;
    HWND native = gameWindow.load();
    HWND mirror = mirrorWindow.load();
    if (!want || failed) {
        if (active && (!want || wasRequested)) PostMessageW(native, controlMessage, Restore, 0);
        return;
    }
    if (!native || !device) return;
    if (!mirror) {
        if (!wasRequested) PostMessageW(native, controlMessage, Create, 0);
        return;
    }
    if (IsIconic(mirror) || !g.cadence.tick(now, rate)) return;
    if (!g.swap && !initialize(device, mirror)) {
        g = {};
        fail("desktop mirror: D3D11 initialization failed");
        return;
    }
    if (device != g.device.Get()) {
        if (g.latency) CloseHandle(g.latency);
        g = {};
        fail("desktop mirror: D3D11 device changed");
        return;
    }
    RECT client{};
    if (!GetClientRect(mirror, &client) || client.right <= 0 || client.bottom <= 0) return;
    if (UINT(client.right) != g.width || UINT(client.bottom) != g.height) {
        g.target.Reset();
        inMirror = true;
        const HRESULT hr = g.swap->ResizeBuffers(0, client.right, client.bottom, DXGI_FORMAT_UNKNOWN,
                                                  DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT);
        inMirror = false;
        if (FAILED(hr)) { fail("desktop mirror: ResizeBuffers failed"); return; }
        g.width = client.right;
        g.height = client.bottom;
    }
    if (g.latency && !g.latencyReady) {
        g.latencyReady = WaitForSingleObject(g.latency, 0) == WAIT_OBJECT_0;
        if (!g.latencyReady) return;
    }
    if (!g.target) {
        ComPtr<ID3D11Texture2D> buffer;
        if (FAILED(g.swap->GetBuffer(0, IID_PPV_ARGS(buffer.GetAddressOf()))) ||
            FAILED(device->CreateRenderTargetView(buffer.Get(), nullptr, g.target.GetAddressOf()))) {
            fail("desktop mirror: render target creation failed");
            return;
        }
    }
    g.due = true;
}

bool render(ID3D11Texture2D* source, int eye, HudDraw hud, ID3D11Texture2D* panel)
{
    auto& g = graphics;
    if (!g.due || !source) return false;
    D3D11_TEXTURE2D_DESC desc{};
    source->GetDesc(&desc);
    const UINT width = eye < 0 ? desc.Width : desc.Width / 2;
    const Rect image = fit(g.width, g.height, width, desc.Height);
    if (!image.w || !image.h) return false;
    const float black[]{0, 0, 0, 1};
    g.context->ClearRenderTargetView(g.target.Get(), black);
    const bool drawn = blit(source, g.sources[eye < 0 ? 0 : 1], eye, image, false);
    if (drawn && hud) hud(g.context.Get(), g.target.Get(), {float(image.x), float(image.y), float(image.w), float(image.h), 0, 1});
    if (drawn && panel) {
        D3D11_TEXTURE2D_DESC pd{};
        panel->GetDesc(&pd);
        Rect overlay = fit(image.w, image.h, pd.Width, pd.Height);
        overlay.x += image.x;
        overlay.y += image.y;
        blit(panel, g.sources[2], -1, overlay, true);
    }
    ComPtr<ID3D11CommandList> commands;
    if (FAILED(g.context->FinishCommandList(FALSE, commands.GetAddressOf())) || !drawn)
        return false;
    g.immediate->ExecuteCommandList(commands.Get(), TRUE);
    g.drew = true;
    g.stereo = eye >= 0;
    videoWidth = int(width);
    videoHeight = int(desc.Height);
    return true;
}

void capture_flat(IDXGISwapChain* native, bool preferStereo)
{
    auto& g = graphics;
    if (!g.due || g.drew || (preferStereo && g.lastStereo)) return;
    ComPtr<ID3D11Texture2D> source;
    if (FAILED(native->GetBuffer(0, IID_PPV_ARGS(source.GetAddressOf())))) return;
    D3D11_TEXTURE2D_DESC desc{}, existing{};
    source->GetDesc(&desc);
    if (g.flat) g.flat->GetDesc(&existing);
    if (existing.Width != desc.Width || existing.Height != desc.Height || existing.Format != view_format(desc.Format)) {
        g.flat.Reset();
        const D3D11_TEXTURE2D_DESC copy{desc.Width, desc.Height, 1, 1, view_format(desc.Format),
            {1, 0}, D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE};
        if (FAILED(g.device->CreateTexture2D(&copy, nullptr, g.flat.GetAddressOf()))) return;
    }
    if (desc.SampleDesc.Count > 1)
        g.immediate->ResolveSubresource(g.flat.Get(), 0, source.Get(), 0, view_format(desc.Format));
    else
        g.immediate->CopySubresourceRegion(g.flat.Get(), 0, 0, 0, 0, source.Get(), 0, nullptr);
    g.flatReady = true;
}

void flat_hud(HudDraw hud) { graphics.flatHud = hud; }

void render_flat(ID3D11Texture2D* panel)
{
    auto& g = graphics;
    if (g.flatReady && !g.drew) render(g.flat.Get(), -1, g.flatHud, panel);
}

void finish(HRESULT nativeResult, bool xrDisplaying)
{
    auto& g = graphics;
    if (!requested || failed) return;
    if (g.due) g.lastStereo = g.stereo;
    if (SUCCEEDED(nativeResult) && xrDisplaying) {
        healthyAt = GetTickCount64();
    } else if (active && FAILED(nativeResult)) {
        fail("desktop mirror: native Present failed during handoff");
        return;
    }
    // The native window can report occlusion when hidden. The game still owns its
    // Present status, and an active headset confirms that the source is updating.
    if (!g.drew || !xrDisplaying || FAILED(nativeResult) ||
        (!active && nativeResult != S_OK)) return;
    inMirror = true;
    const DXGI_PRESENT_PARAMETERS parameters{};
    const HRESULT hr = g.swap->Present1(0, DXGI_PRESENT_DO_NOT_WAIT, &parameters);
    inMirror = false;
    if (hr == S_OK) {
        g.latencyReady = false;
        if (!active) PostMessageW(gameWindow.load(), controlMessage, HandOff, 0);
    }
    else if (FAILED(hr) && hr != DXGI_ERROR_WAS_STILL_DRAWING) fail("desktop mirror: mirror Present failed");
}

HRESULT input_state(InputDevice device, DWORD bytes, void* data, HRESULT nativeResult, bool blocked)
{
    if (!data || device == InputDevice::Other) return nativeResult;
    const bool mirror = mirror_focused();
    if (!mirror && desktop_focused() && !blocked) return nativeResult;
    const bool mouse = device == InputDevice::Mouse;
    if (mouse ? bytes != sizeof(DIMOUSESTATE) && bytes != sizeof(DIMOUSESTATE2) : bytes != 256)
        return nativeResult;
    if (!mirror && FAILED(nativeResult)) return nativeResult;
    std::lock_guard<std::mutex> lock(inputLock);
    if (mirror && !blocked) std::memcpy(data, mouse ? static_cast<const void*>(&input.mouse) : input.keys.data(), bytes);
    else std::memset(data, 0, bytes);
    if (mouse && mirror) {
        input.mouse.lX = input.mouse.lY = input.mouse.lZ = 0;
        if(blocked) { input.mouse={}; input.mouseEvents.size=0; }
    }
    return DI_OK;
}

HRESULT input_data(InputDevice device, DWORD stride, void* data, DWORD* count,
                   DWORD capacity, DWORD flags, HRESULT nativeResult, bool blocked)
{
    if (!count || device == InputDevice::Other) return nativeResult;
    const bool mirror = mirror_focused();
    if (!mirror && desktop_focused() && !blocked) return nativeResult;
    if (!mirror && FAILED(nativeResult)) return nativeResult;
    if (stride != sizeof(DIDEVICEOBJECTDATA) && stride != offsetof(DIDEVICEOBJECTDATA, uAppData))
        return nativeResult;
    std::lock_guard<std::mutex> lock(inputLock);
    auto& queue = device == InputDevice::Mouse ? input.mouseEvents : input.keyEvents;
    const DWORD read = mirror && !blocked ? std::min(capacity, DWORD(queue.size)) : 0;
    auto* out = static_cast<BYTE*>(data);
    for (DWORD i = 0; out && i < read; ++i) std::memcpy(out + size_t(stride) * i, &queue.events[i], stride);
    if (mirror && blocked) queue.size = 0;
    else if (mirror && !(flags & DIGDD_PEEK)) {
        std::move(queue.events.begin() + read, queue.events.begin() + queue.size, queue.events.begin());
        queue.size -= read;
    }
    *count = read;
    return DI_OK;
}
}
