// RECON (2026-12-06) - "fast AER": one eye drawn per frame, the other REBUILT from it before DLSS (Stereo_Recon_v2 AER-infill,
// akvr_native/NOTES.md "RECON"). Ported from ACODVR src/recon.cpp (itself a port of GOTGVR 0.7.29-0.7.32, GPL-3.0), adapted to AK:
// standard depth (ndc z = d, NdcZ), UE3 units (cm: LF clamp distances scaled by Opt4.w), full view matrices with translation
// (made relative to the drawn eye here, in double), the game's window buffer copied first (it has no shader view).
// Infill order (PDF Part 12): 1 drawn eye moved by depth (forward splat + RIM 3 + boundary clean 2), 2 the rebuilt eye's own last
// real frame placed with its own depth (4 fixed-point steps), 3 LF match from that frame, 4 GAPFILL 3 (background beside the gap,
// 6 taps: GOTGVR's tile pass runs only in its centre-view mode), 5 edge fill past the drawn view.
// RECONPOST (2026-12-10, NOTES "RECONPOST"): `recon post 1` rebuilds AFTER DLSS instead - only the drawn eye is DLSS'd, the other eye is
// rebuilt at headset size from that DLSS picture + the render-size depth (Invisible_Infill ch. 6: key map at the depth's size); presets
// `recon preset 0..3` (Custom / Best picture / Balanced / Fastest).
#include <d3d11_1.h>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include "dlss.h"
void akn_log(const char* fmt, ...);
#define logf akn_log

