#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <atomic>
#include <cstdint>
#include <mutex>

namespace akvr::hand_tuner {
inline constexpr unsigned legacyGestures = 9, v5Gestures = 11, gestures = 12, adjustments = 45;
inline constexpr float palmOffsetLimit = 8.f, palmAngleLimit = 65.f;
using PalmOffset = std::array<float, 3>;
inline std::atomic<float> palmOffsets[2][2][3]{}, palmAngles[2][2][3]{};

inline PalmOffset palm_offset(unsigned surface, unsigned hand, bool angles = false) {
    PalmOffset result{};
    if (surface < 2 && hand < 2)
        for (unsigned axis = 0; axis < 3; ++axis) result[axis] = (angles ? palmAngles : palmOffsets)[surface][hand][axis].load();
    return result;
}
inline void set_palm_offset(unsigned surface, unsigned hand, const PalmOffset& offset, bool angles = false) {
    if (surface >= 2 || hand >= 2) return;
    for (unsigned axis = 0; axis < 3; ++axis)
        if (std::isfinite(offset[axis]))
            (angles ? palmAngles : palmOffsets)[surface][hand][axis].store(
                std::clamp(offset[axis], angles ? -palmAngleLimit : -palmOffsetLimit, angles ? palmAngleLimit : palmOffsetLimit));
}
inline constexpr unsigned trackedCapture = 0x80000000u;
enum Mode : unsigned { NativeAnimation = 1, Preview = 2 };
enum CaptureStatus : unsigned { Idle, Waiting, Captured, NoPose, SaveFailed };

template<unsigned count> struct EditorState {
    uint32_t mode, gesture, hand, capture, captureGesture, captureHand, status, captured;
    uint32_t clipboardRequest, clipboardAction, clipboardGesture, clipboardFinger, clipboardStatus;
    std::array<uint32_t, count> revisions;
    std::array<uint32_t, count> clearRevisions;
    std::array<std::array<float, adjustments>, count> degrees;
};
using Editor = EditorState<gestures>;
using EditorV5 = EditorState<v5Gestures>;
using EditorV4 = EditorState<legacyGestures>;
static_assert(sizeof(EditorV4) == 1744 && sizeof(EditorV5) == 2120 && sizeof(Editor) == 2308);
inline std::mutex mutex;
inline Editor state{};
inline std::atomic<bool> ready{false};

inline Editor read() {
    const std::lock_guard lock(mutex);
    return state;
}
template<unsigned count>
inline EditorState<count> downgrade_editor(const Editor& editor) {
    auto supported = [](unsigned gesture) { return gesture < count; };
    const unsigned mask = (1u << count) - 1;
    EditorState<count> result{supported(editor.gesture) ? editor.mode : (editor.mode & NativeAnimation),
        supported(editor.gesture) ? editor.gesture : 0u, editor.hand, editor.capture, editor.captureGesture,
        count <= legacyGestures ? (editor.captureHand & ~trackedCapture) : editor.captureHand,
        supported(editor.captureGesture) && (count > legacyGestures || !(editor.captureHand & trackedCapture)) ? editor.status : Idle,
        editor.captured & mask,
        editor.clipboardRequest, supported(editor.clipboardGesture) ? editor.clipboardAction : 0u,
        editor.clipboardGesture, editor.clipboardFinger, editor.clipboardStatus};
    std::copy_n(editor.revisions.begin(), count, result.revisions.begin());
    std::copy_n(editor.clearRevisions.begin(), count, result.clearRevisions.begin());
    std::copy_n(editor.degrees.begin(), count, result.degrees.begin());
    return result;
}
inline EditorV4 legacy_editor(const Editor& editor) {
    return downgrade_editor<legacyGestures>(editor);
}
inline EditorV5 v5_editor(const Editor& editor) {
    return downgrade_editor<v5Gestures>(editor);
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
