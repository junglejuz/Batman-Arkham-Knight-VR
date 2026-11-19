#include "battle_panel.h"
#include "../../src/core/atomic_snapshot.h"
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <cmath>
#include <mutex>

namespace battle_panel {
namespace {
using Microsoft::WRL::ComPtr;
struct WorldPanel { uint64_t tick; uint32_t width, height; float corners[12]; };
akvr::AtomicSnapshot<WorldPanel> panel;
std::atomic<uint64_t> lastDraw{0}, lastAim{0};
std::mutex feedMutex;
ComPtr<ID3D11ShaderResourceView> feed;
uint64_t feedAt = 0;
UINT feedWidth = 0, feedHeight = 0;

struct Render {
    ComPtr<ID3D11DeviceContext> commands;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11RasterizerState> raster;
    ComPtr<ID3D11RenderTargetView> target;
    ID3D11Texture2D* pair = nullptr;
    ComPtr<ID3D11ShaderResourceView> aim;
    ID3D11Texture2D* aimSource = nullptr;
    float aimAspect = 1;
};
Render render;

bool fresh(uint64_t at, uint64_t age) { return at && GetTickCount64() - at <= age; }

bool prepare(ID3D11DeviceContext* context) {
    ComPtr<ID3D11Device> device;
    context->GetDevice(device.GetAddressOf());
    if (render.device.Get() == device.Get()) return render.commands && render.constants && render.raster;
    render = {};
    render.device = device;
    static constexpr char code[] = R"(
cbuffer Panel : register(b0) { float4 corners[4]; uint aim; float aimScaleY; };
Texture2D feed : register(t0);
Texture2D reticle : register(t1);
SamplerState linearClamp : register(s0);
struct Pin { float4 pos:SV_Position; float2 uv:TEXCOORD; };
Pin vsMain(uint i:SV_VertexID) {
    Pin o;
    o.pos = corners[i];
    o.uv = float2(i & 1, i >> 1);
    return o;
}
float4 psMain(Pin i):SV_Target {
    float3 rgb = feed.Sample(linearClamp, i.uv).rgb;
    if (aim != 0) {
        float2 nativeUv = float2(i.uv.x, .5 + (i.uv.y - .5) * aimScaleY);
        float4 a = reticle.Sample(linearClamp, nativeUv);
        rgb = a.rgb + rgb * (1 - saturate(a.a));
    }
    return float4(rgb,1);
}
)";
    using Compile = decltype(&D3DCompile);
    HMODULE compiler = GetModuleHandleW(L"d3dcompiler_47.dll");
    if (!compiler) compiler = LoadLibraryW(L"d3dcompiler_47.dll");
    auto compile = compiler ? reinterpret_cast<Compile>(GetProcAddress(compiler, "D3DCompile")) : nullptr;
    if (!compile) return false;
    ComPtr<ID3DBlob> vs, ps;
    if (FAILED(compile(code, sizeof(code)-1, nullptr, nullptr, nullptr, "vsMain", "vs_5_0", 0, 0, vs.GetAddressOf(), nullptr)) ||
        FAILED(compile(code, sizeof(code)-1, nullptr, nullptr, nullptr, "psMain", "ps_5_0", 0, 0, ps.GetAddressOf(), nullptr))) return false;
    D3D11_SAMPLER_DESC sampler{};
    sampler.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
    sampler.MaxLOD = D3D11_FLOAT32_MAX;
    const D3D11_BUFFER_DESC cb{80, D3D11_USAGE_DYNAMIC, D3D11_BIND_CONSTANT_BUFFER, D3D11_CPU_ACCESS_WRITE, 0, 0};
    D3D11_RASTERIZER_DESC raster{};
    raster.FillMode = D3D11_FILL_SOLID;
    raster.CullMode = D3D11_CULL_NONE;
    raster.DepthClipEnable = TRUE;
    return SUCCEEDED(device->CreateVertexShader(vs->GetBufferPointer(), vs->GetBufferSize(), nullptr, render.vs.GetAddressOf())) &&
        SUCCEEDED(device->CreatePixelShader(ps->GetBufferPointer(), ps->GetBufferSize(), nullptr, render.ps.GetAddressOf())) &&
        SUCCEEDED(device->CreateSamplerState(&sampler, render.sampler.GetAddressOf())) &&
        SUCCEEDED(device->CreateBuffer(&cb, nullptr, render.constants.GetAddressOf())) &&
        SUCCEEDED(device->CreateRasterizerState(&raster, render.raster.GetAddressOf())) &&
        SUCCEEDED(device->CreateDeferredContext(0, render.commands.GetAddressOf()));
}
}

extern "C" __declspec(dllexport) void akn_battle_panel_world(unsigned width, unsigned height, const float* corners)
{
    WorldPanel p{};
    if (corners && ((width == 960 && height == 540) || (width == 640 && height == 360))) {
        for (unsigned i = 0; i < 12; ++i) {
            if (!std::isfinite(corners[i])) { panel.publish({}); return; }
            p.corners[i] = corners[i];
        }
        p.tick = GetTickCount64();
        p.width = width;
        p.height = height;
    }
    panel.publish(p);
}

extern "C" __declspec(dllexport) int akn_battle_panel_reticle()
{
    WorldPanel p{};
    return panel.read(p) && fresh(p.tick, 100) && fresh(lastAim.load(), 80);
}

