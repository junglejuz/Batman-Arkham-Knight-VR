"""Fit tight collision capsules to Batman's real skin mesh, in bone-local space.

Usage:  python fit_body_collision.py <body.pskx> <head.psk> integrations/Roomscale/BatmanBodyCollisionData.cs

Exports come from UModel (-game=batman4) of Playable_Batman_Std_SF.upk: Batman_BM3_V2_Skin (body) and
Batman_BM3_V2_Skin_Head (cowl + chest armour; its 473-bone skeleton is the pawn's live skeleton).
Vertices are grouped by the bone that skins them, sliced along that bone's X axis, and every slice gets one
"stadium" capsule (flat front/back, round sides) fitted to the slice's cross-section. The capsules are written
in bone-local space so the runtime can move them with the live pose.
"""
import math
import sys

import numpy as np

import torso_spheres
from psk import global_bind, read_psk

# Bones whose skin gets collision. Every skinned vertex is assigned to its nearest listed ancestor; hands and
# fingers are dropped (the hand proxy covers them), as is anything below the knees.
# name: (side mask, slice spacing cm). Mask bit 1 = collides with the left hand, bit 2 = the right hand.
DRIVERS = {
    'Bip01_Pelvis': (3, 4.0), 'Bip01_Spine': (3, 4.0), 'Bip01_Spine1': (3, 4.0), 'Bip01_Spine2': (3, 4.0),
    'Bip01_Spine3': (3, 4.0), 'Bip01_Neck': (3, 3.5), 'Bip01_Head': (3, 3.5),
    'Bip01_L_Clavicle': (3, 3.0), 'Bip01_R_Clavicle': (3, 3.0),
    # A hand never collides with its own arm (it is always next to it); the opposite arm blocks it.
    # Twist bones are NOT drivers: UModel rewrites their bind pose for Batman: Arkham Knight ("Fixed Batman
    # skeleton"), so their exported frames do not match the game. Their skin is fitted in the parent limb bone's
    # frame instead; twist bones only roll about the limb axis and limb cross-sections are near-round.
    'Bip01_L_UpperArm': (2, 3.0), 'Bip01_L_Forearm': (2, 3.0),
    'Bip01_R_UpperArm': (1, 3.0), 'Bip01_R_Forearm': (1, 3.0),
    'Bip01_L_Thigh': (3, 4.0), 'Bip01_R_Thigh': (3, 4.0),
}
# Region 1 = lower body (belt, hips, thighs): written to the data but off at runtime by default, because Batman's
# hips are wider than the player's and relaxed arms would keep brushing them.
LOWER_BODY = ('Bip01_Pelvis', 'Bip01_L_Thigh', 'Bip01_R_Thigh')
# Region 2 = head and neck: Batman's cowl is never visible in first person (the camera sits inside it), so it is
# off at runtime by default; colliding with it blocked hands raised toward the face to read the gauntlet.
HEAD = ('Bip01_Head', 'Bip01_Neck')
# Torso bones get inscribed spheres (torso_spheres.py) instead of slice capsules: the chest plate is sculpted and
# sloped, and slice capsules sat 3-5 cm in front of it. Bounds (bind space, cm): z from, z to, x half, y half.
TORSO = ('Bip01_Pelvis', 'Bip01_Spine', 'Bip01_Spine1', 'Bip01_Spine2', 'Bip01_Spine3',
         'Bip01_L_Clavicle', 'Bip01_R_Clavicle')
TORSO_BOUNDS = (104.0, 180.0, 34.0, 22.0)
EXCLUDE_UNDER = ('Bip01_L_Hand', 'Bip01_R_Hand', 'Bip01_L_Calf', 'Bip01_R_Calf')
MEMBER_WEIGHT = 0.3     # A vertex belongs to every driver that carries at least this much of its weight.
MIN_SLICE_POINTS = 24
MAJOR_PCT = (1.0, 99.0)  # Cross-section extent percentiles: ignore stray detail (fins, bolts, straps).
MINOR_PCT = (1.5, 98.5)
MIN_RADIUS = 2.5          # Slices thinner than this are partial cross-sections at a group's edge; dropped.
ROUND_RATIO = 0.45        # A slice is "round" when its flat part is shorter than this times its radius.
MERGE_TOLERANCE = 0.6     # cm; round slices whose centres/radii stay within this merge into one capsule.
PRUNE_SLACK = 0.25        # cm; a capsule is redundant if every skin vertex it covers stays this well covered.
# Reference bones for the runtime frame check: (child, parent). Their bind offsets are written with the data.
# The ab/scapula bones sit ~13 cm in front of / behind the spine, so they decide front/back (mirror) for certain.
CHECKS = [('Bip01_L_Clavicle', 'Bip01_Spine3'), ('Bip01_R_Clavicle', 'Bip01_Spine3'),
          ('Bip01_Neck', 'Bip01_Spine3'), ('Bip01_L_Thigh', 'Bip01_Pelvis'), ('Bip01_R_Thigh', 'Bip01_Pelvis'),
          ('Flappy_BM_Mid_Ab_Top_001', 'Bip01_Spine2'), ('Flappy_BM_L_Scapluar_001', 'Bip01_Spine3'),
          ('Bip01_L_Forearm', 'Bip01_L_UpperArm'), ('Bip01_R_Forearm', 'Bip01_R_UpperArm'),
          ('Bip01_L_Hand', 'Bip01_L_Forearm'), ('Bip01_R_Hand', 'Bip01_R_Forearm')]


