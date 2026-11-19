// Engine-stereo HUD attachment pass. Clip coordinates and the HUD sheet use
// the same render pair and sampling conventions as the gameplay HUD.
namespace attachment_render {
using Microsoft::WRL::ComPtr;
using namespace hud_attachments;

using Bounds = LayoutBounds;
struct CaptureView {
    ComPtr<ID3D11ShaderResourceView> view;
    ComPtr<ID3D11Buffer> staging;
    LayoutReference layout;
    UINT width = 0, height = 0;
    bool waiting = false;
    long restored_sequence = -1;
    uint64_t identity = 0;
};
struct Card {
    ID3D11ShaderResourceView* view = nullptr;
    float data[2][20]{};
    bool highlight = false;
    bool flat = false;
};

CaptureView capture_views[slot_count];
Card cards[slot_count];
ComPtr<ID3D11Device> device;
ComPtr<ID3D11ComputeShader> bounds_shader;
ComPtr<ID3D11Buffer> bounds_buffer;
ComPtr<ID3D11UnorderedAccessView> bounds_uav;
ComPtr<ID3D11PixelShader> card_shader, highlight_shader;
ComPtr<ID3D11BlendState> restore_blend;
ComPtr<ID3DDeviceContextState> render_state;
bool built = false;
ID3D11Texture2D* last_hud = nullptr;
bool had_routes = false;

bool build() {
    if (device.Get() == g_device) return built;
    device = g_device;
    built = false;
    for (auto& view : capture_views) view = {};
    last_hud = nullptr;
    if (!device || !hie_build() || !g_mcVS || !g_mcVCB) return false;

    const auto library = GetModuleHandleW(L"d3dcompiler_47.dll");
    const auto compile = library ? reinterpret_cast<D3DCompileFn>(GetProcAddress(library, "D3DCompile")) : nullptr;
    if (!compile) return false;
    constexpr char bounds_hlsl[] = R"(
        Texture2D<float4> image : register(t0);
        RWBuffer<uint> limits : register(u0);
        groupshared uint l, t, r, b;
        [numthreads(16,16,1)]
        void main(uint3 p: SV_DispatchThreadID, uint member: SV_GroupIndex) {
            if (member == 0) { l = t = 0xffffffffu; r = b = 0; }
            GroupMemoryBarrierWithGroupSync();
            uint w, h;
            image.GetDimensions(w, h);
            if (p.x < w && p.y < h && image.Load(int3(p.xy, 0)).a >= 0.004) {
                InterlockedMin(l, p.x); InterlockedMin(t, p.y);
                InterlockedMax(r, p.x + 1); InterlockedMax(b, p.y + 1);
            }
            GroupMemoryBarrierWithGroupSync();
            if (member == 0 && r > 0) {
                InterlockedMin(limits[0], l); InterlockedMin(limits[1], t);
                InterlockedMax(limits[2], r); InterlockedMax(limits[3], b);
            }
        }
    )";
    constexpr char card_hlsl[] = R"(
        Texture2D<float4> image : register(t0);
        SamplerState samplerState : register(s0);
        float4 card(float4 pos: SV_Position, float2 uv: TEXCOORD0): SV_Target {
            float4 value = image.Sample(samplerState, uv);
            if (all(value == 0.0)) discard;
            return value;
        }
        float4 highlight(float4 pos: SV_Position, float2 uv: TEXCOORD0): SV_Target {
            float4 value = image.Sample(samplerState, uv);
            return float4(float3(1, 0.75, 0.18) * value.a, value.a);
        }
    )";
    ComPtr<ID3DBlob> bytecode;
    auto shader_code = [&](const char* code, size_t length, const char* entry, const char* profile) {
        ComPtr<ID3DBlob> errors;
        const HRESULT result = compile(code, length, "HUD attachments", nullptr, nullptr, entry, profile, 0, 0,
            bytecode.ReleaseAndGetAddressOf(), errors.GetAddressOf());
        if (FAILED(result) && errors) mode_log(static_cast<const char*>(errors->GetBufferPointer()));
        return SUCCEEDED(result) && bytecode;
    };
    if (!shader_code(bounds_hlsl, sizeof(bounds_hlsl) - 1, "main", "cs_5_0") ||
        FAILED(device->CreateComputeShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, bounds_shader.ReleaseAndGetAddressOf())) ||
        !shader_code(card_hlsl, sizeof(card_hlsl) - 1, "card", "ps_5_0") ||
        FAILED(device->CreatePixelShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, card_shader.ReleaseAndGetAddressOf())) ||
        !shader_code(card_hlsl, sizeof(card_hlsl) - 1, "highlight", "ps_5_0") ||
        FAILED(device->CreatePixelShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, highlight_shader.ReleaseAndGetAddressOf()))) return false;

    D3D11_BUFFER_DESC buffer{};
    buffer.ByteWidth = sizeof(Bounds);
    buffer.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
    D3D11_UNORDERED_ACCESS_VIEW_DESC uav{};
    uav.Format = DXGI_FORMAT_R32_UINT;
    uav.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
    uav.Buffer.NumElements = 4;
    ComPtr<ID3D11Device1> device1;
    const auto level = device->GetFeatureLevel();
    D3D11_BLEND_DESC blend{};
    g_hieBS->GetDesc(&blend);
    auto& target = blend.RenderTarget[0];
    target.SrcBlendAlpha = D3D11_BLEND_ONE;
    target.DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    target.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    built = SUCCEEDED(device->CreateBuffer(&buffer, nullptr, bounds_buffer.ReleaseAndGetAddressOf())) &&
        SUCCEEDED(device->CreateUnorderedAccessView(bounds_buffer.Get(), &uav, bounds_uav.ReleaseAndGetAddressOf())) &&
        SUCCEEDED(device->CreateBlendState(&blend, restore_blend.ReleaseAndGetAddressOf())) &&
        SUCCEEDED(device.As(&device1)) &&
        SUCCEEDED(device1->CreateDeviceContextState(0, &level, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device1), nullptr, render_state.ReleaseAndGetAddressOf()));
    return built;
}

