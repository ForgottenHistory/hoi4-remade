"""Prototype of HOI4's national focus screen (interface/nationalfocusview.gui), drawn from the gui's positions and
HOI4's own sprites with a real focus tree (common/national_focus). Check the picture against a HOI4 screenshot
before porting to UXML / C#.

What it shows, and the rules behind it:
- the window: title (the country's name under its ruling ideology, TAG_ideology, in small caps), the filter buttons
  of the filters the tree's focuses use, ordered by search_filter_prios (highest first; common/national_focus,
  icon GFX_<filter>), the search box, zoom buttons, close.
- a focus (national_focus_item, 165 x 128) at grid position (x * 96, y * 130) (focus_spacing), relative_position_id
  worked in, the tree shifted so its leftmost focus sits at x 0. Its icon (GFX_goal_*), centred at (87, 20); its
  plate at (5, 40): GFX_focus_completed (gold) when done, GFX_focus_can_start (blue) when it can be picked,
  GFX_focus_unavailable (dark) otherwise; its name centred on the plate. The focus in progress glows
  (GFX_ongoing_focus_goal behind the icon) and keeps the blue plate.
- prerequisite links (GFX_focus_link_* tiles of 16 px, 4 frames: green solid, green dotted, grey solid, grey dotted):
  from the parent's bottom (80, 64) down to below its plate, across to the child's column, down to its top (80, 0).
  Dotted when the child needs one of several (a prerequisite group of more than one); green when the parent is done
  and the child is not blocked by a mutually exclusive focus. All links are rasterised together (raster_links):
  shared runs share tiles, every grid point gets the corner / T / cross tile of the directions it joins, in the
  strongest style touching it (solid over dotted, green over grey), so a dotted run starts where a solid one ends.
- mutually exclusive focuses: GFX_focus_link_exclusive between the plates, frame 0 (the red "!") while neither is
  done, frame 1 or 2 (a green arrowhead pointing at it) once one is; a pair further apart gets an arrow at each
  plate and a line (GFX_focus_exclusive_line1) with the marker in the middle.
- names: from the converter (hoi4_focus_view.json5, scripted localisation resolved for the ruling ideology), on two
  lines when too long.
- a "can start" focus here: not done, every prerequisite group has a done focus, no mutually exclusive focus done.
  The game also checks the focus's available trigger.

    python Tools/prototypes/focus/render_focus.py [TAG] [--tree generic_focus] [--done a,b] [--current focus]
           [--size 2559x1439]
"""
import argparse
import json
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
from hoi4_convert import get, get_all, values, parse_pdx, read_text, load_localisation, resolve_loc, load_scripted_loc  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
WHITE = (242, 240, 230)
SPACING_X, SPACING_Y = 96, 130          # focus_spacing
ITEM_W, ITEM_H = 165, 128               # national_focus_item

sprites = None


def spr(name, frame=0):
    f = gui.sprite_frames(HOI4, sprites, name)
    return f[min(frame, len(f) - 1)] if f else None


def font(size):
    return ImageFont.truetype(str(DATA / "gfx" / "fonts" / "Oswald.ttf"), size)


