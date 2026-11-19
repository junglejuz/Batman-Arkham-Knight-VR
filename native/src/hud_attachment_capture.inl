// Uses the HUD renderer's tracked constant buffers and underlying D3D11 calls.
namespace attachment_capture {
using Microsoft::WRL::ComPtr;
using hud_attachments::slot_count;

struct Capture {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> target;
    LONG sequence = -1;
    unsigned draws = 0;
    bool detached = false;
    bool incomplete = false;
};

Capture captures[slot_count];
ID3D11Texture2D* source = nullptr;
using Enabled = int (*)();
using Request = int (*)(int);
using PartKey = int (*)(int, char*, unsigned);
Enabled enabled = nullptr;
Request request = nullptr;
PartKey part_key = nullptr;

struct FilterTarget {
    ComPtr<ID3D11Resource> resource;
    hud_attachments::FilterProvenance provenance;
};
std::array<FilterTarget, 16> filter_targets;

bool ready() {
    if (!enabled) {
        const auto module = akvr_module();
        if (!module) return false;
        enabled = reinterpret_cast<Enabled>(GetProcAddress(module, "akvr_hud_attachment_frame_available"));
        request = reinterpret_cast<Request>(GetProcAddress(module, "akvr_hud_attachment_request"));
        part_key = reinterpret_cast<PartKey>(GetProcAddress(module, "akvr_hud_attachment_key"));
        if (enabled && request) logf("HUD attachment: shader-specific inputs and exclusive filter texture ownership enabled");
    }
    return enabled && request && enabled() && !g_hudDef;
}

void sync_source() {
    if (source != g_hudTex) {
        for (auto& capture : captures) capture = {};
        for (auto& target : filter_targets) target = {};
        source = g_hudTex;
    }
}

Capture& frame_capture(int slot) {
    sync_source();
    auto& result = captures[slot];
    if (result.sequence != g_hudSeq) {
        result.sequence = g_hudSeq;
        result.draws = 0;
        result.detached = false;
        result.incomplete = false;
    }
    return result;
}

int exact_tag(float value) {
    if (!hud_attachments::is_tag(value)) return -1;
    return static_cast<int>((-value * 4194304.0f - 6400.0f) / 4.0f);
}

uint64_t tags(const float* data, int floats) {
    uint64_t found = 0;
    for (int i = 0; i < floats; ++i) {
        const int slot = exact_tag(data[i]);
        if (slot >= 0) found |= uint64_t{1} << slot;
    }
    return found;
}

uint64_t active_tags(uint64_t membership) {
    uint64_t active = 0;
    while (membership) {
        unsigned long slot = 0;
        _BitScanForward64(&slot, membership);
        if (request(slot)) active |= uint64_t{1} << slot;
        membership &= membership - 1;
    }
    return active;
}

uint64_t faded_color_tag(const float* add, const float* multiply) {
    if (multiply && multiply[3] > 0.01f && multiply[3] < 1.001f && add[3] < 0) {
        const float value = add[3] / multiply[3];
        const float rounded = roundf((-value * 4194304.0f - 6400.0f) / 4.0f);
        if (rounded >= 0 && rounded < slot_count && fabsf(value - hud_attachments::tag(static_cast<int>(rounded))) < 8.0e-9f)
            return uint64_t{1} << static_cast<int>(rounded);
    }
    return 0;
}

struct WidgetPieces {
    uint64_t occupied = 0;
    uint64_t owners = 0;
    uint64_t by_owner[slot_count]{};
    uint64_t unowned = 0;
};

WidgetPieces classify(const hud_attachments::DrawLayout& layout, const float* constants, unsigned bytes) {
    WidgetPieces result;
    const int rows = static_cast<int>(bytes / 16);
    for (int i = 0; i < layout.pieces; ++i) {
        const int offset = i * layout.stride;
        if (offset + (std::max)({layout.x, layout.y, layout.add, layout.multiply}) >= rows) break;
        const float* x = constants + (layout.x + offset) * 4;
        const float* y = constants + (layout.y + offset) * 4;
        if (layout.stride && !x[0] && !x[1] && !x[3] && !y[0] && !y[1] && !y[3]) continue;
        const auto piece = uint64_t{1} << i;
        result.occupied |= piece;
        const float* add = layout.add_row(constants, i);
        const float* multiply = constants + (layout.multiply + offset) * 4;
        auto owners = active_tags(tags(add, 4));
        if (!owners) owners = active_tags(faded_color_tag(add, multiply));
        if (__popcnt64(owners) != 1) {
            result.unowned |= piece;
            continue;
        }
        unsigned long slot = 0;
        _BitScanForward64(&slot, owners);
        result.by_owner[slot] |= piece;
        result.owners |= owners;
    }
    return result;
}

uint64_t filter_reads(ID3D11DeviceContext* context) {
    ComPtr<ID3D11ShaderResourceView> input;
    context->PSGetShaderResources(0, 1, input.GetAddressOf());
    if (!input) return 0;
    ComPtr<ID3D11Resource> resource;
    input->GetResource(resource.GetAddressOf());
    for (const auto& target : filter_targets)
        if (target.resource.Get() == resource.Get()) return active_tags(target.provenance.owner(g_hudSeq));
    return 0;
}

unsigned long long vertex_hash(ID3D11DeviceContext* context) {
    ComPtr<ID3D11VertexShader> shader;
    context->VSGetShader(shader.GetAddressOf(), nullptr, nullptr);
    return shader && p_shHash ? sh_hash_c(shader.Get()) : 0;
}

void invalidate_filters(ID3D11Resource* resource) {
    for (auto& target : filter_targets)
        if (target.resource && (!resource || target.resource.Get() == resource)) target.provenance.record(g_hudSeq, 0);
}

void clear_filter(ID3D11RenderTargetView* view, const float* color) {
    if (!g_hudPhase || !g_hudTex || view == g_hudRTV || !ready()) return;
    sync_source();
    ComPtr<ID3D11Resource> resource;
    view->GetResource(resource.GetAddressOf());
    if (!resource || resource.Get() == g_bb) return;
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(resource.As(&texture))) return;
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    if (desc.Width > 1024 || desc.Height > 1024 || desc.MipLevels != 1 || desc.ArraySize != 1 ||
        desc.SampleDesc.Count != 1) return;
    if (color[0] || color[1] || color[2] || color[3]) {
        invalidate_filters(resource.Get());
        return;
    }
    FilterTarget* replacement = &filter_targets.front();
    for (auto& target : filter_targets) {
        if (target.resource.Get() == resource.Get()) {
            target.provenance.clear(g_hudSeq);
            return;
        }
        if (!target.resource || (replacement->resource && target.provenance.sequence < replacement->provenance.sequence))
            replacement = &target;
    }
    replacement->resource = resource;
    replacement->provenance.clear(g_hudSeq);
}

