# HDRET S2 (2026-12-11): decode an hddump draw of the batched Scaleform shader (vs 05154232f7872d0d, stride 12).
# VS (ShaderFixesDM 05154232f7872d0d-vs.txt): entry = v0.z*1530 (COLOR byte z / 6 per entry); cb0 rows 14+6e+{0 cx add,
# 1 cx mul, 2/3 position rows, 4/5 texgen rows}; uv = (dot(pos,row4), dot(pos,row5)) into t0 (HUD atlas).
# Usage: python hd_decode.py <dump dir> <draw nn> [out dir]  -> per-entry atlas crops + a table.
import struct, sys, os
from PIL import Image

d, nn = sys.argv[1], sys.argv[2]
out = sys.argv[3] if len(sys.argv) > 3 else os.path.join(d, "decode")
os.makedirs(out, exist_ok=True)
vb = open(os.path.join(d, f"d{nn}_vb.bin"), "rb").read()
ib = open(os.path.join(d, f"d{nn}_ib.bin"), "rb").read()
cb = open(os.path.join(d, f"d{nn}_vs0.bin"), "rb").read()
rows = [struct.unpack_from("4f", cb, i * 16) for i in range(len(cb) // 16)]
idx = struct.unpack(f"{len(ib)//2}H", ib)
verts = []
for i in range(len(vb) // 12):
    c = vb[i * 12:i * 12 + 4]; x, y = struct.unpack_from("2f", vb, i * 12 + 4)
    verts.append((c, x, y))
mn = min(idx)
atlas = None
for f in os.listdir(d):
    if f.endswith(".dds"):
        try: im = Image.open(os.path.join(d, f))
        except Exception: continue
        if im.size == (2048, 1984): atlas = im
ents = {}
for i, (c, x, y) in enumerate(verts):
    e = round(c[2] / 255 * 1530.06 + 0.1) // 6 if False else int(c[2] / 255.0 * 1530.059937 + 0.1) // 6
    ents.setdefault(e, []).append((i, c, x, y))
print(f"{len(verts)} verts, {len(idx)} idx (min {mn} max {max(idx)}), cb rows {len(rows)}")
for e, vs in sorted(ents.items()):
    b = 14 + 6 * e
    if b + 5 >= len(rows): print("entry", e, "rows out of range"); continue
    add, mul, p0, p1, t0, t1 = rows[b:b + 6]
    xs = [v[2] for v in vs]; ys = [v[3] for v in vs]
    us = [t0[0] * x + t0[1] * y + t0[3] for _, _, x, y in vs]
    vv = [t1[0] * x + t1[1] * y + t1[3] for _, _, x, y in vs]
    print(f"entry {e}: {len(vs)} verts  pos x {min(xs):.1f}..{max(xs):.1f} y {min(ys):.1f}..{max(ys):.1f}")
    print(f"   cxadd {tuple(round(a,4) for a in add)} cxmul {tuple(round(a,4) for a in mul)}")
    print(f"   pos rows {tuple(round(a,8) for a in p0)} {tuple(round(a,8) for a in p1)}")
    print(f"   uv u {min(us):.4f}..{max(us):.4f} v {min(vv):.4f}..{max(vv):.4f}  colours {sorted(set(bytes(v[1]).hex() for v in vs))[:4]}")
    if atlas and -0.01 <= min(us) and max(us) <= 1.01 and -0.01 <= min(vv) and max(vv) <= 1.01:
        bx = (max(0,int(min(us) * 2048)), max(0,int(min(vv) * 1984)), min(2048,int(max(us) * 2048 + 1)), min(1984,int(max(vv) * 1984 + 1)))
        print(f"   atlas px {bx} = {bx[2]-bx[0]}x{bx[3]-bx[1]}")
        cr = atlas.crop(bx); cr.save(os.path.join(out, f"d{nn}_e{e}.png"))
