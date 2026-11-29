"""Prototype of HOI4's tank designer (interface/tank_designer_view.gui), drawn from the gui's positions and HOI4's own
sprites, with a country's design from the equipment catalogue and the rules of Tools/hoi4_tanks.py. Check the
pictures against HOI4 screenshots before porting to UXML / C#.

Rules checked here (printed, against a HOI4 screenshot of Germany's Panzer II with armour raised to 4):
- stats: hoi4_tanks.TankData.stats. HOI4 showed the same speed, reliability and attacks; its armour, defense and
  cost were 5% lower because the game had the Daimler-Benz industrial organisation assigned (its initial trait:
  armor_value, defense and build_cost_ic -5%), which we do not model.
- roles: a role (tank destroyer, artillery, anti-air) is open when the chassis of that role is one the design's
  modules fit and one of them allows the role (allow_equipment_type). The auto cannon: artillery only, as in HOI4.
- army experience: an upgrade level costs its linear_cost (1) per level changed; a changed module slot costs the
  new module's xp_cost, else NDefines EQUIPMENT_MODULE_ADD_XP_COST 5 into an empty slot, _CONVERT_ 3 from a module
  of its line (parent), _REPLACE_ 6 otherwise; emptying a slot _REMOVE_ 1. HOI4: armour +1 = 1, with another gun
  2, with sloped armour 12.
- the module list of a slot: every module of the categories the slot allows (the turret widens the gun's), by
  category when there are several; a module the country has not researched or the role forbids is crossed out.

    python Tools/prototypes/tanks/render_designer.py [TAG] ["Design name"] [--slot special_type_slot_2] [--category tank_special_module]
"""
import argparse
import json
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402
import hoi4_tanks as ht  # noqa: E402
from hoi4_convert import get, load_localisation  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
WHITE, GOLD, RED, GREY, INK = (242, 240, 230), (247, 212, 90), (225, 80, 60), (150, 150, 150), (52, 40, 28)
ADD_XP, REPLACE_XP, CONVERT_XP, REMOVE_XP = 5, 6, 3, 1  # NDefines.NProduction EQUIPMENT_MODULE_*_XP_COST
ROLES = [("armor", None, 6), ("anti_tank", "Tank Destroyer", 0), ("artillery", "Artillery", 1), ("anti_air", "Anti-Air", 2)]
# the gui's pos_custom_module_slot_window_N of each slot (equipment_modules container)
SLOT_POS = {"turret_type_slot": (1, 1), "main_armament_slot": (74, 1), "suspension_type_slot": (1, 300),
            "armor_type_slot": (74, 300), "engine_type_slot": (147, 300), "special_type_slot_1": (147, 1),
            "special_type_slot_2": (220, 1), "special_type_slot_3": (293, 1), "special_type_slot_4": (366, 1)}

sprites = None


def frames(name):
    return gui.sprite_frames(HOI4, sprites, name)


def spr(name, frame=0):
    f = frames(name)
    return f[min(frame, len(f) - 1)] if f else None


def font(size):
    return ImageFont.truetype(str(DATA / "gfx" / "fonts" / "Oswald.ttf"), size)


def nine(name, w, h):
    """corneredTileSpriteType: corners fixed, edges and middle stretched."""
    src = spr(name)
    bx, by = sprites[name]["border"] or (8, 8)
    out = Image.new("RGBA", (w, h))
    xs = [(0, bx, 0, bx), (bx, src.width - bx, bx, w - bx), (src.width - bx, src.width, w - bx, w)]
    ys = [(0, by, 0, by), (by, src.height - by, by, h - by), (src.height - by, src.height, h - by, h)]
    for sx0, sx1, dx0, dx1 in xs:
        for sy0, sy1, dy0, dy1 in ys:
            if dx1 > dx0 and dy1 > dy0 and sx1 > sx0 and sy1 > sy0:
                out.paste(src.crop((sx0, sy0, sx1, sy1)).resize((dx1 - dx0, dy1 - dy0)), (dx0, dy0))
    return out


class Canvas:
    def __init__(self, w, h):
        self.im = Image.new("RGBA", (w, h), (40, 60, 80, 255))
        self.d = ImageDraw.Draw(self.im)

    def put(self, image, x, y, centre=False):
        if image is None:
            return
        if centre:
            x, y = x - image.width // 2, y - image.height // 2
        self.im.alpha_composite(image, (int(x), int(y)))

    def text(self, s, x, y, size=16, fill=WHITE, width=None, align="left"):
        f = font(size)
        if width is not None and align != "left":
            tw = self.d.textlength(s, font=f)
            x = x + (width - tw) / 2 if align == "center" else x + width - tw
        self.d.text((x, y), s, font=f, fill=fill)


