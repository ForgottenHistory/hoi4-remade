"""Prototype of HOI4's "National Focus Completed" popup: focus_finished_popup_window (interface/popupwindow.gui),
titled FOCUS_MESSAGE_UNLOCKED_TITLE.
Checked against an HOI4 screenshot of Remilitarize the Rhineland before porting to UXML / C#.

Layout (500 x 260, positions in gui pixels):
- GFX_tiled_bg (corner tiled, 64 px corners) over the whole window.
- GFX_focus_popup_bg (the dark paper with the laurels, 470 x 137) at (15, 72).
- GFX_diplo_popup_header_bg at (1, 8), the title at (98, 29), 300 wide, centred (hoi_24header: small caps).
- symbol centred at (250, 130): the focus's icon; focus_name at (70, 165), 360 wide, centred, gold (hoi_18mbs).
- GFX_diplo_popup_bottom at (3, 189); details_button (40, 203) and ok_button (340, 203), GFX_button_123x34.
The window can be dragged (moveable = yes) and stays until Ok (or Details, which opens the focus's detail window).

    python Tools/prototypes/focus/render_focus_done.py [focus icon GFX] [focus name]
"""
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
WHITE = (242, 240, 230)
GOLD = (234, 197, 34)
sprites = gui.load_sprites(HOI4)


def spr(name):
    return gui.sprite_frames(HOI4, sprites, name)[0]


def cornered(name, w, h, corner=64):
    """A corneredTileSpriteType: the corners kept, the edges and middle tiled."""
    src = spr(name)
    out = Image.new("RGBA", (w, h))
    sw, sh = src.size
    c = corner
    for y in range(0, h, sh - 2 * c or 1):
        for x in range(0, w, sw - 2 * c or 1):
            out.paste(src.crop((c, c, sw - c, sh - c)), (x, y))
    for x in range(c, w - c, sw - 2 * c):
        out.paste(src.crop((c, 0, sw - c, c)), (x, 0))
        out.paste(src.crop((c, sh - c, sw - c, sh)), (x, h - c))
    for y in range(c, h - c, sh - 2 * c):
        out.paste(src.crop((0, c, c, sh - c)), (0, y))
        out.paste(src.crop((sw - c, c, sw, sh - c)), (w - c, y))
    out.paste(src.crop((0, 0, c, c)), (0, 0))
    out.paste(src.crop((sw - c, 0, sw, c)), (w - c, 0))
    out.paste(src.crop((0, sh - c, c, sh)), (0, h - c))
    out.paste(src.crop((sw - c, sh - c, sw, sh)), (w - c, h - c))
    return out


def small_caps(d, x, y, w, text, size):
    big, small = ImageFont.truetype(str(SANS), size), ImageFont.truetype(str(SANS), int(size * 0.75))
    parts = [(ch.upper(), big if ch.isupper() or not ch.isalpha() else small) for ch in text]
    total = sum(d.textlength(c, font=f) + 2 for c, f in parts)
    cx = x + (w - total) / 2
    for c, f in parts:
        d.text((cx, y + (size - f.size) * 0.9), c, font=f, fill=WHITE)
        cx += d.textlength(c, font=f) + 2


def main():
    icon_name = sys.argv[1] if len(sys.argv) > 1 else "GFX_focus_GER_remilitarize_the_rhineland"
    name = sys.argv[2] if len(sys.argv) > 2 else "Remilitarize the Rhineland"
    img = cornered("GFX_tiled_bg", 500, 260)
    img.alpha_composite(spr("GFX_focus_popup_bg"), (15, 72))
    img.alpha_composite(spr("GFX_diplo_popup_header_bg"), (1, 8))
    d = ImageDraw.Draw(img)
    small_caps(d, 98, 26, 300, "National Focus Completed", 22)
    icon = Image.open(DATA / "gfx" / "interface" / "focus" / "goals" / f"{icon_name}.png").convert("RGBA")
    img.alpha_composite(icon, (250 - icon.width // 2, 130 - icon.height // 2))
    f18 = ImageFont.truetype(str(SANS), 17)
    d.text((250, 168), name, font=f18, fill=GOLD, anchor="mt")
    img.alpha_composite(spr("GFX_diplo_popup_bottom"), (3, 189))
    button = spr("GFX_button_123x34")
    for x, text in ((40, "Details"), (340, "Ok")):
        img.alpha_composite(button, (x, 203))
        d.text((x + 61, 203 + 18), text, font=f18, fill=WHITE, anchor="mm")
    img.save(OUT / "focus_done.png")
    print(OUT / "focus_done.png")


if __name__ == "__main__":
    main()
