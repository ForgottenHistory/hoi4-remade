"""When HOI4 shows a victory point's icon and its name, from hoi4-recorder's tools/vp_probe.py crops.

The probe centres the camera on a victory point and keeps a screen crop around it at every camera height (55 to
1400, 2 % apart). Here, for each victory point:
  - the name is found in the lowest crop (white glyphs right of the centre), the icon left of it (the strip
    frame of GFX_onmap_victorypoints_strip the defines' rule gives; out/icon_PROV.png shows what was found);
  - at every height both are looked for again a few px around (the icon sits at its terrain height, so it moves
    a little on the screen as the camera rises) by correlation over their own pixels only (glyphs with their
    outline, the frame's opaque pixels), so the map behind them doesn't count; the last height each is seen at
    and the first it is gone at for good give its cut-off.
Then the cut-offs are set against HOI4's defines (NGraphics VICTORY_POINT_MAP_ICON_*).

The automatic reading trips where names overlap (HOI4 doesn't declutter: Luxembourg is drawn over Trier) or
white text sits on snow; vp_sheet.py shows every step around a height to read those by eye.

Findings (HOI4 1.19.5, 2026-12-11; heights are the camera's y in map px, the ground being 9.5; cut-offs read by
eye to one 2 % step on VP 1, 3, 5, 10, 20, 25, 30 and the capitals):
  - a victory point's name shows while the camera is below min(100 + 700 * vp / 22, 1000), its icon while below
    min(100 + 900 * vp / 22, 1000): NGraphics TEXT_CUTOFF_MIN/MAX and DOT_CUTOFF_MIN/MAX over
    MAX_VICTORY_POINTS_FOR_PERCENT = 22, but the share is NOT clamped at 22: Birmingham (25) loses its name at
    895, not 800; both are cut at 1000 instead (Antwerpen and Liverpool, 30, lose name and icon at 1000).
  - a capital's name shows below 1000 (CAPITAL_CUTOFF_MAX), its star below 1100 (CAPITAL_ICON_CUTOFF).
  - it is the camera's height, not its distance to the icon: the same cut-off with the point at the screen's
    top, centre and bottom.
  - the icon (GFX_onmap_victorypoints_strip): star for a capital, else circle from 20, pentagon from 9, square
    below (VICTORY_POINT_MAP_ICON_AFTER = {0, 9, 20}); green the player's, grey others', red an enemy's (blue and
    yellow not seen). It and the name (hoi_20bs) are a fixed screen size: about 0.8 of the sprite's pixels at
    2560x1440. They pop, no fade.

    python Tools/prototypes/victory_points/vp_cutoffs.py PROBE_DIR [PROBE_DIR...] [--sheet PROV] [--plot]
"""
import argparse
import json
import os
import re
import sys

import numpy as np
from PIL import Image

HOI4 = r"C:/Program Files (x86)/Steam/steamapps/common/Hearts of Iron IV"
HERE = os.path.dirname(os.path.abspath(__file__))
FRAMES = 20
SHAPES = ["capital"] * 5 + ["circle"] * 5 + ["pentagon"] * 5 + ["square"] * 5
COLOURS = ["red", "blue", "green", "yellow", "grey"] * 4
SEARCH = 14          # px the icon may move between the lowest crop and any other
SEEN = 0.75          # correlation above which a patch counts as shown
DIFF_GONE = 100.0    # mean absolute difference (0-255) that scores 0
DOT_SEEN = 0.8       # an icon seen scores 0.86-1 (lower while a unit counter passes over it), gone 0.4-0.72


def strip():
    im = np.asarray(Image.open(os.path.join(HOI4, "gfx/interface/onmap_victorypoints_strip.dds")).convert("RGBA"),
                    dtype=np.float32)
    w = im.shape[1] // FRAMES
    return [im[:, i * w:(i + 1) * w] for i in range(FRAMES)]


def interior(fr, shrink=2):
    """The frame's opaque pixels less SHRINK px at their edge: the fill, whose colour tells the frames apart
    (the outline differs by a fraction of a pixel on screen)."""
    m = fr[..., 3] > 240
    for _ in range(shrink):
        m = m & np.roll(m, 1, 0) & np.roll(m, -1, 0) & np.roll(m, 1, 1) & np.roll(m, -1, 1)
    return m


def ncc(a, b, mask=None):
    if mask is not None:
        a, b = a[mask], b[mask]
    a = a - a.mean()
    b = b - b.mean()
    d = np.sqrt((a * a).sum() * (b * b).sum())
    return float((a * b).sum() / d) if d > 0 else 0.0