def load(path, names_out):
    pts, bones, raw = read_psk(path)
    names = [b['name'] for b in bones]
    if names_out is not None:
        names_out.extend(names)
    return pts, bones, raw, names


def driver_of(bones, names):
    out = []
    for i in range(len(bones)):
        j, d = i, -1
        while True:
            if names[j] in EXCLUDE_UNDER:
                break
            if names[j] in DRIVERS:
                d = j
                break
            p = bones[j]['parent']
            if p < 0 or p == j:
                break
            j = p
        out.append(d)
    return out


def point_drivers(path):
    """Driver bone name carrying the most weight for every point (None if no driver)."""
    pts, bones, raw, names = load(path, None)
    drv = driver_of(bones, names)
    best = [None] * len(pts)
    best_w = np.zeros(len(pts))
    acc = {}
    for w, p, b in raw:
        d = drv[b]
        if d < 0 or w <= 0:
            continue
        key = (int(p), d)
        acc[key] = acc.get(key, 0.0) + float(w)
    for (p, d), w in acc.items():
        if w > best_w[p]:
            best_w[p] = w
            best[p] = names[d]
    return best


def collect(path):
    pts, bones, raw, names = load(path, None)
    drv = driver_of(bones, names)
    per_point = {}
    for w, p, b in raw:
        d = drv[b]
        if d < 0 or w <= 0:
            continue
        acc = per_point.setdefault(int(p), {})
        acc[names[d]] = acc.get(names[d], 0.0) + float(w)
    groups = {}
    for p, acc in per_point.items():
        for name, w in acc.items():
            if w >= MEMBER_WEIGHT:
                groups.setdefault(name, []).append(p)
    return pts, bones, names, {k: pts[np.array(v)] for k, v in groups.items()}


def stadium(yz):
    # Orient the cross-section by its thinnest direction (search, not PCA: dense vertex rings skew PCA), then
    # the stadium radius is half the thin extent and its flat part spans the wide extent.
    best = None
    for deg in range(0, 180, 6):
        ang = math.radians(deg)
        minor = np.array([math.cos(ang), math.sin(ang)])
        m = yz @ minor
        m0, m1 = np.percentile(m, MINOR_PCT)
        if best is None or m1 - m0 < best[0]:
            best = (m1 - m0, minor, m0, m1)
    _, minor, m0, m1 = best
    major = np.array([-minor[1], minor[0]])
    u = yz @ major
    u0, u1 = np.percentile(u, MAJOR_PCT)
    r = max(MIN_RADIUS * 0.5, 0.5 * (m1 - m0))
    half = max(0.0, 0.5 * (u1 - u0) - r)
    centre = major * (0.5 * (u0 + u1)) + minor * (0.5 * (m0 + m1))
    return centre - major * half, centre + major * half, r


def fit_group(local, spacing):
    x = local[:, 0]
    x0, x1 = np.percentile(x, [0.5, 99.5])
    n = max(1, int(math.ceil((x1 - x0) / spacing)))
    step = (x1 - x0) / n
    rows = []
    for k in range(n + 1):
        xc = x0 + k * step
        sel = np.abs(x - xc) <= 0.75 * max(step, 1.0)
        if sel.sum() < MIN_SLICE_POINTS:
            continue
        a, b, r = stadium(local[sel][:, 1:])
        if r >= MIN_RADIUS:
            rows.append([xc, a[0], a[1], b[0], b[1], r])
    if not rows:
        return []
    rows = np.array(rows)
    # Light smoothing along the bone so neighbouring slices do not step (sliding a hand along them stays even).
    if len(rows) >= 3:
        sm = rows.copy()
        for k in range(1, len(rows) - 1):
            sm[k, 1:] = 0.25 * rows[k - 1, 1:] + 0.5 * rows[k, 1:] + 0.25 * rows[k + 1, 1:]
        # Never shrink a slice: a local bulge (pecs, shoulder guard) must stay covered.
        sm[:, 5] = np.maximum(sm[:, 5], rows[:, 5])
        rows = sm
    caps = [(np.array([r[0], r[1], r[2]]), np.array([r[0], r[3], r[4]]), r[5]) for r in rows]
    return merge_round(caps)


