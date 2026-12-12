// HEADTICK (2026-12-11, JJ: "make it so that the grappling hook reticles appear at the grappling hook locations as you move your
// head around, not just when you move the camera"). HS2: the head in the camera rotation the game reads back steers nothing on foot
// (walking and the grapple pick follow the camera). HS3 (LIVE): the aim the camera is built from = PlayerController +0xD0 pitch /
// +0xD4 yaw (int, 65536 = 360 deg) - a +20 deg write turned the game camera exactly 20 deg.
// STATIC: UWorld::Tick 0x140AA9960 loops over the controllers at its end (0x140AAA394-0x140AAA3EA, next = +0x2AC) and calls the
// camera's script event UpdateCamera(DeltaTime) through CallEvent 0x140F79150(object, FName [0x143120728], parms) at 0x140AAA3DB
// (camera = controller +0x478) - the same layout as Arkham City's world tick (BATMAN_CITY_PLAN HL1 "Looked up again").
// So the head goes INTO the controller's aim right after UpdateCamera (the next frame's gameplay - walking, the grapple search - sees
// where you look) and comes OUT again right before the next UpdateCamera (the camera, its boom and the picture are built from the
// game's own aim: no double turn, no boom swing, no feedback). City steered the controller for good and had to hold the boom
// (LOOKSTEER); this window avoids that.
// Command "headtick 0|1|2": 0 off, 1 up / down only (default; walking unchanged), 2 also left / right (Batman then walks where you
// look - City's "also left / right" option). Only while Batman is found on foot (akvr_character_pos), never in menus / Batmobile.
namespace htk {
using EvFn = void(__fastcall*)(void*, uint64_t, void*);
EvFn o_ev = nullptr;
float g_limP = 85.0f, g_capY = 150.0f; bool g_inWinPut = false;   // HT7: put_in called from the search window
volatile LONG g_mode = 6;   // HT6b (JJ 2026-12-12 "turn it on by default"): the head only inside the grapple search (HTWIN), up/down + left/right
int32_t g_ap = 0, g_ay = 0;   // what we added to the controller (units)
uintptr_t g_apc = 0;          // ... and to which controller
volatile LONG c_calls = 0, c_applied = 0, c_offFoot = 0, c_clamped = 0;
float g_lastP = 0, g_lastY = 0;
const uint64_t* name_upd() { return (const uint64_t*)(g_base + 0x3120728); }
bool rd32(uintptr_t a, int32_t& v) { return hsf::rd(a, &v, 4); }
// HTCOPY (HT1: JJ "the game camera is lifting up when I'm looking up with my head" although +0xD0 was taken out before UpdateCamera):
// the camera reads a COPY of the aim made during the tick. While steering (>= 3 deg), the first 60 such camera updates scan the
// controller and every object it points at (not the camera) for an int pair equal to the steered pitch + yaw; places that hold it in
// >= 80 % of them are the copies. From then on the head is also taken out of each copy before UpdateCamera (only while it still holds
// the steered value) and put back after. "headtick copies 0|1" (default 1), "headtick find" = search again.
struct Copy { int ptrOff; int off; int hits; };
Copy g_cand[64]; int g_nCand = 0, g_scanFrames = 0; Copy g_copy[16]; int g_nCopy = 0;
volatile LONG g_copiesOn = 1, g_findReq = 1; volatile LONG c_copyOut = 0;
uintptr_t obj_of(uintptr_t pc, int ptrOff) { if (ptrOff < 0) return pc; uintptr_t o = 0; return hsf::rd(pc + ptrOff, &o, 8) ? o : 0; }
void find_copies(uintptr_t pc, int32_t sp, int32_t sy)
{
    uintptr_t cam = 0; hsf::rd(pc + 0x478, &cam, 8);
    static int32_t buf[0x1000 / 4]; static uintptr_t q[0x1000 / 8];
    auto scan = [&](uintptr_t o, int ptrOff) {
        if (!hsf::rd(o, buf, sizeof buf)) return;
        for (int i = 0; i + 1 < 0x1000 / 4; ++i)
        {
            if (buf[i] != sp || buf[i + 1] != sy || (ptrOff < 0 && i * 4 == 0xD0)) continue;
            int k = 0; while (k < g_nCand && (g_cand[k].ptrOff != ptrOff || g_cand[k].off != i * 4)) ++k;
            if (k == g_nCand) { if (g_nCand >= 64) continue; g_cand[g_nCand++] = { ptrOff, i * 4, 0 }; }
            ++g_cand[k].hits;
        }
    };
    scan(pc, -1);
    if (hsf::rd(pc, q, sizeof q))
        for (int k = 1; k < 0x1000 / 8; ++k) { uintptr_t v = 0; if ((q[k] & 7) || q[k] == cam || q[k] == pc || !hsf::rd(q[k], &v, 8) || v < 0x10000) continue; scan(q[k], k * 8); }
    if (++g_scanFrames < 60) return;
    g_nCopy = 0;
    for (int k = 0; k < g_nCand; ++k)
    {
        logf("  HTCOPY place %s0x%X +0x%X held the steered aim in %d of %d camera updates", g_cand[k].ptrOff < 0 ? "controller" : "controller ptr +", g_cand[k].ptrOff < 0 ? 0 : g_cand[k].ptrOff, g_cand[k].off, g_cand[k].hits, g_scanFrames);
        if (g_cand[k].hits * 5 >= g_scanFrames * 4 && g_nCopy < 16) g_copy[g_nCopy++] = g_cand[k];
    }
    logf("HTCOPY: %d copies of the aim found (%d places seen) - the head is taken out of them before each camera update", g_nCopy, g_nCand);
    InterlockedExchange(&g_findReq, 0);
}
int32_t g_cpSaved[16][2]; bool g_cpOut[16];
void copies_out(uintptr_t pc)
{
    for (int i = 0; i < g_nCopy; ++i)
    {
        g_cpOut[i] = false;
        if (!g_copiesOn || (!g_ap && !g_ay)) continue;
        const uintptr_t o = obj_of(pc, g_copy[i].ptrOff); int32_t p = 0, y = 0;
        if (!o || !rd32(o + g_copy[i].off, p) || !rd32(o + g_copy[i].off + 4, y)) continue;
        int32_t cp = 0, cy = 0; rd32(pc + 0xD0, cp); rd32(pc + 0xD4, cy);
        if (p != cp || y != cy) continue;   // not holding the steered aim now: leave it
        hsf::wr32(o + g_copy[i].off, p - g_ap); hsf::wr32(o + g_copy[i].off + 4, y - g_ay);
        g_cpSaved[i][0] = p - g_ap; g_cpSaved[i][1] = y - g_ay; g_cpOut[i] = true; InterlockedIncrement(&c_copyOut);
    }
}
void copies_back(uintptr_t pc, int32_t ap, int32_t ay)
{
    for (int i = 0; i < g_nCopy; ++i)
    {
        if (!g_cpOut[i]) continue;
        const uintptr_t o = obj_of(pc, g_copy[i].ptrOff); int32_t p = 0, y = 0;
        if (o && rd32(o + g_copy[i].off, p) && rd32(o + g_copy[i].off + 4, y) && p == g_cpSaved[i][0] && y == g_cpSaved[i][1])
        { hsf::wr32(o + g_copy[i].off, p + ap); hsf::wr32(o + g_copy[i].off + 4, y + ay); }
    }
}
void take_out()
{
    if (g_apc && (g_ap || g_ay))
    {
        int32_t p = 0, y = 0;
        if (rd32(g_apc + 0xD0, p) && rd32(g_apc + 0xD4, y)) { hsf::wr32(g_apc + 0xD0, p - g_ap); hsf::wr32(g_apc + 0xD4, y - g_ay); }
    }
    g_ap = g_ay = 0;
}
void put_in(uintptr_t pc)
{
    g_apc = pc;
    const LONG mode = g_mode;
    if (!mode) return;
    using CpFn = int(*)(float*, float*); static CpFn cp = nullptr; static bool t = false;
    if (!t) { HMODULE hm = GetModuleHandleW(L"dinput8.dll"); cp = hm ? (CpFn)GetProcAddress(hm, "akvr_character_pos") : nullptr; t = hm != nullptr; }
    if (!cp || !cp(nullptr, nullptr)) { InterlockedIncrement(&c_offFoot); return; }   // Batman not found on foot (Batmobile, cutscene, menu)
    float yp[4] = {};
    if (!hsf::game_rot(yp)) return;
    int32_t p0 = 0, y0 = 0;
    if (!rd32(pc + 0xD0, p0) || !rd32(pc + 0xD4, y0)) return;
    const float k = 65536.0f / 360.0f;
    int32_t dp = (int32_t)lroundf(yp[3] * k), dy = (mode == 2 || mode == 4) ? (int32_t)lroundf(yp[2] * k) : 0;
    // HT4 (HT3 flip): the steer is capped at +-45 deg and may only SHRINK toward 0 to keep own + steer inside +-75 deg - the old
    // clamp turned it into the opposite direction when the stick already had the camera past the limit.
    // HT7 (JJ HT6b: high points found only with the stick - the steer sat at the 45 deg cap): inside the search window the camera never
    // sees the head, so the cap only keeps the aim's pitch inside +-g_limP (the game's own range) and yaw inside +-g_capY. "headtick lim P Y"
    const int32_t base = (int16_t)(uint16_t)p0, lim = (int32_t)(g_limP * k), cap = (int32_t)((g_inWinPut ? 89.0f : 45.0f) * k);
    const int32_t lo = (std::max)(-cap, (std::min)(0, -lim - base)), hi = (std::min)(cap, (std::max)(0, lim - base));
    if (dp < lo) { dp = lo; InterlockedIncrement(&c_clamped); }
    if (dp > hi) { dp = hi; InterlockedIncrement(&c_clamped); }
    { const int32_t capY = (int32_t)((g_inWinPut ? g_capY : 45.0f) * k); if (dy > capY) dy = capY; if (dy < -capY) dy = -capY; }
    if (hsf::wr32(pc + 0xD0, p0 + dp) && hsf::wr32(pc + 0xD4, y0 + dy)) { g_ap = dp; g_ay = dy; g_lastP = dp / k; g_lastY = dy / k; InterlockedIncrement(&c_applied); }
    if (g_srF) { char t[200]; _snprintf_s(t, sizeof(t), _TRUNCATE, "P,%.2f,%lu,%.2f,%.2f,%.2f,%.2f,%.2f,%d", sr_ms(), GetCurrentThreadId(), yp[2], yp[3], (int16_t)(uint16_t)p0 * 360.0f / 65536.0f, dp / k, dy / k, (int)g_inWinPut); sr_row(t); }   // STEERREC
}
// HTSHORT (HT1 lift): modes 3 / 4 = the head only from just after UpdateCamera to the START of the next UWorld::Tick
// (0x140AA9960, MinHook) - the HUD drawn after the camera (where the grapple markers are chosen, if City's layout holds) sees it,
// nothing in the tick can copy it into the camera. 3 = up / down, 4 = + left / right.
using TickFn = void(__fastcall*)(void*, int, float);
TickFn o_tick = nullptr; volatile LONG c_tickOut = 0;
void __fastcall hk_tick(void* world, int type, float dt)
{
    if (g_mode >= 3 && (g_ap || g_ay)) { take_out(); InterlockedIncrement(&c_tickOut); }
    o_tick(world, type, dt);
}
// HTFIX (HT2 LIVE: the camera carries EXACTLY the steer of its tick - camera pitch -19.45 with 15.5 deg steer, -34.97 without -
// because its rotation is decided inside the tick from the steered aim, before UpdateCamera). The grapple choice also needs the
// steer inside the tick (HT2 H1), so the CAMERA is corrected instead: at FillCameraCache 0x140129720 (the store of the final view,
// inside UpdateCamera; AKVR's stub sits at +0x24) a COPY of the view gets -steer in pitch / yaw and its position goes back along its
// orbit: the pivot = the point of the steered view ray nearest Batman's head (AKVR CHARPOS; TPPITCH's orbit), the camera = that pivot
// minus the unsteered direction x the same distance. The game's own camera state is untouched. "headtick fix 0|1" (default 1).
using FccFn = void(__fastcall*)(void*, int32_t*);
FccFn o_fcc = nullptr; volatile LONG g_fixOn = 2, c_fixed = 0, c_orbit = 0, c_fallback = 0, g_recN = 0; int32_t g_fixP = 0, g_fixY = 0, g_ownP = 0, g_ownY = 0; uintptr_t g_fixCam = 0;
bool g_win_used();
// HUDSTEER (probe.cpp mk_build): the steer in the aim now, degrees
bool hud_steer(float& pdeg, float& ydeg)
{
    const int32_t ap = g_ap, ay = g_ay;
    if (g_mode >= 5) { if (!g_win_used()) return false; pdeg = g_lastP; ydeg = g_mode == 6 ? g_lastY : 0.0f; return true; }   // HTWIN: the last steer a window used
    if (!g_mode || (!ap && !ay)) return false;
    pdeg = ap * 360.0f / 65536.0f; ydeg = ay * 360.0f / 65536.0f; return true;
}
// BOOMHOLD 2026-12-11 (HT4, JJ: "the camera is lifting up at an angle as I look up [with the head]"; the rotation was already exact):
// the boom POSITION is built from the steered aim too, and the orbit guess (pivot on the view ray nearest Batman's head) misses AK's
// shoulder boom. Arkham City LOOKSTEER held the boom offset. Here the boom is LEARNT: every on-foot camera update stores the camera's
// offset from Batman (yaw-local, by the pitch the camera was really built with, 3 deg bins, smoothed). The fix moves the camera by
// boom(own pitch) - boom(built pitch): Batman's lag, walls and pose cancel out, only the pitch difference moves it.
// "headtick pos 0|1|2": 0 rotation only, 1 the orbit guess, 2 (default) the learnt boom (orbit while its bins are unknown).
// BOOMFIT 2026-12-12 (HT5, JJ: the learnt bins "bounce"; the orbit makes a U - up a little looking up AND looking down = the boom's
// distance changes with pitch): one SMOOTH curve per axis instead of bins - offset(pitch) = a + b p + c p^2 + d p^3 (p radians,
// yaw-local), recursive least squares with slow forgetting, learnt only while Batman stands still (his origin moved < 1.5 units since
// the last camera update: no lag / run sway in the curve). Applied only inside the learnt pitch range (+-4 deg).
// "headtick pos 0|1|2|3": 0 rotation only, 1 orbit guess, 2 (default) smooth curve learnt while still, 3 curve learnt always.
volatile LONG g_posMode = 2, c_boom = 0, c_learn = 0, c_moving = 0;
struct BoomFit { double P[4][4]; double th[4][3]; int n; float pmin, pmax; float last[3]; bool lastOk; };
BoomFit g_fit;
void fit_reset() { memset(&g_fit, 0, sizeof g_fit); for (int i = 0; i < 4; ++i) g_fit.P[i][i] = 1.0e4; g_fit.pmin = 1e9f; g_fit.pmax = -1e9f; }
struct FitInit { FitInit() { fit_reset(); } } g_fitInit;
void basis(float pdeg, double f[4]) { const double p = pdeg * 3.14159265358979 / 180.0; f[0] = 1.0; f[1] = p; f[2] = p * p; f[3] = p * p * p; }
void boom_learn(float pdeg, float yaw, const float* L, const float* org)
{
    BoomFit& F = g_fit;
    const bool still = F.lastOk && fabsf(org[0] - F.last[0]) + fabsf(org[1] - F.last[1]) + fabsf(org[2] - F.last[2]) < 1.5f;
    F.last[0] = org[0]; F.last[1] = org[1]; F.last[2] = org[2]; F.lastOk = true;
    if (!still && g_posMode == 2) { InterlockedIncrement(&c_moving); return; }
    const float w[3] = { L[0] - org[0], L[1] - org[1], L[2] - org[2] };
    if (w[0] * w[0] + w[1] * w[1] + w[2] * w[2] > 2000.0f * 2000.0f) return;
    const float c = cosf(yaw), s = sinf(yaw); const double y[3] = { c * w[0] + s * w[1], -s * w[0] + c * w[1], w[2] };
    double f[4]; basis(pdeg, f);
    const double lam = 0.9995;
    double Pf[4]; for (int i = 0; i < 4; ++i) { Pf[i] = 0; for (int j = 0; j < 4; ++j) Pf[i] += F.P[i][j] * f[j]; }
    double den = lam; for (int i = 0; i < 4; ++i) den += f[i] * Pf[i];
    double K[4]; for (int i = 0; i < 4; ++i) K[i] = Pf[i] / den;
    for (int k = 0; k < 3; ++k) { double e = y[k]; for (int i = 0; i < 4; ++i) e -= F.th[i][k] * f[i]; for (int i = 0; i < 4; ++i) F.th[i][k] += K[i] * e; }
    for (int i = 0; i < 4; ++i) for (int j = 0; j < 4; ++j) F.P[i][j] = (F.P[i][j] - K[i] * Pf[j]) / lam;
    if (pdeg < F.pmin) F.pmin = pdeg; if (pdeg > F.pmax) F.pmax = pdeg;
    if (F.n < 1000000) ++F.n;
    InterlockedIncrement(&c_learn);
}
bool boom_at(float pdeg, float yaw, float w[3])
{
    const BoomFit& F = g_fit;
    if (F.n < 120 || pdeg < F.pmin - 4.0f || pdeg > F.pmax + 4.0f) return false;
    double f[4]; basis(pdeg, f); double o[3] = {};
    for (int k = 0; k < 3; ++k) for (int i = 0; i < 4; ++i) o[k] += F.th[i][k] * f[i];
    const double c = cos(yaw), s = sin(yaw);
    w[0] = (float)(c * o[0] - s * o[1]); w[1] = (float)(s * o[0] + c * o[1]); w[2] = (float)o[2]; return true;
}
int boom_known() { return g_fit.n; }
// HT4 fix modes: 1 = take the steer off the view; 2 (default) = set the view back to the controller's OWN aim of this tick (HS3: the
// on-foot camera angle equals the aim exactly) when the view is within 12 deg of own + steer, else mode 1 (clamp / transition).
// The corrected pitch never passes +-85 deg. "htrec N": one log line per camera update for N updates (view, own aim, steer).
inline int32_t w16(int32_t a) { return (int16_t)(uint16_t)a; }
volatile LONG g_inUpd = 0;   // inside the player camera's UpdateCamera (modes 1 / 2)
void __fastcall hk_fcc(void* cam, int32_t* pov)
{
    float bOrg[3], bHead[3]; bool bOk = false;
    if (g_inUpd && pov && (uintptr_t)cam == g_fixCam && g_posMode >= 2)
    {   // BOOMHOLD: learn from the view as the game built it (its real pitch, steered or not)
        using CpFn = int(*)(float*, float*); static CpFn cpl = nullptr; static bool tl = false;
        if (!tl) { HMODULE hm = GetModuleHandleW(L"dinput8.dll"); cpl = hm ? (CpFn)GetProcAddress(hm, "akvr_character_pos") : nullptr; tl = hm != nullptr; }
        if (cpl && cpl(bOrg, bHead))
        {
            bOk = true;
            boom_learn(w16(pov[3]) * 360.0f / 65536.0f, pov[4] * 6.2831853f / 65536.0f, (const float*)pov, bOrg);
        }
    }
    if (g_fixOn && (g_fixP || g_fixY) && pov && (uintptr_t)cam == g_fixCam)
    {
        int32_t v[7]; memcpy(v, pov, sizeof v);
        if (bOk)
        {   // BOOMHOLD: camera += boom(own pitch, own yaw) - boom(built pitch, built yaw), then the rotation fix below (position skipped there)
            const float pb = w16(v[3]) * 360.0f / 65536.0f, yb = v[4] * 6.2831853f / 65536.0f;
            int32_t vp = v[3], vy = v[4];
            { const int32_t eP = w16(v[3] - g_ownP), eY = w16(v[4] - g_ownY);
              if (g_fixOn == 2 && abs(eP - g_fixP) < 2185 && abs(eY - g_fixY) < 2185) { vp -= eP; vy -= eY; } else { vp -= g_fixP; vy -= g_fixY; } }
            float wb[3], wo[3];
            if (boom_at(pb, yb, wb) && boom_at(w16(vp) * 360.0f / 65536.0f, vy * 6.2831853f / 65536.0f, wo))
            {
                float* L = (float*)v; for (int i = 0; i < 3; ++i) L[i] += wo[i] - wb[i];
                InterlockedIncrement(&c_boom);
                // rotation fix only (as below, without the orbit)
                if (g_recN > 0) { InterlockedDecrement(&g_recN); logf("  HTREC boom: built pitch %.2f -> own %.2f | moved %.1f %.1f %.1f", pb, w16(vp) * 360.0f / 65536, wo[0] - wb[0], wo[1] - wb[1], wo[2] - wb[2]); }
                v[3] = vp; v[4] = vy;
                { const int32_t lim = 15474, pp = w16(v[3]); if (pp > lim) v[3] += lim - pp; if (pp < -lim) v[3] += -lim - pp; }
                InterlockedIncrement(&c_fixed);
                o_fcc(cam, v);
                return;
            }
        }
        const float k = 6.2831853f / 65536.0f;
        const float p = v[3] * k, y = v[4] * k;
        const int32_t eP = w16(v[3] - g_ownP), eY = w16(v[4] - g_ownY);   // view minus own aim (= the leak, if it tracks the aim)
        if (g_recN > 0) { InterlockedDecrement(&g_recN); logf("  HTREC view pitch %.2f yaw %.2f | own %.2f %.2f | steer %.2f %.2f | leak %.2f %.2f", w16(v[3]) * 360.0f / 65536, w16(v[4]) * 360.0f / 65536, w16(g_ownP) * 360.0f / 65536, w16(g_ownY) * 360.0f / 65536, g_fixP * 360.0f / 65536, g_fixY * 360.0f / 65536, eP * 360.0f / 65536, eY * 360.0f / 65536); }
        const int32_t tol = 2185;   // 12 deg
        if (g_fixOn == 2 && abs(eP - g_fixP) < tol && abs(eY - g_fixY) < tol) { v[3] -= eP; v[4] -= eY; }
        else { v[3] -= g_fixP; v[4] -= g_fixY; if (g_fixOn == 2) InterlockedIncrement(&c_fallback); }
        { const int32_t lim = 15474, pp = w16(v[3]); if (pp > lim) v[3] += lim - pp; if (pp < -lim) v[3] += -lim - pp; }   // never past +-85 deg
        const float p2 = v[3] * k, y2 = v[4] * k;
        using CpFn = int(*)(float*, float*); static CpFn cp = nullptr; static bool t = false;
        if (!t) { HMODULE hm = GetModuleHandleW(L"dinput8.dll"); cp = hm ? (CpFn)GetProcAddress(hm, "akvr_character_pos") : nullptr; t = hm != nullptr; }
        float org[3], head[3]; float* L = (float*)v;
        if (cp && g_posMode >= 1 && cp(org, head))
        {
            const float F[3] = { cosf(p) * cosf(y), cosf(p) * sinf(y), sinf(p) };
            const float F2[3] = { cosf(p2) * cosf(y2), cosf(p2) * sinf(y2), sinf(p2) };
            const float d = (head[0] - L[0]) * F[0] + (head[1] - L[1]) * F[1] + (head[2] - L[2]) * F[2];
            if (d > 30.0f && d < 3000.0f)
            {
                for (int i = 0; i < 3; ++i) L[i] = (L[i] + F[i] * d) - F2[i] * d;
                InterlockedIncrement(&c_orbit);
            }
        }
        InterlockedIncrement(&c_fixed);
        o_fcc(cam, v);
        return;
    }
    o_fcc(cam, pov);
}
void __fastcall hk(void* obj, uint64_t name, void* parms)
{
    if (g_base && name == *name_upd())
    {
        const uintptr_t pc = hsf::pc(); uintptr_t cam = 0;
        if (pc && hsf::rd(pc + 0x478, &cam, 8) && cam == (uintptr_t)obj)
        {
            InterlockedIncrement(&c_calls);
            if (pc != g_apc) { g_ap = g_ay = 0; g_apc = pc; }   // a new controller (load): never take back from another object
            if (g_findReq && (g_ap >= 546 || g_ap <= -546 || g_ay >= 546 || g_ay <= -546))
            { int32_t sp = 0, sy = 0; if (rd32(pc + 0xD0, sp) && rd32(pc + 0xD4, sy)) find_copies(pc, sp, sy); }
            const int32_t ap = g_ap, ay = g_ay;
            copies_out(pc);
            take_out();
            const bool upd = g_mode == 1 || g_mode == 2;
            if (upd) { g_fixP = ap; g_fixY = ay; g_fixCam = (uintptr_t)obj; rd32(pc + 0xD0, g_ownP); rd32(pc + 0xD4, g_ownY); }   // HTFIX: the steer this tick carried + the own aim
            if (upd) InterlockedExchange(&g_inUpd, 1);   // BOOMHOLD learns inside this update
            o_ev(obj, name, parms);
            InterlockedExchange(&g_inUpd, 0);
            g_fixP = g_fixY = 0;
            copies_back(pc, ap, ay);
            if (g_mode < 5) put_in(pc);   // HTWIN modes 5 / 6: the head goes in only inside the chosen functions
            return;
        }
    }
    o_ev(obj, name, parms);
}
// HTWATCH 2026-12-12 (JJ HT5: "I don't want [the camera] to move at all when I'm moving my head up and down" - every after-the-fact
// camera correction is a guess): the head must reach ONLY the grapple search, never the camera. HT1-3: the pick and the camera's
// rotation both happen in the tick before UpdateCamera, so the window must be the search FUNCTION itself. Step 1 finds it: a hardware
// read/write watch on the aim (PlayerController +0xD0 pitch, +0xD4 yaw) on every thread logs each code site that touches it, with the
// exe return addresses found on its stack and whether it ran inside the camera's own update. "htwatch <seconds>" (auto-off).
volatile LONG g_wN = 0, g_wLeft = 0; struct WSite { uintptr_t rip; LONG hits; int cam; }; WSite g_wSite[128];
uintptr_t g_wAddr[2] = {}; uintptr_t g_exeLo = 0, g_exeHi = 0; PVOID g_wVeh = nullptr;
// the start of the exe function holding an address (the exe's unwind table; chained entries followed to the primary)
uintptr_t func_start(uintptr_t a)
{
    DWORD64 img = 0; PRUNTIME_FUNCTION f = RtlLookupFunctionEntry(a, &img, nullptr);
    for (int k = 0; f && k < 8; ++k)
    {
        const BYTE* ui = (const BYTE*)(img + f->UnwindData);
        if (!((ui[0] >> 3) & 4)) return (uintptr_t)(img + f->BeginAddress);   // not chained
        const int n = ui[2]; f = (PRUNTIME_FUNCTION)(ui + 4 + ((n + 1) & ~1) * 2);
    }
    return 0;
}
uintptr_t st_(uintptr_t a) { return a ? a - g_base + 0x140000000ull : 0; }
LONG CALLBACK w_handler(EXCEPTION_POINTERS* ep)
{
    if (ep->ExceptionRecord->ExceptionCode != EXCEPTION_SINGLE_STEP || !(ep->ContextRecord->Dr6 & 3)) return EXCEPTION_CONTINUE_SEARCH;
    const unsigned dr = (unsigned)(ep->ContextRecord->Dr6 & 3); ep->ContextRecord->Dr6 = 0;
    const uintptr_t rip = ep->ContextRecord->Rip;
    const LONG n = g_wN < 128 ? g_wN : 128;
    for (LONG i = 0; i < n; ++i) if (g_wSite[i].rip == rip) { InterlockedIncrement(&g_wSite[i].hits); return EXCEPTION_CONTINUE_EXECUTION; }
    if (g_wN >= 128) return EXCEPTION_CONTINUE_EXECUTION;
    const LONG i = InterlockedIncrement(&g_wN) - 1; if (i >= 128) return EXCEPTION_CONTINUE_EXECUTION;
    g_wSite[i].rip = rip; g_wSite[i].hits = 1; g_wSite[i].cam = g_inUpd ? 1 : 0;
    char st[400]; int o = 0; int found = 0;
    const uintptr_t* sp = (const uintptr_t*)ep->ContextRecord->Rsp;
    for (int k = 0; k < 160 && found < 10; ++k)
    {
        uintptr_t v = 0; __try { v = sp[k]; } __except (EXCEPTION_EXECUTE_HANDLER) { break; }
        if (v > g_exeLo && v < g_exeHi) { o += _snprintf_s(st + o, sizeof st - o, _TRUNCATE, " %llX(fn %llX)", (unsigned long long)st_(v), (unsigned long long)st_(func_start(v))); ++found; }
    }
    const bool mine = !(rip > g_exeLo && rip < g_exeHi);
    logf("HTWATCH site %ld: %s 0x%llX (fn 0x%llX) (after the access) watch %s, tid %lu, %s | stack (exe, nearest first):%s", i, mine ? "NOT exe" : "exe",
         (unsigned long long)(mine ? rip : rip - g_base + 0x140000000ull), (unsigned long long)(mine ? 0 : st_(func_start(rip))), dr & 1 ? "pitch" : "yaw", GetCurrentThreadId(), g_inUpd ? "INSIDE UpdateCamera" : "outside the camera update", st);
    return EXCEPTION_CONTINUE_EXECUTION;
}
int w_arm(bool on)
{
    const DWORD self = GetCurrentThreadId(), pid = GetCurrentProcessId();
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0); if (snap == INVALID_HANDLE_VALUE) return 0;
    THREADENTRY32 te{ sizeof te }; int n = 0;
    for (BOOL ok = Thread32First(snap, &te); ok; ok = Thread32Next(snap, &te))
    {
        if (te.th32OwnerProcessID != pid || te.th32ThreadID == self) continue;
        HANDLE t = OpenThread(THREAD_GET_CONTEXT | THREAD_SET_CONTEXT | THREAD_SUSPEND_RESUME, FALSE, te.th32ThreadID); if (!t) continue;
        if (SuspendThread(t) != (DWORD)-1)
        {
            CONTEXT c{}; c.ContextFlags = CONTEXT_DEBUG_REGISTERS;
            if (GetThreadContext(t, &c))
            {
                unsigned long long d7 = c.Dr7 & ~0x00FF000Full;   // slots 0 / 1 only (HWDET's are left alone when unused)
                if (on) { c.Dr0 = g_wAddr[0]; c.Dr1 = g_wAddr[1]; for (int k = 0; k < 2; ++k) d7 |= (1ull << (2 * k)) | (3ull << (16 + 4 * k)) | (3ull << (18 + 4 * k)); }
                else { c.Dr0 = 0; c.Dr1 = 0; }
                c.Dr7 = d7; if (SetThreadContext(t, &c)) ++n;
            }
            ResumeThread(t);
        }
        CloseHandle(t);
    }
    CloseHandle(snap); return n;
}
void w_start(int sec)
{
    const uintptr_t pc = hsf::pc(); if (!pc) { logf("HTWATCH: no player controller"); return; }
    if (!g_exeLo) { g_exeLo = g_base; const IMAGE_NT_HEADERS* nt = (const IMAGE_NT_HEADERS*)(g_base + ((const IMAGE_DOS_HEADER*)g_base)->e_lfanew); g_exeHi = g_base + nt->OptionalHeader.SizeOfImage; }
    if (!g_wVeh) g_wVeh = AddVectoredExceptionHandler(1, w_handler);
    g_wAddr[0] = pc + 0xD0; g_wAddr[1] = pc + 0xD4; g_wN = 0;
    InterlockedExchange(&g_wLeft, sec < 1 ? 1 : sec > 20 ? 20 : sec);
    logf("HTWATCH armed for %ld s on %d threads: controller %p aim +0xD0 / +0xD4 (reads and writes)", g_wLeft, w_arm(true), (void*)pc);
}
void w_tick()   // once a second (status)
{
    if (g_wLeft <= 0 || InterlockedDecrement(&g_wLeft) > 0) return;
    logf("HTWATCH off (%d threads) - %ld sites:", w_arm(false), g_wN);
    for (LONG i = 0; i < g_wN && i < 128; ++i)
        logf("  HTWATCH site %ld: 0x%llX hits %ld %s", i, (unsigned long long)(g_wSite[i].rip > g_exeLo && g_wSite[i].rip < g_exeHi ? g_wSite[i].rip - g_base + 0x140000000ull : g_wSite[i].rip), g_wSite[i].hits, g_wSite[i].cam ? "(camera update)" : "");
}
// HTWIN 2026-12-12: the head in the aim ONLY while a chosen game function runs (headtick 5 = up / down, 6 = + left / right): no
// steer after UpdateCamera, no camera fix. "htwin <hex static address>" wraps that function (up to 6, live) with a machine-code thunk
// that saves the argument registers, puts the head in, runs the function with the caller's stack untouched (return address swapped
// to the thunk's tail), takes the head out and returns the function's own result. "htwin off" unwraps all.
volatile LONG c_winIn = 0; float g_winP = 0, g_winY = 0;
thread_local uintptr_t tl_winRet[32]; thread_local int tl_winDepth = 0;
// "htwin cam 0|1|2": inside the window the head goes into 0 = the aim only (default), 1 = the aim AND the camera's cached view
// (camera +0x580 pitch / +0x584 yaw, FillCameraCache 0x140129720), 2 = the cached view only - for a search that reads the camera.
volatile LONG g_winCam = 0; LONG g_winSeen[8] = {};
thread_local uintptr_t tl_cam = 0; thread_local int32_t tl_camP = 0, tl_camY = 0, tl_camDp = 0, tl_camDy = 0;
// GUNVIEW 2026-12-12 (JJ: extra grapple points only follow the stick). STATIC: the REAL grapple search is the gun's own
// UpdateGrappleGunTarget 0x140218B80 (gun vtable 0x141D61CB0 +0x9F8; the HT6 windows were the CONTROLLER's +0x9F8/+0x9E8 =
// rotation code). It aims its search cones from the camera's rotation at camera +0x7B8 (int pitch) / +0x7BC (yaw), location
// +0x7D8 - not the aim, not the cached view. So inside that window the head goes into +0x7B8/+0x7BC, restored on return.
// "htwin gunview 0|1" (default 1).
volatile LONG g_gunView = 2, c_gunView = 0, g_winCtl = 0, c_cones = 0; int g_coneWin = -1;
// GUNVIEW 3 (CONEVIEW, 2026-12-12; JJ: reticles already shown bounce whenever a head-found one appears / moves; not with the head
// search off): turning the CAMERA inside the gun's update also turns everything else that function derives from the camera
// (STATIC 0x140218B80: the free-aim point when nothing is found = camera +0x7B8 direction -> gun +0xA1C target position; the
// 0x235 special-target dot test). Mode 3 leaves the camera and the aim alone and turns only the search CONES: a window on the
// multi-cone search 0x14020D0E0 (gun vtable +0x9E8; arg = {cone array, count}, 0x4C per cone: [0..2] start, [3..5] int rotation
// copied from camera +0x7B8). Cones whose rotation equals the camera's get the head added; the array is the caller's local.
int g_gunWin = -1;
thread_local uintptr_t tl_gv = 0; thread_local int32_t tl_gvP = 0, tl_gvY = 0, tl_gvDp = 0, tl_gvDy = 0;
extern "C" void __fastcall win_pre(uintptr_t ret, uintptr_t self, uintptr_t idx, uintptr_t arg1)
{
    if (tl_winDepth < 32) tl_winRet[tl_winDepth] = ret;
    ++tl_winDepth;
    if (idx < 8 && !g_winSeen[idx] && InterlockedExchange(&g_winSeen[idx], 1) == 0)
    {   // once per window: the object's class functions behind the two script entries (to wrap them directly if needed)
        uintptr_t vt = 0, a = 0, b = 0;
        if (hsf::rd(self, &vt, 8) && vt) { hsf::rd(vt + 0x9e8, &a, 8); hsf::rd(vt + 0x9f8, &b, 8); }
        logf("HTWIN window %llu first call: object %p, its functions +0x9E8 (FindGrapplePointMultipleCones) 0x%llX, +0x9F8 (UpdateGrappleGunTarget) 0x%llX, called from 0x%llX",
             (unsigned long long)idx, (void*)self, (unsigned long long)(a > g_exeLo && a < g_exeHi ? st_(a) : a), (unsigned long long)(b > g_exeLo && b < g_exeHi ? st_(b) : b), (unsigned long long)st_(ret));
    }
    if (tl_winDepth == 1) { tl_cam = 0; tl_gv = 0; }
    if ((tl_winDepth == 1 || ((int)idx == g_coneWin && g_gunView == 3)) && g_mode >= 5)   // the cone search runs INSIDE the gun's update
    {
        const uintptr_t pc = hsf::pc();
        // CTLWIN 2026-12-12 (JJ: existing reticles bounce when head-found ones pop on/off; not with the stick): the two HT6 windows
        // are the CONTROLLER's rotation / aim-assist code - head in its aim is no longer needed (GUNVIEW finds the points). 0 = off
        // (default), 1 = as before ("htwin ctl 0|1").
        const bool ctlSkip = (!g_winCtl && g_gunWin >= 0 && (int)idx != g_gunWin && (int)idx != g_coneWin)
                          || ((int)idx == g_gunWin && g_gunView == 3) || ((int)idx == g_coneWin && g_gunView != 3);
        if (pc && !ctlSkip)
        {
            const LONG m = g_mode; g_mode = m == 5 ? 1 : 2; g_inWinPut = true; put_in(pc); g_inWinPut = false; g_mode = m;
            const int32_t dp = g_ap, dy = g_ay;
            if (dp || dy) InterlockedIncrement(&c_winIn);
            const LONG wc = g_winCam; uintptr_t cam = 0;
            if (wc && (dp || dy) && hsf::rd(pc + 0x478, &cam, 8) && cam && rd32(cam + 0x580, tl_camP) && rd32(cam + 0x584, tl_camY))
            { hsf::wr32(cam + 0x580, tl_camP + dp); hsf::wr32(cam + 0x584, tl_camY + dy); tl_cam = cam; tl_camDp = dp; tl_camDy = dy; }
            if ((int)idx == g_coneWin && g_gunView == 3 && (dp || dy) && arg1)
            {   uintptr_t c3 = 0, arr = 0; int32_t cnt = 0, cp = 0, cy = 0;
                if (hsf::rd(pc + 0x478, &c3, 8) && c3 && rd32(c3 + 0x7b8, cp) && rd32(c3 + 0x7bc, cy) && hsf::rd(arg1, &arr, 8) && arr && rd32(arg1 + 8, cnt) && cnt > 0 && cnt < 64)
                    for (int i = 0; i < cnt; ++i)
                    {   int32_t rp = 0, ry = 0; const uintptr_t e = arr + (uintptr_t)i * 0x4c;
                        if (rd32(e + 12, rp) && rd32(e + 16, ry) && rp == cp && ry == cy) { hsf::wr32(e + 12, rp + dp); hsf::wr32(e + 16, ry + dy); InterlockedIncrement(&c_cones); }
                    }
            }
            if ((int)idx == g_gunWin && (g_gunView == 1 || g_gunView == 2) && (dp || dy))
            {   uintptr_t c2 = 0;
                if (hsf::rd(pc + 0x478, &c2, 8) && c2 && rd32(c2 + 0x7b8, tl_gvP) && rd32(c2 + 0x7bc, tl_gvY))
                { hsf::wr32(c2 + 0x7b8, tl_gvP + dp); hsf::wr32(c2 + 0x7bc, tl_gvY + dy); tl_gv = c2; tl_gvDp = dp; tl_gvDy = dy; InterlockedIncrement(&c_gunView); } }
            if (wc == 2 || ((int)idx == g_gunWin && g_gunView == 2) || (int)idx == g_coneWin) { const float lp = g_lastP, ly = g_lastY; take_out(); g_lastP = lp; g_lastY = ly; }   // the aim untouched (GUNVIEW 2: only the search cones turn)
        }
    }
}
extern "C" uintptr_t __fastcall win_post()
{
    --tl_winDepth;
    if (tl_winDepth == 0)
    {
        take_out();
        if (tl_gv)
        {   int32_t p = 0, y = 0;   // GUNVIEW: the camera rotation back, unless the game wrote it meanwhile
            if (rd32(tl_gv + 0x7b8, p) && p == tl_gvP + tl_gvDp) hsf::wr32(tl_gv + 0x7b8, tl_gvP);
            if (rd32(tl_gv + 0x7bc, y) && y == tl_gvY + tl_gvDy) hsf::wr32(tl_gv + 0x7bc, tl_gvY);
            tl_gv = 0;
        }
        if (tl_cam)
        {   // the cached view back: exactly what we wrote -> the saved value, else (the game wrote it meanwhile) leave the game's
            int32_t p = 0, y = 0;
            if (rd32(tl_cam + 0x580, p) && p == tl_camP + tl_camDp) hsf::wr32(tl_cam + 0x580, tl_camP);
            if (rd32(tl_cam + 0x584, y) && y == tl_camY + tl_camDy) hsf::wr32(tl_cam + 0x584, tl_camY);
            tl_cam = 0;
        }
    }
    return tl_winDepth < 32 && tl_winDepth >= 0 ? tl_winRet[tl_winDepth] : 0;
}
struct Win { uintptr_t target; BYTE* thunk; void* orig; };
Win g_win[6]; int g_nWin = 0;
BYTE* make_thunk(void** origSlotOut, uint64_t idx)
{
    BYTE* t = (BYTE*)VirtualAlloc(nullptr, 256, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE); if (!t) return nullptr;
    int o = 0; auto b = [&](std::initializer_list<int> v) { for (int x : v) t[o++] = (BYTE)x; }; auto q = [&](uint64_t v) { memcpy(t + o, &v, 8); o += 8; };
    b({ 0x51, 0x52, 0x41, 0x50, 0x41, 0x51 });                 // push rcx rdx r8 r9
    b({ 0x48, 0x83, 0xEC, 0x68 });                             // sub rsp, 0x68
    b({ 0xF3, 0x0F, 0x7F, 0x44, 0x24, 0x20 }); b({ 0xF3, 0x0F, 0x7F, 0x4C, 0x24, 0x30 }); b({ 0xF3, 0x0F, 0x7F, 0x54, 0x24, 0x40 }); b({ 0xF3, 0x0F, 0x7F, 0x5C, 0x24, 0x50 });   // movdqu [rsp+..], xmm0-3
    b({ 0x48, 0x8B, 0x8C, 0x24, 0x88, 0x00, 0x00, 0x00 });     // mov rcx, [rsp+0x88] (return address)
    b({ 0x48, 0x8B, 0x94, 0x24, 0x80, 0x00, 0x00, 0x00 });     // mov rdx, [rsp+0x80] (the original rcx = this)
    b({ 0x49, 0xB8 }); q(idx);                                 // mov r8, window index
    b({ 0x4C, 0x8B, 0x8C, 0x24, 0x78, 0x00, 0x00, 0x00 });     // mov r9, [rsp+0x78] (the original rdx = first argument)
    b({ 0x48, 0xB8 }); q((uint64_t)&win_pre); b({ 0xFF, 0xD0 });   // call win_pre
    b({ 0xF3, 0x0F, 0x6F, 0x44, 0x24, 0x20 }); b({ 0xF3, 0x0F, 0x6F, 0x4C, 0x24, 0x30 }); b({ 0xF3, 0x0F, 0x6F, 0x54, 0x24, 0x40 }); b({ 0xF3, 0x0F, 0x6F, 0x5C, 0x24, 0x50 });
    b({ 0x48, 0x83, 0xC4, 0x68 });                             // add rsp, 0x68
    b({ 0x41, 0x59, 0x41, 0x58, 0x5A, 0x59 });                 // pop r9 r8 rdx rcx
    b({ 0x48, 0xB8 }); const int postImm = o; q(0);            // mov rax, tail
    b({ 0x48, 0x89, 0x04, 0x24 });                             // mov [rsp], rax
    b({ 0x48, 0xB8 }); const int origImm = o; q(0);            // mov rax, original
    b({ 0xFF, 0xE0 });                                         // jmp rax
    const int tail = o;
    b({ 0x50 }); b({ 0x48, 0x83, 0xEC, 0x38 });                // push rax; sub rsp, 0x38
    b({ 0xF3, 0x0F, 0x7F, 0x44, 0x24, 0x20 });                 // movdqu [rsp+0x20], xmm0
    b({ 0x48, 0xB8 }); q((uint64_t)&win_post); b({ 0xFF, 0xD0 });   // call win_post -> return address
    b({ 0x49, 0x89, 0xC3 });                                   // mov r11, rax
    b({ 0xF3, 0x0F, 0x6F, 0x44, 0x24, 0x20 });                 // movdqu xmm0, [rsp+0x20]
    b({ 0x48, 0x83, 0xC4, 0x38 }); b({ 0x58 }); b({ 0x41, 0x53 }); b({ 0xC3 });   // add rsp; pop rax; push r11; ret
    const uint64_t tailAddr = (uint64_t)(t + tail); memcpy(t + postImm, &tailAddr, 8);
    *origSlotOut = t + origImm; return t;
}
bool sig_ok(uintptr_t stat, const char* hex)
{
    const BYTE* p = (const BYTE*)(g_base + (stat - 0x140000000ull));
    for (int i = 0; hex[2 * i] && hex[2 * i + 1]; ++i) { unsigned v = 0; sscanf_s(hex + 2 * i, "%2x", &v); BYTE b = 0; if (!hsf::rd((uintptr_t)(p + i), &b, 1) || b != (BYTE)v) return false; }
    return true;
}
void win_add(uintptr_t stat)
{
    if (!g_exeLo) { g_exeLo = g_base; const IMAGE_NT_HEADERS* nt = (const IMAGE_NT_HEADERS*)(g_base + ((const IMAGE_DOS_HEADER*)g_base)->e_lfanew); g_exeHi = g_base + nt->OptionalHeader.SizeOfImage; }
    if (g_nWin >= 6) { logf("HTWIN: 6 already"); return; }
    if (stat < 0x140001000ull || stat > 0x150000000ull) { logf("HTWIN: 0x%llX is not a static exe address", (unsigned long long)stat); return; }
    void* slot = nullptr; BYTE* th = make_thunk(&slot, (uint64_t)g_nWin); if (!th) return;
    {   const uintptr_t fs = func_start(g_base + (stat - 0x140000000ull));   // any address inside a function -> its start
        if (!fs) { logf("===== HTWIN: 0x%llX is in no exe function =====", (unsigned long long)stat); VirtualFree(th, 0, MEM_RELEASE); return; }
        if (st_(fs) != stat) logf("HTWIN: 0x%llX is inside function 0x%llX - wrapping that", (unsigned long long)stat, (unsigned long long)st_(fs));
        stat = st_(fs); }
    for (int i = 0; i < g_nWin; ++i) if (g_win[i].target == g_base + (stat - 0x140000000ull)) { logf("HTWIN: 0x%llX already wrapped", (unsigned long long)stat); VirtualFree(th, 0, MEM_RELEASE); return; }
    void* target = (void*)(g_base + (stat - 0x140000000ull)); void* orig = nullptr;
    const MH_STATUS cs = MH_CreateHook(target, th, &orig);
    if (cs != MH_OK || !orig) { logf("===== HTWIN: could NOT hook 0x%llX (MinHook %d) =====", (unsigned long long)stat, (int)cs); VirtualFree(th, 0, MEM_RELEASE); return; }
    memcpy(slot, &orig, 8);
    const MH_STATUS es = MH_EnableHook(target);
    g_win[g_nWin++] = { (uintptr_t)target, th, orig };
    logf("HTWIN: head in the aim only while 0x%llX runs - %s (windows %d; headtick 5/6 to use them)", (unsigned long long)stat, es == MH_OK ? "hooked" : "ENABLE FAILED", g_nWin);
}
bool g_win_used() { return g_nWin > 0; }
// the grapple gun's two script entries (exe native table, NOTES HT6b) - installed at start (default), prologues checked first
void win_grapple()
{
    // HT6b RESULTS: the script entries are never called; the gun's class functions are (UpdateGrappleGunTarget 0x14011A260 ~once a
    // frame, FindGrapplePointMultipleCones 0x140112DD0) - picks follow the head, the camera stays still (JJ HEADSET 2026-12-12)
    if (!sig_ok(0x14011a260ull, "488bc4555357488d68a14881ece00000") || !sig_ok(0x140112dd0ull, "48895c2408574883ec30f6427401488b"))
    { logf("===== HTWIN: the grapple search functions could NOT be matched (another game version?) - head steering left off ====="); InterlockedExchange(&g_mode, 0); return; }
    win_add(0x14011a260ull); win_add(0x140112dd0ull);
    if (sig_ok(0x140218b80ull, "488bc45556574154415541564157488d")) { g_gunWin = g_nWin; win_add(0x140218b80ull); if (g_nWin <= g_gunWin) g_gunWin = -1; }
    else logf("===== HTWIN: the grapple gun's own search 0x140218B80 could NOT be matched - GUNVIEW off =====");
    if (sig_ok(0x14020d0e0ull, "488bc45556574154415541564157488d")) { g_coneWin = g_nWin; win_add(0x14020d0e0ull); if (g_nWin <= g_coneWin) g_coneWin = -1; }
    else logf("===== HTWIN: the multi-cone search 0x14020D0E0 could NOT be matched - GUNVIEW 3 unavailable =====");
}
void win_off()
{
    for (int i = 0; i < g_nWin; ++i) { MH_DisableHook((void*)g_win[i].target); MH_RemoveHook((void*)g_win[i].target); }   // thunks stay allocated (a call may still be inside)
    logf("HTWIN: %d windows removed", g_nWin); g_nWin = 0;
}
// GRAPPLEAIM 2026-12-13 (JJ HEADSET, live): the fork's way = HTWIN mode 6 + GUNVIEW 2 (the camera rotation turned by the head only
// inside the gun's target update 0x140218B80, the aim untouched - andyalpa's HeadsetGaze.cs method) + HUDSTEER 0 (markers laid out
// from the game camera; with it on, markers behind the game camera showed mirrored when looking over the shoulder). JJ's = mode 6 +
// GUNVIEW 3 (only the search cones turned) + HUDSTEER 1. "grappleaim 0|1|2".
int aim_get() { return g_mode == 6 && g_gunView == 2 ? 1 : g_mode == 6 && g_gunView == 3 ? 2 : g_mode == 0 ? 0 : 3; }   // 3 = another combination (set by commands)
void aim_set(int v)
{
    InterlockedExchange(&g_mode, v == 0 ? 0 : 6);
    if (v == 1) { InterlockedExchange(&g_gunView, 2); InterlockedExchange(&g_mkHudSteer, 0); }
    if (v == 2) { InterlockedExchange(&g_gunView, 3); InterlockedExchange(&g_mkHudSteer, 1); }
}
bool cmd(const char* line)
{
    int v = 0;
    if (sscanf_s(line, "grappleaim %d", &v) == 1 && v >= 0 && v <= 2) { aim_set(v); logf("command: GRAPPLEAIM %d (%s)", v, v == 1 ? "the fork's way: camera turned by the head for the grapple search, markers from the game camera" : v == 2 ? "JJ's: search cones turned, markers from the steered view" : "off: grapple search follows the stick only"); return true; }    if (sscanf_s(line, "htwatch %d", &v) == 1) { w_start(v); return true; }
    { float f = 0; if (sscanf_s(line, "rbglue reach %f", &f) == 1) { g_rbGlueReach = f; logf("command: RBGLUE reach %.3f", f); return true; } }
    if (sscanf_s(line, "rbglue %d", &v) == 1) { InterlockedExchange(&g_rbGlue, v < 0 ? 0 : v > 2 ? 2 : v); logf("command: RBGLUE %ld (RB / text beside a reticle goes with the marker drawn nearest)", g_rbGlue); return true; }
    { float f = 0; if (sscanf_s(line, "mkpinpull %f", &f) == 1) { g_mkPinPull = f < 0.3f ? 0.3f : f > 1.0f ? 1.0f : f; logf("command: PINPULL edge indicators drawn %.2f of the way to the view edge", g_mkPinPull); return true; } }
    { float a = 0, b = 0; if (sscanf_s(line, "headtick lim %f %f", &a, &b) == 2) { g_limP = a < 10 ? 10 : a > 89 ? 89 : a; g_capY = b < 0 ? 0 : b > 180 ? 180 : b; logf("command: HT7 aim limits inside the search: pitch +-%.0f deg, yaw steer +-%.0f deg", g_limP, g_capY); return true; } }
    if (strncmp(line, "htwin off", 9) == 0) { win_off(); return true; }
    if (sscanf_s(line, "htwin cam %d", &v) == 1) { InterlockedExchange(&g_winCam, v < 0 ? 0 : v > 2 ? 2 : v); logf("command: HTWIN head inside the window goes into %s", g_winCam == 0 ? "the aim only" : g_winCam == 1 ? "the aim AND the camera's cached view" : "the camera's cached view only"); return true; }
    if (sscanf_s(line, "htwin gunview %d", &v) == 1) { InterlockedExchange(&g_gunView, v < 0 ? 0 : v > 3 ? 3 : v); logf("command: GUNVIEW %ld (head into the camera rotation the grapple search aims its cones from)", g_gunView); return true; }
    if (sscanf_s(line, "steerrec %d", &v) == 1) { sr_start(v < 1 ? 1 : v > 6000 ? 6000 : v); return true; }
    if (sscanf_s(line, "hudpub %d", &v) == 1) { InterlockedExchange(&g_hudPubOn, v ? 1 : 0); logf("command: HUDPUB %ld (marker projections from the last whole steered view; 0 = old path)", g_hudPubOn); return true; }
    if (sscanf_s(line, "htwin ctl %d", &v) == 1) { InterlockedExchange(&g_winCtl, v ? 1 : 0); logf("command: CTLWIN %ld (head in the controller's rotation code: 0 off, 1 on as in HT6)", g_winCtl); return true; }
    if (strncmp(line, "htwin grapple", 13) == 0) { win_grapple(); return true; }   // the grapple gun's two script entries
    { unsigned long long a = 0; if (sscanf_s(line, "htwin %llx", &a) == 1) { win_add((uintptr_t)a); return true; } }
    if (sscanf_s(line, "htrec %d", &v) == 1) { InterlockedExchange(&g_recN, v); logf("command: HTREC next %d camera updates", v); return true; }
    if (sscanf_s(line, "headtick fix %d", &v) == 1) { InterlockedExchange(&g_fixOn, v < 0 ? 0 : (v > 2 ? 2 : v)); logf("command: HTFIX camera put back by the steer %ld", g_fixOn); return true; }
    if (sscanf_s(line, "headtick pos %d", &v) == 1) { InterlockedExchange(&g_posMode, v < 0 ? 0 : (v > 3 ? 3 : v)); logf("command: BOOMFIT camera position %s", g_posMode == 0 ? "not corrected (rotation only)" : g_posMode == 1 ? "orbit guess" : g_posMode == 2 ? "smooth curve learnt while Batman stands still (orbit until learnt)" : "smooth curve learnt always"); return true; }
    if (strncmp(line, "headtick pos reset", 18) == 0) { fit_reset(); logf("command: BOOMFIT curve cleared"); return true; }
    if (sscanf_s(line, "hudsteer %d", &v) == 1) { InterlockedExchange(&g_mkHudSteer, v < 0 ? 0 : (v > 2 ? 2 : v)); logf("command: HUDSTEER %ld (%s)", g_mkHudSteer, g_mkHudSteer == 0 ? "off - markers laid out from the camera" : g_mkHudSteer == 1 ? "markers laid out from where the head steers the aim" : "markers laid out with the head pitch REVERSED (sign test)"); return true; }
    if (sscanf_s(line, "mkround %d", &v) == 1) { InterlockedExchange(&g_mkRound, v < 0 ? 0 : (v > 2 ? 2 : v)); logf("command: MKROUND %ld (%s)", g_mkRound, g_mkRound == 0 ? "old fit (flat game's edge stretch)" : g_mkRound == 1 ? "round, centre size, facing the camera" : "round, centre size, facing the eyes"); return true; }
    if (sscanf_s(line, "headtick copies %d", &v) == 1) { InterlockedExchange(&g_copiesOn, v ? 1 : 0); logf("command: HTCOPY head taken out of the %d aim copies too %ld", g_nCopy, g_copiesOn); return true; }
    if (strncmp(line, "headtick find", 13) == 0) { g_nCand = 0; g_scanFrames = 0; InterlockedExchange(&g_findReq, 1); logf("command: HTCOPY searching the aim copies again (look up / down with the head)"); return true; }
    if (sscanf_s(line, "headtick %d", &v) != 1) return false;
    InterlockedExchange(&g_mode, v < 0 ? 0 : (v > 6 ? 6 : v));
    logf("command: HEADTICK %ld (%s)", g_mode, g_mode == 0 ? "off - grapple search and walking follow the camera" : g_mode == 1 ? "head up / down steers the aim until the next camera update" : g_mode == 2 ? "head up / down AND left / right steer the aim until the next camera update (walks where you look)" : g_mode == 3 ? "SHORT window: head up / down in the aim only from the camera update to the next game tick" : g_mode == 4 ? "SHORT window: head up / down AND left / right, camera update to next game tick" : g_mode == 5 ? "HTWIN: head up / down in the aim ONLY inside the htwin functions" : "HTWIN: head up / down AND left / right ONLY inside the htwin functions");
    return true;
}
void status()
{
    w_tick();
    static LONG b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0, b7 = 0;
    const LONG r1 = c_calls - b1, r2 = c_applied - b2, r3 = c_offFoot - b3, r4 = c_clamped - b4; b1 = c_calls; b2 = c_applied; b3 = c_offFoot; b4 = c_clamped;
    static int n = 0; struct B5 { LONG& b; LONG& c; LONG& d; ~B5() { b = c_copyOut; c = c_fixed; d = c_orbit; } } b5set{ b5, b6, b7 };
    if (r1 || ++n % 30 == 0)
        logf("  HEADTICK %ld: camera updates/s %ld, head put into the aim/s %ld (pitch %.1f yaw %.1f deg), not on foot/s %ld, pitch clamped/s %ld | copies %d (out/s %ld) | camera put back/s %ld (orbit %ld, fix %ld, fallback %ld)%s",
             g_mode, r1, r2, g_lastP, g_lastY, r3, r4, g_nCopy, c_copyOut - b5, c_fixed - b6, c_orbit - b7, g_fixOn, c_fallback, o_ev ? "" : " - HOOK NOT INSTALLED");
    {   static LONG q1 = 0, q2 = 0, q3 = 0, q4 = 0, q5 = 0, q6 = 0, q7 = 0, q8 = 0, q9 = 0, q10 = 0; const LONG a1 = c_boom - q1, a2 = c_learn - q2, a3 = c_mkHudSteered - q3, a4 = c_mkRound - q4; q1 = c_boom; q2 = c_learn; q3 = c_mkHudSteered; q4 = c_mkRound;
        if (r1 || a3 || a4) logf("  BOOMHOLD pos %ld: camera moved by the learnt boom/s %ld, samples/s %ld, samples in the curve %d (pitch %.0f..%.0f, moving skipped/s %ld) | HTWIN windows %d, head put in/s %ld, GUNVIEW %ld: camera turned in the search/s %ld, cones turned/s %ld, CTLWIN %ld | HUDSTEER %ld: marker views turned by the steer/s %ld | MKROUND %ld: round cards/s %ld | RBGLUE %ld: text glued/s %ld (moved to another marker %ld)", g_posMode, a1, a2, boom_known(), g_fit.pmin < 1e8f ? g_fit.pmin : 0.0f, g_fit.pmax > -1e8f ? g_fit.pmax : 0.0f, c_moving - q5, g_nWin, c_winIn - q6, g_gunView, c_gunView - q9, c_cones - q10, g_winCtl, g_mkHudSteer, a3, g_mkRound, a4, g_rbGlue, c_rbGlue - q7, c_rbGlueMoved - q8);
        q5 = c_moving; q6 = c_winIn; q7 = c_rbGlue; q8 = c_rbGlueMoved; q9 = c_gunView; q10 = c_cones; }
}
}   // namespace htk

// GRAPPLEAIM (JJ 2026-12-13): AKVR's TESTS choice "Grapple points found by head" - 1 the fork's way (default), 2 JJ's, 0 neither.
// Saved as akvr_settings.ini grapple_aim= and read by afw.cpp at start.
extern "C" __declspec(dllexport) int akn_grapple_aim() { return htk::aim_get(); }
extern "C" void akn_grapple_aim_load(int v)
{
    if (v < 0 || v > 2) return;
    htk::aim_set(v);
    logf("GRAPPLEAIM: at start = %s (akvr_settings.ini grapple_aim=%d)", v == 1 ? "the fork's way" : v == 2 ? "JJ's" : "off (stick only)", v);
}
