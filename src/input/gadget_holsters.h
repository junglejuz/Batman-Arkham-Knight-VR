#pragma once
#include <string>

// GADGETHOLSTERS (docs/GADGET_HOLSTERS.md): two hip holsters. The runtime owns their settings (it saves
// akvr_settings.ini); the GadgetHolsters script reads them through akvr_holster_config and asks for assignment
// changes through akvr_holster_assign.
//
// Offsets are in Batman's body frame at the pelvis: forward, outward (away from the body's centre: left holster to
// the left, right holster to the right) and up, in centimetres; then pitch, yaw and roll of the gadget in degrees.
// Rules kept here: a gadget is in at most one holster - assigning one that is already in the other holster swaps
// the two holsters.

enum { HolsterLeft = 0, HolsterRight = 1, HolsterOffsetCount = 6 };

bool akvr_holsters_on();
void akvr_holsters_on_set(bool on);
void akvr_holster_offset(int side, float out[HolsterOffsetCount]);
void akvr_holster_offset_set(int side, const float value[HolsterOffsetCount]);
void akvr_holster_offset_reset(int side);
std::string akvr_holster_gadget(int side);
void akvr_holster_gadget_set(int side, const std::string& gadget);   // applies the swap rule
int  akvr_holster_generation();   // bumps on every change, so the script re-attaches

// settings lines
std::string akvr_holster_offset_text(int side);   // "f,o,u,p,y,r"
void akvr_holster_offset_parse(int side, const char* text);
bool akvr_holster_save_take();

struct SmokeHolsterOffset {
    float along = .5f;
    float outward = 0.f;
    float underside = 7.f;
};
SmokeHolsterOffset akvr_smoke_holster_offset();
void akvr_smoke_holster_offset_set(SmokeHolsterOffset value);
void akvr_smoke_holster_preview_set(bool visible);
float akvr_smoke_holster_glow();
void akvr_smoke_holster_glow_set(float strength);
struct SmokeHeldTransform {
    float forward = 7.f;
    float across = 0.f;
    float palm = 2.f;
    float scale = 1.f;
};
SmokeHeldTransform akvr_smoke_held_transform();
void akvr_smoke_held_transform_set(SmokeHeldTransform value);

// Step 8: left-hand fine-tune applied on top of the mirrored right-hand offset (offset x,y,z in the hand bone's
// space, cm; then pitch, yaw, roll in the gadget's own frame, degrees). Saved as left_hand_adjust=.
void akvr_left_hand_adjust(float out[HolsterOffsetCount]);
void akvr_left_hand_adjust_set(const float value[HolsterOffsetCount]);
std::string akvr_left_hand_adjust_text();
void akvr_left_hand_adjust_parse(const char* text);   // true once after the script assigned a gadget (hooks.cpp saves the settings)
