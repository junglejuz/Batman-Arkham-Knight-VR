// Engine-stereo HUD attachment pass. Clip coordinates and the HUD sheet use
// the same render pair and sampling conventions as the gameplay HUD.
namespace attachment_render {
using Microsoft::WRL::ComPtr;
using namespace hud_attachments;

using Bounds = LayoutBounds;
// COVERAGE + PIECES: bounds plus a 64x64 occupancy grid of the captured sheet (one uint per row,
// one bit per column). The grid costs one atomic per non-empty row per thread group while measuring
// and lets the wizard say "this selection is N separate pieces", then hand a single piece to an
// attachment while the rest of the capture stays on the flat HUD.
struct LayoutStats {
    Bounds bounds;
    unsigned cells[2 * grid];   // PIECES: two uints per row, 64 columns
    unsigned orange_pixels;
};
static_assert(sizeof(LayoutStats) == (5 + 2 * grid) * sizeof(unsigned), "HUD layout compute readback");
struct CaptureView {
    ComPtr<ID3D11ShaderResourceView> view;
    ComPtr<ID3D11Buffer> staging;
    LayoutReference layout;
    GadgetPromptLayout gadget_prompt;
    CellRow cells[grid]{};
    UINT width = 0, height = 0;
    int clusters = 0;
    bool waiting = false;
    long restored_sequence = -1;
    uint64_t identity = 0;
    uint64_t next_diagnostic_measure = 0;
    long grapple_measure_sequence = -1;
    unsigned grapple_orange_pixels = 0;
};
struct Card {
    ID3D11ShaderResourceView* view = nullptr;
    float data[2][20]{};
    bool highlight = false;
    bool flat = false;
    bool segmented_grapple = false;
    bool detective_label = false;
    float detective_label_uv[2]{};
    bool masked = false;          // PIECES: draw only the attached piece's cells
    CellRow mask[grid]{};         // PIECES: the piece's cells, one bit per grid column
};

CaptureView capture_views[slot_count];
CaptureView tuning_capture;
CaptureView tuning_outline;
CaptureView grapple_tuning_candidate;
unsigned grapple_tuning_score = 0;
uint64_t tuning_capture_id = 0;
Card cards[slot_count];
ComPtr<ID3D11Device> device;
ComPtr<ID3D11ComputeShader> bounds_shader;
ComPtr<ID3D11Buffer> bounds_buffer;
ComPtr<ID3D11UnorderedAccessView> bounds_uav;
ComPtr<ID3D11PixelShader> card_shader, highlight_shader;
ComPtr<ID3D11PixelShader> grapple_card_shader;
ComPtr<ID3D11PixelShader> masked_card_shader, masked_highlight_shader, masked_restore_shader;
ComPtr<ID3D11Buffer> mask_buffer;
ComPtr<ID3D11VertexShader> visor_vs;
ComPtr<ID3D11PixelShader> visor_ps;
ComPtr<ID3D11Buffer> visor_vs_cb, visor_ps_cb;
ComPtr<ID3D11ShaderResourceView> visor_srv;
float visor_tex_aspect = 2048.0f / 216.0f;
struct VisorDraw {
    bool active = false;
    float verts[2][34 * 4]{};
    float params[8]{};
};
VisorDraw visor_draw{};
ComPtr<ID3D11BlendState> restore_blend;
ComPtr<ID3DDeviceContextState> render_state;
bool built = false;
ID3D11Texture2D* last_hud = nullptr;
bool had_routes = false;

void diag_log(const char* fmt, ...) {
    static FILE* f = nullptr;
    static unsigned lines = 0;
    if (lines >= 2000) return;
    if (!f) fopen_s(&f, "akn\\hud_attach_diag.log", "w");
    if (!f) return;
    ++lines;
    SYSTEMTIME st{};
    GetLocalTime(&st);
    fprintf(f, "%02u:%02u:%02u.%03u ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    va_list ap;
    va_start(ap, fmt);
    vfprintf(f, fmt, ap);
    va_end(ap);
    fputc('\n', f);
    fflush(f);
}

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
        groupshared uint l, t, r, b, orange;
        groupshared uint2 row[64];
        [numthreads(16,16,1)]
        void main(uint3 p: SV_DispatchThreadID, uint member: SV_GroupIndex) {
            if (member == 0) { l = t = 0xffffffffu; r = b = orange = 0; }
            if (member < 64) row[member] = uint2(0, 0);
            GroupMemoryBarrierWithGroupSync();
            uint w, h;
            image.GetDimensions(w, h);
            if (p.x < w && p.y < h) {
                float4 px = image.Load(int3(p.xy, 0));
                if (px.r > 0.39 && px.r - px.g > 0.08 && px.g - px.b > 0.028)
                    InterlockedAdd(orange, 1);
                if (max(px.a, max(px.r, max(px.g, px.b))) >= 0.004) {
                    InterlockedMin(l, p.x); InterlockedMin(t, p.y);
                    InterlockedMax(r, p.x + 1); InterlockedMax(b, p.y + 1);
                    uint cx = min(p.x * 64 / w, 63u);
                    uint cy = min(p.y * 64 / h, 63u);
                    if (cx < 32) InterlockedOr(row[cy].x, 1u << cx);
                    else InterlockedOr(row[cy].y, 1u << (cx - 32));
                }
            }
            GroupMemoryBarrierWithGroupSync();
            if (member == 0) {
                if (orange) InterlockedAdd(limits[132], orange);
                if (r > 0) {
                    InterlockedMin(limits[0], l); InterlockedMin(limits[1], t);
                    InterlockedMax(limits[2], r); InterlockedMax(limits[3], b);
                }
                for (uint i = 0; i < 64; ++i) {
                    if (row[i].x) InterlockedOr(limits[4 + 2 * i], row[i].x);
                    if (row[i].y) InterlockedOr(limits[4 + 2 * i + 1], row[i].y);
                }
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
    constexpr char grapple_card_hlsl[] = R"(
        Texture2D<float4> image : register(t0);
        SamplerState samplerState : register(s0);

        float orange_strength(float4 color) {
            return (color.r > 0.39 && color.r - color.g > 0.08 && color.g - color.b > 0.028)
                ? color.r - color.b : 0.0;
        }
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            float2 horizontal = ddx(uv);
            float2 vertical = ddy(uv);
            float4 artwork = image.SampleGrad(samplerState, uv, horizontal, vertical);
            float4 selected = artwork;
            // Preserve narrow orange segments as the bar is reduced onto the eye
            // buffer. Match the source color rather than drawing synthetic fill.
            [unroll] for (int i = -1; i <= 1; ++i) {
                [unroll] for (int j = -1; j <= 1; ++j) {
                    float4 candidate = image.SampleGrad(samplerState,
                        uv + 0.5 * (i * horizontal + j * vertical), horizontal, vertical);
                    if (orange_strength(candidate) > orange_strength(selected)) selected = candidate;
                }
            }
            if (orange_strength(selected) > 0.0) {
                // Keep the original warm color ratio and reinforce the native fill.
                // The texture is premultiplied, so retain any nonzero color with
                // enough alpha to read against the scene behind the HUD.
                float peak = max(selected.r, max(selected.g, selected.b));
                selected.rgb = saturate(selected.rgb * (max(peak, 0.80) / peak));
                selected.a = max(selected.a, max(selected.r, max(selected.g, selected.b)));
                artwork = selected;
            }
            if (all(artwork == 0.0)) discard;
            return artwork;
        }
    )";
    // PIECES: the mask is one bit per occupancy cell, in the same 64x64 grid the bounds pass builds.
    // "card" keeps only the attached piece; "restore" returns every other captured pixel to the
    // flat sheet, so a piece that leaves the sheet does not take its neighbour with it.
    constexpr char masked_hlsl[] = R"(
        Texture2D<float4> image : register(t0);
        SamplerState samplerState : register(s0);
        cbuffer Mask : register(b0) { uint bits[128]; };
        bool hidden(float2 uv) {
            uint2 cell = min((uint2)(uv * 64.0), 63u);
            return (bits[cell.y * 2 + (cell.x >> 5)] >> (cell.x & 31)) & 1u;
        }
        float4 card(float4 pos: SV_Position, float2 uv: TEXCOORD0): SV_Target {
            if (!hidden(uv)) discard;
            float4 value = image.Sample(samplerState, uv);
            if (all(value == 0.0)) discard;
            return value;
        }
        float4 highlight(float4 pos: SV_Position, float2 uv: TEXCOORD0): SV_Target {
            if (!hidden(uv)) discard;
            float4 value = image.Sample(samplerState, uv);
            return float4(float3(1, 0.75, 0.18) * value.a, value.a);
        }
        float4 restore(float4 pos: SV_Position, float2 uv: TEXCOORD0): SV_Target {
            if (hidden(uv)) discard;
            return image.Sample(samplerState, uv);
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
    if (shader_code(grapple_card_hlsl, sizeof(grapple_card_hlsl) - 1, "main", "ps_5_0"))
        device->CreatePixelShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr,
            grapple_card_shader.ReleaseAndGetAddressOf());
    // PIECES: the masked variants share the card/highlight/restore entry points of masked_hlsl.
    const auto masked_shader = [&](const char* entry, ComPtr<ID3D11PixelShader>& target) {
        return shader_code(masked_hlsl, sizeof(masked_hlsl) - 1, entry, "ps_5_0") &&
            SUCCEEDED(device->CreatePixelShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, target.ReleaseAndGetAddressOf()));
    };
    if (!masked_shader("card", masked_card_shader) || !masked_shader("highlight", masked_highlight_shader) ||
        !masked_shader("restore", masked_restore_shader)) return false;

