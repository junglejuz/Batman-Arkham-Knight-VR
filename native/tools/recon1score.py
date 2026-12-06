# RECON1 scoring (NOTES "TEST PLAN RECON1"). usage: python recon1score.py <run dir>
# - flicker: frame-to-frame change of each eye over consecutive pair shots, head still (all pixels / edge pixels), recon vs native
# - same camera (eyesame 1): left vs right of one pair - with the rebuild exact they are identical
# - vignette: radial brightness ratio skip-on / skip-off, per ring (centre -> corners), each toggle pair
import sys
import numpy as np
from PIL import Image

d = sys.argv[1]
def pair(n):
    a = np.asarray(Image.open(f"{d}/pair_{n}.bmp").convert("RGB"), dtype=np.float32)
    w = a.shape[1] // 2
    return a[:, :w], a[:, w:]
def edges(a):
    g = np.zeros(a.shape[:2], bool)
    y = a.mean(2)
    g[:, :-1] |= np.abs(np.diff(y, axis=1)) > 24
    g[:-1, :] |= np.abs(np.diff(y, axis=0)) > 24
    return g
def flicker(names):
    P = [pair(n) for n in names]
    out = {}
    for e, nm in ((0, "L"), (1, "R")):
        alls, eds = [], []
        for a, b in zip(P, P[1:]):
            x, y = a[e], b[e]
            df = np.abs(x - y).mean(2)
            alls.append(df.mean()); eds.append(df[edges(x)].mean())
        out[nm] = (np.mean(alls), np.mean(eds))
    return out
def show(tag, names):
    try:
        f = flicker(names)
        print(f"{tag:>18}: L all {f['L'][0]:5.2f} edges {f['L'][1]:5.2f} | R all {f['R'][0]:5.2f} edges {f['R'][1]:5.2f}")
    except Exception as x:
        print(f"{tag:>18}: missing ({x})")
show("native n1-n2", ["n1", "n2"])
show("native n3-n4", ["n3", "n4"])
show("recon r1_1..4", [f"r1_{k}" for k in range(1, 5)])
show("recon hist0 a-b", ["r1_h0a", "r1_h0b"])
for n in ("r1_same1", "r1_same2"):
    try:
        L, R = pair(n)
        df = np.abs(L - R).mean(2)
        print(f"{n:>18}: same camera L-R mean {df.mean():.3f}, 99th pct {np.percentile(df, 99):.2f}, edges {df[edges(L)].mean():.2f}")
    except Exception as x:
        print(f"{n:>18}: missing ({x})")
# vignette: ring ratios
def rings(a, n=6):
    y = a @ np.array([0.2126, 0.7152, 0.0722], np.float32)
    h, w = y.shape
    yy, xx = np.mgrid[0:h, 0:w]
    r = np.hypot((xx - w / 2) / (w / 2), (yy - h / 2) / (h / 2)) / np.sqrt(2)
    return np.array([y[(r >= k / n) & (r < (k + 1) / n)].mean() for k in range(n)])
for k in (1, 2, 3):
    try:
        on, off = rings(pair(f"v_on{k}")[0]), rings(pair(f"v_off{k}")[0])
        print(f"   vignette pair {k}: on/off by ring (centre -> corner) " + " ".join(f"{x:.3f}" for x in on / np.maximum(off, 1e-3)))
    except Exception as x:
        print(f"   vignette pair {k}: missing ({x})")
