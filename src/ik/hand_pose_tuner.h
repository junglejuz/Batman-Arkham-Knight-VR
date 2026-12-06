#pragma once
#include <array>
#include <atomic>
#include <cstdint>
#include <mutex>

namespace akvr::hand_tuner {
inline constexpr unsigned gestures = 9, adjustments = 45;
enum Mode : unsigned { NativeAnimation = 1, Preview = 2 };
enum CaptureStatus : unsigned { Idle, Waiting, Captured, NoPose, SaveFailed };

struct Editor {
    uint32_t mode, gesture, hand, capture, captureGesture, captureHand, status, captured;
    uint32_t clipboardRequest, clipboardAction, clipboardGesture, clipboardFinger, clipboardStatus;
    std::array<uint32_t, gestures> revisions;
    std::array<uint32_t, gestures> clearRevisions;
    std::array<std::array<float, adjustments>, gestures> degrees;
};
static_assert(sizeof(Editor) == 1744);
inline std::mutex mutex;
inline Editor state{};
inline std::atomic<bool> ready{false};

inline Editor read() {
    const std::lock_guard lock(mutex);
    return state;
}
inline bool preview_active() {
    const std::lock_guard lock(mutex);
    return (state.mode & (NativeAnimation | Preview)) == Preview;
}
inline void close_preview() {
    const std::lock_guard lock(mutex);
    state.mode &= ~Preview;
}
}
