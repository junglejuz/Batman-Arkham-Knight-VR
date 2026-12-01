#pragma once
#include <openxr/openxr.h>
#include <cstdint>

namespace akvr::input {
// All methods and snapshot reads belong to the Present thread. No game bindings.
enum Action : unsigned { Grip, Aim, Trigger, Squeeze, Stick, StickClick,
    Primary, Secondary, TriggerTouch, StickTouch, PrimaryTouch, SecondaryTouch,
    ThumbrestTouch, Menu, ActionCount };
template<class T> struct Value { T value{}; bool active = false; };
struct Pose {
    XrPosef value{{0, 0, 0, 1}, {0, 0, 0}};
    XrSpaceLocationFlags flags = 0;
    bool active = false;
};
struct Hand {
    Pose grip{}, aim{};
    Value<float> trigger{}, squeeze{};
    Value<XrVector2f> stick{};
    Value<bool> stickClick{}, primary{}, secondary{}, triggerTouch{}, stickTouch{},
        primaryTouch{}, secondaryTouch{}, thumbrestTouch{}, menu{};
    XrPath profile = XR_NULL_PATH;
    char profileName[XR_MAX_PATH_LENGTH]{};
};
struct InputSnapshot {
    uint64_t sequence = 0;
    XrTime time = 0;
    XrSpace baseSpace = XR_NULL_HANDLE;
    bool focused = false, ready = false;
    XrResult result = XR_SUCCESS;
    double sampleUs = 0;
    Hand hands[2]{};
};
#define AKVR_INPUT_FUNCTIONS(X) \
    X(StringToPath) X(PathToString) X(CreateActionSet) X(DestroyActionSet) \
    X(CreateAction) X(SuggestInteractionProfileBindings) X(AttachSessionActionSets) \
    X(CreateActionSpace) X(DestroySpace) X(SyncActions) X(GetActionStatePose) \
    X(GetActionStateFloat) X(GetActionStateVector2f) X(GetActionStateBoolean) \
    X(LocateSpace) X(GetCurrentInteractionProfile) X(ApplyHapticFeedback)
struct Dispatch {
#define AKVR_INPUT_MEMBER(name) PFN_xr##name name = nullptr;
    AKVR_INPUT_FUNCTIONS(AKVR_INPUT_MEMBER)
#undef AKVR_INPUT_MEMBER
};
inline constexpr const char* ControllerProfileExtensions[] = {
    "XR_META_touch_controller_plus", "XR_FB_touch_controller_pro", "XR_BD_controller_interaction",
    "XR_HTC_vive_cosmos_controller_interaction", "XR_HTC_vive_focus3_controller_interaction",
    "XR_EXT_hp_mixed_reality_controller", "XR_EXT_samsung_odyssey_controller"
};
class OpenXRInput {
public:
    explicit OpenXRInput(Dispatch dispatch) : api_(dispatch) {}
    OpenXRInput(const OpenXRInput&) = delete;
    OpenXRInput& operator=(const OpenXRInput&) = delete;
    // Shared production/simulator event handling. Ignores other sessions.
    void handle_event(const XrEventDataBuffer& event);
    // Instance-only action/binding validation; does not need a connected HMD.
    bool prepare_instance(XrInstance instance);
    void set_controller_extensions(unsigned mask) { controllerExtensions_ = mask; }
    bool initialize(XrInstance instance, XrSession session);
    void release_session();
    void release_instance();
    void invalidate();
    void profiles_changed() { profilesDirty_ = true; invalidate(); }
    void sample(XrTime time, XrSpace base, bool focused);
    void apply_haptic(unsigned hand, float amplitude, float durationSeconds, float frequencyHz);
    const InputSnapshot& snapshot() const { return snapshot_; }
private:
    bool check(XrResult result, const char* operation, unsigned slot = 0);
    void refresh_profiles();
    Dispatch api_;
    XrInstance instance_ = XR_NULL_HANDLE;
    XrSession session_ = XR_NULL_HANDLE;
    XrActionSet set_ = XR_NULL_HANDLE;
    XrAction actions_[ActionCount]{};
    XrAction haptic_ = XR_NULL_HANDLE;
    XrPath hands_[2]{};
    unsigned controllerExtensions_ = 0;
    XrSpace spaces_[2][2]{};
    InputSnapshot snapshot_{};
    bool ready_ = false, profilesDirty_ = true;
    XrResult initializationResult_ = XR_SUCCESS;
    double ticksToUs_ = 0;
    struct Error { const char* operation = nullptr; XrResult result = XR_SUCCESS; };
    // 0..17 initialization operations, 18..22 profile/sync, then independent
    // per-hand/action query and locate slots. No string searches while sampling.
    Error errors_[24 + 4 * ActionCount]{};
};
} // namespace akvr::input
