"""Prototype of HOI4's Officer Corps screen (interface/countryofficercorpview.gui, opened by the top bar's last menu
button, GFX_staff_office_button), drawn from the gui's positions and HOI4's own sprites. Check the picture against a
HOI4 screenshot before porting to UXML / C#.

Layout, as the screenshot shows it (no hq_ribbon: that band needs a DLC, and without it the gui's no_taog_offset
moves officer_core_view up 57; with spirits each of army, navy and air is spirit_row_offset = 56 taller):
- the strip at the top (GFX_advisor_theorist_entry): three high command slots, the theorist, the preferred tactic
  button. The same advisors as the political screen's.
- officer_core_view, scrolled: Army, Navy and Air Force Command, each with its banner, the chief's slot, the
  doctrine button (the grand doctrine's picture over GFX_doctrines_officer_corps_button_<folder>, a number box with
  one cell a track), its roster buttons, the spirit plaques and the grid of modifier cells (modifier_entry of
  countryarmyview.gui: GFX_modifier_bg, the icon at (5, 5), the value right-aligned); then Special Forces with a
  grid and a doctrine button.
- a spirit plaque: its entry (150 x 66, origo = center) in a 188 x 64 slot of spirit_grid, the view scaled 0.9.

The cells and what each shows are HOI4's own (hardcoded): CELLS (Tools/hoi4_officers.py, which the converter
uses) has the modifier, the sprite, the base value and how the number is written. The value is the base plus the
country's modifier; yellow without one, green or red when a modifier moves it the good or the bad way.
An empty advisor slot is GFX_select_advisor; an empty spirit plaque GFX_officer_corp_spirit_bg_disabled with the
emblem's dark frame. The doctrine button's picture and number box are placed from the centre of its 20 x 20
container (Orientation = CENTER).

    python Tools/prototypes/officers/render_officer_corps.py [--height 1140]
"""
import argparse
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
from hoi4_convert import load_localisation  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
WHITE, YELLOW, GREEN, RED = (242, 240, 230), (247, 212, 90), (60, 200, 60), (230, 60, 50)

from hoi4_officers import CELLS  # noqa: E402  (modifier, sprite, name key, base, kind, good) per section

# the screenshot's values (Germany, 1936) where a modifier moves them off the base
SHOWN = {"army_speed_factor": (0.10, GREEN), "planning_speed": (1.45, GREEN), "supply_consumption_factor": (1.15, RED),
         "no_supply_grace": (108, GREEN), "convoy_raiding_efficiency_factor": (1.15, GREEN),
         "naval_invasion_division_cap": (6, GREEN), "naval_invasion_plan_cap": (2, GREEN),
         "naval_invasion_prep_days": (50, GREEN), "air_cas_efficiency": (1.2, GREEN),
         "air_superiority_detect_factor": (1.15, GREEN)}

# a section: (key, y in officer_core_view, height, marble, banner, emblem (sprite, x, y), title key, chief (slot,
# container x, y, entry x, y, badge frame), doctrine (folder, x, y), grid (x, slot width, columns), spirits
# (view y, [(entry x, entry y, icon frame)]), roster buttons [(y, text)])
SPIRIT_ROW = 56
SECTIONS = [
    dict(key="army", y=5, h=200 + SPIRIT_ROW, bg="GFX_army_tiled_marble_bg", banner="GFX_officer_corp_bg_banner_army",
         emblem=("GFX_officer_corp_chief_army_icon", -4, -7), title="OFFICER_CORP_ARMY_DOCTRINE",
         chief=(90, -26, 45, 15, 3), doctrine=("land", 260, -11), grid=(4, 72, 7),
         spirits=(138, [(55, -56, 1), (59, -56, 10), (63, -56, 4)]),
         rosters=[(36, "Commanders"), (70, "Officers")]),
    dict(key="navy", y=209 + SPIRIT_ROW, h=200 + SPIRIT_ROW, bg="GFX_navy_tiled_marble_bg",
         banner="GFX_officer_corp_bg_banner_navy", emblem=("GFX_officer_corp_chief_naval_icon", -4, -7),
         title="OFFICER_CORP_NAVY_DOCTRINE", chief=(92, 30, 45, -42, 2), doctrine=("naval", 260, -10), grid=(7, 71, 7),
         spirits=(386, [(55, -42, 1), (59, -42, 13), (63, -42, 4)]), rosters=[(36, "Admirals")]),
    dict(key="air", y=414 + 2 * SPIRIT_ROW, h=200 + SPIRIT_ROW, bg="GFX_air_tiled_marble_bg",
         banner="GFX_officer_corp_bg_banner_air", emblem=("GFX_officer_corp_chief_air_icon", 0, -6),
         title="OFFICER_CORP_AIR_DOCTRINE", chief=(94, -26, 45, 15, 4), doctrine=("air", 260, -10), grid=(7, 71, 7),
         spirits=(688, [(133, -88, 7), (151, -88, 4)]), rosters=[]),
    dict(key="special_forces", y=619 + 3 * SPIRIT_ROW, h=145, bg="GFX_army_tiled_marble_bg",
         banner="GFX_officer_corp_bg_banner_army", emblem=("GFX_officer_corp_special_forces_icon", -4, -4),
         title="OFFICER_CORP_SPECIAL_FORCES_DOCTRINE", chief=None, doctrine=("special_forces", 360, 0),
         grid=(12, 72, 5), spirits=None, rosters=[]),
]
DOCTRINE_TRACKS = {"land": 4, "naval": 4, "air": 4, "special_forces": 2}

