#pragma once
#include "openxr_input.h"
#include <cstdio>
#include <cstring>
#include <type_traits>
#include <cstddef>
#include <limits>

namespace akvr::trace {
enum class Source : uint32_t { Runtime = 1, Synthetic = 2, SimulatedRuntime = 3 };
// Version 1: little-endian IEEE floats, packed fixed-width fields. No pointers,
// native bools, runtime path/space handles or compiler padding enter the file.
#pragma pack(push, 1)
struct Header {
    char magic[8] = {'A','K','V','R','T','R','C','1'};
    uint32_t version = 1, frameBytes = 0, endian = 0x01020304;
    Source source = Source::Runtime;
};
struct Pose { float p[3]{}, q[4]{0,0,0,1}; uint64_t flags = 0; uint32_t active = 0; };
struct Hand {
    Pose grip{}, aim{};
    float trigger = 0, squeeze = 0, stick[2]{};
    uint32_t active = 0, buttons = 0; // analog bits 0..2, buttons bits 3..10
    char profile[XR_MAX_PATH_LENGTH]{};
};
struct Frame {
    uint64_t sequence = 0;
    int64_t time = 0;
    uint32_t space = 0; // 1 LOCAL, 2 STAGE
    int32_t result = 0;
    uint32_t ready = 0, focused = 0;
    double sampleUs = 0;
    Pose head{};
    Hand hands[2]{};
    uint32_t checksum = 0;
};
#pragma pack(pop)
static_assert(sizeof(Header) == 24 && sizeof(Pose) == 40);
static_assert(sizeof(Frame) == 804, "Changing the disk layout requires a new trace format version");
static_assert(std::numeric_limits<float>::is_iec559 && std::numeric_limits<double>::is_iec559);
static_assert(std::is_trivially_copyable_v<Frame>);
inline uint32_t checksum(const Frame& frame) {
    uint32_t hash = 2166136261u;
    const auto* bytes = reinterpret_cast<const unsigned char*>(&frame);
    for (size_t i = 0; i < offsetof(Frame, checksum); ++i) hash = (hash ^ bytes[i]) * 16777619u;
    return hash;
}
inline Pose encode_pose(const input::Pose& pose) {
    return {{pose.value.position.x, pose.value.position.y, pose.value.position.z},
        {pose.value.orientation.x, pose.value.orientation.y, pose.value.orientation.z, pose.value.orientation.w},
        pose.flags, pose.active ? 1u : 0u};
}
inline input::Pose decode_pose(const Pose& pose) {
    return {{{pose.q[0],pose.q[1],pose.q[2],pose.q[3]}, {pose.p[0],pose.p[1],pose.p[2]}}, pose.flags, pose.active != 0};
}
inline Frame encode(const input::InputSnapshot& snapshot, const XrSpaceLocation& head, bool stage) {
    Frame frame{};
    frame.sequence = snapshot.sequence; frame.time = snapshot.time; frame.space = stage ? 2 : 1;
    frame.result = snapshot.result; frame.ready = snapshot.ready; frame.focused = snapshot.focused; frame.sampleUs = snapshot.sampleUs;
    frame.head = encode_pose({head.pose, head.locationFlags, head.locationFlags != 0});
    for (unsigned h = 0; h < 2; ++h) {
        const auto& source = snapshot.hands[h]; auto& hand = frame.hands[h];
        hand.grip = encode_pose(source.grip); hand.aim = encode_pose(source.aim);
        hand.trigger = source.trigger.value; hand.squeeze = source.squeeze.value;
        hand.stick[0] = source.stick.value.x; hand.stick[1] = source.stick.value.y;
        hand.active = (source.trigger.active ? 1u : 0u) | (source.squeeze.active ? 2u : 0u) | (source.stick.active ? 4u : 0u);
        const input::Value<bool>* values[] = {&source.stickClick,&source.primary,&source.secondary,&source.triggerTouch,
            &source.stickTouch,&source.primaryTouch,&source.secondaryTouch,&source.thumbrestTouch};
        for (unsigned i = 0; i < 8; ++i) {
            if (values[i]->active) hand.active |= 1u << (i + 3);
            if (values[i]->value) hand.buttons |= 1u << i;
        }
        memcpy(hand.profile, source.profileName, sizeof(hand.profile)); hand.profile[sizeof(hand.profile)-1] = 0;
    }
    frame.checksum = checksum(frame); return frame;
}
inline bool valid(const Frame& frame) {
    return frame.checksum == checksum(frame) && (frame.space == 1 || frame.space == 2) &&
        frame.ready <= 1 && frame.focused <= 1 && frame.hands[0].profile[XR_MAX_PATH_LENGTH-1] == 0 &&
        frame.hands[1].profile[XR_MAX_PATH_LENGTH-1] == 0;
}
inline input::InputSnapshot decode(const Frame& frame) {
    input::InputSnapshot snapshot{};
    snapshot.sequence = frame.sequence; snapshot.time = frame.time; snapshot.result = static_cast<XrResult>(frame.result);
    snapshot.ready = frame.ready != 0; snapshot.focused = frame.focused != 0; snapshot.sampleUs = frame.sampleUs;
    // baseSpace/profile handles are intentionally not reconstructed for replay.
    for (unsigned h = 0; h < 2; ++h) {
        auto& hand = snapshot.hands[h]; const auto& source = frame.hands[h];
        hand.grip = decode_pose(source.grip); hand.aim = decode_pose(source.aim);
        hand.trigger = {source.trigger,(source.active & 1) != 0}; hand.squeeze = {source.squeeze,(source.active & 2) != 0};
        hand.stick = {{source.stick[0],source.stick[1]},(source.active & 4) != 0};
        input::Value<bool>* values[] = {&hand.stickClick,&hand.primary,&hand.secondary,&hand.triggerTouch,
            &hand.stickTouch,&hand.primaryTouch,&hand.secondaryTouch,&hand.thumbrestTouch};
        for (unsigned i = 0; i < 8; ++i) *values[i] = {(source.buttons & (1u << i)) != 0,(source.active & (1u << (i+3))) != 0};
        memcpy(hand.profileName, source.profile, sizeof(source.profile));
    }
    return snapshot;
}
inline bool write_header(FILE* file, Source source) {
    Header header{}; header.frameBytes = sizeof(Frame); header.source = source;
    return fwrite(&header, sizeof(header), 1, file) == 1;
}
inline bool read_header(FILE* file, Header& header) {
    const Header expected{};
    return fread(&header, sizeof(header), 1, file) == 1 && !memcmp(header.magic, expected.magic, 8) &&
        header.version == 1 && header.frameBytes == sizeof(Frame) && header.endian == expected.endian &&
        header.source >= Source::Runtime && header.source <= Source::SimulatedRuntime;
}
}
