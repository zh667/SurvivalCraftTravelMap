"""Side-by-side pictures for people: the game, the map before and the map after, per colorcheck site.

python colorcompare.py <before runtime> <before shots> <after runtime> <after shots> <look> <out folder>

Both runs use the same fixed-seed world, so the sites are the same blocks; each picture is cropped to the site and
scaled to the same height, with a label above.
"""
import json, sys
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

before_rt, before_shots, after_rt, after_shots, look, out = sys.argv[1:7]
# Optional: the two map panels' labels (default 2.9.1 / 修正后).
before_label, after_label = (sys.argv[7:9] + ['2.9.1', '修正后'][len(sys.argv[7:9]):])[:2]
# Optional: a different look for the second map panel (e.g. Shaded vs ShadedB from one run).
after_look = sys.argv[9] if len(sys.argv) > 9 else look
out = Path(out); out.mkdir(parents=True, exist_ok=True)
load = lambda rt: {s['Name']: s for s in json.loads((Path(rt) / 'lab-result.json').read_text(encoding='utf-8'))['metrics']['colorcheck']['sites']}
before, after = load(before_rt), load(after_rt)
try:
    font = ImageFont.truetype(r'C:\Windows\Fonts\msyh.ttc', 26)
except OSError:
    font = ImageFont.load_default()
NAMES = {'grass': '草地', 'forest': '树林', 'sand': '沙地', 'water': '水边', 'snow': '雪地', 'hill': '山坡'}


def slope(blocks, key, axis, world):
    """Whether a picture's axis runs with (+1) or against (-1) a world axis, from two blocks apart."""
    lo = min(blocks, key=lambda b: b[world]); hi = max(blocks, key=lambda b: b[world])
    return 1 if hi[key][axis] > lo[key][axis] else -1


def crop(path, points, height=420, flip_x=False, flip_y=False, sharp=False):
    img = Image.open(path).convert('RGB')
    xs = [p[0] for p in points if p[0] >= 0]; ys = [p[1] for p in points if p[1] >= 0]
    c = img.crop((int(max(0, min(xs) - 6)), int(max(0, min(ys) - 6)), int(min(img.width, max(xs) + 6)), int(min(img.height, max(ys) + 6))))
    if flip_x: c = c.transpose(Image.FLIP_LEFT_RIGHT)
    if flip_y: c = c.transpose(Image.FLIP_TOP_BOTTOM)
    # Map pictures are blown up texel for texel, so a block's detail is not smeared away.
    return c.resize((int(c.width * height / c.height), height), Image.NEAREST if sharp else Image.LANCZOS)


for name, b in before.items():
    a = after.get(name)
    if not a:
        continue
    # The game camera looks down with its up to -Z; turn its picture the way the map is drawn.
    row = [x for x in b['blocks'] if x['z'] == b['blocks'][0]['z']]
    col = [x for x in b['blocks'] if x['x'] == b['blocks'][0]['x']]
    fx = slope(row, 'game', 0, 'x') != slope(row, 'map_' + look, 0, 'x')
    fy = slope(col, 'game', 1, 'z') != slope(col, 'map_' + look, 1, 'z')
    panels = [('游戏实拍', crop(Path(before_shots) / b['gameShot'], [x['game'] for x in b['blocks']], flip_x=fx, flip_y=fy)),
              (before_label, crop(Path(before_shots) / b['mapShots'][look], [x['map_' + look] for x in b['blocks']], sharp=True)),
              (after_label, crop(Path(after_shots) / a['mapShots'][after_look], [x['map_' + after_look] for x in a['blocks']], sharp=True))]
    w = sum(p.width for _, p in panels) + 16 * (len(panels) - 1)
    sheet = Image.new('RGB', (w, panels[0][1].height + 44), (24, 24, 24))
    d = ImageDraw.Draw(sheet)
    x = 0
    for label, p in panels:
        sheet.paste(p, (x, 44)); d.text((x + 6, 6), f"{NAMES.get(name, name)} · {label}", fill=(235, 235, 235), font=font); x += p.width + 16
    stem = f"{name}_{look.lower()}" + ("" if after_look == look else f"_vs_{after_look.lower()}")
    sheet.save(out / f"{stem}.jpg", quality=90)
    print('wrote', out / f"{stem}.jpg", sheet.size)
