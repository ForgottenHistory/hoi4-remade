"""HOI4's bitmap fonts (BMFont text .fnt + a .dds page): glyph layout and drawing. The glyphs carry their drop
shadow, so text is the glyphs copied as they are."""
import os
import re

import numpy as np
from PIL import Image

HOI4 = r"C:/Program Files (x86)/Steam/steamapps/common/Hearts of Iron IV"


class BMFont:
    def __init__(self, name="hoi_20bs"):
        path = os.path.join(HOI4, "gfx", "fonts", name)
        self.chars, self.kern = {}, {}
        with open(path + ".fnt", encoding="utf-8-sig") as f:
            for line in f:
                kv = dict(re.findall(r"(\w+)=(-?\d+)", line))
                if line.startswith("common"):
                    self.line_height, self.base = int(kv["lineHeight"]), int(kv["base"])
                elif line.startswith("char "):
                    self.chars[int(kv["id"])] = {k: int(kv[k]) for k in
                                                ("x", "y", "width", "height", "xoffset", "yoffset", "xadvance")}
                elif line.startswith("kerning "):
                    self.kern[(int(kv["first"]), int(kv["second"]))] = int(kv["amount"])
        self.page = Image.open(path + ".dds").convert("RGBA")

    def layout(self, text):
        """[(glyph, x, y)] pen positions in font pixels (y down from the line's top), and the advance width."""
        out, x, prev = [], 0, None
        for ch in text:
            c = self.chars.get(ord(ch)) or self.chars.get(ord("?"))
            if prev is not None:
                x += self.kern.get((prev, ord(ch)), 0)
            out.append((c, x + c["xoffset"], c["yoffset"]))
            x += c["xadvance"]
            prev = ord(ch)
        return out, x

    def render(self, text):
        """The text as an RGBA image at font size, its origin (pen start, line top) at (pad, pad)."""
        glyphs, width = self.layout(text)
        pad = 4
        im = Image.new("RGBA", (width + 2 * pad + 8, self.line_height + 2 * pad), (0, 0, 0, 0))
        for c, x, y in glyphs:
            if c["width"] == 0:
                continue
            g = self.page.crop((c["x"], c["y"], c["x"] + c["width"], c["y"] + c["height"]))
            im.alpha_composite(g, (x + pad, y + pad))
        return im, pad
