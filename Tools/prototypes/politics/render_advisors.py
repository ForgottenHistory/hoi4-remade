"""Prototype of HOI4's advisor window (interface/command_character_view.gui's command_character_view_window), opened by
an advisor slot of the political screen (Laws & Government: the three political advisors). Drawn from the gui's
positions and HOI4's own sprites with the real characters. Check the picture against a HOI4 screenshot before porting
to UXML / C#.

What it shows, and where the data comes from:
- title: the slot's name (political_advisor "Political Advisor"), under it OFFICERS_SELECT_CUSTOM ("Select §H$NAME$§!").
- header (0, 43): GFX_overview_top_strip_small, its frame by the slot's kind (0 army, 1 navy, 2 air, 3 political),
  and the filters right-aligned in it (filter_grid at (12, 4), UPPER_RIGHT, 45 x 45 a slot): one per advisor
  category among the candidates, in the order each first appears in the list, the first rightmost. A filter
  (command_character_view_filter_button): GFX_FOCUS_FILTER_ICON_BG at (0, 3), the paper
  GFX_advisor_category_filter_button centred at (21, 24) (frame 1 on, 0 off), the category's GFX_idea_traits_strip
  frame centred at (20, 22). A category is the advisor trait's `sprite` (common/country_leader, 1-based in the strip;
  ADVISOR_CATEGORY_<sprite> names it: 13 Political, 10 Industry, 15 Intelligence, 5 Infantry).
- the list (0, 98), its box_grid at (10, 10) two columns of 231 x 74 (command_character_view_item):
  GFX_idea_entry_bg_2 (frame 1 the hired one), the small portrait (portraits.army.small, else civilian.small) centred
  at (42, 38), the trait's strip frame centred at (53, 51), the name at (76, 10) (max 150, cut with "..."), the trait's
  name at (76, 28) (wraps at 140; Oswald a size smaller than HOI4's fonts: 16 the name, 14 the rest), the cost right-aligned in (80, 47, 142 wide): £pol_power and the cost, red when
  the country lacks it, the red cross before it and the portrait in grey when not available. The hired ones come first, then those the
  country can hire, then the rest.

    python Tools/prototypes/politics/render_advisors.py [--pp 0]

The shown list and which are available are the screenshot's (GER at the start, before any focus): visible and
available are Lua in the game.
"""
import argparse
import sys
from pathlib import Path

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import render_politics as rp  # noqa: E402
from render_politics import HOI4, DATA, OUT, Canvas, gui, get, parse_pdx, read_text, load_localisation, json5  # noqa: E402
from hoi4_convert import character_block  # noqa: E402

YELLOW, RED, WHITE = (255, 189, 0), (231, 30, 30), rp.WHITE
SCREENSHOT = Path(r"c:\Users\Albin\Pictures\Screenshots\Screenshot 2026-12-02 123130.png")
SHOT_WINDOW = (697, 17, 1337, 772)   # the window in the screenshot, at the UI scale 1.28
# the screenshot's list, in its order: (character, available)
SHOWN = [("GER_franz_seldte", True), ("GER_hanns_kerrl", True), ("GER_hjalmar_schacht", True),
         ("GER_reinhard_heydrich", True), ("GER_walther_funk", True), ("GER_adolf_friedrich_von_mecklenburg", False),
         ("GER_alfred_hugenberg", False), ("GER_andreas_hermes", False), ("GER_august_thalheimer", False),
         ("GER_bernhard_bastlein", False), ("GER_carl_friedrich_goerdeler", False), ("GER_dietrich_bonhoeffer", False),
         ("GER_ernst_thalmann", False), ("GER_hans_luther", False)]
# HOI4 wraps the trait at 140 in its wider font: Oswald wraps at 120 to break the lines where HOI4 does ("Reich
# Minister for | Labor" and "Energy Supply | Company" (119 px) break, "State Secretary for the" (117 px) fits)
TRAIT_WRAP = 118
HEADER_FRAME = {"army": 0, "navy": 1, "air": 2, "political": 3}


def characters():
    out = {}
    for f in sorted((HOI4 / "common" / "characters").glob("*.txt")):
        for cid, _, raw in get(parse_pdx(read_text(f)), "characters", []) or []:
            body = character_block(raw) if isinstance(raw, list) else None
            if body is not None:
                out[cid] = body
    return out


def trait_sprites():
    from hoi4_characters import read_with_vars
    out = {}
    for f in sorted((HOI4 / "common" / "country_leader").glob("*.txt")):
        for k, _, block in read_with_vars(f):
            if k == "leader_traits" and isinstance(block, list):
                for name, _, t in block:
                    if isinstance(t, list) and get(t, "sprite"):
                        out[name] = int(get(t, "sprite"))
    return out


def portrait(body):
    p = get(body, "portraits") or []
    for kind in ("army", "civilian"):
        k = get(p, kind)
        if isinstance(k, list) and get(k, "small"):
            return get(k, "small")
    return None


def fit(c, s, size, width):
    f = rp.font(size)
    if c.d.textlength(s, font=f) <= width:
        return s
    while s and c.d.textlength(s + "...", font=f) > width:
        s = s[:-1]
    return s.rstrip() + "..."