def find_name(crop):
    """(x, y) of the name's first glyph in the lowest crop: the leftmost column of white text right of the icon
    (the victory point is at the crop's x 60, the icon spans about 25 px from there; glyphs are near white with a
    dark outline), and the top of its rows."""
    c = crop.astype(np.int32)
    white = (c.min(axis=2) > 200) & (c.max(axis=2) - c.min(axis=2) < 40)
    start = 60 + 24
    band = white[:, start:]
    cols = np.where(band.sum(axis=0) >= 3)[0]
    if len(cols) == 0:
        return None
    x = start + int(cols[0])
    rows = np.where(white[:, x:x + 60].any(axis=1))[0]
    return x, int(rows[0])


def scaled(fr, s):
    if abs(s - 1) < 1e-6:
        return fr
    im = Image.fromarray(fr.astype(np.uint8), "RGBA")
    return np.asarray(im.resize((round(fr.shape[1] * s), round(fr.shape[0] * s)), Image.BILINEAR), dtype=np.float32)


def frame_for(vp, capital):
    """The strip frame the defines' rule gives a victory point of the player's (green): capitals stars,
    VICTORY_POINT_MAP_ICON_AFTER = {0, 9, 20}: squares below 9, pentagons below 20, circles from 20."""
    shape = 0 if capital else 1 if vp >= 20 else 2 if vp >= 9 else 3
    return shape * 5 + 2


def masked_track(crops, template, mask, x, y, diff=False):
    """Best correlation of TEMPLATE's MASK pixels within SEARCH px of (x, y), in every crop; with DIFF, the
    best (lowest) mean absolute difference, turned to a score: 1 - diff / DIFF_GONE."""
    th, tw = template.shape[:2]
    m3 = np.repeat(mask[..., None], 3, axis=2)
    t = template[m3]
    out = []
    for c in crops.astype(np.float32):
        best = -1.0
        for dy in range(-SEARCH, SEARCH + 1):
            yy = y + dy
            if yy < 0 or yy + th > c.shape[0]:
                continue
            for dx in range(-SEARCH, SEARCH + 1):
                xx = x + dx
                if xx < 0 or xx + tw > c.shape[1]:
                    continue
                p = c[yy:yy + th, xx:xx + tw][m3]
                s = 1 - float(np.abs(p - t).mean()) / DIFF_GONE if diff else ncc(p, t)
                best = max(best, s)
        out.append(best)
    return np.array(out)


def cutoff(hs, score, seen_at=SEEN):
    """(last height seen, first height gone) going up: the first height it is gone at for good (a passing unit
    or label over it doesn't count when it comes back)."""
    seen = score >= seen_at
    if not seen[0]:
        return None, None
    later = np.where(seen)[0]
    i = int(later[-1]) + 1
    if i == len(seen):
        return float(hs[-1]), None
    return float(hs[i - 1]), float(hs[i])


def analyse(d, frames, capitals):
    meta = json.load(open(os.path.join(d, "vp_probe.json"), encoding="utf-8"))
    rows = []
    for prov, info in meta["provinces"].items():
        z = np.load(os.path.join(d, "%s.npz" % prov))
        hs, crops = z["heights"], z["crops"]
        cap = int(prov) in capitals
        first = crops[0].astype(np.float32)
        at = find_name(crops[0])
        if at is None:
            print("no name found for", prov)
            continue
        nx, ny = at
        # the name: its glyphs and their outline, up to 150 px
        box = first[ny - 3:ny + 19, nx - 2:nx + 150]
        white = box.min(axis=2) > 200
        grow = white.copy()
        for _ in range(2):
            grow = grow | np.roll(grow, 1, 0) | np.roll(grow, -1, 0) | np.roll(grow, 1, 1) | np.roll(grow, -1, 1)
        name = masked_track(crops, box, grow, nx - 2, ny - 3)
        # the icon: its frame's opaque pixels, where the strip puts it left of the name; placed by the best fit
        fr0 = frames[frame_for(info["vp"], cap)]
        best = (1e9, 0, 0, None)
        for scale in np.arange(0.75, 1.051, 0.025):   # HOI4 scales its interface with the screen
            fr = scaled(fr0, scale)
            mask = fr[..., 3] > 240
            fh, fw = fr.shape[:2]
            for y in range(max(0, ny - 25), min(first.shape[0] - fh, ny + 10)):
                for x in range(max(0, nx - 45), nx - fw + 4):
                    e = float(np.abs(first[y:y + fh, x:x + fw][mask] - fr[..., :3][mask]).mean())
                    if e < best[0]:
                        best = (e, x, y, scale)
        e, ix, iy, scale = best
        fr = scaled(fr0, scale)
        mask = fr[..., 3] > 240
        fh, fw = fr.shape[:2]
        icon = first[iy:iy + fh, ix:ix + fw]
        dot = masked_track(crops, icon, mask, ix, iy, diff=True)
        rows.append({"prov": int(prov), "vp": info["vp"], "capital": cap, "icon_err": e, "icon_scale": scale,
                     "icon_at": [ix - nx, iy - ny], "dot": cutoff(hs, dot, DOT_SEEN), "name": cutoff(hs, name),
                     "dot_score": dot.tolist(), "name_score": name.tolist(), "heights": hs.tolist(),
                     "offset": meta["offset"]})
        Image.fromarray(crops[0][max(0, iy - 4):iy + fh + 4, max(0, ix - 4):nx + 120]).save(
            os.path.join(HERE, "out", "icon_%s.png" % prov))
    return rows


