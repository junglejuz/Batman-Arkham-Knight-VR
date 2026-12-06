#pragma once
#include <algorithm>
#include <cmath>

namespace akvr::ik {
struct Vec3 { float x=0,y=0,z=0; };
struct Quat { float x=0,y=0,z=0,w=1; };
inline Vec3 operator+(Vec3 a,Vec3 b) noexcept { return {a.x+b.x,a.y+b.y,a.z+b.z}; }
inline Vec3 operator-(Vec3 a,Vec3 b) noexcept { return {a.x-b.x,a.y-b.y,a.z-b.z}; }
inline Vec3 operator*(Vec3 a,float s) noexcept { return {a.x*s,a.y*s,a.z*s}; }
inline float dot(Vec3 a,Vec3 b) noexcept { return a.x*b.x+a.y*b.y+a.z*b.z; }
inline Vec3 cross(Vec3 a,Vec3 b) noexcept { return {a.y*b.z-a.z*b.y,a.z*b.x-a.x*b.z,a.x*b.y-a.y*b.x}; }
inline float length(Vec3 a) noexcept { return std::hypot(a.x,a.y,a.z); }
inline bool finite(Vec3 a) noexcept { return std::isfinite(a.x)&&std::isfinite(a.y)&&std::isfinite(a.z); }
inline bool finite(Quat a) noexcept { return std::isfinite(a.x)&&std::isfinite(a.y)&&std::isfinite(a.z)&&std::isfinite(a.w); }
inline bool unit(Vec3 a,Vec3& result) noexcept {
    const float n=length(a);
    if(!finite(a)||!std::isfinite(n)||n<1e-6f) return false;
    result=a*(1/n); return finite(result);
}
inline bool unit(Quat a,Quat& result) noexcept {
    if(!finite(a)) return false;
    const double n=std::sqrt(double(a.x)*a.x+double(a.y)*a.y+double(a.z)*a.z+double(a.w)*a.w);
    if(!std::isfinite(n)||n<1e-8) return false;
    result={float(a.x/n),float(a.y/n),float(a.z/n),float(a.w/n)}; return true;
}
// Rotation assumes a normalized quaternion. Solver outputs satisfy that contract.
inline Vec3 rotate(Quat q,Vec3 v) noexcept {
    const Vec3 qv{q.x,q.y,q.z},t=cross(qv,v)*2;
    return v+t*q.w+cross(qv,t);
}
inline Vec3 perpendicular(Vec3 direction) noexcept {
    // Deterministic least-aligned axis; used only when the pole and animated
    // elbow provide no bend plane. No division by a near-zero projection.
    const float x=std::fabs(direction.x),y=std::fabs(direction.y),z=std::fabs(direction.z);
    const Vec3 axis=x<=y&&x<=z?Vec3{1,0,0}:y<=z?Vec3{0,1,0}:Vec3{0,0,1};
    Vec3 result{}; unit(axis-direction*dot(axis,direction),result); return result;
}
inline Quat direction_delta(Vec3 from,Vec3 to,Vec3 bendHint) noexcept {
    const float d=std::clamp(dot(from,to),-1.f,1.f);
    const Vec3 perpendicularAxis=cross(from,to);
    const float sine=length(perpendicularAxis);
    if(sine<1e-7f) {
        if(d>=0) return {};
        Vec3 axis{};
        if(!unit(cross(from,bendHint),axis)) axis=perpendicular(from);
        return {axis.x,axis.y,axis.z,0};
    }
    const Vec3 axis=perpendicularAxis*(1/sine);
    const float half=.5f*std::atan2(sine,d),s=std::sin(half);
    Quat result{}; unit({axis.x*s,axis.y*s,axis.z*s,std::cos(half)},result); return result;
}

struct Chain { Vec3 shoulder{},elbow{},hand{}; };
struct Solution {
    Chain chain{};
    // Independent WORLD-space deltas: each maps its animated segment direction
    // directly to its solved direction. Do not apply elbowDelta on top of the
    // shoulder delta; a skeleton adapter must convert to parent-local rotations.
    Quat shoulderDelta{},elbowDelta{};
    Quat handOrientation{}; // normalized absolute target orientation, world space
    bool clamped=false;
};

// All positions share one world space/unit. poleDirection is a world-space
// direction toward the preferred elbow side, NOT a point. Caller supplies the
// side-specific pole. No allocations, persistent state, bones, or engine calls.
// Returns false without changing output on invalid/degenerate animated chains.
inline bool solve_two_bone(const Chain& animated,Vec3 target,Quat targetOrientation,
    Vec3 poleDirection,Solution& output) noexcept {
    if(!finite(animated.shoulder)||!finite(animated.elbow)||!finite(animated.hand)||!finite(target)||!finite(poleDirection)) return false;
    Quat handOrientation{};
    if(!unit(targetOrientation,handOrientation)) return false;
    const Vec3 upper=animated.elbow-animated.shoulder,lower=animated.hand-animated.elbow;
    const float upperLength=length(upper),lowerLength=length(lower);
    Vec3 oldUpper{},oldLower{};
    if(!unit(upper,oldUpper)||!unit(lower,oldLower)||!std::isfinite(upperLength+lowerLength)) return false;
    const Vec3 relative=target-animated.shoulder;
    const float requested=length(relative);
    if(!finite(relative)||!std::isfinite(requested)) return false;
    Vec3 direction{};
    if(!unit(relative,direction) && !unit(animated.hand-animated.shoulder,direction)) direction=oldUpper;
    Vec3 pole{};
    if(!unit(poleDirection-direction*dot(poleDirection,direction),pole) &&
       !unit(upper-direction*dot(upper,direction),pole)) pole=perpendicular(direction);
    const float minimum=std::fabs(upperLength-lowerLength),maximum=upperLength+lowerLength;
    const float distance=std::clamp(requested,minimum,maximum);
    Solution result{};
    result.chain.shoulder=animated.shoulder;
    result.chain.hand=animated.shoulder+direction*distance;
    if(distance<1e-6f) {
        // Equal-length folded chain: the hand can coincide with the shoulder.
        result.chain.elbow=animated.shoulder+pole*upperLength;
    } else {
        const double u=upperLength,l=lowerLength,d=distance;
        const double along=(d*d+u*u-l*l)/(2*d);
        const float height=float(std::sqrt((std::max)(0.0,u*u-along*along)));
        result.chain.elbow=animated.shoulder+direction*float(along)+pole*height;
    }
    Vec3 newUpper{},newLower{};
    if(!finite(result.chain.elbow)||!finite(result.chain.hand)||
       !unit(result.chain.elbow-result.chain.shoulder,newUpper)||!unit(result.chain.hand-result.chain.elbow,newLower)) return false;
    result.shoulderDelta=direction_delta(oldUpper,newUpper,pole);
    result.elbowDelta=direction_delta(oldLower,newLower,pole);
    result.handOrientation=handOrientation;
    result.clamped=requested<minimum||requested>maximum;
    output=result; return true;
}
}
