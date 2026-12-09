"""Fit a saturation / brightness correction of the map's colours to the game's (colorcheck output).

python colorfit.py <runtime folder> <screenshots folder> [look]

Samples the pairs as colorcheck.py does, then for each kind of ground and for all together searches the saturation
factor S and brightness factor B (c' = B * (L + S * (c - L)), L the luminance, in sRGB) that minimise the median CIE76
difference to the game, and prints what each would leave.
"""
import json, statistics, sys
from pathlib import Path
from PIL import Image
sys.path.insert(0, str(Path(__file__).parent))
from colorcheck import KINDS, sample, delta_e, luminance

runtime, shots = Path(sys.argv[1]), Path(sys.argv[2])
look = sys.argv[3] if len(sys.argv) > 3 else 'Flat'
check = json.loads((runtime / 'lab-result.json').read_text(encoding='utf-8'))['metrics']['colorcheck']
pairs = {}
for site in check['sites']:
    game = Image.open(shots / site['gameShot']).convert('RGB')
    m = Image.open(shots / site['mapShots'][look]).convert('RGB')
    for b in site['blocks']:
        if b['hidden'] or not b['mapped'] or b['game'][0] < 0: continue
        g = sample(game, b['game'][0], b['game'][1], max(1, int(b['game'][2] * 0.2)))
        c = sample(m, b['map_' + look][0], b['map_' + look][1], 1)
        if g and c:
            pairs.setdefault(KINDS.get(b['content'], 'other'), []).append((g, c))
pairs['all'] = [p for v in pairs.values() for p in v]

def apply(c, s, k):
    l = luminance(c)
    return tuple(max(0, min(255, k * (l + s * (v - l)))) for v in c)

def score(ps, s, k):
    return statistics.median(delta_e(g, apply(c, s, k)) for g, c in ps)

for kind, ps in sorted(pairs.items()):
    best = min(((score(ps, s / 20, k / 50), s / 20, k / 50) for s in range(6, 25) for k in range(35, 61)), key=lambda t: t[0])
    print(f"{kind:7} n={len(ps):4} now dE {score(ps, 1, 1):5.1f} -> best S={best[1]:.2f} B={best[2]:.2f} dE {best[0]:5.1f}")
# What one global correction leaves per kind.
best = min(((score(pairs['all'], s / 20, k / 50), s / 20, k / 50) for s in range(6, 25) for k in range(35, 61)), key=lambda t: t[0])
print('global', best)
for kind, ps in sorted(pairs.items()):
    print(f"  {kind:7} with global: dE {score(ps, best[1], best[2]):5.1f}")
