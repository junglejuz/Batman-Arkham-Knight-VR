#include "../native/src/akvr_module.h"
static bool sawVrOnAttach = false;
BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) sawVrOnAttach = akvr_module() != nullptr;
    return TRUE;
}
extern "C" __declspec(dllexport) int fixture_status() { return sawVrOnAttach ? 1 : -1; }
