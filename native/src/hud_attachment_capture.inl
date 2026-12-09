// Uses the HUD renderer's tracked constant buffers and underlying D3D11 calls.
namespace attachment_capture {
using Microsoft::WRL::ComPtr;
using hud_attachments::slot_count;

struct Capture {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> target;
    LONG sequence = -1;
    LONG cleared_sequence = -1;
    unsigned draws = 0;
    bool detached = false;
    bool incomplete = false;
};

Capture captures[slot_count];
ID3D11Texture2D* source = nullptr;
using Enabled = int (*)();
using Request = int (*)(int);
using PartKey = int (*)(int, char*, unsigned);
using VsOneFn = int (*)(const void*);
using VsLayFn = int (*)(const void*, int*);
Enabled enabled = nullptr;
Request request = nullptr;
PartKey part_key = nullptr;
VsOneFn vs_one_piece = nullptr;
VsLayFn vs_batch_layout = nullptr;

struct FilterTarget {
    ComPtr<ID3D11Resource> resource;
    hud_attachments::FilterProvenance provenance;
};
std::array<FilterTarget, 64> filter_targets;

struct FrameDraw {
    unsigned long long vs = 0;
    UINT bytes = 0;
    uint64_t owners = 0;
    uint64_t occupied = 0;
    bool can_capture = false;
    bool detached = false;
    int neg_row = -1;
    float neg_val = 0.0f;
};
FrameDraw frame_draws[64]{};
unsigned frame_draw_n = 0;
long frame_draw_seq = -1;

void record_frame_draw(unsigned long long vs, UINT bytes, const float* constants, uint64_t owners, uint64_t occupied, bool can_capture, bool detached) {
    if (frame_draw_seq != g_hudSeq) {
        frame_draw_seq = g_hudSeq;
        frame_draw_n = 0;
    }
    if (frame_draw_n >= 64) return;
    FrameDraw& fd = frame_draws[frame_draw_n++];
    fd = {vs, bytes, owners, occupied, can_capture, detached, -1, 0.0f};
    if (constants && bytes >= 16) {
        const int nf = static_cast<int>(bytes / 4);
        for (int i = 0; i < nf; ++i) {
            const float v = constants[i];
            if (v < -0.0001f && v > -0.01f) { fd.neg_row = i / 4; fd.neg_val = v; break; }
        }
    }
}

void dump_frame_draws(const char* label) {
    logf("=== HUD DRAW DUMP (%s, seq=%ld, recorded=%u, hdraws=%ld) ===", label, frame_draw_seq, frame_draw_n, f_hudFrameDraws);
    for (unsigned i = 0; i < frame_draw_n; ++i) {
        const auto& fd = frame_draws[i];
        logf("  [%02u] VS=%016llx B=%u cap=%d occ=%04llx own=%04llx det=%d neg=r%d:%.7f",
            i, fd.vs, fd.bytes, fd.can_capture ? 1 : 0,
            static_cast<unsigned long long>(fd.occupied & 0xffff),
            static_cast<unsigned long long>(fd.owners & 0xffff),
            fd.detached ? 1 : 0, fd.neg_row, fd.neg_val);
    }
}

bool ready() {
    if (!enabled) {
        const auto module = akvr_module();
        if (!module) return false;
        enabled = reinterpret_cast<Enabled>(GetProcAddress(module, "akvr_hud_attachment_frame_available"));
        request = reinterpret_cast<Request>(GetProcAddress(module, "akvr_hud_attachment_request"));
        part_key = reinterpret_cast<PartKey>(GetProcAddress(module, "akvr_hud_attachment_key"));
        vs_one_piece = reinterpret_cast<VsOneFn>(GetProcAddress(module, "akvr_vs_one_piece"));
        vs_batch_layout = reinterpret_cast<VsLayFn>(GetProcAddress(module, "akvr_vs_batch_layout"));
        if (enabled && request) logf("HUD attachment: shader-specific inputs, dynamic VS layouts, and exclusive filter texture ownership enabled");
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
        if (rounded >= 0 && rounded < slot_count && fabsf(value - hud_attachments::tag(static_cast<int>(rounded))) < 1.0e-7f)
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
        if (target.resource.Get() == resource.Get()) return active_tags(target.provenance.cached_owner());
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
    if (desc.Width > 4096 || desc.Height > 4096 || desc.MipLevels != 1 || desc.ArraySize != 1 ||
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
        return item.resource.Get() == resource.Get() && item.provenance.sequence >= 0;
    });
    if (target == filter_targets.end()) return;
    if (!classify_draw) { target->provenance.record(g_hudSeq, 0); return; }
    uint64_t owners = 0;
    const auto hash = vertex_hash(context);
    const auto layout = hud_attachments::draw_layout(hash);
    if (layout && g_vsCb0) {
        const auto& cb = cb_slot(g_vsCb0);
        if (cb.b == g_vsCb0) {
            const auto pieces = classify(layout, cb.m, cb.bytes);
            if (pieces.occupied && !pieces.unowned && __popcnt64(pieces.owners) == 1)
                owners = pieces.owners;
        }
    } else if (!layout && g_vsCb0) {
        const auto& cb = cb_slot(g_vsCb0);
        if (cb.b == g_vsCb0 && cb.bytes <= kCbShBytes) {
            // Vertex-color-only shader (599bd060016570bb) carries no cb0 tag; never poison a
            // scratch target with unknown=true even if it is the first draw into the surface.
            if (hash == 0x599bd060016570bbull) return;
            uint64_t found = active_tags(tags(cb.m, cb.bytes / 4));
            if (!found) {
                const int nr = static_cast<int>(cb.bytes / 16);
                for (int r = 0; r + 1 < nr && r < 64 && !found; ++r)
                    if (r != 5 && r != 6 && r != 7)
                        found = active_tags(faded_color_tag(cb.m + r * 4, cb.m + (r + 1) * 4));
            }
            if (__popcnt64(found) == 1) owners = found;
        }
    }
    if (!owners) owners = filter_reads(context);
    if (!owners && target->provenance.cached_owner()) {
        // Scaleform clears a scratch filter target (clear_filter) before reusing it for a new
        // widget. Once a single attached widget owns this cleared surface, an untagged sub-draw
        // inside the same filter pass (e.g. fd60f2d764b91756 gradient/mask/glow) belongs to that
        // same pass and must not poison provenance.
        return;
    }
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
    auto layout = hud_attachments::draw_layout(hash);
    if (!bytes) {
        static unsigned no_cb_logs = 0;
        if (g_vsCb0 && no_cb_logs < 16) {
            ++no_cb_logs;
            logf("HUD flash-diag: no cb0 shadow! vsCb0=%p slot_b=%p slot_bytes=%u VS=%016llx seq=%ld",
                (void*)g_vsCb0, (void*)cb.b, cb.bytes, hash, g_hudSeq);
        }
        return false;
    }
    bool dyn_one = false, dyn_batch = false;
    int dyn_lay[32]{};
    int dyn_rowW = -1;
    if (!layout) {
        ComPtr<ID3D11VertexShader> vsh;
        context->VSGetShader(vsh.GetAddressOf(), nullptr, nullptr);
        if (vsh && (hash >> 32) != 0x3b819a7eull) {
            if (vs_one_piece && vs_one_piece(vsh.Get())) dyn_one = true;
            else if (vs_batch_layout && vs_batch_layout(vsh.Get(), dyn_lay)) {
                dyn_batch = true;
                dyn_rowW = dyn_lay[5];
            }
        }
        if (!dyn_one && !dyn_batch) {
            // Even when a vertex shader has no known color-transform layout (e.g. a Scaleform
            // filter/cacheAsBitmap paste shader), check whether it is sampling an exclusively
            // owned filter scratch texture on SRV0 before giving up.
            const auto filter_owner = filter_reads(context);
            if (__popcnt64(filter_owner) == 1) {
                dyn_one = true;
            } else {
                record_frame_draw(hash, bytes, constants, 0, 1, can_capture, false);
                static unsigned long long seen[16]{};
                static unsigned count = 0;
                if (hash && count < 16 && active_tags(tags(constants, bytes / 4)) &&
                    std::find(seen, seen + count, hash) == seen + count) {
                    seen[count++] = hash;
                    logf("HUD attachment: no verified color layout for VS %016llx; keeping draw flat", hash);
                }
                return false;
            }
        }
    }
    WidgetPieces pieces;
    if (layout) {
        pieces = classify(layout, constants, bytes);
    } else if (dyn_one) {
        const int nr = static_cast<int>(bytes / 16);
        uint64_t owners = 0;
        for (int r = 0; r < nr && r < 64 && !owners; ++r) {
            if (r == 6 || r == 7) continue;
            owners = active_tags(tags(constants + r * 4, 4));
            if (!owners && r + 1 < nr && r != 5)
                owners = active_tags(faded_color_tag(constants + r * 4, constants + (r + 1) * 4));
        }
        pieces.occupied = 1;
        if (__popcnt64(owners) == 1) {
            unsigned long slot = 0;
            _BitScanForward64(&slot, owners);
            pieces.by_owner[slot] = 1;
            pieces.owners = owners;
        } else {
            pieces.unowned = 1;
        }
    } else if (dyn_batch) {
        const int rowX = dyn_lay[0], rowY = dyn_lay[1], st = dyn_lay[2], np = dyn_lay[6];
        const int lim = (std::min)(static_cast<int>(bytes / 16), dyn_lay[3]);
        layout.x = rowX; layout.y = rowY; layout.stride = st;
        for (int k = 0; k < 64; ++k) {
            bool inside = rowX + k * st < lim && rowY + k * st < lim && (dyn_rowW < 0 || dyn_rowW + k * st < lim);
            for (int q = 0; q < np && inside; ++q) inside = dyn_lay[7 + q] + k * dyn_lay[19 + q] < lim;
            if (!inside) break;
            const float* x = constants + (rowX + k * st) * 4;
            const float* y = constants + (rowY + k * st) * 4;
            if (!x[0] && !x[1] && !x[3] && !y[0] && !y[1] && !y[3]) continue;
            const auto piece = uint64_t{1} << k;
            pieces.occupied |= piece;
            uint64_t owners = 0;
            for (int q = 0; q < np && !owners; ++q) {
                const int pr = dyn_lay[7 + q];
                if (pr == rowX || pr == rowY || pr == dyn_rowW) continue;
                const int r = pr + k * dyn_lay[19 + q];
                if (r < 0 || r >= lim) continue;
                owners = active_tags(tags(constants + r * 4, 4));
                if (!owners && r + 1 < lim)
                    owners = active_tags(faded_color_tag(constants + r * 4, constants + (r + 1) * 4));
                if (!owners && r > 0)
                    owners = active_tags(faded_color_tag(constants + r * 4, constants + (r - 1) * 4));
            }
            if (__popcnt64(owners) != 1) {
                pieces.unowned |= piece;
                continue;
            }
            unsigned long slot = 0;
            _BitScanForward64(&slot, owners);
            pieces.by_owner[slot] |= piece;
            pieces.owners |= owners;
        }
    }
    if (!pieces.owners && (!layout.stride || layout.filter_paste || dyn_one) && pieces.occupied) {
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
    if (!raw || !occupied) {
        record_frame_draw(hash, bytes, constants, 0, occupied, can_capture, false);
        static unsigned miss_tag_logs = 0;
        if (!raw && miss_tag_logs < 16 && bytes >= 16) {
            const uint64_t any = active_tags(tags(constants, bytes / 4));
            if (any) {
                ++miss_tag_logs;
                logf("HUD flash-diag: tagged cb0 MISSED classify! VS=%016llx bytes=%u any=%016llx lay=%d dyn1=%d dynB=%d seq=%ld",
                    hash, bytes, static_cast<unsigned long long>(any), layout ? 1 : 0, dyn_one ? 1 : 0, dyn_batch ? 1 : 0, g_hudSeq);
            }
        }
        return false;
    }
    if (!can_capture) {
        // Protected layer draw (world marker/reticle). Only mark incomplete if this slot has
        // no valid captured draws yet, so a single mixed marker draw never flickers the widget.
        uint64_t uncaptured = 0;
        uint64_t scan = raw;
        while (scan) {
            unsigned long s = 0;
            _BitScanForward64(&s, scan);
            scan &= scan - 1;
            if (!frame_capture(s).draws) uncaptured |= uint64_t{1} << s;
        }
        if (uncaptured) missed(uncaptured, "draw already routed to a protected HUD layer");
        return false;
    }

    ComPtr<ID3D11RenderTargetView> bound;
    ComPtr<ID3D11DepthStencilView> depth;
    context->OMGetRenderTargets(1, bound.GetAddressOf(), depth.GetAddressOf());
    if (bound.Get() != g_hudRTV) { missed(raw, "unexpected render target"); return false; }
    ID3D11Buffer* game = split_source ? split_source : g_vsCb0;
    ID3D11Buffer* split = nullptr;
    if (layout.stride) {
        D3D11_BUFFER_DESC desc{};
        game->GetDesc(&desc);
        // Use sub-buffer slot 2 so we never overwrite mk_split_draw's split_source (slot 0).
        if ((!split_source && desc.ByteWidth > bytes) || !(split = mk_sub_buffer(context, bytes, 2))) {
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
                if (dyn_rowW >= 0) memset(copy + (dyn_rowW + i * layout.stride) * 4, 0, 16);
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
    if (!extra_draw) { record_frame_draw(hash, bytes, constants, pieces.owners, occupied, can_capture, false); return false; }
    record_frame_draw(hash, bytes, constants, pieces.owners, occupied, can_capture, remaining != occupied);
    issue(g_hudRTV, remaining);
    o_OMSetRT(context, 1, &g_hudRTV, depth.Get());
    o_VSCB(context, 0, 1, &game);
    return true;
}

// Returns true when this HUD draw exclusively belongs to an active attached widget (either via its
// verified cached filter texture on SRV slot 0, or via an exact attachment tag in cb0 without any
// marker/scan/aim tag). Used by mk_route_begin() so world-marker / aim-reticle scratch heuristics
// never steal attached HUD widgets (which would otherwise cause alternating flat/attached flicker).
bool owns_exclusive(ID3D11DeviceContext* context, float mk_tag, float scan_tag, float aim_tag) {
    if (!g_hudBound || !ready()) return false;
    sync_source();
    if (filter_reads(context)) return true;
    const auto& cb = cb_slot(g_vsCb0);
    if (!g_vsCb0 || cb.b != g_vsCb0 || cb.bytes < 16 || cb.bytes > kCbShBytes) return false;
    const auto layout = hud_attachments::draw_layout(vertex_hash(context));
    if (layout) {
        const auto pieces = classify(layout, cb.m, cb.bytes);
        if (pieces.owners && !pieces.unowned) return true;
        if (!pieces.owners) return false;
    }
    const int n = static_cast<int>(cb.bytes / 4);
    uint64_t found = active_tags(tags(cb.m, n));
    if (!found) {
        const int nr = static_cast<int>(cb.bytes / 16);
        for (int r = 0; r + 1 < nr && r < 64 && !found; ++r)
            if (r != 5 && r != 6 && r != 7)
                found = active_tags(faded_color_tag(cb.m + r * 4, cb.m + (r + 1) * 4));
    }
    if (!found) return false;
    for (int i = 0; i < n; ++i) {
        const float v = cb.m[i];
        if ((mk_tag != 0.0f && fabsf(v - mk_tag) < 1.0e-6f) ||
            (scan_tag != 0.0f && fabsf(v - scan_tag) < 1.0e-6f) ||
            (aim_tag != 0.0f && fabsf(v - aim_tag) < 1.0e-6f))
            return false;
    }
    return true;
}

volatile LONGLONG widget_capture_until = 0;
volatile LONG widget_export_requested = 0;
volatile LONG widget_detective_mode = 0;

struct WidgetPreview {
    ComPtr<ID3D11Texture2D> image;
    wchar_t name[48]{};
    long sequence = 0;
};

WidgetPreview widget_previews[24];
unsigned widget_preview_count = 0;
ComPtr<ID3D11Texture2D> widget_preview_source;

bool queue_widget_preview(ID3D11Texture2D* texture, const wchar_t* name) {
    if (!texture || widget_preview_count >= ARRAYSIZE(widget_previews)) return false;
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    if (desc.Width < 2 || desc.Height < 2) return false;
    UINT support = 0;
    if (FAILED(g_dev->CheckFormatSupport(desc.Format, &support)) ||
        !(support & D3D11_FORMAT_SUPPORT_MIP_AUTOGEN)) return false;
    D3D11_TEXTURE2D_DESC source_desc{};
    if (widget_preview_source) widget_preview_source->GetDesc(&source_desc);
    if (!widget_preview_source || source_desc.Width != desc.Width ||
        source_desc.Height != desc.Height || source_desc.Format != desc.Format) {
        source_desc = desc;
        source_desc.MipLevels = 2;
        source_desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        source_desc.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
        if (FAILED(g_dev->CreateTexture2D(&source_desc, nullptr,
            widget_preview_source.ReleaseAndGetAddressOf()))) return false;
    }
    ComPtr<ID3D11ShaderResourceView> srv;
    if (FAILED(g_dev->CreateShaderResourceView(widget_preview_source.Get(), nullptr, srv.GetAddressOf())))
        return false;
    desc.Width /= 2;
    desc.Height /= 2;
    desc.BindFlags = 0;
    auto& preview = widget_previews[widget_preview_count];
    if (FAILED(g_dev->CreateTexture2D(&desc, nullptr, preview.image.GetAddressOf()))) return false;
    g_gameCtx->CopySubresourceRegion(widget_preview_source.Get(), 0, 0, 0, 0, texture, 0, nullptr);
    g_gameCtx->GenerateMips(srv.Get());
    g_gameCtx->CopySubresourceRegion(preview.image.Get(), 0, 0, 0, 0, widget_preview_source.Get(), 1, nullptr);
    wcscpy_s(preview.name, name);
    preview.sequence = g_hudSeq;
    ++widget_preview_count;
    return true;
}

void record_widget_previews() {
    const auto deadline = static_cast<uint64_t>(InterlockedCompareExchange64(&widget_capture_until, 0, 0));
    const auto now = GetTickCount64();
    if (!deadline || !g_hudTex || !g_gameCtx || !part_key) return;
    static uint64_t session = 0, next_sample = 0;
    static long last_sequence = -1;
    static int last_detective_state = -1;
    static bool recorded_visible[slot_count]{};
    static uint64_t next_bar_pair = 0;
    static unsigned bar_pairs = 0;
    static_assert(hud_attachments::kHealthAuditCount <= 32);
    static uint32_t health_children_recorded = 0;
    static int last_health_child = -1;
    static long health_child_first_sequence = 0;
    if (deadline != session) {
        for (auto& preview : widget_previews) preview = {};
        widget_preview_count = 0;
        session = deadline;
        next_sample = 0;
        last_sequence = -1;
        last_detective_state = -1;
        next_bar_pair = 0;
        bar_pairs = 0;
        health_children_recorded = 0;
        last_health_child = -1;
        memset(recorded_visible, 0, sizeof(recorded_visible));
    }
    if (now >= deadline) {
        widget_preview_source.Reset();
        if (!InterlockedExchange(&widget_export_requested, 0)) return;
        for (unsigned i = 0; i < widget_preview_count; ++i) {
            auto& preview = widget_previews[i];
            char tag[64];
            sprintf_s(tag, "%llu_%ld", static_cast<unsigned long long>(session), preview.sequence);
            save_bmp(g_gameCtx, preview.image.Get(), 0, -1, preview.name, false, tag);
            preview = {};
        }
        logf("HUD widget capture exported %u previews", widget_preview_count);
        widget_preview_count = 0;
        return;
    }
    if (last_sequence == g_hudSeq || !f_hudFrameDraws) return;
    last_sequence = g_hudSeq;
    if (widget_preview_count >= ARRAYSIZE(widget_previews)) return;
    const bool sample = now >= next_sample;
    char tag[64];
    sprintf_s(tag, "%llu_%ld", static_cast<unsigned long long>(session), g_hudSeq);
    if (InterlockedCompareExchange(&widget_detective_mode, 0, 0)) {
        const int active = akn_detective_active();
        const bool has_point = g_scanWok != 0;
        const int state = active | (has_point ? 2 : 0);
        if (!sample && (last_detective_state == state || now + 3000 < next_sample)) return;
        last_detective_state = state;
        next_sample = now + 4000;
        const unsigned before = widget_preview_count;
        queue_widget_preview(g_hudTex, L"detective_headset");
        if (g_mkEye && g_mkEyeTex[0] && g_mkEyeTex[1] && g_markSheet) {
            queue_widget_preview(g_mkEyeTex[0], L"detective_markers_left");
            queue_widget_preview(g_mkEyeTex[1], L"detective_markers_right");
        } else if (g_markSheet) {
            queue_widget_preview(g_mkTex, L"detective_markers");
        }
        queue_widget_preview(g_pair, L"detective_world_pair");
        logf("Detective HUD preview: capture=%s detective=%d pair=%ld images=%u scan=%d world=(%.3f,%.3f,%.3f) sheet=(%.5f,%.5f)",
            tag, active, g_pairSeq, widget_preview_count - before, has_point,
            g_scanWpub[0], g_scanWpub[1], g_scanWpub[2], g_scanSheet[0], g_scanSheet[1]);
        return;
    }
    char child_key[96]{};
    int child_index = -1;
    if (part_key(hud_attachments::kHealthXpSlot, child_key, sizeof(child_key)) &&
        sscanf_s(child_key, "mod/HUD/1/Child/%d", &child_index) == 1) {
        if (child_index < 0 || child_index >= hud_attachments::kHealthAuditCount) return;
        if (last_health_child != child_index) {
            last_health_child = child_index;
            health_child_first_sequence = g_hudSeq;
        }
        const auto& child = captures[hud_attachments::kHealthXpSlot];
        if (g_hudSeq - health_child_first_sequence >= 3 &&
            !(health_children_recorded & (1u << child_index)) && child.sequence == g_hudSeq &&
            child.draws && child.detached && !child.incomplete && child.texture) {
            wchar_t name[48];
            const bool branch = child_index >= hud_attachments::kHealthAuditInnerCount;
            const int index = branch ? child_index - hud_attachments::kHealthAuditInnerCount : child_index;
            swprintf_s(name, branch ? L"widget_health_branch_%02d" : L"widget_health_child_%02d", index);
            if (queue_widget_preview(child.texture.Get(), name)) {
                health_children_recorded |= 1u << child_index;
                logf("HUD Extra 1 preview: capture=%s %s=%d draws=%u",
                     tag, branch ? "branch" : "child", index, child.draws);
            }
        }
        return;
    }
    if (bar_pairs < 3 && now >= next_bar_pair) {
        for (int slot = 0; slot < slot_count; ++slot) {
            const auto& cap = captures[slot];
            if (cap.sequence != g_hudSeq || !cap.draws || cap.incomplete || !cap.texture) continue;
            char key[96]{};
            if (!part_key(slot, key, sizeof(key)) || strcmp(key, "mod/GrappleSegmentedBar")) continue;
            const bool bar = queue_widget_preview(cap.texture.Get(), L"widget_grapple_attached");
            const bool flat = queue_widget_preview(g_hudTex, L"widget_grapple_flat");
            logf("Segmented grapple pair: capture=%s slot=%d draws=%u detached=%d bar=%d flat=%d",
                tag, slot, cap.draws, cap.detached, bar, flat);
            ++bar_pairs;
            next_bar_pair = now + 250;
            break;
        }
    }
    // Leave room for a matched bar/flat pair even if other widgets flash repeatedly.
    const unsigned regular_limit = static_cast<unsigned>(ARRAYSIZE(widget_previews)) - 2 * (3 - bar_pairs);
    if (sample && widget_preview_count < regular_limit) {
        next_sample = now + 4000;
        queue_widget_preview(g_hudTex, L"widget_sheet");
    }
    for (int slot = 0; slot < slot_count && widget_preview_count < regular_limit; ++slot) {
        char key[96]{};
        if (!part_key(slot, key, sizeof(key))) continue;
        if (strcmp(key, "mod/HUD/1") && strcmp(key, "mod/HUD/2") &&
            strncmp(key, "mod/Targets/", 12) && strcmp(key, "mod/OverheadGrapple")) continue;
        const auto& cap = captures[slot];
        const bool visible = cap.sequence == g_hudSeq && cap.draws && !cap.incomplete && cap.texture;
        const bool new_appearance = visible && !recorded_visible[slot];
        recorded_visible[slot] = visible;
        if (!visible || (!sample && !new_appearance)) continue;
        wchar_t name[48];
        swprintf_s(name, L"widget_slot%d", slot);
        if (!queue_widget_preview(cap.texture.Get(), name)) continue;
        logf("HUD widget preview: capture=%s slot=%d key=%s draws=%u detached=%d",
             tag, slot, key, cap.draws, cap.detached);
    }
}

void retire() {
    static unsigned prev_draws[slot_count]{};
    static bool prev_det[slot_count]{};
    static unsigned flash_logs = 0;
    const bool is_ready = ready();
    static unsigned drop_dumps = 0;
    for (int slot = 0; slot < slot_count; ++slot) {
        const int req = request ? request(slot) : 0;
        const auto& cap = captures[slot];
        const bool cur_ok = (cap.sequence == g_hudSeq && cap.draws > 0);
        const bool cur_det = cur_ok && cap.detached;
        if (req != 0 && flash_logs < 40 && ((prev_draws[slot] > 0 && !cur_ok) || (prev_det[slot] && !cur_det))) {
            ++flash_logs;
            char key[96]{};
            if (part_key) part_key(slot, key, sizeof(key));
            logf("HUD flash-diag: slot=%d (%s) seq=%ld cap_seq=%ld draws=%u prev=%u det=%d inc=%d req=%d ready=%d hdraws=%ld",
                slot, key[0] ? key : "?", g_hudSeq, cap.sequence, cap.draws, prev_draws[slot],
                cap.detached ? 1 : 0, cap.incomplete ? 1 : 0, req, is_ready ? 1 : 0, f_hudFrameDraws);
            if (!cur_ok && g_hudSeq > 700 && drop_dumps < 2 && f_hudFrameDraws >= 10) {
                ++drop_dumps;
                dump_frame_draws(key[0] ? key : "GP-DROP");
            }
        }
        prev_draws[slot] = cur_ok ? cap.draws : 0;
        prev_det[slot] = cur_det;
    }
    record_widget_previews();
    for (auto& capture : captures) {
        if (capture.texture && static_cast<unsigned>(g_hudSeq) - static_cast<unsigned>(capture.sequence) > 600)
            capture = {};
    }
}
} // namespace attachment_capture

static uint64_t arm_widget_capture(bool detective) {
    InterlockedExchange(&attachment_capture::widget_export_requested, 0);
    InterlockedExchange(&attachment_capture::widget_detective_mode, detective ? 1 : 0);
    const auto deadline = GetTickCount64() + 20000;
    InterlockedExchange64(&attachment_capture::widget_capture_until, static_cast<LONGLONG>(deadline));
    return deadline;
}

extern "C" __declspec(dllexport) uint64_t akn_hud_widget_capture_arm() {
    return arm_widget_capture(false);
}

extern "C" __declspec(dllexport) uint64_t akn_hud_detective_capture_arm() {
    return arm_widget_capture(true);
}

extern "C" __declspec(dllexport) void akn_hud_widget_capture_export() {
    InterlockedExchange(&attachment_capture::widget_export_requested, 1);
}

extern "C" __declspec(dllexport) int akn_hud_attachment_image(int slot, long sequence, hud_attachments::Image* result) {
    if (!result || slot < 0 || slot >= hud_attachments::slot_count || attachment_capture::source != g_hudTex) return 0;
    const auto& capture = attachment_capture::captures[slot];
    const bool exact = capture.sequence == sequence && (capture.draws || capture.incomplete);
    // Tolerate a +/-1 frame race between the render thread's g_hudSeq and the present thread's
    // akn_get_hud(&sequence) snapshot whenever the slot holds a complete captured texture.
    const long diff = capture.sequence - sequence;
    const bool adj_complete = (diff == -1 || diff == 1) && capture.draws > 0 && !capture.incomplete && capture.texture;
    if (!exact && !adj_complete) return 0;
    *result = {capture.texture.Get(), capture.draws, capture.detached, capture.incomplete};
    return 1;
}

extern "C" __declspec(dllexport) int akn_hud_attachment_is_hud_bound() {
    return (g_gameCtx && (g_hudBound || g_hudPhase) && g_hudTex && g_hudRTV && !g_hudDef) ? 1 : 0;
}

extern "C" __declspec(dllexport) int akn_hud_attachment_begin_pass(int slot, int detached) {
    if (!g_gameCtx || (!g_hudBound && !g_hudPhase && !g_inAttachPass) || !g_hudTex || !g_hudRTV || g_hudDef) return 0;
    if (slot < 0 || slot >= hud_attachments::slot_count) return 0;
    // Ensure the current frame's HUD sheet/DSV clear and g_hudSeq increment have run before
    // stamping capture.sequence = g_hudSeq or binding g_hudDSV for stencil-masked widgets.
    if (g_hudClearPending) hud_ready(g_gameCtx);
    attachment_capture::sync_source();
    auto& capture = attachment_capture::frame_capture(slot);
    if (!attachment_capture::image_ready(g_gameCtx, capture, detached ? 2 : 1)) return 0;
    if (capture.cleared_sequence != g_hudSeq) {
        const float transparent[4]{};
        o_ClearRTV(g_gameCtx, capture.target.Get(), transparent);
        capture.cleared_sequence = g_hudSeq;
    }
    capture.detached = detached != 0;
    capture.incomplete = false;
    g_inAttachPass = true;
    g_attachPassRTV = capture.target.Get();
    g_attachPassDraws = 0;
    ID3D11RenderTargetView* rtv = g_attachPassRTV;
    o_OMSetRT(g_gameCtx, 1, &rtv, g_hudDSV);
    g_hudBound = true;
    hudvp_apply(g_gameCtx, true);
    if (o_Blend && g_reqValid && g_hudBlend)
        o_Blend(g_gameCtx, blend_variant(g_gameCtx, g_reqBlend), g_reqFactor, g_reqMask);
    return 1;
}

extern "C" __declspec(dllexport) int akn_hud_attachment_end_pass(int slot) {
    const int draws = static_cast<int>(g_attachPassDraws);
    g_inAttachPass = false;
    g_attachPassRTV = nullptr;
    if (g_gameCtx && g_hudRTV) {
        ID3D11RenderTargetView* rtv = g_hudRTV;
        o_OMSetRT(g_gameCtx, 1, &rtv, g_hudDSV);
        g_hudBound = true;
        hudvp_apply(g_gameCtx, true);
        if (o_Blend && g_reqValid && g_hudBlend)
            o_Blend(g_gameCtx, blend_variant(g_gameCtx, g_reqBlend), g_reqFactor, g_reqMask);
    }
    if (slot >= 0 && slot < hud_attachments::slot_count) {
        auto& capture = attachment_capture::captures[slot];
        if (capture.sequence == g_hudSeq) {
            capture.draws += g_attachPassDraws;
            capture.incomplete = false;
        }
    }
    return draws;
}
