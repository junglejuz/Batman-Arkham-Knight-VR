#pragma once
// vr_cpu_pin.hpp - CPU core pinning for our VR mods (port of AC4VR CPUPIN, 2026-11-26; source of truth: VR_Modding/shared/).
// Sets the game process's processor AFFINITY (Windows' per-process "may run on these cores" mask) for this run only; nothing is saved
// in Windows, the next launch starts from Windows' default. Child processes started afterwards (DLSS helper) inherit it.
// Choice: the cores sharing the LARGEST L3 when L3 sizes differ (AMD X3D: the V-Cache CCD); else, on hybrid CPUs, the performance
// cores; else nothing. AC4VR measured +16 % (V-Cache CCD) and +4.5 % more with one thread per core (render-thread-bound engine).
// Settings: vr_cpu.ini next to this DLL, [CPU] Pin=1|0, Smt=1 (keep both threads of each core; default for every mod but AC4VR)
// or 0 (one per core). The outcome is written back as [CPU] LastResult=... (no logger needed). Header-only, kernel32 only, safe to
// call from DllMain (no LoadLibrary, no allocation besides std::vector).
#include <windows.h>
#include <cstdio>
#include <vector>

namespace vrcpu {

inline void self_dir(wchar_t* out, DWORD n) {
    HMODULE m = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(&self_dir), &m);
    out[0] = 0; if (!GetModuleFileNameW(m, out, n)) return;
    if (wchar_t* s = wcsrchr(out, L'\\')) s[1] = 0;
}

// Returns the mask to use (0 = leave the process alone) and a short reason.
inline DWORD_PTR choose(bool keepSmt, char* why, size_t whyN) {
    DWORD len = 0; GetLogicalProcessorInformationEx(RelationAll, nullptr, &len);
    std::vector<unsigned char> buf(len);
    if (!len || !GetLogicalProcessorInformationEx(RelationAll, reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buf.data()), &len)) { snprintf(why, whyN, "no CPU information"); return 0; }
    DWORD_PTR bigMask = 0, perfMask = 0; DWORD bigSize = 0, smallSize = ~0u; int l3 = 0; BYTE maxClass = 0, minClass = 255;
    for (DWORD off = 0; off < len;) {
        auto* r = reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buf.data() + off);
        if (r->Relationship == RelationCache && r->Cache.Level == 3 && r->Cache.GroupMask.Group == 0) {
            ++l3; if (r->Cache.CacheSize > bigSize) { bigSize = r->Cache.CacheSize; bigMask = r->Cache.GroupMask.Mask; }
            if (r->Cache.CacheSize < smallSize) smallSize = r->Cache.CacheSize; }
        if (r->Relationship == RelationProcessorCore) { const BYTE c = r->Processor.EfficiencyClass; if (c > maxClass) maxClass = c; if (c < minClass) minClass = c; }
        off += r->Size;
    }
    if (maxClass > minClass) for (DWORD off = 0; off < len;) { auto* r = reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buf.data() + off);
        if (r->Relationship == RelationProcessorCore && r->Processor.EfficiencyClass == maxClass && r->Processor.GroupMask[0].Group == 0) perfMask |= r->Processor.GroupMask[0].Mask;
        off += r->Size; }
    auto one_per_core = [&](DWORD_PTR m) -> DWORD_PTR {
        if (keepSmt) return m; DWORD_PTR out = 0;
        for (DWORD off = 0; off < len;) { auto* r = reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buf.data() + off);
            if (r->Relationship == RelationProcessorCore && r->Processor.GroupMask[0].Group == 0) { const DWORD_PTR c = r->Processor.GroupMask[0].Mask & m; if (c) out |= c & (~c + 1); }
            off += r->Size; }
        return out ? out : m;
    };
    DWORD_PTR proc = 0, sys = 0; GetProcessAffinityMask(GetCurrentProcess(), &proc, &sys);
    if (l3 >= 2 && bigSize > smallSize && (bigMask & sys)) { snprintf(why, whyN, "AMD X3D cache cores (%lu MB L3 of %d, others %lu MB)", (unsigned long)(bigSize >> 20), l3, (unsigned long)(smallSize >> 20)); return one_per_core(bigMask & sys); }
    if (perfMask & sys) { snprintf(why, whyN, "Intel performance cores (efficiency class %u)", unsigned(maxClass)); return one_per_core(perfMask & sys); }
    snprintf(why, whyN, "all cores alike (%d L3 caches) - nothing to do", l3); return 0;
}

// Reads vr_cpu.ini (writing the defaults if it is missing), applies, records the outcome. smtDefault: Smt when the ini has none.
inline void apply(bool smtDefault = true) {
    wchar_t ini[MAX_PATH]; self_dir(ini, MAX_PATH); if (!ini[0]) return; wcscat_s(ini, L"vr_cpu.ini");
    if (GetFileAttributesW(ini) == INVALID_FILE_ATTRIBUTES) {
        WritePrivateProfileStringW(L"CPU", L"Pin", L"1", ini); WritePrivateProfileStringW(L"CPU", L"Smt", smtDefault ? L"1" : L"0", ini);
        WritePrivateProfileStringW(L"CPU", L"Help", L"Pin=1 keeps the game on the fastest cores (AMD X3D cache cores / Intel P-cores); Pin=0 = Windows decides. Smt=0 = one thread per core.", ini);
    }
    const bool pin = GetPrivateProfileIntW(L"CPU", L"Pin", 1, ini) != 0, smt = GetPrivateProfileIntW(L"CPU", L"Smt", smtDefault ? 1 : 0, ini) != 0;
    char why[160]{}, res[256]{};
    if (!pin) snprintf(res, sizeof res, "off (Pin=0)");
    else if (const DWORD_PTR m = choose(smt, why, sizeof why)) snprintf(res, sizeof res, "pinned to %08llX - %s%s - %s", (unsigned long long)m, why, smt ? "" : ", one thread per core", SetProcessAffinityMask(GetCurrentProcess(), m) ? "ok" : "FAILED");
    else snprintf(res, sizeof res, "%s", why);
    wchar_t w[256]; MultiByteToWideChar(CP_ACP, 0, res, -1, w, 256); WritePrivateProfileStringW(L"CPU", L"LastResult", w, ini);
    OutputDebugStringA("[vr_cpu] "); OutputDebugStringA(res); OutputDebugStringA("\n");
}

} // namespace vrcpu
