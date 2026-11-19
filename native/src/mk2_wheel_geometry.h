// LOD0 of Batmobile_MK2_Skin. Indices verified in the cockpit in both eyes.
#pragma once
#include <cstdint>

namespace mk2_wheel {
inline constexpr unsigned vertexStride = 32, vertexCount = 251011;
inline constexpr unsigned indexCount = 892698;
struct Section { unsigned first, count; uint64_t indexHash, pixelShader; };
inline constexpr Section sections[] = {
    {725217, 81990, 0xe03fa733c05abf87ull, 0x3c2de62d9a5d43f5ull},
    {807207, 39042, 0x45c6261c3f62c645ull, 0x201a22813dd3470dull},
};
enum class Part { Wheel, LeftHandle, RightHandle };
struct Range { unsigned first, end; Part part; };
inline constexpr Range ranges[] = {
    {212455, 214182, Part::Wheel}, {229145, 231971, Part::Wheel},
    // Exported mesh Y is mirrored relative to the cockpit grab slots.
    // The trim, grab ring, side housing and linkage span both materials.
    {214579, 214656, Part::RightHandle}, {214733, 214946, Part::RightHandle},
    {231971, 233267, Part::RightHandle},
    {214656, 214733, Part::LeftHandle}, {214946, 215159, Part::LeftHandle},
    {233267, 234546, Part::LeftHandle},
};
struct Sample { unsigned vertex; float x, y, z; };
// Use the wheel landmarks verified against the live packed vertex stream.
inline constexpr Sample samples[] = {
    {212455, 167.3275146f, 8.3183012f, 133.1827240f},
    {212644, 165.5227814f, 0.8252446f, 131.2524872f},
    {212833, 167.6605377f, 10.2302866f, 141.4330292f},
    {213022, 166.5755463f, -9.2420492f, 142.0092163f},
    {213211, 169.9809265f, -8.9002419f, 143.1183777f},
    {213400, 167.0052490f, 8.0192204f, 131.0544128f},
    {213589, 167.3489990f, 10.3317604f, 139.3299408f},
    {213778, 168.4339905f, -10.9404039f, 146.4926910f},
    {213967, 168.0902405f, -10.3315592f, 140.9252625f},
    {214156, 169.3900909f, 0.4834373f, 141.0368958f},
    {229308, 166.3392029f, 11.7897825f, 132.6929626f},
    {229497, 166.3499451f, 7.5759392f, 141.6671143f},
    {229686, 166.5325775f, 7.4157166f, 135.5811157f},
    {229875, 165.8665466f, 3.7519696f, 133.0566711f},
    {230064, 165.7161407f, 5.5304360f, 138.9914246f},
    {230253, 168.0794983f, -18.2091503f, 138.3324127f},
    {230442, 166.6292572f, -10.2514486f, 129.4806976f},
    {230631, 168.4554749f, -9.8775969f, 146.7483826f},
    {230820, 166.6829681f, -6.8761015f, 135.8007812f},
    {231009, 165.8558044f, -4.0935764f, 133.6976929f},
    {231198, 165.7483673f, -5.5142126f, 137.4681244f},
    {231387, 167.5638580f, 6.6840358f, 129.4302826f},
    {231576, 168.2298889f, 11.0474195f, 145.9417114f},
    {231765, 166.7151947f, -6.0963535f, 135.2245941f},
    {231954, 166.4358826f, -4.5956059f, 133.5464325f},
};
} // namespace mk2_wheel
