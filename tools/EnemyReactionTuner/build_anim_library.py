"""Builds ak_anim_library.js for the Enemy Reaction Tuner from UModel exports of your own Arkham Knight install.

Usage: python -I build_anim_library.py <umodel export folder> <output .js>
The output holds real thug animation data from the game: it is for local use only and is git-ignored.
"""
import base64
import json
import math
import os
import re
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from psa import read_psa, read_psk_skeleton  # noqa: E402

FPS = 30.0
MAX_SECONDS = 6.0
SKELETON = "BmGame/SkeletalMesh3/Thug_BM3_Skeleton_Skin.psk"
# Bones drawn by the tuner (ancestors are added automatically so forward kinematics stays exact).
DRAW_BONES = ["Bip01", "Bip01_Pelvis", "Bip01_Spine", "Bip01_Spine1", "Bip01_Spine2", "Bip01_Spine3", "Bip01_Neck",
              "Bip01_Head", "Bip01_HeadNub"] + [f"Bip01_{s}_{b}" for s in "LR" for b in
              ("Clavicle", "UpperArm", "Forearm", "Hand", "Finger2", "Thigh", "Calf", "Foot", "Toe0", "Toe0Nub")]

# (package folder, AnimSet, label shown in the tuner, keep-regex). The newest copy (StartupPatch) wins when present.
SETS = [
    ("StartupPatch", "TG_BM_Beatdown", "Beatdown (paired with Batman)", r"."),
    ("StartupPatch", "TG_BM_Counter", "Counters (paired with Batman)", r"^(Counter|Throw_Counter|Quick_Counter|Low_Counter)_"),
    ("StartupPatch", "TG_BM_BatClaw_Slam", "Batclaw slam (paired)", r"."),
    ("StartupPatch", "TG_BM_Aerial", "Aerial attacks (paired)", r"."),
    ("StartupPatch", "TG_BM_Takedown", "Takedowns (paired)", r"."),
    ("StartupPatch", "TG_HitReaction", "Hit reactions", r"^(?!FreezeBlast|DodgeBatarang)"),
    ("BmGame", "TG_Combat_Knackered", "Hit reactions (tired thug)",
     r"^(HitReaction|BatClaw|CapeHit|Combat_Stumble|GetUp|Redirect_Stumble)"),
    ("BmGame", "TG_Combat", "Combat moves",
     r"^(Shocked|Combat_Stumble|Attack_Stumble|Redirect_Stumble|Evade_|Charge_|Stand_Idle_Combat$|Jump_Land)"),
    ("BmGame", "TG_Ragdoll_For_Code", "Knockdown / floor", r"^(Chest_Hit|Tripped|Writhe_Air|Blown_Up|Shocked|Writhe_Back$|Foetal)"),
    ("BmGame", "TGPipe_HitReaction", "Hit reactions (pipe thug)", r"^(Feet_Trip|Disarm|Fear_Takedown|REC_Pull|Group_Stun_Pipe)"),
]


# UModel writes ActorX (3ds Max, right-handed) data: Unreal's Y axis is mirrored. Flip it back so the library is in
# Unreal's left-handed space (x forward, y right, z up) and left/right match the game.
def unmirror_pos(p):
    return [p[0], -p[1], p[2]]


def unmirror_quat(q):
    return [-q[0], q[1], -q[2], q[3]]


def _empty(key):
    px, py, pz, qx, qy, qz, qw = key
    return px == 0 and py == 0 and pz == 0 and qx == 0 and qy == 0 and qz == 0 and abs(qw) == 1


def nlerp(a, b, t):
    if a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3] < 0:
        b = tuple(-v for v in b)
    q = [a[i] + (b[i] - a[i]) * t for i in range(4)]
    n = math.sqrt(sum(v * v for v in q)) or 1.0
    return [v / n for v in q]


