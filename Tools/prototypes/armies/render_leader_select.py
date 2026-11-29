"""Prototype of HOI4's commander picker (armyleaderwindow and armyleaderentry in interface/unitleaderwindow.gui),
opened by the army header's "Click to assign". Checked against HOI4 screenshots of Germany's Army 1 (generals;
Weichs assigned) and Army Group 1 (field marshals; the generals greyed out, promotable).

Window (550 x 590, GFX_leader_selection_bg):
- header_text "Select Commander for <Army 1 in yellow>" at (20, 9) (hoi_20bs); "Show active" right-aligned in
  (325, 10, 140 wide) and its checkbox GFX_generic_checkbox at (470, 5); the close button at (512, 4).
- The sort row at y 39: skill (16), advisor (42), Name (95, 83 x 29), the search box (201, 44), attack, defense,
  planning, logistics (323, 349, 375, 401), Capacity (440, 83 x 29).
- The list from (13, 74): one 510 x 98 entry per commander.
- Bottom: Show Field Officers (15, 559, GFX_button_261x34, disabled here) and Unassign (300, 558, GFX_button_221x34).

Entry (510 x 98): GFX_leader_selection_entry_bg; _active_ for the one leading this army, _unavailable_ for one
that cannot lead it (a general for an army group), _unavailable_active_ both.
- The skill at (1, 19), 50 wide (hoi_30header); under it the advisor role (GFX_empty_paper at (3, 45) with the
  GFX_idea_traits_strip frame of its slot centred at (28, 70)) or, without one, the Officer Corps button
  GFX_give_role_leader_strip at (13, 65).
- The portrait at (56, 5) at 0.42 under the clip (55, 0).
- The rank (128, 12) and name (128, 30) in typewriter; the trait icons from (126, 60), 24 apart.
- The stats: icons at (310, 11), (337, 10), (364, 11), (390, 11), values at x 308 / 335 / 362 / 388, y 29.
- The capacity (424, 17, 85 wide): a general's 24 divisions, a field marshal's 5 armies.
- Details (318, 56) and Promote (414, 56, generals only), GFX_leader_selection_button.

    python Tools/prototypes/armies/render_leader_select.py
"""
import json
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageEnhance, ImageFont

ROOT = Path(__file__).resolve().parents[3]
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
LS = DATA / "gfx" / "interface" / "leaderselect"
ARM = DATA / "gfx" / "interface" / "armies"
SANS = DATA / "gfx" / "fonts" / "Oswald.ttf"
TYPE = DATA / "gfx" / "fonts" / "SpecialElite-Regular.ttf"
WHITE, INK, YELLOW, GREY = (235, 235, 225), (40, 32, 22), (255, 205, 60), (150, 150, 145)
ADVISOR = {"theorist": 13, "political_advisor": 12, "army_chief": 4, "navy_chief": 2, "air_chief": 0}
LEDGER = {"army": 4, "navy": 2, "air": 0}


def img(path):
    return Image.open(path).convert("RGBA")


def font(size, typewriter=False):
    return ImageFont.truetype(str(TYPE if typewriter else SANS), size)


def scaled(im, k):
    return im.resize((round(im.width * k), round(im.height * k)), Image.LANCZOS)


def grey(im):
    """The unavailable entries' portraits and icons: greyscale."""
    a = im.getchannel("A")
    g = im.convert("L").convert("RGBA")
    g.putalpha(a)
    return g


def advisor_frame(advisor):
    if not advisor:
        return None
    slot = advisor["slot"]
    if slot == "high_command":
        return LEDGER.get(advisor.get("ledger"), 4)
    return ADVISOR.get(slot)


def button(text, sprite, size=16):
    b = img(sprite)
    d = ImageDraw.Draw(b)
    d.text((b.width / 2, b.height / 2), text, font=font(size), fill=WHITE, anchor="mm")
    return b