    D3D11_BUFFER_DESC mask_desc{};
    mask_desc.ByteWidth = 2 * grid * sizeof(unsigned);
    mask_desc.Usage = D3D11_USAGE_DEFAULT;
    mask_desc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(device->CreateBuffer(&mask_desc, nullptr, mask_buffer.ReleaseAndGetAddressOf()))) return false;

    // Arkham Shadow-style Top Visor HUD Frame (headset-attached PNG asset loaded via WIC,
    // matching the exact format used by akvr_assets\combat\*.png hit markers).
    constexpr char visor_hlsl[] = R"(
        cbuffer VisorVS : register(b0) { float4 pts[34]; };
        void vs_main(uint id : SV_VertexID, out float4 pos : SV_Position, out float2 uv : TEXCOORD0) {
            pos = pts[id];
            uv = float2((float)(id >> 1) / 16.0, (float)(id & 1));
        }
        Texture2D<float4> visorTex : register(t0);
        SamplerState visorSS : register(s0);
        cbuffer VisorPS : register(b0) {
            float4 params0; // x=opacity, y=glow/brightness, z=thickness(unused for PNG), w=variant (0=clean, 1=dim, 2=alert)
            float4 params1; // x=accents
        };
        float4 ps_main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            float4 tex = visorTex.Sample(visorSS, uv);
            if (tex.a < 0.002) discard;
            // WIC loads GUID_WICPixelFormat32bppPRGBA (premultiplied alpha).
            float3 rgb = tex.rgb;
            float a = tex.a;
            int variant = (int)(params0.w + 0.5);
            if (variant == 1) {
                // Dim / Stealth
                float lum = dot(rgb, float3(0.2126, 0.7152, 0.0722));
                rgb = lerp(rgb, float3(lum * 0.85, lum * 0.96, lum * 1.02), 0.72) * 0.58;
                a *= 0.65;
            } else if (variant == 2) {
                // Alert / Damage
                float lum = max(rgb.r, max(rgb.g, rgb.b));
                rgb = float3(lum * 1.15, lum * 0.18, lum * 0.15);
            }
            float gain = max(params0.y, 0.05);
            float op = saturate(params0.x);
            rgb *= gain * op;
            a = saturate(a * op);
            if (a < 0.002) discard;
            return float4(rgb, a);
        }
    )";
    if (!shader_code(visor_hlsl, sizeof(visor_hlsl) - 1, "vs_main", "vs_5_0") ||
        FAILED(device->CreateVertexShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, visor_vs.ReleaseAndGetAddressOf())) ||
        !shader_code(visor_hlsl, sizeof(visor_hlsl) - 1, "ps_main", "ps_5_0") ||
        FAILED(device->CreatePixelShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, visor_ps.ReleaseAndGetAddressOf()))) return false;
    D3D11_BUFFER_DESC vcb{};
    vcb.ByteWidth = 34 * 4 * sizeof(float);
    vcb.Usage = D3D11_USAGE_DEFAULT;
    vcb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    D3D11_BUFFER_DESC pcb{};
    pcb.ByteWidth = 8 * sizeof(float);
    pcb.Usage = D3D11_USAGE_DEFAULT;
    pcb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(device->CreateBuffer(&vcb, nullptr, visor_vs_cb.ReleaseAndGetAddressOf())) ||
        FAILED(device->CreateBuffer(&pcb, nullptr, visor_ps_cb.ReleaseAndGetAddressOf()))) return false;
    // Load akvr_assets\hud\visor_frame.png via WIC (same pipeline as combat hit markers).
    visor_srv.Reset();
    {
        HMODULE self = nullptr;
        wchar_t modulePath[MAX_PATH]{};
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                               reinterpret_cast<LPCWSTR>(&build), &self) &&
            GetModuleFileNameW(self, modulePath, MAX_PATH)) {
            std::wstring dir(modulePath);
            const auto slash = dir.find_last_of(L"\\/");
            if (slash != std::wstring::npos) dir.resize(slash + 1);
            const std::wstring candidates[] = {
                dir + L"akvr_assets\\hud\\visor_frame.png",
                dir + L"assets\\hud\\visor_frame.png",
            };
            const std::wstring* found = nullptr;
            for (const auto& c : candidates) {
                if (GetFileAttributesW(c.c_str()) != INVALID_FILE_ATTRIBUTES) { found = &c; break; }
            }
            if (found) {
                const HRESULT comHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
                const bool needUninit = SUCCEEDED(comHr);
                {
                    ComPtr<IWICImagingFactory> factory;
                    if (SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory)))) {
                        ComPtr<IWICBitmapDecoder> decoder;
                        ComPtr<IWICBitmapFrameDecode> frame;
                        ComPtr<IWICFormatConverter> converter;
                        UINT w = 0, h = 0;
                        if (SUCCEEDED(factory->CreateDecoderFromFilename(found->c_str(), nullptr, GENERIC_READ,
                                                                         WICDecodeMetadataCacheOnLoad, &decoder)) &&
                            SUCCEEDED(decoder->GetFrame(0, &frame)) &&
                            SUCCEEDED(frame->GetSize(&w, &h)) && w > 0 && h > 0 && w <= 4096 && h <= 2048 &&
                            SUCCEEDED(factory->CreateFormatConverter(&converter)) &&
                            SUCCEEDED(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppPRGBA,
                                                            WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) {
                            std::vector<uint8_t> rgba(static_cast<size_t>(w) * h * 4);
                            if (SUCCEEDED(converter->CopyPixels(nullptr, w * 4, static_cast<UINT>(rgba.size()), rgba.data()))) {
                                D3D11_TEXTURE2D_DESC tdesc{};
                                tdesc.Width = w;
                                tdesc.Height = h;
                                tdesc.MipLevels = tdesc.ArraySize = 1;
                                tdesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
                                tdesc.SampleDesc.Count = 1;
                                tdesc.Usage = D3D11_USAGE_IMMUTABLE;
                                tdesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                                D3D11_SUBRESOURCE_DATA tdata{ rgba.data(), w * 4, 0 };
                                ComPtr<ID3D11Texture2D> tex;
                                if (SUCCEEDED(device->CreateTexture2D(&tdesc, &tdata, tex.GetAddressOf())) &&
                                    SUCCEEDED(device->CreateShaderResourceView(tex.Get(), nullptr, visor_srv.ReleaseAndGetAddressOf()))) {
                                    visor_tex_aspect = static_cast<float>(w) / static_cast<float>(h);
                                }
                            }
                        }
                    }
                }
                if (needUninit) CoUninitialize();
            }
        }
    }

    D3D11_BUFFER_DESC buffer{};
    buffer.ByteWidth = sizeof(LayoutStats);
    buffer.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
    D3D11_UNORDERED_ACCESS_VIEW_DESC uav{};
    uav.Format = DXGI_FORMAT_R32_UINT;
    uav.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
    uav.Buffer.NumElements = sizeof(LayoutStats) / sizeof(unsigned);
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
    D3D11_TEXTURE2D_DESC desc{};
    image->GetDesc(&desc);
    const bool same_size = view.width == desc.Width && view.height == desc.Height && view.layout.ready();
    const uint64_t identity = view.identity;
    const LayoutReference saved_layout = view.layout;
    const GadgetPromptLayout saved_prompt = view.gadget_prompt;
    CellRow saved_cells[grid]{};
    const int saved_clusters = view.clusters;
    if (same_size) memcpy(saved_cells, view.cells, sizeof(saved_cells));
    view = {};
    view.identity = identity;
    D3D11_SHADER_RESOURCE_VIEW_DESC srv{};
    srv.Format = desc.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS ? DXGI_FORMAT_R8G8B8A8_UNORM : desc.Format;
    srv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    srv.Texture2D.MipLevels = 1;
    D3D11_BUFFER_DESC staging{};
    staging.ByteWidth = sizeof(LayoutStats);
    staging.Usage = D3D11_USAGE_STAGING;
    staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (FAILED(device->CreateBuffer(&staging, nullptr, view.staging.GetAddressOf())) ||
        FAILED(device->CreateShaderResourceView(image, &srv, view.view.GetAddressOf()))) return false;
    view.width = desc.Width;
    view.height = desc.Height;
    if (same_size) {
        view.layout = saved_layout;
        view.gadget_prompt = saved_prompt;
        memcpy(view.cells, saved_cells, sizeof(saved_cells));
        view.clusters = saved_clusters;
    }
    return true;
}

