"""Prototype of HOI4's focus detail window (national_focus_detail_view in interface/nationalfocusview.gui), opened by
clicking a focus. Drawn from the gui's positions and HOI4's sprites; check it against a HOI4 screenshot (scaled to
UI scale 1) before porting.

Layout (550 x 550, positions in gui pixels):
- background GFX_tiled_window_thin_border2, GFX_tech_info_top_win at (1, 1), close at (-43, 9) of the right edge;
- name at (30, 12), 450 wide, centred, in the header font (small caps);
- the focus icon at (42, 88);
- the cost box: GFX_production_progressbar_frame2 at (205, 57) with GFX_prod_progress_bar3 (166 x 21) inside at
  (209, 59) while it is in progress, the status ("35 days", "Progress 12/35 days", "Completed") centred at (208, 60),
  170 wide; the Start button GFX_button_123x34 at (390, 53), greyed while it cannot start;
- prerequisites: GFX_generic_bg_307x113 at (205, 92), text at (215, 100), 287 wide:
  "No national focus prerequisites" (FOCUS_NO_PREREQ) or "Requires <focus>" (FOCUS_SINGLE_PREREQ, red until done,
  green after) or HOI4's lists for several; then "Mutually exclusive with <focus>" (NATIONAL_FOCUS_EXCLUSIVE_INFO_DESC,
  the focuses yellow); when the prerequisites are met but its own trigger fails, FOCUS_CANNOT_START in red;
- the lower area: GFX_tiled_paper_bg2 at (20, 220) to 13 px from the right and bottom edges;
- the description (<id>_desc) at (34, 250), 485 wide, centred;
- the Effect header GFX_unit_list_header at (84, 363), "Effect" centred on it;
- the effect text at (50, 397), 455 wide, 138 high (scrolls), left aligned: HOI4's effect lines (EFFECT_* templates).

Text uses HOI4's colour codes (§Y yellow, §G green, §R red, §H highlight, §! ends) and $VALUE|format$ fields:
G / R / Y / H colour, + colours by sign (green above zero), = shows the plus sign, % shows a share as percent,
a digit is the decimals.

    python Tools/prototypes/focus/render_focus_detail.py [focus] [--cannot]
"""
import argparse
import re
import sys
from pathlib import Path

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import render_focus as rf  # noqa: E402
from render_focus import Canvas, spr, font, nine, small_caps  # noqa: E402

COLOURS = {"Y": (234, 197, 34), "H": (234, 197, 34), "G": (85, 169, 90), "R": (209, 81, 66),
           "O": (234, 140, 34), "B": (90, 160, 224), "W": (242, 240, 230), "T": (242, 240, 230),
           "g": (160, 160, 160), "C": (78, 209, 209), "L": (195, 155, 211)}
WHITE = (242, 240, 230)
W, H = 550, 550


def runs(text):
    """§X ... §! colour codes -> [(text, colour)] (nesting kept as a stack)."""
    out, stack, i, buf = [], [WHITE], 0, ""
    while i < len(text):
        if text[i] == "§" and i + 1 < len(text):
            if buf:
                out.append((buf, stack[-1]))
                buf = ""
            code = text[i + 1]
            if code == "!":
                if len(stack) > 1:
                    stack.pop()
            else:
                stack.append(COLOURS.get(code, stack[-1]))
            i += 2
            continue
        buf += text[i]
        i += 1
    if buf:
        out.append((buf, stack[-1]))
    return out


def rich(c, text, x, y, width, size=15, centre=False, line_h=21):
    """Draw colour-coded text wrapped to `width`; returns the y under it."""
    f = font(size)
    for para in text.split("\n"):
        # words with their colours
        words, line = [], []
        for t, col in runs(para):
            for part in re.split(r"(\s+)", t):
                if part:
                    words.append((part, col))
        lines, cur, cur_w = [], [], 0
        for wd, col in words:
            ww = c.d.textlength(wd, font=f)
            if cur and wd.strip() and cur_w + ww > width:
                lines.append(cur)
                cur, cur_w = [], 0
                if not wd.strip():
                    continue
            cur.append((wd, col))
            cur_w += ww
        lines.append(cur)
        for ln in lines:
            while ln and not ln[-1][0].strip():
                ln = ln[:-1]
            lw = sum(c.d.textlength(wd, font=f) for wd, _ in ln)
            xx = x + (width - lw) / 2 if centre else x
            for wd, col in ln:
                c.d.text((xx, y), wd, font=f, fill=col)
                xx += c.d.textlength(wd, font=f)
            y += line_h
    return y


