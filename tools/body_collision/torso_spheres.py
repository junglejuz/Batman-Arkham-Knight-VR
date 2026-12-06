"""Torso collision as spheres inscribed under Batman's visible armour surface.

The torso (chest plate, abs, back, shoulders) is sculpted and sloped, so slice capsules either stick out in front
of it or leave holes. Instead: ray-cast the outer surface from all around and from above (only the outermost layer
counts, so the suit's inner shells cannot shrink anything), put at every hit the largest ball that touches the
surface there without poking out through any other hit ("shrinking ball"), then keep a small set of balls that
covers every hit point. The union of the kept balls follows the visible surface by construction.
"""
import math

import numpy as np

from front_gap import read_tri_indices

RING_STEP_DEG = 6.0
RING_HEIGHT_STEP = 2.0
TOP_STEP = 2.5
MAX_BALL_RADIUS = 11.0
MIN_BALL_RADIUS = 3.0
GRID_STEP = 3.0
FREE_STEP = 1.5               # Spacing of empty-space samples along rays that miss the torso.
NECK_HOLE_CM = 11.0
SHOULDER_LINE_MARGIN = 4.0
NEIGHBOUR_IGNORE_CM = 0.6    # Hits this close to a ball's own hit point are the same surface patch.
COVER_TOLERANCE_CM = 0.7     # A hit point counts as covered when it is this close to a kept ball's surface.


def ray_first_hit(origins, d, v0, e1, e2, normals):
    """First hit of each ray (origins[k] + t*d) against all triangles; returns (t, normal) or inf."""
    p = np.cross(d, e2)
    det = (e1 * p).sum(1)
    ok = np.abs(det) > 1e-9
    inv = np.where(ok, 1.0 / np.where(ok, det, 1.0), 0.0)
    out_t = np.full(len(origins), np.inf)
    out_n = np.zeros((len(origins), 3))
    for k, o in enumerate(origins):
        s = o - v0
        u = (s * p).sum(1) * inv
        q = np.cross(s, e1)
        v = (q @ d) * inv
        t = (e2 * q).sum(1) * inv
        hit = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 0.01)
        if hit.any():
            idx = np.nonzero(hit)[0]
            j = idx[np.argmin(t[idx])]
            out_t[k] = t[j]
            n = normals[j]
            out_n[k] = n if n @ d < 0 else -n
    return out_t, out_n


