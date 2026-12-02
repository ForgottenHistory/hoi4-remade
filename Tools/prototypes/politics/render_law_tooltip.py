"""Prototype of HOI4's tooltip as the law window shows it (War Economy, checked against an HOI4 screenshot), drawn with
what the converter writes for Hoi4Tooltips (convert_tooltip_gfx): the box (tiles_dialog, 9-sliced) and text icons
(£trigger_no£, £pol_power) at their own size in the line. The text is drawn here in HOI4's own bitmap font
(hoi_16tooltip3 from the HOI4 install, Century Gothic bold 16) to measure HOI4's layout; the game keeps its UI font
(Oswald), as Unity's text system can't draw bitmap fonts.

Markup is HOI4's: §Y...§! colours, £icon£ (or £icon followed by a space), \\n lines. Leading spaces indent.

    python Tools/prototypes/politics/render_law_tooltip.py
"""
import re
import sys
from pathlib import Path

from PIL import Image, ImageChops

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
DATA = ROOT / "Hoi4Data"
HOI4_FONTS = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV") / "gfx" / "fonts"
OUT = Path(__file__).resolve().parent
# HOI4's own colour codes (interface/core.gfx textcolors)
COLOURS = {"Y": (255, 189, 0), "H": (255, 189, 0), "G": (0, 159, 3), "R": (255, 50, 50), "W": (255, 255, 255),
           "g": (176, 176, 176), "O": (255, 112, 25), "C": (35, 206, 255), "T": (255, 255, 255)}
WHITE = (255, 255, 255)
PAD_X, PAD_Y, MAX_W = 10, 8, 334  # HOI4 wraps between 332 and 336 (measured)

WAR_ECONOMY = """§YWar Economy§!
Expected number of factories put on Consumer Goods: §Y20.0%§!
§YMilitary Factory§! construction speed: §G+20.00%§!
Civilian to Military Factory conversion cost: §G-20.00%§!
Military to Civilian Factory conversion cost: §G-20.00%§!
Factory Energy Consumption: §R+25.00%§!


£trigger_no£More than §Y50%§! War Support
£trigger_yes£One of the following must be true:
   Current ruling party is §HFascist§!.
   Current ruling party is §HCommunist§!.
   If §Yneither§! of the above is true
   All of the following must be true:
      At war
      Any enemy country:
         Has more than §Y40%§! of the German Reich's total number of factories.
Cost (£pol_power ): §R150§!"""


class BMFont:
    def __init__(self, fnt):
        self.chars = {}
        text = fnt.read_text(encoding="utf-8")
        common = re.search(r"common lineHeight=(\d+) base=(\d+)", text)
        self.line, self.base = int(common.group(1)), int(common.group(2))
        import hoi4_gui
        self.atlas = hoi4_gui.load_image(HOI4_FONTS.parents[1], "gfx/fonts/" + fnt.stem + ".dds").convert("RGBA")
        for m in re.finditer(r"char id=(\d+)\s+x=(\d+)\s+y=(\d+)\s+width=(\d+)\s+height=(\d+)\s+xoffset=(-?\d+)\s+"
                             r"yoffset=(-?\d+)\s+xadvance=(\d+)", text):
            i, x, y, w, h, xo, yo, adv = map(int, m.groups())
            self.chars[i] = (self.atlas.crop((x, y, x + w, y + h)), xo, yo, adv)

    def width(self, s):
        return sum(self.chars.get(ord(c), self.chars[32])[3] for c in s)

    def draw(self, im, s, x, y, colour):
        for c in s:
            glyph, xo, yo, adv = self.chars.get(ord(c), self.chars[32])
            if glyph.width and glyph.height:
                tint = Image.new("RGBA", glyph.size, colour + (255,))
                im.alpha_composite(ImageChops.multiply(glyph, tint), (x + xo, y + yo))
            x += adv
        return x


def nine(path, w, h, b):
    src = Image.open(path).convert("RGBA")
    out = Image.new("RGBA", (w, h))
    xs = [(0, b, 0, b), (b, src.width - b, b, w - b), (src.width - b, src.width, w - b, w)]
    ys = [(0, b, 0, b), (b, src.height - b, b, h - b), (src.height - b, src.height, h - b, h)]
    for sx0, sx1, dx0, dx1 in xs:
        for sy0, sy1, dy0, dy1 in ys:
            if dx1 > dx0 and dy1 > dy0:
                out.paste(src.crop((sx0, sy0, sx1, sy1)).resize((dx1 - dx0, dy1 - dy0)), (dx0, dy0))
    return out


def runs(line):
    """[(kind, value, colour)]: text pieces and icons, colours from the § codes."""
    out, stack = [], [WHITE]
    for tok in re.split(r"(§.|£\w+£?\s?)", line):
        if not tok:
            continue
        if tok.startswith("§"):
            if tok[1] == "!":
                if len(stack) > 1:
                    stack.pop()
            else:
                stack.append(COLOURS.get(tok[1], WHITE))
        elif tok.startswith("£"):
            out.append(("icon", tok.strip().strip("£"), None))
        else:
            out.append(("text", tok, stack[-1]))
    return out


def wrap(font, line):
    """Lines of runs no wider than MAX_W: a text run breaks at spaces; continuation lines keep the indent."""
    items = runs(line)
    indent = len(line) - len(line.lstrip(" "))
    lines, cur, w = [], [], 0
    for kind, v, col in items:
        if kind == "icon":
            iw = Image.open(DATA / "gfx" / "texticons" / f"{v}.png").width
            cur.append((kind, v, col))
            w += iw
            continue
        for word in re.split(r"(?<= )", v):
            ww = font.width(word)
            if w + ww > MAX_W and w > 0 and word.strip():
                lines.append(cur)
                cur, w = [("text", " " * indent, WHITE)], font.width(" " * indent)
            cur.append(("text", word, col))
            w += ww
    lines.append(cur)
    return lines


def main():
    font = BMFont(HOI4_FONTS / "hoi_16tooltip3.fnt")
    lines = []
    for raw in WAR_ECONOMY.split("\n"):
        lines += wrap(font, raw)
    lh = font.line
    width = max(sum(font.width(v) if k == "text" else Image.open(DATA / "gfx" / "texticons" / f"{v}.png").width
                    for k, v, _ in ln) for ln in lines)
    W, H = width + PAD_X * 2, len(lines) * lh + PAD_Y * 2
    im = nine(DATA / "gfx" / "interface" / "tooltip" / "box.png", W, H, 8)
    y = PAD_Y
    for ln in lines:
        x = PAD_X
        for kind, v, col in ln:
            if kind == "icon":
                ic = Image.open(DATA / "gfx" / "texticons" / f"{v}.png").convert("RGBA")
                im.alpha_composite(ic, (x, y + font.base - ic.height + 3))
                x += ic.width
            else:
                x = font.draw(im, v, x, y, col)
        y += lh
    im.save(OUT / "law_tooltip_war_economy.png")
    ref = Image.open(OUT / "hoi4_tooltip_ref.png")
    ref = ref.resize((round(ref.width / 1.27), round(ref.height / 1.27)), Image.LANCZOS)
    both = Image.new("RGBA", (ref.width + im.width + 20, max(ref.height, im.height)), (40, 60, 80, 255))
    both.paste(ref, (0, 0))
    both.alpha_composite(im, (ref.width + 20, 0))
    both.save(OUT / "law_tooltip_compare.png")
    print(f"{W} x {H} -> {OUT / 'law_tooltip_compare.png'}")


if __name__ == "__main__":
    sys.exit(main())
