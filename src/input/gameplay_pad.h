#pragma once
#include "openxr_input.h"
#include "directional_movement.h"
#include <windows.h>
#include <xinput.h>
#include <atomic>
#include <cstring>
#include <cmath>

namespace akvr::input {
// One Present-thread producer; any number of game/menu readers. Atomic payload
// fields make bounded sequence reads data-race-free (ordinary seqlocks do not).
class GameplayPad {
public:
    explicit GameplayPad(bool enabled=false) : enabled_(enabled) {}
    void enable(bool value) { usable_.store(false); held_[0]=held_[1]=false; enabled_.store(value); }
    bool enabled() const { return enabled_.load(); }
    void suspend() { usable_.store(false); }
    void publish(const InputSnapshot& snapshot, uint64_t tick, bool orient=false,
        bool headingValid=false, float rightRadians=0, float nativeDeadzone=0) {
        XINPUT_GAMEPAD pad{};
        const bool usable = snapshot.ready && snapshot.focused;
        if(usable) {
            const auto& l=snapshot.hands[0]; const auto& r=snapshot.hands[1];
            pad.bLeftTrigger=trigger(l.trigger); pad.bRightTrigger=trigger(r.trigger);
            XrVector2f movement=l.stick.active?l.stick.value:XrVector2f{};
            if(orient) movement=headingValid?orient_stick(movement,rightRadians):XrVector2f{};
            if(orient && headingValid) movement=compensate_movement_deadzone(movement,nativeDeadzone);
            pad.sThumbLX=axis(movement.x);
            pad.sThumbLY=axis(movement.y);
            pad.sThumbRX=axis(r.stick.active?r.stick.value.x:0);
            pad.sThumbRY=axis(r.stick.active?r.stick.value.y:0);
            const Value<bool>* buttons[]={&r.primary,&r.secondary,&l.primary,&l.secondary,&l.stickClick,&r.stickClick};
            const WORD masks[]={XINPUT_GAMEPAD_A,XINPUT_GAMEPAD_B,XINPUT_GAMEPAD_X,XINPUT_GAMEPAD_Y,
                XINPUT_GAMEPAD_LEFT_THUMB,XINPUT_GAMEPAD_RIGHT_THUMB};
            for(unsigned i=0;i<6;++i) if(buttons[i]->active && buttons[i]->value) pad.wButtons|=masks[i];
            for(unsigned h=0;h<2;++h) {
                const auto& grip=snapshot.hands[h].squeeze;
                const float v=grip.active && std::isfinite(grip.value)?grip.value:0;
                held_[h]=v>=(held_[h]?.45f:.65f);
                if(held_[h]) pad.wButtons|=h?XINPUT_GAMEPAD_RIGHT_SHOULDER:XINPUT_GAMEPAD_LEFT_SHOULDER;
            }
        } else held_[0]=held_[1]=false;
        if(memcmp(&pad,&previous_,sizeof(pad))) { ++packet_; previous_=pad; }
        uint64_t a=0; uint32_t b=0; memcpy(&a,&pad,8); memcpy(&b,reinterpret_cast<const char*>(&pad)+8,4);
        sequence_.fetch_add(1); first_.store(a); last_.store(b); tick_.store(tick); packetValue_.store(packet_);
        sequence_.fetch_add(1); usable_.store(usable);
    }
    DWORD read(DWORD slot,XINPUT_STATE* state,uint64_t now) const {
        if(!state) return ERROR_BAD_ARGUMENTS;
        *state={};
        if(slot!=0) return ERROR_DEVICE_NOT_CONNECTED; // exclusive OpenXR pad 0
        for(unsigned attempt=0;attempt<8;++attempt) {
            const auto before=sequence_.load(); if(before&1) continue;
            const auto a=first_.load(); const auto b=last_.load(); const auto tick=tick_.load();
            const auto packet=packetValue_.load();
            if(before!=sequence_.load()) continue;
            state->dwPacketNumber=packet;
            if(!enabled() || !usable_.load() || now<tick || now-tick>250) {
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
    std::atomic<uint64_t> first_{0},tick_{0};
    XINPUT_GAMEPAD previous_{}; uint32_t packet_=1; bool held_[2]{};
};
}
