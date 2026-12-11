"""HOI4's victory point map icons as our game will draw them, beside HOI4's own screenshots at the same cameras
(hoi4_shots.py).

What is drawn (measured from HOI4 1.19.5, see vp_cutoffs.py):
  - every victory point at its province's map/unitstacks.txt type 38 spot (x, y, z: its own height), projected by
    HOI4's camera (camera.py);
  - mapicons.gui's victory_point_mapicon container, scaled UI (1.29 at 2560x1440): its top left 1 px left of and
    21 px above the spot; the icon (a frame of GFX_onmap_victorypoints_strip) at (-5, 0), the name in hoi_20bs
    (bmfont.py; the glyphs carry their shadow) with its pen at (26, 5);
  - the frame: star for a capital, else circle from 20, pentagon from 9, square below; green the viewer's, red an
    enemy's (at war), grey the rest's;
  - shown by the camera's height: name below min(100 + 700 vp / 22, 1000), icon below min(100 + 900 vp / 22, 1000),
    a capital's name below 1000 and its star below 1100; north first, so southern ones draw over northern ones;
  - the name the holder gives it (GER_VICTORY_POINTS_692 "München"), else VICTORY_POINTS_<id>; none, no name.

    python Tools/prototypes/victory_points/render_vps.py [--viewer GER] [--enemies CZE]
Writes out/compare_H.png for every out/hoi4_H.png (left HOI4, right ours, the same region at half size).
"""
import argparse
import json
import os
import re

import numpy as np
from PIL import Image, ImageDraw

from bmfont import BMFont, HOI4
from camera import Cam

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(HERE, "..", "..", "..", "Hoi4Data")
UI = 1.29                 # HOI4's interface scale on the 2560x1440 screenshots (measured)
CONTAINER = (-1.0, -21.0)  # screen px from the spot to the container's top left (at UI 1.29)
ICON_AT, TEXT_AT = (-5, 0), (26, 5)
FRAME_W = 29
GREEN, RED, GREY = 2, 0, 4    # colour index within a shape's five frames (red, blue, green, yellow, grey)


def name_cutoff(vp, capital):
    return 1000.0 if capital else min(100 + 700 * vp / 22, 1000.0)


def icon_cutoff(vp, capital):
    return 1100.0 if capital else min(100 + 900 * vp / 22, 1000.0)


def frame(vp, capital, colour):
    shape = 0 if capital else 1 if vp >= 20 else 2 if vp >= 9 else 3
    return shape * 5 + colour


def load():
    """[(province, vp, owner, capital?, (x, y, z), name)] for every victory point, as of the 1936 start."""
    states = re.sub(r"^\s*//.*$", "", open(os.path.join(DATA, "map", "hoi4_state_data.json5"), encoding="utf-8").read(),
                    flags=re.M)
    states = json.loads(states)["states"]
    text = open(os.path.join(DATA, "map", "hoi4_regions.json5"), encoding="utf-8").read()
    i = text.index("capitals:")
    caps = json.loads(text[text.index("{", i):text.index("}", i) + 1])
    capitals = {(tag, p) for tag, p in caps.items()}   # a province may be several tags' capital (6521: GER, DDR...)
    spots = {}
    with open(os.path.join(HOI4, "map", "unitstacks.txt")) as f:
        for line in f:
            p = line.split(";")
            if len(p) > 4 and p[1] == "38":
                spots[int(p[0])] = (float(p[2]), float(p[3]), float(p[4]))
    loc = {}
    with open(os.path.join(HOI4, "localisation", "english", "victory_points_l_english.yml"), encoding="utf-8-sig") as f:
        for line in f:
            m = re.match(r'\s*(?:([A-Z0-9]{3})_)?VICTORY_POINTS_(\d+):\d*\s*"(.*)"', line)
            if m:
                loc[(m.group(1), int(m.group(2)))] = m.group(3)
    out = []
    for s in states.values():
        owner = s.get("owner")
        for p, v in s.get("vps", {}).items():
            p = int(p)
            if p not in spots:
                continue
            name = loc.get((owner, p)) or loc.get((None, p))
            out.append((p, v, owner, (owner, p) in capitals, spots[p], name))
    return out, states


