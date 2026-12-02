"""Prototype of HOI4's law window (countrypoliticsview.gui's political_ideas_window), opened by a law slot of the
political screen (Laws & Government: conscription, trade, economy). Drawn from the gui's positions and HOI4's own
sprites with a country's real start laws. Check the picture against a HOI4 screenshot before porting to UXML / C#.

What it shows, and where the data comes from:
- title: the slot's name (localisation: mobilization_laws "Conscription Law", trade_laws, economy), and under it
  IDEA_WINDOW_SWITCH "Replace <current law>?" (the law in yellow).
- one row a law (political_selectable_idea_entry_list, 462 x 74 in the box_list grid, GFX_idea_entry_bg_3: frame 0
  a law, frame 1 the current one), in common/ideas order: its picture centred at (42, 38), its name at x 84
  (vertically centred), its cost centred in (200, 142 wide) and its stats centred in (300, 142 wide).
- cost: POLITICS_IDEA_COST_COMPACT after £pol_power, red when the country lacks the political power; a law it can't
  take (available false) gets POLITICS_IDEA_NOT_AVAILABLE_ICON's £trigger_no before it and its number white. The
  current law shows no cost.
- stats: the slot's figures from its modifier block, POLITICS_IDEA_STAT_*: conscription the recruitable population
  (`conscription`, "+1.0%" green), trade the resources to market (`min_export`, yellow), economy the factory
  energy consumption and the consumer goods (yellow).

    python Tools/prototypes/politics/render_laws.py [TAG] [--slot economy] [--pp 2] [--blocked war_economy,...]

Without --blocked the laws with an available trigger that the start can't meet for GER are guessed from the
screenshots: pass the real list (the bridge's `law` command) to check another country.
"""
import argparse
import sys
from pathlib import Path

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import render_politics as rp  # noqa: E402
from render_politics import HOI4, DATA, OUT, Canvas, gui, get, parse_pdx, read_text, load_localisation, json5  # noqa: E402

YELLOW, RED, GREEN, WHITE = (255, 189, 0), (231, 30, 30), (65, 200, 50), rp.WHITE
GOLD_TITLE = (247, 212, 90)
SCREENSHOT_BLOCKED = {  # GER at the start, as the screenshots show it
    "economy": {"war_economy", "tot_economic_mobilisation"},
    "mobilization_laws": {"service_by_requirement", "all_adults_serve", "scraping_the_barrel"},
    "trade_laws": {"closed_economy"},
}
STATS = {  # slot: [(modifier, texticon, format)] as POLITICS_IDEA_STAT_* write them
    "mobilization_laws": [("conscription", "GFX_manpower_icon", "signed1")],
    "trade_laws": [("min_export", "GFX_resources_to_market_icon", "pct")],
    "economy": [("factory_energy_consumption", "GFX_energy_consumption_texticon", "pct"),
                ("consumer_goods_expected_value", "GFX_consumer_goods_texticon", "pct")],
}


