// ============================== MKR M0 probes (mkr_probe.inl) ==============================
// 2026-12-10, akvr_native/NOTES.md "MARKER REDESIGN PLAN MKR" (stage S0) / "TEST PLAN MKR-0". Byte-identical in mine (akvr/native/src)
// and the fork (akvr_prmerge/native/src); the including file defines MKR_AKVR_MODULE() (the AKVR dll's handle). Included three times:
//   MKR_PROBE_PART 0 - declarations, before do_command
//   MKR_PROBE_PART 1 - the HUD-draw census, before hk_Draw11 (uses cb_slot, g_hudRTV, o_OMSetRT, o_RSVP, o_RSSc, o_ClrDSV, mc points)
//   MKR_PROBE_PART 2 - PROJSEQ: UCanvas::execProject + UGFxObject natives (uses ms::find_native / ms::describe), after namespace ms
// Nothing here changes what the player sees, except "mkr zmark 1" (an id in the matrix z column, invisible by design - the census
// measures that it is). The old marker path runs unchanged; the census only records its decision.
// Commands (akn\command.txt): mkr census <frames>   every HUD draw of the next N HUD frames -> akn\mkr\census_<time>.csv
//                             mkr zmark 0|1        AKVR writes the instance id into the z column of each marker instance's children
//                             mkr tree 0|1         AKVR keeps the marker-instance table (on with census / zmark automatically)
//                             mkr projseq <lines>  log who calls Canvas.Project and which GFx natives the same objects call next
//                             mkr stack <draws>    call stacks of HUD-sheet draws (found the Scaleform render chain)
//                             mkr owner <frames>   census + for each draw the Scaleform queue item's path to an AKVR marker tree node (O rows)
//                             mkr wide             not built in M0 (stage M3)
//                             mkr route 0|1|2      M2 (2026-12-10, JJ "build it"): marker or not = the exact OWNER, not the colour mark.
//                                                  0 = old routing; 1 = owner routing, a marker without a marker point this frame is left
//                                                  out if it was placed in the last 0.4 s (else room HUD = the game's edge arrow); 2 = owner
//                                                  routing, such a marker on the room HUD; 3 = like 1, but left out while ANY marker was placed in the
//                                                  hold time (owner tags change). mkr ownreach <ndc> = first piece -> point reach; mkr ownhold <ms>.
#if MKR_PROBE_PART == 0
bool mkr_cmd(const char* line);
void mkr_frame_boundary(ID3D11DeviceContext* c);
void mkr_proj_note(const float* world, const float* r);
volatile LONG g_mkrRoute = 1; float g_mkrOwnReach = 0.35f; float g_mkrHoldMs = 400.0f;
// WIDESTAGE (MKR stage M3; JJ 2026-12-10: the objective "!" and edge diamonds keep "flickering onto the 2D HUD sheet" while every piece's
// routing was steady in 173 recorded frames): each marker script decides float / pin to the edge / dock on the compass from Canvas.Project
// (S0: the registry at controller+0xE40 is walked by UnrealScript, no native code). The game's view is much narrower than the headset's,
// so it pins and docks markers the headset sees. "mkr wide <k>": Canvas.Project answers (x, y) / k - the game thinks they are on its
// screen; MKEYE still places every piece at its object (the T map is built from the same answer). 1 = off.
float g_mkrWide = 1.6f; volatile LONG c_mkrWideCalls = 0;   // JJ 2026-12-10: "switch it on so it's already on when I open the game"
volatile LONG g_mkrSame = 1, c_mkrSameKept = 0;   // MKRSAME (mkr same 0|1)
// MKR10 UNKMARK 2026-12-10 (HEADSET ring dumps 4/6/7/11: the distance number "290" flat for 1-2 frames, box + "m" in 3D; census_220103
// frames 19226-7: when the number changes the game draws its digits once as single glyph draws (fd60f2d7) at the HUD frame's start,
// owner not linked yet (-1) though AKVR's marker mark is on them -> the owner rule sent them flat): unknown owner + mark = nearest marker
volatile LONG g_mkrUnkMark = 1, c_mkrUnkMarkIn = 0, c_mkrUnkMarkFar = 0; float g_mkrUnkReach = 0.12f;   // (mkr unkreach f)
volatile LONG g_mkrOverflow = 1, c_mkrOverflow = 0; thread_local int tl_mkrBase = 0;   // MKR9 OVERFLOW (mkr overflow 0|1)
// MKR11 POPCNT 2026-12-11 (JJ: "measure what's being delivered to the headset and where the markers are dropping onto the 2D HUD
// sheet and why"; census_220103 re-read: the 11 early fd60f2d7 singles blamed in MKR-10 are static HUD text drawn in EVERY frame, and no
// censused draw lands at the flat "290" - so the pop comes through a path the census does not see). Objective, picture-free counter:
// at the end of each HUD frame the flat sheet's patch under every placed marker is copied to a small staging texture and read back
// 3 frames later WITHOUT waiting (never stalls); a patch that lights up for 1-2 frames = a pop (FLATMARK). Every HUD draw of the last
// 8 frames is kept in memory (decision, fallback path, owner, call stack); only around a pop are they written to the log.
// "mkr popcnt 0|1" (on), "mkr popstack 0|1" (stacks, on), "mkr popdump n" (draw-list dumps left, 12), "mkr popthr px" (lit-pixel jump, 60)
void mkr_pop_note(ID3D11DeviceContext* c, int mk, int api, unsigned cnt = 0);   // after the routing decision of a HUD draw (api 0 Draw, 1 DrawIndexed, 2/3 instanced)
void mkr_pop_sample(ID3D11DeviceContext* c);                   // just before the HUD sheet clear: the finished frame's marker patches
thread_local unsigned char* tl_popPath = nullptr;              // this draw's record: bits of the paths that drew on the HUD sheet anyway
volatile LONG g_mkrFilterOwn = 1, c_mkrFilterSet = 0, c_mkrFilterKeep = 0, c_mkrFilterPaste = 0, c_mkrFilterLeft = 0, c_mkrFilterInst = 0;   // MKR11 FILTEROWN (mkr filterown 0|1): see probe.cpp mk_scratch_note
volatile LONG c_popPath[6] = {};
#define POP_PATH(i) do { if (tl_popPath) *tl_popPath |= (unsigned char)(1 << (i)); InterlockedIncrement(&c_popPath[i]); } while (0)
// path bit index (POP_PATH(i)): 0 MKEYE non-GS fallback (whole draw flat, c_mkEyeFail), 1 MKGS batch fallback (shadow unknown: whole draw flat),
// 2 MKGS batch: HUD-sheet copy of the non-marker slots, 3 non-GS batch: HUD-sheet copy, 4 split draw HUD part, 5 eye draw skipped (no point)
volatile LONG g_mkrNewOut = 1, c_mkrNewOut = 0, c_mkrGuardOut = 0, c_mkrGuardMixed = 0;   // MKR8 NEWOUT (mkr newout 0|1): a marker drawn again after a gap has no spot yet in its first frame - left out, never flat
volatile LONG c_mkrOwnPlaced = 0, c_mkrOwnLeft = 0, c_mkrOwnFlat = 0, c_mkrUnownedTag = 0, c_mkrOwnUntag = 0, c_mkrNoBundle = 0, c_mkrMismatch = 0;
int mkr_owner_pieces(int* own, int max);                     // owner tag per piece of the current Scaleform draw (>= 100 = a marker), -1 = no bundle
int mkr_group_point(int tag, float px, float py, float& d2);  // the marker point for this owner this HUD frame (first piece picks it), -1 none
int mkr_flat_guard();                                         // MKR8 GUARD: a draw about to go flat, all pieces world markers -> 4 (left out) when reappearing / held
bool mkr_leave_out(int tag);                                  // an owned piece with no point: true = leave it out this frame (mode 1, placed recently)
int mkr_group_cur(int tag);                                   // GLOWOWN: the marker point this owner picked this HUD frame, -1 none
volatile LONG g_mkrGlowOwn = 1, c_mkrGlowOwn = 0, c_mkrGlowLeft = 0;   // GLOWOWN ("mkr glowown 0|1")
void mkr_edge_reset();                                        // MKPIN2: start of a HUD frame's off-view points - no group claimed yet
bool mkr_group_edge(float ex, float ey, const float* xf, float sx, float sy, float* outSheet);   // MKPIN2: a marker group drawn at the sheet edge toward (ex, ey)
// MKR7 2026-12-10 evening (fresh session; JJ: distance box number + diamond labels still flicker onto the flat sheet; "fix the root cause")
// ENTRIES: a batch draws exactly the bundle's entry count of pieces (piece k = entry k = cb slot k; RE: text bundle 0x12E7B40 hands
//   bundle+0x38 to the HAL, the VS indexes slot = vertex colour z). The slots after them are LEFTOVERS from earlier, bigger batches in the
//   same constant buffer (census_160920: a 2-entry glyph batch read as 26 pieces, slots 2+ identical across the frame's batches) - they
//   decided where the real text went (stale colour marks, nearest points). "mkr entries 0|1".
// CACHEUP: text (TreeCacheText, RE FUN_1412e3300: cache node +0x20 = its TreeText) and 3D pieces never reach a listed marker node
//   through the TreeNode parent link (+0x20): fd60f2d7 / 97657b85 / f64197f1 entries -1 in every frame. Walk the RENDER CACHE tree's
//   parent link instead; which cache offset is the parent link is learned from entries whose owner IS known (agree / disagree counts,
//   any real disagreement disables it). "mkr cacheup 0|1". TEXTRE: a one-time dump of unresolved entries (cache node words + both chains).
// MKRFLICK: per HUD frame, per owner: pieces in the eye layers / flat / left out and the marker point used; every change logged.
volatile LONG g_mkrMoveGuard = 1, c_mkrMoved = 0, c_mkrMovedOut = 0; float g_mkrMoveJump = 0.05f;   // MOVEGUARD (mkr moveguard 0|1, mkr movejump f)
// INSTGROUP / EXACT 2026-12-12 (split_2026-12-12: JJ's 3 split captures + 20 s recording). AKVR tags a piece instance x 100 + child
// (mkr_tree.inl mkr_subtree): 101 ring, 102, 103 arms, 104 RB = ONE game marker instance, but each tag kept its own point memory, so
// the ring stayed BIND-kept on the old point (d 0.31-0.33 < reach 0.35) after the game moved the reticle = 592 split frames, every one
// with the ring EXACTLY (< 0.002) on the new point; RB (d 0.04) stayed on the old point when ring + arms were left out = "RB between".
// INSTGROUP: all children of one instance share one point decision. EXACT: a first piece within g_mkrExactD of a point takes it.
volatile LONG g_mkrInstGroup = 1, g_mkrExact = 1, c_mkrExact = 0, c_mkrExactSwitch = 0; float g_mkrExactD = 0.005f;
// PINFLAT 2026-12-12 (JJ: the off-view grapple pointer - "circular reticle with the triangle" the flat game draws under the compass
// centre - should go flat on the HUD sheet): an instance whose pieces came through the game's mesh bundle (CXBUNDLE: only the grapple
// reticles) is a reticle; when MKPIN pins such a marker off the game's view, the whole instance stays flat that frame.
extern volatile LONG g_hudSeq;
volatile LONG g_mkrRetSeq[64] = {}, g_mkrFlatSeq[64] = {}; int g_edgeTag = -1;
bool mkr_is_reticle(int tag) { const int i = tag / 100; return tag >= 100 && i < 64 && g_mkrRetSeq[i] && g_mkrRetSeq[i] >= g_hudSeq - 60; }
LONG g_mkrFlatHold = 15;   // PINFLAT2: HUD frames a flat pointer stays flat (frames with no widget to anchor kept it hidden = blink)
bool mkr_inst_flat(int tag) { const int i = tag / 100; return tag >= 100 && i < 64 && g_mkrFlatSeq[i] && g_mkrFlatSeq[i] >= g_hudSeq - g_mkrFlatHold; }
void mkr_set_flat(int tag) { const int i = tag / 100; if (tag >= 100 && i < 64) g_mkrFlatSeq[i] = g_hudSeq; }
float g_mkrJoinD = 0.06f; volatile LONG c_mkrJoined = 0, c_mkrJoinOut = 0, g_mkrJoinOut = 1;   // INSTGROUP2, JOINOUT (mkr joinout 0|1)
volatile LONG g_mkrBind = 1, c_mkrBindKept = 0, c_mkrBindNew = 0, c_mkrBindLost = 0, c_mkrBindHeld = 0;
// PLACEREC (STEERREC Q rows): why the last mkr_group_point call answered what it did - K kept its world point, R its point lost -> re-tied
// to the nearest, N first pick (no point before), X none in reach, S same HUD frame (the first piece decided); lost: screen distance to
// the kept point and world distance to the nearest point
char g_gpWhy = '-'; float g_gpLostD = -1.0f, g_gpLostW = -1.0f;   // BIND: an owner keeps its marker point by world position
volatile LONG g_mkrEntries = 1, g_mkrCacheUp = 1, g_mkrTextRe = 24, g_mkrFlickLines = 80;
thread_local int tl_mkrPieces = -1; thread_local unsigned long long tl_splitDrop = 0; thread_local bool tl_splitKnown = false;   // MKR9 recorder: pieces this draw really draws; HELDDROP split: which were left out
volatile LONG g_mkrTextOnly = 1;   // MKR9: TEXTRE dumps only text bundle pieces (mkr textonly 0|1)
thread_local int tl_mkrN = -1; thread_local int tl_mkrOwn[64]; thread_local signed char tl_mkrHow[64];   // this draw's owners (how: 0 direct, 1 cache walk, -1 none)
#elif MKR_PROBE_PART == 1
namespace mkr {
volatile LONG g_census = 0, g_projseq = 0, g_projseqLines = 0, g_projseqOther = 0;
ULONGLONG g_recEnd = 0; bool g_recLite = false;   // MKRREC (JJ 2026-12-10: "record a segment" from the panel): census + owners for N seconds, no drawn boxes
// STACK (O1 search): call stacks of HUD-sheet draws - which game functions issue a Scaleform draw, marked (marker) vs not
volatile LONG g_stack = 0; struct StackSig { unsigned long long h; LONG n, marked; int depth; uintptr_t ra[28]; unsigned long long vs; };
StackSig g_stacks[24] = {}; int g_stackN = 0; LONG g_stackDone = 0;
FILE* g_csv = nullptr; char g_csvName[MAX_PATH] = "";
constexpr int kSlices = 192, kDiv = 16;
ID3D11Texture2D* g_st = nullptr; ID3D11Texture2D* g_stage = nullptr; ID3D11DepthStencilView* g_dsv[kSlices] = {}; ID3D11DepthStencilState* g_dss = nullptr;
UINT g_sw = 0, g_sh = 0, g_hw = 0, g_hh = 0; bool g_tgtFail = false, g_cleared = false;
struct Rec { int slice; float vx, vy, vw, vh; char row[2200]; char own[480]; };
Rec* g_recs = nullptr; int g_recN = 0, g_slice = 0;
LONG g_frame = 0, g_censusFramesTotal = 0, g_censusDrawsTotal = 0;
MkrInstOut g_inst[48]; int g_instN = 0;
volatile LONG c_draws = 0, c_pieces = 0, c_zseen = 0, c_zmatch = 0, c_zother = 0, c_boxes = 0, c_frames = 0, c_proj = 0, c_gfx = 0;
using InstFn = int(*)(MkrInstOut*, int, int, int); using SetFn = void(*)(int, int); using StatFn = int(*)(long*, int);
using OneFn = int(*)(const void*); using LayFn = int(*)(const void*, int*);
InstFn p_inst = nullptr; SetFn p_set = nullptr; StatFn p_stat = nullptr; OneFn p_one = nullptr; LayFn p_lay = nullptr; bool g_linked = false;
void link()
{
    if (g_linked) return;
    HMODULE hm = MKR_AKVR_MODULE(); if (!hm) return;
    g_linked = true;
    p_inst = (InstFn)GetProcAddress(hm, "akvr_mkr_instances"); p_set = (SetFn)GetProcAddress(hm, "akvr_mkr_set"); p_stat = (StatFn)GetProcAddress(hm, "akvr_mkr_stats");
    p_one = (OneFn)GetProcAddress(hm, "akvr_vs_one_piece"); p_lay = (LayFn)GetProcAddress(hm, "akvr_vs_batch_layout");
    logf("MKR: AKVR exports %s (instances %d, set %d, stats %d, one-piece %d, batch layout %d)", p_inst && p_set ? "found" : "MISSING - old AKVR dinput8, instance table and z mark off",
         p_inst != nullptr, p_set != nullptr, p_stat != nullptr, p_one != nullptr, p_lay != nullptr);
}
void release_targets()
{
    for (auto& v : g_dsv) if (v) { v->Release(); v = nullptr; }
    if (g_st) { g_st->Release(); g_st = nullptr; } if (g_stage) { g_stage->Release(); g_stage = nullptr; } if (g_dss) { g_dss->Release(); g_dss = nullptr; }
    g_cleared = false;
}
bool ensure_targets()
{
    if (g_st) return true;
    if (g_tgtFail || !g_dev || !g_hudTex) return false;
    D3D11_TEXTURE2D_DESC hd{}; g_hudTex->GetDesc(&hd); g_hw = hd.Width; g_hh = hd.Height;
    g_sw = (hd.Width + kDiv - 1) / kDiv; g_sh = (hd.Height + kDiv - 1) / kDiv;
    D3D11_TEXTURE2D_DESC d{}; d.Width = g_sw; d.Height = g_sh; d.MipLevels = 1; d.ArraySize = kSlices; d.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
    d.SampleDesc = { 1, 0 }; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = D3D11_BIND_DEPTH_STENCIL;
    D3D11_TEXTURE2D_DESC s = d; s.Usage = D3D11_USAGE_STAGING; s.BindFlags = 0; s.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    bool ok = SUCCEEDED(g_dev->CreateTexture2D(&d, nullptr, &g_st)) && SUCCEEDED(g_dev->CreateTexture2D(&s, nullptr, &g_stage));
    for (int i = 0; ok && i < kSlices; ++i)
    {
        D3D11_DEPTH_STENCIL_VIEW_DESC vd{}; vd.Format = d.Format; vd.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2DARRAY;
        vd.Texture2DArray.MipSlice = 0; vd.Texture2DArray.FirstArraySlice = i; vd.Texture2DArray.ArraySize = 1;
        ok = SUCCEEDED(g_dev->CreateDepthStencilView(g_st, &vd, &g_dsv[i]));
    }
    if (ok)
    {
        D3D11_DEPTH_STENCIL_DESC dd{}; dd.DepthEnable = FALSE; dd.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO; dd.DepthFunc = D3D11_COMPARISON_ALWAYS;
        dd.StencilEnable = TRUE; dd.StencilReadMask = 0xFF; dd.StencilWriteMask = 0xFF;
        dd.FrontFace = { D3D11_STENCIL_OP_REPLACE, D3D11_STENCIL_OP_REPLACE, D3D11_STENCIL_OP_REPLACE, D3D11_COMPARISON_ALWAYS }; dd.BackFace = dd.FrontFace;
        ok = SUCCEEDED(g_dev->CreateDepthStencilState(&dd, &g_dss));
    }
    if (!ok) { logf("MKR census: drawn-box targets (%ux%u x %d) could not be made - drawn boxes off", g_sw, g_sh, kSlices); release_targets(); g_tgtFail = true; return false; }
    logf("MKR census: drawn-box targets %ux%u x %d slices (1/%d of the %ux%u HUD sheet)", g_sw, g_sh, kSlices, kDiv, g_hw, g_hh);
    return true;
}
unsigned long long sh_name(ID3D11DeviceChild* s)
{
    if (!s || !p_shHash) return 0;
    static struct { const void* o; unsigned long long h; } cache[128] = {}; auto& ce = cache[((uintptr_t)s >> 4) & 127];
    if (ce.o == s) return ce.h; ce.o = s; ce.h = p_shHash(s); return ce.h;
}
int match_z(float zx, float zy)
{
    if (fabsf(zx) + fabsf(zy) < 1e-7f) return 0;
    for (int i = 0; i < g_instN; ++i)
    {
        const float ex = g_inst[i].zexp[0], ey = g_inst[i].zexp[1]; const float mag = fabsf(ex) + fabsf(ey);
        if (mag < 1e-9f) continue;
        if (fabsf(zx - ex) + fabsf(zy - ey) <= 0.03f * mag + 1e-7f) return g_inst[i].id;
    }
    return -1;
}
// OWNER (plan O1): the Scaleform bundle draw running when the D3D draw is issued (hooked in PART 2) -> its queue item; a bounded
// pointer search from the item for a TreeNode that AKVR lists under a marker instance. Finds the offset path once; logged per path.
thread_local void* tl_item = nullptr; thread_local int tl_bkind = 0;
thread_local void* tl_layer = nullptr; volatile LONG g_mkrCxOwn = 1;   // MKR11 CXOWN (hk_cx below)
volatile LONG g_owner = 0; LONG g_ownerHooks = 0;
uint64_t g_tn[2048]; int g_tid[2048]; int g_tnN = 0;   // sorted target nodes + instance ids (0 = the part node)
struct OwnPath { char p[64]; LONG marked, unmarked, id0; };
LONG g_keyLeft = 0; LONG g_viaCnt[6] = {}; LONG g_fixMarkedHit = 0, g_fixMarkedMiss = 0, g_fixUnmarkedHit = 0, g_fixUnmarkedMiss = 0, g_fixNone = 0;
OwnPath g_paths[32] = {}; int g_pathN = 0; LONG g_ownSearch = 0, g_ownFound = 0, g_ownMarkedNoHit = 0;
struct OwnCache { void* item; LONG frame; int id; char path[64]; };
OwnCache g_ownCache[64] = {};
int tn_find(uint64_t v)
{
    int lo = 0, hi = g_tnN - 1;
    while (lo <= hi) { const int m = (lo + hi) >> 1; if (g_tn[m] == v) return m; if (g_tn[m] < v) lo = m + 1; else hi = m - 1; }
    return -1;
}
void fetch_targets()
{
    using NodesFn = int(*)(uint64_t*, int*, int); static NodesFn p_nodes = nullptr; static bool tried = false;
    if (!tried) { tried = true; if (HMODULE hm = MKR_AKVR_MODULE()) p_nodes = (NodesFn)GetProcAddress(hm, "akvr_mkr_nodes"); logf("MKR owner: AKVR node list export %s", p_nodes ? "found" : "MISSING"); }
    static uint64_t n[2048]; static int id[2048]; const int k = p_nodes ? p_nodes(n, id, 2048) : 0;
    static int idx[2048]; for (int i = 0; i < k; ++i) idx[i] = i;
    std::sort(idx, idx + k, [&](int a, int b) { return n[a] < n[b]; });
    g_tnN = 0; for (int i = 0; i < k; ++i) { if (g_tnN && g_tn[g_tnN - 1] == n[idx[i]]) continue; g_tn[g_tnN] = n[idx[i]]; g_tid[g_tnN++] = id[idx[i]]; }
}
bool plaus(uint64_t p) { return p > 0x10000 && p < 0x7FF000000000ull && !(p & 7); }
// readable-region cache (VirtualQuery once per region)
struct Reg { uintptr_t a, b; }; Reg g_reg[64]; int g_regN = 0, g_regNext = 0;
bool readable(uintptr_t p, size_t n)
{
    for (int i = 0; i < g_regN; ++i) if (p >= g_reg[i].a && p + n <= g_reg[i].b) return true;
    MEMORY_BASIC_INFORMATION mb{}; if (!VirtualQuery((void*)p, &mb, sizeof mb)) return false;
    if (mb.State != MEM_COMMIT || (mb.Protect & (PAGE_GUARD | PAGE_NOACCESS)) || !(mb.Protect & (PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE))) return false;
    const uintptr_t a = (uintptr_t)mb.BaseAddress, b = a + mb.RegionSize; if (p + n > b) return false;
    g_reg[g_regNext] = Reg{ a, b }; g_regNext = (g_regNext + 1) & 63; if (g_regN < 64) ++g_regN; return true;
}
bool sread(uintptr_t p, uint64_t* out, int n) { if (!readable(p, (size_t)n * 8)) return false; __try { memcpy(out, (void*)p, (size_t)n * 8); return true; } __except (EXCEPTION_EXECUTE_HANDLER) { return false; } }
// depth-first, widths per level; a hit = a value equal to a target node. Returns the instance id (0 part, -1 none), fills path.
const int kW[6] = { 8, 16, 16, 12, 12, 0 };
LONG g_budget = 0;
int own_dfs(uintptr_t obj, int lvl, int* offs, char* path)
{
    if (--g_budget < 0) return -1;
    uint64_t v[16]; const int w = kW[lvl]; if (!w || !sread(obj, v, w)) return -1;
    for (int i = 0; i < w; ++i) { const int t = tn_find(v[i]); if (t >= 0) { offs[lvl] = i * 8; int o = 0; for (int l = 0; l <= lvl; ++l) o += _snprintf_s(path + o, 64 - o, _TRUNCATE, "%s%x", l ? ">" : "", offs[l]); return g_tid[t]; } }
    if (lvl + 1 >= 5) return -1;
    for (int i = 0; i < w; ++i) if (plaus(v[i]) && v[i] != obj) { offs[lvl] = i * 8; const int r = own_dfs((uintptr_t)v[i], lvl + 1, offs, path); if (r >= 0 || g_budget < 0) return r; }
    return -1;
}
int owner_of(void* item, char* path)
{
    path[0] = 0; if (!item) return -2;
    OwnCache& c = g_ownCache[((uintptr_t)item >> 4) & 63];
    if (c.item == item && c.frame == g_frame) { strcpy_s(path, 64, c.path); return c.id; }
    int offs[6] = {}; g_budget = 40000; InterlockedIncrement(&g_ownSearch);
    const int id = g_tnN ? own_dfs((uintptr_t)item, 0, offs, path) : -1;
    if (id >= 0) InterlockedIncrement(&g_ownFound);
    c.item = item; c.frame = g_frame; c.id = id; strcpy_s(c.path, path);
    return id;
}
// fixed path (found by the search in MKR-0S3): item+0x28 = bundle, bundle+0x10 = entry array, +0x18 = count, entry+0x38 = tree
// cache node, cache node+0x20 = TreeNode (null for a shape's sub-layer cache node: its +0x30 link has it, MKR-0S9). Entry k = piece k. Writes "n:id id id..." (id -1 = a node not under a marker part); returns the entry count or -1.
int own_fixed(void* item, char* out, int cap, int* firstId, bool marked)
{
    out[0] = 0; *firstId = -1; if (!item) return -1;
    uint64_t b = 0, arr[2] = {};
    if (!sread((uintptr_t)item + 0x28, &b, 1) || !plaus(b) || !sread(b + 0x10, arr, 2) || !plaus(arr[0]) || arr[1] == 0 || arr[1] > 4096) return -1;
    const int n = (int)arr[1]; int o = _snprintf_s(out, cap, _TRUNCATE, "%d:", n);
    uint64_t kn[48] = {}; int kid[48]; bool anyMk = false;
    auto kNode = [](uint64_t c) { uint64_t v = 0; sread(c + 0x20, &v, 1); return v; };
    for (int k = 0; k < n && k < 48 && o > 0 && o < cap - 12; ++k)
    {
        uint64_t e = 0, cn = 0, nd = 0; int id = -9;
        int up = 0;
        int via = 0;
        if (sread(arr[0] + k * 8, &e, 1) && plaus(e) && sread(e + 0x38, &cn, 1) && plaus(cn) && sread(cn + 0x20, &nd, 1))
        {
            if (!nd)
            {   // a cache node without a TreeNode (a shape's sub-layer?): try the links at +8 / +10 / +18 / +28 / +30 for one with a TreeNode at +0x20
                const int lk[5] = { 0x8, 0x10, 0x18, 0x28, 0x30 };
                for (int j = 0; j < 5 && !nd; ++j) { uint64_t pc = 0, pn = 0; if (sread(cn + lk[j], &pc, 1) && plaus(pc) && sread(pc + 0x20, &pn, 1) && plaus(pn) && tn_find(pn) >= 0) { nd = pn; via = lk[j]; } }
                if (!nd) via = -1;
                ++g_viaCnt[via < 0 ? 0 : via == 0x8 ? 1 : via == 0x10 ? 2 : via == 0x18 ? 3 : via == 0x28 ? 4 : 5];
            }   // not listed: walk the TreeNode parent chain (+0x20) to the nearest listed ancestor
            id = -1;
            for (; up < 24 && plaus(nd); ++up) { const int t = tn_find(nd); if (t >= 0) { id = g_tid[t]; break; } uint64_t pa = 0; if (!sread(nd + 0x20, &pa, 1)) break; nd = pa; }
        }
        if (k < 48) { kn[k] = (id < 0 && cn) ? kNode(cn) : 0; kid[k] = id; }
        if (k == 0 || (*firstId < 0 && id >= 0)) *firstId = id;
        if (id >= 100) anyMk = true;
        o += (id >= 0 && up > 0) ? _snprintf_s(out + o, cap - o, _TRUNCATE, "%s%d^%d", k ? " " : "", id, up) : _snprintf_s(out + o, cap - o, _TRUNCATE, "%s%d", k ? " " : "", id);
    }
    if ((anyMk || marked) && g_keyLeft > 0)
    {   // name the layer of the pieces in the same bundle that are outside every marker part
        using KeyFn = int(*)(uint64_t, char*, int); static KeyFn p_key = nullptr; static bool t = false;
        if (!t) { t = true; if (HMODULE hm = MKR_AKVR_MODULE()) p_key = (KeyFn)GetProcAddress(hm, "akvr_mkr_keyof"); }
        for (int k = 0; k < n && k < 48 && g_keyLeft > 0; ++k) if (kid[k] < 0 && kn[k])
        { char key[100] = "?"; const int u = p_key ? p_key(kn[k], key, sizeof key) : -2; --g_keyLeft;
          logf("MKR owner: piece %d of a %d-entry bundle (%s), node %llx -> layer %s (%d up)", k, n, anyMk ? "with marker pieces" : "marked draw, no marker piece", (unsigned long long)kn[k], key, u); }
    }
    return n;
}
// MKRCOMPASS 2026-12-10 (JJ: "some compass elements are flickering"; census_161123: the compass glow paste owned by 302 = instance
// K2/0.0.0.0.1.0.0.2 went to the eye layers every other frame): only the WORLD-MARKER instance's owners may leave the flat HUD.
// "mkr markkey <key prefix>" (default the world markers' part), "mkr markkey any" = every instance (before).
// RBPROMPT 2026-12-11 (JJ: the grapple reticle's "RB" button prompt sits on the flat HUD sheet, the reticle in 3D; NOTES TEST PLAN RBP-1):
// RB's owner is in instance K2/0.0.0.0.1.0.0.0 (the reticle + prompt part), not the world markers' .1 -> MKRCOMPASS made it 99 (flat).
// Live A/B (capmk rbp4 / rbp5): markkey any or markkey ...0.0.0 = RB beside the reticle in the eye layers, compass (...0.0.2) flat.
// markkey is now a comma-separated list of instance key prefixes; default = world markers + the reticle part (compass stays flat).
// "mkr markkey K2/0.0.0.0.1.0.0.1" = before RBPROMPT.
char g_markKey[160] = "K2/0.0.0.0.1.0.0.1,K2/0.0.0.0.1.0.0.0"; volatile LONG c_mkrNotMarkInst = 0;
bool mark_inst(int id)
{
    if (!g_markKey[0] || !strcmp(g_markKey, "any")) return true;
    const int inst = id / 100;
    for (int i = 0; i < g_instN; ++i) if (g_inst[i].id == inst)
    {   // RBPROMPT: any of the comma-separated prefixes
        for (const char* p = g_markKey; *p; )
        {
            const char* e = strchr(p, ','); const size_t n = e ? (size_t)(e - p) : strlen(p);
            if (n && strncmp(g_inst[i].key, p, n) == 0) return true;
            if (!e) break; p = e + 1;
        }
        return false;
    }
    return false;
}
// CACHEUP (MKR7): candidate parent links of a Scaleform render cache node; a walk tests each ancestor's TreeNode (+0x20) against the list
const int kUp[5] = { 0x28, 0x18, 0x30, 0x10, 0x08 };
volatile LONG g_upAgree[5] = {}, g_upDis[5] = {}, g_upCoarse[5] = {}, g_upNone[5] = {}, g_upRes = 0, g_upFail = 0; int g_upBest = -1;
int up_walk(uint64_t cn, int off, int* steps)
{
    uint64_t c = cn;
    for (int s = 0; s < 12; ++s)
    {
        uint64_t p = 0, nd = 0; if (!sread(c + off, &p, 1) || !plaus(p) || p == c || p == cn) return -1;
        c = p; if (!sread(c + 0x20, &nd, 1)) return -1;
        if (plaus(nd)) { const int t = tn_find(nd); if (t >= 0) { if (steps) *steps = s + 1; return g_tid[t]; } }
    }
    return -1;
}
void up_choose()
{   // the parent link: most agreements, real disagreements at most 1 in 50, at least 30 agreements
    int best = -1; LONG ba = 0;
    for (int o = 0; o < 5; ++o) if (g_upAgree[o] >= 30 && g_upDis[o] * 50 <= g_upAgree[o] && g_upAgree[o] > ba) { ba = g_upAgree[o]; best = o; }
    g_upBest = best;
}
// TEXTRE (MKR7): one log block per unresolved cache node - its words, the TreeNode chain (listed? AKVR layer key), each cache walk
uint64_t g_reSeen[256]; int g_reSeenN = 0;
void textre_dump(uint64_t cn, int k, int n, uint64_t nd0)
{
    for (int i = 0; i < g_reSeenN; ++i) if (g_reSeen[i] == cn) return;
    if (g_reSeenN < 256) g_reSeen[g_reSeenN++] = cn;
    if (InterlockedDecrement(&g_mkrTextRe) < 0) return;
    unsigned long long vh = 0; { ID3D11VertexShader* vs = nullptr; if (g_gameCtx) g_gameCtx->VSGetShader(&vs, nullptr, nullptr); vh = sh_name(vs); if (vs) vs->Release(); }
    char w[600]; int o = 0; uint64_t q[16] = {};
    if (sread(cn, q, 16)) for (int i = 0; i < 16; ++i) o += _snprintf_s(w + o, sizeof(w) - o, _TRUNCATE, " %llx", (unsigned long long)q[i]);
    using KeyFn = int(*)(uint64_t, char*, int); static KeyFn p_key = nullptr; static bool t = false;
    if (!t) { t = true; if (HMODULE hm = MKR_AKVR_MODULE()) p_key = (KeyFn)GetProcAddress(hm, "akvr_mkr_keyof"); }
    char ch[700]; int co = 0; uint64_t nd = nd0;
    for (int up = 0; up < 14 && plaus(nd) && co < (int)sizeof(ch) - 60; ++up)
    {
        const int tl = tn_find(nd); co += _snprintf_s(ch + co, sizeof(ch) - co, _TRUNCATE, "%s%llx%s", up ? " > " : "", (unsigned long long)nd, tl >= 0 ? "(LISTED)" : "");
        if (tl >= 0) break; uint64_t pa = 0; if (!sread(nd + 0x20, &pa, 1)) { co += _snprintf_s(ch + co, sizeof(ch) - co, _TRUNCATE, " | unreadable"); break; } nd = pa;
    }
    char key[100] = "?"; const int kup = (p_key && plaus(nd0)) ? p_key(nd0, key, sizeof key) : -2;
    char uw[200]; int uo = 0; for (int i = 0; i < 5; ++i) { int st = 0; const int r = up_walk(cn, kUp[i], &st); uo += _snprintf_s(uw + uo, sizeof(uw) - uo, _TRUNCATE, " +%x:%d/%d", kUp[i], r, st); }
    logf("TEXTRE vs %016llx bundle kind %d entry %d of %d, cache node %llx | words%s", vh, tl_bkind, k, n, (unsigned long long)cn, w);
    logf("TEXTRE   node chain %s | AKVR layer '%s' (%d up) | cache walks (offset:tag/steps)%s", ch, key, kup, uw);
}
// M2 routing: the owner tag of every entry (= piece) of the current bundle; parent walk + sub-layer link like own_fixed; MKR7: cache walk
int owner_entries(uint64_t arr0, int n, int* own, int max);
int owner_pieces(void* item, int* own, int max)
{
    if (!item) return -1;
    uint64_t b = 0, arr[2] = {};
    if (!sread((uintptr_t)item + 0x28, &b, 1) || !plaus(b) || !sread(b + 0x10, arr, 2) || !plaus(arr[0]) || arr[1] == 0 || arr[1] > 4096) return -1;
    return owner_entries(arr[0], (int)arr[1], own, max);
}
// MKR11 CXOWN: a complex-mesh draw (FUN_14124D2D0, RE 2026-12-11) gets its pieces from a LAYER object (0x80 B, built by FUN_1412E8360,
// draw entry 0x14124D550 = its interface at +0x10) that keeps the SAME bundle entries at +0x68 (array) / +0x70 (count): the
// constructor stores TreeCacheText+0x70 there. Resolved exactly like a bundle's entries.
volatile LONG c_mkrCxDraws = 0, c_mkrCxOwned = 0, c_mkrCxNone = 0, c_mkrCxNoList = 0, c_mkrCxMem = 0;
// MKR11d CXDIAG: why the last complex-mesh draw had no owner (kept per thread, copied into the POPCNT draw record)
// why: 0 owned, 1 no list (+0x68/+0x70), 2 entry unreadable, 3 no cache node (e+0x38), 4 no tree node (cn+0x20 and parent's), 5 walked to no marker
thread_local uint64_t tl_cxLay = 0, tl_cxE0 = 0, tl_cxCn0 = 0, tl_cxNd0 = 0; thread_local int tl_cxN = -1, tl_cxWhy = -1;
// MKR11d CXMEM (`mkr cxmem 0|1`, OFF = candidate): a layer whose list gives no owner reuses the owners it gave in the last 2 frames
volatile LONG g_mkrCxMem = 0;
volatile LONG g_mkrCxBundle = 1, c_mkrCxBundle = 0;   // CXBUNDLE: mesh-bundle layers' entries (mkr cxbundle 0|1)
struct CxMem { uint64_t lay; LONG frame; int n; short own[8]; };
CxMem g_cxMem[64] = {};
int owner_layer(void* layer, int* own, int max)
{
    uint64_t arr[2] = {};
    tl_cxLay = (uint64_t)layer; tl_cxE0 = tl_cxCn0 = tl_cxNd0 = 0; tl_cxN = -1; tl_cxWhy = 1;
    int n = -1;
    bool listed = false;
    if (g_mkrCxBundle && layer)
    {   // CXBUNDLE 2026-12-12 (RE, Ghidra: FUN_14127ac40 builds a 0xA8-byte mesh bundle (vtable 0x142CCF5F0) and its layer at bundle+0x48 via
        // FUN_1411DA280 (vtable 0x142CC47A0 = MKR-11f's "listless" class); the bundle's entries live at bundle+0x10 (array) / +0x18 (count),
        // entry+0x12 = its slot, entry+0x28 = the bundle (FUN_14127BB00 / FUN_14127A1C0 / FUN_14127BAA0) - the same entries as a text bundle.
        // census_230024: every grapple-reticle batch 05154232 came through here "nobundle" -> no owner -> each piece took its nearest point)
        uint64_t lv = 0, bv = 0, ba[2] = {}; const uintptr_t bu = (uintptr_t)layer - 0x48;
        if (sread((uintptr_t)layer, &lv, 1) && lv == g_base + 0x2CC47A0 && sread(bu, &bv, 1) && bv == g_base + 0x2CCF5F0 &&
            sread(bu + 0x10, ba, 2) && plaus(ba[0]) && ba[1] > 0 && ba[1] <= 4096) { arr[0] = ba[0]; arr[1] = ba[1]; listed = true; InterlockedIncrement(&c_mkrCxBundle); }
    }
    if (listed || (layer && sread((uintptr_t)layer + 0x68, arr, 2) && plaus(arr[0]) && arr[1] > 0 && arr[1] <= 4096))
    {
        tl_cxN = (int)arr[1];
        n = owner_entries(arr[0], (int)arr[1], own, max);
        if (listed) for (int k = 0; k < n && k < max; ++k) if (own[k] >= 100 && own[k] < 6400) g_mkrRetSeq[own[k] / 100] = g_hudSeq;   // PINFLAT: a reticle
        uint64_t e = 0, cn = 0, nd = 0; tl_cxWhy = 2;
        if (sread(arr[0], &e, 1) && plaus(e)) { tl_cxE0 = e; tl_cxWhy = 3;
            if (sread(e + 0x38, &cn, 1) && plaus(cn)) { tl_cxCn0 = cn; tl_cxWhy = 4;
                if (sread(cn + 0x20, &nd, 1)) { if (!nd) { uint64_t pc = 0; if (sread(cn + 0x30, &pc, 1) && plaus(pc)) sread(pc + 0x20, &nd, 1); } tl_cxNd0 = nd; if (plaus(nd)) tl_cxWhy = 5; } } }
    }
    else tl_cxN = (int)(arr[1] > 4096 ? -2 : (long long)arr[1]);
    bool any = false; for (int k = 0; k < n && k < max; ++k) any |= own[k] >= 100;
    if (any) tl_cxWhy = 0;
    CxMem& m = g_cxMem[(((uint64_t)layer) >> 7) & 63];
    if (any)
    {   // remember this layer's marker owners
        m.lay = (uint64_t)layer; m.frame = g_frame; m.n = n < 8 ? n : 8; for (int k = 0; k < m.n; ++k) m.own[k] = (short)own[k];
    }
    else if (g_mkrCxMem && m.lay == (uint64_t)layer && g_frame - m.frame <= 2 && m.n > 0 && max > 0)
    {
        n = m.n < max ? m.n : max; for (int k = 0; k < n; ++k) { own[k] = m.own[k]; if (k < 64) { tl_mkrOwn[k] = own[k]; tl_mkrHow[k] = 2; } }
        tl_mkrN = n; InterlockedIncrement(&c_mkrCxMem); any = true;
    }
    if (n < 0) { InterlockedIncrement(&c_mkrCxNoList); InterlockedIncrement(&c_mkrCxNone); return -1; }
    bool anyOwn = any; for (int k = 0; k < n && k < max && !anyOwn; ++k) anyOwn = own[k] >= 0;
    InterlockedIncrement(anyOwn ? &c_mkrCxOwned : &c_mkrCxNone);
    return n;
}
int owner_entries(uint64_t arr0, int n, int* own, int max)
{
    uint64_t arr[2] = { arr0, (uint64_t)n };
    static LONG s_learn = 0; const bool learn = (InterlockedIncrement(&s_learn) & 7) == 0;   // learn on 1 draw in 8 (cost)
    for (int k = 0; k < n && k < max; ++k)
    {
        uint64_t e = 0, cn = 0, nd = 0, nd0 = 0; int id = -1; signed char how = -1;
        if (sread(arr[0] + k * 8, &e, 1) && plaus(e) && sread(e + 0x38, &cn, 1) && plaus(cn) && sread(cn + 0x20, &nd, 1))
        {
            if (!nd) { uint64_t pc = 0; if (sread(cn + 0x30, &pc, 1) && plaus(pc)) sread(pc + 0x20, &nd, 1); }
            nd0 = nd;
            for (int up = 0; up < 24 && plaus(nd); ++up) { const int t = tn_find(nd); if (t >= 0) { id = g_tid[t]; break; } uint64_t pa = 0; if (!sread(nd + 0x20, &pa, 1)) break; nd = pa; }
            if (id >= 0) how = 0;
            if (id >= 100 && (id % 100) && learn)
            {   // CACHEUP learning: does each candidate link lead to the same marker?
                for (int o = 0; o < 5; ++o) { const int r = up_walk(cn, kUp[o], nullptr);
                    if (r < 0) InterlockedIncrement(&g_upNone[o]); else if (r == id) InterlockedIncrement(&g_upAgree[o]); else if (r >= 100 && (r % 100)) InterlockedIncrement(&g_upDis[o]); else InterlockedIncrement(&g_upCoarse[o]); }
            }
            if (id < 0)
            {
                if (g_mkrCacheUp && g_upBest >= 0)
                {
                    const int r = up_walk(cn, kUp[g_upBest], nullptr);
                    if (r >= 100 && (r % 100)) { id = r; how = 1; InterlockedIncrement(&g_upRes); } else InterlockedIncrement(&g_upFail);
                }
                if (id < 0 && g_mkrTextRe > 0 && g_mkCN > 0 && (!g_mkrTextOnly || tl_bkind == 3)) textre_dump(cn, k, n, nd0);
            }
        }
        if (id >= 100 && g_mkrRoute && !mark_inst(id)) { id = 99; InterlockedIncrement(&c_mkrNotMarkInst); }   // MKRCOMPASS: 99 = owned, but not a world marker (stays flat)
        own[k] = id;
        if (k < 64) { tl_mkrOwn[k] = id; tl_mkrHow[k] = how; }
    }
    tl_mkrN = n < 64 ? n : 64;
    return n;
}
// MKRFLICK (MKR7): the objective flicker detector - no pictures, no JJ. Per HUD frame and owner: pieces in the eye layers (E), flat (F),
// left out (X), to the marker sheet (M) / split (S), and the marker point used. A change between consecutive frames = a flicker event.
struct GroupPt { int tag; LONG seq; LONG pseq; LONG vseq, pvseq, appear, pseqPlaced; int pt; ULONGLONG placed; float lx, ly; bool claimed; float W[3]; LONG wseq; float dLast; LONG dseq; char how; };   // MOVEGUARD: first piece's distance to its point last HUD frame   // MKR7 BIND: W = the marker point's world position last picked   // MKPIN2: lx, ly = first piece last drawn (sheet)
GroupPt g_grp[64] = {};
struct Flick { int tag; LONG seq; int eye, flat, drop, other, b, bMix; int wCN, wPt, wAge, wSeq, wMk; int pwCN, pwPt, pwAge, pwSeq, pwMk; LONG pseq; int pEye, pFlat, pDrop, pB; LONG frames, flatFrames, dropFrames, sw, bch, gone; };
Flick g_fl[48] = {}; LONG c_unFlat[4] = {}, c_unEye[4] = {};
thread_local char tl_out[200]; thread_local int tl_outN = 0;
Flick* flick_of(int tag)
{
    Flick* fr = nullptr;
    for (auto& f : g_fl) { if (f.tag == tag) return &f; if (!fr || f.seq < fr->seq) fr = &f; }
    memset(fr, 0, sizeof(*fr)); fr->tag = tag; fr->seq = -1; fr->pseq = -9; fr->b = -1; fr->pB = -1; return fr;
}
void outcome(ID3D11DeviceContext* c, int mk)
{
    tl_outN = 0; tl_out[0] = 0;
    if (c != g_gameCtx || tl_inEyeRender || tl_mkrN <= 0) return;
    const MkPlan& P = g_mkPlan;
    const int nk = tl_mkrPieces > 0 && tl_mkrPieces < tl_mkrN ? tl_mkrPieces : tl_mkrN;   // MKR9: a single draw = one piece, a batch = its used slots
    for (int k = 0; k < nk; ++k)
    {
        char oc; int b = -1;
        if (mk == 3) { if (P.kind == 2) { if (P.nearM >> k & 1) { oc = 'E'; b = P.mk[k]; } else if (P.dropM >> k & 1) oc = 'X'; else oc = 'F'; } else { oc = 'E'; b = P.mk1; } }
        else if (mk == 2 && tl_splitKnown) oc = (tl_splitDrop >> k & 1) ? 'X' : 'F';   // MKR9: HELDDROP split - left out or flat
        else oc = mk == 4 ? 'X' : mk == 1 ? 'M' : mk == 2 ? 'S' : 'F';
        const int tag = tl_mkrOwn[k];
        if (tl_outN < (int)sizeof(tl_out) - 16) tl_outN += _snprintf_s(tl_out + tl_outN, sizeof(tl_out) - tl_outN, _TRUNCATE, "%s%d%s%c%d", k ? " " : "", tag, tl_mkrHow[k] == 1 ? "c" : "", oc, b);
        if (tag >= 100)
        {
            Flick* f = flick_of(tag);
            if (f->seq != g_frame) { f->seq = g_frame; f->eye = f->flat = f->drop = f->other = 0; f->b = -1; f->bMix = 0; f->wCN = f->wPt = f->wAge = f->wSeq = f->wMk = -1; }
            if (oc == 'E') { ++f->eye; if (f->b >= 0 && f->b != b) f->bMix = 1; f->b = b; } else if (oc == 'F') ++f->flat; else if (oc == 'X') ++f->drop; else ++f->other;
            if (oc != 'E' && f->flat + f->drop + f->other == 1)
            {   // MKRFLICK why: the first non-eye piece of this owner this frame - points, the owner's point, ms since placed, frames since picked
                f->wCN = g_mkCN; f->wMk = mk; f->wPt = -9; f->wAge = -1; f->wSeq = -1;
                for (auto& q : g_grp) if (q.tag == tag) { f->wPt = q.seq == g_hudSeq ? q.pt : -8; f->wAge = q.placed ? (int)(GetTickCount64() - q.placed) : -1; f->wSeq = (int)(g_hudSeq - q.seq); break; }
            }
        }
        else if (tag < 0 && g_mkCN > 0)
        {   // pieces with no owner while markers are on screen, by bundle kind (1 shapes, 2 marked 9938094a, 3 text)
            const int bk = tl_bkind >= 0 && tl_bkind < 4 ? tl_bkind : 0;
            InterlockedIncrement(oc == 'F' ? &c_unFlat[bk] : &c_unEye[bk]);
        }
    }
}
void flick_frame()
{   // called at the HUD frame boundary, before g_frame moves on: judge frame g_frame against the owner's previous frame
    for (auto& f : g_fl)
    {
        if (!f.tag) continue;
        if (f.seq != g_frame) { if (f.pseq == g_frame - 1 && f.seq == g_frame - 1) ++f.gone; continue; }
        ++f.frames; if (f.flat) ++f.flatFrames; if (f.drop) ++f.dropFrames;
        if (f.pseq == g_frame - 1)
        {
            const bool sw = (f.flat > 0) != (f.pFlat > 0) || (f.drop > 0) != (f.pDrop > 0) || (f.eye > 0) != (f.pEye > 0);
            const bool bc = f.eye > 0 && f.pEye > 0 && (f.b != f.pB || f.bMix);
            if (sw) ++f.sw; if (bc) ++f.bch;
            if ((sw || bc) && g_mkrFlickLines > 0 && InterlockedDecrement(&g_mkrFlickLines) >= 0)
            {
                const int b = f.b >= 0 && f.b < 8 ? f.b : -1;
                const bool nowBad = f.flat + f.drop + f.other > 0;
                logf("MKRFLICK frame %ld owner %d: eye %d flat %d out %d other %d point %d%s (W %.0f %.0f %.0f) <- before eye %d flat %d out %d point %d | points %d | why (%s frame): decision %d, points %d, owner point %d, placed %d ms ago, picked %d frames ago",
                     g_frame, f.tag, f.eye, f.flat, f.drop, f.other, f.b, f.bMix ? " MIXED" : "", b >= 0 ? g_mkW[b][0] : 0.0f, b >= 0 ? g_mkW[b][1] : 0.0f, b >= 0 ? g_mkW[b][2] : 0.0f,
                     f.pEye, f.pFlat, f.pDrop, f.pB, g_mkCN, nowBad ? "this" : "previous", nowBad ? f.wMk : f.pwMk, nowBad ? f.wCN : f.pwCN, nowBad ? f.wPt : f.pwPt, nowBad ? f.wAge : f.pwAge, nowBad ? f.wSeq : f.pwSeq);
            }
        }
        f.pseq = f.seq; f.pEye = f.eye; f.pFlat = f.flat; f.pDrop = f.drop; f.pB = f.b; f.pwCN = f.wCN; f.pwPt = f.wPt; f.pwAge = f.wAge; f.pwSeq = f.wSeq; f.pwMk = f.wMk;
    }
}
void flick_report()
{
    char line[1400]; int o = _snprintf_s(line, sizeof(line), _TRUNCATE, "  MKRFLICK/s (owner: frames, flat frames, left-out frames, switches, point changes, gone)");
    bool any = false;
    for (auto& f : g_fl) if (f.tag && f.frames) { any = true; o += _snprintf_s(line + o, sizeof(line) - o, _TRUNCATE, " | %d: %ld %ld %ld %ld %ld %ld", f.tag, f.frames, f.flatFrames, f.dropFrames, f.sw, f.bch, f.gone); f.frames = f.flatFrames = f.dropFrames = f.sw = f.bch = f.gone = 0; }
    LONG uf[4], ue[4]; for (int i = 0; i < 4; ++i) { uf[i] = InterlockedExchange(&c_unFlat[i], 0); ue[i] = InterlockedExchange(&c_unEye[i], 0); }
    o += _snprintf_s(line + o, sizeof(line) - o, _TRUNCATE, " || no-owner pieces while markers shown: flat shapes %ld / marked %ld / text %ld, routed %ld",
                     uf[1], uf[2], uf[3], ue[1] + ue[2] + ue[3] + ue[0]);
    if (any || uf[1] || uf[2] || uf[3]) logf("%s", line);
    up_choose();
    static LONG l1 = 0, l2 = 0; const LONG r = g_upRes - l1, fl = g_upFail - l2; l1 = g_upRes; l2 = g_upFail;
    logf("  MKR7 CACHEUP: parent link %s%x (agree / disagree / coarser / none per offset: +28 %ld/%ld/%ld/%ld, +18 %ld/%ld/%ld/%ld, +30 %ld/%ld/%ld/%ld, +10 %ld/%ld/%ld/%ld, +8 %ld/%ld/%ld/%ld) | resolved/s %ld, unresolved/s %ld | entries %ld cacheup %ld",
         g_upBest >= 0 ? "+" : "none yet", g_upBest >= 0 ? kUp[g_upBest] : 0,
         g_upAgree[0], g_upDis[0], g_upCoarse[0], g_upNone[0], g_upAgree[1], g_upDis[1], g_upCoarse[1], g_upNone[1], g_upAgree[2], g_upDis[2], g_upCoarse[2], g_upNone[2],
         g_upAgree[3], g_upDis[3], g_upCoarse[3], g_upNone[3], g_upAgree[4], g_upDis[4], g_upCoarse[4], g_upNone[4], r, fl, g_mkrEntries, g_mkrCacheUp);
    static LONG b1 = 0, b2 = 0, b3 = 0; static LONG b4 = 0; logf("  MKR7 BIND %ld: owner kept its world point/s %ld, picked by nearest/s %ld, its point gone/s %ld (bind 2: left out instead of moved/s %ld)", g_mkrBind, c_mkrBindKept - b1, c_mkrBindNew - b2, c_mkrBindLost - b3, c_mkrBindHeld - b4); b4 = c_mkrBindHeld; b1 = c_mkrBindKept; b2 = c_mkrBindNew; b3 = c_mkrBindLost;
}
// ---- MKR11 POPCNT (see PART 0) ----
constexpr int kPopFr = 8, kPopDr = 160, kPopMk = 4, kPopLag = 3, kPopRing = kPopLag + 2, kPopW = 448, kPopH = 320;
struct PopDraw { unsigned long long vs; uintptr_t ra[8]; float x, y; short own0, nOwn, nMk, pieces; signed char api, mk, kind, bk; unsigned char path, onSheet, depth, pad; uint64_t lay, cn0, nd0; int ln; signed char why; unsigned char stEn, stFn, stPass, stRef, stWr, wmask, dsWr, pad2; unsigned cnt; uint64_t lvt, lq[6]; };
struct PopFrame { LONG frame; int n; PopDraw d[kPopDr]; };
PopFrame* g_popFr = nullptr;
volatile LONG g_popOn = 1, g_popStack = 1, g_popDumps = 12, g_popThr = 60, g_popLines = 40;
volatile LONG c_popOther = 0; volatile LONG c_popPop1 = 0, c_popPop2 = 0, c_popSamples = 0, c_popUnread = 0, c_popInst = 0;
struct PopSlot { ID3D11Texture2D* st; LONG frame; int tag, x0, y0, w, h; bool busy; };
PopSlot g_popSlot[kPopRing][kPopMk] = {}; DXGI_FORMAT g_popFmt = DXGI_FORMAT_UNKNOWN;
struct PopHist { int tag; LONG fr[4]; int lit[4]; int bb[4][4]; int win[4][4]; };
// MKR11g POPPIC: CPU copies of the last patches, so a pop can be SEEN (before / pop / after) - the patch window follows the
// marker's routed pieces, so a missing piece moves it; the picture shows whether the pop is a real flat piece or the window moving
constexpr int kPopImg = 16;
struct PopImg { int tag; LONG frame; int x0, y0, w, h; uint32_t* px; };
PopImg g_popImg[kPopImg] = {}; int g_popImgNext = 0; volatile LONG g_popPics = 6;
void pop_keep(int tag, LONG frame, int x0, int y0, int w, int h, const D3D11_MAPPED_SUBRESOURCE& mp)
{
    if (g_popPics <= 0) return;
    PopImg& I = g_popImg[g_popImgNext]; g_popImgNext = (g_popImgNext + 1) % kPopImg;
    if (!I.px) { I.px = new (std::nothrow) uint32_t[kPopW * kPopH]; if (!I.px) return; }
    I.tag = tag; I.frame = frame; I.x0 = x0; I.y0 = y0; I.w = w; I.h = h;
    for (int y = 0; y < h; ++y) memcpy(I.px + y * kPopW, (const uint8_t*)mp.pData + (size_t)y * mp.RowPitch, (size_t)w * 4);
}
const PopImg* pop_img(int tag, LONG frame) { for (auto& I : g_popImg) if (I.px && I.tag == tag && I.frame == frame) return &I; return nullptr; }
void pop_pic(int tag, LONG popAt, int w)
{   // one BMP: columns = frame before, the pop frame(s), frame after; top row colour over grey, bottom row alpha; canvas = union of windows
    const PopImg* P[4] = {}; int n = 0;
    for (LONG f = popAt - 1; f <= popAt + w; ++f) P[n++] = pop_img(tag, f);
    int ux0 = 1 << 30, uy0 = 1 << 30, ux1 = -1, uy1 = -1;
    for (int i = 0; i < n; ++i) if (P[i]) { ux0 = min(ux0, P[i]->x0); uy0 = min(uy0, P[i]->y0); ux1 = max(ux1, P[i]->x0 + P[i]->w); uy1 = max(uy1, P[i]->y0 + P[i]->h); }
    if (ux1 < 0) return;
    const int cw = ux1 - ux0, ch = uy1 - uy0, W = (cw + 4) * n, H = ch * 2 + 4, stride = (W * 3 + 3) & ~3;
    std::vector<uint8_t> img((size_t)stride * H, 0);
    const bool rgba = g_popFmt == DXGI_FORMAT_R8G8B8A8_UNORM || g_popFmt == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
    for (int i = 0; i < n; ++i)
        for (int y = 0; y < ch; ++y) for (int x = 0; x < cw; ++x)
        {
            uint8_t c3[3] = { 60, 20, 20 }, a3[3] = { 60, 20, 20 };   // outside this frame's window: dark blue
            const PopImg* I = P[i]; const int sx = ux0 + x - (I ? I->x0 : 0), sy = uy0 + y - (I ? I->y0 : 0);
            if (I && sx >= 0 && sy >= 0 && sx < I->w && sy < I->h)
            {
                const uint32_t v = I->px[sy * kPopW + sx]; uint8_t r = v & 255, g = (v >> 8) & 255, b = (v >> 16) & 255; const uint8_t a = v >> 24;
                if (!rgba) { const uint8_t t = r; r = b; b = t; }
                const int gr = 64 * (255 - a) / 255;   // colour over mid grey (premultiplied sheet)
                c3[0] = (uint8_t)min(255, b + gr); c3[1] = (uint8_t)min(255, g + gr); c3[2] = (uint8_t)min(255, r + gr); a3[0] = a3[1] = a3[2] = a;
            }
            const int X = i * (cw + 4) + x;
            uint8_t* t = &img[(size_t)(H - 1 - y) * stride + X * 3]; memcpy(t, c3, 3);
            uint8_t* u = &img[(size_t)(H - 1 - (ch + 4 + y)) * stride + X * 3]; memcpy(u, a3, 3);
        }
    wchar_t fn[MAX_PATH]; swprintf_s(fn, L"%spop_%d_f%ld.bmp", g_dir, tag, popAt);
    FILE* f = _wfopen(fn, L"wb"); if (!f) return;
    BITMAPFILEHEADER fh{}; BITMAPINFOHEADER ih{}; ih.biSize = sizeof ih; ih.biWidth = W; ih.biHeight = H; ih.biPlanes = 1; ih.biBitCount = 24; ih.biSizeImage = (DWORD)img.size();
    fh.bfType = 0x4D42; fh.bfOffBits = sizeof fh + sizeof ih; fh.bfSize = fh.bfOffBits + (DWORD)img.size();
    fwrite(&fh, sizeof fh, 1, f); fwrite(&ih, sizeof ih, 1, f); fwrite(img.data(), 1, img.size(), f); fclose(f);
    logf("MKR11 POPPIC %ls: owner %d, frames %ld..%ld, windows (x y w h)%s", fn, tag, popAt - 1, popAt + w, "");
    for (int i = 0; i < n; ++i) if (P[i]) logf("MKR11 POPPIC   frame %ld window %d %d %d %d", P[i]->frame, P[i]->x0, P[i]->y0, P[i]->w, P[i]->h);
}
PopHist g_popH[8] = {};
ULONGLONG g_popLastDump = 0;
LONG g_popLit[8][2] = {};   // last lit count per owner (tag, lit) for the per-second line
void pop_note(ID3D11DeviceContext* c, int mk, int api, unsigned cnt)
{
    tl_popPath = nullptr;
    if (!g_popOn || c != g_gameCtx || tl_inEyeRender || !g_hudBound) return;
    if (!g_popFr) { g_popFr = new (std::nothrow) PopFrame[kPopFr]; if (!g_popFr) { g_popOn = 0; logf("MKR11 POPCNT: out of memory - off"); return; } for (int i = 0; i < kPopFr; ++i) { g_popFr[i].frame = -1; g_popFr[i].n = 0; } }
    PopFrame& F = g_popFr[g_frame & (kPopFr - 1)];
    if (F.frame != g_frame) { F.frame = g_frame; F.n = 0; }
    if (F.n >= kPopDr) return;
    PopDraw& d = F.d[F.n++];
    d.api = (signed char)api; d.mk = (signed char)mk; d.kind = (signed char)(mk == 3 ? g_mkPlan.kind : 0); d.bk = (signed char)tl_bkind; d.path = 0;
    ID3D11RenderTargetView* rt = nullptr; ID3D11DepthStencilView* dv = nullptr; c->OMGetRenderTargets(1, &rt, &dv); d.onSheet = (unsigned char)((rt && rt == g_hudRTV ? 1 : 0) | (dv ? 2 : 0)); if (rt) rt->Release(); if (dv) dv->Release();
    const int nk = tl_mkrN > 0 ? (tl_mkrPieces > 0 && tl_mkrPieces < tl_mkrN ? tl_mkrPieces : tl_mkrN) : 0;
    d.own0 = (short)(nk > 0 ? tl_mkrOwn[0] : -1); d.nOwn = (short)tl_mkrN; d.pieces = (short)tl_mkrPieces; d.nMk = 0;
    for (int k = 0; k < nk && k < 64; ++k) if (tl_mkrOwn[k] >= 100) { ++d.nMk; if (d.own0 < 100) d.own0 = (short)tl_mkrOwn[k]; }
    d.x = d.y = 9.0f;
    if (g_vsCb0) { const CbShadow& e = cb_slot(g_vsCb0); if (e.b == g_vsCb0 && e.bytes >= 128) { d.x = e.m[27]; d.y = e.m[31]; } }
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr); d.vs = sh_name(vs); if (vs) vs->Release();
    d.cnt = cnt; d.lvt = 0; memset(d.lq, 0, sizeof d.lq);
    if (tl_bkind == 4 && tl_cxWhy == 1 && tl_cxLay) { uint64_t q[7] = {}; if (sread(tl_cxLay, q, 7)) { d.lvt = q[0] - g_base; memcpy(d.lq, q + 1, sizeof d.lq); } }   // MKR11f: class + first words of a layer with no list
    if (tl_bkind == 4) { d.lay = tl_cxLay; d.cn0 = tl_cxCn0; d.nd0 = tl_cxNd0; d.ln = tl_cxN; d.why = (signed char)tl_cxWhy; } else { d.lay = (uint64_t)tl_item; d.cn0 = d.nd0 = 0; d.ln = -1; d.why = -1; }
    {   // MKR11e: stencil / colour-write state of this draw (Scaleform masks = stencil draws with colour writes off)
        ID3D11DepthStencilState* ds = nullptr; UINT ref = 0; c->OMGetDepthStencilState(&ds, &ref);
        d.stEn = d.stFn = d.stPass = d.stWr = d.dsWr = 0; d.stRef = (unsigned char)ref;
        if (ds) { D3D11_DEPTH_STENCIL_DESC dd{}; ds->GetDesc(&dd); d.stEn = dd.StencilEnable ? 1 : 0; d.stFn = (unsigned char)dd.FrontFace.StencilFunc; d.stPass = (unsigned char)dd.FrontFace.StencilPassOp; d.stWr = dd.StencilWriteMask; d.dsWr = dd.DepthEnable ? (dd.DepthWriteMask ? 2 : 1) : 0; ds->Release(); }
        ID3D11BlendState* bs = nullptr; FLOAT bf[4]; UINT sm = 0; c->OMGetBlendState(&bs, bf, &sm); d.wmask = 15;
        if (bs) { D3D11_BLEND_DESC bd{}; bs->GetDesc(&bd); d.wmask = bd.RenderTarget[0].RenderTargetWriteMask; bs->Release(); }
    }
    d.depth = g_popStack ? (unsigned char)RtlCaptureStackBackTrace(2, 8, (void**)d.ra, nullptr) : 0;
    if (api >= 2 && (d.onSheet & 1)) InterlockedIncrement(&c_popInst);
    tl_popPath = &d.path;
}
const char* pop_mod(uintptr_t a, uintptr_t& off)
{
    static char nm[64]; HMODULE m = nullptr; nm[0] = '?'; nm[1] = 0; off = a;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)a, &m) && m)
    { char full[MAX_PATH]; GetModuleFileNameA(m, full, MAX_PATH); const char* b = strrchr(full, 0x5C); strncpy_s(nm, b ? b + 1 : full, _TRUNCATE); off = a - (uintptr_t)m; }
    return nm;
}
void pop_dump(LONG f, int tag, const int* bb)
{
    if (!g_popFr) return;
    auto frameOf = [&](LONG x) -> PopFrame* { PopFrame& F = g_popFr[x & (kPopFr - 1)]; return F.frame == x ? &F : nullptr; };
    PopFrame* P = frameOf(f); PopFrame* A = frameOf(f - 1); PopFrame* B = frameOf(f + 1);
    if (!P) { logf("MKR11 POPDRAWS frame %ld: no longer in the ring", f); return; }
    auto sig = [](const PopDraw& d) { return d.vs ^ ((unsigned long long)(unsigned char)d.mk << 56) ^ ((unsigned long long)d.path << 48) ^ ((unsigned long long)(unsigned short)d.own0 << 32) ^ ((unsigned long long)d.onSheet << 47) ^ ((unsigned long long)(unsigned char)d.api << 40); };
    auto inFr = [&](PopFrame* Q, unsigned long long s) { if (!Q) return false; for (int i = 0; i < Q->n; ++i) if (sig(Q->d[i]) == s) return true; return false; };
    logf("MKR11 POPDRAWS frame %ld owner %d (sheet px box %d %d - %d %d): draws %d (frame before %d, after %d). idx:api vs mk/kind bundle own0(nMk/nOwn) path sheet x,y ; * = not in the frames before/after",
         f, tag, bb[0], bb[1], bb[2], bb[3], P->n, A ? A->n : -1, B ? B->n : -1);
    for (int w = 0; w < 2; ++w)
    {   // MKR11d: the frame before (BEFORE) and the pop frame (POP); per draw also the layer, its list count, why no owner, entry 0's links
        PopFrame* Q = w ? P : A; if (!Q) continue;
        for (int base = 0; base < Q->n; base += 16)
        {
            char line[4000]; int o = _snprintf_s(line, sizeof line, _TRUNCATE, "MKR11 POPDRAWS %ld %s [%d]", f, w ? "POP" : "BEFORE", base);
            for (int i = base; i < Q->n && i < base + 16 && o > 0; ++i)
            {
                const PopDraw& d = Q->d[i]; const unsigned long long s = sig(d); const bool nw = w && !inFr(A, s) && !inFr(B, s);
                o += _snprintf_s(line + o, sizeof line - o, _TRUNCATE, " | %s%d:%d %08llx %d/%d b%d %d(%d/%d) p%d s%d %.3f,%.3f  L%llx n%d w%d c%llx t%llx S%d/%d/%d/r%d/w%x d%d m%x #%u", nw ? "*" : "", i, d.api, d.vs >> 32, d.mk, d.kind, d.bk, d.own0, d.nMk, d.nOwn, d.path, d.onSheet, d.x, d.y,
                                  (unsigned long long)(d.lay & 0xFFFFFF), d.ln, d.why, (unsigned long long)(d.cn0 & 0xFFFFFF), (unsigned long long)(d.nd0 & 0xFFFFFF), d.stEn, d.stFn, d.stPass, d.stRef, d.stWr, d.dsWr, d.wmask, d.cnt);
            }
            logf("%s", line);
        }
    }
    for (int i = 0, k = 0; i < P->n && k < 12; ++i)
    {   // MKR11f: class and first words of each layer with no owner list in the pop frame
        const PopDraw& d = P->d[i]; if (d.bk != 4 || d.why != 1 || !d.lvt) continue; ++k;
        logf("MKR11 POPLAYER %ld draw %d vs %08llx #%u: layer %llx vtable BatmanAK+%llX | +08 %llx +10 %llx +18 %llx +20 %llx +28 %llx +30 %llx", f, i, d.vs >> 32, d.cnt, (unsigned long long)d.lay, (unsigned long long)d.lvt,
             (unsigned long long)d.lq[0], (unsigned long long)d.lq[1], (unsigned long long)d.lq[2], (unsigned long long)d.lq[3], (unsigned long long)d.lq[4], (unsigned long long)d.lq[5]);
    }
    int st = 0;
    for (int i = 0; i < P->n && st < 8; ++i)
    {   // call stacks: draws new in the pop frame, and every draw that put a marker's pieces on the sheet by a fallback path
        const PopDraw& d = P->d[i]; const unsigned long long s = sig(d);
        if (!((!inFr(A, s) && !inFr(B, s)) || d.path & 3 || (d.bk == 4 && d.why == 1 && d.mk == 0)) || !d.depth) continue;
        ++st; char line[1200]; int o = _snprintf_s(line, sizeof line, _TRUNCATE, "MKR11 POPSTACK %ld draw %d vs %016llx:", f, i, d.vs);
        for (int k = 0; k < d.depth && o > 0; ++k) { uintptr_t off; const char* nm = pop_mod(d.ra[k], off); o += _snprintf_s(line + o, sizeof line - o, _TRUNCATE, " %s+%llX", nm, (unsigned long long)off); }
        logf("%s", line);
    }
}
void pop_hist(int tag, LONG frame, int lit, const int* bb)
{
    InterlockedIncrement(&c_popSamples);
    PopHist* h = nullptr; PopHist* old = &g_popH[0];
    for (auto& q : g_popH) { if (q.tag == tag) { h = &q; break; } if (q.fr[0] < old->fr[0]) old = &q; }
    if (!h) { h = old; h->tag = tag; for (auto& x : h->fr) x = -99; }
    if (h->fr[0] != frame - 1) for (auto& x : h->fr) x = -99;
    for (int i = 3; i > 0; --i) { h->fr[i] = h->fr[i - 1]; h->lit[i] = h->lit[i - 1]; memcpy(h->bb[i], h->bb[i - 1], sizeof h->bb[i]); }
    h->fr[0] = frame; h->lit[0] = lit; memcpy(h->bb[0], bb, sizeof h->bb[0]);
    for (auto& q : g_popLit) if (q[0] == tag || !q[0]) { q[0] = tag; q[1] = lit; break; }
    const int T = (int)g_popThr;
    const bool c3 = h->fr[1] == frame - 1 && h->fr[2] == frame - 2, c4 = c3 && h->fr[3] == frame - 3;
    LONG popAt = -1; int w = 0;
    if (c3 && h->lit[1] >= (h->lit[0] > h->lit[2] ? h->lit[0] : h->lit[2]) + T) { popAt = h->fr[1]; w = 1; InterlockedIncrement(tag < 1000 ? &c_popPop1 : &c_popOther); }
    else if (c4) { const int lo = h->lit[0] > h->lit[3] ? h->lit[0] : h->lit[3]; if (h->lit[1] >= lo + T && h->lit[2] >= lo + T) { popAt = h->fr[2]; w = 2; InterlockedIncrement(tag < 1000 ? &c_popPop2 : &c_popOther); } }
    if (popAt < 0) return;
    const int* pb = h->bb[w];   // the pop frame's lit box (sheet pixels)
    if (g_popLines > 0 && InterlockedDecrement(&g_popLines) >= 0)
        logf("MKR11 FLATMARK pop frame %ld (%d frame%s) owner %d: lit px %d%s <- before %d, after %d | lit box %d %d - %d %d", popAt, w, w > 1 ? "s" : "", tag, h->lit[w], w > 1 ? " +next" : "", h->lit[w + 1], h->lit[0], pb[0], pb[1], pb[2], pb[3]);
    if (g_popPics > 0 && tag < 1000) { InterlockedDecrement(&g_popPics); pop_pic(tag, popAt, w); }   // MKR11g
    const ULONGLONG now = GetTickCount64();
    if (g_popDumps > 0 && now - g_popLastDump > 2000) { g_popLastDump = now; InterlockedDecrement(&g_popDumps); pop_dump(popAt, tag, pb); }
}
int pop_tag_of(int b)
{
    for (auto& q : g_grp) if (q.tag >= 100 && q.seq == g_hudSeq && q.pt == b) return q.tag;
    return 1000 + b;   // marker index (no owner group this frame)
}
void pop_sample(ID3D11DeviceContext* c)
{
    if (!g_popOn || !g_hudTex || !g_dev) return;
    D3D11_TEXTURE2D_DESC hd{}; g_hudTex->GetDesc(&hd);
    if (hd.SampleDesc.Count != 1) return;
    if (g_popFmt != hd.Format) { for (auto& r : g_popSlot) for (auto& s : r) { if (s.st) s.st->Release(); s = PopSlot{}; } g_popFmt = hd.Format; }
    // 1) read back patches written >= kPopLag frames ago - DO_NOT_WAIT: a patch the GPU has not finished is retried next frame
    for (auto& r : g_popSlot) for (auto& S : r)
    {
        if (!S.busy || g_frame - S.frame < kPopLag) continue;
        D3D11_MAPPED_SUBRESOURCE mp{}; const HRESULT hr = c->Map(S.st, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mp);
        if (hr == DXGI_ERROR_WAS_STILL_DRAWING) continue;
        S.busy = false;
        if (FAILED(hr)) { InterlockedIncrement(&c_popUnread); continue; }
        int lit = 0, bx0 = 1 << 30, by0 = 1 << 30, bx1 = -1, by1 = -1;
        for (int y = 0; y < S.h; ++y)
        {
            const uint8_t* row = (const uint8_t*)mp.pData + (size_t)y * mp.RowPitch;
            for (int x = 0; x < S.w; ++x) if (row[x * 4 + 3] > 48) { ++lit; if (x < bx0) bx0 = x; if (x > bx1) bx1 = x; if (y < by0) by0 = y; if (y > by1) by1 = y; }
        }
        pop_keep(S.tag, S.frame, S.x0, S.y0, S.w, S.h, mp);   // MKR11g POPPIC
        c->Unmap(S.st, 0);
        const int bb[4] = { bx1 >= 0 ? S.x0 + bx0 : -1, bx1 >= 0 ? S.y0 + by0 : -1, bx1 >= 0 ? S.x0 + bx1 : -1, bx1 >= 0 ? S.y0 + by1 : -1 };
        pop_hist(S.tag, S.frame, lit, bb);
    }
    // 2) this finished frame: the sheet patch around every placed marker's drawn pieces (MKDRAWN, sheet clip units)
    PopSlot* row = g_popSlot[(unsigned)g_frame % kPopRing];
    const int nm = g_mkCN < kPopMk ? g_mkCN : kPopMk;
    for (int b = 0; b < kPopMk; ++b)
    {
        PopSlot& S = row[b];
        if (S.busy) { S.busy = false; InterlockedIncrement(&c_popUnread); }   // never read in time: dropped, counted
        static MkDrawn s_last[kPopMk] = {}; static LONG s_lastF[kPopMk] = {}; static int s_lastTag[kPopMk] = {};
        int tag = -1;
        if (b < nm && g_mkDrawn[b].n) { s_last[b] = g_mkDrawn[b]; s_lastF[b] = g_frame; tag = s_lastTag[b] = pop_tag_of(b); }
        else if (s_last[b].n && g_frame - s_lastF[b] <= 60) tag = s_lastTag[b];   // no piece routed this frame: keep the patch (history stays unbroken)
        else continue;
        const MkDrawn& D = s_last[b];
        const float mx = 0.07f, my = 0.07f;
        int x0 = (int)((D.x0 - mx + 1.0f) * 0.5f * hd.Width), x1 = (int)((D.x1 + mx + 1.0f) * 0.5f * hd.Width);
        int y0 = (int)((1.0f - (D.y1 + my)) * 0.5f * hd.Height), y1 = (int)((1.0f - (D.y0 - my)) * 0.5f * hd.Height);
        if (x1 - x0 > kPopW) { const int cx = (x0 + x1) / 2; x0 = cx - kPopW / 2; x1 = x0 + kPopW; }
        if (y1 - y0 > kPopH) { const int cy = (y0 + y1) / 2; y0 = cy - kPopH / 2; y1 = y0 + kPopH; }
        if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0; if (x1 > (int)hd.Width) x1 = (int)hd.Width; if (y1 > (int)hd.Height) y1 = (int)hd.Height;
        if (x1 - x0 < 4 || y1 - y0 < 4) continue;
        if (!S.st)
        {
            D3D11_TEXTURE2D_DESC sd{}; sd.Width = kPopW; sd.Height = kPopH; sd.MipLevels = 1; sd.ArraySize = 1; sd.Format = hd.Format; sd.SampleDesc = { 1, 0 };
            sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &S.st))) { S.st = nullptr; logf("MKR11 POPCNT: staging patch create failed (format %d) - off", (int)hd.Format); g_popOn = 0; return; }
        }
        const D3D11_BOX box{ (UINT)x0, (UINT)y0, 0, (UINT)x1, (UINT)y1, 1 };
        c->CopySubresourceRegion(S.st, 0, 0, 0, 0, g_hudTex, 0, &box);
        S.frame = g_frame; S.tag = tag; S.x0 = x0; S.y0 = y0; S.w = x1 - x0; S.h = y1 - y0; S.busy = true;
    }
}
void pop_report()
{
    static LONG l1 = 0, l2 = 0, ls = 0, lu = 0, li = 0, lp[6] = {}, lo = 0; const LONG po = c_popOther - lo; lo = c_popOther;
    const LONG p1 = c_popPop1 - l1, p2 = c_popPop2 - l2, s = c_popSamples - ls, u = c_popUnread - lu, in = c_popInst - li;
    l1 = c_popPop1; l2 = c_popPop2; ls = c_popSamples; lu = c_popUnread; li = c_popInst;
    LONG pd[6]; for (int i = 0; i < 6; ++i) { pd[i] = c_popPath[i] - lp[i]; lp[i] = c_popPath[i]; }
    char lt[300] = ""; int o = 0;
    for (auto& q : g_popLit) if (q[0]) { o += _snprintf_s(lt + o, sizeof lt - o, _TRUNCATE, " %ld:%ld", q[0], q[1]); q[0] = 0; }
    logf("  MKR11 FLATMARK/s %ld (1-frame %ld, 2-frame %ld) | patches read/s %ld, dropped %ld | lit px now (owner:px)%s | patches of unowned marker points %ld | HUD-sheet draws by fallback paths/s: wholeflat %ld gsfail %ld gscopy %ld copy %ld split %ld eyeskip %ld | instanced HUD-sheet draws/s %ld | popcnt %ld",
         p1 + p2, p1, p2, s, u, o ? lt : " none", po, pd[0], pd[1], pd[2], pd[3], pd[4], pd[5], in, g_popOn);
    static LONG f1 = 0, f2 = 0, f3 = 0, f4 = 0;
    logf("  MKR11 FILTEROWN %ld: scratch owned by a marker/s %ld, kept (same object)/s %ld | pastes routed by owner/s %ld, left out (no point)/s %ld", g_mkrFilterOwn, c_mkrFilterSet - f1, c_mkrFilterKeep - f2, c_mkrFilterPaste - f3, c_mkrFilterLeft - f4);
    f1 = c_mkrFilterSet; f2 = c_mkrFilterKeep; f3 = c_mkrFilterPaste; f4 = c_mkrFilterLeft;
    static LONG x1 = 0, x2 = 0, x3 = 0;
    static LONG x4 = 0, x5 = 0;
    logf("  MKR11 CXOWN %ld: complex-mesh draws/s %ld, with an owner/s %ld, none/s %ld (no list/s %ld) | CXMEM %ld: owners reused/s %ld", g_mkrCxOwn, c_mkrCxDraws - x1, c_mkrCxOwned - x2, c_mkrCxNone - x3, c_mkrCxNoList - x4, g_mkrCxMem, c_mkrCxMem - x5);
    x4 = c_mkrCxNoList; x5 = c_mkrCxMem;
    { static LONG xm = 0, xo = 0; logf("  MOVEGUARD %ld: reticles moved by the game, old point dropped/s %ld, left out (new point not in yet)/s %ld", g_mkrMoveGuard, c_mkrMoved - xm, c_mkrMovedOut - xo); xm = c_mkrMoved; xo = c_mkrMovedOut; }
    { static LONG xb = 0; logf("  CXBUNDLE %ld: grapple reticle layers read through their mesh bundle/s %ld", g_mkrCxBundle, c_mkrCxBundle - xb); xb = c_mkrCxBundle; }
    { static LONG xe = 0, xs = 0; static LONG xj = 0, xo = 0; logf("  INSTGROUP2 %ld (join %.3f) EXACT %ld (%.3f): markers placed by an exact piece/s %ld, of those moved off the kept point/s %ld | parts joined to their reticle/s %ld, left out with it/s %ld", g_mkrInstGroup, g_mkrJoinD, g_mkrExact, g_mkrExactD, c_mkrExact - xe, c_mkrExactSwitch - xs, c_mkrJoined - xj, c_mkrJoinOut - xo); xe = c_mkrExact; xs = c_mkrExactSwitch; xj = c_mkrJoined; xo = c_mkrJoinOut; }
    x1 = c_mkrCxDraws; x2 = c_mkrCxOwned; x3 = c_mkrCxNone;
}
void owner_note(bool marked, int id, const char* path)
{
    if (id < 0) { if (marked) ++g_ownMarkedNoHit; return; }
    for (int i = 0; i < g_pathN; ++i) if (!strcmp(g_paths[i].p, path)) { (marked ? g_paths[i].marked : g_paths[i].unmarked)++; if (!id) ++g_paths[i].id0; return; }
    if (g_pathN < 32) { OwnPath& q = g_paths[g_pathN++]; strcpy_s(q.p, path); q.marked = marked; q.unmarked = !marked; q.id0 = !id; }
}
void owner_report()
{
    { using WhyFn = int(*)(char*, int); static WhyFn p_why = nullptr; static bool t = false;
      if (!t) { t = true; if (HMODULE hm = MKR_AKVR_MODULE()) p_why = (WhyFn)GetProcAddress(hm, "akvr_mkr_why"); }
      char w[3000] = "(export missing)"; if (p_why) p_why(w, sizeof w); logf("MKR owner: AKVR marker parts: %s", w); }
    logf("MKR owner: %ld item searches, %ld found a marker tree node; marked draws with no hit %ld; %d paths (item offsets, hex):", g_ownSearch, g_ownFound, g_ownMarkedNoHit, g_pathN);
    for (int i = 0; i < g_pathN; ++i) logf("MKR owner path %s: marked draws %ld, unmarked draws %ld, of them on the part node itself %ld", g_paths[i].p, g_paths[i].marked, g_paths[i].unmarked, g_paths[i].id0);
    logf("MKR owner fixed path (item+28 > +10[k] > +38 > +20): marked draws with a marker instance %ld, without %ld | unmarked draws with a marker instance %ld, without %ld | no bundle %ld",
         g_fixMarkedHit, g_fixMarkedMiss, g_fixUnmarkedHit, g_fixUnmarkedMiss, g_fixNone);
    logf("MKR owner: cache nodes without a TreeNode: resolved via link +8 %ld, +10 %ld, +18 %ld, +28 %ld, +30 %ld, not resolved %ld", g_viaCnt[1], g_viaCnt[2], g_viaCnt[3], g_viaCnt[4], g_viaCnt[5], g_viaCnt[0]);
    memset((void*)g_viaCnt, 0, sizeof g_viaCnt);
    g_pathN = 0; g_ownSearch = g_ownFound = g_ownMarkedNoHit = 0; g_fixMarkedHit = g_fixMarkedMiss = g_fixUnmarkedHit = g_fixUnmarkedMiss = g_fixNone = 0;
}
// one HUD draw (game's immediate context, HUD phase): record it, re-rasterise it into a stencil slice for its drawn box
void stack_note(ID3D11DeviceContext* c, int mk)
{
    void* fr[30] = {}; const USHORT n = RtlCaptureStackBackTrace(2, 30, fr, nullptr);
    unsigned long long h = 1469598103934665603ull; int k = 0; uintptr_t ra[28] = {};
    for (USHORT i = 0; i < n && k < 28; ++i) { ra[k++] = (uintptr_t)fr[i]; h = (h ^ (uintptr_t)fr[i]) * 1099511628211ull; }
    const CbShadow& e = cb_slot(g_vsCb0); const bool marked = g_vsCb0 && e.b == g_vsCb0 && mk_tag_in(e.m, (int)(e.bytes / 4));
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr); const unsigned long long vh = sh_name(vs); if (vs) vs->Release();
    for (int i = 0; i < g_stackN; ++i) if (g_stacks[i].h == h) { ++g_stacks[i].n; if (marked) ++g_stacks[i].marked; return; }
    if (g_stackN < 24) { StackSig& s = g_stacks[g_stackN++]; s.h = h; s.n = 1; s.marked = marked ? 1 : 0; s.depth = k; memcpy(s.ra, ra, sizeof(ra)); s.vs = vh; }
}
void stack_report()
{
    logf("MKR stack: %d different call stacks of HUD-sheet draws (module+offset, newest first)", g_stackN);
    for (int i = 0; i < g_stackN; ++i)
    {
        char line[1800]; int o = _snprintf_s(line, sizeof(line), _TRUNCATE, "MKR stack %d: draws %ld marked %ld first vs %016llx |", i, g_stacks[i].n, g_stacks[i].marked, g_stacks[i].vs);
        for (int k = 0; k < g_stacks[i].depth && o > 0; ++k)
        {
            HMODULE m = nullptr; char nm[64] = "?";
            if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)g_stacks[i].ra[k], &m) && m)
            { char full[MAX_PATH]; GetModuleFileNameA(m, full, MAX_PATH); const char* b = strrchr(full, 0x5C); strncpy_s(nm, b ? b + 1 : full, _TRUNCATE); }
            o += _snprintf_s(line + o, sizeof(line) - o, _TRUNCATE, " %s+%llX", nm, (unsigned long long)(g_stacks[i].ra[k] - (uintptr_t)m));
        }
        logf("%s", line);
    }
    g_stackN = 0;
}
template <class F> void census_draw(ID3D11DeviceContext* c, int mk, F&& redraw)
{
    if (g_stack > 0 && c == g_gameCtx && !tl_inEyeRender && g_hudBound) { stack_note(c, mk); if (InterlockedDecrement(&g_stack) == 0) stack_report(); }
    if (!g_census || c != g_gameCtx || tl_inEyeRender || !g_hudBound || !g_recs) return;
    if (g_recN >= kSlices * 2) return;
    InterlockedIncrement(&c_draws);
    Rec& R = g_recs[g_recN++]; R.slice = -1; R.vx = R.vy = 0.0f; R.vw = R.vh = 1.0f;
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr);
    ID3D11PixelShader* ps = nullptr; c->PSGetShader(&ps, nullptr, nullptr);
    const unsigned long long vh = sh_name(vs), ph = sh_name(ps);
    bool one = vh == 0x9938094af96353c0ull, layOk = false; int lay[32] = {};
    if (vs && (vh >> 32) != 0x3b819a7eull) { if (!one && p_one) one = p_one(vs) != 0; if (!one && p_lay) layOk = p_lay(vs, lay) != 0; }
    if (vs) vs->Release(); if (ps) ps->Release();
    ID3D11RenderTargetView* rt = nullptr; c->OMGetRenderTargets(1, &rt, nullptr);
    UINT rw = 0, rh = 0;
    if (rt) { ID3D11Resource* r = nullptr; rt->GetResource(&r); ID3D11Texture2D* t = nullptr; if (r) { r->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t); r->Release(); }
              if (t) { D3D11_TEXTURE2D_DESC d{}; t->GetDesc(&d); rw = d.Width; rh = d.Height; t->Release(); } }
    const char* rk = !rt ? "none" : rt == g_hudRTV ? "sheet" : rt == g_mkRTV ? "mksheet" : (rw == g_hw && rh == g_hh) ? "sheetsize" : "other";
    if (rt) rt->Release();
    const bool onSheet = rw == g_hw && rh == g_hh && g_hw;
    const CbShadow& e = cb_slot(g_vsCb0); const bool cbOk = g_vsCb0 && e.b == g_vsCb0;
    const float* m = e.m; const int nf = cbOk ? (int)(e.bytes / 4) : 0;
    const bool marked = cbOk && mk_tag_in(m, nf);
    int o = _snprintf_s(R.row, sizeof(R.row), _TRUNCATE, "D,%ld,%d,%s,%ux%u,%016llx,%016llx,%s,%d,%d,", g_frame, g_recN - 1, rk, rw, rh, vh, ph,
                        one ? "one" : layOk ? "batch" : "unknown", (int)marked, mk);
    // pieces: t x y | 2x2 | z column | z owner id (0 none, -1 unknown value) | piece mark
    int np = 0; char pb[1500] = ""; int po = 0;
    auto piece = [&](const float* X, const float* Y, int pmark) {
        const int zid = match_z(X[2], Y[2]);
        if (zid != 0) InterlockedIncrement(&c_zseen); if (zid > 0) InterlockedIncrement(&c_zmatch); if (zid < 0) InterlockedIncrement(&c_zother);
        if (po < (int)sizeof(pb) - 120)
            po += _snprintf_s(pb + po, sizeof(pb) - po, _TRUNCATE, "%s%.4f;%.4f;%.5f;%.5f;%.5f;%.5f;%.6g;%.6g;%d;%d", np ? "|" : "", X[3], Y[3], X[0], X[1], Y[0], Y[1], X[2], Y[2], zid, pmark);
        ++np; InterlockedIncrement(&c_pieces); };
    if (cbOk && one && e.bytes >= 128)
        piece(m + 24, m + 28, (int)(mk_tag_in(m, 24) || mk_tag_in(m + 32, nf - 32)));
    else if (cbOk && layOk)
    {
        D3D11_BUFFER_DESC ad{}; g_vsCb0->GetDesc(&ad);
        const int rowX = lay[0], rowY = lay[1], st = lay[2], rowW = lay[5], npr = lay[6];
        const int lim0 = (int)(ad.ByteWidth / 16) < lay[3] ? (int)(ad.ByteWidth / 16) : lay[3];
        const int lim = lim0 < nf / 4 ? lim0 : nf / 4;
        for (int k = 0; k < 64 && st > 0; ++k)
        {
            bool inside = rowX + k * st < lim && rowY + k * st < lim && (rowW < 0 || rowW + k * st < lim);
            if (!inside) break;
            const float* X = m + (rowX + k * st) * 4; const float* Y = m + (rowY + k * st) * 4;
            if (!X[0] && !X[1] && !X[3] && !Y[0] && !Y[1] && !Y[3]) continue;
            int pm = 0;
            for (int q = 0; q < npr && q < 12; ++q) { const int r0 = lay[7 + q] + k * lay[19 + q]; if (r0 == rowX + k * st || r0 == rowY + k * st || r0 < 0 || r0 >= lim) continue; if (mk_tag_in(m + r0 * 4, 4)) pm = 1; }
            piece(X, Y, pm);
        }
    }
    o += _snprintf_s(R.row + o, sizeof(R.row) - o, _TRUNCATE, "%d,%s", np, pb);
    if (tl_outN > 0) o += _snprintf_s(R.row + o, sizeof(R.row) - o, _TRUNCATE, ",P:%s", tl_out);   // MKR7: per piece owner(c = cache walk) + outcome E<point> F X M S
    R.own[0] = 0;
    if (g_owner > 0)
    {
        char path[64]; const int id = owner_of(tl_item, path);
        if (id > -2) owner_note(marked, id, path);
        char fx[300]; int fid = -1; const int fn = own_fixed(tl_item, fx, sizeof fx, &fid, marked);
        if (fn >= 0) { if (marked) { if (fid > 0) ++g_fixMarkedHit; else ++g_fixMarkedMiss; } else { if (fid > 0) ++g_fixUnmarkedHit; else ++g_fixUnmarkedMiss; } }
        else ++g_fixNone;
        _snprintf_s(R.own, sizeof(R.own), _TRUNCATE, "O,%ld,%d,%d,%p,%d,%s,%d,%s", g_frame, g_recN - 1, tl_bkind, tl_item, id, path, (int)marked, fn >= 0 ? fx : "nobundle");
    }
    // drawn box: the same draw, alone, into a 1/16-size stencil slice (no colour target; the game's shaders, raster state and blend)
    if (onSheet && !g_recLite && g_slice < kSlices && o_ClrDSV && o_OMSetRT && o_RSVP && o_RSSc && ensure_targets())
    {
        if (!g_cleared) { for (int i = 0; i < kSlices; ++i) o_ClrDSV(c, g_dsv[i], D3D11_CLEAR_STENCIL | D3D11_CLEAR_DEPTH, 1.0f, 0); g_cleared = true; }
        ID3D11RenderTargetView* rtv[8] = {}; ID3D11DepthStencilView* dsv = nullptr; c->OMGetRenderTargets(8, rtv, &dsv);
        UINT nvp = 4; D3D11_VIEWPORT vp[4] = {}; c->RSGetViewports(&nvp, vp);
        UINT nsc = 4; D3D11_RECT sc[4] = {}; c->RSGetScissorRects(&nsc, sc);
        ID3D11DepthStencilState* dss = nullptr; UINT ref = 0; c->OMGetDepthStencilState(&dss, &ref);
        UINT nrt = 0; for (UINT i = 0; i < 8; ++i) if (rtv[i]) nrt = i + 1;
        if (nvp >= 1)
        {
            D3D11_VIEWPORT v = vp[0]; v.TopLeftX /= kDiv; v.TopLeftY /= kDiv; v.Width /= kDiv; v.Height /= kDiv;
            R.vx = vp[0].TopLeftX; R.vy = vp[0].TopLeftY; R.vw = vp[0].Width; R.vh = vp[0].Height;
            D3D11_RECT s2[4]; for (UINT i = 0; i < nsc && i < 4; ++i) { s2[i].left = sc[i].left / kDiv; s2[i].top = sc[i].top / kDiv; s2[i].right = (sc[i].right + kDiv - 1) / kDiv; s2[i].bottom = (sc[i].bottom + kDiv - 1) / kDiv; }
            o_RSVP(c, 1, &v); if (nsc) o_RSSc(c, nsc, s2);
            o_OMSetRT(c, 0, nullptr, g_dsv[g_slice]);
            c->OMSetDepthStencilState(g_dss, 1);
            redraw();
            c->OMSetDepthStencilState(dss, ref);
            o_OMSetRT(c, nrt, rtv, dsv);
            o_RSVP(c, nvp, vp); if (nsc) o_RSSc(c, nsc, sc);
            R.slice = g_slice++;
        }
        for (auto* p : rtv) if (p) p->Release(); if (dsv) dsv->Release(); if (dss) dss->Release();
    }
}
void open_csv()
{
    wchar_t dir[MAX_PATH]; wcscpy_s(dir, g_dir); wcscat_s(dir, L"mkr"); CreateDirectoryW(dir, nullptr);
    SYSTEMTIME t; GetLocalTime(&t);
    wchar_t p[MAX_PATH]; swprintf_s(p, L"%s\\census_%02d%02d%02d.csv", dir, t.wHour, t.wMinute, t.wSecond);
    g_csv = _wfopen(p, L"w"); WideCharToMultiByte(CP_UTF8, 0, p, -1, g_csvName, MAX_PATH, nullptr, nullptr);
    if (g_csv) fprintf(g_csv, "# MKR census (akvr_native NOTES TEST PLAN MKR-0). D rows: D,frame,draw,target,size,vs,ps,kind,cbmark,olddecision,box_x0,box_y0,box_x1,box_y1,pieces,"
                              "piece list (tx;ty;a;b;c;d;zx;zy;zowner;pmark | ...). F rows: frame header (hud seq, projected points W/R, AKVR instances).\n");
}
void close_census(const char* why)
{
    if (g_csv) { fclose(g_csv); g_csv = nullptr; }
    logf("MKR census %s: %ld HUD frames, %ld draws -> %s", why, g_censusFramesTotal, g_censusDrawsTotal, g_csvName);
    release_targets();
    if (g_recs) { delete[] g_recs; g_recs = nullptr; }
    g_recN = 0; g_slice = 0;
}
// at the HUD sheet clear (start of a HUD frame): the previous frame is complete - read the drawn boxes back, write its rows,
// and fetch this frame's instance table
void frame_boundary(ID3D11DeviceContext* c)
{
    link();
    if (g_recs && g_csv)
    {
        // drawn boxes
        float box[kSlices][4]; bool have[kSlices] = {};
        if (g_slice > 0 && g_st && g_stage)
        {
            c->CopyResource(g_stage, g_st);
            for (int s = 0; s < g_slice; ++s)
            {
                D3D11_MAPPED_SUBRESOURCE mp{};
                if (FAILED(c->Map(g_stage, D3D11CalcSubresource(0, s, 1), D3D11_MAP_READ, 0, &mp))) continue;
                int x0 = 1 << 30, y0 = 1 << 30, x1 = -1, y1 = -1;
                for (UINT y = 0; y < g_sh; ++y)
                {
                    const uint32_t* row = (const uint32_t*)((const uint8_t*)mp.pData + (size_t)y * mp.RowPitch);
                    for (UINT x = 0; x < g_sw; ++x) if (row[x] >> 24) { if ((int)x < x0) x0 = x; if ((int)x > x1) x1 = x; if ((int)y < y0) y0 = y; if ((int)y > y1) y1 = y; }
                }
                c->Unmap(g_stage, D3D11CalcSubresource(0, s, 1));
                if (x1 >= 0) { have[s] = true; box[s][0] = (float)x0 * kDiv; box[s][1] = (float)y0 * kDiv; box[s][2] = (float)(x1 + 1) * kDiv; box[s][3] = (float)(y1 + 1) * kDiv; }
            }
            for (int s = 0; s < g_slice; ++s) o_ClrDSV(c, g_dsv[s], D3D11_CLEAR_STENCIL | D3D11_CLEAR_DEPTH, 1.0f, 0);
        }
        // frame header: projected points of the game frames in the buffers + the instance table used for z matching
        char fh[4000]; int fo = _snprintf_s(fh, sizeof(fh), _TRUNCATE, "F,%ld,%ld,proj", g_frame, g_hudSeq);
        AcquireSRWLockShared(&g_mcLock);
        for (int b = 0; b < 2; ++b) { fo += _snprintf_s(fh + fo, sizeof(fh) - fo, _TRUNCATE, ",[%llu]", g_mcStampBuf[b]); for (int i = 0; i < g_mcN[b] && fo > 0; ++i) { const McPt& q = g_mcPts[b][i]; fo += _snprintf_s(fh + fo, sizeof(fh) - fo, _TRUNCATE, ";%.0f %.0f %.0f %.4f %.4f", q.w[0], q.w[1], q.w[2], q.r[0], q.r[1]); } }
        ReleaseSRWLockShared(&g_mcLock);
        fo += _snprintf_s(fh + fo, sizeof(fh) - fo, _TRUNCATE, ",inst");
        for (int i = 0; i < g_instN && fo > 0; ++i)
        {
            const MkrInstOut& q = g_inst[i];
            fo += _snprintf_s(fh + fo, sizeof(fh) - fo, _TRUNCATE, ";%d %s %llx list%d kids%d marks%d shown%d 3d%d a %.4f %.4f z %.6g %.6g m %.5f %.5f %.5f %.5f",
                              q.id, q.key, (unsigned long long)q.node, q.list, q.kids, q.marks, q.shown, q.is3d, q.anchor[0], q.anchor[1], q.zexp[0], q.zexp[1], q.m2[0], q.m2[1], q.m2[2], q.m2[3]);
        }
        fprintf(g_csv, "%s\n", fh);
        for (int i = 0; i < g_recN; ++i)
        {
            const Rec& R = g_recs[i];
            // the draw's row: insert the drawn box (viewport NDC, like the cb rows) after the decision column
            const char* cut = R.row; int commas = 0; while (*cut && commas < 10) { if (*cut == ',') ++commas; ++cut; }
            char bx[96] = ",,,,";
            if (R.slice >= 0 && have[R.slice] && R.vw > 0 && R.vh > 0)
            {
                const float* b = box[R.slice];
                _snprintf_s(bx, sizeof(bx), _TRUNCATE, "%.4f,%.4f,%.4f,%.4f,", (b[0] - R.vx) / R.vw * 2.0f - 1.0f, 1.0f - (b[1] - R.vy) / R.vh * 2.0f, (b[2] - R.vx) / R.vw * 2.0f - 1.0f, 1.0f - (b[3] - R.vy) / R.vh * 2.0f);
                InterlockedIncrement(&c_boxes);
            }
            else if (R.slice >= 0) strcpy_s(bx, "empty,,,,");
            fprintf(g_csv, "%.*s%s%s\n", (int)(cut - R.row), R.row, bx, cut);
            if (R.own[0]) fprintf(g_csv, "%s\n", R.own);
        }
        ++g_censusFramesTotal; g_censusDrawsTotal += g_recN; InterlockedIncrement(&c_frames);
        g_recN = 0; g_slice = 0;
        if (g_owner > 0 && InterlockedDecrement(&g_owner) == 0) owner_report();
        if (InterlockedDecrement(&g_census) <= 0) { InterlockedExchange(&g_census, 0); close_census("done"); if (g_owner) { InterlockedExchange(&g_owner, 0); owner_report(); } }
    }
    else if (g_census > 0 && !g_recs)
    {   // armed: start recording with this frame
        g_recs = new (std::nothrow) Rec[kSlices * 2];
        if (g_recs) { open_csv(); g_censusFramesTotal = 0; g_censusDrawsTotal = 0; if (p_set) p_set(0, 1); logf("MKR census: recording %ld HUD frames -> %s", g_census, g_csvName); }
        else { logf("MKR census: out of memory"); InterlockedExchange(&g_census, 0); }
    }
    if (g_recEnd && GetTickCount64() >= g_recEnd)
    {   // MKRREC: the segment is over - the census stops after the next frame (closes the file + the owner report)
        g_recEnd = 0; if (g_census > 1) InterlockedExchange(&g_census, 1);
        logf("MKR rec: segment over (%ld HUD frames so far) -> %s", g_censusFramesTotal, g_csvName);
    }
    if (!g_census && !g_recs && g_recLite) g_recLite = false;
    if (g_mkrRoute) flick_frame();   // MKRFLICK
    ++g_frame;
    g_instN = (p_inst && g_hw) ? p_inst(g_inst, 48, (int)g_hw, (int)g_hh) : 0;
    { static bool s_treeOn = false; if (g_mkrRoute && !s_treeOn && p_set) { p_set(0, 1); s_treeOn = true; logf("MKR: route %ld on at start (tree on), wide %.2f, mkoffview %ld", g_mkrRoute, g_mkrWide, g_mkOffView); } }   // defaults on (JJ)
    if (g_owner > 0 || g_mkrRoute) fetch_targets();
    if (!g_hw && g_hudTex) { D3D11_TEXTURE2D_DESC hd{}; g_hudTex->GetDesc(&hd); g_hw = hd.Width; g_hh = hd.Height; }
    // once a second while any probe runs
    static ULONGLONG s_last = 0; const ULONGLONG now = GetTickCount64();
    if (now - s_last >= 1000)
    {
        s_last = now;
        static LONG l[9] = {}; const LONG v[9] = { c_draws, c_pieces, c_zseen, c_zmatch, c_zother, c_boxes, c_frames, c_proj, c_gfx };
        LONG d[9]; for (int i = 0; i < 9; ++i) { d[i] = v[i] - l[i]; l[i] = v[i]; }
        long st[7] = {}; const int ns = p_stat ? p_stat(st, 7) : 0;
        if (g_mkrRoute) flick_report();   // MKRFLICK + CACHEUP
        if (g_popOn) pop_report();   // MKR11 POPCNT
        if (g_mkrRoute)
        {
            static LONG r[7] = {}; const LONG rv[7] = { c_mkrOwnPlaced, c_mkrOwnLeft, c_mkrOwnFlat, c_mkrUnownedTag, c_mkrOwnUntag, c_mkrNoBundle, c_mkrMismatch };
            LONG rd[7]; for (int i = 0; i < 7; ++i) { rd[i] = rv[i] - r[i]; r[i] = rv[i]; }
            logf("  MKR route %ld (unkmark %ld: unknown-owner marked pieces with a marker/s %ld, none near/s %ld | overflow %ld: draws after a full batch/s %ld | newout %ld: reappearing markers left out one frame/s %ld, of whole draws by the guard/s %ld, mixed draws not guarded/s %ld): marker pieces with their marker/s %ld, left out (no point, held) %ld, on the room HUD (no point) %ld | colour-marked but not a marker (kept on the room HUD) %ld, markers the colour mark missed %ld | no bundle %ld, piece count mismatch %ld (kept as one marker %ld) | owned but not a world marker %ld | owner nodes %d",
                 g_mkrRoute, g_mkrUnkMark, [] { static LONG l = 0; const LONG d = c_mkrUnkMarkIn - l; l = c_mkrUnkMarkIn; return d; }(), [] { static LONG l = 0; const LONG d = c_mkrUnkMarkFar - l; l = c_mkrUnkMarkFar; return d; }(), g_mkrOverflow, [] { static LONG l = 0; const LONG d = c_mkrOverflow - l; l = c_mkrOverflow; return d; }(), g_mkrNewOut, [] { static LONG l = 0; const LONG d = c_mkrNewOut - l; l = c_mkrNewOut; return d; }(), [] { static LONG l = 0; const LONG d = c_mkrGuardOut - l; l = c_mkrGuardOut; return d; }(), [] { static LONG l = 0; const LONG d = c_mkrGuardMixed - l; l = c_mkrGuardMixed; return d; }(), rd[0], rd[1], rd[2], rd[3], rd[4], rd[5], rd[6], [] { static LONG l = 0; const LONG d = c_mkrSameKept - l; l = c_mkrSameKept; return d; }(), [] { static LONG l = 0; const LONG d = c_mkrNotMarkInst - l; l = c_mkrNotMarkInst; return d; }(), g_tnN);
        }
        if (g_census || g_projseq || d[0] || d[7] || d[8] || (ns && st[6]))
            logf("  MKR probes: census frames/s %ld draws/s %ld pieces/s %ld drawn boxes/s %ld | z mark seen/s %ld matched to an instance %ld unknown value %ld | instances %d (AKVR: z sets %ld kept %ld cleared %ld 3d skipped %ld, marked nodes %ld) | Project calls/s %ld, GFx calls logged/s %ld",
                 d[6], d[0], d[1], d[5], d[2], d[3], d[4], g_instN, ns ? st[0] : -1, ns ? st[1] : -1, ns ? st[2] : -1, ns ? st[3] : -1, ns ? st[6] : -1, d[7], d[8]);
    }
}
}   // namespace mkr
void mkr_frame_boundary(ID3D11DeviceContext* c) { mkr::frame_boundary(c); }
void mkr_pop_note(ID3D11DeviceContext* c, int mk, int api, unsigned cnt) { mkr::pop_note(c, mk, api, cnt); }   // MKR11 POPCNT
void mkr_pop_sample(ID3D11DeviceContext* c) { mkr::pop_sample(c); }
int mkr_owner_pieces(int* own, int max)
{
    if (!mkr::tl_item && mkr::tl_layer) return mkr::owner_layer(mkr::tl_layer, own, max);   // MKR11 CXOWN
    if (!mkr::tl_item) { InterlockedIncrement(&c_mkrNoBundle); return -1; }
    int n = mkr::owner_pieces(mkr::tl_item, own, max);
    if (n < 0) InterlockedIncrement(&c_mkrNoBundle);
    if (n > 0 && tl_mkrBase > 0 && g_mkrOverflow)
    {   // MKR9 OVERFLOW 2026-12-10 (JJ headset: a diamond "duplicating ... popping on for one frame"; census_213404 frame 17320: a bundle
        // of 25 entries drawn as a FULL 24-slot batch + 1 single draw; the single draw took entry 0's owner (99 = not a world marker)
        // instead of entry 24's -> that diamond piece flat while its siblings were in 3D): later draws of the same bundle start at
        // the entries the earlier full batches used
        const int b = tl_mkrBase < n ? tl_mkrBase : n;
        for (int k = b; k < n && k < max; ++k) own[k - b] = own[k];
        for (int k = b; k < n && k < 64; ++k) { tl_mkrOwn[k - b] = tl_mkrOwn[k]; tl_mkrHow[k - b] = tl_mkrHow[k]; }
        n -= b; tl_mkrN = n < 64 ? n : 64; InterlockedIncrement(&c_mkrOverflow);
    }
    return n;
}
volatile LONG g_mkrNewFrames = 6;   // MKR8b (mkr newframes n): run mkr8b - the box needed 2 frames after reappearing to get its point back
void mkr_seen(mkr::GroupPt* g)
{   // the marker is drawn this HUD frame; drawn after a gap = reappearing (it waits for its point, see mkr_waiting)
    if (g->vseq == g_hudSeq) return;
    g->pvseq = g->vseq; g->vseq = g_hudSeq;
    if (g->pvseq != g_hudSeq - 1) g->appear = g_hudSeq;
}
bool mkr_waiting(const mkr::GroupPt& g)
{   // reappeared, not placed since, for at most g_mkrNewFrames HUD frames: left out (never flat); later = the old no-point rule
    return g.vseq == g_hudSeq && g.pseqPlaced < g.appear && g_hudSeq - g.appear < g_mkrNewFrames;
}
int mkr_group_point_k(int tag, float px, float py, float& d2);
// INSTGROUP2 2026-12-12 (inst1 run, steerrec_233123: instance 2 held FOUR distance markers 201-204, 0.18-0.85 apart on the sheet, each on
// its own point; INSTGROUP put them all on 201's point = JJ's primary distance marker sliding + shrinking): a child of an instance shares
// the instance's point only when the instance was placed by an EXACT piece (the reticle ring, < 0.002 from its point in 2952/2952
// frames) and the child's first piece is within g_mkrJoinD of that point (reticle arms 0.031, RB 0.040; 26712/26712 < 0.06). A child that
// joined in the last 30 HUD frames is left out while the instance has no point (RB "between"). Every other child: its own point, as before.
struct MkrJoin { int tag; LONG seq; int mode; LONG lastJoin; };   // mode 1 joined, 0 own, 2 joined lately + instance without point
MkrJoin g_join[64] = {};
MkrJoin* mkr_join_of(int tag)
{
    MkrJoin* fr = nullptr;
    for (auto& j : g_join) { if (j.tag == tag) return &j; if (!fr || j.seq < fr->seq) fr = &j; }
    fr->tag = tag; fr->seq = -1; fr->mode = 0; fr->lastJoin = -99; return fr;
}
bool mkr_join_child(int tag) { return g_mkrInstGroup && tag > 100 && tag < 6400 && (tag % 100); }
int mkr_join_key(int tag)
{   // the group a piece uses this frame: its instance when joined (or joined lately), else its own tag
    if (!mkr_join_child(tag)) return tag;
    for (auto& j : g_join) if (j.tag == tag) return (j.seq == g_hudSeq && j.mode) ? (tag / 100) * 100 : tag;
    return tag;
}
int mkr_group_point(int tag, float px, float py, float& d2)
{
    if (mkr_inst_flat(tag)) { g_gpWhy = 'F'; return -1; }   // PINFLAT: this reticle stays flat this frame
    if (!mkr_join_child(tag)) return mkr_group_point_k(tag, px, py, d2);
    const int ik = (tag / 100) * 100;
    MkrJoin* j = mkr_join_of(tag);
    if (j->seq != g_hudSeq)
    {   // first piece of this child this HUD frame: joined or its own
        j->seq = g_hudSeq;
        float di = 0.0f; const int ip = mkr_group_point_k(ik, px, py, di);
        char how = 'X'; for (auto& q : mkr::g_grp) if (q.tag == ik) { how = q.how; break; }
        int nearI = -1; { float nb = 1e30f; for (int i = 0; i < g_mkCN; ++i) { const float dx = px - g_mkC[i][0], dy = py - g_mkC[i][1]; if (dx * dx + dy * dy < nb) { nb = dx * dx + dy * dy; nearI = i; } } }
        if (ip >= 0) j->mode = (how == 'E' && di < g_mkrJoinD * g_mkrJoinD && nearI == ip) ? 1 : 0;   // and the instance's point is this child's nearest
        else j->mode = j->lastJoin >= g_hudSeq - 30 ? 2 : 0;
        // JOINOUT 2026-12-12 (inst2 steerrec_233631 4285-4306: the ring's point missing from the list, the instance took a point by the
        // old keep / nearest rule ('K' / 'N', 0.33-0.35 away) and the parts fell back to their own keep = split): a reticle part that was
        // on an exact point lately is left out with the whole reticle when the instance has no EXACT point this frame
        if (ip >= 0 && g_mkrJoinOut && how != 'E' && j->lastJoin >= g_hudSeq - 30) j->mode = 2;
        if (j->mode == 1) { j->lastJoin = g_hudSeq; InterlockedIncrement(&c_mkrJoined); }
        if (j->mode == 2) InterlockedIncrement(&c_mkrJoinOut);
    }
    if (j->mode == 1) { const int r = mkr_group_point_k(ik, px, py, d2); g_gpWhy = 'I'; return r; }
    if (j->mode == 2) { g_gpWhy = 'J'; return -1; }
    return mkr_group_point_k(tag, px, py, d2);
}
int mkr_group_point_k(int tag, float px, float py, float& d2)
{
    mkr::GroupPt* g = nullptr; mkr::GroupPt* freeG = nullptr;
    for (auto& q : mkr::g_grp) { if (q.tag == tag) { g = &q; break; } if (!freeG || q.placed < freeG->placed) freeG = &q; }
    if (!g) { g = freeG; g->tag = tag; g->seq = -1; g->pseq = -9; g->vseq = -9; g->pvseq = -9; g->appear = -9; g->pseqPlaced = -99; g->pt = -1; g->placed = 0; g->wseq = 0; }
    mkr_seen(g);   // MKR8: drawn this HUD frame (any route)
    if (g->seq != g_hudSeq)
    {   // first piece of this marker in this HUD frame picks its point
        const LONG prevSeq = g->seq;
        g->pseq = g->seq; g->seq = g_hudSeq; g->pt = -1; float best = g_mkrOwnReach * g_mkrOwnReach;
        bool moved = false;
        g_gpWhy = 'N'; g_gpLostD = -1.0f; g_gpLostW = -1.0f;
        g->lx = px; g->ly = py;   // MKPIN2
        int ex = -1;
        if (g_mkrExact)
        {   // EXACT: the game drew this piece on a point's own spot = that point, whatever was kept before
            float eb = g_mkrExactD * g_mkrExactD;
            for (int i = 0; i < g_mkCN; ++i) { const float dx = px - g_mkC[i][0], dy = py - g_mkC[i][1]; if (dx * dx + dy * dy < eb) { eb = dx * dx + dy * dy; ex = i; } }
        }
        if (ex >= 0)
        {
            g->pt = ex; g_gpWhy = 'E'; InterlockedIncrement(&c_mkrExact);
            if (g->wseq && g_hudSeq - g->wseq <= 30 && g_mkWv[ex])
            { const float a = g_mkW[ex][0] - g->W[0], b2 = g_mkW[ex][1] - g->W[1], c2 = g_mkW[ex][2] - g->W[2]; if (a * a + b2 * b2 + c2 * c2 >= 150.0f * 150.0f) InterlockedIncrement(&c_mkrExactSwitch); }
        }
        else if (g_mkrBind && g->wseq && g_hudSeq - g->wseq <= 30)
        {   // MKR7 BIND (handoff 3b: the first piece picked the NEAREST point every frame - two markers close on screen, or a text piece
            // drawn before its box, swapped markers = "a different location, a different angle"): keep the same world point
            int keep = -1; float bw = 1e30f;
            for (int i = 0; i < g_mkCN; ++i) if (g_mkWv[i])
            { const float a = g_mkW[i][0] - g->W[0], b2 = g_mkW[i][1] - g->W[1], c2 = g_mkW[i][2] - g->W[2]; const float d = a * a + b2 * b2 + c2 * c2; if (d < bw) { bw = d; keep = i; } }
            if (keep >= 0 && bw < 150.0f * 150.0f) { const float dx = px - g_mkC[keep][0], dy = py - g_mkC[keep][1]; g_gpLostD = sqrtf(dx * dx + dy * dy); if (dx * dx + dy * dy < best) { g->pt = keep; InterlockedIncrement(&c_mkrBindKept); g_gpWhy = 'K'; } }
            g_gpLostW = keep >= 0 ? sqrtf(bw) : -1.0f;
            if (g->pt >= 0 && g_mkrMoveGuard && g->dseq >= g_hudSeq - 1 && g->dseq < g_hudSeq && g_gpLostD > g->dLast + g_mkrMoveJump)
            {   // MOVEGUARD 2026-12-12 (steerrec_230746 seq 6215-6216 / 6222-6223: the game MOVED the selected reticle (+ RB) to another grapple
                // point - its first piece jumped from 0.032 to 0.177 off the kept point, the new point still held back by MKCONT - and BIND kept
                // it on the old point (in reach 0.35) = JJ's "circular part of the reticle breaks off" for 2 frames): a first piece that jumps
                // away from its kept point drops that point; it takes a point at its usual distance, else it is left out this frame
                g->pt = -1; moved = true; g_gpWhy = 'M'; InterlockedIncrement(&c_mkrMoved);
            }
            if (g->pt < 0 && !moved) g_gpWhy = 'L';
            if (g->pt < 0 && !moved) { InterlockedIncrement(&c_mkrBindLost); if (g_mkrBind == 2) { InterlockedIncrement(&c_mkrBindHeld); return -1; } }
        }
        (void)prevSeq;
        // BIND 2 (2026-12-12, JJ: shown reticles "bounce in the direction of" one that appears / moves / goes; his log this session:
        // owners whose world point was missing this frame up to 48/s, re-tied to the NEAREST other point up to 14/s - the whole
        // reticle drawn for a frame on another point's card = a jump toward it): an owner that had a point in the last 30 HUD frames
        // never takes another one; with its own point missing it is left out this frame (mkr_leave_out), not moved.
        if (moved) { const float r = g->dLast + g_mkrMoveJump; best = r * r; }   // MOVEGUARD: only a point at the usual distance
        if (g->pt < 0) { for (int i = 0; i < g_mkCN; ++i) { const float dx = px - g_mkC[i][0], dy = py - g_mkC[i][1]; if (dx * dx + dy * dy < best) { best = dx * dx + dy * dy; g->pt = i; } } if (g->pt >= 0) { InterlockedIncrement(&c_mkrBindNew); if (g_gpWhy == 'L') g_gpWhy = 'R'; } else if (g_gpWhy != 'L') g_gpWhy = 'X'; }
        if (g->pt >= 0) { g->placed = GetTickCount64(); g->pseqPlaced = g_hudSeq; if (g_mkWv[g->pt]) { memcpy(g->W, g_mkW[g->pt], sizeof g->W); g->wseq = g_hudSeq; } }
        if (g->pt >= 0) { const float dx = px - g_mkC[g->pt][0], dy = py - g_mkC[g->pt][1]; g->dLast = sqrtf(dx * dx + dy * dy); g->dseq = g_hudSeq; }
        else if (moved) { InterlockedIncrement(&c_mkrMovedOut); g->dseq = g_hudSeq; }   // MOVEGUARD: keep refusing the old point next frame too (dLast unchanged)
        g->how = g->pt >= 0 ? g_gpWhy : 'X';   // INSTGROUP2: how this marker's point was decided this frame
    }
    else g_gpWhy = 'S';
    if (g->pt < 0 || g->pt >= g_mkCN) return -1;
    const float dx = px - g_mkC[g->pt][0], dy = py - g_mkC[g->pt][1]; d2 = dx * dx + dy * dy;
    return g->pt;
}
volatile LONG c_pinNoGroup = 0, c_pinNoEdge = 0, c_pinTaken = 0, c_pinDir = 0; float g_pinDot = 0.94f, g_pinEdge = 0.6f; LONG g_pinLog = 0;
int mkr_group_cur_k(int tag);
int mkr_group_cur(int tag) { return mkr_inst_flat(tag) ? -1 : mkr_group_cur_k(mkr_join_key(tag)); }
int mkr_group_cur_k(int tag)
{
    for (auto& q : mkr::g_grp) if (q.tag == tag) return (q.seq == g_hudSeq && q.pt >= 0 && q.pt < g_mkCN) ? q.pt : -1;
    return -1;
}
void mkr_edge_reset() { for (auto& q : mkr::g_grp) q.claimed = false; }
bool mkr_group_edge(float ex, float ey, const float* xf, float sx, float sy, float* outSheet)
{   // MKPIN2 2026-12-10 (AKVR's on-target points: 2 for 3 edge diamonds, off target): the owner groups know where the game drew each
    // marker last HUD frame - an off-view point takes the unclaimed group at the sheet edge whose direction (layout) is closest to it
    const float el = sqrtf(ex * ex + ey * ey); if (el < 1e-6f) return false;
    mkr::GroupPt* best = nullptr; float bdot = g_pinDot; int nRecent = 0, nEdge = 0, nFree = 0; float topDot = -2.0f;
    for (auto& q : mkr::g_grp)
    {
        if (q.tag < 100 || q.seq < g_hudSeq - 3 || q.seq > g_hudSeq) continue;
        ++nRecent;
        const float big = fabsf(q.lx) > fabsf(q.ly) ? fabsf(q.lx) : fabsf(q.ly); if (big < g_pinEdge) continue;   // drawn near the sheet edge
        ++nEdge; if (q.claimed) continue; ++nFree;
        const float Lx = q.lx * sx + xf[2], Ly = q.ly * sy + xf[3], ll = sqrtf(Lx * Lx + Ly * Ly); if (ll < 1e-6f) continue;
        const float dot = (Lx * ex + Ly * ey) / (ll * el);
        if (dot > topDot) topDot = dot;
        if (dot > bdot) { bdot = dot; best = &q; }
    }
    if (!best)
    {   // MKPIN2 why: no marker group drawn lately / none at the edge / all taken / the nearest direction too far off
        InterlockedIncrement(!nRecent ? &c_pinNoGroup : !nEdge ? &c_pinNoEdge : !nFree ? &c_pinTaken : &c_pinDir);
        if (g_pinLog > 0) { --g_pinLog; logf("MKPIN2 miss: edge point %.3f %.3f | groups lately %d, at the edge %d, free %d, best direction cos %.3f (need %.3f)", ex, ey, nRecent, nEdge, nFree, topDot, g_pinDot); }
        return false;
    }
    best->claimed = true; outSheet[0] = best->lx; outSheet[1] = best->ly; g_edgeTag = best->tag;   // PINFLAT: which marker
    return true;
}
int mkr_group_tag_at(float cx, float cy, float reach)
{   // PINFLAT2: the marker group the game drew (last 3 HUD frames) nearest this sheet spot, -1 none
    int t = -1; float bd = reach * reach;
    for (auto& q : mkr::g_grp)
    {
        if (q.tag < 100 || q.seq < g_hudSeq - 3 || q.seq > g_hudSeq) continue;
        const float dx = q.lx - cx, dy = q.ly - cy; if (dx * dx + dy * dy < bd) { bd = dx * dx + dy * dy; t = q.tag; }
    }
    return t;
}
bool mkr_group_at(float cx, float cy, float reach)
{   // EDGETRUE: did the game draw a marker group (last 3 HUD frames) at this sheet spot? (then it is not an edge-clamped widget)
    for (auto& q : mkr::g_grp)
    {
        if (q.tag < 100 || q.seq < g_hudSeq - 3 || q.seq > g_hudSeq) continue;
        const float dx = q.lx - cx, dy = q.ly - cy; if (dx * dx + dy * dy < reach * reach) return true;
    }
    return false;
}
bool mkr_leave_out_k(int tag);
bool mkr_leave_out(int tag)
{
    if (mkr_inst_flat(tag)) return false;   // PINFLAT: flat, never left out
    if (mkr_join_child(tag)) for (auto& j : g_join) if (j.tag == tag && j.seq == g_hudSeq) { if (j.mode == 2) { InterlockedIncrement(&c_mkrOwnLeft); return true; } break; }
    return mkr_leave_out_k(mkr_join_key(tag));
}
bool mkr_leave_out_k(int tag)
{
    if (g_mkrNewOut && g_mkrRoute)
    {   // MKR8 NEWOUT 2026-12-10 (MKRFLICK run mkr7b: every flat flash = the first frame of the objective box drawn again after the game
        // hid it ~1 s; the edge pin (MKPIN2) takes the spot the marker was drawn at in the last 3 frames, so on that first frame there
        // was no point, the 400 ms hold had run out, and the box went flat for one frame): a marker not drawn in the previous HUD frame
        // is left out in this one (11 ms later than the game) - next frame its own drawn spot gives its point
        for (auto& q : mkr::g_grp) if (q.tag == tag) { if (mkr_waiting(q)) { InterlockedIncrement(&c_mkrNewOut); InterlockedIncrement(&c_mkrOwnLeft); return true; } break; }
    }
    if (g_mkrRoute == 3)
    {   // M2c (JJ: markers "mostly on the 3D, but flickering back onto the 2D"): while ANY marker was placed in the hold time, an owned
        // piece without a point is left out - owner tags can change when the game adds / removes a marker, so a per-tag hold missed them
        const ULONGLONG now = GetTickCount64();
        for (auto& q : mkr::g_grp) if (q.placed && (float)(now - q.placed) < g_mkrHoldMs) { InterlockedIncrement(&c_mkrOwnLeft); return true; }
    }
    if (g_mkrRoute == 1)
        for (auto& q : mkr::g_grp) if (q.tag == tag && q.placed && (float)(GetTickCount64() - q.placed) < g_mkrHoldMs) { InterlockedIncrement(&c_mkrOwnLeft); return true; }
    InterlockedIncrement(&c_mkrOwnFlat);
    return false;
}

