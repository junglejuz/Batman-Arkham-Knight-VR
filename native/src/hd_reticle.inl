// ============================== HDRET recorder (hd_reticle.inl) ==============================
// 2026-12-11, JJ: "create an HD upscaled version of the reticle elements and the RB HUD element. They look way too soft in the headset ...
// the reticle one is animated, so I think it's got several layers ... Recreate them exactly, but at higher resolution. If you need to
// reverse engineer to get their exact shapes, do that." (akvr_native/NOTES.md "HDRET").
// Stage 1 = evidence only (nothing the player sees changes): "hddump <frames>" saves, for the next N HUD frames, every HUD-sheet draw that
// goes to the 3D marker layer (mk != 0) or whose vertex shader is the reticle's / RB's (census_111244: reticle batch 05154232f7872d0d,
// RB single 91e2b2225bf3ea04): its pixel-shader textures (DDS, mip 0, once per texture), the vertices + indices it draws, its VS / PS
// constants, blend and sampler -> akn\hddump_<time>\ (index.txt + files). One-off GPU read-backs (a few ms, capped at 48 draws); never
// periodic (JJ: recorders must never freeze the game).
// Batman City precedent: RETICLEHD (BATMAN_CITY_PLAN.md: ~9 small BC1/BC3 pictures, fingerprinted and swapped for 8x redraws).
namespace hdret {
volatile LONG g_frames = 0;
LONG g_seq = -1; int g_draws = 0; FILE* g_txt = nullptr; wchar_t g_out[MAX_PATH] = {};
void* g_seen[96] = {}; int g_seenN = 0;
const unsigned long long kVs[] = { 0x05154232f7872d0dull, 0x91e2b2225bf3ea04ull };

UINT fmt_bpp(DXGI_FORMAT f, UINT& block)
{   // bytes per pixel, or per 4x4 block (block = 4) for BC formats; 0 = not handled
    block = 1;
    switch (f)
    {
    case DXGI_FORMAT_BC1_TYPELESS: case DXGI_FORMAT_BC1_UNORM: case DXGI_FORMAT_BC1_UNORM_SRGB: case DXGI_FORMAT_BC4_TYPELESS: case DXGI_FORMAT_BC4_UNORM: case DXGI_FORMAT_BC4_SNORM: block = 4; return 8;
    case DXGI_FORMAT_BC2_TYPELESS: case DXGI_FORMAT_BC2_UNORM: case DXGI_FORMAT_BC2_UNORM_SRGB: case DXGI_FORMAT_BC3_TYPELESS: case DXGI_FORMAT_BC3_UNORM: case DXGI_FORMAT_BC3_UNORM_SRGB:
    case DXGI_FORMAT_BC5_TYPELESS: case DXGI_FORMAT_BC5_UNORM: case DXGI_FORMAT_BC5_SNORM: case DXGI_FORMAT_BC7_TYPELESS: case DXGI_FORMAT_BC7_UNORM: case DXGI_FORMAT_BC7_UNORM_SRGB: block = 4; return 16;
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM:
    case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: case DXGI_FORMAT_B8G8R8X8_UNORM: case DXGI_FORMAT_R10G10B10A2_UNORM: case DXGI_FORMAT_R16G16_FLOAT: case DXGI_FORMAT_R32_FLOAT: return 4;
    case DXGI_FORMAT_R8_UNORM: case DXGI_FORMAT_A8_UNORM: case DXGI_FORMAT_R8_TYPELESS: return 1;
    case DXGI_FORMAT_R8G8_UNORM: case DXGI_FORMAT_R8G8_TYPELESS: case DXGI_FORMAT_R16_FLOAT: case DXGI_FORMAT_B5G6R5_UNORM: return 2;
    case DXGI_FORMAT_R16G16B16A16_FLOAT: case DXGI_FORMAT_R16G16B16A16_UNORM: return 8;
    case DXGI_FORMAT_R32G32B32A32_FLOAT: return 16;
    default: return 0;
    }
}

void save_tex(ID3D11DeviceContext* c, ID3D11Resource* r, const wchar_t* path, char* note, size_t nn)
{
    ID3D11Texture2D* t = nullptr;
    if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) || !t) { _snprintf_s(note, nn, _TRUNCATE, "not a 2D texture"); return; }
    D3D11_TEXTURE2D_DESC d{}; t->GetDesc(&d);
    UINT block = 1; const UINT bpp = fmt_bpp(d.Format, block);
    if (!bpp || !g_dev) { _snprintf_s(note, nn, _TRUNCATE, "format %d not saved", (int)d.Format); t->Release(); return; }
    D3D11_TEXTURE2D_DESC sd = d; sd.MipLevels = 1; sd.ArraySize = 1; sd.SampleDesc.Count = 1; sd.SampleDesc.Quality = 0; sd.Usage = D3D11_USAGE_STAGING; sd.BindFlags = 0; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ; sd.MiscFlags = 0;
    ID3D11Texture2D* st = nullptr;
    if (d.SampleDesc.Count != 1 || FAILED(g_dev->CreateTexture2D(&sd, nullptr, &st)) || !st) { _snprintf_s(note, nn, _TRUNCATE, "staging failed"); t->Release(); return; }
    c->CopySubresourceRegion(st, 0, 0, 0, 0, t, 0, nullptr);
    D3D11_MAPPED_SUBRESOURCE m{};
    if (SUCCEEDED(c->Map(st, 0, D3D11_MAP_READ, 0, &m)))
    {
        const UINT bw = (d.Width + block - 1) / block, bh = (d.Height + block - 1) / block, row = bw * bpp;
        FILE* f = nullptr;
        if (_wfopen_s(&f, path, L"wb") == 0 && f)
        {   // DDS + DX10 header, mip 0 only
            DWORD h[32] = {}; h[0] = 124; h[1] = 0x1007 | 0x20000 | (block == 4 ? 0x80000 : 0x8); h[2] = d.Height; h[3] = d.Width; h[4] = block == 4 ? row * bh : row; h[6] = 1;
            h[18] = 32; h[19] = 0x4; h[20] = '01XD';   // pixel format: FOURCC "DX10" (little endian)
            h[26] = 0x1000;
            const DWORD dx10[5] = { (DWORD)d.Format, 3, 0, 1, 0 };
            fwrite("DDS ", 1, 4, f); fwrite(h, 4, 31, f); fwrite(dx10, 4, 5, f);
            for (UINT y = 0; y < bh; ++y) fwrite((const BYTE*)m.pData + (size_t)y * m.RowPitch, 1, row, f);
            fclose(f);
        }
        c->Unmap(st, 0);
        _snprintf_s(note, nn, _TRUNCATE, "%ux%u fmt %d mips %u", d.Width, d.Height, (int)d.Format, d.MipLevels);
    }
    else _snprintf_s(note, nn, _TRUNCATE, "map failed");
    st->Release(); t->Release();
}

