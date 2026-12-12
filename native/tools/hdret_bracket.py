"""HDRET bracket v2 (2026-12-11, JJ in the headset: the traced bracket "has wobbly edges"). Rebuilds the grapple
reticle's bracket (atlas 1000,1407 98x98) as GEOMETRY instead of a trace: three identical segments 120 deg apart, each
= an outer arc with pointed ends + a closed loop (inner arc + two straight diagonals to the outer arc), one stroke width,
plus the three short dashes beside one segment. The parameters are fitted to the original crop (box-filtered, blurred
model vs the source alpha), then the shape is drawn at 8x with a one-output-pixel anti-aliased edge = smooth edges.
Usage: python hdret_bracket.py <decode dir with d00_e3.png> <out dir>   -> bracket.png (8x RGBA) + bracket_fit.png
"""
import os, sys, json
import numpy as np
from PIL import Image
from scipy import ndimage as nd
from scipy.optimize import least_squares

K = 8
SRC, DST = sys.argv[1], sys.argv[2]
os.makedirs(DST, exist_ok=True)
A = np.asarray(Image.open(os.path.join(SRC, "d00_e3.png")).convert("RGBA")).astype(np.float64)
AL = A[..., 3]; H, W = AL.shape
RGB = (A[..., :3] * AL[..., None]).sum((0, 1)) / AL.sum()


def seg_dist(px, py, x0, y0, x1, y1):
    dx, dy = x1 - x0, y1 - y0
    t = np.clip(((px - x0) * dx + (py - y0) * dy) / max(dx * dx + dy * dy, 1e-9), 0, 1)
    return np.hypot(px - (x0 + t * dx), py - (y0 + t * dy))


def wrap(a):
    return (a + np.pi) % (2 * np.pi) - np.pi


# Per segment k (base angle phi + k*120 deg): main outer arc at R1 from a0k..a1k (pointed ends); the loop = outer side arc
# at R2 (just inside R1) from c0k..c1k, inner arc at ri from b0k..b1k, diagonals (ri,b0)-(R2,c0) and (ri,b1)-(R2,c1).
# The three loops are NOT placed alike (measured: segments 2 and 3 shifted ~6-9 deg), so the angles are per segment.
NAMES = ["cx", "cy", "phi", "R1", "R2", "ri", "w1", "w2", "taper", "blur", "dang", "dstep", "dr0", "dr1", "dw", "da"]
for k in range(3):
    NAMES += ["a0%d" % k, "a1%d" % k, "c0%d" % k, "c1%d" % k, "b0%d" % k, "b1%d" % k, "ao%d" % k, "al%d" % k]
ANG = {"phi", "dang", "dstep"} | {n for n in NAMES if n[0] in "acb" and n[1] in "01"}


def render(p, px, py, aa):
    """Alpha (0..255) at points px, py (source pixel units). aa = edge width in source pixels."""
    q = dict(zip(NAMES, p))
    x, y = px - q["cx"], py - q["cy"]
    r = np.hypot(x, y); th = np.arctan2(y, x)
    out = np.zeros_like(px)
    cov = lambda d: np.clip((-d) / aa + 0.5, 0, 1)
    pt = lambda rad, ang: (rad * np.cos(ang), rad * np.sin(ang))
    for k in range(3):
        base = q["phi"] + k * 2 * np.pi / 3
        rel = wrap(th - base)
        a0, a1 = q["a0%d" % k], q["a1%d" % k]
        inside = (rel >= a0) & (rel <= a1)
        ends = np.minimum(rel - a0, a1 - rel) * q["R1"]
        h = q["w1"] / 2 * np.clip(ends / max(q["taper"], 1e-3), 0, 1)
        d_main = np.where(inside, np.abs(r - q["R1"]) - h, 1e9)
        b0, b1, c0, c1 = q["b0%d" % k], q["b1%d" % k], q["c0%d" % k], q["c1%d" % k]
        d = np.where((rel >= b0) & (rel <= b1), np.abs(r - q["ri"]), 1e9)
        d = np.minimum(d, np.where((rel >= c0) & (rel <= c1), np.abs(r - q["R2"]), 1e9))
        for bb, cc in ((b0, c0), (b1, c1)):
            (x0, y0), (x1, y1) = pt(q["ri"], base + bb), pt(q["R2"], base + cc)
            d = np.minimum(d, seg_dist(x, y, x0, y0, x1, y1))
        out = np.maximum(out, cov(d_main) * q["ao%d" % k])
        out = np.maximum(out, cov(d - q["w2"] / 2) * q["al%d" % k])
    for i in range(3):   # three dashes: short radial strokes dr0..dr1 at angles dang + i*dstep
        a = q["dang"] + i * q["dstep"]
        (x0, y0), (x1, y1) = pt(q["dr0"], a), pt(q["dr1"], a)
        out = np.maximum(out, cov(seg_dist(x, y, x0, y0, x1, y1) - q["dw"] / 2) * q["da"])
    return out

