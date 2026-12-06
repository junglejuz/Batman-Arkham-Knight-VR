// Test-only runtime: use Khronos' independent API implementation for handle,
// action-type, binding-path and session validation, then add scripted input.
// Never distribute/install this DLL as a gameplay runtime.
#define xrNegotiateLoaderRuntimeInterface AkvrKhronosBaseNegotiate
#include "runtime_test.cpp"
#undef xrNegotiateLoaderRuntimeInterface
#include "simulated_openxr_runtime.h"

namespace {
using SimSession = XrSession_T;
SimStats stats{};
uint32_t step = 0;
bool waited = false, begun = false, synced = false;
XrTime predicted = 0;
XrSpace frameBase = XR_NULL_HANDLE;
struct ControllerSpace { unsigned hand; bool aim; };
std::map<XrSpace, ControllerSpace> controllerSpaces;
unsigned phase() { return step % 120; }
XrResult protocol_error() { ++stats.protocolErrors; return XR_ERROR_CALL_ORDER_INVALID; }
std::string hand_path(XrSession session, XrPath path) {
    auto* s = demoteFromHandle<XrSession, XrSession_T>(session);
    return pathToStdString(s->instance, path);
}
bool left(XrSession session, XrPath path) { return hand_path(session, path) == "/user/hand/left"; }
bool active(XrSession session, XrPath path) {
    return !(left(session, path) && phase() >= 20 && phase() < 30) &&
        !(!left(session, path) && phase() >= 94 && phase() < 100);
}
void event(XrSession session, const void* data, size_t size) {
    auto* s = demoteFromHandle<XrSession, XrSession_T>(session);
    auto* i = demoteFromHandle<XrInstance, XrInstance_T>(s->instance);
    XrEventDataBuffer buffer{};
    memcpy(&buffer, data, size);
    std::lock_guard<std::mutex> lock(i->instanceEventsMutex);
    i->instanceEvents.emplace_back(0, buffer);
}
XrResult XRAPI_CALL simProperties(XrInstance instance, XrInstanceProperties* properties) {
    auto result = RuntimeTestXrGetInstanceProperties(instance, properties);
    if (XR_SUCCEEDED(result)) strcpy_s(properties->runtimeName, "AKVR isolated controller simulator");
    return result;
}
XrResult XRAPI_CALL simWait(XrSession session, const XrFrameWaitInfo* info, XrFrameState* state) {
    if (waited || begun) return protocol_error();
    if (phase() == 110) { ++stats.injectedWaitFailures; return XR_ERROR_RUNTIME_FAILURE; }
    const auto result = RuntimeTestXrWaitFrame(session, info, state);
    if (XR_SUCCEEDED(result)) {
        predicted = 1000000000LL + static_cast<XrTime>(stats.waits) * 11111111LL;
        state->predictedDisplayTime = predicted; state->predictedDisplayPeriod = 11111111LL;
        state->shouldRender = XR_FALSE; // Headless: intentionally no GPU or compositor.
        waited = true; frameBase = XR_NULL_HANDLE; ++stats.waits;
    }
    return result;
}
XrResult XRAPI_CALL simBegin(XrSession session, const XrFrameBeginInfo* info) {
    if (!waited || begun) return protocol_error();
    waited = false;
    if (phase() == 111) { ++stats.injectedBeginFailures; return XR_ERROR_RUNTIME_FAILURE; }
    const auto result = RuntimeTestXrBeginFrame(session, info);
    if (XR_SUCCEEDED(result)) { begun = true; synced = false; ++stats.begins; }
    return result;
}
XrResult XRAPI_CALL simEnd(XrSession session, const XrFrameEndInfo* info) {
    if (!begun || info->displayTime != predicted || info->layerCount != 0) return protocol_error();
    const auto result = RuntimeTestXrEndFrame(session, info);
    if (XR_SUCCEEDED(result)) { begun = false; ++stats.ends; }
    return result;
}
XrResult XRAPI_CALL simSync(XrSession session, const XrActionsSyncInfo* info) {
    if (!begun || synced || info->countActiveActionSets != 1) return protocol_error();
    synced = true; ++stats.syncs;
    const auto result = RuntimeTestXrSyncActions(session, info);
    if (XR_FAILED(result) || result == XR_SESSION_NOT_FOCUSED) return result;
    if (phase() >= 40 && phase() < 50) return XR_ERROR_RUNTIME_FAILURE;
    return result;
}
XrResult XRAPI_CALL simPose(XrSession session, const XrActionStateGetInfo* info, XrActionStatePose* state) {
    if (!begun || !synced) return protocol_error();
    const auto result = RuntimeTestXrGetActionStatePose(session, info, state);
    if (XR_SUCCEEDED(result)) state->isActive = active(session, info->subactionPath);
    return result;
}
XrResult XRAPI_CALL simFloat(XrSession session, const XrActionStateGetInfo* info, XrActionStateFloat* state) {
    if (!begun || !synced) return protocol_error();
    const auto result = RuntimeTestXrGetActionStateFloat(session, info, state);
    if (XR_FAILED(result)) return result;
    const bool isLeft = left(session, info->subactionPath);
    auto* action = demoteFromHandle<XrAction, XrAction_T>(info->action);
    if (isLeft && action->actionName == "trigger" && phase() >= 50 && phase() < 60) return XR_ERROR_RUNTIME_FAILURE;
    state->isActive = active(session, info->subactionPath);
    state->currentState = isLeft ? .25f : .75f;
    state->changedSinceLastSync = XR_TRUE; state->lastChangeTime = predicted;
    return result;
}
XrResult XRAPI_CALL simVector(XrSession session, const XrActionStateGetInfo* info, XrActionStateVector2f* state) {
    if (!begun || !synced) return protocol_error();
    const auto result = RuntimeTestXrGetActionStateVector2f(session, info, state);
    if (XR_SUCCEEDED(result)) {
        state->isActive = active(session, info->subactionPath);
        state->currentState = {left(session, info->subactionPath) ? -.5f : .5f, .125f};
        state->changedSinceLastSync = XR_TRUE; state->lastChangeTime = predicted;
    }
    return result;
}
XrResult XRAPI_CALL simBool(XrSession session, const XrActionStateGetInfo* info, XrActionStateBoolean* state) {
    if (!begun || !synced) return protocol_error();
    const auto result = RuntimeTestXrGetActionStateBoolean(session, info, state);
    if (XR_SUCCEEDED(result)) {
        state->isActive = active(session, info->subactionPath);
        state->currentState = (step + (left(session, info->subactionPath) ? 0 : 1)) % 2;
        state->changedSinceLastSync = XR_TRUE; state->lastChangeTime = predicted;
    }
    return result;
}
XrResult XRAPI_CALL simProfile(XrSession session, XrPath hand, XrInteractionProfileState* state) {
    const auto result = RuntimeTestXrGetCurrentInteractionProfile(session, hand, state);
    if (XR_FAILED(result)) return result;
    if (phase() == 96 && left(session, hand)) return XR_ERROR_RUNTIME_FAILURE;
    if (!active(session, hand)) { state->interactionProfile = XR_NULL_PATH; return XR_SUCCESS; }
    auto* s = demoteFromHandle<XrSession, XrSession_T>(session);
    return RuntimeTestXrStringToPath(s->instance, "/interaction_profiles/oculus/touch_controller", &state->interactionProfile);
}
XrResult XRAPI_CALL simCreateSpace(XrSession session, const XrActionSpaceCreateInfo* info, XrSpace* space) {
    const auto result = RuntimeTestXrCreateActionSpace(session, info, space);
    if (XR_SUCCEEDED(result)) {
        auto* action = demoteFromHandle<XrAction, XrAction_T>(info->action);
        controllerSpaces[*space] = {left(session, info->subactionPath) ? 0u : 1u, action->actionName == "aim_pose"};
    }
    return result;
}
XrResult XRAPI_CALL simDestroySpace(XrSpace space) {
    controllerSpaces.erase(space);
    return RuntimeTestXrDestroySpace(space);
}
XrResult XRAPI_CALL simLocate(XrSpace space, XrSpace base, XrTime time, XrSpaceLocation* location) {
    if (!begun || time != predicted || (frameBase && frameBase != base)) return protocol_error();
    frameBase = base;
    const auto result = RuntimeTestXrLocateSpace(space, base, time, location);
    if (XR_FAILED(result)) return result;
    const auto it = controllerSpaces.find(space);
    location->pose = {{0, 0, 0, 1}, {0, 1.7f, 0}};
    location->locationFlags = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
        XR_SPACE_LOCATION_POSITION_TRACKED_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    if (it == controllerSpaces.end()) { ++stats.headLocates; return result; }
    ++stats.handLocates;
    if (it->second.hand == 1 && it->second.aim && phase() >= 60 && phase() < 70) return XR_ERROR_RUNTIME_FAILURE;
    if (phase() >= 70 && phase() < 80)
        location->locationFlags = XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    if (phase() >= 80 && phase() < 90)
        location->locationFlags = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
    const auto* basePtr = demoteFromHandle<XrSpace, XrSpace_T>(base);
    location->pose.position = {it->second.hand ? .3f : -.3f,
        basePtr->referenceSpaceType == XR_REFERENCE_SPACE_TYPE_STAGE ? 1.2f : .2f,
        it->second.aim ? -.6f : -.4f};
    return result;
}
XrResult XRAPI_CALL simGipa(XrInstance instance, const char* name, PFN_xrVoidFunction* function) {
#define SIM_FUNCTION(api, impl) if (!strcmp(name, "xr" #api)) { *function = reinterpret_cast<PFN_xrVoidFunction>(&impl); return XR_SUCCESS; }
    SIM_FUNCTION(GetInstanceProcAddr, simGipa)
    SIM_FUNCTION(GetInstanceProperties, simProperties)
    SIM_FUNCTION(WaitFrame, simWait) SIM_FUNCTION(BeginFrame, simBegin) SIM_FUNCTION(EndFrame, simEnd)
    SIM_FUNCTION(SyncActions, simSync) SIM_FUNCTION(GetActionStatePose, simPose)
    SIM_FUNCTION(GetActionStateFloat, simFloat) SIM_FUNCTION(GetActionStateVector2f, simVector)
    SIM_FUNCTION(GetActionStateBoolean, simBool) SIM_FUNCTION(GetCurrentInteractionProfile, simProfile)
    SIM_FUNCTION(CreateActionSpace, simCreateSpace) SIM_FUNCTION(DestroySpace, simDestroySpace)
    SIM_FUNCTION(LocateSpace, simLocate)
#undef SIM_FUNCTION
    return RuntimeTestXrGetInstanceProcAddr(instance, name, function);
}
}
extern "C" __declspec(dllexport) XrResult XRAPI_CALL xrNegotiateLoaderRuntimeInterface(
    const XrNegotiateLoaderInfo* info, XrNegotiateRuntimeRequest* request) {
    const auto result = AkvrKhronosBaseNegotiate(info, request);
    if (XR_SUCCEEDED(result)) request->getInstanceProcAddr = simGipa;
    return result;
}
extern "C" __declspec(dllexport) void simSetStep(XrSession session, uint32_t value) {
    if (waited || begun) { ++stats.protocolErrors; return; }
    if (value == UINT32_MAX) {
        switchSessionState(session, XR_SESSION_STATE_LOSS_PENDING); ++stats.lossEvents; return;
    }
    step = value;
    auto* s = demoteFromHandle<XrSession, SimSession>(session);
    const auto desired = phase() >= 30 && phase() < 35 ? XR_SESSION_STATE_VISIBLE : XR_SESSION_STATE_FOCUSED;
    if (s->sessionState != desired) switchSessionState(session, desired);
    if (phase() == 20 || phase() == 30 || phase() == 90 || phase() == 94 || phase() == 96 || phase() == 100) {
        XrEventDataInteractionProfileChanged changed{XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED}; changed.session = session;
        event(session, &changed, sizeof(changed)); ++stats.profileEvents;
    }
    if (phase() == 100) {
        XrEventDataReferenceSpaceChangePending recenter{XR_TYPE_EVENT_DATA_REFERENCE_SPACE_CHANGE_PENDING};
        recenter.session = session; recenter.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_LOCAL;
        recenter.changeTime = 1000000000LL + static_cast<XrTime>(stats.waits) * 11111111LL;
        recenter.poseValid = XR_TRUE; recenter.poseInPreviousSpace.orientation.w = 1;
        event(session, &recenter, sizeof(recenter)); ++stats.recenterEvents;
    }
}
extern "C" __declspec(dllexport) void simGetStats(SimStats* out) {
    *out = stats;
    out->instances = static_cast<uint32_t>(g.instances.size());
    for (const auto& instance : g.instances) {
        out->sessions += static_cast<uint32_t>(instance->sessions.size());
        out->sets += static_cast<uint32_t>(instance->actionSets.size());
        for (const auto& session : instance->sessions) out->spaces += static_cast<uint32_t>(session->spaces.size());
    }
}
