"""Prototype of HOI4's industrial concern window: countrypoliticsview.gui's political_ideas_window with its box_grid
(political_selectable_idea_entry_grid), opened by the industrial concern slot of the political screen (Research &
Production, beside the military industrial organisations). Drawn from the gui's positions and HOI4's own sprites
with the converted ideas (common/hoi4_ideas.json5). Check the picture against a HOI4 screenshot before porting.

What it shows, and where the data comes from:
- title: the slot's name (industrial_concern "Industrial Concern"); under it OFFICERS_SELECT_CUSTOM ("Select §H$NAME$§!")
  while the slot is empty, IDEA_WINDOW_SWITCH ("Replace §Y$IDEA$?§!") once one is held.
- no header strip and no filters (the advisor window's): the grid starts under the title like the law rows.
- the grid, at (10, 10) in the list, two columns of 231 x 74: GFX_idea_entry_bg_2 (frame 1 the held one), the idea's
  picture (GFX_idea_<picture or name>) centred at (42, 38), its name at (76, 10) (max 150), its trait's name at
  (76, 28) (wraps: "Energy Supply | Company"), the cost right-aligned in (80, 47, 142 wide): £pol_power and the cost,
  red when the country lacks it, white with the red cross before it when the idea isn't available (Reichswerke before
  its focus). The ones the country can take come first, in common/ideas order, then the rest.
- the tooltip (not drawn): name, modifiers (the idea's and its trait's), research_bonus lines ("Industrial Research
  Speed: +15%"), the trait's equipment bonuses ("Infantry Equipment:" then "Production Cost: -2.50%" indented), the
  available trigger ticked, and the cost.

    python Tools/prototypes/politics/render_concerns.py [--pp 0]

The shown list and which are available are the screenshot's (GER at the start): visible and available are Lua.
"""
import argparse
import sys
from pathlib import Path

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import render_politics as rp  # noqa: E402
from render_politics import HOI4, DATA, OUT, Canvas, gui, load_localisation, json5  # noqa: E402
from render_advisors import fit, wrap, TRAIT_WRAP  # noqa: E402

YELLOW, RED, WHITE = (255, 189, 0), (231, 30, 30), rp.WHITE
SCREENSHOT = Path(r"c:\Users\Albin\Pictures\Screenshots\Screenshot 2026-12-02 130609.png")
SHOT_WINDOW = (15, 15, 650, 770)   # the window in the screenshot, at the UI scale 1.27
SHOWN = [("ig_faben", True), ("krupp", True), ("siemens", True), ("GER_vereinigte_stahlwerke", True),
         ("GER_deutsche_reichsbahn", True), ("GER_philipp_holzmann", True), ("GER_rwe", True),
         ("GER_reichswerke", False)]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pp", type=float, default=0)
    a = ap.parse_args()
    rp.sprites = gui.load_sprites(HOI4)
    spr, nine = rp.spr, rp.nine
    loc = load_localisation(HOI4 / "localisation" / "english")
    ideas = json5(DATA / "common" / "hoi4_ideas.json5")
    # the converter's order (common/ideas): available ones first, the rest after
    order = sorted(SHOWN, key=lambda s: (not s[1], ideas[s[0]]["order"]))

    W, H = 500, 590
    c = Canvas(W, H)
    c.put(nine("GFX_tiled_plain_bg", W, H), 0, 0)
    slot = loc.get("industrial_concern", "Industrial Concern")
    c.text(slot, 0, 4 - 3, size=20, width=W, align="center")
    sub = "Select "
    f = rp.font(16)
    x0 = (W - c.d.textlength(sub + slot, font=f)) / 2
    c.text(sub, x0, 26 - 1, size=16)
    c.text(slot, x0 + c.d.textlength(sub, font=f), 26 - 1, size=16, fill=YELLOW)
    c.put(spr("GFX_closebutton"), W - 50, 5)

    gy = 50 - 8
    c.put(nine("GFX_tiled_window2_1b_border", W, H - gy - 4), 0, gy)
    bg = gui.sprite_frames(HOI4, rp.sprites, "GFX_idea_entry_bg_2")
    pp, no = spr("GFX_pol_power"), spr("GFX_trigger_no")
    for i, (idea, available) in enumerate(order):
        info = ideas[idea]
        ex, ey = 10 + (i % 2) * 231, gy + 4 + 10 + (i // 2) * 74
        c.put(bg[0], ex, ey)
        c.put(spr(f"GFX_idea_{info['picture'] or idea}"), ex + 42, ey + 38, centre=True)
        name = info["name"].replace("[GetReichsWerkeName]", "Reichswerke")
        c.text(fit(c, name, 16, 150), ex + 76, ey + 10 - 4, size=16)
        trait = (info.get("traits") or [""])[0]
        for j, line in enumerate(wrap(c, trait, 14, TRAIT_WRAP)[:2]):
            c.text(line, ex + 76, ey + 28 - 4 + j * 16, size=14)
        cost = info.get("cost", 150)
        text = f"{cost:.0f}"
        x = ex + 80 + 142 - c.d.textlength(text, font=rp.font(14))
        c.text(text, x, ey + 47 - 2, size=14, fill=RED if available and a.pp < cost else WHITE)
        x -= pp.width + 2
        c.put(pp, x, ey + 47 + 6 - pp.height // 2)
        if not available:
            x -= no.width
            c.put(no, x, ey + 47 + 6 - no.height // 2)

    path = OUT / "concerns_GER.png"
    c.im.save(path)
    if SCREENSHOT.exists():
        shot = Image.open(SCREENSHOT).convert("RGBA").crop(SHOT_WINDOW)
        shot = shot.resize((round(shot.width / 1.27), round(shot.height / 1.27)), Image.LANCZOS)
        both = Image.new("RGBA", (W + shot.width + 10, max(H, shot.height)), (0, 0, 0, 255))
        both.alpha_composite(c.im, (0, 0))
        both.alpha_composite(shot, (W + 10, 0))
        both.save(OUT / "concerns_compare.png")
        print("->", OUT / "concerns_compare.png")
    print("order:", [i for i, _ in order], "->", path)


if __name__ == "__main__":
    main()
