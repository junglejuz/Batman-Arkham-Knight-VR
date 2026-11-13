#pragma once
#include "../input/input_trace_format.h"
#include <cstdint>
namespace akvr::trace {
// Initialization outside loader lock; drain/worker_state belong to log writer.
void initialize_directory(const wchar_t* directory);
void worker_state(bool online);
void drain();
// Present-thread producer, bounded and nonblocking. Disabled by default.
bool enable(bool enabled);
bool enabled();
void record(const input::InputSnapshot& snapshot, const XrSpaceLocation& head, bool stage);
uint32_t dropped();
uint32_t written();
int32_t error();
}
