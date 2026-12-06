#pragma once
#include <atomic>
#include <type_traits>

namespace akvr::log {
// Exactly one producer and one consumer. No locks, retries, or allocation.
template<class T, unsigned Capacity> class SpscQueue {
    static_assert(Capacity > 0 && Capacity < 0x80000000u);
    static_assert(std::is_trivially_copyable_v<T>);
    static_assert(std::atomic<unsigned>::is_always_lock_free);
public:
    bool push(const T& value) {
        const unsigned write = head_.load(std::memory_order_relaxed);
        if (write - tail_.load(std::memory_order_acquire) == Capacity) return false;
        records_[write % Capacity] = value;
        head_.store(write + 1, std::memory_order_release);
        return true;
    }
    bool pop(T& value) {
        const unsigned read = tail_.load(std::memory_order_relaxed);
        if (read == head_.load(std::memory_order_acquire)) return false;
        value = records_[read % Capacity];
        tail_.store(read + 1, std::memory_order_release);
        return true;
    }
private:
    // Power-of-two capacity keeps modulo indexing correct at unsigned wrap.
    static_assert((Capacity & (Capacity - 1)) == 0);
    T records_[Capacity]{};
    alignas(64) std::atomic<unsigned> head_{0};
    alignas(64) std::atomic<unsigned> tail_{0};
};
}
