#include "../src/ik/limb_orientation.h"
#include <cstdio>
#include <cstdlib>
#include <limits>
#include <new>

namespace { bool countAllocations=false; unsigned allocations=0; }
void* operator new(std::size_t size) {
    if(countAllocations) ++allocations;
    if(void* p=std::malloc(size?size:1)) return p;
    throw std::bad_alloc();
}
void* operator new[](std::size_t size) { return ::operator new(size); }
void operator delete(void* p) noexcept { std::free(p); }
void operator delete[](void* p) noexcept { std::free(p); }
void operator delete(void* p,std::size_t) noexcept { std::free(p); }
void operator delete[](void* p,std::size_t) noexcept { std::free(p); }
static void check(bool value,int line) { if(!value) { std::fprintf(stderr,"two-bone IK failure at %d\n",line); std::abort(); } }
#define CHECK(value) check((value),__LINE__)
static bool close(float a,float b,float tolerance=1e-4f) { return std::fabs(a-b)<tolerance; }
static bool close(akvr::ik::Vec3 a,akvr::ik::Vec3 b,float tolerance=1e-4f) { return akvr::ik::length(a-b)<tolerance; }
static void verify(const akvr::ik::Chain& source,const akvr::ik::Solution& result) {
    using namespace akvr::ik;
    CHECK(close(length(source.elbow-source.shoulder),length(result.chain.elbow-result.chain.shoulder)));
    CHECK(close(length(source.hand-source.elbow),length(result.chain.hand-result.chain.elbow)));
    Vec3 oldUpper{},oldLower{},newUpper{},newLower{};
    CHECK(unit(source.elbow-source.shoulder,oldUpper)); CHECK(unit(source.hand-source.elbow,oldLower));
    CHECK(unit(result.chain.elbow-result.chain.shoulder,newUpper)); CHECK(unit(result.chain.hand-result.chain.elbow,newLower));
    CHECK(close(rotate(result.shoulderDelta,oldUpper),newUpper));
    CHECK(close(rotate(result.elbowDelta,oldLower),newLower));
}
int main() {
    using namespace akvr::ik;
    const auto planted = planted_effector_delta({10, 3, 84}, {16, -1, 51}, 2.f, {0,0,0,1});
    CHECK(close(planted, {-3, 2, 16.5f}));
    CHECK(close(planted_effector_delta({0,0,0}, {0,0,101}, 1.f, {0,0,0,1}), {}));
    const Vec3 anchor{75, 21, 2929};
    const Vec3 evaluationRoot{11, 30, 2841}, settledRoot{17, 28, 2866};
    const Quat ladderRotation{0, 0, .70710678f, .70710678f};
    const Vec3 meshOffset{5, 7, -42};
    const Vec3 evaluationOrigin = evaluationRoot + rotate(ladderRotation, meshOffset * 1.25f);
    const Vec3 ladderCorrection = held_world_effector_delta(
        evaluationOrigin, meshOffset, 1.25f, ladderRotation, settledRoot);
    CHECK(close(ladderCorrection, {-6, 2, -25}));
    CHECK(close(anchor + ladderCorrection + (settledRoot - evaluationRoot), anchor));
    CHECK(close(held_world_effector_delta(evaluationOrigin, meshOffset, 1.25f, ladderRotation, evaluationRoot), {}));
    CHECK(close(held_world_effector_delta(evaluationOrigin, meshOffset, 1.25f, ladderRotation, {11, 30, 3100}), {}));
    CHECK(close(step_effector_delta(0.f, 1.f, {0,0,0,1}), {}));
    CHECK(close(step_effector_delta(4.49f, 1.f, {0,0,0,1}), {0,0,-4.49f * .78f}));
    CHECK(close(step_effector_delta(-6.f, 2.f, {0,0,0,1}), {0,0,3.f * .78f}));
    CHECK(close(step_effector_delta(16.49f, 1.f, {0,0,0,1}), {0,0,-16.49f * .78f}));
    CHECK(close(step_effector_delta(-16.49f, 1.f, {0,0,0,1}), {0,0,16.49f * .78f}));
    CHECK(close(step_effector_delta(24.f, 1.f, {0,0,0,1}), {0,0,-24.f * .78f}));
    CHECK(close(step_effector_delta(25.f, 1.f, {0,0,0,1}), {}));
    const Quat tilt{0,.38268343f,0,.92387953f};
    CHECK(close(rotate(tilt,step_effector_delta(6.f,1.f,tilt)), {0,0,-6.f * .78f}));
    const Chain chain{{0,0,0},{1,0,0},{1,1,0}};
    Solution result{};
    CHECK(solve_two_bone(chain,{1,0,1},{0,0,0,2},{0,1,0},result));
    CHECK(!result.clamped && close(result.chain.hand,{1,0,1})); verify(chain,result);
    CHECK(close(result.handOrientation.w,1)); CHECK(result.chain.elbow.y>0);
    CHECK(solve_two_bone(chain,{5,0,0},{},{0,1,0},result));
    CHECK(result.clamped && close(result.chain.hand,{2,0,0})); verify(chain,result);
    const Chain unequal{{0,0,0},{2,0,0},{2,1,0}};
    CHECK(solve_two_bone(unequal,{.1f,0,0},{},{0,1,0},result));
    CHECK(result.clamped && close(result.chain.hand,{1,0,0})); verify(unequal,result);
    CHECK(solve_two_bone(chain,{0,0,0},{},{0,1,0},result));
    CHECK(!result.clamped && close(result.chain.hand,{0,0,0})); verify(chain,result);
    CHECK(solve_two_bone(chain,{-2,0,0},{},{0,0,0},result)); verify(chain,result); // antiparallel
    const Chain straight{{0,0,0},{1,0,0},{2,0,0}};
    CHECK(solve_two_bone(straight,{1,0,0},{},{2,0,0},result)); verify(straight,result); // pole+chain collinear
    CHECK(result.chain.elbow.y>0 || result.chain.elbow.z>0);
    // Rigidly transforming an otherwise nondegenerate solve transforms the
    // positions identically; no hidden origin or world-up assumption.
    const Vec3 target{.7f,.2f,.8f},pole{0,1,0},translation{7,-3,2};
    const Quat rotation{0,0,.70710678118f,.70710678118f};
    Solution original{},transformed{};
    CHECK(solve_two_bone(chain,target,{},pole,original));
    const Chain moved{rotate(rotation,chain.shoulder)+translation,rotate(rotation,chain.elbow)+translation,rotate(rotation,chain.hand)+translation};
    CHECK(solve_two_bone(moved,rotate(rotation,target)+translation,rotation,rotate(rotation,pole),transformed));
    CHECK(close(transformed.chain.elbow,rotate(rotation,original.chain.elbow)+translation));
    CHECK(close(transformed.chain.hand,rotate(rotation,original.chain.hand)+translation)); verify(moved,transformed);
    const float nan=std::numeric_limits<float>::quiet_NaN();
    const Vec3 saved=result.chain.elbow;
    CHECK(!solve_two_bone(chain,{nan,0,0},{},pole,result)); CHECK(close(result.chain.elbow,saved));
    CHECK(!solve_two_bone(chain,target,{0,0,0,0},pole,result));
    CHECK(!solve_two_bone(chain,target,{nan,0,0,1},pole,result));
    CHECK(!solve_two_bone({{0,0,0},{0,0,0},{1,0,0}},target,{},pole,result));
    CHECK(!solve_two_bone(chain,target,{}, {0,nan,0},result));
    // The actual production solve and delta quaternion path allocate nothing.
    countAllocations=true;
    for(int i=0;i<100000;++i) {
        const float a=float(i%1000)*.006283185307f;
        CHECK(solve_two_bone(chain,{std::cos(a),.3f,std::sin(a)},{0,0,0,2},pole,result));
        verify(chain,result);
    }
    countAllocations=false; CHECK(allocations==0);
    std::puts("PASS two-bone IK: reach clamps, segment lengths, pole fallback, transforms, delta rotations, invalid inputs, zero allocations");
}