namespace {
const char kHlsl[] = R"HLSL(
#pragma pack_matrix(row_major)
Texture2D<float>  DepthD : register(t0);   // drawn eye's depth (reversed-infinite: d = near / distance; ndc z = 1 - d)
Texture2D<float4> SceneD : register(t1);   // drawn eye's DLSS picture (no HUD), headset size
Texture2D<float>  DepthH : register(t2);   // rebuilt eye's own last real depth
Texture2D<float4> HistC  : register(t3);   // rebuilt eye's own last real picture
Texture2D<float4> LfIn   : register(t4);   // low-frequency match map (1/16)
RWTexture2D<uint> Nearest : register(u0);  // key map at the depth's size: nearest distance (clip w of the rebuilt eye) or NONE
RWTexture2D<unorm float4> Out : register(u1);
RWByteAddressBuffer Counters : register(u2);
RWTexture2D<float4> LfOut : register(u3);
RWTexture2D<float> OutDepth : register(u4);   // RECON5 before-DLSS: the rebuilt eye's depth (game convention d = near / distance)
SamplerState Lin : register(s0);
cbuffer C : register(b0) {
    float4x4 ClipToWorld;     // drawn clip (ndc, 1 - d, 1) -> world relative to the drawn eye
    float4x4 WorldToOther;    // world relative to the drawn eye -> rebuilt eye clip
    float4x4 OtherToDrawn;    // rebuilt clip -> drawn clip
    float4x4 OtherToHistory;  // rebuilt clip -> the rebuilt eye's last real frame's clip
    float4x4 HistoryToOther;  // and back
    float4 KSz;     // key map (= drawn depth) w, h, 1/w, 1/h
    float4 OutSz;   // rebuilt eye w, h, 1/w, 1/h
    float4 Z;       // ndc z = Z.x + Z.y / w (this lens); Z.z gap reach (key px); Z.w history on
    float4 HZ;      // history lens a, b; history depth w, h
    float4 Opt;     // debug, close-object limit (m), edge-colour rule, hole rule
    float4 Opt2;    // count this frame, lf match on, lf map valid, write OutDepth
    float4 Opt3;    // y: RIM px - background pixels this close to a much nearer surface are not moved (they carry its soft edge / halo)
                    // x: GAPFILL: 0 old (picture at the hidden point = the occluder's colour), 1 background beside the gap, 2 mirrored background
    float4 Opt4;    // 0.7.29 upgrade: x LF clamp grows for near surfaces (0.7.16), y boundary cleaning (0.6.65), z history sharpness (0..1), w world units per metre (AK 100)
    float4 Opt5;    // GOTGVR 0.7.32 port: x edge fill past the drawn view (0.6.83/0.6.88), y its period (drawn-view uv), z edge guard (key px), w depth reversed
    float4 Opt6;    // FPARMS (Invisible_Infill 0.7.75): x MOVED - eye history the drawn eye sees PAST is refused (5 SeenPast), y SHINE-through (7.3)
                    // z RECONPOST: history landing tolerance in rebuilt-eye px (0.75 history-depth px; = 0.75 when all sizes match)
    float4 Opt7;    // LENSPAIR: xy history uv per rebuilt-eye uv (the history's lens over this eye's; 1 when the lens is unchanged)
};
static const uint NONE = 0xFFFFFFFFu;
// AKN: depth buffer -> ndc z. Opt5.w 1 = reversed buffer (Odyssey: ndc = 1 - d), 0 = standard (Arkham Knight: ndc = d)
float NdcZ(float raw) { return Opt5.w > 0.5 ? 1.0 - raw : raw; }

float2 ClipUv(float4 c) { return c.xy / c.w * float2(0.5, -0.5) + 0.5; }
bool Inside(float2 u) { return u.x >= 0.0 && u.y >= 0.0 && u.x <= 1.0 && u.y <= 1.0; }
// a point of the rebuilt eye at (uv, distance = its clip w) in that eye's clip space (divided by w)
float4 PointAt(float2 uv, float dist) { return float4(uv * float2(2, -2) + float2(-1, 1), dist >= 1e29 ? Z.x : Z.x + Z.y / max(dist, 1e-6), 1.0); }
// 6.5: the history point's OWN clip w from its depth - times the ratio HistoryToOther returns it is a real distance
float HistW(float hd) { float q = hd - HZ.x; return abs(q) > 1e-9 ? min(abs(HZ.y / q), 1e30) : 1e30; }

float DpD(int2 p) { p = clamp(p, int2(0, 0), int2(KSz.xy) - 1); return NdcZ(DepthD.Load(int3(p, 0))); }
float4 WPt(int2 p) {
    float2 ndc = float2((p.x + 0.5) * KSz.z, (p.y + 0.5) * KSz.w) * float2(2, -2) + float2(-1, 1);
    float4 w = mul(float4(ndc, DpD(p), 1.0), ClipToWorld);
    return w * sign(w.w + 1e-30);     // w >= 0; w = 0 is a direction (sky at infinity)
}
float WAt(int2 p) { return abs(WPt(p).w); }   // 1 / distance (order only)
float DistAt(int2 p) { float4 w = WPt(p); return w.w > 1e-20 ? length(w.xyz / w.w) : 1e30; }   // metres
float3 PicAt(int2 p) { return SceneD.SampleLevel(Lin, (float2(p) + 0.5) * KSz.zw, 0).rgb; }

void Splat(float4 wp) {
    float4 oc = mul(wp, WorldToOther);
    if (oc.w <= 1e-9) return;                           // behind the rebuilt eye
    float dist = wp.w > 1e-20 ? oc.w / wp.w : 1e30;    // the rebuilt eye's clip w (distance along its axis)
    float2 px = ClipUv(oc) * KSz.xy;
    uint key = asuint(min(dist, 1e30)), was;
    int2 q0 = int2(floor(px - 0.5));                    // 8.2: full 2 x 2 (the key map is the depth's size)
    [unroll] for (int j = 0; j < 4; j++) {
        int2 q = q0 + int2(j & 1, j >> 1);
        if (q.x >= 0 && q.y >= 0 && q.x < (int)KSz.x && q.y < (int)KSz.y) InterlockedMin(Nearest[q], key, was);
    }
}

// ---- 8: forward pass, one thread per drawn depth pixel
[numthreads(16, 8, 1)] void forward(uint3 t : SV_DispatchThreadID) {
    if (t.x >= (uint)KSz.x || t.y >= (uint)KSz.y) return;
    int2 p = int2(t.xy);
    float4 wp = WPt(p);
    float wc = abs(wp.w);
    if (Opt3.y > 0.5) {   // RIM (2026-12-05, JJ: fringe at the OUTER edge of the history strip = the drawn eye's halo pixels moved as background)
        int r = (int)Opt3.y;
        [loop] for (int i = 1; i <= r; i++) {
            float wn = max(max(WAt(p + int2(-i, 0)), WAt(p + int2(i, 0))), max(WAt(p + int2(0, -i)), WAt(p + int2(0, i))));
            if (wn > wc * 1.15 && wn - wc > Opt3.z) return;   // a nearer surface within r px whose parallax differs by > 1 px (not the far horizon): leave this pixel out
        }
    }
    float4 ww = float4(WAt(p + int2(-2, 0)), WAt(p + int2(-1, 0)), WAt(p + int2(1, 0)), WAt(p + int2(2, 0)));
    bool hole = false;
    if (Opt.w > 0.5) {   // 8.4 holes inside a surface (hair, foliage dithered in depth)
        float nl = max(ww.x, ww.y), nr = max(ww.z, ww.w);
        float wu = WAt(p + int2(0, -1)), wd = WAt(p + int2(0, 1));
        bool hx = min(nl, nr) > wc * 1.08 && abs(nl - nr) <= 0.05 * max(nl, nr);
        bool hy = min(wu, wd) > wc * 1.08 && abs(wu - wd) <= 0.05 * max(wu, wd);
        if (hx || hy) {
            int2 src = hx ? p + (nl >= nr ? int2(ww.x >= ww.y ? -2 : -1, 0) : int2(ww.w >= ww.z ? 2 : 1, 0)) : p + int2(0, wu >= wd ? -1 : 1);
            float3 dir = wp.w > 1e-20 ? wp.xyz / wp.w : wp.xyz;
            wp = float4(normalize(dir) * DistAt(src), 1.0); hole = true;
        }
    }
    float wmax = max(wc, max(max(ww.x, ww.y), max(ww.z, ww.w))), wmin = min(wc, min(min(ww.x, ww.y), min(ww.z, ww.w)));
    if (Opt.z > 0.5 && !hole && wmax > wmin * 1.08 && wmax > wc * 1.08 && wmax > 1e-20) {   // 8.3 edge pixels follow their colour
        float3 cc = PicAt(p), nm = 0, fm = 0; float nn = 0, nf = 0;
        if (wc <= wmin * 1.03) { fm += cc; nf += 1; }
        [unroll] for (int j = 0; j < 4; j++) {
            float3 cn = PicAt(p + int2(j < 2 ? j - 2 : j - 1, 0));
            if (ww[j] >= wmax / 1.03) { nm += cn; nn += 1; }
            if (ww[j] <= wmin * 1.03) { fm += cn; nf += 1; }
        }
        if (nn > 0 && nf > 0) {
            nm /= nn; fm /= nf;
            if (dot(abs(cc - nm), 1.0) < dot(abs(cc - fm), 1.0)) {
                float3 dir = wp.w > 1e-20 ? wp.xyz / wp.w : wp.xyz;
                int jm = ww.x >= wmax ? 0 : ww.y >= wmax ? 1 : ww.z >= wmax ? 2 : 3;
                wp = float4(normalize(dir) * DistAt(p + int2(jm < 2 ? jm - 2 : jm - 1, 0)), 1.0);
            }
        }
    }
    if (Opt.y > 0.0 && wp.w > 1e-20) {   // 8.5 close-object limit
        float3 q = wp.xyz / wp.w; float d = length(q);
        if (d < Opt.y && d > 1e-6) wp = float4(q * (Opt.y / (1.0 + log(Opt.y / d)) / d), 1.0);
    }
    Splat(wp);
}

uint NearAt(int2 q) { q = clamp(q, int2(0, 0), int2(KSz.xy) - 1); return Nearest[q]; }
uint NearB(int2 q) { return (q.x < 0 || q.y < 0 || q.x >= (int)KSz.x || q.y >= (int)KSz.y) ? NONE : Nearest[q]; }   // GOTGVR NearAt: NONE outside
// GOTGVR 0.6.61 FindGap: is key cell kp a gap, which side is its background and how far its edge is (key px)
bool FindGap(int2 kp, out int bgDir, out int bgDist, out float dist) {
    bgDir = 0; bgDist = 0; dist = 0;
    if (kp.y < 0 || kp.y >= (int)KSz.y || kp.x < 0 || kp.x >= (int)KSz.x || NearB(kp) != NONE) return false;
    uint kl = NONE, kr = NONE; int reach = (int)Z.z, stride = max(1, reach / 24), i = 1, firstL = 0, firstR = 0;
    [loop] for (; i <= reach && (kl == NONE || kr == NONE); i += (i < 4 ? 1 : stride)) {
        if (kl == NONE) { kl = NearB(kp - int2(i, 0)); firstL = i; }
        if (kr == NONE) { kr = NearB(kp + int2(i, 0)); firstR = i; }
    }
    if (kl != NONE && kr != NONE) {
        float dl = asfloat(kl), dr = asfloat(kr);
        if (firstL + firstR <= 6 && abs(dl - dr) <= 0.03 * min(dl, dr)) return false;   // a crack
        bgDir = kl >= kr ? -1 : 1; bgDist = kl >= kr ? firstL : firstR; dist = max(dl, dr);
        return true;
    }
    if (kl != NONE || kr != NONE) { bgDir = kl != NONE ? -1 : 1; bgDist = kl != NONE ? firstL : firstR; dist = asfloat(kl != NONE ? kl : kr); return true; }
    return false;
}
// GOTGVR 0.6.83 / 0.6.88 edge fill: where this eye sees past the drawn view's side, the drawn view's rim band repeated outward
// (period Opt5.y = the strip's width in drawn uv), softened with distance, low frequency matched to the rim at the seam, the first
// ~12 px cross-faded from the rim itself. No stretched rim streaks. Above / below the view: the rim row.
float4 EdgeFillAt(float2 su, float4 col) {
    uint sw, sh; SceneD.GetDimensions(sw, sh); float2 px = 1.0 / float2(sw, sh);
    float v = saturate(su.y);
    float dx = su.x > 1.0 ? su.x - 1.0 : (su.x < 0.0 ? -su.x : 0.0);
    if (dx <= 0.0) return float4(SceneD.SampleLevel(Lin, float2(su.x, v), 0).rgb, col.a);
    bool right = su.x > 1.0;
    float P = max(Opt5.y, 0.02);
    float f = dx - floor(dx / P) * P;
    float xs = right ? 1.0 - P + f - 1.5 * px.x : P - f + 1.5 * px.x;
    float rB = dx * 0.1;
    float3 c = SceneD.SampleLevel(Lin, float2(xs, v), 0).rgb * 2.0;
    [unroll] for (int k = 0; k < 6; k++) { float a = k * 1.0471976; c += SceneD.SampleLevel(Lin, float2(xs + cos(a) * rB, v + sin(a) * rB), 0).rgb; }
    c *= 0.125;
    float rimX = right ? 1.0 - 1.5 * px.x : 1.5 * px.x;
    float bandX = right ? 1.0 - P + 8.0 * px.x : P - 8.0 * px.x, rimL = right ? 1.0 - 8.0 * px.x : 8.0 * px.x;
    float3 lr = 0, lb = 0;
    [unroll] for (int j = 0; j < 5; j++) {
        float2 o = j == 0 ? float2(0, 0) : j == 1 ? float2(16, 0) : j == 2 ? float2(-16, 0) : j == 3 ? float2(0, 16) : float2(0, -16);
        lr += SceneD.SampleLevel(Lin, float2(rimL, v) + o * px, 0).rgb; lb += SceneD.SampleLevel(Lin, float2(bandX, v) + o * px, 0).rgb;
    }
    float tt = 1.0 - f / P;
    c += (lr - lb) * 0.2 * tt * tt;
    float w = saturate(f / (12.0 * px.x)); w = w * w * (3.0 - 2.0 * w);
    c = lerp(SceneD.SampleLevel(Lin, float2(rimX, v), 0).rgb, c, w);
    return float4(max(c, 0.0), col.a);
}

float4 SampleSharp(Texture2D<float4> T, float2 uv) {   // 9.1: Catmull-Rom, 5 bilinear taps, clamped to the 2 x 2 texels
    uint sw, sh; T.GetDimensions(sw, sh); float2 ts = float2(sw, sh);
    float2 sp = uv * ts, tp = floor(sp - 0.5) + 0.5, f = sp - tp;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2, o12 = w2 / max(w12, 1e-6);
    float2 t0 = (tp - 1.0) / ts, t3 = (tp + 2.0) / ts, t12 = (tp + o12) / ts;
    float wc = w12.x * w12.y, wl = w0.x * w12.y, wr = w3.x * w12.y, wt = w12.x * w0.y, wb = w12.x * w3.y;
    float4 r = (T.SampleLevel(Lin, t12, 0) * wc + T.SampleLevel(Lin, float2(t0.x, t12.y), 0) * wl + T.SampleLevel(Lin, float2(t3.x, t12.y), 0) * wr +
                T.SampleLevel(Lin, float2(t12.x, t0.y), 0) * wt + T.SampleLevel(Lin, float2(t12.x, t3.y), 0) * wb) / (wc + wl + wr + wt + wb);
    int2 q = clamp(int2(tp - 0.5), int2(0, 0), int2(sw, sh) - 2);
    float4 a = T.Load(int3(q, 0)), b = T.Load(int3(q + int2(1, 0), 0)), c = T.Load(int3(q + int2(0, 1), 0)), d = T.Load(int3(q + int2(1, 1), 0));
    return clamp(r, min(min(a, b), min(c, d)), max(max(a, b), max(c, d)));
}

)HLSL" R"HLSL(
// 9.2: where the eye's own last frame saw this pixel - 4 fixed-point steps on the history depth. hw = a real distance (6.5).
bool HistFind(float2 uv, float4 p, out float2 hu, out float hw) {
    hu = float2(-1, -1); hw = 0;
    float4 hc = mul(p, OtherToHistory);
    if (hc.w <= 1e-9) return false;
    hu = ClipUv(hc);
    uint hdw = (uint)HZ.z, hdh = (uint)HZ.w;
    [unroll] for (int it = 0; it < 4; it++) {
        if (!Inside(hu)) return false;
        float hd = NdcZ(DepthH.Load(int3(min(int2(hu * float2(hdw, hdh)), int2(hdw, hdh) - 1), 0)));
        float4 oc2 = mul(float4(hu * float2(2, -2) + float2(-1, 1), hd, 1.0), HistoryToOther);
        if (oc2.w <= 1e-9) return false;
        float2 miss = uv - ClipUv(oc2);
        if (length(miss * OutSz.xy) < Opt6.z) { hw = oc2.w * HistW(hd); return true; }   // RECONPOST: 0.75 history-depth px
        hu += miss * Opt7.xy;   // LENSPAIR: the miss in this eye's uv, scaled into the history's uv (its own lens; 1 when unchanged)
    }
    return false;
}

// FPARMS (Invisible_Infill 0.7.75 ch. 5 SeenPast, used here as an EXTRA refusal, never as a wider acceptance): the drawn eye looks
// PAST the point (uv, dist) of this eye - all 3 taps of its depth there are more than 2 % farther. Whatever this eye's last frame
// showed at that point is gone: an object that moved away (Batman's swinging arm two frames ago). A point outside the drawn view,
// or at infinity, cannot be contradicted (false).
bool SeenPast(float2 uv, float dist) {
    if (dist >= 1e29) return false;
    float4 dc = mul(PointAt(uv, dist), OtherToDrawn), d2 = mul(PointAt(uv, dist * 1.02), OtherToDrawn);
    if (dc.w <= 1e-9 || d2.w <= 1e-9) return false;
    float2 su = ClipUv(dc);
    if (!Inside(su)) return false;
    float zp = dc.z / dc.w, sp = d2.z / d2.w - zp;
    if (abs(sp) < 1e-12) return false;
    int2 q = int2(su * KSz.xy);
    [unroll] for (int i = -1; i <= 1; i++) if ((DpD(q + int2(i, 0)) - zp) * sign(sp) < abs(sp)) return false;
    return true;
}
// where this eye's point (uv, dist) sits in the drawn picture (uv); false outside it
bool DrawnUv(float2 uv, float dist, out float2 q) {
    float4 c = mul(PointAt(uv, dist), OtherToDrawn);
    q = c.w > 1e-9 ? ClipUv(c) : float2(-1, -1);
    return c.w > 1e-9 && Inside(q);
}

float3 LfAt(float2 uv) {   // 10.1
    uint lw, lh; LfIn.GetDimensions(lw, lh); float2 st = 1.0 / float2(lw, lh);
    float4 acc = 0;
    [unroll] for (int j = -1; j <= 1; j++) [unroll] for (int i = -1; i <= 1; i++) {
        float w = (i == 0 ? 2.0 : 1.0) * (j == 0 ? 2.0 : 1.0);
        float4 v = LfIn.SampleLevel(Lin, uv + float2(i, j) * st, 0);
        acc += float4(v.rgb * v.a, v.a) * w;
    }
    return acc.a > 1e-3 ? acc.rgb / acc.a * saturate(acc.a / 4.0) : 0.0;
}

[numthreads(8, 8, 1)] void lfmatch(uint3 t : SV_DispatchThreadID) {
    uint lw, lh; LfOut.GetDimensions(lw, lh);
    if (t.x >= lw || t.y >= lh) return;
    float3 acc = 0; float n = 0;
    [loop] for (int s = 0; s < 4; s++) {
        float2 uv = (float2(t.xy * 16u) + float2((s & 1) * 8 + 4, (s >> 1) * 8 + 4)) * OutSz.zw;
        if (any(uv >= 1.0)) continue;
        uint key = NearAt(int2(uv * KSz.xy));
        if (key == NONE) continue;
        float dist = asfloat(key);
        if (dist >= 1e29) continue;
        float4 p = PointAt(uv, dist);
        float4 dc = mul(p, OtherToDrawn);
        if (dc.w <= 1e-9) continue;
        float2 su = ClipUv(dc);
        if (!Inside(su)) continue;
        float2 hu; float hw;
        if (!HistFind(uv, p, hu, hw) || abs(hw - dist) > 0.02 * dist) continue;   // the same surface in both
        // 0.7.16: a highlight differs between the eyes by up to 0.8 close up (view-dependent shading seen 12 deg apart at 0.3 m):
        // the clamp grows for near surfaces, 0.12 stays beyond 1.5 m (world units = metres here)
        float lim = Opt4.x > 0.5 ? lerp(0.12, 0.6, saturate((1.5 - dist / max(Opt4.w, 1e-6)) / 1.2)) : 0.12;
        acc += clamp(HistC.SampleLevel(Lin, hu, 0).rgb - SceneD.SampleLevel(Lin, su, 0).rgb, -lim, lim); n += 1.0;
    }
    LfOut[t.xy] = float4(n > 0.0 ? acc / n : 0.0, n / 4.0);
}

)HLSL" R"HLSL(
groupshared uint gsCnt[9];   // 0 all, 1 picture gap fill, 2 eye history, 3 nothing, 4 old fill on a nearer surface, 5 edge fill, 6 LF changed,
                             // 7 eye history refused as moved away (FPARMS), 8 shine-through re-taken (FPARMS)
// ---- 9: resolve, one thread per rebuilt pixel (headset size)
[numthreads(8, 8, 1)] void resolve(uint3 t : SV_DispatchThreadID, uint gi : SV_GroupIndex) {
    if (gi < 9) gsCnt[gi] = 0;
    GroupMemoryBarrierWithGroupSync();
    if (t.x < (uint)OutSz.x && t.y < (uint)OutSz.y) {
        int kind = 0;   // 0 seen by the drawn eye, 1 gap filled from the picture, 2 eye history (real pixels), 3 nothing
        float2 uv = (t.xy + 0.5) * OutSz.zw;
        int2 kp = min(int2(uv * KSz.xy), int2(KSz.xy) - 1);
        uint key = NearAt(kp);
        bool gap = false, edge = false; float gapFg = 0.0;
        int bgX = -1;   // GAPFILL: key-map column of the background beside the gap
        int bgDir = 0, bgDist = 0;   // GOTGVR: the background's side and how far its edge is (key px)
        if (key == NONE) {
            uint kl = NONE, kr = NONE; int reach = (int)Z.z, stride = max(1, reach / 24), firstL = 0, firstR = 0;
            [loop] for (int i = 1; i <= reach && (kl == NONE || kr == NONE); i += (i < 4 ? 1 : stride)) {
                if (kl == NONE) { if (kp.x - i < 0) edge = true; else { kl = Nearest[int2(kp.x - i, kp.y)]; firstL = i; } }
                if (kr == NONE) { if (kp.x + i >= (int)KSz.x) edge = true; else { kr = Nearest[int2(kp.x + i, kp.y)]; firstR = i; } }
            }
            if (kl != NONE && kr != NONE) {
                float dl = asfloat(kl), dr = asfloat(kr);
                bool crack = firstL + firstR <= 6 && abs(dl - dr) <= 0.03 * min(dl, dr);   // a crack in one surface
                key = crack ? min(kl, kr) : max(kl, kr);   // hidden: the deeper side is the background
                gap = !crack; if (gap) gapFg = min(dl, dr);
                if (gap) { bgDir = kl >= kr ? -1 : 1; bgDist = kl >= kr ? firstL : firstR; }
                if (gap) { int dir = dl >= dr ? -1 : 1, first = dl >= dr ? firstL : firstR;
                           int off = Opt3.x > 1.5 ? max(2 * first, first + 1) : first + 1;   // 2: mirrored about the background's edge
                           bgX = clamp(kp.x + dir * off, 0, (int)KSz.x - 1);
                           uint kb = Nearest[int2(bgX, kp.y)];
                           if (kb == NONE || abs(asfloat(kb) - asfloat(key)) > 0.15 * asfloat(key)) bgX = clamp(kp.x + dir * (first + 1), 0, (int)KSz.x - 1); }
            } else if (kl != NONE || kr != NONE) { key = kl != NONE ? kl : kr; gap = true; bgDir = kl != NONE ? -1 : 1; bgDist = kl != NONE ? firstL : firstR; }
            else { key = asuint(1e30); gap = true; kind = 3; }
        }
        float dist = asfloat(key);
        float zOut = dist;
        float4 p = PointAt(uv, dist);
        float4 dc = mul(p, OtherToDrawn);
        float2 su = dc.w > 1e-9 ? ClipUv(dc) : float2(-1, -1);
        bool seen = Inside(su);
        float4 col = gap ? SceneD.SampleLevel(Lin, saturate(su), 0) : SampleSharp(SceneD, saturate(su));
        // 0.6.65 boundary cleaning: a seen BACKGROUND pixel right at a gap's background edge sat beside the object in the drawn
        // picture - its colour is part object (anti-aliasing, a pixel of depth / colour offset). Moved with the background it drew a
        // thin outline of the object beside the fill. It takes the background's own colour from 2 pixels further out (same surface:
        // distance within 3 %) - real game pixels. Reference ground truth: step at the seam -13 %, object colour left beside -5 %.
        if (Opt4.y > 1.5 && !gap && seen && kind == 0) {   // clean 2: the reference's exact rule (FindGap: this pixel is the gap's background side)
            [unroll] for (int sd = -1; sd <= 1; sd += 2) {
                if (NearB(kp + int2(sd, 0)) != NONE) continue;
                int bd2, bdi2; float dd2;
                if (!FindGap(kp + int2(sd, 0), bd2, bdi2, dd2) || bd2 != -sd) continue;
                uint k2 = NearB(kp - int2(2 * sd, 0));
                if (k2 == NONE || abs(asfloat(k2) - dist) > 0.03 * dist) continue;
                float4 c2 = mul(PointAt(uv - float2(2 * sd, 0) * KSz.zw, asfloat(k2)), OtherToDrawn);
                if (c2.w <= 1e-9) continue;
                float2 s2 = ClipUv(c2);
                if (Inside(s2)) col = SampleSharp(SceneD, s2);
            }
        } else if (Opt4.y > 0.5 && !gap && seen && kind == 0 && dist < 1e29) {
            [unroll] for (int sd = -1; sd <= 1; sd += 2) {
                if (NearAt(kp + int2(sd, 0)) != NONE) continue;                // no gap right beside on this side
                uint kf = NONE; int reach2 = (int)Z.z;
                [loop] for (int j = 2; j <= reach2 && kf == NONE; j += (j < 6 ? 1 : 2)) {
                    int x = kp.x + sd * j; if (x < 0 || x >= (int)KSz.x) break;
                    kf = Nearest[int2(x, kp.y)];
                }
                if (kf == NONE || !(asfloat(kf) * 1.03 < dist)) continue;      // across the gap is not nearer: not the background side
                uint k2 = NearAt(kp - int2(2 * sd, 0));
                if (k2 == NONE || abs(asfloat(k2) - dist) > 0.03 * dist) continue;
                float4 c2 = mul(PointAt(uv - float2(2 * sd, 0) * KSz.zw, asfloat(k2)), OtherToDrawn);
                if (c2.w <= 1e-9) continue;
                float2 s2 = ClipUv(c2);
                if (Inside(s2)) col = SampleSharp(SceneD, s2);
            }
        }
        // FPARMS SHINE-THROUGH (Invisible_Infill 7.3): a close surface stretched in this eye (an arm seen at a flat angle) has its
        // drawn pixels land more than a cell apart; a background pixel that lands between them wins that cell = specks of the wall
        // inside the arm. A cell >15 % behind the SAME nearer surface on both sides (within 5 %), whose two neighbours come from
        // drawn pixels < 1.4 px apart (nothing lies between them in the drawn picture; a real slit has them 2 px apart), takes the
        // near surface: this eye's last frame at its distance (8 %), else the two neighbours' drawn colours.
        if (Opt6.y > 0.5 && !gap && seen && kind == 0 && dist < 1e29) {
            uint kL = NearB(kp + int2(-1, 0)), kR = NearB(kp + int2(1, 0)), kU = NearB(kp + int2(0, -1)), kD = NearB(kp + int2(0, 1));
            float dA = 0.0, dB = 0.0; bool horiz = true;
            if (kL != NONE && kR != NONE && max(asfloat(kL), asfloat(kR)) < dist * 0.85 && abs(asfloat(kL) - asfloat(kR)) <= 0.05 * min(asfloat(kL), asfloat(kR))) { dA = asfloat(kL); dB = asfloat(kR); }
            else if (kU != NONE && kD != NONE && max(asfloat(kU), asfloat(kD)) < dist * 0.85 && abs(asfloat(kU) - asfloat(kD)) <= 0.05 * min(asfloat(kU), asfloat(kD))) { dA = asfloat(kU); dB = asfloat(kD); horiz = false; }
            float2 qa = 0, qb = 0;
            if (dA > 0.0) {
                float2 o = (horiz ? float2(1, 0) : float2(0, 1)) * KSz.zw;
                if (!DrawnUv(uv - o, dA, qa) || !DrawnUv(uv + o, dB, qb) || length((qb - qa) * KSz.xy) >= 1.4) dA = 0.0;   // drawn (depth) px: = OutSz before DLSS
            }
            if (dA > 0.0) {
                float dn = 0.5 * (dA + dB); float2 hu2; float hw2;
                if (Z.w > 0.5 && HistFind(uv, PointAt(uv, dn), hu2, hw2) && abs(hw2 - dn) <= 0.08 * dn) { col = float4(SampleSharp(HistC, hu2).rgb, 1.0); kind = 2; }
                else col = 0.5 * (SampleSharp(SceneD, qa) + SampleSharp(SceneD, qb));
                zOut = dn;
                if (Opt2.x > 0.5) { uint o8; InterlockedAdd(gsCnt[8], 1u, o8); }
            }
        }
        if (gap || !seen) {
            if (kind == 0) kind = 1;
            float2 hu; float hw;
            // outer strip (!seen or the gap runs to the picture's edge): the history at any depth; a gap: only behind its occluder
            bool hTake = Z.w > 0.5 && HistFind(uv, p, hu, hw) && (!seen || edge || (gapFg > 0.0 ? hw >= gapFg * 1.02 : hw >= dist * 0.85));
            // FPARMS MOVED: the depth rules above cannot tell Batman's arm of two frames ago from a surface hidden behind it (both
            // sit at about the arm's depth, and a gap run to the picture's edge takes any depth). The drawn eye can: where it sees
            // past that old point, the arm has moved away - refuse it (it was the "ghost arm" beside the real one in first person).
            if (hTake && Opt6.x > 0.5 && SeenPast(uv, hw)) { hTake = false; if (Opt2.x > 0.5) { uint o7; InterlockedAdd(gsCnt[7], 1u, o7); } }
            if (hTake) {
                // RECONPOST presets: histsharp 0 skips the sharp (5-tap) read entirely (same picture as lerp weight 0)
                col = float4(Opt4.z > 0.0 ? lerp(HistC.SampleLevel(Lin, hu, 0).rgb, SampleSharp(HistC, hu).rgb, Opt4.z) : HistC.SampleLevel(Lin, hu, 0).rgb, 1.0); kind = 2; zOut = hw;
            }
        }
        // GOTGVR edge fill: the outer strip the drawn eye never saw and this eye's own last frame did not cover either
        if (Opt5.x > 0.5 && !seen && kind != 2 && dc.w > 1e-9) { col = EdgeFillAt(su, col); if (Opt2.x > 0.5) { uint o5; InterlockedAdd(gsCnt[5], 1u, o5); } }
        if (gap && kind == 1 && seen) {
            // self-check: does the old fill land on a NEARER surface in the drawn eye (= copies the character beside itself)?
            float q = NdcZ(DepthD.SampleLevel(Lin, saturate(su), 0)) - Z.x;
            float wS = abs(q) > 1e-9 ? Z.y / q : 1e30, wP = dc.w * dist;
            bool fg = wS > 0.0 && wS < 0.95 * wP;
            if (fg && Opt2.x > 0.5) { uint o; InterlockedAdd(gsCnt[4], 1u, o); }
            if (Opt3.x > 2.5 && bgDir != 0) {   // GAPFILL 3 (GOTGVR AER default): the background beside the gap, 6 taps stepping outward, softened
                float stp = max(1.5, (float)bgDist * 0.35); float4 acc = 0; float wsum = 0;
                [unroll] for (int j = 0; j < 6; j++) {
                    float2 uvT = (float2(kp) + 0.5 + float2(bgDir * ((float)bgDist + Opt5.z + j * stp), 0)) * KSz.zw;
                    uint kT = NearB(int2(floor(uvT * KSz.xy)));
                    if (kT == NONE || (j > 0 && asfloat(kT) < dist * 0.85)) continue;   // not a nearer surface (another object)
                    float4 cT = mul(PointAt(uvT, asfloat(kT)), OtherToDrawn);
                    if (cT.w <= 1e-9) continue;
                    float2 s2 = ClipUv(cT); if (!Inside(s2)) continue;
                    float w = exp(-0.45 * j); acc += w * SceneD.SampleLevel(Lin, s2, 0); wsum += w;
                }
                if (wsum > 0) col = acc / wsum;
            } else if (Opt3.x > 0.5 && bgX >= 0) {
                uint kb = Nearest[int2(bgX, kp.y)];
                if (kb != NONE) {
                    float2 ub = (float2(bgX, kp.y) + 0.5) * KSz.zw;
                    float4 db = mul(PointAt(ub, asfloat(kb)), OtherToDrawn);
                    if (db.w > 1e-9) col = SceneD.SampleLevel(Lin, saturate(ClipUv(db)), 0);
                }
            }
        }
        if (Opt2.y > 0.5 && Opt2.z > 0.5 && kind == 0) { float3 lf = LfAt(uv); col.rgb = max(col.rgb + lf, 0.0); if (Opt2.x > 0.5 && dot(abs(lf), 1.0) > 3.0 / 255.0) { uint o6; InterlockedAdd(gsCnt[6], 1u, o6); } }
        if (Opt.x > 0.5 && Opt.x < 1.5 && kind > 0) {   // debug 1: orange from the picture, blue eye history, red nothing
            float3 tint = kind == 1 ? float3(1, 0.45, 0) : kind == 2 ? float3(0.1, 0.4, 1) : float3(1, 0, 0);
            col.rgb = lerp(col.rgb, tint, 0.6);
        } else if (Opt.x > 1.5) {                         // debug 2: rebuilt eye in grey (tells native and rebuilt frames apart)
            float g = dot(col.rgb, float3(0.299, 0.587, 0.114)); col.rgb = float3(g, g, g);
        }
        Out[t.xy] = float4(saturate(col.rgb), 1.0);
        if (Opt2.w > 0.5) { float nz = zOut >= 1e29 ? Z.x : Z.x + Z.y / max(zOut, 1e-6); OutDepth[t.xy] = saturate(Opt5.w > 0.5 ? 1.0 - nz : nz); }
        if (Opt2.x > 0.5) { uint o; InterlockedAdd(gsCnt[0], 1u, o); if (kind == 1) InterlockedAdd(gsCnt[1], 1u, o);
                            if (kind == 2) InterlockedAdd(gsCnt[2], 1u, o); if (kind == 3) InterlockedAdd(gsCnt[3], 1u, o); }
    }
    GroupMemoryBarrierWithGroupSync();
    if (gi < 9 && gsCnt[gi]) { uint o; Counters.InterlockedAdd(gi * 4, gsCnt[gi], o); }
}
)HLSL";

