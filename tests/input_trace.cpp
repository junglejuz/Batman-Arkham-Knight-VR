#include "../src/core/input_trace.h"
#include "../src/input/input_trace_reader.h"
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <new>

bool allocationGuard=false; unsigned allocations=0;
void* operator new(size_t size) {
    if(allocationGuard) ++allocations;
    if(auto* value=malloc(size?size:1)) return value;
    throw std::bad_alloc();
}
void* operator new[](size_t size) { return ::operator new(size); }
void operator delete(void* value) noexcept { free(value); }
void operator delete[](void* value) noexcept { free(value); }
void operator delete(void* value,size_t) noexcept { free(value); }
void operator delete[](void* value,size_t) noexcept { free(value); }

void require(bool value,int line) { if(!value) { fprintf(stderr,"trace test line %d\n",line); exit(1); } }
#define REQUIRE(x) require((x),__LINE__)
int wmain() {
    using namespace akvr;
    wchar_t folder[MAX_PATH]{};
    REQUIRE(GetModuleFileNameW(nullptr,folder,MAX_PATH)!=0); auto* end=wcsrchr(folder,L'\\'); REQUIRE(end); end[1]=0;
    wchar_t directory[MAX_PATH]{}; swprintf_s(directory,L"%strace-test-%lu-%llu",folder,GetCurrentProcessId(),GetTickCount64());
    REQUIRE(CreateDirectoryW(directory,nullptr)!=0);
    trace::initialize_directory(directory); REQUIRE(!trace::enabled()); REQUIRE(!trace::enable(true));
    trace::worker_state(true); REQUIRE(trace::enable(true));
    input::InputSnapshot snapshot{}; snapshot.ready=true; snapshot.focused=true; snapshot.time=123456789;
    snapshot.sequence=77; snapshot.sampleUs=2.25; snapshot.hands[0].trigger={.7f,true};
    snapshot.hands[1].primary={true,true}; strcpy_s(snapshot.hands[1].profileName,"/interaction_profiles/oculus/touch_controller");
    snapshot.hands[0].grip={{{0,0,0,1},{-.3f,1.2f,-.4f}},XR_SPACE_LOCATION_POSITION_VALID_BIT,true};
    XrSpaceLocation head{XR_TYPE_SPACE_LOCATION}; head.pose.orientation.w=1; head.pose.position.y=1.7f;
    head.locationFlags=XR_SPACE_LOCATION_POSITION_VALID_BIT|XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
    allocationGuard=true;
    for(unsigned i=0;i<300;++i) { snapshot.sequence=i; trace::record(snapshot,head,true); }
    allocationGuard=false; REQUIRE(allocations==0);
    REQUIRE(trace::dropped()==44); trace::drain(); REQUIRE(trace::written()==256); REQUIRE(trace::error()==0);
    trace::enable(false); trace::drain();
    wchar_t pattern[MAX_PATH]{}; swprintf_s(pattern,L"%s\\*.aktrace",directory);
    WIN32_FIND_DATAW found{}; HANDLE find=FindFirstFileW(pattern,&found); REQUIRE(find!=INVALID_HANDLE_VALUE); FindClose(find);
    wchar_t path[MAX_PATH]{}; swprintf_s(path,L"%s\\%s",directory,found.cFileName);
    trace::Reader reader; REQUIRE(reader.open(path)); REQUIRE(reader.count()==256); REQUIRE(reader.source()==trace::Source::Runtime);
    for(uint32_t i=0;i<reader.count();++i) {
        trace::Frame frame{}; REQUIRE(reader.read(i,frame)); REQUIRE(frame.sequence==i && frame.space==2);
        const auto decoded=trace::decode(frame); REQUIRE(decoded.baseSpace==XR_NULL_HANDLE);
        REQUIRE(decoded.hands[0].trigger.active && decoded.hands[0].trigger.value==.7f);
        REQUIRE(decoded.hands[1].primary.active && decoded.hands[1].primary.value);
        REQUIRE(decoded.hands[0].grip.flags==XR_SPACE_LOCATION_POSITION_VALID_BIT);
        REQUIRE(decoded.hands[0].grip.value.position.x==-.3f && decoded.hands[0].grip.value.orientation.w==1);
        REQUIRE(decoded.hands[1].profile==XR_NULL_PATH && !strcmp(decoded.hands[1].profileName,snapshot.hands[1].profileName));
    }
    trace::Frame frame{}; REQUIRE(!reader.read(256,frame)); reader.close();
    // Independent format rejection: version, truncation and per-frame checksum.
    wchar_t invalid[MAX_PATH]{}; swprintf_s(invalid,L"%s\\invalid.aktrace",directory);
    FILE* file=nullptr; REQUIRE(_wfopen_s(&file,invalid,L"wb")==0);
    trace::Header header{}; header.version=99; header.frameBytes=sizeof(trace::Frame);
    REQUIRE(fwrite(&header,sizeof(header),1,file)==1); fclose(file); REQUIRE(!reader.open(invalid));
    REQUIRE(_wfopen_s(&file,invalid,L"wb")==0); REQUIRE(trace::write_header(file,trace::Source::Synthetic));
    frame=trace::encode(snapshot,head,false); frame.hands[0].trigger+=1;
    REQUIRE(fwrite(&frame,sizeof(frame),1,file)==1); fclose(file); REQUIRE(reader.open(invalid)); REQUIRE(!reader.read(0,frame)); reader.close();
    REQUIRE(_wfopen_s(&file,invalid,L"wb")==0); REQUIRE(trace::write_header(file,trace::Source::Synthetic));
    REQUIRE(fwrite(&frame,sizeof(frame)-1,1,file)==1); fclose(file); REQUIRE(!reader.open(invalid));
    // Each recording has a fresh filename, and automatic recording is bounded.
    REQUIRE(trace::enable(true));
    for(unsigned i=0;i<10801;++i) { trace::record(snapshot,head,false); if(i%128==0) trace::drain(); }
    trace::drain(); REQUIRE(!trace::enabled() && trace::error()==0);
    trace::worker_state(false);
    puts("Trace queue bounds, recording limit, roundtrip, absent runtime handles and malformed files passed.");
}