sprites = None


def spr(name, frame=0):
    f = gui.sprite_frames(HOI4, sprites, name)
    return f[min(frame, len(f) - 1)] if f else None


def font(size):
    return ImageFont.truetype(str(DATA / "gfx" / "fonts" / "Oswald.ttf"), size)


def nine(name, w, h):
    """corneredTileSpriteType: corners fixed, edges and middle stretched."""
    src = spr(name)
    bx, by = sprites[name].get("border") or (8, 8)
    bx, by = int(bx), int(by)
    out = Image.new("RGBA", (w, h))
    xs = [(0, bx, 0, bx), (bx, src.width - bx, bx, w - bx), (src.width - bx, src.width, w - bx, w)]
    ys = [(0, by, 0, by), (by, src.height - by, by, h - by), (src.height - by, src.height, h - by, h)]
    for sx0, sx1, dx0, dx1 in xs:
        for sy0, sy1, dy0, dy1 in ys:
            if dx1 > dx0 and dy1 > dy0 and sx1 > sx0 and sy1 > sy0:
                out.paste(src.crop((sx0, sy0, sx1, sy1)).resize((dx1 - dx0, dy1 - dy0)), (dx0, dy0))
    return out


def tiled(name, w, h):
    src = spr(name)
    out = Image.new("RGBA", (w, h))
    for x in range(0, w, src.width):
        for y in range(0, h, src.height):
            out.paste(src, (x, y))
    return out


class Canvas:
    def __init__(self, w, h):
        self.im = Image.new("RGBA", (w, h), (40, 60, 80, 255))
        self.d = ImageDraw.Draw(self.im)

    def put(self, image, x, y, centre=False, scale=1.0):
        if image is None:
            return
        if scale != 1.0:
            image = image.resize((round(image.width * scale), round(image.height * scale)), Image.LANCZOS)
        if centre:
            x, y = x - image.width / 2, y - image.height / 2
        layer = Image.new("RGBA", self.im.size)
        layer.paste(image, (int(round(x)), int(round(y))))
        self.im.alpha_composite(layer)

    def text(self, s, x, y, size=16, fill=WHITE, width=None, align="left", spacing=0):
        f = font(size)
        tw = self.d.textlength(s, font=f) + spacing * max(0, len(s) - 1)
        if width is not None and align != "left":
            x = x + (width - tw) / 2 if align == "center" else x + width - tw
        if spacing:
            for ch in s:
                self.d.text((x, y), ch, font=f, fill=fill)
                x += self.d.textlength(ch, font=f) + spacing
        else:
            self.d.text((x, y), s, font=f, fill=fill)


def shown(value, kind):
    if kind == "%":
        return f"{round(value * 100)}%"
    return f"{value:g}" + (" H" if kind == "h" else "")