# ---- rules ----------------------------------------------------------------------------------------------------

def role_type(data, t, role):
    """The chassis type of the design's tier for a role (light_tank_chassis_2 -> light_tank_destroyer_chassis_2)."""
    arch = data.archetype(t)
    base = data.base_of.get(arch, arch)
    for a in sorted(data.tank_archetypes):  # roles are {"armor"} for the tank, {"armor", role} for the rest
        if data.base_of.get(a, a) == base and data.roles(a) == {"armor", role}:
            return a + t[len(arch):]
    return None


def role_open(data, t, role, modules, have_types):
    rt = role_type(data, t, role)
    if rt is None or rt not in data.eq or (have_types is not None and rt not in have_types):
        return False
    for slot, m in modules.items():
        if not data.fits(rt, slot, m, {s: x for s, x in modules.items() if s != slot}):
            return False
    return data.has_role_module(rt, list(modules.values()))


def related(data, a, b):
    """Two modules of one line (one is in the other's parent chain): a conversion."""
    def chain(m):
        out = [m]
        while get(data.modules.get(out[-1], []), "parent") and len(out) < 16:
            out.append(get(data.modules[out[-1]], "parent"))
        return out
    return a in chain(b) or b in chain(a)


def module_xp(data, old, new):
    if old == new:
        return 0
    if new is None:
        return REMOVE_XP
    own = get(data.modules.get(new, []), "xp_cost")
    if own is not None:
        return int(float(own))
    return ADD_XP if old is None else CONVERT_XP if related(data, old, new) else REPLACE_XP


def design_xp(data, before, after):
    cost = 0
    for slot in set(before["modules"]) | set(after["modules"]):
        cost += module_xp(data, before["modules"].get(slot), after["modules"].get(slot))
    for u in set(before["upgrades"]) | set(after["upgrades"]):
        per = get(get(data.upgrades.get(u, []), "linear_cost") or [], "cost_by_level")
        cost += abs(after["upgrades"].get(u, 0) - before["upgrades"].get(u, 0)) * int(float(per or 1))
    return cost


def slot_categories(data, t, slot, modules):
    cats = list(data.slots(t)[slot][1])
    for other_slot, other in modules.items():  # a turret widens the gun slot
        if other_slot != slot:
            for s, _, extra in (get(data.modules.get(other, []), "allowed_module_categories") or []):
                if s == slot:
                    cats += [c for c in ht.tokens(extra) if c not in cats]
    return cats


def upgrade_cap(data, u, known):
    body = data.upgrades[u]
    cap = int(float(get(body, "max_level") or 20))
    for level, _, need in sorted(get(body, "level_requirements") or [], key=lambda x: float(x[0])):
        if get(need, "has_tech") not in known:
            return min(cap, int(float(level)) - 1)
    return cap


# ---- drawing --------------------------------------------------------------------------------------------------

STAT_COLUMNS = [
    ("Base Stats", 550, 546, [("maximum_speed", "Max Speed:", "{:.1f} km/h"), ("reliability", "Reliability:", "{:.1%}")]),
    ("Combat Stats", 723, 719, [("soft_attack", "Soft Attack:", "{:.1f}"), ("hard_attack", "Hard Attack:", "{:.1f}"),
                                ("ap_attack", "Piercing:", "{:.1f}"), ("hardness", "Hardness:", "{:.1%}"),
                                ("armor_value", "Armor:", "{:.1f}"), ("breakthrough", "Breakthrough:", "{:.1f}"),
                                ("defense", "Defense:", "{:.1f}"), ("air_attack", "Air Attack:", "{:.1f}")]),
    ("Misc. Stats", 898, 892, [("fuel_consumption", "Fuel Usage:", "{:.2f}")]),
]


