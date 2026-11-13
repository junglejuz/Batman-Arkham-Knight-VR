#pragma once
#include <cstdint>
namespace akvr::log {
// Start outside loader lock, before producer use. Process-lifetime worker.
bool start();
// Single producer: Present thread. Fixed-size, nonblocking, no formatting/I/O.
void event(const char* operation, int32_t result);
uint32_t dropped();
bool available();
}
