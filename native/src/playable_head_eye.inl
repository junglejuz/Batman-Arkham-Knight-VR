// Draw only the visible index ranges in the local player's main eye passes.
// Keep the game's mesh, animation, shadow maps and scene captures intact.
namespace playable_head {
struct Span { UINT start, count; };
struct Section { UINT start, count, firstSpan, numSpans, visibleCount; };
struct Mesh { const char* name; UINT total, firstSection, numSections; };
#include "playable_head_sections.inl"

constexpr size_t words = (std::size(meshes) + 63) / 64;
std::atomic<uint64_t> active[words]{};
extern "C" __declspec(dllexport) int akvr_eye_head_mesh(const char* name) {
    for (size_t i = 0; name && i < std::size(meshes); ++i)
        if (!_stricmp(name, meshes[i].name)) return static_cast<int>(i);
    return -1;
}
extern "C" __declspec(dllexport) void akvr_eye_head_set(const unsigned* ids, unsigned count) {
    uint64_t mask[words]{};
    for (unsigned i = 0; ids && i < count; ++i) {
        const size_t first = ids[i];
        if (first >= std::size(meshes)) continue;
        for (size_t lod = first; lod < std::size(meshes) && !strcmp(meshes[lod].name, meshes[first].name); ++lod)
            mask[lod/64] |= uint64_t{1} << (lod%64);
    }
    for (size_t w = 0; w < words; ++w) active[w].store(mask[w], std::memory_order_relaxed);
}
using Microsoft::WRL::ComPtr;
struct Packed {
    ComPtr<ID3D11Buffer> original, visible;
    const Mesh* mesh = nullptr;
    UINT stride = 0;
    bool pending = false;
};
std::mutex bufferLock;
Packed buffers[16];
size_t nextBuffer = 0;
std::atomic<bool> workPending{false};

// Only the render thread submits the one-time copies, before recording the next eye.
void prepare(ID3D11DeviceContext* context) {
    if (!context || !workPending.exchange(false)) return;
    const std::lock_guard lock(bufferLock);
    for (auto& p : buffers) {
        if (!p.pending) continue;
        p.pending = false;
        D3D11_BUFFER_DESC desc{};
        p.original->GetDesc(&desc);
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_INDEX_BUFFER;
        desc.CPUAccessFlags = desc.MiscFlags = desc.StructureByteStride = 0;
        ComPtr<ID3D11Device> device;
        context->GetDevice(device.GetAddressOf());
        if (FAILED(device->CreateBuffer(&desc, nullptr, p.visible.GetAddressOf()))) continue;
        for (UINT i = 0; i < p.mesh->numSections; ++i) {
            const auto& section = sections[p.mesh->firstSection + i];
            UINT dest = section.start * p.stride;
            if (section.numSpans <= 2) continue;
            for (UINT j = 0; j < section.numSpans; ++j) {
                const auto span = spans[section.firstSpan + j];
                D3D11_BOX box{span.start * p.stride, 0, 0, (span.start + span.count) * p.stride, 1, 1};
                context->CopySubresourceRegion(p.visible.Get(), 0, dest, 0, 0, p.original.Get(), 0, &box);
                dest += span.count * p.stride;
            }
        }
    }
}

ComPtr<ID3D11Buffer> packed(ID3D11Buffer* original, const Mesh& mesh, UINT stride) {
    const std::lock_guard lock(bufferLock);
    for (const auto& p : buffers)
        if (p.original.Get() == original && p.mesh == &mesh && p.stride == stride) return p.visible;
    auto& p = buffers[nextBuffer++ % std::size(buffers)];
    p.visible.Reset();
    p.original = original;
    p.mesh = &mesh;
    p.stride = stride;
    p.pending = true;
    workPending.store(true);
    return {};
}

bool mainColorPass(ID3D11DeviceContext* c) {
    ComPtr<ID3D11RenderTargetView> target;
    c->OMGetRenderTargets(1, target.GetAddressOf(), nullptr);
    if (!target) return false;
    D3D11_VIEWPORT viewport{};
    UINT count = 1;
    c->RSGetViewports(&count, &viewport);
    if (!count || viewport.Width < 1 || viewport.Height < 1) return false;
    UINT width = 0, height = 0;
    akn_dlss_render_size(g_cowlTestEye, width, height);
    if (width && height && (std::abs(viewport.Width - width) > 1.f || std::abs(viewport.Height - height) > 1.f))
        return false;
    void* frames[16];
    const auto n = RtlCaptureStackBackTrace(1, 16, frames, nullptr);
    for (USHORT i = 0; i < n; ++i) {
        const auto caller = reinterpret_cast<uintptr_t>(frames[i]) - g_base;
        if (caller == 0x811232 || caller == 0x846A5C || caller == 0x857DF1 ||
            caller == 0x855E93 || caller == 0x7D961B) return true;
    }
    return false;
}

template<class Draw>
bool draw(ID3D11DeviceContext* c, UINT start, UINT count, INT base, bool deferred, Draw submit) {
    if (g_cowlTestEye < 0 || where_now(deferred) != g_cowlTestEye || base != 0) return false;
    for (size_t w = 0; w < words; ++w) {
        auto mask = active[w].load(std::memory_order_relaxed);
        while (mask) {
            unsigned long bit;
            _BitScanForward64(&bit, mask);
            mask &= mask - 1;
            const auto& mesh = meshes[w * 64 + bit];
            for (UINT s = 0; s < mesh.numSections; ++s) {
                const auto& part = sections[mesh.firstSection + s];
                if (start != part.start || count != part.count) continue;
                ComPtr<ID3D11Buffer> ib;
                DXGI_FORMAT format{};
                UINT offset{};
                c->IAGetIndexBuffer(ib.GetAddressOf(), &format, &offset);
                UINT stride = format == DXGI_FORMAT_R16_UINT ? 2 : format == DXGI_FORMAT_R32_UINT ? 4 : 0;
                if (!ib || !stride || offset) continue;
                D3D11_BUFFER_DESC desc{};
                ib->GetDesc(&desc);
                if (desc.ByteWidth != mesh.total * stride || !mainColorPass(c)) continue;
                if (part.numSpans <= 2) {
                    for (UINT i = 0; i < part.numSpans; ++i) {
                        const auto span = spans[part.firstSpan + i];
                        submit(span.count, span.start);
                    }
                } else {
                    auto filtered = packed(ib.Get(), mesh, stride);
                    if (!filtered) return false;
                    c->IASetIndexBuffer(filtered.Get(), format, 0);
                    submit(part.visibleCount, start);
                    c->IASetIndexBuffer(ib.Get(), format, 0);
                }
                return true;
            }
        }
    }
    return false;
}
} // namespace playable_head
