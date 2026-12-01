#include "../src/input/openxr_input.h"
#include "../src/input/input_trace_format.h"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <new>
#include <windows.h>

using namespace akvr::input;
namespace {
bool countAllocations = false;
unsigned allocations = 0, logEvents = 0;
void require(bool condition, const char* expression, int line) {
    if (!condition) { fprintf(stderr, "line %d: %s\n", line, expression); exit(1); }
}
#define REQUIRE(condition) require((condition), #condition, __LINE__)
template<class T> T handle(uintptr_t value) { return reinterpret_cast<T>(value); }
struct Fake {
    unsigned calls = 0, failAt = 0, sets = 0, spaces = 0, syncs = 0, locates = 0,
        profiles = 0, paths = 0, actionCount = 0, attachCount = 0;
    bool suggested = false, active = true, optionalProfiles = false, failedHapticPath = false;
    unsigned optionalSuggestions = 0;
    XrResult syncResult = XR_SUCCESS, queryResult = XR_SUCCESS;
    unsigned inactive[2]{}, failed[2]{}, failedLocateMask = 0, failedProfileMask = 0;
    XrSpace expectedBase = handle<XrSpace>(900);
    XrTime expectedTime = 123456;
    XrSpaceLocationFlags flags = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
    char pathNames[128][128]{};
    XrPath currentProfile = 1;
    bool succeeds() { return ++calls != failAt; }
} fake;
unsigned side(const XrActionStateGetInfo* info) { return info->subactionPath == 2 ? 1 : 0; }
unsigned action(const XrActionStateGetInfo* info) {
    return static_cast<unsigned>((reinterpret_cast<uintptr_t>(info->action) - 1) % ActionCount);
}
bool active(const XrActionStateGetInfo* info) {
    return fake.active && !(fake.inactive[side(info)] & (1u << action(info)));
}
XrResult query(const XrActionStateGetInfo* info) {
    return fake.failed[side(info)] & (1u << action(info)) ? XR_ERROR_RUNTIME_FAILURE : fake.queryResult;
}
XrResult XRAPI_CALL stringToPath(XrInstance, const char* name, XrPath* out) {
    if (!fake.optionalProfiles && strstr(name, "/interaction_profiles/") && !strstr(name, "/oculus/"))
        return XR_ERROR_PATH_UNSUPPORTED;
    if (!fake.succeeds()) {
        fake.failedHapticPath = strstr(name, "/output/haptic") != nullptr;
        return XR_ERROR_RUNTIME_FAILURE;
    }
    for (unsigned i = 0; i < fake.paths; ++i) if (!strcmp(name, fake.pathNames[i])) { *out = i + 1; return XR_SUCCESS; }
    REQUIRE(fake.paths < 128); strcpy_s(fake.pathNames[fake.paths], name); *out = ++fake.paths; return XR_SUCCESS;
}
XrResult XRAPI_CALL pathToString(XrInstance, XrPath path, uint32_t cap, uint32_t* count, char* out) {
    const char* text = path == 1 ? "profile-one" : "profile-two";
    *count = static_cast<uint32_t>(strlen(text) + 1); REQUIRE(cap >= *count); strcpy_s(out, cap, text); return XR_SUCCESS;
}
XrResult XRAPI_CALL createSet(XrInstance, const XrActionSetCreateInfo*, XrActionSet* out) {
    if (!fake.succeeds()) return XR_ERROR_RUNTIME_FAILURE;
    ++fake.sets; *out = handle<XrActionSet>(100); return XR_SUCCESS;
}
XrResult XRAPI_CALL destroySet(XrActionSet) { REQUIRE(fake.spaces == 0); --fake.sets; return XR_SUCCESS; }
XrResult XRAPI_CALL createAction(XrActionSet, const XrActionCreateInfo* info, XrAction* out) {
    if (!fake.succeeds()) return XR_ERROR_RUNTIME_FAILURE;
    REQUIRE(info->countSubactionPaths == 2); *out = handle<XrAction>(++fake.actionCount); return XR_SUCCESS;
}
XrResult XRAPI_CALL suggest(XrInstance, const XrInteractionProfileSuggestedBinding* info) {
    if (!fake.succeeds()) return XR_ERROR_RUNTIME_FAILURE;
    const auto profile = fake.pathNames[info->interactionProfile - 1];
    if (strcmp(profile, "/interaction_profiles/oculus/touch_controller")) {
        ++fake.optionalSuggestions;
        REQUIRE(info->countSuggestedBindings >= 6 && info->countSuggestedBindings <= 2 * (ActionCount + 1));
        if (strstr(profile, "valve/index")) {
            bool grip = false, leftA = false;
            for (unsigned i = 0; i < info->countSuggestedBindings; ++i) {
                const auto path = fake.pathNames[info->suggestedBindings[i].binding - 1];
                grip |= strstr(path, "/squeeze/value") != nullptr;
                leftA |= strstr(path, "left/input/a/click") != nullptr;
            }
            REQUIRE(grip && leftA);
            return XR_ERROR_PATH_UNSUPPORTED; // A runtime may reject an otherwise valid profile.
        }
        return XR_SUCCESS;
    }
    REQUIRE(fake.attachCount == 0);
    REQUIRE(!strcmp(fake.pathNames[info->interactionProfile - 1], "/interaction_profiles/oculus/touch_controller"));
    bool leftHaptic = false, rightHaptic = false, pause = false, leftPrimary = false, rightPrimary = false;
    for (unsigned i = 0; i < info->countSuggestedBindings; ++i) {
        const auto& binding = info->suggestedBindings[i];
        const char* path = fake.pathNames[binding.binding - 1];
        REQUIRE(!strstr(path, "system"));
        if (strstr(path, "/output/haptic")) {
            REQUIRE(binding.action == handle<XrAction>(ActionCount + 1));
            leftHaptic |= !strcmp(path, "/user/hand/left/output/haptic");
            rightHaptic |= !strcmp(path, "/user/hand/right/output/haptic");
        }
        if (strstr(path, "menu")) {
            REQUIRE(binding.action == handle<XrAction>(Menu + 1));
            REQUIRE(!strcmp(path, "/user/hand/left/input/menu/click"));
            pause = true;
        }
        if (binding.action == handle<XrAction>(Primary + 1)) {
            leftPrimary |= !strcmp(path, "/user/hand/left/input/x/click");
            rightPrimary |= !strcmp(path, "/user/hand/right/input/a/click");
        }
    }
    REQUIRE(info->countSuggestedBindings == 2 * ActionCount - 1 + unsigned(leftHaptic) + unsigned(rightHaptic));
    REQUIRE((fake.failedHapticPath || (leftHaptic && rightHaptic)) && pause && leftPrimary && rightPrimary);
    fake.suggested = true; return XR_SUCCESS;
}
XrResult XRAPI_CALL attach(XrSession, const XrSessionActionSetsAttachInfo* info) {
    if (!fake.succeeds()) return XR_ERROR_RUNTIME_FAILURE;
    REQUIRE(fake.suggested); REQUIRE(fake.spaces == 4); REQUIRE(info->countActionSets == 1);
    ++fake.attachCount; return XR_SUCCESS;
}
XrResult XRAPI_CALL createSpace(XrSession, const XrActionSpaceCreateInfo* info, XrSpace* out) {
    if (!fake.succeeds()) return XR_ERROR_RUNTIME_FAILURE;
    REQUIRE(info->poseInActionSpace.orientation.w == 1); *out = handle<XrSpace>(200 + ++fake.spaces); return XR_SUCCESS;
}
XrResult XRAPI_CALL destroySpace(XrSpace) { REQUIRE(fake.spaces > 0); --fake.spaces; return XR_SUCCESS; }
XrResult XRAPI_CALL sync(XrSession, const XrActionsSyncInfo* info) {
    REQUIRE(info->countActiveActionSets == 1); ++fake.syncs; return fake.syncResult;
}
XrResult XRAPI_CALL pose(XrSession, const XrActionStateGetInfo* info, XrActionStatePose* out) {
    out->isActive = active(info); return query(info);
}
XrResult XRAPI_CALL scalar(XrSession, const XrActionStateGetInfo* info, XrActionStateFloat* out) {
    out->isActive = active(info); out->currentState = .75f; return query(info);
}
XrResult XRAPI_CALL vector2(XrSession, const XrActionStateGetInfo* info, XrActionStateVector2f* out) {
    out->isActive = active(info); out->currentState = { .5f, -.5f }; return query(info);
}
XrResult XRAPI_CALL boolean(XrSession, const XrActionStateGetInfo* info, XrActionStateBoolean* out) {
    out->isActive = active(info) && (action(info) != Menu || side(info) == 0);
    out->currentState = XR_TRUE; return query(info);
}
XrResult XRAPI_CALL locate(XrSpace space, XrSpace base, XrTime time, XrSpaceLocation* out) {
    REQUIRE(base == fake.expectedBase); REQUIRE(time == fake.expectedTime); ++fake.locates;
    if (fake.failedLocateMask & (1u << (reinterpret_cast<uintptr_t>(space) - 201))) return XR_ERROR_RUNTIME_FAILURE;
    out->locationFlags = fake.flags; out->pose = {{0, 0, 0, 1}, {1, 2, 3}}; return XR_SUCCESS;
}
XrResult XRAPI_CALL profile(XrSession, XrPath hand, XrInteractionProfileState* out) {
    ++fake.profiles;
    if (fake.failedProfileMask & (hand == 2 ? 2 : 1)) return XR_ERROR_RUNTIME_FAILURE;
    out->interactionProfile = fake.currentProfile; return XR_SUCCESS;
}
Dispatch dispatch() {
    return { stringToPath, pathToString, createSet, destroySet, createAction, suggest, attach,
        createSpace, destroySpace, sync, pose, scalar, vector2, boolean, locate, profile };
}
void sample(OpenXRInput& input, bool focused = true) { input.sample(fake.expectedTime, fake.expectedBase, focused); }
void neutral(const OpenXRInput& input) {
    for (const auto& hand : input.snapshot().hands) {
        REQUIRE(!hand.grip.active && !hand.aim.active && hand.grip.flags == 0 && hand.aim.flags == 0);
        REQUIRE(!hand.trigger.active && hand.trigger.value == 0 && !hand.squeeze.active && hand.squeeze.value == 0);
        REQUIRE(!hand.stick.active && hand.stick.value.x == 0 && hand.stick.value.y == 0);
        REQUIRE(!hand.primary.active && !hand.primary.value && !hand.secondary.value && !hand.stickClick.value);
        REQUIRE(!hand.triggerTouch.value && !hand.stickTouch.value && !hand.primaryTouch.value &&
            !hand.secondaryTouch.value && !hand.thumbrestTouch.value && !hand.menu.active && !hand.menu.value);
    }
}
}
void* operator new(size_t size) {
    if (countAllocations) ++allocations;
    if (auto p = malloc(size ? size : 1)) return p; throw std::bad_alloc();
}
void* operator new[](size_t size) { return ::operator new(size); }
void operator delete(void* p) noexcept { free(p); }
void operator delete[](void* p) noexcept { free(p); }
void operator delete(void* p, size_t) noexcept { free(p); }
void operator delete[](void* p, size_t) noexcept { free(p); }
namespace akvr::log { void event(const char*, int32_t) { ++logEvents; } }