void track_filter(ID3D11DeviceContext* context, bool classify_draw) {
    if (!ready() || !g_hudTex) return;
    sync_source();
    ComPtr<ID3D11RenderTargetView> view;
    context->OMGetRenderTargets(1, view.GetAddressOf(), nullptr);
    if (!view || view.Get() == g_hudRTV) return;
    ComPtr<ID3D11Resource> resource;
    view->GetResource(resource.GetAddressOf());
    const auto target = std::find_if(filter_targets.begin(), filter_targets.end(), [&](const auto& item) {
        return item.resource.Get() == resource.Get() && item.provenance.sequence == g_hudSeq;
    });
    if (target == filter_targets.end()) return;
    if (!classify_draw) { target->provenance.record(g_hudSeq, 0); return; }
    uint64_t owners = 0;
    const auto layout = hud_attachments::draw_layout(vertex_hash(context));
    if (layout && g_vsCb0) {
        const auto& cb = cb_slot(g_vsCb0);
        if (cb.b == g_vsCb0) {
            const auto pieces = classify(layout, cb.m, cb.bytes);
            if (pieces.occupied && !pieces.unowned && __popcnt64(pieces.owners) == 1)
                owners = pieces.owners;
        }
    }
    if (!owners && layout.filter_paste) owners = filter_reads(context);
    target->provenance.record(g_hudSeq, owners);
}

