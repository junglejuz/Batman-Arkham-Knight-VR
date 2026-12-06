#pragma once

#include <d3d11.h>
#include "mk2_wheel_geometry.h"

namespace mk2_wheel {
using Log = void (*)(const char*, ...);

void begin_eye(ID3D11Device* device, Log log);
void end_eye();
bool candidate(unsigned count, unsigned start, int base, unsigned instances);

// Restores the game's input stream as soon as the indexed draw is recorded.
class Draw {
public:
    Draw(ID3D11DeviceContext* context, int eye, Log log);
    ~Draw();
    Draw(const Draw&) = delete;
    Draw& operator=(const Draw&) = delete;
private:
    ID3D11DeviceContext* context_;
    ID3D11Buffer* original_ = nullptr;
};
}