def draw_frame(c, data, loc, design, before, xp_have):
    c.put(spr("GFX_tank_designer_popup_bg"), 0, 0)
    c.text("TANK DESIGNER", 335, 4, 26, WHITE, 400, "center")
    c.put(spr("GFX_closebutton"), 1091 - 44, 6)
    c.put(spr("GFX_equip_overview_button"), 1091 - 97, 4)
    # stats paper (info at 536, 13)
    st, was = data.stats(design["type"], design["modules"], design["upgrades"]), data.stats(before["type"], before["modules"], before["upgrades"])
    for title, lx, gx, rows in STAT_COLUMNS:
        c.text(title, lx, 45, 19, INK)
        for i, (key, label, fmt) in enumerate(rows):
            y = 68 + i * 20
            c.text(label, gx + 5, y + 2, 14, INK)
            c.text(fmt.format(st.get(key, 0)), gx + 5, y + 2, 14, INK, 146, "right")
            if abs(st.get(key, 0) - was.get(key, 0)) > 1e-6:
                up = st.get(key, 0) > was.get(key, 0)
                good = up != (key in ("build_cost_ic", "fuel_consumption"))
                c.put(Image.open(DATA / "gfx/interface/production" / f"stat_{'up' if up else 'down'}_{'good' if good else 'bad'}.png").convert("RGBA"), gx + 153, y + 6)
    # 3d view (no models here: the design's picture)
    c.put(nine("GFX_division_3d_bg", 524, 229), 538, 263)
    c.put(spr("GFX_button_123x34"), 930, 270)
    c.text("Select Model", 930, 277, 15, WHITE, 123, "center")
    # bottom bar
    c.put(spr("GFX_button_reset_123x34"), 10, 502)
    c.text("Reset", 10, 509, 16, WHITE, 123, "center")
    for name, x in (("GFX_designer_button_duplicate_strip", 145), ("GFX_designer_button_auto_strip", 175), ("GFX_designer_button_upgrade_strip", 205)):
        c.put(spr(name), x, 504)
    c.put(spr("GFX_generic_checkbox3"), 240, 508)
    c.put(spr("GFX_generic_box_smallest"), 298, 507)
    c.put(spr("GFX_army_experience"), 312, 513)
    c.text(str(xp_have), 330, 509, 16, WHITE)
    cost = design_xp(data, before, design)
    c.put(spr("GFX_button_123x34"), 400, 502)
    c.text("Save", 407, 509, 16, WHITE, 50, "right")
    c.put(spr("GFX_army_experience"), 461, 513)
    c.text(str(cost), 477, 509, 16, GOLD if cost <= xp_have else WHITE)
    c.put(spr("GFX_resources_bg"), 540, 501)
    res = dict(ht.stats_of(get(data.eq.get(design["type"], []), "resources") or get(data.eq.get(data.archetype(design["type"]), []), "resources")))
    c.text(" ".join(f"{int(v)} {k}" for k, v in res.items()), 548, 509, 16, WHITE)
    c.text(f"Production Cost: {st['build_cost_ic']:.2f}", 850, 509, 16, WHITE, 210, "right")
    return cost


