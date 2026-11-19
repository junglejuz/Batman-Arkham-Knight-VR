#pragma once
#include "openxr_input.h"
#include "directional_movement.h"
#include "cape_glide.h"
#include "cape_grab.h"
#include <windows.h>
#include <xinput.h>
#include "on_foot_controls.h"
#include <atomic>
#include <cstring>
#include <cmath>

namespace akvr::input {
enum class PromptAction : int { Grapnel = 1, CallBatmobile = 2, Crouch = 3, DetectiveMode = 4 };

// One Present-thread producer; any number of game/menu readers. Atomic payload
// fields make bounded sequence reads data-race-free (ordinary seqlocks do not).
class GameplayPad {
    enum FaceButton { A, B, X, Y };
    struct Binding { FaceButton physical; WORD gameButton; };
    static constexpr Binding grapnel_{A, XINPUT_GAMEPAD_RIGHT_SHOULDER};
    static constexpr Binding callBatmobile_{X, XINPUT_GAMEPAD_LEFT_SHOULDER};
    static constexpr WORD faceMasks_[]{XINPUT_GAMEPAD_A, XINPUT_GAMEPAD_B,
        XINPUT_GAMEPAD_X, XINPUT_GAMEPAD_Y};

public:
    explicit GameplayPad(bool enabled=false) : enabled_(enabled) {}
    void enable(bool value) { suspend(); enabled_.store(value); }
    bool enabled() const { return enabled_.load(); }
    CapeGlide::Phase cape_phase() const { return cape_.phase(); } // Present thread
    unsigned cape_grab_hands() const { return capeGrab_.active(); } // Present thread
    uint64_t interruption() const { return interruption_.load(); }
    void suspend() { interruption_.fetch_add(1); usable_.store(false); }
    void publish(const InputSnapshot& snapshot, uint64_t tick, bool orient=false,
        bool headingValid=false, float rightRadians=0, float nativeDeadzone=0,
        bool cockpitGrips=false, int ejectButton=0, bool calibrating=false,
        bool wheelActive=false, float wheelSteering=0,
        unsigned dashGrips=0, bool reserveRightClick=false, const CapeFrame& capeFrame={},
        unsigned grabEligible=0, unsigned grabNear=0, unsigned trackedGrips=0,
        bool menuMode=false) {
        XINPUT_GAMEPAD pad{};
        unsigned promptButtons = 0;
        const bool usable = snapshot.ready && snapshot.focused;
        const auto interruption = interruption_.load();
        if (interruption != publishedInterruption_) {
            cape_.interrupt();
            capeGrab_.interrupt();
            onFootControls_.reset();
            held_[0] = held_[1] = false;
            runToggle_ = false;
            leftClickWas_ = false;
            runIdleSince_ = 0;
            publishedInterruption_ = interruption;
        }
        if(usable) {
            const auto& l=snapshot.hands[0]; const auto& r=snapshot.hands[1];
            pad.bLeftTrigger=trigger(l.trigger); pad.bRightTrigger=trigger(r.trigger);
            XrVector2f movement=l.stick.active?l.stick.value:XrVector2f{};
            if(orient) movement=headingValid?orient_stick(movement,rightRadians):XrVector2f{};
            if(orient && headingValid) movement=compensate_movement_deadzone(movement,nativeDeadzone);
            pad.sThumbLX=axis(wheelActive ? wheelSteering : movement.x);
            pad.sThumbLY=axis(movement.y);
            pad.sThumbRX=axis(r.stick.active?r.stick.value.x:0);
            pad.sThumbRY=axis(r.stick.active?r.stick.value.y:0);
            const Value<bool>* buttons[]={&r.primary,&r.secondary,&l.primary,&l.secondary,&l.stickClick,&r.stickClick};
            // Right controller A is both the game's normal A action (jump / interact /
            // climb / menu select) and GRAPPLE (RB). Keep both bits in every context.
            for (unsigned i = A; i <= Y; ++i)
                if (buttons[i]->active && buttons[i]->value) pad.wButtons |= faceMasks_[i];
            if (buttons[grapnel_.physical]->active && buttons[grapnel_.physical]->value)
                pad.wButtons |= grapnel_.gameButton;
            if (buttons[4]->active && buttons[4]->value) pad.wButtons |= XINPUT_GAMEPAD_LEFT_THUMB;
            if (buttons[5]->active && buttons[5]->value) pad.wButtons |= XINPUT_GAMEPAD_RIGHT_THUMB;
            // Left stick click toggles RUN (A), but the latch releases shortly after
            // movement stops, as in native sprint, so it cannot stay on forever.
            // The L3 bit is consumed; menu/chord gestures use the raw snapshot.
            const bool leftClick = l.stickClick.active && l.stickClick.value;
            if (menuMode) {
                runToggle_ = false;   // never carry a sprint latch into a menu
                runIdleSince_ = 0;
            } else {
                if (leftClick && !leftClickWas_) { runToggle_ = !runToggle_; runIdleSince_ = 0; }
                const float mx = l.stick.active && std::isfinite(l.stick.value.x) ? l.stick.value.x : 0.f;
                const float my = l.stick.active && std::isfinite(l.stick.value.y) ? l.stick.value.y : 0.f;
                const bool moving = mx*mx + my*my >= 0.09f;   // |stick| >= 0.3
                if (!runToggle_ || moving) runIdleSince_ = 0;
                else if (!runIdleSince_ || tick < runIdleSince_) runIdleSince_ = tick ? tick : 1;
                else if (tick - runIdleSince_ >= 250) { runToggle_ = false; runIdleSince_ = 0; }
            }
            leftClickWas_ = leftClick;
            if (runToggle_) pad.wButtons |= XINPUT_GAMEPAD_A;
            pad.wButtons &= ~XINPUT_GAMEPAD_LEFT_THUMB;
            if (reserveRightClick) rightClickBlocked_ = true;
            else if (r.stickClick.active && !r.stickClick.value) rightClickBlocked_ = false;
            if (rightClickBlocked_) pad.wButtons &= ~XINPUT_GAMEPAD_RIGHT_THUMB;
            if (calibrating) pad.wButtons &= ~(XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_B);
            if (ejectButton) {
                pad.wButtons &= ~XINPUT_GAMEPAD_A;
                if (ejectButton == 1) pad.wButtons |= XINPUT_GAMEPAD_A;
            }
            const bool onFoot = capeFrame.pawn && capeFrame.mode != CapePawnMode::Unavailable &&
                !cockpitGrips && !reserveRightClick;
            const auto& callInput = *buttons[callBatmobile_.physical];
            if (callInput.active && !callInput.value)
                xWasBatmobile_ = false;
            if (onFoot && !menuMode) {
                if (buttons[grapnel_.physical]->active) promptButtons |= faceMasks_[grapnel_.physical];
                if (buttons[callBatmobile_.physical]->active) promptButtons |= faceMasks_[callBatmobile_.physical];
            }
            const WORD callButton = faceMasks_[callBatmobile_.physical];
            if (onFoot && (pad.wButtons & callButton)) {
                pad.wButtons |= callBatmobile_.gameButton;
                xWasBatmobile_ = true;
            }
            if (xWasBatmobile_)
                pad.wButtons &= ~callButton;

            for(unsigned h=0;h<2;++h) {
                const auto& grip=snapshot.hands[h].squeeze;
                const float v=grip.active && std::isfinite(grip.value)?grip.value:0;
                held_[h]=v>=(held_[h]?.45f:.65f);
                if (cockpitGrips || (dashGrips & (1u << h)) || (onFoot && h == 0 && held_[h]))
                    gripBlocked_[h] = true;
                else if (grip.active && std::isfinite(grip.value) && v < .45f)
                    gripBlocked_[h] = false;
            }
            const unsigned heldMask = (held_[0] ? 1u : 0u) | (held_[1] ? 2u : 0u);
            capeGrab_.sample(trackedGrips, heldMask, grabEligible, grabNear);
            const unsigned freeGrips = heldMask & ~capeGrab_.reserved();
            const bool activeOnFoot = onFoot && !menuMode;
            const bool aiming = pad.bLeftTrigger > XINPUT_GAMEPAD_TRIGGER_THRESHOLD;
            onFootControls_.sample(snapshot, capeFrame, activeOnFoot, aiming,
                cape_.phase() > CapeGlide::Phase::RightGrip, heldMask, capeGrab_.reserved(), tick);
            if (activeOnFoot) {
                pad.wButtons &= ~OnFootControls::crouchButton;
                if (r.stickClick.active && r.stickClick.value) rightClickBlocked_ = true;
                if (r.stickClick.active) promptButtons |= OnFootControls::crouchButton;
                if (capeFrame.grounded && !aiming)
                    pad.bRightTrigger = onFootControls_.crouched() ? 255 : 0;
                if (l.squeeze.active || r.squeeze.active) promptButtons |= XINPUT_GAMEPAD_DPAD_UP;
                if (onFootControls_.detective_pulse(tick)) pad.wButtons |= XINPUT_GAMEPAD_DPAD_UP;
            }
            const auto cape = cape_.sample(snapshot, onFoot ? capeFrame : CapeFrame{},
                (freeGrips & 1) != 0, (freeGrips & 2) != 0, tick);
            if (!onFoot && (freeGrips & 1) && !gripBlocked_[0])
                pad.wButtons |= XINPUT_GAMEPAD_LEFT_SHOULDER;
            // Arm only the stock glide action during a fall or at a native perch.
            // The right face button still owns the extra grapple bit.
            if (cape.holdGlide)
                pad.wButtons |= XINPUT_GAMEPAD_A;
            if (cape.stepOff && l.stick.active &&
                std::hypot(l.stick.value.x, l.stick.value.y) < .30f) {
                pad.sThumbLX = 0;
                pad.sThumbLY = axis(1.f);
            }
            if (cape.steer) {
                pad.sThumbLX = axis(cape.turn);
                pad.sThumbLY = axis(l.stick.active ? l.stick.value.y : 0);
            }
        } else {
            held_[0] = held_[1] = false;
            runToggle_ = false;
            leftClickWas_ = false;
            runIdleSince_ = 0;
            cape_.interrupt();
            capeGrab_.interrupt();
            onFootControls_.reset();
        }
        if(memcmp(&pad,&previous_,sizeof(pad))) { ++packet_; previous_=pad; }
        uint64_t a=0; uint32_t b=0; memcpy(&a,&pad,8); memcpy(&b,reinterpret_cast<const char*>(&pad)+8,4);
        sequence_.fetch_add(1); first_.store(a); last_.store(b); tick_.store(tick); packetValue_.store(packet_);
        packetInterruption_.store(interruption);
        promptButtons_.store(promptButtons);
        sequence_.fetch_add(1); usable_.store(usable);
    }