template <class T> void drop(T*& p) { if (p) { p->Release(); p = nullptr; } }
// switches (command "recon <key> N", ini recon_<key>=; defaults = ACODVR's headset-approved set)
volatile LONG g_on = 0;           // stereo=recon (ini) / "recon 1"
volatile LONG g_gapfill = 3, g_rim = 3, g_debug = 0, g_history = 1, g_edge = 1, g_hole = 1, g_lfon = 1, g_reach = 64;
volatile LONG g_lfnear = 1, g_clean = 2, g_histsharp = 100, g_edgefill = 1, g_guard = 1, g_det = 0, g_unitM = 100;
volatile LONG g_depthRev = 0;     // AK depth is standard (DC1: 0.977 at 4.8 m, sky 1.0)
// FPARMS (2026-12-09, JJ: first-person arms ghost in recon; references/Framework/Stereo Reconstruction/Invisible_Infill.pdf 0.7.75):
// nearcm = the gap search reaches as far as the gap beside a surface this close (cm) is wide (doc 5 / 8.1 "reach follows the eye
// distance"; 0 = the old fixed 64 px at 1920); moved = refuse eye history the drawn eye sees past; shine = shine-through re-take
volatile LONG g_nearcm = 15, g_moved = 1, g_shine = 1;
// RECONPOST (2026-12-10, JJ: "DLSS once per frame"; Invisible_Infill ch. 6): 1 = only the drawn eye is DLSS'd, the other eye is rebuilt
// from that eye's FINISHED (DLSS output) picture at headset size + its render-size depth; 0 = rebuild before DLSS, both eyes DLSS'd
volatile LONG g_post = 1;   // JJ 2026-12-10: Balanced is the default
// presets (Invisible_Infill RULE 0.7.72): 0 Custom (nothing touched), 1 Best picture, 2 Balanced, 3 Fastest; any single switch -> 0
volatile LONG g_preset = 2;   // JJ 2026-12-10: Balanced is the default
float g_reachPx = 0.0f;
int g_compile = 0;                // 0 not tried, 2 ready, -1 failed
ID3D11ComputeShader* g_cs[3]{};   // forward, resolve, lfmatch
ID3D11Buffer* g_cb = nullptr; ID3D11SamplerState* g_samp = nullptr; ID3DDeviceContextState* g_state = nullptr;
ID3D11Device* g_dev = nullptr;
// per eye: its last REAL frame (picture + depth copies, its camera) = the history the other eye's rebuild reads; the picture copy
// of the drawn eye is also this frame's source (the window buffer has no shader view)
struct Real {
    ID3D11Texture2D* col = nullptr; ID3D11ShaderResourceView* colSrv = nullptr;
    ID3D11Texture2D* dep = nullptr; ID3D11ShaderResourceView* depSrv = nullptr;
    UINT w = 0, h = 0, dw = 0, dh = 0; DXGI_FORMAT cf = DXGI_FORMAT_UNKNOWN, df = DXGI_FORMAT_UNKNOWN;
    double V[16]{}, P[16]{}; unsigned long long frame = 0; bool ok = false;
    ID3D11Texture2D* ext = nullptr;   // RECONPOST: the picture is the eye's own DLSS output (not ours, not copied: colSrv views it, col = null)
    bool post = false;                // the mode this real frame was kept in (a history of the other mode is never used)
} g_real[2];
// the rebuilt eye's outputs (render size): picture (the eye's DLSS input) + its own depth (its DLSS + camera motion depth)
ID3D11Texture2D* g_out[2]{}; ID3D11UnorderedAccessView* g_outUav[2]{};
ID3D11Texture2D* g_od[2]{}; ID3D11UnorderedAccessView* g_odUav[2]{};
UINT g_ow = 0, g_oh = 0; DXGI_FORMAT g_of = DXGI_FORMAT_UNKNOWN;
ID3D11Texture2D* g_key = nullptr; ID3D11UnorderedAccessView* g_keyUav = nullptr; UINT g_kw = 0, g_kh = 0;
ID3D11Texture2D* g_lf = nullptr; ID3D11UnorderedAccessView* g_lfUav = nullptr; ID3D11ShaderResourceView* g_lfSrv = nullptr; UINT g_lw = 0, g_lh = 0;
ID3D11Buffer* g_cnt = nullptr; ID3D11UnorderedAccessView* g_cntUav = nullptr; ID3D11Buffer* g_cntStage[2]{};
unsigned long long g_stageFrame[2]{}; bool g_stagePending[2]{};
struct Tq { ID3D11Query* dj = nullptr; ID3D11Query* a = nullptr; ID3D11Query* b = nullptr; ID3D11Query* f = nullptr; ID3D11Query* l = nullptr; bool pending = false; } g_tq[4];
int g_tqI = 0; double g_msSum = 0; long g_msN = 0;
double g_msPass[3]{};   // RECONPOST (RULE 0.7.67: rank by a real log): forward, LF match, resolve - summed with g_msSum
long g_evalsAt = -1; unsigned long long g_frameAt = 0;   // RECONPOST: DLSS evaluates per frame over the last status second
// counters (logged with the 1 s status line)
volatile LONG c_rebuilt = 0, c_noInput = 0, c_noHist = 0, c_noXf = 0, c_histUsed = 0;
unsigned long long g_frame = 0;
unsigned long long pix[9]{};   // all, picture gap fill, history, nothing, old fill on nearer, edge fill, LF changed, moved refused, shine-through
char g_eyes[40]{}; int g_eyesN = 0;
char g_why[96] = "off";
bool g_lensLogged = false;