def wrap(c, s, size, width):
    f = rp.font(size)
    lines, line = [], ""
    for w in s.split():
        t = (line + " " + w).strip()
        if line and c.d.textlength(t, font=f) > width:
            lines.append(line)
            line = w
        else:
            line = t
    return lines + ([line] if line else [])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pp", type=float, default=0)
    a = ap.parse_args()
    rp.sprites = gui.load_sprites(HOI4)
    spr, nine = rp.spr, rp.nine
    loc = load_localisation(HOI4 / "localisation" / "english")
    L = lambda k: loc.get(k, k)
    chars = characters()
    sprites_of = trait_sprites()
    cj = json5(DATA / "common" / "hoi4_characters.json5")
    data, traits = cj["characters"], cj["traits"]

    W, H = 500, 590
    c = Canvas(W, H)
    c.put(nine("GFX_tiled_plain_bg", W, H), 0, 0)
    slot = "political_advisor"
    c.text(L(slot), 0, 4 - 3, size=20, width=W, align="center")
    sub, name = "Select ", L(slot)        # OFFICERS_SELECT_CUSTOM: "Select §H$NAME$§!"
    f = rp.font(16)
    x0 = (W - c.d.textlength(sub + name, font=f)) / 2
    c.text(sub, x0, 26 - 1, size=16)
    c.text(name, x0 + c.d.textlength(sub, font=f), 26 - 1, size=16, fill=YELLOW)
    c.put(spr("GFX_closebutton"), W - 50, 5)

    # the list first: the header strip overlaps its top
    ly = 98
    c.put(nine("GFX_tiled_window2_1b_border", W, H - ly), 0, ly - 6)
    entries = []
    for cid, available in SHOWN:
        body = chars[cid]
        role = data[cid]["roles"][0]
        trait = role["traits"][0] if role["traits"] else None
        entries.append((cid, available, role["cost"], trait, sprites_of.get(trait), portrait(body)))
    bg = gui.sprite_frames(HOI4, rp.sprites, "GFX_idea_entry_bg_2")
    strip = gui.sprite_frames(HOI4, rp.sprites, "GFX_idea_traits_strip")
    pp, no = spr("GFX_pol_power"), spr("GFX_trigger_no")
    for i, (cid, available, cost, trait, sprite, pic) in enumerate(entries):
        ex, ey = 10 + (i % 2) * 231, ly + 6 + 10 + (i // 2) * 74
        if ey > H - 20:
            break
        c.put(bg[0], ex, ey)
        p = spr(pic) if pic else None
        if p is not None and not available:   # one the country can't hire: its portrait in grey
            p = Image.merge("RGBA", (*[p.convert("L")] * 3, p.getchannel("A")))
        c.put(p, ex + 42, ey + 38, centre=True)
        if sprite:
            c.put(strip[sprite - 1], ex + 53, ey + 51, centre=True)
        c.text(fit(c, data[cid]["name"], 16, 150), ex + 76, ey + 10 - 4, size=16)
        tname = traits.get(trait, {}).get("name", trait) if trait else ""
        # a written \n in the name breaks the line ("Army Organization\n(Expert)")
        lines = [ln for part in tname.split("\\n") for ln in wrap(c, part, 14, TRAIT_WRAP)]
        for j, line in enumerate(lines[:2]):
            c.text(line, ex + 76, ey + 28 - 4 + j * 16, size=14)
        # cost, right-aligned in (80, 47, 142 wide)
        text = f"{cost:.0f}"
        tw = c.d.textlength(text, font=rp.font(14))
        x = ex + 80 + 142 - tw
        c.text(text, x, ey + 47 - 2, size=14, fill=RED if available and a.pp < cost else WHITE)
        x -= pp.width + 2
        c.put(pp, x, ey + 47 + 6 - pp.height // 2)
        if not available:
            x -= no.width
            c.put(no, x, ey + 47 + 6 - no.height // 2)

    # header (0, 43): the strip, the filters
    head = gui.sprite_frames(HOI4, rp.sprites, "GFX_overview_top_strip_small")
    c.put(head[HEADER_FRAME["political"]], 0, 43)
    order = []
    for e in entries:
        if e[4] and e[4] not in order:
            order.append(e[4])
    icon_bg = spr("GFX_FOCUS_FILTER_ICON_BG")
    paper = gui.sprite_frames(HOI4, rp.sprites, "GFX_advisor_category_filter_button")
    right = int(W * 0.97)
    for i, s in enumerate(order):
        fx, fy = right - 12 - 45 * (i + 1), 43 + 4
        c.put(icon_bg, fx, fy + 3)
        c.put(paper[1], fx + 21, fy + 24, centre=True)
        c.put(strip[s - 1], fx + 20, fy + 22, centre=True)
    print("filters, right to left:", [L(f"ADVISOR_CATEGORY_{s}") for s in order])

    path = OUT / "advisors_GER_political_advisor.png"
    c.im.save(path)
    if SCREENSHOT.exists():
        shot = Image.open(SCREENSHOT).convert("RGBA").crop(SHOT_WINDOW)
        shot = shot.resize((round(shot.width / 1.28), round(shot.height / 1.28)), Image.LANCZOS)
        both = Image.new("RGBA", (W + shot.width + 10, max(H, shot.height)), (0, 0, 0, 255))
        both.alpha_composite(c.im, (0, 0))
        both.alpha_composite(shot, (W + 10, 0))
        both.save(OUT / "advisors_compare.png")
        print("->", OUT / "advisors_compare.png")
    print("->", path)


if __name__ == "__main__":
    main()
