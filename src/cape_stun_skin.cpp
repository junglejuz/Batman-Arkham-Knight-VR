#define NOMINMAX
#include <windows.h>
#include <MinHook.h>
#include <intrin.h>
#include <cstddef>
#include "core/atomic_snapshot.h"
#include "ik/limb_orientation.h"
#include "input/gadget_aim.h"

namespace {
using namespace akvr::ik;
constexpr uintptr_t uploadCall = 0x95c1bd;
constexpr size_t chainCount = 7, links = 10;
constexpr uint8_t uploadSignature[] = {
    0x48,0x8b,0x8b,0xe8,0x03,0x00,0x00,0x4c,0x8d,0x8b,0xac,0x04,0x00,
    0x00,0x48,0x8b,0x01,0x4c,0x8b,0xc3,0x8b,0xd7,0xff,0x50,0x28};
struct Bone { Quat rotation; Vec3 translation; float scale; };
static_assert(sizeof(Bone) == 32);
struct SkinChain { int indices[links]; int count; Vec3 middle, hem; float weight; };
struct Pose { unsigned count, traceChain; SkinChain chains[chainCount]; };
static_assert(sizeof(SkinChain) == 72 && sizeof(Pose) == 512);
struct Guide { uintptr_t mesh; uint64_t tick; Pose pose; };
struct Trace { uint64_t serial; Vec3 physics[3], uploaded[3]; };
struct SpanTrace { uint64_t serial; Vec3 left, right; };
struct ContactPose {
    uint64_t mesh, guideTick, sampleTick;
    uint32_t count;
    Vec3 points[chainCount][3];
};
static_assert(sizeof(Trace) == 80);
static_assert(sizeof(SpanTrace) == 32);
static_assert(sizeof(ContactPose) == 280);
struct Basis { float m[4][4]; };
using Update = void(__fastcall*)(void*, int, void*, void*);
Update original{};
uintptr_t image{};
void* hooked{};
std::atomic<uintptr_t> active{};
std::atomic<uint64_t> uploads{};
akvr::AtomicSnapshot<Guide> guide;
akvr::AtomicSnapshot<Trace> trace;
akvr::AtomicSnapshot<SpanTrace> spanTrace;
akvr::AtomicSnapshot<ContactPose> contactPose;

Vec3 row(const Basis& b, int n) { return {b.m[n][0], b.m[n][1], b.m[n][2]}; }
Vec3 to_world(const Basis& b, Vec3 v) {
    return row(b,3) + row(b,0)*v.x + row(b,1)*v.y + row(b,2)*v.z;
}
Vec3 to_local(const Basis& b, Vec3 v, float det) {
    const auto x=row(b,0), y=row(b,1), z=row(b,2);
    v=v-row(b,3);
    return Vec3{dot(v,cross(y,z)), dot(v,cross(z,x)), dot(v,cross(x,y))}*(1.f/det);
}
Vec3 limit_reach(Vec3 origin, Vec3 target, float reach) {
    const auto delta=target-origin;
    const float length=std::sqrt(dot(delta,delta));
    return length > reach ? origin+delta*(reach/length) : target;
}
float smooth(float t) { return t*t*(3.f-2.f*t); }
Vec3 rotate_vec(Quat q, Vec3 v) {
    const Vec3 qv{q.x, q.y, q.z};
    const Vec3 t = cross(qv, v) * 2.f;
    return v + t * q.w + cross(qv, t);
}

struct RigidRest {
    bool valid = false;
    int count = 0;
    Vec3 offset[links]{};
    Quat rotation[links]{};
};
RigidRest rigidRest[chainCount]{};
uintptr_t rigidRestMesh = 0;
uint64_t rigidRestStarted = 0, rigidRestLast = 0;

Quat nlerp_quat(Quat a, Quat b, float t) {
    const float d = a.x*b.x + a.y*b.y + a.z*b.z + a.w*b.w;
    if (d < 0.f) b = {-b.x, -b.y, -b.z, -b.w};
    Quat r{a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, a.z + (b.z - a.z) * t, a.w + (b.w - a.w) * t};
    Quat out{};
    return unit(r, out) ? out : b;
}

bool shape_chain(const SkinChain& chain, const Basis& basis, float det, Bone* bones, int count,
                 Bone (&saved)[links], Trace* sample, Vec3 (*worldPoints)[3]=nullptr,
                 bool rigid=false, RigidRest* rest=nullptr, float restAlpha=0.02f) {
    if (chain.count < 5 || chain.count > links || !std::isfinite(chain.weight) ||
        chain.weight < 0 || chain.weight > 1) return false;
    const int tip=chain.count-1, mid=(tip+1)/2;
    float distance[links]{};
    Vec3 guided[links]{};
    for (int i=0;i<=tip;++i) {
        const int index=chain.indices[i];
        if (index < 0 || index >= count) return false;
        saved[i]=bones[index];
        if (!finite(saved[i].translation)) return false;
        if (i) {
            const auto segment=saved[i].translation-saved[i-1].translation;
            distance[i]=distance[i-1]+std::sqrt(dot(segment,segment));
        }
    }
    if (distance[mid] < 1.f || distance[tip]-distance[mid] < 1.f) return false;
    const auto root=saved[0].translation;
    if (rigid) {
        // Low-pass filter the native PhysX bone offsets & rotations relative to
        // root so high-frequency wind flutter is completely removed from the rigid
        // wing while preserving Batman's stretched glider silhouette.
        if (rest) {
            if (!rest->valid || rest->count != chain.count) {
                rest->valid = true;
                rest->count = chain.count;
                for (int i = 1; i <= tip; ++i) {
                    rest->offset[i] = saved[i].translation - root;
                    rest->rotation[i] = saved[i].rotation;
                }
            } else {
                for (int i = 1; i <= tip; ++i) {
                    const auto cur = saved[i].translation - root;
                    rest->offset[i] = rest->offset[i] + (cur - rest->offset[i]) * restAlpha;
                    rest->rotation[i] = nlerp_quat(rest->rotation[i], saved[i].rotation, restAlpha);
                }
            }
        }
        const auto baseMidOffset = rest ? rest->offset[mid] : (saved[mid].translation - root);
        Vec3 from{}, to{};
        if (!finite(chain.middle) || !unit(baseMidOffset, from) ||
            !unit(chain.middle, to))
            return false;
        const float cosA = std::clamp(dot(from, to), -1.f, 1.f);
        const float angle = std::acos(cosA) * chain.weight;
        Quat q{0.f, 0.f, 0.f, 1.f};
        Vec3 axis{};
        if (angle > 1e-4f && unit(cross(from, to), axis)) {
            const float half = angle * .5f;
            const float s = std::sin(half);
            q = {axis.x * s, axis.y * s, axis.z * s, std::cos(half)};
        }
        guided[0] = root;
        for (int i = 1; i <= tip; ++i) {
            const auto off = rest ? rest->offset[i] : (saved[i].translation - root);
            const auto baseRot = rest ? rest->rotation[i] : saved[i].rotation;
            guided[i] = root + rotate_vec(q, off);
            auto& bone = bones[chain.indices[i]];
            bone.translation = guided[i];
            Quat rot{};
            if (unit(multiply(q, baseRot), rot)) bone.rotation = rot;
        }
        if (sample) {
            const int marks[3]{0, mid, tip};
            for (int j = 0; j < 3; ++j) {
                sample->physics[j] = to_world(basis, saved[marks[j]].translation);
                sample->uploaded[j] = to_world(basis, guided[marks[j]]);
            }
        }
        if (worldPoints) {
            (*worldPoints)[0] = to_world(basis, guided[0]);
            (*worldPoints)[1] = to_world(basis, guided[mid]);
            (*worldPoints)[2] = to_world(basis, guided[tip]);
        }
        return true;
    }
    // Allow the spread to pull the cloth taut near the peak, then return to
    // the solver's reach as the guide fades out.
    const auto targetMid=limit_reach(root,to_local(basis,chain.middle,det),
                                     distance[mid]*(1.f+.76f*chain.weight));
    const auto targetTip=limit_reach(targetMid,to_local(basis,chain.hem,det),
                                     (distance[tip]-distance[mid])*(1.f+.88f*chain.weight));
    if (!finite(targetMid) || !finite(targetTip)) return false;
    const auto moveMid=targetMid-saved[mid].translation;
    const auto moveTip=targetTip-saved[tip].translation;
    guided[0]=root;
    for (int i=1;i<=tip;++i) {
        const auto offset=i<=mid ? moveMid*smooth(distance[i]/distance[mid]) :
            moveMid+(moveTip-moveMid)*std::pow((distance[i]-distance[mid])/(distance[tip]-distance[mid]),1.65f);
        guided[i]=saved[i].translation+offset*chain.weight;
    }
    for (int i=1;i<=tip;++i) {
        auto& bone=bones[chain.indices[i]];
        bone.translation=guided[i];
        Vec3 from{},to{};
        const int a=i==tip ? i-1 : i, b=a+1;
        if (unit(saved[b].translation-saved[a].translation,from) && unit(guided[b]-guided[a],to)) {
            const auto axis=cross(from,to);
            Quat turn{}, result{};
            if (unit(Quat{axis.x,axis.y,axis.z,1.f+dot(from,to)},turn) &&
                unit(multiply(turn,saved[i].rotation),result)) bone.rotation=result;
        }
    }
    if (sample) {
        const int marks[3]{0,mid,tip};
        for (int j=0;j<3;++j) {
            sample->physics[j]=to_world(basis,saved[marks[j]].translation);
            sample->uploaded[j]=to_world(basis,guided[marks[j]]);
        }
    }
    if (worldPoints) {
        (*worldPoints)[0]=to_world(basis,guided[0]);
        (*worldPoints)[1]=to_world(basis,guided[mid]);
        (*worldPoints)[2]=to_world(basis,guided[tip]);
    }
    return true;
}

#pragma pack(push, 4)
struct Array { Bone* data; int count, capacity; };
#pragma pack(pop)
void __fastcall upload(void* object, int lod, void* component, void* weights) {
    const auto mesh=reinterpret_cast<uintptr_t>(component);
    if (!mesh || reinterpret_cast<uintptr_t>(_ReturnAddress())!=image+uploadCall+sizeof(uploadSignature)) {
        original(object,lod,component,weights);
        return;
    }
    const auto& array=*reinterpret_cast<const Array*>(mesh+1012);
    const auto& basis=*reinterpret_cast<const Basis*>(mesh+0xb0);
    if (array.data && array.count > 0 && array.count <= 512 && array.count <= array.capacity)
        akvr_forearm_icons_skin_upload(mesh, array.data, array.count, &basis.m[0][0]);
    if (active.load(std::memory_order_relaxed)!=mesh) {
        original(object,lod,component,weights);
        return;
    }
    Guide state{};
    if (!guide.read(state) || state.mesh!=mesh || GetTickCount64()-state.tick>100) {
        original(object,lod,component,weights);
        return;
    }
    // The retail skin update copies its component pose before returning. Keep
    // the solver's SpaceBases unchanged outside that one renderer submission.
    Bone* bones=array.data;
    const float det=dot(row(basis,0),cross(row(basis,1),row(basis,2)));
    if (!bones || array.count<=0 || array.count>512 || array.count>array.capacity ||
        !std::isfinite(det) || std::fabs(det)<.01f) {
        original(object,lod,component,weights);
        return;
    }
    Bone saved[chainCount][links]{};
    bool changed[chainCount]{};
    Trace sample{};
    ContactPose contact{};
    const bool rigid = (state.pose.traceChain & 0x80000000u) != 0;
    const unsigned traceIndex = state.pose.traceChain & 0x7fffffffu;
    const uint64_t uploadNow = GetTickCount64();
    if (!rigid || rigidRestMesh != mesh || uploadNow < rigidRestLast || uploadNow - rigidRestLast > 150) {
        for (auto& r : rigidRest) r.valid = false;
        rigidRestMesh = rigid ? mesh : 0;
        rigidRestStarted = uploadNow;
    }
    rigidRestLast = rigid ? uploadNow : 0;
    // Settle quickly during the first 350 ms as the glider unfolds, then filter heavily
    // to eliminate high-frequency PhysX wind flutter.
    const float restAlpha = (uploadNow - rigidRestStarted < 350) ? 0.14f : 0.015f;
    bool allChanged=state.pose.count==chainCount;
    for (unsigned i=0;i<state.pose.count;++i)
    {
        changed[i]=shape_chain(state.pose.chains[i],basis,det,bones,array.count,saved[i],
                               i==traceIndex ? &sample : nullptr,&contact.points[i],rigid,
                               rigid ? &rigidRest[i] : nullptr, restAlpha);
        allChanged=allChanged && changed[i];
    }
    original(object,lod,component,weights);
    if (allChanged) {
        contact.mesh=mesh;
        contact.guideTick=state.tick;
        contact.sampleTick=GetTickCount64();
        contact.count=state.pose.count;
        contactPose.publish(contact);
    }
    if (array.data==bones) {
        for (unsigned i=0;i<state.pose.count;++i) {
            if (!changed[i]) continue;
            const auto& c=state.pose.chains[i];
            for (int j=1;j<c.count;++j) bones[c.indices[j]]=saved[i][j];
        }
    }
    if (traceIndex < chainCount && changed[traceIndex]) {
        sample.serial=uploads.fetch_add(1)+1;
        const auto edge=state.pose.count-1;
        if (edge && changed[0] && changed[edge])
            spanTrace.publish({sample.serial,contact.points[0][1],contact.points[edge][1]});
        trace.publish(sample);
    }
}
}