bool use_image(CaptureView& view, ID3D11Texture2D* image) {
    if (view.view) {
        ComPtr<ID3D11Resource> resource;
        view.view->GetResource(resource.GetAddressOf());
        if (resource.Get() == image) return true;
    }
    const uint64_t identity = view.identity;
    view = {};
    view.identity = identity;
    D3D11_TEXTURE2D_DESC desc{};
    image->GetDesc(&desc);
    D3D11_SHADER_RESOURCE_VIEW_DESC srv{};
    srv.Format = desc.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS ? DXGI_FORMAT_R8G8B8A8_UNORM : desc.Format;
    srv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    srv.Texture2D.MipLevels = 1;
    D3D11_BUFFER_DESC staging{};
    staging.ByteWidth = sizeof(Bounds);
    staging.Usage = D3D11_USAGE_STAGING;
    staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (FAILED(device->CreateBuffer(&staging, nullptr, view.staging.GetAddressOf())) ||
        FAILED(device->CreateShaderResourceView(image, &srv, view.view.GetAddressOf()))) return false;
    view.width = desc.Width;
    view.height = desc.Height;
    return true;
}

void measure(CaptureView& view) {
    if (view.waiting) {
        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (FAILED(g_ctx->Map(view.staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped))) return;
        view.layout.sample(*static_cast<const Bounds*>(mapped.pData));
        g_ctx->Unmap(view.staging.Get(), 0);
        view.waiting = false;
        if (view.layout.ready()) return;
    }
    const Bounds empty{UINT_MAX, UINT_MAX, 0, 0};
    g_ctx->UpdateSubresource(bounds_buffer.Get(), 0, nullptr, &empty, 0, 0);
    g_ctx->CSSetShader(bounds_shader.Get(), nullptr, 0);
    g_ctx->CSSetShaderResources(0, 1, view.view.GetAddressOf());
    g_ctx->CSSetUnorderedAccessViews(0, 1, bounds_uav.GetAddressOf(), nullptr);
    g_ctx->Dispatch((view.width + 15) / 16, (view.height + 15) / 16, 1);
    ID3D11UnorderedAccessView* no_uav = nullptr;
    ID3D11ShaderResourceView* no_srv = nullptr;
    g_ctx->CSSetUnorderedAccessViews(0, 1, &no_uav, nullptr);
    g_ctx->CSSetShaderResources(0, 1, &no_srv);
    g_ctx->CopyResource(view.staging.Get(), bounds_buffer.Get());
    view.waiting = true;
}