def entry(c, active, unavailable, capacity):
    kind = "entry" + ("_unavailable" if unavailable else "") + ("_active" if active else "")
    e = img(LS / f"{kind}_0.png")
    d = ImageDraw.Draw(e)
    ink = (70, 70, 68) if unavailable else INK
    # skill and the advisor role or the officer corps button under it
    d.text((26, 30), str(c["skill"]), font=font(30), fill=(230, 220, 205) if not unavailable else (225, 225, 225), anchor="mm")
    frame = advisor_frame(c.get("advisor"))
    if frame is not None:
        e.alpha_composite(img(LS / "paper_0.png"), (3, 45))
        icon = img(LS / f"advisor_{frame}.png")
        e.alpha_composite(icon, (28 - icon.width // 2, 70 - icon.height // 2))
    else:
        e.alpha_composite(img(LS / "officer_corps_0.png"), (13, 65))
    # portrait under its clip
    p = DATA / "gfx" / "leaders" / "army" / (f"{c['id']}.png" if c.get("portrait") else "unknown.png")
    portrait = scaled(img(p), 0.42)
    e.alpha_composite(grey(portrait) if unavailable else portrait, (56, 5))
    e.alpha_composite(img(LS / "clip_0.png"), (55, 0))
    rank = "Field Marshal" if c["rank"] == "field_marshal" else "General"
    d.text((128, 12), rank, font=font(15, True), fill=ink)
    d.text((128, 30), c["name"], font=font(15, True), fill=ink)
    x = 126
    for t in c["traits"]:
        f = DATA / "gfx" / "interface" / "traits" / f"{t}.png"
        if f.exists():
            icon = img(f)
            e.alpha_composite(grey(icon) if unavailable else icon, (x, 60))
            x += 24
    for (ix, iy, tx), stat, key in (((310, 11, 308), "attack", "attack"), ((337, 10, 335), "defense", "defense"),
                                    ((364, 11, 362), "planning", "planning"), ((390, 11, 388), "logistics", "logistics")):
        icon = img(ARM / f"stat_{stat}.png")
        e.alpha_composite(grey(icon) if unavailable else icon, (ix, iy))
        d.text((tx + 15, 29 + 8), str(c[key]), font=font(14), fill=ink, anchor="mm")
    if capacity:
        d.text((424 + 42, 17 + 10), capacity, font=font(17), fill=WHITE, anchor="mm")
    e.alpha_composite(button("Details", LS / "button_0.png"), (318, 56))
    if c["rank"] != "field_marshal":
        e.alpha_composite(button("Promote", LS / "button_0.png"), (414, 56))
    return e


def window(title, unit, commanders, assigned, group):
    w = img(LS / "window_0.png").crop((0, 0, 550, 590))
    d = ImageDraw.Draw(w)
    d.text((20, 9), title, font=font(19), fill=WHITE)
    tw = d.textlength(title, font=font(19))
    d.text((20 + tw + 6, 9), unit, font=font(19), fill=YELLOW)
    d.text((465, 10), "Show active", font=font(17), fill=WHITE, anchor="ra")
    w.alpha_composite(img(LS / "checkbox_1.png"), (470, 5))
    w.alpha_composite(img(LS / "close_0.png"), (512, 4))
    w.alpha_composite(img(LS / "sort_skill_0.png"), (16, 39))
    w.alpha_composite(img(LS / "sort_advisor_0.png"), (42, 39))
    w.alpha_composite(button("Name", LS / "sort_text_0.png", 15), (95, 39))
    d.text((205, 54), "Search", font=font(17), fill=WHITE, anchor="lm")
    for x, s in ((323, "attack"), (349, "defense"), (375, "planning"), (401, "logistics")):
        w.alpha_composite(img(LS / f"sort_{s}_0.png"), (x, 39))
    w.alpha_composite(button("Capacity", LS / "sort_text_0.png", 15), (440, 39))
    # active first, then field marshals, then by skill
    order = sorted(commanders, key=lambda c: (c["id"] != assigned, c["rank"] != "field_marshal", -c["skill"]))
    list_area = Image.new("RGBA", (550, 545 - 74), (0, 0, 0, 0))
    y = 0
    for c in order:
        unavailable = group and c["rank"] != "field_marshal"
        capacity = ("5" if c["rank"] == "field_marshal" else "") if group else "24"
        list_area.alpha_composite(entry(c, c["id"] == assigned, unavailable, capacity), (13, y))
        y += 98
        if y > list_area.height:
            break
    w.alpha_composite(list_area, (0, 74))
    off = ImageEnhance.Brightness(button("Show Field Officers", LS / "field_officers_0.png", 17)).enhance(0.6)
    w.alpha_composite(off, (15, 559))
    w.alpha_composite(button("Unassign", LS / "unassign_0.png", 17), (300, 558))
    return w


def main():
    text = (DATA / "common" / "hoi4_commanders.json5").read_text(encoding="utf-8")
    ger = json.loads(text[text.index("{"):])["GER"]
    by = {c["id"]: c for c in ger}
    weichs = next(c["id"] for c in ger if "Weichs" in c["name"])
    blomberg = next(c["id"] for c in ger if "Blomberg" in c["name"])
    a = window("Select Commander for", "Army 1", ger, weichs, False)
    b = window("Select Commander for", "Army Group 1", ger, blomberg, True)
    out = Image.new("RGBA", (1120, 590), (30, 34, 40, 255))
    out.alpha_composite(a, (0, 0))
    out.alpha_composite(b, (570, 0))
    out.save(OUT / "leader_select.png")
    print("wrote", OUT / "leader_select.png", len(by), "commanders")


if __name__ == "__main__":
    sys.exit(main())