bool read_buf(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT off, UINT len, std::vector<BYTE>& out)
{
    out.clear(); if (!b || !len || !g_dev) return false;
    D3D11_BUFFER_DESC bd{}; b->GetDesc(&bd); if (off >= bd.ByteWidth) return false; if (off + len > bd.ByteWidth) len = bd.ByteWidth - off;
    D3D11_BUFFER_DESC sd{}; sd.ByteWidth = (len + 15) & ~15u; sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ID3D11Buffer* st = nullptr; if (FAILED(g_dev->CreateBuffer(&sd, nullptr, &st)) || !st) return false;
    const D3D11_BOX box{ off, 0, 0, off + len, 1, 1 };
    c->CopySubresourceRegion(st, 0, 0, 0, 0, b, 0, &box);
    D3D11_MAPPED_SUBRESOURCE m{}; bool ok = false;
    if (SUCCEEDED(c->Map(st, 0, D3D11_MAP_READ, 0, &m))) { out.assign((const BYTE*)m.pData, (const BYTE*)m.pData + len); c->Unmap(st, 0); ok = true; }
    st->Release(); return ok;
}
void save_bin(const wchar_t* name, const std::vector<BYTE>& v)
{
    wchar_t p[MAX_PATH]; swprintf_s(p, L"%s%s", g_out, name); FILE* f = nullptr;
    if (_wfopen_s(&f, p, L"wb") == 0 && f) { if (!v.empty()) fwrite(v.data(), 1, v.size(), f); fclose(f); }
}
void cb_line(ID3D11DeviceContext* c, ID3D11Buffer* b, const char* tag, int di, int slot)
{
    if (!b) return; D3D11_BUFFER_DESC bd{}; b->GetDesc(&bd);
    std::vector<BYTE> v; if (!read_buf(c, b, 0, bd.ByteWidth < 4096 ? bd.ByteWidth : 4096, v)) return;
    wchar_t n[64]; swprintf_s(n, L"d%02d_%hs%d.bin", di, tag, slot); save_bin(n, v);
    const float* f = (const float*)v.data(); const int nf = (int)(v.size() / 4);
    fprintf(g_txt, "  %s cb%d %u B:", tag, slot, bd.ByteWidth);
    for (int i = 0; i < nf && i < 64; ++i) fprintf(g_txt, "%s%.5g", (i % 4) ? " " : " | ", f[i]);
    fprintf(g_txt, "\n");
}

void begin()
{
    SYSTEMTIME t; GetLocalTime(&t);
    swprintf_s(g_out, L"%shddump_%02d%02d%02d\\", g_dir, t.wHour, t.wMinute, t.wSecond); CreateDirectoryW(g_out, nullptr);
    wchar_t p[MAX_PATH]; swprintf_s(p, L"%sindex.txt", g_out); _wfopen_s(&g_txt, p, L"wt");
    g_seenN = 0; g_draws = 0;
    if (g_txt) fprintf(g_txt, "HDRET dump (hd_reticle.inl): HUD-sheet draws routed to the marker layer or with the reticle / RB vertex shader.\n"
                              "d<NN>_vs<slot>.bin / _ps<slot>.bin = constants, d<NN>_vb.bin = vertices [first..last used], d<NN>_ib.bin = indices, tex_<ptr>.dds = textures\n");
}
void end()
{
    if (g_txt) { fclose(g_txt); g_txt = nullptr; }
    char a[MAX_PATH * 2] = {}; WideCharToMultiByte(CP_UTF8, 0, g_out, -1, a, sizeof a, nullptr, nullptr);
    logf("HDRET dump done: %d draws -> %s", g_draws, a);
}

