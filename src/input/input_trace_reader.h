#pragma once
#include "input_trace_format.h"
#include <share.h>

namespace akvr::trace {
// Inspection replay only: no runtime handles are reconstructed or input injected.
class Reader {
public:
    Reader() = default;
    ~Reader() { close(); }
    Reader(const Reader&) = delete;
    Reader& operator=(const Reader&) = delete;
    bool open(const wchar_t* path) {
        close(); file_ = _wfsopen(path, L"rb", _SH_DENYNO);
        if (!file_ || !read_header(file_, header_)) { close(); return false; }
        if (_fseeki64(file_, 0, SEEK_END) != 0) { close(); return false; }
        const auto bytes = _ftelli64(file_);
        if (bytes < static_cast<int64_t>(sizeof(Header) + sizeof(Frame)) || bytes > 256LL*1024*1024 ||
            (bytes - sizeof(Header)) % sizeof(Frame) != 0) { close(); return false; }
        count_ = static_cast<uint32_t>((bytes - sizeof(Header)) / sizeof(Frame)); return true;
    }
    void close() { if (file_) fclose(file_); file_ = nullptr; count_ = 0; }
    bool read(uint32_t index, Frame& frame) {
        return file_ && index < count_ && _fseeki64(file_, sizeof(Header) + static_cast<int64_t>(index) * sizeof(Frame), SEEK_SET) == 0 &&
            fread(&frame, sizeof(frame), 1, file_) == 1 && valid(frame);
    }
    uint32_t count() const { return count_; }
    Source source() const { return header_.source; }
private:
    FILE* file_ = nullptr; Header header_{}; uint32_t count_ = 0;
};
}
