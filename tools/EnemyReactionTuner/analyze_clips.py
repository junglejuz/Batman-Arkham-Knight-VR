"""Measures every clip in ak_anim_library.js so reactions can be matched to gestures by real motion.

Frame of reference: the thug starts facing Batman. Columns (cm, seconds):
  back   = travel away from Batman (+) / toward him (-)
  toBR   = travel toward Batman's RIGHT (+) / Batman's left (-)
  peak   = highest pelvis height reached;   end = pelvis height at the end
  flip   = 'Y' if the head ever drops below the pelvis while airborne (upside-down)
  down   = 'Y' if the clip ends lying down (head < 45 cm)
  turn   = body yaw change; + = turned toward Batman's right
Usage: python -I analyze_clips.py ak_anim_library.js [out.csv]
"""
import base64
import json
import math
import struct
import sys


def load(path):
    text = open(path, encoding="utf-8").read()
    start = text.index("=") + 1
    return json.loads(text[start:text.rindex(";")])


def i16(b64):
    raw = base64.b64decode(b64)
    return struct.unpack(f"<{len(raw) // 2}h", raw)


def qmat(x, y, z, w):
    return [[1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y)],
            [2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x)],
            [2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y)]]


def mm(a, b):
    return [[sum(a[r][k] * b[k][c] for k in range(3)) for c in range(3)] for r in range(3)]


def mv(a, v):
    return [sum(a[r][k] * v[k] for k in range(3)) for r in range(3)]


def pose(lib, rot, root, f, want):
    bones = lib["bones"]
    nb = len(bones)
    world = []
    for i, b in enumerate(bones):
        o = (f * nb + i) * 4
        R = qmat(*(v / 32767 for v in rot[o:o + 4]))
        pos = [root[f * 3 + c] / 10 for c in range(3)] if i == 0 else b["pos"]
        if b["parent"] < 0:
            world.append((R, pos))
        else:
            PR, PT = world[b["parent"]]
            world.append((mm(PR, R), [PT[k] + mv(PR, pos)[k] for k in range(3)]))
    idx = {b["name"]: i for i, b in enumerate(bones)}
    return {n: world[idx[n]][1] for n in want}


def analyze(lib, clip):
    rot, root = i16(clip["rot"]), i16(clip["root"])
    names = ["Bip01_Pelvis", "Bip01_Head", "Bip01_L_Thigh", "Bip01_R_Thigh"]
    p0 = pose(lib, rot, root, 0, names)
    right = [p0["Bip01_R_Thigh"][k] - p0["Bip01_L_Thigh"][k] for k in range(2)]
    n = math.hypot(*right) or 1
    tr = (right[0] / n, right[1] / n)          # thug's right
    fwd = (tr[1], -tr[0])                       # thug's forward = toward Batman
    peak, flip = 0.0, False
    step = max(1, clip["frames"] // 30)
    last = None
    for f in list(range(0, clip["frames"], step)) + [clip["frames"] - 1]:
        p = pose(lib, rot, root, f, names)
        peak = max(peak, p["Bip01_Pelvis"][2])
        if p["Bip01_Head"][2] < p["Bip01_Pelvis"][2] - 10 and p["Bip01_Pelvis"][2] > 60:
            flip = True
        last = p
    d = [last["Bip01_Pelvis"][k] - p0["Bip01_Pelvis"][k] for k in range(2)]
    r1 = [last["Bip01_R_Thigh"][k] - last["Bip01_L_Thigh"][k] for k in range(2)]
    # turn (deg): + = the thug turned toward Batman's right (clockwise seen from above, Unreal left-handed yaw)
    turn = -math.degrees(math.atan2(right[0] * r1[1] - right[1] * r1[0], right[0] * r1[0] + right[1] * r1[1]))
    back = -(d[0] * fwd[0] + d[1] * fwd[1])
    to_thug_right = d[0] * tr[0] + d[1] * tr[1]
    return {"turn": turn, "back": back, "toBR": -to_thug_right, "peak": peak, "end": last["Bip01_Pelvis"][2],
            "flip": flip, "down": last["Bip01_Head"][2] < 45}


def main():
    lib = load(sys.argv[1])
    rows = []
    for s in lib["sets"]:
        for c in s["clips"]:
            m = analyze(lib, c)
            rows.append((s["set"], c["name"], c["duration"], m))
    print(f"{'set':<20} {'clip':<38} {'dur':>4} {'back':>5} {'toBR':>5} {'peak':>5} {'end':>4} {'turn':>5} flip down")
    for setn, name, dur, m in rows:
        print(f"{setn:<20} {name:<38} {dur:4.1f} {m['back']:5.0f} {m['toBR']:5.0f} {m['peak']:5.0f} {m['end']:4.0f} {m['turn']:5.0f} "
              f"{'Y' if m['flip'] else '.':>4} {'Y' if m['down'] else '.':>4}")
    if len(sys.argv) > 2:
        with open(sys.argv[2], "w", encoding="utf-8") as fh:
            fh.write("set,clip,duration,back,toBatmanRight,peak,end,turn,flip,down\n")
            for setn, name, dur, m in rows:
                fh.write(f"{setn},{name},{dur},{m['back']:.0f},{m['toBR']:.0f},{m['peak']:.0f},{m['end']:.0f},{m['turn']:.0f},"
                         f"{int(m['flip'])},{int(m['down'])}\n")


if __name__ == "__main__":
    main()
