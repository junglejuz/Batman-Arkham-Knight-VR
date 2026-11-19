#pragma once

#include <d3d11.h>

namespace cockpit_textures {
using Log = void (*)(const char*, ...);
void prepare(ID3D11Device* device, const wchar_t* directory, Log log);
bool enabled();

class Draw {
public:
    Draw(ID3D11DeviceContext* context, int eye, Log log);
    ~Draw();
    Draw(const Draw&) = delete;
    Draw& operator=(const Draw&) = delete;
private:
    static constexpr unsigned slotCount = 16;
    ID3D11DeviceContext* context_;
    ID3D11ShaderResourceView* original_[slotCount]{};
};
}