// api 0 = Draw (n vertices from s0), 1 = DrawIndexed (n indices from s0, base b0)
void draw(ID3D11DeviceContext* c, int mk, int api, UINT n, UINT s0, INT b0)
{
    if (g_frames <= 0 || c != g_gameCtx || tl_inEyeRender || !g_hudBound) return;
    if (g_seq != g_hudSeq)
    {
        if (g_seq != -1 && InterlockedDecrement(&g_frames) <= 0) { g_seq = -1; end(); return; }
        if (g_seq == -1) begin();
        g_seq = g_hudSeq; if (g_txt) fprintf(g_txt, "=== HUD frame %ld\n", g_hudSeq);
    }
    if (!g_txt || g_draws >= 48) return;
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr); ID3D11PixelShader* ps = nullptr; c->PSGetShader(&ps, nullptr, nullptr);
    const unsigned long long vh = vs && p_shHash ? sh_hash_c(vs) : 0, ph = ps && p_shHash ? sh_hash_c(ps) : 0; if (vs) vs->Release(); if (ps) ps->Release();
    bool want = mk != 0; for (auto k : kVs) want |= vh == k;
    if (!want) return;
    const int di = g_draws++;
    D3D11_PRIMITIVE_TOPOLOGY topo{}; c->IAGetPrimitiveTopology(&topo);
    ID3D11Buffer* vb = nullptr; UINT stride = 0, voff = 0; c->IAGetVertexBuffers(0, 1, &vb, &stride, &voff);
    ID3D11Buffer* ib = nullptr; DXGI_FORMAT ifmt{}; UINT ioff = 0; c->IAGetIndexBuffer(&ib, &ifmt, &ioff);
    fprintf(g_txt, "d%02d %s %u from %u base %d | route %d | vs %016llx ps %016llx | topo %d | vb stride %u off %u | ib fmt %d off %u\n",
            di, api ? "DrawIndexed" : "Draw", n, s0, b0, mk, vh, ph, (int)topo, stride, voff, (int)ifmt, ioff);
    UINT lo = s0, hi = s0 + n;   // vertex range
    if (api == 1 && ib)
    {
        const UINT is = ifmt == DXGI_FORMAT_R32_UINT ? 4 : 2; std::vector<BYTE> iv;
        if (read_buf(c, ib, ioff + s0 * is, n * is, iv))
        {
            wchar_t nm[32]; swprintf_s(nm, L"d%02d_ib.bin", di); save_bin(nm, iv);
            lo = 0xFFFFFFFF; hi = 0; for (UINT i = 0; i < iv.size() / is; ++i) { const UINT x = is == 4 ? ((const UINT*)iv.data())[i] : ((const USHORT*)iv.data())[i]; lo = x < lo ? x : lo; hi = x > hi ? x : hi; }
            ++hi; lo += b0; hi += b0;
        }
    }
    if (vb && stride && hi > lo && (hi - lo) < 65536)
    {
        std::vector<BYTE> v;
        if (read_buf(c, vb, voff + lo * stride, (hi - lo) * stride, v)) { wchar_t nm[32]; swprintf_s(nm, L"d%02d_vb.bin", di); save_bin(nm, v); }
        fprintf(g_txt, "  vertices %u..%u (%u x %u B)\n", lo, hi - 1, hi - lo, stride);
    }
    if (vb) vb->Release(); if (ib) ib->Release();
    { ID3D11Buffer* b[2] = {}; c->VSGetConstantBuffers(0, 2, b); for (int i = 0; i < 2; ++i) if (b[i]) { cb_line(c, b[i], "vs", di, i); b[i]->Release(); } }
    { ID3D11Buffer* b[2] = {}; c->PSGetConstantBuffers(0, 2, b); for (int i = 0; i < 2; ++i) if (b[i]) { cb_line(c, b[i], "ps", di, i); b[i]->Release(); } }
    if (g_reqValid && g_reqBlend) { D3D11_BLEND_DESC bd{}; g_reqBlend->GetDesc(&bd); const auto& t = bd.RenderTarget[0];
        fprintf(g_txt, "  blend %d c %d/%d/%d a %d/%d m %x\n", (int)t.BlendEnable, (int)t.SrcBlend, (int)t.DestBlend, (int)t.BlendOp, (int)t.SrcBlendAlpha, (int)t.DestBlendAlpha, (unsigned)t.RenderTargetWriteMask); }
    ID3D11ShaderResourceView* sv[4] = {}; c->PSGetShaderResources(0, 4, sv);
    ID3D11SamplerState* sm[4] = {}; c->PSGetSamplers(0, 4, sm);
    for (int i = 0; i < 4; ++i)
    {
        if (sm[i]) { D3D11_SAMPLER_DESC sd{}; sm[i]->GetDesc(&sd); fprintf(g_txt, "  sampler %d filter %d address %d/%d\n", i, (int)sd.Filter, (int)sd.AddressU, (int)sd.AddressV); sm[i]->Release(); }
        if (!sv[i]) continue;
        ID3D11Resource* r = nullptr; sv[i]->GetResource(&r);
        D3D11_SHADER_RESOURCE_VIEW_DESC vd{}; sv[i]->GetDesc(&vd);
        if (r)
        {
            bool seen = false; for (int k = 0; k < g_seenN; ++k) seen |= g_seen[k] == r;
            char note[96] = "saved before";
            if (!seen && g_seenN < 96) { g_seen[g_seenN++] = r; wchar_t p[MAX_PATH]; swprintf_s(p, L"%stex_%p.dds", g_out, (void*)r); save_tex(c, r, p, note, sizeof note); }
            fprintf(g_txt, "  t%d tex_%p view fmt %d | %s\n", i, (void*)r, (int)vd.Format, note);
            r->Release();
        }
        sv[i]->Release();
    }
    fflush(g_txt);
}
// ---------------------------------------------------------------------------------------------------------------------------
// HDRET S3a 2026-12-11: the reticle drawn from 8x redraws (tools/hdret_make.py + hdret_pack.py -> akn\hd\). The reticle is ONE batched
// Scaleform draw (vs 05154232f7872d0d) whose 7 entries each read a rectangle of the HUD atlas (2048x1984 BC3) through their TEXGEN rows
// (cb0 rows 14 + 6e + 4 / + 5, uv = dot(pos, row)). In the marker layer's per-marker copy of the constants (mk_eye_exec), each kept entry's
// rectangle is matched to a known atlas piece and its rows are rewritten to read the same piece from our 2048x2048 sheet (8x, mipmapped),
// which is bound at PS t0 for that draw only. Any kept entry that matches nothing = the draw is left exactly as the game made it.
// Switch "hdret 0|1" (default 1). Atlas pieces / sheet places: akn\hd\hdret_manifest.txt.
volatile LONG g_on = 1, g_tolx10 = 15;
struct Piece { char name[16]; int ax0, ay0, ax1, ay1, sx, sy, sw, sh; };
Piece g_pc[16] = {}; int g_npc = 0;
int g_loadState = 0;   // 0 not tried, 1 loaded, -1 failed
ID3D11ShaderResourceView* g_sheet = nullptr; UINT g_shW = 0, g_shH = 0;
ID3D11Resource* g_atlas = nullptr;   // the HUD atlas seen at t0 (checked by its size / format once per new pointer)
void* g_notAtlas[8] = {}; int g_notAtlasN = 0;
volatile LONG c_swaps = 0, c_unmatched = 0, c_whyLeft = 6;
const unsigned long long kVsRet = 0x05154232f7872d0dull;
// RB (S3b, detection only in this build): the plate draw's glyph-cache slot, read back a few frames later and compared to the game's own
// rasterised RB (akn\hd\hdret_rb_ref.r8).
const unsigned long long kVsTxt = 0x91e2b2225bf3ea04ull;
std::vector<BYTE> g_rbRef; UINT g_rbRefW = 0, g_rbRefH = 0;
ID3D11Resource* g_cache = nullptr;
struct RbRead { ID3D11Buffer* vb = nullptr; ID3D11Buffer* ib = nullptr; LONG seq = 0; UINT stride = 0; bool busy = false; };
RbRead g_rr[4]; int g_rrTurn = 0;
ID3D11Texture2D* g_slotSt = nullptr; bool g_slotBusy = false; LONG g_slotSeq = 0; int g_slotX = -1, g_slotY = -1, g_slotW = 0, g_slotH = 0;
int g_rbX = -1, g_rbY = -1, g_rbW = 0, g_rbH = 0; float g_rbScore = -1.0f; volatile LONG g_rbVerified = 0, c_rbReads = 0, c_rbSlotChecks = 0;
LONG g_lastRbLog = -1000;

