"""HDRET (2026-12-11): read DefineFont3 glyph outlines from the game's font movie (fonts_en.upk -> CFX -> fonts_en.gfx,
NOTES "HDRET S2"), so the RB button can be redrawn from its exact vector outline instead of the 51x35 glyph-cache copy.
Usage: python gfxfont.py <fonts_en.gfx> sheet <font substring> <out.png>     - every private-use glyph with its code
       python gfxfont.py <fonts_en.gfx> render <font substring> <hexcode> <height px> <out.png>
"""
import struct, sys
from PIL import Image, ImageDraw


class Bits:
    def __init__(s, d, p): s.d, s.p, s.b = d, p, 0
    def u(s, n):
        v = 0
        for _ in range(n):
            v = (v << 1) | ((s.d[s.p] >> (7 - s.b)) & 1); s.b += 1
            if s.b == 8: s.b = 0; s.p += 1
        return v
    def s(s, n):
        v = s.u(n)
        return v - (1 << n) if n and v & (1 << (n - 1)) else v


def shape_paths(d, p):
    """SHAPE records -> list of closed point lists (EM units *20), curves flattened."""
    bt = Bits(d, p); nf, nl = bt.u(4), bt.u(4)
    x = y = 0; paths = []; cur = []
    while True:
        if bt.u(1) == 0:  # style change / end
            fl = bt.u(5)
            if fl == 0: break
            if fl & 1:
                n = bt.u(5); x, y = bt.s(n), bt.s(n)
                if cur: paths.append(cur)
                cur = [(x, y)]
            if fl & 2: bt.u(nf)
            if fl & 4: bt.u(nf)
            if fl & 8: bt.u(nl)
            if fl & 16: break  # new styles not used in fonts
        else:
            straight = bt.u(1); n = bt.u(4) + 2
            if straight:
                if bt.u(1): dx, dy = bt.s(n), bt.s(n)
                else:
                    dx = dy = 0
                    if bt.u(1): dy = bt.s(n)
                    else: dx = bt.s(n)
                x += dx; y += dy; cur.append((x, y))
            else:
                cx, cy = x + bt.s(n), y + bt.s(n); ax, ay = cx + bt.s(n), cy + bt.s(n)
                for i in range(1, 9):
                    t = i / 8
                    cur.append(((1 - t) ** 2 * x + 2 * (1 - t) * t * cx + t * t * ax, (1 - t) ** 2 * y + 2 * (1 - t) * t * cy + t * t * ay))
                x, y = ax, ay
    if cur: paths.append(cur)
    return paths


def fonts(path):
    d = open(path, "rb").read()[8:]
    nb = d[0] >> 3; p = (5 + 4 * nb + 7) // 8 + 4; out = {}
    while p < len(d) - 2:
        h = struct.unpack_from("<H", d, p)[0]; code, L = h >> 6, h & 63; p += 2
        if L == 63: L = struct.unpack_from("<I", d, p)[0]; p += 4
        if code == 75:
            flags = d[p + 2]; n = d[p + 4]; name = d[p + 5:p + 5 + n].rstrip(b"\0").decode("latin1"); q = p + 5 + n
            ng = struct.unpack_from("<H", d, q)[0]; q += 2; wide = flags & 8; w = 4 if wide else 2
            offs = [struct.unpack_from("<I" if wide else "<H", d, q + i * w)[0] for i in range(ng + 1)]
            codes = [struct.unpack_from("<H", d, q + offs[ng] + i * 2)[0] for i in range(ng)]
            out[name] = {c: shape_paths(d, q + offs[i]) for i, c in enumerate(codes)}
        if code == 0: break
        p += L
    return out


