"""Prototype of HOI4's doctrine view (interface/doctrines/doctrines_view.gui's country_doctrine_view), opened by a
doctrine button of the Officer Corps screen. Drawn from the gui's positions and HOI4's own sprites with the converted
doctrines (common/hoi4_doctrines.json5) and the looks in common/doctrines. Check the pictures against HOI4
screenshots before porting.

The gui's rules, as the screenshots confirm them (UI scale 1.3 there):
- a negative size is the parent's less the element's own position and that much: the track's content (20, 80) with
  width -20 is 384 wide, the selection list's paper (30, 65) with width -30 is 500 wide.
- country_doctrine_view at (0, 82): the folder tabs (256 x 61 each, from x 16) and under them doctrine_folder_view
  (0, 40) with a margin of 15: GFX_tiled_bg and the corner decoration GFX_tiled_generic_overlay_bg1.
- the grand doctrine (container 200 x 100 at (-100, 40), centre up): GFX_grand_doctrine_frame (450 x 130, a frame a
  folder: color_frame) at (-225, -20), the doctrine's picture (64 x 64) at (-32, -11), its name in the bar.
  Without one: NO_GRAND_DOCTRINE_PROMPT in the bar, the dark layer over the view, NO_GRAND_DOCTRINE_ASSIGNED at
  y 330 and GRAND_DOCTRINE_BENEFIT_DESCRIPTION at y 430 (400 wide).
- the tracks from y 145, 424 x 764 each, the row centred (HOI4 draws it 8 left of that). A track (content at
  (20, 80), 384 wide):
  - its picture (360 x 660, drawn 380 wide at (-5, 10) of the content: it fills the frame) under GFX_track_frame (400 x 704 at (-8, -8); frame 0 bronze,
    1 grey for a previewed grand doctrine's tracks);
  - the milestone over the top edge: the decor (382 x 82, grey in a preview) at (22, -1) of the track, the
    milestone's icon (106 x 83, frame 1 grey until the track is complete) at (161, 6), GFX_ongoing_generic_glow_yellow
    behind it in a preview;
  - the name (260 x 52 at y 24, the header font, centred);
  - the subdoctrine (container 200 x 100 at (-100, 115), centre up): GFX_subdoctrine_button_and_text_frame
    (237 x 110, the folder's frame; grey in a preview) at (-118, -36), the picture at (-31, -33), the name in the
    bar (200 x 40 at (-100, -26) from the centre); the cost reduction (GFX_tech_bonus's gold star and "-10%") at
    (-195, -2) from the right; the mastery reserved or gained at (232, 96) of the content (GFX_mastery_amount_frame_big);
  - the rewards from (18, 180), 88 apart, each a reward_item 72 wide in the middle: the bar (32 wide), the mastery
    it takes (cumulative) on GFX_mastery_amount_frame at (7, 65), the chess piece (GFX_mastery_reward_icons on
    GFX_mastery_reward_frame, 100 x 88; grey until reached) at (-94, 20) for odd rewards and (60, 20) for even ones,
    its numeral (GFX_mastery_reward_level) at (-98, 64) or (125, 64); the glow behind a previewed subdoctrine's.
- the selection list (560 x 576, GFX_tiled_window_w_close): the title (the picked doctrine's name, else
  GRAND_DOCTRINE_SELECTION_TITLE / SUB_DOCTRINE_SELECTION_TITLE) at y 28, the description on paper (30, 65, 500 x 98),
  the list's paper (15, 170, 530 x 346) with two columns of 250 x 75 entries from (15, 10) in it: the button
  (246 x 71), the selected frame (255 x 80 at (-4, -5)), the picture at (10, 4), the name (125 x 55 at (72, 8),
  centred), the cost right-aligned at (-67, -20) from the lower right: the experience star and the number, red when
  the country lacks the experience (the picture grey then). Unlock (123 x 36, "Unlock" and the cost) at the bottom
  centre once one is picked, the details button at the lower right.
  Where it opens: centred under the grand doctrine's bar without one; with one at (-370, 395) of the view's top
  centre; for a track beside its subdoctrine button (359 right of the track's left edge, 196 under its top; left of
  the track, its right edge 65 in, when that doesn't fit).

    python Tools/prototypes/doctrines/render_doctrines.py

Writes doctrines_<state>.png and, beside the screenshots, doctrines_compare_<state>.png.
"""
import sys
from pathlib import Path