    WORD prompt_button(PromptAction action, uint64_t now) const {
        WORD button;
        switch (action) {
        case PromptAction::Grapnel: button = faceMasks_[grapnel_.physical]; break;
        case PromptAction::CallBatmobile: button = faceMasks_[callBatmobile_.physical]; break;
        case PromptAction::Crouch: button = OnFootControls::crouchButton; break;
        case PromptAction::DetectiveMode: button = XINPUT_GAMEPAD_DPAD_UP; break;
        default: return 0;
        }
        const auto before = sequence_.load();
        if (before & 1) return 0;
        const auto tick = tick_.load();
        const auto interruption = packetInterruption_.load();
        const auto buttons = promptButtons_.load();
        if (before != sequence_.load() || !enabled() || !usable_.load() ||
            interruption != interruption_.load() || now < tick || now - tick > 250)
            return 0;
        return static_cast<WORD>(buttons & button);
    }

    DWORD read(DWORD slot,XINPUT_STATE* state,uint64_t now) const {
        if(!state) return ERROR_BAD_ARGUMENTS;
        *state={};
        if(slot!=0) return ERROR_DEVICE_NOT_CONNECTED; // exclusive OpenXR pad 0
        for(unsigned attempt=0;attempt<8;++attempt) {
            const auto before=sequence_.load(); if(before&1) continue;
            const auto a=first_.load(); const auto b=last_.load(); const auto tick=tick_.load();
            const auto packet=packetValue_.load();
            const auto interruption=packetInterruption_.load();
            if(before!=sequence_.load()) continue;
            state->dwPacketNumber=packet;
            if(!enabled() || !usable_.load() || interruption!=interruption_.load() || now<tick || now-tick>250) {
                state->dwPacketNumber^=0x80000000u; return ERROR_SUCCESS;
            }
            memcpy(&state->Gamepad,&a,8); memcpy(reinterpret_cast<char*>(&state->Gamepad)+8,&b,4);
            return ERROR_SUCCESS;
        }
        state->dwPacketNumber=0x80000000u; return ERROR_SUCCESS;
    }
private:
    static SHORT axis(float value) {
        if(!std::isfinite(value)) return 0;
        value=value<-1?-1:(value>1?1:value);
        return static_cast<SHORT>(std::lround(value*(value<0?32768.f:32767.f)));
    }
    static BYTE trigger(const Value<float>& value) {
        float v=value.active&&std::isfinite(value.value)?value.value:0;
        v=v<0?0:(v>1?1:v); return static_cast<BYTE>(std::lround(v*255));
    }
    static_assert(sizeof(XINPUT_GAMEPAD)==12 && std::atomic<uint64_t>::is_always_lock_free);
    std::atomic<bool> enabled_{false},usable_{false};
    std::atomic<uint32_t> sequence_{0},last_{0},packetValue_{0};
    std::atomic<unsigned> promptButtons_{0};
    std::atomic<uint64_t> first_{0},tick_{0};
    std::atomic<uint64_t> interruption_{0}, packetInterruption_{0};
    uint64_t publishedInterruption_ = 0;
    CapeGlide cape_;
    CapeGrabInput capeGrab_;
    OnFootControls onFootControls_;
    bool xWasBatmobile_ = false;
    bool runToggle_ = false, leftClickWas_ = false;
    uint64_t runIdleSince_ = 0;
    XINPUT_GAMEPAD previous_{}; uint32_t packet_=1; bool held_[2]{}, gripBlocked_[2]{}, rightClickBlocked_{};
};
}
