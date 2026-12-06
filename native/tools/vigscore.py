# RECON0b: vignette score of pair captures. For each pair_<tag>.bmp: left eye half, luminance, mean of the outer ring
# (r > 0.8 of the half diagonal) / mean of the centre (r < 0.3) = "edge/centre". A pass whose skip RAISES edge/centre by a lot
# while the centre stays similar is the vignette. Also: mean abs difference to a reference shot (stillness / did the skip act).
# usage: python vigscore.py <dir> <ref tag> <tag> [<tag> ...]
import sys
import numpy as np
from PIL import Image

def load(d, t):
    a = np.asarray(Image.open(f"{d}/pair_{t}.bmp").convert("RGB"), dtype=np.float32)
    return a[:, : a.shape[1] // 2]

def score(a):
    y = a @ np.array([0.2126, 0.7152, 0.0722], np.float32)
    h, w = y.shape
    yy, xx = np.mgrid[0:h, 0:w]
    r = np.hypot((xx - w / 2) / (w / 2), (yy - h / 2) / (h / 2)) / np.sqrt(2)
    c = y[r < 0.3].mean(); e = y[r > 0.8].mean()
    return c, e, e / max(c, 1e-3)

d, ref = sys.argv[1], sys.argv[2]
R = load(d, ref)
c0, e0, q0 = score(R)
print(f"{ref:>14}: centre {c0:6.2f} edge {e0:6.2f} edge/centre {q0:.3f}")
for t in sys.argv[3:]:
    try:
        A = load(d, t)
    except Exception as x:
        print(f"{t:>14}: missing ({x})"); continue
    c, e, q = score(A)
    diff = np.abs(A - R).mean()
    print(f"{t:>14}: centre {c:6.2f} edge {e:6.2f} edge/centre {q:.3f} (x{q / q0:.2f})  diff to ref {diff:5.2f}")