def pack(values):
    clamped = [max(-32767, min(32767, int(round(v)))) for v in values]
    return base64.b64encode(struct.pack(f"<{len(clamped)}h", *clamped)).decode("ascii")


def main(src, out):
    skel = read_psk_skeleton(os.path.join(src, SKELETON))
    by_name = {b["name"]: i for i, b in enumerate(skel)}
    keep = set()
    for name in DRAW_BONES:
        i = by_name.get(name)
        while i is not None and i >= 0 and i not in keep:
            keep.add(i)
            i = skel[i]["parent"]
    order = sorted(keep)  # parents come before children in a PSK
    remap = {old: new for new, old in enumerate(order)}
    bones = [{"name": skel[i]["name"], "parent": remap.get(skel[i]["parent"], -1),
              "pos": [round(v, 2) for v in unmirror_pos(skel[i]["bind"][:3])]} for i in order]

    seen, sets, total_frames = set(), [], 0
    for folder, set_name, label, pattern in SETS:
        path = os.path.join(src, folder, "AnimSet", set_name + ".psa")
        if not os.path.exists(path):
            print(f"skip {set_name}: not exported")
            continue
        psa_bones, anims, frame = read_psa(path)
        psa_index = {b["name"]: i for i, b in enumerate(psa_bones)}
        missing = [skel[i]["name"] for i in order if skel[i]["name"] not in psa_index]
        clips = []
        for anim in anims:
            name = anim["name"]
            if not re.search(pattern, name) or "Additive" in name or "Overlay" in name or name in seen:
                continue
            rate = anim["rate"] if anim["rate"] > 0 else 30.0
            src_frames = anim["frames"]
            duration = min(MAX_SECONDS, (src_frames - 1) / rate) if src_frames > 1 else 0.0
            count = max(1, int(round(duration * FPS)) + 1)
            cache = {}

            def get(f):
                if f not in cache:
                    cache[f] = frame(anim, f)
                return cache[f]

            rot, root = [], []
            for k in range(count):
                x = min(src_frames - 1, k / FPS * rate)
                f0 = int(math.floor(x))
                f1 = min(src_frames - 1, f0 + 1)
                t = x - f0
                a, b = get(f0), get(f1)
                for i in order:
                    j = psa_index.get(skel[i]["name"])
                    # Arkham Knight omits tracks for bones that don't move; UModel writes those keys as
                    # zero position + identity rotation. Such bones keep their bind (reference) pose.
                    if j is None or _empty(a[j]) or _empty(b[j]):
                        q = skel[i]["bind"][3:]
                    else:
                        q = nlerp(a[j][3:], b[j][3:], t)
                    rot.extend(v * 32767 for v in unmirror_quat(q))
                j = psa_index.get("Bip01", 0)
                rp = [a[j][c] + (b[j][c] - a[j][c]) * t for c in range(3)]
                root.extend(v * 10 for v in unmirror_pos(rp))  # 0.1 cm units
            total_frames += count
            seen.add(name)
            clips.append({"name": name, "frames": count, "duration": round((count - 1) / FPS, 3),
                          "rot": pack(rot), "root": pack(root)})
        if clips:
            sets.append({"set": set_name, "label": label, "clips": clips, "missingBones": missing})
            print(f"{set_name}: {len(clips)} clips")

    library = {"version": 2, "fps": FPS, "skeleton": "Thug_BM3_Skeleton_Skin", "bones": bones, "sets": sets}
    with open(out, "w", encoding="utf-8", newline="\n") as fh:
        fh.write("// Generated by build_anim_library.py from your Arkham Knight install. Local use only; do not share.\n")
        fh.write("window.AKVR_ANIM_LIBRARY = ")
        json.dump(library, fh, separators=(",", ":"))
        fh.write(";\n")
    clips = sum(len(s["clips"]) for s in sets)
    print(f"wrote {out}: {clips} clips, {total_frames} frames, {len(bones)} bones, {os.path.getsize(out) / 1e6:.1f} MB")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
