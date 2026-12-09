"""Bake the indexed Shadow kicks into Knight's body-space leg rotation format."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import re
import struct

import numpy as np


def unit(q):
    return q / np.linalg.norm(q)


def inverse(q):
    return q * [-1, -1, -1, 1]


def product(a, b):
    xyz = a[3] * b[:3] + b[3] * a[:3] + np.cross(a[:3], b[:3])
    return unit(np.r_[xyz, a[3] * b[3] - a[:3] @ b[:3]])


def sample(times, keys, interpolation, seconds):
    hi = np.searchsorted(times, seconds, side="right")
    if hi == 0 or hi == len(times):
        return unit(keys[0 if hi == 0 else -1])
    lo = hi - 1
    if interpolation == "STEP":
        return unit(keys[lo])
    a, b = unit(keys[lo]), unit(keys[hi])
    dot = a @ b
    if dot < 0:
        dot, b = -dot, -b
    t = (seconds - times[lo]) / (times[hi] - times[lo])
    if dot > .9995:
        return unit(a * (1-t) + b * t)
    angle = math.acos(dot)
    return unit(math.sin((1-t)*angle)*a + math.sin(t*angle)*b)


def bake(path, output, expected_hash, authored):
    data = path.read_bytes()
    assert hashlib.sha256(data).hexdigest() == expected_hash
    size, = struct.unpack_from("<I", data, 12)
    model = json.loads(data[20:20+size])
    binary = memoryview(data)[28+size:]
    nodes = model["nodes"]
    parents = {child: i for i, node in enumerate(nodes) for child in node.get("children", [])}
    by_name = {node["name"]: i for i, node in enumerate(nodes)}
    identity = np.array([0., 0., 0., 1.])
    bind = [unit(np.array(n.get("rotation", identity))) for n in nodes]
    animation = model["animations"][0]
    curves = {}

    def accessor(index, width):
        a = model["accessors"][index]
        v = model["bufferViews"][a["bufferView"]]
        assert a["componentType"] == 5126 and "sparse" not in a
        offset = v.get("byteOffset", 0) + a.get("byteOffset", 0)
        return np.ndarray((a["count"], width), dtype="<f4", buffer=binary, offset=offset,
                          strides=(v.get("byteStride", width*4), 4)).astype(float)

    required = set()
    for side in ("L", "R"):
        node = by_name[f"leg_{side}_ball_bnd"]
        while node is not None:
            required.add(node)
            node = parents.get(node)
    for channel in animation["channels"]:
        if channel["target"]["node"] not in required:
            continue
        if channel["target"]["path"] == "rotation":
            s = animation["samplers"][channel["sampler"]]
            interpolation = s.get("interpolation", "LINEAR")
            assert interpolation in ("LINEAR", "STEP")
            times = accessor(s["input"], 1).ravel()
            keys = accessor(s["output"], 4)
            assert len(times) == len(keys) and np.all(np.diff(times) >= 0)
            curves[channel["target"]["node"]] = times, keys, interpolation

    def world(i, seconds=None):
        if i is None:
            return identity
        local = sample(*curves[i], seconds) if seconds is not None and i in curves else bind[i]
        return product(world(parents.get(i), seconds), local)

    name = re.sub(r"_-?\d+$", "", path.stem)
    assert authored["start_time"] == 0 and authored["sample_rate"] == 30
    duration = round(authored["stop_time"] * 30) / 30
    tracks = {}
    for side in ("L", "R"):
        for source, target in (("hip","Thigh"), ("knee","Calf"), ("ankle","Foot"), ("ball","Toe0")):
            i = by_name[f"leg_{side}_{source}_bnd"]
            basis = world(parents[i])
            frames = []
            for n in range(round(duration*30)+1):
                t = n/30
                if source == "hip":
                    # The pelvis is outside the mask. Fold its authored orientation into
                    # each thigh, keeping the root translation and the tracked torso native.
                    q = product(world(i, t), inverse(world(i)))
                else:
                    local = product(sample(*curves[i], t), inverse(bind[i]))
                    q = product(product(basis, local), inverse(basis))
                x, y, z, w = q
                frames.append([round(v, 8) for v in (-z, x, -y, w)])
            tracks[f"Bip01_{side}_{target}"] = frames
    track = dict(Name=name, Rate=30, Duration=duration, Space="BatmanForwardRightUpDeltaV1", Bones=tracks)
    (output/(name+".json")).write_text(json.dumps(track, separators=(",", ":"))+"\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("research", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    index = json.loads((args.research/"glide-kick-combat/clips.json").read_text())
    assert index["build"] == 350961 and len(index["batman"]) == 9
    meta = args.research.parent/"combat-gameplay"/"feedback-animation-clips.json"
    authored = {str(clip["path_id"]): clip["data"] for clip in json.loads(meta.read_text())}
    for row in index["batman"]:
        bake(args.research/row["path"], args.output, row["sha256"], authored[row["source_path_id"]])
