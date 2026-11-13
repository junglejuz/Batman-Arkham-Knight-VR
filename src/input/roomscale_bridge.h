#pragma once
#include "roomscale_solver.h"
#include <openxr/openxr.h>
bool akvr_roomscale_enabled();
void akvr_roomscale_enable(bool enabled);
float akvr_roomscale_radius();
void akvr_roomscale_radius_set(float meters);
void akvr_roomscale_recenter();
void akvr_roomscale_publish(const XrSpaceLocation& head,bool allowed,float refYaw,float baseYaw,float units);
akvr::roomscale::V2 akvr_roomscale_offset();
// Present publishes compensation used by the cave; camera callback removes only
// additional accepted body movement since that publication, on the engine thread.
void akvr_roomscale_camera_latch(float refYaw,float baseYaw,float units,akvr::roomscale::V2 used);
akvr::roomscale::V2 akvr_roomscale_camera_correction();
unsigned long long akvr_roomscale_heartbeat_age();
unsigned akvr_roomscale_moves();
unsigned akvr_roomscale_errors();
const char* akvr_roomscale_helper_gate();
int akvr_roomscale_physics();
const char* akvr_roomscale_sample_gate();
const char* akvr_roomscale_solver_gate();
float akvr_roomscale_lean_cm();
