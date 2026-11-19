#include "../src/input/openxr_input.h"
#include "../src/input/input_trace_reader.h"
#include "../src/input/gameplay_pad.h"
#include "simulated_openxr_runtime.h"
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>

namespace {
void require(bool condition, const char* what, int line) {
    if (!condition) { fprintf(stderr, "line %d: %s\n", line, what); exit(1); }
}
#define REQUIRE(x) require((x), #x, __LINE__)
#define XR_OK(x) REQUIRE((x) == XR_SUCCESS)
void neutral(const akvr::input::InputSnapshot& snapshot) {
    for (const auto& hand : snapshot.hands) {
        REQUIRE(!hand.grip.active && !hand.aim.active && !hand.grip.flags && !hand.aim.flags);
        REQUIRE(!hand.trigger.active && !hand.trigger.value && !hand.squeeze.active && !hand.squeeze.value);
        REQUIRE(!hand.stick.active && !hand.stick.value.x && !hand.stick.value.y);
        const akvr::input::Value<bool>* buttons[] = { &hand.stickClick, &hand.primary, &hand.secondary,
            &hand.triggerTouch, &hand.stickTouch, &hand.primaryTouch, &hand.secondaryTouch, &hand.thumbrestTouch };
        for (auto button : buttons) REQUIRE(!button->active && !button->value);
    }
}
}
int wmain(int argc, wchar_t** argv) {
    REQUIRE(argc == 2);
    wchar_t tracePath[MAX_PATH]{}; FILE* traceFile = nullptr;
    if (GetEnvironmentVariableW(L"AKVR_SIM_TRACE_PATH",tracePath,MAX_PATH)) {
        REQUIRE(_wfopen_s(&traceFile,tracePath,L"wb") == 0);
        REQUIRE(akvr::trace::write_header(traceFile,akvr::trace::Source::SimulatedRuntime));
    }
    wchar_t manifest[4096]{};
    REQUIRE(GetEnvironmentVariableW(L"XR_RUNTIME_JSON", manifest, 4096) != 0);
    REQUIRE(wcsstr(manifest, L"sim-runtime") != nullptr);
    // Hold one reference to the fixture while the real loader loads/unloads it.
    HMODULE runtime = LoadLibraryW(argv[1]); REQUIRE(runtime != nullptr);
    const auto setStep = reinterpret_cast<SimSetStep>(GetProcAddress(runtime, "simSetStep"));
    const auto getStats = reinterpret_cast<SimGetStats>(GetProcAddress(runtime, "simGetStats"));
    REQUIRE(setStep && getStats);
    akvr::input::Dispatch api{};
#define AKVR_SIM_LOAD(name) api.name = &xr##name;
    AKVR_INPUT_FUNCTIONS(AKVR_SIM_LOAD)
#undef AKVR_SIM_LOAD
    uint64_t expectedSyncs = 0, expectedBegins = 0, checkedSamples = 0;
    unsigned focusLosses = 0, syncFailures = 0, waitFailures = 0, beginFailures = 0;
    unsigned recenterEvents = 0, profileEvents = 0, lossEvents = 0, repeatFrames = 0;
    constexpr unsigned InstanceCycles = 10, SessionsPerInstance = 10, FramesPerSession = 240;
    for (unsigned instanceCycle = 0; instanceCycle < InstanceCycles; ++instanceCycle) {
        XrInstance instance = XR_NULL_HANDLE;
        XrInstanceCreateInfo create{XR_TYPE_INSTANCE_CREATE_INFO};
        strcpy_s(create.applicationInfo.applicationName, "AKVR isolated simulator host");
        create.applicationInfo.apiVersion = XR_API_VERSION_1_0;
        const char* extension = "XR_MND_headless";
        create.enabledExtensionCount = 1; create.enabledExtensionNames = &extension;
        XR_OK(xrCreateInstance(&create, &instance));
        XrInstanceProperties properties{XR_TYPE_INSTANCE_PROPERTIES};
        XR_OK(xrGetInstanceProperties(instance, &properties));
        REQUIRE(!strcmp(properties.runtimeName, "AKVR isolated controller simulator"));
        XrSystemGetInfo systemInfo{XR_TYPE_SYSTEM_GET_INFO}; systemInfo.formFactor = XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY;
        XrSystemId system{}; XR_OK(xrGetSystem(instance, &systemInfo, &system));
        akvr::input::OpenXRInput input(api);
        akvr::input::GameplayPad mapped; mapped.enable(true);
        for (unsigned sessionCycle = 0; sessionCycle < SessionsPerInstance; ++sessionCycle) {
            XrSessionCreateInfo sessionCreate{XR_TYPE_SESSION_CREATE_INFO}; sessionCreate.systemId = system;
            XrSession session = XR_NULL_HANDLE;
            XR_OK(xrCreateSession(instance, &sessionCreate, &session));
            REQUIRE(input.initialize(instance, session));
            REQUIRE(input.initialize(instance, session)); // no double attachment
            XrSpace local = XR_NULL_HANDLE, stage = XR_NULL_HANDLE, view = XR_NULL_HANDLE;
            XrReferenceSpaceCreateInfo reference{XR_TYPE_REFERENCE_SPACE_CREATE_INFO}; reference.poseInReferenceSpace.orientation.w = 1;
            reference.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_LOCAL;
            XR_OK(xrCreateReferenceSpace(session, &reference, &local));
            reference.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_STAGE;
            XR_OK(xrCreateReferenceSpace(session, &reference, &stage));
            reference.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_VIEW;
            XR_OK(xrCreateReferenceSpace(session, &reference, &view));
            XrSessionState state = XR_SESSION_STATE_UNKNOWN;
            bool running = false;
            auto pump = [&]() {
                for (;;) {
                    XrEventDataBuffer event{XR_TYPE_EVENT_DATA_BUFFER};
                    const auto result = xrPollEvent(instance, &event);
                    if (result == XR_EVENT_UNAVAILABLE) break;
                    XR_OK(result);
                    input.handle_event(event); // exact production input event policy
                    if(!input.snapshot().focused) mapped.suspend();
                    if (event.type == XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED) {
                        const auto& changed = reinterpret_cast<const XrEventDataSessionStateChanged&>(event);
                        REQUIRE(changed.session == session); state = changed.state;
                        if (state == XR_SESSION_STATE_READY) {
                            XrSessionBeginInfo begin{XR_TYPE_SESSION_BEGIN_INFO};
                            begin.primaryViewConfigurationType = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
                            XR_OK(xrBeginSession(session, &begin)); running = true;
                        } else if (state == XR_SESSION_STATE_STOPPING) {
                            XR_OK(xrEndSession(session)); running = false;
                        } else if (state == XR_SESSION_STATE_LOSS_PENDING) {
                            running = false; ++lossEvents;
                        }
                    } else if (event.type == XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED) {
                        ++profileEvents;
                    } else if (event.type == XR_TYPE_EVENT_DATA_REFERENCE_SPACE_CHANGE_PENDING) {
                        ++recenterEvents;
                    }
                }
            };
            pump(); REQUIRE(running && state == XR_SESSION_STATE_FOCUSED);
            for (unsigned frame = 0; frame < FramesPerSession; ++frame) {
                const unsigned phase = frame % 120;
                const unsigned globalStep = (instanceCycle * SessionsPerInstance + sessionCycle) * FramesPerSession + frame;
                setStep(session, globalStep); pump();
                REQUIRE(running);
                // Model frame-lock repeat submissions: runtime frames advance,
                // but the application's input snapshot must not be resampled.
                const auto oldSequence = input.snapshot().sequence;
                const unsigned repeats = phase == 10 ? 1 : (phase == 11 ? 2 : 0);
                for (unsigned repeat = 0; repeat < repeats; ++repeat) {
                    XrFrameWaitInfo repeatWait{XR_TYPE_FRAME_WAIT_INFO}; XrFrameState repeatState{XR_TYPE_FRAME_STATE};
                    XR_OK(xrWaitFrame(session, &repeatWait, &repeatState));
                    XrFrameBeginInfo repeatBegin{XR_TYPE_FRAME_BEGIN_INFO}; XR_OK(xrBeginFrame(session, &repeatBegin));
                    XrFrameEndInfo repeatEnd{XR_TYPE_FRAME_END_INFO};
                    repeatEnd.displayTime = repeatState.predictedDisplayTime;
                    repeatEnd.environmentBlendMode = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
                    XR_OK(xrEndFrame(session, &repeatEnd)); ++expectedBegins; ++repeatFrames;
                    REQUIRE(input.snapshot().sequence == oldSequence);
                }
                XrFrameWaitInfo waitInfo{XR_TYPE_FRAME_WAIT_INFO}; XrFrameState frameState{XR_TYPE_FRAME_STATE};
                const auto waited = xrWaitFrame(session, &waitInfo, &frameState);
                if (phase == 110) {
                    REQUIRE(waited == XR_ERROR_RUNTIME_FAILURE); input.invalidate(); neutral(input.snapshot()); ++waitFailures; continue;
                }
                XR_OK(waited);
                XrFrameBeginInfo beginInfo{XR_TYPE_FRAME_BEGIN_INFO};
                const auto began = xrBeginFrame(session, &beginInfo);
                if (phase == 111) {
                    REQUIRE(began == XR_ERROR_RUNTIME_FAILURE); input.invalidate(); neutral(input.snapshot()); ++beginFailures; continue;
                }
                XR_OK(began); ++expectedBegins;
                const auto base = phase >= 100 ? stage : local;
                XrSpaceLocation head{XR_TYPE_SPACE_LOCATION};
                XR_OK(xrLocateSpace(view, base, frameState.predictedDisplayTime, &head));
                input.sample(frameState.predictedDisplayTime, base, state == XR_SESSION_STATE_FOCUSED);
                ++checkedSamples;
                const auto& snapshot = input.snapshot();
                mapped.publish(snapshot,globalStep);
                XINPUT_STATE mappedState{};
                REQUIRE(mapped.read(0,&mappedState,globalStep)==ERROR_SUCCESS);
                if(!snapshot.ready || !snapshot.focused) {
                    const XINPUT_GAMEPAD empty{};
                    REQUIRE(!memcmp(&mappedState.Gamepad,&empty,sizeof(empty)));
                } else {
                    REQUIRE(mappedState.Gamepad.bLeftTrigger==(snapshot.hands[0].trigger.active?64:0));
                    REQUIRE(mappedState.Gamepad.bRightTrigger==(snapshot.hands[1].trigger.active?191:0));
                    REQUIRE(((mappedState.Gamepad.wButtons&XINPUT_GAMEPAD_RIGHT_SHOULDER)!=0)==snapshot.hands[1].primary.value); // right A = grapple
                    REQUIRE(((mappedState.Gamepad.wButtons&XINPUT_GAMEPAD_X)!=0)==snapshot.hands[0].primary.value);
                }
                if(traceFile) {
                    const auto traceFrame=akvr::trace::encode(snapshot,head,base==stage);
                    REQUIRE(fwrite(&traceFrame,sizeof(traceFrame),1,traceFile)==1);
                }
                REQUIRE(snapshot.ready && snapshot.time == frameState.predictedDisplayTime && snapshot.baseSpace == base);
                REQUIRE(std::isfinite(snapshot.sampleUs) && snapshot.sampleUs >= 0);
                if (state != XR_SESSION_STATE_FOCUSED) { neutral(snapshot); ++focusLosses; }
                else {
                    ++expectedSyncs;
                    if (phase >= 40 && phase < 50) {
                        neutral(snapshot); REQUIRE(snapshot.result == XR_ERROR_RUNTIME_FAILURE); ++syncFailures;
                    } else {
                        for (unsigned h = 0; h < 2; ++h) {
                            const bool active = !(h == 0 && phase >= 20 && phase < 30) && !(h == 1 && phase >= 94 && phase < 100);
                            const auto& hand = snapshot.hands[h];
                            const bool triggerActive = active && !(h == 0 && phase >= 50 && phase < 60);
                            REQUIRE(hand.trigger.active == triggerActive);
                            REQUIRE(hand.trigger.value == (triggerActive ? (h ? .75f : .25f) : 0));
                            REQUIRE(hand.squeeze.active == active && hand.grip.active == active);
                            REQUIRE(hand.aim.active == (active && !(h == 1 && phase >= 60 && phase < 70)));
                            REQUIRE(hand.stick.active == active);
                            REQUIRE(hand.stick.value.x == (active ? (h ? .5f : -.5f) : 0));
                            const akvr::input::Value<bool>* buttons[] = {&hand.stickClick, &hand.primary, &hand.secondary,
                                &hand.triggerTouch, &hand.stickTouch, &hand.primaryTouch, &hand.secondaryTouch, &hand.thumbrestTouch};
                            for (const auto button : buttons) {
                                REQUIRE(button->active == active);
                                REQUIRE(button->value == (active && (globalStep + (h ? 1 : 0)) % 2 != 0));
                            }
                            if (active) {
                                const bool validPosition = !(phase >= 70 && phase < 80);
                                REQUIRE(((hand.grip.flags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0) == validPosition);
                                REQUIRE(hand.grip.value.position.x == (validPosition ? (h ? .3f : -.3f) : 0));
                                REQUIRE(hand.grip.value.position.y == (validPosition ? (base == stage ? 1.2f : .2f) : 0));
                                if (phase >= 80 && phase < 90)
                                    REQUIRE(!(hand.grip.flags & (XR_SPACE_LOCATION_POSITION_TRACKED_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT)));
                            } else REQUIRE(hand.grip.flags == 0);
                        }
                        if (phase == 97) REQUIRE(snapshot.hands[0].profileName[0] != 0); // retry recovered
                    }
                }
                XrFrameEndInfo end{XR_TYPE_FRAME_END_INFO}; end.displayTime = frameState.predictedDisplayTime;
                end.environmentBlendMode = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
                XR_OK(xrEndFrame(session, &end));
            }
            if (sessionCycle % 2) setStep(session, UINT32_MAX);
            else XR_OK(xrRequestExitSession(session));
            pump(); REQUIRE(!running);
            neutral(input.snapshot());
            input.release_session();
            XR_OK(xrDestroySpace(view)); XR_OK(xrDestroySpace(stage)); XR_OK(xrDestroySpace(local));
            XR_OK(xrDestroySession(session));
            SimStats live{}; getStats(&live);
            REQUIRE(live.sessions == 0 && live.spaces == 0 && live.sets == 1);
        }
        input.release_instance(); XR_OK(xrDestroyInstance(instance));
        SimStats live{}; getStats(&live); REQUIRE(live.instances == 0 && live.sessions == 0 && live.sets == 0 && live.spaces == 0);
    }
    SimStats final{}; getStats(&final);
    REQUIRE(final.protocolErrors == 0 && final.begins == final.ends && final.ends == expectedBegins);
    REQUIRE(final.syncs == expectedSyncs && final.headLocates == checkedSamples);
    REQUIRE(final.injectedWaitFailures == waitFailures && final.injectedBeginFailures == beginFailures);
    REQUIRE(final.profileEvents == profileEvents && final.recenterEvents == recenterEvents);
    REQUIRE(final.lossEvents == lossEvents && lossEvents == 50 && repeatFrames == 600);
    REQUIRE(focusLosses && syncFailures && waitFailures && beginFailures && final.handLocates);
    printf("PASS real loader + simulated runtime: 10 instances, 100 sessions, 24000 scripted steps, %llu sampled frames.\n", checkedSamples);
    printf("Balanced frames %llu; syncs %llu; hand locations %llu; protocol errors %u; live resources 0.\n",
        final.ends, final.syncs, final.handLocates, final.protocolErrors);
    printf("Injected wait/begin failures %u/%u; focus-loss frames %u; failed-sync frames %u; profile/recenter events %u/%u.\n",
        waitFailures, beginFailures, focusLosses, syncFailures, profileEvents, recenterEvents);
    printf("Session-loss events %u; repeat submissions without input resampling %u.\n", lossEvents, repeatFrames);
    if(traceFile) {
        REQUIRE(fclose(traceFile)==0);
        akvr::trace::Reader replay; REQUIRE(replay.open(tracePath)); REQUIRE(replay.count()==checkedSamples);
        for(uint32_t i=0;i<replay.count();++i) { akvr::trace::Frame frame{}; REQUIRE(replay.read(i,frame)); }
        printf("Inspection trace: %llu frames written and checksum-verified on replay.\n",checkedSamples);
    }
    FreeLibrary(runtime);
}