void missed(uint64_t membership, const char* reason) {
    if (!membership) return;
    static unsigned lines = 0;
    static const char* last_reason = nullptr;
    static uint64_t last_membership = 0;
    static ULONGLONG last_log = 0;
    const auto now = GetTickCount64();
    if (lines < 64 && (reason != last_reason || membership != last_membership || now - last_log >= 2000)) {
        logf("HUD attachment: %s (slots %016llx, HUD sequence %ld)", reason,
            static_cast<unsigned long long>(membership), g_hudSeq);
        ++lines;
        last_reason = reason;
        last_membership = membership;
        last_log = now;
        for (int slot = 0; part_key && slot < slot_count; ++slot) {
            if (!(membership & (uint64_t{1} << slot))) continue;
            char key[96]{};
            if (part_key(slot, key, sizeof(key))) logf("  HUD attachment slot %d = %s", slot, key);
        }
    }
    while (membership) {
        unsigned long i = 0;
        _BitScanForward64(&i, membership);
        frame_capture(i).incomplete = true;
        membership &= membership - 1;
    }
}

bool image_ready(ID3D11DeviceContext* context, Capture& capture, int mode) {
    if (!capture.target) {
        D3D11_TEXTURE2D_DESC desc{};
        g_hudTex->GetDesc(&desc);
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        D3D11_RENDER_TARGET_VIEW_DESC target{};
        target.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        D3D11_RENDER_TARGET_VIEW_DESC original{};
        g_hudRTV->GetDesc(&original);
        target.Format = original.Format;
        if (FAILED(g_dev->CreateTexture2D(&desc, nullptr, capture.texture.ReleaseAndGetAddressOf())) ||
            FAILED(g_dev->CreateRenderTargetView(capture.texture.Get(), &target, capture.target.ReleaseAndGetAddressOf()))) {
            capture.texture.Reset();
            return false;
        }
    }
    if (!capture.draws) {
        const float transparent[4]{};
        o_ClearRTV(context, capture.target.Get(), transparent);
        capture.detached = mode == 2 && !capture.incomplete;
    }
    return true;
}