def predicted(vp, capital):
    """HOI4's defines read as a straight line from MIN to MAX over 0..22 victory points."""
    f = min(vp / 22.0, 1.0)
    if capital:
        return 1000.0, 1000.0
    return 100 + 700 * f, 100 + 900 * f


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("dirs", nargs="+")
    ap.add_argument("--plot", action="store_true", help="write vp_cutoffs.png (scores by height, cut-offs by VP)")
    a = ap.parse_args()
    frames = strip()
    os.makedirs(os.path.join(HERE, "out"), exist_ok=True)
    # capitals of the countries that hold land at the start (not releasables')
    data = os.path.join(HERE, "..", "..", "..", "Hoi4Data", "map")
    text = open(os.path.join(data, "hoi4_regions.json5"), encoding="utf-8").read()
    i = text.index("capitals:")
    caps = json.loads(text[text.index("{", i):text.index("}", i) + 1])
    states = open(os.path.join(data, "hoi4_state_data.json5"), encoding="utf-8").read()
    owners = set(re.findall(r'"owner": "(\w+)"', states))
    capitals = {p for tag, p in caps.items() if tag in owners}
    rows = []
    for d in a.dirs:
        rows += analyse(d, frames, capitals)
    rows.sort(key=lambda r: (r["vp"], r["prov"]))
    print("%6s %4s %3s %5s scale %-15s %-15s  %s" % ("prov", "vp", "cap", "icon", "dot seen/gone", "name seen/gone",
                                                 "defines: name, dot"))
    for r in rows:
        pn, pd = predicted(r["vp"], r["capital"])
        f = lambda c: "%6s/%-6s" % tuple("-" if v is None else "%.0f" % v for v in c)
        print("%6d %4.0f %3s %5.1f %4.2f  %-15s %-15s  %.0f, %.0f" % (r["prov"], r["vp"], "yes" if r["capital"] else "",
              r["icon_err"], r["icon_scale"], f(r["dot"]), f(r["name"]), pn, pd))
    out = os.path.join(HERE, "vp_cutoffs.json")
    json.dump(rows, open(out, "w", encoding="utf-8"), indent=0)
    if a.plot:
        plot(rows)


def plot(rows):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14, 6))
    for r in rows:
        ax1.plot(r["heights"], r["name_score"], lw=0.8, label="%d (%g)" % (r["prov"], r["vp"]))
    ax1.axhline(SEEN, color="k", ls=":")
    ax1.set_xscale("log")
    ax1.set_xlabel("camera height")
    ax1.set_ylabel("name correlation")
    ax1.legend(fontsize=6, ncol=2)
    v = np.linspace(0, 50, 200)
    ax2.plot(v, [predicted(x, False)[0] for x in v], "b--", label="defines: name")
    ax2.plot(v, [predicted(x, False)[1] for x in v], "r--", label="defines: dot")
    for r in rows:
        m = "*" if r["capital"] else "o"
        for key, col in (("name", "b"), ("dot", "r")):
            lo, hi = r[key]
            if lo is not None:
                ax2.errorbar(r["vp"], (lo + (hi or lo)) / 2, yerr=((hi or lo) - lo) / 2, fmt=m, color=col, ms=5)
    ax2.set_xlabel("victory points")
    ax2.set_ylabel("cut-off height")
    ax2.legend()
    fig.tight_layout()
    fig.savefig(os.path.join(HERE, "vp_cutoffs.png"), dpi=110)
    print("->", os.path.join(HERE, "vp_cutoffs.png"))


if __name__ == "__main__":
    main()
