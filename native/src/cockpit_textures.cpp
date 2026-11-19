#include "cockpit_textures.h"
#include "mk2_wheel_geometry.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <vector>
#include <wrl/client.h>

namespace cockpit_textures {
namespace {
using Microsoft::WRL::ComPtr;
struct Replacement {
    const wchar_t* file;
    const char* label;
    uint64_t hash;
    ComPtr<ID3D11ShaderResourceView> linear, srgb;
    unsigned loggedEyes = 0;
};
Replacement maps[] = {
    {L"cockpit-D.dds", "color", 0x2f57c37a4a0d58faull},
    {L"cockpit-N.dds", "normal", 0x52c2a059a0db9a5full},
};
struct Candidate {
    ComPtr<ID3D11Texture2D> texture, staging;
    unsigned mip;
    uint64_t lastSeen;
    bool checked = false;
    Replacement* replacement = nullptr;
};
std::vector<Candidate> candidates;
std::atomic<bool> active{false};
std::mutex mutex;

bool bc1(DXGI_FORMAT format) {
    return format == DXGI_FORMAT_BC1_TYPELESS || format == DXGI_FORMAT_BC1_UNORM ||
           format == DXGI_FORMAT_BC1_UNORM_SRGB;
}

bool load_map(ID3D11Device* device, const std::filesystem::path& path, Replacement& map) {
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    if (!file) return false;
    constexpr UINT size = 2048, mips = 12;
    constexpr uint32_t dxt1 = 0x31545844, dx10 = 0x30315844;
    const auto fileSize = file.tellg();
    if (fileSize < 128 || fileSize > 3000000) return false;
    std::vector<uint8_t> bytes(static_cast<size_t>(fileSize));
    file.seekg(0);
    if (!file.read(reinterpret_cast<char*>(bytes.data()), bytes.size())) return false;
    auto field = [&](unsigned offset) { uint32_t v; std::memcpy(&v, bytes.data() + offset, 4); return v; };
    if (field(0) != 0x20534444 || field(4) != 124 || field(12) != size || field(16) != size ||
        field(28) != mips || field(76) != 32) return false;
    size_t start = 128;
    if (field(84) == dx10) {
        if (bytes.size() < 148 || !bc1(DXGI_FORMAT(field(128))) || field(132) != 3 ||
            field(136) != 0 || field(140) != 1) return false;
        start += 20;
    } else if (field(84) != dxt1) return false;
    std::array<D3D11_SUBRESOURCE_DATA, mips> data{};
    for (UINT mip = 0; mip < mips; ++mip) {
        const UINT blocks = ((size >> mip) + 3) / 4;
        const UINT pitch = blocks * 8, length = blocks * pitch;
        if (start + length > bytes.size()) return false;
        data[mip] = {bytes.data() + start, pitch, length};
        start += length;
    }
    if (start != bytes.size()) return false;
    const D3D11_TEXTURE2D_DESC desc{size, size, mips, 1, DXGI_FORMAT_BC1_TYPELESS,
        {1, 0}, D3D11_USAGE_IMMUTABLE, D3D11_BIND_SHADER_RESOURCE, 0, 0};
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(device->CreateTexture2D(&desc, data.data(), texture.GetAddressOf()))) return false;
    D3D11_SHADER_RESOURCE_VIEW_DESC view{};
    view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    view.Texture2D.MipLevels = mips;
    view.Format = DXGI_FORMAT_BC1_UNORM;
    if (FAILED(device->CreateShaderResourceView(texture.Get(), &view, map.linear.GetAddressOf()))) return false;
    view.Format = DXGI_FORMAT_BC1_UNORM_SRGB;
    if (FAILED(device->CreateShaderResourceView(texture.Get(), &view, map.srgb.GetAddressOf()))) {
        map.linear.Reset();
        return false;
    }
    return true;
}

void resolve(ID3D11Device* device, ID3D11DeviceContext* context, Candidate& candidate, Log log) {
    if (!candidate.staging) {
        D3D11_TEXTURE2D_DESC desc{};
        candidate.texture->GetDesc(&desc);
        desc.Width = desc.Height = 1024;
        desc.MipLevels = 1;
        desc.BindFlags = desc.MiscFlags = 0;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, candidate.staging.GetAddressOf()))) {
            candidate.checked = true;
            return;
        }
        context->CopySubresourceRegion(candidate.staging.Get(), 0, 0, 0, 0,
            candidate.texture.Get(), candidate.mip, nullptr);
        return;
    }
    D3D11_MAPPED_SUBRESOURCE data{};
    const HRESULT result = context->Map(candidate.staging.Get(), 0, D3D11_MAP_READ,
        D3D11_MAP_FLAG_DO_NOT_WAIT, &data);
    if (result == DXGI_ERROR_WAS_STILL_DRAWING) return;
    candidate.checked = true;
    if (SUCCEEDED(result)) {
        uint64_t hash = 0xcbf29ce484222325ull;
        const auto* pixels = static_cast<const uint8_t*>(data.pData);
        for (unsigned row = 0; row < 256; ++row)
            for (unsigned byte = 0; byte < 2048; ++byte)
                hash = (hash ^ pixels[row * data.RowPitch + byte]) * 0x100000001b3ull;
        context->Unmap(candidate.staging.Get(), 0);
        for (auto& map : maps) {
            if (map.linear && hash == map.hash) {
                candidate.replacement = &map;
                log("MK2 cockpit 2K: matched stock %s mip", map.label);
                break;
            }
        }
    }
    candidate.staging.Reset();
}

