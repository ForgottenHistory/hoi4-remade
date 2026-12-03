"""Prototype of HOI4's spirit window (countryofficercorpview.gui's spirit_window, 500 x 658), opened by a spirit
plaque of the Officer Corps screen, and of the plaque's looks. Drawn from the gui's positions and HOI4's own
sprites with the converted ideas (common/hoi4_ideas.json5). Check the picture against a HOI4 screenshot before
porting.

The window:
- GFX_tiled_plain_bg; the title (the slot's name, "Spirit of the Academy", in the header font) and under it
  OFFICERS_SELECT_CUSTOM ("Select §H$NAME$§!"), IDEA_WINDOW_SWITCH ("Replace §Y$IDEA$?§!") once one is held.
- the branch's decoration (GFX_spirit_banner_decoration_army / navy / air, 460 x 66 stretched between its 228 wide
  ends to 520, 508 or 500) at y 50, and on it the slot's emblem (GFX_officer_corp_spirit_icon_strip, the plaque's
  frame, at 0.75) at (201, 32).
- the grid from y 108 (GFX_tiled_window2_1b_border), the entries from (0, 6) in it: two columns of 231 x 74, in common/ideas
  order, only the spirits visible to the country. An entry: GFX_spirit_entry_bg_strip (241 x 83, frame 1 the held
  one), the idea's picture centred at (42, 38) (grey when not available), its name at (76, 10) wrapped in 120, the
  cost right-aligned in (80, 47, 142 wide): the experience star and the cost (IDEA_COST_COMPACT_ARMY_XP), gold when
  the country has the experience, red when not; white with the red cross before it when the spirit isn't available.
- the tooltip (not drawn): name, modifiers, the custom_modifier_tooltip lines, two empty lines, the available
  trigger ticked, IDEA_COST_ARMY_XP, a dashed line and the description.

The plaques (drawn under the window): GFX_officer_corp_spirit_bg_disabled while empty, _disabled_clicked while its
window is open, GFX_spirit_glow over it when the country can take one of its spirits now.

    python Tools/prototypes/officers/render_spirits.py [--slot academy_spirit] [--xp 0]

Which spirits are shown and available are the screenshot's (GER at the start): visible and available are Lua.
"""
import argparse
import sys
from pathlib import Path

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import render_officer_corps as oc  # noqa: E402
from render_officer_corps import HOI4, DATA, OUT, Canvas, gui  # noqa: E402

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from manpower_pools import json5  # noqa: E402
from hoi4_convert import load_localisation  # noqa: E402

GOLD, RED, WHITE, YELLOW = (234, 197, 34), (231, 30, 30), (255, 255, 255), (255, 189, 0)
SCREENSHOT = Path(r"c:\Users\Albin\Pictures\Screenshots\Screenshot 2026-12-03 194224.png")
SHOT_WINDOW = (693, 14, 1343, 870)   # the window in the screenshot, at the UI scale 1.3
# slot: (branch, banner width, banner x from the centre, emblem frame)
SLOTS = {"academy_spirit": ("army", 520, -270, 1), "army_spirit": ("army", 520, -270, 10),
         "division_command_spirit": ("army", 520, -270, 4), "naval_academy_spirit": ("navy", 508, -265, 1),
         "navy_spirit": ("navy", 508, -265, 13), "naval_command_spirit": ("navy", 508, -265, 4),
         "air_force_spirit": ("air", 500, -260, 7), "air_force_command_spirit": ("air", 500, -260, 4)}
# GER's academy spirits at the start: those not available have the cross
UNAVAILABLE = {"superior_firepower_academy_spirit", "theatre_training_spirit", "mass_assault_academy_spirit"}   # other doctrines'
HIDDEN = {"best_of_the_best_spirit", "academy_scholarships_spirit", "cult_of_heroism_army_spirit"}   # others' only


def wrap(c, text, size, width):
    f = oc.font(size)
    lines, line = [], ""
    for word in text.split():
        t = (line + " " + word).strip()
        if line and c.d.textlength(t, font=f) > width:
            lines.append(line)
            line = word
        else:
            line = t
    return lines + [line]