def fit(paths, point_driver, torso_names, region_bounds):
    """paths: psk paths; point_driver[path]: driver name per point (or None). Returns [(driver, centre, radius)]."""
    tri_pos, tri_drv, all_pos = [], [], []
    for path in paths:
        pts, idx = read_tri_indices(path)
        drv = point_driver[path]
        names = np.array([drv[i] or '' for i in range(len(pts))], dtype=object)
        keep = np.array([names[a] in torso_names for a, _, _ in idx])
        tri_pos.append(pts[idx[keep]])
        tri_drv.append(names[idx[keep][:, 0]])
        all_pos.append(pts[idx])
    tris = np.concatenate(tri_pos)
    every = np.concatenate(all_pos)
    a0 = every[:, 0]
    a1 = every[:, 1] - a0
    a2 = every[:, 2] - a0
    an = np.zeros_like(a0)
    drivers = np.concatenate(tri_drv)
    v0 = tris[:, 0]
    e1 = tris[:, 1] - v0
    e2 = tris[:, 2] - v0
    normals = np.cross(e1, e2)
    normals /= np.maximum(np.linalg.norm(normals, axis=1, keepdims=True), 1e-12)
    centroid = tris.reshape(-1, 3).mean(0)
    z0, z1, xspan, yspan = region_bounds

    hits, hit_n, hit_drv, free = [], [], [], []
    lo = np.array([centroid[0] - xspan - 6, centroid[1] - yspan - 6, z0])
    hi = np.array([centroid[0] + xspan + 6, centroid[1] + yspan + 6, z1 + 6])

    def record(origins, d):
        t, n = ray_first_hit(origins, d, v0, e1, e2, normals)
        # Space in front of the first hit against the WHOLE mesh is certainly empty; no ball may cover it (stops
        # balls bulging past open edges such as the arm seam). Torso hits themselves bound the balls below.
        t_all, _ = ray_first_hit(origins, d, a0, a1, a2, an)
        for k in range(len(origins)):
            s = origins[k] + np.outer(np.arange(0.0, min(120.0, t_all[k] - 0.5), FREE_STEP), d)
            s = s[np.all((s >= lo) & (s <= hi), axis=1)]
            free.extend(s)
        for k in np.nonzero(np.isfinite(t))[0]:
            p = origins[k] + t[k] * d
            hits.append(p)
            hit_n.append(n[k])
            # Driver of the nearest triangle vertex to the hit point.
            j = np.argmin(np.linalg.norm(v0 - p, axis=1))
            hit_drv.append(drivers[j])

    # Radial rings plus parallel grids from the front, back and both sides, so every face of the armour (including
    # the front of the armpit plates, which radial rays only graze) is measured from where a hand comes from.
    for z in np.arange(z0, z1 + 1e-6, RING_HEIGHT_STEP):
        for deg in np.arange(0.0, 360.0, RING_STEP_DEG):
            a = math.radians(deg)
            d = -np.array([math.cos(a), math.sin(a), 0.0])
            o = np.array([centroid[0], centroid[1], z]) - d * 60.0
            record([o], d)
        for x in np.arange(-xspan, xspan + 1e-6, GRID_STEP):
            for sign in (-1.0, 1.0):
                d = np.array([0.0, sign, 0.0])
                record([np.array([centroid[0] + x, centroid[1], z]) - d * 60.0], d)
        for y in np.arange(-yspan, yspan + 1e-6, GRID_STEP):
            for sign in (-1.0, 1.0):
                d = np.array([sign, 0.0, 0.0])
                record([np.array([centroid[0], centroid[1] + y, z]) - d * 60.0], d)
    for x in np.arange(-xspan, xspan + 1e-6, TOP_STEP):
        for y in np.arange(-yspan, yspan + 1e-6, TOP_STEP):
            if abs(x) < NECK_HOLE_CM and abs(y) < NECK_HOLE_CM:
                continue  # Straight down the neck opening only finds the cowl's inner flap.
            record([np.array([centroid[0] + x, centroid[1] + y, z1 + 40.0])], np.array([0.0, 0.0, -1.0]))

    hits = np.array(hits)
    hit_n = np.array(hit_n)
    hit_drv = np.array(hit_drv, dtype=object)

    # Shrinking ball: largest ball tangent at p (centre p - r n) containing no other outer-surface hit.
    radii = np.full(len(hits), MAX_BALL_RADIUS)
    obstacles = np.concatenate([hits, np.array(free).reshape(-1, 3)])
    for i, (p, n) in enumerate(zip(hits, hit_n)):
        near = np.all(np.abs(obstacles - p) <= 2.0 * MAX_BALL_RADIUS, axis=1)
        diff = p - obstacles[near]
        dist2 = (diff * diff).sum(1)
        depth = diff @ n
        m = (depth > 1e-6) & (dist2 > NEIGHBOUR_IGNORE_CM ** 2)
        if m.any():
            radii[i] = min(MAX_BALL_RADIUS, float(np.min(dist2[m] / (2.0 * depth[m]))))
    centres = hits - hit_n * radii[:, None]
    # Balls above the shoulder line come from the cowl's lower flap (skinned to the spine): they sat under the chin.
    usable = (radii >= MIN_BALL_RADIUS) & (centres[:, 2] <= z1 - SHOULDER_LINE_MARGIN)

    # Greedy cover: keep the ball that covers the most still-uncovered hit points, until all are covered.
    sq = (centres ** 2).sum(1)[:, None] + (hits ** 2).sum(1)[None, :] - 2.0 * centres @ hits.T
    d_all = (np.sqrt(np.maximum(sq, 0.0)) - radii[:, None]).astype(np.float32)
    covers = (np.abs(d_all) <= COVER_TOLERANCE_CM) | (d_all < 0)
    covers[~usable] = False
    uncovered = covers.any(0)
    kept = []
    while uncovered.any():
        gain = (covers & uncovered[None, :]).sum(1)
        b = int(np.argmax(gain))
        if gain[b] == 0:
            break
        kept.append(b)
        uncovered &= ~covers[b]
    poke = d_all[kept].min(0) if kept else np.zeros(1)
    print(f'torso: hits={len(hits)} balls={len(kept)} hit-to-surface median={np.median(np.abs(poke)):.2f}cm '
          f'p90={np.percentile(np.abs(poke), 90):.2f}cm uncoverable={int((~covers.any(0)).sum())}')
    return [(hit_drv[b], centres[b], float(radii[b])) for b in kept]