bool read_file(const wchar_t* name, std::vector<BYTE>& out)
{
    wchar_t p[MAX_PATH]; swprintf_s(p, L"%shd\\%s", g_dir, name); FILE* f = nullptr; out.clear();
    if (_wfopen_s(&f, p, L"rb") != 0 || !f) return false;
    fseek(f, 0, SEEK_END); const long n = ftell(f); fseek(f, 0, SEEK_SET);
    if (n > 0) { out.resize((size_t)n); if (fread(out.data(), 1, (size_t)n, f) != (size_t)n) out.clear(); }
    fclose(f); return !out.empty();
}
void save_shaders()
{   // the reticle / RB shaders' code, for the RB wrapper (akvr_shader_save = DIAGKIT export of AKVR's dinput8)
    using SaveFn = int (*)(unsigned long long, const wchar_t*);
    HMODULE hm = GetModuleHandleW(L"dinput8.dll"); SaveFn sv = hm ? (SaveFn)GetProcAddress(hm, "akvr_shader_save") : nullptr;
    const unsigned long long hs[4] = { 0x05154232f7872d0dull, 0xa0ef58f9b3c0f46aull, 0x91e2b2225bf3ea04ull, 0x3ce3aa6b34037e95ull };
    const wchar_t* kind[4] = { L"vs", L"ps", L"vs", L"ps" };
    int ok = 0;
    for (int i = 0; i < 4; ++i) { wchar_t p[MAX_PATH]; swprintf_s(p, L"%shd\\%016llx-%s.txt", g_dir, hs[i], kind[i]); ok += sv ? (sv(hs[i], p) ? 1 : 0) : 0; }
    logf("HDRET: shader code saved %d of 4 (akn\\hd\\; export %s)", ok, sv ? "found" : "NOT found");
}
bool load()
{
    if (g_loadState) return g_loadState > 0;
    g_loadState = -1;
    if (!g_dev) return false;
    std::vector<BYTE> man, sh;
    if (!read_file(L"hdret_manifest.txt", man) || !read_file(L"hdret_sheet.rgba", sh) || sh.size() < 8) { logf("===== HDRET: could NOT load akn\\hd\\ (manifest / sheet missing) - reticle stays the game's ====="); return false; }
    man.push_back(0);
    for (char* ln = (char*)man.data(); ln && *ln; )
    {
        char* nx = strchr(ln, '\n'); if (nx) *nx++ = 0;
        Piece p{}; if (g_npc < 16 && sscanf_s(ln, "piece %15s %d %d %d %d %d %d %d %d", p.name, (unsigned)sizeof p.name, &p.ax0, &p.ay0, &p.ax1, &p.ay1, &p.sx, &p.sy, &p.sw, &p.sh) == 9) g_pc[g_npc++] = p;
        ln = nx;
    }
    const UINT w = ((const UINT*)sh.data())[0], h = ((const UINT*)sh.data())[1];
    if (!g_npc || (size_t)w * h * 4 + 8 != sh.size()) { logf("===== HDRET: could NOT load: %d pieces, sheet %ux%u (%zu bytes) ====", g_npc, w, h, sh.size()); return false; }
    D3D11_TEXTURE2D_DESC d{}; d.Width = w; d.Height = h; d.MipLevels = 0; d.ArraySize = 1; d.Format = DXGI_FORMAT_R8G8B8A8_UNORM; d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET; d.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
    ID3D11Texture2D* t = nullptr;
    if (FAILED(g_dev->CreateTexture2D(&d, nullptr, &t)) || !t || FAILED(g_dev->CreateShaderResourceView(t, nullptr, &g_sheet)) || !g_sheet)
    { if (t) t->Release(); logf("===== HDRET: could NOT create the sheet texture ====="); return false; }
    g_gameCtx->UpdateSubresource(t, 0, nullptr, sh.data() + 8, w * 4, 0);
    g_gameCtx->GenerateMips(g_sheet);
    t->Release(); g_shW = w; g_shH = h;
    std::vector<BYTE> ref;
    if (read_file(L"hdret_rb_ref.r8", ref) && ref.size() > 8)
    { g_rbRefW = ((const UINT*)ref.data())[0]; g_rbRefH = ((const UINT*)ref.data())[1]; if ((size_t)g_rbRefW * g_rbRefH + 8 == ref.size()) g_rbRef.assign(ref.begin() + 8, ref.end()); }
    logf("HDRET loaded: %d reticle pieces, sheet %ux%u mipmapped; RB reference %ux%u %s", g_npc, w, h, g_rbRefW, g_rbRefH, g_rbRef.empty() ? "MISSING" : "ok");
    save_shaders();
    g_loadState = 1; return true;
}
bool is_atlas(ID3D11Resource* r)
{
    if (!r) return false; if (r == g_atlas) return true;
    for (int i = 0; i < g_notAtlasN; ++i) if (g_notAtlas[i] == r) return false;
    D3D11_RESOURCE_DIMENSION dim; r->GetType(&dim); bool ok = false;
    if (dim == D3D11_RESOURCE_DIMENSION_TEXTURE2D) { D3D11_TEXTURE2D_DESC d{}; ((ID3D11Texture2D*)r)->GetDesc(&d); ok = d.Width == 2048 && d.Height == 1984 && (d.Format == DXGI_FORMAT_BC3_UNORM || d.Format == DXGI_FORMAT_BC3_TYPELESS); }
    if (ok) { g_atlas = r; return true; }
    g_notAtlas[g_notAtlasN++ & 7] = r; if (g_notAtlasN > 8) g_notAtlasN = 8; return false;
}
// Called with the marker copy of the reticle batch's constants (f = float rows, bytes). true = rows rewritten, bind the sheet.
bool remap(ID3D11DeviceContext* c, float* f, UINT bytes)
{
    if (!g_on || !load()) return false;
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr);
    const unsigned long long vh = vs && p_shHash ? sh_hash_c(vs) : 0; if (vs) vs->Release();
    if (vh != kVsRet) return false;
    ID3D11ShaderResourceView* sv = nullptr; c->PSGetShaderResources(0, 1, &sv);
    ID3D11Resource* r = nullptr; if (sv) { sv->GetResource(&r); sv->Release(); }
    const bool atlas = is_atlas(r); if (r) r->Release();
    if (!atlas) return false;
    const int nrows = (int)(bytes / 16), ne = (nrows - 14) / 6;
    const float tol = g_tolx10 / 10.0f;
    int match[64]; int used = 0;
    for (int e = 0; e < ne && e < 64; ++e)
    {
        match[e] = -1;
        const float* P = f + (14 + 6 * e + 2) * 4; const float* T = f + (14 + 6 * e + 4) * 4;
        bool live = false; for (int i = 0; i < 8; ++i) live |= P[i] != 0.0f;
        if (!live) continue;   // left out of this copy
        float u0 = 1e9f, u1 = -1e9f, v0 = 1e9f, v1 = -1e9f;
        for (int k = 0; k < 4; ++k)
        {
            const float x = (k & 1) ? 32765.0f : -32765.0f, y = (k & 2) ? 32765.0f : -32765.0f;
            const float u = (T[0] * x + T[1] * y + T[3]) * 2048.0f, v = (T[4] * x + T[5] * y + T[7]) * 1984.0f;
            u0 = u < u0 ? u : u0; u1 = u > u1 ? u : u1; v0 = v < v0 ? v : v0; v1 = v > v1 ? v : v1;
        }
        for (int p = 0; p < g_npc && match[e] < 0; ++p)
        {
            const Piece& q = g_pc[p];
            if (u0 >= q.ax0 - tol && u1 <= q.ax1 + tol && v0 >= q.ay0 - tol && v1 <= q.ay1 + tol && (u1 - u0) > 0.7f * (q.ax1 - q.ax0) && (v1 - v0) > 0.7f * (q.ay1 - q.ay0)) match[e] = p;
        }
        if (match[e] < 0)
        {
            InterlockedIncrement(&c_unmatched);
            if (InterlockedDecrement(&c_whyLeft) >= 0) logf("HDRET: reticle entry %d reads atlas rect %.1f,%.1f - %.1f,%.1f (no piece) - draw left as the game's", e, u0, v0, u1, v1);
            return false;
        }
        ++used;
    }
    if (!used) return false;
    for (int e = 0; e < ne && e < 64; ++e)
    {
        if (match[e] < 0) continue;
        const Piece& q = g_pc[match[e]];
        float* T = f + (14 + 6 * e + 4) * 4;
        // atlas px -> sheet px: s = sheet0 + (px - crop0) * 8 ; as a texcoord: u_s = u * (2048 * 8 / W) + (sx - ax0 * 8) / W
        const float su = 2048.0f * 8.0f / g_shW, sv2 = 1984.0f * 8.0f / g_shH;
        for (int i = 0; i < 4; ++i) { T[i] *= su; T[4 + i] *= sv2; }
        T[3] += (q.sx - q.ax0 * 8.0f) / g_shW; T[7] += (q.sy - q.ay0 * 8.0f) / g_shH;
    }
    if ((InterlockedIncrement(&c_swaps) % 900) == 1) logf("HDRET: reticle drawn from the 8x sheet (%ld draws so far, %d pieces this draw; unmatched draws %ld)", c_swaps, used, c_unmatched);
    return true;
}
void bind(ID3D11DeviceContext* c, ID3D11ShaderResourceView** old) { *old = nullptr; c->PSGetShaderResources(0, 1, old); c->PSSetShaderResources(0, 1, &g_sheet); }
void unbind(ID3D11DeviceContext* c, ID3D11ShaderResourceView* old) { c->PSSetShaderResources(0, 1, &old); if (old) old->Release(); }

