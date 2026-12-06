#include "../native/src/akvr_module.h"
#include <filesystem>
#include <string>
#include <cstdio>

int wmain(int argc, wchar_t** argv)
{
    if (argc != 4) return 1;
    namespace fs = std::filesystem;
    auto dir = fs::temp_directory_path() / (L"AKVR lookup test " + std::to_wstring(GetCurrentProcessId()));
    fs::create_directories(dir);
    auto foreign = dir / L"dinput8.dll";
    fs::copy_file(argv[1], foreign, fs::copy_options::overwrite_existing);
    HMODULE loader = LoadLibraryW(foreign.c_str());
    if (!loader || akvr_module()) return 2; // a loader is not the VR payload
    if (!wcscmp(argv[3], L"dinput8.dll")) { FreeLibrary(loader); loader = nullptr; }
    auto payload = dir / argv[3];
    fs::copy_file(argv[2], payload, fs::copy_options::overwrite_existing);
    HMODULE vr = LoadLibraryW(payload.c_str());
    if (!vr || akvr_module() != vr) return 3; // an earlier miss must not stick
    auto stamp = reinterpret_cast<unsigned long long(*)()>(GetProcAddress(akvr_module(), "akvr_finalize_now"));
    if (!stamp || stamp() != 42) return 4;
    FreeLibrary(vr);
    if (loader) FreeLibrary(loader);
    fs::remove_all(dir);
    std::puts("PASS: rejected loader, retried missing payload, resolved VR export.");
    return 0;
}