bool build_tuning_outline() {
    if (tuning_outline.view) return true;
    constexpr unsigned width = 256, height = 128;
    constexpr Bounds bounds{80, 57, 176, 71};
    uint32_t pixels[height][width]{};
    for (unsigned y = bounds.top; y < bounds.bottom; ++y)
        for (unsigned x = bounds.left; x < bounds.right; ++x) {
            const bool edge = x < bounds.left + 2 || x >= bounds.right - 2 ||
                y < bounds.top + 2 || y >= bounds.bottom - 2;
            if (edge || (x >= 127 && x <= 128)) pixels[y][x] = 0xfff3d26c;
        }
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.Usage = D3D11_USAGE_IMMUTABLE;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA initial{pixels, sizeof(pixels[0]), 0};
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(device->CreateTexture2D(&desc, &initial, texture.GetAddressOf())) ||
        !use_image(tuning_outline, texture.Get())) return false;
    tuning_outline.layout = {bounds, 3};
    return true;
}

bool copy_tuning_frame(CaptureView& destination, const CaptureView& source, ID3D11Texture2D* image) {
    D3D11_TEXTURE2D_DESC desc{};
    image->GetDesc(&desc);
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> copy;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, copy.GetAddressOf())) ||
        !use_image(destination, copy.Get())) return false;
    g_ctx->CopyResource(copy.Get(), image);
    destination.layout = source.layout;
    return true;
}

void clear_tuning_capture(uint64_t next_id = 0) {
    tuning_capture = {};
    grapple_tuning_candidate = {};
    grapple_tuning_score = 0;
    tuning_capture_id = next_id;
}

