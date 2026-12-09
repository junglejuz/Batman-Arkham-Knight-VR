// AKVR â€” camera capture + control (Milestones 2 & 3)
// ------------------------------------------------------------------
// M2 (read): at the instruction  0F 2E 83 70 05 00 00 (ucomiss xmm0,[rbx+0x570])
//   RBX == camera base. A hand-built code-cave trampoline stores RBX so we can
//   read pos/rot/FOV (offsets in akvr/CAMERA_MAP.md).
//
// M3 (write): to make our values win, we NOP the game's own writes to the
//   camera fields (codenamegamma's KillX = pos/rot, ModFOV = FOV), then poke our
//   commanded values in every frame. Suppression is applied only while freecam
//   is active, so normal play is untouched when it's off.
//
// All code patches are applied with other threads frozen so nothing executes a
// half-written instruction.
// ------------------------------------------------------------------
#include "camera.h"
#include "hud_attachments.h"
bool akvr_radial_wheel_open();
bool akvr_camera_sample_arm_bones(hud_attachments::RigPose& out);
#include "xr.h"           // akvr_xr_head_deg / akvr_xr_session_running (M4a-3)
#include "gamepad.h"      // SWINGEASE: right stick in use
#include "input/gameplay_bridge.h"
#include "input/cockpit_recenter.h"
#include "input/batarang_aim.h"
#include "input/gadget_aim.h"
#include "akn_link.h"
#include "late_camera_pose.h"
#include "input/roomscale_bridge.h"
#include "input/body_follow.h"
#include "input/body_anchor_math.h"
#include "input/locomotion_bob.h"
#include "ik/arm_input.h"
#include "ik/limb_orientation.h"
#include "core/atomic_snapshot.h"
#include <windows.h>
#include <tlhelp32.h>
#include <cstring>
#include <cmath>
#include <cstdio>         // camera trace CSV dump
#include <cstdlib>
#include <atomic>
#include "world_view_trace.h"
#include <MinHook.h>      // projVR: whole-function hook on BuildProjectionMatrix

extern volatile LONG g_charWanted, g_charOk; extern volatile float g_charPos[3], g_charHead[3];   // CHARPOS (defined near akvr_camera_game_fov)
float akvr_xr_ipd_m();   // xr.cpp: the headset's eye distance, metres (LEANBACK)
extern "C" __declspec(dllexport) int akvr_battle_monitor_render_active();
namespace
{
    // ---- signatures (verified unique vs the 2023 exe) ----
    const uint8_t kReadPat[7]  = { 0x0F,0x2E,0x83,0x70,0x05,0x00,0x00 };            // ucomiss xmm0,[rbx+0x570]
    const uint8_t kKillXPat[8] = { 0x89,0x83,0x74,0x05,0x00,0x00,0x8B,0x47 };        // mov [rbx+0x574],eax ...
    const uint8_t kFovPat[11]  = { 0x89,0x83,0x8C,0x05,0x00,0x00,0x48,0x8B,0x5C,0x24,0x30 }; // mov [rbx+0x58C],eax

    // Field offsets from camera base
    // NOTE: yaw/pitch are the reverse of the table's labels â€” verified in-game
    // 2026-07-23: 0x580 = pitch (+ = up), 0x584 = yaw (+ = turn right).
    enum { OFF_X=0x574, OFF_Y=0x578, OFF_Z=0x57C, OFF_PITCH=0x580, OFF_YAW=0x584, OFF_ROLL=0x588, OFF_FOV=0x58C };
    const float ROT2DEG = 360.0f / 65536.0f;
    const float DEG2ROT = 65536.0f / 360.0f;
    const float DEG2RAD = 3.14159265f / 180.0f;
    const float RAD2DEG = 180.0f / 3.14159265f;

    bool        g_installed = false;
    uintptr_t   g_target    = 0;
    uint64_t*   g_slot      = nullptr;  // cave+0 : stub stores RBX here
    uint64_t*   g_counter   = nullptr;  // cave+8 : stub bumps this each finalize call
    uint8_t     g_readOrig[7]{};       // original bytes at the M2 read-hook target

    // ---- module range ----
    bool module_range(uint8_t*& base, size_t& size)
    {
        HMODULE mod = GetModuleHandleW(L"BatmanAK.exe");
        if (!mod) mod = GetModuleHandleW(nullptr);
        if (!mod) return false;
        auto dos = (IMAGE_DOS_HEADER*)mod;
        if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
        auto nt = (IMAGE_NT_HEADERS*)((uint8_t*)mod + dos->e_lfanew);
        if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
        base = (uint8_t*)mod; size = nt->OptionalHeader.SizeOfImage;
        return true;
    }
    uintptr_t scan(const uint8_t* pat, size_t len)
    {
        uint8_t* base; size_t size;
        if (!module_range(base, size)) return 0;
        for (size_t i = 0; i + len <= size; ++i)
            if (memcmp(base + i, pat, len) == 0) return (uintptr_t)(base + i);
        return 0;
    }

    // ---- freeze/thaw other threads and write code safely ----
    // Suspending alone is NOT enough: a suspended thread keeps its instruction
    // pointer, and if that pointer is parked INSIDE the bytes we rewrite, it resumes
    // mid-instruction of the NEW bytes â€” the old and new instruction boundaries don't
    // generally line up. The 5-byte patches got away with it (1 instr <-> 1 instr,
    // only boundary is +0); the 12-byte projection patch (2 instrs <-> jmp+NOPs) does
    // not, and crashed the game with a garbage-address fatal error when toggling VR
    // off (2026-07-25). So: freeze, CHECK every frozen thread's RIP, and if anyone is
    // inside the target region, thaw, yield, and try again â€” the region is a dozen
    // bytes out of a whole frame, so a clear attempt comes within a try or two.
    void write_code(void* dst, const void* src, size_t len)
    {
        DWORD old;
        VirtualProtect(dst, len, PAGE_EXECUTE_READWRITE, &old);

        const uintptr_t lo = (uintptr_t)dst, hi = (uintptr_t)dst + len;
        DWORD me = GetCurrentProcessId(), self = GetCurrentThreadId();

        for (int attempt = 0; attempt < 200; ++attempt)
        {
            HANDLE frozen[256]; int nFrozen = 0;
            HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if (snap != INVALID_HANDLE_VALUE)
            {
                THREADENTRY32 te{}; te.dwSize = sizeof(te);
                if (Thread32First(snap, &te))
                    do {
                        if (te.th32OwnerProcessID == me && te.th32ThreadID != self && nFrozen < 256)
                            if (HANDLE t = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, te.th32ThreadID))
                            { SuspendThread(t); frozen[nFrozen++] = t; }
                    } while (Thread32Next(snap, &te));
                CloseHandle(snap);
            }

            bool clear = true;
            for (int i = 0; i < nFrozen; ++i)
            {
                CONTEXT c{}; c.ContextFlags = CONTEXT_CONTROL;
                // RIP == lo is fine (it will execute the new first instruction whole);
                // anywhere strictly inside is not.
                if (GetThreadContext(frozen[i], &c) && c.Rip > lo && c.Rip < hi) { clear = false; break; }
            }

            // Last attempt: write anyway â€” a torn patch is a small chance of a crash,
            // a silently-skipped patch is guaranteed wrong behaviour with no message.
            if (clear || attempt == 199)
            {
                memcpy(dst, src, len);
                FlushInstructionCache(GetCurrentProcess(), dst, len);
                for (int i = 0; i < nFrozen; ++i) { ResumeThread(frozen[i]); CloseHandle(frozen[i]); }
                break;
            }
            for (int i = 0; i < nFrozen; ++i) { ResumeThread(frozen[i]); CloseHandle(frozen[i]); }
            Sleep(0);
        }
        VirtualProtect(dst, len, old, &old);
    }

    uint8_t* alloc_near(uintptr_t target, size_t size)
    {
        const uintptr_t range = 0x7FFF0000ULL;
        uintptr_t lo = (target > range) ? target - range : 0x10000, hi = target + range;
        for (uintptr_t p = (target & ~0xFFFFULL) + 0x10000; p < hi; p += 0x10000)
            if (void* r = VirtualAlloc((void*)p, size, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE)) return (uint8_t*)r;
        for (uintptr_t p = (target & ~0xFFFFULL) - 0x10000; p > lo; p -= 0x10000)
            if (void* r = VirtualAlloc((void*)p, size, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE)) return (uint8_t*)r;
        return nullptr;
    }

    // ---- write-suppression patches (KillX + ModFOV) ----
    struct Suppressor {
        uintptr_t addr = 0; size_t len = 0;
        uint8_t orig[64]{}, patched[64]{};
        bool build_killx() {
            addr = scan(kKillXPat, sizeof(kKillXPat)); if (!addr) return false;
            len = 51;                                   // 6 stores(6B) interleaved w/ 5 loads(3B)
            memcpy(orig, (void*)addr, len);
            memcpy(patched, orig, len);
            const int stores[6] = {0,9,18,27,36,45};    // NOP each 6-byte store, keep the 8B 47 xx loads
            for (int s : stores) memset(patched + s, 0x90, 6);
            return true;
        }
        bool build_fov() {
            addr = scan(kFovPat, sizeof(kFovPat)); if (!addr) return false;
            len = 6;                                     // just the 6-byte store
            memcpy(orig, (void*)addr, len);
            memset(patched, 0x90, len);
            return true;
        }
        void apply(bool on) { if (addr) write_code((void*)addr, on ? patched : orig, len); }
    };
    Suppressor g_killx, g_fov;
    bool g_suppReady = false;

    // ---- freecam state ----
    FreecamState g_fc{};
    ULONGLONG    g_fcLast = 0;

    inline bool key(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    uintptr_t cam_base()
    {
        if (!g_slot) return 0;
        uintptr_t b = (uintptr_t)*g_slot;
        return (b < 0x10000 || b > 0x00007FFFFFFFFFFFULL) ? 0 : b;
    }
}

// =============================== M2 ================================
bool akvr_camera_install()
{
    if (g_installed) return true;
    uintptr_t target = scan(kReadPat, sizeof(kReadPat));
    if (!target) return false;
    g_target = target;

    uint8_t* cave = alloc_near(target, 0x1000);
    if (!cave) return false;

    memcpy(g_readOrig, (void*)target, sizeof(g_readOrig));

    *(uint64_t*)cave       = 0;                        // [0]  cam ptr slot
    *(uint64_t*)(cave + 8) = 0;                        // [8]  finalize counter
    g_slot    = (uint64_t*)cave;
    g_counter = (uint64_t*)(cave + 8);
    uint8_t* code = cave + 16, * p = code;
    *p++ = 0x50;                                       // push rax
    *p++ = 0x48; *p++ = 0x89; *p++ = 0xD8;             // mov  rax, rbx
    *p++ = 0x48; *p++ = 0xA3; *(uint64_t*)p = (uint64_t)cave;       p += 8;  // mov [cave+0], rax  (cam ptr)
    *p++ = 0x48; *p++ = 0xA1; *(uint64_t*)p = (uint64_t)(cave + 8); p += 8;  // mov rax, [cave+8]  (counter)
    *p++ = 0x48; *p++ = 0xFF; *p++ = 0xC0;             // inc  rax
    *p++ = 0x48; *p++ = 0xA3; *(uint64_t*)p = (uint64_t)(cave + 8); p += 8;  // mov [cave+8], rax  (counter++)
    *p++ = 0x58;                                       // pop  rax
    memcpy(p, kReadPat, sizeof(kReadPat)); p += sizeof(kReadPat);   // original instr (sets flags for the je)
    *p++ = 0xE9; *(int32_t*)p = (int32_t)((target + 7) - ((uintptr_t)p + 4)); p += 4;  // jmp back

    uint8_t patch[7];
    patch[0] = 0xE9;
    *(int32_t*)(patch + 1) = (int32_t)((uintptr_t)code - (target + 5));
    patch[5] = 0x90; patch[6] = 0x90;
    write_code((void*)target, patch, sizeof(patch));

    // Prepare (but don't yet apply) the write-suppression patches.
    g_suppReady = g_killx.build_killx() & g_fov.build_fov();

    g_installed = true;
    return true;
}
bool      akvr_camera_installed()      { return g_installed; }
uintptr_t akvr_camera_target()         { return g_target; }
uint64_t  akvr_camera_finalize_count() { return g_counter ? *g_counter : 0; }


CameraView akvr_camera_read()
{
    CameraView v{};
    uintptr_t base = cam_base();
    if (!base) return v;
    __try {
        v.x=*(float*)(base+OFF_X); v.y=*(float*)(base+OFF_Y); v.z=*(float*)(base+OFF_Z);
        v.yaw=*(int32_t*)(base+OFF_YAW); v.pitch=*(int32_t*)(base+OFF_PITCH); v.roll=*(int32_t*)(base+OFF_ROLL);
        v.fov=*(float*)(base+OFF_FOV); v.valid=true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { v.valid=false; }
    return v;
}

// =============================== M3 ================================
void akvr_freecam_toggle()
{
    if (!g_fc.on)
    {
        CameraView v = akvr_camera_read();
        if (!v.valid) return;                 // need a live camera to seed from
        g_fc.x=v.x; g_fc.y=v.y; g_fc.z=v.z;
        g_fc.yaw=v.yaw*ROT2DEG; g_fc.pitch=v.pitch*ROT2DEG; g_fc.roll=v.roll*ROT2DEG;
        g_fc.fov=v.fov;
        if (g_fc.speed <= 0.0f) g_fc.speed = 800.0f;
        if (g_suppReady) { g_killx.apply(true); g_fov.apply(true); g_fc.suppressed=true; }
        g_fcLast = GetTickCount64();
        g_fc.on = true;
    }
    else
    {
        if (g_fc.suppressed) { g_killx.apply(false); g_fov.apply(false); g_fc.suppressed=false; }
        g_fc.on = false;
    }
}
bool akvr_freecam_on() { return g_fc.on; }
FreecamState akvr_freecam_state() { return g_fc; }

void akvr_freecam_update()
{
    if (!g_fc.on) return;
    uintptr_t base = cam_base();
    if (!base) return;

    ULONGLONG now = GetTickCount64();
    float dt = (now - g_fcLast) / 1000.0f;
    if (dt > 0.1f) dt = 0.1f;
    g_fcLast = now;

    float spd  = g_fc.speed * (key(VK_SHIFT) ? 5.0f : 1.0f);
    float rot  = 90.0f * dt;                       // deg/sec
    float mv   = spd * dt;

    // rotation (arrow keys â€” unused by in-game movement)
    if (key(VK_LEFT))  g_fc.yaw   -= rot;
    if (key(VK_RIGHT)) g_fc.yaw   += rot;
    if (key(VK_UP))    g_fc.pitch += rot;
    if (key(VK_DOWN))  g_fc.pitch -= rot;
    if (g_fc.pitch >  89.0f) g_fc.pitch =  89.0f;
    if (g_fc.pitch < -89.0f) g_fc.pitch = -89.0f;

    // camera-relative basis (UE-ish guess: X fwd, Y right, Z up; +yaw clockwise)
    float yr = g_fc.yaw * DEG2RAD, pr = g_fc.pitch * DEG2RAD;
    float fx = cosf(yr) * cosf(pr), fy = sinf(yr) * cosf(pr), fz = sinf(pr);
    float rx = -sinf(yr),           ry = cosf(yr);   // right vector (sign verified in-game)

    // translation (Numpad â€” no conflict with WASD)
    if (key(VK_NUMPAD8)) { g_fc.x += fx*mv; g_fc.y += fy*mv; g_fc.z += fz*mv; }
    if (key(VK_NUMPAD2)) { g_fc.x -= fx*mv; g_fc.y -= fy*mv; g_fc.z -= fz*mv; }
    if (key(VK_NUMPAD6) || key(VK_OEM_PERIOD)) { g_fc.x += rx*mv; g_fc.y += ry*mv; }  // strafe R (also '.')
    if (key(VK_NUMPAD4) || key(VK_OEM_COMMA))  { g_fc.x -= rx*mv; g_fc.y -= ry*mv; }  // strafe L (also ',')
    if (key(VK_NUMPAD9)) { g_fc.z += mv; }
    if (key(VK_NUMPAD7)) { g_fc.z -= mv; }
    if (key(VK_ADD))      g_fc.fov += 20.0f * dt;
    if (key(VK_SUBTRACT)) g_fc.fov -= 20.0f * dt;
    if (key(VK_NUMPAD3))  g_fc.speed *= (1.0f + dt);   // faster
    if (key(VK_NUMPAD1))  g_fc.speed *= (1.0f - dt);   // slower

    __try {
        *(float*)  (base+OFF_X)     = g_fc.x;
        *(float*)  (base+OFF_Y)     = g_fc.y;
        *(float*)  (base+OFF_Z)     = g_fc.z;
        *(int32_t*)(base+OFF_YAW)   = (int32_t)(g_fc.yaw   * DEG2ROT);
        *(int32_t*)(base+OFF_PITCH) = (int32_t)(g_fc.pitch * DEG2ROT);
        *(int32_t*)(base+OFF_ROLL)  = (int32_t)(g_fc.roll  * DEG2ROT);
        *(float*)  (base+OFF_FOV)   = g_fc.fov;
    } __except (EXCEPTION_EXECUTE_HANDLER) {}
}

// =============================== M4a-3 ============================
// Additive head-tracking. A second code hook at the finalize epilogue adds our
// int32 rotation delta to the fields AFTER the game finalizes the camera, so
// the controller keeps steering (no write-suppression). Delta values are
// computed on the Present thread (akvr_head_update) and dropped into cave slots
// as plain int32; the hand-assembled stub does pure integer `add`s (no xmm).
namespace
{
    // Cave layout (0x1000 alloc from akvr_camera_install):
    //   +0x00 cam ptr | +0x08 finalize counter | +0x10 M2 read stub
    //   +0x80/84/88   int32 dYaw/dPitch/dRoll  (rotation, rotator units)
    //   +0x90/94/98   float dPosX/dPosY/dPosZ  (lean, world units, camera-frame)
    //   +0x100        epilogue additive stub
    bool      g_htInstalled = false;
    bool      g_htOn        = false;
    uintptr_t g_epiAddr     = 0;                 // ModFOV_addr + 6  ('mov rbx,[rsp+0x30]')
    uint8_t   g_epiOrig[5]{}, g_epiJmp[5]{};
    bool      g_epiPatched  = false;             // detour written into live code? (write ONCE, never toggle)
    uint8_t*  g_htEnable    = nullptr;           // cave byte: stub runs its body only when this is 1
    // Rotation: C++ composes baseâˆ˜head against the base the stub saved, then stores the
    // DIFFERENCE (composed - base) here; the stub adds it to the game's FRESH base.
    // ORBITFIX 2026-09-27: these used to hold the FULL rotator and the stub overwrote
    // with it, so every frame the camera sat at the game's new orbit position but
    // pointed with LAST frame's stick angle (F2 traces: drawn minus correct = -1 whole
    // frame of spin, every row). Batman, at the orbit centre, jittered by that varying
    // step; the far background barely moved. Playbook ch01 #delay-synthetic-latch-head.
    int32_t*  g_dYaw = nullptr, * g_dPitch = nullptr, * g_dRoll = nullptr;   // head delta to add
    int32_t*  g_bYaw = nullptr, * g_bPitch = nullptr, * g_bRoll = nullptr;   // pure base (saved by stub)
    float*    g_dPosX = nullptr, * g_dPosY = nullptr, * g_dPosZ = nullptr;
    float*    g_dFov = nullptr;
    // FOVABS 2026-10-02: the FOV is now WRITTEN, not added. F2 (Batmobile entry, 22:52): the game widened its FOV by
    // ~34 deg on the transition's first frame; the additive delta (computed from the frame before) let one frame through
    // at 138 deg. The stub saves the game's own FOV (g_bFov, for ZOOMVIG) and writes g_aFov when g_fovAbs is 1.
    float*    g_bFov = nullptr;
    float*    g_aFov = nullptr;
    int32_t*  g_fovAbs = nullptr;
    float     g_refQx = 0, g_refQy = 0, g_refQz = 0, g_refQw = 1;  // recenter reference orientation
    // Recenter is YAW-ONLY. OpenXR's LOCAL space is gravity-aligned, so head pitch
    // and roll are already absolute and must pass through untouched; only the
    // heading needs zeroing. Storing the full reference orientation and taking
    // conj(ref)*cur re-expresses the head delta in the reference's own frame, so
    // any pitch you happened to have at recenter time tilts the axes the Euler
    // extraction reads â€” a pure yaw then reports a roll component.
    float     g_refYawDeg = 0.0f;                            // recenter heading only
    float     g_refPX = 0, g_refPY = 0, g_refPZ = 0;         // recenter reference (meters)
    float     g_htYaw = 0, g_htPitch = 0, g_htRoll = 0;      // applied rot delta (deg, overlay)
    float     g_htLX = 0, g_htLY = 0, g_htLZ = 0;            // head lean (meters, overlay)

    // Per-axis OpenXR->game rotator sign. yaw is KNOWN opposite (OpenXR
    // +yaw = head-left, game +yaw = turn-right). pitch/roll are in-game
    // calibration knobs â€” flip the sign if a head look/tilt goes the wrong way.
    // Roll IS injected: head tilt must carry through for true 6DOF.
    const float YAW_SIGN   = -1.0f;
    // PITCH flipped +1 -> -1 on 2026-07-25 (in-game: look-up looked down). The
    // compose path pitches by rotating about `right0 = (-sin yaw, cos yaw, 0)`,
    // which for fwd=+X, up=+Z actually points LEFT (fwd x up = -right0), so a
    // positive rotation about it pitches DOWN while OpenXR's +pitch means looking
    // UP. Roll is unaffected â€” rotating about `fwd` decomposes 1:1 (checked).
    const float PITCH_SIGN = -1.0f;
    const float ROLL_SIGN  = -1.0f;   // Euler roll (Tait-Bryan) â€” no false roll on yaw+pitch; stereo fixed via -froll eye offset

    // World units per real meter (positional lean gain). UE3 default is 1uu=1cm
    // -> 100; but in third-person a true-scale lean reads as tiny against a
    // distant scene, so this is a live-tunable knob (PageUp/PageDown) that JJ
    // dials by feel. The value that feels right feeds the real 1:1 calibration.
    // 102 = JJ's calibrated 1:1 (kLeanAt1 in hooks.cpp). The old default of 200
    // came back whenever the settings file was regenerated: lean ran ~2x (2026-09-26).
    float g_posScale = 102.0f;

    // Fine-tune TRIM (degrees) on top of the auto Quest-3-locked FOV. The game's
    // render FOV is now forced to the headset's real horizontal FOV every frame
    // (see akvr_head_update) so it no longer "zooms the game" â€” this is just an
    // optional nudge (Home/End), default 0. Render + display share the FOV â†’ 1:1.
    float g_fovDelta = 0.0f;
    // ZOOMVIG 2026-09-29: the game's OWN FOV this frame (before our lock), read by xr.cpp's zoom
    // vignette - the right-stick-click zoom narrows it, but our lock cancels the magnification.
    volatile float g_gameFov = 0.0f;
    // CAMRESTORE 2026-10-02 â€” JJ: getting in/out of the Batmobile the camera "pops"; with head tracking off the game's
    // transition plays. F2 23:06 (eight transitions): on each transition's first frame the game's own camera jumped by
    // EXACTLY the head offset of the frame before (e.g. -8.29/-8.82 deg vs -8.28/-8.84) - the game starts the transition
    // from the camera fields as last drawn (head included) and the stub then adds the head again. After every drawn
    // frame (at Present, once per finalize) the fields get the game's own values back: what was drawn is unchanged,
    // the game only ever reads back its own camera.
    bool     g_camRestore = true;
    uint64_t g_restoredFc = ~0ull;     // the finalize whose values were last put back
    // CAMSMOOTH 2026-10-02 â€” JJ after CAMRESTORE: getting in is fine now, "but getting out, I definitely do" see a pop.
    // F2 23:15: ~0.7 s into each transition the game's OWN camera position jumps ~30 units in one frame (three frames'
    // worth of its path, e.g. steps 12.6 -> 46.2 -> 18.4), frames evenly 18 ms apart (not a hitch); the same jump is in
    // the 22:52 F2 from before CAMRESTORE. On a TV a tiny hitch; next to the car in VR a pop. Called by the finalize
    // stub (game thread) with the camera: when the game's position leaves its own steady path by more than 15 units in
    // one frame, the excess is absorbed and let out again over ~10 frames (x0.8 a frame). Steps over 400 units are
    // cuts (fast travel, menu shots) and pass straight through. g_smoothApplied is what was added this finalize, so
    // CAMRESTORE gives the game back its own position.
    bool  g_camSmooth = true;
    float g_smPrev[3] = {}, g_smVel[3] = {}, g_smCorr[3] = {};
    bool  g_smHave = false;
    volatile float g_smoothApplied[3] = {};
    volatile LONG g_smoothEvents = 0;
    // (TILTSMOOTH, superseded the same night by SWINGEASE below, which covers its tilt step too)
    // TILTSMOOTH 2026-10-02 â€” JJ with CAMSMOOTH: getting out of the Batmobile "still pops". F2 23:23: the position jumps
    // are gone; what is left is the game's own camera TILTING 3.3-3.5 deg in one frame (sometimes 1.6 more the next) from
    // a still camera, with no sideways turn, at the start of each get in / get out. In every F2 since 1 Oct a still-camera
    // tilt step of 1.5+ deg with under 0.3 deg of turn happens only there (36 times; never on the stick - its first steps
    // come with turn or are smaller). Such a step is soaked up and let out at 0.3 deg a frame; steps over 25 deg are cuts.
    float g_tsPrevYaw = 0.0f, g_tsPrevPitch = 0.0f, g_tsVel = 0.0f, g_tsCorr = 0.0f;
    bool  g_tsHave = false;
    volatile float g_tiltApplied = 0.0f;   // degrees added to the pitch field this finalize (CAMRESTORE puts the base back)
    volatile float g_copyApplied[2] = {};   // AIMHEAD: the copied head taken off this finalize (degrees, yaw / pitch)
    bool g_rbHead = false;   // AIMTRIGGER: the last read-back kept the head in the rotation (left trigger held)
    bool g_rbBattle = false;
    // GADGETFP: Batman on foot in first person at the last camera update. A gadget aim (left trigger) keeps the
    // head in the game's rotation for aiming, but on foot it no longer leaves first-person gameplay: arm IK,
    // level head tracking and the hidden head stay on. Only other aims (Batmobile Battle Mode) still leave it.
    std::atomic<bool> g_fpAimOnFoot{false};
    bool aim_blocks_fp();   // below, after g_fpActive
    long g_aimFrames = 0;    // AIMTRIGGER2 diag: frames the head was left in for aiming
    long g_gadgetHandFrames = 0;   // GADGETAIM diag: read-backs aimed at the hand ray
    float wrap180(float a) { while (a > 180.0f) a -= 360.0f; while (a < -180.0f) a += 360.0f; return a; }
    // SWINGEASE 2026-10-02 â€” JJ with TILTSMOOTH: "I still notice the pop when getting out of the Batmobile"; and "is this
    // fix going to be applicable if there are other vehicles in the game or other situations". F2 23:29: no one-frame
    // jumps left; getting out the game swings its camera DOWN ~55 deg in 0.37 s (up to 3.9 deg a frame, ~200 deg/s) and
    // stops dead - deliberate camera work, a whole-world swing in VR. General rule (any vehicle, takedown, scripted move):
    // when the game tilts its camera faster than 1 deg a frame and the right stick is idle, the shown tilt eases after it
    // - speed at most 1.3 deg a frame, changing by at most 0.15 deg a frame (no dead start or stop) - then hands back
    // exactly. Tilt only: the car's own turning is sideways and must not lag. Replayed on six F2 paths (scratch
    // swingsim): 2-15 eases each, lag <= 26 deg for ~0.5 s on the get-out, speed changes <= 0.15 deg/frame.
    bool  g_swingEase = true;
    float g_seShown = 0.0f, g_sePrev = 0.0f, g_seVel = 0.0f, g_seLastStep = 0.0f;
    bool  g_seHave = false, g_seActive = false;
    void tilt_smooth(uintptr_t cam)
    {
        g_tiltApplied = 0.0f;
        if (!g_bPitch) return;
        const float pitch = (float)(*g_bPitch) * ROT2DEG + g_copyApplied[1];   // the game's own, less a copied head (AIMHEAD)
        if (!g_seHave) { g_seShown = g_sePrev = pitch; g_seVel = g_seLastStep = 0.0f; g_seActive = false; g_seHave = true; return; }
        const float dp = wrap180(pitch - g_sePrev);
        g_sePrev = pitch;
        const float old = g_seShown;
        const bool stick = akvr_gamepad_right_stick_ms() < 250;   // the player is turning the camera
        if (fabsf(dp) > 25.0f || !g_swingEase) { g_seShown = pitch; g_seActive = false; g_seVel = 0.0f; }   // a cut / off
        else if (g_seActive && stick)
        {   // hand over to the player quickly but not in one frame
            g_seShown += wrap180(pitch - g_seShown) * 0.5f;
            g_seVel = 0.0f;
            if (fabsf(wrap180(pitch - g_seShown)) < 0.1f) { g_seShown = pitch; g_seActive = false; }
        }
        else if (!g_seActive && fabsf(dp) > 1.0f && !stick)
        {
            g_seActive = true;
            InterlockedIncrement(&g_smoothEvents);
            g_seVel = g_seLastStep;                            // carry on at the speed already shown
        }
        else if (!g_seActive)
            g_seShown = pitch;
        if (g_seActive && !stick)
        {
            const float d = wrap180(pitch - g_seShown);
            const float vt = fmaxf(-1.3f, fminf(1.3f, 0.25f * d));
            g_seVel += fmaxf(-0.15f, fminf(0.15f, vt - g_seVel));
            g_seShown += g_seVel;
            if (fabsf(wrap180(pitch - g_seShown)) < 0.05f && fabsf(dp) <= 1.0f && fabsf(g_seVel) < 0.2f)
            { g_seShown = pitch; g_seActive = false; g_seVel = 0.0f; }
        }
        g_seLastStep = fabsf(dp) > 25.0f ? 0.0f : wrap180(g_seShown - old);
        const float corr = wrap180(g_seShown - pitch);
        if (corr != 0.0f)
        {
            *(int32_t*)(cam + OFF_PITCH) += (int32_t)(corr / ROT2DEG);
            g_tiltApplied = corr;
        }
    }
    // AIMHEAD 2026-10-03 â€” JJ: "the Batmobile's target reticle for the weapon previously was locked to your face. So that
    // you could use your head for aiming ... it's now locked." CAMRESTORE gave the game its own rotation back after every
    // frame, and the Batmobile's weapon aims along the rotation the game reads back - so the head no longer aimed. The
    // rotation now goes back WITH the head (as before CAMRESTORE); position, FOV and the smoothing still go back to the
    // game's own. The double head at get in / out is handled where it happens instead: on the frame the game copies the
    // drawn camera (its own rotation jumps by exactly the last frame's head offset, within 0.2 deg) that copy is taken off
    // again, easing out over 1.2 s as the game's move takes over. Replayed on the two pre-CAMRESTORE F2 traces: all 15
    // copies found, the shown jump 5-12 deg -> under 1 deg, no other frames touched.
    // AIMHEAD2 2026-10-03 â€” JJ: "the camera pop when exiting the Batmobile is back. It's most noticeable when looking
    // down at the vehicle." F2 23:07 (before CAMRESTORE) at 53.71 s: the game copied the head's yaw exactly (-3.25) but
    // its pitch only in part (-7.29 of -9.85: its own move started in the same frame), so the both-axes test missed it
    // and the shown view jumped 7 deg. Looking far down a clamped pitch copy would miss it the same way. Now a copy is
    // also (b) one axis exact while the other moves toward its head offset (no further than it + 3 deg), or (c) no head
    // yaw and the pitch jumps toward the head pitch, no further than it - both only from a still camera. The whole
    // one-frame jump comes off (not the head offset), and a new copy adds to what is still easing out. Replayed on seven
    // F2 traces (driving, stick turns, menus): the 15 known copies + the 53.71 s one, nothing else.
    bool  g_aimHead = true;
    // HEADSTEER (2026-11-27, JJ: grapple reticle should glide along a surface with the head like Arkham City, whose LOOKSTEER feeds the
    // head look into the game's aim so the GAME's own pick follows it). Test switch: keep the head in the rotation the game reads back
    // on foot too (as AIMHEAD does while the left trigger is held). First question (fake headset): does the game's own rotation stay
    // put with a held head turn, or feed back (drift / spin, City's FEEDS bug)? AKN command `headsteer 0|1`; AKN logs the game's own
    // yaw / pitch each second (akvr_game_rot).
    volatile LONG g_headSteer = 0;
    float g_cfPrevBase[2] = {}, g_cfPrevHead[2] = {}, g_cfPrevStep[2] = { 9.0f, 9.0f }, g_cfC0[2] = {};
    bool  g_cfHave = false;
    float sgnf(float a) { return a > 0.0f ? 1.0f : -1.0f; }
    bool copy_seen(const float dB[2], const float hp[2], bool still)
    {
        if (fmaxf(fabsf(hp[0]), fabsf(hp[1])) > 0.5f && fabsf(dB[0] - hp[0]) < 0.2f && fabsf(dB[1] - hp[1]) < 0.2f)
            return true;                                                     // (a) both axes exact
        if (!still) return false;
        for (int a = 0; a < 2; ++a)
        {   // (b) one axis exact, the other toward its head offset
            const int o = 1 - a;
            if (fabsf(hp[a]) > 0.5f && fabsf(dB[a] - hp[a]) < 0.2f)
            {
                if (fabsf(hp[o]) < 0.5f && fabsf(dB[o]) < 3.0f) return true;
                if (fabsf(hp[o]) >= 0.5f && sgnf(dB[o]) == sgnf(hp[o]) && fabsf(dB[o]) <= fabsf(hp[o]) + 3.0f) return true;
            }
        }
        return fabsf(hp[0]) < 0.5f && fabsf(dB[0]) < 0.2f && fabsf(hp[1]) > 1.5f && fabsf(dB[1]) >= 1.5f &&
               sgnf(dB[1]) == sgnf(hp[1]) && fabsf(dB[1]) <= fabsf(hp[1]) + 0.2f;   // (c) straight down / up
    }
    // COPYHOLD 2026-10-03 â€” JJ with AIMHEAD2: the get-out pop is "not as bad but still there". F2 00:46: every copy was
    // caught (11 in 50 s), but the 1.2 s ease-out assumed the game's own move replaces the copied angle. Getting out
    // looking down at the car it KEEPS it (64.66 s: base pitch held at -62 for 4 s), so the doubled head slid back in,
    // 6-7 deg over 1.2 s. The correction now fades only while the game moves its camera by itself (stick idle):
    // x exp(-moved / 15 deg) per finalize, so a kept copy stays corrected and a swing to the game's own target (91.2 s:
    // -68 -> -22 deg) takes it away (11.8 -> 0.5 deg). The player's stick turns keep it (the copy stays in the game's
    // state); a cut (> 25 deg in one finalize) clears it.
    void copy_fix(uintptr_t cam)
    {
        g_copyApplied[0] = g_copyApplied[1] = 0.0f;
        if (!g_bYaw || !g_bPitch || !g_dYaw || !g_dPitch) return;
        const float base[2] = { (float)(*g_bYaw) * ROT2DEG, (float)(*g_bPitch) * ROT2DEG };    // the game's own, this finalize
        const float head[2] = { wrap180((float)(*g_dYaw) * ROT2DEG), wrap180((float)(*g_dPitch) * ROT2DEG) };   // added now
        if (g_cfHave)
        {
            const float dB[2] = { wrap180(base[0] - g_cfPrevBase[0]), wrap180(base[1] - g_cfPrevBase[1]) };
            const bool stick = akvr_gamepad_right_stick_ms() < 250;   // the player is turning the camera
            const bool still = fmaxf(fabsf(g_cfPrevStep[0]), fabsf(g_cfPrevStep[1])) < 0.3f && !stick;
            // AIMTRIGGER: a copy of the head is only possible when the game last read the head back
            static const float kNoHead[2] = { 0.0f, 0.0f };
            if ((g_aimHead || g_rbBattle) && copy_seen(dB, g_rbHead ? g_cfPrevHead : kNoHead, still))
            {   // the game started from the drawn camera: take the jump off again (on top of what is still held)
                g_cfC0[0] -= dB[0];
                g_cfC0[1] -= dB[1];
                InterlockedIncrement(&g_smoothEvents);
            }
            else if (fmaxf(fabsf(dB[0]), fabsf(dB[1])) > 25.0f) { g_cfC0[0] = g_cfC0[1] = 0.0f; }   // a cut
            else if (!stick)
            {
                const float f = expf(-(fabsf(dB[0]) + fabsf(dB[1])) / 15.0f);
                g_cfC0[0] *= f; g_cfC0[1] *= f;
            }
            if (fabsf(g_cfC0[0]) < 0.01f && fabsf(g_cfC0[1]) < 0.01f) g_cfC0[0] = g_cfC0[1] = 0.0f;
            g_cfPrevStep[0] = dB[0]; g_cfPrevStep[1] = dB[1];
        }
        g_cfPrevBase[0] = base[0]; g_cfPrevBase[1] = base[1];
        g_cfPrevHead[0] = head[0]; g_cfPrevHead[1] = head[1];
        g_cfHave = true;
        if (!g_aimHead && !g_rbBattle) { g_cfC0[0] = g_cfC0[1] = 0.0f; return; }
        if (g_cfC0[0] == 0.0f && g_cfC0[1] == 0.0f) return;
        const float c[2] = { g_cfC0[0], g_cfC0[1] };
        *(int32_t*)(cam + OFF_YAW)   += (int32_t)(c[0] / ROT2DEG);
        *(int32_t*)(cam + OFF_PITCH) += (int32_t)(c[1] / ROT2DEG);
        g_copyApplied[0] = c[0]; g_copyApplied[1] = c[1];
    }
    // DIVEFIX 2026-10-05 â€” a player: "when diving camera sometimes spazzes out, not all the time" (video: the view
    // flips during a dive from a high tower). The head was composed onto the game's OWN pitch (akvr_head_update, one
    // frame earlier) and handed over as Euler deltas, but the stub adds them to the game's pitch PLUS SWINGEASE's lag
    // (up to ~26 deg in a dive) and the copy fix. Once the game's dive tilt (its limit is -71.4) plus a head looking
    // down passes straight down, the deltas are the flipped Euler form (yaw and roll +180), so the eased lag was then
    // added the wrong way round. Replay (tools/divesim.py, game -8 -> -71.4 in 0.35 s, head 25 deg down): a 78 deg
    // one-frame jump; with the head also turned 15-30 deg the view sat 60-70 deg off for the whole ease. Now, in the
    // rigid mode (pitchunlink 2), the stub's callback composes the head again onto the camera it is about to show
    // (the game's fresh angle + the copy fix + the ease), every finalize, and writes that rotation. Replay: worst step
    // 1.5 deg (the ease itself), 0 deg off. The head pose comes from the last akvr_head_update (seqlock).
    volatile LONG g_exSeq = 0;       // odd while akvr_head_update is writing the head below
    float g_exHead[3] = {};          // head yaw / pitch / roll as composed (radians, g_htYaw.. signs)
    int32_t g_exRoomSync = 0;        // roomscale heading sync total matching g_exHead[0]
    std::atomic<int32_t> g_roomSyncTotal{0}, g_roomSyncApplied{0};
    float g_exQ[4] = {};             // the headset orientation they came from (HUDSTEADY ring)
    float g_exLean[3] = {};          // same pose's forward/right/up lean, in world units
    uint64_t g_scriptFc = ~0ull;     // a script replaced this finalize's base camera
    volatile bool g_exOn = false;    // rigid mode with the head live
    // FIRSTPERSON 2026-10-11 (JJ: "Add a first person mode like Arkham City and put it at the top of the overlay,
    // double-clicking the gamepad sticks should toggle it"). Batman City's method (batman_city/BATMAN_CITY_PLAN.md
    // FIRSTPERSON + HEADCAM, memory batman-city-first-person): the camera at Batman's head bone, the head's offset from a
    // steady body point smoothed (a head bone bobs - MELE VR / playbook CAM-013), a little in front of the face so the cowl
    // stays behind the lens. Applied in smooth_cb on the game's fresh camera position, so the game's own HUD projection,
    // culling and rain follow it; CAMRESTORE hands the game its own camera back (g_smoothApplied).
    // Static RE (akvr_native/re/ak.py on BatmanAK.exe Steam 54,632,960 bytes; akvr_native/NOTES.md FIRSTPERSON):
    //   ULocalPlayer +0x5C = PlayerController (CalcSceneView 0x9F6220 tests it first; AKN exports the player);
    //   PlayerController vtable +0xA58 = GetViewTarget (execGetViewTarget 0xB41EA0) - Batman on foot, the Batmobile, a
    //   cutscene camera; USkeletalMeshComponent::GetBoneLocation 0x959020 (this, FVector* out, FName by value, space
    //   0 = world; zero vector when the bone is missing; via execGetBoneLocation 0x95CBC0); component LocalToWorld at
    //   +0xB0 (translation row +0xE0 = the steady body point); FName(const TCHAR*, number) 0xF38AE0; "Bip01_Head" is a
    //   bone name the game uses (0x412BB0); the only skeletal-mesh vtables are 0x1BDCBA0 and 0x1BDD310 (a scan of every
    //   vtable sharing its 68 own slots - script subclasses reuse the native vtable).
    bool  g_fpOn = false, g_fpHeadOn = true;
    std::atomic<bool> g_fpRemoveLocomotionBob{true};
    akvr::body::LocomotionBob g_fpLocomotionBob;
    struct KickApproachSample { uintptr_t pawn, mesh; ULONGLONG tick; float offset[3]; };
    akvr::AtomicSnapshot<KickApproachSample> g_fpKickApproach;
    akvr::body::KickApproachEye g_fpKickApproachEye;
    akvr::body::KickLandingEye g_fpKickLandingEye;
    akvr::body::KickHeadRecovery g_fpKickHeadRecovery;
    ULONGLONG g_fpKickHeadingUntil = 0;
    float g_fpKickClearanceWeight = 0.f;
    akvr::body::LandingEyeBlend g_fpLandingEye;
    uintptr_t g_fpLandingEyePawn = 0, g_fpLandingEyeMesh = 0;
    uint64_t g_fpLandingEyeTracking = 0;
    akvr::body::CrouchOffsetBlender g_fpCrouchBlend;
    float g_fpLowPoseYaw = 0.0f;
    bool g_fpLowPoseYawValid = false;
    struct FpTraversal { uintptr_t pawn; ULONGLONG tick; int flags; };
    akvr::AtomicSnapshot<FpTraversal> g_fpTraversal;
    constexpr int kFpManualLadder = 256; // akvr_fp_traversal_observe_v2
    constexpr int kFpHardLanding = 512; // RoomscaleScript.ObserveTraversal
    constexpr int kFpGrappleArrival = 1024;
    constexpr int kFpGrappleMantle = 4096;
    constexpr int kFpCombatHead = 8192;
    struct FpLadderEye {
        uintptr_t pawn, mesh;
        uint64_t tracking;
        float centerOffset[3], eyeOffset[3];
        bool valid;
    };
    FpLadderEye g_fpLadderEye{};

    bool read_fp_manual_ladder(uintptr_t pawn, ULONGLONG now)
    {
        FpTraversal sample{};
        return pawn && g_fpTraversal.read(sample) && sample.pawn == pawn && sample.tick &&
            now >= sample.tick && now - sample.tick < 200 && (sample.flags & kFpManualLadder);
    }
    struct FpGestureView { uintptr_t pawn; ULONGLONG tick; };
    struct FpGrabCamera { uintptr_t pawn; ULONGLONG tick; int mode; };
    struct FpCombatCrouch { uintptr_t pawn; ULONGLONG tick; float dropCm; };
    akvr::AtomicSnapshot<FpGestureView> g_fpGestureView;
    akvr::AtomicSnapshot<FpGestureView> g_fpRedirectLanding;
    akvr::AtomicSnapshot<FpGrabCamera> g_fpGrabCamera;
    akvr::AtomicSnapshot<FpCombatCrouch> g_fpCombatCrouch;
    float g_fpCombatCrouchCm = 0.0f;

    bool read_fp_gesture_view(uintptr_t pawn, ULONGLONG now)
    {
        FpGestureView gesture{};
        return pawn && g_fpGestureView.read(gesture) && gesture.pawn == pawn &&
            gesture.tick && now >= gesture.tick && now - gesture.tick <= 150;
    }
    int read_fp_grab_camera_mode(uintptr_t pawn, ULONGLONG now)
    {
        FpGrabCamera grab{};
        if (!pawn || !g_fpGrabCamera.read(grab) || grab.pawn != pawn ||
            !grab.tick || now < grab.tick || now - grab.tick > 200)
            return 0;
        return grab.mode;
    }
    float g_fpGrabCameraWeight = 0.0f;
    float g_fpFloorAmbushWeight = 0.0f;
    struct FpRedirectHeading { uintptr_t pawn; ULONGLONG tick; float degrees; };
    akvr::AtomicSnapshot<FpRedirectHeading> g_fpRedirectHeading;

    bool read_fp_redirect_heading(uintptr_t pawn, FpRedirectHeading& heading)
    {
        const auto now = GetTickCount64();
        return pawn && g_fpRedirectHeading.read(heading) && heading.pawn == pawn &&
            heading.tick && now >= heading.tick && now - heading.tick < 150;
    }
    uintptr_t g_fpGesturePawn = 0, g_fpGestureMesh = 0;
    float g_fpGestureOffset[3] = {};
    float g_fpGestureYaw = 0.0f;
    bool g_fpGestureHasOffset = false;
    float g_fpGestureWeight = 0.0f;
    struct TorsoAnchor { uintptr_t mesh, pawn; ULONGLONG tick; float offset[3]; };
    akvr::AtomicSnapshot<TorsoAnchor> g_fpTorsoAnchor;
    struct GrappleBodyAnchor {
        uintptr_t mesh, pawn;
        ULONGLONG tick;
        late_camera::Vec offset;
        int32_t yaw;
    };
    akvr::AtomicSnapshot<GrappleBodyAnchor> g_grappleBodyAnchor;

    bool read_grapple_body_anchor(GrappleBodyAnchor& anchor) {
        return g_grappleBodyAnchor.read(anchor) && anchor.tick && GetTickCount64() - anchor.tick < 100 &&
            akvr_fp_active() && !akvr_xr_screen_frozen() && !akvr_xr_pause_live() &&
            !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected();
    }
    struct TorsoLean { uint64_t tick, tracking; float world[3]; };
    akvr::AtomicSnapshot<TorsoLean> g_fpTorsoLean;
    uintptr_t g_fpBobMesh = 0, g_fpBobPawn = 0, g_fpBobController = 0;
    uintptr_t g_fpBobPawnClass = 0, g_fpBobControllerClass = 0;
    bool g_fpHasTraversalFlags = false;
    bool g_fpBobVerified = false, g_fpBobHeadOn = true;
    std::atomic<float> g_fpSideCm{0.0f};
    float g_fpFwdCm = 25.0f, g_fpUpCm = 0.0f, g_fpSmoothS = 0.08f;
    float g_fpCrouchFwdCm = 0.0f, g_fpCrouchUpCm = 0.0f;
    float g_fpCrouchTorsoUpright = 0.70f, g_fpCrouchTorsoLiftCm = 4.0f;
    std::atomic<bool> g_fpActive{false};
    std::atomic<ULONGLONG> g_fpActiveAt{0};
    std::atomic<bool> g_fpGrappling{false};
    std::atomic<ULONGLONG> g_fpGlideLevelAt{0};
    bool fp_glide_level() {
        const auto tick = g_fpGlideLevelAt.load();
        return tick && GetTickCount64() - tick < 100 && akvr_fp_active();
    }
    struct GrappleArmView { uintptr_t pawn; ULONGLONG tick; int phase; };
    akvr::AtomicSnapshot<GrappleArmView> g_grappleArmView;
    struct GrappleAccepted { uintptr_t pawn; ULONGLONG tick; uint32_t shot; bool rail; };
    akvr::AtomicSnapshot<GrappleAccepted> g_grappleAccepted;
    struct GrappleEye {
        uintptr_t pawn = 0;
        ULONGLONG grappleAt = 0, releaseAt = 0;
        late_camera::GrappleTraversal sequence;
        bool railExitPending = false, mantle = false;
        bool sourceRail = false, standingValid = false;
        uint64_t tracking = 0, railBlendAt = 0;
        late_camera::Vec standingOffset{}, railDestination{};
        float standingYaw = 0.f;
        bool sampled = false, boostedGlide = false;
        float offset[3]{};
        bool lowEyeActive = false, yawValid = false;
        float lowEyeZ = 0.f;
        int32_t yaw = 0;
        ULONGLONG lowEyeReleaseAt = 0;
    } g_grappleEye;
    // CHALLENGEFP: pre-fight combat challenges stay 3rd-person with head visible, then smoothly
    // glide into 1st-person (hiding head + engaging IK) when fighting begins.
    std::atomic<int> g_fpChallengeDefer{0};
    std::atomic<ULONGLONG> g_fpChallengeDeferTick{0};
    // Optional third-person camera for Dual / Batmobile Team Takedowns (default false = first-person).
    std::atomic<bool> g_dualTakedownThirdPerson{false};
    std::atomic<int> g_fpTakedownDefer{0};
    std::atomic<ULONGLONG> g_fpTakedownDeferTick{0};
    std::atomic<bool> g_fpHeadHideAllowed{true};
    std::atomic<bool> g_worldResetRequested{false};
    float g_fpBlend = 1.0f;
    bool g_fpBlendActive = false;
    LARGE_INTEGER g_fpBlendLast{};
    bool fp_challenge_deferred()
    {
        if (g_fpChallengeDefer.load(std::memory_order_acquire) == 0) return false;
        const ULONGLONG tick = g_fpChallengeDeferTick.load(std::memory_order_acquire);
        const ULONGLONG now = GetTickCount64();
        return tick != 0 && now >= tick && (now - tick) < 500;
    }
    bool fp_takedown_deferred()
    {
        if (g_fpTakedownDefer.load(std::memory_order_acquire) == 0) return false;
        const ULONGLONG tick = g_fpTakedownDeferTick.load(std::memory_order_acquire);
        const ULONGLONG now = GetTickCount64();
        return tick != 0 && now >= tick && (now - tick) < 500;
    }
    // GADGETFP: the aim read-back ends first-person gameplay only when Batman is not on foot in first person.
    bool aim_blocks_fp() { return g_rbHead && !(g_fpAimOnFoot.load() && g_fpActive.load()); }
    std::atomic<ULONGLONG> g_fpLevelAt{0};
    struct FpWheelView {
        uintptr_t camera, controller, pawn;
        uint64_t tick;
        int32_t yaw;
        float eye[3];
    };
    akvr::AtomicSnapshot<FpWheelView> g_lastFpWheelView;
    FpWheelView g_heldFpWheelView{}; // Present thread
    std::atomic<bool> g_fpWheelHeld{false};
    struct FpViewYawSample { uint64_t tick; int32_t yaw, appliedSync; };
    akvr::AtomicSnapshot<FpViewYawSample> g_fpViewYaw;
    late_camera::ViewYaw g_fpYawAccumulator;
    late_camera::GrappleHeading g_grappleHeading;
    uintptr_t g_grappleHeadingPawn = 0;
    late_camera::Vec g_grappleCameraOffset{};
    bool g_grappleCameraOffsetValid = false;
    late_camera::Vec g_grappleTorsoOffset{};
    uintptr_t g_grappleTorsoMesh = 0;
    std::atomic<ULONGLONG> g_grappleHeadingAt{0};
    struct GrappleRailExit { uintptr_t pawn, controller; ULONGLONG tick; };
    akvr::AtomicSnapshot<GrappleRailExit> g_grappleRailExit;
    bool fp_grapple_heading_live() {
        const auto tick = g_grappleHeadingAt.load();
        return tick && GetTickCount64() - tick < 100;
    }
    uintptr_t g_fpYawPawn = 0, g_fpYawMesh = 0, g_fpYawCamera = 0;

    bool read_fp_view_yaw(int32_t& yaw)
    {
        FpViewYawSample sample{};
        if (!g_fpViewYaw.read(sample) || !sample.tick || GetTickCount64() - sample.tick >= 100) return false;
        yaw = sample.yaw;
        return true;
    }

    int32_t camera_view_yaw_at(int32_t syncTotal)
    {
        FpViewYawSample sample{};
        if (!g_fpViewYaw.read(sample) || !sample.tick || GetTickCount64() - sample.tick >= 100) return *g_bYaw;
        return static_cast<int32_t>(static_cast<uint32_t>(sample.yaw) +
            static_cast<uint32_t>(syncTotal) - static_cast<uint32_t>(sample.appliedSync));
    }

    int32_t camera_view_yaw()
    {
        return camera_view_yaw_at(g_roomSyncTotal.load(std::memory_order_acquire));
    }

    void clear_fp_view_yaw()
    {
        g_roomSyncApplied.store(g_roomSyncTotal.load(std::memory_order_acquire), std::memory_order_release);
        if (!g_fpYawPawn) return;
        g_fpYawPawn = 0;
        g_fpViewYaw.publish({});
    }
    char  g_fpWhy[192] = "off";
    LONG  g_fpFrames = 0, g_fpMisses = 0, g_fpScans = 0;
    bool  g_fpTried = false, g_fpReady = false;
    uintptr_t g_fpExe = 0;
    using FpBoneFn = float* (__fastcall*)(void*, float*, uint64_t, int);
    using FpNameFn = void* (__fastcall*)(uint64_t*, const wchar_t*, int);
    using FpVtFn   = void* (__fastcall*)(void*);
    using FpLpFn   = void* (*)();
    FpBoneFn p_fpBone = nullptr; FpLpFn p_fpLp = nullptr;
    uint64_t g_fpHead = 0;
    uintptr_t g_fpTarget = 0, g_fpMesh = 0; int g_fpMeshOff = -1; ULONGLONG g_fpScanAt = 0;
    uintptr_t g_fpActor = 0;   // FPFIX: the actor holding the skeleton (the view target or the controller's pawn)
    uintptr_t g_fpMeshVt = 0;  // FPFIX2: the found skeleton's vtable (per-frame check without naming it again)
    float g_fpOff[3] = {}; bool g_fpOffOk = false; LARGE_INTEGER g_fpLast{};
    // LEANBACK 2026-10-27 (JJ, reported in Origins for every Arkham mod: "When in first person mode and I move my physical head back my
    // virtual camera is moving through Batman's head"): the stub adds the headset's lean (g_dPos, akvr_head_update) on top of the eye point
    // g_fpFwdCm in front of his face, so leaning back that far put the lens inside his head. The final camera may come no nearer than
    // this (at most the forward push) to his head point along the level look; sideways / up / down stay free (batman_origins
    // first_person.cpp clamp_eye, same rule).
    float g_fpLeanMinCm = 15.0f;
    LONG  g_fpLeanClamps = 0;
    void  fp_lean_clamp(float* P);   // below g_curEye

    bool fp_rd(uintptr_t a, uintptr_t& v)
    {
        __try { v = *(volatile uintptr_t*)a; return true; }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    }
    bool fp_in_exe(uintptr_t a) { return a >= g_fpExe && a < g_fpExe + 0x4000000; }
    // FPFIX2 2026-10-11: the object's own class, from the engine: UObject::GetFullName 0xF3E160 (this, FString* out) -> "Class
    // Outer.Name" (execPathName 0xF90590 calls it; GetPathName 0xF38C00 takes a StopOuter too). FString = { wchar_t* data,
    // int num, int max }. The string is left to the game's allocator (a few per search). FPFIX (slot 0 = 0xE2E600) was WRONG:
    // that is UObject's shared destructor, every object matched (fp_probe.txt 17:11) - removed.
    struct FpStr { wchar_t* d; int n, m; };
    using FpFullFn = FpStr* (__fastcall*)(void*, FpStr*);
    bool fp_fullname(uintptr_t obj, char* out, int cap)
    {
        out[0] = 0;
        uintptr_t vt = 0;
        if (obj < 0x10000 || obj > 0x7FFFFFFFFFFFULL || (obj & 3) || !fp_rd(obj, vt) || !fp_in_exe(vt)) return false;
        FpStr s{};
        __try
        {
            FpStr* r = ((FpFullFn)(g_fpExe + 0xF3E160))((void*)obj, &s);
            if (!r || !r->d || r->n <= 0 || r->n > 4096) return false;
            int i = 0; for (; i < cap - 1 && i < r->n - 1 && r->d[i]; ++i) out[i] = (char)(r->d[i] < 128 ? r->d[i] : '?');
            out[i] = 0;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { out[0] = 0; return false; }
        return out[0] != 0;
    }
    bool fp_class_is(const char* full, const char* cls)   // the first word (the class) ends with cls
    {
        const char* sp = strchr(full, ' '); const size_t n = sp ? (size_t)(sp - full) : strlen(full), m = strlen(cls);
        return n >= m && _strnicmp(full + n - m, cls, m) == 0;
    }
    bool fp_is_skel(uintptr_t q)
    {
        uintptr_t vt = 0;
        if (q < 0x10000 || q > 0x7FFFFFFFFFFFULL || (q & 3) || !fp_rd(q, vt)) return false;
        if (vt == g_fpExe + 0x1BDCBA0 || vt == g_fpExe + 0x1BDD310) return true;
        char nm[160];   // FPFIX2: any class named ...SkeletalMeshComponent (Rocksteady's own native subclasses too)
        return fp_in_exe(vt) && fp_fullname(q, nm, sizeof(nm)) && fp_class_is(nm, "SkeletalMeshComponent");
    }
    bool fp_bone_named(uintptr_t mesh, uint64_t name, float out[3])
    {
        __try { out[0] = out[1] = out[2] = 0.0f; p_fpBone((void*)mesh, out, name, 0); }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
        return (out[0] != 0.0f || out[1] != 0.0f || out[2] != 0.0f) && out[0] == out[0] && fabsf(out[0]) < 1e7f && fabsf(out[1]) < 1e7f && fabsf(out[2]) < 1e7f;
    }
    // FPFIX: head bone candidates (Batman City's skeleton uses Bip01_Head; Arkham Knight's is not confirmed) - the first one
    // that the found skeleton has becomes g_fpHead
    const wchar_t* const kFpHeadNames[] = { L"Bip01_Head", L"Bip01-Head", L"Head", L"head", L"b_Head", L"Bip01_Neck", L"Neck" };
    constexpr int kFpHeadN = (int)(sizeof(kFpHeadNames) / sizeof(kFpHeadNames[0]));
    uint64_t g_fpHeads[kFpHeadN] = {}, g_fpPelvisName = 0;
    int g_fpHeadIdx = 0;
    bool fp_bone(uintptr_t mesh, float out[3]) { return fp_bone_named(mesh, g_fpHead, out); }
    bool fp_origin(uintptr_t mesh, float o[3])
    {
        __try { const float* m = (const float*)(mesh + 0xE0); o[0] = m[0]; o[1] = m[1]; o[2] = m[2]; }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
        return o[0] == o[0] && fabsf(o[0]) < 1e7f && fabsf(o[1]) < 1e7f && fabsf(o[2]) < 1e7f;
    }
    void* fp_call_vt(uintptr_t pc, uintptr_t vt)
    {
        __try { const uintptr_t fn = *(uintptr_t*)(vt + 0xA58); if (!fp_in_exe(fn)) return nullptr; return ((FpVtFn)fn)((void*)pc); }
        __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
    }
    bool fp_make_name()
    {
        for (int i = 0; i < kFpHeadN; ++i)
        {
            __try { ((FpNameFn)(g_fpExe + 0xF38AE0))(&g_fpHeads[i], kFpHeadNames[i], 0); }
            __except (EXCEPTION_EXECUTE_HANDLER) { g_fpHeads[i] = 0; }
        }
        __try { ((FpNameFn)(g_fpExe + 0xF38AE0))(&g_fpPelvisName, L"Bip01_Pelvis", 0); }
        __except (EXCEPTION_EXECUTE_HANDLER) { g_fpPelvisName = 0; }
        g_fpHead = g_fpHeads[0];
        return g_fpHead != 0;
    }
    // FPFIX: a skeleton's head under any candidate name; sets g_fpHead / g_fpHeadIdx on a hit
    bool fp_find_head(uintptr_t mesh, float head[3])
    {
        for (int i = 0; i < kFpHeadN; ++i)
            if (g_fpHeads[i] && fp_bone_named(mesh, g_fpHeads[i], head)) { g_fpHead = g_fpHeads[i]; g_fpHeadIdx = i; return true; }
        return false;
    }
    // FPFIX: the pawn the player controls = the object a PlayerController field points at that points back at the
    // controller (Pawn.Controller), as Batman City finds it (pawn + 0x1CC == controller there)
    int g_fpPawnOff = -1;   // FPTRAIN: where in the controller the pawn pointer was found
    uintptr_t fp_pawn_of(uintptr_t pc)
    {
        for (int off = 0x40; off < 0x1000; off += 4)   // FPFIX2: 4-byte steps - objects are packed to 4 bytes (ULocalPlayer +0x5C)
        {
            uintptr_t p = 0, vt = 0;
            if (!fp_rd(pc + off, p) || p < 0x10000 || p > 0x7FFFFFFFFFFFULL || (p & 3) || p == pc) continue;
            if (!fp_rd(p, vt) || !fp_in_exe(vt)) continue;
            char nm[160];
            if (!fp_fullname(p, nm, sizeof(nm)) || !strstr(nm, "Pawn")) continue;   // only pawns (by class name)
            for (int o2 = 0x40; o2 < 0x1000; o2 += 4) { uintptr_t b = 0; if (fp_rd(p + o2, b) && b == pc) { g_fpPawnOff = off; return p; } }
        }
        return 0;
    }
    uintptr_t g_fpPc = 0;   // the PlayerController of the last view-target lookup
    // FPFIX: one report per new actor - what it holds (pointer fields with the game's vtables, skeleton candidates, bones)
    void fp_report(uintptr_t actor, const char* what)
    {
        static uintptr_t s_done[8] = {}; static int s_n = 0;
        for (int i = 0; i < s_n; ++i) if (s_done[i] == actor) return;
        if (s_n < 8) s_done[s_n++] = actor; else return;
        wchar_t p[MAX_PATH]; GetModuleFileNameW(nullptr, p, MAX_PATH);
        if (wchar_t* sl = wcsrchr(p, L'\\')) { sl[1] = 0; wcscat_s(p, L"akvr_captures\\fp_probe.txt"); } else return;
        FILE* f = nullptr; _wfopen_s(&f, p, L"a"); if (!f) return;
        char nm[200]; fp_fullname(actor, nm, sizeof(nm));
        fprintf(f, "--- %s %llX: %s\n", what, (unsigned long long)actor, nm);
        int shown = 0;
        for (int off = 0x40; off < 0x2000 && shown < 120; off += 4)
        {
            uintptr_t q = 0, qv = 0;
            if (!fp_rd(actor + off, q) || q < 0x10000 || q > 0x7FFFFFFFFFFFULL || (q & 3) || !fp_rd(q, qv) || !fp_in_exe(qv)) continue;
            if (!fp_fullname(q, nm, sizeof(nm))) continue;
            fprintf(f, "  +0x%X %llX %s", off, (unsigned long long)q, nm);
            if (fp_class_is(nm, "SkeletalMeshComponent"))
            {
                float o[3] = {}; fp_origin(q, o);
                fprintf(f, " | origin %.0f %.0f %.0f |", o[0], o[1], o[2]);
                for (int i = 0; i < kFpHeadN; ++i) { float h[3]; const bool ok = g_fpHeads[i] && fp_bone_named(q, g_fpHeads[i], h); fprintf(f, " %ls %s", kFpHeadNames[i], ok ? "FOUND" : "-"); }
            }
            fprintf(f, "\n"); ++shown;
        }
        fclose(f);
    }
    bool fp_init()
    {
        if (g_fpTried) return g_fpReady;
        g_fpTried = true;
        g_fpExe = (uintptr_t)GetModuleHandleW(nullptr);
        static const uint8_t kBone[16] = { 0x48,0x89,0x5C,0x24,0x08,0x48,0x89,0x6C,0x24,0x10,0x48,0x89,0x74,0x24,0x18,0x57 };
        static const uint8_t kName[16] = { 0x40,0x53,0x48,0x83,0xEC,0x30,0x45,0x8B,0xC8,0x45,0x33,0xC0,0x48,0x8B,0xD9,0xC7 };
        uintptr_t v0 = 0, v1 = 0;
        if (!g_fpExe || memcmp((void*)(g_fpExe + 0x959020), kBone, 16) || memcmp((void*)(g_fpExe + 0xF38AE0), kName, 16) ||
            !fp_rd(g_fpExe + 0x1BDCBA0, v0) || !fp_rd(g_fpExe + 0x1BDD310, v1) || v0 != g_fpExe + 0xE2E600 || v1 != g_fpExe + 0xE2E600)
        { strcpy_s(g_fpWhy, "not available: this game version is not the one the mod was built for"); return false; }
        p_fpBone = (FpBoneFn)(g_fpExe + 0x959020);
        if (!fp_make_name()) { strcpy_s(g_fpWhy, "not available: the head bone name was not found"); return false; }
        hud_attachments::set_rig_sampler(&::akvr_camera_sample_arm_bones);
        g_fpReady = true;
        return true;
    }
    uintptr_t fp_view_target()
    {
        if (!p_fpLp) { HMODULE m = GetModuleHandleW(L"XINPUT9_1_0.dll"); if (m) p_fpLp = (FpLpFn)GetProcAddress(m, "akn_local_player"); }
        if (!p_fpLp) { strcpy_s(g_fpWhy, "needs the engine-stereo part of the mod (XINPUT9_1_0.dll)"); return 0; }
        uintptr_t lp = (uintptr_t)p_fpLp(), pc = 0, vt = 0;
        if (!lp || !fp_rd(lp + 0x5C, pc) || !pc || !fp_rd(pc, vt) || !fp_in_exe(vt)) { strcpy_s(g_fpWhy, "waiting for the player"); return 0; }
        g_fpPc = pc;
        return (uintptr_t)fp_call_vt(pc, vt);
    }
    // the eye point for this camera update (world), false = stay third person this frame
    // CHARPOS 2026-10-14 (JJ: the smoke cards "should keep facing my character"): Batman's skeleton lookup, shared by FIRSTPERSON and
    // the particle cards (AKN SPRITEFACE via akvr_character_pos); head = the head bone, org = the skeleton's origin, world units
    bool fp_body(float head[3], float org[3], const float cam[3])
    {
        if (!fp_init()) return false;
        if (akvr_xr_menu_scene() || akvr_xr_main_menu_detected() || akvr_xr_screen_frozen())
        { strcpy_s(g_fpWhy, "menus and screens stay third person"); g_fpOffOk = false; return false; }
        uintptr_t t = fp_view_target();
        FpTraversal traversal{};
        uintptr_t possessed = 0;
        if (t && g_fpTraversal.read(traversal) && (traversal.flags & kFpCombatHead) &&
            GetTickCount64() - traversal.tick < 100 && fp_rd(g_fpPc + 668, possessed) &&
            possessed && possessed == traversal.pawn)
            t = possessed;
        if (!t) { g_fpOffOk = false; return false; }
        const ULONGLONG now = GetTickCount64();
        head[0] = head[1] = head[2] = 0.0f; org[0] = org[1] = org[2] = 0.0f;
        bool have = false;
        uintptr_t curPawn = 0;
        if (g_fpPc && g_fpPawnOff >= 0) fp_rd(g_fpPc + g_fpPawnOff, curPawn);
        // Stay locked to Batman's possessed pawn even when an action/shockwave move
        // (e.g. Dive Bomb blast) temporarily switches GetViewTarget to a camera actor.
        const bool sameActor = (t == g_fpTarget) || (curPawn && curPawn == g_fpActor);
        if (sameActor && g_fpMeshOff >= 0 && g_fpActor)
        {
            uintptr_t q = 0;
            uintptr_t qv = 0;
            have = fp_rd(g_fpActor + g_fpMeshOff, q) && q == g_fpMesh && fp_rd(q, qv) && qv == g_fpMeshVt && fp_bone(q, head) && fp_origin(q, org);
            // FPTRAIN 2026-10-11 (JJ: "as soon as I went into a training module, Batman just left the camera behind"; akn_log
            // 17:20: active the whole time on BatEntry.RPawnPlayerBm_0, no new search - the view target is the controller
            // itself, unchanged): the controller must still drive the skeleton's pawn
            if (have && g_fpActor != t && g_fpPawnOff >= 0 && curPawn != g_fpActor) { have = false; g_fpScanAt = 0; }
        }
        // Keep first-person active through wide action/shockwave camera pull-backs (35 m),
        // while still rejecting a parked/distant body.
        const float kFar = 3500.0f * g_posScale / 100.0f;   // 35 m in world units
        auto nearCam = [&](const float h[3]) { const float dx = h[0] - cam[0], dy = h[1] - cam[1], dz = h[2] - cam[2]; return dx * dx + dy * dy + dz * dz < kFar * kFar; };
        if (have && !nearCam(head)) { have = false; g_fpMeshOff = -1; if (now - g_fpScanAt > 1500) g_fpScanAt = now - 1500; }
        if (!have && (t != g_fpTarget || now - g_fpScanAt > 2000))   // FPFIX2: naming objects costs a little: every 2 s while missing
        {   // which of the followed actor's skeletons has Batman's head (the Batmobile, cutscene cameras: none)
            g_fpTarget = t; g_fpScanAt = now; g_fpMeshOff = -1; g_fpMesh = 0; g_fpActor = 0; g_fpOffOk = false; ++g_fpScans;
            // FPFIX: the followed actor first, then the pawn the controller drives (the view target can be a camera actor)
            const uintptr_t pawn = g_fpPc ? fp_pawn_of(g_fpPc) : 0;
            if (pawn) fp_report(pawn, "controller's pawn");
            const uintptr_t cands[2] = { t, pawn != t ? pawn : 0 };
            for (int c = 0; c < 2 && !have; ++c)
            {
                const uintptr_t a = cands[c];
                if (!a) continue;
                fp_report(a, c == 0 ? "view target" : "controller's pawn");
                for (int off = 0x40; off < 0x2000 && !have; off += 4)
                {
                    uintptr_t q = 0, qv = 0;
                    if (!fp_rd(a + off, q) || !fp_is_skel(q) || !fp_rd(q, qv)) continue;
                    if (!fp_find_head(q, head) || !fp_origin(q, org)) continue;
                    const float dx = head[0] - org[0], dy = head[1] - org[1], dz = head[2] - org[2];
                    if (dx * dx + dy * dy + dz * dz < 400.0f * 400.0f && nearCam(head)) { have = true; g_fpMesh = q; g_fpMeshOff = off; g_fpActor = a; g_fpMeshVt = qv; }
                }
            }
            if (have) snprintf(g_fpWhy, sizeof(g_fpWhy), "on: camera at Batman's head (%ls, actor %llX, skeleton at +0x%X)", kFpHeadNames[g_fpHeadIdx], (unsigned long long)g_fpActor, g_fpMeshOff);
            else snprintf(g_fpWhy, sizeof(g_fpWhy), "third person for now: no head found (Batmobile, cutscene, gadget?) - view target %llX, pawn %llX (akvr_captures\\fp_probe.txt)", (unsigned long long)t, (unsigned long long)pawn);
        }
        if (!have) { ++g_fpMisses; g_fpOffOk = false; return false; }
        return true;
    }
    constexpr uintptr_t kControllerPawn = 668, kPawnLocation = 196, kPawnYaw = 212, kDrivenVehicle = 812;
    bool native_pause_menu_open()
    {
        // RPlayerController.PauseMenuMovie and GFxMoviePlayer.bMovieIsOpen on the supported build.
        constexpr uintptr_t kPauseMenuMovie = 2020, kMovieFlags = 256;
        uintptr_t pawn = 0, movie = 0, flags = 0;
        return g_fpBobVerified && g_fpPc && g_fpActor &&
            fp_rd(g_fpPc + kControllerPawn, pawn) && pawn == g_fpActor &&
            fp_rd(g_fpPc + kPauseMenuMovie, movie) && movie &&
            fp_rd(movie + kMovieFlags, flags) && (flags & 2);
    }
    bool fp_gadget_wheel_open(const FpWheelView& view)
    {
        // Steam layout from BmSDK: RPlayerController.RadialGadgetSelect and
        // RGFxMovieRadialGadgetSelect.bWheelOpen. GameInfo ticks stop while the wheel is open.
        constexpr uintptr_t kRadialGadgetSelect = 1948, kWheelFlags = 696, kObjectClass = 68;
        uintptr_t pawn = 0, movie = 0, movieClass = 0;
        if (!fp_rd(view.controller + kControllerPawn, pawn) || pawn != view.pawn ||
            !fp_rd(view.controller + kRadialGadgetSelect, movie) || !movie ||
            !fp_rd(movie + kObjectClass, movieClass) || !movieClass) return false;
        static uintptr_t verifiedClass = 0;
        if (!verifiedClass || movieClass != verifiedClass) {
            char name[160];
            if (!fp_fullname(movie, name, sizeof(name)) ||
                !fp_class_is(name, "RGFxMovieRadialGadgetSelect")) return false;
            verifiedClass = movieClass;
        }
        __try { return (*reinterpret_cast<const uint32_t*>(movie + kWheelFlags) & 1) != 0; }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    }

    void refresh_fp_wheel_view()
    {
        const uintptr_t camera = cam_base();
        const auto now = GetTickCount64();
        const bool eligible = g_fpOn && camera && akvr_xr_head_tracking_generation() &&
            !akvr_xr_screen_mode() && !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected() &&
            !akvr_gamepad_menu();
        FpWheelView view{};
        if (eligible) {
            if (g_heldFpWheelView.camera == camera) view = g_heldFpWheelView;
            else if (!g_lastFpWheelView.read(view) || view.camera != camera || !view.tick ||
                now < view.tick || now - view.tick > 250) view = {};
            if (view.camera && !akvr_gameplay_gadget_wheel_input() && !fp_gadget_wheel_open(view)) view = {};
        }
        g_heldFpWheelView = view;
        g_fpWheelHeld.store(view.camera != 0);
    }
    // GADGETMOVE 2026-11-19 (gadget capture: first person dropped and the head showed only during these special moves):
    // the Batclaw shot and its miss, and placing Explosive Gel. They keep the on-foot view. Looked up once per move.
    bool fp_gadget_move(uintptr_t move)
    {
        static uintptr_t s_move = 0;
        static bool s_gadget = false;
        if (move == s_move) return s_gadget;
        s_move = move;
        char name[160];
        s_gadget = fp_fullname(move, name, sizeof(name)) &&
            (fp_class_is(name, "RSpecialMoveInstance_FireBatClaw") || fp_class_is(name, "RSpecialMoveInstance_HarpoonFail") ||
             fp_class_is(name, "RSpecialMoveInstance_PlaceGooMine"));
        return s_gadget;
    }
    // GRAPPLEFP: grapple special moves keep the level first-person camera and continuous view yaw
    // so starting or flying on a grapple never snaps the horizon or swings the eye offset.
    bool fp_grapple_move(uintptr_t move)
    {
        if (!move) return false;
        static uintptr_t s_move = 0;
        static bool s_grapple = false;
        if (move == s_move) return s_grapple;
        s_move = move;
        char name[160];
        s_grapple = fp_fullname(move, name, sizeof(name)) &&
            (fp_class_is(name, "RSpecialMoveInstance_FireGrapple") ||
             fp_class_is(name, "RSpecialMoveInstance_VantageGrapple") ||
             fp_class_is(name, "RSpecialMoveInstance_SmokeBombGrapple") ||
             fp_class_is(name, "RSpecialMoveInstance_GrappleThruGrate"));
        return s_grapple;
    }
    enum class FallMove { other, falling, landing };
    FallMove fp_fall_move(uintptr_t move)
    {
        if (!move) return FallMove::other;
        static uintptr_t previous = 0;
        static FallMove kind = FallMove::other;
        if (move != previous) {
            previous = move;
            char name[160];
            kind = FallMove::other;
            if (fp_fullname(move, name, sizeof(name))) {
                if (fp_class_is(name, "RSpecialMoveInstance_Falling")) kind = FallMove::falling;
                else if (fp_class_is(name, "RSpecialMoveInstance_Land")) kind = FallMove::landing;
            }
        }
        return kind;
    }
    bool fp_class_derives(uintptr_t cls, const char* expected)
    {
        // UStruct.SuperStruct in the SDK for this executable.
        for (unsigned depth = 0; cls && depth < 64; ++depth) {
            char name[192];
            if (!fp_fullname(cls, name, sizeof(name))) return false;
            const char* path = strrchr(name, ' ');
            if (!strcmp(path ? path + 1 : name, expected)) return true;
            if (!fp_rd(cls + 92, cls)) return false;
        }
        return false;
    }

    bool fp_on_foot_pawn(float root[3], float& yaw, bool& standing, bool& lowPose, bool& traversal, bool& crouchFraming, bool& smoothSteps, bool& stabilizeLowPose, bool& railingTraversal, bool& grappling, bool& gliding, bool& sliding, int& grapplePhase, bool* landingPose = nullptr, bool* combatHeadPose = nullptr, bool* kickLandingPose = nullptr)
    {
        // Layouts from the BmSDK bindings for the executable checked by fp_init.
        constexpr uintptr_t kClass = 68;
        constexpr uintptr_t kController = 700;
        constexpr uintptr_t kPhysics = 283, kVelocity = 444, kPawnFlags = 936;
        constexpr uintptr_t kHealth = 1144, kCurrentSpecialMove = 2768, kTraversalFlags = 7428;
        constexpr uintptr_t kCurrentHidePoint = 2340;
        constexpr uintptr_t kCinematicFlags = 1328, kBatarangFlags = 3448;
        constexpr uint32_t kIsCrouched = 1u << 4, kForceCrouch = 1u << 11;
        constexpr uint32_t kCinematic = 1u << 16;
        constexpr uint32_t kIsGrappling = 1u << 20;
        constexpr uint32_t kIsGliding = 1u << 21;
        constexpr uint8_t kWalking = 1, kFalling = 2, kFlying = 4, kCustom = 13;
        const uintptr_t pawn = g_fpActor, pc = g_fpPc;
        uintptr_t controlled = 0, owner = 0, pawnClass = 0, controllerClass = 0;
        if (!pc || !pawn || !fp_rd(pc + kControllerPawn, controlled) || controlled != pawn ||
            !fp_rd(pawn + kController, owner) || owner != pc ||
            !fp_rd(pawn + kClass, pawnClass) || !fp_rd(pc + kClass, controllerClass)) return false;

        if (pawn != g_fpBobPawn || pc != g_fpBobController) {
            g_fpLocomotionBob.reset();
            g_fpCrouchBlend.reset();
            g_fpBobPawn = pawn;
            g_fpBobController = pc;
        }
        if (pawnClass != g_fpBobPawnClass || controllerClass != g_fpBobControllerClass) {
            g_fpLocomotionBob.reset();
            g_fpCrouchBlend.reset();
            g_fpBobPawnClass = pawnClass;
            g_fpBobControllerClass = controllerClass;
            // Instance names end in an object index. Read the actual UClass path.
            g_fpHasTraversalFlags = fp_class_derives(pawnClass, "BmGame.RPawnPlayer");
            g_fpBobVerified = (g_fpHasTraversalFlags || fp_class_derives(pawnClass, "BmGame.RPawnPlayerFPS")) &&
                fp_class_derives(controllerClass, "BmGame.RPlayerController");
        }
        if (!g_fpBobVerified) return false;

        __try {
            const auto physics = *(const uint8_t*)(pawn + kPhysics);
            const auto controllerFlags = *(const uint32_t*)(pc + kBatarangFlags);
            const auto traversalFlags = g_fpHasTraversalFlags ? *(const uint32_t*)(pawn + kTraversalFlags) : 0u;
            // GADGETFP: every gadget aim (Batarang hold-to-aim, stock LT aim, any other gadget) keeps the
            // headset view, tracked arms and hidden head, so the gadget flags no longer end on-foot play.
            if (*(const int32_t*)(pawn + kHealth) <= 0 || *(const uintptr_t*)(pawn + kDrivenVehicle) ||
                (*(const uint32_t*)(pc + kCinematicFlags) & kCinematic)) return false;

            const uintptr_t specialMove = *(const uintptr_t*)(pawn + kCurrentSpecialMove);

            // Perches can use their own physics or a special move. Treat them as
            // on-foot for headset pitch, but keep the eye on the animated head.
            const bool perched = *(const uintptr_t*)(pc + kCurrentHidePoint) != 0;
            const bool crouched = (*(const uint32_t*)(pawn + kPawnFlags) & kIsCrouched) ||
                (controllerFlags & kForceCrouch);
            FpTraversal observation{};
            const auto now = GetTickCount64();
            const bool observed = g_fpTraversal.read(observation) && observation.pawn == pawn &&
                observation.tick && now - observation.tick < 100;
            const int actions = observed ? observation.flags : 0;
            const bool combatHead = (actions & kFpCombatHead) != 0;
            if (combatHeadPose) *combatHeadPose = combatHead;
            if (kickLandingPose) *kickLandingPose = (actions & 16384) != 0;
            gliding = !combatHead && ((traversalFlags & kIsGliding) || (actions & 16));
            sliding = !gliding && (actions & 32);
            if (g_grappleEye.pawn != pawn) {
                g_grappleEye = {};
                g_grappleEye.pawn = pawn;
            }
            const bool recentGrapple = g_grappleEye.sequence.lastPull &&
                now - g_grappleEye.sequence.lastPull < 400;
            const bool isGrappling = !gliding && ((traversalFlags & kIsGrappling) ||
                (actions & 4) || fp_grapple_move(specialMove) || (recentGrapple && (actions & 8)));
            const float* location = (const float*)(pawn + kPawnLocation);
            for (int axis = 0; axis < 3; ++axis) root[axis] = location[axis];
            const bool rootValid = std::fabs(root[0]) < 1e7f && std::fabs(root[1]) < 1e7f &&
                std::fabs(root[2]) < 1e7f;
            if (gliding || !rootValid) {
                g_grappleEye.sequence = {};
                g_grappleEye.railExitPending = false;
                g_grappleEye.mantle = false;
                gliding = gliding && rootValid;
                return false;
            }

            const float* velocity = (const float*)(pawn + kVelocity);
            const bool airborne = physics == kCustom || physics == kFalling || physics == kFlying;
            GrappleAccepted accepted{};
            const bool newShot = g_grappleAccepted.read(accepted) && accepted.pawn == pawn &&
                accepted.tick && now >= accepted.tick && now - accepted.tick < 1800 &&
                accepted.shot != g_grappleEye.sequence.shot;
            if (newShot) {
                g_grappleEye.sourceRail = accepted.rail;
                g_grappleEye.railBlendAt = 0;
            }
            const bool traction = airborne && ((traversalFlags & kIsGrappling) || (actions & 4) ||
                velocity[0]*velocity[0] + velocity[1]*velocity[1] + velocity[2]*velocity[2] > 900.f);
            const bool arriving = (actions & (64 | kFpGrappleArrival)) != 0;
            g_grappleEye.mantle = (actions & kFpGrappleMantle) != 0;
            const bool settled = physics == kWalking && !specialMove && !isGrappling;
            grapplePhase = g_grappleEye.sequence.update(now, newShot ? accepted.shot : 0,
                isGrappling, traction, arriving, settled);
            if (g_grappleEye.mantle) grapplePhase = 2;
            const bool manualLadder = (actions & kFpManualLadder) != 0;
            const bool animatedTraversal = observed && !manualLadder && ((actions & 3) || actions == 0);
            if (grapplePhase && (actions & (1 | 128))) g_grappleEye.railExitPending = true;
            if (!grapplePhase && settled && (actions & 1))
                g_grappleEye.railExitPending = false;
            if (g_grappleEye.railExitPending && !grapplePhase && physics == kWalking && !specialMove &&
                !perched && !animatedTraversal && !isGrappling) {
                // Rail alignment belongs to the native move until ordinary walking resumes.
                g_grappleEye.railExitPending = false;
                if (!combatHead && now >= g_fpKickHeadingUntil && g_grappleHeadingPawn == pawn && g_grappleHeading.lastViewAt) {
                    auto& controlYaw = *reinterpret_cast<int32_t*>(pc + kPawnYaw);
                    controlYaw = g_grappleHeading.yaw;
                    g_fpYawAccumulator.heading = static_cast<uint16_t>(controlYaw);
                    g_fpYawAccumulator.previous = static_cast<uint16_t>(controlYaw);
                    g_grappleRailExit.publish({pawn, pc, now});
                }
            }
            const bool crouchedTraversal = animatedTraversal && (observation.flags & 1) != 0;
            const bool hangingTraversal = animatedTraversal && (observation.flags & 2) != 0;
            const auto fallMove = fp_fall_move(specialMove);
            const bool freeFall = physics == kFalling && !(actions & 8) &&
                (!specialMove || fallMove == FallMove::falling);
            const bool shortLanding = fallMove == FallMove::landing;
            const bool railDeparture = (actions & 128) &&
                (physics == kWalking || physics == kFalling || physics == kFlying);
            const bool groundedGrappleArrival = physics == kWalking && (actions & 64) && !(actions & 128);
            const bool trackedTraversal = shortLanding || railDeparture || groundedGrappleArrival ||
                (actions & kFpGrappleArrival);
            const bool landing = (actions & kFpHardLanding) != 0;
            if (landingPose) *landingPose = landing && !isGrappling;
            const bool poseAttached = !isGrappling && (perched || crouched || animatedTraversal || sliding || landing);
            const bool keepGadgetIk = akvr_gadget_keep_ik_active();
            FpRedirectHeading redirect{};
            const bool midRedirect = read_fp_redirect_heading(pawn, redirect);
            const bool trackedCombat = read_fp_gesture_view(pawn, now);
            const bool allowedMove = !specialMove || trackedTraversal || keepGadgetIk || isGrappling || midRedirect ||
                trackedCombat || fp_gadget_move(specialMove);
            if (!combatHead && !manualLadder && !isGrappling && !grapplePhase && !poseAttached &&
                ((physics != kWalking && !freeFall && !trackedTraversal && !keepGadgetIk &&
                  !((physics == kFalling || physics == kFlying) &&
                    (midRedirect || trackedCombat || g_fpRemoveLocomotionBob.load()))) ||
                  (!allowedMove && !freeFall))) return false;
            standing = !isGrappling && physics == kWalking &&
                velocity[0] * velocity[0] + velocity[1] * velocity[1] + velocity[2] * velocity[2] < 100.0f;
            smoothSteps = !isGrappling && (physics == kWalking ||
                (physics == kFalling && velocity[2] <= 0.f && velocity[2] >= -250.f));
            const auto yawUnits = static_cast<uint16_t>(*(const int32_t*)(pawn + kPawnYaw));
            yaw = yawUnits * ROT2DEG * DEG2RAD;
            lowPose = poseAttached;
            traversal = !isGrappling && (animatedTraversal || landing);
            crouchFraming = !isGrappling && (crouched || (perched && !hangingTraversal) || crouchedTraversal);
            stabilizeLowPose = !isGrappling && crouched && !perched && !animatedTraversal && physics == kWalking;
            railingTraversal = !isGrappling && crouchedTraversal;
            grappling = isGrappling;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
        return true;
    }

    bool fp_eye(uintptr_t camera, float eye[3], const float cam[3], bool& level, bool& gliding, int& grappleArmPhase)
    {
        float head[3] = {}, org[3] = {};
        if (!fp_body(head, org, cam)) {
            // Camera target changes can briefly hide the head bone even while
            // the same player pawn is still crossing the ledge.
            const auto recentView = g_fpActiveAt.load();
            if (g_grappleEye.sampled && (g_grappleEye.sequence.lastPull || g_grappleEye.mantle) && recentView &&
                GetTickCount64() - recentView < 100 && akvr_xr_head_tracking_generation() &&
                !akvr_xr_pause_live() && !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected() &&
                !akvr_xr_screen_frozen() && !akvr_gamepad_menu()) {
                const auto previousActor = g_fpActor;
                g_fpActor = g_grappleEye.pawn;
                float root[3], yaw;
                bool standing, lowPose, traversal, crouchFraming, smoothSteps, stabilizeLowPose;
                bool railing, grappling = false, sliding;
                if (fp_on_foot_pawn(root, yaw, standing, lowPose, traversal, crouchFraming, smoothSteps,
                    stabilizeLowPose, railing, grappling, gliding, sliding, grappleArmPhase) && grappleArmPhase) {
                    for (int axis = 0; axis < 3; ++axis) eye[axis] = root[axis] + g_grappleEye.offset[axis];
                    g_fpGrappling.store(grappling);
                    g_fpAimOnFoot.store(true);
                    level = true;
                    return true;
                }
                g_fpActor = previousActor;
                grappleArmPhase = 0;
            }
            g_fpAimOnFoot.store(false);
            g_fpGrappling.store(false);
            g_fpLocomotionBob.interrupt();
            g_fpCrouchBlend.reset();
            g_fpTorsoAnchor.publish({});
            return false;
        }
        LARGE_INTEGER qn, qf; QueryPerformanceCounter(&qn); QueryPerformanceFrequency(&qf);
        const float dt = g_fpLast.QuadPart ? (float)((double)(qn.QuadPart - g_fpLast.QuadPart) / (double)qf.QuadPart) : 0.0f;
        g_fpLast = qn;
        if (g_fpMesh != g_fpBobMesh || g_fpHeadOn != g_fpBobHeadOn) {
            g_fpLocomotionBob.reset();
            g_fpCrouchBlend.reset();
            g_fpBobMesh = g_fpMesh;
            g_fpBobHeadOn = g_fpHeadOn;
        }
        float root[3], pawnYaw, center[3];
        bool standing = false, lowPose = false, traversal = false, crouchFraming = false, smoothSteps = false, stabilizeLowPose = false, railingTraversal = false, grappling = false, sliding = false;
        const uint64_t tracking = akvr_xr_head_tracking_generation();
        // GADGETFP: on foot is checked first, so a left-trigger gadget aim (g_rbHead) keeps the level view.
        bool landing = false, combatHead = false, kickLanding = false;
        const bool onFoot = tracking && (!akvr_xr_pause_live() || ::akvr_radial_wheel_open()) &&
            fp_on_foot_pawn(root, pawnYaw, standing, lowPose, traversal, crouchFraming, smoothSteps, stabilizeLowPose, railingTraversal, grappling, gliding, sliding, grappleArmPhase, &landing, &combatHead, &kickLanding) &&
            (grappleArmPhase || (std::fabs(head[0] - root[0]) < 400.0f && std::fabs(head[1] - root[1]) < 400.0f &&
            std::fabs(head[2] - root[2]) < 400.0f));
        const auto traversalNow = GetTickCount64();
        if (g_grappleEye.pawn != g_fpActor || (dt > .25f && !grappleArmPhase) ||
            (!onFoot && !gliding && (!g_grappleEye.grappleAt || traversalNow - g_grappleEye.grappleAt >= 400))) {
            g_grappleEye = {};
            g_grappleEye.pawn = g_fpActor;
        }
        if (gliding && g_grappleEye.grappleAt && traversalNow - g_grappleEye.grappleAt < 400)
            g_grappleEye.boostedGlide = true;
        if (!gliding) g_grappleEye.boostedGlide = false;
        const bool boostGlide = gliding && g_grappleEye.boostedGlide;
        g_fpAimOnFoot.store(onFoot);
        level = onFoot;
        grappling = level && grappling;
        if (!level) grappleArmPhase = 0;
        sliding = level && sliding;
        g_fpGrappling.store(grappling);
        traversal = level && traversal;
        crouchFraming = level && crouchFraming;
        const int grabMode = level ? read_fp_grab_camera_mode(g_fpActor, traversalNow) : 0;
        const bool grabCamera = grabMode != 0;
        constexpr float kGrabYawBlendTau = 0.14f;
        constexpr float kGrabHeadSmoothTau = 0.065f;
        constexpr float kGrabExtraFwdCm = 6.0f;
        constexpr float kFloorAmbushFwdCm = -4.0f;
        constexpr float kFloorAmbushExtraUpCm = 16.0f;
        const float grabStepIn = (dt > 0.0f && dt < 0.25f) ? dt / 0.12f : 1.0f;
        const float grabStepOut = (dt > 0.0f && dt < 0.25f) ? dt / 0.22f : 1.0f;
        g_fpGrabCameraWeight = grabMode == 1
            ? (std::min)(1.0f, g_fpGrabCameraWeight + grabStepIn)
            : (std::max)(0.0f, g_fpGrabCameraWeight - grabStepOut);
        g_fpFloorAmbushWeight = grabMode == 2
            ? (std::min)(1.0f, g_fpFloorAmbushWeight + grabStepIn)
            : (std::max)(0.0f, g_fpFloorAmbushWeight - grabStepOut);
        FpRedirectHeading redirect{};
        const bool redirectOwnsYaw = read_fp_redirect_heading(g_fpActor, redirect);
        KickApproachSample kickSample{};
        const bool kickApproach = level && combatHead && !kickLanding && g_fpKickApproach.read(kickSample) &&
            kickSample.pawn == g_fpActor && kickSample.mesh == g_fpMesh && traversalNow - kickSample.tick < 100;
        if (!level || grappling || sliding || grappleArmPhase || grabCamera || redirectOwnsYaw ||
            akvr_gamepad_menu() || akvr_xr_screen_frozen() || g_fpLandingEyeTracking != tracking ||
            g_fpLandingEyePawn != g_fpActor || g_fpLandingEyeMesh != g_fpMesh) {
            g_fpKickHeadRecovery = {};
            g_fpKickHeadingUntil = 0;
        } else if (kickApproach) {
            g_fpKickHeadRecovery = {};
            g_fpKickHeadingUntil = traversalNow + 400;
        } else if (g_fpKickHeadRecovery.update(traversalNow,
            (head[2] - root[2]) * 100.f / (std::max)(1.f, g_posScale), kickLanding)) {
            g_fpKickHeadingUntil = traversalNow + 150;
        }
        const bool kickHeading = traversalNow < g_fpKickHeadingUntil;
        if (level && (!lowPose || kickHeading || redirectOwnsYaw || sliding || grabCamera) && !akvr_gamepad_menu() && !akvr_xr_screen_frozen()) {
            const auto controllerYaw = *reinterpret_cast<const int32_t*>(g_fpPc + kPawnYaw);
            const bool reset = g_fpYawPawn != g_fpActor || g_fpYawMesh != g_fpMesh ||
                (g_fpYawCamera != camera && !kickHeading);
            if (reset) g_fpLocomotionBob.interrupt();
            const int32_t syncTotal = g_roomSyncTotal.load(std::memory_order_acquire);
            const int32_t syncApplied = g_roomSyncApplied.load(std::memory_order_relaxed);
            const auto syncDelta = static_cast<uint32_t>(syncTotal) - static_cast<uint32_t>(syncApplied);
            // Native steering may rotate the controller and view during a
            // reversal. Integrate its yaw delta only for player stick turns.
            const bool nativeTraversalYaw = grappling || sliding;
            const auto seed = nativeTraversalYaw && g_grappleEye.yawValid ? g_grappleEye.yaw : *g_bYaw;
            auto yaw = g_fpYawAccumulator.update(seed, controllerYaw, reset,
                !nativeTraversalYaw && !redirectOwnsYaw && akvr_gamepad_turn_active());
            if (syncDelta != 0) {
                g_roomSyncApplied.store(syncTotal, std::memory_order_release);
                if (!nativeTraversalYaw && !redirectOwnsYaw && !reset) {
                    // Native combat can leave the controller facing an opponent.
                    // Align it to the composed heading when transferring a turn.
                    yaw = g_fpYawAccumulator.apply_turn(syncDelta);
                    *reinterpret_cast<int32_t*>(g_fpPc + kPawnYaw) = yaw;
                }
            }
            if (redirectOwnsYaw) {
                const auto goal = static_cast<uint16_t>(std::lround(redirect.degrees * (65536.0f / 360.0f)));
                const auto error = static_cast<int16_t>(static_cast<uint16_t>(goal - yaw));
                const float blend = 1.0f - std::exp(-std::clamp(dt, 0.0f, 0.05f) / 0.033f);
                const auto step = static_cast<int32_t>(std::lround(error * blend));
                yaw = static_cast<uint16_t>(yaw + step);
                g_fpYawAccumulator.heading = yaw;
                g_fpYawAccumulator.previous = yaw;
                *reinterpret_cast<int32_t*>(g_fpPc + kPawnYaw) = yaw;
            } else if (grabCamera && !akvr_gamepad_turn_active()) {
                const auto goal = static_cast<uint16_t>(std::lround(pawnYaw * (32768.0f / 3.14159265358979323846f)));
                const auto error = static_cast<int16_t>(static_cast<uint16_t>(goal - yaw));
                const float blend = 1.0f - std::exp(-std::clamp(dt, 0.0f, 0.05f) / kGrabYawBlendTau);
                const auto step = static_cast<int32_t>(std::lround(error * blend));
                yaw = static_cast<uint16_t>(yaw + step);
                g_fpYawAccumulator.heading = yaw;
                g_fpYawAccumulator.previous = yaw;
                *reinterpret_cast<int32_t*>(g_fpPc + kPawnYaw) = yaw;
            }
            g_fpYawPawn = g_fpActor;
            g_fpYawMesh = g_fpMesh;
            g_fpYawCamera = camera;
            g_fpViewYaw.publish({GetTickCount64(), yaw, syncTotal});
        } else clear_fp_view_yaw();
        if (level) {
            g_grappleEye.yaw = camera_view_yaw();
            g_grappleEye.yawValid = true;
        }
        const bool grabHeadActive = grabCamera || g_fpGrabCameraWeight > 0.01f || g_fpFloorAmbushWeight > 0.01f;
        const bool followHead = combatHead || g_fpHeadOn || (level && (lowPose || grappling || grabHeadActive));
        float off[3] = { head[0] - org[0], head[1] - org[1], head[2] - org[2] };
        for (int i = 0; i < 3; ++i) off[i] = off[i] < -250.0f ? -250.0f : (off[i] > 250.0f ? 250.0f : off[i]);
        if (!followHead) { off[0] = 0.0f; off[1] = 0.0f; }
        float bodyYaw=0;
        const bool bodyAnchor=akvr_body_follow_anchor(g_fpActor,bodyYaw);
        const float baseYaw = (float)camera_view_yaw() * ROT2DEG * DEG2RAD;
        const float unitsPerCm = g_posScale / 100.0f;
        // During low poses (crouch, gargoyle perch, railing), track the animated
        // head tightly so the camera descends with the body instead of lagging above it.
        // During grapple, use slightly stronger smoothing to absorb launch head lunges.
        // During enemy grabs / floor ambushes, smoothly follow the animated head in 3D.
        const float tau = followHead
            ? (grabHeadActive ? kGrabHeadSmoothTau
                              : (grappling ? (std::max)(g_fpSmoothS, 0.12f)
                                           : ((level && lowPose) ? (std::min)(g_fpSmoothS, 0.02f) : g_fpSmoothS)))
            : 0.5f;
        if (combatHead || traversal || !g_fpOffOk || dt <= 0.0f || dt > 0.5f) { for (int i = 0; i < 3; ++i) g_fpOff[i] = off[i]; g_fpOffOk = true; }
        else
        {
            const float a = tau > 0.001f ? 1.0f - expf(-dt / tau) : 1.0f;
            akvr::body::filter_anchor_offset(g_fpOff,off,a,bodyAnchor);
        }
        // The body can now face away from the native camera's base heading.
        // Keep the face offset on the matched body's axes while following it.
        const float yaw = bodyAnchor ? bodyYaw : baseYaw;
        for (int axis = 0; axis < 3; ++axis) center[axis] = org[axis] + g_fpOff[axis];
        const bool useStableAnchor = !combatHead && level && g_fpRemoveLocomotionBob.load();
        if (!useStableAnchor) g_fpLocomotionBob.interrupt();
        float lowPoseYaw = pawnYaw;
        if (level && lowPose) {
            float headDeg = 0.0f;
            if (akvr_body_follow_heading(&headDeg)) {
                const float headRad = headDeg * DEG2RAD;
                if (!g_fpLowPoseYawValid) g_fpLowPoseYaw = standing ? pawnYaw : headRad;
                g_fpLowPoseYaw = standing
                    ? akvr::body::free_look_target(g_fpLowPoseYaw, headRad)
                    : headRad;
                g_fpLowPoseYawValid = true;
                lowPoseYaw = g_fpLowPoseYaw;
            }
        } else {
            g_fpLowPoseYaw = pawnYaw;
            g_fpLowPoseYawValid = false;
        }
        const float bobYaw = (level && lowPose) ? lowPoseYaw : pawnYaw;
        // Preserve the ordinary pose solver as the destination when releasing the grapple anchor.
        const bool stabilized = useStableAnchor && g_fpLocomotionBob.stabilize(center, root, bobYaw, standing, dt,
            lowPose || grappling || grabCamera, org[2], smoothSteps, stabilizeLowPose && !grabCamera, landing);
        if (stabilized) {
            // Rebase on the current pawn location when the animation helper
            // reads this sample, even if the pawn moved after the camera pass.
            const auto* offset = g_fpLocomotionBob.local_offset();
            g_fpTorsoAnchor.publish({g_fpMesh, g_fpActor, GetTickCount64(),
                {offset[0], offset[1], offset[2] + g_fpLocomotionBob.step_offset()}});
        } else {
            g_fpTorsoAnchor.publish({});
        }
        const ULONGLONG gestureNow = GetTickCount64();
        const bool manualLadder = level && read_fp_manual_ladder(g_fpActor, gestureNow);
        const bool holdGestureOffset = !manualLadder && !landing && read_fp_gesture_view(g_fpActor, gestureNow);
        if (g_fpGesturePawn != g_fpActor || g_fpGestureMesh != g_fpMesh) {
            g_fpGesturePawn = g_fpActor;
            g_fpGestureMesh = g_fpMesh;
            g_fpGestureHasOffset = false;
            g_fpGestureWeight = 0.0f;
        }
        if (combatHead || landing) g_fpGestureWeight = 0.0f;
        else if (holdGestureOffset && g_fpGestureHasOffset) g_fpGestureWeight = 1.0f;
        else g_fpGestureWeight = (std::max)(0.0f, g_fpGestureWeight - (std::max)(0.0f, dt) / 0.12f);
        if (!manualLadder && g_fpGestureWeight > 0.0f) {
            // Anchor to rendered mesh origin (org) rather than capsule root and rotate into live baseYaw so
            // high-speed dive frames never desync the mesh ahead of the VR camera (no 1-frame neck/chest clip).
            const float dy = baseYaw - g_fpGestureYaw;
            const float c = cosf(dy), s = sinf(dy);
            const float ox = g_fpGestureOffset[0] * c - g_fpGestureOffset[1] * s;
            const float oy = g_fpGestureOffset[0] * s + g_fpGestureOffset[1] * c;
            center[0] += (org[0] + ox - center[0]) * g_fpGestureWeight;
            center[1] += (org[1] + oy - center[1]) * g_fpGestureWeight;
            center[2] += (org[2] + g_fpGestureOffset[2] - center[2]) * g_fpGestureWeight;
        } else {
            g_fpGestureOffset[0] = center[0] - org[0];
            g_fpGestureOffset[1] = center[1] - org[1];
            g_fpGestureOffset[2] = center[2] - org[2];
            g_fpGestureYaw = baseYaw;
        }
        g_fpGestureHasOffset = true;
        if (!manualLadder && g_fpGestureWeight > 0.0f) {
            FpGestureView landing{};
            if (holdGestureOffset && g_fpRedirectLanding.read(landing) && landing.pawn == g_fpActor &&
                landing.tick != 0 && gestureNow >= landing.tick && gestureNow - landing.tick < 440) {
                const float ms = static_cast<float>(gestureNow - landing.tick);
                const auto ease = [](float t) { return t*t*(3.0f - 2.0f*t); };
                float offset;
                if (ms < 115.0f) offset = -24.0f * ease(ms / 115.0f);
                else offset = -24.0f * (1.0f - ease((ms - 115.0f) / 325.0f));
                center[2] += offset * unitsPerCm;
            }
            const float x = center[0] - root[0], y = center[1] - root[1];
            const float c = cosf(pawnYaw), s = sinf(pawnYaw);
            g_fpTorsoAnchor.publish({g_fpMesh, g_fpActor, gestureNow,
                {c*x+s*y, -s*x+c*y, center[2]-root[2]}});
        }
        {
            FpCombatCrouch crouchReq{};
            float targetDrop = 0.0f;
            if (!combatHead && !manualLadder && !landing && g_fpCombatCrouch.read(crouchReq) &&
                crouchReq.pawn == g_fpActor && crouchReq.tick != 0 &&
                gestureNow >= crouchReq.tick && gestureNow - crouchReq.tick <= 200 &&
                std::isfinite(crouchReq.dropCm)) {
                targetDrop = std::clamp(crouchReq.dropCm, -60.0f, 90.0f);
            }
            const float tau = (targetDrop < 0.0f || g_fpCombatCrouchCm < 0.0f)
                ? 0.022f
                : (targetDrop > g_fpCombatCrouchCm ? 0.075f : 0.14f);
            const float stepDt = (dt > 0.0f && dt < 0.25f) ? dt : 0.016f;
            const float alpha = 1.0f - expf(-stepDt / tau);
            g_fpCombatCrouchCm = combatHead ? 0.0f : g_fpCombatCrouchCm + (targetDrop - g_fpCombatCrouchCm) * alpha;
            if (fabsf(g_fpCombatCrouchCm) < 0.05f && targetDrop == 0.0f) g_fpCombatCrouchCm = 0.0f;
            if (fabsf(g_fpCombatCrouchCm) > 0.05f) {
                center[2] -= g_fpCombatCrouchCm * unitsPerCm;
                const float x = center[0] - root[0], y = center[1] - root[1];
                const float c = cosf(pawnYaw), s = sinf(pawnYaw);
                g_fpTorsoAnchor.publish({g_fpMesh, g_fpActor, gestureNow,
                    {c*x+s*y, -s*x+c*y, center[2]-root[2]}});
            }
        }
        if (g_fpLadderEye.pawn != g_fpActor || g_fpLadderEye.mesh != g_fpMesh ||
            g_fpLadderEye.tracking != tracking)
            g_fpLadderEye = {g_fpActor, g_fpMesh, tracking, {}, {}, false};
        if (manualLadder)
        {
            if (g_fpLadderEye.valid)
                akvr::body::place_body_offset(center, root, g_fpLadderEye.centerOffset, pawnYaw);
            const float x = center[0] - root[0], y = center[1] - root[1];
            const float c = cosf(pawnYaw), s = sinf(pawnYaw);
            g_fpTorsoAnchor.publish({g_fpMesh, g_fpActor, gestureNow,
                {c*x+s*y, -s*x+c*y, center[2]-root[2]}});
        }
        const float crouchW = g_fpCrouchBlend.step(crouchFraming, dt);
        const float baseFwdCm = g_fpFwdCm + crouchW * g_fpCrouchFwdCm;
        const float fwdCm = baseFwdCm * (1.0f - g_fpFloorAmbushWeight)
            + kFloorAmbushFwdCm * g_fpFloorAmbushWeight
            + g_fpGrabCameraWeight * kGrabExtraFwdCm
            + std::clamp(g_fpCombatCrouchCm / 48.0f, 0.0f, 1.0f) * 8.0f;
        const float upCm = g_fpUpCm + crouchW * g_fpCrouchUpCm
            + g_fpFloorAmbushWeight * kFloorAmbushExtraUpCm;
        const float zero[3] = {};
        float actorYaw = yaw;
        if (!level && g_fpActor) {
            __try {
                const auto yawUnits = static_cast<uint16_t>(*reinterpret_cast<const int32_t*>(g_fpActor + kPawnYaw));
                actorYaw = yawUnits * ROT2DEG * DEG2RAD;
            }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
        const float eyeYaw = (combatHead || grabHeadActive) ? pawnYaw : ((level && lowPose) ? lowPoseYaw : ((stabilized || traversal || grappling) ? pawnYaw : (!level && g_fpActor ? actorYaw : yaw)));
        akvr::body::anchor_eye(eye, center, zero, eyeYaw, fwdCm, upCm, unitsPerCm, g_fpSideCm.load());
        if (g_grappleEye.tracking != tracking) {
            g_grappleEye.tracking = tracking;
            g_grappleEye.standingValid = false;
        }
        if (level && standing && !lowPose && !traversal && !grappleArmPhase && !sliding && !manualLadder && !landing) {
            g_grappleEye.standingOffset = {eye[0] - root[0], eye[1] - root[1], eye[2] - root[2]};
            g_grappleEye.standingYaw = eyeYaw;
            g_grappleEye.standingValid = true;
        }
        if (g_grappleEye.sourceRail && late_camera::uses_rail_grapple_transition(grappleArmPhase) &&
            !g_grappleEye.railBlendAt) {
            float upright[3];
            akvr::body::anchor_eye(upright, center, zero, eyeYaw, g_fpFwdCm, g_fpUpCm, unitsPerCm, g_fpSideCm.load());
            g_grappleEye.railDestination = g_grappleEye.standingValid
                ? late_camera::transform(late_camera::basis(eyeYaw - g_grappleEye.standingYaw, 0, 0),
                    g_grappleEye.standingOffset)
                : late_camera::Vec{upright[0] - root[0], upright[1] - root[1], upright[2] - root[2]};
            g_grappleEye.railBlendAt = traversalNow;
        }
        // Hold the last untracked eye offset while the gameplay capsule ascends.
        // Lean and stereo separation are applied outside this anchor.
        if (landing) {
            g_grappleEye.grappleAt = g_grappleEye.releaseAt = 0;
            g_grappleEye.lowEyeActive = false;
            grappleArmPhase = 0;
        }
        if (late_camera::grapple_tracks_body(grappleArmPhase, g_grappleEye.mantle)) {
            g_grappleEye.grappleAt = traversalNow;
            g_grappleEye.lowEyeActive = false;
            g_grappleEye.releaseAt = 0;
            for (int axis = 0; axis < 3; ++axis) {
                if (!g_grappleEye.sampled) g_grappleEye.offset[axis] = eye[axis] - root[axis];
                eye[axis] = root[axis] + g_grappleEye.offset[axis];
            }
            g_grappleEye.sampled = true;
        } else if (level || boostGlide) {
            if (g_grappleEye.grappleAt && !g_grappleEye.releaseAt)
                g_grappleEye.releaseAt = traversalNow;
            if (g_grappleEye.releaseAt) {
                const float duration = boostGlide ? 450.f : 280.f;
                const float t = std::clamp((traversalNow - g_grappleEye.releaseAt) / duration, 0.f, 1.f);
                const float weight = t * t * (3.f - 2.f * t);
                for (int axis = 0; axis < 3; ++axis) {
                    const float anchoredEye = root[axis] + g_grappleEye.offset[axis];
                    eye[axis] = anchoredEye + (eye[axis] - anchoredEye) * weight;
                }
                if (t >= 1.f) g_grappleEye.grappleAt = g_grappleEye.releaseAt = 0;
            }
            if (!g_grappleEye.grappleAt && level) {
                for (int axis = 0; axis < 3; ++axis)
                    g_grappleEye.offset[axis] = eye[axis] - root[axis];
                g_grappleEye.sampled = true;
            }
        }
        // Keep the vertical eye offset relative to the gameplay capsule during slides,
        // so terrain still moves the camera while slide pose animation does not.
        if (sliding) {
            if (!g_grappleEye.lowEyeActive) {
                g_grappleEye.lowEyeZ = eye[2] - root[2];
            }
            g_grappleEye.lowEyeActive = true;
            g_grappleEye.lowEyeReleaseAt = 0;
            eye[2] = root[2] + g_grappleEye.lowEyeZ;
        } else if (level && !grappling && g_grappleEye.lowEyeActive) {
            if (!g_grappleEye.lowEyeReleaseAt) g_grappleEye.lowEyeReleaseAt = traversalNow;
            const float t = std::clamp((traversalNow - g_grappleEye.lowEyeReleaseAt) / 180.f, 0.f, 1.f);
            const float height = root[2] + g_grappleEye.lowEyeZ;
            eye[2] = height + (eye[2] - height) * t * t * (3.f - 2.f * t);
            if (t >= 1.f) g_grappleEye.lowEyeActive = false;
        }
        if (manualLadder && g_fpLadderEye.valid)
            akvr::body::place_body_offset(eye, root, g_fpLadderEye.eyeOffset, pawnYaw);
        else if (!manualLadder && level && !landing && !sliding && !grappling &&
            std::isfinite(eye[2]) && std::isfinite(center[2]))
        {
            // Preserve the composed base eye and torso in capsule space.
            // The live headset offset is applied later and stays independent.
            const float c = cosf(pawnYaw), s = sinf(pawnYaw);
            const auto captureOffset = [&](float (&out)[3], const float* point) {
                const float x = point[0] - root[0], y = point[1] - root[1];
                out[0] = c*x+s*y;
                out[1] = -s*x+c*y;
                out[2] = point[2]-root[2];
            };
            captureOffset(g_fpLadderEye.centerOffset, center);
            captureOffset(g_fpLadderEye.eyeOffset, eye);
            g_fpLadderEye.valid = true;
        }
        if (g_fpLandingEyePawn != g_fpActor || g_fpLandingEyeMesh != g_fpMesh ||
            g_fpLandingEyeTracking != tracking || !level || gliding || grappling || manualLadder || sliding) {
            g_fpLandingEye.reset();
            g_fpKickClearanceWeight = 0.f;
            g_fpKickLandingEye = {};
            g_fpKickApproachEye = {};
            g_fpLandingEyePawn = g_fpActor;
            g_fpLandingEyeMesh = g_fpMesh;
            g_fpLandingEyeTracking = tracking;
        }
        if (level && !gliding && !grappling && !manualLadder && !sliding)
        {
            g_fpLandingEye.apply(eye, root, landing, dt);
            float goal[3];
            bool anchored = kickApproach &&
                g_fpPelvisName && fp_bone_named(g_fpMesh, g_fpPelvisName, goal);
            if (anchored) {
                for (int i = 0; i < 3; ++i) goal[i] += kickSample.offset[i];
            }
            g_fpKickApproachEye.apply(eye, anchored ? goal : nullptr, dt);
            g_fpKickLandingEye.apply(eye, root, baseYaw, kickLanding, dt);
            // Leave space ahead of the cowl when the authored legs fold toward the eyes.
            const float clearanceGoal = anchored || kickLanding ? 1.f : 0.f;
            g_fpKickClearanceWeight += (clearanceGoal - g_fpKickClearanceWeight) *
                (1.f - std::exp(-std::clamp(dt, 0.f, .1f) / .075f));
            if (kickHeading) {
                // Follow the rendered head through recoil. The approach may frame the
                // legs lower, but its eye point must stay in front of the face.
                float face[3];
                akvr::body::anchor_eye(face, head, zero, baseYaw, g_fpFwdCm, g_fpUpCm, unitsPerCm, g_fpSideCm.load());
                const float c = std::cos(baseYaw), s = std::sin(baseYaw);
                if (anchored) {
                    const float behind = (face[0] - eye[0]) * c + (face[1] - eye[1]) * s;
                    const float push = (std::max)(0.f, behind - 5.f * unitsPerCm);
                    eye[0] += c * push;
                    eye[1] += s * push;
                    eye[2] = (std::max)(eye[2], face[2] - 5.f * unitsPerCm);
                } else {
                    const float weight = akvr::body::smoothstep01((std::min)(1.f,
                        static_cast<float>(g_fpKickHeadingUntil - traversalNow) / 150.f));
                    for (int i = 0; i < 3; ++i) eye[i] += (face[i] - eye[i]) * weight;
                }
            }
            const float clearance = g_fpKickClearanceWeight * unitsPerCm;
            eye[0] += std::cos(baseYaw) * 5.f * clearance;
            eye[1] += std::sin(baseYaw) * 5.f * clearance;
            eye[2] += 2.f * clearance;
        }
        ++g_fpFrames;
        return true;
    }

    void publish_arm_view(const float eye[3], const late_camera::Vec* sampledRoot = nullptr)
    {
        if (!akvr_engine_stereo() || !akvr_arm_ik_drive_enabled() || !g_fpPc || !g_fpActor) return;
        uintptr_t pawn = 0;
        if (!fp_rd(g_fpPc + kControllerPawn, pawn) || pawn != g_fpActor) return;
        akvr::ik::ArmView view{};
        __try {
            const auto* p = reinterpret_cast<const float*>(pawn + kPawnLocation);
            view.pawnLocation = sampledRoot ? akvr::ik::Vec3{sampledRoot->x, sampledRoot->y, sampledRoot->z} :
                akvr::ik::Vec3{p[0], p[1], p[2]};
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { return; }
        // Match the position the camera epilogue will write after this callback.
        view.eye = {eye[0] + *g_dPosX, eye[1] + *g_dPosY, eye[2] + *g_dPosZ};
        view.pawn = pawn;
        view.heading = static_cast<uint16_t>(camera_view_yaw()) * ROT2DEG * DEG2RAD;
        akvr_arm_ik_publish_view(view);
    }

    struct ExRec { int32_t y, p, r; float q[4]; };
    ExRec g_exRec = {};              // the last rotation written by exact_head, as (field - saved base)
    volatile LONG g_exRecSeq = 0;
    LONG g_exWrites = 0;
    void exact_head(uintptr_t cam, bool level = false, late_camera::Pose* grapplePose = nullptr);  // below decompose_basis
    void tp_orbit_limit(uintptr_t cam);   // TPPITCH2 (below)
    void ue3_axes(int32_t yaw, int32_t pitch, int32_t roll, float fwd[3], float right[3], float up[3]);
    struct GazeSample {
        uint64_t tick, generation;
        float position[3], direction[3];
        int32_t gamePitch, gameYaw;
    };
    static_assert(sizeof(GazeSample) == 48);
    akvr::AtomicSnapshot<GazeSample> g_gaze;
    std::atomic<unsigned> g_gazeOptions{0};

    struct BattleCamera { uintptr_t camera; uint64_t tick, revision; int viewpoint; };
    struct BattleRay {
        uintptr_t camera;
        uint64_t tick, generation, frame, revision;
        float eye[3], direction[3], unitsPerMeter;
    };
    struct BattleDepth { BattleRay ray; float meters; float hit[3]; bool hasHit; };
    akvr::AtomicSnapshot<BattleCamera> g_battleCamera;
    akvr::AtomicSnapshot<BattleRay> g_battleRay;
    akvr::AtomicSnapshot<BattleDepth> g_battleDepth;
    struct CockpitDriver { uintptr_t controller, vehicle; };
    akvr::AtomicSnapshot<CockpitDriver> g_cockpitDriver;
    std::atomic<bool> g_cockpitDriveInstalled{false};
    uintptr_t g_forcedBattleMoveVehicle = 0;
    using DrivingPlayerMove = void(*)(uintptr_t, float);
    DrivingPlayerMove g_drivingPlayerMove = nullptr;

    void clear_forced_battle_movement()
    {
        const uintptr_t vehicle = g_forcedBattleMoveVehicle;
        g_forcedBattleMoveVehicle = 0;
        if (!vehicle) return;
        constexpr uintptr_t batmobileFlags = 0x11DC;
        constexpr uint32_t forceBattleModeMovement = 0x80u;
        __try { *(uint32_t*)(vehicle + batmobileFlags) &= ~forceBattleModeMovement; }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
    }

    bool battle_camera_live(uintptr_t cam, BattleCamera& battle)
    {
        const auto now = GetTickCount64();
        return cam && g_battleCamera.read(battle) && battle.camera == cam &&
            now >= battle.tick && now - battle.tick <= 125 &&
            !akvr_xr_pause_live() && !akvr_xr_screen_frozen() && !akvr_xr_main_menu_detected() &&
            !akvr_xr_menu_scene();
    }

    bool battle_camera(uintptr_t cam, BattleCamera& battle)
    {
        return !akvr_gamepad_menu() && battle_camera_live(cam, battle);
    }

    bool battle_ray(uintptr_t cam, BattleRay& ray)
    {
        BattleCamera battle{};
        const auto now = GetTickCount64();
        return battle_camera_live(cam, battle) && g_battleRay.read(ray) && ray.camera == cam &&
            ray.revision == battle.revision && ray.generation &&
            ray.generation == akvr_xr_head_tracking_generation() && now >= ray.tick && now - ray.tick <= 100;
    }

    void cockpit_driving_player_move_inner(uintptr_t controller, float dt, const BattleCamera& battle, const CockpitDriver& driver, float turn)
    {
        constexpr uintptr_t worldInfoOff = 0x9C, rotation = 0xD0, pawn = 0x29C, gameInfoOff = 0x5AC;
        constexpr uintptr_t simObj = 0x6A4, gameFlagsOff = 0xAE0, batmobileFlags = 0x11DC, yawOffset = 0x1910;
        constexpr uintptr_t transformationTurnFactor = 0x39C;
        constexpr uint32_t splitscreenCaptureMode = 0x80000000u;
        constexpr uint32_t forceBattleModeMovement = 0x80u;
        const auto vehicle = driver.vehicle;
        __try {
            if (*(const uintptr_t*)(controller + pawn) != vehicle) {
                clear_forced_battle_movement();
                g_drivingPlayerMove(controller, dt);
                return;
            }
            const auto sim = *(const uintptr_t*)(vehicle + simObj);
            const float turnFactor = sim ? *(const float*)(sim + transformationTurnFactor) : 0.f;
            if (!std::isfinite(turnFactor) || turnFactor <= 0.f || turnFactor > 179.f) {
                clear_forced_battle_movement();
                g_drivingPlayerMove(controller, dt);
                return;
            }
            if (g_forcedBattleMoveVehicle && g_forcedBattleMoveVehicle != vehicle)
                clear_forced_battle_movement();
            if (std::fabs(turn) > 0.f) {
                *(uint32_t*)(vehicle + batmobileFlags) |= forceBattleModeMovement;
                g_forcedBattleMoveVehicle = vehicle;
            } else if (g_forcedBattleMoveVehicle == vehicle) {
                clear_forced_battle_movement();
            }
            const auto worldInfo = *(const uintptr_t*)(controller + worldInfoOff);
            const auto gameInfo = worldInfo ? *(const uintptr_t*)(worldInfo + gameInfoOff) : 0;
            uint32_t savedGameFlags = 0;
            if (gameInfo) {
                savedGameFlags = *(const uint32_t*)(gameInfo + gameFlagsOff);
                *(uint32_t*)(gameInfo + gameFlagsOff) = savedGameFlags | splitscreenCaptureMode;
            }
            struct Rotation { int32_t pitch, yaw, roll; };
            auto& controllerRotation = *(Rotation*)(controller + rotation);
            auto& cameraRotation = *(Rotation*)(battle.camera + OFF_PITCH);
            auto& offset = *(int32_t*)(vehicle + yawOffset);
            const Rotation savedController = controllerRotation, savedCamera = cameraRotation;
            const int32_t savedOffset = offset;
            const Rotation drivingBasis{0, *(const int32_t*)(vehicle + rotation + sizeof(int32_t)), 0};
            controllerRotation = cameraRotation = drivingBasis;
            offset = -static_cast<int32_t>(std::lround(turn * turnFactor / ROT2DEG));
            g_drivingPlayerMove(controller, dt);
            offset = savedOffset;
            // Keep controller yaw aligned with the Batmobile chassis while in Cockpit Battle Mode
            // so Battle Mode dodge, thruster FX, and exit transitions never use a stale background yaw.
            controllerRotation = {savedController.pitch, drivingBasis.yaw, savedController.roll};
            cameraRotation = savedCamera;
            if (gameInfo)
                *(uint32_t*)(gameInfo + gameFlagsOff) = savedGameFlags;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {
            g_forcedBattleMoveVehicle = 0;
            g_cockpitDriver.publish({});
            g_drivingPlayerMove(controller, dt);
        }
    }

    void cockpit_driving_player_move(uintptr_t controller, float dt)
    {
        BattleCamera battle{};
        CockpitDriver driver{};
        float turn = 0;
        if (!battle_camera(cam_base(), battle) || battle.viewpoint != 2 ||
            !g_cockpitDriver.read(driver) || controller != driver.controller || !driver.vehicle ||
            !akvr_gameplay_batmobile_turn(turn)) {
            clear_forced_battle_movement();
            g_drivingPlayerMove(controller, dt);
            return;
        }
        cockpit_driving_player_move_inner(controller, dt, battle, driver, turn);
    }

    void install_cockpit_driving()
    {
        static bool attempted = false;
        if (attempted) return;
        attempted = true;
        const auto base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
        if (!base) return;
        auto* target = reinterpret_cast<void*>(base + 0x2537E0);
        static constexpr unsigned char expected[] = {
            0x48,0x8B,0xC4,0x55,0x56,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57,
            0x48,0x8D,0xA8,0x88,0xFE,0xFF,0xFF,0x48,0x81,0xEC,0x40,0x02,0x00,0x00
        };
        if (std::memcmp(target, expected, sizeof(expected)) != 0) return;
        MH_Initialize();
        if (MH_CreateHook(target, reinterpret_cast<void*>(&cockpit_driving_player_move),
            reinterpret_cast<void**>(&g_drivingPlayerMove)) == MH_OK && MH_EnableHook(target) == MH_OK)
            g_cockpitDriveInstalled.store(true);
    }
    // DIRECTHEAD: optional direct head-pose ABI, kept binary-compatible with the
    // direct-head build so the gaze helper's GetProcAddress keeps resolving.
    struct DirectHeadReference { uint64_t recenter; float rotation[4]; };
    struct DirectHeadSample {
        uint64_t tick, generation, recenter;
        float pitch, yaw, roll, heading;
    };
    static_assert(sizeof(DirectHeadSample) == 40);
    akvr::AtomicSnapshot<DirectHeadReference> g_directHeadReference;
    akvr::AtomicSnapshot<DirectHeadSample> g_directHeadSample;
    std::atomic<uint64_t> g_directHeadRecenter{0};

    bool gaze_camera_eligible()
    {
        return akvr_engine_stereo() && akvr_xr_session_running() && g_htOn && g_htEnable && *g_htEnable &&
            !aim_blocks_fp() && !akvr_gamepad_menu() && (!akvr_xr_pause_live() || ::akvr_radial_wheel_open()) && !akvr_xr_screen_frozen() &&
            !akvr_xr_main_menu_detected() && !akvr_xr_menu_scene();
    }

    // Keep the completed headset view available to native gameplay readers
    // until the next camera calculation begins. The previous stock cache is
    // restored before the camera calculates or rotates its history.
    struct GameplayViewReadback {
        uintptr_t camera = 0;
        late_camera::Pose stock{}, tracked{};
    };
    SRWLOCK g_gameplayViewLock = SRWLOCK_INIT;
    GameplayViewReadback g_gameplayViewReadback;
    // R3rdPersonCamera.ActualCameraRotation (BmSDK), separate from CameraCache.POV.
    constexpr uintptr_t kActualCameraRotation = 2020;
    uintptr_t g_actualViewCamera = 0;
    late_camera::GameplayRotation g_actualView{};

    void restore_actual_view_locked()
    {
        if (!g_actualViewCamera) return;
        __try {
            auto& actual = *reinterpret_cast<late_camera::Rot*>(g_actualViewCamera + kActualCameraRotation);
            g_actualView.restore(actual);
        } __except (EXCEPTION_EXECUTE_HANDLER) {}
        g_actualViewCamera = 0;
    }
    struct GameplayViewUpdate { uintptr_t camera = 0; uint64_t tick = 0, finalizeBeforeUpdate = 0; };
    akvr::AtomicSnapshot<GameplayViewUpdate> g_gameplayViewUpdate;
    struct PauseStockView { uintptr_t camera = 0; late_camera::Pose pose{}; };
    akvr::AtomicSnapshot<PauseStockView> g_pauseStockView;
    static_assert(sizeof(late_camera::Pose) == OFF_FOV - OFF_X);

    void restore_gameplay_view_locked(uintptr_t camera)
    {
        auto& view = g_gameplayViewReadback;
        if (!view.camera || (camera && camera != view.camera)) return;
        __try {
            auto* position = reinterpret_cast<void*>(view.camera + OFF_X);
            auto* rotation = reinterpret_cast<void*>(view.camera + OFF_PITCH);
            if (std::memcmp(position, &view.tracked.position, sizeof(view.tracked.position)) == 0)
                std::memcpy(position, &view.stock.position, sizeof(view.stock.position));
            if (std::memcmp(rotation, &view.tracked.rotation, sizeof(view.tracked.rotation)) == 0)
                std::memcpy(rotation, &view.stock.rotation, sizeof(view.stock.rotation));
        } __except (EXCEPTION_EXECUTE_HANDLER) {}
        view = {};
    }

    void restore_gameplay_view(uintptr_t camera = 0)
    {
        AcquireSRWLockExclusive(&g_gameplayViewLock);
        if (!camera || camera == g_actualViewCamera) restore_actual_view_locked();
        restore_gameplay_view_locked(camera);
        ReleaseSRWLockExclusive(&g_gameplayViewLock);
    }

    bool wants_gameplay_head_view(uintptr_t camera)
    {
        const auto now = GetTickCount64();
        GameplayViewUpdate update{};
        uintptr_t pawn = 0, vehicle = 0;
        return gaze_camera_eligible() && akvr_xr_head_tracking_generation() &&
            akvr_fp_level_view() && !g_fpWheelHeld.load() && !akvr_xr_pause_live() && !native_pause_menu_open() &&
            g_gameplayViewUpdate.read(update) && camera && update.camera == camera &&
            update.tick && now >= update.tick && now - update.tick <= 100 &&
            g_fpPc && g_fpActor && fp_rd(g_fpPc + kControllerPawn, pawn) && pawn == g_fpActor &&
            fp_rd(pawn + kDrivenVehicle, vehicle) && !vehicle;
    }

    void publish_gameplay_head_view(uintptr_t camera, uint64_t finalize, const late_camera::Pose& tracked)
    {
        AcquireSRWLockExclusive(&g_gameplayViewLock);
        restore_gameplay_view_locked(0);
        // If the next game update already entered its camera calculation, keep
        // the stock camera for this frame and try again after its finalize.
        GameplayViewUpdate update{};
        if (akvr_camera_finalize_count() == finalize && wants_gameplay_head_view(camera) &&
            g_gameplayViewUpdate.read(update) && update.finalizeBeforeUpdate != finalize) {
            __try {
                auto* fields = reinterpret_cast<void*>(camera + OFF_X);
                g_gameplayViewReadback.camera = camera;
                std::memcpy(&g_gameplayViewReadback.stock, fields, sizeof(tracked));
                g_gameplayViewReadback.tracked = tracked;
                std::memcpy(fields, &tracked, sizeof(tracked));
            } __except (EXCEPTION_EXECUTE_HANDLER) {
                g_gameplayViewReadback = {};
            }
        }
        if (world_view_trace_enabled()) {
            const auto& stock = g_gameplayViewReadback.stock;
            const float values[12] = {tracked.position.x, tracked.position.y, tracked.position.z,
                tracked.rotation.pitch * ROT2DEG, tracked.rotation.yaw * ROT2DEG, tracked.rotation.roll * ROT2DEG,
                stock.position.x, stock.position.y, stock.position.z,
                stock.rotation.pitch * ROT2DEG, stock.rotation.yaw * ROT2DEG, stock.rotation.roll * ROT2DEG};
            world_view_trace(WorldTraceKind::cache, finalize, -1, camera,
                g_gameplayViewReadback.camera != 0, update.finalizeBeforeUpdate, values);
        }
        ReleaseSRWLockExclusive(&g_gameplayViewLock);
    }

    void publish_gaze(uintptr_t cam)
    {
        const uint64_t generation = gaze_camera_eligible() ? akvr_xr_head_tracking_generation() : 0;
        if (!generation || cam != cam_base()) return;
        GazeSample gaze{GetTickCount64(), generation};
        __try {
            gaze.position[0] = *reinterpret_cast<float*>(cam + OFF_X) + *g_dPosX;
            gaze.position[1] = *reinterpret_cast<float*>(cam + OFF_Y) + *g_dPosY;
            gaze.position[2] = *reinterpret_cast<float*>(cam + OFF_Z) + *g_dPosZ;
            const int32_t yaw = *reinterpret_cast<int32_t*>(cam + OFF_YAW);
            const int32_t pitch = *reinterpret_cast<int32_t*>(cam + OFF_PITCH);
            float right[3], up[3];
            ue3_axes(static_cast<int16_t>(yaw), static_cast<int16_t>(pitch), 0, gaze.direction, right, up);
            gaze.gamePitch = static_cast<int16_t>(*g_bPitch);
            gaze.gameYaw = static_cast<int16_t>(*g_bYaw);
        } __except (EXCEPTION_EXECUTE_HANDLER) { return; }
        for (float value : gaze.position) if (!std::isfinite(value)) return;
        g_gaze.publish(gaze);
        if (akvr_fp_level_view()) world_view_trace_observe_gameplay(gaze.tick);
        if (world_view_trace_enabled()) {
            const float values[12] = {gaze.position[0], gaze.position[1], gaze.position[2],
                gaze.direction[0], gaze.direction[1], gaze.direction[2],
                static_cast<int16_t>(*g_bPitch) * ROT2DEG, static_cast<int16_t>(*g_bYaw) * ROT2DEG,
                static_cast<int16_t>(*g_bRoll) * ROT2DEG};
            world_view_trace(WorldTraceKind::camera, akvr_camera_finalize_count(), -1,
                cam, generation, akvr_fp_level_view(), values);
        }
    }

    void smooth_cb_body(uintptr_t cam);
    void __fastcall smooth_cb(uintptr_t cam)
    {
        smooth_cb_body(cam);
        if (!g_fpActive) { __try { tp_orbit_limit(cam); } __except (EXCEPTION_EXECUTE_HANDLER) {} }   // TPPITCH2: after the smoothing
        // Publish on the game thread as soon as the center-eye rotation is final.
        // Indicator updates can run before Present restores the cache for gameplay.
        if (wants_gameplay_head_view(cam)) {
            AcquireSRWLockExclusive(&g_gameplayViewLock);
            restore_actual_view_locked();
            __try {
                auto& actual = *reinterpret_cast<late_camera::Rot*>(cam + kActualCameraRotation);
                g_actualView.publish(actual, *reinterpret_cast<const late_camera::Rot*>(cam + OFF_PITCH));
                g_actualViewCamera = cam;
            } __except (EXCEPTION_EXECUTE_HANDLER) {}
            ReleaseSRWLockExclusive(&g_gameplayViewLock);
        }
        if (g_gazeOptions.load(std::memory_order_relaxed)) publish_gaze(cam);
    }
    void smooth_cb_body(uintptr_t cam)
    {
        __try
        {
            if (g_worldResetRequested.exchange(false, std::memory_order_acq_rel))
            {
                g_fpTarget = 0; g_fpMesh = 0; g_fpMeshOff = -1; g_fpActor = 0; g_fpMeshVt = 0; g_fpPc = 0;
                g_fpScanAt = 0; g_fpOffOk = false;
                g_pauseStockView.publish({});
                g_fpBobMesh = 0; g_fpBobPawn = 0; g_fpBobController = 0;
                g_fpBobPawnClass = 0; g_fpBobControllerClass = 0; g_fpBobVerified = false;
                g_fpYawPawn = 0; g_fpYawMesh = 0; g_fpYawCamera = 0;
                g_grappleHeading = {};
                g_grappleHeadingPawn = 0;
                g_grappleCameraOffsetValid = false;
                g_grappleTorsoMesh = 0;
                g_grappleBodyAnchor.publish({});
                g_grappleHeadingAt.store(0);
                g_grappleRailExit.publish({});
                g_fpLocomotionBob.reset(); g_fpCrouchBlend.reset();
                g_fpKickHeadRecovery = {};
                g_fpKickHeadingUntil = 0;
                g_fpKickClearanceWeight = 0.f;
                g_fpKickApproachEye = {};
                g_fpKickLandingEye = {};
                g_fpLandingEye.reset();
                g_grappleEye = {};
                g_grappleArmView.publish({});
                g_grappleAccepted.publish({});
                g_fpGlideLevelAt.store(0);
                g_fpGrappling.store(false); g_fpActive.store(false); g_fpActiveAt.store(0); g_fpLevelAt.store(0);
                g_fpHeadHideAllowed.store(true);
                g_fpBlend = 1.0f; g_fpBlendActive = false; g_fpBlendLast.QuadPart = 0;
                g_forcedBattleMoveVehicle = 0;
                clear_fp_view_yaw();
            }
            const auto* nativePosition = reinterpret_cast<const late_camera::Vec*>(cam + OFF_X);
            const auto* nativeRotation = reinterpret_cast<const late_camera::Rot*>(cam + OFF_PITCH);
            g_pauseStockView.publish({cam, {*nativePosition, *nativeRotation}});
            copy_fix(cam);      // AIMHEAD: the get in / out copy of the head taken off
            tilt_smooth(cam);   // SWINGEASE (its own switch; replaced TILTSMOOTH)
            if (g_exOn) exact_head(cam);   // DIVEFIX: the head onto the camera as it will be shown
            float* P = (float*)(cam + OFF_X);
            const float p[3] = { P[0], P[1], P[2] };
            g_smoothApplied[0] = g_smoothApplied[1] = g_smoothApplied[2] = 0.0f;
            {   // FIRSTPERSON: the camera at Batman's head (CAMRESTORE takes it off again for the game, like CAMSMOOTH's part)
                float e[3];
                bool level = false, gliding = false;
                int grappleArmPhase = 0;
                const bool deferred = fp_challenge_deferred() || fp_takedown_deferred();
                const bool pullingOut = deferred && g_fpOn && g_fpActive.load() && g_fpBlend > 0.0f;
                const bool wantEye = (!deferred || pullingOut) && g_fpOn &&
                    !native_pause_menu_open() && !akvr_batarang_remote_camera_active();
                const bool wasGrappleMantle = g_grappleEye.mantle;
                const bool haveEye = wantEye && fp_eye(cam, e, p, level, gliding, grappleArmPhase);
                if (!haveEye) g_grappleEye = {};
                const auto headingNow = GetTickCount64();
                uintptr_t controlledPawn = 0, drivenVehicle = 0;
                const bool headingEligible = haveEye && !deferred && !akvr_gamepad_menu() &&
                    !akvr_xr_pause_live() && !akvr_xr_screen_frozen() && !gliding &&
                    g_fpPc && g_fpActor && fp_rd(g_fpPc + kControllerPawn, controlledPawn) &&
                    controlledPawn == g_fpActor && fp_rd(controlledPawn + kDrivenVehicle, drivenVehicle) &&
                    !drivenVehicle;
                if (!headingEligible || g_grappleHeadingPawn != controlledPawn) {
                    g_grappleHeading = {};
                    g_grappleHeadingPawn = headingEligible ? controlledPawn : 0;
                    g_grappleCameraOffsetValid = false;
                    g_grappleTorsoMesh = 0;
                }
                const bool liveGrapple = late_camera::grapple_tracks_body(grappleArmPhase, g_grappleEye.mantle);
                const auto grapplePress = akvr_gamepad_grapple_press_tick();
                if ((grappleArmPhase == 2 || wasGrappleMantle) && !liveGrapple &&
                    grapplePress == g_grappleHeading.lastPress)
                    g_grappleHeading.windupUntil = g_grappleHeading.holdUntil = 0;
                const bool holdGrappleHeading = headingEligible && g_grappleHeading.update(
                    headingNow, grapplePress, liveGrapple);
                const auto grappleRoot = headingEligible
                    ? *reinterpret_cast<const late_camera::Vec*>(controlledPawn + kPawnLocation) : late_camera::Vec{};
                const bool haveGrappleRoot = headingEligible &&
                    std::fabs(grappleRoot.x) < 1e7f && std::fabs(grappleRoot.y) < 1e7f && std::fabs(grappleRoot.z) < 1e7f;
                if (haveGrappleRoot && level && (!holdGrappleHeading || !g_grappleCameraOffsetValid)) {
                    g_grappleCameraOffset = {e[0]-grappleRoot.x, e[1]-grappleRoot.y, e[2]-grappleRoot.z};
                    g_grappleCameraOffsetValid = true;
                }
                const bool overrideGrapplePose = holdGrappleHeading && haveGrappleRoot && g_grappleCameraOffsetValid;
                if (!overrideGrapplePose) {
                    g_grappleBodyAnchor.publish({});
                    TorsoAnchor torso{};
                    if (headingEligible && level && !holdGrappleHeading && g_fpTorsoAnchor.read(torso) &&
                        torso.pawn == controlledPawn && torso.mesh && torso.tick && headingNow - torso.tick < 100) {
                        const auto yawUnits = static_cast<uint16_t>(*reinterpret_cast<const int32_t*>(controlledPawn + kPawnYaw));
                        const auto basis = late_camera::basis(yawUnits * late_camera::to_rad, 0, 0);
                        g_grappleTorsoOffset = late_camera::transform(basis, {torso.offset[0], torso.offset[1], torso.offset[2]});
                        g_grappleTorsoMesh = torso.mesh;
                    }
                }
                g_grappleHeadingAt.store(holdGrappleHeading ? headingNow : 0);
                if (holdGrappleHeading) {
                    // The native view starts steering on the input frame, before
                    // the pawn's grapple flag or its on-foot camera state settles.
                    g_fpYawAccumulator.heading = static_cast<uint16_t>(g_grappleHeading.yaw);
                    g_fpYawPawn = g_fpActor;
                    g_fpYawMesh = g_fpMesh;
                    g_fpYawCamera = cam;
                    g_fpViewYaw.publish({headingNow, g_grappleHeading.yaw, g_roomSyncApplied.load()});
                } else if (headingEligible && level) {
                    g_grappleHeading.observe(headingNow, camera_view_yaw());
                }
                const bool levelGlide = haveEye && gliding &&
                    akvr_head_pitch_unlink() == 0 && akvr_head_pitch_keep() < .001f;
                g_fpGlideLevelAt.store(levelGlide ? GetTickCount64() : 0);
                if (!grappleArmPhase) g_grappleArmView.publish({});
                if (deferred && !haveEye) {
                    g_fpBlend = 0.0f;
                    g_fpBlendActive = true;
                    g_fpBlendLast.QuadPart = 0;
                    g_fpHeadHideAllowed.store(false, std::memory_order_release);
                }
                if (!haveEye) {
                    g_fpGrappling.store(false);
                    g_fpLocomotionBob.interrupt();
                    clear_fp_view_yaw();
                    if (!deferred) {
                        g_fpBlend = 1.0f;
                        g_fpBlendActive = false;
                        g_fpBlendLast.QuadPart = 0;
                        g_fpHeadHideAllowed.store(true, std::memory_order_release);
                    }
                }
                if (g_charWanted) { float hh[3], oo[3]; const bool ok = fp_body(hh, oo, p); if (ok) { for (int i = 0; i < 3; ++i) { g_charPos[i] = oo[i]; g_charHead[i] = hh[i]; } } g_charOk = ok ? 1 : 0; }   // CHARPOS
                if (haveEye)
                {
                    float s = 1.0f;
                    bool hideHeadNow = true;
                    bool ikReadyNow = true;
                    if (deferred) {
                        g_fpBlendActive = true;
                        LARGE_INTEGER qn, qf; QueryPerformanceCounter(&qn); QueryPerformanceFrequency(&qf);
                        const float bdt = g_fpBlendLast.QuadPart
                            ? std::clamp((float)((double)(qn.QuadPart - g_fpBlendLast.QuadPart) / (double)qf.QuadPart), 0.0f, 0.1f)
                            : 0.016f;
                        g_fpBlendLast = qn;
                        constexpr float kFpExitSeconds = 0.45f;
                        g_fpBlend = (std::max)(0.0f, g_fpBlend - bdt / kFpExitSeconds);
                        if (g_fpBlend <= 0.0f) {
                            g_fpBlendLast.QuadPart = 0;
                            g_fpHeadHideAllowed.store(false, std::memory_order_release);
                            g_fpGrappling.store(false);
                            g_fpLocomotionBob.interrupt();
                            g_fpYawPawn = 0;
                            clear_fp_view_yaw();
                            g_fpActive = false;
                            g_fpActiveAt.store(0);
                            g_fpLevelAt.store(0);
                            goto done_fp_block;
                        }
                        s = g_fpBlend * g_fpBlend * (3.0f - 2.0f * g_fpBlend);
                        hideHeadNow = s >= 0.72f;
                        ikReadyNow = s >= 0.85f;
                    } else if (g_fpBlendActive) {
                        LARGE_INTEGER qn, qf; QueryPerformanceCounter(&qn); QueryPerformanceFrequency(&qf);
                        const float bdt = g_fpBlendLast.QuadPart
                            ? std::clamp((float)((double)(qn.QuadPart - g_fpBlendLast.QuadPart) / (double)qf.QuadPart), 0.0f, 0.1f)
                            : 0.016f;
                        g_fpBlendLast = qn;
                        constexpr float kFpGlideSeconds = 0.55f;
                        g_fpBlend = (std::min)(1.0f, g_fpBlend + bdt / kFpGlideSeconds);
                        s = g_fpBlend * g_fpBlend * (3.0f - 2.0f * g_fpBlend);
                        hideHeadNow = s >= 0.72f;
                        ikReadyNow = s >= 0.85f;
                        if (g_fpBlend >= 1.0f) {
                            g_fpBlendActive = false;
                            g_fpBlendLast.QuadPart = 0;
                        }
                    }
                    g_fpHeadHideAllowed.store(hideHeadNow, std::memory_order_release);
                    g_fpActive = true;
                    g_fpActiveAt.store(GetTickCount64());
                    g_fpLevelAt.store((level && ikReadyNow) ? GetTickCount64() : 0);
                    const auto correction=akvr_roomscale_camera_correction();
                    const bool trackGrappleArms = headingEligible && (holdGrappleHeading || grappleArmPhase != 0);
                    if (overrideGrapplePose) {
                        // The absolute view ignores the ordinary walk blend.
                        // Its first visible release frame must start at weight zero.
                        g_grappleEye.grappleAt = headingNow;
                        g_grappleEye.releaseAt = 0;
                        const auto offset = g_grappleEye.sourceRail && g_grappleEye.railBlendAt &&
                            headingNow >= g_grappleEye.railBlendAt
                            ? late_camera::rail_grapple_offset(g_grappleCameraOffset, g_grappleEye.railDestination,
                                headingNow - g_grappleEye.railBlendAt)
                            : g_grappleCameraOffset;
                        g_grappleEye.offset[0] = offset.x;
                        g_grappleEye.offset[1] = offset.y;
                        g_grappleEye.offset[2] = offset.z;
                        g_grappleEye.sampled = true;
                        const auto anchor = late_camera::add(grappleRoot, offset);
                        e[0] = anchor.x - correction.x;
                        e[1] = anchor.y - correction.z;
                        e[2] = anchor.z;
                        // Replace the whole rendered pose. Cancel the ordinary
                        // position deltas that the epilogue adds after this callback.
                        late_camera::Pose pose{{e[0], e[1], e[2]}, {}};
                        exact_head(cam, true, &pose);
                        const bool railTransition = g_grappleEye.sourceRail && g_grappleEye.railBlendAt != 0;
                        if ((!g_grappleTorsoMesh || railTransition) && g_fpMesh) {
                            const float yaw = static_cast<uint16_t>(g_grappleHeading.yaw) * late_camera::to_rad;
                            const float scale = g_posScale / 100.f;
                            const auto eyeBias = late_camera::transform(late_camera::basis(yaw, 0, 0),
                                {-g_fpFwdCm * scale, -g_fpSideCm.load() * scale, -g_fpUpCm * scale});
                            // A cached torso on a source rail belongs to the
                            // perch. Start from the same eye frame as normal
                            // grapple; the eye blend below moves both together.
                            g_grappleTorsoOffset = late_camera::add(g_grappleCameraOffset, eyeBias);
                            g_grappleTorsoMesh = g_fpMesh;
                        }
                        const late_camera::Vec torsoOffset{
                            g_grappleTorsoOffset.x + offset.x - g_grappleCameraOffset.x,
                            g_grappleTorsoOffset.y + offset.y - g_grappleCameraOffset.y,
                            g_grappleTorsoOffset.z + offset.z - g_grappleCameraOffset.z};
                        g_grappleBodyAnchor.publish({g_grappleTorsoMesh, controlledPawn, headingNow,
                            torsoOffset, g_grappleHeading.yaw});
                        P[0] = pose.position.x - *g_dPosX;
                        P[1] = pose.position.y - *g_dPosY;
                        P[2] = pose.position.z - *g_dPosZ;
                        for (int i = 0; i < 3; ++i) g_smoothApplied[i] = P[i] - p[i];
                        if (ikReadyNow || trackGrappleArms) publish_arm_view(P, &grappleRoot);
                    } else {
                        if (level || levelGlide || holdGrappleHeading) {
                            if (s >= 1.0f) {
                                exact_head(cam, true);
                            } else if (s > 0.0f) {
                                const int32_t tpYaw = *(int32_t*)(cam + OFF_YAW);
                                const int32_t tpPitch = *(int32_t*)(cam + OFF_PITCH);
                                const int32_t tpRoll = *(int32_t*)(cam + OFF_ROLL);
                                exact_head(cam, true);
                                const int32_t fpYaw = *(int32_t*)(cam + OFF_YAW);
                                const int32_t fpPitch = *(int32_t*)(cam + OFF_PITCH);
                                const int32_t fpRoll = *(int32_t*)(cam + OFF_ROLL);
                                const int32_t bYaw = tpYaw + (int32_t)std::lround((int16_t)(uint16_t)(fpYaw - tpYaw) * s);
                                const int32_t bPitch = tpPitch + (int32_t)std::lround((int16_t)(uint16_t)(fpPitch - tpPitch) * s);
                                const int32_t bRoll = tpRoll + (int32_t)std::lround((int16_t)(uint16_t)(fpRoll - tpRoll) * s);
                                *(int32_t*)(cam + OFF_YAW) = bYaw;
                                *(int32_t*)(cam + OFF_PITCH) = bPitch;
                                *(int32_t*)(cam + OFF_ROLL) = bRoll;
                                if (g_bYaw && g_bPitch && g_bRoll) {
                                    InterlockedIncrement(&g_exRecSeq);
                                    g_exRec.y = (int32_t)((uint32_t)bYaw - (uint32_t)*g_bYaw);
                                    g_exRec.p = (int32_t)((uint32_t)bPitch - (uint32_t)*g_bPitch);
                                    g_exRec.r = (int32_t)((uint32_t)bRoll - (uint32_t)*g_bRoll);
                                    InterlockedIncrement(&g_exRecSeq);
                                }
                            }
                        }
                        e[0]-=correction.x; e[1]-=correction.z;
                        for (int i = 0; i < 3; ++i) {
                            const float blended = s < 1.0f ? (p[i] + (e[i] - p[i]) * s) : e[i];
                            P[i] = blended;
                            g_smoothApplied[i] = blended - p[i];
                        }
                        // A rail launch can still be blending the rendered camera.
                        // Arm tracking needs the eye actually drawn for that frame.
                        if (ikReadyNow || trackGrappleArms) publish_arm_view(trackGrappleArms ? P : e);
                    }
                    if (level && ikReadyNow && cam == cam_base() && g_fpPc && g_fpActor)
                        g_lastFpWheelView.publish({cam, g_fpPc, g_fpActor, GetTickCount64(),
                            camera_view_yaw(), {e[0], e[1], e[2]}});
                    if ((ikReadyNow || trackGrappleArms) && grappleArmPhase)
                        g_grappleArmView.publish({g_fpActor, GetTickCount64(), grappleArmPhase});
                    g_smHave = false;
                    return;
                }
                g_fpActive = false;
                g_fpActiveAt.store(0);
                g_fpLevelAt.store(0);
                done_fp_block:;
            }
            if (!g_camSmooth || !(p[0] == p[0])) { g_smHave = false; return; }
            if (!g_smHave)
            {
                for (int i = 0; i < 3; ++i) { g_smPrev[i] = p[i]; g_smVel[i] = 0.0f; g_smCorr[i] = 0.0f; }
                g_smHave = true;
                return;
            }
            float d[3], dev[3];
            for (int i = 0; i < 3; ++i) { d[i] = p[i] - g_smPrev[i]; dev[i] = d[i] - g_smVel[i]; }
            const float step = sqrtf(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
            const float ad = sqrtf(dev[0] * dev[0] + dev[1] * dev[1] + dev[2] * dev[2]);
            const float sp = sqrtf(g_smVel[0] * g_smVel[0] + g_smVel[1] * g_smVel[1] + g_smVel[2] * g_smVel[2]);
            for (int i = 0; i < 3; ++i) g_smPrev[i] = p[i];
            // replayed on JJ's F2 paths first (scratch smsim): jumps 62-72 -> 28-34 a frame, offsets <= ~40, 13-24 events
            // in 80-100 s; the first version froze the speed after a jump and then fired every frame.
            if (step > 400.0f || ad > 120.0f)
            {   // a cut (fast travel, menu shots, a respawn): pass straight through, start again from here
                for (int i = 0; i < 3; ++i) { g_smVel[i] = step > 400.0f ? 0.0f : d[i]; g_smCorr[i] = 0.0f; }
                return;
            }
            for (int i = 0; i < 3; ++i) g_smCorr[i] *= 0.8f;
            const float thr = 8.0f + 0.3f * sp;              // allowed change of step this frame (faster = more)
            if (ad > thr)
            {   // a jump off the path: absorb the part above the allowance, keep tracking the speed
                const float k = thr / ad;
                for (int i = 0; i < 3; ++i)
                {
                    const float devc = dev[i] * k;
                    g_smCorr[i] -= dev[i] - devc;
                    g_smVel[i] += 0.5f * devc;
                }
                InterlockedIncrement(&g_smoothEvents);
            }
            else
                for (int i = 0; i < 3; ++i) g_smVel[i] = 0.5f * g_smVel[i] + 0.5f * d[i];
            for (int i = 0; i < 3; ++i)
            {
                P[i] = p[i] + g_smCorr[i];
                g_smoothApplied[i] = g_smCorr[i];
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { g_smHave = false; g_fpLevelAt.store(0); clear_fp_view_yaw(); }
    }

    // AER stereo: which eye we're rendering this frame (0=left, 1=right, set by xr),
    // and the half eye-separation in world units (depth strength). Tunable ([ / ]).
    // Default 2.5 = the value that felt right on first test (2026-07-24).
    int   g_curEye       = 0;
    float g_stereoHalfUU = 2.5f;

    // LEANBACK (above): P = the first-person eye point just set by smooth_cb; the stub adds g_dPos to it next. Head point = P without the
    // forward push, look = the push's own direction (the game camera's level heading), so with no lean the distance is the push itself.
    // AER: g_dPos carries this eye's offset already. Engine stereo / geo-11 (g_curEye < 0): each eye sits half the eye distance along the
    // drawn camera's right, so the nearer eye (head turned from the heading) is held too - both eyes move alike.
    void fp_lean_clamp(float* P)
    {
        if (!g_dPosX || !g_bYaw || !g_dYaw) return;
        const float yaw = (float)(*g_bYaw) * ROT2DEG * DEG2RAD, lx = cosf(yaw), ly = sinf(yaw), k = g_posScale / 100.0f;
        const float minF = fminf(g_fpLeanMinCm, g_fpFwdCm) * k;
        const float eyeBack = g_curEye < 0 ? fabsf(sinf((float)(*g_dYaw) * ROT2DEG * DEG2RAD)) * 0.5f * akvr_xr_ipd_m() * g_posScale : 0.0f;
        const float s = g_fpFwdCm * k + *g_dPosX * lx + *g_dPosY * ly - eyeBack;
        if (!(s < minF)) return;
        const float c = minF - s;
        P[0] += c * lx; P[1] += c * ly;
        g_smoothApplied[0] += c * lx; g_smoothApplied[1] += c * ly;   // CAMRESTORE takes it off again for the game
        ++g_fpLeanClamps;
    }

    // Shoulder cancel: constant sideways slide of the viewpoint along the camera's
    // right vector, in world units. Cancels Arkham's over-the-shoulder framing so you
    // stand where you're looking. 0 = the game's own framing. Positive = move right.
    float g_shoulderUU = 0.0f;
    // MENUSIDE 2026-10-02 â€” JJ: on the main menu "the camera is looking straight at Batman, with the menu items on the
    // left ... move the camera over to the left a bit so that Batman is more to the right and the menu items are a bit
    // more readable". A slide along the camera's right vector while the main menu is detected (negative = left).
    // MENUSIDE2: JJ - "when you move your head right the camera moves towards Batman in a weird motion" and "Batman's
    // camera needs to be fixed to how it was before": the slide rode the HEAD-turned right vector. Now the game camera's
    // own (base yaw, level) right, and 0 by default (the menu text moves instead: MENUTEXT, earlyres).
    float g_menuSideUU = -35.0f;   // MENUSIDE4: JJ - at -80 "Batman is way off to the right now"
    // MENUSIDE3: a small slide left again, now on the fixed direction (MENUSIDE2); MENUSIDE4: -80 -> -35

    // DECOUPLED PITCH â€” 2026-09-26 (vrframework guide 09 section 7). JJ: correct at
    // eye level, but with the camera lowered or raised high, looking left/right also
    // ROLLS. Head yaw turns about the game world's vertical; with the game camera
    // tilted, that axis is tilted relative to the player's real neck, so a pure head
    // turn arrives with roll. Scaling the game's own pitch toward zero in gameplay
    // makes the virtual vertical the real one. 0 = level (guide default), 1 = old.
    // Menus (screen mode) always keep the game's framing.
    float g_basePitchKeep = 0.0f;
    // PITCHUNLINK 2026-09-26 â€” JJ: "unlink the camera from the pitch so the normal game
    // pitch control works, without the roll as you look left and right" (other mods do
    // it). The roll with the game's tilt kept came from the yaw-axis BLEND below: past
    // 40 deg of camera pitch, head yaw turned about the camera's own tilted up (built for
    // the menu dioramas), which is exactly a rolled horizon. Unlinked = the game's FULL
    // pitch, and head yaw ALWAYS about the world vertical in gameplay:
    //     heading = game heading + head yaw, pitch = game pitch + head pitch, roll = head
    // The rendered horizon can then never roll from a head turn; the stick pitches the
    // view as in the flat game. Cost (why it is a choice, not the default): with the
    // camera tilted, the head's turn is about the virtual vertical rather than the
    // player's tilted-view axis, so near the steep end the scene sweeps slightly
    // rather than sliding. Pole guard below keeps the total short of straight up/down.
    // TIPPED (mode 2) 2026-09-26 â€” JJ, with mode 1: "when the camera is lifted up and
    // pitching down, moving your head left and right causes the camera to roll". That is
    // mode 1's cost, now measured by eye: a head yaw about the world vertical, seen by a
    // camera pitched p, is a yaw of w*cos(p) about the view's up PLUS a roll of w*sin(p)
    // about the view axis (70% of the turn at 45 deg). Mode 2 composes rigidly, the way
    // UEVR does with decoupled pitch off: camera = game heading + game pitch, THEN the
    // whole head rotation in that frame. A head turn is then a pure turn about the view's
    // own up: the picture slides and never rotates. What it costs instead, and why no
    // mode can avoid a cost: the game's tilt becomes a real tilt of the world in front of
    // you, so looking 90 deg to the side shows that world's horizon sloped by the tilt.
    //   0 = level (stick moves the camera height only), 1 = tilt, horizon kept level,
    //   2 = tilt, world tipped (head turns slide cleanly).
    int   g_pitchUnlink = 2;               // TILTBOX: default = follows the game camera (ROLLSIGN-fixed)
    // STICKHEIGHT 2026-09-26 â€” JJ, mode 0: "no roll, but the pitch feels dead". AK's boom
    // already lifts the camera as the stick tilts down (camera traces), but with the view
    // level that lift is easy to miss. Other mods make the stick an obvious height control.
    // Extra lift = -sin(game pitch) x this many metres (at the world scale, via the lean
    // scale), on top of the game's own boom: stick fully down (-55 deg) = +0.82 x value.
    // Mode 0, gameplay only. The view never tilts, so it adds no roll.
    // HEIGHTLIMIT 2026-10-18 (JJ with the decouple tick in the panel: "the camera is going up way too high and also going underneath the
    // floor. It needs to be limited ... check other mods"). Other mods' decoupled pitch (vrframework guide 09 s7: Anvil / Valhalla,
    // Starfield; UEVR) adds NO height - the camera stays where the game's rig puts it, and the game's own collision keeps it out of the
    // floor. Ours added +-2 m x sin(tilt) on top: stick up = the boom already near the ground, then 1.6 m lower = under the floor. Now:
    // never below the game's own camera (lift >= 0), a small rise only (default 0.5 m, max 1.5), eased, none while head-aiming.
    float g_stickHeightM = 1.0f;   // 0.3.1: JJ's landed value
    // TPPITCH 2026-10-18 (JJ: "Don't let the camera come completely over his head. Stop it, like well before that"). AK's camera boom
    // orbits: the further the game camera looks down, the higher it swings, up to right over Batman (about -55 deg).
    // TPPITCH2 2026-10-19 (JJ: "doesn't work at all. The slider does nothing"): handing the game back a limited camera pitch (CAMRESTORE)
    // changed nothing - the boom is built from the controller's own aim rotation, not from the camera we hand back (the turret reads the
    // camera, a different reader). Now in the position domain, independent of the game's internals: the camera sits on its orbit around
    // a pivot on its own view ray (the point of the ray nearest Batman's head); past the limit it is put back on that orbit where it
    // would be at the limit angle (same pivot, same distance: lower and further back) and the view's tilt is limited the same way.
    // Continuous at the limit (no correction there). Third person on foot in play only (Batman found; not first person, menus, the
    // frozen screen, head-aiming). 60 = the game's own.
    float g_tpPitchMax = 58.0f;   // steepest look-down, degrees (0.3.1: JJ's landed value)
    long  g_tpPitchHolds = 0, g_tpNoBody = 0;
    bool tp_limit_on()
    {
        return g_tpPitchMax < 59.5f && !g_fpActive && !g_rbHead &&!akvr_xr_screen_frozen() && !akvr_xr_main_menu_detected() && !akvr_xr_menu_scene();
    }
    void tp_orbit_limit(uintptr_t cam)
    {
        if (!tp_limit_on() || !g_bYaw || !g_bPitch) return;
        g_charWanted = 1;   // CHARPOS: Batman's head every frame from now on
        const float lim = -g_tpPitchMax * (3.14159265f / 180.0f);
        const float yaw = (float)(*g_bYaw) * ROT2DEG * (3.14159265f / 180.0f);
        float pd = fmodf((float)(*g_bPitch) * ROT2DEG, 360.0f); if (pd >= 180.0f) pd -= 360.0f; else if (pd < -180.0f) pd += 360.0f;
        const float pitch = pd * (3.14159265f / 180.0f);
        if (pitch >= lim) return;
        if (!g_charOk) { ++g_tpNoBody; return; }   // no Batman (Batmobile, cutscene): the game's own camera
        float* P = (float*)(cam + OFF_X);
        const float F[3] = { cosf(pitch) * cosf(yaw), cosf(pitch) * sinf(yaw), sinf(pitch) };
        const float L[3] = { cosf(lim) * cosf(yaw), cosf(lim) * sinf(yaw), sinf(lim) };
        const float d = (g_charHead[0] - P[0]) * F[0] + (g_charHead[1] - P[1]) * F[1] + (g_charHead[2] - P[2]) * F[2];
        if (d < 30.0f || d > 3000.0f) return;   // Batman not ahead of the camera on its ray: leave it
        for (int i = 0; i < 3; ++i)
        {
            const float q = P[i] + F[i] * d;            // the pivot on the view ray
            const float nw = q - L[i] * d;               // the same distance back along the limited direction
            g_smoothApplied[i] += nw - P[i];             // CAMRESTORE takes it off again for the game
            P[i] = nw;
        }
        ++g_tpPitchHolds;
    }
    // TPOFFSET 2026-10-18 (JJ: "add some camera controls to third person to allow the camera to be shifted left, right, back, forwards,
    // up and down to taste"): the "where you stand" offsets now always apply (up / forward were tied to the old camera-fix test switch)
    // and move along the GAME camera's heading - level right, level forward, world up - so they never swing with the head.
    // The other two axes of the same camera offset (2026-08-05). Same units, same
    // finalized camera basis: + = up, + = forward (toward what you are looking at).
    float g_offUpUU    = 0.0f;
    float g_offFwdUU   = 0.0f;
    // Master switch for everything the camera gained on 2026-08-05, tied to the panel's
    // "camera fix" tick box so one control reverts the lot. DEFAULT OFF: the shipped
    // default has to be the behaviour we know is good.
    bool  g_camFixOn   = false;

    // ---- CAMERA TRACE -------------------------------------------------------
    // JJ 2026-08-05: spinning and releasing the right stick leaves the camera stopped
    // slightly FORWARD of where it should be, and he asked to log each eye's camera
    // position through a spin so we can analyse it instead of guessing. A ring buffer
    // written every finalize (cheap, no allocation, no I/O on the hot path) and dumped
    // to CSV on a key, so the spin can be performed FIRST and captured after the fact.
    struct TraceRec
    {
        double   t;                      // seconds since the first record
        uint64_t frame;                  // camera-finalize count
        int      eye;                    // -1 centred, 0 left, 1 right
        float    baseYaw;                // the game's OWN heading, degrees
        float    fyaw, fpitch, froll;    // finalized rotation we composed, degrees
        float    camX, camY, camZ;       // the live camera fields as they stand now
        float    dx, dy, dz;             // the position delta we are writing
        float    eyeUU;                  // AER eye offset applied this frame
        float    leanX, leanY, leanZ;    // head lean, metres
        // The head half of the story. Without these the trace shows the camera moving
        // but not what we asked it to do, which is exactly the ambiguity that has made
        // the menu-roll and the off-to-the-right aim impossible to pin down.
        float    headYaw, headPitch, headRoll;   // applied rotation delta from recentre, deg
        float    baseYawRaw, basePitch, baseRoll;// the game's OWN rotator, deg (pre-composition)
        // The DISPLAY side. The camera rotator is now provably exact (final_roll equals
        // head_roll to 4 dp across 8192 frames, no leak from head yaw), so any roll JJ
        // still sees has to be the compositor's half: what the layer pose claims versus
        // what the game actually rendered. These are the other two legs of the old
        // ROLL DIAG triangle â€” head / game / display.
        float    rawHeadYaw, rawHeadPitch, rawHeadRoll;  // absolute head euler, deg
        float    dispRoll;                                // roll of the submitted layer pose, deg
        // THE LAST BLIND SPOT. Everything above is what we ASK for. These three are what
        // the camera fields actually HOLD when read back â€” so if anything re-writes the
        // rotator after our epilogue stub on certain cameras, it shows up here as
        // live_roll disagreeing with final_roll, and nowhere else.
        float    liveYaw, livePitch, liveRoll;
    };
    const int  kTraceCap = 8192;         // ~48 s of both eyes at 85 fps
    TraceRec*  g_trace     = nullptr;
    int        g_traceHead = 0;          // next write slot
    int        g_traceLen  = 0;          // how many are valid
    LARGE_INTEGER g_traceFreq{}, g_traceT0{};

    void trace_record(float eyeUU, float dx, float dy, float dz,
                      float fyaw, float fpitch, float froll)
    {
        if (!g_trace)
        {
            g_trace = (TraceRec*)calloc(kTraceCap, sizeof(TraceRec));
            if (!g_trace) return;
            QueryPerformanceFrequency(&g_traceFreq);
            QueryPerformanceCounter(&g_traceT0);
        }
        LARGE_INTEGER now; QueryPerformanceCounter(&now);
        CameraView v = akvr_camera_read();

        TraceRec& r = g_trace[g_traceHead];
        r.t = g_traceFreq.QuadPart
                ? (double)(now.QuadPart - g_traceT0.QuadPart) / (double)g_traceFreq.QuadPart
                : 0.0;
        r.frame  = g_counter ? *g_counter : 0;
        r.eye    = g_curEye;
        r.baseYaw = g_bYaw ? (float)(*g_bYaw) * ROT2DEG : 0.0f;
        r.fyaw = fyaw * RAD2DEG; r.fpitch = fpitch * RAD2DEG; r.froll = froll * RAD2DEG;
        r.camX = v.x; r.camY = v.y; r.camZ = v.z;
        r.dx = dx; r.dy = dy; r.dz = dz;
        r.eyeUU = eyeUU;
        r.leanX = g_htLX; r.leanY = g_htLY; r.leanZ = g_htLZ;
        r.headYaw = g_htYaw; r.headPitch = g_htPitch; r.headRoll = g_htRoll;
        r.baseYawRaw = r.baseYaw;
        r.basePitch  = g_bPitch ? (float)(*g_bPitch) * ROT2DEG : 0.0f;
        r.baseRoll   = g_bRoll  ? (float)(*g_bRoll)  * ROT2DEG : 0.0f;
        akvr_xr_head_deg(r.rawHeadYaw, r.rawHeadPitch, r.rawHeadRoll);
        r.dispRoll   = akvr_xr_layer_roll();
        r.liveYaw    = v.yaw   * ROT2DEG;
        r.livePitch  = v.pitch * ROT2DEG;
        r.liveRoll   = v.roll  * ROT2DEG;

        g_traceHead = (g_traceHead + 1) % kTraceCap;
        if (g_traceLen < kTraceCap) ++g_traceLen;
    }

    // RE02: wide-render / centre-crop. Render the 16:9 game frame at a wider
    // horizontal FOV so the vertical FOV reaches the headset's ~90Â°, then crop
    // the centre headset-HFOV back out at submit time. Softens horizontally but
    // fills the field of view instead of the 16:9 mail-slot.
    bool  g_wideRender = false;

    // Delta rotation via quaternion composition, NOT Euler subtraction. Subtracting
    // two independently-extracted Euler triples (cur - ref) is only valid when
    // pitch/roll are near zero â€” 3D rotations don't commute, so as soon as pitch is
    // non-level (normal head posture) a pure yaw turn bleeds into an apparent roll.
    // Composing the quaternions first and extracting Euler ONCE from the true delta
    // eliminates that crosstalk. (w,x,y,z) Hamilton product; (w) last in the struct
    // to match XrQuaternionf's (x,y,z,w) member order at the call site.
    struct Quat { float x, y, z, w; };
    inline Quat quat_conj(const Quat& q) { return { -q.x, -q.y, -q.z, q.w }; }
    inline Quat quat_mul(const Quat& a, const Quat& b)
    {
        return {
            a.w*b.x + a.x*b.w + a.y*b.z - a.z*b.y,
            a.w*b.y - a.x*b.z + a.y*b.w + a.z*b.x,
            a.w*b.z + a.x*b.y - a.y*b.x + a.z*b.w,
            a.w*b.w - a.x*b.x - a.y*b.y - a.z*b.z
        };
    }
    // Same formula/convention as xr.cpp's quat_to_euler (must match â€” this is applied
    // to the delta quaternion here rather than the absolute head orientation there).
    void quat_to_euler_ypr(const Quat& q, float& yaw, float& pitch, float& roll)
    {
        float sinp = 2.0f * (q.w*q.x - q.y*q.z);
        pitch = (fabsf(sinp) >= 1.0f) ? copysignf(90.0f, sinp) : asinf(sinp) * (180.0f / 3.14159265f);
        yaw   = atan2f(2.0f*(q.w*q.y + q.x*q.z), 1.0f - 2.0f*(q.x*q.x + q.y*q.y)) * (180.0f / 3.14159265f);
        roll  = atan2f(2.0f*(q.w*q.z + q.x*q.y), 1.0f - 2.0f*(q.z*q.z + q.x*q.x)) * (180.0f / 3.14159265f);
    }

    // --- proper rotation composition (fixes yaw-induced roll) --------------------
    // The additive approach (field += head euler) breaks because rotations don't
    // compose by adding euler components â€” with any base pitch, a head yaw leaks
    // into roll. Instead we build the game's base orientation and the head offset as
    // real orientations, compose them, and decompose ONCE into the game's rotator.
    // Everything uses the freecam-VERIFIED game basis: forward=(cosY cosP, sinY cosP,
    // sinP), right=(-sinY, cosY, 0), up = forwardÃ—right (= +Z level), roll about fwd.
    struct V3 { float x, y, z; };
    inline V3 v_add(V3 a, V3 b) { return { a.x+b.x, a.y+b.y, a.z+b.z }; }
    inline V3 v_scale(V3 a, float s) { return { a.x*s, a.y*s, a.z*s }; }
    inline float v_dot(V3 a, V3 b) { return a.x*b.x + a.y*b.y + a.z*b.z; }
    inline V3 v_cross(V3 a, V3 b) { return { a.y*b.z - a.z*b.y, a.z*b.x - a.x*b.z, a.x*b.y - a.y*b.x }; }
    inline V3 v_norm(V3 a) { float m = sqrtf(v_dot(a,a)); return (m > 1e-6f) ? v_scale(a, 1.0f/m) : a; }
    // Rodrigues: rotate v about unit axis by angle (radians).
    inline V3 v_rot(V3 v, V3 axis, float ang)
    {
        float c = cosf(ang), s = sinf(ang);
        V3 t1 = v_scale(v, c);
        V3 t2 = v_scale(v_cross(axis, v), s);
        V3 t3 = v_scale(axis, v_dot(axis, v) * (1.0f - c));
        return v_add(v_add(t1, t2), t3);
    }
    // Rotate a vector by a quaternion (v' = q v q^-1). Used to find the head's true
    // forward for a decoupled ROLL (swing-twist), instead of the yaw/pitch-coupled
    // Euler roll that breaks stereo when you tilt your head.
    inline V3 quat_rot(const Quat& q, V3 v)
    {
        V3 u{ q.x, q.y, q.z };
        V3 t = v_scale(v_cross(u, v), 2.0f);
        return v_add(v, v_add(v_scale(t, q.w), v_cross(u, t)));
    }
    void build_basis(float yaw, float pitch, float roll, V3& fwd, V3& right, V3& up)
    {
        float cy = cosf(yaw), sy = sinf(yaw), cp = cosf(pitch), sp = sinf(pitch);
        fwd = { cy*cp, sy*cp, sp };
        V3 right0 = { -sy, cy, 0.0f };
        V3 up0 = v_cross(fwd, right0);
        float cr = cosf(roll), sr = sinf(roll);
        right = v_add(v_scale(right0, cr), v_scale(up0, sr));
        up    = v_add(v_scale(up0, cr), v_scale(right0, -sr));
    }
    void decompose_basis(V3 fwd, V3 right, float& yaw, float& pitch, float& roll)
    {
        fwd = v_norm(fwd);

        // GIMBAL LOCK â€” fixed 2026-08-05. JJ: "a couple of cameras during the MENUS
        // that are looking down at Batman â€” when you turn your head side to side, the
        // camera rolls as well. This doesn't happen in game."
        //
        // Taking the heading as atan2(fwd.y, fwd.x) fails when the camera looks nearly
        // straight down: fwd.z -> +-1 leaves fwd.x and fwd.y as noise, so yaw swings
        // wildly, `right0` is built from that swinging yaw, and the roll measured
        // against it swings with it. Turning your head then rolls the world. Gameplay
        // cameras are never that steep, which is exactly why only the menus show it.
        //
        // The heading is still perfectly well defined there â€” it is just carried by the
        // RIGHT vector instead of the forward one. So take it from whichever of the two
        // has more to say: compare their HORIZONTAL magnitudes and use the better
        // conditioned one. No magic threshold, and the two agree when roll is ~0, so
        // switching between them cannot pop.
        // MEASURED AND CORRECTED 2026-08-05 â€” the first version of this compared the two
        // HORIZONTAL magnitudes and took whichever was larger. That is far too eager:
        // the forward's horizontal length is cos(elevation), and the right vector is
        // horizontal whenever roll is small, so the test flipped to the right-vector
        // branch for ANY camera past 45 degrees of pitch â€” nowhere near the singularity
        // it was meant to guard.
        //
        // JJ's own idea caught it: he asked to look around a menu and have the camera
        // rotations compared against his head rotations. On a 60-degree-down menu camera
        // the camera was following his head at only **0.64x in yaw and 0.15x in roll**,
        // while a level camera tracked at 1.00x. I had been explaining that away as
        // geometry. It was this line.
        //
        // The right-vector formula is only valid at roll ~= 0, so it must be reserved for
        // the case where the forward genuinely carries no heading at all: within a couple
        // of degrees of straight up or down. Everywhere else, trust the forward.
        const float hFwd = sqrtf(fwd.x * fwd.x + fwd.y * fwd.y);
        if (hFwd > 0.02f)                       // ~88.9 deg from vertical
            yaw = atan2f(fwd.y, fwd.x);
        else
            yaw = atan2f(-right.x, right.y);   // right == (-sin yaw, cos yaw, 0) at roll 0

        float z = fwd.z; z = z < -1.0f ? -1.0f : (z > 1.0f ? 1.0f : z);
        pitch = asinf(z);
        V3 right0 = { -sinf(yaw), cosf(yaw), 0.0f };
        V3 up0 = v_cross(fwd, right0);
        roll = atan2f(v_dot(right, up0), v_dot(right, right0));
    }
    float wrap_pi(float a) { while (a > 3.14159265f) a -= 6.2831853f; while (a < -3.14159265f) a += 6.2831853f; return a; }
    // DIVEFIX: (yaw + 180, +-180 - pitch, roll + 180) is the same rotation. Past straight down decompose_basis gives
    // that flipped form (yaw and roll 180 away from the base); take whichever form is nearer the base, so the deltas
    // stay small and carry on smoothly through the pole (pitch may then pass -90, which the engine draws as is).
    void euler_nearest(float& y, float& p, float& r, float by, float bp, float br)
    {
        const float ay = y + 3.14159265f, ap = (p < 0.0f ? -3.14159265f : 3.14159265f) - p, ar = r + 3.14159265f;
        const float now = fabsf(wrap_pi(y - by)) + fabsf(wrap_pi(p - bp)) + fabsf(wrap_pi(r - br));
        const float alt = fabsf(wrap_pi(ay - by)) + fabsf(wrap_pi(ap - bp)) + fabsf(wrap_pi(ar - br));
        if (alt < now) { y = ay; p = ap; r = ar; }
    }
    // DIVEFIX (see g_exSeq): the rigid composition of akvr_head_update (TIPPED + ROLLSIGN), done again in the finalize
    // stub onto the camera about to be shown - the game's fresh angle plus copy_fix and tilt_smooth, exactly as they
    // added them to the fields.
    void exact_head(uintptr_t cam, bool level, late_camera::Pose* grapplePose)
    {
        if (!g_bYaw || !g_bPitch || !g_bRoll) return;
        float h[3], q[4];
        late_camera::Vec lean{};
        int32_t exSync = 0;
        for (int tries = 0;; ++tries)
        {
            const LONG s0 = g_exSeq;
            MemoryBarrier();
            memcpy(h, g_exHead, sizeof(h)); memcpy(q, g_exQ, sizeof(q));
            if (grapplePose) lean = {g_exLean[0], g_exLean[1], g_exLean[2]};
            exSync = g_exRoomSync;
            MemoryBarrier();
            if (!(s0 & 1) && s0 == g_exSeq) break;
            if (tries > 64) return;   // the stub's own add stands this frame
            YieldProcessor();
        }
        if (level)
        {
            const auto heading = camera_view_yaw_at(exSync);
            const late_camera::Head head{h[0], h[1], h[2], lean};
            auto rot = late_camera::on_foot_rotation(heading, head);
            if (grapplePose) {
                const float eyeSeparation = g_curEye < 0 ? 0.f : (g_curEye == 1 ? g_stereoHalfUU : -g_stereoHalfUU);
                *grapplePose = late_camera::grapple_pose(grapplePose->position, {}, heading, head, eyeSeparation);
                rot = grapplePose->rotation;
            }
            *(int32_t*)(cam + OFF_YAW) = rot.yaw;
            *(int32_t*)(cam + OFF_PITCH) = rot.pitch;
            *(int32_t*)(cam + OFF_ROLL) = rot.roll;
            InterlockedIncrement(&g_exRecSeq);
            g_exRec.y = (int32_t)((uint32_t)rot.yaw - (uint32_t)*g_bYaw);
            g_exRec.p = (int32_t)((uint32_t)rot.pitch - (uint32_t)*g_bPitch);
            g_exRec.r = (int32_t)((uint32_t)rot.roll - (uint32_t)*g_bRoll);
            memcpy(g_exRec.q, q, sizeof(q));
            InterlockedIncrement(&g_exRecSeq);
            return;
        }
        const int32_t cY = (int32_t)(g_copyApplied[0] / ROT2DEG), cP = (int32_t)(g_copyApplied[1] / ROT2DEG);
        const int32_t tP = (int32_t)(g_tiltApplied / ROT2DEG);
        const int32_t sYaw = (int32_t)((uint32_t)*g_bYaw + (uint32_t)cY);
        const int32_t sPitch = (int32_t)((uint32_t)*g_bPitch + (uint32_t)cP + (uint32_t)tP);
        const int32_t sRoll = *g_bRoll;
        V3 fwd, right, up;
        build_basis((float)sYaw * ROT2DEG * DEG2RAD, (float)sPitch * ROT2DEG * DEG2RAD, (float)sRoll * ROT2DEG * DEG2RAD, fwd, right, up);
        float b2yaw, b2pitch, b2roll; decompose_basis(fwd, right, b2yaw, b2pitch, b2roll);
        euler_nearest(b2yaw, b2pitch, b2roll, (float)sYaw * ROT2DEG * DEG2RAD, (float)sPitch * ROT2DEG * DEG2RAD, (float)sRoll * ROT2DEG * DEG2RAD);   // DIVEFIX2
        V3 bf, br, bu; build_basis(b2yaw, b2pitch, 0.0f, bf, br, bu);
        V3 hf, hr, hu; build_basis(h[0], -h[1], -h[2], hf, hr, hu);   // -gp: PITCH_SIGN note; -gr: ROLLSIGN
        auto toCam = [&](V3 v) { return v_add(v_add(v_scale(bf, v.x), v_scale(br, v.y)), v_scale(bu, v.z)); };
        fwd = v_norm(toCam(hf)); right = v_norm(toCam(hr));
        float fyaw, fpitch, froll; decompose_basis(fwd, right, fyaw, fpitch, froll);
        froll = -froll;                                                // ROLLSIGN: UE3's roll direction
        euler_nearest(fyaw, fpitch, froll, b2yaw, b2pitch, b2roll);
        const float RAD2ROT = 65536.0f / (2.0f * 3.14159265f);
        const int32_t dY = (int32_t)(wrap_pi(fyaw - b2yaw) * RAD2ROT);
        const int32_t dP = (int32_t)(wrap_pi(fpitch - b2pitch) * RAD2ROT);
        const int32_t dR = (int32_t)(wrap_pi(froll - b2roll) * RAD2ROT);
        *(int32_t*)(cam + OFF_YAW)   = (int32_t)((uint32_t)sYaw   + (uint32_t)dY);
        *(int32_t*)(cam + OFF_PITCH) = (int32_t)((uint32_t)sPitch + (uint32_t)dP);
        *(int32_t*)(cam + OFF_ROLL)  = (int32_t)((uint32_t)sRoll  + (uint32_t)dR);
        InterlockedIncrement(&g_exRecSeq);
        g_exRec.y = (int32_t)((uint32_t)cY + (uint32_t)dY);
        g_exRec.p = (int32_t)((uint32_t)cP + (uint32_t)tP + (uint32_t)dP);
        g_exRec.r = dR;
        memcpy(g_exRec.q, q, sizeof(q));
        InterlockedIncrement(&g_exRecSeq);
        ++g_exWrites;
    }
}

// =============================== RE04 Win 1 ============================
// BuildProjectionMatrix convergence patch. Luma's open-source Arkham Knight
// mod points to VA 0x1400104FF (RVA 0x104FF), where the game stores the
// projection jitter and a constant 1.0f scale:
//
//   0x1400104FF  48 89 43 20                 mov [rbx+0x20], rax
//   0x140010503  48 C7 43 2C 00 00 80 3F     mov qword [rbx+0x2C], 1.0f
//
// A sub-pixel NDC offset and a convergence shift are the same operation at
// different sizes. We replace the 12 bytes with a jmp to a cave, load a
// per-eye packed X/Y offset, then run the stolen instructions.
namespace
{
    const uint8_t kProjPat[12] = { 0x48,0x89,0x43,0x20, 0x48,0xC7,0x43,0x2C,0x00,0x00,0x80,0x3F };
    uintptr_t g_projAddr = 0;
    uint8_t*  g_projCave = nullptr;
    uint8_t     g_projOrig[12]{};       // original bytes at BuildProjectionMatrix
    float     g_convergence = 0.0f;

    inline uint64_t pack_floats(float x, float y)
    {
        union { float f; uint32_t u; } ux = { x }, uy = { y };
        return ((uint64_t)uy.u << 32) | ux.u;
    }

    bool akvr_proj_install()
    {
        if (g_projCave) return true;
        uintptr_t target = scan(kProjPat, sizeof(kProjPat));
        if (!target) return false;
        g_projAddr = target;

        uint8_t* cave = alloc_near(target, 0x1000);
        if (!cave) return false;
        g_projCave = cave;

        memcpy(g_projOrig, (void*)target, sizeof(g_projOrig));
        *(uint64_t*)cave = pack_floats(0.0f, 0.0f); // slot at cave+0

        uint8_t* code = cave + 16, *p = code;
        // mov rax, [cave+0]
        *p++ = 0x48; *p++ = 0xA1; *(uint64_t*)p = (uint64_t)cave; p += 8;
        // mov [rbx+0x20], rax   (stolen)
        *p++ = 0x48; *p++ = 0x89; *p++ = 0x43; *p++ = 0x20;
        // mov qword [rbx+0x2C], 1.0f   (stolen)
        *p++ = 0x48; *p++ = 0xC7; *p++ = 0x43; *p++ = 0x2C;
        *(uint32_t*)p = 0; p += 4; *(uint32_t*)p = 0x3F800000; p += 4;
        // jmp back
        *p++ = 0xE9; *(int32_t*)p = (int32_t)((target + 12) - ((uintptr_t)p + 4)); p += 4;

        FlushInstructionCache(GetCurrentProcess(), code, (size_t)(p - code));

        uint8_t patch[12];
        patch[0] = 0xE9;
        *(int32_t*)(patch + 1) = (int32_t)((uintptr_t)code - (target + 5));
        memset(patch + 5, 0x90, 7);
        write_code((void*)target, patch, sizeof(patch));
        return true;
    }

    void akvr_proj_uninstall()
    {
        if (g_projCave && g_projAddr)
        {
            write_code((void*)g_projAddr, g_projOrig, sizeof(g_projOrig));
            g_projCave = nullptr;
            g_projAddr = 0;
        }
    }

    void proj_refresh_jitter()
    {
        if (!g_projCave) return;
        float x = 0.0f;
        if (g_htOn) {
            if (g_curEye == 0) x = g_convergence;
            else if (g_curEye == 1) x = -g_convergence;
        }
        *(uint64_t*)g_projCave = pack_floats(x, 0.0f);
    }
}

void  akvr_head_convergence_add(float d) { akvr_head_convergence_set(g_convergence + d); }
float akvr_head_convergence() { return g_convergence; }
void  akvr_head_convergence_set(float v)
{
    g_convergence = v;
    if (g_convergence < -0.5f) g_convergence = -0.5f;
    if (g_convergence >  0.5f) g_convergence =  0.5f;
    proj_refresh_jitter();
}

// =============================== projVR ================================
// Engine-level square: rewrite the game's PROJECTION to the Quest's FOV instead
// of fighting the render resolution (Mutar / AnvilEngine2VR technique â€” see the
// projection-aspect memory note & vrframework guide 08). BuildProjectionMatrix
// (entry 0xDF before the kProjPat spot) writes horizontal scale to out[0] (m00)
// and vertical to out[5] (m11); their ratio IS the aspect. We MinHook it, let it
// run, and only on the MAIN 16:9 camera (ratio ~0.5625) overwrite m00/m11 with the
// headset's per-eye FOV. xr.cpp then presents the whole frame at that FOV â€” full
// square view, no crop, no wasted render. Depth terms are left untouched.
namespace
{
    using BuildProjFn = void* (*)(void*, float, float, float, float, float, float);
    BuildProjFn oBuildProj = nullptr;
    bool  g_projVR = false;          // rewrite the projection?
    bool  g_projVRHooked = false;
    volatile float g_pvRatio = 0.0f; // last main-camera aspect (m00/m11) â€” diag
    volatile int   g_pvHits  = 0;    // projections rewritten (running) â€” diag
    std::atomic<uint64_t> g_projectionObservations{0}; // independent of rewriting
    volatile float g_pvOrigFov = 0.0f; // game's ORIGINAL horizontal FOV (deg) â€” convention check
    // 2026-08-08: the horizontal-only readout could not distinguish "the vertical
    // rewrite never happened" from "it happened and something undid it" â€” and the
    // image was stretched vertically by ~1.95x, which is exactly the difference
    // between a 16:9 vertical (27.1 deg half) and the headset's (45 deg half).
    // So record BOTH axes, BEFORE and READ BACK AFTER, plus what we rejected.
    volatile float g_pvOrigVFov = 0.0f;  // game's ORIGINAL vertical FOV (deg)
    volatile float g_pvPostFov  = 0.0f;  // read back from the matrix after we wrote it
    volatile float g_pvPostVFov = 0.0f;
    volatile ULONGLONG g_pvCamTick = 0, g_pvOtherTick = 0;   // PAUSELOOK: last main view at / not at the camera FOV
    volatile ULONGLONG g_pvIgnTick = 0;   // PAUSEFOV2: last projection left out of the test (not frame-shaped)
    volatile float g_pvCamFov = 0, g_pvCamRatio = 0, g_pvOtherFov = 0, g_pvOtherRatio = 0, g_pvOtherField = 0, g_pvIgnFov = 0, g_pvIgnRatio = 0;
    volatile int   g_pvSkips    = 0;     // projections seen but NOT matched
    volatile float g_pvSkipFov  = 0.0f;  // HFOV of the widest one we skipped
    volatile float g_pvSkipRatio= 0.0f;

    // PROJTIGHT: every distinct projection shape the game builds (ratio, HFOV), with
    // a count, for the status file â€” so which of them is the radar is a reading.
    struct ProjSeen { float ratio, fov; unsigned n; };
    ProjSeen g_projSeen[12] = {};
    volatile LONG g_projSeenLock = 0;
    void proj_seen(float ratio, float fov)
    {
        if (InterlockedCompareExchange(&g_projSeenLock, 1, 0) != 0) return;   // never block
        int free = -1;
        for (int i = 0; i < 12; ++i)
        {
            if (g_projSeen[i].n && fabsf(g_projSeen[i].ratio - ratio) < 0.005f
                && fabsf(g_projSeen[i].fov - fov) < 0.5f) { ++g_projSeen[i].n; free = -2; break; }
            if (!g_projSeen[i].n && free == -1) free = i;
        }
        if (free >= 0) g_projSeen[free] = { ratio, fov, 1 };
        InterlockedExchange(&g_projSeenLock, 0);
    }

    void* hkBuildProj(void* out, float a1, float a2, float a3, float a4, float a5, float a6)
    {
        void* r = oBuildProj(out, a1, a2, a3, a4, a5, a6);
        if (out)
        {
            float* m = (float*)out;
            float x = m[0], y = m[5];
            if (x > 1e-4f && y > 1e-4f)
            {
                // Which projection is the main camera? Two facts, both measured:
                //  1. This engine hard-locks its camera to 16:9 (bConstrainAspectRatio),
                //     so the main camera builds ratio ~0.5625 EVEN WHEN the frame is
                //     square â€” confirmed 2026-07-27 with a forced 3200x3200 buffer.
                //  2. A frame shape we chose could, in principle, come through as the
                //     frame's own height/width.
                // So accept EITHER band. Keying it only to the backbuffer (as it briefly
                // was) meant that on a square frame nothing matched, projVR silently did
                // nothing, and the 16:9 render got stretched into the square buffer â€” the
                // skew JJ saw. The FOV sanity band keeps shadow/reflection passes out.
                float ratio = x / y;
                // PER-EYE, not the whole source: under geo-11 the source spans both
                // eyes, so its aspect is twice too wide and this band would never match.
                uint32_t bbW = 0, bbH = 0; akvr_xr_eye_image_size(bbW, bbH);
                float want = (bbW && bbH) ? (float)bbH / (float)bbW : 0.5625f;
                float fovDeg = 2.0f * atanf(1.0f / x) * (180.0f / 3.14159265f);
                // PROJTIGHT 2026-09-26 â€” JJ: the Batmobile radar "blinks on and off,
                // randomly, very very quickly". The old band (0.45..0.72) also took
                // any texture-sized render â€” a 1024x720 radar view is 0.703 â€” and
                // rewrote it with the headset FOV and the FULLVIEW offset. The main
                // camera is hard-locked to 16:9 (bConstrainAspectRatio), 0.5625.
                bool sixteenNine = (ratio > 0.55f && ratio < 0.575f);
                proj_seen(ratio, 2.0f * atanf(1.0f / x) * (180.0f / 3.14159265f));
                bool frameShaped = (ratio > want * 0.88f && ratio < want * 1.12f);
                if ((sixteenNine || frameShaped) && fovDeg > 40.0f && fovDeg < 140.0f)
                {
                    // Record the game's original HFOV so we can confirm m00 == 1/tan(halfH).
                    // If this reads a sane ~65-80 deg, the convention is standard and our
                    // rewrite formula is right (so any skew is a FOV-match issue, not layout).
                    g_pvOrigFov  = fovDeg;
                    g_pvOrigVFov = 2.0f * atanf(1.0f / y) * (180.0f / 3.14159265f);
                    g_pvRatio = ratio;
                    g_projectionObservations.fetch_add(1, std::memory_order_relaxed);
                    {   // PAUSELOOK: is the main view still drawn through the player camera (its FOV)? The map
                        // draws from its own camera, so a different FOV means the pause look must not run.
                        float camFov = 0.0f;
                        const uintptr_t cb = cam_base();
                        if (cb) __try { camFov = *(float*)(cb + OFF_FOV); } __except (EXCEPTION_EXECUTE_HANDLER) { camFov = 0.0f; }
                        // PAUSEFOV 2026-10-03 â€” JJ: "the pause menu is appearing in a window again". Since CAMRESTORE
                        // the camera's FOV field holds the GAME's FOV between frames, while the main view is drawn at
                        // the headset FOV the stub writes (F2 23:29: field 55.9, main view 104.0), so a paused view
                        // never matched and the pause fell back to the window. The headset FOV counts as the camera's.
                        const float lockFov = (g_fovAbs && *g_fovAbs && g_aFov) ? *g_aFov : 0.0f;
                        // PAUSEFOV2: JJ's pause F2 (00:45:53) still said "main view through the player camera: no". With
                        // a square eye image the main view (and the map's) is frame-shaped; the 16:9 projections seen
                        // since FOVABS (0.568 at the game's own FOV, from the camera between frames) are not the main
                        // view, so they no longer count as "something else". Diag: the last of each, for the status file.
                        const bool eye169 = want > 0.55f && want < 0.575f;
                        const bool mainShaped = frameShaped || eye169;
                        const bool camMatch = (camFov > 1.0f && fabsf(fovDeg - camFov) < 1.0f) || (lockFov > 1.0f && fabsf(fovDeg - lockFov) < 1.0f);
                        if (camMatch && mainShaped) { g_pvCamTick = GetTickCount64(); g_pvCamFov = fovDeg; g_pvCamRatio = ratio; }
                        else if (mainShaped) { g_pvOtherTick = GetTickCount64(); g_pvOtherFov = fovDeg; g_pvOtherRatio = ratio; g_pvOtherField = camFov; }
                        else { g_pvIgnTick = GetTickCount64(); g_pvIgnFov = fovDeg; g_pvIgnRatio = ratio; }
                    }
                    if (g_projVR)
                    {
                        float hH = 0.86f, hV = 0.86f;
                        akvr_xr_eye_half_fov(hH, hV);
                        if (hH > 0.05f) m[0] = 1.0f / tanf(hH);
                        if (hV > 0.05f) m[5] = 1.0f / tanf(hV);
                        // FULLVIEW: off-centre vertically, so the rows cover the eye's
                        // real up..down (39.4 / 50.6 deg on Quest 3). m[9] is M[2][1] in
                        // UE3's row-vector matrix: ndc_y = (y/z)*m[5] + m[9]. ADDED, not
                        // set, so any temporal-AA jitter already there survives.
                        m[9] += akvr_xr_eye_v_offset();
                        g_pvHits++;
                    }
                    // This is only the hook's output, not proof of the projection
                    // reaching the world draw. Validate changes against the pixels.
                    g_pvPostFov  = 2.0f * atanf(1.0f / m[0]) * (180.0f / 3.14159265f);
                    g_pvPostVFov = 2.0f * atanf(1.0f / m[5]) * (180.0f / 3.14159265f);
                }
                else
                {
                    // The ones we walked past. If the MAIN camera is in here, projVR is
                    // rewriting something else and the picture will never be right.
                    g_pvSkips++;
                    if (fovDeg > g_pvSkipFov) { g_pvSkipFov = fovDeg; g_pvSkipRatio = ratio; }
                }
            }
        }
        return r;
    }
}

// What the SETTINGS asked for, remembered independently of whether the hook exists yet.
// settings_load() runs on the first frame after ImGui is up; akvr_projvr_install() runs
// from the camera install path, which can be LATER. The old code did
// `g_projVR = on && g_projVRHooked`, so a load that arrived first was silently dropped to
// OFF â€” and the next settings_save() then wrote that 0 back over the user's file, making
// the toggle impossible to persist. Remember the wish, apply it when the hook lands.
static bool g_projVRWanted = false;

bool akvr_projvr_install()
{
    if (g_projVRHooked) return true;
    uintptr_t conv = scan(kProjPat, sizeof(kProjPat));   // the mid-function spot
    if (!conv) return false;
    void* target = (void*)(conv - 0xDF);                 // BuildProjectionMatrix entry
    MH_Initialize();                                     // idempotent
    if (MH_CreateHook(target, (void*)&hkBuildProj, (void**)&oBuildProj) != MH_OK) return false;
    if (MH_EnableHook(target) != MH_OK) return false;
    g_projVRHooked = true;
    // The hook exists now â€” honour a setting that arrived before it did.
    if (g_projVRWanted) { g_projVR = true; akvr_xr_set_projvr(true); }
    return true;
}
bool akvr_projvr_ok()  { return g_projVRHooked; }
// PAUSELOOK: the main view was built at the player camera's FOV in the last 0.3 s, and nothing else for 0.6 s.
bool akvr_camera_main_view_live()
{
    const ULONGLONG now = GetTickCount64();
    // PAUSEFOV3 2026-10-03 â€” JJ's pause F2 (01:00:37, "pause test" line): every paused frame builds the player view at
    // the camera's FOV (0.990@69.5) AND a second frame-shaped view at 75.0, so "nothing else for 0.6 s" never held.
    // The player view being drawn is what matters; another view beside it no longer blocks the pause look.
    return g_projVRHooked && now - g_pvCamTick < 300;
}
// PAUSEFOV2: what the pause test saw last ("match 0.990@104.0 12 ms ago | other ... | left out ...")
const char* akvr_camera_main_view_diag()
{
    static char s[256];
    const ULONGLONG now = GetTickCount64();
    auto ago = [&](ULONGLONG t) { return t ? (long long)(now - t) : -1ll; };
    snprintf(s, sizeof(s), "match %.3f@%.1f %lld ms ago | other %.3f@%.1f (field %.1f) %lld ms ago | left out %.3f@%.1f %lld ms ago",
             g_pvCamRatio, g_pvCamFov, ago(g_pvCamTick), g_pvOtherRatio, g_pvOtherFov, g_pvOtherField, ago(g_pvOtherTick),
             g_pvIgnRatio, g_pvIgnFov, ago(g_pvIgnTick));
    return s;
}
// PROJTIGHT: "ratio@HFOVxcount" for every distinct projection the game built.
const char* akvr_projection_seen()
{
    static char s[512];
    int n = 0; s[0] = 0;
    for (int i = 0; i < 12; ++i)
        if (g_projSeen[i].n && n < (int)sizeof(s) - 40)
            n += snprintf(s + n, sizeof(s) - n, "%.3f@%.1fx%u ", g_projSeen[i].ratio, g_projSeen[i].fov, g_projSeen[i].n);
    return s;
}

uint64_t akvr_projection_observation_count()
{
    return g_projectionObservations.load(std::memory_order_relaxed);
}
// Report the WISH, not just the live state, so the panel checkbox and settings_save()
// round-trip what the user asked for even on a frame where the hook isn't up yet.
// (Without this the box reads unticked at startup and saves a 0 over the user's file.)
bool akvr_projvr()     { return g_projVR || g_projVRWanted; }
void akvr_projvr_set(bool on)
{
    g_projVRWanted = on;
    g_projVR = on && g_projVRHooked;
    akvr_xr_set_projvr(g_projVR);   // keep the present side (xr.cpp) in lock-step
}
void akvr_projvr_diag(float& ratio, int& hits, float& origFovDeg)
{
    ratio = g_pvRatio; hits = g_pvHits; origFovDeg = g_pvOrigFov;
}
// Both axes, before and after, plus what we rejected â€” see the note by g_pvOrigVFov.
void akvr_projvr_diag2(float& origH, float& origV, float& postH, float& postV,
                       int& skips, float& skipFov, float& skipRatio)
{
    origH = g_pvOrigFov; origV = g_pvOrigVFov;
    postH = g_pvPostFov; postV = g_pvPostVFov;
    skips = g_pvSkips;   skipFov = g_pvSkipFov; skipRatio = g_pvSkipRatio;
}

// =============================== RE02 ==================================
// True square render â€” defeat the engine's 16:9 aspect LOCK.
//
// Found 2026-07-26 by static analysis (BatmanAK.exe). The black band + skew were
// NOT a viewport-rect problem â€” the Arkham engine hard-constrains the camera to
// 16:9 in its view-setup, so a square buffer just gets a 16:9 slice letterboxed
// into it. The function at VA 0x140112dd0 is that constraint. At its top:
//
//   F6 42 74 01   test byte [rdx+0x74], 1     ; rdx->bConstrainAspectRatio flag
//   48 8B DA      mov  rbx, rdx
//   48 8B F9      mov  rdi, rcx
//   0F 84 rel32   je   0x140112f7e            ; flag OFF -> "not constrained" branch
//   ...           <constrained path: pick 4:3 vs 16:9, letterbox>   (flag ON, today)
//   0x140112f7e:  <not-constrained path: copy the FULL view rect, no letterbox>
//
// The engine ALREADY has an un-constrained path â€” it copies the full viewport rect
// with no 16:9 selection. It's just gated behind the flag, which ships ON. We force
// the `je` to an unconditional `jmp`, so the game always takes the un-constrained
// path and renders at the buffer's true aspect. On a square buffer that's a genuine
// square render (fills it, no black band); the projection reads the same rect, so
// the skew goes with it. One 6-byte in-place patch, no code cave.
namespace
{
    // test byte [rdx+0x74],1 ; mov rbx,rdx ; mov rdi,rcx ; je rel32
    const uint8_t kVpPat[]  = { 0xF6,0x42,0x74,0x01, 0x48,0x8B,0xDA, 0x48,0x8B,0xF9, 0x0F,0x84,0,0,0,0 };
    const bool    kVpMask[] = { 1,1,1,1, 1,1,1, 1,1,1, 1,1,0,0,0,0 };
    uintptr_t g_vpAddr = 0;
    uint8_t   g_vpOrig[6]{};
    bool      g_vpOn = false;

    uintptr_t scan_masked(const uint8_t* pat, const bool* mask, size_t len)
    {
        uint8_t* base; size_t size;
        if (!module_range(base, size)) return 0;
        for (size_t i = 0; i + len <= size; ++i)
        {
            bool ok = true;
            for (size_t j = 0; j < len; ++j)
                if (mask[j] && base[i + j] != pat[j]) { ok = false; break; }
            if (ok) return (uintptr_t)(base + i);
        }
        return 0;
    }
}

bool akvr_vp_square_install()
{
    if (g_vpOn) return true;
    uintptr_t s = scan_masked(kVpPat, kVpMask, sizeof(kVpPat));
    if (!s) return false;

    uintptr_t jeAt   = s + 10;                                   // the 0F 84 (je) opcode
    int32_t   jeRel  = *(int32_t*)(jeAt + 2);
    uintptr_t target = (jeAt + 6) + jeRel;                       // the not-constrained branch

    memcpy(g_vpOrig, (void*)jeAt, sizeof(g_vpOrig));             // 6 bytes: 0F 84 rel32
    uint8_t patch[6];
    patch[0] = 0xE9;                                             // jmp rel32 â€” always un-constrained
    *(int32_t*)(patch + 1) = (int32_t)(target - (jeAt + 5));
    patch[5] = 0x90;                                             // NOP to fill the 6th byte
    write_code((void*)jeAt, patch, sizeof(patch));

    g_vpAddr = s;
    g_vpOn = true;
    return true;
}

bool akvr_vp_square_on() { return g_vpOn; }
uintptr_t akvr_vp_square_addr() { return g_vpAddr; }

// ---- RE02: wide-render / centre-crop ------------------------------------
bool  akvr_head_wide_render() { return g_wideRender; }
void  akvr_head_wide_render_set(bool on) { g_wideRender = on; }

float akvr_head_render_hfov()
{
    float hfov = akvr_xr_headset_hfov_deg();
    if (g_wideRender && hfov > 10.0f)
    {
        float vfov = akvr_xr_headset_vfov_deg();
        if (vfov > 10.0f)
            hfov = 2.0f * atanf(tanf(vfov * 0.5f * DEG2RAD) * (16.0f / 9.0f)) * RAD2DEG;
    }
    return hfov;
}

// HUDSTEADY 2026-09-28 â€” which head pose built the frame the game just finalized. Every
// delta triple handed to the epilogue stub is kept with the headset orientation it came
// from. The stub adds the triple to the game's fresh base and saves that base, so after a
// finalize (camera rotator - saved base) IS the triple that frame used, exactly (compared
// modulo 65536 in case the game normalises the rotator). Written on the Present thread,
// read on the game thread; the newest match wins (a still head repeats triples).
namespace {
    struct DeltaRec { int32_t y, p, r; float q[4]; };
    DeltaRec      g_dRing[32];
    volatile LONG g_dHead = 0;
}
static void head_ring_push(int32_t y, int32_t p, int32_t r, float qx, float qy, float qz, float qw)
{
    DeltaRec& d = g_dRing[g_dHead & 31];
    d.q[0] = qx; d.q[1] = qy; d.q[2] = qz; d.q[3] = qw;
    d.y = y; d.p = p; d.r = r;
    InterlockedIncrement(&g_dHead);
}
// HUDSTEADY2: the newest orientation handed to the stub (what the NEXT finalize will use if
// no Present lands before it).
bool akvr_head_newest_quat(float q[4])
{
    const LONG h = g_dHead;
    if (h <= 0 || !g_htOn) return false;
    memcpy(q, g_dRing[(h - 1) & 31].q, sizeof(float) * 4);
    return true;
}
bool akvr_head_frame_quat(float q[4], int* age)
{
    const uintptr_t b = cam_base();
    if (!b || !g_bYaw || !g_htOn) return false;
    uint32_t cy = 0, cp = 0, cr = 0;
    __try { cy = *(uint32_t*)(b + OFF_YAW); cp = *(uint32_t*)(b + OFF_PITCH); cr = *(uint32_t*)(b + OFF_ROLL); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    const uint32_t dy = (cy - (uint32_t)*g_bYaw) & 0xFFFF, dp = (cp - (uint32_t)*g_bPitch) & 0xFFFF,
                   dr = (cr - (uint32_t)*g_bRoll) & 0xFFFF;
    if (g_exOn || akvr_fp_level_view() || fp_glide_level() || fp_grapple_heading_live() || g_scriptFc == akvr_camera_finalize_count())
    {   // DIVEFIX: the finalize callback wrote the rotation itself (head + the copy fix + the ease)
        ExRec e; LONG s0 = g_exRecSeq; MemoryBarrier(); e = g_exRec; MemoryBarrier();
        if (!(s0 & 1) && s0 == g_exRecSeq && ((uint32_t)e.y & 0xFFFF) == dy && ((uint32_t)e.p & 0xFFFF) == dp && ((uint32_t)e.r & 0xFFFF) == dr)
        { memcpy(q, e.q, sizeof(e.q)); if (age) *age = 0; return true; }
    }
    const LONG h = g_dHead;
    for (int k = 0; k < 32 && k < h; ++k)
    {
        const DeltaRec& d = g_dRing[(h - 1 - k) & 31];
        if (((uint32_t)d.y & 0xFFFF) == dy && ((uint32_t)d.p & 0xFFFF) == dp && ((uint32_t)d.r & 0xFFFF) == dr)
        { memcpy(q, d.q, sizeof(d.q)); if (age) *age = k; return true; }
    }
    return false;
}

bool akvr_head_install()
{
    if (g_htInstalled) return true;
    if (!g_installed && !akvr_camera_install()) return false;
    if (!g_slot || !g_fov.addr) return false;          // need the cave + ModFOV anchor
    g_epiAddr = g_fov.addr + 6;                         // the 5-byte 'mov rbx,[rsp+0x30]'

    uint8_t* cave = (uint8_t*)g_slot;
    g_dYaw   = (int32_t*)(cave + 0x80);
    g_dPitch = (int32_t*)(cave + 0x84);
    g_dRoll  = (int32_t*)(cave + 0x88);
    g_dPosX  = (float*)  (cave + 0x90);
    g_dPosY  = (float*)  (cave + 0x94);
    g_dPosZ  = (float*)  (cave + 0x98);
    g_dFov   = (float*)  (cave + 0x9C);
    g_bFov   = (float*)  (cave + 0xB0);   // FOVABS (0xAC is the enable byte; the stub starts at 0x100)
    g_aFov   = (float*)  (cave + 0xB4);
    g_fovAbs = (int32_t*)(cave + 0xB8);
    g_bYaw   = (int32_t*)(cave + 0xA0);
    g_bPitch = (int32_t*)(cave + 0xA4);
    g_bRoll  = (int32_t*)(cave + 0xA8);
    *g_dYaw = *g_dPitch = *g_dRoll = 0;
    *g_bYaw = *g_bPitch = *g_bRoll = 0;
    *g_dPosX = *g_dPosY = *g_dPosZ = 0.0f;
    *g_dFov = 0.0f;
    *g_bFov = 0.0f; *g_aFov = 0.0f; *g_fovAbs = 0;   // FOVABS
    g_htEnable = (uint8_t*)(cave + 0xAC);   // free slot after g_bRoll(0xA8..0xAC)
    *g_htEnable = 0;                        // start disabled; the byte gates the stub body

    // Stub: preserve rax+flags. ROTATION = compose/overwrite: for each field, save
    // the game's just-written base into the base slot, then overwrite with our
    // precomputed FULL rotator (C++ composes full = baseâˆ˜head off the saved base).
    // LEAN/FOV = still additive (movss/addss). rbx == cam base at the epilogue.
    //
    // The detour is installed ONCE and left in place; turning VR off no longer
    // rewrites live code (that torn write was the exit-VR crash). Instead the stub
    // reads g_htEnable at the top: when 0 it skips straight to the stolen instruction
    // and returns, so a disabled mod is a cheap pass-through with the game's own
    // camera write standing untouched. Flipping the byte is always safe.
    uint8_t* stub = cave + 0x100, * p = stub;
    *p++ = 0x50;                                                    // push rax
    *p++ = 0x9C;                                                    // pushfq
    // if (g_htEnable == 0) goto passthrough;
    *p++ = 0xA0; *(uint64_t*)p = (uint64_t)g_htEnable; p += 8;      // mov al,[g_htEnable]
    *p++ = 0x84; *p++ = 0xC0;                                       // test al,al
    *p++ = 0x0F; *p++ = 0x84;                                       // jz rel32 -> passthrough
    uint8_t* jzDisp = p; *(uint32_t*)p = 0; p += 4;                 //   (displacement patched below)
    auto emit_rot = [&](uint32_t off, int32_t* base, int32_t* delta) {
        *p++ = 0x8B; *p++ = 0x83; *(uint32_t*)p = off; p += 4;          // mov eax,[rbx+off]  (base)
        *p++ = 0xA3; *(uint64_t*)p = (uint64_t)base; p += 8;            // mov [baseSlot],eax
        *p++ = 0xA1; *(uint64_t*)p = (uint64_t)delta; p += 8;           // mov eax,[deltaSlot]
        *p++ = 0x01; *p++ = 0x83; *(uint32_t*)p = off; p += 4;          // add [rbx+off],eax  (ORBITFIX: fresh base + head)
    };
    emit_rot(OFF_YAW,   g_bYaw,   g_dYaw);
    emit_rot(OFF_PITCH, g_bPitch, g_dPitch);
    emit_rot(OFF_ROLL,  g_bRoll,  g_dRoll);
    // CAMSMOOTH: smooth_cb(rbx) - the game's fresh position, before our deltas. Volatile registers saved, stack aligned.
    *p++ = 0x55;                                                    // push rbp
    *p++ = 0x48; *p++ = 0x89; *p++ = 0xE5;                          // mov rbp,rsp
    *p++ = 0x51; *p++ = 0x52;                                       // push rcx; push rdx
    *p++ = 0x41; *p++ = 0x50; *p++ = 0x41; *p++ = 0x51;             // push r8; push r9
    *p++ = 0x41; *p++ = 0x52; *p++ = 0x41; *p++ = 0x53;             // push r10; push r11
    *p++ = 0x48; *p++ = 0x83; *p++ = 0xE4; *p++ = 0xF0;             // and rsp,-16
    *p++ = 0x48; *p++ = 0x81; *p++ = 0xEC; *(uint32_t*)p = 0x80; p += 4;   // sub rsp,0x80
    {
        static const uint8_t xr[6] = { 0x44, 0x4C, 0x54, 0x5C, 0x64, 0x6C };   // [rsp+disp8] with xmm0..5
        for (int i = 0; i < 6; ++i) { *p++ = 0x0F; *p++ = 0x11; *p++ = xr[i]; *p++ = 0x24; *p++ = (uint8_t)(0x20 + 0x10 * i); }   // movups [rsp+..],xmmi
        *p++ = 0x48; *p++ = 0x89; *p++ = 0xD9;                      // mov rcx,rbx
        *p++ = 0x48; *p++ = 0xB8; *(uint64_t*)p = (uint64_t)&smooth_cb; p += 8;   // mov rax,smooth_cb
        *p++ = 0xFF; *p++ = 0xD0;                                   // call rax
        for (int i = 0; i < 6; ++i) { *p++ = 0x0F; *p++ = 0x10; *p++ = xr[i]; *p++ = 0x24; *p++ = (uint8_t)(0x20 + 0x10 * i); }   // movups xmmi,[rsp+..]
    }
    *p++ = 0x48; *p++ = 0x8D; *p++ = 0x65; *p++ = 0xD0;             // lea rsp,[rbp-0x30]
    *p++ = 0x41; *p++ = 0x5B; *p++ = 0x41; *p++ = 0x5A;             // pop r11; pop r10
    *p++ = 0x41; *p++ = 0x59; *p++ = 0x41; *p++ = 0x58;             // pop r9; pop r8
    *p++ = 0x5A; *p++ = 0x59;                                       // pop rdx; pop rcx
    *p++ = 0x5D;                                                    // pop rbp

    // --- positional lean (float) ---
    auto emit_pos = [&](float* slot, uint32_t off) {
        *p++ = 0x48; *p++ = 0xB8; *(uint64_t*)p = (uint64_t)slot; p += 8;      // mov rax, slot
        *p++ = 0xF3; *p++ = 0x0F; *p++ = 0x10; *p++ = 0x00;                    // movss xmm0,[rax]
        *p++ = 0xF3; *p++ = 0x0F; *p++ = 0x58; *p++ = 0x83; *(uint32_t*)p = off; p += 4; // addss xmm0,[rbx+off]
        *p++ = 0xF3; *p++ = 0x0F; *p++ = 0x11; *p++ = 0x83; *(uint32_t*)p = off; p += 4; // movss [rbx+off],xmm0
    };
    *p++ = 0x48; *p++ = 0x83; *p++ = 0xEC; *p++ = 0x10;            // sub rsp,0x10
    *p++ = 0x0F; *p++ = 0x11; *p++ = 0x04; *p++ = 0x24;            // movups [rsp],xmm0
    emit_pos(g_dPosX, OFF_X);
    emit_pos(g_dPosY, OFF_Y);
    emit_pos(g_dPosZ, OFF_Z);
    emit_pos(g_dFov,  OFF_FOV);                                    // FOV += our offset (0 while FOVABS writes it)
    // FOVABS: save the game's own FOV, then (when g_fovAbs) write the headset's
    *p++ = 0x8B; *p++ = 0x83; *(uint32_t*)p = OFF_FOV; p += 4;          // mov eax,[rbx+OFF_FOV]
    *p++ = 0xA3; *(uint64_t*)p = (uint64_t)g_bFov; p += 8;            // mov [g_bFov],eax
    *p++ = 0xA1; *(uint64_t*)p = (uint64_t)g_fovAbs; p += 8;          // mov eax,[g_fovAbs]
    *p++ = 0x85; *p++ = 0xC0;                                         // test eax,eax
    *p++ = 0x74; *p++ = 15;                                           // jz +15 (skip the next two)
    *p++ = 0xA1; *(uint64_t*)p = (uint64_t)g_aFov; p += 8;            // mov eax,[g_aFov]   (9 bytes)
    *p++ = 0x89; *p++ = 0x83; *(uint32_t*)p = OFF_FOV; p += 4;        // mov [rbx+OFF_FOV],eax (6 bytes)
    *p++ = 0x0F; *p++ = 0x10; *p++ = 0x04; *p++ = 0x24;            // movups xmm0,[rsp]
    *p++ = 0x48; *p++ = 0x83; *p++ = 0xC4; *p++ = 0x10;            // add rsp,0x10

    // passthrough: (jz above lands here when the mod is disabled)
    *(uint32_t*)jzDisp = (uint32_t)(p - (jzDisp + 4));             // rel32 from end-of-jz to here
    *p++ = 0x9D;                                                    // popfq
    *p++ = 0x58;                                                    // pop rax
    memcpy(p, (void*)g_epiAddr, 5); p += 5;                         // relocated 'mov rbx,[rsp+0x30]'
    *p++ = 0xE9; *(int32_t*)p = (int32_t)((g_epiAddr + 5) - ((uintptr_t)p + 4)); p += 4;  // jmp back
    FlushInstructionCache(GetCurrentProcess(), stub, (size_t)(p - stub));

    // The 5-byte detour we'll swap in at the epilogue when head-tracking is ON.
    memcpy(g_epiOrig, (void*)g_epiAddr, 5);
    g_epiJmp[0] = 0xE9;
    *(int32_t*)(g_epiJmp + 1) = (int32_t)((uintptr_t)stub - (g_epiAddr + 5));

    g_htInstalled = true;
    // 2026-07-25: convergence patch DISABLED. akvr_proj_install() writes a 12-byte
    // patch into BuildProjectionMatrix (live game code) â€” the strongest remaining
    // crash suspect and, per JJ, VR worked before this "convergence thing" existed.
    // Left out entirely; the convergence slider is now a no-op (proj_refresh_jitter
    // early-returns while g_projCave is null). Re-enable only with a safer install.
    // akvr_proj_install();

    // projVR: install the projection-rewrite hook now (dormant â€” g_projVR defaults
    // OFF, so nothing is rewritten until the "square view (projection)" toggle). This
    // is a clean MinHook whole-function detour, NOT the crashy inline convergence patch.
    akvr_projvr_install();
    return true;
}

namespace {
    // Turn head-tracking on/off. The detour into the stub is written into live game
    // code exactly ONCE (the first time we enable) and then left there forever â€”
    // rewriting it back out on every VR-exit was the torn-write that popped the
    // "Fatal error!" box. After that first install, on/off is just a data byte the
    // stub reads at its top, which can never tear.
    void head_apply(bool on)
    {
        if (!g_htInstalled) return;
        if (on && !g_epiPatched) { write_code((void*)g_epiAddr, g_epiJmp, 5); g_epiPatched = true; }
        if (g_htEnable) *g_htEnable = on ? 1 : 0;
    }
}

void akvr_head_recenter()
{
    akvr_gameplay_recenter();
    akvr_roomscale_recenter();
    akvr_arm_ik_recenter();
    float y, p, r, px, py, pz; akvr_xr_head_pose(y, p, r, px, py, pz);
    akvr_xr_head_quat(g_refQx, g_refQy, g_refQz, g_refQw);
    // Keep the heading only â€” see g_refYawDeg.
    {
        Quat rq{ g_refQx, g_refQy, g_refQz, g_refQw };
        float ry, rp, rr; quat_to_euler_ypr(rq, ry, rp, rr);
        g_refYawDeg = ry;
        const auto recenter = g_directHeadRecenter.fetch_add(1) + 1;
        g_directHeadReference.publish({recenter, {rq.x, rq.y, rq.z, rq.w}});
    }
    g_refPX = px; g_refPY = py; g_refPZ = pz;
    g_roomSyncTotal.store(g_roomSyncApplied.load(std::memory_order_acquire), std::memory_order_release);
    akvr_xr_hud_reanchor();   // HUDWORLD: the room-fixed HUD hangs in front of this new straight ahead
}

void akvr_head_toggle()
{
    if (!g_htOn)
    {
        if (akvr_freecam_on()) akvr_freecam_toggle();   // mutually exclusive with freecam
        if (!akvr_head_install()) return;
        akvr_head_recenter();
        // Seed FULL + base rotator from the live camera so the first overwrite is a
        // no-op (head delta is 0 at recenter) â€” otherwise the stub would snap the
        // camera to a zero orientation on frame 1.
        CameraView v = akvr_camera_read();
        if (v.valid)
        {
            *g_bYaw = v.yaw;
            *g_bPitch = v.pitch;
            *g_bRoll = v.roll;
        }
        *g_dYaw = *g_dPitch = *g_dRoll = 0;   // ORBITFIX: delta slots, zero = game's own angle
        *g_dPosX = *g_dPosY = *g_dPosZ = 0.0f;
        *g_dFov = 0.0f; if (g_fovAbs) *g_fovAbs = 0;   // FOVABS
        head_apply(true);
        g_htOn = true;
    }
    else
    {
        g_exOn = false;   // DIVEFIX
        head_apply(false);
        // Do NOT unpatch the projection hook here. Removing live code was the crash
        // (see write_code) and it isn't needed: with head-tracking off the cave's
        // offset slot is set to 0 below, which makes the patch a no-op â€” the game
        // gets exactly the zero jitter it would have written itself. The patch only
        // comes out at process shutdown.
        if (g_dYaw) { *g_dYaw = *g_dPitch = *g_dRoll = 0; *g_dPosX = *g_dPosY = *g_dPosZ = 0.0f; *g_dFov = 0.0f; if (g_fovAbs) *g_fovAbs = 0; }
        g_htOn = false;
        proj_refresh_jitter();   // g_htOn now false -> writes 0 into the cave slot
    }
}

namespace {
    // PAUSELOOK 2026-09-30 â€” JJ: "the pause screen in Sekiro now stays in full 360 view and places the pause menu
    // window on top. Can we do that with this one instead of cutting to a scaled down window floating in black
    // space?" AK's pause stops the camera finalize (so the stub never adds the head), but the renderer keeps
    // building the main view every frame (mode trace: proj_hits 2 per frame through the whole pause) from the
    // camera's view fields - the fields freecam writes. While xr.cpp reports a live pause, write them here each
    // Present exactly as the stub would: the game's last own rotator (saved by the stub) + the head delta, and the
    // position the last finalize left minus the lean it carried, plus the lean now. SKVR's PAUSELOOK (run 91) is
    // the same idea, confirmed there. Only after 2 Presents without a finalize, so it never races the game.
    bool     g_pauseWriting = false;
    float    g_pauseBase[3] = {};
    uintptr_t g_fixedPauseCamera = 0;
    late_camera::Pose g_fixedPauseView{};
    uint64_t g_pauseFc = 0;
    int      g_pauseStill = 0;
    long     g_pauseWrites = 0;
    void pause_look_write()
    {
        const uint64_t fc = akvr_camera_finalize_count();
        g_pauseStill = fc == g_pauseFc ? g_pauseStill + 1 : 0;
        g_pauseFc = fc;
        const uintptr_t b = cam_base();
        const bool nativePause = native_pause_menu_open();
        if (!nativePause) g_fixedPauseCamera = 0;
        const bool wheel = !nativePause && b && g_heldFpWheelView.camera == b;
        // PAUSEEDGE: from the first Present without a finalize (it was 2), whenever a pause could be starting
        if (!(nativePause || wheel || akvr_xr_pause_live() || akvr_xr_pause_candidate()) ||
            g_pauseStill < 1 || !b) { g_pauseWriting = false; return; }
        __try
        {
            if (!g_pauseWriting)
            {
                const bool own = g_restoredFc == fc && !g_rbBattle;
                g_pauseBase[0] = *(float*)(b + OFF_X) - (own ? 0.0f : *g_dPosX);
                g_pauseBase[1] = *(float*)(b + OFF_Y) - (own ? 0.0f : *g_dPosY);
                g_pauseBase[2] = *(float*)(b + OFF_Z) - (own ? 0.0f : *g_dPosZ);
                g_pauseWriting = true;
            }
            if (wheel) memcpy(g_pauseBase, g_heldFpWheelView.eye, sizeof(g_pauseBase));
            late_camera::Rot baseRotation{*g_bPitch, *g_bYaw, *g_bRoll};
            PauseStockView stock{};
            if (nativePause && g_fixedPauseCamera != b && g_pauseStockView.read(stock) && stock.camera == b) {
                const auto root = *reinterpret_cast<const late_camera::Vec*>(g_fpActor + kPawnLocation);
                auto position = stock.pose.position;
                baseRotation = stock.pose.rotation;
                const float distance = std::hypot(root.x - position.x, root.y - position.y);
                if (distance < 90.f || distance > 550.f) {
                    const float yaw = static_cast<int16_t>(baseRotation.yaw) * ROT2DEG * DEG2RAD;
                    position.x = root.x - 270.f * cosf(yaw);
                    position.y = root.y - 270.f * sinf(yaw);
                }
                if (position.z < root.z + 45.f || position.z > root.z + 280.f ||
                    distance < 90.f || distance > 550.f) {
                    position.z = root.z + 115.f;
                    const float dx = root.x - position.x, dy = root.y - position.y;
                    baseRotation.yaw = static_cast<int32_t>(atan2f(dy, dx) / (ROT2DEG * DEG2RAD));
                    baseRotation.pitch = static_cast<int32_t>(atan2f(root.z + 65.f - position.z,
                        std::hypot(dx, dy)) / (ROT2DEG * DEG2RAD));
                    baseRotation.roll = 0;
                }
                baseRotation.roll = 0;
                g_fixedPauseView = {position, baseRotation};
                g_fixedPauseCamera = b;
            }
            if (nativePause) {
                if (g_fixedPauseCamera != b) {
                    baseRotation.roll = 0;
                    g_fixedPauseView = {{g_pauseBase[0], g_pauseBase[1], g_pauseBase[2]}, baseRotation};
                    g_fixedPauseCamera = b;
                }
            }
            late_camera::Pose view = nativePause ? g_fixedPauseView :
                late_camera::Pose{{g_pauseBase[0], g_pauseBase[1], g_pauseBase[2]}, baseRotation};
            // Keep the third-person base fixed. The stereo world still needs a fresh view for every head pose.
            if (!nativePause || akvr_xr_pause_look()) {
                view.rotation.yaw   = (int32_t)((uint32_t)view.rotation.yaw   + (uint32_t)*g_dYaw);
                view.rotation.pitch = (int32_t)((uint32_t)view.rotation.pitch + (uint32_t)*g_dPitch);
                view.rotation.roll  = (int32_t)((uint32_t)view.rotation.roll  + (uint32_t)*g_dRoll);
                view.position.x += *g_dPosX;
                view.position.y += *g_dPosY;
                view.position.z += *g_dPosZ;
            }
            std::memcpy(reinterpret_cast<void*>(b + OFF_X), &view, sizeof(view));
            // PAUSEFOV: the paused world at the headset FOV, as the stub would draw it (CAMRESTORE left the game's own)
            if (g_fovAbs && *g_fovAbs && g_aFov && *g_aFov > 10.0f) *(float*)(b + OFF_FOV) = *g_aFov;
            ++g_pauseWrites;
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { g_pauseWriting = false; }
    }
}
long akvr_camera_pause_writes() { return g_pauseWrites; }
bool akvr_camera_native_pause_open() { return native_pause_menu_open(); }
// PAUSESTAMP 2026-10-09 (JJ: "when in the pause screen or the weapon wheel screen, looking around causes the world to
// flicker"): the game camera stops there, so the finalize count - the stamp that pairs each picture with the head pose it
// was drawn from (POSESTAMP) - stopped too: every paused picture carried the same stamp, the pose matched grew 1, 2 ... 30
// frames old, then fell back to the fixed geo-11 delay 2 (engine stereo's exact delay is 1). Each pause-look write
// puts the CURRENT head into the camera exactly as a finalize would, so it counts as one.
uint64_t akvr_camera_write_count() { return akvr_camera_finalize_count() + (uint64_t)g_pauseWrites; }

void akvr_head_update()
{
    const uintptr_t gameplayCamera = cam_base();
    if (!wants_gameplay_head_view(gameplayCamera)) restore_gameplay_view();
    if (!g_htOn || !g_dYaw || !akvr_xr_session_running()) {
        g_heldFpWheelView = {};
        g_fpWheelHeld.store(false);
    }
    if (!g_htOn || !g_dYaw) { g_pauseWriting = false; g_exOn = false; return; }
    if (!akvr_xr_session_running())
    {   // pass base through unchanged (FULL rotator = base, so the overwrite is a
        // no-op) and drop the additive lean/fov â€” never write 0 rotation or the
        // stub would snap the camera to a zero orientation.
        *g_dYaw = *g_dPitch = *g_dRoll = 0;   // ORBITFIX: zero delta = the game's own angle
        *g_dPosX = *g_dPosY = *g_dPosZ = 0.0f; *g_dFov = 0.0f; if (g_fovAbs) *g_fovAbs = 0; g_pauseWriting = false; g_exOn = false; return; }

    // CAMRESTORE: what the stub added at the finalize that just ran (the slots are rewritten below)
    const uint64_t rsFc = akvr_camera_finalize_count();
    refresh_fp_wheel_view();
    const bool fpWheel = g_fpWheelHeld.load();
    const bool fpFraming = g_fpActive.load() || fpWheel;
    const float rsPos[3] = { *g_dPosX + g_smoothApplied[0], *g_dPosY + g_smoothApplied[1], *g_dPosZ + g_smoothApplied[2] };   // + CAMSMOOTH
    const bool rsFovAbs = g_fovAbs && *g_fovAbs != 0;
    const float rsCopy[2] = { g_copyApplied[0], g_copyApplied[1] };   // AIMHEAD
    const float rsTilt = g_tiltApplied;                               // SWINGEASE
    float y, p, r, px, py, pz; akvr_xr_head_pose(y, p, r, px, py, pz);
    float qx, qy, qz, qw; akvr_xr_head_quat(qx, qy, qz, qw);

    // --- rotation: proper composition (base âˆ˜ head), NOT euler add ---------------
    // Adding head euler to the game's rotator fields leaks yaw into roll whenever the
    // base is pitched (confirmed in-game). Instead: rebuild the game's pure base
    // orientation (saved by the stub last finalize), turn it by the head â€” yaw about
    // world up, then pitch and roll about the camera's own axes â€” decompose ONCE,
    // and write the FULL rotator.
    float byaw   = (float)(*g_bYaw)   * ROT2DEG * DEG2RAD;
    float bpitch = (float)(*g_bPitch) * ROT2DEG * DEG2RAD;
    float broll  = (float)(*g_bRoll)  * ROT2DEG * DEG2RAD;
    V3 fwd, right, up; build_basis(byaw, bpitch, broll, fwd, right, up);
    float b2yaw, b2pitch, b2roll; decompose_basis(fwd, right, b2yaw, b2pitch, b2roll);   // base reference
    // DIVEFIX2 2026-10-05 â€” JJ with DIVEFIX: "the camera still seems to flip out when doing a high dive". F2 23:07:
    // the game's OWN pitch goes past straight down in a dive (-90.5 .. -93.1; the -71.4 "limit" was only the traces
    // we had), and each crossing is a 175-180 deg one-frame step in the shown view (t 226.27, 272.77, 295.97, 298.06).
    // Past -90 decompose_basis returns the base as (yaw + 180, -89, roll 180); the rigid composition builds the base
    // frame from yaw/pitch only, so that roll 180 was dropped and the world turned upside down. Keep the base in the
    // game's own form (the nearest one), which build_basis handles past the pole.
    euler_nearest(b2yaw, b2pitch, b2roll, byaw, bpitch, broll);
    // TPPITCH2: the view's tilt limited like the camera's orbit (only matters when the view follows the game's tilt)
    const float b2pitchV = tp_limit_on() && g_charOk && b2pitch < -g_tpPitchMax * DEG2RAD ? -g_tpPitchMax * DEG2RAD : b2pitch;
    const bool fpLevel = fpWheel || akvr_fp_level_view() || fp_glide_level() || fp_grapple_heading_live();

    // Head offset: strip ONLY the recenter heading (delta = Ry(-refYaw) * cur), which
    // leaves pitch/roll gravity-absolute â€” see g_refYawDeg. Note neither plain
    // quaternion order works here: conj(ref)*cur leaks a recentre pitch into yaw, and
    // cur*conj(ref) leaks a recentre yaw into roll. Removing just the heading is the
    // only form that keeps all three axes clean.
    Quat cur{ qx, qy, qz, qw };
    // Transfer the full physical turn into the native heading. Moving the tracking
    // reference by the same angle keeps the rendered orientation continuous.
    {
        int32_t fpYawDummy = 0;
        FpRedirectHeading redirect{};
        const bool syncEligible = fpLevel && !fpWheel && !fp_glide_level() && !fp_grapple_heading_live() && !g_fpGrappling.load() && read_fp_view_yaw(fpYawDummy) &&
            !read_fp_redirect_heading(g_fpActor, redirect) &&
            !akvr_xr_screen_frozen() && !akvr_xr_pause_live() &&
            !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected() &&
            !akvr_gamepad_menu() && akvr_xr_head_tracking_generation() &&
            !g_rbHead && !akvr_gadget_aiming_now() && akvr_gamepad_left_trigger_ms() >= 300;
        if (syncEligible) {
            const float preHalf = -g_refYawDeg * DEG2RAD * 0.5f;
            const Quat preInv{ 0.0f, sinf(preHalf), 0.0f, cosf(preHalf) };
            float preY, preP, preR;
            quat_to_euler_ypr(quat_mul(preInv, cur), preY, preP, preR);
            const float rawYawDeg = YAW_SIGN * preY;
            const auto stepRot = late_camera::physical_turn_units(rawYawDeg);
            if (stepRot != 0) {
                const float actualDeg = (float)stepRot * ROT2DEG;
                g_refYawDeg += YAW_SIGN * actualDeg;
                while (g_refYawDeg >  180.0f) g_refYawDeg -= 360.0f;
                while (g_refYawDeg < -180.0f) g_refYawDeg += 360.0f;
                DirectHeadReference ref{};
                if (g_directHeadReference.read(ref) && ref.recenter) {
                    const float half = YAW_SIGN * actualDeg * DEG2RAD * 0.5f;
                    const Quat ry{ 0.0f, sinf(half), 0.0f, cosf(half) };
                    const Quat oldQ{ ref.rotation[0], ref.rotation[1], ref.rotation[2], ref.rotation[3] };
                    const Quat newQ = quat_mul(ry, oldQ);
                    g_directHeadReference.publish({ref.recenter, {newQ.x, newQ.y, newQ.z, newQ.w}});
                }
                g_roomSyncTotal.fetch_add(stepRot, std::memory_order_release);
            }
        }
    }
    float refHalf = -g_refYawDeg * DEG2RAD * 0.5f;
    Quat refYawInv{ 0.0f, sinf(refHalf), 0.0f, cosf(refHalf) };   // OpenXR +Y is up
    Quat delta = quat_mul(refYawInv, cur);
    // Euler yaw/pitch/roll of the head delta. Roll here is the Tait-Bryan roll (the LAST
    // rotation) â€” it is exactly zero for a pure yaw+pitch, so it does NOT introduce a false
    // roll when you look up/down and turn (the swing-twist version did). The stereo-on-roll
    // fix lives on the eye-offset side (built from -froll below), not here.
    float hy, hp, hr; quat_to_euler_ypr(delta, hy, hp, hr);
    if (g_gazeOptions.load(std::memory_order_relaxed) & AKVR_GAZE_DIRECT_HEAD) {
        DirectHeadReference ref{};
        const auto tracking = akvr_xr_head_tracking_generation();
        if (tracking && g_directHeadReference.read(ref) && ref.recenter) {
            const Quat neutral{ref.rotation[0], ref.rotation[1], ref.rotation[2], ref.rotation[3]};
            float yaw, pitch, roll;
            quat_to_euler_ypr(quat_mul(quat_conj(neutral), cur), yaw, pitch, roll);
            g_directHeadSample.publish({GetTickCount64(), tracking, ref.recenter,
                -PITCH_SIGN * pitch, YAW_SIGN * yaw, ROLL_SIGN * roll, 0.f});
        }
    }
    g_htYaw = YAW_SIGN * hy; g_htPitch = PITCH_SIGN * hp; g_htRoll = ROLL_SIGN * hr;   // overlay/diag

    // SCREEN MODE NOW ACTUALLY FREEZES THE CAMERA â€” 2026-08-05.
    //
    // F2 captures of the save-game screen settled a very long hunt: the 2D menu panel is
    // pixel-identical between a head-left and a head-right shot, while Batman swings
    // across the frame and rotates. A moving 3D scene behind a pinned overlay is what JJ
    // was reading as "roll", and no correction to the camera maths could ever fix it â€”
    // the maths was right (verified 1:1 on all three axes, and the game keeps what we
    // write). The camera simply should not be head-driven on a menu.
    //
    // F6 only ever changed the DISPLAY (head-pinned vs world-fixed layer, and the screen
    // FOV scale). It never stopped head rotation reaching the camera, which is why JJ
    // reported it "just removes the stereo" and did nothing for the roll. That was a
    // wrong assumption of mine about our own switch, tested twice.
    //
    // So: in screen mode the head contributes NOTHING to the camera â€” no rotation, no
    // lean. The game's own framing is left exactly as it drew it and the picture hangs
    // still in the world for you to look around. The FOV lock below is deliberately left
    // alone, because that is what F11 disturbs and why F11 "zooms in" instead of being a
    // clean test.
    const bool screenFrozen = !fpWheel && akvr_xr_screen_frozen();   // SCREENTRACK: F6-style screen may keep the head
    if (screenFrozen) g_htYaw = g_htPitch = g_htRoll = 0.0f;
    float gy = g_htYaw * DEG2RAD, gp = g_htPitch * DEG2RAD, gr = g_htRoll * DEG2RAD;
    // History kept because it explains why the terms are what they are: head yaw must
    // turn about the real-world vertical (your neck does), and head pitch about the
    // world-HORIZONTAL right rather than a rolled camera's own right â€” pitching about a
    // tilted right leaked roll into the view on menu cameras ("looking up/down also
    // rotates the head, only on the menu", 2026-07-26). Both properties survive below;
    // what changed is WHAT those rotations are applied to.
    //
    // REBUILT 2026-08-05 â€” the menu spin, fixed properly rather than traded away.
    //
    // The old construction rotated the ALREADY-PITCHED forward about world up. That is
    // fine while the camera is near level, but a menu camera pitched 60 deg down gets
    // swept around a CONE, and a cone sweep is image rotation â€” so turning your head
    // spun the picture. Measured: with the head turned but not rolled, the reported roll
    // stayed ~0 (the composition was innocent), yet the view visibly rotated, because the
    // rotation was in the forward vector's path, not in the roll term.
    //
    // JJ pushed back on "world up vs camera up, pick your poison" and he was right â€”
    // that was a false choice. The camera's PITCH is FRAMING, not the player's body
    // orientation: your body stays upright while the camera looks down at Batman. So the
    // head must be composed in a LEVEL frame built from the camera's HEADING alone, and
    // the camera's framing pitch applied afterwards.
    //
    // Head pitch and camera pitch are both rotations about the same horizontal right
    // axis once the heading is settled, so they COMMUTE and simply add. The whole thing
    // collapses to three scalars â€” no vector gymnastics, no cone, no axis to choose:
    //
    //     heading = base heading + head yaw     (about world up, always level)
    //     pitch   = base pitch   + head pitch   (about the horizontal right)
    //     roll    = head roll only              (base tilt still dropped, as before)
    //
    // Checks: head at rest reproduces the game's framing exactly; a head turn under a
    // 60 deg-down camera now PANS across the scene at constant tilt with the horizon
    // level and no spin; and with a near-level camera it is arithmetically what the old
    // path produced, so gameplay is unchanged.
    // THE YAW AXIS â€” the real regression, identified 2026-08-05 from JJ's description
    // "it's Batman looking down at him, and everything around him is black".
    //
    // On 2026-07-25 head yaw was moved from the camera's OWN up axis to the WORLD
    // vertical, to stop the horizon tipping during gameplay. That was right for
    // gameplay and wrong for these menu cameras, and JJ remembered them working before.
    //
    // The two axes do completely different things to a camera pointing 60 deg down:
    //   * about the WORLD vertical -> the subject ROTATES in frame (a cone sweep)
    //   * about the CAMERA'S own up -> the subject SLIDES sideways, no rotation
    // With Batman on black there is no horizon to level, so all you can see is him
    // spinning. It is not a trade-off between two flawed options (my earlier framing,
    // rightly rejected): the two camera KINDS genuinely want different axes. A gameplay
    // camera represents your body in the world, so the world vertical is correct. A
    // menu camera is a viewport onto a diorama, where the tilt is framing and its own
    // axis is correct.
    //
    // So pick by how far the camera is from level, and blend so nothing pops:
    //   |pitch| <= 40 deg  -> world vertical  (gameplay, bit-identical to before)
    //   |pitch| >= 60 deg  -> the camera's own up (menus)
    // At t = 0 this reduces EXACTLY to `heading = b2yaw + gy`, because rotating the
    // base forward about the world vertical preserves its elevation and simply adds gy
    // to the heading â€” so gameplay is provably unchanged.
    float headingRad, elevRad;
    {
        // Decoupled pitch: the game's tilt kept in gameplay (see g_basePitchKeep).
        // The rotator write below still measures against the real b2pitch.
        // The live main menu follows the same tilt setting as gameplay (JJ: with the
        // game's full pitch kept, head turns rolled Batman - the same geometry as the
        // original gameplay complaint). Only a frozen screen keeps its framing as-is.
        const bool unlink = g_pitchUnlink != 0 && !screenFrozen && !akvr_xr_main_menu_detected();
        const float basePitch = fpLevel ? 0.0f : b2pitchV * (screenFrozen || unlink ? 1.0f : g_basePitchKeep);
        V3 bf, brv, bu;
        const float baseHeading = fpWheel ? g_heldFpWheelView.yaw * ROT2DEG * DEG2RAD : b2yaw;
        build_basis(baseHeading, basePitch, 0.0f, bf, brv, bu);
        const float pitchDeg = fabsf(basePitch * RAD2DEG);
        float t = (pitchDeg - 40.0f) / 20.0f;
        t = t < 0.0f ? 0.0f : (t > 1.0f ? 1.0f : t);
        if (unlink) t = 0.0f;                 // PITCHUNLINK: world vertical, never the tilted up
        V3 axis = { (1.0f - t) * 0.0f + t * bu.x,
                    (1.0f - t) * 0.0f + t * bu.y,
                    (1.0f - t) * 1.0f + t * bu.z };
        if (v_dot(axis, axis) < 1e-6f) axis = V3{ 0.0f, 0.0f, 1.0f };
        axis = v_norm(axis);
        V3 f = v_rot(bf, axis, gy);
        f = v_norm(f);
        headingRad = atan2f(f.y, f.x);
        float z = f.z; z = z < -1.0f ? -1.0f : (z > 1.0f ? 1.0f : z);
        elevRad = asinf(z);
    }
    // MINUS gp is deliberate â€” the two halves of the codebase disagree on which way
    // pitch counts, and this is where they meet. `g_htPitch` carries PITCH_SIGN = -1,
    // chosen back on 2026-07-25 for the OLD construction: that one pitched by rotating
    // the forward about `cross(WORLD_UP, fwd)`, and a POSITIVE rotation about that axis
    // tips the view DOWN, so the sign had to be inverted to make "look up" look up.
    // `build_basis`/`decompose_basis` use the opposite and more natural convention â€”
    // `fwd.z = sin(pitch)`, so positive pitch is UP. Adding gp therefore inverted the
    // head's pitch (JJ, immediately: "head pitch is now reversed"). Subtracting it
    // undoes PITCH_SIGN and lands back in build_basis's convention.
    // Yaw and roll need no such flip: rotating about +Z, and rolling `right0` about
    // `fwd`, both already match build_basis exactly â€” which is why ONLY pitch was wrong.
    float pitchRad   = elevRad - gp;   // elevRad == b2pitch when the yaw axis is world up
    // Beyond vertical the basis would flip. Clamp instead: a menu camera at -60 plus a
    // 40 deg head-down would otherwise turn the world upside down.
    // PITCHUNLINK pole guard: with the game's pitch plus the head's, a yaw about the world
    // vertical near straight down spins the picture (the menu "cone"); stop at 80.
    const float kPitchLim = (g_pitchUnlink == 1 && !screenFrozen ? 80.0f : 89.0f) * DEG2RAD;
    if (pitchRad >  kPitchLim) pitchRad =  kPitchLim;
    if (pitchRad < -kPitchLim) pitchRad = -kPitchLim;
    build_basis(headingRad, pitchRad, gr, fwd, right, up);
    // TIPPED (mode 2): the head's full rotation, built in a level frame at heading 0
    // (x = forward, y = right, z = up; exactly what build_basis(0,0,0) gives), carried
    // into the game camera's own frame (heading + pitch, no roll). At zero game pitch
    // this is bit-for-bit the construction above, so level gameplay is unchanged.
    // ROLLSIGN 2026-09-27 â€” why mode 2 still rolled for JJ while UEVR's default (the same
    // rigid composition) does not: build_basis/decompose_basis roll the OPPOSITE way to UE3's
    // FRotationMatrix (checked numerically: build_basis(y,p,r) == UE(y,p,-r)). Head-only roll
    // hid it (ROLL_SIGN and the written froll cancel), but here roll is CREATED by composing
    // yaw with the game's pitch, and it was written mirrored: F2 23:59 at pitch -41, head
    // yaw 12.6 wrote +15.5 deg where UE needed -8.6. Fix: build the head in UE's sense (-gr
    // in our basis), compose, and hand UE the roll back in its sense (-froll). At zero game
    // pitch this is still exactly the level path (froll = gr).
    // MENUTIPPED 2026-09-30 â€” JJ: on the title screen, the shot looking down on Batman from above sat "right down
    // low, you have to tilt your head down to see it". The live main menu was kept LEVEL (pitchkeep 0) since the
    // full-pitch menu rolled Batman on head turns (GEOSHAPE, 2026-09-26) - before TIPPED and ROLLSIGN made the rigid
    // composition roll-free. With mode 2 the menu now uses it too: the menu camera's framing stays straight ahead,
    // head turns slide the picture. (Modes 0/1 keep the old level menu.)
    const bool tipped = !fpLevel && g_pitchUnlink == 2 && !screenFrozen;
    if (tipped)
    {
        V3 bf, br, bu; build_basis(b2yaw, b2pitchV, 0.0f, bf, br, bu);   // TPPITCH2
        V3 hf, hr, hu; build_basis(gy, -gp, -gr, hf, hr, hu);  // -gp: PITCH_SIGN note; -gr: ROLLSIGN
        auto toCam = [&](V3 v) { return v_add(v_add(v_scale(bf, v.x), v_scale(br, v.y)), v_scale(bu, v.z)); };
        fwd = v_norm(toCam(hf)); right = v_norm(toCam(hr)); up = v_norm(toCam(hu));
    }

    float fyaw, fpitch, froll; decompose_basis(fwd, right, fyaw, fpitch, froll);
    if (tipped) froll = -froll;                 // ROLLSIGN: back into UE3's roll direction
    euler_nearest(fyaw, fpitch, froll, b2yaw, b2pitch, b2roll);   // DIVEFIX: no 180 flip in the deltas past straight down
    // DIVEFIX: the head for the stub's callback, which composes it again onto the camera as shown (rigid mode only)
    g_exOn = tipped;
    // The eye separation must ride the GAME'S ACTUAL rendered right â€” which comes from the
    // rotator we're about to write (fyaw/fpitch/froll), NOT the pre-decompose `right`.
    // decompose_basis isn't a perfect inverse for roll, so `right` and the game's rendered
    // right diverge at a tilt; offsetting along `right` then adds a vertical component and
    // the eyes split. Rebuild the right from the exact written rotator (freecam-verified
    // basis) so the separation is purely sideways at any roll.
    // Eye-separation axis must match the DISPLAY's roll, which the diagnostic shows is
    // the OPPOSITE sign of the game's rendered roll (head/game +37 vs display -37). Build
    // the eye-offset right with the roll NEGATED so the parallax lines up with where the
    // compositor actually shows the frame â†’ fuses at a tilt. (froll=0 upright â†’ no change.)
    V3 gFwd, gRight, gUp; build_basis(fyaw, fpitch, -froll, gFwd, gRight, gUp);
    const float RAD2ROT = 65536.0f / (2.0f * 3.14159265f);
    auto wrapPi = [](float a){ while (a > 3.14159265f) a -= 6.2831853f; while (a < -3.14159265f) a += 6.2831853f; return a; };
    // Head contribution only; the stub adds it to the game's fresh base (ORBITFIX). Exact
    // for any change in the game's heading between frames (the composition is heading-
    // invariant); a game pitch change is carried to first order, which is sub-degree.
    *g_dYaw   = (int32_t)(wrapPi(fyaw   - b2yaw)   * RAD2ROT);
    *g_dPitch = (int32_t)(wrapPi(fpitch - b2pitch) * RAD2ROT);
    *g_dRoll  = (int32_t)(wrapPi(froll  - b2roll)  * RAD2ROT);
    head_ring_push(*g_dYaw, *g_dPitch, *g_dRoll, qx, qy, qz, qw);   // HUDSTEADY

    // --- positional lean (world units) ---
    // OpenXR LOCAL delta, meters: +X room-right, +Y up, -Z forward.
    const auto roomUsed=akvr_roomscale_offset();
    float lx = px - g_refPX - roomUsed.x, ly = py - g_refPY, lz = pz - g_refPZ - roomUsed.z;
    {   // LEANREF 2026-10-10 (JJ, AKN main menu: "when you lean forward ... the camera sort of slides a little bit to the
        // left"; trace 03:20: raw head yaw + head yaw = -12.5 deg in every row): the rotation strips the recentre heading
        // (delta = Ry(-refYaw) * cur, above) but the lean was read on the raw room axes - with a recentre heading of
        // 12.5 deg, a straight-ahead lean came out 22 % sideways. Same Ry(-refYaw) on the lean now.
        const float th = -g_refYawDeg * DEG2RAD, c = cosf(th), s = sinf(th);
        const float rx = lx * c + lz * s, rz = -lx * s + lz * c;   // rotation about OpenXR +Y (up)
        lx = rx; lz = rz;
    }
    g_htLX = lx; g_htLY = ly; g_htLZ = lz;
    float rightAmt = lx, upAmt = ly, fwdAmt = -lz;
    // ...and screen mode freezes the lean too, so the menu cannot drift as you move.
    if (screenFrozen) { rightAmt = upAmt = fwdAmt = 0.0f; }
    // BIGSCREEN3D (xr.cpp s3d_update, AC4 WINDOWLEAN): on the 3D big screen the head's MOVEMENT from the seat (in the screen's
    // frame, scaled to the shown scene) moves the camera; head turns never do (screenFrozen above). Along the camera's own axes,
    // like each eye's window lens.
    float s3l[3] = {0.0f, 0.0f, 0.0f};
    const bool s3dLean = akvr_xr_screen3d_lean(s3l);
    if (s3dLean) { rightAmt = s3l[0]; upAmt = s3l[1]; fwdAmt = s3l[2]; }

    // Publish rotation, lean and the render-time quaternion as one snapshot for
    // exact_head and a script that finalizes its camera after the native epilogue.
    InterlockedIncrement(&g_exSeq);
    g_exHead[0] = gy; g_exHead[1] = gp; g_exHead[2] = gr;
    g_exQ[0] = qx; g_exQ[1] = qy; g_exQ[2] = qz; g_exQ[3] = qw;
    g_exLean[0] = fwdAmt * g_posScale;
    g_exLean[1] = rightAmt * g_posScale;
    g_exLean[2] = upAmt * g_posScale;
    g_exRoomSync = g_roomSyncTotal.load(std::memory_order_acquire);
    InterlockedIncrement(&g_exSeq);

    // Rotate room lean into the camera's facing so lean-forward goes where the
    // camera looks. Basis as freecam verified: forward=(cos,sin), right=(-sin,cos), +Z up.
    //
    // Lean maps through the BASE (controller) yaw, NOT the finalized one. The old code
    // read the live 0x584 field, which already contains the head yaw we injected last
    // frame â€” so head rotation fed back into position and turning your head slid the
    // camera sideways (reported in-game 2026-07-25 as "positional translation during
    // head yaw"). Your room doesn't rotate when you turn your neck; the boom's heading
    // is what the room hangs off.
    float baseYawRad = (float)(fpWheel ? g_heldFpWheelView.yaw : camera_view_yaw()) * ROT2DEG * DEG2RAD;
    float cy = cosf(baseYawRad), sy = sinf(baseYawRad);
    // World-unit displacement = head lean (meters * posScale) + AER stereo eye offset.
    // The eye offset shifts the camera left/right along its right vector each frame,
    // so the left/right renders differ â†’ the two eyes fuse depth.
    float rightW = rightAmt * g_posScale;
    float fwdW   = fwdAmt   * g_posScale;
    float ox = cy * fwdW - sy * rightW;   // forward.x + right.x
    float oy = sy * fwdW + cy * rightW;   // forward.y + right.y
    float leanZ = upAmt * g_posScale;
    const V3 fpLean{ox, oy, leanZ};
    // LEANTIP 2026-10-10 (JJ, AKN main menu: on the shots looking down at Batman "when you lean forward or you move your
    // head, the camera moves in the wrong way"): with the rigid composition (TIPPED, pitchunlink 2) the head's ROTATION
    // hangs off the camera's own pitched frame, but the lean stayed in a level frame - leaning forward slid the camera
    // horizontally while you looked 60 deg down, so the scene moved against the head. On steep shots the lean now uses
    // the same frame as the rotation: level up to 40 deg of camera pitch (gameplay bit-identical), the camera's own
    // forward / right / up from 60 deg, blended between - the YAWAXIS rule.
    if (tipped || s3dLean)   // BIGSCREEN3D: the camera's own frame (the window lens is built in it)
    {
        // LEANTIP2 2026-10-10 (trace 03:20, 30-45 deg shot: lean forward -> camera up 0.54 per 1 = JJ's "shifts up a
        // little"): the 40-60 deg blend left shallow shots level while the rotation is rigid at every pitch. Rigid too now.
        const float t = 1.0f;
        if (t > 0.0f)
        {
            V3 bf, br, bu; build_basis(b2yaw, b2pitchV, 0.0f, bf, br, bu);   // TPPITCH2
            const float upW = upAmt * g_posScale;
            const float tx = bf.x * fwdW + br.x * rightW + bu.x * upW;
            const float ty = bf.y * fwdW + br.y * rightW + bu.y * upW;
            const float tz = bf.z * fwdW + br.z * rightW + bu.z * upW;
            ox = ox + (tx - ox) * t; oy = oy + (ty - oy) * t; leanZ = leanZ + (tz - leanZ) * t;
        }
    }

    // The AER eye offset is the ONE thing that does belong on the FINAL view's right
    // vector â€” that's the direction your eyes are actually separated along, so it has
    // to follow the head. (Separate basis from the lean above, deliberately.)
    float eyeUU  = (g_curEye < 0) ? 0.0f                               // native stereo: geo-11 owns the separation, camera stays centered
                 : (g_curEye == 1 ? +1.0f : -1.0f) * g_stereoHalfUU;   // AER: +right eye, -left eye
    // ...and NO separation in screen mode. With the camera frozen, the only thing left
    // moving between the two eye frames was this lateral shift â€” and screen mode submits
    // BOTH eyes at the same fixed pose, so the compositor is handed two images taken
    // from different places and told they share a viewpoint. They cannot fuse, which is
    // the double vision JJ reported the moment the camera stopped moving. A flat 2D
    // menu wants both eyes identical: same camera, same image, no depth to reconstruct.
    if (screenFrozen) eyeUU = 0.0f;
    // Separate the eyes along the HEAD'S TRUE right vector (already rolled/pitched into
    // `right`), NOT a yaw-only horizontal axis. Otherwise rolling your head keeps the eye
    // baseline world-flat while your eyes are tilted â†’ vertical disparity â†’ stereo breaks.
    // (When roll=0 this is identical to the old -sin/cos, so gameplay upright is unchanged.)
    ox += gRight.x * eyeUU;
    oy += gRight.y * eyeUU;

    // --- Shoulder cancel -----------------------------------------------------
    // Arkham frames its third-person camera OFF to one side of the subject (classic
    // over-the-shoulder). On a monitor that reads as style; in VR it reads as your
    // body standing to one side of where you're looking â€” JJ 2026-08-04: "my point of
    // view is not in the centre underneath the Batmobile, I am to the left of it".
    // Cancel it with a constant slide along the camera's own right vector. Not the
    // AER eye offset (that must stay symmetric or stereo breaks) and not the lean
    // (that's your head) â€” a third, separate term, tunable because the offset differs
    // per camera mode. Positive = move the viewpoint RIGHT.
    // Two more axes on the same idea, added 2026-08-05 on JJ's request: the shoulder
    // slide was only ever the RIGHT axis of a general camera offset. Up and forward
    // ride the same finalized basis, so all three stay glued to the camera however it
    // is pitched or rolled, and all three are independent of the AER eye separation
    // (which must stay symmetric) and of the head lean (which is you moving).
    //
    // GATED 2026-08-05 on the panel's "camera fix" tick box, on JJ's instruction, so
    // ONE switch reverts every camera change made that day. At zero offsets the two
    // branches are arithmetically identical, so this should make no difference â€” which
    // is exactly why it is worth being able to prove rather than argue. The OFF branch
    // is the pre-2026-08-05 expression, character for character.
    const float stickLiftUU = (g_pitchUnlink == 0 && g_basePitchKeep < 0.001f && !screenFrozen && !g_fpActive)   // FIRSTPERSON: no lift
                            ? -sinf(b2pitchV) * g_stickHeightM * g_posScale : 0.0f;   // STICKHEIGHT (TPPITCH2: limited)
    static float s_lift = 0.0f;   // HEIGHTLIMIT: rise only, eased; none while the head aims (the read-back pitch holds the head)
    const float liftWant = (stickLiftUU > 0.0f && !g_rbHead) ? stickLiftUU : 0.0f;
    s_lift += (liftWant - s_lift) * 0.15f;
    const float stickLiftUseUU = fpFraming ? 0.0f : s_lift;
    // MENUSIDE5 2026-10-10 (JJ: "when it does open the first menu screen and Batman appears, he's in the center of the
    // screen. Then he quickly pops over to the right where he belongs"): the slide waited for "MAIN MENU on" (3 s of
    // the menu scene). Now from the menu scene's first frame (start-up phase, camera live), eased over ~0.3 s.
    static float s_menuSide = 0.0f;
    const float menuSideTarget = akvr_xr_menu_scene() ? g_menuSideUU : 0.0f;
    s_menuSide += (menuSideTarget - s_menuSide) * 0.12f;
    if (fabsf(menuSideTarget - s_menuSide) < 0.05f) s_menuSide = menuSideTarget;
    const float menuSideUU = fpFraming ? 0.0f : s_menuSide;   // MENUSIDE (FIRSTPERSON: none)
    ox += -sy * menuSideUU;   // MENUSIDE2: the base camera's level right (-sin, cos), not the head's
    oy +=  cy * menuSideUU;
    // FIRSTPERSON: the third-person framing offsets (shoulder, up, forward) are not used at Batman's head
    const float fpShoulder = fpFraming ? 0.0f : g_shoulderUU, fpUp = fpFraming ? 0.0f : g_offUpUU, fpFwd = fpFraming ? 0.0f : g_offFwdUU;
    {   // TPOFFSET: level right (-sin, cos) and forward (cos, sin) of the game's heading, world up; none in menus / the frozen screen
        const bool tpOk = !screenFrozen && !akvr_xr_main_menu_detected() && !akvr_xr_menu_scene();
        const float sR = tpOk ? fpShoulder : 0.0f, sF = tpOk ? fpFwd : 0.0f, sU = tpOk ? fpUp : 0.0f;
        ox += -sy * sR + cy * sF;
        oy +=  cy * sR + sy * sF;
        *g_dPosX = ox;
        *g_dPosY = oy;
        *g_dPosZ = leanZ + gRight.z * eyeUU + sU + stickLiftUseUU;   // LEANTIP; HEIGHTLIMIT; TPOFFSET
    }
    akvr_roomscale_camera_latch(g_refYawDeg*DEG2RAD,baseYawRad,g_posScale,roomUsed);
    if (fpLevel && !screenFrozen) {
        // Share the center-eye displacement without separation or framing offsets.
        g_fpTorsoLean.publish({GetTickCount64(), akvr_xr_head_tracking_generation(),
                             {fpLean.x, fpLean.y, fpLean.z}});
    }

    // --- Trace ---------------------------------------------------------------
    // JJ 2026-08-05: "when spinning and letting go of the right stick, the camera
    // stops slightly FORWARD of where it should â€” can we log the camera positions of
    // each eye as it spins and where it lands?" Everything that question needs is in
    // scope right here, so record it now rather than reconstruct it later.
    trace_record(eyeUU, ox, oy, *g_dPosZ, fyaw, fpitch, froll);

    // --- FOV: lock the game's render FOV to the Quest 3's real horizontal FOV ---
    // No more "zoom the game": the headset value drives the render FOV, and the
    // headset layer uses that same FOV, so head motion stays 1:1. We keep the stub
    // additive â€” recover the game's own FOV, then add exactly the delta to hit the
    // target. If the headset FOV isn't known yet, add nothing (leave game default).
    float target = akvr_head_render_hfov();
    // FOVABS: written by the stub, so a sudden FOV change by the game never shows for a frame.
    if (target > 10.0f)
    {
        g_gameFov = *g_bFov;                   // ZOOMVIG: the game's own FOV, saved by the stub
        *g_aFov = target + g_fovDelta;
        *g_dFov = 0.0f;
        *g_fovAbs = 1;
    }
    else
    {
        *g_dFov = 0.0f;
        *g_fovAbs = 0;
        if (*g_bFov > 1.0f) g_gameFov = *g_bFov;
    }
    pause_look_write();   // PAUSELOOK
    akvr_camera_record_rotators();   // NEARRAIN2
    // CAMRESTORE: the frame has been drawn; give the game its own camera back (once per finalize, never in the pause view)
    const uintptr_t cb = cam_base();
    BattleCamera battle{};
    const bool battleActive = battle_camera_live(cb, battle);
    const auto battleTracking = battleActive && (battle.viewpoint != 2 || g_scriptFc == rsFc) &&
        akvr_engine_stereo() && g_htEnable && *g_htEnable &&
        !akvr_battle_monitor_render_active() ? akvr_xr_head_tracking_generation() : 0;
    if ((g_camRestore || battleTracking) && cb && rsFc != g_restoredFc && !g_pauseWriting && akvr_camera_finalize_count() == rsFc)
    {
        __try
        {
            // AIMTRIGGER 2026-10-03 â€” JJ on COPYHOLD: still "pops a little" getting out, now more looking straight at
            // the car, "we seem to be going around in circles". F2 01:01: at a steep camera the head reaches the game's
            // rotation as a mix of yaw, pitch AND roll (roll 9.7 -> 19.0 on the copy frame) that changes as the game's
            // camera moves, so a copied head can never be taken off exactly. Root fix: the game gets its own rotation
            // back (full CAMRESTORE, JJ: "it was fine before") except while the left trigger is held (Batmobile battle
            // mode / gadget aim), when the head stays in for aiming. Transitions start from the game's own camera.
            // GADGETAIMING: a gadget aimed by the holster / trigger mapping counts like a held left trigger
            const bool aimNow = battleTracking || (!battleActive && g_aimHead &&
                (akvr_gamepad_left_trigger_ms() < 300 || akvr_gadget_aiming_now()) && !akvr_battle_monitor_render_active()) || g_headSteer != 0;   // HEADSTEER test switch (default off)
            late_camera::Pose trackedView{};
            const bool keepGameplayView = !battleActive && wants_gameplay_head_view(cb);
            if (keepGameplayView)
                std::memcpy(&trackedView, reinterpret_cast<const void*>(cb + OFF_X), sizeof(trackedView));
            g_rbHead = aimNow;
            g_rbBattle = battleTracking != 0;
            if (aimNow) ++g_aimFrames;
            if (battleTracking)
            {
                // The native weapon aim reads this pose. Camera history remains untracked.
                BattleRay ray{cb, GetTickCount64(), battleTracking, rsFc, battle.revision};
                ray.eye[0] = *(float*)(cb + OFF_X);
                ray.eye[1] = *(float*)(cb + OFF_Y);
                ray.eye[2] = *(float*)(cb + OFF_Z);
                float right[3], up[3];
                ue3_axes((int16_t)*(int32_t*)(cb + OFF_YAW), (int16_t)*(int32_t*)(cb + OFF_PITCH), 0,
                    ray.direction, right, up);
                ray.unitsPerMeter = g_posScale;
                if (std::isfinite(ray.eye[0]) && std::isfinite(ray.eye[1]) && std::isfinite(ray.eye[2]))
                    g_battleRay.publish(ray);
            }
            else if (aimNow)
            {   // AIMHEAD: the rotation keeps the head (the Batmobile aims with it); only our corrections come off
                *(int32_t*)(cb + OFF_YAW)   -= (int32_t)(rsCopy[0] / ROT2DEG);
                *(int32_t*)(cb + OFF_PITCH) -= (int32_t)((rsCopy[1] + rsTilt) / ROT2DEG);
            }
            else
            {
                *(int32_t*)(cb + OFF_YAW)   = *g_bYaw;
                *(int32_t*)(cb + OFF_PITCH) = *g_bPitch;
                *(int32_t*)(cb + OFF_ROLL)  = *g_bRoll;
            }
            if (!battleTracking)
            {
                *(float*)(cb + OFF_X) -= rsPos[0];
                *(float*)(cb + OFF_Y) -= rsPos[1];
                *(float*)(cb + OFF_Z) -= rsPos[2];
            }
            // GADGETAIM: a gadget set to aim with the hand, on foot: the game's aim camera points from its own
            // position at the right-hand ray's hit point, so the gadget's trace lands where the hand points.
            // The view is unaffected: level first person turns the view only on stick turns.
            float handPoint[3], handMeters = 0;
            // GADGETAIM3 2026-11-21 (moving the controller turned Batman's head, spun the body and blocked turning): the
            // game's camera is no longer turned toward the hand - the gadget script answers the game's aim questions instead.
            constexpr bool kGadgetHandReadback = false;
            if (kGadgetHandReadback && aimNow && g_fpAimOnFoot.load() && g_fpActive.load() && akvr_gadget_hand_target(handPoint, handMeters))
            {
                const float dx = handPoint[0] - *(float*)(cb + OFF_X), dy = handPoint[1] - *(float*)(cb + OFF_Y),
                    dz = handPoint[2] - *(float*)(cb + OFF_Z);
                const float flat = std::sqrt(dx * dx + dy * dy);
                if (flat + std::fabs(dz) > 1.0f)
                {
                    constexpr float kUnitsPerRad = 32768.0f / 3.14159265f;
                    const int32_t base = *g_bYaw;
                    const int32_t want = (int32_t)(std::atan2(dy, dx) * kUnitsPerRad);
                    const int32_t turn = (int32_t)(int16_t)(uint16_t)(uint32_t)(want - base);   // shortest way round
                    *(int32_t*)(cb + OFF_YAW)   = base + turn;
                    *(int32_t*)(cb + OFF_PITCH) = (int32_t)(std::atan2(dz, flat) * kUnitsPerRad);
                    *(int32_t*)(cb + OFF_ROLL)  = *g_bRoll;
                    ++g_gadgetHandFrames;
                }
            }
            if (rsFovAbs && *g_bFov > 1.0f) *(float*)(cb + OFF_FOV) = *g_bFov;
            g_restoredFc = rsFc;
            if (keepGameplayView && std::isfinite(trackedView.position.x) &&
                std::isfinite(trackedView.position.y) && std::isfinite(trackedView.position.z))
                publish_gameplay_head_view(cb, rsFc, trackedView);
            else if (world_view_trace_enabled())
                world_view_trace(WorldTraceKind::cache, rsFc, -1, cb, 0, 0, nullptr);
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { g_restoredFc = rsFc; }
    }
}

// BmSDK camera scripts can overwrite CameraCache after the native epilogue has
// already added the head. Call once after writing a fresh, untracked script POV.
// Flag 1 means the script retained the native tracked rotation (Battle Mode).
// The history cache stays untracked; CAMRESTORE still returns the pure base to
// gameplay after rendering. This is deliberately restricted to the live camera.
namespace {
akvr::input::CockpitRecenter g_cockpitRecenter;
std::atomic<bool> g_cockpitRecenterEnabled{true};
struct CockpitRecenterNotice { unsigned ms; uint64_t tick; };
akvr::AtomicSnapshot<CockpitRecenterNotice> g_cockpitRecenterNotice;
std::atomic<uint64_t> g_cockpitWarningDrawn{0};

bool script_camera_live(uintptr_t cam)
{
    return cam && cam == cam_base() && g_htOn && g_bYaw && g_dPosX &&
        akvr_engine_stereo() && akvr_xr_session_running() && !akvr_xr_screen_frozen();
}

int script_camera_finalize(uintptr_t cam, bool nativeRotation,
    float vehiclePitch, float vehicleYaw, float vehicleRoll, const late_camera::Vec* animatedHead,
    akvr::ik::CockpitArmView* cockpit = nullptr, float animatedHeadBias = 1.f)
{
    if (!script_camera_live(cam)
        || !std::isfinite(vehiclePitch) || !std::isfinite(vehicleYaw) || !std::isfinite(vehicleRoll)
        || std::fabs(vehiclePitch)>36000 || std::fabs(vehicleYaw)>36000 || std::fabs(vehicleRoll)>36000) return 0;
    late_camera::Head head{};
    float q[4];
    bool ready = false;
    for (int tries = 0; tries < 64; ++tries) {
        const LONG s = g_exSeq;
        if (!s || (s & 1)) { YieldProcessor(); continue; }
        MemoryBarrier();
        head = {g_exHead[0], g_exHead[1], g_exHead[2], {g_exLean[0],g_exLean[1],g_exLean[2]}};
        memcpy(q, g_exQ, sizeof(q));
        MemoryBarrier();
        if (s == g_exSeq) { ready = true; break; }
    }
    if (!ready) return 0;
    __try {
        late_camera::Pose before{{*(float*)(cam+OFF_X),*(float*)(cam+OFF_Y),*(float*)(cam+OFF_Z)},
            {*(int32_t*)(cam+OFF_PITCH),*(int32_t*)(cam+OFF_YAW),*(int32_t*)(cam+OFF_ROLL)}};
        if (!late_camera::finite(before, head)) return 0;
        const late_camera::Rot vehicle{(int32_t)(vehiclePitch*DEG2ROT),
            (int32_t)(vehicleYaw*DEG2ROT),(int32_t)(vehicleRoll*DEG2ROT)};
        auto inputForPose=before;
        // Native aim rotation already contains the HMD. Lean must use the saved
        // untracked heading, otherwise turning the head would also steer lean.
        if(nativeRotation) inputForPose.rotation={*g_bPitch,*g_bYaw,*g_bRoll};
        if (animatedHead) {
            const float yaw = vehicleYaw * DEG2RAD;
            const float unitsPerCm = g_posScale * .01f * animatedHeadBias;
            inputForPose.position = late_camera::add(*animatedHead, {
                (cosf(yaw) * g_fpFwdCm - sinf(yaw) * g_fpSideCm.load()) * unitsPerCm,
                (sinf(yaw) * g_fpFwdCm + cosf(yaw) * g_fpSideCm.load()) * unitsPerCm,
                g_fpUpCm * unitsPerCm});
            inputForPose.rotation = {0, vehicle.yaw, vehicle.roll};
        }
        if (cockpit && g_cockpitRecenterEnabled.load() && g_posScale > 1.f) {
            const auto now = GetTickCount64();
            const bool live = akvr_xr_head_pos_valid() && !akvr_gamepad_menu() &&
                !akvr_xr_pause_live() && !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected();
            const auto drawn = g_cockpitWarningDrawn.load();
            const auto correction = g_cockpitRecenter.sample(cockpit->vehicle,g_directHeadRecenter.load(),now,
                head.lean.x/g_posScale,head.lean.y/g_posScale,live,drawn && now >= drawn && now-drawn < 200);
            head.lean.x = correction.forward*g_posScale;
            head.lean.y = correction.right*g_posScale;
            g_cockpitRecenterNotice.publish({correction.remainingMs,now});
            if (correction.recentered) akvr_xr_mode_note("Batmobile auto-recenter complete");
        } else {
            g_cockpitRecenter.leave();
            g_cockpitRecenterNotice.publish({});
        }
        const auto driving = late_camera::driving(inputForPose,vehicle,head,nativeRotation);
        const auto& after = driving.tracked;
        const auto& base = driving.untracked;
        if (!late_camera::finite(after, head)) return 0;
        if (!nativeRotation) {
            *g_bPitch = base.pitch; *g_bYaw = base.yaw; *g_bRoll = base.roll;
            // Engine.Camera's reflected LastFrameCameraCache starts at 0x590;
            // POV rotation is +0x10. Keep its chassis+stick base free of HMD pose.
            *(int32_t*)(cam+0x5A0)=base.pitch;
            *(int32_t*)(cam+0x5A4)=base.yaw;
            *(int32_t*)(cam+0x5A8)=base.roll;
            g_copyApplied[0] = g_copyApplied[1] = g_tiltApplied = 0;
            *(int32_t*)(cam+OFF_PITCH)=after.rotation.pitch;
            *(int32_t*)(cam+OFF_YAW)=after.rotation.yaw;
            *(int32_t*)(cam+OFF_ROLL)=after.rotation.roll;
            // Keep HUD/eye pose matching tied to the quaternion used for this POV.
            InterlockedIncrement(&g_exRecSeq);
            g_exRec.y=(int32_t)((uint32_t)after.rotation.yaw-(uint32_t)base.yaw);
            g_exRec.p=(int32_t)((uint32_t)after.rotation.pitch-(uint32_t)base.pitch);
            g_exRec.r=(int32_t)((uint32_t)after.rotation.roll-(uint32_t)base.roll);
            memcpy(g_exRec.q,q,sizeof(q));
            InterlockedIncrement(&g_exRecSeq);
            g_scriptFc=akvr_camera_finalize_count();
        }
        if (animatedHead) {
            // Keep UE3 history and render-time restoration in the same untracked
            // eye space, even if native possession still points at the vehicle.
            *(float*)(cam+0x594)=inputForPose.position.x;
            *(float*)(cam+0x598)=inputForPose.position.y;
            *(float*)(cam+0x59C)=inputForPose.position.z;
            g_fpActive = false;
            g_fpActiveAt.store(0);
            g_fpLevelAt.store(0);
        }
        *(float*)(cam+OFF_X)=after.position.x; *(float*)(cam+OFF_Y)=after.position.y; *(float*)(cam+OFF_Z)=after.position.z;
        *g_dPosX=after.position.x-inputForPose.position.x;
        *g_dPosY=after.position.y-inputForPose.position.y;
        *g_dPosZ=after.position.z-inputForPose.position.z;
        // The script replaced the chase location, so its smoothing/third-person
        // offsets must not be subtracted from the cockpit by CAMRESTORE.
        g_smoothApplied[0]=g_smoothApplied[1]=g_smoothApplied[2]=0;
        g_smHave=false; g_seHave=false;
        if (cockpit && akvr_arm_ik_drive_enabled()) {
            const float lookYaw = late_camera::wrap(inputForPose.rotation.yaw * late_camera::to_rad - vehicle.yaw * late_camera::to_rad);
            cockpit->eye = {after.position.x, after.position.y, after.position.z};
            const auto viewChassis = akvr::ik::cockpit_rotation(vehicle.yaw * late_camera::to_rad,
                vehicle.pitch * late_camera::to_rad, vehicle.roll * late_camera::to_rad);
            const float half = .5f * lookYaw;
            cockpit->viewBasis = akvr::ik::multiply(viewChassis, {0, 0, sinf(half), cosf(half)});
            cockpit->finalize = akvr_camera_finalize_count();
            akvr_arm_ik_publish_cockpit(*cockpit);
        }
        return 1;
    } __except(EXCEPTION_EXECUTE_HANDLER) { return 0; }
}
}

extern "C" __declspec(dllexport) void akvr_batmobile_recenter_leave()
{
    g_cockpitRecenter.leave();
    g_cockpitRecenterNotice.publish({});
    g_cockpitWarningDrawn.store(0);
}

void akvr_batmobile_recenter_warning_drawn() { g_cockpitWarningDrawn.store(GetTickCount64()); }

void akvr_batmobile_recenter_enabled_set(bool enabled) { g_cockpitRecenterEnabled.store(enabled); }
bool akvr_batmobile_recenter_enabled() { return g_cockpitRecenterEnabled.load(); }
unsigned akvr_batmobile_recenter_remaining()
{
    const auto now = GetTickCount64();
    CockpitRecenterNotice notice{};
    return g_cockpitRecenterEnabled.load() && g_cockpitRecenterNotice.read(notice) &&
        notice.tick && now >= notice.tick && now-notice.tick < 100 && !akvr_gamepad_menu() &&
        !akvr_xr_pause_live() && !akvr_xr_screen_frozen() ? notice.ms : 0u;
}

extern "C" __declspec(dllexport) int akvr_script_camera_finalize(void* camera, int flags,
    float vehiclePitch, float vehicleYaw, float vehicleRoll)
{
    if (flags < 0 || flags > 1) return 0;
    return script_camera_finalize(reinterpret_cast<uintptr_t>(camera), flags == 1,
        vehiclePitch, vehicleYaw, vehicleRoll, nullptr);
}

extern "C" __declspec(dllexport) int akvr_batmobile_first_person(void* camera)
{
    return g_fpOn && !akvr_xr_pause_live() && script_camera_live(reinterpret_cast<uintptr_t>(camera));
}

extern "C" __declspec(dllexport) int akvr_batmobile_cockpit_current()
{
    return akvr_batmobile_first_person(reinterpret_cast<void*>(cam_base())) &&
        akvr_arm_ik_cockpit_current(akvr_camera_finalize_count());
}

extern "C" __declspec(dllexport) void akvr_batmobile_battle_camera(void* camera, int viewpoint)
{
    const auto address = reinterpret_cast<uintptr_t>(camera);
    BattleCamera previous{};
    g_battleCamera.read(previous);
    const auto revision = previous.revision + (address != previous.camera || viewpoint != previous.viewpoint);
    g_battleCamera.publish({address, GetTickCount64(), revision, viewpoint});
}

bool akvr_batmobile_battle_active()
{
    BattleCamera battle{};
    return battle_camera_live(cam_base(), battle);
}

bool akvr_batmobile_exterior_battle_active()
{
    BattleCamera battle{};
    return battle_camera(cam_base(), battle) && battle.viewpoint == 1;
}

extern "C" __declspec(dllexport) int akvr_batmobile_cockpit_driver(void* controller, void* vehicle)
{
    if (controller && vehicle) install_cockpit_driving();
    else clear_forced_battle_movement();
    g_cockpitDriver.publish({reinterpret_cast<uintptr_t>(controller), reinterpret_cast<uintptr_t>(vehicle)});
    return g_cockpitDriveInstalled.load() ? 1 : 0;
}

bool akvr_batmobile_cockpit_controls_active()
{
    BattleCamera battle{};
    CockpitDriver driver{};
    return g_cockpitDriveInstalled.load() && battle_camera(cam_base(), battle) && battle.viewpoint == 2 &&
        g_cockpitDriver.read(driver) && driver.controller && driver.vehicle;
}

extern "C" __declspec(dllexport) int akvr_batmobile_battle_ray(void* camera,
    float* eye, float* direction, float* unitsPerMeter, uint64_t* frame)
{
    BattleRay ray{};
    if (!eye || !direction || !unitsPerMeter || !frame || !battle_ray(reinterpret_cast<uintptr_t>(camera), ray)) return 0;
    std::copy_n(ray.eye, 3, eye);
    std::copy_n(ray.direction, 3, direction);
    *unitsPerMeter = ray.unitsPerMeter;
    *frame = ray.frame;
    return 1;
}

extern "C" __declspec(dllexport) void akvr_batmobile_battle_depth(void* camera, uint64_t frame, float meters)
{
    BattleRay ray{};
    if (std::isfinite(meters) && meters > 0 && battle_ray(reinterpret_cast<uintptr_t>(camera), ray) && ray.frame == frame)
        g_battleDepth.publish({ray, meters, {}, false});
}

extern "C" __declspec(dllexport) void akvr_batmobile_battle_hit(void* camera, uint64_t frame,
    float x, float y, float z, float meters)
{
    BattleRay ray{};
    if (std::isfinite(x) && std::isfinite(y) && std::isfinite(z) &&
        std::isfinite(meters) && meters > 0 &&
        battle_ray(reinterpret_cast<uintptr_t>(camera), ray) && ray.frame == frame)
        g_battleDepth.publish({ray, meters, {x, y, z}, true});
}

bool akvr_batmobile_battle_reticle_depth(float& meters)
{
    BattleCamera battle{};
    BattleDepth depth{};
    const auto now = GetTickCount64();
    if (!battle_camera_live(cam_base(), battle) || !g_battleDepth.read(depth) || depth.ray.camera != battle.camera ||
        depth.ray.revision != battle.revision || !depth.ray.generation ||
        depth.ray.generation != akvr_xr_head_tracking_generation() || now < depth.ray.tick || now - depth.ray.tick > 100)
        return false;
    meters = depth.meters;
    return true;
}

bool akvr_batmobile_battle_reticle_hit(float hitWorld[3], float eyeWorld[3], float& unitsPerMeter, float& meters)
{
    BattleCamera battle{};
    BattleDepth depth{};
    const auto now = GetTickCount64();
    if (!hitWorld || !eyeWorld || !battle_camera_live(cam_base(), battle) || !g_battleDepth.read(depth) ||
        !depth.hasHit || depth.ray.camera != battle.camera ||
        depth.ray.revision != battle.revision || !depth.ray.generation ||
        depth.ray.generation != akvr_xr_head_tracking_generation() || now < depth.ray.tick || now - depth.ray.tick > 100 ||
        !(depth.ray.unitsPerMeter > 0.f) || !std::isfinite(depth.ray.unitsPerMeter))
        return false;
    std::copy_n(depth.hit, 3, hitWorld);
    std::copy_n(depth.ray.eye, 3, eyeWorld);
    unitsPerMeter = depth.ray.unitsPerMeter;
    meters = depth.meters;
    return true;
}

namespace {
struct BattleEye {
    uintptr_t camera;
    uint64_t updated;
    late_camera::Pose pose;
};
akvr::AtomicSnapshot<BattleEye> g_battleEye;
std::atomic<uint64_t> g_battleEyeApplied{0};
}

extern "C" int akvr_battle_monitor_preview();
extern "C" __declspec(dllexport) void akvr_battle_monitor_eye(void* camera,
    float x, float y, float z, float pitch, float yaw, float roll)
{
    const auto cam = reinterpret_cast<uintptr_t>(camera);
    if (!akvr_battle_monitor_preview() || !akvr_batmobile_first_person(camera)) {
        g_battleEye.publish({});
        g_battleEyeApplied.store(0);
        return;
    }
    if (!std::isfinite(pitch) || !std::isfinite(yaw) || !std::isfinite(roll) ||
        std::fabs(pitch) > 36000 || std::fabs(yaw) > 36000 || std::fabs(roll) > 36000) return;
    const late_camera::Rot chassis{int32_t(pitch * DEG2ROT), int32_t(yaw * DEG2ROT), int32_t(roll * DEG2ROT)};
    const late_camera::Pose base{{x,y,z},{0,chassis.yaw,0}};
    for (int tries = 0; tries < 8; ++tries) {
        const LONG sequence = g_exSeq;
        if (!sequence || (sequence & 1)) continue;
        MemoryBarrier();
        const late_camera::Head head{g_exHead[0],g_exHead[1],g_exHead[2],{g_exLean[0],g_exLean[1],g_exLean[2]}};
        MemoryBarrier();
        if (sequence != g_exSeq) continue;
        if (late_camera::finite(base, head))
            g_battleEye.publish({cam,GetTickCount64(),late_camera::driving(base,chassis,head,false).tracked});
        return;
    }
}

extern "C" __declspec(dllexport) uintptr_t akvr_battle_monitor_render_begin(uint32_t* saved)
{
    BattleEye eye{};
    if (!saved || !akvr_battle_monitor_preview() || !g_battleEye.read(eye) || !eye.camera ||
        GetTickCount64() - eye.updated > 100 || !akvr_batmobile_first_person(reinterpret_cast<void*>(eye.camera))) return 0;
    auto* camera = reinterpret_cast<void*>(eye.camera + OFF_X);
    __try {
        memcpy(saved, camera, sizeof(eye.pose));
        memcpy(camera, &eye.pose, sizeof(eye.pose));
        g_battleEyeApplied.store(GetTickCount64());
        return eye.camera;
    } __except(EXCEPTION_EXECUTE_HANDLER) { return 0; }
}

extern "C" __declspec(dllexport) int akvr_battle_monitor_render_active()
{
    const auto tick = g_battleEyeApplied.load();
    return akvr_battle_monitor_preview() && tick && GetTickCount64() - tick <= 125;
}

extern "C" __declspec(dllexport) int akvr_battle_monitor_stock_angles(void* camera, float* angles)
{
    if (!angles || !akvr_batmobile_first_person(camera) || !g_bPitch || !g_bYaw || !g_bRoll || !g_bFov) return 0;
    const float fov = *g_bFov;
    if (!std::isfinite(fov) || fov < 15 || fov > 150) return 0;
    angles[0] = *g_bPitch * ROT2DEG;
    angles[1] = *g_bYaw * ROT2DEG;
    angles[2] = *g_bRoll * ROT2DEG;
    angles[3] = fov;
    return 1;
}

extern "C" __declspec(dllexport) void akvr_battle_monitor_render_end(uintptr_t camera, const uint32_t* saved)
{
    if (!camera || !saved) return;
    __try { memcpy(reinterpret_cast<void*>(camera + OFF_X), saved, sizeof(late_camera::Pose)); }
    __except(EXCEPTION_EXECUTE_HANDLER) {}
}

extern "C" __declspec(dllexport) int akvr_batmobile_cockpit_finalize(void* camera, uintptr_t driver,
    uintptr_t vehicle, float x, float y, float z, float pitch, float yaw, float roll,
    float chassisPitch, float chassisRoll)
{
    if (!driver || !vehicle || !akvr_batmobile_first_person(camera)) return 0;
    akvr::ik::CockpitArmView view{};
    view.driver = driver;
    view.vehicle = vehicle;
    view.vehicleLocation = {x, y, z};
    view.vehicleBasis = akvr::ik::cockpit_rotation(yaw * DEG2RAD, chassisPitch * DEG2RAD, chassisRoll * DEG2RAD);
    return script_camera_finalize(reinterpret_cast<uintptr_t>(camera), false, pitch, yaw, roll, nullptr, &view);
}

extern "C" __declspec(dllexport) int akvr_arm_ik_read_batmobile_grip(unsigned side, uintptr_t driver, uintptr_t vehicle,
    float x, float y, float z, float pitch, float yaw, float roll, akvr::ik::CalibratedGripPoseV3* output)
{
    const auto cam = cam_base();
    if (!akvr_batmobile_first_person(reinterpret_cast<void*>(cam)) || akvr_gamepad_menu()) return 0;
    return akvr_arm_ik_read_cockpit_grip(side, driver, vehicle, akvr_camera_finalize_count(), {x, y, z},
        akvr::ik::cockpit_rotation(yaw * DEG2RAD, pitch * DEG2RAD, roll * DEG2RAD), output);
}

extern "C" __declspec(dllexport) int akvr_arm_ik_read_battle_switch_grip(unsigned side, uintptr_t driver, uintptr_t vehicle,
    float x, float y, float z, float pitch, float yaw, float roll, akvr::ik::CalibratedGripPoseV3* output)
{
    BattleCamera battle{};
    const auto cam = cam_base();
    if (!battle_camera(cam, battle) || battle.viewpoint != 1) return 0;
    return akvr_arm_ik_read_cockpit_grip(side, driver, vehicle, akvr_camera_finalize_count(), {x, y, z},
        akvr::ik::cockpit_rotation(yaw * DEG2RAD, pitch * DEG2RAD, roll * DEG2RAD), output, true);
}

extern "C" __declspec(dllexport) int akvr_batmobile_animation_eye(void* camera,
    float x, float y, float z, float yaw)
{
    if (!akvr_batmobile_first_person(camera)) return 0;
    akvr_arm_ik_publish_cockpit({});
    const late_camera::Vec head{x, y, z};
    return script_camera_finalize(reinterpret_cast<uintptr_t>(camera), false, 0.0f, yaw, 0.0f, &head);
}

extern "C" __declspec(dllexport) int akvr_batmobile_boarding_eye(void* camera,
    float x, float y, float z, float entryYaw, float chassisYaw, float pitch, float roll, float seatBlend)
{
    if (!akvr_batmobile_first_person(camera) || !std::isfinite(entryYaw) || !std::isfinite(chassisYaw) ||
        !std::isfinite(seatBlend)) return 0;
    akvr_arm_ik_publish_cockpit({});
    const late_camera::Vec eye{x,y,z};
    // Keep lean referenced to the same heading as the seated view as the boarding path settles.
    const float yaw = entryYaw + std::remainder(chassisYaw-entryYaw,360.f)*std::clamp(seatBlend,0.f,1.f);
    return script_camera_finalize(reinterpret_cast<uintptr_t>(camera),false,pitch,yaw,roll,&eye,nullptr,
                                  1.f-std::clamp(seatBlend,0.f,1.f));
}

namespace { std::atomic<uint64_t> g_batmobileHeadHideAt{0}; }

extern "C" __declspec(dllexport) void akvr_batmobile_head_hide_report(int active)
{
    g_batmobileHeadHideAt.store(active ? GetTickCount64() : 0);
}

extern "C" __declspec(dllexport) int akvr_batmobile_head_hide_active()
{
    const auto tick = g_batmobileHeadHideAt.load(), now = GetTickCount64();
    return tick && now >= tick && now-tick < 100 &&
        akvr_batmobile_first_person(reinterpret_cast<void*>(cam_base()));
}

volatile LONG g_charWanted = 0, g_charOk = 0; volatile float g_charPos[3] = {}, g_charHead[3] = {};   // CHARPOS
extern "C" __declspec(dllexport) int akvr_character_pos(float* org, float* head) { g_charWanted = 1; if (!g_charOk) return 0; for (int i = 0; i < 3; ++i) { if (org) org[i] = g_charPos[i]; if (head) head[i] = g_charHead[i]; } return 1; }   // CHARPOS (AKN)
float akvr_camera_game_fov() { return g_gameFov; }   // ZOOMVIG: 0 until the FOV lock has run

// NEARRAIN 2026-10-01: the game's OWN camera axes this frame (the base rotator the stub saved at the last finalize,
// before the head was added), UE3 world space, FRotationMatrix convention: X forward, Y right, Z up. The fix's rain
// shader turns the camera-kept rain block from the head-turned camera (read from its own view-projection) back to
// this one, so it hangs still when only the head moves. False while head tracking is off (then nothing to undo).
namespace {
    void ue3_axes(int32_t yaw, int32_t pitch, int32_t roll, float fwd[3], float right[3], float up[3])
    {
        const float y = (float)yaw * ROT2DEG * DEG2RAD, p = (float)pitch * ROT2DEG * DEG2RAD, r = (float)roll * ROT2DEG * DEG2RAD;
        const float sy = sinf(y), cy = cosf(y), sp = sinf(p), cp = cosf(p), sr = sinf(r), cr = cosf(r);
        fwd[0] = cp * cy;                 fwd[1] = cp * sy;                 fwd[2] = sp;
        right[0] = sr * sp * cy - cr * sy; right[1] = sr * sp * sy + cr * cy; right[2] = -sr * cp;
        up[0] = -(cr * sp * cy + sr * sy); up[1] = cy * sr - cr * sp * sy;   up[2] = cr * cp;
    }
    // NEARRAIN2: the game camera (base) and the drawn camera (base + head, the fields after the finalize) per Present,
    // so the rain correction can use the pair from k Presents ago (the game may place the block with an older camera).
    struct CamRec { int32_t by, bp, br, fy, fp, fr; float dx, dy, dz; float px, py, pz; bool ok; };   // NEARRAIN3: + the head's position offset; FRAMEPAIR: + the drawn camera's position
    CamRec   g_camRing[16] = {};
    volatile LONG g_camHead = 0;
    struct ArmCameraCenter { float position[3]; uint64_t tick; };
    akvr::AtomicSnapshot<ArmCameraCenter> g_armCameraCenter;
}
void akvr_camera_record_rotators()   // once per Present, after the head update (and the pause write)
{
    CamRec rec{};
    const uintptr_t b = cam_base();
    if (g_htOn && g_bYaw && b)
    {
        __try
        {
            rec.fy = *(int32_t*)(b + OFF_YAW); rec.fp = *(int32_t*)(b + OFF_PITCH); rec.fr = *(int32_t*)(b + OFF_ROLL);
            rec.by = *g_bYaw; rec.bp = *g_bPitch; rec.br = *g_bRoll; rec.ok = true;
            rec.dx = *g_dPosX; rec.dy = *g_dPosY; rec.dz = *g_dPosZ;   // NEARRAIN3
            rec.px = *(float*)(b + OFF_X); rec.py = *(float*)(b + OFF_Y); rec.pz = *(float*)(b + OFF_Z);   // FRAMEPAIR
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { rec.ok = false; }
    }
    const LONG h = g_camHead + 1;
    g_camRing[h & 15] = rec;
    InterlockedExchange(&g_camHead, h);
    ArmCameraCenter center{};
    // Native stereo keeps the game camera centered. An alternating-eye camera
    // includes one eye's offset and is not a valid HMD origin.
    if (akvr_arm_ik_drive_enabled() && rec.ok && g_fpActive.load() && g_curEye < 0 && !g_pauseWriting &&
        std::isfinite(rec.px) && std::isfinite(rec.py) && std::isfinite(rec.pz))
        center = {{rec.px, rec.py, rec.pz}, GetTickCount64()};
    g_armCameraCenter.publish(center);
}

bool akvr_arm_camera_center(float position[3])
{
    ArmCameraCenter center{};
    const auto now = GetTickCount64();
    if (g_curEye >= 0 || !g_armCameraCenter.read(center) || !center.tick ||
        now < center.tick || now - center.tick > 80)
        return false;
    std::memcpy(position, center.position, sizeof(center.position));
    return true;
}
extern "C" __declspec(dllexport) int akvr_arm_ik_read_calibrated_grip_v4(
    unsigned side, uintptr_t pawn, akvr::ik::CalibratedGripPoseV4* output)
{
    return akvr_engine_stereo() ? akvr_arm_ik_read_view_grip(side, pawn, output) : -1;
}
// TARGETUP2 2026-10-02 â€” JJ: rolling the head, the reticle and the distance marker are "kind of trying to roll but then
// trying to stay upright at the same time". TARGETUP took the world's up from the camera recorded one Present back; the
// ring is written at Present, AFTER the head update for the NEXT frame, so ring 1 is two head updates older than the
// frame whose HUD is being drawn - the correction trailed the roll. The live fields (the last finalize = the frame being
// rendered) are read here instead.
bool akvr_camera_live_axes(float fwd[3], float right[3], float up[3])
{
    const uintptr_t b = cam_base();
    if (!g_htOn || !b) return false;
    int32_t y = 0, p = 0, r = 0;
    __try { y = *(int32_t*)(b + OFF_YAW); p = *(int32_t*)(b + OFF_PITCH); r = *(int32_t*)(b + OFF_ROLL); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    ue3_axes(y, p, r, fwd, right, up);
    return true;
}
bool akvr_camera_base_axes(float fwd[3], float right[3], float up[3])
{
    if (!g_htOn || !g_dYaw || !g_bYaw) return false;
    ue3_axes(*g_bYaw, *g_bPitch, *g_bRoll, fwd, right, up);
    return true;
}
// NEARRAIN3 2026-10-01 â€” JJ: "previously the rain was attached to head position translation, and now it's attached
// somehow to head rotation while staying mostly hanging in space". The block follows the camera's POSITION, never
// its rotation: undo only the position offset AKVR adds to the camera (lean, eye height, stick lift, shoulder), as
// recorded k Presents ago. World units, the same ones the stub adds to the camera fields.
bool akvr_camera_pos_delta_ago(int k, float d[3])
{
    if (k < 0 || k > 12) return false;
    const CamRec rec = g_camRing[(g_camHead - k) & 15];
    if (!rec.ok) return false;
    d[0] = rec.dx; d[1] = rec.dy; d[2] = rec.dz;
    return true;
}
bool akvr_camera_axes_ago(int k, float bf[3], float br[3], float bu[3], float ff[3], float fr[3], float fu[3])
{
    if (k < 0 || k > 12) return false;
    const CamRec rec = g_camRing[(g_camHead - k) & 15];
    if (!rec.ok) return false;
    ue3_axes(rec.by, rec.bp, rec.br, bf, br, bu);
    ue3_axes(rec.fy, rec.fp, rec.fr, ff, fr, fu);
    return true;
}

// FRAMEPAIR 2026-10-02 â€” JJ: "Head pose delay of 2 makes the rain go rock solid and stable, and it makes the [reticle]
// and the distance HUD marker go rock solid. The problem with that is that the world becomes jittery." UE3's one-frame
// thread lag (kept on: 44 -> 84 fps under geo-11): the world is drawn with an older camera than the one the game used
// for the rain and the HUD markers. The drawn camera (axes + position) recorded k Presents ago.
bool akvr_camera_pose_ago(int k, float f[3], float r[3], float u[3], float pos[3])
{
    if (k < 0 || k > 12) return false;
    const CamRec rec = g_camRing[(g_camHead - k) & 15];
    if (!rec.ok) return false;
    ue3_axes(rec.fy, rec.fp, rec.fr, f, r, u);
    pos[0] = rec.px; pos[1] = rec.py; pos[2] = rec.pz;
    return true;
}

bool akvr_camera_base_yaw_deg(float& deg)
{
    // g_bYaw holds the game's OWN yaw for the frame that just finalized â€” the stub
    // saves it a moment before overwriting the field with baseâˆ˜head, so it carries
    // no head rotation at all. That is what yaw folding must use: the compositor
    // already time-warps each eye by its own head delta, and folding the head in
    // again here would rotate the stale eye twice.
    // The stub only writes it while the mod is actually driving the camera, so an
    // idle slot would be a stale number, not a heading â€” report "no data" instead.
    if (!g_bYaw || !g_htOn || !g_htEnable || !*g_htEnable) return false;
    deg = (float)camera_view_yaw() * ROT2DEG;
    return true;
}

extern "C" __declspec(dllexport) int akvr_fp_view_base_yaw(float* degrees)
{
    int32_t yaw = 0;
    if (!degrees || !akvr_fp_level_view() || !read_fp_view_yaw(yaw)) return 0;
    *degrees = yaw * ROT2DEG;
    return 1;
}

extern "C" __declspec(dllexport) void akvr_combat_turn_yaw_deg(float deltaDegrees)
{
    if (!std::isfinite(deltaDegrees) || std::fabs(deltaDegrees) < 0.5f) return;
    while (deltaDegrees > 180.0f) deltaDegrees -= 360.0f;
    while (deltaDegrees < -180.0f) deltaDegrees += 360.0f;
    const int32_t deltaRuu = static_cast<int32_t>(std::lround(deltaDegrees * (65536.0f / 360.0f)));
    if (deltaRuu != 0) g_roomSyncTotal.fetch_add(deltaRuu, std::memory_order_acq_rel);
}

bool akvr_radial_wheel_open();
inline bool pause_blocks_fp() { return native_pause_menu_open() || (akvr_xr_pause_live() && !akvr_radial_wheel_open()); }

bool akvr_camera_arm_reference(float& referenceYaw)
{
    referenceYaw=g_refYawDeg*DEG2RAD;
    const auto tick=g_fpActiveAt.load(),now=GetTickCount64();
    const bool wheel = akvr_radial_wheel_open();
    return g_fpActive.load() && tick && now>=tick && (now-tick<100 || wheel) && g_htOn &&
        !akvr_xr_screen_frozen() && !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected() &&
        !pause_blocks_fp() && !aim_blocks_fp();   // GADGETFP: on-foot gadget aim keeps the arms
}
bool akvr_camera_cockpit_arm_reference(float& referenceYaw)
{
    referenceYaw = g_refYawDeg * DEG2RAD;
    return akvr_batmobile_first_person(reinterpret_cast<void*>(cam_base())) && !akvr_gamepad_menu() &&
        akvr_arm_ik_cockpit_current(akvr_camera_finalize_count());
}

static bool read_grapple_rail_exit(GrappleRailExit& exit)
{
    uintptr_t controlled = 0;
    return g_grappleRailExit.read(exit) && exit.tick && GetTickCount64() - exit.tick < 1600 &&
        gaze_camera_eligible() && akvr_fp_active() && exit.controller &&
        fp_rd(exit.controller + kControllerPawn, controlled) && controlled == exit.pawn;
}

bool akvr_grapple_rail_exit_heading(float& viewYaw, float& controlYaw, uint64_t& ticket)
{
    GrappleRailExit exit{};
    GazeSample gaze{};
    const auto now = GetTickCount64();
    if (!read_grapple_rail_exit(exit) ||
        !g_gaze.read(gaze) || !gaze.generation || gaze.generation != akvr_xr_head_tracking_generation() ||
        !gaze.tick || now - gaze.tick >= 100 ||
        gaze.direction[0]*gaze.direction[0] + gaze.direction[1]*gaze.direction[1] < .0025f)
        return false;
    __try {
        const auto controllerYaw = *reinterpret_cast<const int32_t*>(exit.controller + kPawnYaw);
        viewYaw = std::atan2(gaze.direction[1], gaze.direction[0]);
        controlYaw = static_cast<uint16_t>(controllerYaw) * late_camera::to_rad;
        ticket = exit.tick;
        return std::isfinite(viewYaw);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

extern "C" __declspec(dllexport) int akvr_fp_rail_exit_active(uintptr_t pawn)
{
    GrappleRailExit exit{};
    return read_grapple_rail_exit(exit) && exit.pawn == pawn;
}

bool akvr_camera_locomotion_reference(float& referenceYaw)
{
    return !akvr_gamepad_menu() && akvr_camera_arm_reference(referenceYaw);
}
bool akvr_camera_roomscale_allowed() {
    float reference=0;
    return akvr_camera_locomotion_reference(reference) && g_pitchUnlink==0 && g_basePitchKeep<.001f;
}

HeadTrackState akvr_head_state()
{
    HeadTrackState s{};
    s.on = g_htOn; s.installed = g_htInstalled;
    s.yaw = g_htYaw; s.pitch = g_htPitch; s.roll = g_htRoll;
    s.leanX = g_htLX; s.leanY = g_htLY; s.leanZ = g_htLZ;
    s.posScale = g_posScale;
    s.fovDelta = g_fovDelta;
    return s;
}

void  akvr_head_pos_scale_mul(float f)
{
    g_posScale *= f;
    if (g_posScale < 5.0f)    g_posScale = 5.0f;
    if (g_posScale > 5000.0f) g_posScale = 5000.0f;
}
float akvr_head_pos_scale() { return g_posScale; }
void  akvr_head_pos_scale_set(float v)
{
    g_posScale = v;
    if (g_posScale < 5.0f)    g_posScale = 5.0f;
    if (g_posScale > 5000.0f) g_posScale = 5000.0f;
}

void  akvr_head_fov_add(float d)
{
    g_fovDelta += d;
    if (g_fovDelta < -70.0f) g_fovDelta = -70.0f;   // keep the final FOV sane
    if (g_fovDelta >  70.0f) g_fovDelta =  70.0f;    // headroom to grow the square view
}
float akvr_head_fov_delta() { return g_fovDelta; }
void  akvr_head_fov_set(float v)
{
    g_fovDelta = v;
    if (g_fovDelta < -70.0f) g_fovDelta = -70.0f;
    if (g_fovDelta >  70.0f) g_fovDelta =  70.0f;
}

void  akvr_head_set_eye(int e)
{
    g_curEye = (e < 0) ? -1 : (e == 1) ? 1 : 0;
    proj_refresh_jitter();
}
void  akvr_head_stereo_add(float d)
{
    g_stereoHalfUU += d;
    if (g_stereoHalfUU < 0.0f)  g_stereoHalfUU = 0.0f;    // 0 = mono (no separation)
    if (g_stereoHalfUU > 80.0f) g_stereoHalfUU = 80.0f;
}
float akvr_head_stereo() { return g_stereoHalfUU; }

void  akvr_head_shoulder_set(float v)
{
    g_shoulderUU = v;
    if (g_shoulderUU < -200.0f) g_shoulderUU = -200.0f;
    if (g_shoulderUU >  200.0f) g_shoulderUU =  200.0f;
}
float akvr_head_shoulder() { return g_shoulderUU; }
void  akvr_head_menu_side_set(float v) { g_menuSideUU = v < -400.0f ? -400.0f : (v > 400.0f ? 400.0f : v); }   // MENUSIDE
float akvr_head_menu_side() { return g_menuSideUU; }
void  akvr_head_pitch_keep_set(float v) { g_basePitchKeep = v < 0.0f ? 0.0f : (v > 1.0f ? 1.0f : v); }
float akvr_head_pitch_keep() { return g_basePitchKeep; }
void  akvr_head_pitch_unlink_set(int mode) { g_pitchUnlink = mode < 0 ? 0 : (mode > 2 ? 2 : mode); }
int   akvr_head_pitch_unlink() { return g_pitchUnlink; }
void  akvr_head_stick_height_set(float m) { g_stickHeightM = m < 0.0f ? 0.0f : (m > 1.5f ? 1.5f : m); }   // HEIGHTLIMIT: max 1.5 m
float akvr_head_stick_height() { return g_stickHeightM; }
void  akvr_cam_tp_pitch_max_set(float d) { g_tpPitchMax = d < 10.0f ? 10.0f : (d > 60.0f ? 60.0f : d); }   // TPPITCH
float akvr_cam_tp_pitch_max() { return g_tpPitchMax; }
long  akvr_cam_tp_pitch_holds() { return g_tpPitchHolds; }
long  akvr_cam_tp_no_body() { return g_tpNoBody; }
void  akvr_head_shoulder_add(float d) { akvr_head_shoulder_set(g_shoulderUU + d); }

void  akvr_head_offset_up_set(float v)
{
    g_offUpUU = v;
    if (g_offUpUU < -400.0f) g_offUpUU = -400.0f;
    if (g_offUpUU >  400.0f) g_offUpUU =  400.0f;
}
float akvr_head_offset_up() { return g_offUpUU; }

void  akvr_head_camfix_set(bool on) { g_camFixOn = on; }
bool  akvr_head_camfix()            { return g_camFixOn; }

// Dump the ring buffer, oldest first, next to the exe. Called off the hot path (a
// key press in Present), so plain file I/O is fine here.
int akvr_camera_trace_dump(const wchar_t* path)
{
    if (!g_trace || g_traceLen <= 0) return 0;
    FILE* f = _wfopen(path, L"wb");
    if (!f) return 0;
    fprintf(f, "t_sec,frame,eye,base_yaw_deg,final_yaw_deg,final_pitch_deg,final_roll_deg,"
               "cam_x,cam_y,cam_z,delta_x,delta_y,delta_z,eye_offset_uu,"
               "lean_x_m,lean_y_m,lean_z_m,"
               "head_yaw_deg,head_pitch_deg,head_roll_deg,"
               "base_pitch_deg,base_roll_deg,"
               "raw_head_yaw,raw_head_pitch,raw_head_roll,display_roll,"
               "live_yaw,live_pitch,live_roll\n");
    // Oldest first: when the buffer has wrapped, the oldest record is the one we are
    // about to overwrite next.
    int start = (g_traceLen == kTraceCap) ? g_traceHead : 0;
    for (int i = 0; i < g_traceLen; ++i)
    {
        const TraceRec& r = g_trace[(start + i) % kTraceCap];
        fprintf(f, "%.6f,%llu,%d,%.4f,%.4f,%.4f,%.4f,%.3f,%.3f,%.3f,"
                   "%.4f,%.4f,%.4f,%.4f,%.4f,%.4f,%.4f,"
                   "%.4f,%.4f,%.4f,%.4f,%.4f,"
                   "%.4f,%.4f,%.4f,%.4f,"
                   "%.4f,%.4f,%.4f\n",
                r.t, (unsigned long long)r.frame, r.eye, r.baseYaw,
                r.fyaw, r.fpitch, r.froll, r.camX, r.camY, r.camZ,
                r.dx, r.dy, r.dz, r.eyeUU, r.leanX, r.leanY, r.leanZ,
                r.headYaw, r.headPitch, r.headRoll, r.basePitch, r.baseRoll,
                r.rawHeadYaw, r.rawHeadPitch, r.rawHeadRoll, r.dispRoll,
                r.liveYaw, r.livePitch, r.liveRoll);
    }
    fclose(f);
    return g_traceLen;
}

void  akvr_head_offset_fwd_set(float v)
{
    g_offFwdUU = v;
    if (g_offFwdUU < -400.0f) g_offFwdUU = -400.0f;
    if (g_offFwdUU >  400.0f) g_offFwdUU =  400.0f;
}
float akvr_head_offset_fwd() { return g_offFwdUU; }
void  akvr_head_stereo_set(float v)
{
    g_stereoHalfUU = v;
    if (g_stereoHalfUU < 0.0f)  g_stereoHalfUU = 0.0f;
    if (g_stereoHalfUU > 80.0f) g_stereoHalfUU = 80.0f;
}

// =============================== Shutdown cleanup ============================
// Restore the original game code for all hand-assembled patches so the process
// can exit without executing code in caves that may reference DLL state.
void akvr_camera_shutdown()
{
    // This only runs at process exit. Restoring the original bytes is a courtesy,
    // not a necessity (the process is dying), so if anything faults here we must
    // NOT let it surface as the game's "Fatal error" box on the way out â€” swallow it.
    __try {
        if (g_installed && g_target)
            write_code((void*)g_target, g_readOrig, sizeof(g_readOrig));
        if (g_epiPatched && g_epiAddr)   // only restore the detour if we actually wrote it
            write_code((void*)g_epiAddr, g_epiOrig, sizeof(g_epiOrig));
        akvr_proj_uninstall();
    } __except (EXCEPTION_EXECUTE_HANDLER) {}
}
bool akvr_cam_restore() { return g_camRestore; }               // CAMRESTORE
void akvr_cam_restore_set(bool on) { g_camRestore = on; }
bool akvr_cam_smooth() { return g_camSmooth; }                 // CAMSMOOTH
void akvr_cam_smooth_set(bool on) { g_camSmooth = on; }
long akvr_cam_smooth_events() { return g_smoothEvents; }
bool akvr_cam_swing() { return g_swingEase; }                  // SWINGEASE
void akvr_cam_swing_set(bool on) { g_swingEase = on; }
bool akvr_cam_aim_head() { return g_aimHead; }                 // AIMHEAD
bool akvr_cam_aim_head_now() { return g_rbHead; }              // AIMTRIGGER2: the head is in the read-back now
long akvr_cam_exact_writes() { return g_exWrites; }            // DIVEFIX: finalizes whose rotation exact_head wrote
bool akvr_cam_exact_on() { return g_exOn; }
long akvr_cam_aim_head_frames() { return g_aimFrames; }
long akvr_gadget_hand_frames() { return g_gadgetHandFrames; }   // GADGETAIM diag
// GADGETAIM diag for the script log: hand-aimed read-backs, and whether the head is in the game's aim right now
extern "C" __declspec(dllexport) long akvr_gadget_aim_diag(int* headInAim) { if (headInAim) *headInAim = g_rbHead ? 1 : 0; return g_gadgetHandFrames; }
void akvr_cam_aim_head_set(bool on) { g_aimHead = on; }

// FIRSTPERSON (above)
void  akvr_fp_set(bool on) { g_fpOn = on; if (!on) { g_fpActive = false; g_fpOffOk = false; } }
bool  akvr_fp() { return g_fpOn; }
bool  akvr_fp_active() { return g_fpActive && !akvr_batarang_remote_camera_active(); }
bool  akvr_camera_fp_wheel_held() { return g_fpWheelHeld.load() && !native_pause_menu_open(); }
bool  akvr_fp_level_view() {
    const auto tick = g_fpLevelAt.load(), now = GetTickCount64();
    const bool wheel = akvr_radial_wheel_open();
    return tick && (now - tick < 100 || wheel) && akvr_fp_active() && g_htOn &&
        !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected() &&
        !pause_blocks_fp() && !akvr_xr_screen_frozen() && !aim_blocks_fp();   // GADGETFP
}
extern "C" __declspec(dllexport) int akvr_fp_tracked_prompts() { return akvr_fp_level_view() ? 1 : 0; }
extern "C" __declspec(dllexport) void akvr_fp_grapple_accepted(uintptr_t pawn, uint32_t shot, int sourceRail)
{
    if (pawn && shot) g_grappleAccepted.publish({pawn, GetTickCount64(), shot, sourceRail != 0});
}

extern "C" __declspec(dllexport) int akvr_fp_grapple_arm_phase(uintptr_t pawn)
{
    GrappleArmView sample{};
    const auto now = GetTickCount64();
    return akvr_fp_active() && gaze_camera_eligible() && g_grappleArmView.read(sample) && sample.pawn == pawn &&
        sample.tick && now >= sample.tick && now - sample.tick < 100 ? sample.phase : 0;
}
extern "C" __declspec(dllexport) int akvr_fp_head_hide_active()
{
    if (native_pause_menu_open()) return 0;
    if (akvr_batarang_remote_camera_active()) return 0;
    if (!g_fpHeadHideAllowed.load(std::memory_order_acquire)) return 0;
    if (g_fpOn && akvr_camera_fp_wheel_held()) return 1;
    const auto tick = g_fpActiveAt.load(), now = GetTickCount64();
    const bool wheel = akvr_radial_wheel_open();
    return g_fpActive.load() && tick && now >= tick && (now - tick < 100 || wheel) && g_htOn &&
        !akvr_xr_menu_scene() && !akvr_xr_main_menu_detected() &&
        !pause_blocks_fp() && !akvr_xr_screen_frozen() ? 1 : 0;
}
extern "C" __declspec(dllexport) void akvr_fp_challenge_defer(int defer)
{
    if (defer) {
        g_fpChallengeDeferTick.store(GetTickCount64(), std::memory_order_release);
        g_fpChallengeDefer.store(1, std::memory_order_release);
    } else {
        g_fpChallengeDefer.store(0, std::memory_order_release);
        g_fpChallengeDeferTick.store(0, std::memory_order_release);
    }
}
void akvr_dual_takedown_third_person_set(bool on)
{
    g_dualTakedownThirdPerson.store(on, std::memory_order_release);
}
bool akvr_dual_takedown_third_person()
{
    return g_dualTakedownThirdPerson.load(std::memory_order_acquire);
}
extern "C" __declspec(dllexport) int akvr_dual_takedown_third_person_enabled()
{
    return g_dualTakedownThirdPerson.load(std::memory_order_acquire) ? 1 : 0;
}
extern "C" __declspec(dllexport) void akvr_fp_takedown_defer(int defer)
{
    if (defer) {
        g_fpTakedownDeferTick.store(GetTickCount64(), std::memory_order_release);
        g_fpTakedownDefer.store(1, std::memory_order_release);
    } else {
        g_fpTakedownDefer.store(0, std::memory_order_release);
        g_fpTakedownDeferTick.store(0, std::memory_order_release);
    }
}
extern "C" __declspec(dllexport) void akvr_world_reset()
{
    restore_gameplay_view();
    g_fpChallengeDefer.store(0, std::memory_order_release);
    g_fpChallengeDeferTick.store(0, std::memory_order_release);
    g_fpTakedownDefer.store(0, std::memory_order_release);
    g_fpTakedownDeferTick.store(0, std::memory_order_release);
    g_fpHeadHideAllowed.store(true, std::memory_order_release);
    g_fpTorsoAnchor.publish({});
    g_lastFpWheelView.publish({});
    g_battleCamera.publish({});
    g_battleRay.publish({});
    g_battleDepth.publish({});
    g_cockpitDriver.publish({});
    g_fpActive.store(false);
    g_fpActiveAt.store(0);
    g_fpLevelAt.store(0);
    g_worldResetRequested.store(true, std::memory_order_release);
}
extern "C" __declspec(dllexport) int akvr_fp_traversal_observe(uintptr_t pawn)
{
    g_fpTraversal.publish({pawn, GetTickCount64(), 0});
    return g_fpActive.load() ? 1 : 0;
}
extern "C" __declspec(dllexport) int akvr_fp_traversal_observe_v2(uintptr_t pawn, int flags)
{
    g_fpTraversal.publish({pawn, GetTickCount64(), flags});
    return g_fpActive.load() ? 1 : 0;
}
extern "C" __declspec(dllexport) int akvr_fp_grapple_body_active(uintptr_t pawn)
{
    GrappleBodyAnchor anchor{};
    return pawn && read_grapple_body_anchor(anchor) && anchor.pawn == pawn;
}

static int fp_torso_anchor(uintptr_t mesh, float position[3], float* heading)
{
    GrappleBodyAnchor grapple{};
    if (mesh && position && read_grapple_body_anchor(grapple) && grapple.mesh == mesh) {
        uintptr_t pawn = 0;
        if (!g_fpPc || !fp_rd(g_fpPc + kControllerPawn, pawn) || pawn != grapple.pawn) return 0;
        __try {
            const auto* root = reinterpret_cast<const float*>(pawn + kPawnLocation);
            position[0] = root[0] + grapple.offset.x;
            position[1] = root[1] + grapple.offset.y;
            position[2] = root[2] + grapple.offset.z;
            if (heading) *heading = static_cast<uint16_t>(grapple.yaw) * late_camera::to_rad;
            return 1;
        } __except (EXCEPTION_EXECUTE_HANDLER) { return 0; }
    }
    TorsoAnchor anchor{};
    const auto now = GetTickCount64();
    if (!mesh || !position || !g_fpRemoveLocomotionBob.load() || !akvr_fp_level_view() ||
        !g_fpTorsoAnchor.read(anchor) || anchor.mesh != mesh || !anchor.tick ||
        now < anchor.tick || now - anchor.tick >= 100) return 0;
    uintptr_t pawn = 0;
    if (!g_fpPc || !fp_rd(g_fpPc + kControllerPawn, pawn) || pawn != anchor.pawn) return 0;
    __try {
        const auto* root = reinterpret_cast<const float*>(pawn + kPawnLocation);
        const auto yawUnits = static_cast<uint16_t>(*reinterpret_cast<const int32_t*>(pawn + kPawnYaw));
        const float yaw = yawUnits * ROT2DEG * DEG2RAD;
        akvr::body::place_body_offset(position, root, anchor.offset, yaw);
        if (heading) *heading = yaw;
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { return 0; }
    return 1;
}
extern "C" __declspec(dllexport) int akvr_fp_torso_anchor(uintptr_t mesh, float position[3])
{
    return fp_torso_anchor(mesh, position, nullptr);
}
extern "C" __declspec(dllexport) int akvr_fp_torso_pose(uintptr_t mesh, float position[3], float* heading)
{
    return heading ? fp_torso_anchor(mesh, position, heading) : 0;
}
extern "C" __declspec(dllexport) int akvr_fp_torso_lean(float position[3])
{
    TorsoLean lean{};
    const auto now = GetTickCount64();
    GrappleBodyAnchor grapple{};
    if (!position || (!akvr_fp_level_view() && !read_grapple_body_anchor(grapple)) || !g_fpTorsoLean.read(lean) ||
        !lean.tracking || lean.tracking != akvr_xr_head_tracking_generation() ||
        now < lean.tick || now - lean.tick >= 100) return 0;
    const auto correction = akvr_roomscale_camera_correction();
    position[0] = lean.world[0] - correction.x;
    position[1] = lean.world[1] - correction.z;
    position[2] = lean.world[2];
    return std::isfinite(position[0]) && std::isfinite(position[1]) && std::isfinite(position[2]) ? 1 : 0;
}
void  akvr_fp_fwd_set(float cm) { if (std::isfinite(cm)) g_fpFwdCm = std::clamp(cm, kAkvrFpForwardMinCm, kAkvrFpForwardMaxCm); }
float akvr_fp_fwd() { return g_fpFwdCm; }
void  akvr_fp_side_set(float cm) { if (std::isfinite(cm)) g_fpSideCm.store(std::clamp(cm, -30.0f, 30.0f)); }
float akvr_fp_side() { return g_fpSideCm.load(); }
void  akvr_fp_up_set(float cm) { if (std::isfinite(cm)) g_fpUpCm = std::clamp(cm, kAkvrFpUpMinCm, kAkvrFpUpMaxCm); }
float akvr_fp_up() { return g_fpUpCm; }
void  akvr_fp_crouch_fwd_set(float cm) { if (std::isfinite(cm)) g_fpCrouchFwdCm = std::clamp(cm, kAkvrFpCrouchOffsetMinCm, kAkvrFpCrouchOffsetMaxCm); }
float akvr_fp_crouch_fwd() { return g_fpCrouchFwdCm; }
void  akvr_fp_crouch_up_set(float cm) { if (std::isfinite(cm)) g_fpCrouchUpCm = std::clamp(cm, kAkvrFpCrouchOffsetMinCm, kAkvrFpCrouchOffsetMaxCm); }
float akvr_fp_crouch_up() { return g_fpCrouchUpCm; }
void  akvr_fp_crouch_torso_upright_set(float fraction) { if (std::isfinite(fraction)) g_fpCrouchTorsoUpright = std::clamp(fraction, 0.0f, 1.0f); }
float akvr_fp_crouch_torso_upright() { return g_fpCrouchTorsoUpright; }
void  akvr_fp_crouch_torso_lift_set(float cm) { if (std::isfinite(cm)) g_fpCrouchTorsoLiftCm = std::clamp(cm, -10.0f, 20.0f); }
float akvr_fp_crouch_torso_lift() { return g_fpCrouchTorsoLiftCm; }
extern "C" __declspec(dllexport) int akvr_fp_crouch_torso_settings(float* uprightFraction, float* liftCm)
{
    if (uprightFraction) *uprightFraction = g_fpCrouchTorsoUpright;
    if (liftCm) *liftCm = g_fpCrouchTorsoLiftCm;
    return 1;
}
void  akvr_fp_head_set(bool on) { g_fpHeadOn = on; }
bool  akvr_fp_head() { return g_fpHeadOn; }
void  akvr_fp_remove_locomotion_bob_set(bool on) { g_fpRemoveLocomotionBob.store(on); }
bool  akvr_fp_remove_locomotion_bob() { return g_fpRemoveLocomotionBob.load(); }
void  akvr_fp_smooth_set(float s) { g_fpSmoothS = s < 0.0f ? 0.0f : (s > 0.5f ? 0.5f : s); }
float akvr_fp_smooth() { return g_fpSmoothS; }
void  akvr_fp_lean_min_set(float cm) { g_fpLeanMinCm = cm < 0.0f ? 0.0f : (cm > 40.0f ? 40.0f : cm); }   // LEANBACK
float akvr_fp_lean_min() { return g_fpLeanMinCm; }
const char* akvr_fp_status() { return g_fpOn ? g_fpWhy : "off"; }
extern "C" __declspec(dllexport) const char* akvr_fp_diag_c()   // AKN logs it every second
{
    static char s[384];
    snprintf(s, sizeof(s), "first person %s, active %d | %s | head frames %ld, not on foot %ld, skeleton searches %ld | smoothed head %.0f %.0f %.0f | lean-back holds %ld",
             g_fpOn ? "on" : "off", g_fpActive ? 1 : 0, akvr_fp_status(), g_fpFrames, g_fpMisses, g_fpScans, g_fpOff[0], g_fpOff[1], g_fpOff[2], g_fpLeanClamps);
    return s;
}

// HEADSTEER: panel switch (saved as headsteer=) + test exports (AKN command `headsteer N`, per-second "HEADSTEER" log line)
bool akvr_cam_head_steer() { return g_headSteer != 0; }
void akvr_cam_head_steer_set(bool on) { InterlockedExchange(&g_headSteer, on ? 1 : 0); }
extern "C" __declspec(dllexport) void akvr_set_headsteer(int on) { InterlockedExchange(&g_headSteer, on); }
extern "C" __declspec(dllexport) int akvr_game_rot(float* yawPitch)
{
    if (!g_bYaw || !g_bPitch || !yawPitch) return 0;
    __try { yawPitch[0] = (float)(*g_bYaw) * ROT2DEG; yawPitch[1] = (float)(*g_bPitch) * ROT2DEG;
            yawPitch[2] = g_dYaw ? (float)(*g_dYaw) * ROT2DEG : 0.0f; yawPitch[3] = g_dPitch ? (float)(*g_dPitch) * ROT2DEG : 0.0f; }   // + the head offset added
    __except (EXCEPTION_EXECUTE_HANDLER) { return 0; }
    return g_headSteer != 0 ? 2 : 1;
}

unsigned akvr_gaze_options() { return g_gazeOptions.load(std::memory_order_relaxed); }

void akvr_gaze_set(AkvrGazeOption option, bool enabled)
{
    if (enabled) g_gazeOptions.fetch_or(option, std::memory_order_relaxed);
    else g_gazeOptions.fetch_and(~static_cast<unsigned>(option), std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) unsigned akvr_gaze_read_v1(GazeSample* output)
{
    if (!output) return 0;
    *output = {};
    const auto options = akvr_gaze_options();
    if (!options || !gaze_camera_eligible()) return options;
    GazeSample sample{};
    if (!g_gaze.read(sample)) return options;
    const uint64_t now = GetTickCount64();
    const uint64_t generation = akvr_xr_head_tracking_generation();
    if (generation && sample.generation == generation && now >= sample.tick && now - sample.tick <= 100)
        *output = sample;
    return options;
}

extern "C" __declspec(dllexport) void akvr_gameplay_view_before_update_v1(uintptr_t camera)
{
    if (!camera) return;
    AcquireSRWLockExclusive(&g_gameplayViewLock);
    if (camera == g_actualViewCamera || camera == cam_base()) restore_actual_view_locked();
    restore_gameplay_view_locked(camera);
    if (camera == cam_base())
        g_gameplayViewUpdate.publish({camera, GetTickCount64(), akvr_camera_finalize_count()});
    ReleaseSRWLockExclusive(&g_gameplayViewLock);
}

extern "C" __declspec(dllexport) void akvr_kick_approach_eye_v1(uintptr_t pawn, uintptr_t mesh, float x, float y, float z)
{
    if (std::isfinite(x) && std::isfinite(y) && std::isfinite(z))
        g_fpKickApproach.publish({pawn, mesh, GetTickCount64(), {x,y,z}});
}

extern "C" __declspec(dllexport) void akvr_combat_gesture_view_v1(uintptr_t pawn)
{
    g_fpGestureView.publish({pawn, pawn ? GetTickCount64() : 0});
}

extern "C" __declspec(dllexport) void akvr_fp_grab_camera_v1(uintptr_t pawn)
{
    g_fpGrabCamera.publish({pawn, pawn ? GetTickCount64() : 0, pawn ? 1 : 0});
}

extern "C" __declspec(dllexport) void akvr_fp_grab_camera_v2(uintptr_t pawn, int mode)
{
    g_fpGrabCamera.publish({pawn, (pawn && mode > 0) ? GetTickCount64() : 0, pawn ? mode : 0});
}

extern "C" __declspec(dllexport) void akvr_redirect_landing_v1(uintptr_t pawn)
{
    g_fpRedirectLanding.publish({pawn, pawn ? GetTickCount64() : 0});
}

extern "C" __declspec(dllexport) void akvr_combat_crouch_drop_v1(uintptr_t pawn, float dropCm)
{
    if (!std::isfinite(dropCm)) dropCm = 0.0f;
    g_fpCombatCrouch.publish({pawn, (pawn && fabsf(dropCm) > 0.01f) ? GetTickCount64() : 0, std::clamp(dropCm, -60.0f, 90.0f)});
}

extern "C" __declspec(dllexport) void akvr_redirect_heading_v1(uintptr_t pawn, float degrees)
{
    if (!std::isfinite(degrees)) return;
    g_fpRedirectHeading.publish({pawn, pawn ? GetTickCount64() : 0, std::remainder(degrees, 360.0f)});
}

extern "C" __declspec(dllexport) int akvr_direct_head_pose_read_v1(DirectHeadSample* output)
{
    if (!output) return 0;
    *output = {};
    GazeSample gaze{};
    if (!(akvr_gaze_read_v1(&gaze) & AKVR_GAZE_DIRECT_HEAD) || !gaze.generation) return 0;
    DirectHeadSample pose{};
    const uint64_t now = GetTickCount64();
    if (!g_directHeadSample.read(pose) || pose.generation != gaze.generation ||
        pose.recenter != g_directHeadRecenter.load() || now < pose.tick || now - pose.tick > 100 ||
        !std::isfinite(pose.yaw) || !std::isfinite(pose.pitch) || !std::isfinite(pose.roll)) return 0;
    GrappleBodyAnchor grapple{};
    GrappleRailExit exit{};
    const bool matchView = akvr_fp_level_view() || read_grapple_rail_exit(exit) || read_grapple_body_anchor(grapple);
    const float horizontal = gaze.direction[0]*gaze.direction[0] + gaze.direction[1]*gaze.direction[1];
    if (matchView && horizontal > 1e-6f)
        pose.heading = std::remainder(std::atan2(gaze.direction[1], gaze.direction[0]) * RAD2DEG - pose.yaw, 360.f);
    else if (matchView && g_bYaw)
        pose.heading = static_cast<int16_t>(camera_view_yaw()) * ROT2DEG;
    else
        pose.heading = gaze.gameYaw * ROT2DEG;
    *output = pose;
    return 1;
}

namespace {
    struct BatmobileRigState {
        std::atomic<uintptr_t> mesh{0};
        std::atomic<float> lx{110.0f}, ly{0.0f}, lz{115.0f};
    } g_bmRig;
}

extern "C" __declspec(dllexport) void akvr_hud_set_batmobile_rig(uintptr_t meshPtr, float lx, float ly, float lz)
{
    if (!meshPtr || !std::isfinite(lx) || !std::isfinite(ly) || !std::isfinite(lz)) {
        g_bmRig.mesh.store(0, std::memory_order_release);
        return;
    }
    g_bmRig.lx.store(lx, std::memory_order_relaxed);
    g_bmRig.ly.store(ly, std::memory_order_relaxed);
    g_bmRig.lz.store(lz, std::memory_order_relaxed);
    g_bmRig.mesh.store(meshPtr, std::memory_order_release);
}

namespace {
    struct PlayableArmBones {
        uintptr_t mesh, asset;
        int index[6];
    };
    akvr::AtomicSnapshot<PlayableArmBones> playableArmBones;
}

extern "C" __declspec(dllexport) void akvr_bind_playable_arm_bones(uintptr_t mesh, uintptr_t asset,
    int leftUpper, int leftElbow, int leftHand, int rightUpper, int rightElbow, int rightHand)
{
    playableArmBones.publish({mesh, asset, {leftUpper, leftElbow, leftHand, rightUpper, rightElbow, rightHand}});
}

bool akvr_camera_sample_arm_bones(hud_attachments::RigPose& out)
{
    out = {};
    struct BoneAtomRaw { float qx, qy, qz, qw; float tx, ty, tz; float scale; };
    static_assert(sizeof(BoneAtomRaw) == 32);
    uint32_t mask = 0;

    if (g_fpActor && g_fpMesh && g_fpMeshOff >= 0 && g_fpMeshVt)
    {
        __try
        {
            uintptr_t q = 0, qv = 0;
            if (fp_rd(g_fpActor + g_fpMeshOff, q) && q == g_fpMesh && fp_rd(q, qv) && qv == g_fpMeshVt)
            {
                uintptr_t dataPtr = 0;
                int32_t count = 0;
                if (fp_rd(q + 1012, dataPtr) && dataPtr)
                {
                    memcpy(&count, (const void*)(q + 1020), sizeof(count));
                    PlayableArmBones rig{};
                    uintptr_t asset = 0;
                    if (count > 0 && count <= 8192 && playableArmBones.read(rig) && rig.mesh == q &&
                        fp_rd(q + 640, asset) && asset && asset == rig.asset)
                    {
                        BoneAtomRaw comp{};
                        memcpy(&comp, (const void*)(q + 2320), sizeof(comp));
                        const float clen2 = comp.qx * comp.qx + comp.qy * comp.qy + comp.qz * comp.qz + comp.qw * comp.qw;
                        if (std::isfinite(clen2) && clen2 >= 0.98f && clen2 <= 1.02f && std::isfinite(comp.scale) && comp.scale > 0.0f)
                        {
                            const float cinv = 1.0f / sqrtf(clen2);
                            const float cqx = comp.qx * cinv, cqy = comp.qy * cinv, cqz = comp.qz * cinv, cqw = comp.qw * cinv;
                            for (int i = 0; i < 6; ++i)
                            {
                                if (rig.index[i] < 0 || rig.index[i] >= count) continue;
                                BoneAtomRaw atom{};
                                memcpy(&atom, (const void*)(dataPtr + (uintptr_t)rig.index[i] * sizeof(BoneAtomRaw)), sizeof(atom));
                                const float alen2 = atom.qx * atom.qx + atom.qy * atom.qy + atom.qz * atom.qz + atom.qw * atom.qw;
                                if (!std::isfinite(alen2) || alen2 < 0.98f || alen2 > 1.02f ||
                                    !std::isfinite(atom.tx) || !std::isfinite(atom.ty) || !std::isfinite(atom.tz)) continue;
                                const float ainv = 1.0f / sqrtf(alen2);
                                const float aqx = atom.qx * ainv, aqy = atom.qy * ainv, aqz = atom.qz * ainv, aqw = atom.qw * ainv;
                                // World position: comp.T + rotate(comp.Q, atom.T * comp.scale)
                                const float vx = atom.tx * comp.scale, vy = atom.ty * comp.scale, vz = atom.tz * comp.scale;
                                const float tx = 2.0f * (cqy * vz - cqz * vy);
                                const float ty = 2.0f * (cqz * vx - cqx * vz);
                                const float tz = 2.0f * (cqx * vy - cqy * vx);
                                out.bones[i].position[0] = comp.tx + vx + cqw * tx + (cqy * tz - cqz * ty);
                                out.bones[i].position[1] = comp.ty + vy + cqw * ty + (cqz * tx - cqx * tz);
                                out.bones[i].position[2] = comp.tz + vz + cqw * tz + (cqx * ty - cqy * tx);
                                // World rotation: Normalize(comp.Q * atom.Q)
                                float rx = cqw * aqx + cqx * aqw + cqy * aqz - cqz * aqy;
                                float ry = cqw * aqy - cqx * aqz + cqy * aqw + cqz * aqx;
                                float rz = cqw * aqz + cqx * aqy - cqy * aqx + cqz * aqw;
                                float rw = cqw * aqw - cqx * aqx - cqy * aqy - cqz * aqz;
                                const float rlen = sqrtf(rx * rx + ry * ry + rz * rz + rw * rw);
                                if (!(rlen > 1e-4f) || !std::isfinite(rlen)) continue;
                                out.bones[i].rotation[0] = rx / rlen;
                                out.bones[i].rotation[1] = ry / rlen;
                                out.bones[i].rotation[2] = rz / rlen;
                                out.bones[i].rotation[3] = rw / rlen;
                                mask |= 1u << i;
                            }
                        }
                    }
                }
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
    }

    // Batmobile dashboard anchor (bone index 6): sampled directly from Batmobile SkeletalMeshComponent
    // LocalToWorld (comp at +2320) for 1-to-1 zero-lag dashboard tracking while driving.
    const uintptr_t bmMesh = g_bmRig.mesh.load(std::memory_order_acquire);
    if (bmMesh)
    {
        __try
        {
            BoneAtomRaw comp{};
            memcpy(&comp, (const void*)(bmMesh + 2320), sizeof(comp));
            const float clen2 = comp.qx * comp.qx + comp.qy * comp.qy + comp.qz * comp.qz + comp.qw * comp.qw;
            if (std::isfinite(clen2) && clen2 >= 0.98f && clen2 <= 1.02f &&
                std::isfinite(comp.tx) && std::isfinite(comp.ty) && std::isfinite(comp.tz) &&
                std::isfinite(comp.scale) && comp.scale > 0.0f)
            {
                const float cinv = 1.0f / sqrtf(clen2);
                const float cqx = comp.qx * cinv, cqy = comp.qy * cinv, cqz = comp.qz * cinv, cqw = comp.qw * cinv;
                const float vx = g_bmRig.lx.load(std::memory_order_relaxed) * comp.scale;
                const float vy = g_bmRig.ly.load(std::memory_order_relaxed) * comp.scale;
                const float vz = g_bmRig.lz.load(std::memory_order_relaxed) * comp.scale;
                const float tx = 2.0f * (cqy * vz - cqz * vy);
                const float ty = 2.0f * (cqz * vx - cqx * vz);
                const float tz = 2.0f * (cqx * vy - cqy * vx);
                out.bones[6].position[0] = comp.tx + vx + cqw * tx + (cqy * tz - cqz * ty);
                out.bones[6].position[1] = comp.ty + vy + cqw * ty + (cqz * tx - cqx * tz);
                out.bones[6].position[2] = comp.tz + vz + cqw * tz + (cqx * ty - cqy * tx);
                // Orient card upright facing the driver: card +X = UE +Y (right), +Y = UE +Z (up), +Z = UE +X (forward).
                constexpr float aqx = 0.5f, aqy = 0.5f, aqz = 0.5f, aqw = 0.5f;
                float rx = cqw * aqx + cqx * aqw + cqy * aqz - cqz * aqy;
                float ry = cqw * aqy - cqx * aqz + cqy * aqw + cqz * aqx;
                float rz = cqw * aqz + cqx * aqy - cqy * aqx + cqz * aqw;
                float rw = cqw * aqw - cqx * aqx - cqy * aqy - cqz * aqz;
                const float rlen = sqrtf(rx * rx + ry * ry + rz * rz + rw * rw);
                if (rlen > 1e-4f && std::isfinite(rlen))
                {
                    out.bones[6].rotation[0] = rx / rlen;
                    out.bones[6].rotation[1] = ry / rlen;
                    out.bones[6].rotation[2] = rz / rlen;
                    out.bones[6].rotation[3] = rw / rlen;
                    mask |= 1u << 6;
                }
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
    }

    out.mask = mask;
    return mask != 0;
}
