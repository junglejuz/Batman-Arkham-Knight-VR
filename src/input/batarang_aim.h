#pragma once
bool akvr_batarang_remote_camera_active();
#include <cstdint>

// Batarang hold-to-aim: the BatarangHandThrow script keeps the game's batarang aim (stock LT hold)
// active while a grip that drew the batarang at the chest stays closed. The request expires unless
// refreshed every tick, so a stalled script cannot leave LT held.
bool akvr_batarang_aim_held(uint64_t now);