def nine(name, w, h):
    """corneredTileSpriteType: corners fixed, edges and middle stretched."""
    src = spr(name)
    bx, by = sprites[name]["border"] or (8, 8)
    bx, by = min(bx, w // 2), min(by, h // 2)
    out = Image.new("RGBA", (w, h))
    xs = [(0, bx, 0, bx), (bx, src.width - bx, bx, w - bx), (src.width - bx, src.width, w - bx, w)]
    ys = [(0, by, 0, by), (by, src.height - by, by, h - by), (src.height - by, src.height, h - by, h)]
    for sx0, sx1, dx0, dx1 in xs:
        for sy0, sy1, dy0, dy1 in ys:
            if dx1 > dx0 and dy1 > dy0 and sx1 > sx0 and sy1 > sy0:
                out.paste(src.crop((sx0, sy0, sx1, sy1)).resize((dx1 - dx0, dy1 - dy0)), (dx0, dy0))
    return out


class Canvas:
    def __init__(self, w, h):
        self.im = Image.new("RGBA", (w, h), (20, 20, 20, 255))
        self.d = ImageDraw.Draw(self.im)

    def put(self, image, x, y, centre=False):
        if image is None:
            return
        if centre:
            x, y = x - image.width // 2, y - image.height // 2
        self.im.alpha_composite(image, (int(x), int(y)))

    def text(self, s, x, y, size=16, fill=WHITE, width=None, height=None, spacing=0):
        f = font(size)
        tw = self.d.textlength(s, font=f) + spacing * max(0, len(s) - 1)
        if width is not None:
            if tw > width:  # shrink to fit, like HOI4's fixed width text
                return self.text(s, x, y, size - 1, fill, width, height, spacing)
            x = x + (width - tw) / 2
        if height is not None:
            y = y + (height - size * 1.45) / 2
        for ch in (s if spacing else [s]):
            self.d.text((x, y), ch, font=f, fill=fill)
            x += self.d.textlength(ch, font=f) + spacing


# ---- data -------------------------------------------------------------------------------------------------------

def load_tree(tree_id):
    """{id: focus} of a tree: x, y (relative_position_id worked in), icon, prerequisite groups, exclusives, filters."""
    for f in sorted((HOI4 / "common" / "national_focus").glob("*.txt")):
        for k, _, t in parse_pdx(read_text(f)):
            if k != "focus_tree" or get(t, "id") != tree_id:
                continue
            raw = {}
            for fk, _, b in t:
                if fk == "focus" and isinstance(b, list):
                    fid = get(b, "id")
                    raw[fid] = {
                        "id": fid, "x": int(float(get(b, "x", 0))), "y": int(float(get(b, "y", 0))),
                        "rel": get(b, "relative_position_id"), "icon": get(b, "icon"),
                        "prereq": [values(v) or [x for kk, _, x in v if kk == "focus"] for kk, _, v in b if kk == "prerequisite" and isinstance(v, list)],
                        "exclusive": [x for kk, _, v in b if kk == "mutually_exclusive" and isinstance(v, list) for k2, _, x in v if k2 == "focus"],
                        "filters": values(get(b, "search_filters", [])),
                    }
            for fo in raw.values():
                fo["prereq"] = [[x for kk, _, x in grp] if False else grp for grp in fo["prereq"]]

            def place(fo, seen=()):
                if "ax" in fo:
                    return
                rel = raw.get(fo["rel"]) if fo["rel"] and fo["rel"] not in seen else None
                if rel:
                    place(rel, seen + (fo["id"],))
                fo["ax"] = fo["x"] + (rel["ax"] if rel else 0)
                fo["ay"] = fo["y"] + (rel["ay"] if rel else 0)
            for fo in raw.values():
                place(fo)
            return raw
    raise KeyError(tree_id)


def ruling_of(tag):
    line = next(l for l in (DATA / "common" / "hoi4_politics.json5").read_text(encoding="utf-8").splitlines()
                if l.startswith(f"  {tag}:"))
    return json.loads(line.split(":", 1)[1].rstrip(",\n"))["ruling"]


def filter_prios():
    """search_filter_prios of common/national_focus: {filter: priority}, higher first on the screen."""
    out = {}
    for f in sorted((HOI4 / "common" / "national_focus").glob("*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if k == "search_filter_prios" and isinstance(v, list):
                for name, _, prio in v:
                    out[name] = float(prio)
    return out


def small_caps(c, s, x, y, big=26, small=20, spacing=4):
    """HOI4's header font: small caps, the name's own capitals bigger ("Sultanate of Muscat": S and M)."""
    f_big, f_small = font(big), font(small)
    for ch in s:
        f = f_big if ch.isupper() else f_small
        dy = 0 if f is f_big else (big - small) * 1.05
        c.d.text((x, y + dy), ch.upper(), font=f, fill=WHITE)
        x += c.d.textlength(ch.upper(), font=f) + spacing


# ---- drawing ----------------------------------------------------------------------------------------------------

LINK = {"green": 0, "green_dotted": 1, "grey": 2, "grey_dotted": 3}
TILES = {frozenset("ud"): "up_down", frozenset("lr"): "left_right", frozenset("dl"): "down_left",
         frozenset("dr"): "down_right", frozenset("ul"): "up_left", frozenset("ur"): "up_right",
         frozenset("dlr"): "down_left_right", frozenset("udl"): "up_down_left", frozenset("udr"): "up_down_right",
         frozenset("ulr"): "up_left_right", frozenset("udlr"): "up_down_left_right"}


def score(frame):
    """A link style's strength where links share tiles: solid beats dotted, then green beats grey."""
    return {0: 3, 2: 2, 1: 1, 3: 0}[frame]


def best(a, b):
    return b if a is None or score(b) > score(a) else a


def raster_links(links):
    """HOI4's link tiles for every link at once: [(px, py, cx, cy, frame)] (px, cx: the parent's and child's column
    centres, py, cy: their item tops) -> draw ops ("tile", sprite, frame, x, y) centred and ("vstrip", frame, x, y0, y1).
    A link runs from the parent's bottom (py + 64) down to just under its plate (py + 104), across to the child's
    column on a 16 px grid, and down to the child (cy + 20). Links sharing a horizontal run share its tiles; a grid
    point gets the tile of the directions it connects (corner, T, cross), in the strongest style touching it."""
    hedges = {}    # (y, x): the edge from x to x + 16 on row y -> frame
    vsegs = {}     # x -> [(y0, y1, frame)]
    for px, py, cx, cy, frame in links:
        mid = min(py + 104, cy)
        vsegs.setdefault(px, []).append((py + 64, mid, frame))
        vsegs.setdefault(cx, []).append((mid, cy + 20, frame))
        for x in range(int(min(px, cx)), int(max(px, cx)), 16):
            hedges[(mid, x)] = best(hedges.get((mid, x)), frame)
    nodes = {}
    for (y, x) in hedges:
        nodes.setdefault((y, x), None)
        nodes.setdefault((y, x + 16), None)
    ops = []
    for (y, x) in nodes:
        dirs, style = set(), None
        if (y, x - 16) in hedges:
            dirs.add("l"); style = best(style, hedges[(y, x - 16)])
        if (y, x) in hedges:
            dirs.add("r"); style = best(style, hedges[(y, x)])
        for y0, y1, f in vsegs.get(x, []):
            if y0 < y <= y1:
                dirs.add("u"); style = best(style, f)
            if y0 <= y < y1:
                dirs.add("d"); style = best(style, f)
        if dirs <= {"l", "r"}:
            dirs = {"l", "r"}
        elif dirs <= {"u", "d"}:
            dirs = {"u", "d"}
        ops.append(("tile", TILES[frozenset(dirs)], style, x, y))
    # vertical runs between the grid points on them, each piece in the strongest style covering it
    for x, segs in vsegs.items():
        stops = sorted({y for s in segs for y in s[:2]} | {y for (y, nx) in nodes if nx == x})
        for a, b in zip(stops, stops[1:]):
            style = None
            for y0, y1, f in segs:
                if y0 <= a and b <= y1:
                    style = best(style, f)
            if style is None:
                continue
            top = a + (8 if (a, x) in nodes else 0)
            bottom = b - (8 if (b, x) in nodes else 0)
            if bottom > top:
                ops.append(("vstrip", style, x, top, bottom))
    return ops


def draw_links(c, ops):
    for op in ops:
        if op[0] == "tile":
            _, name, frame, x, y = op
            c.put(spr(f"GFX_focus_link_{name}", frame), x - 8, y - 8)
        else:
            _, frame, x, y0, y1 = op
            tile = spr("GFX_focus_link_up_down", frame)
            for y in range(int(y0), int(y1), 16):
                c.put(tile.crop((0, 0, 16, min(16, int(y1) - y))), x - 8, y)


def wrap(c, s, width, size):
    """Words on lines of at most `width` px (HOI4 stacks a long focus name on two lines)."""
    f = font(size)
    lines, line = [], ""
    for w in s.split():
        t = (line + " " + w).strip()
        if line and c.d.textlength(t, font=f) > width:
            lines.append(line)
            line = w
        else:
            line = t
    return lines + [line] if line else lines


def main():
    global sprites
    ap = argparse.ArgumentParser()
    ap.add_argument("tag", nargs="?", default="OMA")
    ap.add_argument("--tree", default="generic_focus")
    ap.add_argument("--done", default="naval_effort,flexible_navy")
    ap.add_argument("--current", default="industrial_effort")
    ap.add_argument("--size", default="2559x1439")
    a = ap.parse_args()
    W, H = (int(v) for v in a.size.split("x"))
    sprites = gui.load_sprites(HOI4)
    loc = load_localisation(HOI4 / "localisation" / "english")
    L = lambda k: loc.get(k, k)
    focuses = load_tree(a.tree)
    view = json.loads((DATA / "common" / "hoi4_focus_view.json5").read_text(encoding="utf-8").split("\n", 1)[1])
    names = {k: (v.get(ruling_of(a.tag)) if isinstance(v, dict) else v) for k, v in view["names"].items()}
    done = set(filter(None, a.done.split(",")))
    current = a.current

    def blocked(f):
        return any(x in done for x in f["exclusive"])

    def can_start(f):
        return f["id"] not in done and not blocked(f) and all(any(p in done for p in g) for g in f["prereq"])

    c = Canvas(W, H)
    top = Image.open(r"c:\Users\Albin\Pictures\Screenshots\Screenshot 2026-11-29 124723.png").convert("RGBA").crop((0, 0, W, 78))
    c.put(top, 0, 0)  # the top bar, from the screenshot, for comparison
    wx, wy, ww, wh = -3, 78, W, H - 78
    c.put(nine("GFX_tiled_plain_bg2", ww, wh), wx, wy)
    ruling = json.loads(next(l for l in (DATA / "common" / "hoi4_politics.json5").read_text(encoding="utf-8").splitlines()
                             if l.startswith(f"  {a.tag}:")).split(":", 1)[1].rstrip(",\n"))["ruling"]
    name = loc.get(f"{a.tag}_{ruling}") or L(a.tag)
    small_caps(c, name, wx + 45, wy + 6)

    # filters: one button per filter the tree's focuses use, by search_filter_prios (highest first, then by name)
    prios = filter_prios()
    used = sorted({flt for f in focuses.values() for flt in f["filters"] if sprites.get("GFX_" + flt)},
                  key=lambda flt: (-prios.get(flt, 0), flt))
    fx, fy = wx + ww - 770, wy + 7
    for i, flt in enumerate(used):
        c.put(spr("GFX_FOCUS_FILTER_ICON_BG", 0), fx + i * 37, fy)
        c.put(spr("GFX_" + flt), fx + i * 37 + 8, fy + 7)
    # search, zoom, close
    sx, sy = wx + ww - 344, wy + 8
    c.put(spr("GFX_FOCUS_FILTER_FIND_BG"), sx + 1, sy + 1)
    c.text(L("FOCUS_SEARCH_TYPE_TEXT"), sx + 40, sy + 10, size=16)
    zx, zy = wx + ww - 233 + 122, wy + 10 + 18
    c.put(spr("GFX_focus_zoom_out"), zx, zy, centre=True)
    c.put(spr("GFX_focus_zoom_in"), zx + 35, zy, centre=True)
    c.put(spr("GFX_closebutton"), wx + ww - 45, wy + 13)

    # the tree
    tx, ty, tw, th = wx + 13, wy + 47 + 13, ww - 13 - 25, wh - 47 - 13 - 24
    c.put(nine("GFX_tiled_bg", tw, th), tx, ty)
    c.put(nine("GFX_tiled_focus_bg", tw, th), tx, ty)
    minx = min(f["ax"] for f in focuses.values())
    gx, gy = tx + 50 - 13, ty + 50 - 13   # grid (50, 50) of the tree, inside its margin

    def item(f):
        return gx + (f["ax"] - minx) * SPACING_X, gy + f["ay"] * SPACING_Y

    # links, rasterised together on HOI4's 16 px tiles (raster_links)
    links = []
    for f in focuses.values():
        cx, cy = item(f)
        for grp in f["prereq"]:
            for p in grp:
                if p in focuses:
                    px, py = item(focuses[p])
                    green = p in done and not blocked(f)
                    links.append((px + 80, py, cx + 80, cy, LINK[("green" if green else "grey") + ("_dotted" if len(grp) > 1 else "")]))
    draw_links(c, raster_links(links))

    # mutually exclusive pairs on one row. Neighbours (plates 28 px apart): the marker between the plates, the red
    # "!" while neither is done, a green arrowhead pointing at the one done. Further apart: an arrow at each plate,
    # a line between (GFX_focus_exclusive_line1) and the marker in the middle
    for f in focuses.values():
        for e in f["exclusive"]:
            o = focuses.get(e)
            if not o or (o["ax"], o["ay"]) <= (f["ax"], f["ay"]) or o["ay"] != f["ay"]:
                continue
            lx, ly = item(f)
            rx, _ = item(o)
            left, right, y = lx + 169, rx + 5, ly + 65
            frame = 1 if f["id"] in done else 2 if o["id"] in done else 0
            if right - left > 40:
                c.put(spr("GFX_focus_link_exclusive", 1), left, y - 16)
                c.put(spr("GFX_focus_link_exclusive", 2), right - 32, y - 16)
                seg = spr("GFX_focus_exclusive_line1", 0)
                for x in range(int(left + 14), int(right - 14), 16):
                    c.put(seg.crop((0, 0, min(16, int(right - 14) - x), 16)), x, y - 8)
            c.put(spr("GFX_focus_link_exclusive", frame), (left + right) / 2, y, centre=True)

    # focuses
    for f in focuses.values():
        x, y = item(f)
        state = "completed" if f["id"] in done else "can_start" if can_start(f) or f["id"] == current else "unavailable"
        if f["id"] == current:
            c.put(spr("GFX_ongoing_focus_goal", 0), x + 17, y - 40)
        c.put(spr(f"GFX_focus_{state}"), x + 5, y + 40)
        icon = f["icon"] if isinstance(f["icon"], str) else view["icons"].get(f["id"])
        c.put((spr(icon) if icon else None) or spr("GFX_goal_unknown"), x + 87, y + 20, centre=True)
        lines = wrap(c, names.get(f["id"], L(f["id"])), 140, 13)[:2]
        for n, line in enumerate(lines):
            c.text(line, x + 15, y + 65 - len(lines) * 9 + n * 18 - 3, size=13, width=147)

    path = OUT / f"focus_{a.tag}.png"
    c.im.save(path)
    print(f"{a.tag}: {len(focuses)} focuses in {a.tree}, filters {used} -> {path}")


if __name__ == "__main__":
    main()