void measure(CaptureView& view, int slot = -1, bool record_bounds = false, bool track_prompt = false,
    bool transient_bar = false, bool closed_gadget_widget = false, bool track_detective_label = false) {
    if (view.waiting) {
        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (FAILED(g_ctx->Map(view.staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped))) return;
        const auto& stats = *static_cast<const LayoutStats*>(mapped.pData);
        if (view.grapple_measure_sequence >= 0) {
            view.grapple_orange_pixels = stats.orange_pixels;
            diag_log("grapple fill seq=%ld slot=%d orange_pixels=%u",
                view.grapple_measure_sequence, slot, stats.orange_pixels);
            if (grapple_tuning_candidate.view && grapple_tuning_candidate.identity == tuning_capture_id &&
                stats.orange_pixels > grapple_tuning_score) {
                grapple_tuning_score = stats.orange_pixels;
                tuning_capture = std::move(grapple_tuning_candidate);
            }
            grapple_tuning_candidate = {};
            view.grapple_measure_sequence = -1;
        }
        if (track_prompt) view.gadget_prompt.sample(stats.bounds, view.width, view.height);
        if (record_bounds)
            diag_log("widget recording capture=%llu time=%llu slot=%d bounds=%u,%u-%u,%u",
                static_cast<unsigned long long>(diagnostic_capture_deadline()),
                static_cast<unsigned long long>(GetTickCount64()), slot,
                stats.bounds.left, stats.bounds.top, stats.bounds.right, stats.bounds.bottom);
        if (view.layout.ready() && !track_detective_label) {
            g_ctx->Unmap(view.staging.Get(), 0);
            view.waiting = false;
            return;
        }
        if (slot == 2) {
            static unsigned s_hbSamples = 0;
            if (++s_hbSamples <= 5 || (s_hbSamples % 120) == 0)
                diag_log("slot=2 measure #%u: bounds=(%u,%u-%u,%u) ready=%d samples=%u",
                    s_hbSamples, stats.bounds.left, stats.bounds.top, stats.bounds.right, stats.bounds.bottom,
                    view.layout.ready() ? 1 : 0, view.layout.samples);
        }
        const bool valid = !closed_gadget_widget || radial_gadget_widget_bounds(stats.bounds, view.width, view.height);
        if (track_detective_label) {
            // Native callout variants can replace or move the label on the source sheet.
            if (stats.bounds.left < stats.bounds.right && stats.bounds.top < stats.bounds.bottom)
                view.layout = { stats.bounds, 3 };
        } else {
            view.layout.sample(valid ? stats.bounds : Bounds{});
        }
        // The segmented bar can disappear before repeated samples settle.
        if (transient_bar && view.layout.samples) view.layout.samples = 3;
        for (int y = 0; y < grid; ++y)
            view.cells[y] = (CellRow(stats.cells[y * 2 + 1]) << 32) | stats.cells[y * 2];
        view.clusters = cluster_count(view.cells);
        g_ctx->Unmap(view.staging.Get(), 0);
        view.waiting = false;
        if (view.layout.ready()) return;
    }
    LayoutStats empty{};
    empty.bounds = Bounds{UINT_MAX, UINT_MAX, 0, 0};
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

bool measure_native_reticle(ID3D11Texture2D* texture, XrVector2f& extent) {
    static CaptureView sample;
    static uint64_t nextSample = 0;
    const auto now = GetTickCount64();
    if (now < nextSample || !build() || !use_image(sample, texture)) return false;
    nextSample = now + 60;

    ComPtr<ID3D11DeviceContext1> context;
    if (FAILED(g_ctx->QueryInterface(IID_PPV_ARGS(context.GetAddressOf())))) return false;
    ComPtr<ID3DDeviceContextState> previous;
    context->SwapDeviceContextState(render_state.Get(), previous.GetAddressOf());
    g_ctx->OMSetRenderTargets(0, nullptr, nullptr);
    measure(sample);
    context->SwapDeviceContextState(previous.Get(), nullptr);
    if (!sample.layout.ready()) return false;

    const auto& b = sample.layout.bounds;
    extent = {float(b.right - b.left + 1) / sample.width,
              float(b.bottom - b.top + 1) / sample.height};
    if (extent.x >= .003f && extent.x <= .15f && extent.y >= .003f && extent.y <= .16f) return true;
    sample.layout = {};
    return false;
}

XrQuaternionf adjust_rotation(const Adjustment& adjustment) {
    constexpr float half_radian_per_degree = 0.00872664626f;
    const float pitch = adjustment.rotation[0] * half_radian_per_degree;
    const float yaw = adjustment.rotation[1] * half_radian_per_degree;
    const float roll = adjustment.rotation[2] * half_radian_per_degree;
    return hud_qmul({0, sinf(yaw), 0, cosf(yaw)},
        hud_qmul({sinf(pitch), 0, 0, cosf(pitch)}, {0, 0, sinf(roll), cosf(roll)}));
}

struct RaycastPose {
    float hit[3]{};
    float eye[3]{};
    float units = 0.0f;
    float meters = 0.0f;
    float group_u = 0.5f;
    float group_v = 0.5f;
    bool valid = false;
};

bool project(Card& card, const CaptureView& image, const Bounds& bounds, const Placement& placement,
    const XrPosef& head, const RigPose& rig, const RaycastPose& raycast, const float* pair_vp,
    const GadgetPromptLayout* prompt = nullptr, const Bounds* child_crop = nullptr,
    const HudChildAdjustment* child = nullptr, bool headset_local_origin = false) {
    if (!image.layout.ready()) return false;
    const float x0 = static_cast<float>(bounds.left > 4 ? bounds.left - 4 : 0) / image.width;
    const float y0 = static_cast<float>(bounds.top > 4 ? bounds.top - 4 : 0) / image.height;
    const float x1 = static_cast<float>((std::min)(bounds.right + 4, image.width)) / image.width;
    const float y1 = static_cast<float>((std::min)(bounds.bottom + 4, image.height)) / image.height;
    const bool hmd = placement.anchor == Anchor::Headset;
    const bool ray_anchor = placement.anchor == Anchor::BatmobileRaycast;
    const bool dash = placement.anchor == Anchor::BatmobileDashboard;
    const bool dynamic_hand = placement.anchor == Anchor::EquippedGadgetHand;
    const bool mirror_left = dynamic_hand && equipped_gadget_hand() == 0;
    const auto& a = placement.current();
    const float aspect = (x1 - x0) * image.width / ((y1 - y0) * image.height);
    if (ray_anchor) {
        if (!raycast.valid || !pair_vp || !(raycast.units > 0.0f)) return false;
        const float dx = raycast.hit[0] - raycast.eye[0];
        const float dy = raycast.hit[1] - raycast.eye[1];
        const float dz = raycast.hit[2] - raycast.eye[2];
        const float distWorld = sqrtf(dx * dx + dy * dy + dz * dz);
        if (!(distWorld > 1e-3f)) return false;
        const float fx = dx / distWorld, fy = dy / distWorld, fz = dz / distWorld;
        const float ux0 = fabsf(fz) > 0.99f ? 1.0f : 0.0f;
        const float uy0 = 0.0f;
        const float uz0 = fabsf(fz) > 0.99f ? 0.0f : 1.0f;
        // UE3 left-handed basis: cross(up, fwd) = right, cross(fwd, right) = up.
        float rx = uy0 * fz - uz0 * fy;
        float ry = uz0 * fx - ux0 * fz;
        float rz = ux0 * fy - uy0 * fx;
        const float rLen = sqrtf(rx * rx + ry * ry + rz * rz);
        if (!(rLen > 1e-4f)) return false;
        rx /= rLen; ry /= rLen; rz /= rLen;
        const float ux = fy * rz - fz * ry;
        const float uy = fz * rx - fx * rz;
        const float uz = fx * ry - fy * rx;
        const auto grp = batmobile_raycast_offset();
        const float effDistWorld = (std::max)(distWorld + grp.depth_m * raycast.units, 0.5f * raycast.units);
        const float distMeters = (std::min)((std::max)(effDistWorld / raycast.units, 0.5f), 80.0f);
        const float hudDist = (std::max)(akvr_geo11_hud_dist(), 0.3f);
        const float center_u = 0.5f * (x0 + x1), center_v = 0.5f * (y0 + y1);
        const float rayScale = (distMeters / hudDist) * raycast.units * a.scale * grp.scale;
        constexpr float deg_to_rad = 0.0174532925f;
        const float grpR = tanf(grp.right_deg * deg_to_rad) * effDistWorld;
        const float grpU = tanf(grp.up_deg * deg_to_rad) * effDistWorld;
        const float offR = grpR + a.position[0] * 0.01f * raycast.units + (center_u - raycast.group_u) * g_hudLastQ.size.width * rayScale;
        const float offU = grpU + a.position[1] * 0.01f * raycast.units + (raycast.group_v - center_v) * g_hudLastQ.size.height * rayScale;
        const float offF = (effDistWorld - distWorld) + a.position[2] * 0.01f * raycast.units;
        const float cx = raycast.hit[0] + rx * offR + ux * offU + fx * offF;
        const float cy = raycast.hit[1] + ry * offR + uy * offU + fy * offF;
        const float cz = raycast.hit[2] + rz * offR + uz * offU + fz * offF;
        const float w = (x1 - x0) * g_hudLastQ.size.width * rayScale;
        const float h = w / aspect;
        const XrQuaternionf adj = adjust_rotation(a);
        for (int e = 0; e < 2; ++e) {
            const float* m = pair_vp + e * 16;
            for (int i = 0; i < 4; ++i) {
                const XrVector3f local = quat_rotate(adj, {(i & 1 ? 0.5f : -0.5f) * w, (i & 2 ? -0.5f : 0.5f) * h, 0.0f});
                const float px = cx + rx * local.x + ux * local.y - fx * local.z;
                const float py = cy + ry * local.x + uy * local.y - fy * local.z;
                const float pz = cz + rz * local.x + uz * local.y - fz * local.z;
                float* clip = card.data[e] + i * 4;
                if (!clip_point(m, px, py, pz, clip) || !(clip[3] > 0.001f) ||
                    !std::isfinite(clip[0]) || !std::isfinite(clip[1]) || !std::isfinite(clip[3])) return false;
                clip[2] = 0.5f * clip[3];
            }
            expand_clip_to_sheet(card.data[e], x0, y0, x1, y1);
            card.data[e][16] = card.data[e][17] = 0.0f;
            card.data[e][18] = card.data[e][19] = 1.0f;
        }
        return true;
    }
    const int bone = dynamic_hand
        ? (mirror_left ? 2 : 5)
        : (static_cast<int>(placement.anchor) - static_cast<int>(Anchor::LeftUpperArm));
    if (!hmd && (bone < 0 || bone >= rig_bone_count || !(rig.mask & (1u << bone)) || !pair_vp)) return false;
    const float units = hmd ? 1.0f : akvr_head_pos_scale();
    const BonePose* source_pose = hmd ? nullptr : &rig.bones[bone];
    const XrVector3f origin = hmd ? head.position : XrVector3f{source_pose->position[0], source_pose->position[1], source_pose->position[2]};
    const XrQuaternionf base = hmd ? head.orientation : XrQuaternionf{source_pose->rotation[0], source_pose->rotation[1], source_pose->rotation[2], source_pose->rotation[3]};
    const float center_u = headset_local_origin ? 0.5f :
        prompt && prompt->remote ? prompt->normal_u : 0.5f * (x0 + x1);
    const float center_v = headset_local_origin ? 0.5f :
        prompt && prompt->remote ? prompt->normal_v : 0.5f * (y0 + y1);
    const float hmd_ratio = a.position[2] * 0.01f / (std::max)(akvr_geo11_hud_dist(), 0.3f);
    // Bip01_L_Hand and Bip01_R_Hand are mirror images across their local XY plane, so mirroring
    // from right hand to left hand flips local Z and reflects the rotation quaternion (-x, -y, z, w).
    const float pos_z = mirror_left ? -a.position[2] : a.position[2];
    const XrVector3f moved = quat_rotate(base, {
        units * a.position[0] * 0.01f + (hmd ? (center_u - 0.5f) * g_hudLastQ.size.width * hmd_ratio : 0.0f),
        units * a.position[1] * 0.01f + (hmd ? (0.5f - center_v) * g_hudLastQ.size.height * hmd_ratio : 0.0f),
        units * pos_z * (hmd ? -0.01f : 0.01f)
    });
    XrVector3f center{origin.x + moved.x, origin.y + moved.y, origin.z + moved.z};
    XrQuaternionf adj_q = adjust_rotation(a);
    if (mirror_left) adj_q = {-adj_q.x, -adj_q.y, adj_q.z, adj_q.w};
    XrQuaternionf orientation = hud_qmul(base, adj_q);
    float w = (hmd ? (x1 - x0) * g_hudLastQ.size.width * 0.65f / (std::max)(akvr_geo11_hud_dist(), 0.3f)
                         : units * (dash ? 0.45f : 0.22f)) * a.scale;
    float h = w / aspect;
    float draw_x0 = x0, draw_y0 = y0, draw_x1 = x1, draw_y1 = y1;
    if (child && child_crop) {
        draw_x0 = static_cast<float>(child_crop->left) / image.width;
        draw_y0 = static_cast<float>(child_crop->top) / image.height;
        draw_x1 = static_cast<float>(child_crop->right) / image.width;
        draw_y1 = static_cast<float>(child_crop->bottom) / image.height;
        if (draw_x1 <= draw_x0 || draw_y1 <= draw_y0) return false;
        const auto offset = quat_rotate(orientation, {
            (0.5f * (draw_x0 + draw_x1) - 0.5f * (x0 + x1)) * w / (x1 - x0) + child->position[0] * 0.01f,
            (0.5f * (y0 + y1) - 0.5f * (draw_y0 + draw_y1)) * h / (y1 - y0) + child->position[1] * 0.01f,
            -child->position[2] * 0.01f
        });
        center = {center.x + offset.x, center.y + offset.y, center.z + offset.z};
        Adjustment rotation;
        memcpy(rotation.rotation, child->rotation, sizeof(rotation.rotation));
        orientation = hud_qmul(orientation, adjust_rotation(rotation));
        w *= (draw_x1 - draw_x0) / (x1 - x0);
        h *= (draw_y1 - draw_y0) / (y1 - y0);
    }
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
    }
    if (mirror_left) orient_left_gadget_card(card.data);
    for (int e = 0; e < 2; ++e) {
        expand_clip_to_sheet(card.data[e], draw_x0, draw_y0, draw_x1, draw_y1);
        card.data[e][16] = card.data[e][17] = 0.0f;
        card.data[e][18] = card.data[e][19] = 1.0f;
    }
    return true;
}

