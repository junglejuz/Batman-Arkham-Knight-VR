#include <windows.h>
#ifdef AKVR_FIXTURE
extern "C" __declspec(dllexport) unsigned long long akvr_finalize_now() { return 42; }
#else
extern "C" __declspec(dllexport) bool WINAPI IsUltimateASILoader() { return true; }
#endif
