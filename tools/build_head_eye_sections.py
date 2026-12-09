"""Build eye-pass triangle ranges from UE Viewer glTF exports of the playable suits."""
import argparse
import json
import re
import subprocess
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np


def head_material(name):
    # Require a material term, since names such as RedHood also prefix body materials.
    return bool(re.search(r"(?:^|_)(?:face|head|helmet|hood|cowl|mask|eye|hair|mouth|teeth|tongue|wetline|goggle|glasses|lens|beard|balaclava)", name.lower()))


def body_material(name):
    return bool(re.search(r"(?:^|_)(?:glove|gauntlet|forearm|torso|leg|boot|cape|belt|logo|emblem|symbol)", name.lower()))


def read_mesh(path):
    model = json.loads(path.read_text(encoding="utf8"))
    if not model.get("skins"):
        return
    nodes = model["nodes"]
    heads = [i for i, node in enumerate(nodes) if node.get("name", "").lower() == "bip01_head"]
    if not heads:
        return
    mask = set()
    while heads:
        node = heads.pop()
        if node not in mask:
            mask.add(node)
            heads.extend(nodes[node].get("children", []))
    joints = np.array([node in mask for node in model["skins"][0]["joints"]])
    blob = (path.parent / model["buffers"][0]["uri"]).read_bytes()

    def array(index):
        access = model["accessors"][index]
        view = model["bufferViews"][access["bufferView"]]
        dtype = np.dtype({5121: "u1", 5123: "<u2", 5125: "<u4", 5126: "<f4"}[access["componentType"]])
        width = {"SCALAR": 1, "VEC4": 4, "VEC3": 3}[access["type"]]
        return np.ndarray((access["count"], width), dtype=dtype, buffer=blob,
                          offset=view.get("byteOffset", 0) + access.get("byteOffset", 0),
                          strides=(view.get("byteStride", dtype.itemsize * width), dtype.itemsize))

    layouts_path = path.with_suffix(".layouts.json")
    layouts = json.loads(layouts_path.read_text()) if layouts_path.exists() else []
    materials = {(start, count): name for lod in layouts for start, count, name in lod}
    skin = model["skins"][0]
    neck_node = next((i for i, n in enumerate(nodes) if n.get("name", "").lower() == "bip01_neck"), None)
    neck_height = None
    if neck_node in skin["joints"]:
        access = model["accessors"][skin["inverseBindMatrices"]]
        view = model["bufferViews"][access["bufferView"]]
        inv = np.frombuffer(blob, "<f4", count=access["count"] * 16,
                            offset=view.get("byteOffset", 0) + access.get("byteOffset", 0)).reshape(-1, 4, 4)
        neck_height = np.linalg.inv(inv[skin["joints"].index(neck_node)])[3, 1]
    for mesh in model["meshes"]:
        start = 0
        sections = []
        for part in mesh["primitives"]:
            idx = array(part["indices"]).reshape(-1, 3)
            attrs = part["attributes"]
            if "JOINTS_0" in attrs:
                weights = array(attrs["WEIGHTS_0"])
                head_weight = (joints[array(attrs["JOINTS_0"])] * weights).sum(axis=1)
                total = weights.sum(axis=1)
                hidden = head_weight[idx].sum(axis=1) * 2 >= np.maximum(total[idx].sum(axis=1), 1)
                material = materials.get((start, idx.size), "")
                if body_material(material):
                    hidden[:] = False
                elif head_material(material):
                    hidden[:] = True
                elif neck_height is not None:
                    height = array(attrs["POSITION"])[idx, 1].mean(axis=1)
                    hidden &= height >= neck_height - .035
                    if "_skin_" in material.lower():
                        hidden |= height >= neck_height + .025
                if hidden.any():
                    edges = np.flatnonzero(np.diff(np.r_[False, ~hidden, False])).reshape(-1, 2)
                    runs = tuple((start + int(a) * 3, int(b-a) * 3) for a,b in edges)
                    sections.append((start, idx.size, runs))
            start += idx.size
        if sections:
            yield nodes[0]["name"].lower(), start, tuple(sections)


    # More distant LODs can have different section boundaries. Only suppress
    # whole sections whose cooked material identifies head geometry there.
    for lod in layouts[1:]:
        parts = tuple((start, count, ()) for start, count, name in lod if head_material(name) and not body_material(name))
        if parts:
            yield nodes[0]["name"].lower(), max(start + count for start, count, _ in lod), parts


def read_cooked_sections(path, packages, umodel):
    package = packages.get(path.parents[1].name.lower())
    if not package:
        return
    obj = json.loads(path.read_text(encoding="utf8"))["nodes"][0]["name"]
    result = subprocess.run([str(umodel), "-dump", "-noanim", "-nostat", "-path=" + str(package.parent),
                             package.name, obj, "SkeletalMesh"], capture_output=True, check=True)
    text = result.stdout.decode(errors="replace")
    layouts = []
    for material, first, faces in re.findall(r"Material = ([^\r\n]+)\s+FirstIndex = (\d+)\s+NumFaces = (\d+)", text):
        start, count = int(first), 3 * int(faces)
        if start == 0:
            layouts.append([])
        if layouts and count > 0:
            name = material.rstrip("'").rsplit(".", 1)[-1]
            layouts[-1].append((start, count, name))
    path.with_suffix(".layouts.json").write_text(json.dumps(layouts))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exports", type=Path)
    parser.add_argument("header", type=Path)
    parser.add_argument("--game", type=Path, help="Installed game root for reading cooked material names and LOD ranges")
    parser.add_argument("--umodel", type=Path, help="UE Viewer executable")
    args = parser.parse_args()
    if args.game and args.umodel:
        packages = {p.stem.lower(): p for p in args.game.rglob("Playable*.upk")}
        with ThreadPoolExecutor(4) as pool:
            list(pool.map(lambda p: read_cooked_sections(p, packages, args.umodel.resolve()), args.exports.rglob("*.gltf")))
    meshes = sorted({entry for p in args.exports.rglob("*.gltf") for entry in read_mesh(p)})
    spans, sections, names = [], [], []
    for name, total, parts in meshes:
        names.append((name, total, len(sections), len(parts)))
        for start, count, runs in parts:
            sections.append((start, count, len(spans), len(runs), sum(size for _, size in runs)))
            spans.extend(runs)
    with args.header.open("w", encoding="utf8") as f:
        f.write("// Generated by tools/build_head_eye_sections.py from playable mesh skin weights.\n")
        for typename, var, rows in [("Span", "spans", spans), ("Section", "sections", sections), ("Mesh", "meshes", names)]:
            f.write(f"constexpr {typename} {var}[] = {{\n")
            for row in rows:
                f.write("    {" + ", ".join(json.dumps(v) for v in row) + "},\n")
            f.write("};\n")
    print(f"{len(meshes)} mesh layouts, {len(sections)} sections, {len(spans)} visible spans")


if __name__ == "__main__":
    main()
