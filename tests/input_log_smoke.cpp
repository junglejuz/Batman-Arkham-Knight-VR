#include "../src/core/input_log.h"
#include "../src/core/input_trace.h"
#include "../src/input/input_trace_reader.h"
#include <windows.h>
#include <cstdio>
#include <cstring>
#include <share.h>

int main() {
    if (!akvr::log::start() || !akvr::log::start() || !akvr::log::available()) return 1;
    wchar_t path[MAX_PATH]{};
    if (!GetModuleFileNameW(nullptr, path, MAX_PATH)) return 2;
    wchar_t* slash = wcsrchr(path, L'\\');
    if (!slash) return 3;
    slash[1] = 0;
    if (wcscat_s(path, L"akvr_captures\\akvr_input.txt") != 0) return 4;
    char marker[80];
    snprintf(marker, sizeof(marker), "writer smoke %lu %llu", GetCurrentProcessId(), GetTickCount64());
    akvr::log::event(marker, -42);
    // Exercise the real worker in an isolated test executable, never the game's
    // loader/camera hooks. Bounded wait permits slow CI disks without a hang.
    for (unsigned attempt = 0; attempt < 100; ++attempt) {
        FILE* file = _wfsopen(path, L"r", _SH_DENYNO);
        if (file) {
            char line[256]; bool found = false;
            while (fgets(line, sizeof(line), file))
                if (strstr(line, marker) && strstr(line, "result=-42")) found = true;
            fclose(file);
            if (found) {
                bool recording=false;
                for(unsigned n=0;n<100 && !(recording=akvr::trace::enable(true));++n) Sleep(10);
                if(!recording) return 6;
                akvr::input::InputSnapshot snapshot{}; snapshot.sequence=123; snapshot.ready=true; snapshot.time=99;
                XrSpaceLocation head{XR_TYPE_SPACE_LOCATION}; head.pose.orientation.w=1;
                akvr::trace::record(snapshot,head,false); akvr::trace::enable(false);
                wchar_t pattern[MAX_PATH]{};
                wchar_t* last=wcsrchr(path,L'\\'); if(!last) return 7; last[1]=0;
                swprintf_s(pattern,L"%sakvr_input_%lu_*.aktrace",path,GetCurrentProcessId());
                for(unsigned n=0;n<100;++n) {
                    WIN32_FIND_DATAW data{}; HANDLE find=FindFirstFileW(pattern,&data);
                    if(find!=INVALID_HANDLE_VALUE) {
                        FindClose(find); wchar_t tracePath[MAX_PATH]{}; swprintf_s(tracePath,L"%s%s",path,data.cFileName);
                        akvr::trace::Reader reader; akvr::trace::Frame frame{};
                        if(reader.open(tracePath) && reader.read(0,frame) && frame.sequence==123) {
                            puts("Real log worker flushed both queued log and trace records."); return 0;
                        }
                    }
                    Sleep(20);
                }
                return 8;
            }
        }
        Sleep(20);
    }
    return 5;
}