XrQuaternionf adjust_rotation(const Adjustment& adjustment) {
    constexpr float half_radian_per_degree = 0.00872664626f;
    const float pitch = adjustment.rotation[0] * half_radian_per_degree;
    const float yaw = adjustment.rotation[1] * half_radian_per_degree;
    const float roll = adjustment.rotation[2] * half_radian_per_degree;
    return hud_qmul({0, sinf(yaw), 0, cosf(yaw)},
        hud_qmul({sinf(pitch), 0, 0, cosf(pitch)}, {0, 0, sinf(roll), cosf(roll)}));
}

bool project(Card& card, const CaptureView& image, const Placement& placement, const XrPosef& head,
    const RigPose& rig, const float* pair_vp) {
    const auto& bounds = image.layout.bounds;
    if (!image.layout.ready()) return false;
    const float x0 = static_cast<float>(bounds.left > 4 ? bounds.left - 4 : 0) / image.width;
    const float y0 = static_cast<float>(bounds.top > 4 ? bounds.top - 4 : 0) / image.height;
    const float x1 = static_cast<float>((std::min)(bounds.right + 4, image.width)) / image.width;
    const float y1 = static_cast<float>((std::min)(bounds.bottom + 4, image.height)) / image.height;
    const bool hmd = placement.anchor == Anchor::Headset;
    const int bone = static_cast<int>(placement.anchor) - static_cast<int>(Anchor::LeftUpperArm);
    if (!hmd && (bone < 0 || bone >= 6 || !(rig.mask & (1u << bone)) || !pair_vp)) return false;
    const auto& a = placement.current();
    const float units = hmd ? 1.0f : akvr_head_pos_scale();
    const BonePose* source_pose = hmd ? nullptr : &rig.bones[bone];
    const XrVector3f origin = hmd ? head.position : XrVector3f{source_pose->position[0], source_pose->position[1], source_pose->position[2]};
    const XrQuaternionf base = hmd ? head.orientation : XrQuaternionf{source_pose->rotation[0], source_pose->rotation[1], source_pose->rotation[2], source_pose->rotation[3]};
    const float center_u = 0.5f * (x0 + x1), center_v = 0.5f * (y0 + y1);
    const float hmd_ratio = a.position[2] * 0.01f / (std::max)(akvr_geo11_hud_dist(), 0.3f);
    const XrVector3f moved = quat_rotate(base, {
        units * a.position[0] * 0.01f + (hmd ? (center_u - 0.5f) * g_hudLastQ.size.width * hmd_ratio : 0.0f),
        units * a.position[1] * 0.01f + (hmd ? (0.5f - center_v) * g_hudLastQ.size.height * hmd_ratio : 0.0f),
        units * a.position[2] * (hmd ? -0.01f : 0.01f)
    });
    const XrVector3f center{origin.x + moved.x, origin.y + moved.y, origin.z + moved.z};
    const XrQuaternionf orientation = hud_qmul(base, adjust_rotation(a));
    const float w = (hmd ? (x1 - x0) * g_hudLastQ.size.width * 0.65f / (std::max)(akvr_geo11_hud_dist(), 0.3f)
                         : units * 0.11f) * a.scale;
    const float aspect = (x1 - x0) * image.width / ((y1 - y0) * image.height);
    const float h = w / aspect;
    for (int e = 0; e < 2; ++e) {
        XrPosef eye{};
        XrFovf fov{};
        if (hmd) hie_eye_view(e, head, eye, fov);
        for (int i = 0; i < 4; ++i) {
            const XrVector3f offset = quat_rotate(orientation, {(i & 1 ? 0.5f : -0.5f) * w, (i & 2 ? -0.5f : 0.5f) * h, 0});
            const XrVector3f point{center.x + offset.x, center.y + offset.y, center.z + offset.z};
            float* clip = card.data[e] + i * 4;
            if (hmd) {
                const XrVector3f v = quat_rotate(hie_conj(eye.orientation), {point.x - eye.position.x, point.y - eye.position.y, point.z - eye.position.z});
                const float l = tanf(fov.angleLeft), r = tanf(fov.angleRight), u = tanf(fov.angleUp), d = tanf(fov.angleDown);
                clip[0] = (2.0f * v.x + (r + l) * v.z) / (r - l);
                clip[1] = (2.0f * v.y + (u + d) * v.z) / (u - d);
                clip[3] = -v.z;
            } else {
                const float* m = pair_vp + e * 16;
                if (!clip_point(m, point.x, point.y, point.z, clip)) return false;
            }
            if (!(clip[3] > 0.001f) || !std::isfinite(clip[0]) || !std::isfinite(clip[1]) || !std::isfinite(clip[3])) return false;
            clip[2] = 0.5f * clip[3];
        }
        expand_clip_to_sheet(card.data[e], x0, y0, x1, y1);
        card.data[e][16] = card.data[e][17] = 0.0f;
        card.data[e][18] = card.data[e][19] = 1.0f;
    }
    return true;
}