extern "C" __declspec(dllexport) int akvr_cape_skin_bind(void* mesh) {
    if (!mesh) return 0;
    __try {
        const auto base=reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
        if (memcmp(reinterpret_cast<void*>(base+uploadCall),uploadSignature,sizeof(uploadSignature))) return 0;
        const auto object=*reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(mesh)+1000);
        if (!object) return 0;
        auto* entry=(*reinterpret_cast<void***>(object))[5];
        const auto address=reinterpret_cast<uintptr_t>(entry);
        if (address<base+0x1000 || address>=base+0x190e31e) return 0;
        if (hooked) return entry==hooked;
        image=base;
        MH_Initialize();
        if (MH_CreateHook(entry,reinterpret_cast<void*>(&upload),reinterpret_cast<void**>(&original))!=MH_OK)
            return 0;
        if (MH_EnableHook(entry)!=MH_OK) { MH_RemoveHook(entry); return 0; }
        hooked=entry;
        return 1;
    } __except(EXCEPTION_EXECUTE_HANDLER) { return 0; }
}

extern "C" __declspec(dllexport) int akvr_forearm_skin_bind(void* mesh) {
    return akvr_cape_skin_bind(mesh);
}

extern "C" __declspec(dllexport) void akvr_cape_skin_publish(void* mesh,const Pose* pose) {
    const unsigned traceIndex = pose ? (pose->traceChain & 0x7fffffffu) : 0;
    if (!mesh || !pose || !pose->count || pose->count>chainCount || traceIndex>=pose->count) {
        active.store(0);
        return;
    }
    const auto address=reinterpret_cast<uintptr_t>(mesh);
    guide.publish({address,GetTickCount64(),*pose});
    active.store(address);
}

extern "C" __declspec(dllexport) int akvr_cape_skin_trace(Trace* sample) {
    return sample && trace.read(*sample) && sample->serial!=0;
}
extern "C" __declspec(dllexport) int akvr_cape_skin_span(SpanTrace* sample) {
    return sample && spanTrace.read(*sample) && sample->serial!=0;
}
extern "C" __declspec(dllexport) int akvr_cape_skin_contact_v1(void* mesh, ContactPose* sample) {
    const auto address=reinterpret_cast<uintptr_t>(mesh);
    return address && sample && active.load(std::memory_order_relaxed)==address &&
           contactPose.read(*sample) && sample->mesh==address && sample->count==chainCount;
}