void log_grapple_eye_range(const Card& card, const CaptureView& view, const Bounds& bounds, long sequence) {
    static uint64_t next_sample = 0;
    const auto now = GetTickCount64();
    if (now < next_sample || !view.grapple_orange_pixels) return;
    next_sample = now + 500;
    float bottom[2]{FLT_MAX, FLT_MAX}, top[2]{-FLT_MAX, -FLT_MAX};
    for (int eye = 0; eye < 2; ++eye) {
        const auto* data = card.data[eye];
        for (unsigned y : {bounds.top, bounds.bottom}) {
            for (unsigned x : {bounds.left, bounds.right}) {
                const float u = static_cast<float>(x) / view.width;
                const float v = static_cast<float>(y) / view.height;
                const float clip_y = data[1] + u * (data[5] - data[1]) + v * (data[9] - data[1]);
                const float clip_w = data[3] + u * (data[7] - data[3]) + v * (data[11] - data[3]);
                if (clip_w <= 0.001f) continue;
                bottom[eye] = (std::min)(bottom[eye], clip_y / clip_w);
                top[eye] = (std::max)(top[eye], clip_y / clip_w);
            }
        }
    }
    diag_log("grapple eye placement seq=%ld orange_pixels=%u left_y=%.3f..%.3f right_y=%.3f..%.3f",
        sequence, view.grapple_orange_pixels, bottom[0], top[0], bottom[1], top[1]);
}

// PIECES: the shader reads the piece as two uints per row, matching the bounds pass.
void bind_mask(const CellRow (&mask)[grid]) {
    unsigned bits[2 * grid]{};
    for (int y = 0; y < grid; ++y) {
        bits[y * 2] = static_cast<unsigned>(mask[y]);
        bits[y * 2 + 1] = static_cast<unsigned>(mask[y] >> 32);
    }
    g_ctx->UpdateSubresource(mask_buffer.Get(), 0, nullptr, bits, 0, 0);
    ID3D11Buffer* buffer = mask_buffer.Get();
    g_ctx->PSSetConstantBuffers(0, 1, &buffer);
}

void draw_card(ID3D11ShaderResourceView* view, const float* coords, bool highlight,
    ID3D11PixelShader* shader = nullptr) {
    g_ctx->VSSetShader(g_mcVS, nullptr, 0);
    g_ctx->VSSetConstantBuffers(0, 1, &g_mcVCB);
    g_ctx->PSSetShader(shader ? shader : (highlight ? highlight_shader.Get() : card_shader.Get()), nullptr, 0);
    g_ctx->PSSetShaderResources(0, 1, &view);
    g_ctx->UpdateSubresource(g_mcVCB, 0, nullptr, coords, 0, 0);
    g_ctx->Draw(4, 0);
}

// PIECES: return a detached capture to the flat sheet. With a mask, only the pixels outside the
// attached piece go back, so the piece's neighbour stays where it was.
bool restore_sheet(ID3D11Texture2D* sheet, CaptureView& view, ComPtr<ID3D11RenderTargetView>& fallback,
    bool masked, const CellRow (&mask)[grid]) {
    ID3D11ShaderResourceView* no_srv = nullptr;
    g_ctx->PSSetShaderResources(0, 1, &no_srv);
    if (!fallback) device->CreateRenderTargetView(sheet, nullptr, fallback.GetAddressOf());
    if (!fallback) return false;
    g_ctx->OMSetRenderTargets(1, fallback.GetAddressOf(), nullptr);
    D3D11_VIEWPORT viewport{0, 0, static_cast<float>(view.width), static_cast<float>(view.height), 0, 1};
    g_ctx->RSSetViewports(1, &viewport);
    g_ctx->RSSetState(g_hieRS);
    g_ctx->OMSetDepthStencilState(g_hieDS, 0);
    g_ctx->OMSetBlendState(restore_blend.Get(), nullptr, 0xffffffff);
    g_ctx->PSSetSamplers(0, 1, &g_hieSS);
    g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    constexpr float flat[] = {-1,1,0.5f,1, 1,1,0.5f,1, -1,-1,0.5f,1, 1,-1,0.5f,1, 0,0,1,1};
    if (masked) bind_mask(mask);
    draw_card(view.view.Get(), flat, false, masked ? masked_restore_shader.Get() : nullptr);
    return true;
}

