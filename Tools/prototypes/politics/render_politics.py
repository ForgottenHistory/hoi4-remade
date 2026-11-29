"""Prototype of HOI4's political screen (interface/countrypoliticsview.gui, opened by the flag in the top bar), drawn
from the gui's positions and HOI4's own sprites with a country's real start data. Check the picture against a HOI4
screenshot before porting to UXML / C#.

What it shows, and where the data comes from:
- leader: the first recruited character (history/countries) whose country_leader ideology belongs to the ruling
  ideology group (common/ideologies), with its large civilian portrait (common/characters).
- national focus box: none picked ("Select a National Focus", GFX_goal_unknown), or with --focus the one in progress:
  its icon centred at (47, 48) over GFX_ongoing_focus_goal_polview (3 frames blended, scale 0.9, at (-16, -6)), its
  name, the progress bar, and the cancel button GFX_nf_close_button (scale 0.9, at (327, 12)) unless the focus has
  cancelable = no.
- national spirits: the country's ideas of a category with type = national_spirit (common/idea_tags), in history order.
  HOI4 also lists dynamic modifiers there (Germany's navy one), which we do not model.
- faction: the history's create_faction_from_template name, in the name box of GFX_pol_view_bg_no_dlc (the look
  without the faction screen's DLC, which is what the screenshot shows).
- ruling ideology, elections ("No Elections" or the next election's date: last_election + election_frequency months),
  the popularity pie (counter-clockwise from 3 o'clock, in the ideologies' file order) and the party list
  (TAG_ideology_party, popularity in percent; the ruling one highlighted).
- idea categories with politics_tab (government, research_production, military_staff): one entry per slot, in the
  order of common/idea_tags: a law slot shows the country's law, the others their empty picture
  (GFX_idea_slot_<slot>; the four manufacturers the organisations' roster buttons, GFX_tank_mio_roster...) and a
  character slot its badge (GFX_chief_and_theorist_strip).

    python Tools/prototypes/politics/render_politics.py [TAG] [--height 1040]
"""
import argparse
import math
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
from hoi4_convert import get, values, parse_pdx, read_text, load_localisation, live_items, character_block  # noqa: E402
from manpower_pools import json5  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
WHITE, GOLD = (242, 240, 230), (247, 212, 90)
MONTHS = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October",
          "November", "December"]
# frames seen in the strips: GFX_idea_categories by category, GFX_pol_factions_strip by ruling ideology,
# GFX_chief_and_theorist_strip (the badge on a character slot) by slot
CATEGORY_FRAME = {"government": 1, "research_production": 3, "military_staff": 4}
IDEOLOGY_FRAME = {"fascism": 0, "communism": 1, "democratic": 2, "neutrality": 3}
BADGE_FRAME = {"high_command": 0, "navy_chief": 1, "army_chief": 2, "air_chief": 3, "theorist": 4, "political_advisor": 5}
# an empty slot's picture where it is not GFX_idea_slot_<slot>: the organisations' roster buttons
SLOT_SPRITE = {"tank_manufacturer": "GFX_tank_mio_roster", "naval_manufacturer": "GFX_ship_mio_roster",
               "aircraft_manufacturer": "GFX_aircraft_mio_roster", "materiel_manufacturer": "GFX_material_mio_roster"}