def merge_round(caps):
    # Runs of near-round slices (limbs) become one capsule along the bone when a straight capsule of mean radius
    # stays within MERGE_TOLERANCE of every slice: smooth to slide along, and far fewer obstacles.
    out = []
    i = 0
    while i < len(caps):
        a, b, r = caps[i]
        if np.linalg.norm(b - a) > ROUND_RATIO * r:
            out.append(caps[i])
            i += 1
            continue
        j = i
        while j + 1 < len(caps):
            a2, b2, r2 = caps[j + 1]
            if np.linalg.norm(b2 - a2) > ROUND_RATIO * r2:
                break
            run = caps[i:j + 2]
            c0 = 0.5 * (run[0][0] + run[0][1])
            c1 = 0.5 * (run[-1][0] + run[-1][1])
            rm = float(np.mean([c[2] for c in run]))
            ok = True
            for c in run:
                cm = 0.5 * (c[0] + c[1])
                t = np.clip((cm - c0) @ (c1 - c0) / max((c1 - c0) @ (c1 - c0), 1e-9), 0, 1)
                off = np.linalg.norm(cm - (c0 + t * (c1 - c0)))
                if off + abs(c[2] - rm) > MERGE_TOLERANCE:
                    ok = False
                    break
            if not ok:
                break
            j += 1
        run = caps[i:j + 1]
        c0 = 0.5 * (run[0][0] + run[0][1])
        c1 = 0.5 * (run[-1][0] + run[-1][1])
        out.append((c0, c1, float(np.mean([c[2] for c in run]))))
        i = j + 1
    return out


def capsule_distance(p, a, b, r):
    ab = b - a
    denom = max(float(ab @ ab), 1e-9)
    t = np.clip(((p - a) @ ab) / denom, 0.0, 1.0)
    return np.linalg.norm(p - (a + np.outer(t, ab)), axis=1) - r