void project_visor(bool stereo_gameplay, const XrPosef& head) {
    visor_draw.active = false;
    if (!visor_srv) return;
    const auto v = visor_frame();
    if (!v.enabled) return;
    if (!stereo_gameplay && !v.show_in_menus && !visor_frame_editing()) return;
    const float depth_m = (std::max)(v.position[2] * 0.01f, 0.15f);
    const float width = depth_m * 1.48f * v.scale * v.width_scale;
    const float height = (depth_m * 1.48f * v.scale) / (std::max)(visor_tex_aspect, 1.0f);
    const XrVector3f moved = quat_rotate(head.orientation, {
        v.position[0] * 0.01f,
        v.position[1] * 0.01f,
        -depth_m
    });
    const XrVector3f center{ head.position.x + moved.x, head.position.y + moved.y, head.position.z + moved.z };
    Adjustment adj{};
    adj.rotation[0] = v.rotation[0];
    adj.rotation[1] = v.rotation[1];
    adj.rotation[2] = v.rotation[2];
    const XrQuaternionf orientation = hud_qmul(head.orientation, adjust_rotation(adj));
    const float curve = (std::clamp)(v.curvature, 0.0f, 1.0f);
    const float radius = curve > 0.001f ? (depth_m / (0.15f + 0.85f * curve)) : 0.0f;
    for (int e = 0; e < 2; ++e) {
        XrPosef eye{};
        XrFovf fov{};
        hie_eye_view(e, head, eye, fov);
        const float l = tanf(fov.angleLeft), r = tanf(fov.angleRight), u = tanf(fov.angleUp), d = tanf(fov.angleDown);
        for (int col = 0; col <= 16; ++col) {
            const float t = static_cast<float>(col) / 16.0f - 0.5f;
            float lx = t * width;
            float lz = 0.0f;
            if (radius > 0.001f) {
                const float theta = lx / radius;
                lx = radius * sinf(theta);
                lz = radius * (1.0f - cosf(theta));
            }
            for (int row = 0; row < 2; ++row) {
                const float ly = (row == 0 ? 0.5f : -0.5f) * height;
                const XrVector3f offset = quat_rotate(orientation, { lx, ly, lz });
                const XrVector3f pt{ center.x + offset.x, center.y + offset.y, center.z + offset.z };
                const XrVector3f ev = quat_rotate(hie_conj(eye.orientation),
                    { pt.x - eye.position.x, pt.y - eye.position.y, pt.z - eye.position.z });
                float* clip = visor_draw.verts[e] + (col * 2 + row) * 4;
                clip[0] = (2.0f * ev.x + (r + l) * ev.z) / (r - l);
                clip[1] = (2.0f * ev.y + (u + d) * ev.z) / (u - d);
                clip[3] = -ev.z;
                if (!(clip[3] > 0.001f) || !std::isfinite(clip[0]) || !std::isfinite(clip[1]) || !std::isfinite(clip[3]))
                    return;
                clip[2] = 0.5f * clip[3];
            }
        }
    }
    visor_draw.params[0] = v.opacity;
    visor_draw.params[1] = v.glow;
    visor_draw.params[2] = v.thickness;
    visor_draw.params[3] = static_cast<float>(v.variant);
    visor_draw.params[4] = v.accents ? 1.0f : 0.0f;
    visor_draw.params[5] = visor_draw.params[6] = visor_draw.params[7] = 0.0f;
    visor_draw.active = true;
}

bool detective_label_edge(int eye, float* clip) {
    for (const auto& card : cards) {
        if (!card.view || !card.detective_label) continue;
        const float* c = card.data[eye];
        const float u = card.detective_label_uv[0], v = card.detective_label_uv[1];
        for (int i = 0; i < 4; ++i)
            clip[i] = c[i] + u * (c[4 + i] - c[i]) + v * (c[8 + i] - c[i]);
        return clip[3] > 0.001f;
    }
    return false;
}

void draw_eye(int eye, const float* flat) {
    bool any = visor_draw.active && visor_vs && visor_ps;
    for (const auto& card : cards) any |= card.view != nullptr;
    if (!any) return;
    ComPtr<ID3D11VertexShader> old_vs;
    ComPtr<ID3D11PixelShader> old_ps;
    ComPtr<ID3D11ShaderResourceView> old_view;
    ComPtr<ID3D11Buffer> old_buffer, old_ps_buffer;
    g_ctx->VSGetShader(old_vs.GetAddressOf(), nullptr, nullptr);
    g_ctx->PSGetShader(old_ps.GetAddressOf(), nullptr, nullptr);
    g_ctx->PSGetShaderResources(0, 1, old_view.GetAddressOf());
    g_ctx->VSGetConstantBuffers(0, 1, old_buffer.GetAddressOf());
    g_ctx->PSGetConstantBuffers(0, 1, old_ps_buffer.GetAddressOf());   // PIECES: bind_mask uses b0
    if (visor_draw.active && visor_vs && visor_ps && visor_vs_cb && visor_ps_cb && visor_srv) {
        ID3D11Buffer* vcb = visor_vs_cb.Get();
        ID3D11Buffer* pcb = visor_ps_cb.Get();
        ID3D11ShaderResourceView* srv = visor_srv.Get();
        g_ctx->VSSetShader(visor_vs.Get(), nullptr, 0);
        g_ctx->PSSetShader(visor_ps.Get(), nullptr, 0);
        g_ctx->VSSetConstantBuffers(0, 1, &vcb);
        g_ctx->PSSetConstantBuffers(0, 1, &pcb);
        g_ctx->PSSetShaderResources(0, 1, &srv);
        g_ctx->UpdateSubresource(vcb, 0, nullptr, visor_draw.verts[eye], 0, 0);
        g_ctx->UpdateSubresource(pcb, 0, nullptr, visor_draw.params, 0, 0);
        g_ctx->Draw(34, 0);
    }
    for (const auto& card : cards) {
        if (!card.view) continue;
        if (card.masked) bind_mask(card.mask);
        if (card.flat) {
            float coords[20];
            memcpy(coords, flat, 16 * sizeof(float));
            coords[16] = coords[17] = 0;
            coords[18] = coords[19] = 1;
            draw_card(card.view, coords, true, card.masked ? masked_highlight_shader.Get() : nullptr);
        } else {
            ID3D11PixelShader* shader = nullptr;
            if (card.masked) shader = card.highlight ? masked_highlight_shader.Get() : masked_card_shader.Get();
            else if (card.segmented_grapple && !card.highlight) shader = grapple_card_shader.Get();
            draw_card(card.view, card.data[eye], card.highlight, shader);
        }
    }
    g_ctx->VSSetShader(old_vs.Get(), nullptr, 0);
    g_ctx->PSSetShader(old_ps.Get(), nullptr, 0);
    g_ctx->PSSetShaderResources(0, 1, old_view.GetAddressOf());
    g_ctx->VSSetConstantBuffers(0, 1, old_buffer.GetAddressOf());
    g_ctx->PSSetConstantBuffers(0, 1, old_ps_buffer.GetAddressOf());
}

bool has_detached_card() {
    for (const auto& card : cards) if (card.view && !card.flat) return true;
    return false;
}

