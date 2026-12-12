"""HDRET S2 (2026-12-11, JJ: "create an HD upscaled version of the reticle elements and the RB HUD element ... recreate
them exactly, but at higher resolution"). Input: the HUD atlas crops hd_decode.py cut from a headset hddump (atlas
2048x1984 BC3; NOTES "HDRET S2"). Output: 8x pieces (RGBA PNG, straight alpha) + a preview sheet.

Pieces of the grapple reticle (one batched Scaleform draw, 7 entries, vs 05154232f7872d0d):
  e0 dotted ring  130x130 at atlas (1525,1277)  - 72 dots every 5 deg on a circle: redrawn from the measured dot profile
  e1/e2 shadow    66x66  at (1913,1773)         - soft dark donut (drawn twice at 40 % / 20 %): radial profile, smooth
  e3 bracket      98x98  at (1000,1407)         - grey strokes: centre lines traced, redrawn at the measured width
  e4-e6 needle    27x67  at (2021,0)            - filled shape (mirror-symmetric): crisp edge from a smoothed upscale
RB prompt (glyph cache, R8, vs 91e2b2225bf3ea04): plate with the letters cut out - crisp edge; shadow = smooth.
Usage: python hdret_make.py <decode dir> <out dir> [glyph-cache dds + rect x,y,w,h]
"""
import os, sys
import numpy as np
from PIL import Image, ImageFilter
from scipy import ndimage as nd
from skimage.morphology import skeletonize

K = 8
SRC, DST = sys.argv[1], sys.argv[2]
os.makedirs(DST, exist_ok=True)


def load(name):
    return np.asarray(Image.open(os.path.join(SRC, name)).convert("RGBA")).astype(np.float64)


def save(arr, name):
    Image.fromarray(np.clip(arr + 0.5, 0, 255).astype(np.uint8), "RGBA").save(os.path.join(DST, name))


def grid(h, w):
    yy, xx = np.mgrid[0:h * K, 0:w * K]
    return (xx + 0.5) / K, (yy + 0.5) / K  # output pixel centres in source pixel units


def dotted_ring():
    A = load("d00_e0.png"); al = A[..., 3]; h, w = al.shape
    lab, n = nd.label(al > 60)
    c = np.array(nd.center_of_mass(al, lab, range(1, n + 1)))[:, ::-1] + 0.5
    M = np.c_[2 * c, np.ones(n)]; s = np.linalg.lstsq(M, (c ** 2).sum(1), rcond=None)[0]
    cx, cy = s[:2]; R = np.sqrt(s[2] + cx * cx + cy * cy)
    ang = np.arctan2(c[:, 1] - cy, c[:, 0] - cx)
    step = 2 * np.pi / n
    phase = np.angle(np.exp(1j * n * ang).mean()) / n  # common phase of an exactly even spacing
    # Super-resolved dot profile: every source pixel by its distance to the nearest ideal dot centre.
    yy, xx = np.mgrid[0:h, 0:w]; px, py = xx + 0.5, yy + 0.5
    def nearest(px, py):
        a = np.arctan2(py - cy, px - cx)
        k = np.round((a - phase) / step); t = phase + k * step
        return np.hypot(px - (cx + R * np.cos(t)), py - (cy + R * np.sin(t)))
    d = nearest(px, py)
    bins = np.arange(0, 4.01, 0.1); idx = np.digitize(d.ravel(), bins) - 1
    prof = np.zeros((len(bins), 4)); cnt = np.zeros(len(bins))
    pre = np.concatenate([A[..., :3] * (al[..., None] / 255), al[..., None]], -1).reshape(-1, 4)  # premultiplied
    ok = idx < len(bins)
    np.add.at(prof, idx[ok], pre[ok]); np.add.at(cnt, idx[ok], 1)
    good = cnt > 0; prof[good] /= cnt[good, None]
    for ch in range(4):
        prof[~good, ch] = np.interp(np.flatnonzero(~good), np.flatnonzero(good), prof[good, ch])
    # Coverage of the measured dot: disc radius from its integrated alpha (source blur spreads it, the area stays).
    core = prof[:, 3] / 255
    area = (al[al > 60].sum() / 255) / n
    r = np.sqrt(area / np.pi)
    glow_a = prof[bins > r + 0.9, 3].max() / 255 if (bins > r + 0.9).any() else 0
    core_rgb = prof[0, :3] / max(prof[0, 3] / 255, 1e-3)
    tail = bins > r + 0.9
    glow_rgb = (prof[tail, :3].sum(0) / max(prof[tail, 3].sum() / 255, 1e-3)) if tail.any() else core_rgb
    X, Y = grid(h, w); dd = nearest(X, Y)
    cov = np.clip((r - dd) * K + 0.5, 0, 1)  # crisp disc, one output pixel of anti-aliasing
    glow = np.interp(dd, bins, prof[:, 3] / 255) * (dd > r)  # the original's faint halo outside the disc, kept soft
    a = np.maximum(cov, glow)
    rgb = (cov[..., None] * core_rgb + (1 - cov[..., None]) * glow_rgb)
    save(np.concatenate([rgb, a[..., None] * 255], -1), "ring_dots.png")
    return dict(n=n, cx=cx, cy=cy, R=R, r=r, phase_deg=np.degrees(phase), core=core_rgb.round(), glow=glow_rgb.round(),
                glow_a=round(float(glow_a), 3))


