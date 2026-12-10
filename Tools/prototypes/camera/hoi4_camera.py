"""
HOI4's map camera, measured, against ours. Reads a probe recording of the real game (hoi4-recorder's
tools/camera_probe.py: the camera's target and look-at point every frame while the probe zooms one wheel notch at
a time through the whole range, pans with the keys, the screen edge and a middle-button drag), fits the rules
below, and plots them next to the engine camera's current ones.

What HOI4 does (1.19.5, map px; y up; the camera's height is y, ground at the look-at point's y, 9.5 on flat land):
  - height above the look-at point 40.5 .. 2990.5 (NFrontend CAMERA_MIN_HEIGHT / CAMERA_MAX_HEIGHT 50 / 3000
    absolute); FOV 45 deg vertical (0.785 rad), near 5, far 4000
  - tilt: none of its own. The camera always stands 30 map px south of the point it looks at, so the view is all
    but straight down far out (89.4 deg) and tilts only near the ground (53.5 deg at the bottom)
  - wheel: one notch moves the target height by step(h) = 35 + 5.68e-5 * h^1.90 (h above ground): 35 near the
    ground, ~6x that at the top (NGraphics CAMERA_ZOOM_SPEED_DISTANCE_MULT = 6); the same in and out. HOI4 scales
    it by the frame's length (a long frame gives a bigger step); fitted on the typical frames
  - the drawn camera follows the target exponentially: x += (target - x) * (1 - exp(-K dt)), K = 9.55/s, the same
    for zoom and pan (95% of the way in ~0.31 s)
  - keys and screen edge: the target moves at 1.28 * camera y per second sideways, ~0.6 of that north/south
  - middle-button drag: 1:1, the map stays under the pointer; the wheel zooms toward the cursor

Usage: python hoi4_camera.py [PROBE_DIR] [--ours OUR_TSV]
  PROBE_DIR  default: the reference workspace's recordings/camera_probe
  --ours     our camera through the same routine (our_probe.py: Recordings/camera_probe/camera.tsv): its notch
             steps, pitch, pan speeds and follow rate, measured the same way, printed beside HOI4's and plotted
Writes hoi4_camera.png.
"""
import csv
import math
import os
import sys

import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
PROBE = r"D:\Stuff\Coding\hoi4\hoi4-recorder\recordings\camera_probe"
MAP_PX_PER_UNIT = 5632 / 500.0      # our map plane: 500 world units for HOI4's 5632 map px

# the engine camera as the scene has it (PerspectiveCameraController, BaseCameraController)
OURS = dict(min_zoom=0.01, max_zoom=5.0, min_dist=5.0, max_dist=200.0, pitch_in=30.0, straight_down=3.0,
            zoom_speed=2.0, wheel_per_notch=0.1, edge=30.0)


def load(probe):
    rows = list(csv.DictReader(open(os.path.join(probe, "camera.tsv"), encoding="utf-8"), delimiter="\t"))
    for r in rows:
        for k in ("t", "x", "y", "z", "look_x", "look_y", "look_z"):
            r[k] = float(r[k])
    return rows


def notch_steps(rows):
    """(height above ground before, |step|) of each wheel notch: the target changes in one frame, then rests."""
    out = []
    for phase in ("zoom_in", "zoom_out"):
        v = [r for r in rows if r["phase"] == phase]
        for a, b in zip(v, v[1:]):
            d = b["y"] - a["y"]
            if abs(d) > 1 and 40.5 < b["y"] - b["look_y"] < 2990 and 40.5 < a["y"] - a["look_y"] < 2990:
                out.append((a["y"] - a["look_y"], abs(d)))
    return np.array(out)


def fit_steps(s):
    """NEAR, GROW, P of step = NEAR + GROW * h^P (h above ground, map px), fitted on log step with the median of
    the residuals (robust to the long-frame outliers)."""
    h, st = s[:, 0], s[:, 1]
    best = None
    for p in np.arange(1.0, 2.6, 0.02):
        for a in np.arange(30, 40, 0.25):
            b = np.median((st - a) / h ** p)
            if b <= 0:
                continue
            e = np.median(np.abs(np.log(st / (a + b * h ** p))))
            if best is None or e < best[0]:
                best = (e, a, b, p)
    return best[1], best[2], best[3], best[0]