void prepare(bool stereo_gameplay, const XrPosef& head, bool keep_wheel_on_sheet = false) {
    for (auto& card : cards) {
        card.view = nullptr;
        card.masked = false;
        card.segmented_grapple = false;
        card.detective_label = false;
    }
    visor_draw.active = false;
    if (build()) project_visor(stereo_gameplay, head);
    const bool requested_routes = any_routes();
    if (!requested_routes && !had_routes) { clear_tuning_capture(); set_frame_available(false); return; }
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
    static bool prev_can_attach = false;
    if (can_attach != prev_can_attach) {
        prev_can_attach = can_attach;
        diag_log("can_attach=%d (stereo_gameplay=%d can_build=%d)", can_attach ? 1 : 0, stereo_gameplay ? 1 : 0, can_build ? 1 : 0);
    }
    set_frame_available(can_attach);
    if (!can_build) return;
    long sequence = 0;
    auto* sheet = akn_get_hud(&sequence);
    if (!sheet) return;
    if (sheet != last_hud) {
        for (auto& view : capture_views) view = {};
        clear_tuning_capture();
        last_hud = sheet;
    }
    ComPtr<ID3D11DeviceContext1> context;
    if (FAILED(g_ctx->QueryInterface(IID_PPV_ARGS(context.GetAddressOf())))) return;
    ComPtr<ID3DDeviceContextState> previous;
    context->SwapDeviceContextState(render_state.Get(), previous.GetAddressOf());
    // Unbind anything retained by the previous use of the attachment state.
    g_ctx->OMSetRenderTargets(0, nullptr, nullptr);
    RigPose rig{};
    RaycastPose raycast{};
    float vp[32]{};
    const bool rig_ok = can_attach && read_rig(akn_get_pair_stamp(), rig);
    raycast.valid = can_attach && akvr_batmobile_battle_reticle_hit(raycast.hit, raycast.eye, raycast.units, raycast.meters);
    set_batmobile_raycast_live(raycast.valid);
    const bool vp_ok = can_attach && (rig_ok || raycast.valid) && pair_vp && pair_vp(vp);
    const bool bones = rig_ok && vp_ok;
    ComPtr<ID3D11RenderTargetView> fallback;
    ID3D11ShaderResourceView* no_srv = nullptr;
    const CellRow no_cells[grid]{};
    if (raycast.valid) {
        float gx0 = 1.0f, gy0 = 1.0f, gx1 = 0.0f, gy1 = 0.0f;
        bool any_ray = false;
        for (int s = 0; s < kHealthChildFirstSlot; ++s) {
            Route r;
            const auto& v = capture_views[s];
            if (!route(s, r) || r.placement.anchor != Anchor::BatmobileRaycast ||
                !v.layout.ready() || v.width == 0 || v.height == 0 || v.identity != r.identity) continue;
            const Bounds& b = r.masked ? r.piece : v.layout.bounds;
            const float bx0 = static_cast<float>(b.left > 4 ? b.left - 4 : 0) / v.width;
            const float by0 = static_cast<float>(b.top > 4 ? b.top - 4 : 0) / v.height;
            const float bx1 = static_cast<float>((std::min)(b.right + 4, v.width)) / v.width;
            const float by1 = static_cast<float>((std::min)(b.bottom + 4, v.height)) / v.height;
            gx0 = (std::min)(gx0, bx0); gy0 = (std::min)(gy0, by0);
            gx1 = (std::max)(gx1, bx1); gy1 = (std::max)(gy1, by1);
            any_ray = true;
        }
        if (any_ray && gx1 > gx0 && gy1 > gy0) {
            raycast.group_u = 0.5f * (gx0 + gx1);
            raycast.group_v = 0.5f * (gy0 + gy1);
        }
    }
    bool tuning_requested = false;
    Image child_images[kHealthChildSlots]{};
    bool child_captured[kHealthChildSlots]{};
    bool child_drawn[kHealthChildSlots]{};
    auto& xp_view = capture_views[kHealthXpSlot];
    const int health_audit_index = health_child_audit_index();
    const auto xp_identity = static_cast<uint64_t>(health_audit_index + 1);
    if (xp_view.identity != xp_identity) {
        xp_view = {};
        xp_view.identity = xp_identity;
    }
    for (int i = 0; i < kHealthChildSlots; ++i) {
        const int child_slot = kHealthChildFirstSlot + i;
        auto& image = child_images[i];
        child_captured[i] = read(child_slot, sequence, &image) && image.texture &&
            image.draws && use_image(capture_views[child_slot], image.texture);
    }
    const auto draw_health_children = [&](const CaptureView& parent_view, const Route& active) {
        if (!active.health_group || active.masked || active.placement.anchor != Anchor::Headset ||
            !parent_view.layout.ready() || parent_view.identity != active.identity) return;
        for (int i = 0; i < kHealthChildSlots; ++i) {
            const int child_slot = kHealthChildFirstSlot + i;
            const auto& child_image = child_images[i];
            auto& child_view = capture_views[child_slot];
            if (!child_captured[i] || !child_image.detached || child_image.incomplete ||
                parent_view.width != child_view.width || parent_view.height != child_view.height) continue;
            if (!child_view.layout.ready()) measure(child_view, child_slot, false, false, true);
            if (!child_view.layout.ready()) continue;
            auto& child_card = cards[child_slot];
            const HudChildAdjustment child = health_audit_index >= 0
                ? HudChildAdjustment{} : active.health_children[i];
            if (child.hidden) {
                child_drawn[i] = true;
            } else if (project(child_card, parent_view, parent_view.layout.bounds, active.placement,
                    head, rig, raycast, vp_ok ? vp : nullptr, nullptr, &child_view.layout.bounds, &child)) {
                child_card.view = child_view.view.Get();
                child_card.highlight = active.highlight;
                child_card.flat = false;
                child_drawn[i] = true;
            }
        }
    };
    for (int slot = 0; slot < kHealthChildFirstSlot; ++slot) {
        static int prev_state[slot_count]{}; // 0=none, 1=card, 2=offscreen, 3=restored, 4=uncaptured, 5=not_detached
        Route active;
        Image image;
        const bool requested = route(slot, active);
        if (active.tuning_preview) {
            tuning_requested = true;
            if (tuning_capture_id != active.tuning_preview) clear_tuning_capture(active.tuning_preview);
        }
        const bool wheel_on_sheet = active.gadget_wheel && (keep_wheel_on_sheet || native_gadget_wheel());
        const bool attach_slot = can_attach && requested && !wheel_on_sheet;
        const bool captured = read(slot, sequence, &image) != 0;
        report(slot, captured ? image.draws : 0, captured && image.incomplete);
        if (!attach_slot) {
            allow_detach(slot, false);
            if (!captured || !image.texture || !image.draws) {
                report_layout(slot, no_cells, 0, 0, false);
                if (!requested) capture_views[slot] = {};
                continue;
            }
        }
        if (!captured || !image.texture || !image.draws) {
            auto& last_view = capture_views[slot];
            if (active.grapple_segmented_bar && last_view.grapple_measure_sequence >= 0 && last_view.waiting)
                measure(last_view, slot, false, false, true);
            if (attach_slot) draw_health_children(capture_views[slot], active);
            if (attach_slot && active.show_tuning_preview) {
                auto& card = cards[slot];
                const bool real = tuning_capture.view && tuning_capture.layout.ready();
                const CaptureView& source = real ? tuning_capture : tuning_outline;
                const bool masked = real && active.masked;
                const Bounds& bounds = masked ? active.piece : source.layout.bounds;
                const auto* prompt = real && active.gadget_prompt ? &source.gadget_prompt : nullptr;
                auto placement = active.placement;
                if (placement.anchor == Anchor::Flat) placement.select(Anchor::Headset);
                if ((real || build_tuning_outline()) && project(card, source, bounds, placement,
                        head, rig, raycast, vp_ok ? vp : nullptr, prompt, nullptr, nullptr,
                        active.grapple_segmented_bar || active.detective_label)) {
                    card.view = source.view.Get();
                    card.highlight = false;
                    card.flat = false;
                    card.segmented_grapple = real && active.grapple_segmented_bar;
                    card.masked = masked;
                    if (masked) memcpy(card.mask, active.mask, sizeof(card.mask));
                }
            }
            if (can_attach && requested && active.placement.anchor != Anchor::Flat && prev_state[slot] != 4) {
                diag_log("slot=%d UNCAPTURED seq=%ld cap=%d draws=%u inc=%d anchor=%d prev=%d",
                    slot, sequence, captured ? 1 : 0, captured ? image.draws : 0,
                    captured && image.incomplete ? 1 : 0, static_cast<int>(active.placement.anchor), prev_state[slot]);
                prev_state[slot] = 4;
            }
            // Keep previous allow_detach state across single empty/held frames so the
            // concurrent render thread does not flicker back to the flat sheet.
            report_layout(slot, no_cells, 0, 0, false);
            continue;
        }
        auto& view = capture_views[slot];
        if (requested && view.identity != active.identity) {
            view = {};
            view.identity = active.identity;
        }
        if (!use_image(view, image.texture)) { allow_detach(slot, false); report_layout(slot, no_cells, 0, 0, false); continue; }
        const auto now = GetTickCount64();
        const bool record_bounds = active.diagnostic_widget && now < diagnostic_capture_deadline();
        const bool track_prompt = active.gadget_prompt && !active.masked &&
            active.placement.anchor == Anchor::Headset;
        const bool measure_grapple = active.grapple_segmented_bar;
        const bool track_detective_label = active.detective_label && !active.masked &&
            active.placement.anchor == Anchor::Headset;
        if (can_attach && requested && !wheel_on_sheet && !image.incomplete &&
            (!view.layout.ready() || ((record_bounds || track_prompt || measure_grapple || track_detective_label) &&
                (view.waiting || now >= view.next_diagnostic_measure)))) {
            const bool was_waiting = view.waiting;
            if (!was_waiting) {
                const unsigned interval = track_prompt ? 80 : (measure_grapple || track_detective_label ? 150 : 250);
                view.next_diagnostic_measure = now + interval;
            }
            measure(view, slot, record_bounds, track_prompt, measure_grapple, active.gadget_wheel, track_detective_label);
            if (measure_grapple && !was_waiting && view.waiting) {
                view.grapple_measure_sequence = sequence;
                if (active.tuning_preview && view.layout.ready() &&
                    copy_tuning_frame(grapple_tuning_candidate, view, image.texture))
                    grapple_tuning_candidate.identity = active.tuning_preview;
            }
        }
        report_layout(slot, view.cells, view.width, view.height, view.layout.ready());
        auto& card = cards[slot];
        // PIECES: a masked card is sized and placed by its piece, not by the whole capture.
        const auto* prompt = track_prompt && view.gadget_prompt.crop.right ? &view.gadget_prompt : nullptr;
        const Bounds& card_bounds = active.masked ? active.piece : prompt ? prompt->crop : view.layout.bounds;
        if (attach_slot && active.tuning_preview && !measure_grapple && !tuning_capture.view && !image.incomplete &&
            view.layout.ready() && copy_tuning_frame(tuning_capture, view, image.texture)) {
            if (prompt) {
                tuning_capture.gadget_prompt = *prompt;
                tuning_capture.layout.bounds = prompt->crop;
            }
        }
        const bool is_hmd = active.placement.anchor == Anchor::Headset;
        const bool is_raycast = active.placement.anchor == Anchor::BatmobileRaycast;
        const int bone_idx = active.placement.anchor == Anchor::EquippedGadgetHand
            ? (equipped_gadget_hand() == 0 ? 2 : 5)
            : (static_cast<int>(active.placement.anchor) - static_cast<int>(Anchor::LeftUpperArm));
        const bool anchor_ready = attach_slot && !image.incomplete &&
            active.placement.anchor != Anchor::Flat && view.layout.ready() &&
            (is_hmd || (is_raycast ? (raycast.valid && vp_ok)
                : (bones && bone_idx >= 0 && bone_idx < rig_bone_count && (rig.mask & (1u << bone_idx)))));
        const bool positioned = anchor_ready &&
            project(card, view, card_bounds, active.placement, head, rig, raycast, vp_ok ? vp : nullptr,
                prompt, nullptr, nullptr, active.grapple_segmented_bar || active.detective_label);
        if (anchor_ready && image.detached) draw_health_children(view, active);
        if (can_attach && requested && active.placement.anchor >= Anchor::LeftUpperArm && !anchor_ready) {
            static ULONGLONG last_bone_diag = 0;
            const auto now = GetTickCount64();
            if (now - last_bone_diag >= 3000) {
                last_bone_diag = now;
                char msg[200];
                snprintf(msg, sizeof(msg), "HUD bone attach wait: slot=%d anchor=%d rig=%d mask=%02x vp=%d bounds=%d inc=%d",
                    slot, static_cast<int>(active.placement.anchor), rig_ok ? 1 : 0, rig.mask, vp_ok ? 1 : 0,
                    view.layout.ready() ? 1 : 0, image.incomplete ? 1 : 0);
                mode_log(msg);
            }
        }
        // SOLO: a flat selection can leave the sheet too, once its layout is measured.
        const bool flat_solo = attach_slot && active.solo &&
            active.placement.anchor == Anchor::Flat && view.layout.ready() && !image.incomplete;
        // Keep the widget detached whenever its anchor is live — even if the arm moves out of
        // the camera frustum — so it never snaps back onto the flat HUD when you lower your arm.
        allow_detach(slot, anchor_ready || flat_solo);
        if (positioned && image.detached && (active.masked || view.restored_sequence != sequence)) {
            if (prev_state[slot] != 1) {
                diag_log("slot=%d -> CARD seq=%ld anchor=%d draws=%u layout=%ux%u (%u,%u-%u,%u)",
                    slot, sequence, static_cast<int>(active.placement.anchor), image.draws,
                    view.width, view.height, card_bounds.left, card_bounds.top, card_bounds.right, card_bounds.bottom);
                prev_state[slot] = 1;
            }
            card.view = view.view.Get();
            card.highlight = active.highlight;
            card.flat = false;
            card.segmented_grapple = active.grapple_segmented_bar;
            card.detective_label = active.detective_label && is_hmd;
            if (card.detective_label) {
                card.detective_label_uv[0] = static_cast<float>(card_bounds.left) / view.width;
                card.detective_label_uv[1] = 0.5f * (card_bounds.top + card_bounds.bottom) / view.height;
            }
            if (card.segmented_grapple && is_hmd) log_grapple_eye_range(card, view, card_bounds, sequence);
            card.masked = active.masked;
            if (active.masked) {
                // PIECES: the piece left the sheet, so the rest of the capture goes back to it once.
                memcpy(card.mask, active.mask, sizeof(card.mask));
                if (view.restored_sequence != sequence && restore_sheet(sheet, view, fallback, true, active.mask))
                    view.restored_sequence = sequence;
            }
        } else if (anchor_ready && !positioned && image.detached) {
            if (prev_state[slot] != 2) {
                diag_log("slot=%d -> OFFSCREEN seq=%ld anchor=%d", slot, sequence, static_cast<int>(active.placement.anchor));
                prev_state[slot] = 2;
            }
            // Arm/anchor is live but currently behind or outside the eye: keep it off the flat HUD
            // (restore only unmasked neighbor pixels if piece-masked).
            if (active.masked && view.restored_sequence != sequence &&
                restore_sheet(sheet, view, fallback, true, active.mask))
                view.restored_sequence = sequence;
        } else if (flat_solo && image.detached && view.restored_sequence != sequence) {
            // SOLO: the selection left the sheet; draw its captured pixels once, where it was.
            card.view = view.view.Get();
            card.highlight = true;
            card.flat = true;
        } else if (image.detached && view.restored_sequence != sequence) {
            if (requested && active.placement.anchor != Anchor::Flat) {
                if (prev_state[slot] != 3) {
                    diag_log("slot=%d -> RESTORE_TO_FLAT seq=%ld can=%d inc=%d anchor=%d layout=%d bones=%d rig=%d mask=%02x vp=%d",
                        slot, sequence, can_attach ? 1 : 0, image.incomplete ? 1 : 0,
                        static_cast<int>(active.placement.anchor), view.layout.ready() ? 1 : 0,
                        bones ? 1 : 0, rig_ok ? 1 : 0, rig.mask, vp_ok ? 1 : 0);
                    prev_state[slot] = 3;
                }
            }
            if (restore_sheet(sheet, view, fallback, false, active.mask)) view.restored_sequence = sequence;
        } else if (can_attach && requested && active.placement.anchor != Anchor::Flat && !image.detached) {
            if (prev_state[slot] != 5) {
                diag_log("slot=%d -> NOT_DETACHED seq=%ld anchor=%d draws=%u inc=%d layout=%d samples=%u rig=%d vp=%d",
                    slot, sequence, static_cast<int>(active.placement.anchor), image.draws,
                    image.incomplete ? 1 : 0, view.layout.ready() ? 1 : 0, view.layout.samples,
                    rig_ok ? 1 : 0, vp_ok ? 1 : 0);
                prev_state[slot] = 5;
            }
            // When HAL::Draw routes a measuring (mode=1) widget exclusively into its capture target,
            // composite it back onto the flat HUD sheet until LayoutReference finishes measuring.
            if (view.restored_sequence != sequence && restore_sheet(sheet, view, fallback, false, active.mask))
                view.restored_sequence = sequence;
        } else if (can_attach && requested && active.highlight && active.placement.anchor == Anchor::Flat && !image.incomplete) {
            card.view = view.view.Get();
            card.highlight = true;
            card.flat = true;
        }
    }
    for (int i = 0; i < kHealthChildSlots; ++i) {
        auto& view = capture_views[kHealthChildFirstSlot + i];
        if (child_captured[i] && !child_drawn[i] && view.restored_sequence != sequence &&
            restore_sheet(sheet, view, fallback, false, no_cells))
            view.restored_sequence = sequence;
    }
    if (!tuning_requested) clear_tuning_capture();
    g_ctx->PSSetShaderResources(0, 1, &no_srv);
    g_ctx->OMSetRenderTargets(0, nullptr, nullptr);
    context->SwapDeviceContextState(previous.Get(), nullptr);
}

} // namespace attachment_render
