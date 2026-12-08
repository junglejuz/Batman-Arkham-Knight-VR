#include "../world_view_trace.h"
#include "gameplay_bridge.h"
#include "batarang_aim.h"
#include "cape_stun_swipe.h"
#include "gadget_holsters.h"
#include "gameplay_pad.h"
#include "movement_intent.h"
#include "forearm_wheel_input.h"
#include "../camera.h"
#include "../hud_attachments.h"
#include "../core/atomic_snapshot.h"
namespace { akvr::input::GameplayPad pad(true); std::atomic<int> direction{0}; std::atomic<float> deadzone{.3f}; }
namespace {
akvr::input::MovementIntent movementIntent;
struct HandleButtons { uint64_t tick; unsigned mask; float leftHeight, rightHeight; };
akvr::AtomicSnapshot<HandleButtons> handleButtons;
struct WheelInput { uint64_t tick; float steering; unsigned hands; };
akvr::AtomicSnapshot<WheelInput> wheelInput;
struct BattleInput { uint64_t tick; unsigned grips; };
akvr::AtomicSnapshot<BattleInput> battleInput;
struct BattleTurn { uint64_t tick; float axis; };
akvr::AtomicSnapshot<BattleTurn> battleTurn;
struct CombatEvadeInput { uint64_t tick; float right, forward; unsigned stickClicks; float rStickX, rStickY; };
akvr::AtomicSnapshot<CombatEvadeInput> combatEvadeInput;
akvr::input::ForearmWheelInput forearmWheel;

struct CapePawn { uint64_t tick; uintptr_t pawn; akvr::input::CapePawnMode mode; bool grounded; };
akvr::AtomicSnapshot<CapePawn> capePawn;
struct CapeGrabOffer { uint64_t tick; uintptr_t pawn; unsigned eligible, nearby; };
struct CapeGrabResult { uint64_t tick; uintptr_t pawn; uint64_t interruption; unsigned hands; };
akvr::AtomicSnapshot<CapeGrabOffer> capeGrabOffer;
akvr::AtomicSnapshot<CapeGrabResult> capeGrabResult;
struct CapeGesture { uint64_t tick; uintptr_t pawn; uint64_t interruption; int phase; };
akvr::AtomicSnapshot<CapeGesture> capeGesture;
struct CapeDiagnostic { uint64_t tick; unsigned flags; float hands[6]; };
akvr::AtomicSnapshot<CapeDiagnostic> capeDiagnostic;
struct CapeStunOffer { uint64_t tick; uintptr_t pawn; };
struct CapeStunEvent { uint64_t tick; uintptr_t pawn; uint64_t interruption; int direction; float velocity; };
struct CapeStunContext { uint64_t tick; uint64_t interruption; };
akvr::AtomicSnapshot<CapeStunOffer> capeStunOffer;
akvr::AtomicSnapshot<CapeStunEvent> capeStunEvent;
akvr::AtomicSnapshot<CapeStunContext> capeStunContext;
akvr::input::CapeStunSwipe capeStunSwipe;
std::atomic<uint64_t> gripOwner{0}, ejectRequest{0};
std::atomic<bool> calibration{false};
}
bool akvr_gameplay_batmobile_turn(float& turn)
{
    BattleTurn sample{};
    const auto now = GetTickCount64();
    if (!battleTurn.read(sample) || !sample.tick || now < sample.tick || now - sample.tick > 100) return false;
    turn = sample.axis;
    return true;
}
extern "C" __declspec(dllexport) void akvr_cape_stun_offer(void* pawn)
{
    capeStunOffer.publish({GetTickCount64(), reinterpret_cast<uintptr_t>(pawn)});
}
extern "C" __declspec(dllexport) int akvr_cape_stun_read_v2(void* pawn, uint64_t* lastTick, float* velocity)
{
    if (!pawn || !lastTick || !pad.enabled()) return 0;
    CapeStunEvent event{};
    const auto now = GetTickCount64();
    if (!capeStunEvent.read(event) || event.pawn != reinterpret_cast<uintptr_t>(pawn) ||
        event.tick <= *lastTick || event.tick > now || now - event.tick > 100 ||
        event.interruption != pad.interruption()) return 0;
    *lastTick = event.tick;
    if (velocity) *velocity = event.velocity;
    return event.direction;
}
extern "C" __declspec(dllexport) int akvr_cape_stun_read(void* pawn, uint64_t* lastTick)
{
    return akvr_cape_stun_read_v2(pawn,lastTick,nullptr);
}
extern "C" __declspec(dllexport) int akvr_cape_stun_context()
{
    CapeStunContext context{};
    const auto now = GetTickCount64();
    return pad.enabled() && capeStunContext.read(context) && context.tick &&
        now >= context.tick && now - context.tick <= 125 && context.interruption == pad.interruption();
}
extern "C" __declspec(dllexport) void akvr_cape_pawn_state_v2(void* pawn, int mode, int grounded)
{
    using akvr::input::CapePawnMode;
    const auto state = pawn && mode >= 1 && mode <= static_cast<int>(CapePawnMode::EdgeLaunch)
        ? static_cast<CapePawnMode>(mode) : CapePawnMode::Unavailable;
    capePawn.publish({GetTickCount64(), reinterpret_cast<uintptr_t>(pawn), state, grounded != 0});
}
extern "C" __declspec(dllexport) void akvr_cape_pawn_state(void* pawn, int mode)
{
    akvr_cape_pawn_state_v2(pawn, mode, mode == static_cast<int>(akvr::input::CapePawnMode::CanPrepare));
}
static CapeGesture current_cape_gesture()
{
    CapeGesture gesture{};
    const auto now = GetTickCount64();
    if (pad.enabled() && capeGesture.read(gesture) && gesture.tick && now >= gesture.tick &&
        now - gesture.tick < 100 && gesture.interruption == pad.interruption())
        return gesture;
    return {};
}
extern "C" __declspec(dllexport) int akvr_cape_gesture_phase() { return current_cape_gesture().phase; }
extern "C" __declspec(dllexport) int akvr_cape_input_diagnostic(float* hands)
{
    CapeDiagnostic sample{};
    const auto now = GetTickCount64();
    if (!hands || !capeDiagnostic.read(sample) || !sample.tick || now < sample.tick || now - sample.tick > 150)
        return -1;
    memcpy(hands, sample.hands, sizeof(sample.hands));
    return static_cast<int>(sample.flags);
}
extern "C" __declspec(dllexport) int akvr_cape_launch_ready(void* pawn)
{
    const auto gesture = current_cape_gesture();
    return pawn && gesture.pawn == reinterpret_cast<uintptr_t>(pawn) &&
        (gesture.phase == static_cast<int>(akvr::input::CapeGlide::Phase::Ready) ||
         gesture.phase == static_cast<int>(akvr::input::CapeGlide::Phase::Starting));
}
extern "C" __declspec(dllexport) void akvr_cape_grab_offer(void* pawn, unsigned eligible, unsigned nearby)
{
    capeGrabOffer.publish({GetTickCount64(), reinterpret_cast<uintptr_t>(pawn), eligible & 3, nearby & 3});
}
extern "C" __declspec(dllexport) unsigned akvr_cape_grab_hands(void* pawn)
{
    CapeGrabResult result{};
    const auto now = GetTickCount64();
    return pad.enabled() && capeGrabResult.read(result) && result.tick && now >= result.tick &&
        now - result.tick < 100 && result.interruption == pad.interruption() &&
        result.pawn == reinterpret_cast<uintptr_t>(pawn) ? result.hands : 0;
}
extern "C" __declspec(dllexport) void akvr_batmobile_battle_input(int eligible, unsigned grips)
{
    battleInput.publish({eligible ? GetTickCount64() : 0, grips & 3});
}
extern "C" __declspec(dllexport) void akvr_batmobile_wheel_input(float steering, unsigned hands)
{
    const bool active = (hands & 3) && std::isfinite(steering);
    wheelInput.publish({active ? GetTickCount64() : 0, active ? steering : 0.f, hands & 3});
}
extern "C" __declspec(dllexport) int akvr_batmobile_handle_buttons(float* leftHeight, float* rightHeight)
{
    HandleButtons buttons{};
    const auto now = GetTickCount64();
    if (!leftHeight || !rightHeight || !handleButtons.read(buttons) ||
        !buttons.tick || now - buttons.tick > 100) return -1;
    *leftHeight = buttons.leftHeight;
    *rightHeight = buttons.rightHeight;
    return static_cast<int>(buttons.mask);
}
extern "C" __declspec(dllexport) void akvr_batmobile_handle_input(int command)
{
    const auto now = GetTickCount64();
    calibration.store(command == 3);
    gripOwner.store(command ? now : 0);
    if (command == 2) ejectRequest.store(now);
    if (!command || command == 3 || command == 4) ejectRequest.store(0);
}
bool akvr_gameplay_enabled() { return pad.enabled(); }
extern "C" __declspec(dllexport) int akvr_gameplay_movement_state(float* right, float* forward) {
    if(!right || !forward) return 0;
    *right=0; *forward=0;
    XrVector2f axes{};
    if(!pad.enabled()) return 0;
    const auto state=movementIntent.read_state(GetTickCount64(),pad.interruption(),axes);
    *right=axes.x; *forward=axes.y;
    return static_cast<int>(state);
}
extern "C" __declspec(dllexport) int akvr_gameplay_movement_intent(float* right, float* forward) {
    return akvr_gameplay_movement_state(right,forward)==static_cast<int>(akvr::input::MovementState::moving);
}
extern "C" __declspec(dllexport) void akvr_combat_block_grapple(int block) {
    pad.set_combat_block_grapple(block != 0);
}
extern "C" __declspec(dllexport) int akvr_combat_evade_read(float* right, float* forward, unsigned* stickClicks) {
    CombatEvadeInput sample{};
    const auto now = GetTickCount64();
    if (!combatEvadeInput.read(sample) || !sample.tick || now < sample.tick || now - sample.tick > 125) return 0;
    if (right) *right = sample.right;
    if (forward) *forward = sample.forward;
    if (stickClicks) *stickClicks = sample.stickClicks;
    return 1;
}
extern "C" __declspec(dllexport) int akvr_combat_right_stick_read(float* x, float* y) {
    CombatEvadeInput sample{};
    const auto now = GetTickCount64();
    if (!combatEvadeInput.read(sample) || !sample.tick || now < sample.tick || now - sample.tick > 125) return 0;
    if (x) *x = sample.rStickX;
    if (y) *y = sample.rStickY;
    return 1;
}
void akvr_gameplay_enable(bool value) { pad.enable(value); }
void akvr_gameplay_suspend() { pad.suspend(); ejectRequest.store(0); }
void akvr_gameplay_recenter() { pad.suspend(); }
extern "C" __declspec(dllexport) int akvr_forearm_call_batmobile() {
    if (!pad.enabled()) return 0;
    pad.request_batmobile(GetTickCount64());
    return 1;
}
extern "C" __declspec(dllexport) int akvr_forearm_mission_input(int hand, float* x, float* y, unsigned* confirm) {
    if (!pad.enabled()) return 0;
    return forearmWheel.read_mission(hand, GetTickCount64(), x, y, confirm);
}
extern "C" __declspec(dllexport) int akvr_forearm_select_stick(int side, float* x, float* y) {
    return forearmWheel.read(side, GetTickCount64(), x, y);
}
void akvr_gameplay_publish(const akvr::input::InputSnapshot& rawSnapshot,
    const XrSpaceLocation& head,float referenceYaw,bool onFoot,bool gameplayView) {
    auto snapshot = rawSnapshot;
    forearmWheel.route(snapshot, GetTickCount64(), onFoot && gameplayView);
    bool orient=direction.load()==1 && onFoot;
    float heading=0;
    bool valid=(head.locationFlags&XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) &&
        akvr::input::horizontal_heading(head.pose.orientation,referenceYaw,heading);
    float exitHeading = 0, exitControl = 0;
    uint64_t exitTicket = 0;
    static akvr::input::RailExitStick railExitStick;
    if (onFoot && gameplayView && akvr_grapple_rail_exit_heading(exitHeading, exitControl, exitTicket)) {
        const auto& stick = snapshot.hands[0].stick;
        const bool moving = stick.active && std::hypot(stick.value.x, stick.value.y) > deadzone.load();
        if (railExitStick.update(exitTicket, moving, exitHeading)) {
            orient = valid = true;
            heading = railExitStick.worldYaw - exitControl;
        }
    }
    const auto now = GetTickCount64();
    movementIntent.publish(snapshot,now,pad.interruption(),onFoot && gameplayView,orient,valid,heading,deadzone.load());
    const auto owner = gripOwner.load(), eject = ejectRequest.load();
    const bool capture = owner && now - owner < 125 && !onFoot;
    static bool squeeze[2]{};
    unsigned mask = 0;
    float height[2]{};
    if (snapshot.ready && snapshot.focused) {
        for (unsigned hand = 0; hand < 2; ++hand) {
            const auto& input = snapshot.hands[hand];
            constexpr auto tracked = XR_SPACE_LOCATION_POSITION_VALID_BIT | XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
            if (input.squeeze.active && std::isfinite(input.squeeze.value) && input.grip.active &&
                (input.grip.flags & tracked) == tracked && std::isfinite(input.grip.value.position.y)) {
                height[hand] = input.grip.value.position.y;
                squeeze[hand] = input.squeeze.value >= (squeeze[hand] ? .45f : .65f);
                mask |= 1u << (hand + 4);
                if (squeeze[hand]) mask |= 1u << hand;
            } else squeeze[hand] = false;
        }
        if (snapshot.hands[1].primary.active && snapshot.hands[1].primary.value) mask |= 4;
        if (snapshot.hands[1].secondary.active && snapshot.hands[1].secondary.value) mask |= 8;
        if (snapshot.hands[1].stickClick.active) {
            mask |= 128;
            if (snapshot.hands[1].stickClick.value) mask |= 64;
        }
    }
    handleButtons.publish({now, mask, height[0], height[1]});
    {
        float evRight = 0.f, evForward = 0.f, rStickX = 0.f, rStickY = 0.f;
        unsigned evClicks = 0;
        if (snapshot.ready && snapshot.focused && onFoot && gameplayView) {
            const auto& leftStick = snapshot.hands[0].stick;
            if (leftStick.active && std::isfinite(leftStick.value.x) && std::isfinite(leftStick.value.y)) {
                evRight = std::clamp(leftStick.value.x, -1.f, 1.f);
                evForward = std::clamp(leftStick.value.y, -1.f, 1.f);
            }
            const auto& rStick = snapshot.hands[1].stick;
            if (rStick.active && std::isfinite(rStick.value.x) && std::isfinite(rStick.value.y)) {
                rStickX = std::clamp(rStick.value.x, -1.f, 1.f);
                rStickY = std::clamp(rStick.value.y, -1.f, 1.f);
            }
            if (snapshot.hands[0].stickClick.active && snapshot.hands[0].stickClick.value) evClicks |= 1u;
            if (snapshot.hands[1].stickClick.active && snapshot.hands[1].stickClick.value) evClicks |= 2u;
        }
        combatEvadeInput.publish({snapshot.ready && snapshot.focused && onFoot && gameplayView ? now : 0, evRight, evForward, evClicks, rStickX, rStickY});
    }
    int ejectButton = 0;
    if (capture && eject && snapshot.focused && now - eject < 220) {
        const auto ms = now - eject;
        ejectButton = (ms >= 30 && ms < 75) || (ms >= 120 && ms < 220) ? 1 : 2;
    }
    WheelInput wheel{};
    const bool calibrating = capture && calibration.load();
    const bool steering = capture && !calibrating && !ejectButton && (mask & 48) == 48 &&
        wheelInput.read(wheel) && (wheel.hands & mask) && wheel.tick && now >= wheel.tick && now - wheel.tick < 100;
    BattleInput battle{};
    const bool reserve = !onFoot && battleInput.read(battle) && battle.tick && now >= battle.tick && now - battle.tick < 125;
    const bool activeBattle = !onFoot && gameplayView && akvr_batmobile_battle_active();
    const bool cockpitBattle = activeBattle && pad.enabled() && akvr_batmobile_cockpit_controls_active();
    const auto& rightStick = snapshot.hands[1].stick;
    const float rawTurn = rightStick.active && std::isfinite(rightStick.value.x)
        ? std::clamp(rightStick.value.x, -1.f, 1.f) : 0.f;
    const float turn = std::copysign(std::clamp((std::abs(rawTurn) - .20f) / .80f, 0.f, 1.f), rawTurn);
    battleTurn.publish({cockpitBattle && snapshot.ready && snapshot.focused ? now : 0, turn});
    CapePawn pawn{};
    akvr::input::CapeFrame cape{};
    if (gameplayView && capePawn.read(pawn) && pawn.tick && now >= pawn.tick && now - pawn.tick < 125)
        cape = {head, pawn.pawn, pawn.mode, pawn.grounded};
    CapeGrabOffer offer{};
    const bool usableGrab = pad.enabled() && onFoot && gameplayView && !capture && !reserve &&
        capeGrabOffer.read(offer) && offer.pawn && offer.tick && now >= offer.tick && now - offer.tick < 100;
    static uintptr_t grabPawn = 0;
    const uintptr_t nextPawn = usableGrab ? offer.pawn : 0;
    const bool samePawn = nextPawn == grabPawn;
    grabPawn = nextPawn;
    const auto interruption = pad.interruption();
    const bool stunContext = pad.enabled() && onFoot && gameplayView && snapshot.ready && snapshot.focused;
    capeStunContext.publish({stunContext ? now : 0, interruption});
    const bool batarangAim = onFoot && gameplayView && akvr_batarang_aim_held(now);
    pad.publish(snapshot,now,orient,valid,heading,deadzone.load(),capture,ejectButton,
        calibrating, steering, wheel.steering, reserve ? battle.grips : 0, reserve, cape,
        usableGrab && samePawn ? offer.eligible : 0, usableGrab && samePawn ? offer.nearby : 0,
        (mask >> 4) & 3, !gameplayView, batarangAim,
        akvr_holsters_on(), activeBattle, cockpitBattle, onFoot);
    CapeStunOffer stunOffer{};
    int gadgetHand = -1;
    pad.gadget_pad_diag(nullptr, nullptr, &gadgetHand);
    const bool stunEligible = stunContext && !batarangAim &&
        gadgetHand < 0 && pad.wheel_state() == 0 && !pad.cape_grab_hands() &&
        capeStunOffer.read(stunOffer) && stunOffer.pawn && stunOffer.tick <= now &&
        now - stunOffer.tick < 100;
    static uintptr_t stunPawn = 0;
    const uintptr_t nextStunPawn = stunEligible ? stunOffer.pawn : 0;
    float stunVelocity = 0.f;
    const int stun = capeStunSwipe.update(snapshot, head,
        stunEligible && nextStunPawn == stunPawn, interruption, &stunVelocity);
    if (stun)
        capeStunEvent.publish({now, nextStunPawn, interruption, stun, stunVelocity});
    else if (!stunEligible || nextStunPawn != stunPawn || !snapshot.ready || !snapshot.focused)
        capeStunEvent.publish({});
    stunPawn = nextStunPawn;
    capeGrabResult.publish({now, nextPawn, interruption, pad.cape_grab_hands()});
    capeGesture.publish({now, snapshot.ready && snapshot.focused && gameplayView ? cape.pawn : 0,
        interruption, static_cast<int>(pad.cape_phase())});
    CapeDiagnostic diagnostic{now};
    diagnostic.flags = (snapshot.ready ? 1u : 0u) | (snapshot.focused ? 2u : 0u) |
        (gameplayView ? 4u : 0u) | (cape.pawn ? 8u : 0u) |
        (((mask >> 4) & 3) << 6) | (pad.cape_grab_hands() << 8);
    for (unsigned hand = 0; hand < 2; ++hand) {
        const auto trigger = snapshot.hands[hand].trigger;
        if (trigger.active && std::isfinite(trigger.value) && trigger.value >= .45f)
            diagnostic.flags |= 1u << (hand + 4);
    }
    float yaw = 0;
    if (akvr::input::horizontal_heading(head.pose.orientation, 0, yaw)) {
        for (unsigned hand = 0; hand < 2; ++hand) {
            const auto position = snapshot.hands[hand].grip.value.position;
            const float x = position.x - head.pose.position.x, z = position.z - head.pose.position.z;
            diagnostic.hands[hand * 3] = x * std::cos(yaw) + z * std::sin(yaw);
            diagnostic.hands[hand * 3 + 1] = position.y - head.pose.position.y;
            diagnostic.hands[hand * 3 + 2] = x * std::sin(yaw) - z * std::cos(yaw);
        }
    }
    capeDiagnostic.publish(diagnostic);
    if (world_view_trace_enabled() && gameplayView) {
        const auto& left = snapshot.hands[0].stick;
        const float values[12] = {left.value.x, left.value.y, rightStick.value.x, rightStick.value.y,
            heading, turn};
        world_view_trace(WorldTraceKind::sticks, akvr_camera_finalize_count(), -1,
            (left.active ? 1u : 0u) | (rightStick.active ? 2u : 0u), onFoot, orient, values);
    }
}
DWORD akvr_gameplay_read(DWORD slot,XINPUT_STATE* state)
{
    const auto result = pad.read(slot, state, GetTickCount64());
    if (result == ERROR_SUCCESS && state && slot == 0 && world_view_trace_enabled()) {
        static thread_local uint64_t lastFrame = 0;
        const auto frame = akvr_camera_finalize_count();
        if (frame && frame != lastFrame) {
            lastFrame = frame;
            const auto& input = state->Gamepad;
            const float values[12] = {input.sThumbLX / 32768.f, input.sThumbLY / 32768.f,
                input.sThumbRX / 32768.f, input.sThumbRY / 32768.f};
            world_view_trace(WorldTraceKind::delivered_sticks, frame, -1, slot,
                state->dwPacketNumber, 0, values);
        }
    }
    return result;
}
bool akvr_gameplay_gadget_wheel_input() {
    if (!pad.enabled()) return false;
    XINPUT_STATE state{};
    return akvr_gameplay_read(0, &state) == ERROR_SUCCESS &&
        ((state.Gamepad.wButtons & XINPUT_GAMEPAD_DPAD_DOWN) ||
         (pad.wheel_state() == 3 && (state.Gamepad.wButtons & XINPUT_GAMEPAD_A)));
}
// GADGETWHEEL: the holster script asks for the gadget wheel held by one hand (0 left, 1 right); state 0 idle,
// 1 holding, 2 released (read the chosen gadget, then call akvr_gadget_wheel_clear).
extern "C" __declspec(dllexport) void akvr_gadget_wheel_request(int hand) { pad.request_wheel(hand); }
extern "C" __declspec(dllexport) int akvr_gadget_wheel_state() { return pad.wheel_state(); }
extern "C" __declspec(dllexport) void akvr_gadget_wheel_clear() { pad.clear_wheel(); }
// GADGETFIRE: the holster script reports the hand holding a holster gadget (0 left, 1 right, -1 none) every tick.
extern "C" __declspec(dllexport) void akvr_gadget_hand_hold(int hand)
{
    pad.set_gadget_hand(hand, GetTickCount64());
    hud_attachments::set_equipped_gadget_hand(hand == 0 ? 0 : 1);
}