bool sample_hud_feed(ID3D11DeviceContext* context)
{
    WorldPanel p{};
    if (!panel.read(p) || !fresh(p.tick, 100)) return false;
    ComPtr<ID3D11ShaderResourceView> srv;
    context->PSGetShaderResources(0, 1, srv.GetAddressOf());
    if (!srv) return false;
    ComPtr<ID3D11Resource> resource;
    srv->GetResource(resource.GetAddressOf());
    ComPtr<ID3D11Texture2D> texture;
    if (!resource || FAILED(resource.As(&texture))) return false;
    D3D11_TEXTURE2D_DESC d{};
    texture->GetDesc(&d);
    if (d.Width != p.width || d.Height != p.height || d.ArraySize != 1 ||
        !(d.BindFlags & D3D11_BIND_RENDER_TARGET)) return false;
    std::lock_guard<std::mutex> lock(feedMutex);
    feed = srv;
    feedAt = GetTickCount64();
    feedWidth = d.Width;
    feedHeight = d.Height;
    return true;
}

extern "C" __declspec(dllexport) int akn_battle_panel_visible()
{
    WorldPanel p{};
    return panel.read(p) && fresh(p.tick, 100) && fresh(lastDraw.load(), 125);
}

bool compose(ID3D11DeviceContext* context, ID3D11Texture2D* pair, int eye,
    const float* view, const float* projection, ID3D11Texture2D* aim, bool aimRouted)
{
    WorldPanel p{};
    if (!pair || !panel.read(p) || !fresh(p.tick, 100)) return false;
    ComPtr<ID3D11ShaderResourceView> texture;
    {
        std::lock_guard<std::mutex> lock(feedMutex);
        if (!fresh(feedAt, 125) || feedWidth != p.width || feedHeight != p.height) return false;
        texture = feed;
    }
    struct Constants { float corners[4][4]; UINT aim; float aimScaleY; UINT padding[2]; } cb{};
    for (unsigned i = 0; i < 4; ++i) {
        const auto* v = p.corners + i * 3;
        float at[4]{};
        for (unsigned j = 0; j < 4; ++j)
            at[j] = v[0]*view[j] + v[1]*view[4+j] + v[2]*view[8+j] + view[12+j];
        for (unsigned j = 0; j < 4; ++j)
            for (unsigned k = 0; k < 4; ++k) cb.corners[i][j] += at[k] * projection[k*4+j];
        if (cb.corners[i][3] <= 1.f || !std::isfinite(cb.corners[i][3])) {
            // Looking away must not make the old HUD copy visible again.
            lastDraw.store(GetTickCount64());
            if (aimRouted) lastAim.store(GetTickCount64());
            return true;
        }
        cb.corners[i][2] = cb.corners[i][3] * .5f;
    }
    if (!prepare(context)) return false;
    if (pair != render.pair) {
        render.target.Reset();
        render.pair = nullptr;
        if (FAILED(render.device->CreateRenderTargetView(pair, nullptr, render.target.GetAddressOf()))) return false;
        render.pair = pair;
    }
    if (aim != render.aimSource) {
        render.aimSource = aim;
        render.aim.Reset();
        if (aim) {
            D3D11_TEXTURE2D_DESC d{};
            aim->GetDesc(&d);
            render.aimAspect = float(d.Width) / float(d.Height);
            D3D11_SHADER_RESOURCE_VIEW_DESC desc{};
            desc.Format = d.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS ? DXGI_FORMAT_R8G8B8A8_UNORM : d.Format;
            desc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            desc.Texture2D.MipLevels = 1;
            render.device->CreateShaderResourceView(aim, &desc, render.aim.GetAddressOf());
        }
    }
    cb.aim = (aimRouted && render.aim) ? 1u : 0u;
    cb.aimScaleY = render.aimAspect * float(p.height) / float(p.width);
    D3D11_TEXTURE2D_DESC desc{};
    pair->GetDesc(&desc);
    auto* cmd = render.commands.Get();
    D3D11_MAPPED_SUBRESOURCE data{};
    if (FAILED(cmd->Map(render.constants.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &data))) return false;
    std::memcpy(data.pData, &cb, sizeof(cb));
    cmd->Unmap(render.constants.Get(), 0);
    const float half = desc.Width * .5f;
    const D3D11_VIEWPORT vp{eye * half, 0, half, float(desc.Height), 0, 1};
    cmd->RSSetViewports(1, &vp);
    cmd->RSSetState(render.raster.Get());
    cmd->OMSetRenderTargets(1, render.target.GetAddressOf(), nullptr);
    cmd->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    cmd->VSSetShader(render.vs.Get(), nullptr, 0);
    cmd->PSSetShader(render.ps.Get(), nullptr, 0);
    cmd->VSSetConstantBuffers(0, 1, render.constants.GetAddressOf());
    cmd->PSSetConstantBuffers(0, 1, render.constants.GetAddressOf());
    ID3D11ShaderResourceView* srvs[]{texture.Get(), cb.aim ? render.aim.Get() : nullptr};
    cmd->PSSetShaderResources(0, 2, srvs);
    cmd->PSSetSamplers(0, 1, render.sampler.GetAddressOf());
    cmd->Draw(4, 0);
    ComPtr<ID3D11CommandList> list;
    if (FAILED(cmd->FinishCommandList(FALSE, list.GetAddressOf()))) return false;
    context->ExecuteCommandList(list.Get(), TRUE);
    const auto now = GetTickCount64();
    lastDraw.store(now);
    if (cb.aim) lastAim.store(now);
    return true;
}
}
