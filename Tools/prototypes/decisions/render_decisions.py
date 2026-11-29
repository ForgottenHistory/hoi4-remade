"""Prototype of HOI4's events and decisions panel (countrydecisionview in interface/countrydecisionview.gui), drawn from
the gui's positions and HOI4's sprites with real categories and decisions (common/decisions) and the localisation.
Check it against a HOI4 screenshot before porting to UXML / C#.

Layout (gui pixels; the panel is 550 wide and the screen's height):
- window: GFX_tiled_window2_1b_border (9-sliced, 64), GFX_header_bg at (5, 7), the title DECISIONVIEW_TITLE at
  (45, 8) in the header font, the close button 43 from the right at y 9. The list from (5 + 9, 45), 502 wide, one
  element under the other:
- event_header (74 high): GFX_event_header_bg, "Events" at (35, 29), the popup checkboxes (GFX_generic_checkbox3:
  off, on) with their labels: minor at (190 - 11, 35 - 7), events at (179, 51), news at (329, 51). Then one
  event_item (33 high) per open event: GFX_event_item_bg, GFX_event_type_strip at (15, 3) (frame 0 news, 1 event),
  the title at (50, 8), the days left right-aligned to x 500.
- per category: category_header (58 high): GFX_category_header_bg at (-4, 8), the icon at (10, 16), the name centred
  in (74, 26, 365 wide), the notification toggle GFX_checkbox_small5 at (447, 26) (frame 0 all off, 1 all on, 2
  mixed), the collapse button GFX_conveyor_collapse_btn at (475, 25) (frame 0 open, 1 collapsed). Then, when it has a
  picture or description, decision_category_desc: GFX_tiled_decisions_bg_small (9-sliced, 16), the picture at (3, 3),
  the text at (125, 9) 380 wide beside a picture (else (14, 6) 470 wide), as high as the larger of the two + 6.
- per decision: decision_item (41 high): GFX_decision_item_bg (frame 0 can't take, 1 can take, 2 running: the red
  stamp), the icon centred at (30, 19), the name at (63, 2) in 32 px, vertically centred; the cost right-aligned to
  x 432 (gold when affordable, red when not); the notification toggle GFX_checkbox_small4 at (437, 7); the take
  button GFX_decision_select_icon_strip at (465, 6) (0 can't, 1 can, 3 running). A running decision or mission has
  the days left in place of the cost (a decision: right-aligned to 432, beside its toggle and the stopwatch button;
  a mission: to 475, beside its timer), the progress bar (decision_progress_good / _bad, 502 x
  10 at (9, 28)) and, for a mission, GFX_decision_timer_icon_strip centred at (492, 15) (0 time left, 1 running out).

    python Tools/prototypes/decisions/render_decisions.py
"""
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
from hoi4_convert import get, parse_pdx, read_text, load_localisation  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
SANS = DATA / "gfx" / "fonts" / "Oswald.ttf"
WHITE = (242, 240, 230)
GOLD = (234, 197, 34)
RED = (209, 81, 66)
INK = (40, 32, 24)

# the screenshot's state (Germany, 1936): open events, then categories with their decisions
OPEN_EVENTS = [("news", "The Remilitarization of the Rhineland", 12), ("event", "The Remilitarization of the Rhineland", 13)]
CATEGORIES = [
    ("GER_mefo_bills_category", "mixed_on", [
        ("GER_cancel_mefos", {"state": "can", "notify": True}),
        ("GER_mission", {"mission": "GER_mefo_bills_mission", "days": 28, "share": 0.85, "bad": False}),
    ]),
    ("HOL_gateway_to_europe_ger_category", "off", [
        ("HOL_demand_increased_dutch_trade_with_germany", {"state": "can", "cost": 10, "notify": False}),
    ]),
    ("propaganda_efforts", "on", [
        ("war_propaganda_radio_industry", {"state": "cannot", "cost": 75, "notify": True, "name": "Radio Propaganda"}),
        ("DOMESTIC_FILM_INDUSTRY", {"state": "cannot", "cost": 100, "notify": True}),
    ]),
    ("political_actions", "mixed", [
        ("improved_worker_conditions", {"state": "running", "days": 179, "share": 0.01, "notify": True}),
        ("anti_democratic_raids", {"state": "can", "cost": 50, "notify": False}),
        ("anti_communist_raids", {"state": "cannot", "cost": 50, "notify": True}),
        ("ban_democratic_party", {"state": "cannot", "cost": 100, "notify": True}),
    ]),
]