int mkr_flat_guard()
{   // MKR8 GUARD 2026-12-10 (run mkr8: with NEWOUT the objective box still went flat on 4 of 7 reappearances - "decision 0 / 2":
    // its first frame came through draw routes that return "flat" before the owner rule is ever asked). One rule after EVERY route:
    // a draw about to go flat whose pieces all belong to world markers asks the owner rule (reappearing this frame / placed in the
    // hold time -> left out). A marker that stays without a point keeps the old behaviour from its second frame on (flat).
    if (!g_mkrNewOut || !g_mkrRoute || tl_mkrN <= 0) return 0;
    const int nk = tl_mkrPieces > 0 && tl_mkrPieces < tl_mkrN ? tl_mkrPieces : tl_mkrN;   // MKR9: a single draw = one piece
    for (int k = 0; k < nk && k < 64; ++k) if (tl_mkrOwn[k] < 100) { if (k) InterlockedIncrement(&c_mkrGuardMixed); return 0; }
    for (int k = 0; k < nk && k < 64; ++k) if (mkr_inst_flat(tl_mkrOwn[k])) return 0;   // PINFLAT: goes flat
    bool out = false;
    for (int k = 0; k < nk && k < 64; ++k)
    {
        if (k && tl_mkrOwn[k] == tl_mkrOwn[k - 1]) continue;
        const int tag = mkr_join_key(tl_mkrOwn[k]);   // INSTGROUP2
        mkr::GroupPt* g = nullptr; mkr::GroupPt* freeG = nullptr;
        for (auto& q : mkr::g_grp) { if (q.tag == tag) { g = &q; break; } if (!freeG || q.placed < freeG->placed) freeG = &q; }
        if (!g) { g = freeG; g->tag = tag; g->seq = -1; g->pseq = -9; g->vseq = -9; g->pvseq = -9; g->appear = -9; g->pseqPlaced = -99; g->pt = -1; g->placed = 0; g->wseq = 0; }
        mkr_seen(g);
        if (mkr_waiting(*g) || (g->placed && (float)(GetTickCount64() - g->placed) < g_mkrHoldMs)) out = true;
    }
    if (out) InterlockedIncrement(&c_mkrGuardOut);
    return out ? 4 : 0;
}
bool mkr_cmd(const char* line)
{
    if (strncmp(line, "mkr ", 4) != 0) return false;
    mkr::link();
    const char* a = line + 4; int v = 0;
    if (sscanf_s(a, "census %d", &v) == 1)
    {
        if (v <= 0) { InterlockedExchange(&mkr::g_census, 1); logf("command: MKR census stops after this frame"); }
        else if (mkr::g_recs) { InterlockedExchange(&mkr::g_census, v); logf("command: MKR census continues for %d HUD frames", v); }
        else { InterlockedExchange(&mkr::g_census, v > 3000 ? 3000 : v); logf("command: MKR census armed for %ld HUD frames", mkr::g_census); }
        return true;
    }
    if (sscanf_s(a, "zmark %d", &v) == 1) { if (mkr::p_set) mkr::p_set(1, v); logf("command: MKR z mark %d%s", v, mkr::p_set ? "" : " - AKVR export missing"); return true; }
    if (sscanf_s(a, "tree %d", &v) == 1) { if (mkr::p_set) mkr::p_set(0, v); logf("command: MKR instance table %d%s", v, mkr::p_set ? "" : " - AKVR export missing"); return true; }
    if (sscanf_s(a, "projseq %d", &v) == 1) { InterlockedExchange(&mkr::g_projseqLines, v); InterlockedExchange(&mkr::g_projseqOther, v / 5); InterlockedExchange(&mkr::g_projseq, v > 0 ? 1 : 0); logf("command: MKR projseq %d lines", v); return true; }
    if (sscanf_s(a, "poppics %d", &v) == 1) { InterlockedExchange(&mkr::g_popPics, v); logf("command: MKR11 poppics %d (pictures of the next pops: before / pop / after)", v); return true; }
    if (sscanf_s(a, "cxmem %d", &v) == 1) { InterlockedExchange(&mkr::g_mkrCxMem, v ? 1 : 0); logf("command: MKR11 cxmem %d (a layer with no owner reuses its owners of the last 2 frames)", v); return true; }
    if (sscanf_s(a, "cxown %d", &v) == 1) { InterlockedExchange(&mkr::g_mkrCxOwn, v ? 1 : 0); logf("command: MKR11 cxown %d (complex-mesh draws get their owner)", v); return true; }
    if (sscanf_s(a, "filterown %d", &v) == 1) { InterlockedExchange(&g_mkrFilterOwn, v ? 1 : 0); logf("command: MKR11 filterown %d (filter scratch + paste by the exact owner)", v); return true; }
    if (sscanf_s(a, "popcnt %d", &v) == 1) { InterlockedExchange(&mkr::g_popOn, v ? 1 : 0); logf("command: MKR11 popcnt %d", v); return true; }
    if (sscanf_s(a, "popstack %d", &v) == 1) { InterlockedExchange(&mkr::g_popStack, v ? 1 : 0); logf("command: MKR11 popstack %d", v); return true; }
    if (sscanf_s(a, "popdump %d", &v) == 1) { InterlockedExchange(&mkr::g_popDumps, v); InterlockedExchange(&mkr::g_popLines, 40); logf("command: MKR11 popdump %d (draw-list dumps around the next pops)", v); return true; }
    if (sscanf_s(a, "popthr %d", &v) == 1) { InterlockedExchange(&mkr::g_popThr, v < 1 ? 1 : v); logf("command: MKR11 popthr %ld lit px", mkr::g_popThr); return true; }
    if (sscanf_s(a, "stack %d", &v) == 1) { mkr::g_stackN = 0; InterlockedExchange(&mkr::g_stack, v); logf("command: MKR stack - call stacks of the next %d HUD-sheet draws", v); return true; }
    if (sscanf_s(a, "route %d", &v) == 1)
    {
        if (v && !mkr::g_ownerHooks) { logf("command: MKR route - the Scaleform bundle draws are not hooked, stays 0"); return true; }
        InterlockedExchange(&g_mkrRoute, v < 0 ? 0 : v > 3 ? 3 : v); if (v && mkr::p_set) mkr::p_set(0, 1);
        logf("command: MKR route %ld (%s)", g_mkrRoute, g_mkrRoute == 0 ? "old colour-mark routing" : g_mkrRoute == 1 ? "owner routing, a marker without a point left out if it was placed in the hold time" : g_mkrRoute == 3 ? "owner routing, never flat while any marker is placed (left out instead)" : "owner routing, a marker without a point on the room HUD");
        return true;
    }
    { float f = 0.0f;
      if (sscanf_s(a, "ownreach %f", &f) == 1) { g_mkrOwnReach = f < 0.02f ? 0.02f : f > 2.0f ? 2.0f : f; logf("command: MKR owner reach %.3f", g_mkrOwnReach); return true; }
      if (sscanf_s(a, "ownhold %f", &f) == 1) { g_mkrHoldMs = f < 0.0f ? 0.0f : f > 3000.0f ? 3000.0f : f; logf("command: MKR owner hold %.0f ms", g_mkrHoldMs); return true; } }
    if (sscanf_s(a, "ownerkeys %d", &v) == 1) { InterlockedExchange(&mkr::g_keyLeft, v); logf("command: MKR owner names the layer of the next %d marked-draw pieces outside marker parts", v); return true; }
    { char kb[160] = "";
      if (sscanf_s(a, "markkey %159s", kb, (unsigned)sizeof(kb)) == 1) { strcpy_s(mkr::g_markKey, kb); logf("command: MKR markkey '%s' (only these instances' owners may leave the flat HUD - comma-separated key prefixes; any = every instance)", mkr::g_markKey); return true; }
      unsigned long long h = 0;
      if (sscanf_s(a, "shsave %llx", &h) == 1)
      {   // MKRTEXT: save one shader's code (AKVR keeps every shader's bytecode) -> akn\mkr\<hash>.txt
          using SaveFn = int(*)(unsigned long long, const wchar_t*); static SaveFn p_save = nullptr;
          if (!p_save) if (HMODULE hm = MKR_AKVR_MODULE()) p_save = (SaveFn)GetProcAddress(hm, "akvr_shader_save");
          wchar_t fn[MAX_PATH]; swprintf_s(fn, L"%smkr\\%016llx.txt", g_dir, h);
          const int r = p_save ? p_save(h, fn) : -9; logf("command: MKR shsave %016llx -> %d (akn mkr folder)", h, r); return true;
      } }
    { float f; if (sscanf_s(a, "unkreach %f", &f) == 1) { g_mkrUnkReach = f; logf("command: MKR unkreach %.3f", f); return true; } }
    if (sscanf_s(a, "unkmark %d", &v) == 1) { InterlockedExchange(&g_mkrUnkMark, v ? 1 : 0); logf("command: MKR unkmark %d (a marked piece whose owner is not known yet follows the nearest marker)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "instgroup %d", &v) == 1) { InterlockedExchange(&g_mkrInstGroup, v ? 1 : 0); for (auto& j : g_join) { j.tag = -1; j.seq = -1; } logf("command: MKR instgroup %d (all pieces of one game marker share one point; 0 = each piece its own)", v ? 1 : 0); return true; }
    { float f = 0.0f; if (sscanf_s(a, "joind %f", &f) == 1) { g_mkrJoinD = f < 0.01f ? 0.01f : f > 0.3f ? 0.3f : f; logf("command: MKR join distance %.3f", g_mkrJoinD); return true; } }
    if (sscanf_s(a, "joinout %d", &v) == 1) { InterlockedExchange(&g_mkrJoinOut, v ? 1 : 0); logf("command: MKR joinout %d (a reticle whose exact point is missing is left out whole; 0 = its parts fall back to their own point)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "exact %d", &v) == 1) { InterlockedExchange(&g_mkrExact, v ? 1 : 0); logf("command: MKR exact %d (a piece drawn exactly on a point takes that point; 0 = old keep rule)", v ? 1 : 0); return true; }
    { float f = 0.0f; if (sscanf_s(a, "exactd %f", &f) == 1) { g_mkrExactD = f < 0.0005f ? 0.0005f : f > 0.05f ? 0.05f : f; logf("command: MKR exact distance %.4f", g_mkrExactD); return true; } }
    if (sscanf_s(a, "moveguard %d", &v) == 1) { InterlockedExchange(&g_mkrMoveGuard, v ? 1 : 0); logf("command: MKR moveguard %d (a reticle the game moves to another point drops its old point; 0 = kept as before)", v ? 1 : 0); return true; }
    { float f = 0; if (sscanf_s(a, "movejump %f", &f) == 1) { g_mkrMoveJump = f; logf("command: MKR movejump %.3f", f); return true; } }
    if (sscanf_s(a, "cxbundle %d", &v) == 1) { InterlockedExchange(&mkr::g_mkrCxBundle, v ? 1 : 0); logf("command: MKR cxbundle %d (grapple reticle draws: owners from their mesh bundle's entries; 0 = none as before)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "textonly %d", &v) == 1) { InterlockedExchange(&g_mkrTextOnly, v ? 1 : 0); logf("command: MKR textonly %d (TEXTRE dumps only text pieces)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "overflow %d", &v) == 1) { InterlockedExchange(&g_mkrOverflow, v ? 1 : 0); logf("command: MKR overflow %d (draws after a full batch of the same bundle take the following entries)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "newframes %d", &v) == 1) { InterlockedExchange(&g_mkrNewFrames, v < 1 ? 1 : v > 60 ? 60 : v); logf("command: MKR newframes %ld (a reappearing marker waits up to this many frames for its point, left out)", g_mkrNewFrames); return true; }
    if (sscanf_s(a, "newout %d", &v) == 1) { InterlockedExchange(&g_mkrNewOut, v ? 1 : 0); logf("command: MKR newout %d (a marker drawn again after a gap: left out its first frame instead of flat)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "glowown %d", &v) == 1) { InterlockedExchange(&g_mkrGlowOwn, v ? 1 : 0); logf("command: MKR glowown %d (glow pastes placed with their own marker, not the last one drawn)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "pinlog %d", &v) == 1) { g_pinLog = v; logf("command: MKR pinlog %d", v); return true; }
    { float f = 0.0f;
      if (sscanf_s(a, "pindot %f", &f) == 1) { g_pinDot = f; logf("command: MKR pin direction cos >= %.3f", f); return true; }
      if (sscanf_s(a, "pinedge %f", &f) == 1) { g_pinEdge = f; logf("command: MKR pin: groups drawn beyond %.2f of the sheet", f); return true; } }
    if (sscanf_s(a, "same %d", &v) == 1) { InterlockedExchange(&g_mkrSame, v ? 1 : 0); logf("command: MKR same %d (a draw whose entries all have one marker owner keeps the owner rule for every piece)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "rec %d", &v) == 1)
    {   // MKRREC: the panel's "record 3 seconds" - every HUD draw with its owner and decision, per HUD frame, for v seconds
        if (!mkr::g_ownerHooks) { logf("command: MKR rec - the Scaleform bundle draws are not hooked (signature mismatch)"); return true; }
        if (v < 1) v = 1; if (v > 10) v = 10;
        mkr::g_recLite = true; mkr::g_recEnd = GetTickCount64() + (ULONGLONG)v * 1000ull;
        InterlockedExchange(&mkr::g_owner, 100000); if (mkr::p_set) mkr::p_set(0, 1);
        InterlockedExchange(&mkr::g_census, 3000);
        logf("command: MKR rec %d s (census + owners every HUD frame, no drawn boxes; route %ld, mkoffview %ld)", v, g_mkrRoute, g_mkOffView);
        return true;
    }
    if (sscanf_s(a, "owner %d", &v) == 1)
    {
        if (!mkr::g_ownerHooks) { logf("command: MKR owner - the Scaleform bundle draws are not hooked (signature mismatch)"); return true; }
        if (v > 300) v = 300;
        InterlockedExchange(&mkr::g_owner, v); if (mkr::p_set) mkr::p_set(0, 1);
        if (mkr::g_census < v) InterlockedExchange(&mkr::g_census, v);
        logf("command: MKR owner for %d HUD frames (census with it; bundle draw hooks %ld)", v, mkr::g_ownerHooks); return true;
    }
    if (sscanf_s(a, "bind %d", &v) == 1) { InterlockedExchange(&g_mkrBind, v < 0 ? 0 : v > 2 ? 2 : v); logf("command: MKR bind %d (an owner keeps its marker by world position; 0 = nearest point each frame)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "entries %d", &v) == 1) { InterlockedExchange(&g_mkrEntries, v ? 1 : 0); logf("command: MKR entries %d (a batch has exactly its bundle entries as pieces; 0 = old: every non-empty slot)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "cacheup %d", &v) == 1) { InterlockedExchange(&g_mkrCacheUp, v ? 1 : 0); logf("command: MKR cacheup %d (pieces with no tree owner take the owner found up the render cache tree)", v ? 1 : 0); return true; }
    if (sscanf_s(a, "textre %d", &v) == 1) { mkr::g_reSeenN = 0; InterlockedExchange(&g_mkrTextRe, v); logf("command: MKR textre %d (dump unresolved cache nodes)", v); return true; }
    if (sscanf_s(a, "flicklog %d", &v) == 1) { InterlockedExchange(&g_mkrFlickLines, v); logf("command: MKR flicklog %d lines", v); return true; }
    { float f = 0.0f; if (sscanf_s(a, "wide %f", &f) == 1) { g_mkrWide = f < 1.0f ? 1.0f : f > 4.0f ? 4.0f : f; logf("command: MKR wide %.2f (Canvas.Project answers / %.2f; 1 = off) - WIDESTAGE", g_mkrWide, g_mkrWide); return true; } }
    logf("command: MKR unknown '%s' (census N | zmark 0|1 | tree 0|1 | projseq N)", a);
    return true;
}
#elif MKR_PROBE_PART == 2
namespace mkr {
// PROJSEQ (plan P4 / E9): who projects marker points, and what the same script objects tell the HUD next.
// UCanvas::execProject 0x86DB70 (Canvas, FFrame& Stack, result): Stack+0x0C = the running script function, +0x14 = its object
// (checked on AddHUDProjectCall 0x4DBA90 and execProject's own GNatives call). FSceneView::Project (hk_Proj) runs inside it.
thread_local void* tl_caller = nullptr; thread_local void* tl_func = nullptr;
using ExecFn = void(__fastcall*)(void*, uint8_t*, void*);
ExecFn o_execProject = nullptr;
struct Caller { void* obj; ULONGLONG t; LONG n; };
Caller g_callers[32] = {}; SRWLOCK g_callLock = SRWLOCK_INIT;
void __fastcall hk_execProject(void* canvas, uint8_t* stack, void* result)
{
    void* obj = nullptr; void* fn = nullptr;
    __try { obj = *(void**)(stack + 0x14); fn = *(void**)(stack + 0x0C); } __except (EXCEPTION_EXECUTE_HANDLER) {}
    tl_caller = obj; tl_func = fn;
    o_execProject(canvas, stack, result);
    tl_caller = nullptr; tl_func = nullptr;
}
bool recent_caller(void* obj)
{
    const ULONGLONG now = GetTickCount64();
    AcquireSRWLockShared(&g_callLock);
    bool hit = false; for (auto& c : g_callers) if (c.obj == obj && now - c.t < 2000) { hit = true; break; }
    ReleaseSRWLockShared(&g_callLock);
    return hit;
}
void note_caller(void* obj)
{
    const ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&g_callLock);
    Caller* slot = nullptr; for (auto& c : g_callers) if (c.obj == obj) { slot = &c; break; }
    if (!slot) { slot = &g_callers[0]; for (auto& c : g_callers) if (c.t < slot->t) slot = &c; slot->obj = obj; slot->n = 0; }
    slot->t = now; ++slot->n;
    ReleaseSRWLockExclusive(&g_callLock);
}
struct G { const char* full; ExecFn orig; LONG n; };
G g_g[] = {
    { "UGFxObjectexecSetDisplayInfo", nullptr, 0 }, { "UGFxObjectexecSetDisplayMatrix", nullptr, 0 }, { "UGFxObjectexecSetFloat", nullptr, 0 },
    { "UGFxObjectexecSetVisible", nullptr, 0 }, { "UGFxObjectexecSetElementPosition", nullptr, 0 }, { "UGFxObjectexecSetElementDisplayInfo", nullptr, 0 },
    { "UGFxObjectexecSetElementMemberFloat", nullptr, 0 }, { "UGFxObjectexecActionScriptVoid", nullptr, 0 }, { "UGFxObjectexecInvoke", nullptr, 0 },
    { "UGFxObjectexecSetText", nullptr, 0 }, { "UGFxMoviePlayerexecActionScriptVoid", nullptr, 0 }, { "UGFxMoviePlayerexecInvoke", nullptr, 0 },
    { "UGFxMoviePlayerexecSetVariableNumber", nullptr, 0 }, { "UGFxObjectexecSetDisplayMatrix3D", nullptr, 0 }, { "UGFxObjectexecGotoAndStopI", nullptr, 0 } };
constexpr int kG = sizeof(g_g) / sizeof(g_g[0]);
template <int I> void __fastcall gdet(void* self, uint8_t* stack, void* result)
{
    InterlockedIncrement(&g_g[I].n);
    if (g_projseq && g_projseqLines > 0)
    {
        void* obj = nullptr; void* fn = nullptr;
        __try { obj = *(void**)(stack + 0x14); fn = *(void**)(stack + 0x0C); } __except (EXCEPTION_EXECUTE_HANDLER) {}
        const bool rc = recent_caller(obj);
        if ((rc || InterlockedDecrement(&g_projseqOther) >= 0) && InterlockedDecrement(&g_projseqLines) >= 0)
        {
            char w[200], c[200], f[200]; ms::describe(self, w, sizeof w); ms::describe(obj, c, sizeof c); ms::describe(fn, f, sizeof f);
            InterlockedIncrement(&c_gfx);
            logf("PROJSEQ gfx %s on %s | by %s%s in %s | thread %lu", g_g[I].full + 4, w, c, rc ? "" : " (not a projecting object)", f, GetCurrentThreadId());
        }
    }
    g_g[I].orig(self, stack, result);
}
template <int... Is> struct Seq {};
template <int N, int... Is> struct MakeSeq : MakeSeq<N - 1, N - 1, Is...> {};
template <int... Is> struct MakeSeq<0, Is...> { using type = Seq<Is...>; };
template <int... Is> void fill(void** out, Seq<Is...>) { void* v[] = { (void*)&gdet<Is>... }; for (int i = 0; i < (int)sizeof...(Is); ++i) out[i] = v[i]; }
// OWNER: Scaleform bundle draws (RenderQueueItem::Interface::EmitToHAL-like; rcx this, rdx item data, r8 item, r9 context):
// 0x127A510 shapes, 0x127A5B0 (marked 9938094a draws), 0x12E7B40 text - each calls context+0x50 (HAL) vtbl 0x108
using BDraw = void(__fastcall*)(void*, void*, void*, void*);
BDraw o_bd[3] = {};
// MKR11 CXOWN (`mkr cxown 0|1`, ON): the complex-mesh draw - the pop frames' draws came through here with no owner (POPSTACK 2819:
// 0x124D550 / 0x12E7E20 -> HAL 0x6A7190, never through the three bundle draws), so the old colour-mark rule sent the number flat
using CxDraw = void(__fastcall*)(void*, void*, void*, void*, void*);
CxDraw o_cx = nullptr;
void __fastcall hk_cx(void* layer, void* b, void* c, void* d, void* hal)
{
    void* pi = tl_item; void* pl = tl_layer; const int pk = tl_bkind; const int pb = tl_mkrBase;
    tl_item = nullptr; tl_layer = g_mkrCxOwn ? layer : nullptr; tl_bkind = 4; tl_mkrBase = 0;
    InterlockedIncrement(&c_mkrCxDraws); tl_cxLay = (uint64_t)layer; tl_cxN = -3; tl_cxWhy = -1; tl_cxCn0 = tl_cxNd0 = 0;   // -3 = owner never asked
    o_cx(layer, b, c, d, hal);
    tl_item = pi; tl_layer = pl; tl_bkind = pk; tl_mkrBase = pb;
}
template <int K> void __fastcall hk_bd(void* a, void* b, void* item, void* d)
{
    void* pi = tl_item; const int pk = tl_bkind; const int pb = tl_mkrBase; tl_item = item; tl_bkind = K + 1; tl_mkrBase = 0;
    o_bd[K](a, b, item, d);
    tl_item = pi; tl_bkind = pk; tl_mkrBase = pb;
}
void queue_hooks()
{
    {
        const uintptr_t at[3] = { 0x127A510, 0x127A5B0, 0x12E7B40 }; const char* sg[3] = { "4883ec38498b4828", "4883ec38498b4828", "4883ec38498b4028" };
        void* dt[3] = { (void*)&hk_bd<0>, (void*)&hk_bd<1>, (void*)&hk_bd<2> };
        for (int i = 0; i < 3; ++i)
            if (sig_ok(at[i], sg[i]) && MH_CreateHook((void*)(g_base + at[i]), dt[i], (void**)&o_bd[i]) == MH_OK && MH_QueueEnableHook((void*)(g_base + at[i])) == MH_OK) ++g_ownerHooks;
        logf("MKR: %ld of 3 Scaleform bundle draws hooked (owner probe)", g_ownerHooks);
        if (sig_ok(0x124D2D0, "48895c24084889742410574883ec2048") && MH_CreateHook((void*)(g_base + 0x124D2D0), (void*)&hk_cx, (void**)&o_cx) == MH_OK && MH_QueueEnableHook((void*)(g_base + 0x124D2D0)) == MH_OK)
            logf("MKR11: complex-mesh draw 0x124D2D0 hooked (CXOWN)");
        else logf("MKR11: complex-mesh draw 0x124D2D0 NOT hooked (signature) - CXOWN off");
    }
    if (sig_ok(0x86DB70, "48895c24084889742410574883ec6048"))
    {
        void* t = (void*)(g_base + 0x86DB70);
        if (MH_CreateHook(t, (void*)&hk_execProject, (void**)&o_execProject) == MH_OK && MH_QueueEnableHook(t) == MH_OK) logf("MKR: UCanvas::execProject hooked (PROJSEQ)");
    }
    else logf("MKR: UCanvas::execProject signature mismatch - PROJSEQ callers off");
    void* dets[kG]; fill(dets, typename MakeSeq<kG>::type{});
    int ok = 0;
    for (int i = 0; i < kG; ++i)
    {
        void* f = ms::find_native(g_g[i].full);
        if (f && MH_CreateHook(f, dets[i], (void**)&g_g[i].orig) == MH_OK && MH_QueueEnableHook(f) == MH_OK) ++ok;
        else logf("MKR: %s not hooked", g_g[i].full);
    }
    logf("MKR: %d of %d GFx natives queued (PROJSEQ)", ok, kG);
}
}   // namespace mkr
void mkr_proj_note(const float* world, const float* r)
{   // from hk_Proj (RA 0x86DC0D, after the head-free answer): the projecting script object + the point
    void* obj = mkr::tl_caller; void* fn = mkr::tl_func;
    InterlockedIncrement(&mkr::c_proj);
    if (obj) mkr::note_caller(obj);
    if (mkr::g_projseq && mkr::g_projseqLines > 0 && InterlockedDecrement(&mkr::g_projseqLines) >= 0)
    {
        char c[200], f[200]; ms::describe(obj, c, sizeof c); ms::describe(fn, f, sizeof f);
        logf("PROJSEQ project W %.0f %.0f %.0f -> R %.4f %.4f | by %s in %s | thread %lu", world[0], world[1], world[2], r[0], r[1], c, f, GetCurrentThreadId());
    }
}
#endif
