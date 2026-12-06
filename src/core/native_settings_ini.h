#pragma once

#include <string>

namespace akvr::native_settings {

inline std::string update_ini(const std::string& source, const char* key, int value)
{
    const std::string prefix = std::string(key) + '=';
    const std::string number = std::to_string(value);
    const char* newline = source.find("\r\n") == std::string::npos ? "\n" : "\r\n";
    std::string updated;
    bool found = false;
    // Both loaders must see the new selection even in files with duplicate keys.
    for (size_t start = 0; start < source.size();) {
        const size_t next = source.find('\n', start);
        const size_t end = next == std::string::npos ? source.size() : next + 1;
        if (source.compare(start, prefix.size(), prefix) == 0) {
            size_t last = start + prefix.size();
            while (last < end && (source[last] == ' ' || source[last] == '\t')) ++last;
            if (last < end && (source[last] == '-' || source[last] == '+')) ++last;
            while (last < end && source[last] >= '0' && source[last] <= '9') ++last;
            updated += prefix;
            updated += number;
            updated.append(source, last, end - last);
            found = true;
        } else {
            updated.append(source, start, end - start);
        }
        start = end;
    }
    if (!found) {
        if (!updated.empty() && updated.back() != '\n') updated += newline;
        updated += prefix + number + newline;
    }
    return updated;
}

} // namespace akvr::native_settings
