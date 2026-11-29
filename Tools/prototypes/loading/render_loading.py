"""Prototype of HOI4's loading screen (load_screen in interface/load_screen.gui), drawn from the gui's positions and
HOI4's textures, checked against a HOI4 screenshot before porting to UXML / C#.

Layout (screen pixels, the gui is not scaled):
- the picture gfx/loadingscreens/load_N.dds (1920 x 1440, 4:3) covers the screen (cropped top and bottom on 16:9);
  HOI4 changes it now and then while loading.
- status, centred at the top: Loadingscreen_loadingstatus.dds (1400 x 92) at x = -700 from the centre, y = 0; the
  phase text (loadscreen_header) centred 800 wide at y = 13; the progress bar (GFX_loadingstatus_progress, 934 x 35:
  LoadingScreen_Progress_2 the fill, _1 the empty bar) at x = -468, y = 62.
- tip, centred at the bottom: Loadingscreen_loadingtip.dds (1400 x 148) at x = -700, y = -147 from the bottom; a
  random LOADING_TIP_N quote (loadscreen_tip) centred in the texture's dark inside (x 250-1150, y 46-136), the font
  shrunk until the wrapped quote fits.
- No Paradox or Clausewitz logos.

    python Tools/prototypes/loading/render_loading.py [--picture 3] [--tip 12] [--progress 0.4] [--size 2560x1440]
"""
import argparse
import random
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
from hoi4_convert import load_localisation  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
FONT = ROOT / "Hoi4Data" / "gfx" / "fonts" / "Oswald.ttf"
OUT = Path(__file__).resolve().parent


def cover(img, w, h):
    s = max(w / img.width, h / img.height)
    img = img.resize((round(img.width * s), round(img.height * s)), Image.LANCZOS)
    x, y = (img.width - w) // 2, (img.height - h) // 2
    return img.crop((x, y, x + w, y + h))


def centred(draw, text, font, cx, y, width, fill, spacing=4):
    # wrap to width, centre each line
    lines = []
    for para in text.split("\n"):
        line = ""
        for word in para.split():
            t = (line + " " + word).strip()
            if draw.textlength(t, font=font) > width and line:
                lines.append(line)
                line = word
            else:
                line = t
        lines.append(line)
    h = font.size + spacing
    for i, l in enumerate(lines):
        draw.text((cx - draw.textlength(l, font=font) / 2, y + i * h), l, font=font, fill=fill)
    return len(lines) * h


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--picture", type=int)
    ap.add_argument("--tip", type=int)
    ap.add_argument("--progress", type=float, default=0.05)
    ap.add_argument("--status", default="Loading decisions")
    ap.add_argument("--size", default="2560x1440")
    a = ap.parse_args()
    w, h = map(int, a.size.split("x"))
    n = a.picture or random.randint(1, 9)
    pic = cover(gui.load_image(HOI4, f"gfx/loadingscreens/load_{n}.dds"), w, h).convert("RGBA")
    cx = w // 2

    status = gui.load_image(HOI4, "gfx/interface/Loadingscreen_loadingstatus.dds")
    pic.alpha_composite(status, (cx - 700, 0))
    empty = gui.load_image(HOI4, "gfx/interface/LoadingScreen_Progress_1.dds").crop((0, 0, 934, 35))
    fill = gui.load_image(HOI4, "gfx/interface/LoadingScreen_Progress_2.dds").crop((0, 0, 934, 35))
    pic.alpha_composite(empty, (cx - 468, 62))
    fw = round(934 * max(0.0, min(1.0, a.progress)))
    if fw > 0:
        pic.alpha_composite(fill.crop((0, 0, fw, 35)), (cx - 468, 62))

    tipbg = gui.load_image(HOI4, "gfx/interface/Loadingscreen_loadingtip.dds")
    pic.alpha_composite(tipbg, (cx - 700, h - 147))

    d = ImageDraw.Draw(pic)
    header = ImageFont.truetype(str(FONT), 22)
    centred(d, a.status.upper(), header, cx, 18, 800, (235, 235, 230))
    loc = load_localisation(HOI4 / "localisation" / "english")
    tips = sorted((k for k in loc if k.startswith("LOADING_TIP_")), key=lambda k: int(k.rsplit("_", 1)[1]))
    tip = loc[tips[a.tip if a.tip is not None else random.randrange(len(tips))]].replace("\\n", "\n")
    # the texture's dark inside is y 46-136 (90 high), x 250-1150: the font shrinks until the wrapped quote fits
    probe = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    for size in range(21, 11, -1):
        font = ImageFont.truetype(str(FONT), size)
        th = centred(probe, tip, font, 0, 0, 880, (0, 0, 0))
        if th <= 90:
            break
    centred(d, tip, font, cx, h - 147 + 46 + (90 - th) // 2, 880, (235, 235, 230))

    out = OUT / "loading_preview.png"
    pic.convert("RGB").save(out)
    print(f"picture {n}, {len(tips)} tips -> {out}")


if __name__ == "__main__":
    main()
