#include "mk2_wheel.h"
#include "../../src/core/atomic_snapshot.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <mutex>
#include <numeric>
#include <vector>
#include <wrl/client.h>

namespace mk2_wheel {
namespace {
using Microsoft::WRL::ComPtr;

struct Input {
    uint64_t tick;
    float angle;
};
struct HandleInput {
    uint64_t tick;
    float left, right;
};
akvr::AtomicSnapshot<Input> input;
akvr::AtomicSnapshot<HandleInput> handleInput;

struct Pose {
    float wheel = 0, left = 0, right = 0;
    bool operator==(const Pose& other) const {
        return wheel == other.wheel && left == other.left && right == other.right;
    }
};
std::atomic<bool> eyeActive{false};

enum class Encoding { Float32, Fixed16, Packed10 };

struct Layout {
    Encoding encoding = Encoding::Float32;
    unsigned position = 0;
    std::array<float, 3> scale{1, 1, 1};
    std::array<float, 3> origin{};
    bool signedNormals = false;
};

struct Mesh {
    ComPtr<ID3D11Buffer> source, indices, stagedVertices, stagedIndices, rotated;
    std::array<std::vector<uint8_t>, std::size(ranges)> stock, scratch;
    Layout layout;
    Pose uploaded{};
    bool useModified = false;
    unsigned reportedEyes = 0;
    unsigned reportedHandleEyes = 0;
    bool rejected = false;
};
std::mutex meshLock;
Mesh mesh;

template<class T> T load(const uint8_t* bytes) {
    T value;
    std::memcpy(&value, bytes, sizeof(value));
    return value;
}

template<class T> void store(uint8_t* bytes, T value) {
    std::memcpy(bytes, &value, sizeof(value));
}

float coordinate(const uint8_t* data, Encoding encoding, unsigned axis) {
    switch (encoding) {
    case Encoding::Float32: return load<float>(data + axis * 4);
    case Encoding::Fixed16: return load<int16_t>(data + axis * 2);
    case Encoding::Packed10: return float((load<uint32_t>(data) >> (axis * 10)) & 1023);
    }
    return 0;
}

bool find_position(const uint8_t* source, Layout& layout) {
    for (const auto encoding : {Encoding::Float32, Encoding::Fixed16, Encoding::Packed10}) {
        const unsigned width = encoding == Encoding::Float32 ? 12 : encoding == Encoding::Fixed16 ? 8 : 4;
        for (unsigned offset = 8; offset + width <= vertexStride; offset += 4) {
            Layout current;
            current.encoding = encoding;
            current.position = offset;
            bool valid = true;
            for (unsigned axis = 0; axis < 3 && valid; ++axis) {
                std::array<float, std::size(samples)> values{}, expected{};
                for (size_t i = 0; i < std::size(samples); ++i) {
                    const auto& sample = samples[i];
                    values[i] = coordinate(source + sample.vertex * vertexStride + offset, encoding, axis);
                    expected[i] = axis == 0 ? sample.x : axis == 1 ? sample.y : sample.z;
                }
                if (encoding != Encoding::Float32) {
                    const double meanValue = std::accumulate(values.begin(), values.end(), 0.0) / values.size();
                    const double meanPosition = std::accumulate(expected.begin(), expected.end(), 0.0) / expected.size();
                    double variance = 0, covariance = 0;
                    for (size_t i = 0; i < values.size(); ++i) {
                        const double delta = values[i] - meanValue;
                        variance += delta * delta;
                        covariance += delta * (expected[i] - meanPosition);
                    }
                    if (variance == 0 || covariance <= 0) { valid = false; break; }
                    current.scale[axis] = float(covariance / variance);
                    current.origin[axis] = float(meanPosition - current.scale[axis] * meanValue);
                }
                const float tolerance = encoding == Encoding::Float32 ? 0.02f : 0.02f + current.scale[axis] * .5f;
                for (size_t i = 0; i < std::size(samples) && valid; ++i) {
                    const float decoded = current.scale[axis] * values[i] + current.origin[axis];
                    valid = std::isfinite(decoded) && std::abs(decoded - expected[i]) < tolerance;
                }
            }
            if (valid) { layout = current; return true; }
        }
    }
    return false;
}

float unpack_normal(uint8_t value, bool signedNormal) {
    return signedNormal ? (std::max)(-1.f, float(static_cast<int8_t>(value)) / 127.f)
                        : float(value) / 127.5f - 1.f;
}

bool find_normals(const uint8_t* source, Layout& layout) {
    float error[2]{};
    for (const auto& sample : samples) {
        const auto* row = source + sample.vertex * vertexStride;
        for (unsigned encoding = 0; encoding < 2; ++encoding) {
            for (unsigned basis : {0u, 4u}) {
                float norm = 0;
                for (unsigned axis = 0; axis < 3; ++axis) {
                    const float component = unpack_normal(row[basis + axis], encoding != 0);
                    norm += component * component;
                }
                error[encoding] += std::abs(norm - 1.f);
            }
        }
    }
    layout.signedNormals = error[1] < error[0];
    return error[layout.signedNormals] < std::size(samples) * 0.12f;
}

uint8_t pack_normal(float component, bool signedNormal) {
    component = std::clamp(component, -1.f, 1.f);
    return static_cast<uint8_t>(std::lround(signedNormal ? component * 127.f : (component + 1.f) * 127.5f));
}

bool rotate_position(uint8_t* point, const Layout& layout, float cosine, float sine) {
    constexpr float pivotZ = 139.f;
    const float y = coordinate(point, layout.encoding, 1) * layout.scale[1] + layout.origin[1];
    const float z = coordinate(point, layout.encoding, 2) * layout.scale[2] + layout.origin[2] - pivotZ;
    const float newY = (cosine * y - sine * z - layout.origin[1]) / layout.scale[1];
    const float newZ = (sine * y + cosine * z + pivotZ - layout.origin[2]) / layout.scale[2];
    switch (layout.encoding) {
    case Encoding::Float32:
        store(point + 4, newY);
        store(point + 8, newZ);
        return true;
    case Encoding::Fixed16:
        if (newY < -32768.f || newY > 32767.f || newZ < -32768.f || newZ > 32767.f) return false;
        store(point + 2, static_cast<int16_t>(std::lround(newY)));
        store(point + 4, static_cast<int16_t>(std::lround(newZ)));
        return true;
    case Encoding::Packed10:
        if (newY < 0 || newY > 1023 || newZ < 0 || newZ > 1023) return false;
        store(point, (load<uint32_t>(point) & 0xc00003ffu) |
            (uint32_t(std::lround(newY)) << 10) | (uint32_t(std::lround(newZ)) << 20));
        return true;
    }
    return false;
}

bool rotate_row(uint8_t* row, const Layout& layout, float cosine, float sine) {
    if (!rotate_position(row + layout.position, layout, cosine, sine)) return false;
    for (unsigned basis : {0u, 4u}) {
        const float y = unpack_normal(row[basis + 1], layout.signedNormals);
        const float z = unpack_normal(row[basis + 2], layout.signedNormals);
        row[basis + 1] = pack_normal(cosine * y - sine * z, layout.signedNormals);
        row[basis + 2] = pack_normal(sine * y + cosine * z, layout.signedNormals);
    }
    return true;
}

bool lift_handle(uint8_t* row, const Layout& layout, float lift) {
    auto* point = row + layout.position;
    const float height = coordinate(point, layout.encoding, 2) + lift / layout.scale[2];
    switch (layout.encoding) {
    case Encoding::Float32:
        store(point + 8, height);
        return true;
    case Encoding::Fixed16:
        if (height < -32768.f || height > 32767.f) return false;
        store(point + 4, static_cast<int16_t>(std::lround(height)));
        return true;
    case Encoding::Packed10:
        if (height < 0 || height > 1023) return false;
        store(point, (load<uint32_t>(point) & 0xc00fffffu) | (uint32_t(std::lround(height)) << 20));
        return true;
    }
    return false;
}

bool check_indices(const uint8_t* data) {
    for (const auto& section : sections) {
        uint64_t hash = 0xcbf29ce484222325ull;
        for (unsigned i = section.first * 4; i < (section.first + section.count) * 4; ++i)
            hash = (hash ^ data[i]) * 0x100000001b3ull;
        if (hash != section.indexHash) return false;
    }
    return true;
}

bool stage(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Buffer* source, ComPtr<ID3D11Buffer>& staging) {
    D3D11_BUFFER_DESC original{};
    source->GetDesc(&original);
    const D3D11_BUFFER_DESC desc{original.ByteWidth, D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, 0, 0};
    if (FAILED(device->CreateBuffer(&desc, nullptr, staging.GetAddressOf()))) return false;
    context->CopyResource(staging.Get(), source);
    return true;
}

bool prepare(ID3D11Device* device, ID3D11DeviceContext* context, Log log) {
    if (!mesh.stagedIndices) {
        if (!stage(device, context, mesh.source.Get(), mesh.stagedVertices) ||
            !stage(device, context, mesh.indices.Get(), mesh.stagedIndices)) mesh.rejected = true;
        return false;
    }
    D3D11_MAPPED_SUBRESOURCE indices{}, vertices{};
    const auto indexStatus = context->Map(mesh.stagedIndices.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &indices);
    if (indexStatus == DXGI_ERROR_WAS_STILL_DRAWING) return false;
    if (FAILED(indexStatus)) { mesh.rejected = true; return false; }
    const bool correct = check_indices(static_cast<const uint8_t*>(indices.pData));
    context->Unmap(mesh.stagedIndices.Get(), 0);
    if (!correct) {
        log("MK2 wheel: stock index fingerprint differs, keeping original geometry");
        mesh.rejected = true;
        return false;
    }
    const auto vertexStatus = context->Map(mesh.stagedVertices.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &vertices);
    if (vertexStatus == DXGI_ERROR_WAS_STILL_DRAWING) return false;
    if (FAILED(vertexStatus)) { mesh.rejected = true; return false; }
    const auto* bytes = static_cast<const uint8_t*>(vertices.pData);
    const bool positionValid = find_position(bytes, mesh.layout);
    const bool valid = positionValid && find_normals(bytes, mesh.layout);
    if (valid) {
        for (size_t i = 0; i < std::size(ranges); ++i) {
            const auto& range = ranges[i];
            mesh.stock[i].assign(bytes + range.first * vertexStride, bytes + range.end * vertexStride);
        }
        D3D11_BUFFER_DESC stagedDesc{};
        mesh.stagedVertices->GetDesc(&stagedDesc);
        const D3D11_BUFFER_DESC desc{stagedDesc.ByteWidth, D3D11_USAGE_DEFAULT, D3D11_BIND_VERTEX_BUFFER, 0, 0, 0};
        const D3D11_SUBRESOURCE_DATA initial{bytes, 0, 0};
        if (FAILED(device->CreateBuffer(&desc, &initial, mesh.rotated.GetAddressOf()))) mesh.rejected = true;
    }
    context->Unmap(mesh.stagedVertices.Get(), 0);
    mesh.stagedVertices.Reset();
    mesh.stagedIndices.Reset();
    mesh.rejected |= !valid;
    if (mesh.rotated) {
        log("MK2 wheel: validated indices and vertex layout %d/+%u, normals %s",
            int(mesh.layout.encoding), mesh.layout.position, mesh.layout.signedNormals ? "signed" : "unsigned");
    } else {
        log("MK2 cockpit controls: %s, keeping original geometry",
            !positionValid ? "stock position layout unsupported" :
            !valid ? "stock normal layout unsupported" : "vertex buffer allocation failed");
    }
    return mesh.rotated != nullptr;
}

bool update(ID3D11DeviceContext* context, const Pose& pose) {
    if (mesh.uploaded == pose) return true;
    const float cosine = std::cos(pose.wheel), sine = std::sin(pose.wheel);
    for (size_t i = 0; i < std::size(ranges); ++i) {
        const auto part = ranges[i].part;
        const float lift = part == Part::LeftHandle ? pose.left : pose.right;
        auto& bytes = mesh.scratch[i];
        bytes = mesh.stock[i];
        for (size_t row = 0; row < bytes.size(); row += vertexStride) {
            auto* vertex = bytes.data() + row;
            if (part == Part::Wheel) {
                if (pose.wheel != 0 && !rotate_row(vertex, mesh.layout, cosine, sine)) return false;
            } else if (lift != 0 && !lift_handle(vertex, mesh.layout, lift)) {
                return false;
            }
        }
    }
    for (size_t i = 0; i < std::size(ranges); ++i) {
        const auto& range = ranges[i];
        const D3D11_BOX box{range.first * vertexStride, 0, 0, range.end * vertexStride, 1, 1};
        context->UpdateSubresource(mesh.rotated.Get(), 0, &box, mesh.scratch[i].data(), 0, 0);
    }
    mesh.uploaded = pose;
    return true;
}
} // namespace

extern "C" __declspec(dllexport) void akn_mk2_wheel_pose(float angle, int held) {
    const bool active = held && std::isfinite(angle);
    input.publish({active ? GetTickCount64() : 0, active ? std::clamp(angle, -1.5708f, 1.5708f) : 0.f});
}

extern "C" __declspec(dllexport) void akn_mk2_handle_pose(float left, float right) {
    const bool valid = std::isfinite(left) && std::isfinite(right);
    handleInput.publish({valid ? GetTickCount64() : 0,
        valid ? std::clamp(left, 0.f, 6.f) : 0.f, valid ? std::clamp(right, 0.f, 6.f) : 0.f});
}

void begin_eye(ID3D11Device* device, Log log) {
    if (!device) return;
    const auto now = GetTickCount64();
    Input wheel{};
    HandleInput handles{};
    const bool wheelFresh = input.read(wheel) && wheel.tick && now - wheel.tick < 100;
    const bool handlesFresh = handleInput.read(handles) && handles.tick && now - handles.tick < 100;
    const Pose pose{wheelFresh ? wheel.angle : 0.f,
        handlesFresh ? handles.left : 0.f, handlesFresh ? handles.right : 0.f};
    eyeActive = !(pose == Pose{});
    if (!eyeActive) return;
    std::lock_guard<std::mutex> lock(meshLock);
    if (!mesh.source || mesh.rejected) return;
    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(context.GetAddressOf());
    mesh.useModified = (mesh.rotated || prepare(device, context.Get(), log)) && update(context.Get(), pose);
}

void end_eye() { eyeActive = false; }

bool candidate(unsigned count, unsigned start, int base, unsigned instances) {
    if (!eyeActive || base || instances != 1) return false;
    for (const auto& section : sections)
        if (section.first == start && section.count == count) return true;
    return false;
}

Draw::Draw(ID3D11DeviceContext* context, int eye, Log log) : context_(context) {
    ComPtr<ID3D11Buffer> index, vertex;
    DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
    UINT indexOffset = 0, stride = 0, offset = 0;
    context->IAGetIndexBuffer(index.GetAddressOf(), &format, &indexOffset);
    if (!index || indexOffset || format != DXGI_FORMAT_R32_UINT) return;
    context->IAGetVertexBuffers(0, 1, vertex.GetAddressOf(), &stride, &offset);
    if (!vertex || stride != vertexStride || offset) return;
    D3D11_BUFFER_DESC vertexDesc{}, indexDesc{};
    vertex->GetDesc(&vertexDesc);
    index->GetDesc(&indexDesc);
    if (vertexDesc.ByteWidth < vertexCount * vertexStride ||
        vertexDesc.ByteWidth - vertexCount * vertexStride > 255 || indexDesc.ByteWidth != indexCount * 4) return;

    std::lock_guard<std::mutex> lock(meshLock);
    if (mesh.source.Get() != vertex.Get() || mesh.indices.Get() != index.Get()) {
        mesh = {};
        mesh.source = vertex;
        mesh.indices = index;
    }
    if (!mesh.rotated || !mesh.useModified) return;
    auto* rotated = mesh.rotated.Get();
    context->IASetVertexBuffers(0, 1, &rotated, &stride, &offset);
    original_ = vertex.Detach();
    const unsigned eyeBit = 1u << eye;
    if ((mesh.uploaded.left > 0 || mesh.uploaded.right > 0) && !(mesh.reportedHandleEyes & eyeBit)) {
        mesh.reportedHandleEyes |= eyeBit;
        log("MK2 cockpit controls: handle lift applied in eye %d (left %.2f, right %.2f)",
            eye, mesh.uploaded.left, mesh.uploaded.right);
    }
    if (!(mesh.reportedEyes & eyeBit)) {
        mesh.reportedEyes |= eyeBit;
        log("MK2 cockpit controls: modified geometry applied in eye %d", eye);
    }
}

Draw::~Draw() {
    if (!original_) return;
    const UINT stride = vertexStride, offset = 0;
    context_->IASetVertexBuffers(0, 1, &original_, &stride, &offset);
    original_->Release();
}
}