sprites = None


def spr(name, frame=0):
    f = gui.sprite_frames(HOI4, sprites, name)
    return f[min(frame, len(f) - 1)].convert("RGBA") if f else None


def nine(src, border, w, h):
    bx, by = min(border, w // 2), min(border, h // 2)
    out = Image.new("RGBA", (w, h))
    xs = [(0, bx, 0, bx), (bx, src.width - bx, bx, w - bx), (src.width - bx, src.width, w - bx, w)]
    ys = [(0, by, 0, by), (by, src.height - by, by, h - by), (src.height - by, src.height, h - by, h)]
    for sx0, sx1, dx0, dx1 in xs:
        for sy0, sy1, dy0, dy1 in ys:
            if dx1 > dx0 and dy1 > dy0:
                out.paste(src.crop((sx0, sy0, sx1, sy1)).resize((dx1 - dx0, dy1 - dy0)), (dx0, dy0))
    return out


def wrap(d, text, f, width):
    lines = []
    for para in text.replace("\\n", "\n").split("\n"):
        line = ""
        for w in para.split(" "):
            t = (line + " " + w).strip() if line else w
            if line and d.textlength(t, font=f) > width:
                lines.append(line)
                line = w
            else:
                line = t
        lines.append(line)
    return lines


def icon_sprite(icon, prefix):
    if not icon:
        return None
    return icon if icon.startswith("GFX_") else prefix + icon


def load_decisions():
    cats, decs = {}, {}
    base = HOI4 / "common" / "decisions"
    for f in sorted((base / "categories").glob("*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if isinstance(v, list):
                cats[k] = v
    for f in sorted(base.glob("*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if isinstance(v, list):
                for dk, _, d in v:
                    if isinstance(d, list):
                        decs[dk] = d
    return cats, decs


def text(d, xy, s, f, fill, shadow=True, anchor="la"):
    if shadow:
        d.text((xy[0] + 1, xy[1] + 1), s, font=f, fill=(0, 0, 0), anchor=anchor)
    d.text(xy, s, font=f, fill=fill, anchor=anchor)


def main():
    global sprites
    sprites = gui.load_sprites(HOI4)
    loc = load_localisation(HOI4 / "localisation" / "english")
    cats, decs = load_decisions()
    W, H = 550, 1150
    im = Image.new("RGBA", (W + 40, H), (32, 70, 140, 255))
    ox = 0
    probe = ImageDraw.Draw(im)
    im.alpha_composite(nine(spr("GFX_tiled_window2_1b_border"), 64, W, H), (ox, 0))
    im.alpha_composite(spr("GFX_header_bg"), (ox + 5, 7))
    d = ImageDraw.Draw(im)
    f_title = ImageFont.truetype(str(SANS), 24)
    text(d, (ox + 45, 10), " ".join(loc.get("DECISIONVIEW_TITLE", "Events and Decisions").upper().split()), f_title, WHITE)
    im.alpha_composite(spr("GFX_closebutton"), (ox + W - 43, 9))
    f16 = ImageFont.truetype(str(SANS), 14)
    f20 = ImageFont.truetype(str(SANS), 18)
    x0, y = ox + 14, 45

    # events
    im.alpha_composite(spr("GFX_event_header_bg"), (x0, y))
    text(d, (x0 + 35, y + 26), loc.get("DECISIONSVIEW_EVENT_HEADER", "Events"), ImageFont.truetype(str(SANS), 20), INK, shadow=False)
    for (cx, cy, key, on) in ((190, 35, "POPUP_MINOR_EVENTS", False), (190, 58, "POPUP_EVENTS", True), (340, 58, "POPUP_NEWS", True)):
        im.alpha_composite(spr("GFX_generic_checkbox3", 1 if on else 0), (x0 + cx - 11, y + cy - 7))
        text(d, (x0 + cx + 23, y + cy - 6), loc.get(key, key), f16, WHITE)
    y += 74
    for kind, name, days in OPEN_EVENTS:
        im.alpha_composite(spr("GFX_event_item_bg"), (x0 - 1, y))
        im.alpha_composite(spr("GFX_event_type_strip", 0 if kind == "news" else 1), (x0 + 15, y + 3))
        text(d, (x0 + 50, y + 7), name, f16, INK, shadow=False)
        text(d, (x0 + 500, y + 7), f"{days} days", f16, INK, shadow=False, anchor="ra")
        y += 33
    y += 6

    for cid, notify, items in CATEGORIES:
        cat = cats.get(cid, [])
        im.alpha_composite(spr("GFX_category_header_bg"), (x0 - 4, y + 8))
        icon = spr(icon_sprite(get(cat, "icon"), "GFX_decision_category_")) or spr("GFX_decision_category_generic")
        im.alpha_composite(icon, (x0 + 10, y + 16))
        text(d, (x0 + 74 + 365 / 2, y + 26 + 10), loc.get(cid, cid), f20, WHITE, anchor="mm")
        frame = {"off": 0, "on": 1, "mixed": 2, "mixed_on": 1}[notify]
        im.alpha_composite(spr("GFX_checkbox_small5", frame), (x0 + 447, y + 26))
        im.alpha_composite(spr("GFX_conveyor_collapse_btn", 0), (x0 + 475, y + 25))
        y += 58 + 4
        desc = loc.get(f"{cid}_desc")
        pic = spr(get(cat, "picture")) if get(cat, "picture") else None
        if desc or pic:
            tw = 380 if pic else 470
            lines = wrap(probe, desc or "", f16, tw)  # the gui wraps at 380 / 470
            h = max(pic.height + 6 if pic else 0, len(lines) * 19 + 14)
            im.alpha_composite(nine(spr("GFX_tiled_decisions_bg_small"), 16, 510, h), (x0, y - 1))
            if pic:
                im.alpha_composite(pic, (x0 + 3, y + 3))
            for i, l in enumerate(lines):
                text(d, (x0 + (125 if pic else 14), y + (9 if pic else 6) + i * 19), l, f16, WHITE)
            y += h + 2
        for did, st in items:
            dec = decs.get(st.get("mission", did), [])
            running = st.get("state") == "running" or "mission" in st
            frame = 2 if st.get("state") == "running" else 1 if st.get("state") == "can" else 0
            im.alpha_composite(spr("GFX_decision_item_bg", frame), (x0, y))
            if running:
                bar = gui.load_image(HOI4, "gfx/interface/decisionview/decision_progress_bg.dds").convert("RGBA").resize((502, 10))
                good = gui.load_image(HOI4, "gfx/interface/decisionview/decision_progress_"
                                      + ("bad" if st.get("bad") else "good") + ".dds").convert("RGBA").resize((502, 10))
                im.alpha_composite(bar, (x0 + 9 - 9, y + 28))
                w = max(1, int(502 * st["share"]))
                im.alpha_composite(good.crop((0, 0, w, 10)), (x0, y + 28))
            ic = spr(icon_sprite(get(dec, "icon"), "GFX_decision_")) or spr("GFX_decision_unknown")
            im.alpha_composite(ic, (x0 + 30 - ic.width // 2, y + 19 - ic.height // 2))
            name = st.get("name") or loc.get(st.get("mission", did), did)
            text(d, (x0 + 63, y + 2 + 16), name, f16, WHITE, anchor="lm")
            if running:
                # a mission's days go by its timer icon (timer_text), a running decision's where the cost was
                text(d, (x0 + (475 if "mission" in st else 432), y + 9), f"{st['days']} days", f16, GOLD, anchor="ra")
                if "mission" in st:
                    t = spr("GFX_decision_timer_icon_strip", 1 if not st.get("bad") else 0)
                    im.alpha_composite(t, (x0 + 492 - t.width // 2, y + 15 - t.height // 2))
                else:
                    im.alpha_composite(spr("GFX_checkbox_small4", 1 if st.get("notify") else 0), (x0 + 437, y + 7))
                    im.alpha_composite(spr("GFX_decision_select_icon_strip", 3), (x0 + 465, y + 6))
            else:
                cost = st.get("cost")
                if cost:
                    pp = spr("GFX_pol_power")
                    s = str(cost)
                    tw = d.textlength(s, font=f16)
                    text(d, (x0 + 432, y + 9), s, f16, GOLD if st.get("afford", True) else RED, anchor="ra")
                    if pp is not None:
                        im.alpha_composite(pp, (int(x0 + 432 - tw - pp.width - 4), y + 9))
                im.alpha_composite(spr("GFX_checkbox_small4", 1 if st.get("notify") else 0), (x0 + 437, y + 7))
                im.alpha_composite(spr("GFX_decision_select_icon_strip", 1 if st["state"] == "can" else 0), (x0 + 465, y + 6))
            y += 41
        y += 8
    path = OUT / "decisions_GER.png"
    im.crop((0, 0, W + 40, min(H, y + 20))).save(path)
    print(f"-> {path}")


if __name__ == "__main__":
    main()