def pan_rates(rows):
    """(camera y, sideways map px/s, north map px/s) at each pan height, from the key pans."""
    out = {}
    for r in rows:
        ph = r["phase"]
        if ph.startswith("pan_key_"):
            out.setdefault(ph, []).append(r)
    res = []
    for ph, v in out.items():
        if not ph.startswith("pan_key_right_"):
            continue
        up = out.get(ph.replace("right", "up"), [])
        dur = v[-1]["t"] - v[0]["t"]
        side = (v[-1]["look_x"] - v[0]["look_x"]) / dur
        north = (up[-1]["look_z"] - up[0]["look_z"]) / (up[-1]["t"] - up[0]["t"]) if len(up) > 1 else float("nan")
        if 0 < side < 10000:
            res.append((v[0]["y"], side, north))
    return sorted(res)


def plateaus(rows, phase_prefix, still=0.35):
    """Rows where the drawn camera rests (no change for `still` s) within phases starting with phase_prefix: the
    last row of each rest."""
    out, start = [], None
    v = [r for r in rows if r["phase"].startswith(phase_prefix)]
    for i in range(1, len(v)):
        same = abs(v[i]["y"] - v[i - 1]["y"]) < 1e-3 and abs(v[i]["look_x"] - v[i - 1]["look_x"]) < 1e-3
        if same and start is None:
            start = v[i - 1]["t"]
        if not same:
            if start is not None and v[i - 1]["t"] - start >= still:
                out.append(v[i - 1])
            start = None
    if start is not None and v[-1]["t"] - start >= still:
        out.append(v[-1])
    return out


def measure_ours(path):
    """Our recording (drawn camera every frame), measured like HOI4's: notch steps from the rests between notches,
    pitch at the rests, pan speed in the steady part of each pan, follow rate from the notches' approach."""
    rows = load(os.path.dirname(path)) if os.path.isdir(path) is False and path.endswith(".tsv") is False else None
    rows = list(csv.DictReader(open(path, encoding="utf-8"), delimiter="\t"))
    for r in rows:
        for k in ("t", "x", "y", "z", "look_x", "look_y", "look_z"):
            r[k] = float(r[k])
    steps = []
    for phase in ("zoom_in", "zoom_out"):
        rest = plateaus(rows, phase)
        for a, b in zip(rest, rest[1:]):
            if abs(b["y"] - a["y"]) > 1:
                steps.append((a["y"] - a["look_y"], abs(b["y"] - a["y"])))
    pitch = [(r["y"] - r["look_y"], math.degrees(math.atan2(r["y"] - r["look_y"], r["look_z"] - r["z"])))
             for r in plateaus(rows, "zoom_in")]
    pans = []
    for ph in sorted({r["phase"] for r in rows if r["phase"].startswith("pan_key_right_")}):
        v = [r for r in rows if r["phase"] == ph]
        up = [r for r in rows if r["phase"] == ph.replace("right", "up")]
        def rate(seq, key):
            mid = [r for r in seq if seq[0]["t"] + 0.5 <= r["t"] <= seq[0]["t"] + 0.95]
            return (mid[-1][key] - mid[0][key]) / (mid[-1]["t"] - mid[0]["t"]) if len(mid) > 2 else float("nan")
        pans.append((v[0]["y"], rate(v, "look_x"), rate(up, "look_z")))
    # follow: the drawn height after each notch approaches the rest exponentially
    ks = []
    v = [r for r in rows if r["phase"] == "zoom_out"]
    rest = plateaus(rows, "zoom_out")
    for a, b in zip(rest, rest[1:]):
        seg = [r for r in v if a["t"] < r["t"] <= b["t"]]
        for p, q in zip(seg, seg[1:]):
            ra, rb = p["y"] - b["y"], q["y"] - b["y"]
            dt = q["t"] - p["t"]
            if abs(ra) > 1 and abs(rb) > 0.1 and ra * rb > 0 and 0.001 < dt < 0.1:
                ks.append(-math.log(rb / ra) / dt)
    return np.array(steps), pitch, pans, float(np.median(ks)) if ks else float("nan")


