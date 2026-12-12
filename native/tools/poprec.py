"""POPREC analyser (MKR-10, 2026-12-10): reads the HUD ring dumps (akn\\ring<dn>_<k>_<ms>ms_<why>_{hud,mkL,mkR}.bmp, 24 frames each:
the flat HUD sheet + both eyes' 3D marker layers, middle 60 %, half size over grey 96) and finds things that appear for only 1-3 frames
(a "pop"), per layer, with position and size. usage: python poprec.py <akn folder> [dump numbers...] [--strip out_dir]"""
import sys, os, re, glob, collections
import numpy as np
from PIL import Image
from scipy import ndimage

def load(p):
    a = np.asarray(Image.open(p).convert('RGB')).astype(np.int16)
    return (np.abs(a - 96).max(axis=2) > 24)          # anything not the grey background

def blobs(mask):
    m = ndimage.binary_dilation(mask[::4, ::4], iterations=2)
    lab, n = ndimage.label(m)
    out = []
    for i, sl in enumerate(ndimage.find_objects(lab), 1):
        area = int((lab[sl] == i).sum())
        if area < 4: continue
        cy = (sl[0].start + sl[0].stop) / 2 * 4; cx = (sl[1].start + sl[1].stop) / 2 * 4
        out.append((cx, cy, (sl[1].stop - sl[1].start) * 4, (sl[0].stop - sl[0].start) * 4, area))
    return out

def near(b, L, tol=40):
    return any(abs(b[0] - c[0]) < tol and abs(b[1] - c[1]) < tol and abs(b[2] - c[2]) < tol * 1.5 for c in L)

def main():
    d = sys.argv[1]; args = sys.argv[2:]; strip = None
    if '--strip' in args: i = args.index('--strip'); strip = args[i + 1]; args = args[:i] + args[i + 2:]
    files = glob.glob(os.path.join(d, 'ring*_hud.bmp'))
    dumps = collections.defaultdict(dict)
    for f in files:
        m = re.search(r'ring(\d+)_(\d+)_(\d+)ms_(\w+?)_hud\.bmp$', os.path.basename(f))
        if m: dumps[int(m.group(1))][int(m.group(2))] = f
    sel = [int(a) for a in args] if args else sorted(dumps)
    total = collections.Counter()
    for dn in sel:
        fr = dumps.get(dn, {}); ks = sorted(fr)
        if len(ks) < 3: continue
        lay = {}
        for which in ('hud', 'mkL', 'mkR'):
            lay[which] = [blobs(load(fr[k].replace('_hud.bmp', '_%s.bmp' % which))) if os.path.exists(fr[k].replace('_hud.bmp', '_%s.bmp' % which)) else [] for k in ks]
        pops = []
        for which, B in lay.items():
            for i in range(len(ks)):
                for b in B[i]:
                    # present now, absent in frames i-2..i-1 AND i+1..i+2 (a 1-frame pop) - or a 2-3 frame pop with both sides absent
                    for w in (1, 2, 3):
                        if i - 1 < 0 or i + w > len(ks) - 1: continue
                        inside = all(near(b, B[j]) for j in range(i, min(i + w, len(ks))))
                        if inside and not near(b, B[i - 1]) and not near(b, B[i + w]) and i + w < len(ks):
                            pops.append((which, ks[i], w, [round(v) for v in b])); break
        # keep only appearances, not steady motion: a moving blob also "pops" each frame - drop pops whose neighbours have a
        # blob of the same size within 120 px (= the same thing moved)
        real = []
        for p in pops:
            which, k, w, b = p; i = ks.index(k); B = lay[which]
            moved = any(abs(b[0] - c[0]) < 120 and abs(b[1] - c[1]) < 120 and abs(b[2] - c[2]) < 30 and abs(b[3] - c[3]) < 30 for j in (i - 1, i + w) if 0 <= j < len(ks) for c in B[j])
            if not moved: real.append(p)
        for p in real: total[p[0]] += 1
        print('dump %d: %d frames | pops %s' % (dn, len(ks), ' ; '.join('%s frame %d (%d fr) at x %d y %d size %dx%d' % (p[0], p[1], p[2], *p[3][:4]) for p in real) or 'none'))
        if strip and real:
            os.makedirs(strip, exist_ok=True)
            for which, k, w, b in real[:6]:
                i = ks.index(k); row = []
                for j in range(max(0, i - 2), min(len(ks), i + w + 2)):
                    ims = [Image.open(fr[ks[j]].replace('_hud.bmp', '_%s.bmp' % t)).convert('RGB') for t in ('hud', 'mkL', 'mkR') if os.path.exists(fr[ks[j]].replace('_hud.bmp', '_%s.bmp' % t))]
                    col = Image.new('RGB', (ims[0].width, sum(im.height for im in ims)))
                    y = 0
                    for im in ims: col.paste(im, (0, y)); y += im.height
                    row.append(col.resize((col.width // 3, col.height // 3)))
                out = Image.new('RGB', (sum(c.width for c in row), row[0].height))
                x = 0
                for c in row: out.paste(c, (x, 0)); x += c.width
                out.save(os.path.join(strip, 'pop_d%02d_%s_f%02d.png' % (dn, which, k)))
    print('TOTAL pops by layer:', dict(total))

if __name__ == '__main__':
    main()