void mul4(const double a[16], const double b[16], double o[16]) {
    for (int i = 0; i < 4; ++i) for (int j = 0; j < 4; ++j) { double v = 0; for (int k = 0; k < 4; ++k) v += a[i * 4 + k] * b[k * 4 + j]; o[i * 4 + j] = v; }
}
bool inv4(const double m[16], double o[16]) {
    double a[4][8];
    for (int i = 0; i < 4; ++i) for (int j = 0; j < 8; ++j) a[i][j] = j < 4 ? m[i * 4 + j] : (j - 4 == i ? 1.0 : 0.0);
    for (int c = 0; c < 4; ++c) {
        int p = c; for (int r = c + 1; r < 4; ++r) if (std::fabs(a[r][c]) > std::fabs(a[p][c])) p = r;
        if (std::fabs(a[p][c]) < 1e-30) return false;
        if (p != c) for (int j = 0; j < 8; ++j) { const double t = a[c][j]; a[c][j] = a[p][j]; a[p][j] = t; }
        const double d = a[c][c]; for (int j = 0; j < 8; ++j) a[c][j] /= d;
        for (int r = 0; r < 4; ++r) if (r != c) { const double f = a[r][c]; for (int j = 0; j < 8; ++j) a[r][j] -= f * a[c][j]; }
    }
    for (int i = 0; i < 4; ++i) for (int j = 0; j < 4; ++j) o[i * 4 + j] = a[i][j + 4];
    return true;
}
void trans(const double t[3], double o[16]) { for (int i = 0; i < 16; ++i) o[i] = (i % 5 == 0) ? 1.0 : 0.0; o[12] = t[0]; o[13] = t[1]; o[14] = t[2]; }
void put(float* dst, const double m[16]) { for (int i = 0; i < 16; ++i) dst[i] = (float)m[i]; }
// eye position of a row-vector view matrix (translation in row 3): p = -t x R^T
void eye_pos(const double V[16], double p[3]) { for (int k = 0; k < 3; ++k) p[k] = -(V[12] * V[k * 4 + 0] + V[13] * V[k * 4 + 1] + V[14] * V[k * 4 + 2]); }
// view x lens with world made relative to point o (world = rel + o): T(o) * V * P
void vp_rel(const double V[16], const double P[16], const double o[3], double out[16]) { double t[16], tv[16]; trans(o, t); mul4(t, V, tv); mul4(tv, P, out); }

