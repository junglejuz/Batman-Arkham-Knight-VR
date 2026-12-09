# Renders every panel section (both versions) with knight_panel_preview.exe and writes PNGs + contact sheets to akvr/re/panel_preview.
import os, subprocess, sys
from PIL import Image
here = os.path.dirname(os.path.abspath(__file__)); root = os.path.normpath(os.path.join(here, '..', '..'))
out = os.path.join(root, 're', 'panel_preview'); os.makedirs(out, exist_ok=True)
exe = os.path.join(here, 'build', 'Release', 'knight_panel_preview.exe')
for ver in ('mine', 'fork'):
    for extra in ([], ['3']):
        subprocess.run([exe, out, ver] + extra, check=True)
    ims = []
    for i in range(16):
        b = os.path.join(out, '%s_%d.bmp' % (ver, i))
        if not os.path.exists(b): break
        im = Image.open(b).convert('RGB'); im.save(os.path.join(out, '%s_%d.png' % (ver, i))); os.remove(b); ims.append(im)
        f = os.path.join(out, '%s_%d_focus.bmp' % (ver, i))
        if os.path.exists(f): Image.open(f).convert('RGB').save(os.path.join(out, '%s_%d_focus.png' % (ver, i))); os.remove(f)
    cols = 3; rows = (len(ims) + cols - 1) // cols; t = 480
    sheet = Image.new('RGB', (cols * t, rows * t), (0, 0, 0))
    for k, im in enumerate(ims): sheet.paste(im.resize((t, t), Image.LANCZOS), ((k % cols) * t, (k // cols) * t))
    sheet.save(os.path.join(out, '%s_all.png' % ver)); print('%s: %d sections -> %s' % (ver, len(ims), out))
