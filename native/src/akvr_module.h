#pragma once
#include <windows.h>

// UAL owns dinput8.dll when ASI mods are installed. Identify the VR payload by
// an export rather than mistaking the loader (or the system DLL) for AKVR.
// Do not cache a miss: the native XInput proxy can load before AKVR does.
inline HMODULE akvr_module()
{
    const wchar_t* names[] = { L"dinput8Hooked.dll", L"dinput8.dll", L"version.dll" };
    for (const auto* name : names) {
        HMODULE module = GetModuleHandleW(name);
        if (module && GetProcAddress(module, "akvr_finalize_now")) return module;
    }
    return nullptr;
}
