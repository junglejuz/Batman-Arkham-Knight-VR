// ============================== MKR M0: marker instances + ZMARK (mkr_tree.inl) ==============================
// 2026-12-10, akvr_native/NOTES.md "MARKER REDESIGN PLAN MKR" (stage S0 probes) / "TEST PLAN MKR-0". Byte-identical in mine
// (akvr/src) and the fork (akvr_prmerge/src). Included twice by earlyres.cpp:
//   MKR_TREE_PART 1 - inside the HUDLAYERS anonymous namespace (uses g_layers, node_children, node_matrix, g_treeWritable);
//                     mkr_tree_frame(view) runs on the game's GFx thread in hkMovieSlot27, after apply_layers, before capture.
//   MKR_TREE_PART 2 - at file scope: the exports AKN calls (akvr_mkr_set / akvr_mkr_instances / akvr_mkr_stats / akvr_mkr_nodes).
// What it does:
// - Instance table: every marker INSTANCE under a "stays on its target" part (each visible child of a list part = one marker, a
//   single part = its first node with more than one child), with a stable id, its origin on the sheet and its composed 2x2.
// - ZMARK (plan O2): the id goes into the UNUSED z column of each 2D child of the instance (2D HUD vertices have z = 0, so nothing
//   moves). Every piece drawn under that child then carries z = (composed 2x2 of the instance) x (local z) in its placement rows;
//   the expected value per instance is published (zexp) so AKN can name the owner of each piece exactly. Off by default; AKN
//   command "mkr zmark 1". The local z per id points in its own direction (angle 0.37 + 0.61 id) so two markers never share it.
#if MKR_TREE_PART == 1
    volatile LONG g_mkrOn = 0;          // the table is kept (AKN switches it on with any MKR probe)
    volatile LONG g_mkrZmark = 0;       // ZMARK on
    struct MkrSlot { uintptr_t node; DWORD seen; };
    MkrSlot g_mkrIds[63] = {};
    MkrInstOut g_mkrInst[48] = {}; float g_mkrPx[48][4] = {}; int g_mkrN = 0;   // px: anchor x y, zexp x y (sheet pixels)
    SRWLOCK g_mkrLock = SRWLOCK_INIT; uint32_t g_mkrFrame = 0;
    struct MkrMarked { uintptr_t node, parent; float z[2]; };
    MkrMarked g_mkrMarked[256] = {}; int g_mkrMarkedN = 0;
    volatile LONG g_mkrZsets = 0, g_mkrZkept = 0, g_mkrZcleared = 0, g_mkrZ3d = 0, g_mkrFrames = 0;
    char g_mkrWhy[3000] = ""; int g_mkrWhyN = 0;      // OWNER diagnostics: which "stays on its target" layers the table used / skipped
    void mkr_why(const char* fmt, ...)
    {
        if (g_mkrWhyN >= (int)sizeof(g_mkrWhy) - 200) return;
        char line[192]; va_list ap; va_start(ap, fmt); const int k = _vsnprintf_s(line, sizeof(line), _TRUNCATE, fmt, ap); va_end(ap);
        if (k <= 0 || strstr(g_mkrWhy, line)) return;
        memcpy(g_mkrWhy + g_mkrWhyN, line, k); g_mkrWhyN += k; g_mkrWhy[g_mkrWhyN++] = ';'; g_mkrWhy[g_mkrWhyN++] = ' '; g_mkrWhy[g_mkrWhyN] = 0;
    }
    struct MkrNode { uint64_t node; int id, depth; uint64_t view; };   // OWNER probe: every node under each instance (and the part)
    MkrNode g_mkrNodes[2048] = {}; int g_mkrNodeN = 0;
    // id tag: instance id x 100 + (1 + index of the instance's child the node is under), instance node itself = id x 100
    void mkr_subtree(uintptr_t top, int id, void* view, MkrNode* out, int& nn, int max)
    {
        uintptr_t q[512]; int dep[512], tag[512]; int h = 0, t = 0; q[t] = top; dep[t] = 0; tag[t++] = id * 100;
        while (h < t && nn < max)
        {
            const uintptr_t nd = q[h]; const int d = dep[h], tg = tag[h++];
            out[nn++] = MkrNode{ nd, tg, d, (uint64_t)view };
            if (d >= 24) continue;
            uintptr_t ck[96]; const int nc = node_children(nd, ck, 96);
            for (int c = 0; c < nc && t < 512; ++c) { q[t] = ck[c]; dep[t] = d + 1; tag[t++] = d == 0 ? id * 100 + 1 + (c < 98 ? c : 98) : tg; }
        }
    }
    constexpr float kMkrZ = 20.0f;      // twips (one pixel of the stage): small, and far from any value the game writes there (0)
    int mkr_id_for(uintptr_t node, DWORD now)
    {
        int freeI = -1;
        for (int i = 0; i < 63; ++i)
        {
            if (g_mkrIds[i].node == node) { g_mkrIds[i].seen = now; return i + 1; }
            if (freeI < 0 && (!g_mkrIds[i].node || now - g_mkrIds[i].seen > 3000)) freeI = i;
        }
        if (freeI < 0) return 0;
        g_mkrIds[freeI].node = node; g_mkrIds[freeI].seen = now; return freeI + 1;
    }
    // apply the 2x2 (and with move = the translation) of node and every ancestor up to and including root; false if root not reached
    bool mkr_compose(uintptr_t node, uintptr_t root, float& x, float& y, bool move)
    {
        for (int up = 0; up < 48; ++up)
        {
            float m[12]; int fl = 0;
            if (!node_matrix(node, m, &fl) || (fl & 0x200)) return false;
            const float nx = m[0] * x + m[1] * y + (move ? m[3] : 0.0f), ny = m[4] * x + m[5] * y + (move ? m[7] : 0.0f);
            x = nx; y = ny;
            if (node == root) return x == x && y == y;
            uintptr_t p = 0;
            __try { p = *(uintptr_t*)(node + 0x20); } __except (EXCEPTION_EXECUTE_HANDLER) { p = 0; }
            if (!readable_ptr(p) || (p & 7)) return false;
            node = p;
        }
        return false;
    }
    uintptr_t mkr_parent(uintptr_t node) { uintptr_t p = 0; __try { p = *(uintptr_t*)(node + 0x20); } __except (EXCEPTION_EXECUTE_HANDLER) { p = 0; } return readable_ptr(p) && !(p & 7) ? p : 0; }
    void mkr_mark(uintptr_t node, uintptr_t parent, const float z[2])
    {
        float cur[12]; int fl = 0;
        if (!g_treeWritable || !node_matrix(node, cur, &fl)) return;
        if (fl & 0x200) { InterlockedIncrement(&g_mkrZ3d); return; }
        if (cur[2] == z[0] && cur[6] == z[1]) InterlockedIncrement(&g_mkrZkept);
        else if (uint8_t* w = (uint8_t*)g_treeWritable((void*)node, 1)) { float* m = (float*)(w + 0x10); m[2] = z[0]; m[6] = z[1]; InterlockedIncrement(&g_mkrZsets); }
        for (int i = 0; i < g_mkrMarkedN; ++i) if (g_mkrMarked[i].node == node) { g_mkrMarked[i].parent = parent; g_mkrMarked[i].z[0] = z[0]; g_mkrMarked[i].z[1] = z[1]; return; }
        if (g_mkrMarkedN < 256) g_mkrMarked[g_mkrMarkedN++] = MkrMarked{ node, parent, { z[0], z[1] } };
    }
    void mkr_clear_marks(void* view)
    {   // only nodes still in the tree under the same parent and still holding OUR value (the game's own write wins)
        int kept = 0;
        for (int i = 0; i < g_mkrMarkedN; ++i)
        {
            MkrMarked& k = g_mkrMarked[i];
            bool done = true;
            __try
            {
                if (is_child_of(k.node, k.parent))
                {
                    float cur[12]; int fl = 0;
                    if (node_matrix(k.node, cur, &fl) && cur[2] == k.z[0] && cur[6] == k.z[1] && g_treeWritable)
                    {
                        // the node may belong to another movie: clear it only from its own movie's call (the view is not known per node,
                        // so clear when found; the tree writes are per node and the GFx thread runs every movie)
                        if (uint8_t* w = (uint8_t*)g_treeWritable((void*)k.node, 1)) { float* m = (float*)(w + 0x10); m[2] = 0.0f; m[6] = 0.0f; InterlockedIncrement(&g_mkrZcleared); }
                    }
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
            if (!done) g_mkrMarked[kept++] = k;
        }
        g_mkrMarkedN = kept; (void)view;
    }
    void mkr_tree_frame(void* view)
    {
        if (!g_mkrOn && !g_mkrMarkedN) return;
        if (!g_mkrZmark && g_mkrMarkedN) mkr_clear_marks(view);
        if (!g_mkrOn) return;
        if (!TryAcquireSRWLockShared(&g_layerLock)) return;
        const DWORD now = GetTickCount();
        MkrInstOut loc[48]; float px[48][4]; int n = 0;
        static MkrNode locN[2048]; int nn = 0;
        static DWORD s_whyAt = 0; if (now - s_whyAt > 3000) { s_whyAt = now; g_mkrWhyN = 0; g_mkrWhy[0] = 0; }
        const bool why = now - s_whyAt < 300;   // every movie's pass in the first 0.3 s of each 3 s (duplicates dropped)
        for (int i = 0; i < g_nLayers && n < 48; ++i)
        {
            const Layer& L = g_layers[i];
            // M2b (JJ 2026-12-10: the objective box "294" flat): JJ's "hang in the room" parts too (not the tips / zoom part) - their
            // nested room marks add up to the marker mark, so the old router carried them with a marker when close; owner routing
            // joins their pieces to a marker point only within reach, like any marker piece
            auto mkPart = [](const Layer& q) { return q.world || (q.room && !q.zoomHide); };
            if (!mkPart(L) || !L.node || L.scan || L.view != view) { if (why && mkPart(L) && L.view == view) mkr_why("%s skipped (node %d scan %d)", L.key, L.node != 0, L.scan); continue; }
            bool top = true; int r = L.parent, guard = 0;
            while (r >= 0 && r < i && guard++ < 32) { if (mkPart(g_layers[r])) { top = false; break; } if (g_layers[r].depth == 0) break; r = g_layers[r].parent; }
            if (!top || r < 0 || r >= i || g_layers[r].depth != 0) { if (why) mkr_why("%s skipped (top %d root index %d of %d, root depth %d)", L.key, top, r, i, (r >= 0 && r < i) ? g_layers[r].depth : -1); continue; }
            const uintptr_t root = g_layers[r].node;
            __try
            {
                if (!is_child_of(L.node, L.parentNode)) { if (why) mkr_why("%s skipped (node no longer under its parent)", L.key); continue; }
                if (why) mkr_why("%s used%s%s", L.key, L.world ? "" : " (hang in the room)", L.aim ? " (tagged as the turret reticle by the old aim rule)" : "");
                uintptr_t node = L.node, kids[96];
                int k = node_children(node, kids, 96);
                for (int d = 0; d < 8 && k == 1; ++d) { node = kids[0]; k = node_children(node, kids, 96); }
                uintptr_t inst[32]; int ni = 0; const bool list = k >= 6;
                if (nn < 2048) locN[nn++] = MkrNode{ L.node, 0, -1, (uint64_t)view };   // the part itself (id 0)
                if (list) { for (int c = 0; c < k && ni < 32; ++c) { float m[12]; int fl = 0; if (node_matrix(kids[c], m, &fl) && (fl & 1)) inst[ni++] = kids[c]; } }
                else inst[ni++] = node;
                for (int q = 0; q < ni && n < 48; ++q)
                {
                    MkrInstOut& o = loc[n]; memset(&o, 0, sizeof(o));
                    const uintptr_t in = inst[q];
                    float m[12]; int fl = 0; if (!node_matrix(in, m, &fl)) continue;
                    o.node = in; o.view = (uint64_t)view; o.part = i; o.list = list ? 1 : 0; o.shown = (fl & 1) ? 1 : 0; o.is3d = (fl & 0x200) ? 1 : 0;
                    o.id = mkr_id_for(in, now); o.frame = g_mkrFrame;
                    _snprintf_s(o.key, sizeof(o.key), _TRUNCATE, "%s#%d%s", L.key, list ? q : -1, L.aim ? "(aim)" : "");
                    float ax = 0.0f, ay = 0.0f; const bool aok = !o.is3d && mkr_compose(in, root, ax, ay, true);
                    float e0x = 1.0f, e0y = 0.0f, e1x = 0.0f, e1y = 1.0f;
                    const bool mok = !o.is3d && mkr_compose(in, root, e0x, e0y, false) && mkr_compose(in, root, e1x, e1y, false);
                    if (mok) { o.m2[0] = e0x; o.m2[1] = e1x; o.m2[2] = e0y; o.m2[3] = e1y; }
                    px[n][0] = aok ? ax : -1e9f; px[n][1] = aok ? ay : -1e9f; px[n][2] = 0.0f; px[n][3] = 0.0f;
                    const float th = 0.37f + 0.61f * (float)o.id;
                    o.zloc[0] = kMkrZ * cosf(th); o.zloc[1] = kMkrZ * sinf(th);
                    uintptr_t ck[32]; const int nc = node_children(in, ck, 32); o.kids = nc;
                    if (g_mkrZmark && o.id > 0 && !o.is3d && mok)
                    {   // the pieces' z = 2x2 of the instance and its ancestors x zloc (children) / of the parent chain (a leaf instance)
                        if (nc > 0) { for (int c = 0; c < nc; ++c) { float cm[12]; int cf = 0; if (node_matrix(ck[c], cm, &cf) && !(cf & 0x200)) { mkr_mark(ck[c], in, o.zloc); ++o.marks; } } }
                        else { const uintptr_t pa = mkr_parent(in); if (pa) { mkr_mark(in, pa, o.zloc); ++o.marks; } }
                        float zx = o.zloc[0], zy = o.zloc[1];
                        const bool zok = nc > 0 ? mkr_compose(in, root, zx, zy, false) : (mkr_parent(in) && mkr_compose(mkr_parent(in), root, zx, zy, false));
                        if (zok && o.marks) { px[n][2] = zx; px[n][3] = zy; }
                    }
                    mkr_subtree(in, o.id, view, locN, nn, 2048);
                    ++n;
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
        ReleaseSRWLockShared(&g_layerLock);
        // replace this view's entries, keep the other movies' (each movie has its own slot-27 call)
        AcquireSRWLockExclusive(&g_mkrLock);
        int kept = 0;
        for (int j = 0; j < g_mkrN; ++j) if (g_mkrInst[j].view != (uint64_t)view && g_mkrFrame - g_mkrInst[j].frame < 120) { g_mkrInst[kept] = g_mkrInst[j]; memcpy(g_mkrPx[kept], g_mkrPx[j], sizeof(g_mkrPx[j])); ++kept; }
        for (int j = 0; j < n && kept < 48; ++j) { g_mkrInst[kept] = loc[j]; memcpy(g_mkrPx[kept], px[j], sizeof(px[j])); ++kept; }
        g_mkrN = kept;
        int keptN = 0;
        for (int j = 0; j < g_mkrNodeN; ++j) if (g_mkrNodes[j].view != (uint64_t)view) g_mkrNodes[keptN++] = g_mkrNodes[j];
        for (int j = 0; j < nn && keptN < 2048; ++j) g_mkrNodes[keptN++] = locN[j];
        g_mkrNodeN = keptN;
        ReleaseSRWLockExclusive(&g_mkrLock);
        ++g_mkrFrame; InterlockedIncrement(&g_mkrFrames);
    }
#elif MKR_TREE_PART == 2
extern "C" __declspec(dllexport) void akvr_mkr_set(int what, int v)
{
    if (what == 0) InterlockedExchange(&g_mkrOn, v ? 1 : 0);
    else if (what == 1) { InterlockedExchange(&g_mkrZmark, v ? 1 : 0); if (v) InterlockedExchange(&g_mkrOn, 1); }
    log_add("MKR: %s %d", what == 0 ? "instance table" : "z mark", v);
}
// one record per instance (newest of each movie); anchor / zexp converted to sheet NDC for an rtW x rtH sheet
extern "C" __declspec(dllexport) int akvr_mkr_instances(MkrInstOut* out, int max, int rtW, int rtH)
{
    if (!out || max <= 0 || rtW < 16 || rtH < 16) return 0;
    AcquireSRWLockShared(&g_mkrLock);
    int n = 0;
    for (int j = 0; j < g_mkrN && n < max; ++j)
    {
        out[n] = g_mkrInst[j];
        const float* p = g_mkrPx[j];
        if (p[0] > -1e8f) { out[n].anchor[0] = p[0] / (float)rtW * 2.0f - 1.0f; out[n].anchor[1] = 1.0f - p[1] / (float)rtH * 2.0f; }
        else { out[n].anchor[0] = out[n].anchor[1] = 9.0f; }
        out[n].zexp[0] = p[2] * 2.0f / (float)rtW; out[n].zexp[1] = -p[3] * 2.0f / (float)rtH;
        for (int c = 0; c < 4; ++c) out[n].m2[c] *= (c < 2 ? 2.0f / (float)rtW : -2.0f / (float)rtH);   // rows: x, y in NDC per twip
        ++n;
    }
    ReleaseSRWLockShared(&g_mkrLock);
    return n;
}
// OWNER probe: tree nodes under the marker instances (id x 100 + 1 + child index; the instance node = id x 100) and the parts (0)
extern "C" __declspec(dllexport) int akvr_mkr_nodes(uint64_t* nodes, int* ids, int max)
{
    if (!nodes || !ids || max <= 0) return 0;
    AcquireSRWLockShared(&g_mkrLock);
    int n = 0; for (; n < g_mkrNodeN && n < max; ++n) { nodes[n] = g_mkrNodes[n].node; ids[n] = g_mkrNodes[n].id; }
    ReleaseSRWLockShared(&g_mkrLock);
    return n;
}
// OWNER diagnostics: the AKVR layer (key) a tree node sits under (nearest listed ancestor); returns levels up or -1
extern "C" __declspec(dllexport) int akvr_mkr_keyof(uint64_t node, char* out, int cap)
{
    if (!out || cap < 8) return -1; out[0] = 0;
    if (!TryAcquireSRWLockShared(&g_layerLock)) return -1;
    int up = -1; uintptr_t n = (uintptr_t)node;
    __try
    {
        for (int u = 0; u < 32 && readable_ptr(n) && !(n & 7); ++u)
        {
            for (int i = 0; i < g_nLayers; ++i) if (g_layers[i].node == n) { _snprintf_s(out, cap, _TRUNCATE, "%s%s", g_layers[i].key, g_layers[i].world ? "(w)" : ""); up = u; break; }
            if (up >= 0) break;
            n = *(uintptr_t*)(n + 0x20);
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { up = -1; }
    ReleaseSRWLockShared(&g_layerLock);
    return up;
}
// OWNER diagnostics: the last pass's used / skipped "stays on its target" layers
extern "C" __declspec(dllexport) int akvr_mkr_why(char* out, int cap) { if (!out || cap < 2) return 0; strncpy_s(out, cap, g_mkrWhy, _TRUNCATE); return (int)strlen(out); }
// zsets, zkept, zcleared, z3d, tree frames, instances, marked nodes
extern "C" __declspec(dllexport) int akvr_mkr_stats(long* out, int max)
{
    const long v[7] = { g_mkrZsets, g_mkrZkept, g_mkrZcleared, g_mkrZ3d, g_mkrFrames, (long)g_mkrN, (long)g_mkrMarkedN };
    int n = 0; for (; n < max && n < 7; ++n) out[n] = v[n];
    return n;
}
#endif