// RB detection (S3b-0): a marker-layer text draw of one quad reading the glyph cache -> copy its 4 vertices + 6 indices to a staging pair;
// read them back 3 HUD frames later (never waits: DO_NOT_WAIT), take the UV rectangle; if its size is the RB slot's, read that slot of the
// cache back the same way and compare it with the reference. Logged on every change of slot / verdict.
bool is_cache(ID3D11Resource* r)
{
    if (!r) return false; if (r == g_cache) return true;
    D3D11_RESOURCE_DIMENSION dim; r->GetType(&dim); if (dim != D3D11_RESOURCE_DIMENSION_TEXTURE2D) return false;
    D3D11_TEXTURE2D_DESC d{}; ((ID3D11Texture2D*)r)->GetDesc(&d);
    if (d.Width == 1024 && d.Height == 1024 && (d.Format == DXGI_FORMAT_R8_UNORM || d.Format == DXGI_FORMAT_A8_UNORM)) { g_cache = r; return true; }
    return false;
}
void rb_poll(ID3D11DeviceContext* c)
{
    for (auto& q : g_rr)
    {
        if (!q.busy || g_hudSeq - q.seq < 3) continue;
        D3D11_MAPPED_SUBRESOURCE mv{}, mi{};
        if (FAILED(c->Map(q.vb, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mv))) continue;
        if (FAILED(c->Map(q.ib, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mi))) { c->Unmap(q.vb, 0); continue; }
        const USHORT* ix = (const USHORT*)mi.pData; bool ok = true; for (int i = 0; i < 6; ++i) ok &= ix[i] < 4;
        float u0 = 9, u1 = -9, v0 = 9, v1 = -9;
        if (ok) for (int k = 0; k < 4; ++k) { const float* uv = (const float*)((const BYTE*)mv.pData + k * q.stride + 4); u0 = uv[0] < u0 ? uv[0] : u0; u1 = uv[0] > u1 ? uv[0] : u1; v0 = uv[1] < v0 ? uv[1] : v0; v1 = uv[1] > v1 ? uv[1] : v1; }
        c->Unmap(q.ib, 0); c->Unmap(q.vb, 0); q.busy = false; InterlockedIncrement(&c_rbReads);
        if (!ok) continue;
        const int x = (int)floorf(u0 * 1024 + 0.5f), y = (int)floorf(v0 * 1024 + 0.5f), w = (int)floorf(u1 * 1024 + 0.5f) - x, h = (int)floorf(v1 * 1024 + 0.5f) - y;
        if (w != (int)g_rbRefW || h != (int)g_rbRefH) continue;   // another glyph size (the shadow quad, other prompts)
        if ((x != g_rbX || y != g_rbY || g_hudSeq - g_slotSeq > 60) && !g_slotBusy && g_slotSt && g_cache)   // new slot, or re-check once a second
        {   // a new candidate slot: read its pixels
            const D3D11_BOX b{ (UINT)x, (UINT)y, 0, (UINT)(x + w), (UINT)(y + h), 1 };
            c->CopySubresourceRegion(g_slotSt, 0, 0, 0, 0, g_cache, 0, &b);
            g_slotBusy = true; g_slotSeq = g_hudSeq; g_slotX = x; g_slotY = y; g_slotW = w; g_slotH = h;
        }
    }
    if (g_slotBusy && g_hudSeq - g_slotSeq >= 3)
    {
        D3D11_MAPPED_SUBRESOURCE m{};
        if (SUCCEEDED(c->Map(g_slotSt, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m)))
        {
            double s = 0; for (int y = 0; y < g_slotH; ++y) for (int x = 0; x < g_slotW; ++x) s += abs((int)((const BYTE*)m.pData)[y * m.RowPitch + x] - (int)g_rbRef[y * g_rbRefW + x]);
            c->Unmap(g_slotSt, 0); g_slotBusy = false; InterlockedIncrement(&c_rbSlotChecks);
            const float score = (float)(s / (g_slotW * g_slotH));
            const LONG ver = score < 6.0f ? 1 : 0;
            if (g_slotX != g_rbX || g_slotY != g_rbY || ver != g_rbVerified)
                logf("HDRET RB: plate slot %d,%d %dx%d in the glyph cache, mean difference to the reference %.2f / 255 -> %s", g_slotX, g_slotY, g_slotW, g_slotH, score, ver ? "RB verified" : "not RB");
            g_rbX = g_slotX; g_rbY = g_slotY; g_rbW = g_slotW; g_rbH = g_slotH; g_rbScore = score; InterlockedExchange(&g_rbVerified, ver);
        }
    }
}
void rb_note(ID3D11DeviceContext* c, int mk, int api, UINT n, UINT s0)
{
    if (!g_on || mk == 0 || api != 1 || n != 6 || c != g_gameCtx || tl_inEyeRender || g_rbRef.empty() || g_loadState <= 0) return;
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr);
    const unsigned long long vh = vs && p_shHash ? sh_hash_c(vs) : 0; if (vs) vs->Release();
    if (vh != kVsTxt) return;
    ID3D11ShaderResourceView* sv = nullptr; c->PSGetShaderResources(0, 1, &sv);
    ID3D11Resource* r = nullptr; if (sv) { sv->GetResource(&r); sv->Release(); }
    const bool cache = is_cache(r); if (r) r->Release();
    if (!cache) return;
    if (!g_slotSt) { D3D11_TEXTURE2D_DESC d{}; d.Width = 64; d.Height = 64; d.MipLevels = 1; d.ArraySize = 1; d.Format = DXGI_FORMAT_R8_UNORM; d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_STAGING; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                     D3D11_TEXTURE2D_DESC cd{}; ((ID3D11Texture2D*)g_cache)->GetDesc(&cd); d.Format = cd.Format; g_dev->CreateTexture2D(&d, nullptr, &g_slotSt); }
    rb_poll(c);
    RbRead& q = g_rr[g_rrTurn & 3];
    if (q.busy) return;   // all four in flight: skip this one
    ++g_rrTurn;
    if (!q.vb) { D3D11_BUFFER_DESC d{}; d.ByteWidth = 128; d.Usage = D3D11_USAGE_STAGING; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ; g_dev->CreateBuffer(&d, nullptr, &q.vb); d.ByteWidth = 16; g_dev->CreateBuffer(&d, nullptr, &q.ib); }
    if (!q.vb || !q.ib) return;
    ID3D11Buffer* vb = nullptr; UINT stride = 0, voff = 0; c->IAGetVertexBuffers(0, 1, &vb, &stride, &voff);
    ID3D11Buffer* ib = nullptr; DXGI_FORMAT ifmt{}; UINT ioff = 0; c->IAGetIndexBuffer(&ib, &ifmt, &ioff);
    if (vb && ib && stride == 20 && ifmt == DXGI_FORMAT_R16_UINT)
    {
        const D3D11_BOX bv{ voff, 0, 0, voff + 4 * stride, 1, 1 }; c->CopySubresourceRegion(q.vb, 0, 0, 0, 0, vb, 0, &bv);
        const D3D11_BOX bi{ ioff + s0 * 2, 0, 0, ioff + s0 * 2 + 12, 1, 1 }; c->CopySubresourceRegion(q.ib, 0, 0, 0, 0, ib, 0, &bi);
        q.stride = stride; q.seq = g_hudSeq; q.busy = true;
    }
    if (vb) vb->Release(); if (ib) ib->Release();
}

