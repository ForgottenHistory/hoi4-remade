"""Prototype of HOI4's country event window (EventWindow in interface/eventwindow.gui), drawn from the gui's positions
and HOI4's sprites with a real event's text (events/*.txt and the localisation). Check it against a HOI4 screenshot
before porting to UXML / C#.

Layout (581 wide, positions in gui pixels):
- top_Window (0, 0), 581 x 121: GFX_event_report_top_win (the clipboard top), the title at (14, 70), 551 wide, centred,
  in the typewriter font (hoi4_typewriter22); the minimise button GFX_event_button_minimize at (10, 45).
- midsection (0, 121), 580 wide: GFX_event_report_tileable_midsection stretched down (borders 290 x 16) to fit the
  description, at least 100 high; the description at (31, 0), 512 wide, left aligned, hoi4_typewriter16.
- bottom_Window under it, 581 x 206: GFX_event_report_bottom_win, the event's picture (GFX_report_event_*, 210 x 176)
  at (5, 5), the paper clip GFX_event_pic_clip at (-3, 35) over it, the options from (215, -1), one per 47 px:
  GFX_event_option_entry (352 x 48) with the option's name centred in 340 px (hoi_20bs, up to two lines).
The title and description use the game's UI font (Oswald), as every other text: easier to read than a typewriter
face.

    python Tools/prototypes/events/render_event.py [event id] [--file Germany.txt]
"""
import argparse
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
from hoi4_convert import get, parse_pdx, read_text, load_localisation  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
INK = (24, 22, 20)
WHITE = (242, 240, 230)
SANS = DATA / "gfx" / "fonts" / "Oswald.ttf"

sprites = None


def spr(name, frame=0):
    f = gui.sprite_frames(HOI4, sprites, name)
    return f[min(frame, len(f) - 1)] if f else None


def nine(name, w, h):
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


def wrap(d, text, f, width):
    lines = []
    for para in text.replace("\\n", "\n").split("\n"):
        line = ""
        for w in para.split(" "):
            t = (line + " " + w).strip() if line else w
            if line and d.textlength(t, font=f) > width:
                lines.append(line)
                line = w
            else:
                line = t
        lines.append(line)
    return lines


def find_event(eid, file):
    files = [HOI4 / "events" / file] if file else sorted((HOI4 / "events").glob("*.txt"))
    for f in files:
        for k, _, v in parse_pdx(read_text(f)):
            if k in ("country_event", "news_event") and isinstance(v, list) and get(v, "id") == eid:
                return k, v
    raise KeyError(eid)


def main():
    global sprites
    ap = argparse.ArgumentParser()
    ap.add_argument("event", nargs="?", default="germany.60")
    ap.add_argument("--file", default="Germany.txt")
    a = ap.parse_args()
    sprites = gui.load_sprites(HOI4)
    loc = load_localisation(HOI4 / "localisation" / "english")
    _, ev = find_event(a.event, a.file)
    title = loc.get(get(ev, "title"), get(ev, "title"))
    desc = loc.get(get(ev, "desc"), get(ev, "desc")) if isinstance(get(ev, "desc"), str) else ""
    options = [loc.get(get(o, "name"), get(o, "name")) for k, _, o in ev if k == "option" and isinstance(o, list)]
    picture = get(ev, "picture") or "GFX_report_event_001"

    W = 581
    probe = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    f_desc = ImageFont.truetype(str(SANS), 15)
    lines = wrap(probe, desc, f_desc, 512)
    line_h = 18
    mid_h = max(100, len(lines) * line_h + 8)
    H = 121 + mid_h + 206
    im = Image.new("RGBA", (W + 120, H + 120), (32, 70, 140, 255))   # the map's sea behind, for comparison
    ox, oy = 60, 40
    d = ImageDraw.Draw(im)

    im.alpha_composite(nine("GFX_event_report_tileable_midsection", 580, mid_h), (ox, oy + 121))
    im.alpha_composite(spr("GFX_event_report_bottom_win"), (ox, oy + 121 + mid_h))
    im.alpha_composite(spr("GFX_event_report_top_win"), (ox, oy))
    im.alpha_composite(spr("GFX_event_button_minimize"), (ox + 10, oy + 45))

    f_title = ImageFont.truetype(str(SANS), 20)
    tw = d.textlength(title, font=f_title)
    d.text((ox + 14 + (551 - tw) / 2, oy + 70 + 4), title, font=f_title, fill=INK)
    for i, line in enumerate(lines):
        d.text((ox + 31, oy + 121 - 6 + i * line_h), line, font=f_desc, fill=INK)

    by = oy + 121 + mid_h
    pic = spr(picture) or spr("GFX_report_event_001")
    im.alpha_composite(pic, (ox + 5, by + 5))
    im.alpha_composite(spr("GFX_event_pic_clip"), (ox - 3, by + 35))
    f_opt = ImageFont.truetype(str(SANS), 17)
    bg = spr("GFX_event_option_entry")
    for i, name in enumerate(options):
        x, y = ox + 215, by - 1 + i * 47
        im.alpha_composite(bg, (x, y))
        olines = wrap(d, name, f_opt, 330)[:2]
        for j, ol in enumerate(olines):
            lw = d.textlength(ol, font=f_opt)
            ty = y + 24 - len(olines) * 10 + j * 20 - 2
            d.text((x + 5 + (340 - lw) / 2 + 1, ty + 1), ol, font=f_opt, fill=(0, 0, 0))
            d.text((x + 5 + (340 - lw) / 2, ty), ol, font=f_opt, fill=WHITE)

    path = OUT / f"event_{a.event}.png"
    im.save(path)
    print(f"{a.event}: '{title}', {len(lines)} description lines, {len(options)} options, picture {picture} -> {path}")


if __name__ == "__main__":
    main()