def grey(im):
    a = im.getchannel("A")
    g = im.convert("L").convert("RGBA")
    g.putalpha(a)
    return g


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--slot", default="academy_spirit")
    ap.add_argument("--xp", type=float, default=0)
    a = ap.parse_args()
    oc.sprites = gui.load_sprites(HOI4)
    spr, nine = oc.spr, oc.nine
    loc = load_localisation(HOI4 / "localisation" / "english")
    ideas = json5(DATA / "common" / "hoi4_ideas.json5")
    branch, bw, bx, frame = SLOTS[a.slot]
    shown = sorted((n for n, i in ideas.items() if i["category"] == a.slot and n not in HIDDEN
                    and not n.split("_")[0].isupper()), key=lambda n: ideas[n]["order"])

    W, H = 500, 658
    c = Canvas(W, H + 90)
    c.put(nine("GFX_tiled_plain_bg", W, H), 0, 0)
    c.put(nine(f"GFX_spirit_banner_decoration_{branch}", bw, 66), W // 2 + bx, 50)
    c.put(spr("GFX_officer_corp_spirit_icon_strip", frame - 1), W // 2 - 49, 32, scale=0.75)
    slot = loc.get(a.slot, a.slot)
    c.text(slot.upper(), W // 2 - 308, 2, size=20, width=600, align="center", spacing=3)
    sub = "Select "
    f = oc.font(15)
    x0 = W // 2 - 308 + (600 - c.d.textlength(sub + slot, font=f)) / 2
    c.text(sub, x0, 24, size=15)
    c.text(slot, x0 + c.d.textlength(sub, font=f), 24, size=15, fill=YELLOW)
    c.put(spr("GFX_closebutton"), W - 42, 5)

    gy = 108
    c.put(nine("GFX_tiled_window2_1b_border", W, H - gy - 4), 0, gy)
    star, no = spr(f"GFX_{branch}_experience"), spr("GFX_trigger_no")
    for n, idea in enumerate(shown):
        info = ideas[idea]
        available = idea not in UNAVAILABLE
        ex, ey = (n % 2) * 231, gy + 6 + (n // 2) * 74   # the screenshot's place: the box's (7, 9) is not added
        c.put(spr("GFX_spirit_entry_bg_strip", 0), ex, ey)
        pic = spr(f"GFX_idea_{info['picture'] or idea}")
        c.put(pic if available or pic is None else grey(pic), ex + 42, ey + 38, centre=True)
        for j, line in enumerate(wrap(c, info["name"], 15, 120)[:2]):
            c.text(line, ex + 76, ey + 10 - 3 + j * 18, size=15)
        cost = info["cost"]
        text = f"{cost:.0f}"
        x = ex + 80 + 142 - c.d.textlength(text, font=oc.font(14))
        c.text(text, x, ey + 47 - 2, size=14, fill=WHITE if not available else GOLD if a.xp >= cost else RED)
        x -= star.width + 4
        c.put(star, x, ey + 47 + 8 - star.height // 2)
        if not available:
            x -= no.width
            c.put(no, x, ey + 47 + 8 - no.height // 2)

    # the plaque's looks: empty, its window open, and with the glow
    for n, (bg, glow) in enumerate((("GFX_officer_corp_spirit_bg_disabled", False),
                                    ("GFX_officer_corp_spirit_bg_disabled_clicked", False),
                                    ("GFX_officer_corp_spirit_bg_disabled", True))):
        px, py = 85 + n * 165, H + 50
        c.put(spr(bg), px, py, centre=True, scale=0.9)
        if glow:
            c.put(spr("GFX_spirit_glow", 1), px, py - 1, centre=True, scale=0.9)
        c.put(spr("GFX_officer_corp_spirit_icon_strip", frame), px + 2, py - 7, centre=True, scale=0.72)

    path = OUT / f"spirits_{a.slot}.png"
    c.im.save(path)
    if SCREENSHOT.exists() and a.slot == "academy_spirit":
        shot = Image.open(SCREENSHOT).convert("RGBA").crop(SHOT_WINDOW)
        shot = shot.resize((round(shot.width / 1.3), round(shot.height / 1.3)), Image.LANCZOS)
        both = Image.new("RGBA", (W + shot.width + 10, max(c.im.height, shot.height)), (0, 0, 0, 255))
        both.alpha_composite(c.im, (0, 0))
        both.alpha_composite(shot, (W + 10, 0))
        both.save(OUT / "spirits_compare.png")
        print("->", OUT / "spirits_compare.png")
    print("shown:", shown, "->", path)


if __name__ == "__main__":
    main()