extern "C" __declspec(dllexport) void akvr_gadget_hand_hold_v2(int hand, int gestureOnly)
{
    pad.set_gadget_hand(hand, GetTickCount64(), gestureOnly != 0);
    if (hand >= 0) hud_attachments::set_equipped_gadget_hand(hand);
}

extern "C" __declspec(dllexport) void akvr_gadget_hand_hold_v3(int hand, int gestureOnly, int aimOnHold)
{
    pad.set_gadget_hand(hand, GetTickCount64(), gestureOnly != 0, aimOnHold != 0);
    if (hand >= 0) hud_attachments::set_equipped_gadget_hand(hand);
}

extern "C" __declspec(dllexport) void akvr_gadget_hud_hand(int hand)
{
    hud_attachments::set_equipped_gadget_hand(hand);
}
// GADGETFIRE2 diagnostics: the LT / RT values last sent to the game (0..255) and the gadget hand the pad applied.
extern "C" __declspec(dllexport) void akvr_gadget_pad_diag(int* lt, int* rt, int* hand) { pad.gadget_pad_diag(lt, rt, hand); }
extern "C" __declspec(dllexport) void akvr_gadget_stowed() { pad.gadget_stowed(GetTickCount64()); }
extern "C" __declspec(dllexport) void akvr_gadget_throw_fire() { pad.request_throw_fire(GetTickCount64()); }
extern "C" __declspec(dllexport) int akvr_batmobile_remote_hold() {
    return pad.enabled() && pad.poll_batmobile_hold(GetTickCount64());
}
extern "C" __declspec(dllexport) int akvr_gadget_physical_trigger(unsigned hand) {
    return pad.enabled() && pad.take_gadget_cycle_trigger(hand, GetTickCount64());
}

extern "C" __declspec(dllexport) unsigned akvr_glide_kick_input(int targeting) {
    return pad.enabled() ? pad.glide_kick_input(targeting != 0, GetTickCount64()) : 0;
}

extern "C" __declspec(dllexport) int akvr_gameplay_prompt_button(int action)
{
    return pad.prompt_button(static_cast<akvr::input::PromptAction>(action), GetTickCount64());
}
int akvr_gameplay_direction() { return direction.load(); }
void akvr_gameplay_direction_set(int mode) { direction.store(mode==1?1:0); pad.suspend(); }
float akvr_gameplay_movement_deadzone() { return deadzone.load(); }
void akvr_gameplay_movement_deadzone_set(float value) {
    deadzone.store(std::isfinite(value)?(value<0?0:(value>.9f?.9f:value)):0); pad.suspend();
}
