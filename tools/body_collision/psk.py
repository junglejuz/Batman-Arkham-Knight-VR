"""Minimal ActorX .psk/.pskx reader (points, wedges, bones, raw weights) for offline collision fitting."""
import struct

import numpy as np


def read_psk(path):
    data = open(path, 'rb').read()
    off = 0
    chunks = {}
    while off + 32 <= len(data):
        cid, _flags, size, count = struct.unpack_from('<20siii', data, off)
        cid = cid.split(b'\0')[0].decode('ascii', 'replace')
        off += 32
        chunks[cid] = (off, size, count)
        off += size * count

    o, size, count = chunks['PNTS0000']
    points = np.frombuffer(data, '<f4', count * 3, o).reshape(count, 3).astype(np.float64)

    o, size, count = chunks['REFSKELT']
    bones = []
    for i in range(count):
        b = o + i * size
        name = data[b:b + 64].split(b'\0')[0].decode('ascii', 'replace').strip()
        _flags, _children, parent = struct.unpack_from('<Iii', data, b + 64)
        qx, qy, qz, qw, px, py, pz = struct.unpack_from('<7f', data, b + 76)
        bones.append({'name': name, 'parent': parent, 'q': np.array([qx, qy, qz, qw]), 't': np.array([px, py, pz])})

    o, size, count = chunks['RAWWEIGHTS']
    raw = np.frombuffer(data, dtype=np.dtype([('w', '<f4'), ('p', '<i4'), ('b', '<i4')]), count=count, offset=o)
    return points, bones, raw


def qmul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return np.array([
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz])


def qconj(q):
    return np.array([-q[0], -q[1], -q[2], q[3]])


def qmat(q):
    x, y, z, w = q / np.linalg.norm(q)
    return np.array([
        [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
        [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
        [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])


def global_bind(bones, conjugate_children=True, conjugate_root=False):
    """Component-space bind (rotation matrix, translation) per bone.

    ActorX stores child orientations conjugated relative to UE's FQuat; `conjugate_*` selects the convention."""
    out = []
    for i, b in enumerate(bones):
        q = b['q']
        if (i == 0 and conjugate_root) or (i > 0 and conjugate_children):
            q = qconj(q)
        r = qmat(q)
        if b['parent'] < 0 or i == 0:
            out.append((r, b['t'].copy()))
        else:
            pr, pt = out[b['parent']]
            out.append((pr @ r, pt + pr @ b['t']))
    return out
