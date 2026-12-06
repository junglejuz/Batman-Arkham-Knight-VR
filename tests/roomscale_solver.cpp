#include "../src/input/roomscale_solver.h"
#include "../src/core/atomic_snapshot.h"
#include <cstdio>
#include <cstdlib>
#include <thread>
void require(bool value,int line) { if(!value) { fprintf(stderr,"roomscale test %d\n",line); exit(1); } }
#define CHECK(x) require((x),__LINE__)
bool approx(float a,float b) { return std::fabs(a-b)<1e-4f; }
int main() {
    using namespace akvr::roomscale;
    constexpr float pi=3.14159265359f;
    for(int i=-180;i<=180;i+=15) {
        const auto basis=Basis::from(.4f,i*pi/180,102);
        const V2 room{.3f,-.2f}; const auto back=basis.room(basis.world(room));
        CHECK(approx(back.x,room.x)&&approx(back.z,room.z));
    }
    Solver solver; Sample sample{1,1000,{},Basis::from(0,0,100),true}; V2 actor{};
    CHECK(!solver.prepare(sample,1,actor,true,1000,.25f).token);
    sample.tick=1016; sample.head={.2f,0}; CHECK(!solver.prepare(sample,1,actor,true,1016,.25f).token);
    sample.tick=1032; sample.head={.35f,0}; auto request=solver.prepare(sample,1,actor,true,1032,.25f);
    CHECK(request.token && approx(request.world.x,0) && approx(request.world.z,2));
    CHECK(solver.commit(request.token,1,1,actor)); // blocked: consumed nothing
    CHECK(approx(solver.consumed().x,0));
    sample.tick+=16; request=solver.prepare(sample,1,actor,true,sample.tick,.25f);
    actor=actor+request.world*.5f; CHECK(solver.commit(request.token,1,1,actor));
    CHECK(approx(solver.consumed().x,.01f));
    for(unsigned i=0;i<20;++i) {
        sample.tick+=16; request=solver.prepare(sample,1,actor,true,sample.tick,.25f);
        if(request.token) { actor=actor+request.world; CHECK(solver.commit(request.token,1,1,actor)); }
    }
    CHECK(approx(solver.consumed().x,.1f)); CHECK(approx(length(sample.head-solver.consumed()),.25f));
    // No double camera translation: moving the body by accepted delta while
    // subtracting that delta from lean leaves the rendered head in place.
    const auto body=sample.basis.world(solver.consumed());
    const auto lean=sample.basis.world(sample.head-solver.consumed());
    const auto original=sample.basis.world(sample.head);
    CHECK(approx(body.x+lean.x,original.x)&&approx(body.z+lean.z,original.z));
    sample.epoch=2; sample.tick+=16; CHECK(!solver.prepare(sample,1,actor,true,sample.tick,.25f).token);
    CHECK(approx(length(solver.consumed()),0));
    sample.head.x+=.1f; sample.tick+=16; request=solver.prepare(sample,1,actor,true,sample.tick,0);
    CHECK(request.token); CHECK(!solver.commit(request.token,2,2,actor+request.world));
    CHECK(solver.commit(request.token,1,2,actor+request.world)); actor=actor+request.world;
    sample.head.x+=1; sample.tick+=16; CHECK(!solver.prepare(sample,1,actor,true,sample.tick,.25f).token); // tracking jump
    sample.tick+=16; CHECK(!solver.prepare(sample,1,actor,false,sample.tick,.25f).token);
    CHECK(!solver.prepare(sample,1,actor,true,sample.tick+1000,.25f).token); // stale
    sample.tick+=1016; CHECK(!solver.prepare(sample,1,actor,true,sample.tick,.25f).token); // rebase without catch-up
    // Atomic snapshot publication remains complete under concurrent reads.
    struct Packet { uint64_t a=0,b=0,c=0; };
    akvr::AtomicSnapshot<Packet> mailbox; std::atomic<bool> done{false};
    std::thread producer([&] { for(uint64_t i=1;i<100000;++i) mailbox.publish({i,i,i}); done.store(true); });
    do { Packet packet{}; if(mailbox.read(packet)) CHECK(packet.a==packet.b&&packet.b==packet.c); } while(!done.load());
    producer.join();
    puts("Roomscale lean threshold, immediate mode, collisions, actual-move accounting, recenter/jump/stale safety and atomic publication passed.");
}