# the scrolled idea list sits a little up and left of the gui's numbers (measured on the screenshot)
IDEAS_OFFSET = (-4, -5)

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
        self.im = Image.new("RGBA", (w, h), (40, 60, 80, 255))
        self.d = ImageDraw.Draw(self.im)

    def put(self, image, x, y, centre=False, scale=1.0):
        if image is None:
            return
        if scale != 1.0:
            image = image.resize((round(image.width * scale), round(image.height * scale)), Image.LANCZOS)
        if centre:
            x, y = x - image.width // 2, y - image.height // 2
        self.im.alpha_composite(image, (int(x), int(y)))

    def text(self, s, x, y, size=16, fill=WHITE, width=None, align="left", height=None, spacing=0):
        f = font(size)
        tw = self.d.textlength(s, font=f) + spacing * max(0, len(s) - 1)
        if width is not None and align != "left":
            x = x + (width - tw) / 2 if align == "center" else x + width - tw
        if height is not None:  # vertical_alignment = center
            y = y + (height - size * 1.45) / 2
        if spacing:
            for ch in s:
                self.d.text((x, y), ch, font=f, fill=fill)
                x += self.d.textlength(ch, font=f) + spacing
        else:
            self.d.text((x, y), s, font=f, fill=fill)


# ---- data -------------------------------------------------------------------------------------------------------

def idea_categories():
    """common/idea_tags: {category: {"type", "slots": [(slot, is_character)], "politics_tab"}} in file order."""
    cats = {}
    for f in sorted((HOI4 / "common" / "idea_tags").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "idea_categories", []) or []:
            if not isinstance(body, list):
                continue
            cats[name] = {"type": get(body, "type"), "politics_tab": get(body, "politics_tab") != "no",
                          "hidden": get(body, "hidden") == "yes",
                          "slots": [(v, k == "character_slot") for k, _, v in body if k in ("slot", "character_slot")]}
    return cats


def ideas():
    """{idea: {"slot" (the block it is written in), "picture"}} from common/ideas."""
    out = {}
    for f in sorted((HOI4 / "common" / "ideas").glob("*.txt")):
        for slot, _, body in get(parse_pdx(read_text(f)), "ideas", []) or []:
            for name, _, idea in body if isinstance(body, list) else []:
                if isinstance(idea, list) and name is not None:
                    out[name] = {"slot": slot, "picture": get(idea, "picture")}
    return out


def ideology_groups():
    """common/ideologies: ({sub ideology: group}, {group: colour}) in file order."""
    sub, colour = {}, {}
    root = parse_pdx(read_text(HOI4 / "common" / "ideologies" / "00_ideologies.txt"))
    for group, _, body in get(root, "ideologies", []):
        colour[group] = tuple(int(float(v)) for v in values(get(body, "color", [])))
        for t, _, _ in get(body, "types", []):
            sub[t] = group
    return sub, colour


def history_order(root, key, out):
    for k, v in live_items(root):
        if k == key:
            out.extend(values(v) if isinstance(v, list) else [v])
        elif isinstance(v, list):
            history_order(v, key, out)
    return out


def characters(tag):
    out = {}
    for f in sorted((HOI4 / "common" / "characters").glob("*.txt")):
        if not f.stem.upper().startswith(tag):
            continue
        for name, _, body in get(parse_pdx(read_text(f)), "characters", []) or []:
            if isinstance(body, list):
                out[name] = body
    return out


def leader(tag, root, ruling, sub):
    """(name key, portrait sprite) of the country's leader: the first recruited character of the ruling group."""
    chars = characters(tag)
    for c in history_order(root, "recruit_character", []):
        body = character_block(chars.get(c))
        role = get(body, "country_leader") if body else None
        if isinstance(role, list) and sub.get(get(role, "ideology")) == ruling:
            civ = get(get(body, "portraits", []), "civilian", [])
            return get(body, "name") or c, get(civ, "large")
    return None, None


def election_text(pol, loc):
    if get(pol, "elections_allowed") != "yes":
        return loc.get("POLITICS_NOELECTIONS", "No Elections")
    y, m, d = (int(x) for x in str(get(pol, "last_election")).strip('"').split(".")[:3])
    months = y * 12 + (m - 1) + int(float(get(pol, "election_frequency", 48)))
    return f"{loc.get('POLITICS_NEXTELECTION', 'Next Election')}\n{d} {MONTHS[months % 12]} {months // 12}"


# ---- drawing ----------------------------------------------------------------------------------------------------

