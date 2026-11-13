#pragma once
#include <cmath>
#include <cstdint>

namespace akvr::roomscale {
struct V2 { float x=0,z=0; };
inline V2 operator+(V2 a,V2 b) { return {a.x+b.x,a.z+b.z}; }
inline V2 operator-(V2 a,V2 b) { return {a.x-b.x,a.z-b.z}; }
inline V2 operator*(V2 a,float s) { return {a.x*s,a.z*s}; }
inline float length(V2 v) { return std::hypot(v.x,v.z); }
inline bool finite(V2 v) { return std::isfinite(v.x)&&std::isfinite(v.z); }
struct Basis {
    float a=0,b=-1,c=1,d=0,scale=100;
    static Basis from(float referenceYaw,float baseYaw,float units) {
        const float cr=std::cos(-referenceYaw),sr=std::sin(-referenceYaw),cy=std::cos(baseYaw),sy=std::sin(baseYaw);
        return {cy*sr-sy*cr,-cy*cr-sy*sr,sy*sr+cy*cr,-sy*cr+cy*sr,units};
    }
    V2 world(V2 raw) const { return {(a*raw.x+b*raw.z)*scale,(c*raw.x+d*raw.z)*scale}; }
    V2 room(V2 world) const { return {(a*world.x+c*world.z)/scale,(b*world.x+d*world.z)/scale}; }
};
struct Sample {
    uint64_t epoch=1,tick=0;
    V2 head{};
    Basis basis{};
    bool allowed=false;
};
struct Request { uint64_t token=0; V2 world{}; };
class Solver {
public:
    Request prepare(const Sample& sample,uint64_t actor,V2 position,bool allowed,uint64_t now,float radius) {
        pending_=false;
        status_=1; lean_=0;
        if(sample.epoch!=epoch_) { epoch_=sample.epoch; consumed_={}; anchored_=false; }
        if(!sample.allowed || !allowed || !actor || now<sample.tick || now-sample.tick>250 ||
            !finite(sample.head)||!finite(position)||!std::isfinite(sample.basis.a)||!std::isfinite(sample.basis.b)||
            !std::isfinite(sample.basis.c)||!std::isfinite(sample.basis.d)||!std::isfinite(sample.basis.scale)||sample.basis.scale<1 ||
            !std::isfinite(radius) || radius<0 || radius>.5f) { anchored_=false; actor_=actor; return {}; }
        const bool discontinuity=anchored_ && (length(sample.head-lastHead_)>.5f ||
            length(position-lastPosition_)>sample.basis.scale*1.5f || now<lastTick_ || now-lastTick_>250);
        if(!anchored_ || actor_!=actor || discontinuity) {
            status_=2;
            anchor_=sample.head-consumed_; anchored_=true; actor_=actor;
            lastHead_=sample.head; lastPosition_=position; lastTick_=now; return {};
        }
        const float dt=static_cast<float>(now-lastTick_)*.001f;
        lastTick_=now; lastHead_=sample.head; lastPosition_=position;
        const V2 residual=sample.head-anchor_-consumed_;
        const float distance=length(residual);
        lean_=distance; status_=3;
        if(distance<=radius+.001f || dt<=0) return {};
        const float cap=dt*1.5f<.02f?dt*1.5f:.02f;
        const float wanted=distance-radius,amount=wanted<cap?wanted:cap;
        requested_=sample.basis.world(residual*(amount/distance)); basis_=sample.basis;
        before_=position; pending_=true; ++serial_;
        status_=4;
        return {serial_,requested_};
    }
    bool commit(uint64_t token,uint64_t actor,uint64_t epoch,V2 after) {
        if(!pending_ || token!=serial_ || actor!=actor_ || epoch!=epoch_) return false;
        pending_=false;
        const V2 accepted=after-before_;
        if(!finite(after)||length(accepted)>length(requested_)+basis_.scale*.005f ||
            accepted.x*requested_.x+accepted.z*requested_.z<-.001f) { anchored_=false; return false; }
        consumed_=consumed_+basis_.room(accepted); lastPosition_=after; return true;
    }
    V2 consumed() const { return consumed_; }
    uint64_t epoch() const { return epoch_; }
    int status() const { return status_; }
    float lean() const { return lean_; }
private:
    int status_=0;
    float lean_=0;
    uint64_t epoch_=0,actor_=0,serial_=0,lastTick_=0;
    bool anchored_=false,pending_=false;
    V2 anchor_{},consumed_{},lastHead_{},lastPosition_{},before_{},requested_{};
    Basis basis_{};
};
}
