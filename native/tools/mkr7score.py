"""MKR-7 scorer (NOTES "MKR-7"): per phase of a run log (MARK MKR7 phase X begin/end), sum the MKRFLICK/s lines per marker owner
(frames, flat frames, left-out frames, switches, point changes, gone) and the no-owner piece counts; plus the CACHEUP link.
Usage: python mkr7score.py <akn_log>"""
import re, sys, collections
phase = None; acc = collections.OrderedDict()
for line in open(sys.argv[1], encoding='utf-8', errors='replace'):
    m = re.search(r'MARK MKR7 phase (\S+) (begin|end)', line)
    if m:
        phase = m.group(1) if m.group(2) == 'begin' else None
        if phase: acc.setdefault(phase, {'own': collections.defaultdict(lambda: [0] * 6), 'nf': [0, 0, 0, 0], 'up': '', 'bind': ''})
        continue
    if not phase: continue
    A = acc[phase]
    if 'MKRFLICK/s' in line:
        for t, *v in re.findall(r'\| (\d+): (\d+) (\d+) (\d+) (\d+) (\d+) (\d+)', line):
            for i in range(6): A['own'][int(t)][i] += int(v[i])
        m = re.search(r'flat shapes (\d+) / marked (\d+) / text (\d+), routed (\d+)', line)
        if m:
            for i in range(4): A['nf'][i] += int(m.group(i + 1))
    elif 'MKR7 CACHEUP' in line: A['up'] = line.split('MKR7 CACHEUP:')[1].strip()[:200]
    elif 'MKR7 BIND' in line: A['bind'] = line.split('MKR7 BIND')[1].strip()[:120]
for p, A in acc.items():
    print('== phase', p)
    for t in sorted(A['own']):
        v = A['own'][t]
        if t // 100 == 2 or v[1] or v[3]: print('   owner %d: frames %d, flat frames %d, left-out frames %d, switches %d, point changes %d, gone %d' % (t, *v))
    print('   no-owner pieces flat while markers shown: shapes %d, marked %d, text %d | routed %d' % tuple(A['nf']))
    print('   cacheup:', A['up']); print('   bind:', A['bind'])