void draw_card(ID3D11ShaderResourceView* view, const float* coords, bool highlight) {
    g_ctx->VSSetShader(g_mcVS, nullptr, 0);
    g_ctx->VSSetConstantBuffers(0, 1, &g_mcVCB);
    g_ctx->PSSetShader(highlight ? highlight_shader.Get() : card_shader.Get(), nullptr, 0);
    g_ctx->PSSetShaderResources(0, 1, &view);
    g_ctx->UpdateSubresource(g_mcVCB, 0, nullptr, coords, 0, 0);
    g_ctx->Draw(4, 0);
}

void draw_eye(int eye, const float* flat) {
    bool any = false;
    for (const auto& card : cards) any |= card.view != nullptr;
    if (!any) return;
    ComPtr<ID3D11VertexShader> old_vs;
    ComPtr<ID3D11PixelShader> old_ps;
    ComPtr<ID3D11ShaderResourceView> old_view;
    ComPtr<ID3D11Buffer> old_buffer;
    g_ctx->VSGetShader(old_vs.GetAddressOf(), nullptr, nullptr);
    g_ctx->PSGetShader(old_ps.GetAddressOf(), nullptr, nullptr);
    g_ctx->PSGetShaderResources(0, 1, old_view.GetAddressOf());
    g_ctx->VSGetConstantBuffers(0, 1, old_buffer.GetAddressOf());
    for (const auto& card : cards) {
        if (!card.view) continue;
        if (card.flat) {
            float coords[20];
            memcpy(coords, flat, 16 * sizeof(float));
            coords[16] = coords[17] = 0;
            coords[18] = coords[19] = 1;
            draw_card(card.view, coords, true);
        } else {
            draw_card(card.view, card.data[eye], card.highlight);
        }
    }
    g_ctx->VSSetShader(old_vs.Get(), nullptr, 0);
    g_ctx->PSSetShader(old_ps.Get(), nullptr, 0);
    g_ctx->PSSetShaderResources(0, 1, old_view.GetAddressOf());
    g_ctx->VSSetConstantBuffers(0, 1, old_buffer.GetAddressOf());
}

bool has_detached_card() {
    for (const auto& card : cards) if (card.view && !card.flat) return true;
    return false;
}

