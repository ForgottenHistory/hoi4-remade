"""HOI4 screenshots at known cameras, to set render_vps.py against: the camera written over a map point at some
heights (hoi4-recorder's tools/vp_probe.py Camera), the whole game window kept. HOI4 must be running a game with the
bridge loaded; the camera's address comes from an earlier vp_probe or camera_probe run in the same session.

    python Tools/prototypes/victory_points/hoi4_shots.py ADDR [--at X,Z] [--heights 150,300,600,950]
Writes out/hoi4_H.png and out/hoi4_shots.json (camera, screen, FOV).
"""
import argparse
import json
import os
import sys
import time

from PIL import ImageGrab

HERE = os.path.dirname(os.path.abspath(__file__))
REC = r"D:/Stuff/Coding/hoi4/hoi4-recorder"
sys.path.insert(0, REC)
sys.path.insert(0, os.path.join(REC, "tools"))
sys.path.insert(0, os.path.join(REC, "..", "hoi4-bridge", "client"))
from hoi4rec.memory import Process  # noqa: E402
from hoi4rec.gameinput import GameWindow  # noqa: E402
import hoi4bridge  # noqa: E402
import vp_probe  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("camera")
    ap.add_argument("--at", default="2960,1540", help="map point (x, z north) to look at")
    ap.add_argument("--heights", default="150,300,600,950")
    a = ap.parse_args()
    x, z = (float(v) for v in a.at.split(","))
    out = os.path.join(HERE, "out")
    os.makedirs(out, exist_ok=True)
    p = Process()
    g = GameWindow(p.pid)
    hoi4bridge.send("bridge.pause on")
    cam = vp_probe.Camera(p, int(a.camera, 16))
    start = cam.read()
    g.focus()
    g.point(0.6, 0.012)
    x0, y0, w, h = g.client_rect()
    meta = {"look": [x, z], "back": vp_probe.BACK, "ground": vp_probe.GROUND, "fov_rad": cam.fov, "screen": [w, h],
            "heights": []}
    for H in (float(v) for v in a.heights.split(",")):
        cam.put(x, z, H)
        cam.settle(H)
        time.sleep(0.3)
        ImageGrab.grab((x0, y0, x0 + w, y0 + h), all_screens=True).save(os.path.join(out, "hoi4_%d.png" % H))
        meta["heights"].append(H)
    cam.put(start[3], start[5], start[1])
    json.dump(meta, open(os.path.join(out, "hoi4_shots.json"), "w"), indent=1)
    print(meta)


if __name__ == "__main__":
    main()
