"""MKR-0 census analyzer (akvr_native NOTES "TEST PLAN MKR-0" / "MKR-0S").
Usage: python mkr0score.py <run folder or census csv> [...]
Reads akn\\mkr\\census_*.csv (D rows = HUD draws, F rows = frame headers) and prints, per file:
 - draws per frame, targets, shader kinds, old-path decisions
 - projected points / AKVR instances per frame
 - z mark: pieces carrying an instance id, unknown z values, z on pieces in a z-off file
 - owned pieces by shader / kind / old decision; OWNED BUT FLAT (old decision 0 on the sheet) per frame
 - E5: owned single pieces - distance of t (cb translation) to the drawn-box centre and to the instance anchor
 - E7: are an instance's draws one contiguous run in the frame?
 - drawn boxes of the same shader in two still files (movement check, z0 vs z1)."""
import sys, os, glob, collections, math

def parse(path):
    frames = collections.OrderedDict()
    for line in open(path, encoding='utf-8', errors='replace'):
        line = line.rstrip('\n')
        if not line or line[0] == '#': continue
        f = line.split(',')
        if f[0] == 'F':
            fr = int(f[1]); proj = []; inst = []
            for part in f[3:]:
                items = part.split(';')
                if items[0] == 'proj': continue
                if items[0].startswith('['):
                    for it in items[1:]:
                        v = it.split()
                        if len(v) == 5: proj.append(tuple(float(x) for x in v))
                elif items[0] == 'inst':
                    for it in items[1:]:
                        v = it.split()
                        if len(v) < 18: continue
                        d = {'id': int(v[0]), 'key': v[1], 'node': v[2], 'list': v[3], 'kids': v[4], 'marks': int(v[5][5:]), 'shown': v[6],
                             'a': (float(v[9]), float(v[10])), 'z': (float(v[12]), float(v[13]))}
                        inst.append(d)
            frames.setdefault(fr, {'draws': [], 'proj': [], 'inst': []})
            frames[fr]['proj'] = proj; frames[fr]['inst'] = inst
        elif f[0] == 'D':
            fr = int(f[1])
            d = {'frame': fr, 'idx': int(f[2]), 'target': f[3], 'size': f[4], 'vs': f[5][:8], 'ps': f[6][:8], 'kind': f[7], 'mark': int(f[8]), 'dec': int(f[9])}
            box = None
            try:
                if f[10] not in ('', 'empty'): box = tuple(float(x) for x in f[10:14])
            except ValueError: pass
            d['box'] = box; d['boxEmpty'] = f[10] == 'empty'
            d['np'] = int(f[14]) if f[14] else 0
            pieces = []
            if len(f) > 15 and f[15]:
                for p in f[15].split('|'):
                    v = p.split(';')
                    if len(v) >= 10:
                        pieces.append({'t': (float(v[0]), float(v[1])), 'm': tuple(float(x) for x in v[2:6]), 'z': (float(v[6]), float(v[7])), 'zid': int(v[8]), 'pm': int(v[9])})
            d['pieces'] = pieces
            frames.setdefault(fr, {'draws': [], 'proj': [], 'inst': []})['draws'].append(d)
    return frames

def centre(b): return ((b[0] + b[2]) / 2, (b[1] + b[3]) / 2)
def dist(a, b): return math.hypot(a[0] - b[0], a[1] - b[1])