bool compile_all() {
    if (g_compile) return g_compile == 2;
    g_compile = -1;
    using CompileFn = HRESULT(WINAPI*)(LPCVOID, SIZE_T, LPCSTR, const void*, void*, LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);
    HMODULE m = LoadLibraryW(L"d3dcompiler_47.dll");
    CompileFn compile = m ? (CompileFn)GetProcAddress(m, "D3DCompile") : nullptr;
    if (!compile) { logf("recon: no shader compiler"); return false; }
    const ULONGLONG t0 = GetTickCount64();
    const char* entries[3]{ "forward", "resolve", "lfmatch" };
    for (int i = 0; i < 3; ++i) {
        ID3DBlob* b = nullptr; ID3DBlob* err = nullptr;
        if (FAILED(compile(kHlsl, sizeof(kHlsl) - 1, "akn_recon", nullptr, nullptr, entries[i], "cs_5_0", (1 << 15), 0, &b, &err)) || !b) {
            logf("recon: shader %s FAILED: %s", entries[i], err ? (const char*)err->GetBufferPointer() : "?"); drop(err); return false;
        }
        drop(err);
        const bool ok = SUCCEEDED(g_dev->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &g_cs[i]));
        b->Release();
        if (!ok) { logf("recon: CreateComputeShader %s failed", entries[i]); return false; }
    }
    D3D11_BUFFER_DESC bd{}; bd.ByteWidth = 512; bd.Usage = D3D11_USAGE_DEFAULT; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(g_dev->CreateBuffer(&bd, nullptr, &g_cb))) return false;
    D3D11_SAMPLER_DESC sd{}; sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR; sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sd.MaxLOD = D3D11_FLOAT32_MAX;
    if (FAILED(g_dev->CreateSamplerState(&sd, &g_samp))) return false;
    D3D11_BUFFER_DESC cd{}; cd.ByteWidth = 64; cd.Usage = D3D11_USAGE_DEFAULT; cd.BindFlags = D3D11_BIND_UNORDERED_ACCESS; cd.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS;
    if (FAILED(g_dev->CreateBuffer(&cd, nullptr, &g_cnt))) return false;
    D3D11_UNORDERED_ACCESS_VIEW_DESC ud{}; ud.Format = DXGI_FORMAT_R32_TYPELESS; ud.ViewDimension = D3D11_UAV_DIMENSION_BUFFER; ud.Buffer.NumElements = 16; ud.Buffer.Flags = D3D11_BUFFER_UAV_FLAG_RAW;
    if (FAILED(g_dev->CreateUnorderedAccessView(g_cnt, &ud, &g_cntUav))) return false;
    for (auto& s : g_cntStage) { D3D11_BUFFER_DESC st{}; st.ByteWidth = 64; st.Usage = D3D11_USAGE_STAGING; st.CPUAccessFlags = D3D11_CPU_ACCESS_READ; g_dev->CreateBuffer(&st, nullptr, &s); }
    ID3D11Device1* d1 = nullptr;
    if (SUCCEEDED(g_dev->QueryInterface(__uuidof(ID3D11Device1), (void**)&d1)) && d1) {
        const D3D_FEATURE_LEVEL fl = g_dev->GetFeatureLevel();
        d1->CreateDeviceContextState(0, &fl, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device1), nullptr, &g_state);
        d1->Release();
    }
    logf("recon: shaders compiled in %llu ms, private context state %s", GetTickCount64() - t0, g_state ? "yes" : "NO");
    g_compile = 2;
    return true;
}
bool make_tex(UINT w, UINT h, DXGI_FORMAT f, UINT bind, ID3D11Texture2D** out) {
    D3D11_TEXTURE2D_DESC t{}; t.Width = w; t.Height = h; t.MipLevels = 1; t.ArraySize = 1; t.Format = f; t.SampleDesc.Count = 1;
    t.Usage = D3D11_USAGE_DEFAULT; t.BindFlags = bind;
    return SUCCEEDED(g_dev->CreateTexture2D(&t, nullptr, out)) && *out;
}
DXGI_FORMAT depth_srv_format(DXGI_FORMAT f) {
    switch (f) {
    case DXGI_FORMAT_R32G8X24_TYPELESS: case DXGI_FORMAT_D32_FLOAT_S8X24_UINT: return DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;
    case DXGI_FORMAT_R32_TYPELESS: case DXGI_FORMAT_D32_FLOAT: case DXGI_FORMAT_R32_FLOAT: return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R24G8_TYPELESS: case DXGI_FORMAT_D24_UNORM_S8_UINT: return DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
    default: return DXGI_FORMAT_UNKNOWN;
    }
}
DXGI_FORMAT typeless_of(DXGI_FORMAT f) {   // a copy texture of the depth: the typeless family (no depth bind needed)
    switch (f) {
    case DXGI_FORMAT_D32_FLOAT_S8X24_UINT: return DXGI_FORMAT_R32G8X24_TYPELESS;
    case DXGI_FORMAT_D32_FLOAT: return DXGI_FORMAT_R32_TYPELESS;
    case DXGI_FORMAT_D24_UNORM_S8_UINT: return DXGI_FORMAT_R24G8_TYPELESS;
    default: return f;
    }
}
// copy this eye's real frame (picture + depth + camera); makes the copies on the first frame or when a size / format changes
// (DEPTHSRV lesson: never trust a size-only check - the copies are ours, recreated on any desc change)
// RECONPOST ext: pic is the eye's own DLSS output - viewed, not copied (it stays untouched until this eye is drawn again)
bool keep_real(ID3D11DeviceContext* c, int eye, ID3D11Texture2D* pic, bool ext, ID3D11Resource* depth, const double V[16], const double P[16]) {
    Real& r = g_real[eye];
    D3D11_TEXTURE2D_DESC pd{}; pic->GetDesc(&pd);
    ID3D11Texture2D* dt = nullptr;
    if (FAILED(depth->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&dt)) || !dt) return false;
    D3D11_TEXTURE2D_DESC dd{}; dt->GetDesc(&dd); dt->Release();
    if (pd.SampleDesc.Count != 1 || dd.SampleDesc.Count != 1) return false;
    const DXGI_FORMAT dsf = depth_srv_format(dd.Format);
    if (dsf == DXGI_FORMAT_UNKNOWN) { static int n = 0; if (n++ < 3) logf("recon: depth format %d not readable", (int)dd.Format); return false; }
    if (ext && !(pd.BindFlags & D3D11_BIND_SHADER_RESOURCE)) { static int n = 0; if (n++ < 3) logf("recon: the DLSS picture has no shader view - not rebuilt"); return false; }
    // DEPTHSRV rule: views follow the TEXTURE (the external picture's pointer), never the size alone
    if (!r.dep || !r.colSrv || (ext ? (r.ext != pic || r.col != nullptr) : (r.ext != nullptr || !r.col)) ||
        r.w != pd.Width || r.h != pd.Height || r.cf != pd.Format || r.dw != dd.Width || r.dh != dd.Height || r.df != dd.Format) {
        drop(r.colSrv); drop(r.col); drop(r.depSrv); drop(r.dep); r.ext = nullptr; r.ok = false;
        const bool colOk = ext ? SUCCEEDED(g_dev->CreateShaderResourceView(pic, nullptr, &r.colSrv))
                               : (make_tex(pd.Width, pd.Height, pd.Format, D3D11_BIND_SHADER_RESOURCE, &r.col) && SUCCEEDED(g_dev->CreateShaderResourceView(r.col, nullptr, &r.colSrv)));
        if (!colOk || !make_tex(dd.Width, dd.Height, typeless_of(dd.Format), D3D11_BIND_SHADER_RESOURCE, &r.dep)) { logf("recon: eye %d copies FAILED (%ux%u f%d, depth %ux%u f%d)", eye, pd.Width, pd.Height, (int)pd.Format, dd.Width, dd.Height, (int)dd.Format); return false; }
        D3D11_SHADER_RESOURCE_VIEW_DESC s{}; s.Format = dsf; s.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; s.Texture2D.MipLevels = 1;
        if (FAILED(g_dev->CreateShaderResourceView(r.dep, &s, &r.depSrv))) { logf("recon: eye %d depth view FAILED", eye); return false; }
        if (ext) r.ext = pic;
        r.w = pd.Width; r.h = pd.Height; r.cf = pd.Format; r.dw = dd.Width; r.dh = dd.Height; r.df = dd.Format;
        logf("recon: eye %d real frame %ux%u f%d (%s), depth %ux%u f%d", eye, pd.Width, pd.Height, (int)pd.Format, ext ? "its DLSS output, viewed" : "copied", dd.Width, dd.Height, (int)dd.Format);
    }
    if (!ext) c->CopyResource(r.col, pic);
    c->CopyResource(r.dep, depth);
    memcpy(r.V, V, sizeof(r.V)); memcpy(r.P, P, sizeof(r.P)); r.frame = g_frame; r.post = ext; r.ok = true;
    return true;
}
// withDepth: the rebuilt eye's own depth (R32F) too - only before DLSS (its DLSS + camera motion need it); RECONPOST has no use for it
// The depth textures are never dropped by a post switch: the rebuilt eye's DLSS slot still names g_od (weak) until that eye's next render
// notes the game's depth again - a released texture there could be read by its next evaluate.
UINT g_odw = 0, g_odh = 0;
bool ensure_out(UINT w, UINT h, DXGI_FORMAT f, bool withDepth) {
    if (!(g_out[0] && g_ow == w && g_oh == h && g_of == f)) {
        for (int e = 0; e < 2; ++e) { drop(g_outUav[e]); drop(g_out[e]); }
        for (int e = 0; e < 2; ++e)
            if (!make_tex(w, h, f, D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE, &g_out[e]) || FAILED(g_dev->CreateUnorderedAccessView(g_out[e], nullptr, &g_outUav[e]))) {
                logf("recon: output textures %ux%u f%d FAILED", w, h, (int)f); g_ow = 0; return false;
            }
        g_ow = w; g_oh = h; g_of = f;
        logf(withDepth ? "recon: rebuilt eye %ux%u f%d before DLSS (+ its own depth R32F)" : "recon: rebuilt eye %ux%u f%d from the drawn eye's DLSS picture (post)", w, h, (int)f);
    }
    if (withDepth && !(g_od[0] && g_odw == w && g_odh == h)) {
        for (int e = 0; e < 2; ++e) { drop(g_odUav[e]); drop(g_od[e]); }
        for (int e = 0; e < 2; ++e)
            if (!make_tex(w, h, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE, &g_od[e]) || FAILED(g_dev->CreateUnorderedAccessView(g_od[e], nullptr, &g_odUav[e]))) {
                logf("recon: rebuilt-eye depth %ux%u FAILED", w, h); g_odw = 0; return false;
            }
        g_odw = w; g_odh = h;
    }
    return true;
}
bool ensure_key(UINT w, UINT h) {
    if (g_key && g_kw == w && g_kh == h) return true;
    drop(g_keyUav); drop(g_key);
    if (!make_tex(w, h, DXGI_FORMAT_R32_UINT, D3D11_BIND_UNORDERED_ACCESS, &g_key) || FAILED(g_dev->CreateUnorderedAccessView(g_key, nullptr, &g_keyUav))) return false;
    g_kw = w; g_kh = h; return true;
}
bool ensure_lf(UINT w, UINT h) {
    if (g_lf && g_lw == w && g_lh == h) return true;
    drop(g_lfSrv); drop(g_lfUav); drop(g_lf);
    if (!make_tex((w + 15) / 16, (h + 15) / 16, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE, &g_lf) ||
        FAILED(g_dev->CreateUnorderedAccessView(g_lf, nullptr, &g_lfUav)) || FAILED(g_dev->CreateShaderResourceView(g_lf, nullptr, &g_lfSrv))) return false;
    g_lw = w; g_lh = h; return true;
}
void read_back(ID3D11DeviceContext* c) {
    for (int i = 0; i < 2; ++i) {
        if (!g_stagePending[i] || g_frame < g_stageFrame[i] + 3 || !g_cntStage[i]) continue;
        D3D11_MAPPED_SUBRESOURCE m{};
        if (SUCCEEDED(c->Map(g_cntStage[i], 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m)) && m.pData) {
            const unsigned* v = (const unsigned*)m.pData;
            for (int k = 0; k < 9; ++k) pix[k] += v[k];
            c->Unmap(g_cntStage[i], 0); g_stagePending[i] = false;
        }
    }
    for (auto& q : g_tq) {
        if (!q.pending) continue;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj{}; UINT64 a = 0, b = 0, f = 0, l = 0;
        if (c->GetData(q.dj, &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) continue;
        if (c->GetData(q.a, &a, sizeof(a), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK || c->GetData(q.b, &b, sizeof(b), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            c->GetData(q.f, &f, sizeof(f), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK || c->GetData(q.l, &l, sizeof(l), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) continue;
        q.pending = false;
        if (!dj.Disjoint && dj.Frequency && b > a) {
            const double k = 1000.0 / (double)dj.Frequency;
            g_msSum += (double)(b - a) * k; ++g_msN;
            if (f >= a && l >= f && b >= l) { g_msPass[0] += (double)(f - a) * k; g_msPass[1] += (double)(l - f) * k; g_msPass[2] += (double)(b - l) * k; }   // RECONPOST: per pass
        }
    }
}
} // namespace

bool akn_recon_on() { return g_on != 0; }
bool akn_recon_post_on() { return g_post != 0; }
extern "C" __declspec(dllexport) int akn_recon_preset() { return (int)g_preset; }   // RECONPOST: for the panel (akn_query): 0 Custom, 1 Best picture, 2 Balanced, 3 Fastest
extern "C" __declspec(dllexport) int akn_recon_post() { return (int)g_post; }       // RECONPOST: 1 = DLSS once per frame (the rebuilt eye from the DLSS picture)
void akn_recon_set(int on) { g_on = on ? 1 : 0; g_eyesN = 0; g_eyes[0] = 0; g_lensLogged = false; for (auto& r : g_real) r.ok = false; logf("recon: %s", g_on ? "ON (one eye drawn per frame, the other rebuilt before DLSS)" : "off (native stereo)"); }
int  akn_recon_det() { return g_det; }
void akn_recon_why(const char* why) { if (why && strcmp(why, g_why)) { strncpy_s(g_why, why, _TRUNCATE); logf("recon: %s", why); } }
void akn_recon_forget() { for (auto& r : g_real) r.ok = false; }

// The drawn eye's picture (render size, jittered, before DLSS) + its depth -> the other eye rebuilt at the same size into its own
// jittered lens (same jitter), plus its own depth. Vd/Pd: drawn eye's view + jittered lens; Vo/Po: the other eye's view + jittered
// lens (row-vector UE3 matrices, translation in the view). Also keeps the drawn eye's real frame as its history.
namespace {
// One rebuild. post 0 (before DLSS): pic = the drawn eye's render-size jittered picture (copied: the window buffer has no view),
// PdJ = PdU = its jittered lens, Po = the other eye's lens with the SAME jitter, + the rebuilt eye's own depth.
// post 1 (RECONPOST, Invisible_Infill ch. 6): pic = the drawn eye's DLSS OUTPUT (headset size, no jitter, viewed not copied); the
// depth stays at render size and jittered -> the key map is the depth's size (rk = depth width / picture width); points are lifted
// from the depth with the JITTERED lens PdJ, the picture is read through the UN-jittered lens PdU; Po = the other eye's un-jittered
// lens; no depth out (nothing DLSS's the rebuilt eye). The rebuilt eye's history = its own last DLSS output (its last real frame).
bool build_eye(ID3D11DeviceContext* c, int drawn, ID3D11Texture2D* pic, bool post, ID3D11Resource* depth, const float* Vd, const float* PdJ, const float* PdU,
               const float* Vo, const float* Po, ID3D11Texture2D** outCol, ID3D11Resource** outDepth)
{
    *outCol = nullptr; if (outDepth) *outDepth = nullptr;
    if (!g_on || drawn < 0 || drawn > 1 || !c || !pic || !depth) { InterlockedIncrement(&c_noInput); return false; }
    if (!g_dev) c->GetDevice(&g_dev);   // kept for the session (the game's device)
    if (!compile_all()) return false;
    ++g_frame;
    if (g_eyesN < 32) { g_eyes[g_eyesN++] = drawn ? 'R' : 'L'; g_eyes[g_eyesN] = 0; }
    const int other = drawn ^ 1;
    double VD[16], PD[16], PDU[16], VO[16], PO[16];
    for (int i = 0; i < 16; ++i) { VD[i] = Vd[i]; PD[i] = PdJ[i]; PDU[i] = PdU[i]; VO[i] = Vo[i]; PO[i] = Po[i]; }
    if (!keep_real(c, drawn, pic, post, depth, VD, PDU)) { InterlockedIncrement(&c_noInput); return false; }
    const Real& d = g_real[drawn]; const Real& h = g_real[other];
    if (d.cf != DXGI_FORMAT_R8G8B8A8_UNORM && d.cf != DXGI_FORMAT_B8G8R8A8_UNORM && d.cf != DXGI_FORMAT_R10G10B10A2_UNORM && d.cf != DXGI_FORMAT_R16G16B16A16_FLOAT)
    { static int n = 0; if (n++ < 3) logf("recon: picture format %d has no typed UAV store - not rebuilt", (int)d.cf); InterlockedIncrement(&c_noInput); return false; }
    if (!post && (d.dw != d.w || d.dh != d.h)) { static int n = 0; if (n++ < 3) logf("recon: depth %ux%u differs from the picture %ux%u - not rebuilt", d.dw, d.dh, d.w, d.h); InterlockedIncrement(&c_noInput); return false; }
    if (post) {   // the depth must be exactly the drawn (DLSS input) area, and never larger than the picture
        UINT rw = 0, rh = 0; akn_dlss_render_size(drawn, rw, rh);
        if (d.dw != rw || d.dh != rh || d.dw > d.w || d.dh > d.h) { static int n = 0; if (n++ < 3) logf("recon post: depth %ux%u is not the drawn area %ux%u (picture %ux%u) - not rebuilt", d.dw, d.dh, rw, rh, d.w, d.h); InterlockedIncrement(&c_noInput); return false; }
    }
    const bool hist = g_history && h.ok && h.post == post && h.frame + 3 >= g_frame && h.w == d.w && h.h == d.h;
    InterlockedIncrement(hist ? &c_histUsed : &c_noHist);
    if (!ensure_out(d.w, d.h, d.cf, !post) || !ensure_key(d.dw, d.dh) || !ensure_lf(d.w, d.h)) { InterlockedIncrement(&c_noInput); return false; }

    // matrices in double, world relative to the drawn eye (UE3 world coordinates are ~1e5 units)
    double pd[3], po[3]; eye_pos(VD, pd); eye_pos(VO, po);
    double VPd[16], VPdU[16], W2O[16], C2W[16], iW2O[16], O2D[16], O2H[16]{}, H2O[16]{};
    vp_rel(VD, PD, pd, VPd); vp_rel(VD, PDU, pd, VPdU); vp_rel(VO, PO, pd, W2O);
    if (!inv4(VPd, C2W) || !inv4(W2O, iW2O)) { InterlockedIncrement(&c_noXf); return false; }
    mul4(iW2O, VPdU, O2D);   // the picture's lens (post 0: = the depth's)
    bool histOk = false; double PH[16];
    if (hist) {
        double VPh[16], iVPh[16]; vp_rel(h.V, h.P, pd, VPh);
        if (inv4(VPh, iVPh)) { mul4(iW2O, VPh, O2H); mul4(iVPh, W2O, H2O); histOk = true; for (int i = 0; i < 16; ++i) PH[i] = h.P[i]; }
    }
    const double a = std::fabs(PO[11]) > 1e-9 ? PO[10] / PO[11] : 0.0, b = PO[14];
    const double ah = histOk && std::fabs(PH[11]) > 1e-9 ? PH[10] / PH[11] : a, bh = histOk ? PH[14] : b;
    const double sep = std::sqrt((pd[0] - po[0]) * (pd[0] - po[0]) + (pd[1] - po[1]) * (pd[1] - po[1]) + (pd[2] - po[2]) * (pd[2] - po[2]));
    if (!g_lensLogged) {
        g_lensLogged = true;
        logf("recon: lens [10] %.6f [11] %.3f [14] %.4f -> ndc z = %.6f + %.4f / w (depth %s) | drawn P0 %.4f P5 %.4f P8 %.5f P9 %.5f | rebuilt P0 %.4f P8 %.5f | eye separation %.3f units",
             PD[10], PD[11], PD[14], a, b, g_depthRev ? "reversed" : "standard", PD[0], PD[5], PD[8], PD[9], PO[0], PO[8], sep);
    }
    float cb[128]{};
    put(cb + 0, C2W); put(cb + 16, W2O); put(cb + 32, O2D); put(cb + 48, O2H); put(cb + 64, H2O);
    cb[80] = (float)d.dw; cb[81] = (float)d.dh; cb[82] = 1.0f / d.dw; cb[83] = 1.0f / d.dh;
    cb[84] = (float)d.w; cb[85] = (float)d.h; cb[86] = 1.0f / d.w; cb[87] = 1.0f / d.h;
    cb[88] = (float)a; cb[89] = (float)b;
    {   // gap search reach (key px). FPARMS: the gap beside a surface at nearcm is sep x focal / nearcm wide (AK: 6.4 cm eyes,
        // focal ~630 px at 1520 wide -> an arm at 25 cm leaves ~160 px; the fixed 51 px found only the arm's side, which then
        // counted as the background - its old pixels and colours filled the gap = the ghost arm). Never below the old reach,
        // at most a third of the picture.
        float r = std::fmax(4.0f, g_reach * (float)d.dw / 1920.0f);
        if (g_nearcm > 0) {
            const double f = std::fabs(PO[0]) * d.dw * 0.5, nearU = g_nearcm * (double)g_unitM / 100.0;
            if (nearU > 0) r = (float)std::fmin(std::fmax((double)r, sep * f / nearU), d.dw / 3.0);
        }
        cb[90] = std::floor(r); g_reachPx = cb[90];
    }
    cb[91] = histOk ? 1.0f : 0.0f;
    cb[92] = (float)ah; cb[93] = (float)bh; cb[94] = (float)(histOk ? h.dw : 1); cb[95] = (float)(histOk ? h.dh : 1);
    cb[96] = (float)g_debug; cb[97] = 0.0f; cb[98] = g_edge ? 1.0f : 0.0f; cb[99] = g_hole ? 1.0f : 0.0f;
    const bool counting = (g_frame % 30) == 0;
    cb[100] = counting ? 1.0f : 0.0f; cb[101] = g_lfon ? 1.0f : 0.0f; cb[102] = (g_lfon && histOk) ? 1.0f : 0.0f; cb[103] = post ? 0.0f : 1.0f;   // post: no depth out
    cb[104] = (float)g_gapfill; cb[105] = (float)g_rim; cb[106] = 1e-20f;   // RIM: the H7 rule (every much-nearer edge), JJ-approved in Odyssey
    cb[108] = g_lfnear ? 1.0f : 0.0f; cb[109] = (float)g_clean; cb[110] = g_histsharp * 0.01f; cb[111] = (float)g_unitM;
    cb[112] = g_edgefill ? 1.0f : 0.0f; cb[113] = 0.02f; cb[114] = (float)g_guard; cb[115] = g_depthRev ? 1.0f : 0.0f;
    cb[116] = g_moved ? 1.0f : 0.0f; cb[117] = g_shine ? 1.0f : 0.0f;
    // RECONPOST: the history's landing test in rebuilt-eye px = 0.75 px of the history's depth (its depth is render size, the picture
    // headset size); exactly the old 0.75 before DLSS (all one size)
    cb[118] = 0.75f * (histOk && h.dw > 0 ? std::fmax(1.0f, (float)d.w / (float)h.dw) : 1.0f);
    {   // edge fill period: how far the rebuilt eye sees past the drawn view's side (at least 2 %). LENSPAIR: from the full matrices
        // (lens AND turn of each eye - the eyes may have different lenses, "other eye's edge drawn" m < 1): the rebuilt eye's left / right
        // edge at infinity (ndc z = a) taken into the drawn picture's uv; the old formula compared lens centres only (same turn assumed)
        double over = 0.0;
        for (int s = -1; s <= 1; s += 2) {
            const double v[4] = { (double)s, 0.0, a, 1.0 };
            double cc[4]; for (int j = 0; j < 4; ++j) cc[j] = v[0] * O2D[j] + v[1] * O2D[4 + j] + v[2] * O2D[8 + j] + v[3] * O2D[12 + j];
            if (cc[3] <= 1e-9) continue;
            const double xd = cc[0] / cc[3];
            over = std::fmax(over, s > 0 ? (xd - 1.0) * 0.5 : (-1.0 - xd) * 0.5);
        }
        cb[113] = (float)std::fmax(0.02, over * 1.03);
    }
    // LENSPAIR: history uv per this eye's uv (the history = this eye's own last frame, kept with its own lens then)
    cb[120] = histOk && std::fabs(PO[0]) > 1e-9 ? (float)(std::fabs(PH[0] / PO[0])) : 1.0f;
    cb[121] = histOk && std::fabs(PO[5]) > 1e-9 ? (float)(std::fabs(PH[5] / PO[5])) : 1.0f;
    {   // LENSPAIR log: both eyes' lens tangents (l r u d) + the rebuilt eye's turn from the drawn eye, once per change
        auto tans = [](const double P[16], double t[4]) { t[0] = (-1.0 - P[8]) / P[0]; t[1] = (1.0 - P[8]) / P[0]; t[2] = (1.0 - P[9]) / P[5]; t[3] = (-1.0 - P[9]) / P[5]; };
        static double s_last[2][4]{}; static double s_turn[2]{};
        double tD[4], tO[4]; tans(PDU, tD); tans(PO, tO);
        // the rebuilt eye's forward (row-vector view: world axis k of the view's z = V[k*4+2]) in the drawn eye's frame
        const double fO[3] = { VO[2], VO[6], VO[10] };
        const double xr = fO[0] * VD[0] + fO[1] * VD[4] + fO[2] * VD[8], yu = fO[0] * VD[1] + fO[1] * VD[5] + fO[2] * VD[9], zf = fO[0] * VD[2] + fO[1] * VD[6] + fO[2] * VD[10];
        const double yaw = std::atan2(xr, zf) * 57.29578, pitch = std::atan2(yu, std::sqrt(xr * xr + zf * zf)) * 57.29578;
        double* lD = s_last[drawn]; double* lO = s_last[other];
        bool ch = false;
        for (int k = 0; k < 4; ++k) if (std::fabs(lD[k] - tD[k]) > 2e-3 || std::fabs(lO[k] - tO[k]) > 2e-3) ch = true;
        if (std::fabs(s_turn[0] - (drawn ? -yaw : yaw)) > 0.2 || std::fabs(s_turn[1] - (drawn ? -pitch : pitch)) > 0.2) ch = true;
        if (ch) {
            for (int k = 0; k < 4; ++k) { lD[k] = tD[k]; lO[k] = tO[k]; }
            s_turn[0] = drawn ? -yaw : yaw; s_turn[1] = drawn ? -pitch : pitch;
            logf("recon: lenses (tan l r u d) drawn %c %.3f %.3f %.3f %.3f | rebuilt %c %.3f %.3f %.3f %.3f | rebuilt eye turned yaw %.2f pitch %.2f deg from the drawn | edge strip %.3f of the drawn width%s",
                 drawn ? 'R' : 'L', tD[0], tD[1], tD[2], tD[3], other ? 'R' : 'L', tO[0], tO[1], tO[2], tO[3], yaw, pitch, cb[113], post ? " (post)" : "");
        }
    }
    read_back(c);
    Tq& tq = g_tq[g_tqI++ & 3];
    if (!tq.dj) { D3D11_QUERY_DESC qd{ D3D11_QUERY_TIMESTAMP_DISJOINT, 0 }; g_dev->CreateQuery(&qd, &tq.dj); qd.Query = D3D11_QUERY_TIMESTAMP; g_dev->CreateQuery(&qd, &tq.a); g_dev->CreateQuery(&qd, &tq.b);
                  g_dev->CreateQuery(&qd, &tq.f); g_dev->CreateQuery(&qd, &tq.l); }
    const bool timing = tq.dj && tq.a && tq.b && tq.f && tq.l && !tq.pending;
    ID3D11DeviceContext1* c1 = nullptr; ID3DDeviceContextState* prev = nullptr;
    if (g_state && SUCCEEDED(c->QueryInterface(__uuidof(ID3D11DeviceContext1), (void**)&c1)) && c1) c1->SwapDeviceContextState(g_state, &prev);
    if (timing) { c->Begin(tq.dj); c->End(tq.a); }
    c->UpdateSubresource(g_cb, 0, nullptr, cb, 0, 0);
    const UINT clearKey[4]{ 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu }, zero4[4]{};
    c->ClearUnorderedAccessViewUint(g_keyUav, clearKey);
    if (counting) c->ClearUnorderedAccessViewUint(g_cntUav, zero4);
    ID3D11ShaderResourceView* srvs[5]{ d.depSrv, d.colSrv, histOk ? h.depSrv : nullptr, histOk ? h.colSrv : nullptr, g_lfSrv };
    ID3D11UnorderedAccessView* uavs[5]{ g_keyUav, g_outUav[other], g_cntUav, nullptr, post ? nullptr : g_odUav[other] };
    c->CSSetConstantBuffers(0, 1, &g_cb); c->CSSetSamplers(0, 1, &g_samp);
    c->CSSetShader(g_cs[0], nullptr, 0);   // 8: forward splat
    c->CSSetShaderResources(0, 2, srvs); c->CSSetUnorderedAccessViews(0, 1, uavs, nullptr);
    c->Dispatch((d.dw + 15) / 16, (d.dh + 7) / 8, 1);
    if (timing) c->End(tq.f);   // RECONPOST: per-pass times (forward | LF match | resolve)
    if (cb[102] > 0.5f) {   // 10.1: low-frequency match map
        ID3D11UnorderedAccessView* lu[4]{ g_keyUav, nullptr, nullptr, g_lfUav };
        c->CSSetShaderResources(0, 4, srvs); c->CSSetUnorderedAccessViews(0, 4, lu, nullptr);
        c->CSSetShader(g_cs[2], nullptr, 0);
        c->Dispatch(((d.w + 15) / 16 + 7) / 8, ((d.h + 15) / 16 + 7) / 8, 1);
        ID3D11UnorderedAccessView* none[4]{};
        c->CSSetUnorderedAccessViews(0, 4, none, nullptr);
    }
    if (timing) c->End(tq.l);
    c->CSSetShaderResources(0, 5, srvs); c->CSSetUnorderedAccessViews(0, 5, uavs, nullptr);   // 9: resolve
    c->CSSetShader(g_cs[1], nullptr, 0);
    c->Dispatch((d.w + 7) / 8, (d.h + 7) / 8, 1);
    ID3D11ShaderResourceView* nos[5]{}; ID3D11UnorderedAccessView* nou[5]{};
    c->CSSetShaderResources(0, 5, nos); c->CSSetUnorderedAccessViews(0, 5, nou, nullptr);
    if (counting) for (int i = 0; i < 2; ++i) if (!g_stagePending[i] && g_cntStage[i]) { c->CopyResource(g_cntStage[i], g_cnt); g_stagePending[i] = true; g_stageFrame[i] = g_frame; break; }
    if (timing) { c->End(tq.b); c->End(tq.dj); tq.pending = true; }
    if (c1) { if (prev) { c1->SwapDeviceContextState(prev, nullptr); prev->Release(); } c1->Release(); }
    InterlockedIncrement(&c_rebuilt);
    *outCol = g_out[other]; if (outDepth) *outDepth = post ? nullptr : g_od[other];
    return true;
}
} // namespace

bool akn_recon_build(ID3D11DeviceContext* c, int drawn, ID3D11Texture2D* pic, ID3D11Resource* depth, const float* Vd, const float* Pd, const float* Vo, const float* Po,
                     ID3D11Texture2D** outCol, ID3D11Resource** outDepth)
{
    *outDepth = nullptr;
    return build_eye(c, drawn, pic, false, depth, Vd, Pd, Pd, Vo, Po, outCol, outDepth);
}
// RECONPOST: dlssPic = the drawn eye's DLSS output (headset size); PdJ its jittered lens (what the depth was drawn with), PdU the same
// lens without the jitter (the DLSS picture's); Po the other eye's lens WITHOUT jitter. Returns the rebuilt eye at headset size.
bool akn_recon_build_post(ID3D11DeviceContext* c, int drawn, ID3D11Texture2D* dlssPic, ID3D11Resource* depth, const float* Vd, const float* PdJ, const float* PdU,
                          const float* Vo, const float* Po, ID3D11Texture2D** outCol)
{
    return build_eye(c, drawn, dlssPic, true, depth, Vd, PdJ, PdU, Vo, Po, outCol, nullptr);
}

// one status line a second (probe.cpp's 1 s block)
const char* akn_recon_diag()
{
    static char s[1200];
    const double tot = pix[0] ? (double)pix[0] : 1.0;
    const double ms = g_msN ? g_msSum / g_msN : 0.0;
    // RECONPOST: DLSS evaluates per rebuilt frame (2 before DLSS, 1 in post) + the rebuild's passes, for the A/B from the log
    const long ev = akn_dlss_evals_total();
    const double evPer = (g_evalsAt >= 0 && g_frame > g_frameAt) ? (double)(ev - g_evalsAt) / (double)(g_frame - g_frameAt) : 0.0;
    g_evalsAt = ev; g_frameAt = g_frame;
    static const char* const kPreset[4] = { "Custom", "Best picture", "Balanced", "Fastest" };
    int k = snprintf(s, sizeof(s), "RECONPOST post %ld, preset %ld (%s), DLSS evaluates per frame %.2f, rebuild ms %.2f (forward %.2f, LF match %.2f, resolve %.2f) | ",
                     g_post, g_preset, kPreset[g_preset & 3], evPer, ms, g_msN ? g_msPass[0] / g_msN : 0.0, g_msN ? g_msPass[1] / g_msN : 0.0, g_msN ? g_msPass[2] / g_msN : 0.0);
    for (auto& p : g_msPass) p = 0;
    if (k < 0 || k >= (int)sizeof(s)) k = 0;
    snprintf(s + k, sizeof(s) - k, "RECON %s (%s) | rebuilt %ld (%.2f ms GPU), no input %ld, no history %ld, no matrices %ld | of the rebuilt eye: drawn eye moved %.2f %% "
             "(LF-changed %.2f %%), own last frame %.2f %%, gap fill beside %.2f %% (on a nearer surface %.3f %%), edge fill %.2f %%, nothing %.3f %% | "
             "FPARMS: gap reach %.0f px (nearcm %ld), old pixels refused as moved away %.3f %% (moved %ld), shine-through re-taken %.3f %% (shine %ld) | eyes %s",
             g_on ? "on" : "off", g_why, c_rebuilt, ms, c_noInput, c_noHist, c_noXf,
             100.0 * (pix[0] - pix[1] - pix[2] - pix[3]) / tot, 100.0 * pix[6] / tot, 100.0 * pix[2] / tot, 100.0 * pix[1] / tot, 100.0 * pix[4] / tot,
             100.0 * pix[5] / tot, 100.0 * pix[3] / tot, g_reachPx, g_nearcm, 100.0 * pix[7] / tot, g_moved, 100.0 * pix[8] / tot, g_shine, g_eyes);
    g_msSum = 0; g_msN = 0; for (auto& p : pix) p = 0; g_eyesN = 0; g_eyes[0] = 0;
    return s;
}

namespace {
// RECONPOST presets (Invisible_Infill RULE 0.7.72: a preset changes only settings measured for cost; never a correctness fix
// (moved / shine / nearcm / rim / clean / gapfill stay as set); never the DLSS quality or the render size)
struct PresetRow { const char* name; LONG post, histsharp, lf, edgefill, history; };
const PresetRow kPresets[4] = {
    { "Custom", -1, -1, -1, -1, -1 },
    { "Best picture", 0, 100, 1, 1, 1 },   // today's path: both eyes DLSS'd, all detail on
    { "Balanced", 1, 100, 1, 1, 1 },       // DLSS once per frame (post), all detail on
    { "Fastest", 1, 0, 0, 1, 1 },          // post + no sharp history read (resolve -6 % lab) + no LF match pass (~-1 % lab)
};
bool preset_key(const char* k) { return !strcmp(k, "post") || !strcmp(k, "histsharp") || !strcmp(k, "lf") || !strcmp(k, "edgefill") || !strcmp(k, "history"); }
void apply_preset(int p)
{
    p = p < 0 ? 0 : p > 3 ? 3 : p;
    if (p == 0) { g_preset = 0; logf("recon: preset 0 'Custom' - every switch stays as set (post %ld, histsharp %ld, lf %ld, edgefill %ld, history %ld)", g_post, g_histsharp, g_lfon, g_edgefill, g_history); return; }
    const PresetRow& r = kPresets[p];
    g_post = r.post; g_histsharp = r.histsharp; g_lfon = r.lf; g_edgefill = r.edgefill; g_history = r.history; g_preset = p;
    logf("recon: preset %d '%s' set: post %ld (%s), histsharp %ld, lf %ld, edgefill %ld, history %ld (DLSS quality and render size not touched)",
         p, r.name, r.post, r.post ? "DLSS once per frame" : "DLSS on both eyes", r.histsharp, r.lf, r.edgefill, r.history);
}
}
bool akn_recon_cmd(const char* line)
{
    if (strncmp(line, "recon", 5) != 0) return false;
    const char* a = line + 5; while (*a == ' ') ++a;
    char key[24] = ""; int v = 0;
    if (sscanf_s(a, "%d", &v) == 1) { akn_recon_set(v); return true; }
    if (sscanf_s(a, "%23s %d", key, (unsigned)sizeof(key), &v) != 2) { logf("recon: usage 'recon 0|1' or 'recon <key> N'"); return true; }
    if (!strcmp(key, "preset")) { apply_preset(v); return true; }   // RECONPOST
    struct { const char* k; volatile LONG* p; int lo, hi; } t[] = {
        {"post", &g_post, 0, 1},   // RECONPOST (the render thread resets DLSS + both eyes' histories when it changes)
        {"gapfill", &g_gapfill, 0, 3}, {"rim", &g_rim, 0, 16}, {"debug", &g_debug, 0, 2}, {"history", &g_history, 0, 1}, {"edge", &g_edge, 0, 1},
        {"hole", &g_hole, 0, 1}, {"lf", &g_lfon, 0, 1}, {"reach", &g_reach, 4, 256}, {"lfnear", &g_lfnear, 0, 1}, {"clean", &g_clean, 0, 2},
        {"histsharp", &g_histsharp, 0, 100}, {"edgefill", &g_edgefill, 0, 1}, {"guard", &g_guard, 0, 4}, {"det", &g_det, 0, 1},
        {"unitm", &g_unitM, 1, 10000}, {"depthrev", &g_depthRev, 0, 1},
        {"nearcm", &g_nearcm, 0, 200}, {"moved", &g_moved, 0, 1}, {"shine", &g_shine, 0, 1} };
    for (auto& e : t) if (!strcmp(key, e.k)) {
        const LONG was = *e.p;
        *e.p = v < e.lo ? e.lo : v > e.hi ? e.hi : v; logf("recon: %s = %ld", e.k, *e.p);
        if (g_preset && preset_key(e.k) && *e.p != was) { g_preset = 0; logf("recon: preset -> 0 'Custom' (%s changed by hand)", e.k); }   // RECONPOST
        return true;
    }
    logf("recon: unknown key '%s'", key);
    return true;
}
// ini (akvr_settings.ini): stereo=recon and recon_<key>=N, read once at start
void akn_recon_load(const char* buf)
{
    if (!buf) return;
    if (strstr(buf, "\nstereo=recon") || !strncmp(buf, "stereo=recon", 12)) g_on = 1;
    // RECONPOST: post and histsharp too; recon_preset= LAST (a preset other than 0 sets its switches over the single keys)
    static const char* keys[] = { "gapfill", "rim", "history", "lf", "edgefill", "det", "debug", "nearcm", "moved", "shine", "post", "histsharp", "preset" };
    for (const char* k : keys) {
        char pat[40]; snprintf(pat, sizeof(pat), "\nrecon_%s=", k);
        const char* p = strstr(buf, pat);
        if (p) { char cmd[48]; snprintf(cmd, sizeof(cmd), "recon %s %d", k, atoi(p + strlen(pat))); akn_recon_cmd(cmd); }
    }
    logf("recon: at start %s (akvr_settings.ini stereo=), post %ld, preset %ld", g_on ? "ON" : "off", g_post, g_preset);
}