def slot_laws(slot):
    """[(id, {cost, picture, modifier})] of a law slot in common/ideas order."""
    out = []
    for f in sorted((HOI4 / "common" / "ideas").glob("*.txt")):
        for s, _, body in get(parse_pdx(read_text(f)), "ideas", []) or []:
            if s != slot or not isinstance(body, list):
                continue
            for name, _, idea in body:
                if isinstance(idea, list) and name not in ("law", "use_list_view") and get(idea, "allowed") is None \
                        and get(idea, "visible") is None:  # hidden at the start (the game asks visible)
                    mods = {k: float(v) for k, _, v in get(idea, "modifier", []) or [] if isinstance(v, str)
                            and v.replace(".", "", 1).lstrip("-").isdigit()}
                    out.append((name, {"cost": float(get(idea, "cost", 150)), "picture": get(idea, "picture"),
                                       "modifier": mods}))
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("tag", nargs="?", default="GER")
    ap.add_argument("--slot", default="economy", choices=list(STATS))
    ap.add_argument("--pp", type=float, default=2)
    ap.add_argument("--blocked", help="comma separated laws the country can't take now")
    a = ap.parse_args()
    rp.sprites = gui.load_sprites(HOI4)
    spr, nine = rp.spr, rp.nine
    loc = load_localisation(HOI4 / "localisation" / "english")
    L = lambda k: loc.get(k, k)
    own = json5(DATA / "common" / "hoi4_country_economy.json5")[a.tag]["ideas"]
    laws = slot_laws(a.slot)
    current = next((n for n, _ in laws if n in own), laws[0][0] if laws else None)
    blocked = set(a.blocked.split(",")) if a.blocked else SCREENSHOT_BLOCKED.get(a.slot, set())

    W, H = 500, 590
    c = Canvas(W, H)
    c.put(nine("GFX_tiled_plain_bg", W, H), 0, 0)
    c.text(L(a.slot), 0, 4 - 3, size=20, width=W, align="center")
    sub = "Replace "  # IDEA_WINDOW_SWITCH: "Replace §Y$IDEA$?§!"
    name = L(current) + "?"
    f = rp.font(16)
    tw = c.d.textlength(sub, font=f) + c.d.textlength(name, font=f)
    x0 = (W - tw) / 2
    c.text(sub, x0, 26 - 1, size=16)
    c.text(name, x0 + c.d.textlength(sub, font=f), 26 - 1, size=16, fill=YELLOW)
    c.put(spr("GFX_closebutton"), W - 50, 5)

    # the scrolled list: (0, 50) then the grid at y -8, its margin 4, the box at (10, 10)
    gy = 50 - 8
    c.put(nine("GFX_tiled_window2_1b_border", W, H - gy - 4), 0, gy)
    y = gy + 4 + 10
    bg = rp.gui.sprite_frames(HOI4, rp.sprites, "GFX_idea_entry_bg_3")
    pp = spr("GFX_pol_power")
    no = spr("GFX_trigger_no")
    for law, info in laws:
        ex = 10
        is_current = law == current
        c.put(bg[1 if is_current and len(bg) > 1 else 0], ex + 3, y)
        c.put(spr(f"GFX_idea_{info['picture'] or law}"), ex + 42, y + 38, centre=True)
        c.text(L(law), ex + 84, y, size=18, height=74)  # vertically centred in the row
        if not is_current:
            cost = f"{info['cost']:.0f}"
            can = law not in blocked
            colour = RED if can and a.pp < info["cost"] else WHITE
            parts = ([(no, None)] if not can else []) + [(pp, None), (None, cost)]
            widths = [(p.width + 2 if p else c.d.textlength(t, font=rp.font(16))) for p, t in parts]
            x = ex + 200 + (142 - sum(widths)) / 2
            for (p, t), w in zip(parts, widths):
                if p:
                    c.put(p, x, y + 32 + 8 - p.height // 2)
                else:
                    c.text(t, x, y + 32 - 1, size=16, fill=colour)
                x += w
        # stats
        parts = []
        for key, icon, fmt in STATS[a.slot]:
            v = info["modifier"].get(key, 0.0) * 100
            parts.append((spr(icon), f"+{v:.1f}%" if fmt == "signed1" else f"{v:.0f}%",
                          GREEN if fmt == "signed1" else YELLOW))
        f16 = rp.font(16)
        widths = [p.width + 6 + c.d.textlength(t, font=f16) for p, t, _ in parts]
        gap = 14
        x = ex + 300 + (142 - sum(widths) - gap * (len(parts) - 1)) / 2
        for (p, t, col), w in zip(parts, widths):
            if p is not None:
                c.put(p, x, y + 32 + 8 - p.height // 2)
                c.text(t, x + p.width + 6, y + 32 - 1, size=16, fill=col)
            x += w + gap
        y += 74

    path = OUT / f"laws_{a.tag}_{a.slot}.png"
    c.im.save(path)
    print(f"{a.tag} {a.slot}: current {current}, laws {[n for n, _ in laws]} -> {path}")
    for n in ("GFX_idea_entry_bg_3",):
        s = rp.sprites[n]
        gui.load_image(HOI4, s["texture"], s.get("root")).save(OUT / f"strip_{n}.png")


if __name__ == "__main__":
    main()
