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

// Suppress only the movement axes on game-facing reads. Raw menu and
// tracking samples remain available, and an interrupted script expires.
class LadderMovementLock {
    std::atomic<uint64_t> observed_{0};
public:
    void observe(bool held, uint64_t now) { observed_.store(held ? now : 0, std::memory_order_relaxed); }
    void filter(XINPUT_STATE& input, uint64_t now) const {
        const auto observed = observed_.load(std::memory_order_relaxed);
        if (!observed || now < observed || now - observed > 250 ||
            (!input.Gamepad.sThumbLX && !input.Gamepad.sThumbLY)) return;
        input.Gamepad.sThumbLX = 0;
        input.Gamepad.sThumbLY = 0;
        input.dwPacketNumber ^= 0x08000000u;
    }
};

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
    bool poll_batmobile_hold(uint64_t tick) {
        batmobileListener_.store(tick);
        const auto event = batmobileHold_.exchange(0);
        return event && tick >= event && tick - event <= 250;
    }

    bool take_gadget_cycle_trigger(unsigned hand, uint64_t tick) {
        if (hand >= 2) return false;
        gadgetCycleTick_[hand].store(tick);
        return (physicalTriggers_.load() & (1u << hand)) != 0;
    }
    // Sample physical Y before its game-facing mapping. A tap survives one script tick.
    unsigned glide_kick_input(bool targeting, uint64_t tick) {
        kickContext_.store(targeting ? tick : 0);
        const auto pressed = kickPress_.exchange(0);
        return (kickSequence_.load() << 2) | (targeting && pressed && tick >= pressed && tick - pressed < 150 ? 1u : 0u) |
            (targeting && kickHeld_.load() ? 2u : 0u);
    }
    void request_batmobile(uint64_t tick) { forearmBatmobile_.store(tick); }
    void suspend() { interruption_.fetch_add(1); usable_.store(false); forearmBatmobile_.store(0); }
    // GADGETWHEEL (docs/GADGET_HOLSTERS.md step 6): the gadget wheel held from a holster. The game pauses while the
    // wheel is open and scripts stop with it, so the hold lives here, on the Present thread: while the requesting
    // hand's grip stays squeezed, D-pad Down (BmInput.ini: bGadgetSelectWheel) is held and that hand's stick drives
    // both pad sticks; releasing the grip releases D-pad Down, so the game itself selects and closes the wheel.
    // State: 0 idle, 1 holding, 2 released (the script reads the chosen gadget, then clears it).
    void request_wheel(int hand) { wheelState_.store(1); wheelHand_.store(hand == 0 ? 0 : 1); wheelSince_.store(0); wheelStickX_ = wheelStickY_ = 0; }
    int wheel_state() const { return wheelState_.load(); }
    void clear_wheel() { int done = 2; wheelState_.compare_exchange_strong(done, 0); }
    // GADGETFIRE (2026-11-20: holster gadgets were held but did not fire): a gadget only fires from the game's aim
    // (LT held, then RT). While the holster script reports a gadget in a hand (refreshed every tick, 200 ms), that
    // hand's trigger drives both: finger on the trigger (touch or a light press) holds LT, a full pull presses RT.
    void set_gadget_hand(int hand, uint64_t now, bool gestureOnly = false, bool aimOnHold = false) {
        gadgetGestureOnly_.store(gestureOnly);
        gadgetAimOnHold_.store(aimOnHold);
        gadgetHand_.store(hand);
        gadgetHandTick_.store(hand >= 0 ? now : 0);
    }
    // GADGETTHROW: one-shot aim+fire pulse triggered when releasing a throwable holster gadget during a swing.
    void request_throw_fire(uint64_t now) { throwFireSince_.store(now ? now : 1); }
    // GADGETSTOWQUIET (2026-11-21: a stowed gadget stayed the game's current gadget and the next LT aimed it again -
    // Smoke Bomb trajectory left on, crash when the other holster was grabbed): after a stow both triggers are sent
    // released for 350 ms and then until the player has let go of them (3 s at most).
    void gadget_stowed(uint64_t now) { stowQuietSince_.store(now ? now : 1); }
    // Suppress RB (rooftop Grapple) on right-hand A while in combat aiming at an enemy for Combat Batclaw.
    void set_combat_block_grapple(bool block) { combatBlockGrapple_.store(block, std::memory_order_relaxed); }
    void gadget_pad_diag(int* lt, int* rt, int* hand) const {
        if (lt) *lt = padLeftTrigger_.load(); if (rt) *rt = padRightTrigger_.load(); if (hand) *hand = padGadgetHand_.load();
    }
    void publish(const InputSnapshot& snapshot, uint64_t tick, bool orient=false,
        bool headingValid=false, float rightRadians=0, float nativeDeadzone=0,
        bool cockpitGrips=false, int ejectButton=0, bool calibrating=false,
        bool wheelActive=false, float wheelSteering=0,
        unsigned dashGrips=0, bool reserveRightClick=false, const CapeFrame& capeFrame={},
        unsigned grabEligible=0, unsigned grabNear=0, unsigned trackedGrips=0,
        bool menuMode=false, bool holdLeftTrigger=false, bool blockStockGadgetTrigger=false,
        bool batmobileBattle=false, bool cockpitBattle=false, bool gameplayOnFoot=false) {
        XINPUT_GAMEPAD pad{};
        unsigned promptButtons = 0;
        const bool usable = snapshot.ready && snapshot.focused;
        const auto interruption = interruption_.load();
        if (!usable || menuMode || interruption != publishedInterruption_) {
            kickHeld_.store(false);
            kickPress_.store(0);
            kickContext_.store(0);
            kickOwnsY_ = false;
            yWasDown_ = true; // require release after a lost controller sample
        }
        if (interruption != publishedInterruption_) {
            cape_.interrupt();
            capeGrab_.interrupt();
            onFootControls_.reset();
            held_[0] = held_[1] = false;
            triggerHeld_[0] = triggerHeld_[1] = false;
            runToggle_ = false;
            leftClickWas_ = false;
            runIdleSince_ = 0;
            runActionReleaseUntil_=runActionPressUntil_=0;
            rightAWas_=false;
            gadgetAutoAimHand_ = -1;
            publishedInterruption_ = interruption;
        }
        if(usable) {
            const auto& l=snapshot.hands[0]; const auto& r=snapshot.hands[1];
            if (l.menu.active && l.menu.value) pad.wButtons |= XINPUT_GAMEPAD_START;
            const bool onFoot = capeFrame.pawn && capeFrame.mode != CapePawnMode::Unavailable &&
                !cockpitGrips && !reserveRightClick;
            pad.bLeftTrigger=trigger(l.trigger); pad.bRightTrigger=trigger(r.trigger);
            // Batarang hold-to-aim from the chest grip (BatarangHandThrow): the stock LT hold.
            if (holdLeftTrigger && !menuMode) pad.bLeftTrigger = 255;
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
            const bool yDown = l.secondary.active && l.secondary.value;
            const auto context = kickContext_.load();
            if (!yDown) kickOwnsY_ = false;
            if (yDown && !yWasDown_ && !menuMode && !batmobileBattle && onFoot &&
                context && tick >= context && tick - context < 200) {
                kickOwnsY_ = true;
                kickSequence_.fetch_add(1);
                kickPress_.store(tick);
            }
            yWasDown_ = yDown;
            kickHeld_.store(kickOwnsY_ && yDown);
            if (kickOwnsY_) pad.wButtons &= ~XINPUT_GAMEPAD_Y;
            if (!batmobileBattle && !combatBlockGrapple_.load(std::memory_order_relaxed) &&
                buttons[grapnel_.physical]->active && buttons[grapnel_.physical]->value)
                pad.wButtons |= grapnel_.gameButton;
            if (cockpitBattle) pad.sThumbRX = pad.sThumbRY = 0;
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
                const float mx = l.stick.active && std::isfinite(l.stick.value.x) ? l.stick.value.x : 0.f;
                const float my = l.stick.active && std::isfinite(l.stick.value.y) ? l.stick.value.y : 0.f;
                const bool moving = mx*mx + my*my >= 0.09f;   // |stick| >= 0.3
                // On foot, left-stick click in a lateral, rear, or neutral direction triggers a
                // Shadow dodge instead of sprint; clear any sprint latch so Batman never sprints
                // sideways out of a dash or feeds a double-tap A floor roll.
                const bool dodgeDirectionClick = onFoot && (my <= std::fabs(mx) || my < 0.30f);
                if (leftClick && !leftClickWas_) {
                    runToggle_ = dodgeDirectionClick ? false : !runToggle_;
                    runIdleSince_ = 0;
                }
                if (!runToggle_ || moving) runIdleSince_ = 0;
                else if (!runIdleSince_ || tick < runIdleSince_) runIdleSince_ = tick ? tick : 1;
                else if (tick - runIdleSince_ >= 250) { runToggle_ = false; runIdleSince_ = 0; }
            }
            leftClickWas_ = leftClick;
            const bool rightA=r.primary.active && r.primary.value;
            if(menuMode || !onFoot || calibrating || ejectButton || !r.primary.active) {
                runActionReleaseUntil_=runActionPressUntil_=0;
            } else if(rightA && !rightAWas_ && runToggle_) {
                // Sprint already holds native A. A physical interaction needs
                // a new release/press edge, including a quick tap between polls.
                runToggle_=false; runIdleSince_=0;
                runActionReleaseUntil_=tick+60;
                runActionPressUntil_=tick+160;
            }
            rightAWas_=rightA;
            if (runToggle_) pad.wButtons |= XINPUT_GAMEPAD_A;
            constexpr WORD actionBits=XINPUT_GAMEPAD_A|XINPUT_GAMEPAD_RIGHT_SHOULDER;
            if(runActionReleaseUntil_ && tick<runActionReleaseUntil_) pad.wButtons &= ~actionBits;
            else if(runActionPressUntil_ && tick<runActionPressUntil_) pad.wButtons |= actionBits;
            else runActionReleaseUntil_=runActionPressUntil_=0;
            pad.wButtons &= ~XINPUT_GAMEPAD_LEFT_THUMB;
            if (reserveRightClick) rightClickBlocked_ = true;
            else if (r.stickClick.active && !r.stickClick.value) rightClickBlocked_ = false;
            if (rightClickBlocked_) pad.wButtons &= ~XINPUT_GAMEPAD_RIGHT_THUMB;
            if (calibrating) pad.wButtons &= ~(XINPUT_GAMEPAD_A | XINPUT_GAMEPAD_B);
            if (ejectButton) {
                pad.wButtons &= ~XINPUT_GAMEPAD_A;
                if (ejectButton == 1) pad.wButtons |= XINPUT_GAMEPAD_A;
            }
            const auto& callInput = *buttons[callBatmobile_.physical];
            if (callInput.active && !callInput.value)
                xWasBatmobile_ = false;
            if (onFoot && !menuMode) {
                if (buttons[grapnel_.physical]->active) promptButtons |= faceMasks_[grapnel_.physical];
                if (buttons[callBatmobile_.physical]->active) promptButtons |= faceMasks_[callBatmobile_.physical];
            }
            const WORD callButton = faceMasks_[callBatmobile_.physical];
            const auto listener = batmobileListener_.load();
            const auto currentInterruption = interruption;
            const bool batmobileOnFoot = gameplayOnFoot || onFoot;
            if (batmobileInterruption_ != currentInterruption || !batmobileOnFoot || menuMode || calibrating || !callInput.active) {
                batmobileInterruption_ = currentInterruption;
                reset_batmobile_hold();
            }
            const bool splitBatmobile = batmobileOnFoot && !menuMode && !calibrating && callInput.active &&
                listener && tick >= listener && tick - listener <= 250;
            if (splitBatmobile) {
                pad.wButtons &= ~callButton;
                if (!callInput.value) {
                    batmobileNeedsRelease_ = false;
                    if (batmobilePressedAt_ && !batmobileFired_) {
                        if (tick < batmobilePressedAt_ + 500) batmobilePulseUntil_ = tick + 100;
                        else batmobileHold_.store(tick);
                    }
                    batmobilePressedAt_ = 0;
                    batmobileFired_ = false;
                } else if (!batmobileNeedsRelease_) {
                    if (!batmobilePressedAt_) batmobilePressedAt_ = tick ? tick : 1;
                    if (!batmobileFired_ && tick >= batmobilePressedAt_ + 500) {
                        batmobileHold_.store(tick);
                        batmobileFired_ = true;
                    }
                }
                if (tick < batmobilePulseUntil_) pad.wButtons |= callBatmobile_.gameButton;
            } else if (onFoot && (pad.wButtons & callButton)) {
                pad.wButtons |= callBatmobile_.gameButton;
                xWasBatmobile_ = true;
            }
            if (xWasBatmobile_)
                pad.wButtons &= ~callButton;
            const auto forearmBatmobile = forearmBatmobile_.load();
            if (forearmBatmobile && batmobileOnFoot && !menuMode && !calibrating &&
                tick >= forearmBatmobile && tick - forearmBatmobile < 115)
                pad.wButtons |= callBatmobile_.gameButton;

            for(unsigned h=0;h<2;++h) {
                const auto& grip=snapshot.hands[h].squeeze;
                const float v=grip.active && std::isfinite(grip.value)?grip.value:0;
                held_[h]=v>=(held_[h]?.45f:.65f);
                const auto& trig=snapshot.hands[h].trigger;
                const float tv=trig.active && std::isfinite(trig.value)?trig.value:0;
                triggerHeld_[h]=tv>=(triggerHeld_[h]?.45f:.65f);
                if (cockpitGrips || (dashGrips & (1u << h)) || (onFoot && h == 0 && held_[h]))
                    gripBlocked_[h] = true;
                else if (grip.active && std::isfinite(grip.value) && v < .45f)
                    gripBlocked_[h] = false;
            }
            const unsigned heldMask = (held_[0] ? 1u : 0u) | (held_[1] ? 2u : 0u);
            for (unsigned hand = 0; hand < 2; ++hand) {
                const auto cycleTick = gadgetCycleTick_[hand].load();
                const auto& trigger = snapshot.hands[hand].trigger;
                const bool moving = trigger.active && std::isfinite(trigger.value) && trigger.value > .05f;
                if (!onFoot || menuMode || !moving) gadgetCycleReserved_[hand] = false;
                else if (cycleTick && tick >= cycleTick && tick - cycleTick < 125) gadgetCycleReserved_[hand] = true;
                if (gadgetCycleReserved_[hand]) {
                    if (hand == 0) pad.bLeftTrigger = 0;
                    else pad.bRightTrigger = 0;
                }
            }
            capeGrab_.sample(trackedGrips, heldMask, grabEligible, grabNear);
            const unsigned freeGrips = heldMask & ~capeGrab_.reserved();
            physicalTriggers_.store(!menuMode ? (unsigned(triggerHeld_[0]) | (unsigned(triggerHeld_[1]) << 1)) : 0);
            const bool activeOnFoot = onFoot && !menuMode;
            const int gh = gadgetHand_.load();
            const auto since = gadgetHandTick_.load();
            const auto throwSince = throwFireSince_.load();
            const bool throwActive = throwSince && tick >= throwSince && tick - throwSince < 380 && !menuMode;
            if (throwSince && !throwActive) throwFireSince_.store(0);
            const bool gadgetActive = throwActive ||
                (gh >= 0 && gh <= 1 && since && tick >= since && tick - since < 200 && !menuMode);
            const bool capeAllowed = activeOnFoot && !gadgetActive && !holdLeftTrigger &&
                !gadgetCycleReserved_[0] && !gadgetCycleReserved_[1];
            const auto cape = cape_.sample(snapshot, capeAllowed ? capeFrame : CapeFrame{},
                capeAllowed && triggerHeld_[0], capeAllowed && triggerHeld_[1], tick);
            if (cape.consumeTriggers) {
                pad.bLeftTrigger = 0;
                pad.bRightTrigger = cape.diveBomb ? 255 : 0;
            }
            // With holsters enabled on foot, physical LT must not activate/aim gadgets directly (only a drawn holster
            // gadget or throw pulse drives LT/RT), and R3 is reserved for crouch so it cannot trigger gadget zoom/fire.
            if (activeOnFoot && blockStockGadgetTrigger && !holdLeftTrigger)
                pad.bLeftTrigger = 0;
            const bool aiming = pad.bLeftTrigger > XINPUT_GAMEPAD_TRIGGER_THRESHOLD;
            onFootControls_.sample(snapshot, capeFrame, activeOnFoot, aiming,
                cape_.active(), heldMask, capeGrab_.reserved(), tick);
            if (activeOnFoot) {
                pad.wButtons &= ~(OnFootControls::crouchButton | XINPUT_GAMEPAD_RIGHT_THUMB);
                if (r.stickClick.active && r.stickClick.value) rightClickBlocked_ = true;
                if (r.stickClick.active) promptButtons |= OnFootControls::crouchButton;
                if (capeFrame.grounded && !aiming && !cape.consumeTriggers)
                    pad.bRightTrigger = onFootControls_.crouched() ? 255 : 0;
                else if (blockStockGadgetTrigger && !aiming && !cape.diveBomb)
                    pad.bRightTrigger = 0;
                if (l.squeeze.active || r.squeeze.active) promptButtons |= XINPUT_GAMEPAD_DPAD_UP;
                if (onFootControls_.detective_pulse(tick)) pad.wButtons |= XINPUT_GAMEPAD_DPAD_UP;
            }
            if (menuMode) {
                // The gadget wheel also pauses the game and owns its grip until selection.
                const int wheelState = wheelState_.load();
                if (wheelState != 1 && wheelState != 3) {
                    if (held_[0]) pad.wButtons |= XINPUT_GAMEPAD_LEFT_SHOULDER;
                    if (held_[1]) pad.wButtons |= XINPUT_GAMEPAD_RIGHT_SHOULDER;
                }
            } else if (!onFoot && (freeGrips & 1) && !gripBlocked_[0]) {
                pad.wButtons |= XINPUT_GAMEPAD_LEFT_SHOULDER;
            }
            // Arm only the stock glide action during a fall or at a native perch.
            // The right face button still owns the extra grapple bit.
            if (cape.holdGlide)
                pad.wButtons |= XINPUT_GAMEPAD_A;
            if (cape.stepOff && l.stick.active &&
                std::hypot(l.stick.value.x, l.stick.value.y) < .30f) {
                pad.sThumbLX = 0;
                pad.sThumbLY = axis(1.f);
            }
            if (cape.gliding) {
                const float rx = r.stick.active && std::isfinite(r.stick.value.x) ? r.stick.value.x : 0.f;
                const float lx = l.stick.active && std::isfinite(l.stick.value.x) ? l.stick.value.x : 0.f;
                const float ly = l.stick.active && std::isfinite(l.stick.value.y) ? l.stick.value.y : 0.f;
                pad.sThumbLX = axis(std::fabs(rx) >= 0.08f ? rx : (std::fabs(lx) >= 0.12f ? lx : 0.f));
                pad.sThumbLY = axis(std::fabs(ly) >= 0.12f ? ly : cape.glidePitch);
                pad.sThumbRX = 0;
                pad.sThumbRY = 0;
            }
            {   // GADGETFIRE
                if (throwActive) {
                    const uint64_t dt = tick - throwSince;
                    pad.bLeftTrigger = 255;
                    pad.bRightTrigger = (dt >= 140 && dt < 290) ? 255 : 0;
                    gadgetAimSince_ = gadgetAimUntil_ = gadgetFireUntil_ = 0;
                    gadgetFireLatch_ = 0;
                    gadgetAutoAimHand_ = -1;
                } else if (gh >= 0 && gh <= 1 && since && tick >= since && tick - since < 200 && !menuMode) {
                    const auto& hand = snapshot.hands[gh];
                    const float t = hand.trigger.active && std::isfinite(hand.trigger.value) ? hand.trigger.value : 0.f;
                    const bool touch = hand.triggerTouch.active && hand.triggerTouch.value;
                    const bool gestureOnly = gadgetGestureOnly_.load();
                    const bool aimOnHold = gadgetAimOnHold_.load();
                    const bool autoAim = aimOnHold && !gestureOnly;
                    if (autoAim && gadgetAutoAimHand_ != gh) {
                        gadgetNeedsTriggerRelease_ = t > .55f;
                        gadgetFireLatch_ = 0;
                        gadgetFireUntil_ = 0;
                    }
                    if (autoAim && hand.trigger.active && t <= .45f) gadgetNeedsTriggerRelease_ = false;
                    gadgetAutoAimHand_ = autoAim ? gh : -1;
                    // GADGETFIRE2 (log 2026-11-20: a short LT press became the game's quick-fire Batarang, and a fast pull
                    // sent aim and fire in the same frame): once aim starts, LT stays held at least 400 ms, and RT only
                    // goes out after aim has been held 150 ms.
                    if (touch || t > .05f || aimOnHold) {
                        if (!gadgetAimSince_) gadgetAimSince_ = tick ? tick : 1;
                        gadgetAimUntil_ = tick + 400;
                    }
                    // GADGETFIRE3 (pad log 2026-11-20: the first pull after an equip aimed but never fired - it ended
                    // before aim had settled): a pull is latched and fired as soon as aim has been held 150 ms, for at
                    // least 120 ms, even if the trigger is already released; aim is kept until it has gone out.
                    if (gestureOnly) {
                        gadgetFireLatch_ = 0;
                        gadgetFireUntil_ = 0;
                    }
                    const bool pull = !gestureOnly && (!autoAim || !gadgetNeedsTriggerRelease_) && t > .55f;
                    if (pull && gadgetFireLatch_ == 0) gadgetFireLatch_ = 1;
                    if (gadgetFireLatch_ && gadgetAimSince_ && gadgetAimUntil_ < tick + 200) gadgetAimUntil_ = tick + 200;
                    const bool aimNow = gadgetAimSince_ && tick < gadgetAimUntil_;
                    if (!aimNow) { gadgetAimSince_ = 0; gadgetFireLatch_ = 0; }
                    const bool settled = aimNow && tick - gadgetAimSince_ >= 150;
                    bool fire = settled && pull;
                    if (settled && gadgetFireLatch_ == 1) { gadgetFireLatch_ = 2; gadgetFireUntil_ = tick + 120; }
                    if (gadgetFireLatch_ == 2) {
                        if (tick < gadgetFireUntil_) fire = true;
                        else if (!pull) gadgetFireLatch_ = 0;
                    }
                    pad.bLeftTrigger = aimNow ? 255 : 0;
                    pad.bRightTrigger = fire ? 255 : 0;
                } else {
                    gadgetAimSince_ = gadgetAimUntil_ = gadgetFireUntil_ = 0;
                    gadgetFireLatch_ = 0;
                    gadgetAutoAimHand_ = -1;
                    if (const auto quiet = stowQuietSince_.load()) {   // GADGETSTOWQUIET
                        const bool early = tick < quiet + 350, held = pad.bLeftTrigger > 10 || pad.bRightTrigger > 10;
                        if (tick >= quiet && tick - quiet < 3000 && (early || held)) pad.bLeftTrigger = pad.bRightTrigger = 0;
                        else stowQuietSince_.store(0);
                    }
                }
                // diagnostics for the holster log: what the game is sent, and for which gadget hand
                padLeftTrigger_.store(pad.bLeftTrigger); padRightTrigger_.store(pad.bRightTrigger);
                padGadgetHand_.store(gh >= 0 && since && tick >= since && tick - since < 200 ? gh : -1);
            }
            if (wheelState_.load() == 1) {   // GADGETWHEEL
                const int h = wheelHand_.load();
                if (!wheelSince_.load()) wheelSince_.store(tick ? tick : 1);
                const bool tooLong = tick > wheelSince_.load() && tick - wheelSince_.load() > 30000;
                // not gated on menuMode: the open wheel pauses the game, which the runtime reports as a menu
                // (log 2026-11-20: D-pad Down was dropped in the first paused frame and the wheel stayed open)
                if (held_[h] && !tooLong) {
                    const auto& openingStick = snapshot.hands[h].stick;
                    const auto& otherStick = snapshot.hands[1 - h].stick;
                    const auto opening = openingStick.active ? openingStick.value : XrVector2f{};
                    const auto other = otherStick.active ? otherStick.value : XrVector2f{};
                    const auto& direction = other.x * other.x + other.y * other.y >
                        opening.x * opening.x + opening.y * opening.y ? other : opening;
                    const float sx = direction.x, sy = direction.y;
                    if (sx * sx + sy * sy > .25f) { wheelStickX_ = sx; wheelStickY_ = sy; }   // the last real pick
                    pad.wButtons |= XINPUT_GAMEPAD_DPAD_DOWN;
                    pad.sThumbLX = pad.sThumbRX = axis(sx);
                    pad.sThumbLY = pad.sThumbRY = axis(sy);
                } else if (menuMode && !tooLong) {
                    // GADGETWHEEL2 (2026-11-20: releasing D-pad Down does not select - only A did): the wheel is still
                    // open (the game is paused), so confirm with A for ~100 ms, holding the last picked stick direction
                    wheelState_.store(3);
                    wheelConfirmUntil_ = tick + 100;
                } else {
                    wheelState_.store(2);   // already closed (confirmed by hand, or cancelled): nothing to press
                }
            }
            if (wheelState_.load() == 3) {   // GADGETWHEEL2: confirming
                if (tick < wheelConfirmUntil_) {
                    pad.wButtons |= XINPUT_GAMEPAD_A;
                    pad.sThumbLX = pad.sThumbRX = axis(wheelStickX_);
                    pad.sThumbLY = pad.sThumbRY = axis(wheelStickY_);
                } else {
                    wheelState_.store(2);
                }
            }
        } else {
            held_[0] = held_[1] = false;
            triggerHeld_[0] = triggerHeld_[1] = false;
            physicalTriggers_.store(0);
            forearmBatmobile_.store(0);
            gadgetCycleReserved_[0] = gadgetCycleReserved_[1] = false;
            reset_batmobile_hold();
            runToggle_ = false;
            leftClickWas_ = false;
            runIdleSince_ = 0;
            runActionReleaseUntil_=runActionPressUntil_=0;
            rightAWas_=false;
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
    std::atomic<bool> enabled_{false},usable_{false},combatBlockGrapple_{false};
    std::atomic<int> wheelState_{0}, wheelHand_{1}, gadgetHand_{-1};
    std::atomic<bool> gadgetGestureOnly_{false};
    std::atomic<bool> gadgetAimOnHold_{false};
    int gadgetAutoAimHand_ = -1;
    bool gadgetNeedsTriggerRelease_ = false;
    std::atomic<uint64_t> gadgetHandTick_{0}, stowQuietSince_{0}, throwFireSince_{0};
    uint64_t gadgetAimSince_ = 0, gadgetAimUntil_ = 0, gadgetFireUntil_ = 0;   // Present thread only
    int gadgetFireLatch_ = 0;   // 0 none, 1 pull waiting for aim to settle, 2 fired (until released)
    float wheelStickX_ = 0, wheelStickY_ = 0; uint64_t wheelConfirmUntil_ = 0;   // GADGETWHEEL2 (Present thread)
    std::atomic<int> padLeftTrigger_{0}, padRightTrigger_{0}, padGadgetHand_{-1};
    std::atomic<uint64_t> wheelSince_{0};
    std::atomic<uint32_t> sequence_{0},last_{0},packetValue_{0};
    std::atomic<unsigned> promptButtons_{0};
    std::atomic<uint64_t> first_{0},tick_{0};
    std::atomic<uint64_t> interruption_{0}, packetInterruption_{0};
    uint64_t publishedInterruption_ = 0;
    CapeGlide cape_;
    CapeGrabInput capeGrab_;
    std::atomic<uint64_t> kickContext_{0}, kickPress_{0};
    std::atomic<unsigned> kickSequence_{0};
    std::atomic<bool> kickHeld_{false};
    bool yWasDown_ = false, kickOwnsY_ = false;
    OnFootControls onFootControls_;
    bool xWasBatmobile_ = false;
    std::atomic<uint64_t> batmobileListener_{0}, batmobileHold_{0}, forearmBatmobile_{0};
    std::atomic<unsigned> physicalTriggers_{0};
    std::atomic<uint64_t> gadgetCycleTick_[2]{};
    bool gadgetCycleReserved_[2]{};
    uint64_t batmobileInterruption_ = 0, batmobilePressedAt_ = 0, batmobilePulseUntil_ = 0;
    bool batmobileFired_ = false, batmobileNeedsRelease_ = true;
    void reset_batmobile_hold() {
        batmobilePressedAt_ = batmobilePulseUntil_ = 0;
        batmobileFired_ = false;
        batmobileNeedsRelease_ = true;
        batmobileHold_.store(0);
    }
    bool runToggle_ = false, leftClickWas_ = false;
    bool rightAWas_=false;
    uint64_t runActionReleaseUntil_=0,runActionPressUntil_=0;
    uint64_t runIdleSince_ = 0;
    XINPUT_GAMEPAD previous_{}; uint32_t packet_=1; bool held_[2]{}, triggerHeld_[2]{}, gripBlocked_[2]{}, rightClickBlocked_{};
};
}