void prepare(bool stereo_gameplay, const XrPosef& head) {
    for (auto& card : cards) card.view = nullptr;
    const bool requested_routes = any_routes();
    if (!requested_routes && !had_routes) { set_frame_available(false); return; }
    had_routes = requested_routes;
    using ReadImage = int (*)(int, long, Image*);
    using ReadPairVp = int (*)(float*);
    static ReadImage read = nullptr;
    static ReadPairVp pair_vp = nullptr;
    if (!read) if (const auto module = GetModuleHandleW(L"XINPUT9_1_0.dll")) {
        read = reinterpret_cast<ReadImage>(GetProcAddress(module, "akn_hud_attachment_image"));
        pair_vp = reinterpret_cast<ReadPairVp>(GetProcAddress(module, "akn_pair_vp"));
    }
    const bool can_build = read && build();
    const bool can_attach = stereo_gameplay && can_build;
    set_frame_available(can_attach);
    if (!can_build) return;
    long sequence = 0;
    auto* sheet = akn_get_hud(&sequence);
    if (!sheet) return;
    if (sheet != last_hud) {
        for (auto& view : capture_views) view = {};
        last_hud = sheet;
    }
    ComPtr<ID3D11DeviceContext1> context;
    if (FAILED(g_ctx->QueryInterface(IID_PPV_ARGS(context.GetAddressOf())))) return;
    ComPtr<ID3DDeviceContextState> previous;
    context->SwapDeviceContextState(render_state.Get(), previous.GetAddressOf());
    // Unbind anything retained by the previous use of the attachment state.
    g_ctx->OMSetRenderTargets(0, nullptr, nullptr);
    RigPose rig{};
    float vp[32]{};
    const bool bones = can_attach && read_rig(akn_get_pair_stamp(), rig) && pair_vp && pair_vp(vp);
    ComPtr<ID3D11RenderTargetView> fallback;
    ID3D11ShaderResourceView* no_srv = nullptr;
    for (int slot = 0; slot < slot_count; ++slot) {
        Route active;
        Image image;
        const bool requested = route(slot, active);
        const bool captured = read(slot, sequence, &image) != 0;
        report(slot, captured ? image.draws : 0, captured && image.incomplete);
        allow_detach(slot, false);
        if (!captured || !image.texture || !image.draws) {
            if (!requested) capture_views[slot] = {};
            continue;
        }
        auto& view = capture_views[slot];
        if (requested && view.identity != active.identity) {
            view = {};
            view.identity = active.identity;
        }
        if (!use_image(view, image.texture)) continue;
        if (can_attach && requested && !image.incomplete && !view.layout.ready()) measure(view);
        auto& card = cards[slot];
        const bool positioned = can_attach && requested && !image.incomplete &&
            active.placement.anchor != Anchor::Flat && project(card, view, active.placement, head, rig, bones ? vp : nullptr);
        allow_detach(slot, positioned);
        if (positioned && image.detached && view.restored_sequence != sequence) {
            card.view = view.view.Get();
            card.highlight = active.highlight;
            card.flat = false;
        } else if (image.detached && view.restored_sequence != sequence) {
            g_ctx->PSSetShaderResources(0, 1, &no_srv);
            if (!fallback) device->CreateRenderTargetView(sheet, nullptr, fallback.GetAddressOf());
            if (!fallback) continue;
            g_ctx->OMSetRenderTargets(1, fallback.GetAddressOf(), nullptr);
            D3D11_VIEWPORT viewport{0, 0, static_cast<float>(view.width), static_cast<float>(view.height), 0, 1};
            g_ctx->RSSetViewports(1, &viewport);
            g_ctx->RSSetState(g_hieRS);
            g_ctx->OMSetDepthStencilState(g_hieDS, 0);
            g_ctx->OMSetBlendState(restore_blend.Get(), nullptr, 0xffffffff);
            g_ctx->PSSetSamplers(0, 1, &g_hieSS);
            g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            constexpr float flat[] = {-1,1,0.5f,1, 1,1,0.5f,1, -1,-1,0.5f,1, 1,-1,0.5f,1, 0,0,1,1};
            draw_card(view.view.Get(), flat, false);
            view.restored_sequence = sequence;
        } else if (can_attach && requested && active.highlight && active.placement.anchor == Anchor::Flat && !image.incomplete) {
            card.view = view.view.Get();
            card.highlight = true;
            card.flat = true;
        }
    }
    g_ctx->PSSetShaderResources(0, 1, &no_srv);
    g_ctx->OMSetRenderTargets(0, nullptr, nullptr);
    context->SwapDeviceContextState(previous.Get(), nullptr);
}

} // namespace attachment_render