from PIL import Image, ImageEnhance

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "officers"))
import render_officer_corps as oc  # noqa: E402
from render_officer_corps import HOI4, DATA, Canvas, gui  # noqa: E402

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from manpower_pools import json5  # noqa: E402
from hoi4_convert import load_localisation, parse_pdx, read_text, get  # noqa: E402

OUT = Path(__file__).resolve().parent
SHOTS = Path(r"c:\Users\Albin\Pictures\Screenshots")
W, H = 1968, 1107           # the screenshots' screen at the UI scale 1.3
SCALE = 1.3
WHITE, YELLOW, RED, GREEN, GREY, INK = (255, 255, 255), (255, 189, 0), (231, 30, 30), (60, 200, 60), (150, 150, 150), (40, 30, 20)
VIEW_Y = 82 + 40
TRACK_W, TRACK_H = 424, 764
spr, nine = oc.spr, oc.nine


def grey(im):
    a = im.getchannel("A")
    g = ImageEnhance.Brightness(im.convert("L")).enhance(0.8).convert("RGBA")
    g.putalpha(a)
    return g


def looks():
    """icon of every doctrine, look of every track, colour frame of every folder (common/doctrines)."""
    root = HOI4 / "common" / "doctrines"
    icons, tracks, folders = {}, {}, {}
    for f in list((root / "grand_doctrines").glob("*.txt")) + list((root / "subdoctrines").rglob("*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if isinstance(v, list):
                icons[k] = get(v, "icon")
    for f in (root / "tracks").glob("*.txt"):
        for k, _, v in parse_pdx(read_text(f)):
            if isinstance(v, list):
                tracks[k] = (get(v, "background"), get(v, "icon"), get(v, "icon_frame"))
    for f in (root / "folders").glob("*.txt"):
        for k, _, v in parse_pdx(read_text(f)):
            if isinstance(v, list):
                folders[k] = (int(get(v, "color_frame") or 1), get(v, "tab_gfx"), get(v, "name"))
    return icons, tracks, folders


def wrap(c, text, size, width):
    f = oc.font(size)
    lines, line = [], ""
    for word in text.split():
        t = (line + " " + word).strip()
        if line and c.d.textlength(t, font=f) > width:
            lines.append(line)
            line = word
        else:
            line = t
    return lines + [line]


def centred(c, text, x, y, w, h, size, fill=WHITE, spacing=0, leading=None):
    lines = wrap(c, text, size, w - (spacing * len(text) if spacing else 0)) if w else [text]
    leading = leading or round(size * 1.3)
    y0 = y + (h - leading * len(lines)) / 2
    for i, line in enumerate(lines):
        c.text(line, x, y0 + i * leading, size=size, fill=fill, width=w, align="center", spacing=spacing)


def render(state, folder, grand, subs, preview_grand=None, preview_sub=None, window=None, picked=None, xp=0,
           reduction=0.0, mastery=None):
    """state: the file's name. grand: the folder's grand doctrine (None: none); subs: {track index: subdoctrine};
    preview_grand / preview_sub (track index, subdoctrine): what the open list previews; window: None, "grand" or a
    track index; picked: the list's picked doctrine."""
    data = json5(DATA / "common" / "hoi4_doctrines.json5")
    loc = load_localisation(HOI4 / "localisation" / "english")
    icons, track_looks, folders = looks()
    colour = folders[folder][0]
    c = Canvas(W, H)

    # the tabs
    for i, (fid, (_, tab, name)) in enumerate(folders.items()):
        c.put(spr(tab, 0 if fid == folder else 1), 16 + i * 256, 83)
        c.text(loc.get(name, name), 66 + i * 256, 83 + 18 - 2, size=15, width=160, align="center")
    # the view
    vh = H - VIEW_Y
    c.put(nine("GFX_tiled_bg", W, vh), 0, VIEW_Y)
    c.put(nine("GFX_tiled_generic_overlay_bg1", W, vh), 0, VIEW_Y)
    shown = preview_grand or grand
    if shown is None:
        c.put(nine("GFX_opacity_layer_dark", W, vh), 0, VIEW_Y)
        centred(c, loc["NO_GRAND_DOCTRINE_ASSIGNED"].upper(), W // 2 - 200, VIEW_Y + 15 + 330, 400, 30, 18, spacing=3)
        text = loc["GRAND_DOCTRINE_BENEFIT_DESCRIPTION"].replace("§g", "").replace("§H", "").replace("§!", "").replace("£doctrine_mastery ", "")
        for i, line in enumerate(wrap(c, text, 15, 400)):
            c.text(line, W // 2 - 200, VIEW_Y + 15 + 430 + i * 20, size=15, fill=(190, 190, 190), width=400, align="center")
    c.put(spr("GFX_closebutton"), W - 44, 82 + 50)

    # the grand doctrine
    gx, gy = W // 2 - 100, VIEW_Y + 15 + 40
    c.put(spr("GFX_grand_doctrine_frame", colour - 1), gx + 100 - 225, gy - 20)
    if shown:
        c.put(spr(icons[shown]), gx + 100 - 32, gy - 11)
    name = data["grand"][shown]["name"] if shown else loc["NO_GRAND_DOCTRINE_PROMPT"]
    centred(c, name.upper(), gx + 100 - 200, gy + 50 + 10, 400, 30, 16, spacing=4)

    # the tracks
    tracks = data["grand"][shown]["tracks"] if shown else []
    tx0 = (W - TRACK_W * len(tracks)) // 2 - 8
    ty = VIEW_Y + 15 + 145
    previewing = preview_grand is not None and preview_grand != grand
    for i, track in enumerate(tracks):
        x, y = tx0 + i * TRACK_W, ty
        cx, cy = x + 20, y + 80
        bg, icon, decor = track_looks[track]
        sub = None if previewing else subs.get(i)
        psub = preview_sub[1] if preview_sub and preview_sub[0] == i else None
        show_sub = psub or sub
        im = spr(bg)
        if im is not None:
            c.put(im.resize((380, im.height)), cx - 5, cy + 10)
        c.put(spr("GFX_track_frame", 1 if previewing else 0), cx - 8, cy - 8)
        if previewing:
            c.put(spr("GFX_ongoing_generic_glow_yellow", 0), x + 212 - 40 - 64, y - 38, scale=1.5)
        c.put(spr(decor, 1 if previewing else 0), x + 212 - 40 - 150, y - 1)
        c.put(spr(icon, 1), x + 212 - 40 - 11, y + 6)
        centred(c, data["tracks"][track]["name"].upper(), cx + 192 - 130, cy + 24, 260, 52, 16, spacing=4, leading=24)
        # the subdoctrine
        sx, sy = cx + 192 - 100, cy + 115
        frame = spr("GFX_subdoctrine_button_and_text_frame", colour - 1)
        c.put(grey(frame) if previewing else frame, sx + 100 - 118, sy - 36)
        if show_sub:
            c.put(spr(icons[show_sub]), sx + 100 - 31, sy - 33)
            centred(c, data["sub"][show_sub]["name"], sx, sy + 50 - 26, 200, 40, 14)
        if reduction and not previewing and not sub:
            c.put(spr("GFX_tech_bonus", 3), sx + 200 - 195, sy - 2)
            c.text(f"{-reduction:.0%}", sx + 200 - 196 + 30, sy - 2 + 4, size=13, fill=GREEN, width=40, align="center")
        c.put(spr("GFX_mastery_amount_frame_big"), cx + 232, cy + 96)
        c.text(f"{(mastery or {}).get(i, 0):.0f}", cx + 232 + 30, cy + 96 + 6, size=13, fill=YELLOW)
        c.put(spr("GFX_doctrine_mastery"), cx + 232 + 12, cy + 96 + 8)
        # the rewards
        if show_sub:
            ix = cx + 18 + (384 - 18 - 15) / 2 - 36
            rewards = data["sub"][show_sub]["rewards"]
            need = 0
            c.put(spr("GFX_mastery_progress_bar_bg").resize((32, 40)), ix + 36 - 17, cy + 180 - 40 + 36)
            for n, r in enumerate(rewards):
                ry = cy + 180 + n * 88
                need += r["mastery"]
                c.put(spr("GFX_mastery_progress_bar_bg").resize((32, 88)), ix + 36 - 17, ry + 36 - 36 + (36 if n == 0 else 0) - (36 if n == 0 else 0))
                left = n % 2 == 0
                rx = ix + (-94 if left else 60)
                if psub:
                    c.put(spr("GFX_ongoing_generic_glow_yellow", 0), rx - 16, ry + 20 - 9)
                c.put(spr("GFX_mastery_reward_frame", 2 * (colour - 1) + 1), rx, ry + 20)
                c.put(spr("GFX_mastery_reward_icons", 5 + min(n, 4)), rx, ry + 20)
                c.put(spr("GFX_mastery_reward_level", min(n, 4)), ix + (-98 if left else 125), ry + 64)
                c.put(spr("GFX_mastery_amount_frame", 0), ix + 7, ry + 65)
                c.text(f"{need:.0f}", ix + 7, ry + 65 + 2, size=13, fill=YELLOW, width=55, align="center")

    # the selection list
    if window is not None:
        if window == "grand":
            wx, wy = (W // 2 - 280, VIEW_Y + 15 + 172) if grand is None else (W // 2 - 370, VIEW_Y + 15 + 395)
            options = [g for g, v in data["grand"].items() if v["folder"] == folder]
            title = loc["GRAND_DOCTRINE_SELECTION_TITLE"]
            desc = "The cornerstone of our military strategy, the Grand Doctrine shapes our overall approach to warfare."
        else:
            x = tx0 + window * TRACK_W
            wx, wy = (x + 359, ty + 196) if x + 359 + 560 <= W else (x + 65 - 560, ty + 196)
            options = [s for s, v in data["sub"].items() if tracks[window] in v["tracks"]]
            title = loc["SUB_DOCTRINE_SELECTION_TITLE"]
            desc = ""
        defs = data["grand"] if window == "grand" else data["sub"]
        if picked:
            title, desc = defs[picked]["name"], defs[picked]["desc"]
        c.put(nine("GFX_tiled_window_w_close", 560, 576), wx, wy)
        centred(c, title.upper(), wx + 280 - 250, wy + 28, 500, 40, 20, spacing=4)
        c.put(nine("GFX_tiled_paper_bg", 500, 98), wx + 30, wy + 65)
        for i, line in enumerate(wrap(c, desc, 13, 460)):
            c.text(line, wx + 30 + 20, wy + 65 + 18 + i * 16, size=13, fill=INK, width=460, align="center")
        c.put(nine("GFX_tiled_paper_small_bg", 530, 346), wx + 15, wy + 170)
        star = spr("GFX_army_experience")
        for n, d in enumerate(options):
            ex, ey = wx + 15 + 15 + (n % 2) * 250, wy + 170 + 10 + (n // 2) * 75
            cost = round(defs[d]["xp_cost"] * (1 - (reduction if window != "grand" else 0)))
            c.put(nine("GFX_tiled_decisions_bg_small", 246, 71), ex, ey)
            if d == picked:
                c.put(nine("GFX_tiled_research_bg", 255, 80), ex - 4, ey - 5)
            pic = spr(icons[d])
            c.put(pic if xp >= cost else grey(pic), ex + 10, ey + 4)
            centred(c, defs[d]["name"], ex + 72, ey + 8, 125, 55, 14, leading=18)
            text = f"{cost}"
            tx = ex + 245 - 67 + 60 - c.d.textlength(text, font=oc.font(13))
            c.text(text, tx, ey + 70 - 20 - 3, size=13, fill=YELLOW if xp >= cost else RED)
            c.put(star, tx - star.width - 1, ey + 70 - 20 + 2)
        c.put(spr("GFX_closebutton"), wx + 560 - 45, wy + 13)
        if picked:
            c.put(spr("GFX_button_123x34"), wx + 280 - 61, wy + 576 - 55)
            cost = round(defs[picked]["xp_cost"] * (1 - (reduction if window != "grand" else 0)))
            c.text(f"Unlock  {cost}", wx + 280 - 61, wy + 576 - 55 + 6, size=14, width=123, align="center",
                   fill=WHITE if xp >= cost else GREY)
        c.put(spr("GFX_FOCUS_FILTER_ICON_BG", 0), wx + 560 - 60, wy + 576 - 57)
        c.put(spr("GFX_FOCUS_FILTER_HISTORICAL"), wx + 560 - 53, wy + 576 - 49)

    path = OUT / f"doctrines_{state}.png"
    c.im.save(path)
    return c.im


def compare(state, im, shot, offset):
    """Ours beside the screenshot: offset is where the screenshot's corner is on the full screen (pixels of it)."""
    p = SHOTS / shot
    if not p.exists():
        return
    s = Image.open(p).convert("RGBA")
    box = (round(offset[0] / SCALE), round(offset[1] / SCALE), round((offset[0] + s.width) / SCALE), round((offset[1] + s.height) / SCALE))
    s = s.resize((box[2] - box[0], box[3] - box[1]), Image.LANCZOS)
    ours = im.crop(box)
    both = Image.new("RGBA", (ours.width, ours.height * 2 + 6), (255, 0, 255, 255))
    both.alpha_composite(ours, (0, 0))
    both.alpha_composite(s, (0, ours.height + 6))
    both.save(OUT / f"doctrines_compare_{state}.png")
    print("->", OUT / f"doctrines_compare_{state}.png")


def main():
    oc.sprites = gui.load_sprites(HOI4)
    im = render("none", "land", None, {})
    compare("none", im, "Screenshot 2026-12-05 111646.png", (0, 0))
    im = render("grand", "land", "grand_battleplan", {}, reduction=0.1)
    compare("grand", im, "Screenshot 2026-12-05 112141.png", (0, 104))
    im = render("grand_list", "land", None, {}, window="grand", xp=0)
    compare("grand_list", im, "Screenshot 2026-12-05 112029.png", (824, 177))
    im = render("grand_preview", "land", "grand_battleplan", {}, preview_grand="superior_firepower", window="grand",
                picked="superior_firepower", xp=100)
    compare("grand_preview", im, "Screenshot 2026-12-05 111716.png", (0, 95))
    im = render("sub_preview", "land", "grand_battleplan", {}, preview_sub=(0, "assault_infantry"), window=0,
                picked="assault_infantry", xp=100)
    compare("sub_preview", im, "Screenshot 2026-12-05 111812.png", (113, 370))
    im = render("sub", "land", "grand_battleplan", {0: "assault_infantry"})
    compare("sub", im, "Screenshot 2026-12-05 111821.png", (155, 308))


if __name__ == "__main__":
    main()