def report(path, label=''):
    fr = parse(path)
    print(f"\n=== {os.path.basename(path)} {label}: {len(fr)} frames")
    if not fr: return {}
    nd = [len(v['draws']) for v in fr.values()]
    print(f"draws/frame min {min(nd)} max {max(nd)} mean {sum(nd)/len(nd):.1f}")
    alld = [d for v in fr.values() for d in v['draws']]
    c = collections.Counter(d['target'] for d in alld); print("targets:", dict(c))
    c = collections.Counter(d['kind'] for d in alld); print("kinds:", dict(c))
    c = collections.Counter(d['dec'] for d in alld); print("old decisions (0 flat, 1 marker sheet whole, 2 split, 3 eye layers, 4 skipped):", dict(c))
    boxes = sum(1 for d in alld if d['box']); empt = sum(1 for d in alld if d['boxEmpty'])
    print(f"drawn boxes {boxes}, empty (nothing rasterised) {empt}, none {len(alld)-boxes-empt}")
    np_ = [len(v['proj']) for v in fr.values()]; ni = [len(v['inst']) for v in fr.values()]
    print(f"projected points/frame {min(np_)}..{max(np_)}, instances/frame {min(ni)}..{max(ni)}")
    keys = collections.Counter(i['key'] for v in fr.values() for i in v['inst'])
    print("instances seen:", dict(keys.most_common(12)))
    pieces = [(d, p) for d in alld for p in d['pieces']]
    zs = [(d, p) for d, p in pieces if abs(p['z'][0]) + abs(p['z'][1]) > 1e-7]
    own = [(d, p) for d, p in pieces if p['zid'] > 0]
    unk = [(d, p) for d, p in pieces if p['zid'] < 0]
    print(f"pieces {len(pieces)}: with nonzero z {len(zs)}, owned (z = an instance's id) {len(own)}, unknown z value {len(unk)}")
    if unk:
        c = collections.Counter((d['vs'], d['kind']) for d, p in unk); print("  unknown z by vs/kind:", dict(c.most_common(8)))
        ex = unk[0][1]; print(f"  e.g. z {ex['z']} frame {unk[0][0]['frame']} insts {[ (i['id'], i['z']) for i in fr[unk[0][0]['frame']]['inst']]}")
    res = {'own': len(own), 'pieces': len(pieces), 'zs': len(zs)}
    if own:
        c = collections.Counter((d['vs'], d['kind'], d['target']) for d, p in own); print("  owned by vs/kind/target:", dict(c.most_common(12)))
        c = collections.Counter(d['dec'] for d, p in own); print("  owned by old decision:", dict(c))
        c = collections.Counter(p['pm'] for d, p in own); print("  owned carrying the colour mark (piece rows):", dict(c))
        flat = [(d, p) for d, p in own if d['dec'] == 0 and d['target'] in ('sheet', 'sheetsize')]
        perf = collections.Counter(d['frame'] for d, p in flat)
        print(f"  OWNED BUT FLAT (old path drew them on the room sheet): {len(flat)} pieces in {len(perf)} of {len(fr)} frames")
        if flat:
            c = collections.Counter((d['vs'], d['kind'], d['mark']) for d, p in flat); print("    by vs/kind/cbmark:", dict(c.most_common(10)))
        res['flat'] = len(flat); res['flatFrames'] = len(perf)
        # E5: single owned pieces - t vs drawn box centre vs instance anchor
        e5 = collections.defaultdict(list)
        for d, p in own:
            if d['kind'] != 'one' or not d['box']: continue
            inst = {i['id']: i for i in fr[d['frame']]['inst']}
            a = inst.get(p['zid'], {}).get('a')
            bc = centre(d['box'])
            e5[d['vs']].append((dist(p['t'], bc), dist(bc, a) if a else -1, dist(p['t'], a) if a else -1, d['box']))
        for vs, L in e5.items():
            L.sort()
            m = L[len(L) // 2]
            print(f"  E5 vs {vs}: n {len(L)} median |t - box centre| {m[0]:.3f}, |box centre - anchor| {m[1]:.3f}, |t - anchor| {m[2]:.3f}, box {tuple(round(x,3) for x in m[3])}")
        # E7: contiguity per instance per frame
        runs = collections.Counter()
        for k, v in fr.items():
            seq = []
            for d in v['draws']:
                ids = {p['zid'] for p in d['pieces'] if p['zid'] > 0}
                seq.append(ids)
            for iid in {x for s in seq for x in s}:
                idx = [n for n, s in enumerate(seq) if iid in s]
                gaps = sum(1 for a, b in zip(idx, idx[1:]) if b != a + 1)
                runs['contiguous' if gaps == 0 else 'interleaved'] += 1
                if gaps:
                    between = [seq[n] for n in range(idx[0], idx[-1] + 1) if iid not in seq[n]]
                    runs['between: other instances' if any(between) else 'between: unowned draws'] += 1
        print("  E7 instance runs per frame:", dict(runs))
    # near-marker pieces without an owner (a z0 file: the old path's view; a z1 file: missed pieces)
    near = collections.Counter(); nearflat = collections.Counter()
    for k, v in fr.items():
        anchors = [i['a'] for i in v['inst'] if abs(i['a'][0]) < 2]
        for d in v['draws']:
            if not d['box'] or d['target'] not in ('sheet', 'sheetsize', 'mksheet'): continue
            bc = centre(d['box'])
            if any(dist(bc, a) < 0.12 for a in anchors):
                owned = any(p['zid'] > 0 for p in d['pieces'])
                near[(d['vs'], d['kind'], 'owned' if owned else 'no owner')] += 1
                if d['dec'] == 0: nearflat[(d['vs'], d['kind'], d['mark'])] += 1
    if near: print("  draws whose DRAWN box centre is within 0.12 of an instance anchor:", dict(near.most_common(14)))
    if nearflat: print("    of those drawn FLAT by the old path (vs, kind, cbmark):", dict(nearflat.most_common(10)))
    res['frames'] = fr
    return res

def still_compare(a, b):
    """drawn boxes per vs in two still files: median box centre per (vs, kind) - movement check"""
    def table(fr):
        t = collections.defaultdict(list)
        for v in fr.values():
            for d in v['draws']:
                if d['box']: t[(d['vs'], d['kind'], d['idx'])].append(centre(d['box']))
        return {k: (sorted(x[0] for x in L)[len(L)//2], sorted(x[1] for x in L)[len(L)//2]) for k, L in t.items() if len(L) >= 3}
    ta, tb = table(a), table(b)
    common = set(ta) & set(tb)
    diffs = sorted(((dist(ta[k], tb[k]), k) for k in common), reverse=True)
    print(f"\n=== movement check: {len(common)} (vs, kind, draw index) groups in both; largest box-centre shifts:")
    for d, k in diffs[:8]: print(f"  {k}: {d:.4f}")

if __name__ == '__main__':
    files = []
    for a in sys.argv[1:]:
        if os.path.isdir(a):
            lab = {}
            lf = os.path.join(a, 'census_files.txt')
            if os.path.exists(lf):
                for line in open(lf):
                    tag, p = line.strip().split(' ', 1); lab[os.path.basename(p)] = tag
            for p in sorted(glob.glob(os.path.join(a, 'census_*.csv'))): files.append((p, lab.get(os.path.basename(p), '')))
        else: files.append((a, ''))
    res = {}
    for p, lab in files: res[lab or p] = report(p, lab)
    a = res.get('T1_still_z0', {}).get('frames'); b = res.get('T3_still_z1', {}).get('frames')
    if a and b: still_compare(a, b)
