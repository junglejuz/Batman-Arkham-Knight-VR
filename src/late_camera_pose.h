#pragma once
#include <cmath>
#include <cstdint>

// Pure pose math for script-owned cameras. UE3 rotators are pitch/yaw/roll;
// headset angles use AKVR's signed yaw/pitch/roll in radians. No engine memory.
namespace late_camera {
constexpr float pi = 3.14159265358979323846f;
constexpr float to_rad = 2.0f * pi / 65536.0f;
struct Vec { float x, y, z; };
struct Rot { int32_t pitch, yaw, roll; };
struct Pose { Vec position; Rot rotation; };
struct Head { float yaw, pitch, roll; Vec lean; }; // lean: forward/right/up in world units
struct ViewYaw {
    uint16_t heading = 0, previous = 0;
    int32_t update(int32_t nativeYaw, int32_t controllerYaw, bool reset, bool stick) {
        const auto input = static_cast<uint16_t>(controllerYaw);
        if (reset) heading = static_cast<uint16_t>(nativeYaw);
        else if (stick) heading = static_cast<uint16_t>(heading + input - previous);
        previous = input;
        return heading;
    }
};
inline Rot on_foot_rotation(int32_t yaw, const Head& head) {
    constexpr float limit = 89.0f * pi / 180.0f;
    const float pitch = head.pitch < -limit ? limit : (head.pitch > limit ? -limit : -head.pitch);
    return {static_cast<int32_t>(pitch / to_rad),
            static_cast<int32_t>(static_cast<uint32_t>(yaw) + static_cast<uint32_t>(static_cast<int32_t>(head.yaw / to_rad))),
            static_cast<int32_t>(head.roll / to_rad)};
}
struct Basis { Vec forward, right, up; };
inline Vec add(Vec a, Vec b) { return {a.x+b.x, a.y+b.y, a.z+b.z}; }
inline Vec scale(Vec a, float b) { return {a.x*b, a.y*b, a.z*b}; }
inline float dot(Vec a, Vec b) { return a.x*b.x+a.y*b.y+a.z*b.z; }
inline Vec cross(Vec a, Vec b) { return {a.y*b.z-a.z*b.y,a.z*b.x-a.x*b.z,a.x*b.y-a.y*b.x}; }
inline Basis basis(float yaw, float pitch, float roll) {
    const float cy=std::cos(yaw), sy=std::sin(yaw), cp=std::cos(pitch), sp=std::sin(pitch);
    const Vec f{cy*cp,sy*cp,sp}, r{-sy,cy,0}, u=cross(f,r);
    const float cr=std::cos(roll), sr=std::sin(roll);
    return {f,add(scale(r,cr),scale(u,sr)),add(scale(u,cr),scale(r,-sr))};
}
inline Vec transform(const Basis& b, Vec v) {
    return add(add(scale(b.forward,v.x),scale(b.right,v.y)),scale(b.up,v.z));
}
inline float wrap(float a) { while(a>pi) a-=2*pi; while(a < -pi) a+=2*pi; return a; }
inline bool finite(const Pose& p, const Head& h) {
    return std::isfinite(p.position.x) && std::isfinite(p.position.y) && std::isfinite(p.position.z)
        && std::isfinite(h.yaw) && std::isfinite(h.pitch) && std::isfinite(h.roll)
        && std::isfinite(h.lean.x) && std::isfinite(h.lean.y) && std::isfinite(h.lean.z);
}
inline Pose apply(Pose p, Rot base, const Head& h, bool rotation_already_tracked) {
    const float by=base.yaw*to_rad, bp=base.pitch*to_rad, br=-base.roll*to_rad;
    const Basis body=basis(by,bp,br); // UE3 roll has the opposite basis sign
    p.position=add(p.position,transform(body,h.lean));
    if (rotation_already_tracked) return p; // native Battle Mode still contains AKVR's rotation
    const Basis head=basis(h.yaw,-h.pitch,-h.roll);
    const Vec f=transform(body,head.forward), r=transform(body,head.right);
    const float horizontal=std::sqrt(f.x*f.x+f.y*f.y);
    float y=horizontal>0.02f ? std::atan2(f.y,f.x) : std::atan2(-r.x,r.y);
    float z=f.z; if(z>1)z=1; if(z < -1)z=-1;
    float pitch=std::asin(z);
    const Vec r0{-std::sin(y),std::cos(y),0}, u0=cross(f,r0);
    float roll=std::atan2(dot(r,u0),dot(r,r0));
    // Keep the equivalent Euler form nearest the base when crossing vertical.
    const float ay=y+pi, ap=(pitch<0 ? -pi : pi)-pitch, ar=roll+pi;
    const float d=std::fabs(wrap(y-by))+std::fabs(wrap(pitch-bp))+std::fabs(wrap(roll-br));
    const float a=std::fabs(wrap(ay-by))+std::fabs(wrap(ap-bp))+std::fabs(wrap(ar-br));
    if(a<d) { y=ay; pitch=ap; roll=ar; }
    p.rotation={base.pitch+static_cast<int32_t>(wrap(pitch-bp)/to_rad),
                base.yaw+static_cast<int32_t>(wrap(y-by)/to_rad),
                base.roll+static_cast<int32_t>(wrap(-roll+br)/to_rad)};
    return p;
}
struct DrivingPose { Pose tracked; Rot untracked; };
inline DrivingPose driving(Pose input, Rot vehicle, const Head& head, bool native_aim) {
    // FPVBatmobile supplies an absolute pursuit yaw and a mouse/stick pitch.
    // Put that look pitch in the HEAD frame, so looking up with the stick does
    // not tilt the head-yaw axis. Only the physical car tilts the body frame.
    const float lookYaw=wrap(input.rotation.yaw*to_rad-vehicle.yaw*to_rad);
    Head combined=head;
    combined.yaw+=lookYaw;
    combined.pitch-=input.rotation.pitch*to_rad;
    combined.lean=transform(basis(lookYaw,0,0),head.lean);
    const Head look{lookYaw,-input.rotation.pitch*to_rad,0,{0,0,0}};
    return {apply(input,vehicle,combined,native_aim),apply(input,vehicle,look,false).rotation};
}
}