template<class Draw>
bool draw(ID3D11DeviceContext* context, bool can_capture, Draw original,
    ID3D11Buffer* split_source = nullptr, const float* split_constants = nullptr, UINT split_bytes = 0) {
    if (!g_hudBound || !ready()) return false;
    sync_source();
    const auto& cb = cb_slot(g_vsCb0);
    const bool have_constants = g_vsCb0 && cb.b == g_vsCb0 && cb.bytes <= kCbShBytes;
    const float* constants = split_source ? split_constants : cb.m;
    const UINT bytes = split_source ? split_bytes : have_constants ? cb.bytes : 0;
    const auto hash = vertex_hash(context);
    const auto layout = hud_attachments::draw_layout(hash);
    if (!bytes) return false;
    if (!layout) {
        // Raw buffer tags are diagnostics only. This shader has no verified
        // color input for determining which widget owns the draw.
        static unsigned long long seen[16]{};
        static unsigned count = 0;
        if (hash && count < 16 && active_tags(tags(constants, bytes / 4)) &&
            std::find(seen, seen + count, hash) == seen + count) {
            seen[count++] = hash;
            logf("HUD attachment: no verified color layout for VS %016llx; keeping draw flat", hash);
        }
        return false;
    }
    auto pieces = classify(layout, constants, bytes);
    if (!pieces.owners && layout.filter_paste && pieces.occupied) {
        const auto owner = filter_reads(context);
        if (__popcnt64(owner) == 1) {
            unsigned long slot = 0;
            _BitScanForward64(&slot, owner);
            pieces.by_owner[slot] = pieces.occupied;
            pieces.owners = owner;
        }
    }
    uint64_t raw = pieces.owners;
    const uint64_t occupied = pieces.occupied;
    if (!raw || !occupied) return false;
    if (!can_capture) { missed(raw, "draw already routed to a protected HUD layer"); return false; }

    ComPtr<ID3D11RenderTargetView> bound;
    ComPtr<ID3D11DepthStencilView> depth;
    context->OMGetRenderTargets(1, bound.GetAddressOf(), depth.GetAddressOf());
    if (bound.Get() != g_hudRTV) { missed(raw, "unexpected render target"); return false; }
    ID3D11Buffer* game = split_source ? split_source : g_vsCb0;
    ID3D11Buffer* split = nullptr;
    if (layout.stride) {
        D3D11_BUFFER_DESC desc{};
        game->GetDesc(&desc);
        if ((!split_source && desc.ByteWidth > bytes) || !(split = mk_sub_buffer(context, bytes, 0))) {
            missed(raw, "split constant buffer unavailable");
            return false;
        }
    }
    auto issue = [&](ID3D11RenderTargetView* target, uint64_t mask) {
        if (!mask) return;
        o_OMSetRT(context, 1, &target, depth.Get());
        if (mask != occupied && split) {
            float copy[kCbShBytes / 4]{};
            memcpy(copy, constants, bytes);
            uint64_t excluded = occupied & ~mask;
            while (excluded) {
                unsigned long i = 0;
                _BitScanForward64(&i, excluded);
                memset(copy + (layout.x + i * layout.stride) * 4, 0, 16);
                memset(copy + (layout.y + i * layout.stride) * 4, 0, 16);
                excluded &= excluded - 1;
            }
            o_UpdSub(context, split, 0, nullptr, copy, 0, 0);
            o_VSCB(context, 0, 1, &split);
        } else {
            o_VSCB(context, 0, 1, &game);
        }
        original();
    };

    uint64_t remaining = occupied;
    bool extra_draw = false;
    while (raw) {
        unsigned long slot = 0;
        _BitScanForward64(&slot, raw);
        raw &= raw - 1;
        const int mode = request(slot);
        if (!mode || !pieces.by_owner[slot]) continue;
        auto& capture = frame_capture(slot);
        if (!image_ready(context, capture, mode)) {
            missed(uint64_t{1} << slot, "attachment texture unavailable");
            continue;
        }
        issue(capture.target.Get(), pieces.by_owner[slot]);
        ++capture.draws;
        if (capture.detached) remaining &= ~pieces.by_owner[slot];
        extra_draw = true;
    }
    if (!extra_draw) return false;
    issue(g_hudRTV, remaining);
    o_OMSetRT(context, 1, &g_hudRTV, depth.Get());
    o_VSCB(context, 0, 1, &game);
    return true;
}

void retire() {
    for (auto& capture : captures) {
        if (capture.texture && static_cast<unsigned>(g_hudSeq) - static_cast<unsigned>(capture.sequence) > 3)
            capture = {};
    }
}
} // namespace attachment_capture

extern "C" __declspec(dllexport) int akn_hud_attachment_image(int slot, long sequence, hud_attachments::Image* result) {
    if (!result || slot < 0 || slot >= hud_attachments::slot_count || attachment_capture::source != g_hudTex) return 0;
    const auto& capture = attachment_capture::captures[slot];
    if (capture.sequence != sequence || (!capture.draws && !capture.incomplete)) return 0;
    *result = {capture.texture.Get(), capture.draws, capture.detached, capture.incomplete};
    return 1;
}
