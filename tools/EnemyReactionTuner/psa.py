"""Minimal reader for ActorX .psa animation files exported by UModel (UE Viewer).

Layout: a series of chunks, each with a 32-byte header {char id[20]; int type; int size; int count}.
  BONENAMES: count x 120 bytes  (name[64], flags, numChildren, parent, quat xyzw, pos xyz, length, size xyz)
  ANIMINFO : count x 168 bytes  (name[64], group[64], totalBones, rootInclude, compStyle, keyQuotum,
                                 keyReduction, trackTime, animRate, startBone, firstRawFrame, numRawFrames)
  ANIMKEYS : count x 32 bytes   (pos xyz, quat xyzw, time) ordered frame-major, then bone.
ActorX stores non-root bone rotations conjugated; read_psa returns them already corrected (Unreal convention).
"""
import struct


def _cstr(raw):
    return raw.split(b"\0", 1)[0].decode("latin-1")


def read_psa(path):
    data = open(path, "rb").read()
    off, bones, anims, keys = 0, [], [], None
    while off + 32 <= len(data):
        cid, _type, size, count = struct.unpack_from("<20siii", data, off)
        cid = _cstr(cid)
        off += 32
        body = off
        off += size * count
        if cid == "BONENAMES":
            for i in range(count):
                b = body + i * size
                name = _cstr(data[b:b + 64])
                _flags, _children, parent = struct.unpack_from("<iii", data, b + 64)
                bones.append({"name": name.strip(), "parent": parent if i else -1})
        elif cid == "ANIMINFO":
            for i in range(count):
                b = body + i * size
                name, group = _cstr(data[b:b + 64]), _cstr(data[b + 64:b + 128])
                (total, _root, _comp, _quot, _red, track_time, rate, _start, first, frames) = \
                    struct.unpack_from("<iiiiffffii", data, b + 128)
                anims.append({"name": name, "group": group, "bones": total, "trackTime": track_time,
                              "rate": rate, "first": first, "frames": frames})
        elif cid == "ANIMKEYS":
            keys = (body, size, count)
    if keys is None:
        raise ValueError(f"{path}: no ANIMKEYS chunk")
    key_off, key_size, key_count = keys
    nb = len(bones)

    def frame(anim, f):
        """Local (pos xyz, quat xyzw) per bone for frame f of anim, in Unreal convention."""
        out = []
        base = key_off + ((anim["first"] + f) * nb) * key_size
        for bi in range(nb):
            px, py, pz, qx, qy, qz, qw, _t = struct.unpack_from("<8f", data, base + bi * key_size)
            if bi:  # ActorX conjugates non-root rotations
                qx, qy, qz = -qx, -qy, -qz
            out.append((px, py, pz, qx, qy, qz, qw))
        return out

    return bones, anims, frame


def read_psk_skeleton(path):
    """Bones from a .psk REFSKELT chunk: name, parent index, bind pose (pos xyz, quat xyzw, Unreal convention)."""
    data = open(path, "rb").read()
    off = 0
    while off + 32 <= len(data):
        cid, _type, size, count = struct.unpack_from("<20siii", data, off)
        off += 32
        if _cstr(cid).startswith("REFSKEL"):
            bones = []
            for i in range(count):
                b = off + i * size
                name = _cstr(data[b:b + 64]).strip()
                _flags, _children, parent = struct.unpack_from("<iii", data, b + 64)
                qx, qy, qz, qw, px, py, pz = struct.unpack_from("<7f", data, b + 76)
                if i:
                    qx, qy, qz = -qx, -qy, -qz
                bones.append({"name": name, "parent": parent if i else -1, "bind": (px, py, pz, qx, qy, qz, qw)})
            return bones
        off += size * count
    raise ValueError(f"{path}: no REFSKELT chunk")


if __name__ == "__main__":
    import sys
    sys.stdout.reconfigure(encoding="utf-8")
    bones, anims, _ = read_psa(sys.argv[1])
    print(f"{len(bones)} bones, {len(anims)} sequences")
    print(", ".join(f"{i}:{b['name']}<{b['parent']}" for i, b in enumerate(bones)))
    for a in anims:
        print(f"{a['name']:<48} {a['frames']:>4}f {a['rate']:>5.1f}fps {a['frames'] / max(a['rate'], 1):5.2f}s")
