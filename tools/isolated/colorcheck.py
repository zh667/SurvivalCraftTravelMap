"""Compare the map's colours with the game's own picture, block by block (the lab's colorcheck mode).

python colorcheck.py <runtime folder> <screenshots folder> [--out <folder>]

The lab photographs each site straight down in the game and on the large map (flat and shaded looks) and names, for
every block, where its top lands in each picture. Here each picture is sampled there (a small square in the middle of
the block, median per channel), and the colours are compared per kind of ground: median colour, brightness ratio,
saturation and CIE76 colour difference. Writes colorcheck.json, a mosaic (one square per block: game / flat / shaded)
and, per site, the three pictures cropped to the site side by side.
"""
import argparse, json, math, statistics
from pathlib import Path
from PIL import Image, ImageDraw

KINDS = {8: 'grass', 19: 'grass', 12: 'forest', 13: 'forest', 14: 'forest', 225: 'forest', 256: 'forest',
         7: 'sand', 18: 'water', 61: 'snow', 62: 'snow'}


def srgb_to_lab(c):
    def lin(v):
        v /= 255.0
        return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4
    r, g, b = (lin(v) for v in c)
    x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047
    y = 0.2126 * r + 0.7152 * g + 0.0722 * b
    z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883
    f = lambda t: t ** (1 / 3) if t > 0.008856 else 7.787 * t + 16 / 116
    fx, fy, fz = f(x), f(y), f(z)
    return 116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz)


def delta_e(a, b):
    la, lb = srgb_to_lab(a), srgb_to_lab(b)
    return math.dist(la, lb)


def luminance(c):
    return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]


def saturation(c):
    hi, lo = max(c), min(c)
    return 0.0 if hi == 0 else (hi - lo) / hi


def sample(img, x, y, r):
    w, h = img.size
    xs = range(max(0, int(round(x)) - r), min(w, int(round(x)) + r + 1))
    ys = range(max(0, int(round(y)) - r), min(h, int(round(y)) + r + 1))
    px = [img.getpixel((i, j))[:3] for j in ys for i in xs]
    if not px:
        return None
    return tuple(int(statistics.median(p[k] for p in px)) for k in range(3))


