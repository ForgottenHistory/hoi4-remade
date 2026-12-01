"""Prototype of HOI4's army bar with army groups (interface/leadergroups.gui), checked against HOI4 screenshots of
Germany's (field marshal Blomberg, 2/5 armies) and, 2026-12-01, of an army group with no field marshal: its count
is the armies alone ("2"); the boxes above its card and its armies' are tinted in the group's colour and join into
one block; every card has the empty stop / play box (GFX_execute_stop_small_bg) above it; the group card shows the
collapse arrow (GFX_LG_expand_group_btn) where the disband cross is.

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


def bg(img, name, colour, x, y, width):
    """A box above a card: the half transparent grey sprite tinted (the group's colour in a group, as HOI4's
    screenshot of an unassigned group: one teal block behind the marshal and his armies), stretched to the card's
    slot so a group's boxes join without gaps."""
    sp = spr(name, 1)
    sp = sp.resize((width, sp.height))
    r, g, b, a = sp.split()
    lum = Image.merge("RGB", (r, g, b)).convert("L")
    tint = Image.merge("RGB", [lum.point(lambda v, c=c: v * c // 255) for c in colour])
    tint.putalpha(a)
    img.alpha_composite(tint, (x, y))


def army(img, d, x, y, colour, count, selected, last, group=None, slot=84):
    if group:
        bg(img, "GFX_LG_army_end_bg" if last else "GFX_LG_army_mid_bg", group, x, y - 46, slot)
    else:
        img.alpha_composite(spr("GFX_LG_army_end_bg" if last else "GFX_LG_army_mid_bg", 1), (x + 1, y - 46))
    img.alpha_composite(spr("GFX_execute_stop_small_bg"), (x + 4, y - 34))  # small_button_bg: always there
    img.alpha_composite(portrait(DATA / "gfx/leaders/army/unknown.png", 0.39), (x + 8, y - 5))
    img.alpha_composite(spr("GFX_LG_group_frame", 1 if selected else 0), (x - 1, y - 12))
    img.alpha_composite(tinted(spr("GFX_group_marker2"), colour), (x + 2, y + 24))
    img.alpha_composite(spr("GFX_LG_disband_group_btn"), (x + 62, y - 7))
    text(d, x, y + 75, 80, str(count))


GROUP = (0, 150, 120)
YELLOW = (150, 110, 0)


def main():
    img = Image.new("RGBA", (300, 260), (58, 66, 52, 255))
    d = ImageDraw.Draw(img)
    y = 120
    # the army group, no field marshal assigned (HOI4 screenshot 2026-12-01): its count is the armies alone ("2";
    # "armies/cap" only with a marshal, whose skill sets the cap); the collapse arrow (GFX_LG_expand_group_btn,
    # frame 1 while open) where the disband cross is (that shows on hover)
    x = 20
    bg(img, "GFX_LG_army_group_bg", GROUP, x - 1, y - 46, 90)
    img.alpha_composite(spr("GFX_execute_stop_small_bg"), (x + 8, y - 44))
    img.alpha_composite(portrait(DATA / "gfx/leaders/army/unknown.png", 0.45), (x + 8, y - 15))
    img.alpha_composite(spr("GFX_LG_army_group_frame", 0), (x - 1, y - 21))
    img.alpha_composite(tinted(spr("GFX_group_marker4"), GROUP), (x + 0, y + 18))
    img.alpha_composite(spr("GFX_LG_expand_group_btn", 1), (x + 73, y - 15))
    text(d, x + 4, y + 75, 80, "2")
    # its armies follow at the card pitch (a group card 90, an army 84)
    army(img, d, x + 90, y, RED, 11, False, False, GROUP)
    army(img, d, x + 90 + 84, y, YELLOW, 6, False, True, GROUP)
    img.save(OUT / "army_bar.png")
    print(OUT / "army_bar.png")


if __name__ == "__main__":
    main()
