"""Prototype of HOI4's army bar with army groups (interface/leadergroups.gui), checked against HOI4 screenshots of
Germany's: the add-army-group card, an army group (field marshal Blomberg, 2/5 armies), its two armies (one
selected) and the add-army card.

Positions are the gui's, relative to each portrait window's origin:
- army (leader_groups_portrait_window, 68 x 97): background (army_mid_bg / army_end_bg, 2 frames: plain, in a
  group) at (1, -46); portrait (GFX_leader_unknown at 0.39) at (8, -5); frame GFX_LG_group_frame (84 x 117, frames
  0 / 1: plain / selected) at (-1, -12); group_marker (GFX_group_marker2, the army's colour) at (2, 24); the
  division count at (0, 75), 80 wide; the disband cross at (62, -7).
- army group (army_group_portrait_window): background army_group_bg at (-1, -46) of the group's first army slot;
  portrait (field marshal at 0.45) at (8, -15); frame GFX_LG_army_group_frame (90 x 126, 0 / 1: plain / selected)
  at (-1, -21); the count "armies/5" at (4, 75); the disband cross at (68, -15).
- the add-army-group card: GFX_group_add_marshal_bg (70 x 96) with GFX_LG_select_group_marshal_btn over it.
The army's colour shows through the frame's side gap: the selected frame's gold top and orange bottom with the
colour between (the second army in the screenshot).

    python Tools/prototypes/armies/render_army_bar.py
"""
import json
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
SANS = DATA / "gfx" / "fonts" / "Oswald.ttf"
WHITE = (235, 235, 225)
sprites = gui.load_sprites(HOI4)
RED, TEAL = (150, 20, 24), (0, 128, 112)


def spr(name, frame=0):
    f = gui.sprite_frames(HOI4, sprites, name)
    return f[min(frame, len(f) - 1)]


def tinted(img, colour):
    out = Image.new("RGBA", img.size, colour + (255,))
    out.putalpha(img.getchannel("A"))
    return out


def portrait(path, scale):
    im = Image.open(path).convert("RGBA")
    return im.resize((round(im.width * scale), round(im.height * scale)), Image.LANCZOS)


def text(d, x, y, w, s, size=17):
    f = ImageFont.truetype(str(SANS), size)
    d.text((x + w / 2, y + 11), s, font=f, fill=WHITE, anchor="mm")


def army(img, d, x, y, colour, count, selected, last):
    img.alpha_composite(spr("GFX_LG_army_end_bg" if last else "GFX_LG_army_mid_bg", 1), (x + 1, y - 46))
    img.alpha_composite(portrait(DATA / "gfx/leaders/army/unknown.png", 0.39), (x + 8, y - 5))
    img.alpha_composite(spr("GFX_LG_group_frame", 1 if selected else 0), (x - 1, y - 12))
    img.alpha_composite(tinted(spr("GFX_group_marker2"), colour), (x + 2, y + 24))
    img.alpha_composite(spr("GFX_LG_disband_group_btn"), (x + 62, y - 7))
    text(d, x, y + 75, 80, str(count))


def main():
    img = Image.new("RGBA", (620, 230), (58, 66, 52, 255))
    d = ImageDraw.Draw(img)
    y = 120
    # the add-army-group card
    img.alpha_composite(spr("GFX_group_add_marshal_bg"), (20, y - 15))
    img.alpha_composite(spr("GFX_LG_select_group_marshal_btn"), (20, y - 15))
    # the army group: Blomberg
    x = 110
    img.alpha_composite(spr("GFX_LG_army_group_bg", 1), (x - 1, y - 46))
    img.alpha_composite(portrait(DATA / "gfx/leaders/army/GER_werner_von_blomberg.png", 0.45), (x + 8, y - 15))
    img.alpha_composite(spr("GFX_LG_army_group_frame", 0), (x - 1, y - 21))
    img.alpha_composite(spr("GFX_LG_disband_group_btn"), (x + 68, y - 15))
    text(d, x + 4, y + 75, 80, "2/5")
    army(img, d, 200, y, RED, 4, False, False)
    army(img, d, 290, y, TEAL, 6, True, True)
    # the add-army card
    img.alpha_composite(spr("GFX_group_add_leader_bg"), (390, y - 6))
    img.alpha_composite(spr("GFX_LG_select_group_btn"), (390, y - 6))
    img.save(OUT / "army_bar.png")
    print(OUT / "army_bar.png")


if __name__ == "__main__":
    main()
