"""
Our map camera through the same routine as HOI4's probe (hoi4-recorder tools/camera_probe.py), through the debug
bridge's camera command (injected wheel notches and pans: the same inputs every run, the screen left alone).
Writes Recordings/camera_probe/camera.tsv in the probe's columns; hoi4_camera.py --ours plots it next to HOI4.

The game must be in Play (the bridge answering).

    python Tools/prototypes/camera/our_probe.py [--out Recordings/camera_probe]
"""
import argparse
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
sys.path.insert(0, os.path.join(ROOT, "Assets", "Archon-Engine", "Tools~", "bridge"))
import bridge  # noqa: E402

SETTLE = 1.6
PAN_HEIGHTS = (60, 150, 400, 1000, 2500)


def cmd(c):
    """One bridge command's reply text (raises when the game refuses it)."""
    for _, ok, text in bridge.send([c]):
        if not ok:
            raise RuntimeError("%s: %s" % (c, text))
        return text


def height():
    # "look-at X Z (...), height H, ..."
    return float(cmd("camera").split("height ")[1].split(",")[0])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=os.path.join(ROOT, "Recordings", "camera_probe"))
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    path = os.path.join(a.out, "camera.tsv")

    cmd("pause")
    cmd("lookat 2925 535 5 now")            # the Rhineland, all the way out
    cmd("camera record " + path)
    time.sleep(1.0)
    for phase, step in (("zoom_in", 1), ("zoom_out", -1)):
        cmd("camera mark " + phase)
        for _ in range(60):
            before = height()
            cmd("camera wheel %d" % step)
            time.sleep(SETTLE)
            if abs(height() - before) < 0.01:
                break
    for target in PAN_HEIGHTS:
        cmd("camera mark seek")
        for _ in range(80):
            h = height()
            if abs(h - target) < 0.12 * target:
                break
            cmd("camera wheel %d" % (1 if h > target else -1))
            time.sleep(0.5)
        time.sleep(SETTLE)
        tag = "%d" % round(height())
        for d in ("right", "up"):
            cmd("camera mark pan_key_%s_%s" % (d, tag))
            cmd("camera pan %s 1.0" % d)
            time.sleep(1.0 + SETTLE)
    cmd("camera mark seek")
    cmd("lookat 2925 535 0.7 now")
    time.sleep(SETTLE)
    cmd("camera mark cursor_zoom_in")
    cmd("camera wheel 1 0.85 0.75")
    time.sleep(SETTLE)
    cmd("camera mark cursor_zoom_out")
    cmd("camera wheel -1 0.85 0.75")
    time.sleep(SETTLE)
    print(cmd("camera stop"), "->", path)


if __name__ == "__main__":
    main()