def draw_main(data, loc, tag, design, before, known, have_types, have_modules, roles_open=False):
    c = Canvas(1092, 553)
    draw_frame(c, data, loc, design, before, 0)
    t, arch = design["type"], data.archetype(design["type"])
    base = data.base_of.get(arch, arch)
    # name and role dropdowns
    c.put(nine("GFX_generic_background", 285, 30), 20, 60)
    c.put(spr("GFX_tank_design_icon"), 25, 61)
    c.text(design["name"], 55, 64, 16)
    c.put(spr("GFX_generic_checkbox3", 1), 310, 63)
    c.put(nine("GFX_equipment_designer_equipment_icon_bg", 154, 56), 340, 68)
    pic = spr(design.get("sprite") or "")
    c.put(pic, 340 + 77, 68 + 28, centre=True)
    c.put(nine("GFX_generic_background", 285, 40), 20, 95)
    role = next(r for r in ROLES if data.roles(arch) == {"armor", r[0]})
    c.put(spr("GFX_land_equipment_role_icons", role[2]), 24, 97)
    c.text(role[1] or loc.get(base, base), 68, 104, 16)
    c.put(spr("GFX_expand_button"), 305 - 25 + 20, 105)
    # module area (13, 146)
    c.put(nine("GFX_tiled_window_transparent", 512, 350), 13, 146)
    c.put(spr("GFX_generic_tank_blueprint_background"), 16, 196)
    # the blueprint: the role chassis' drawing, the country's own where it has one (GFX_TM_<chassis>_<slot> is the
    # slot's part of it, lit while the pointer is on the slot)
    c.put(spr(f"GFX_TC_{arch}_{tag.lower()}") or spr(f"GFX_TC_{arch}"), 16, 196)
    c.text(loc.get(data.base_of.get(arch, arch) + t[len(arch):], t), 20, 204, 14, WHITE, 500, "center")
    for slot, (px, py) in SLOT_POS.items():
        if slot not in data.slots(t):
            continue
        x, y = 13 + px, 146 + py
        c.put(spr("GFX_equipment_module_bg"), x, y)
        m = design["modules"].get(slot)
        c.put(spr(f"GFX_EMI_{m}") if m else spr("GFX_EMSI_empty"), x + 38, y + 23, centre=True)
    for u, (cx, dec, inc, name_x, level_x) in (("tank_nsb_engine_upgrade", (220, 90, 150, 91, 122)), ("tank_nsb_armor_upgrade", (380, 36, 96, 37, 68))):
        x, y = 13 + cx, 146 + 297
        c.put(spr("GFX_naval_decrease_amount"), x + dec, y + 17)
        c.put(spr("GFX_naval_increase_amount"), x + inc, y + 17)
        c.text("Engine" if "engine" in u else "Armor", x + name_x, y + 1, 16, WHITE, 90, "center")
        level, old = design["upgrades"].get(u, 0), before["upgrades"].get(u, 0)
        c.text(str(level), x + level_x, y + 22, 16, GOLD if level != old else WHITE, 28, "center")
        print(f"  {u}: level {level}, the country's technologies allow up to {upgrade_cap(data, u, known)}")
    c.put(spr("GFX_role_icon_bg"), 465, 143)
    c.put(spr("GFX_niche_icon_strip"), 474, 150)
    c.put(spr("GFX_preset_button_save"), 18, 380)
    c.put(spr("GFX_preset_button_open"), 18, 412)
    c.put(spr("GFX_idea_slot_tank_manufacturer"), 461, 382)
    if roles_open:  # expanded_window: tank_designer_role_entry 277 x 50
        c.put(nine("GFX_generic_background", 285, 8 + 4 * 54), 20, 137)
        for i, (r, name, frame) in enumerate(ROLES):
            y = 141 + i * 54
            c.put(nine("GFX_mini_tooltip", 277, 50), 24, y)
            c.put(spr("GFX_land_equipment_role_icons", frame), 28, y + 7)
            ok = role_open(data, t, r, design["modules"], have_types)
            c.text(name or loc.get(base, base), 68, y + 12, 16, GOLD if r == role[0] else WHITE if ok else RED)
            if not ok and r != role[0]:
                c.put(spr("GFX_role_forbidden"), 24 + 247, y + 17)
    return c.im