def main():
    body_path, head_path, out_path = sys.argv[1:4]
    capsules = []  # (bone, mask, a_local, b_local, r)
    all_points = []
    bind = None
    head_names = []
    _, head_bones, _, head_names = load(head_path, None)
    head_bind = global_bind(head_bones)
    head_index = {n: i for i, n in enumerate(head_names)}

    groups = {}
    for path in (body_path, head_path):
        pts, bones, names, g = collect(path)
        all_points.append(pts)
        for k, v in g.items():
            groups.setdefault(k, []).append(v)

    for name, (mask, spacing) in DRIVERS.items():
        if name not in groups or name not in head_index or name in TORSO:
            continue
        r_mat, t = head_bind[head_index[name]]
        world = np.concatenate(groups[name])
        local = (world - t) @ r_mat
        for a, b, rad in fit_group(local, spacing):
            capsules.append((name, mask, np.array(a), np.array(b), float(rad)))

    # Drop capsules that other capsules already cover (adjacent bone groups overlap by design): a capsule goes
    # when every skin vertex it holds is held at least as well (within PRUNE_SLACK) by the remaining capsules.
    skin_all = np.unique(np.concatenate([np.concatenate(v) for v in groups.values()]), axis=0)
    world = []
    for name, mask, a, b, rad in capsules:
        r_mat, t = head_bind[head_index[name]]
        world.append((t + r_mat @ a, t + r_mat @ b, rad))
    dist = np.array([capsule_distance(skin_all, a, b, rad) for a, b, rad in world], dtype=np.float32)
    alive = np.ones(len(capsules), bool)
    for i in sorted(range(len(capsules)), key=lambda k: capsules[k][4]):
        held = dist[i] <= 1.0
        if not held.any():
            alive[i] = False
            continue
        others = alive.copy()
        others[i] = False
        same_mask = np.array([(capsules[j][2 - 1] & capsules[i][1]) == capsules[i][1] for j in range(len(capsules))])
        others &= same_mask
        if not others.any():
            continue
        best_other = dist[others][:, held].min(axis=0)
        if np.all(best_other <= np.maximum(dist[i][held], 0.0) + PRUNE_SLACK):
            alive[i] = False
    capsules = [c for k, c in enumerate(capsules) if alive[k]]

    # Torso: spheres inscribed under the visible armour (see torso_spheres.py), stored as zero-length capsules.
    drivers_by_path = {path: point_drivers(path) for path in (body_path, head_path)}
    for name, centre, rad in torso_spheres.fit((body_path, head_path), drivers_by_path, TORSO, TORSO_BOUNDS):
        r_mat, t = head_bind[head_index[name]]
        local = r_mat.T @ (centre - t)
        capsules.append((name, DRIVERS[name][0], local, local.copy(), rad))

    # Quality report in bind space: how far the skin sits outside the capsules (hand sinks before contact)
    # and how far capsule surfaces sit off the skin (hand stops in the air).
    world_caps = []
    for name, mask, a, b, rad in capsules:
        r_mat, t = head_bind[head_index[name]]
        world_caps.append((t + r_mat @ a, t + r_mat @ b, rad))
    d_all = lambda pts: np.min([capsule_distance(pts, a, b, rad) for a, b, rad in world_caps], axis=0)
    skin = np.unique(np.concatenate([np.concatenate(v) for v in groups.values()]), axis=0)
    d = d_all(skin)
    print(f'capsules={len(capsules)}  skin outside capsules: median={np.median(d):.2f}cm '
          f'p90={np.percentile(d, 90):.2f}cm  >1.5cm={100 * np.mean(d > 1.5):.1f}%')
    # Air gap: sample each capsule's surface, keep points not inside another capsule, measure to nearest skin.
    rng = np.random.default_rng(2)
    gaps = []
    per_bone = {}
    for i, (a, b, rad) in enumerate(world_caps):
        start = len(gaps)
        dirs = rng.normal(size=(24, 3))
        dirs /= np.linalg.norm(dirs, axis=1, keepdims=True)
        ts = rng.random(24)[:, None]
        surf = a + (b - a) * ts + dirs * rad
        inside = np.zeros(len(surf), bool)
        for j, (a2, b2, r2) in enumerate(world_caps):
            if j != i:
                inside |= capsule_distance(surf, a2, b2, r2) < -0.2
        surf = surf[~inside]
        for s_ in surf:
            gaps.append(np.sqrt(np.min(np.sum((skin - s_) ** 2, axis=1))))
        per_bone.setdefault(capsules[i][0], []).extend(gaps[start:])
    gaps = np.array(gaps)
    for name, g in per_bone.items():
        g = np.array(g) if g else np.zeros(1)
        n = sum(1 for c in capsules if c[0] == name)
        own = d_all(np.concatenate(groups[name]))
        print(f'  {name:22s} caps={n:2d} gap median={np.median(g):.2f} p90={np.percentile(g, 90):.2f}'
              f'  skin outside>1.5cm={100 * np.mean(own > 1.5):.1f}%')
    print(f'exposed capsule surface to nearest skin vertex: median={np.median(gaps):.2f}cm '
          f'p90={np.percentile(gaps, 90):.2f}cm  >2.5cm={100 * np.mean(gaps > 2.5):.1f}%')

    checks = []
    for child, parent in CHECKS:
        rp, tp = head_bind[head_index[parent]]
        rc, tc = head_bind[head_index[child]]
        checks.append((child, parent, rp.T @ (tc - tp)))

    with open(out_path, 'w', encoding='utf-8', newline='\r\n') as f:
        f.write('// <auto-generated> tools/body_collision/fit_body_collision.py from Batman_BM3_V2_Skin + _Skin_Head.\n')
        f.write('// Do not edit by hand; re-run the fitter instead.\n\n')
        f.write('namespace AKVRRoomscale;\n\n')
        f.write('internal static class BatmanBodyCollisionData\n{\n')
        f.write('    // Bone-local capsules: bone, side mask (1 = left hand, 2 = right hand), region (0 = upper body,\n')
        f.write('    // 1 = belt/hips/thighs, 2 = head/neck), A, B (cm), radius (cm).\n')
        f.write('    internal static readonly (string Bone, byte Mask, byte Region, float Ax, float Ay, float Az, '
                'float Bx, float By, float Bz, float Radius)[] Capsules =\n    {\n')
        for name, mask, a, b, rad in capsules:
            region = 1 if name in LOWER_BODY else 2 if name in HEAD else 0
            f.write(f'        ("{name}", {mask}, {region}, {a[0]:.2f}f, {a[1]:.2f}f, {a[2]:.2f}f, '
                    f'{b[0]:.2f}f, {b[1]:.2f}f, {b[2]:.2f}f, {rad:.2f}f),\n')
        f.write('    };\n\n')
        f.write('    // Bind-pose offsets of a child bone in its parent\'s frame, to verify the live skeleton matches.\n')
        f.write('    internal static readonly (string Child, string Parent, float X, float Y, float Z)[] FrameChecks =\n    {\n')
        for child, parent, o in checks:
            f.write(f'        ("{child}", "{parent}", {o[0]:.2f}f, {o[1]:.2f}f, {o[2]:.2f}f),\n')
        f.write('    };\n}\n')
    print('wrote', out_path)


if __name__ == '__main__':
    main()
