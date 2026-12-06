#pragma once
#include <openxr/openxr.h>
#include <cstdint>
// Private test DLL controls. These are never linked into the mod or installed.
struct SimStats {
    uint64_t waits = 0, begins = 0, ends = 0, syncs = 0, headLocates = 0, handLocates = 0;
    uint32_t protocolErrors = 0, injectedWaitFailures = 0, injectedBeginFailures = 0;
    uint32_t profileEvents = 0, recenterEvents = 0, lossEvents = 0;
    uint32_t instances = 0, sessions = 0, sets = 0, spaces = 0;
};
using SimSetStep = void (*)(XrSession, uint32_t);
using SimGetStats = void (*)(SimStats*);