def ours_curves(h_px):
    """Our wheel step (map px of distance) and pitch at heights above ground (map px)."""
    o = OURS
    step_units = o["zoom_speed"] * o["wheel_per_notch"] * (o["max_dist"] - o["min_dist"]) / (o["max_zoom"] - o["min_zoom"])
    steps, pitches = [], []
    for h in h_px:
        # find the zoom whose camera height matches h
        best = None
        for z in np.linspace(o["min_zoom"], o["max_zoom"], 2000):
            d = o["min_dist"] + (o["max_dist"] - o["min_dist"]) * (z - o["min_zoom"]) / (o["max_zoom"] - o["min_zoom"])
            pitch = 90.0 if z >= o["straight_down"] else (90 - o["pitch_in"]) + o["pitch_in"] * (z - o["min_zoom"]) / (o["straight_down"] - o["min_zoom"])
            hh = d * math.sin(math.radians(pitch)) * MAP_PX_PER_UNIT
            if best is None or abs(hh - h) < best[0]:
                best = (abs(hh - h), pitch)
        steps.append(step_units * MAP_PX_PER_UNIT)
        pitches.append(best[1])
    return np.array(steps), np.array(pitches)


def plot(panels, path):
    W, H, pad = 640, 380, 54
    img = Image.new("RGB", (W * 2, H * 2), (250, 250, 248))
    d = ImageDraw.Draw(img)
    for i, (title, xlab, ylab, xr, yr, series) in enumerate(panels):
        ox, oy = (i % 2) * W, (i // 2) * H
        x0, y0, x1, y1 = ox + pad, oy + 30, ox + W - 16, oy + H - pad + 10
        d.rectangle([x0, y0, x1, y1], outline=(120, 120, 120))
        d.text((x0, oy + 10), title, fill=(20, 20, 20))
        d.text((x0, y1 + 22), xlab, fill=(60, 60, 60))
        d.text((ox + 4, y0 - 2), ylab, fill=(60, 60, 60))
        for k in range(5):
            xv = xr[0] + (xr[1] - xr[0]) * k / 4
            yv = yr[0] + (yr[1] - yr[0]) * k / 4
            d.text((x0 + (x1 - x0) * k / 4 - 10, y1 + 4), "%g" % round(xv, 2), fill=(90, 90, 90))
            d.text((ox + 4, y1 - (y1 - y0) * k / 4 - 6), "%g" % round(yv, 2), fill=(90, 90, 90))
        X = lambda v: x0 + (x1 - x0) * (v - xr[0]) / (xr[1] - xr[0])
        Y = lambda v: y1 - (y1 - y0) * (min(max(v, yr[0]), yr[1]) - yr[0]) / (yr[1] - yr[0])
        ly = y0 + 6
        for name, xs, ys, colour, dots in series:
            if dots:
                for a, b in zip(xs, ys):
                    d.ellipse([X(a) - 2, Y(b) - 2, X(a) + 2, Y(b) + 2], fill=colour)
            else:
                d.line([(X(a), Y(b)) for a, b in zip(xs, ys)], fill=colour, width=2)
            d.text((x1 - 190, ly), name, fill=colour)
            ly += 13
    img.save(path)


def main():
    args = sys.argv[1:]
    ours_path = None
    if "--ours" in args:
        i = args.index("--ours")
        ours_path = args[i + 1]
        del args[i:i + 2]
    probe = args[0] if args else PROBE
    rows = load(probe)
    s = notch_steps(rows)
    near, grow, p, err = fit_steps(s)
    print(f"wheel: step = {near:.2f} + {grow:.3g} * h^{p:.2f}   (median log error {err:.3f}, {len(s)} notches)")
    pans = pan_rates(rows)
    k_side = np.median([side / y for y, side, _ in pans])
    # north/south: below ~1000 (higher up the key pan reaches the map's top edge and stops)
    vert = np.nanmedian([n / side for y, side, n in pans if n > 0 and y < 1000])
    for y, side, north in pans:
        print(f"pan at camera y {y:7.1f}: sideways {side:8.1f}/s ({side / y:.3f} y), north {north:8.1f}/s ({north / side:.2f} of sideways)")
    print(f"pan: {k_side:.3f} * camera y per second; north/south {vert:.2f} of that")

    h = np.linspace(40.5, 2990.5, 300)
    hoi4_step = near + grow * h ** p
    our_step, our_pitch = ours_curves(h)
    measured = None
    if ours_path:
        m_steps, m_pitch, m_pans, m_k = measure_ours(ours_path)
        measured = (m_steps, m_pitch, m_pans, m_k)
        print(f"\nours, measured: {len(m_steps)} notches, follow rate {m_k:.2f}/s (HOI4 9.55)")
        for hh, st in m_steps[::4]:
            print(f"  notch at {hh:7.1f}: {st:6.1f}   HOI4 {near + grow * hh ** p:6.1f}")
        for y, sd, nn in m_pans:
            print(f"  pan at {y:7.1f}: sideways {sd:8.1f}/s (HOI4 {k_side * (y + 9.5):8.1f}), north {nn:8.1f}/s ({nn / sd:.2f})")
        for hh, pt in m_pitch[::6]:
            print(f"  pitch at {hh:7.1f}: {pt:5.1f}   HOI4 {math.degrees(math.atan2(hh, 30)):5.1f}")
    hoi4_pitch = np.degrees(np.arctan2(h, 30.0))
    # time to 95%: exponential K = 9.55 vs our SmoothDamp (0.1 s zoom): critically damped spring, 95% at ~4.7 T / 2
    tt = np.linspace(0, 0.6, 120)
    hoi4_ease = 1 - np.exp(-9.55 * tt)
    T = 0.1 / 2  # Unity SmoothDamp: omega = 2 / smoothTime
    our_ease = 1 - (1 + tt / T) * np.exp(-tt / T)
    o = OURS
    our_pan = [o["edge"] * (0.5 + 1.5 * min(1, max(0, (hh - 49) / (2253 - 49)))) * MAP_PX_PER_UNIT for hh in h]
    plot([
        ("Height change per wheel notch", "height above ground (map px)", "map px", (0, 3000), (0, 240),
         [("HOI4 notches", s[:, 0], s[:, 1], (200, 60, 50), True), ("HOI4 fit", h, hoi4_step, (200, 60, 50), False),
          ("ours (before)", h, our_step, (40, 90, 200), False)]
         + ([("ours now", measured[0][:, 0], measured[0][:, 1], (30, 150, 60), True)] if measured else [])),
        ("Camera pitch (90 = straight down)", "height above ground (map px)", "deg", (0, 3000), (50, 90),
         [("HOI4 (30 px behind)", h, hoi4_pitch, (200, 60, 50), False), ("ours (before)", h, our_pitch, (40, 90, 200), False)]
         + ([("ours now", [a for a, _ in measured[1]], [b for _, b in measured[1]], (30, 150, 60), True)] if measured else [])),
        ("Smoothing: share of the way after a notch", "seconds", "share", (0, 0.6), (0, 1),
         [("HOI4 exp, K 9.55/s", tt, hoi4_ease, (200, 60, 50), False), ("ours (before) SmoothDamp 0.1 s", tt, our_ease, (40, 90, 200), False)]
         + ([("ours now, K %.2f/s" % measured[3], tt, 1 - np.exp(-measured[3] * tt), (30, 150, 60), False)] if measured else [])),
        ("Key / edge pan speed", "height above ground (map px)", "map px / s", (0, 3000), (0, 4000),
         [("HOI4 measured", [y for y, _, _ in pans], [sd for _, sd, _ in pans], (200, 60, 50), True),
          ("HOI4 fit", h, k_side * (h + 9.5), (200, 60, 50), False), ("ours (before)", h, our_pan, (40, 90, 200), False)]
         + ([("ours now", [y for y, _, _ in measured[2]], [sd for _, sd, _ in measured[2]], (30, 150, 60), True)] if measured else [])),
    ], os.path.join(HERE, "hoi4_camera.png"))
    print("wrote", os.path.join(HERE, "hoi4_camera.png"))


if __name__ == "__main__":
    main()
