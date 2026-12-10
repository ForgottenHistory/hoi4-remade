"""
Demilitarized zone outline prototype (the Rhineland, 1936 map), compared with HOI4 screenshots: HOI4 draws the
outline of the whole zone (no lines between its states) as a red line with a soft halo that pulses, thin and dim
to thick and bright, in every map mode.

The shader's way (Hoi4MapModes.hlsl Hoi4DmzOverlay): the zone's share of a 6x6 map pixel tent window around the
point (like the construction hover's Hoi4HoverShare) is a smooth field, 1 inside and 0 outside; the line is where
it is about half, exp(-d^2) with d = (share - 0.5) / width, the width and strength pulsing.

Measured on the screenshots (zoomed in, Koln to Frankfurt ~250 screen px, ~28 map px): the line ~3 screen px at
its weakest (~0.4 map px) and ~8 at its strongest (~1 map px) with a halo about as wide again.

Usage: python dmz_outline.py
Writes dmz_outline.png: the zone over a dark ground at the pulse's weakest (left) and strongest (right), map px x S.
"""
import json
import os
import re

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(HERE, "..", "..", "..", "Hoi4Data", "map")
S = 8                       # output px per map px
CORE = np.array([1.0, 0.22, 0.18])
WEAK, STRONG = (0.13, 0.7), (0.24, 1.0)   # (width in share, strength): the pulse's two ends


def load_json5(name):
    t = open(os.path.join(DATA, name), encoding="utf-8").read()
    t = re.sub(r"^\s*//.*$", "", t, flags=re.M)
    t = re.sub(r"^(\s*)([A-Za-z_]\w*)\s*:", r'\1"\2":', t, flags=re.M)   # bare keys (one per line)
    t = re.sub(r",(\s*[}\]])", r"\1", t)
    return json.loads(t)


def province_ids():
    img = np.asarray(Image.open(os.path.join(DATA, "provinces.png")).convert("RGB")).astype(np.int64)
    key = (img[..., 0] << 16) | (img[..., 1] << 8) | img[..., 2]
    lut = {}
    for line in open(os.path.join(DATA, "definition.csv"), encoding="utf-8").read().splitlines()[1:]:
        f = line.split(";")
        if len(f) >= 4 and f[0].isdigit():
            lut[(int(f[1]) << 16) | (int(f[2]) << 8) | int(f[3])] = int(f[0])
    keys, inv = np.unique(key, return_inverse=True)
    return np.array([lut.get(int(k), 0) for k in keys])[inv].reshape(key.shape)


def share(mask, px, py):
    """The zone's tent-weighted share around map point (px, py) (pixel centres at +0.5), as the shader does it."""
    qx, qy = px - 0.5, py - 0.5
    ix, iy = np.floor(qx).astype(int), np.floor(qy).astype(int)
    total = np.zeros_like(qx)
    s = np.zeros_like(qx)
    H, W = mask.shape
    for oy in range(-2, 4):
        for ox in range(-2, 4):
            cx, cy = ix + ox, iy + oy
            w = np.clip(1 - np.abs(cx - qx) / 2.6, 0, 1) * np.clip(1 - np.abs(cy - qy) / 2.6, 0, 1)
            s += w * mask[np.clip(cy, 0, H - 1), np.clip(cx, 0, W - 1)]
            total += w
    return s / np.maximum(total, 1e-4)


def main():
    states = load_json5("hoi4_state_data.json5")["states"]
    zone_states = [int(k) for k, v in states.items() if v.get("demilitarized")]
    regions = load_json5("hoi4_regions.json5")["states"]
    zone = {p for s in zone_states for p in regions[str(s)]}
    print("zone states:", zone_states, "provinces:", len(zone))

    ids = province_ids()
    inzone = np.isin(ids, list(zone))
    ys, xs = np.nonzero(inzone)
    near = (xs > 2700) & (xs < 3000)   # the Rhineland (the zone list also has Danzig and one in New Zealand)
    ys, xs = ys[near], xs[near]
    x0, y0, x1, y1 = xs.min() - 12, ys.min() - 12, xs.max() + 13, ys.max() + 13
    mask = inzone[y0:y1, x0:x1].astype(np.float32)
    sub = ids[y0:y1, x0:x1]
    H, W = mask.shape
    print(f"crop {x0},{y0} {W}x{H} map px")

    gy, gx = np.mgrid[0:H * S, 0:W * S]
    px, py = (gx + 0.5) / S, (gy + 0.5) / S
    f = share(mask, px, py)

    # ground: provinces in grey shades, their pixel edges dark (so the outline's curve can be judged against them)
    ground_p = sub[np.clip(py.astype(int), 0, H - 1), np.clip(px.astype(int), 0, W - 1)]
    ground = (0.22 + 0.10 * ((ground_p * 2654435761) % 97) / 97.0)[..., None] * np.ones(3)
    ground[np.isin(ground_p, list(zone))] *= 0.85

    out = []
    for width, strength in (WEAK, STRONG):
        d = (f - 0.5) / width
        line = np.exp(-d * d) * ((f > 0.001) & (f < 0.999))
        halo = np.exp(-d * d * 0.25) * ((f > 0.001) & (f < 0.999))
        rgb = ground * (1 - 0.35 * halo[..., None] * strength)                      # the halo darkens a little
        rgb = rgb + (CORE * 0.45)[None, None] * (halo * strength * 0.35)[..., None]  # ...and glows red
        k = (line * strength)[..., None]
        rgb = rgb * (1 - k) + CORE[None, None] * k
        out.append(np.clip(rgb, 0, 1))
    img = np.concatenate([out[0], np.ones((H * S, 8, 3)), out[1]], axis=1)
    path = os.path.join(HERE, "dmz_outline.png")
    Image.fromarray((img * 255).astype(np.uint8)).save(path)
    print("wrote", path)


if __name__ == "__main__":
    main()