int main() {
    OpenXRInput input(dispatch());
    REQUIRE(input.initialize(handle<XrInstance>(1), handle<XrSession>(2)));
    const unsigned setupCalls = fake.calls;
    REQUIRE(input.initialize(handle<XrInstance>(1), handle<XrSession>(2)));
    REQUIRE(fake.calls == setupCalls && fake.attachCount == 1);
    countAllocations = true;
    sample(input);
    REQUIRE(fake.syncs == 1 && fake.locates == 4 && fake.profiles == 2);
    REQUIRE(input.snapshot().time == fake.expectedTime && input.snapshot().baseSpace == fake.expectedBase);
    REQUIRE(input.snapshot().hands[0].trigger.value == .75f && input.snapshot().hands[1].primary.value);
    REQUIRE(input.snapshot().hands[0].menu.active && input.snapshot().hands[0].menu.value);
    REQUIRE(!input.snapshot().hands[1].menu.active && !input.snapshot().hands[1].menu.value);
    REQUIRE(input.snapshot().hands[0].grip.value.position.x == 1);
    REQUIRE(!(input.snapshot().hands[0].grip.flags & XR_SPACE_LOCATION_POSITION_TRACKED_BIT));
    sample(input); REQUIRE(fake.syncs == 2 && fake.profiles == 2);
    XrEventDataSessionStateChanged unrelated{XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED};
    unrelated.session=handle<XrSession>(999); unrelated.state=XR_SESSION_STATE_VISIBLE;
    XrEventDataBuffer event{}; memcpy(&event,&unrelated,sizeof(unrelated)); input.handle_event(event);
    REQUIRE(input.snapshot().hands[0].primary.value); // unrelated sessions cannot invalidate our input
    unrelated.session=handle<XrSession>(2); memcpy(&event,&unrelated,sizeof(unrelated)); input.handle_event(event);
    neutral(input); sample(input);
    // Serialization/replay does not allocate, and never persists runtime handles.
    XrSpaceLocation head{XR_TYPE_SPACE_LOCATION}; head.pose.orientation.w=1;
    for(unsigned i=0;i<1000;++i) {
        const auto frame=akvr::trace::encode(input.snapshot(),head,false);
        REQUIRE(akvr::trace::valid(frame)); const auto replay=akvr::trace::decode(frame);
        REQUIRE(replay.baseSpace==XR_NULL_HANDLE && replay.hands[0].profile==XR_NULL_PATH);
        REQUIRE(replay.hands[1].primary.value==input.snapshot().hands[1].primary.value);
    }
    fake.flags = XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    sample(input); REQUIRE(input.snapshot().hands[0].grip.value.position.x == 0);
    REQUIRE(input.snapshot().hands[0].grip.value.orientation.w == 1);
    fake.flags = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
    sample(input); REQUIRE(input.snapshot().hands[1].aim.flags == fake.flags);
    fake.active = false; sample(input); neutral(input);
    fake.active = true; sample(input);
    const auto syncCount = fake.syncs;
    sample(input, false); neutral(input); REQUIRE(fake.syncs == syncCount);
    sample(input); REQUIRE(input.snapshot().hands[0].primary.value);
    fake.syncResult = XR_SESSION_NOT_FOCUSED; sample(input); neutral(input); REQUIRE(!input.snapshot().focused);
    fake.syncResult = XR_ERROR_RUNTIME_FAILURE; sample(input); neutral(input);
    const auto logged = logEvents; sample(input); REQUIRE(logEvents == logged);
    fake.syncResult = XR_SUCCESS; sample(input);
    fake.queryResult = XR_ERROR_RUNTIME_FAILURE; sample(input); neutral(input);
    const auto queryLogs = logEvents; sample(input); REQUIRE(logEvents == queryLogs);
    fake.queryResult = XR_SUCCESS;
    fake.currentProfile = 2; input.profiles_changed(); neutral(input); sample(input);
    REQUIRE(!strcmp(input.snapshot().hands[0].profileName, "profile-two"));
    fake.currentProfile = XR_NULL_PATH; input.profiles_changed(); sample(input);
    REQUIRE(input.snapshot().hands[0].profile == XR_NULL_PATH && input.snapshot().hands[0].profileName[0] == 0);
    fake.expectedBase = handle<XrSpace>(901); ++fake.expectedTime;
    input.invalidate(); neutral(input); sample(input);
    REQUIRE(input.snapshot().baseSpace == fake.expectedBase);
    // A failing left-hand action must not be "recovered" by the right hand's
    // successful query and therefore emit an error every frame.
    fake.failed[0] = 1u << Trigger;
    sample(input); REQUIRE(!input.snapshot().hands[0].trigger.active);
    REQUIRE(input.snapshot().hands[1].trigger.active);
    const auto partialLogs = logEvents;
    for (unsigned i = 0; i < 100; ++i) sample(input);
    REQUIRE(logEvents == partialLogs);
    fake.failed[0] = 0; sample(input);
    fake.failed[0] = 1u << Trigger; sample(input); REQUIRE(logEvents == partialLogs + 1);
    fake.failed[0] = 0;
    fake.failedLocateMask = 1; sample(input);
    REQUIRE(!input.snapshot().hands[0].grip.active && input.snapshot().hands[0].aim.active);
    REQUIRE(input.snapshot().hands[1].grip.active);
    fake.failedLocateMask = 0;
    fake.failedProfileMask = 1; input.profiles_changed(); sample(input);
    REQUIRE(input.snapshot().result == XR_ERROR_RUNTIME_FAILURE);
    fake.failedProfileMask = 0; fake.currentProfile = 2; sample(input);
    REQUIRE(!strcmp(input.snapshot().hands[0].profileName, "profile-two"));
    fake.syncResult = XR_ERROR_RUNTIME_FAILURE; sample(input);
    fake.syncResult = XR_SUCCESS; sample(input);
    const auto recoveredLogs = logEvents;
    fake.syncResult = XR_ERROR_RUNTIME_FAILURE; sample(input);
    REQUIRE(logEvents == recoveredLogs + 1); fake.syncResult = XR_SUCCESS;
    const auto sequence = input.snapshot().sequence;
    LARGE_INTEGER begin{}, end{}, freq{}; QueryPerformanceFrequency(&freq); QueryPerformanceCounter(&begin);
    for (unsigned i = 0; i < 10000; ++i) sample(input);
    QueryPerformanceCounter(&end);
    REQUIRE(input.snapshot().sequence == sequence + 10000);
    countAllocations = false;
    REQUIRE(allocations == 0);
    printf("Fake-dispatch sample mean: %.3f us (not runtime/headset timing)\n",
        1e6 * double(end.QuadPart - begin.QuadPart) / double(freq.QuadPart) / 10000);
    input.release_session(); neutral(input); REQUIRE(fake.spaces == 0 && fake.sets == 1);
    REQUIRE(input.initialize(handle<XrInstance>(1), handle<XrSession>(3))); REQUIRE(fake.attachCount == 2);
    input.release_instance(); REQUIRE(fake.spaces == 0 && fake.sets == 0);
    // Inject failure at every initialization call: all previously acquired
    // action spaces and action sets must be released, including partial arrays.
    for (unsigned fail = 1; fail <= setupCalls; ++fail) {
        fake = {}; fake.failAt = fail;
        OpenXRInput failing(dispatch());
        const bool initialized = failing.initialize(handle<XrInstance>(1), handle<XrSession>(2));
        REQUIRE(initialized == fake.failedHapticPath);
        if (!initialized) {
            REQUIRE(!failing.snapshot().ready); REQUIRE(fake.sets == 0 && fake.spaces == 0);
            sample(failing); neutral(failing); REQUIRE(failing.snapshot().result == XR_ERROR_RUNTIME_FAILURE);
        }
        failing.release_instance();
        REQUIRE(fake.sets == 0 && fake.spaces == 0);
    }
    printf("Controller lifecycle/state tests passed; %u failure points; zero sample allocations.\n", setupCalls);
    fake = {};
    fake.optionalProfiles = true;
    {
        OpenXRInput crossProfile(dispatch());
        crossProfile.set_controller_extensions(0x7f);
        REQUIRE(crossProfile.initialize(handle<XrInstance>(1), handle<XrSession>(2)));
        REQUIRE(fake.optionalSuggestions == 13);
        sample(crossProfile);
        REQUIRE(crossProfile.snapshot().result == XR_SUCCESS);
        crossProfile.release_instance();
    }
    // Deterministic transition soak: independently unavailable/failed controls,
    // focus changes, profiles, reference spaces and session destruction.
    uint32_t random = 0x41564b52;
    auto next = [&]() { random ^= random << 13; random ^= random >> 17; random ^= random << 5; return random; };
    allocations = 0;
    unsigned totalSamples = 0;
    for (unsigned cycle = 0; cycle < 1000; ++cycle) {
        fake = {};
        OpenXRInput soaking(dispatch());
        REQUIRE(soaking.prepare_instance(handle<XrInstance>(1)));
        REQUIRE(fake.spaces == 0 && fake.attachCount == 0);
        REQUIRE(soaking.initialize(handle<XrInstance>(1), handle<XrSession>(2)));
        countAllocations = true;
        for (unsigned frame = 0; frame < 250; ++frame) {
            const bool focused = (next() % 8) != 0;
            fake.syncResult = next() % 16 == 0 ? XR_ERROR_RUNTIME_FAILURE : XR_SUCCESS;
            fake.inactive[0] = next() & ((1u << ActionCount) - 1);
            fake.inactive[1] = next() & ((1u << ActionCount) - 1);
            fake.failed[0] = next() % 8 == 0 ? 1u << (next() % ActionCount) : 0;
            fake.failed[1] = next() % 8 == 0 ? 1u << (next() % ActionCount) : 0;
            fake.failedLocateMask = next() & 15;
            fake.flags = next() & 15;
            fake.expectedBase = handle<XrSpace>(900 + next() % 2);
            ++fake.expectedTime;
            if (next() % 32 == 0) { fake.currentProfile = next() % 3; soaking.profiles_changed(); }
            const auto syncsBefore = fake.syncs;
            sample(soaking, focused); ++totalSamples;
            REQUIRE(fake.syncs == syncsBefore + (focused ? 1 : 0));
            if (!focused || fake.syncResult != XR_SUCCESS) { neutral(soaking); continue; }
            for (unsigned h = 0; h < 2; ++h) {
                const auto& hand = soaking.snapshot().hands[h];
                const unsigned unavailable = fake.inactive[h] | fake.failed[h];
                const bool triggerActive = !(unavailable & (1u << Trigger));
                REQUIRE(hand.trigger.active == triggerActive);
                REQUIRE(hand.trigger.value == (triggerActive ? .75f : 0));
                REQUIRE(hand.primary.active == !(unavailable & (1u << Primary)));
                REQUIRE(hand.stick.active == !(unavailable & (1u << Stick)));
                const bool gripActive = !(unavailable & (1u << Grip)) && !(fake.failedLocateMask & (1u << (h * 2)));
                REQUIRE(hand.grip.active == gripActive);
                REQUIRE(hand.grip.flags == (gripActive ? fake.flags : 0));
                REQUIRE(hand.grip.value.position.x == (gripActive && (fake.flags & XR_SPACE_LOCATION_POSITION_VALID_BIT) ? 1 : 0));
            }
        }
        countAllocations = false;
        soaking.release_session(); neutral(soaking);
        soaking.release_instance(); REQUIRE(fake.sets == 0 && fake.spaces == 0);
    }
    REQUIRE(allocations == 0);
    printf("Transition soak passed: %u frames, 1000 lifecycles, zero sample allocations.\n", totalSamples);
}
