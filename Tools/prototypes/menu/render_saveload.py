"""The in-game Save Game window (interface/ingamemenu.gui ingamemenu_save, savegame_item) from HOI4's sprites, to
check the layout against an HOI4 screenshot before writing the UXML. Writes saveload_preview.png.

    python Tools/prototypes/menu/render_saveload.py [--hoi4 PATH]
"""
import argparse, sys
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
import hoi4_gui as gui

ap = argparse.ArgumentParser()
ap.add_argument("--hoi4", default=r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
a = ap.parse_args()
H = Path(a.hoi4)
sp = gui.load_sprites(H)
fr = lambda n, i=0: gui.sprite_frames(H, sp, n)[i].convert("RGBA")

def tiled(name, w, h, border):
    """corneredTileSprite: 9-slice with fixed corners, stretched middle (close enough for a preview)."""
    t = fr(name); b = border; W, Hh = t.size
    out = Image.new("RGBA", (w, h))
    for (sx0, sx1, dx0, dx1) in ((0, b, 0, b), (b, W - b, b, w - b), (W - b, W, w - b, w)):
        for (sy0, sy1, dy0, dy1) in ((0, b, 0, b), (b, Hh - b, b, h - b), (Hh - b, Hh, h - b, h)):
            if dx1 > dx0 and dy1 > dy0:
                out.paste(t.crop((sx0, sy0, sx1, sy1)).resize((dx1 - dx0, dy1 - dy0)), (dx0, dy0))
    return out

img = Image.new("RGBA", (520, 560), (40, 50, 45, 255))
d = ImageDraw.Draw(img)
try: font = ImageFont.truetype("arialbd.ttf", 15)
except OSError: font = ImageFont.load_default()

# the window has no background of its own: its top and bottom sprites frame the list
img.alpha_composite(fr("GFX_load_save_top_screen"), (76, 60))
games = tiled("GFX_no_frame_special_bg", 350, 320, 64)
img.alpha_composite(games, (75, 126))
img.alpha_composite(fr("GFX_load_save_bottom_screen"), (76, 446))
img.alpha_composite(fr("GFX_save_load_file_btn", 2), (105, 84)); d.text((115 + 50, 91 + 8), "Local", fill="white", font=font, anchor="mm")
img.alpha_composite(fr("GFX_save_load_file_btn", 0), (262, 84)); d.text((269 + 50, 91 + 8), "Cloud", fill="white", font=font, anchor="mm")
flag = Path(__file__).resolve().parents[3] / "Hoi4Data/gfx/interface/stateview/flags/GER.png"
for i, (name, date) in enumerate([("autosave", "2:00, 1 July, 1936"), ("ITA_1936_05_27_02", "2:00, 27 May, 1936"),
                                  ("GER_1939_10_05_03", "3:00, 5 October, 1939")]):
    x, y = 75 + 13, 126 + 24 + i * 55
    img.alpha_composite(fr("GFX_load_save_entry2"), (x, y))
    if flag.exists(): img.alpha_composite(Image.open(flag).convert("RGBA"), (x + 6, y + 14))
    img.alpha_composite(fr("GFX_small_flag_frame_thin2"), (x + 1, y + 9))
    d.text((x + 55, y + 5), name, fill="white", font=font)
    d.text((x + 52, y + 24), date, fill="white", font=font)
    img.alpha_composite(fr("GFX_NV_btn_delete"), (x + 279, y + 22))
d.text((93 + 150, 450 + 9), "Saved game filename:", fill="white", font=font, anchor="mm")
d.rectangle((115, 465, 115 + 260, 465 + 42), outline=(90, 90, 90))
img.alpha_composite(fr("GFX_button_148x34"), (100, 503)); d.text((100 + 74, 503 + 18), "Back", fill="white", font=font, anchor="mm")
img.alpha_composite(fr("GFX_button_148x34"), (245, 503)); d.text((245 + 74, 503 + 18), "Save", fill="white", font=font, anchor="mm")
out = Path(__file__).with_name("saveload_preview.png")
img.save(out)
print(out)