def main():
    global sprites
    ap = argparse.ArgumentParser()
    ap.add_argument("--height", type=int, default=1140)
    a = ap.parse_args()
    sprites = gui.load_sprites(HOI4)
    loc = load_localisation(HOI4 / "localisation" / "english")
    L = lambda k: loc.get(k, k)

    W, H = 550, a.height
    c = Canvas(W, H)
    c.put(nine("GFX_tiled_bg", W, H), 0, 0)
    c.put(spr("GFX_header_bg"), 5, 7)
    c.text(L("OFFICER_CORPS_LABEL").upper(), 45, 10, size=24, spacing=4)
    c.put(spr("GFX_closebutton"), W - 43, 10)
    c.put(spr("GFX_advisor_theorist_entry"), 11, 45)

    # high command (three slots of 60) and the theorist: the empty slot GFX_group_add_leader_bg with its badge
    slot = spr("GFX_select_advisor")
    for i in range(3):
        c.put(slot, -8 - 30 + 30 + 40 + i * 60, -8 - 4 + 60)
        c.put(spr("GFX_chief_and_theorist_strip", 0), -8 - 30 + 30 + 83 + i * 60, -8 - 4 + 104, centre=True)
    c.put(slot, 186 + 30 + 43, -8 - 4 + 60)
    c.put(spr("GFX_chief_and_theorist_strip", 4), 186 + 30 + 86, -8 - 4 + 105, centre=True)
    # preferred tactic
    button = spr("GFX_preferred_tactic_button")
    c.put(button, 405, 50)
    c.put(spr("GFX_attacker_damage_icon"), 405 + button.width / 2, 50 + button.height / 2, centre=True)

    # officer_core_view: (0, 173 - 57) to the bottom, margin 13
    vy = 173 - 57
    c.put(nine("GFX_tiled_window2_1b_border", W, H - vy), 0, vy)
    ox, oy = 13, vy + 13
    sw = round((W - 26) * 0.98)
    for s in SECTIONS:
        x0, y0 = ox, oy + s["y"]
        c.put(tiled(s["bg"], sw, s["h"]), x0, y0)
        c.put(spr(s["banner"]), x0, y0 - 12)
        e, ex, ey = s["emblem"]
        c.put(spr(e), x0 + ex, y0 + ey)
        c.text(L(s["title"]), x0 + 110, y0 + 4, size=17)
        if s["chief"]:
            cx, cy, px, py, frame = s["chief"]
            c.put(slot, x0 + cx + px - 30, y0 + cy + py + 50)
            c.put(spr("GFX_chief_and_theorist_strip", frame - 1), x0 + cx + px + 12, y0 + cy + py + 95, centre=True)
        # the doctrine button: background, the grand doctrine's picture (none: GFX_<folder>_doctrine_medium), the
        # number box with a cell a track
        folder, dx, dy = s["doctrine"]
        dx, dy = x0 + dx, y0 + dy
        c.put(spr(f"GFX_doctrines_officer_corps_button_{folder}"), dx + 28, dy + 45)
        c.put(spr(f"GFX_{folder}_doctrine_medium"), dx + 10 + 61, dy + 10 + 68, centre=True)
        short = folder == "special_forces"
        c.put(spr("GFX_bronze_number_container_short" if short else "GFX_bronze_number_container"), dx + 10 + 62, dy + 10 + 95, centre=True)
        for y, text in s["rosters"]:
            c.put(spr("GFX_diplo_filter_entry", 1), x0 + 382, y0 + y)
            b = spr("GFX_diplo_filter_entry", 1)
            c.text(text, x0 + 382, y0 + y + 5, size=14, width=b.width, align="center")
        # spirit plaques: the view at (18, view y) of officer_core_view scaled 0.9, slot n at n * 188, the entry's
        # origo its centre (150 x 66), the plaque centred at (94, 46) of it
        if s["spirits"]:
            view_y, entries = s["spirits"]
            for n, (px, py, frame) in enumerate(entries):
                bx = ox + 18 + 0.9 * (n * 188 + px - 75 + 94)
                by = oy + view_y + 0.9 * (67 + py - 33 + 46)
                c.put(spr("GFX_officer_corp_spirit_bg_disabled"), bx, by, centre=True, scale=0.9)
                c.put(spr("GFX_officer_corp_spirit_icon_strip", frame), bx + 0.9 * 2, by - 0.9 * 8, centre=True, scale=0.72)
        # modifier cells: the grid at (x, section height - 68), or (12, 66) for special forces
        gx, slot_w, cols = s["grid"]
        gy = 66 if s["key"] == "special_forces" else s["h"] - 68
        for n, (key, sprite, _, base, kind, _) in enumerate(CELLS[s["key"]]):
            x, y = x0 + gx + (n % cols) * slot_w, y0 + gy + (n // cols) * 33
            value, colour = SHOWN.get(key, (base, YELLOW))
            c.put(spr("GFX_modifier_bg"), x, y + 1)
            c.put(spr("GFX_" + sprite), x + 5, y + 5)
            c.text(shown(value, kind), x + 30, y + 7, size=14, fill=colour, width=39, align="right")

    c.put(spr("GFX_trade_header"), 11, H - 44)
    path = OUT / "officer_corps.png"
    c.im.save(path)
    print(path)


if __name__ == "__main__":
    main()