def median_color(colors):
    return [int(statistics.median(c[k] for c in colors)) for k in range(3)] if colors else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('runtime')
    ap.add_argument('shots')
    ap.add_argument('--out')
    a = ap.parse_args()
    result = json.loads((Path(a.runtime) / 'lab-result.json').read_text(encoding='utf-8'))
    check = result['metrics']['colorcheck']
    shots = Path(a.shots)
    out = Path(a.out or a.shots)
    out.mkdir(parents=True, exist_ok=True)
    looks = sorted({k[4:] for s in check['sites'] for b in s['blocks'] for k in b if k.startswith('map_')})

    per_kind = {}   # kind -> look -> list of (game, map)
    mosaics = []
    for site in check['sites']:
        game = Image.open(shots / site['gameShot']).convert('RGB')
        maps = {k: Image.open(shots / site['mapShots'][k]).convert('RGB') for k in site['mapShots']}
        xs = sorted({b['x'] for b in site['blocks']}); zs = sorted({b['z'] for b in site['blocks']})
        cell = 8
        panels = {name: Image.new('RGB', (len(xs) * cell, len(zs) * cell), (40, 40, 40)) for name in ['game'] + looks}
        for b in site['blocks']:
            gx, gy, size = b['game']
            r = max(1, int(size * 0.2))
            g = sample(game, gx, gy, r) if gx >= 0 else None
            px, pz = (b['x'] - xs[0]) * cell, (b['z'] - zs[0]) * cell
            if g:
                ImageDraw.Draw(panels['game']).rectangle([px, pz, px + cell - 1, pz + cell - 1], fill=g)
            for look in looks:
                at = b.get('map_' + look)
                m = sample(maps[look], at[0], at[1], 1) if at and at[0] >= 0 else None
                if m:
                    ImageDraw.Draw(panels[look]).rectangle([px, pz, px + cell - 1, pz + cell - 1], fill=m)
                if g and m and not b['hidden'] and b['mapped']:
                    kind = KINDS.get(b['content'], 'other')
                    per_kind.setdefault(kind, {}).setdefault(look, []).append((g, m))
                    per_kind.setdefault('all', {}).setdefault(look, []).append((g, m))
        # One row per site: game / looks, side by side, with a label strip.
        row = Image.new('RGB', (sum(p.width + 6 for p in panels.values()), panels['game'].height + 16), (20, 20, 20))
        d = ImageDraw.Draw(row)
        x0 = 0
        for name, p in panels.items():
            row.paste(p, (x0, 16)); d.text((x0 + 2, 2), f"{site['Name']} {name}", fill=(230, 230, 230)); x0 += p.width + 6
        mosaics.append(row)

        # The pictures themselves, cropped to the site and scaled to the same height.
        def crop(img, points):
            x0, x1 = min(p[0] for p in points), max(p[0] for p in points)
            y0, y1 = min(p[1] for p in points), max(p[1] for p in points)
            box = (int(max(0, x0 - 6)), int(max(0, y0 - 6)), int(min(img.width, x1 + 6)), int(min(img.height, y1 + 6)))
            c = img.crop(box)
            return c.resize((int(c.width * 420 / c.height), 420), Image.NEAREST)
        crops = [crop(game, [b['game'][:2] for b in site['blocks']])]
        crops += [crop(maps[k], [b['map_' + k] for b in site['blocks'] if 'map_' + k in b]) for k in looks]
        side = Image.new('RGB', (sum(c.width + 8 for c in crops), 440), (20, 20, 20))
        d = ImageDraw.Draw(side)
        x0 = 0
        for name, c in zip(['game'] + looks, crops):
            side.paste(c, (x0, 20)); d.text((x0 + 4, 4), name, fill=(230, 230, 230)); x0 += c.width + 8
        side.save(out / f"colorcheck_{site['Name']}_side.png")

    sheet = Image.new('RGB', (max(m.width for m in mosaics), sum(m.height + 6 for m in mosaics)), (20, 20, 20))
    y = 0
    for m in mosaics:
        sheet.paste(m, (0, y)); y += m.height + 6
    sheet = sheet.resize((sheet.width * 2, sheet.height * 2), Image.NEAREST)
    sheet.save(out / 'colorcheck_mosaic.png')

    report = {}
    for kind, by_look in sorted(per_kind.items()):
        report[kind] = {}
        for look, pairs in by_look.items():
            games = [g for g, _ in pairs]; maps_ = [m for _, m in pairs]
            gl = statistics.median(luminance(g) for g in games); ml = statistics.median(luminance(m) for m in maps_)
            report[kind][look] = {
                'blocks': len(pairs),
                'gameMedian': median_color(games), 'mapMedian': median_color(maps_),
                'deltaE_median': round(statistics.median(delta_e(g, m) for g, m in pairs), 1),
                'brightness_map_over_game': round(ml / gl, 3) if gl else None,
                'saturation_game': round(statistics.median(saturation(g) for g in games), 3),
                'saturation_map': round(statistics.median(saturation(m) for m in maps_), 3),
                # How much the colour varies from block to block (texture grain) in each picture.
                'spread_game': round(statistics.pstdev(luminance(g) for g in games), 1),
                'spread_map': round(statistics.pstdev(luminance(m) for m in maps_), 1),
            }
    (out / 'colorcheck.json').write_text(json.dumps(report, indent=1), encoding='utf-8')
    for kind, by_look in report.items():
        for look, r in by_look.items():
            print(f"{kind:7} {look:7} n={r['blocks']:4} dE={r['deltaE_median']:5} bright={r['brightness_map_over_game']} "
                  f"sat game {r['saturation_game']} map {r['saturation_map']}  game {r['gameMedian']} map {r['mapMedian']} "
                  f"spread game {r['spread_game']} map {r['spread_map']}")
    print('written to', out)


if __name__ == '__main__':
    main()