def radial_soft(name, out):
    A = load(name); h, w = A.shape[:2]
    al = A[..., 3]; yy, xx = np.mgrid[0:h, 0:w]
    cx = (al * (xx + 0.5)).sum() / al.sum(); cy = (al * (yy + 0.5)).sum() / al.sum()
    r = np.hypot(xx + 0.5 - cx, yy + 0.5 - cy)
    bins = np.arange(0, r.max() + 0.5, 0.25); idx = np.minimum((r / 0.25).astype(int), len(bins) - 1)
    pre = np.concatenate([A[..., :3] * (al[..., None] / 255), al[..., None]], -1).reshape(-1, 4)
    prof = np.zeros((len(bins), 4)); cnt = np.zeros(len(bins))
    np.add.at(prof, idx.ravel(), pre); np.add.at(cnt, idx.ravel(), 1)
    g = cnt > 0; prof[g] /= cnt[g, None]
    for ch in range(4):
        prof[~g, ch] = np.interp(np.flatnonzero(~g), np.flatnonzero(g), prof[g, ch])
    prof = nd.gaussian_filter1d(prof, 1.0, axis=0)
    X, Y = grid(h, w); ro = np.hypot(X - cx, Y - cy)
    p = np.stack([np.interp(ro, bins, prof[:, c]) for c in range(4)], -1)
    a = p[..., 3:4] / 255; rgb = np.where(a > 1e-3, p[..., :3] / np.maximum(a, 1e-3), 0)
    save(np.concatenate([rgb, p[..., 3:4]], -1), out)
    return dict(cx=round(cx, 2), cy=round(cy, 2))


def strokes(name, out):
    """Grey strokes (bracket): trace the centre lines on a smoothed 8x upscale, redraw at the measured width/alpha."""
    A = load(name); al = A[..., 3]; h, w = al.shape
    a_true = np.percentile(al[al > 30], 90)  # flat top of the strokes
    big = np.asarray(Image.fromarray(al.astype(np.uint8)).resize((w * K, h * K), Image.BICUBIC)).astype(np.float64)
    big = nd.gaussian_filter(big, K * 0.3)
    mask = big > a_true * 0.45
    sk = skeletonize(mask)
    dist = nd.distance_transform_edt(~sk) / K  # in source pixels
    # Stroke width from the source: integrated alpha / (a_true * centre-line length)
    length = sk.sum() / K
    width = (al.sum() / a_true) / max(length, 1)
    cov = np.clip((width / 2 - dist) * K + 0.5, 0, 1)
    cov = nd.gaussian_filter(cov, 0.6)  # soften the one-pixel steps of the traced line
    rgb = (A[..., :3] * al[..., None]).sum((0, 1)) / al.sum()
    o = np.concatenate([np.broadcast_to(rgb, cov.shape + (3,)), (cov * a_true)[..., None]], -1)
    save(o, out)
    return dict(alpha=round(a_true), width=round(width, 2), length=round(length, 1), rgb=rgb.round())


