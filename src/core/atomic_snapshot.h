#pragma once
#include <atomic>
#include <cstring>
#include <cstdint>
#include <type_traits>
namespace akvr {
// Single writer, multiple readers. Atomic data words avoid ordinary-seqlock UB.
template<class T> class AtomicSnapshot {
    static_assert(std::is_trivially_copyable_v<T> && std::atomic<uint64_t>::is_always_lock_free);
    static constexpr size_t Words=(sizeof(T)+7)/8;
public:
    void publish(const T& value) {
        uint64_t words[Words]{}; memcpy(words,&value,sizeof(T)); sequence_.fetch_add(1);
        for(size_t i=0;i<Words;++i) words_[i].store(words[i]);
        sequence_.fetch_add(1);
    }
    bool read(T& value) const {
        for(unsigned attempt=0;attempt<8;++attempt) {
            const auto seq=sequence_.load(); if(seq&1) continue;
            uint64_t words[Words]{}; for(size_t i=0;i<Words;++i) words[i]=words_[i].load();
            if(seq!=sequence_.load()) continue;
            memcpy(&value,words,sizeof(T)); return true;
        }
        return false;
    }
private:
    std::atomic<uint64_t> sequence_{0},words_[Words]{};
};
}