Replacement* identify(ID3D11ShaderResourceView* view, DXGI_FORMAT& format) {
    if (!view) return nullptr;
    D3D11_SHADER_RESOURCE_VIEW_DESC srv{};
    view->GetDesc(&srv);
    format = srv.Format;
    if (srv.ViewDimension != D3D11_SRV_DIMENSION_TEXTURE2D || !bc1(format)) return nullptr;
    ComPtr<ID3D11Resource> resource;
    view->GetResource(resource.GetAddressOf());
    ComPtr<ID3D11Texture2D> texture;
    if (!resource || FAILED(resource.As(&texture))) return nullptr;
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    if (!bc1(desc.Format) || desc.Width != desc.Height || desc.ArraySize != 1 ||
        desc.SampleDesc.Count != 1 || desc.Width < 1024 || desc.Width > 4096) return nullptr;
    unsigned mip = srv.Texture2D.MostDetailedMip;
    while (mip < desc.MipLevels && (desc.Width >> mip) > 1024) ++mip;
    if (mip >= desc.MipLevels || (desc.Width >> mip) != 1024) return nullptr;
    const auto now = GetTickCount64();
    for (auto& candidate : candidates) {
        if (candidate.texture.Get() == texture.Get() && candidate.mip == mip) {
            candidate.lastSeen = now;
            return candidate.replacement;
        }
    }
    if (candidates.size() < 48) candidates.push_back({texture, {}, mip, now});
    return nullptr;
}
} // namespace

void prepare(ID3D11Device* device, const wchar_t* directory, Log log) {
    if (!device) return;
    static ID3D11Device* loaded = nullptr;
    std::lock_guard<std::mutex> lock(mutex);
    if (loaded != device) {
        loaded = device;
        active = false;
        candidates.clear();
        const auto path = std::filesystem::path(directory) / L"cockpit-2k";
        for (auto& map : maps) {
            map.linear.Reset();
            map.srgb.Reset();
            map.loggedEyes = 0;
            if (load_map(device, path / map.file, map)) {
                active = true;
                log("MK2 cockpit 2K: loaded %s DDS with full mip chain", map.label);
            }
        }
    }
    if (!active) return;
    const auto now = GetTickCount64();
    candidates.erase(std::remove_if(candidates.begin(), candidates.end(),
        [=](const Candidate& candidate) { return now - candidate.lastSeen > 10000; }), candidates.end());
    unsigned budget = 2;
    ComPtr<ID3D11DeviceContext> context;
    for (auto& candidate : candidates) {
        if (candidate.checked) continue;
        if (!context) device->GetImmediateContext(context.GetAddressOf());
        resolve(device, context.Get(), candidate, log);
        if (--budget == 0) break;
    }
}

bool enabled() { return active.load(); }

Draw::Draw(ID3D11DeviceContext* context, int eye, Log log) : context_(context) {
    ComPtr<ID3D11Buffer> index;
    DXGI_FORMAT indexFormat = DXGI_FORMAT_UNKNOWN;
    UINT offset = 0;
    context->IAGetIndexBuffer(index.GetAddressOf(), &indexFormat, &offset);
    if (!index || indexFormat != DXGI_FORMAT_R32_UINT || offset) return;
    D3D11_BUFFER_DESC desc{};
    index->GetDesc(&desc);
    if (desc.ByteWidth != mk2_wheel::indexCount * sizeof(uint32_t)) return;

    std::lock_guard<std::mutex> lock(mutex);
    std::array<ID3D11ShaderResourceView*, slotCount> views{};
    context->PSGetShaderResources(0, slotCount, views.data());
    for (UINT slot = 0; slot < slotCount; ++slot) {
        if (!views[slot]) continue;
        DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
        auto* map = identify(views[slot], format);
        if (!map) { views[slot]->Release(); continue; }
        auto* replacement = format == DXGI_FORMAT_BC1_UNORM_SRGB ? map->srgb.Get() : map->linear.Get();
        context->PSSetShaderResources(slot, 1, &replacement);
        original_[slot] = views[slot];
        const unsigned bit = 1u << eye;
        if (!(map->loggedEyes & bit)) {
            map->loggedEyes |= bit;
            log("MK2 cockpit 2K: applied %s in eye %d, slot %u", map->label, eye, slot);
        }
    }
}

Draw::~Draw() {
    for (UINT slot = 0; slot < slotCount; ++slot) {
        if (!original_[slot]) continue;
        context_->PSSetShaderResources(slot, 1, original_ + slot);
        original_[slot]->Release();
    }
}
}