// HDRET S3b 2026-12-11: RB from the font's own outline. The text pixel shader 3ce3aa6b34037e95 (saved akn\hd\, H1 launch) is
//   o.rgb = exp(log(saturate(col.rgb)) * cb0[7].x); o.a = t0.Sample(s0, uv).r * col.a
// Our copy reads the 8x outline (t12) where uv lies inside the verified RB slot (cb12), the glyph cache everywhere else - so any other
// glyph in the same draw (or a slot the cache reused) is drawn exactly as before. Bound only for marker-layer quads of the text VS with
// that PS while the slot is verified; restored when the draw call returns (RbSwap). Switch "hdret rb 0|1" (default 1).
volatile LONG g_rbOn = 1, c_rbSwaps = 0;
// RBSOFT (JJ 2026-12-11 HS2: the outline RB "looked a bit aliased"): our own trilinear sampler (s12, no LOD clamp) + a live mip bias
// "hdret rb soft <tenths>" (default 5 = half a mip softer: the edge spreads over ~1.4 HUD pixels instead of 1).
volatile LONG g_rbSoftX10 = 5; int g_rbCbSoft = -999; ID3D11SamplerState* g_rbSmp = nullptr;
ID3D11PixelShader* g_rbPs = nullptr; ID3D11ShaderResourceView* g_rbSrv = nullptr; ID3D11Buffer* g_rbCb = nullptr;
int g_rbCbX = -1, g_rbCbY = -1; int g_rbBuild = 0;   // 0 not tried, 1 ok, -1 failed
const unsigned long long kPsTxt = 0x3ce3aa6b34037e95ull;
bool rb_build()
{
    if (g_rbBuild) return g_rbBuild > 0;
    g_rbBuild = -1;
    std::vector<BYTE> hd; if (!read_file(L"hdret_rb_hd.r8", hd) || hd.size() < 8) { logf("===== HDRET RB: could NOT load hdret_rb_hd.r8 ====="); return false; }
    const UINT w = ((const UINT*)hd.data())[0], h = ((const UINT*)hd.data())[1];
    if ((size_t)w * h + 8 != hd.size()) return false;
    D3D11_TEXTURE2D_DESC d{}; d.Width = w; d.Height = h; d.MipLevels = 0; d.ArraySize = 1; d.Format = DXGI_FORMAT_R8_UNORM; d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET; d.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
    ID3D11Texture2D* t = nullptr;
    if (FAILED(g_dev->CreateTexture2D(&d, nullptr, &t)) || !t || FAILED(g_dev->CreateShaderResourceView(t, nullptr, &g_rbSrv))) { if (t) t->Release(); logf("===== HDRET RB: could NOT create the outline texture ====="); return false; }
    g_gameCtx->UpdateSubresource(t, 0, nullptr, hd.data() + 8, w, 0); g_gameCtx->GenerateMips(g_rbSrv); t->Release();
    D3D11_BUFFER_DESC bd{}; bd.ByteWidth = 32; bd.Usage = D3D11_USAGE_DEFAULT; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(g_dev->CreateBuffer(&bd, nullptr, &g_rbCb))) return false;
    D3D11_SAMPLER_DESC sd{}; sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR; sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sd.MaxLOD = D3D11_FLOAT32_MAX; sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
    if (FAILED(g_dev->CreateSamplerState(&sd, &g_rbSmp))) { logf("===== HDRET RB: could NOT create the sampler ====="); return false; }
    static const char src[] =
        "cbuffer G : register(b0) { float4 g[8]; };\n"
        "cbuffer H : register(b12) { float4 slot; float4 opt; };\n"
        "Texture2D t0 : register(t0); Texture2D thd : register(t12); SamplerState s0 : register(s0); SamplerState s12 : register(s12);\n"
        "float4 main(float2 uv : TEXCOORD0, float4 col : COLOR0) : SV_Target {\n"
        "  float a0 = t0.Sample(s0, uv).r;\n"
        "  float a1 = thd.SampleBias(s12, (uv - slot.xy) / (slot.zw - slot.xy), opt.x).r;\n"
        "  bool inside = all(uv >= slot.xy) && all(uv <= slot.zw);\n"
        "  return float4(exp(log(saturate(col.rgb)) * g[7].x), (inside ? a1 : a0) * col.a); }\n";
    using CompileFn = HRESULT(WINAPI*)(LPCVOID, SIZE_T, LPCSTR, const void*, void*, LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);
    HMODULE dc = LoadLibraryW(L"d3dcompiler_47.dll"); CompileFn cf = dc ? (CompileFn)GetProcAddress(dc, "D3DCompile") : nullptr;
    ID3DBlob* b = nullptr; ID3DBlob* err = nullptr;
    if (!cf || FAILED(cf(src, sizeof src - 1, "akn_hdret_rb", nullptr, nullptr, "main", "ps_5_0", 0, 0, &b, &err)) || !b || FAILED(g_dev->CreatePixelShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &g_rbPs)))
    { logf("===== HDRET RB: could NOT build the pixel shader: %s =====", err ? (const char*)err->GetBufferPointer() : "no compiler"); if (b) b->Release(); if (err) err->Release(); return false; }
    b->Release(); if (err) err->Release();
    logf("HDRET RB: outline %ux%u (mipmapped) + pixel shader ready", w, h);
    g_rbBuild = 1; return true;
}
struct RbSwap
{
    ID3D11DeviceContext* c = nullptr; ID3D11PixelShader* ops = nullptr; ID3D11ShaderResourceView* osrv = nullptr; ID3D11Buffer* ocb = nullptr; ID3D11SamplerState* osm = nullptr; bool on = false;
    RbSwap(ID3D11DeviceContext* cx, int mk, UINT n)
    {
        if (!g_on || !g_rbOn || !g_rbVerified || mk == 0 || n != 6 || cx != g_gameCtx || tl_inEyeRender || g_loadState <= 0) return;
        ID3D11PixelShader* ps = nullptr; cx->PSGetShader(&ps, nullptr, nullptr);
        const unsigned long long ph = ps && p_shHash ? sh_hash_c(ps) : 0;
        if (ph != kPsTxt) { if (ps) ps->Release(); return; }
        ID3D11ShaderResourceView* sv = nullptr; cx->PSGetShaderResources(0, 1, &sv);
        ID3D11Resource* r = nullptr; if (sv) { sv->GetResource(&r); sv->Release(); }
        const bool cache = r && r == g_cache; if (r) r->Release();
        if (!cache || !rb_build()) { if (ps) ps->Release(); return; }
        if (g_rbCbX != g_rbX || g_rbCbY != g_rbY || g_rbCbSoft != g_rbSoftX10)
        {   // the slot's texcoord rectangle + the softness bias (RBSOFT)
            const float s[8] = { g_rbX / 1024.0f, g_rbY / 1024.0f, (g_rbX + g_rbW) / 1024.0f, (g_rbY + g_rbH) / 1024.0f, g_rbSoftX10 / 10.0f, 0, 0, 0 };
            o_UpdSub(cx, g_rbCb, 0, nullptr, s, 0, 0); g_rbCbX = g_rbX; g_rbCbY = g_rbY; g_rbCbSoft = g_rbSoftX10;
        }
        c = cx; ops = ps; cx->PSGetShaderResources(12, 1, &osrv); cx->PSGetConstantBuffers(12, 1, &ocb); cx->PSGetSamplers(12, 1, &osm);
        cx->PSSetShader(g_rbPs, nullptr, 0); cx->PSSetShaderResources(12, 1, &g_rbSrv); cx->PSSetConstantBuffers(12, 1, &g_rbCb); cx->PSSetSamplers(12, 1, &g_rbSmp);
        on = true; InterlockedIncrement(&c_rbSwaps);
    }
    ~RbSwap()
    {
        if (!on) return;
        c->PSSetShader(ops, nullptr, 0); c->PSSetShaderResources(12, 1, &osrv); c->PSSetConstantBuffers(12, 1, &ocb); c->PSSetSamplers(12, 1, &osm);
        if (ops) ops->Release(); if (osrv) osrv->Release(); if (ocb) ocb->Release(); if (osm) osm->Release();
    }
};

