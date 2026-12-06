#include "openxr_input.h"
#include "../core/input_log.h"
#include <windows.h>
#include <cstdio>
#include <cstring>

namespace akvr::input {
namespace {
constexpr const char* Names[ActionCount] = { "grip_pose", "aim_pose", "trigger", "squeeze", "stick",
    "stick_click", "primary", "secondary", "trigger_touch", "stick_touch", "primary_touch",
    "secondary_touch", "thumbrest_touch", "pause_menu" };
constexpr XrActionType Types[ActionCount] = { XR_ACTION_TYPE_POSE_INPUT, XR_ACTION_TYPE_POSE_INPUT,
    XR_ACTION_TYPE_FLOAT_INPUT, XR_ACTION_TYPE_FLOAT_INPUT, XR_ACTION_TYPE_VECTOR2F_INPUT,
    XR_ACTION_TYPE_BOOLEAN_INPUT, XR_ACTION_TYPE_BOOLEAN_INPUT, XR_ACTION_TYPE_BOOLEAN_INPUT,
    XR_ACTION_TYPE_BOOLEAN_INPUT, XR_ACTION_TYPE_BOOLEAN_INPUT, XR_ACTION_TYPE_BOOLEAN_INPUT,
    XR_ACTION_TYPE_BOOLEAN_INPUT, XR_ACTION_TYPE_BOOLEAN_INPUT, XR_ACTION_TYPE_BOOLEAN_INPUT };
constexpr const char* Components[ActionCount] = { "grip/pose", "aim/pose", "trigger/value", "squeeze/value",
    "thumbstick", "thumbstick/click", nullptr, nullptr, "trigger/touch", "thumbstick/touch",
    nullptr, nullptr, "thumbrest/touch", "menu/click" };
constexpr unsigned pose = (1u << Grip) | (1u << Aim);
constexpr unsigned analog = pose | (1u << Trigger) | (1u << Squeeze);
constexpr unsigned stick = (1u << Stick) | (1u << StickClick);
constexpr unsigned face = (1u << Primary) | (1u << Secondary);
constexpr unsigned touch = (1u << TriggerTouch) | (1u << StickTouch) | (1u << PrimaryTouch) | (1u << SecondaryTouch);
constexpr unsigned touchWithRest = touch | (1u << ThumbrestTouch);
constexpr unsigned questControls = analog | stick | face | touchWithRest | (1u << Menu);
struct ControllerProfile {
    const char* name;
    unsigned actions;
    const char* trigger = "trigger/value";
    const char* squeeze = "squeeze/value";
    bool indexFaceButtons = false;
    const char* stickTouch = "thumbstick/touch";
    unsigned extension = 0;
};
constexpr ControllerProfile Profiles[] = {
    {"oculus/touch_controller", questControls},
    {"valve/index_controller", analog | stick | face | touch, "trigger/value", "squeeze/value", true},
    {"htc/vive_controller", analog | (1u << StickTouch), "trigger/value", "squeeze/click", false, "trackpad/touch"},
    {"microsoft/motion_controller", analog | stick | (1u << StickTouch), "trigger/value", "squeeze/click", false, "trackpad/touch"},
    {"khr/simple_controller", pose | (1u << Trigger), "select/click"},
    {"meta/touch_controller_plus", questControls, "trigger/value", "squeeze/value", false, "thumbstick/touch", 1u << 0},
    {"facebook/touch_controller_pro", questControls, "trigger/value", "squeeze/value", false, "thumbstick/touch", 1u << 1},
    {"bytedance/pico_neo3_controller", analog | stick | face | touch, "trigger/value", "squeeze/value", false, "thumbstick/touch", 1u << 2},
    {"bytedance/pico4_controller", analog | stick | face | touch, "trigger/value", "squeeze/value", false, "thumbstick/touch", 1u << 2},
    {"bytedance/pico_g3_controller", pose | (1u << Trigger) | stick, "trigger/value", nullptr, false, nullptr, 1u << 2},
    {"htc/vive_cosmos_controller", analog | stick | face | (1u << StickTouch), "trigger/value", "squeeze/click", false, "thumbstick/touch", 1u << 3},
    {"htc/vive_focus3_controller", analog | stick | face | (1u << TriggerTouch) | (1u << StickTouch) | (1u << ThumbrestTouch), "trigger/value", "squeeze/value", false, "thumbstick/touch", 1u << 4},
    {"hp/mixed_reality_controller", analog | stick | face, "trigger/value", "squeeze/value", false, nullptr, 1u << 5},
    {"samsung/odyssey_controller", analog | stick | (1u << StickTouch), "trigger/value", "squeeze/click", false, "trackpad/touch", 1u << 6},
};
}
bool OpenXRInput::check(XrResult result, const char* operation, unsigned slot) {
    if (!slot) {
        for (; slot < 17; ++slot)
            if (!errors_[slot].operation || !strcmp(errors_[slot].operation, operation)) break;
    }
    auto& error = errors_[slot];
    error.operation = operation;
    if (XR_FAILED(result) && error.result != result) log::event(operation, result);
    error.result = result;
    if (XR_FAILED(result)) snapshot_.result = result;
    return XR_SUCCEEDED(result);
}
void OpenXRInput::invalidate() {
    const auto sequence = snapshot_.sequence;
    snapshot_ = {};
    snapshot_.sequence = sequence;
    snapshot_.ready = ready_;
    snapshot_.result = initializationResult_;
    profilesDirty_ = true;
}
void OpenXRInput::handle_event(const XrEventDataBuffer& event) {
    if (event.type == XR_TYPE_EVENT_DATA_INSTANCE_LOSS_PENDING) { release_instance(); return; }
    if (!session_) return;
    if (event.type == XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED) {
        const auto& changed = reinterpret_cast<const XrEventDataSessionStateChanged&>(event);
        if (changed.session != session_) return;
        if (changed.state == XR_SESSION_STATE_EXITING || changed.state == XR_SESSION_STATE_LOSS_PENDING)
            release_session();
        else if (changed.state != XR_SESSION_STATE_FOCUSED) invalidate();
    } else if (event.type == XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED) {
        const auto& changed = reinterpret_cast<const XrEventDataInteractionProfileChanged&>(event);
        if (changed.session == session_) profiles_changed();
    } else if (event.type == XR_TYPE_EVENT_DATA_REFERENCE_SPACE_CHANGE_PENDING) {
        const auto& changed = reinterpret_cast<const XrEventDataReferenceSpaceChangePending&>(event);
        if (changed.session == session_) invalidate();
    }
}
void OpenXRInput::release_session() {
    for (auto& hand : spaces_) for (auto& space : hand) {
        if (space) api_.DestroySpace(space);
        space = XR_NULL_HANDLE;
    }
    session_ = XR_NULL_HANDLE;
    ready_ = false;
    profilesDirty_ = true;
    invalidate();
}
void OpenXRInput::release_instance() {
    release_session();
    if (set_) api_.DestroyActionSet(set_); // destroys its actions too
    set_ = XR_NULL_HANDLE;
    instance_ = XR_NULL_HANDLE;
    for (auto& action : actions_) action = XR_NULL_HANDLE;
    haptic_ = XR_NULL_HANDLE;
    for (auto& hand : hands_) hand = XR_NULL_PATH;
}
bool OpenXRInput::prepare_instance(XrInstance instance) {
    if (instance_ == instance && set_) return true;
    if (instance_ != instance) release_instance();
    instance_ = instance;
    initializationResult_ = XR_SUCCESS;
    LARGE_INTEGER frequency{};
    QueryPerformanceFrequency(&frequency);
    ticksToUs_ = 1e6 / double(frequency.QuadPart);
    // On failure, retain no partial resources. The caller attempts once per
    // session, never reattaching an already attached action set.
    auto fail = [&]() {
        const XrResult error = snapshot_.result;
        release_instance(); initializationResult_ = error; snapshot_.result = error; return false;
    };
    if (!set_) {
        if (!check(api_.StringToPath(instance, "/user/hand/left", &hands_[0]), "left hand path") ||
            !check(api_.StringToPath(instance, "/user/hand/right", &hands_[1]), "right hand path")) return fail();
        XrActionSetCreateInfo setInfo{XR_TYPE_ACTION_SET_CREATE_INFO};
        strcpy_s(setInfo.actionSetName, "akvr_observation");
        strcpy_s(setInfo.localizedActionSetName, "AKVR controller diagnostics");
        if (!check(api_.CreateActionSet(instance, &setInfo, &set_), "create action set")) return fail();
        for (unsigned a = 0; a < ActionCount; ++a) {
            XrActionCreateInfo info{XR_TYPE_ACTION_CREATE_INFO};
            strcpy_s(info.actionName, Names[a]); strcpy_s(info.localizedActionName, Names[a]);
            info.actionType = Types[a]; info.countSubactionPaths = 2; info.subactionPaths = hands_;
            if (!check(api_.CreateAction(set_, &info, &actions_[a]), "create action")) return fail();
        }
        {
            XrActionCreateInfo hinfo{XR_TYPE_ACTION_CREATE_INFO};
            strcpy_s(hinfo.actionName, "combat_haptic");
            strcpy_s(hinfo.localizedActionName, "Combat haptic feedback");
            hinfo.actionType = XR_ACTION_TYPE_VIBRATION_OUTPUT;
            hinfo.countSubactionPaths = 2;
            hinfo.subactionPaths = hands_;
            if (!check(api_.CreateAction(set_, &hinfo, &haptic_), "create haptic action")) return fail();
        }
        auto suggest = [&](const ControllerProfile& profile, bool includeMenu) {
            XrInteractionProfileSuggestedBinding suggestion{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
            char profilePath[128];
            snprintf(profilePath, sizeof(profilePath), "/interaction_profiles/%s", profile.name);
            const auto profileResult = api_.StringToPath(instance, profilePath, &suggestion.interactionProfile);
            if (XR_FAILED(profileResult)) return profileResult;
            XrActionSuggestedBinding bindings[2 * (ActionCount + 1)]{};
            unsigned count = 0;
            for (unsigned h = 0; h < 2; ++h) {
                for (unsigned a = 0; a < ActionCount; ++a) {
                    if (!(profile.actions & (1u << a))) continue;
                    if (a == Menu && (h != 0 || !includeMenu)) continue;
                    const bool ab = h || profile.indexFaceButtons;
                    const char* component = Components[a];
                    switch (a) {
                        case Trigger: component = profile.trigger; break;
                        case Squeeze: component = profile.squeeze; break;
                        case StickTouch: component = profile.stickTouch; break;
                        case Primary: component = ab ? "a/click" : "x/click"; break;
                        case Secondary: component = ab ? "b/click" : "y/click"; break;
                        case PrimaryTouch: component = ab ? "a/touch" : "x/touch"; break;
                        case SecondaryTouch: component = ab ? "b/touch" : "y/touch"; break;
                    }
                    char path[128];
                    snprintf(path, sizeof(path), "/user/hand/%s/input/%s", h ? "right" : "left", component);
                    XrPath binding{};
                    const auto result = api_.StringToPath(instance, path, &binding);
                    if (XR_FAILED(result)) return result;
                    bindings[count++] = {actions_[a], binding};
                }
                if (haptic_) {
                    char hpath[64];
                    snprintf(hpath, sizeof(hpath), "/user/hand/%s/output/haptic", h ? "right" : "left");
                    XrPath hbinding{};
                    if (XR_SUCCEEDED(api_.StringToPath(instance, hpath, &hbinding)))
                        bindings[count++] = {haptic_, hbinding};
                }
            }
            suggestion.countSuggestedBindings = count;
            suggestion.suggestedBindings = bindings;
            return api_.SuggestInteractionProfileBindings(instance, &suggestion);
        };
        unsigned supported = 0;
        XrResult touchResult = XR_SUCCESS;
        for (const auto& profile : Profiles) {
            if (profile.extension && !(controllerExtensions_ & profile.extension)) continue;
            auto result = suggest(profile, true);
            // Some runtimes reject the app menu path. Keep the existing bindings in that case.
            if (result == XR_ERROR_PATH_UNSUPPORTED && (profile.actions & (1u << Menu))) {
                log::event("pause menu binding unsupported", result);
                result = suggest(profile, false);
            }
            if (&profile == Profiles) touchResult = result;
            if (XR_SUCCEEDED(result)) ++supported;
            else log::event(profile.name, result);
        }
        if (!supported) {
            check(touchResult, "suggest controller bindings");
            return fail();
        }
    }
    return true;
}
bool OpenXRInput::initialize(XrInstance instance, XrSession session) {
    if (ready_ && instance_ == instance && session_ == session) return true;
    if (!prepare_instance(instance)) return false;
    release_session();
    session_ = session;
    auto fail = [&]() {
        const XrResult error = snapshot_.result;
        release_instance(); initializationResult_ = error; snapshot_.result = error; return false;
    };
    // Create all spaces before attachment, so initialization failures cannot
    // leave a session attached to resources we need to replace.
    for (unsigned h = 0; h < 2; ++h) for (unsigned p = 0; p < 2; ++p) {
        XrActionSpaceCreateInfo info{XR_TYPE_ACTION_SPACE_CREATE_INFO};
        info.action = actions_[p]; info.subactionPath = hands_[h]; info.poseInActionSpace.orientation.w = 1;
        if (!check(api_.CreateActionSpace(session, &info, &spaces_[h][p]), "create action space")) return fail();
    }
    XrSessionActionSetsAttachInfo attach{XR_TYPE_SESSION_ACTION_SETS_ATTACH_INFO};
    attach.countActionSets = 1; attach.actionSets = &set_;
    if (!check(api_.AttachSessionActionSets(session, &attach), "attach action set")) return fail();
    ready_ = true; profilesDirty_ = true; invalidate();
    log::event("input ready", XR_SUCCESS);
    return true;
}
void OpenXRInput::refresh_profiles() {
    profilesDirty_ = false;
    for (unsigned h = 0; h < 2; ++h) {
        auto& hand = snapshot_.hands[h];
        const XrPath previous = hand.profile;
        const bool hadName = hand.profileName[0] != 0;
        XrInteractionProfileState state{XR_TYPE_INTERACTION_PROFILE_STATE};
        hand.profile = XR_NULL_PATH; hand.profileName[0] = 0;
        if (!check(api_.GetCurrentInteractionProfile(session_, hands_[h], &state), "get profile", 18 + h * 2)) {
            profilesDirty_ = true; continue;
        }
        hand.profile = state.interactionProfile;
        if (hand.profile) {
            uint32_t count = 0;
            if (!check(api_.PathToString(instance_, hand.profile, sizeof(hand.profileName), &count,
                hand.profileName), "profile name", 19 + h * 2)) {
                hand.profileName[0] = 0; profilesDirty_ = true;
            }
        }
        if (previous != hand.profile || (!hadName && hand.profileName[0]))
            log::event(h ? "right interaction profile changed" : "left interaction profile changed", XR_SUCCESS);
    }
}
void OpenXRInput::sample(XrTime time, XrSpace base, bool focused) {
    LARGE_INTEGER start{}, end{};
    QueryPerformanceCounter(&start);
    // Reset values each frame, retaining only profile identity. Invalid input
    // can never leak a previous press or pose validity into a new frame.
    Hand profiles[2]{};
    for (unsigned h = 0; h < 2; ++h) {
        profiles[h].profile = snapshot_.hands[h].profile;
        memcpy(profiles[h].profileName, snapshot_.hands[h].profileName, sizeof(profiles[h].profileName));
    }
    const auto sequence = snapshot_.sequence;
    snapshot_ = {}; snapshot_.sequence = sequence + 1; snapshot_.ready = ready_;
    snapshot_.result = initializationResult_;
    snapshot_.time = time; snapshot_.baseSpace = base; snapshot_.focused = focused;
    for (unsigned h = 0; h < 2; ++h) snapshot_.hands[h] = profiles[h];
    auto finish = [&]() {
        QueryPerformanceCounter(&end);
        snapshot_.sampleUs = double(end.QuadPart - start.QuadPart) * ticksToUs_;
    };
    if (!ready_ || !focused) { finish(); return; }
    XrActiveActionSet active{set_, XR_NULL_PATH};
    XrActionsSyncInfo sync{XR_TYPE_ACTIONS_SYNC_INFO};
    sync.countActiveActionSets = 1; sync.activeActionSets = &active;
    const XrResult result = api_.SyncActions(session_, &sync);
    check(result, "sync actions", 22);
    // XR_SESSION_NOT_FOCUSED is a success code, but provides no usable input.
    if (result != XR_SUCCESS) {
        snapshot_.result = result;
        snapshot_.focused = false; finish(); return;
    }
    if (profilesDirty_) refresh_profiles();
    for (unsigned h = 0; h < 2; ++h) {
        auto& hand = snapshot_.hands[h];
        Value<bool>* buttons[] = { &hand.stickClick, &hand.primary, &hand.secondary, &hand.triggerTouch,
            &hand.stickTouch, &hand.primaryTouch, &hand.secondaryTouch, &hand.thumbrestTouch, &hand.menu };
        for (unsigned a = 0; a < ActionCount; ++a) {
            XrActionStateGetInfo get{XR_TYPE_ACTION_STATE_GET_INFO};
            get.action = actions_[a]; get.subactionPath = hands_[h];
            const unsigned errorSlot = 24 + 2 * (h * ActionCount + a);
            if (a <= Aim) {
                Pose& pose = a == Grip ? hand.grip : hand.aim;
                XrActionStatePose state{XR_TYPE_ACTION_STATE_POSE};
                if (check(api_.GetActionStatePose(session_, &get, &state), "pose state", errorSlot) && state.isActive) {
                    XrSpaceLocation location{XR_TYPE_SPACE_LOCATION};
                    if (check(api_.LocateSpace(spaces_[h][a], base, time, &location), "locate hand", errorSlot + 1)) {
                        pose.active = true; pose.flags = location.locationFlags;
                        if (pose.flags & XR_SPACE_LOCATION_POSITION_VALID_BIT) pose.value.position = location.pose.position;
                        if (pose.flags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) pose.value.orientation = location.pose.orientation;
                    }
                }
            } else if (a == Trigger || a == Squeeze) {
                auto& value = a == Trigger ? hand.trigger : hand.squeeze;
                XrActionStateFloat state{XR_TYPE_ACTION_STATE_FLOAT};
                if (check(api_.GetActionStateFloat(session_, &get, &state), "float state", errorSlot) && state.isActive)
                    value = {state.currentState, true};
            } else if (a == Stick) {
                XrActionStateVector2f state{XR_TYPE_ACTION_STATE_VECTOR2F};
                if (check(api_.GetActionStateVector2f(session_, &get, &state), "stick state", errorSlot) && state.isActive)
                    hand.stick = {state.currentState, true};
            } else {
                XrActionStateBoolean state{XR_TYPE_ACTION_STATE_BOOLEAN};
                if (check(api_.GetActionStateBoolean(session_, &get, &state), "button state", errorSlot) && state.isActive)
                    *buttons[a - StickClick] = {state.currentState != XR_FALSE, true};
            }
        }
    }
    finish();
}
void OpenXRInput::apply_haptic(unsigned hand, float amplitude, float durationSeconds, float frequencyHz) {
    if (!ready_ || !session_ || !haptic_ || !api_.ApplyHapticFeedback || hand > 1) return;
    if (!(amplitude > 0.f) || !(durationSeconds > 0.f)) return;
    XrHapticVibration vib{XR_TYPE_HAPTIC_VIBRATION};
    vib.duration = static_cast<XrDuration>(durationSeconds * 1e9);
    vib.frequency = frequencyHz > 0.f ? frequencyHz : XR_FREQUENCY_UNSPECIFIED;
    vib.amplitude = amplitude > 1.f ? 1.f : amplitude;
    XrHapticActionInfo info{XR_TYPE_HAPTIC_ACTION_INFO};
    info.action = haptic_;
    info.subactionPath = hands_[hand];
    api_.ApplyHapticFeedback(session_, &info, reinterpret_cast<const XrHapticBaseHeader*>(&vib));
}
}