def draw_modules(data, loc, design, before, slot, category, have_modules):
    c = Canvas(1092, 553)
    t = design["type"]
    draw_frame(c, data, loc, design, before, 0)
    c.put(nine("GFX_tiled_window_1b_border", 538, 464), 2, 40)
    c.put(spr("GFX_equipment_module_bg"), 19, 58)
    m = design["modules"].get(slot)
    c.put(spr(f"GFX_EMI_{m}") if m else None, 58, 82, centre=True)
    c.text("Module Slot:", 100, 62, 16, GOLD)
    c.text(loc.get(f"EQ_MOD_SLOT_{slot}_TITLE", slot), 196, 62, 16)
    c.text("Select a Module:", 100, 84, 16)
    c.put(spr("GFX_button_123x34"), 392, 63)
    c.text("Back", 392, 70, 16, WHITE, 123, "center")
    cats = slot_categories(data, t, slot, design["modules"])
    entries = []
    if category is None and len(cats) > 1:
        entries = [(f"GFX_EMI_{cat}", loc.get(f"EQ_MOD_CAT_{cat}_TITLE", cat), None, True) for cat in cats]
    else:
        for name, body in data.modules.items():
            if get(body, "category") != (category or cats[0]) or name not in have_modules:
                continue  # HOI4 lists what the country has researched
            others = {s: x for s, x in design["modules"].items() if s != slot}
            ok = data.fits(t, slot, name, others)
            xp = module_xp(data, before["modules"].get(slot), name)
            entries.append((f"GFX_EMI_{name}", loc.get(name, name), xp, ok))
    for i, (icon, name, xp, ok) in enumerate(entries):
        x, y = 19 + (i % 2) * 247, 110 + (i // 2) * 69
        c.put(nine("GFX_mini_tooltip", 244, 66), x, y)
        c.put(spr(icon), x + 6 + 38, y + 12 + 21, centre=True)
        c.text(name, x + 85, y + (4 if xp is not None else 12), 16)
        if xp is not None:
            c.text(f"Costs  *{xp} to replace" if before["modules"].get(slot) else f"Costs  *{xp} to add", x + 85, y + 40, 14)
        if not ok:
            c.put(spr("GFX_module_requirements", 0), x + 5, y + 5)
    return c.im


def main():
    global sprites
    ap = argparse.ArgumentParser()
    ap.add_argument("tag", nargs="?", default="GER")
    ap.add_argument("design", nargs="?", default="Panzer II")
    ap.add_argument("--slot", default="special_type_slot_2")
    ap.add_argument("--category", default="tank_special_module")
    args = ap.parse_args()
    sprites = gui.load_sprites(HOI4)
    loc = load_localisation(HOI4 / "localisation" / "english")
    data = ht.TankData(HOI4)
    cat = json.loads((DATA / "common" / "hoi4_equipment.json5").read_text(encoding="utf-8").split("\n", 1)[1])
    entry = cat["equipment"][f"{args.tag}:{args.design}"]
    before = {"name": args.design, "sprite": entry.get("sprite"), **entry["design"]}
    # what the country starts with (its 1936 technologies)
    techs = json.loads((DATA / "common" / "hoi4_technologies.json5").read_text(encoding="utf-8").split("\n", 1)[1]) \
        if (DATA / "common" / "hoi4_technologies.json5").read_text(encoding="utf-8").startswith("//") else None
    known = set()
    if techs:
        start = techs.get("start", {}).get(args.tag) or techs.get("countries", {}).get(args.tag) or []
        known = set(start if isinstance(start, list) else start.get("technologies", []))
    if not known:
        print("  (no start technologies found for the country: every module and chassis counts as researched)")
        known = set(data.tech_equipment) | set(data.tech_modules)
    have_types, have_modules = data.unlocked(known)

    design = json.loads(json.dumps(before))
    design["upgrades"]["tank_nsb_armor_upgrade"] = 4
    st = data.stats(design["type"], design["modules"], design["upgrades"])
    print(f"{args.tag} {args.design}, armour 4:")
    hoi4 = {"maximum_speed": 8.5, "reliability": 0.895, "soft_attack": 15.7, "hard_attack": 5.2, "ap_attack": 20.0,
            "hardness": 0.8, "armor_value": 28.5, "defense": 2.3, "fuel_consumption": 2.15}
    mio = {"armor_value": 0.95, "defense": 0.95}  # the Daimler-Benz organisation's initial trait in that game
    for k, v in hoi4.items():
        ours = st[k] * mio.get(k, 1)
        print(f"  {k:18} ours {ours:8.3f}  HOI4 {v:8.3f}  {'ok' if abs(ours - v) < 0.06 else 'DIFFERS'}{'  (with the organisation -5%)' if k in mio else ''}")
    print("  roles:", {r: role_open(data, design["type"], r, design["modules"], have_types) for r, _, _ in ROLES},
          "(the auto cannon allows no other role)")
    print("  army experience: armour +1 =", design_xp(data, before, design), "(HOI4 1)")
    d2 = json.loads(json.dumps(design)); d2["modules"]["main_armament_slot"] = "tank_close_support_gun"
    print("  ... and the close support gun =", design_xp(data, before, d2), "(HOI4 2)")
    st2 = data.stats(d2["type"], d2["modules"], d2["upgrades"])
    print(f"      soft attack {st2['soft_attack']:.2f} (HOI4 23.1), piercing {st2['ap_attack']:.1f} (HOI4 10.0), "
          f"speed {st2['maximum_speed']:.2f} (HOI4 8.3)")
    print("      roles:", {r: role_open(data, d2["type"], r, d2["modules"], have_types) for r, _, _ in ROLES},
          "(HOI4: artillery open, tank destroyer and anti-air closed)")
    d3 = json.loads(json.dumps(d2)); d3["modules"]["special_type_slot_2"] = "sloped_armor"
    print("  ... and sloped armour =", design_xp(data, before, d3), "(HOI4 12)")
    for m, want in (("additional_machine_guns", 1), ("fuel_drums", 3), ("sloped_armor", 10), ("tank_diesel_engine", 6)):
        if m in data.modules:
            print(f"  {m}: {module_xp(data, 'x', m)} (HOI4 {want})")

    draw_main(data, loc, args.tag, design, before, known, have_types, have_modules).save(OUT / f"designer_{args.tag}_main.png")
    draw_main(data, loc, args.tag, design, before, known, have_types, have_modules, roles_open=True).save(OUT / f"designer_{args.tag}_roles.png")
    draw_modules(data, loc, d2, before, args.slot, None, have_modules).save(OUT / f"designer_{args.tag}_categories.png")
    draw_modules(data, loc, d2, before, args.slot, args.category, have_modules).save(OUT / f"designer_{args.tag}_modules.png")
    print("wrote designer_*.png")


if __name__ == "__main__":
    main()
