"""Diagnostic: ray-cast Batman's front (bind pose) against the real mesh triangles and the fitted capsules.

Usage:  python front_gap.py <body.pskx> <head.psk> <BatmanBodyCollisionData.cs> [region-filter e.g. 0]
Prints, per grid cell on the front of the torso, how far the collision surface sits in front of (+) or behind (-)
the visible surface. Positive numbers are "hand stops in the air".
"""
import re
import struct
import sys

import numpy as np

from psk import global_bind, read_psk


def read_tris(path):
    pts, idx = read_tri_indices(path)
    return pts[idx]  # (n, 3, 3)


def read_tri_indices(path):
    data = open(path, 'rb').read()
    off, chunks = 0, {}
    while off + 32 <= len(data):
        cid, _f, size, count = struct.unpack_from('<20siii', data, off)
        chunks[cid.split(b'\0')[0].decode()] = (off + 32, size, count)
        off += 32 + size * count
    pts, _, _ = read_psk(path)
    o, size, count = chunks['VTXW0000']
    wedge_pt = np.empty(count, np.int64)
    for i in range(count):
        if size == 16:
            wedge_pt[i] = struct.unpack_from('<I', data, o + i * size)[0] if len(pts) > 65536 else \
                struct.unpack_from('<H', data, o + i * size)[0]
    key = 'FACE3200' if 'FACE3200' in chunks else 'FACE0000'
    o, size, count = chunks[key]
    fmt = '<3I' if key == 'FACE3200' else '<3H'
    tris = np.array([struct.unpack_from(fmt, data, o + i * size) for i in range(count)], np.int64)
    return pts, wedge_pt[tris]  # points, (n, 3) point indices


def ray_mesh(orig, d, tris):
    v0, v1, v2 = tris[:, 0], tris[:, 1], tris[:, 2]
    e1, e2 = v1 - v0, v2 - v0
    p = np.cross(d, e2)
    det = (e1 * p).sum(1)
    ok = np.abs(det) > 1e-9
    inv = np.where(ok, 1.0 / np.where(ok, det, 1), 0)
    t_ = orig - v0
    u = (t_ * p).sum(1) * inv
    q = np.cross(t_, e1)
    v = (q * d).sum(1) * inv
    t = (e2 * q).sum(1) * inv
    hit = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 0)
    return t[hit].min() if hit.any() else np.inf


def ray_capsule(orig, d, a, b, r, steps=400, far=80.0):
    ts = np.linspace(0, far, steps)
    pts = orig + np.outer(ts, d)
    ab = b - a
    tt = np.clip(((pts - a) @ ab) / max(ab @ ab, 1e-9), 0, 1)
    dist = np.linalg.norm(pts - (a + np.outer(tt, ab)), axis=1) - r
    inside = np.nonzero(dist <= 0)[0]
    return ts[inside[0]] if len(inside) else np.inf


def main():
    body, head, data_cs = sys.argv[1:4]
    region_filter = int(sys.argv[4]) if len(sys.argv) > 4 else None
    tris = np.concatenate([read_tris(body), read_tris(head)])
    _, bones, _ = read_psk(head)
    bind = global_bind(bones)
    index = {b['name']: i for i, b in enumerate(bones)}
    rows = re.findall(r'\("(\w+)", (\d), (\d), ([-\d.]+)f, ([-\d.]+)f, ([-\d.]+)f, ([-\d.]+)f, ([-\d.]+)f, '
                      r'([-\d.]+)f, ([-\d.]+)f\)', open(data_cs).read())
    caps = []
    for name, mask, region, *v in rows:
        if region_filter is not None and int(region) != region_filter:
            continue
        r_mat, t = bind[index[name]]
        v = [float(x) for x in v]
        caps.append((name, t + r_mat @ np.array(v[0:3]), t + r_mat @ np.array(v[3:6]), v[6]))
    d = np.array([0.0, 1.0, 0.0])  # file space: Batman faces -Y, so rays go +Y into his front
    print('z\\x ' + ' '.join(f'{x:6d}' for x in range(-24, 25, 6)))
    for z in range(172, 112, -6):
        line = []
        for x in range(-24, 25, 6):
            o = np.array([float(x), -45.0, float(z)])
            tm = ray_mesh(o, d, tris)
            best, who = np.inf, ''
            for name, a, b, r in caps:
                tc = ray_capsule(o, d, a, b, r)
                if tc < best:
                    best, who = tc, name
            line.append('     .' if not np.isfinite(tm) and not np.isfinite(best) else
                        '  miss' if not np.isfinite(best) else '  ghost' if not np.isfinite(tm) else
                        f'{tm - best:6.1f}')
        print(f'{z:4d} ' + ' '.join(line))


if __name__ == '__main__':
    main()