def pie(shares, colours, radius):
    """HOI4's pieChartType: slices counter-clockwise from 3 o'clock (seen in the screenshot)."""
    big = radius * 8
    im = Image.new("RGBA", (big, big))
    d = ImageDraw.Draw(im)
    a = 0.0
    for share, colour in zip(shares, colours):
        if share > 0:
            d.pieslice((0, 0, big - 1, big - 1), a - share * 360.0, a, fill=colour + (255,))
            a -= share * 360.0
    return im.resize((radius * 2, radius * 2), Image.LANCZOS)


def main():
    global sprites
    ap = argparse.ArgumentParser()
    ap.add_argument("tag", nargs="?", default="GER")
    ap.add_argument("--height", type=int, default=1040)
    ap.add_argument("--focus", help="a focus in progress, e.g. GER_rhineland")
    ap.add_argument("--progress", type=float, default=0.3)
    a = ap.parse_args()
    tag = a.tag
    sprites = gui.load_sprites(HOI4)
    loc = load_localisation(HOI4 / "localisation" / "english")
    L = lambda k: loc.get(k, k)

    root = parse_pdx(read_text(sorted((HOI4 / "history" / "countries").glob(f"{tag} - *.txt"))[0]))
    politics = json5(DATA / "common" / "hoi4_politics.json5")[tag]
    own = json5(DATA / "common" / "hoi4_country_economy.json5")[tag]["ideas"]
    order = history_order(root, "add_ideas", [])
    own = sorted(own, key=lambda i: order.index(i) if i in order else len(order))
    cats, defs = idea_categories(), ideas()
    sub, colours = ideology_groups()
    ruling = politics["ruling"]
    name_key, portrait = leader(tag, root, ruling, sub)
    template = get(root, "create_faction_from_template")
    faction = None
    if template:
        for f in sorted((HOI4 / "common" / "factions" / "templates").glob("*.txt")):
            t = get(parse_pdx(read_text(f)), template)
            if t:
                faction = L(get(t, "name"))

    W, H = 550, a.height
    c = Canvas(W, H)
    win = gui.window(HOI4, "countrypoliticsview.gui", "countrypoliticsview")
    out = []
    gui.layout(win, (0, 0, W, H), out)
    pos = {}
    for _, n, x, y, _ in out:
        pos.setdefault(n, (int(x), int(y)))
    P = lambda k, dx=0, dy=0: (pos[k][0] + dx, pos[k][1] + dy)

    c.put(nine("GFX_tiled_plain_bg", W, H), 0, 0)
    c.put(spr("GFX_header_bg"), *P("production_header_bg"))
    c.text(L("POLITICAL_POLITICAL").upper(), *P("political_title", 0, 2), size=24, spacing=4)
    c.put(spr("GFX_rules_sum_icon"), *P("rules"))
    c.put(spr("GFX_closebutton"), *P("close_button"))
    # without the DLC of the faction screen (not owned here, Tools/hoi4_dlc.py) HOI4 draws the background with the
    # faction's name box and the gui's original_in_faction
    # (in a faction; without one HOI4's plain background, which the Create Faction button sits on)
    c.put(spr("GFX_pol_view_bg_no_dlc" if faction else "GFX_pol_view_bg"), 0, 44)

    # leader
    c.put(spr(portrait) or spr("GFX_leader_unknown"), *P("leader"))
    c.put(spr("GFX_pol_leader_frame"), *P("leader_frame2"))
    c.text(L(name_key) if name_key else "", *P("leader_name"), size=16, width=155, align="center", height=36)

    # national focus: none picked, or the one in progress (--focus)
    gx, gy = P("active_goal")
    c.put(spr("GFX_pol_goal_bg"), gx, gy)
    c.put(spr("GFX_add_national_goal_button"), gx + 100, gy + 7)
    if a.focus:
        import json
        import re
        view = json.loads((DATA / "common" / "hoi4_focus_view.json5").read_text(encoding="utf-8").split("\n", 1)[1])
        lua = "".join(f.read_text(encoding="utf-8") for f in (DATA / "common" / "focus").glob("*.lua"))
        m = re.search(r'id = "' + a.focus + r'",\s*icon = "(GFX_\w+)"', lua)
        icon = m.group(1) if m else view["icons"].get(a.focus)
        name = view["names"].get(a.focus, a.focus)
        name = name.get(ruling) if isinstance(name, dict) else name
        glow = spr("GFX_ongoing_focus_goal_polview")
        glow = glow.resize((round(glow.width * 0.9), round(glow.height * 0.9)))
        c.put(glow, gx - 16, gy - 6)
        c.put(spr(icon) or spr("GFX_goal_unknown"), gx + 47, gy + 48, centre=True)
        c.text(name, gx + 128, gy + 34, size=16, width=200, align="center", height=20)
        bar = spr("GFX_activegoal_progress")
        if bar is not None:
            c.put(bar.crop((0, 0, round(bar.width * a.progress), bar.height)), gx + 112, gy + 72)
        x = spr("GFX_nf_close_button")
        c.put(x.resize((round(x.width * 0.9), round(x.height * 0.9))), gx + 327, gy + 12)
    else:
        c.put(spr("GFX_goal_unknown"), gx + 47, gy + 48, centre=True)
        c.text(L("POLITICS_SELECT_FOCUS"), gx + 128, gy + 34, size=16, width=200, align="center", height=20)
    c.put(spr("GFX_pol_goal_progress_frame"), gx + 110, gy + 72)

    # national spirits
    nx, ny = P("national_spirit")
    c.text(L("POLITICS_NATIONAL_SPIRIT"), nx + 110, ny - 2, size=16)
    sx, sy = nx + 99 + 1, ny + 16 + 2
    spirits = [i for i in own if cats.get(defs.get(i, {}).get("slot"), {}).get("type") == "national_spirit"]
    # up to six in spirit_grid (59 x 68 a slot); more go to spirit_grid_over_defined at (10, 1) of the container,
    # at half size in 33 x 34 slots, ten a row
    small = len(spirits) > 6
    for n, idea in enumerate(spirits[:20] if small else spirits):
        pic = spr(f"GFX_idea_{defs[idea]['picture'] or idea}")
        if small:
            c.put(pic, nx + 99 + 10 + (n % 10) * 33 + 33 // 2, ny + 16 + 1 + (n // 10) * 34 + 34 // 2, centre=True, scale=0.5)
        else:
            c.put(pic, sx + n * 59 + 59 // 2, sy + 34, centre=True)

    # faction, ideology, elections, parties
    rx, ry = P("ruling_party_info")
    fx, fy = rx + 100, ry - 50  # the faction container
    if faction:
        c.text(faction, fx + 2, fy + 1, size=16)
        c.put(spr("GFX_dismantle_faction_button"), fx + 199, fy - 3)
    else:  # no_faction: the grey Create Faction button (GFX_factions_button frame 2) with its star
        c.put(spr("GFX_factions_button", 2), fx - 8, fy - 12)
        c.put(spr("GFX_tension_war_list_major"), fx + 4, fy - 1)
        c.text(L("CREATE_FACTION"), fx + 45, fy + 3, size=16)
    c.put(spr("GFX_pol_factions_strip", IDEOLOGY_FRAME.get(ruling, 3)), *P("pol_faction_icon"))
    # ideology and elections, stacked and centred in the background's black box (y 302 to 370)
    lines = [(L(ruling), 16, 20)] + [(t, 14, 16) for t in election_text(get(root, "set_politics", []), loc).split("\n")]
    ty = 336 - sum(h for _, _, h in lines) / 2
    for t, size, h in lines:
        c.text(t, rx + 9, ty - 3, size=size)
        ty += h
    px, py = P("political_pie_chart")
    radius = 27
    shares = [politics["popularity"].get(i, 0.0) for i in colours]
    overlay = spr("GFX_pol_piechart_overlay_63x63")
    ox, oy = px - 2, py + 1
    c.put(pie(shares, list(colours.values()), radius), ox + overlay.width // 2 - radius, oy + overlay.height // 2 - radius)
    c.put(overlay, ox, oy)
    lx, ly = P("parties_grid")
    for n, ideology in enumerate(colours):
        y = ly + n * 16
        if ideology == ruling:
            c.put(spr("GFX_leading_pol_party_bg"), lx + 60, y + 5)
        c.put(spr("GFX_pol_party_colour_bg"), lx + 60, y + 2)
        # GFX_pol_party_colour is grey (166) in a dark rim, multiplied by the ideology's colour: muted
        sq = spr("GFX_pol_party_colour")
        tint = Image.new("RGBA", sq.size, colours[ideology] + (255,))
        from PIL import ImageChops
        c.put(ImageChops.multiply(sq, tint), lx + 64, y + 6)
        c.text(f"{L(f'{tag}_{ideology}_party')} ({round(shares[n] * 100)})", lx + 82, y + 1, size=14)

    # the bar of buttons
    c.put(spr("GFX_main_screens_bottom"), -2, 383, scale=1.02)
    for bx, icon, key in ((10, "GFX_icon_occupied_territories", "MANAGE_OCCUPIED_TERRITORIES"),
                          (190, *(("GFX_icon_exiled_governments", "MANAGE_EXILED_GOVERNMENTS") if ruling == "democratic"
                                  else ("GFX_icon_collaboration", "SHOW_COLLABORATIONS"))),
                          (367, "GFX_icon_manage_subjects", "MANAGE_SUBJECTS")):
        c.put(spr("GFX_government_button"), bx, 390)
        c.put(spr(icon), bx + 2, 391)
        c.text(L(key), bx + 34, 396, size=14, width=130, align="center")

    # idea categories
    ix, iy = P("ideas")
    c.put(nine("GFX_tiled_window_1b_border", W, H - iy), ix, iy)
    ix, y = ix + IDEAS_OFFSET[0], iy + 14 + IDEAS_OFFSET[1]
    for name, cat in cats.items():
        if not cat["politics_tab"] or cat["hidden"] or cat["type"] or not cat["slots"]:
            continue
        ex = ix + 17
        c.put(spr("GFX_category_header"), ex - 5, y + 2)
        c.put(spr("GFX_idea_categories", CATEGORY_FRAME.get(name, 0)), ex + 4, y + 8)
        c.text(L(name), ex + 70, y + 12, size=18)
        for n, (slot, is_character) in enumerate(cat["slots"]):
            sx, sy = ex + 17 + n * 80, y + 46
            law = next((i for i in own if defs.get(i, {}).get("slot") == slot), None)
            if law:
                c.put(spr(f"GFX_idea_{defs[law]['picture'] or law}"), sx, sy)
            else:
                c.put(spr(SLOT_SPRITE.get(slot, f"GFX_idea_slot_{slot}")), sx, sy)
            if slot in BADGE_FRAME:
                c.put(spr("GFX_chief_and_theorist_strip", BADGE_FRAME[slot]), sx + 43, sy + 46, centre=True)
        y += 106

    path = OUT / f"politics_{tag}.png"
    c.im.save(path)
    print(f"{tag}: leader {L(name_key) if name_key else '-'} ({portrait}), {ruling}, faction {faction}, "
          f"spirits {spirits} -> {path}")
    # the strips, to see their frames
    for n in ("GFX_idea_traits_strip", "GFX_idea_categories", "GFX_pol_factions_strip", "GFX_add_national_goal_button"):
        s = sprites[n]
        gui.load_image(HOI4, s["texture"], s.get("root")).save(OUT / f"strip_{n}.png")


if __name__ == "__main__":
    main()
