#pragma once
#include <d3d11.h>
namespace battle_panel {
bool sample_hud_feed(ID3D11DeviceContext* context);
bool compose(ID3D11DeviceContext* context, ID3D11Texture2D* pair, int eye,
    const float* view, const float* projection, ID3D11Texture2D* aim, bool aimRouted);
}
