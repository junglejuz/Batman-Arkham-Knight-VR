#include "../src/core/spsc_queue.h"
#include <thread>
#include <cstdio>
#include <cstdlib>

void require(bool condition) { if (!condition) std::abort(); }
int main() {
    akvr::log::SpscQueue<unsigned, 4> small;
    unsigned value = 0;
    require(!small.pop(value));
    for (unsigned round = 0; round < 100; ++round) {
        for (unsigned i = 0; i < 4; ++i) require(small.push(i));
        require(!small.push(99));
        for (unsigned i = 0; i < 4; ++i) { require(small.pop(value)); require(value == i); }
        require(!small.pop(value));
    }
    akvr::log::SpscQueue<unsigned, 256> queue;
    constexpr unsigned Count = 100000;
    std::thread consumer([&]() {
        unsigned received;
        for (unsigned i = 0; i < Count; ++i) {
            while (!queue.pop(received)) std::this_thread::yield();
            require(received == i);
        }
    });
    for (unsigned i = 0; i < Count; ++i)
        while (!queue.push(i)) std::this_thread::yield();
    consumer.join();
    require(!queue.pop(value));
    puts("Bounded log queue: full/empty, reuse and concurrent ordering passed.");
}