S = 4  # fit: supersample 4x4 per source pixel, box average, then blur
yy, xx = np.mgrid[0:H * S, 0:W * S]
FX, FY = (xx + 0.5) / S, (yy + 0.5) / S


def model(p):
    m = render(p, FX, FY, 1.0 / S).reshape(H, S, W, S).mean((1, 3))
    return nd.gaussian_filter(m, max(p[NAMES.index("blur")], 0.05))


def first_guess():
    d = np.radians
    v = dict(cx=49.2, cy=48.93, phi=d(90), R1=41.1, R2=39.7, ri=33.1, w1=1.7, w2=1.5, taper=3.0, blur=0.45,
             dang=d(324), dstep=d(6), dr0=46.2, dr1=47.8, dw=1.6, da=105)
    seg = [(-45, 45, -27, 27, -18, 18, 75, 80), (-45, 45, -33, 21, -24, 12, 105, 105), (-45, 45, -36, 18, -27, 9, 105, 105)]
    for k, s in enumerate(seg):
        for n, val in zip(("a0", "a1", "c0", "c1", "b0", "b1"), s[:6]):
            v["%s%d" % (n, k)] = d(val)
        v["ao%d" % k], v["al%d" % k] = s[6], s[7]
    return np.array([v[n] for n in NAMES])


def resid(p):
    return (model(p) - AL).ravel()


p0 = first_guess()
lo = p0.copy(); hi = p0.copy()
for i, n in enumerate(NAMES):
    if n in ANG: dl = 0.15 if n != "dstep" else 0.05
    elif n in ("cx", "cy", "R1", "R2", "ri", "dr0", "dr1"): dl = 1.5
    elif n in ("w1", "w2", "dw"): dl = 1.0
    elif n == "taper": dl = 3.0
    elif n == "blur": dl = 0.4
    else: lo[i], hi[i] = 20, 255; continue
    lo[i] -= dl; hi[i] += dl
lo[NAMES.index("taper")] = 0.2; lo[NAMES.index("blur")] = 0.05
fit = least_squares(resid, p0, bounds=(lo, hi), diff_step=1e-3, max_nfev=400)
p = fit.x
q = dict(zip(NAMES, p))
rms = np.sqrt(np.mean(resid(p) ** 2)); rms0 = np.sqrt(np.mean(resid(p0) ** 2))
print("rms first guess %.2f -> fit %.2f (alpha 0..255), status %d" % (rms0, rms, fit.status))
for n in NAMES:
    v = q[n]
    print("  %-6s %s" % (n, ("%.2f deg" % np.degrees(v)) if n in ANG else "%.3f" % v))
json.dump({n: float(q[n]) for n in NAMES}, open(os.path.join(DST, "bracket_fit.json"), "w"), indent=1)

# EVEN (JJ 2026-12-11: "I don't think that bracket ring should be darker at the bottom"): the source's bottom segment is ~23 %
# dimmer (alpha 79 vs 102). JJ then: "match the original" - so only with --even (off by default).
for n in (("ao", "al") if "--even" in sys.argv else ()):
    q[n + "0"] = (q[n + "1"] + q[n + "2"]) / 2
p = np.array([q[n] for n in NAMES])
# 8x crisp redraw: one output pixel of anti-aliasing, no blur
yy, xx = np.mgrid[0:H * K, 0:W * K]
a8 = render(p, (xx + 0.5) / K, (yy + 0.5) / K, 1.0 / K)
o = np.concatenate([np.broadcast_to(RGB, a8.shape + (3,)), a8[..., None]], -1)
Image.fromarray(np.clip(o + 0.5, 0, 255).astype(np.uint8), "RGBA").save(os.path.join(DST, "bracket.png"))
# check sheet: source 8x nearest | model at source res 8x nearest | 8x redraw ; on dark grey
def tile(arr_a):
    t = np.zeros(arr_a.shape + (3,)) + 40
    t += (arr_a[..., None] / 255) * (RGB - 40)
    return Image.fromarray(np.clip(t, 0, 255).astype(np.uint8))
src = tile(AL).resize((W * K, H * K), Image.NEAREST); mod = tile(model(p)).resize((W * K, H * K), Image.NEAREST)
sheet = Image.new("RGB", (W * K * 3 + 40, H * K), (15, 15, 15))
sheet.paste(src, (0, 0)); sheet.paste(mod, (W * K + 20, 0)); sheet.paste(tile(a8), (2 * W * K + 40, 0))
sheet.save(os.path.join(DST, "bracket_fit.png"))
print("rgb", RGB.round())