def province_backdrop(cam, states, viewer):
    """A plain map under the icons: provinces.png seen through the camera, land by owner (the viewer's lighter),
    sea dark blue, province edges darker."""
    prov = np.asarray(Image.open(os.path.join(DATA, "map", "provinces.png")).convert("RGB"))
    H, W = prov.shape[:2]
    sy, sx = np.mgrid[0:cam.h:2, 0:cam.w:2].astype(np.float64)
    gx, gz = cam.ground(sx, sy)
    col = np.clip(gx.astype(int), 0, W - 1)
    row = np.clip((H - 1 - gz).astype(int), 0, H - 1)
    key = prov[row, col].astype(np.int64)
    ids = key[..., 0] << 16 | key[..., 1] << 8 | key[..., 2]
    # province id -> owner via definition.csv and the states
    rgb2prov = {}
    for line in open(os.path.join(DATA, "map", "definition.csv"), encoding="utf-8").read().splitlines()[1:]:
        f = line.split(";")
        rgb2prov[int(f[1]) << 16 | int(f[2]) << 8 | int(f[3])] = (int(f[0]), f[5] == "x")
    owner = {}
    hist = os.path.join(DATA, "history", "provinces")
    for fn in os.listdir(hist):
        m = re.search(r'owner: "(\w+)"', open(os.path.join(hist, fn), encoding="utf-8").read())
        if m:
            owner[int(fn.split("-")[0])] = m.group(1)
    img = np.zeros(ids.shape + (3,), np.uint8)
    tags = {}
    for u in np.unique(ids):
        p, water = rgb2prov.get(int(u), (0, True))
        if water:
            c = (34, 52, 82)
        else:
            t = owner.get(p)
            if t not in tags:
                h = abs(hash(t)) % 360
                tags[t] = tuple(int(60 + 40 * np.cos(np.radians(h + k * 120))) for k in range(3))
            c = (95, 105, 90) if t == viewer else tags[t]
        img[ids == u] = c
    edge = (ids != np.roll(ids, 1, 0)) | (ids != np.roll(ids, 1, 1))
    img[edge] = (img[edge] * 0.6).astype(np.uint8)
    return Image.fromarray(img).resize((cam.w, cam.h), Image.NEAREST)


def draw(cam, base, vps, viewer, enemies, font, strip):
    height = cam.pos[1]
    items = []
    for p, vp, owner, cap, (x, y, z), name in vps:
        show_icon, show_name = height < icon_cutoff(vp, cap), height < name_cutoff(vp, cap) and name
        if not show_icon and not show_name:
            continue
        at = cam.project(x, y, z)
        if at is None or not (-200 < at[0] < cam.w + 50 and -50 < at[1] < cam.h + 50):
            continue
        colour = GREEN if owner == viewer else RED if owner in enemies else GREY
        items.append((z, at, vp, cap, colour, name if show_name else None, show_icon))
    items.sort(key=lambda t: -t[0])  # north first
    for z, (sx, sy, _), vp, cap, colour, name, show_icon in items:
        cx, cy = sx + CONTAINER[0], sy + CONTAINER[1]
        if show_icon:
            fi = frame(vp, cap, colour)
            fr = strip.crop((fi * FRAME_W, 0, (fi + 1) * FRAME_W, strip.height))
            fr = fr.resize((round(fr.width * UI), round(fr.height * UI)), Image.BILINEAR)
            base.alpha_composite(fr, (round(cx + ICON_AT[0] * UI), round(cy + ICON_AT[1] * UI)))
        if name:
            im, pad = font.render(name)
            im = im.resize((round(im.width * UI), round(im.height * UI)), Image.BILINEAR)
            base.alpha_composite(im, (round(cx + (TEXT_AT[0] - pad) * UI), round(cy + (TEXT_AT[1] - pad) * UI)))
    return base


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--viewer", default="GER")
    ap.add_argument("--enemies", default="CZE", help="comma-separated: the viewer's enemies (red)")
    a = ap.parse_args()
    out = os.path.join(HERE, "out")
    meta = json.load(open(os.path.join(out, "hoi4_shots.json")))
    vps, states = load()
    font = BMFont("hoi_20bs")
    strip = Image.open(os.path.join(HOI4, "gfx", "interface", "onmap_victorypoints_strip.dds")).convert("RGBA")
    enemies = set(a.enemies.split(",")) if a.enemies else set()
    for H in meta["heights"]:
        cam = Cam(meta["look"][0], meta["look"][1], H, tuple(meta["screen"]), meta["fov_rad"], meta["back"],
                  meta["ground"])
        ours = draw(cam, province_backdrop(cam, states, a.viewer).convert("RGBA"), vps, a.viewer, enemies, font,
                    strip)
        theirs = Image.open(os.path.join(out, "hoi4_%d.png" % H)).convert("RGBA")
        box = (300, 120, 2300, 1300)   # past the top bar and the side buttons
        l, r = theirs.crop(box), ours.crop(box)
        w, h = l.width // 2, l.height // 2
        sheet = Image.new("RGB", (w * 2 + 8, h + 30), (20, 20, 20))
        sheet.paste(l.resize((w, h), Image.LANCZOS), (0, 30))
        sheet.paste(r.resize((w, h), Image.LANCZOS), (w + 8, 30))
        d = ImageDraw.Draw(sheet)
        d.text((8, 8), "HOI4, camera height %d" % H, fill="yellow")
        d.text((w + 16, 8), "ours (prototype)", fill="yellow")
        path = os.path.join(out, "compare_%d.png" % H)
        sheet.save(path)
        print(path)


if __name__ == "__main__":
    main()
