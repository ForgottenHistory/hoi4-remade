"""Every probe crop of a victory point between two camera heights, side by side with the height under each: for
reading a cut-off by eye where vp_cutoffs.py can't (names overlapping, snow behind white text).

    python Tools/prototypes/victory_points/vp_sheet.py PROBE_DIR PROV LOW HIGH [--out FILE]
"""
import argparse
import os

import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("dir")
    ap.add_argument("prov", type=int)
    ap.add_argument("low", type=float)
    ap.add_argument("high", type=float)
    ap.add_argument("--out")
    a = ap.parse_args()
    z = np.load(os.path.join(a.dir, "%d.npz" % a.prov))
    hs, crops = z["heights"], z["crops"]
    idx = [i for i, h in enumerate(hs) if a.low <= h <= a.high]
    ch, cw = crops.shape[1:3]
    cols = 4
    sheet = Image.new("RGB", (cw * cols, (ch + 14) * ((len(idx) + cols - 1) // cols)), "black")
    d = ImageDraw.Draw(sheet)
    for k, i in enumerate(idx):
        x, y = (k % cols) * cw, (k // cols) * (ch + 14)
        sheet.paste(Image.fromarray(crops[i]), (x, y + 14))
        d.text((x + 4, y + 1), "%.1f" % hs[i], fill="yellow")
    out = a.out or os.path.join(HERE, "out", "sheet_%d_%d_%d.png" % (a.prov, a.low, a.high))
    os.makedirs(os.path.dirname(out), exist_ok=True)
    sheet.save(out)
    print(out)


if __name__ == "__main__":
    main()