def fmt(template, **values):
    """HOI4's $KEY|flags$ fields filled (colour, sign, percent, decimals)."""
    def field(m):
        key, flags = m.group(1), m.group(2) or ""
        v = values.get(key, m.group(0))
        if isinstance(v, (int, float)):
            n = v * 100 if "%" in flags else v
            dec = next((int(ch) for ch in flags if ch.isdigit()), 0)
            s = f"{n:.{dec}f}" + ("%" if "%" in flags else "")
            if "=" in flags and n > 0:
                s = "+" + s
            col = "G" if "+" in flags and n > 0 else "R" if "+" in flags and n < 0 else next((ch for ch in flags if ch in "GRYH"), None)
        else:
            s, col = str(v), next((ch for ch in flags if ch in "GRYH"), None)
        return f"§{col}{s}§!" if col else s
    return re.sub(r"\$([A-Za-z_]+)(?:\|([^$]*))?\$", field, template)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("focus", nargs="?", default="GER_the_four_year_plan")
    ap.add_argument("--cannot", action="store_true", help="draw it as a focus that cannot start (Autarky Efforts)")
    a = ap.parse_args()
    H4 = rf.HOI4
    rf.sprites = rf.gui.load_sprites(H4)
    loc = rf.load_localisation(H4 / "localisation" / "english")
    L = lambda k: loc.get(k, k)
    focus = "GER_autarky_efforts" if a.cannot else a.focus

    c = Canvas(W, H)
    c.put(nine("GFX_tiled_window_thin_border2", W, H), 0, 0)
    c.put(spr("GFX_tech_info_top_win"), 1, 1)
    c.put(spr("GFX_closebutton"), W - 43, 9)
    # name, centred in 450 px from x 30
    name = L(focus)
    tmp = Canvas(450, 40)
    tmp.im = Image.new("RGBA", (450, 40))
    tmp.d = rf.ImageDraw.Draw(tmp.im)
    small_caps(tmp, name, 0, 0, big=20, small=15, spacing=3)
    bbox = tmp.im.getbbox() or (0, 0, 450, 40)
    c.put(tmp.im.crop((0, 0, bbox[2], 40)), 30 + (450 - bbox[2]) / 2, 12)

    icons = {"GER_the_four_year_plan": "GFX_focus_GER_the_four_year_plan", "GER_autarky_efforts": "GFX_focus_GER_autarky_ambitions"}
    c.put(spr(icons.get(focus, "GFX_goal_unknown")), 42, 88)

    # cost box and Start
    c.put(spr("GFX_production_progressbar_frame2"), 205, 57)
    c.text(L("FOCUS_STATUS_COST").replace("$TOT|0$", "35"), 208, 57, size=17, width=170, height=30)
    button = spr("GFX_button_123x34")
    if a.cannot:
        g = button.convert("LA").convert("RGBA")
        g.putalpha(button.getchannel("A"))
        button = g
    c.put(button, 390, 53)
    c.text(L("START_FOCUS"), 390, 53, size=17, width=123, height=36, fill=(170, 170, 165) if a.cannot else WHITE)

    # prerequisites
    c.put(spr("GFX_generic_bg_307x113"), 205, 92)
    if a.cannot:
        prereq = L("FOCUS_SINGLE_PREREQ").replace("$FOCUS$", L("GER_the_four_year_plan"))
    else:
        prereq = L("FOCUS_NO_PREREQ") + "\n" + L("NATIONAL_FOCUS_EXCLUSIVE_INFO_DESC") + " §Y" + L("GER_prioritize_economic_growth") + "§!"
    rich(c, prereq, 215, 100, 287, size=13, line_h=16)

    # lower area, description, effect
    c.put(nine("GFX_tiled_paper_bg2", W - 20 - 13, H - 220 - 13), 20, 220)
    desc = rf.resolve_loc(L(focus + "_desc"), loc, rf.load_scripted_loc(H4), "fascism")
    rich(c, desc, 34, 250, 485, size=14, centre=True, line_h=18)
    c.put(spr("GFX_unit_list_header"), 84, 363)
    c.text(L("FOCUS_REWARD"), 84, 363, size=16, width=392, height=35)

    # the effect, as the game's describe mode would list it (here written out from the screenshot's states)
    uses = L("EFFECT_TECH_BONUS_USES").replace("$USES$", "1")
    lines = [
        "(§YErmland-Masuren§!, §YBrandenburg§!):",
        "   " + fmt(L("EFFECT_ADD_EXTRA_STATE_SHARED_BUILDING_SLOTS"), COUNT=1),
        "   " + fmt(L("EFFECT_ADD_BUILDING_CONSTRUCTION_INSTANT"), NUMBER=1, BUILDING=L("industrial_complex")),
        "",
        fmt(L("EFFECT_ADD_TECH_BONUS_BONUS_ONLY"), USES=uses, BONUS=1, LIST=L("industry")),
    ]
    rich(c, "\n".join(lines), 50, 397, 455, size=13, line_h=16)

    out = rf.OUT / f"detail_{focus}.png"
    c.im.save(out)
    print("->", out)


if __name__ == "__main__":
    main()