def render(paths, height, pad=4, scale=None):
    pts = [pt for pa in paths for pt in pa]
    if not pts: return Image.new("L", (8, 8))
    x0 = min(p[0] for p in pts); x1 = max(p[0] for p in pts); y0 = min(p[1] for p in pts); y1 = max(p[1] for p in pts)
    s = scale or (height - 2 * pad) / max(1, y1 - y0)
    ss = 4  # supersample
    W = int((x1 - x0) * s + 2 * pad) * ss; H = int((y1 - y0) * s + 2 * pad) * ss
    # even-odd fill: XOR each contour
    acc = Image.new("1", (W, H), 0)
    for pa in paths:
        m = Image.new("1", (W, H), 0)
        ImageDraw.Draw(m).polygon([((px - x0) * s * ss + pad * ss, (py - y0) * s * ss + pad * ss) for px, py in pa], fill=1)
        acc = Image.fromarray((__import__("numpy").asarray(acc) ^ __import__("numpy").asarray(m)))
    return acc.convert("L").resize((W // ss, H // ss), Image.LANCZOS), (x0, y0, x1, y1, s)


def fit_to_cache(paths, tgt, k=8):
    """Place the outline exactly on a glyph-cache slot (tgt = slot coverage 0..1). Returns (rms, scale, ox, oy, hd)."""
    import numpy as np
    H, W = tgt.shape
    def rast(s, ox, oy, k=1, ss=4):
        acc = np.zeros((H * k * ss, W * k * ss), bool)
        for pa in paths:
            m = Image.new("1", (W * k * ss, H * k * ss), 0)
            ImageDraw.Draw(m).polygon([((x * s + ox) * k * ss, (y * s + oy) * k * ss) for x, y in pa], fill=1)
            acc ^= np.asarray(m)
        return acc.reshape(H * k, ss, W * k, ss).mean((1, 3))
    pts = np.array([p for pa in paths for p in pa]); g0 = pts.min(0); g1 = pts.max(0)
    ys, xs = np.nonzero(tgt > 0.5)
    s0 = (xs.max() - xs.min() + 1) / (g1[0] - g0[0]); ox0 = xs.min() - g0[0] * s0; oy0 = ys.min() - g0[1] * s0
    best = None
    for s in s0 * np.linspace(0.96, 1.04, 17):
        for ox in ox0 + np.linspace(-1, 1, 9):
            for oy in oy0 + np.linspace(-1, 1, 9):
                e = ((rast(s, ox, oy) - tgt) ** 2).mean()
                if best is None or e < best[0]: best = (e, s, ox, oy)
    for st in ((0.004, 0.12), (0.001, 0.03)):
        e, s, ox, oy = best
        for ds in np.linspace(-2, 2, 5) * st[0] * s:
            for dx in np.linspace(-2, 2, 5) * st[1]:
                for dy in np.linspace(-2, 2, 5) * st[1]:
                    e2 = ((rast(s + ds, ox + dx, oy + dy) - tgt) ** 2).mean()
                    if e2 < best[0]: best = (e2, s + ds, ox + dx, oy + dy)
    e, s, ox, oy = best
    return np.sqrt(e), s, ox, oy, rast(s, ox, oy, k=k)


if __name__ == "__main__":
    F = fonts(sys.argv[1]); mode = sys.argv[2]
    if mode == "fit":  # fit <font> <hexcode> <cache dds R8 1024> x,y,w,h <out rgba png>
        import numpy as np
        name = next(n for n in F if sys.argv[3].lower() in n.lower())
        cache = np.frombuffer(open(sys.argv[5], "rb").read()[148:], np.uint8).reshape(1024, 1024) / 255.0
        x, y, w, h = map(int, sys.argv[6].split(","))
        rms, s, ox, oy, hd = fit_to_cache(F[name][int(sys.argv[4], 16)], cache[y:y + h, x:x + w])
        a = (hd * 255 + 0.5).astype(np.uint8)
        Image.merge("RGBA", [Image.new("L", (a.shape[1], a.shape[0]), 255)] * 3 + [Image.fromarray(a)]).save(sys.argv[7])
        print("fit rms %.4f scale %.7f offset %.3f %.3f -> %s %dx%d" % (rms, s, ox, oy, sys.argv[7], a.shape[1], a.shape[0]))
        sys.exit(0)
    name = next(n for n in F if sys.argv[3].lower() in n.lower())
    if mode == "sheet":
        g = {c: p for c, p in F[name].items() if c >= 0xE000}
        cell = 96; cols = 12; rows = (len(g) + cols - 1) // cols
        sheet = Image.new("L", (cols * cell, rows * (cell + 16)), 30); dr = ImageDraw.Draw(sheet)
        for i, (c, pa) in enumerate(sorted(g.items())):
            im, _ = render(pa, 72)
            im.thumbnail((cell - 8, cell - 8))
            x, y = (i % cols) * cell, (i // cols) * (cell + 16)
            sheet.paste(im, (x + 4, y + 4)); dr.text((x + 4, y + cell), "%04x" % c, fill=200)
        sheet.save(sys.argv[4]); print(name, len(g), "glyphs")
    else:
        c = int(sys.argv[4], 16); im, box = render(F[name][c], int(sys.argv[5]))
        im.save(sys.argv[6]); print(name, hex(c), im.size, box)