bool cmd(const char* line)
{
    int v = 0;
    if (sscanf_s(line, "hdret rb soft %d", &v) == 1) { InterlockedExchange(&g_rbSoftX10, v < -10 ? -10 : (v > 30 ? 30 : v)); logf("command: HDRET rb soft %ld (RB outline mip bias %.1f: 0 = sharpest, higher = softer edge)", g_rbSoftX10, g_rbSoftX10 / 10.0f); return true; }
    if (sscanf_s(line, "hdret rb %d", &v) == 1) { InterlockedExchange(&g_rbOn, v ? 1 : 0); logf("command: HDRET rb %d (RB from the font's own outline; swaps so far %ld)", v ? 1 : 0, c_rbSwaps); return true; }
    if (sscanf_s(line, "hddump %d", &v) == 1) { g_seq = -1; InterlockedExchange(&g_frames, v < 1 ? 1 : (v > 8 ? 8 : v)); logf("command: HDRET dump of the next %ld HUD frames (marker-layer draws + reticle / RB shaders)", g_frames); return true; }
    if (sscanf_s(line, "hdret tol %d", &v) == 1) { InterlockedExchange(&g_tolx10, v * 10); logf("command: HDRET atlas rect tolerance %d px", v); return true; }
    if (strncmp(line, "hdret why", 9) == 0) { InterlockedExchange(&c_whyLeft, 6); logf("command: HDRET logs the next 6 unmatched reticle entries"); return true; }
    if (strncmp(line, "hdret stat", 10) == 0) { logf("HDRET stat: on %ld, loaded %d, reticle swaps %ld, unmatched %ld | RB read-backs %ld, slot checks %ld, slot %d,%d %dx%d score %.2f verified %ld | RB outline swaps %ld (rb %ld)", g_on, g_loadState, c_swaps, c_unmatched, c_rbReads, c_rbSlotChecks, g_rbX, g_rbY, g_rbW, g_rbH, g_rbScore, g_rbVerified, c_rbSwaps, g_rbOn); return true; }
    if (sscanf_s(line, "hdret %d", &v) == 1) { InterlockedExchange(&g_on, v ? 1 : 0); logf("command: HDRET %d (reticle drawn from the 8x redraws)", v ? 1 : 0); return true; }
    return false;
}
}   // namespace hdret
