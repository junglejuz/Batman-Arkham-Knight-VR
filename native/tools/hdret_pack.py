"""HDRET S3 (2026-12-11): pack hdret_make.py / gfxfont.py output into the files the mod loads (akn\\hd\\).
  hdret_sheet.rgba     uint32 w, h, then RGBA8 rows (straight alpha; colour bled into transparent pixels so the GPU mips
                       do not darken the edges)
  hdret_manifest.txt   one line per reticle piece:  piece <name> <atlas x0 y0 x1 y1> <sheet x y w h>   (8x of the crop)
                       rb <cache slot w h> <hd w h>
  hdret_rb_ref.r8      uint32 w, h, then the glyph-cache slot pixels of the RB button as the game rasterised it (match key)
  hdret_rb_hd.r8       uint32 w, h, then the 8x outline coverage (same placement)
Usage: python hdret_pack.py <hd dir> <glyph cache dds> <slot x,y,w,h> <out dir>
"""
import os, struct, sys
import numpy as np
from PIL import Image
from scipy import ndimage as nd

HD, CACHE, SLOT, OUT = sys.argv[1:5]
os.makedirs(OUT, exist_ok=True)
K = 8
PIECES = [  # name, file, atlas crop box (x0, y0, x1, y1) as hd_decode.py cut it
    ("ring", "ring_dots.png", (1525, 1277, 1655, 1407)),
    ("shadow", "shadow.png", (1913, 1773, 1979, 1839)),
    ("bracket", "bracket.png", (1000, 1407, 1098, 1505)),
    ("needle", "needle.png", (2021, 0, 2048, 67)),
]
G = 64  # gutter (keeps the pieces apart down to mip 6)
pos = {"ring": (G, G), "bracket": (G + 1040 + G, G), "shadow": (G + 1040 + G, G + 784 + G), "needle": (G + 1040 + G + 528 + G, G + 784 + G)}
W = H = 2048
sheet = np.zeros((H, W, 4), np.uint8)
lines = []
for name, fn, box in PIECES:
    im = np.asarray(Image.open(os.path.join(HD, fn)).convert("RGBA")).copy()
    h, w = im.shape[:2]
    assert (w, h) == ((box[2] - box[0]) * K, (box[3] - box[1]) * K), (name, w, h, box)
    a = im[..., 3]
    if (a > 8).any():  # bleed: every pixel takes the colour of the nearest visible one
        _, (iy, ix) = nd.distance_transform_edt(a <= 8, return_indices=True)
        im[..., :3] = im[iy, ix, :3]
    x, y = pos[name]
    assert x + w <= W - G // 2 and y + h <= H - G // 2, name
    sheet[y:y + h, x:x + w] = im
    lines.append("piece %s %d %d %d %d %d %d %d %d" % ((name,) + box + (x, y, w, h)))
# the gutters take the colour of their piece too (bleed across the whole sheet)
a = sheet[..., 3]
_, (iy, ix) = nd.distance_transform_edt(a <= 8, return_indices=True)
rgb = sheet[iy, ix, :3]; sheet[..., :3] = np.where((a <= 8)[..., None], rgb, sheet[..., :3])
with open(os.path.join(OUT, "hdret_sheet.rgba"), "wb") as f:
    f.write(struct.pack("<II", W, H)); f.write(sheet.tobytes())
Image.fromarray(sheet).save(os.path.join(OUT, "hdret_sheet_preview.png"))

x, y, w, h = map(int, SLOT.split(","))
cache = np.frombuffer(open(CACHE, "rb").read()[148:], np.uint8).reshape(1024, 1024)
ref = cache[y:y + h, x:x + w].copy()
hd = np.asarray(Image.open(os.path.join(HD, "rb_plate.png")).convert("RGBA"))[..., 3].copy()
assert hd.shape == (h * K, w * K), hd.shape
for fn, arr in (("hdret_rb_ref.r8", ref), ("hdret_rb_hd.r8", hd)):
    with open(os.path.join(OUT, fn), "wb") as f:
        f.write(struct.pack("<II", arr.shape[1], arr.shape[0])); f.write(arr.tobytes())
lines.append("rb %d %d %d %d" % (w, h, hd.shape[1], hd.shape[0]))
open(os.path.join(OUT, "hdret_manifest.txt"), "w").write("\n".join(lines) + "\n")
print("\n".join(lines))