def filled(arr, out, mirror=False, rgb=None, sigma=0.35, extra=None):
    """Filled shape (needle, RB plate): crisp edge at half coverage of a lightly smoothed 8x upscale."""
    al = arr[..., 3] if arr.ndim == 3 else arr
    if mirror:
        al = (al + al[:, ::-1]) / 2
    h, w = al.shape
    peak = np.percentile(al[al > 20], 95)
    big = np.asarray(Image.fromarray(np.clip(al, 0, 255).astype(np.uint8)).resize((w * K, h * K), Image.BICUBIC)).astype(np.float64)
    big = nd.gaussian_filter(big, K * sigma) / peak
    t = np.clip((big - 0.5) * 2.2 + 0.5, 0, 1)  # edge ~1 output-pixel wide around the half-coverage line
    if rgb is None:
        rgb = (arr[..., :3] * al[..., None]).sum((0, 1)) / al.sum()
    save(np.concatenate([np.broadcast_to(rgb, t.shape + (3,)), (t * peak)[..., None]], -1), out)
    return dict(peak=round(peak), rgb=np.round(rgb))


info = {}
info["ring"] = dotted_ring()
info["shadow"] = radial_soft("d00_e1.png", "shadow.png")
def strokes_local(name, out, win=3.0):
    """Strokes of different widths close together (bracket): each line keeps its own width and brightness - an edge
    at half of the LOCAL peak of a lightly smoothed 8x upscale, alpha = that local peak (the original's line brightness)."""
    A = load(name); al = A[..., 3]; h, w = al.shape
    big = np.asarray(Image.fromarray(al.astype(np.uint8)).resize((w * K, h * K), Image.BICUBIC)).astype(np.float64)
    big = nd.gaussian_filter(np.clip(big, 0, 255), K * 0.25)
    peak = nd.maximum_filter(big, size=int(win * K))
    peak = nd.gaussian_filter(peak, K * 0.5)
    floor = np.percentile(al[al > 30], 90) * 0.3
    t = np.clip((big / np.maximum(peak, 1) - 0.5) * 3.0 + 0.5, 0, 1) * (peak > floor)
    rgb = (A[..., :3] * al[..., None]).sum((0, 1)) / al.sum()
    o = np.concatenate([np.broadcast_to(rgb, t.shape + (3,)), (t * peak)[..., None]], -1)
    save(o, out)
    return dict(rgb=rgb.round(), floor=round(floor))


info["bracket"] = strokes_local("d00_e3.png", "bracket.png")
info["needle"] = filled(load("d00_e4.png"), "needle.png", mirror=True)
if len(sys.argv) > 4:
    raw = open(sys.argv[3], "rb").read()[148:]
    cache = np.frombuffer(raw, np.uint8).reshape(1024, 1024).astype(np.float64)
    x, y, w, h = map(int, sys.argv[4].split(","))
    plate = cache[y:y + h, x:x + w]
    info["rb_plate"] = filled(plate, "rb_plate.png", rgb=np.array([255.0, 255, 255]), sigma=0.3)
    if len(sys.argv) > 5:
        x, y, w, h = map(int, sys.argv[5].split(","))
        sh = cache[y:y + h, x:x + w]
        big = np.asarray(Image.fromarray(sh.astype(np.uint8)).resize((w * K, h * K), Image.BICUBIC)).astype(np.float64)
        save(np.concatenate([np.full(big.shape + (3,), 255.0), big[..., None]], -1), "rb_shadow.png")
for k, v in info.items():
    print(k, v)

# preview: original (nearest 8x) | redraw, on dark grey
rows = [("d00_e0.png", "ring_dots.png"), ("d00_e1.png", "shadow.png"), ("d00_e3.png", "bracket.png"), ("d00_e4.png", "needle.png")]
tiles = []
for a, b in rows:
    s = Image.open(os.path.join(SRC, a)).convert("RGBA"); s = s.resize((s.size[0] * K, s.size[1] * K), Image.NEAREST)
    o = Image.open(os.path.join(DST, b)).convert("RGBA")
    for im in (s, o):
        bg = Image.new("RGBA", im.size, (60, 60, 60, 255)); bg.alpha_composite(im); tiles.append(bg.convert("RGB"))
W = max(t.size[0] for t in tiles[0::2]) * 2 + 30; H = sum(t.size[1] + 20 for t in tiles[0::2])
sheet = Image.new("RGB", (W, H), (20, 20, 20)); y = 0
for i in range(0, len(tiles), 2):
    sheet.paste(tiles[i], (0, y)); sheet.paste(tiles[i + 1], (W // 2 + 15, y)); y += tiles[i].size[1] + 20
sheet.save(os.path.join(DST, "preview.png"))
