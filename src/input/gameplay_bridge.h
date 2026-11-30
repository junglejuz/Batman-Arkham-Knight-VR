#pragma once
#include "openxr_input.h"
#include <windows.h>
#include <xinput.h>
bool akvr_gameplay_enabled();
bool akvr_gameplay_gadget_wheel_input();
bool akvr_gameplay_batmobile_turn(float& turn);
void akvr_gameplay_enable(bool value);
void akvr_gameplay_suspend();
void akvr_gameplay_recenter();
void akvr_gameplay_publish(const akvr::input::InputSnapshot& snapshot,
    const XrSpaceLocation& head,float referenceYaw,bool onFoot,bool gameplayView);
DWORD akvr_gameplay_read(DWORD slot,XINPUT_STATE* state);
int akvr_gameplay_direction();
void akvr_gameplay_direction_set(int mode);
float akvr_gameplay_movement_deadzone();
void akvr_gameplay_movement_deadzone_set(float value);
