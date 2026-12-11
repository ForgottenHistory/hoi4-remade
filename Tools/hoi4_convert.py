"""
HOI4 -> Archon data converter.

Reads map/state/country data from a local Hearts of Iron IV install and writes an
Archon-format data directory (same layout as Assets/Archon-Engine/Template-Data).

The output is derived from game files you own; it's meant for local engine testing
and is gitignored. Do not redistribute it.

Usage:
    python Tools/hoi4_convert.py [--hoi4 PATH] [--out PATH] [--only STAGE,...]

A full run clears the output and writes every stage. --only writes just those stages over the existing output
(files a stage no longer writes stay: run it whole now and then). The stages (STAGES):
    map      provinces, states, countries, localisation, terrain, map images, regions, weather, railways, ports,
             the terrain shader's textures and style, the template data the StarterKit needs
    units    the 1936 land armies (oob_1936, unit types) and their counters
    gfx      the screens' sprites (unit panel, production, research, focus, politics, top bar...)
    scripts  focus trees, events, decisions, on_actions (Lua and their texts)
    data     country stats, ideas and laws, politics, characters and advisors, doctrines, diplomacy, cosmetic tags,
             commanders, technologies, tech sharing, AI strategies, game rules
    models   the land units' 3D models (gfx/models: glTF, their textures, entities.json5; Tools/hoi4_models.py)
After scripts, data or gfx, the scripted localisation the texts call, the scripted effects and triggers the scripts
call and the rename texts are written again (they read what the stages wrote).
What every stage reads (localisation, provinces, states, countries) is read each run. Each stage's time is
printed at the end.
"""
import argparse
import filecmp
import copy
import json
import colorsys
import os
import re
import shutil
import struct
import sys
from pathlib import Path

import numpy as np
from PIL import Image

DEFAULT_HOI4 = r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV"
PROJECT_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_OUT = PROJECT_ROOT / "Hoi4Data"
TEMPLATE = PROJECT_ROOT / "Assets" / "Archon-Engine" / "Template-Data"

# HOI4 province terrain -> Archon terrain category (color, movement cost, water)
TERRAIN = {
    "ocean":    ((8, 31, 130),    1.0, True),
    "lakes":    ((55, 90, 220),   1.0, True),
    "plains":   ((200, 214, 107), 1.0, False),
    "forest":   ((42, 85, 22),    1.5, False),
    "hills":    ((120, 140, 60),  1.5, False),
    "mountain": ((95, 70, 45),    2.0, False),
    "desert":   ((206, 169, 99),  1.05, False),
    "jungle":   ((0, 110, 40),    1.5, False),
    "marsh":    ((75, 147, 174),  2.0, False),
    "urban":    ((150, 150, 150), 1.0, False),
    "unknown":  ((200, 214, 107), 1.0, False),
    # Engine falls back to these names by key; keep them defined.
    "grasslands": ((86, 124, 27), 1.0, False),
}


# ---------------------------------------------------------------------------
# Minimal Paradox script parser
# ---------------------------------------------------------------------------
_TOKEN_RE = re.compile(r'"(?:[^"\\]|\\.)*"|[{}]|<=|>=|!=|[=<>]|[^\s{}=<>"#]+|#[^\n]*')


def parse_pdx(text):
    """Parse Paradox script into a list of (key, op, value) tuples. Blocks become lists."""
    tokens = [t for t in _TOKEN_RE.findall(text) if not t.startswith("#")]
    pos = 0

    def unq(t):
        return t[1:-1] if len(t) >= 2 and t[0] == '"' and t[-1] == '"' else t

    def parse_block():
        nonlocal pos
        items = []
        while pos < len(tokens):
            t = tokens[pos]
            if t == "}":
                pos += 1
                return items
            if t == "{":  # anonymous block
                pos += 1
                items.append((None, None, parse_block()))
                continue
            # key [op value] or bare value
            if pos + 1 < len(tokens) and tokens[pos + 1] in ("=", "<", ">", "<=", ">=", "!="):
                key, op = unq(t), tokens[pos + 1]
                pos += 2
                if pos >= len(tokens):
                    break
                v = tokens[pos]
                if v == "{":
                    pos += 1
                    items.append((key, op, parse_block()))
                else:
                    pos += 1
                    # color = rgb { ... } / hsv { ... }
                    if pos < len(tokens) and tokens[pos] == "{" and v.lower() in ("rgb", "hsv", "hsv360"):
                        pos += 1
                        items.append((key, op, (v.lower(), parse_block())))
                    else:
                        items.append((key, op, unq(v)))
            else:
                pos += 1
                items.append((None, None, unq(t)))
        return items

    items = parse_block()
    # a file's script constants (@timer = 30 at the top): their uses are replaced by the value, and the definitions
    # dropped (HOI4 keeps them to their file)
    consts = {k: v for k, _, v in items if isinstance(k, str) and k.startswith("@") and isinstance(v, str)}
    if not consts:
        return items

    def fill(block):
        out = []
        for k, op, v in block:
            if isinstance(k, str) and k in consts:
                continue
            if isinstance(v, list):
                v = fill(v)
            elif isinstance(v, str) and v in consts:
                v = consts[v]
            out.append((k, op, v))
        return out

    return fill(items)


def get(items, key, default=None):
    for k, _, v in items:
        if k == key:
            return v
    return default


def get_all(items, key):
    return [v for k, _, v in items if k == key]


def values(items):
    return [v for k, _, v in items if k is None and isinstance(v, str)]


def read_text(path):
    return Path(path).read_text(encoding="utf-8-sig", errors="replace")


def parse_color(v):
    """Returns (r,g,b) 0-255 or None."""
    space = "rgb"
    if isinstance(v, tuple):
        space, v = v
    if not isinstance(v, list):
        return None
    nums = []
    for x in values(v):
        try:
            nums.append(float(x))
        except ValueError:
            pass
    if len(nums) < 3:
        return None
    if space == "hsv":
        r, g, b = colorsys.hsv_to_rgb(*nums[:3])
        return tuple(int(round(c * 255)) for c in (r, g, b))
    if space == "hsv360":
        r, g, b = colorsys.hsv_to_rgb(nums[0] / 360, nums[1] / 100, nums[2] / 100)
        return tuple(int(round(c * 255)) for c in (r, g, b))
    if all(c <= 1.0 for c in nums[:3]) and any(c != int(c) for c in nums[:3]):
        return tuple(int(round(c * 255)) for c in nums[:3])
    return tuple(int(max(0, min(255, c))) for c in nums[:3])


def load_localisation(loc_dir):
    loc = {}
    line_re = re.compile(r'^\s*([A-Za-z0-9_.\-]+):\d*\s*"(.*)"\s*(?:#.*)?$')
    for f in Path(loc_dir).rglob("*_l_english.yml"):
        for line in read_text(f).splitlines():
            m = line_re.match(line)
            if m:
                loc[m.group(1)] = m.group(2)
    return loc


def yml_escape(s):
    return s.replace('"', "'")


def safe_filename(s):
    return re.sub(r'[^A-Za-z0-9_\-]', "_", s)


# ---------------------------------------------------------------------------
# Conversion
# ---------------------------------------------------------------------------
def clear_output(out: Path):
    """Delete everything under out, file by file. The Unity editor keeps some files open (the
    label font), and on Windows those can't be deleted: they are left in place and replaced
    later only if their content changes (copy_if_changed). A plain rmtree stopped halfway."""
    locked = []
    for path in sorted(out.rglob("*"), key=lambda p: len(p.parts), reverse=True):
        try:
            if path.is_dir():
                path.rmdir()
            else:
                path.unlink()
        except PermissionError:
            locked.append(path)
        except OSError:
            pass  # directory still holding a locked file
    if locked:
        print(f"Kept {len(locked)} file(s) in use by another program: {', '.join(p.name for p in locked)}")


def copy_if_changed(src: Path, dst: Path):
    """copy2, skipped when dst already has the same content (it may be locked, see clear_output)."""
    if dst.exists() and filecmp.cmp(src, dst, shallow=False):
        return
    try:
        shutil.copy2(src, dst)
    except PermissionError:
        sys.exit(f"{dst} is in use and changed; close the program holding it (Unity?) and run again.")


STAGES = ("map", "units", "gfx", "scripts", "data", "models")


def convert(hoi4: Path, out: Path, only=None):
    """Write the data directory: every stage (the output cleared first), or only those named (STAGES)."""
    import time
    hmap = hoi4 / "map"
    if not (hmap / "provinces.bmp").exists():
        sys.exit(f"provinces.bmp not found under {hmap}")
    unknown = set(only or ()) - set(STAGES)
    if unknown:
        sys.exit(f"unknown stage {', '.join(sorted(unknown))}: the stages are {', '.join(STAGES)}")
    if only and not (out / "map" / "default.json5").exists():
        sys.exit(f"--only needs the output of a full run in {out} first")
    stages = set(only) if only else set(STAGES)
    started, timing = time.perf_counter(), []

    def stage_done(name, since):
        timing.append((name, time.perf_counter() - since))
        return time.perf_counter()

    if out.exists() and not only:
        # Preserve nothing: caches (.pixels/.adjacency) are tied to the old images anyway.
        clear_output(out)
    (out / "map").mkdir(parents=True, exist_ok=True)

    loc = load_localisation(hoi4 / "localisation" / "english")
    print(f"Localisation keys: {len(loc)}")
    COSMETIC.update(start_cosmetic_tags(hoi4))
    COSMETIC_ALL.update(cosmetic_tags(hoi4))
    print(f"Cosmetic tags: {len(COSMETIC_ALL)}, {len(COSMETIC)} at the start")

    # --- definition.csv ----------------------------------------------------
    provinces = []  # (id, r, g, b, type, terrain)
    for line in read_text(hmap / "definition.csv").splitlines():
        p = line.strip().split(";")
        if len(p) < 7:
            continue
        try:
            pid = int(p[0])
        except ValueError:
            continue
        if pid <= 0:
            continue
        provinces.append((pid, int(p[1]), int(p[2]), int(p[3]), p[4].strip(), p[6].strip()))
    print(f"Provinces: {len(provinces)}")

    # --- states --------------------------------------------------------------
    province_state = {}   # pid -> state id
    province_owner = {}   # pid -> (owner, controller)
    state_names = {}      # state id -> display name
    impassable_states = set()
    vp_names = {}         # pid -> name
    state_top_vp = {}     # state id -> (value, pid) of its biggest victory point (the state's main city)
    owner_manpower = {}   # (tag, is core) -> summed state manpower (HOI4 recruitable manpower)
    for f in sorted((hoi4 / "history" / "states").glob("*.txt")):
        root = parse_pdx(read_text(f))
        st = get(root, "state")
        if not isinstance(st, list):
            continue
        sid = int(get(st, "id", 0))
        if get(st, "impassable") == "yes":
            impassable_states.add(sid)
        name_key = get(st, "name", "")
        state_names[sid] = loc.get(name_key, name_key)
        hist = get(st, "history", [])
        owner = get(hist, "owner") if isinstance(hist, list) else None
        if owner:
            try:
                # Core and non-core population apart: HOI4 recruits only a fraction of non-core states
                cores = {v for k, _, v in hist if k == "add_core_of"} if isinstance(hist, list) else set()
                key = (owner, owner in cores)
                owner_manpower[key] = owner_manpower.get(key, 0) + int(float(get(st, "manpower", 0)))
            except ValueError:
                pass
        controller = owner
        if isinstance(hist, list):
            for vp in get_all(hist, "victory_points"):
                vals = values(vp) if isinstance(vp, list) else []
                if vals:
                    vp_pid = int(vals[0])
                    try:
                        vp_value = float(vals[1]) if len(vals) > 1 else 0.0
                    except ValueError:
                        vp_value = 0.0
                    if sid not in state_top_vp or vp_value > state_top_vp[sid][0]:
                        state_top_vp[sid] = (vp_value, vp_pid)
                    n = loc.get(f"VICTORY_POINTS_{vp_pid}")
                    if n:
                        vp_names[vp_pid] = n
            # Explicit controller overrides (e.g. set_province_controller) are rare at 1936 start
            for k, _, v in hist:
                if k == "controller" and isinstance(v, str):
                    controller = v
        provs = get(st, "provinces", [])
        for pv in values(provs) if isinstance(provs, list) else []:
            pid = int(pv)
            province_state[pid] = sid
            if owner:
                province_owner[pid] = (owner, controller)
    print(f"States: {len(state_names)}, owned provinces: {len(province_owner)}")

    # --- countries -----------------------------------------------------------
    tags = {}  # tag -> country file rel path
    for line in read_text(hoi4 / "common" / "country_tags" / "00_countries.txt").splitlines():
        m = re.match(r'^\s*([A-Z0-9]{3})\s*=\s*"([^"]+)"', line)
        if m:
            tags[m.group(1)] = m.group(2)
    # HOI4's dynamic tags (zz_dynamic_countries.txt: D01, D02...), the countries a civil war splits off: the first
    # DYNAMIC_TAGS of them, as countries with no land or history until a civil war gives them some (Hoi4CivilWars)
    dynamic_file = hoi4 / "common" / "country_tags" / "zz_dynamic_countries.txt"
    if dynamic_file.exists():
        n = 0
        for line in read_text(dynamic_file).splitlines():
            m = re.match(r'^\s*(D[0-9]{2})\s*=\s*"([^"]+)"', line)
            if m and n < DYNAMIC_TAGS:
                tags[m.group(1)] = m.group(2)
                n += 1

    colors_root = parse_pdx(read_text(hoi4 / "common" / "countries" / "colors.txt"))
    color_override = {k: parse_color(get(v, "color")) for k, _, v in colors_root if isinstance(v, list)}
    # a cosmetic tag's own colour (common/countries/cosmetic.txt: RAJ_UK red, like the British Empire's)
    cosmetic_file = hoi4 / "common" / "countries" / "cosmetic.txt"
    if cosmetic_file.exists():
        cosmetic_colors = {k: parse_color(get(v, "color")) for k, _, v in parse_pdx(read_text(cosmetic_file)) if isinstance(v, list)}
        for tag, cos in COSMETIC.items():
            if cosmetic_colors.get(cos):
                BASE_COLORS[tag] = color_override.get(tag)   # its own, once the cosmetic tag is dropped (filled below)
                color_override[tag] = cosmetic_colors[cos]

    ruling_party = {}
    capitals = {}  # tag -> capital province (top victory point of the capital state)
    country_stats = {}  # tag -> {stability, war_support, conscription} (top-level set_*, else the first nested one)

    # Mobilisation laws: law -> conscription factor (common/ideas/_manpower.txt)
    conscription_of = {}
    mp_file = hoi4 / "common" / "ideas" / "_manpower.txt"
    if mp_file.exists():
        laws = get(get(parse_pdx(read_text(mp_file)), "ideas", []), "mobilization_laws", [])
        for law, _, body in laws if isinstance(laws, list) else []:
            if isinstance(body, list):
                mod = get(body, "modifier")
                c = get(mod, "conscription") if isinstance(mod, list) else None
                try:
                    if law and c is not None:
                        conscription_of[law] = float(c)
                except ValueError:
                    pass

    def country_law(items):
        # add_ideas at the top level first (the 1936 start), then anywhere
        for k, _, v in items:
            if k == "add_ideas":
                for idea in (values(v) if isinstance(v, list) else [v]):
                    if idea in conscription_of:
                        return idea
        for _, _, v in items:
            if isinstance(v, list):
                r = country_law(v)
                if r:
                    return r
        return None

    def first_value(items, key):
        v = get(items, key)
        if v is not None and not isinstance(v, list):
            return v
        for _, _, sub in items:
            if isinstance(sub, list):
                r = first_value(sub, key)
                if r is not None:
                    return r
        return None
    for f in (hoi4 / "history" / "countries").glob("*.txt"):
        tag = f.name[:3]
        root = parse_pdx(read_text(f))
        try:
            cap_state = int(get(root, "capital"))
        except (TypeError, ValueError):
            cap_state = None
        if cap_state is not None:
            if cap_state in state_top_vp:
                capitals[tag] = state_top_vp[cap_state][1]
            else:
                state_provs = sorted(pid for pid, sid in province_state.items() if sid == cap_state)
                if state_provs:
                    capitals[tag] = state_provs[0]
        pol = get(root, "set_politics")
        if isinstance(pol, list):
            ruling_party[tag] = get(pol, "ruling_party")
        stats = {}
        for key, out_key in (("set_stability", "stability"), ("set_war_support", "war_support")):
            v = first_value(root, key)
            try:
                stats[out_key] = round(float(v), 3) if v is not None else 0.5
            except ValueError:
                stats[out_key] = 0.5
        law = country_law(root) or "volunteer_only"
        stats["conscription"] = conscription_of.get(law, 0.015)
        country_stats[tag] = stats

    (out / "common" / "countries").mkdir(parents=True, exist_ok=True)
    (out / "common" / "country_tags").mkdir(parents=True, exist_ok=True)
    tag_lines = ["# Generated from HOI4 common/country_tags/00_countries.txt"]
    country_loc = ["\ufeffl_english:"]
    for tag, rel in tags.items():
        cfile = hoi4 / "common" / rel
        color, gfx = None, "western_european_gfx"
        if cfile.exists():
            croot = parse_pdx(read_text(cfile))
            color = parse_color(get(croot, "color"))
            gfx = get(croot, "graphical_culture", gfx)
        if tag in BASE_COLORS:
            BASE_COLORS[tag] = BASE_COLORS[tag] or color or (128, 128, 128)
        color = color_override.get(tag) or color or (128, 128, 128)
        fname = f"{tag}.json5"
        tag_lines.append(f'{tag} = "countries/{fname}"')
        (out / "common" / "countries" / fname).write_text(
            f'{{\n  tag: "{tag}",\n  graphical_culture: "{gfx}",\n  color: [{color[0]}, {color[1]}, {color[2]}]\n}}\n',
            encoding="utf-8")

        party = ruling_party.get(tag) or "neutrality"
        names = country_names(loc, tag, COSMETIC.get(tag))   # the start cosmetic tag's first (British Raj)
        name = names.get(party) or names[""]
        adj = names.get(f"{party}_adj") or names["adj"]
        country_loc.append(f' {tag}:0 "{yml_escape(name)}"')
        country_loc.append(f' {tag}_ADJ:0 "{yml_escape(adj)}"')
    (out / "common" / "country_tags" / "00_countries.txt").write_text("\n".join(tag_lines) + "\n", encoding="utf-8")
    print(f"Countries: {len(tags)}")

    import hoi4_focus   # the Lua translator's characters (scopes like character("BEL_albert_deveze")), for every stage
    hoi4_focus.load_characters(hoi4)
    t = stage_done("shared", started)   # what every stage reads: localisation, provinces, states, countries

    if "map" in stages:
        write_map_texts(hoi4, out, hmap, loc, provinces, province_state, province_owner, impassable_states, capitals,
                        vp_names, state_names, country_loc)
        write_victory_points(hoi4, out, loc, vp_names)
    if stages & {"map", "gfx"}:   # the state view (gfx) wants the state centres, from the province map
        size, state_centers = convert_map_images(hoi4, out, hmap, provinces, province_state, impassable_states,
                                                 write="map" in stages)
    if "map" in stages:
        (out / "map" / "default.json5").write_text(
            f'{{\n  // Generated from HOI4 map\n  "width": {size[0]},\n  "height": {size[1]},\n'
            f'  "max_provinces": {max(p[0] for p in provinces) + 1},\n'
            f'  "sea_starts": [],\n  "lake_starts": [],\n  "ocean_starts": []\n}}\n', encoding="utf-8")

        # --- carry over StarterKit-required template data ---------------------------
        # (units, buildings, UI strings, visual style) so the StarterKit game layer runs. A file already there is
        # kept: the units stage writes our own unit types over the template's (--only map must not undo them)
        def keep_existing(src_file, dst_file):
            if not Path(dst_file).exists():
                shutil.copy2(src_file, dst_file)
        for rel in ["units", "common/buildings", "localisation/english/ui_l_english.yml"]:
            src = TEMPLATE / rel
            dst = out / rel
            if src.is_dir():
                shutil.copytree(src, dst, ignore=shutil.ignore_patterns("*.meta"), dirs_exist_ok=True,
                                copy_function=keep_existing)
            elif src.exists():
                dst.parent.mkdir(parents=True, exist_ok=True)
                keep_existing(src, dst)
        # HOI4 visual style data for the GAME terrain shader
        shutil.copy2(Path(__file__).with_name("hoi4_visual_style.json5"), out / "map" / "visual_style.json5")
        # Map label font (OFL; see Tools/fonts/OFL.txt)
        (out / "gfx" / "fonts").mkdir(parents=True, exist_ok=True)
        for font in Path(__file__).with_name("fonts").glob("*.ttf"):
            copy_if_changed(font, out / "gfx" / "fonts" / font.name)
        t = stage_done("map", t)

    write_dlc(out)
    tag_ruling = {tag: ruling_party.get(tag) or "neutrality" for tag in tags}
    if stages & {"units", "gfx"}:   # the screens (gfx) draw the armies' equipment and sub-units
        # 1936 land armies (after the template copy: our unit types replace the template infantry)
        oob_countries, main_types, land_subs = convert_oob(hoi4, out, {o for o, _ in province_owner.values()}, ruling_party)
    if "units" in stages:
        write_navy(hoi4, out, {o for o, _ in province_owner.values()}, loc)
        convert_counter_gfx(hoi4, out, {tag: c["ideology"] for tag, c in oob_countries.items()}, main_types)
        t = stage_done("units", t)
    if "scripts" in stages:
        focus_lua = write_focus_trees(hoi4, out)
        focus_lua += "\n" + write_events(hoi4, out, loc)     # ideas the events add go to hoi4_ideas.json5 too
        focus_lua += "\n" + write_decisions(hoi4, out, loc)  # and those decisions add
        import hoi4_on_actions
        print(f"on_actions: {hoi4_on_actions.write(hoi4, out)} entries")
        import hoi4_tag_aliases
        print(f"tag aliases: {hoi4_tag_aliases.write(hoi4, out)}")
        t = stage_done("scripts", t)
    else:   # the scripts a run wrote before: the ideas they name
        focus_lua = "\n".join(f.read_text(encoding="utf-8") for sub in ("focus", "events", "decisions")
                              for f in sorted((out / "common" / sub).glob("*.lua")))
    if "data" in stages:
        write_country_stats(out, tags, country_stats, owner_manpower, ruling_party)
        # (the game rules are written last: they count the rule checks of everything else)
        # the AI's tuning values (Docs/ai-settings.md): the master copy, hot reloaded from the output in play
        (out / "common").mkdir(parents=True, exist_ok=True)
        shutil.copy2(Path(__file__).with_name("hoi4_ai.json5"), out / "common" / "hoi4_ai.json5")
        idea_categories, spirit_categories = write_idea_categories(hoi4, out, loc)
        write_country_economy(hoi4, out, tags, focus_lua, loc, spirit_categories)
        write_stability(hoi4, out, loc)
        write_dynamic_modifiers(hoi4, out, loc)
        write_modifier_text(hoi4, out, loc)
        write_politics(hoi4, out, tags, loc)
        from hoi4_characters import write_characters
        write_characters(hoi4, out, tags, loc)  # every character, roles, leader traits, who each country starts with
        from hoi4_doctrines import write_doctrines
        write_doctrines(hoi4, out, tags, loc)   # grand doctrines, tracks, subdoctrines, what each gives, who starts with which
        from hoi4_diplomacy import write_diplomacy
        write_diplomacy(hoi4, out, tags, loc)   # factions, subjects, pacts and the rules (Docs/diplomacy.md)
        write_cosmetic(hoi4, out, loc)          # cosmetic tags: names, colours (Hoi4Cosmetic)
        write_commanders(hoi4, out, tags, loc)
        write_leader_traits(hoi4, out, loc)
        write_technologies(hoi4, out, tags, loc)
        write_tech_sharing(hoi4, out, tags, loc)   # research sharing groups, who starts in which
        write_ai_strategies(hoi4, out)             # the AI's war strategies: conquer, declare_war, antagonize
        write_ai_strategy_plans(hoi4, out)         # the AI's courses: historical or chosen plans, focus lists
        write_game_rules(hoi4, out, loc)           # each rule's options, and how often the converted scripts ask it
        t = stage_done("data", t)
    if "gfx" in stages:   # after data: the tech tree reads the technologies, the politics screen the idea slots
        convert_unit_panel(hoi4, out, main_types)
        convert_army_cards(hoi4, out)
        convert_leader_select(hoi4, out)
        convert_battleplan_gfx(hoi4, out)
        convert_peace_gfx(hoi4, out)
        convert_production_gfx(hoi4, out, oob_countries)
        convert_research_gfx(hoi4, out)
        convert_construction_gfx(hoi4, out)
        convert_deployment_gfx(hoi4, out)
        convert_designer_gfx(hoi4, out, land_subs)
        convert_tank_designer_gfx(hoi4, out)
        convert_front_line(hoi4, out)
        convert_state_view(hoi4, out, state_centers, tag_ruling)
        convert_move_arrow(hoi4, out)
        convert_politics_gfx(hoi4, out, write_idea_categories(hoi4, out, loc)[0])
        import hoi4_officers
        hoi4_officers.write(hoi4, out, loc)     # the Officer Corps screen: sprites and modifier cells
        import hoi4_doctrines
        hoi4_doctrines.write_gfx(hoi4, out)     # the doctrine view's sprites
        convert_techtree_gfx(hoi4, out, loc)
        convert_focus_gfx(hoi4, out, loc)
        convert_scrollbar_gfx(hoi4, out)
        convert_tooltip_gfx(hoi4, out)
        convert_loading_gfx(hoi4, out, loc)
        convert_menu_gfx(hoi4, out)
        convert_topbar(hoi4, out, tag_ruling)
        t = stage_done("gfx", t)
    if "models" in stages:
        import hoi4_models
        hoi4_models.write(hoi4, out)            # the units' 3D models as glTF, and their entities
        t = stage_done("models", t)

    if stages & {"scripts", "data", "gfx"}:   # each writes texts, scripts or both
        import hoi4_scripted_loc               # after every text file: the defined_texts they call, as Lua
        used, total = hoi4_scripted_loc.write(hoi4, out, loc)
        print(f"Scripted localisation: {used} of {total} defined texts")
        import hoi4_scripted                  # after every script: the scripted effects and triggers they call
        n_eff, n_trig = hoi4_scripted.write(hoi4, out)
        print(f"Scripted effects and triggers: {n_eff} effects, {n_trig} triggers")
        write_rename_texts(out, loc)          # after every script: the names set_state_name and set_province_name give
        t = stage_done("scripted", t)

    print(f"Done -> {out}")
    print("Time: " + ", ".join(f"{n} {sec:.0f}s" for n, sec in timing)
          + f"; total {time.perf_counter() - started:.0f}s")


def write_map_texts(hoi4: Path, out: Path, hmap: Path, loc, provinces, province_state, province_owner,
                    impassable_states, capitals, vp_names, state_names, country_loc):
    """The map stage's texts: definition.csv, the province history files, regions, weather, adjacencies, the
    country, province, terrain and state names, terrain.json5."""
    # --- province names, definition, history -----------------------------------
    def province_name(pid):
        if pid in vp_names:
            return vp_names[pid]
        sid = province_state.get(pid)
        if sid is not None:
            return state_names.get(sid, f"Province {pid}")
        return f"Province {pid}"

    def_lines = ["province;red;green;blue;name;x"]
    prov_loc = ["\ufeffl_english:"]
    hist_dir = out / "history" / "provinces"
    hist_dir.mkdir(parents=True, exist_ok=True)
    unmapped_terrain = set()
    for pid, r, g, b, ptype, terr in provinces:
        is_water = ptype in ("sea", "lake")
        def_lines.append(f"{pid};{r};{g};{b};Province_{pid};{'x' if is_water else ''}")
        prov_loc.append(f' PROV{pid}:0 "{yml_escape(province_name(pid))}"')

        if terr not in TERRAIN:
            unmapped_terrain.add(terr)
            terr = "ocean" if ptype == "sea" else "lakes" if ptype == "lake" else "plains"

        fields = [f'  terrain: "{terr}"']
        if pid in province_state:
            fields.append(f"  state: {province_state[pid]}")
        if pid in province_owner:
            o, c = province_owner[pid]
            fields.append(f'  owner: "{o}"')
            fields.append(f'  controller: "{c}"')
        (hist_dir / f"{pid}-Province_{pid}.json5").write_text(
            f"// {province_name(pid)}\n{{\n" + ",\n".join(fields) + "\n}\n", encoding="utf-8")
    (out / "map" / "definition.csv").write_text("\n".join(def_lines) + "\n", encoding="utf-8")
    write_regions(hoi4, out, provinces, province_state, impassable_states, capitals)
    write_weather(hoi4, out)
    convert_adjacencies(hmap, out, provinces)
    if unmapped_terrain:
        print(f"WARNING: unmapped terrain types (fell back): {sorted(unmapped_terrain)}")

    # --- localisation --------------------------------------------------------
    loc_out = out / "localisation" / "english"
    loc_out.mkdir(parents=True, exist_ok=True)
    (loc_out / "countries_l_english.yml").write_text("\n".join(country_loc) + "\n", encoding="utf-8")
    (loc_out / "provinces_l_english.yml").write_text("\n".join(prov_loc) + "\n", encoding="utf-8")
    terr_loc = ["\ufeffl_english:"] + [f' {k}:0 "{k.replace("_", " ").title()}"' for k in TERRAIN]
    (loc_out / "terrain_l_english.yml").write_text("\n".join(terr_loc) + "\n", encoding="utf-8")
    state_loc = ["\ufeffl_english:"] + [f' STATE_{s}:0 "{yml_escape(n)}"' for s, n in sorted(state_names.items())]
    (loc_out / "states_l_english.yml").write_text("\n".join(state_loc) + "\n", encoding="utf-8")

    # --- terrain.json5 -------------------------------------------------------
    tj = ["// Generated from HOI4 province terrain types (definition.csv column 7).",
          "// combat_width, combat_support_width (per extra attack direction) and attack (the attacker's",
          "// attack and breakthrough modifier) and supply_flow_penalty_factor (added to the hub supply lost per",
          "// province step) are GAME fields from common/terrain/00_terrain.txt.",
          "{", "  categories: {"]
    combat = load_terrain_combat(hoi4)
    entries = []
    for k, (c, cost, water) in TERRAIN.items():
        e = f"    {k}: {{\n      color: [{c[0]}, {c[1]}, {c[2]}],\n      movement_cost: {cost}"
        if water:
            e += ",\n      is_water: true"
        for field, v in combat.get(k, {}).items():
            e += f",\n      {field}: {v}"
        entries.append(e + "\n    }")
    tj.append(",\n".join(entries))
    tj += ["  }", "}"]
    (out / "map" / "terrain.json5").write_text("\n".join(tj) + "\n", encoding="utf-8")


def convert_map_images(hoi4: Path, out: Path, hmap: Path, provinces, province_state, impassable_states, write=True):
    """The map stage's images (provinces, terrain, heightmap, normals), the river crossings, province centres,
    railways, ports, impassable borders and the terrain shader's textures (write: the map stage runs); returns the
    map size and each state's centre (the mean pixel of its land: the state view's), which the gfx stage needs too."""
    # --- images ----------------------------------------------------------------
    if write:
        print("Converting images...")
    prov_img = Image.open(hmap / "provinces.bmp").convert("RGB")
    w, h = prov_img.size
    if write:
        prov_img.save(out / "map" / "provinces.png", optimize=False, compress_level=1)

    # terrain.png: each province painted with its gameplay terrain color
    px = np.asarray(prov_img, dtype=np.uint32)
    packed = (px[..., 0] << 16) | (px[..., 1] << 8) | px[..., 2]
    keys = np.array([(r << 16) | (g << 8) | b for _, r, g, b, _, _ in provinces], dtype=np.uint32)
    cols = np.array([TERRAIN.get(t, TERRAIN["plains"])[0] for *_, t in provinces], dtype=np.uint8)
    order = np.argsort(keys)
    keys, cols = keys[order], cols[order]
    idx = np.searchsorted(keys, packed).clip(0, len(keys) - 1)
    found = keys[idx] == packed
    terrain_px = np.where(found[..., None], cols[idx], np.array(TERRAIN["ocean"][0], dtype=np.uint8))
    missing = int((~found).sum())
    if missing and write:
        print(f"WARNING: {missing} pixels in provinces.bmp have no definition.csv entry")
    if write:
        Image.fromarray(terrain_px.astype(np.uint8), "RGB").save(out / "map" / "terrain.png", compress_level=1)

    if write:
        Image.open(hmap / "heightmap.bmp").convert("L").convert("RGB").save(out / "map" / "heightmap.png", compress_level=1)
        normal = Image.open(hmap / "world_normal.bmp").convert("RGB")
        if normal.size != (w, h):
            normal = normal.resize((w, h), Image.BILINEAR)
        normal.save(out / "map" / "world_normal.png", compress_level=1)

    water_keys = np.array([t in ("sea", "lake") for _, _, _, _, t, _ in provinces], dtype=bool)[order]
    water_px = found & water_keys[idx]
    prov_ids = np.array([p[0] for p in provinces], dtype=np.int32)[order]
    if write:
        write_river_crossings(hoi4, out, np.where(found & ~water_px, prov_ids[idx], 0))
    # State centres (mean pixel of their land, map px, y down): the peace conference's influence distances
    land_ids = np.where(found & ~water_px, prov_ids[idx], 0)
    if write:
        write_province_centres(out, land_ids)
    if write:
        write_railways(hoi4, out, land_ids)
    if write:
        write_ports(hoi4, out, np.where(found, prov_ids[idx], 0), land_ids, province_state)
    if write:
        write_impassable_borders(out, land_ids, {pid for pid, sid in province_state.items() if sid in impassable_states})
    state_lut = np.zeros(int(land_ids.max()) + 1, dtype=np.int64)
    for pid, sid in province_state.items():
        if pid < len(state_lut):
            state_lut[pid] = sid
    state_px = state_lut[land_ids]
    sy, sx = np.nonzero(state_px)
    sv = state_px[sy, sx]
    n_px = np.bincount(sv)
    with np.errstate(invalid="ignore", divide="ignore"):
        mx = np.bincount(sv, weights=sx) / n_px
        my = np.bincount(sv, weights=sy) / n_px
    state_centers = {int(s): [int(round(mx[s])), int(round(my[s]))] for s in np.nonzero(n_px)[0]}
    if write:
        convert_gfx(hoi4, out, water_px)
    return (w, h), state_centers


WATER_SLOT = 255  # terrain index value for sea/lake pixels (rendered as water by the GAME shader)

# DDS -> PNG copies for the GAME terrain shader: (source under HOI4/map/terrain, output name)
GFX_TEXTURES = [
    ("atlas0.dds", "atlas_diffuse.png"),             # 4x4 tiles, rgb diffuse, a gloss
    ("atlas_normal0.dds", "atlas_normal.png"),       # 4x4 tiles, rgb normal (.rbg), a spec
    ("colormap_rgb_cityemissivemask_a.dds", "colormap.png"),  # land tint, a city lights mask
    ("colormap_water_0.dds", "colormap_water.png"),  # sea tint
    ("underwater_terrain_0.dds", "underwater.png"),  # tiled sea floor
    ("citylights_rgb_snowmask_a_0.dds", "citylights.png"),  # tiled city lights (rgb), a snow mask
    ("snow_normal_rgb_diffuse_a.dds", "snow.png"),    # tiled snow cover: rgb normal (.rbg), a diffuse
    ("mud_diffuse_rgb_gloss_a_0.dds", "mud_diffuse.png"),  # tiled mud: rgb diffuse, a gloss
    ("mud_normal_rgb_spec_a_0.dds", "mud_normal.png"),     # tiled mud: rgb normal (.rbg), a spec
    ("ice_diffuse.dds", "ice_diffuse.png"),          # tiled sea ice: rgb normal (.rbg), a diffuse
    ("ice_noise_0.dds", "ice_noise.png"),            # sea ice break-up noise
]


def write_regions(hoi4: Path, out: Path, provinces, province_state, impassable_states, capitals):
    """GAME data: province groupings the engine doesn't model (states, strategic regions), plus
    country capitals (province ids). Used by the HOI4 border classifier (state / sea region /
    impassable borders) and the HOI4 map label source (which piece of a country gets its name)."""
    regions = {}
    for f in sorted((hoi4 / "map" / "strategicregions").glob("*.txt")):
        root = parse_pdx(read_text(f))
        sr = get(root, "strategic_region")
        if not isinstance(sr, list):
            continue
        rid = int(get(sr, "id", 0))
        provs = get(sr, "provinces", [])
        regions[rid] = [int(v) for v in values(provs)] if isinstance(provs, list) else []

    states = {}
    for pid, sid in province_state.items():
        states.setdefault(sid, []).append(pid)
    water = sorted(pid for pid, _, _, _, ptype, _ in provinces if ptype in ("sea", "lake"))

    def block(name, groups):
        rows = [f'    "{k}": [{", ".join(map(str, sorted(v)))}]' for k, v in sorted(groups.items())]
        return f"  {name}: {{\n" + ",\n".join(rows) + "\n  }"

    text = ("// Generated by hoi4_convert.py: HOI4 states and strategic regions (province id lists)\n{\n"
            + block("states", states) + ",\n"
            + block("strategic_regions", regions) + ",\n"
            + f"  impassable_states: [{', '.join(map(str, sorted(impassable_states)))}],\n"
            + f"  water_provinces: [{', '.join(map(str, water))}],\n"
            + "  capitals: {" + ", ".join(f'"{t}": {p}' for t, p in sorted(capitals.items())) + "}\n}\n")
    (out / "map" / "hoi4_regions.json5").write_text(text, encoding="utf-8")
    print(f"Regions: {len(states)} states, {len(regions)} strategic regions, {len(impassable_states)} impassable, {len(capitals)} capitals")


def write_weather(hoi4: Path, out: Path):
    """GAME data: each strategic region's weather periods (map/strategicregions/*.txt weather = { period = {...} }) as
    map/hoi4_weather.json5, integers so the game reads them exactly: per region a list of
    [from_month, from_day, to_month, to_day (1-based), temp_lo x10, temp_hi x10, weights x1000 (no_phenomenon,
    rain_light, rain_heavy, snow, blizzard, sandstorm), mud x1000]. The rules (common/weather.txt) are constants in
    Hoi4Weather.cs. Prototype: Tools/prototypes/weather/weather.py."""
    kinds = ["no_phenomenon", "rain_light", "rain_heavy", "snow", "blizzard", "sandstorm"]
    rows = []
    for f in sorted((hoi4 / "map" / "strategicregions").glob("*.txt")):
        root = parse_pdx(read_text(f))
        sr = get(root, "strategic_region")
        if not isinstance(sr, list):
            continue
        rid = int(get(sr, "id", 0))
        weather = get(sr, "weather")
        periods = []
        for per in (get_all(weather, "period") if isinstance(weather, list) else []):
            if not isinstance(per, list):
                continue
            a, z = (str(v) for v in values(get(per, "between", [])))
            lo, hi = (float(v) for v in values(get(per, "temperature", [0, 0])))
            d0, m0 = (int(v) for v in a.split("."))
            d1, m1 = (int(v) for v in z.split("."))
            row = [m0 + 1, d0 + 1, m1 + 1, d1 + 1, round(lo * 10), round(hi * 10)]
            row += [round(float(get(per, k, 0)) * 1000) for k in kinds]
            row.append(round(float(get(per, "mud", 1)) * 1000))
            periods.append(row)
        if periods:
            rows.append(f'    "{rid}": [' + ", ".join("[" + ", ".join(map(str, p)) + "]" for p in periods) + "]")
    text = ("// Generated by hoi4_convert.py: weather periods per strategic region, see write_weather\n{\n  regions: {\n"
            + ",\n".join(rows) + "\n  }\n}\n")
    (out / "map" / "hoi4_weather.json5").write_text(text, encoding="utf-8")
    print(f"Weather: {len(rows)} strategic regions with weather periods")


def write_railways(hoi4: Path, out: Path, land_ids):
    """GAME data: the 1936 railways and supply hubs. map/railways.txt has one railway per line,
    "LEVEL COUNT PROVINCE..": each consecutive pair of its provinces is one rail link (they always border each
    other or share a strait). A link on several lines takes the highest level. map/supply_nodes.txt has
    "LEVEL PROVINCE" per hub. Written as map/hoi4_railways.json5: links [a, b, level] with a < b, sorted,
    hubs {province: level}, and points {province: [x, y]}: where rail runs through each land province, in map
    pixels (y down), from its supply_node spot in map/buildings.txt ("STATE;supply_node;X;HEIGHT;Z;..", Z up
    from the bottom), else its mean pixel. Checked in Tools/prototypes/supply/rail_network.py and render_rails.py.
    Also the track texture: gfx/models/supply/railroad.dds holds five 64x64 tiles stacked, one per rail level
    (rails along x), written as gfx/map/rails/rail_<level>.png."""
    links = {}
    for raw in read_text(hoi4 / "map" / "railways.txt").splitlines():
        v = [int(x) for x in raw.split() if x.isdigit()]
        if len(v) < 4:
            continue
        level, provs = v[0], v[2:2 + v[1]]
        for a, b in zip(provs, provs[1:]):
            if a != b:
                k = (min(a, b), max(a, b))
                links[k] = max(links.get(k, 0), level)
    hubs = {}
    for raw in read_text(hoi4 / "map" / "supply_nodes.txt").splitlines():
        v = raw.split()
        if len(v) == 2 and v[0].isdigit() and v[1].isdigit():
            hubs[int(v[1])] = int(v[0])
    # rail points: the supply_node spot of each land province, else its mean pixel
    h = land_ids.shape[0]
    points = {}
    for line in read_text(hoi4 / "map" / "buildings.txt").splitlines():
        c = line.split(";")
        if len(c) < 5 or c[1] != "supply_node":
            continue
        try:
            x, z = float(c[2]), float(c[4])
        except ValueError:
            continue
        px, py = int(x), int(h - 1 - z)
        if 0 <= px < land_ids.shape[1] and 0 <= py < h and land_ids[py, px]:
            points.setdefault(int(land_ids[py, px]), (round(x, 2), round(h - z, 2)))
    needed = {p for k in links for p in k} | set(hubs)
    missing = sorted(p for p in needed if p not in points)
    if missing:
        flat = land_ids.ravel()
        n = int(flat.max()) + 1
        ys, xs = np.divmod(np.arange(flat.size, dtype=np.int64), land_ids.shape[1])
        cnt = np.bincount(flat, minlength=n)
        sx = np.bincount(flat, xs, minlength=n)
        sy = np.bincount(flat, ys, minlength=n)
        for p in missing:
            if p < n and cnt[p]:
                points[p] = (round(sx[p] / cnt[p] + 0.5, 2), round(sy[p] / cnt[p] + 0.5, 2))
    pts = ", ".join(f'"{p}": [{points[p][0]}, {points[p][1]}]' for p in sorted(needed) if p in points)

    rails = out / "gfx" / "map" / "rails"
    rails.mkdir(parents=True, exist_ok=True)
    track = Image.open(hoi4 / "gfx" / "models" / "supply" / "railroad.dds").convert("RGBA")
    tile = track.width
    for level in range(1, track.height // tile + 1):
        track.crop((0, (level - 1) * tile, tile, level * tile)).save(rails / f"rail_{level}.png")
    convert_supply_rails(hoi4, out)

    rows = ",\n".join(f"    [{a}, {b}, {l}]" for (a, b), l in sorted(links.items()))
    text = ("// Generated by hoi4_convert.py from map/railways.txt and map/supply_nodes.txt\n{\n"
            + "  links: [\n" + rows + "\n  ],\n"
            + "  hubs: {" + ", ".join(f'"{p}": {l}' for p, l in sorted(hubs.items())) + "},\n"
            + "  points: {" + pts + "}\n}\n")
    (out / "map" / "hoi4_railways.json5").write_text(text, encoding="utf-8")
    print(f"Railways: {len(links)} rail links, {len(hubs)} supply hubs, {len(needed) - len(missing)} supply_node "
          f"points, {len(missing)} from mean pixels; track tiles {track.height // tile}")


def write_victory_points(hoi4: Path, out: Path, loc, vp_names):
    """GAME data for the victory point map icons (Hoi4VictoryPointIcons), as map/hoi4_victory_points.json5:
      spots: {province: [x, y, height]}  where the icon stands: map/unitstacks.txt's type 38 entry (map px, y down;
             the height in HOI4's map units, ground about 9.5)
      names: {province: {"": name, TAG: name}}  VICTORY_POINTS_<id> and the names a holder gives it
             (GER_VICTORY_POINTS_692 "München", against "Munich")
    The values are hoi4_state_data.json5's vps. Also the sprites: gfx/map/victory_points/strip.png
    (GFX_onmap_victorypoints_strip: 20 frames of 29 px, stars, circles, pentagons and squares, each in red, blue,
    green, yellow and grey) and HOI4's name font, the bitmap font hoi_20bs (gfx/fonts/hoi_20bs.fnt, BMFont text,
    and its page as gfx/fonts/hoi_20bs.png; the glyphs carry their own shadow).
    Prototype: Tools/prototypes/victory_points/render_vps.py (with the cut-offs measured in vp_cutoffs.py)."""
    h = Image.open(hoi4 / "map" / "provinces.bmp").height
    spots = {}
    for line in read_text(hoi4 / "map" / "unitstacks.txt").splitlines():
        c = line.split(";")
        if len(c) < 5 or c[1] != "38":
            continue
        try:
            spots[int(c[0])] = (round(float(c[2]), 2), round(h - float(c[4]), 2), round(float(c[3]), 2))
        except ValueError:
            continue
    names = {}
    pat = re.compile(r"^(?:([A-Z0-9]{3})_)?VICTORY_POINTS_(\d+)$")
    for key, text in loc.items():
        m = pat.match(key)
        if m and text:
            names.setdefault(int(m.group(2)), {})[m.group(1) or ""] = text
    for p, n in vp_names.items():
        names.setdefault(p, {}).setdefault("", n)
    vps = sorted(names)
    text = ("// Generated by hoi4_convert.py from map/unitstacks.txt (type 38) and localisation (VICTORY_POINTS_*)\n{\n"
            + "  spots: {" + ", ".join(f'"{p}": [{v[0]}, {v[1]}, {v[2]}]' for p, v in sorted(spots.items()) if p in names)
            + "},\n  names: {" + ", ".join(
                f'"{p}": {{' + ", ".join(f'{json.dumps(k)}: {json.dumps(v, ensure_ascii=False)}'
                                        for k, v in sorted(names[p].items())) + "}" for p in vps) + "}\n}\n")
    (out / "map" / "hoi4_victory_points.json5").write_text(text, encoding="utf-8")
    dst = out / "gfx" / "map" / "victory_points"
    dst.mkdir(parents=True, exist_ok=True)
    Image.open(hoi4 / "gfx" / "interface" / "onmap_victorypoints_strip.dds").convert("RGBA").save(dst / "strip.png")
    fonts = out / "gfx" / "fonts"
    fonts.mkdir(parents=True, exist_ok=True)
    copy_if_changed(hoi4 / "gfx" / "fonts" / "hoi_20bs.fnt", fonts / "hoi_20bs.fnt")
    Image.open(hoi4 / "gfx" / "fonts" / "hoi_20bs.dds").convert("RGBA").save(fonts / "hoi_20bs.png")
    print(f"Victory points: {len(vps)} named, {sum(1 for p in vps if p in spots)} with a spot")


def write_ports(hoi4: Path, out: Path, all_ids, land_ids, province_state):
    """GAME data: where naval bases stand and the sea they open on, as map/hoi4_ports.json5.
    map/buildings.txt has one "STATE;naval_base_spawn;X;HEIGHT;Z;ROTATION;SEA PROVINCE" line per coastal land
    province (Z up from the bottom): the spot on the shore where the base stands, and the sea province its ships
    leave into. The line names the state, not the province: it is the state's land province nearest the spot.
      ports: {land province: [x, y, sea province]}  (map px, y down)
      sea:   {water province: [x, y]}  its visual centre (the pixel deepest inside it), for sea routes and
             sailing distances
    The 1936 levels are in hoi4_state_data.json5 (provincial naval_base). Also the map sprites under
    gfx/map/ports/: port.png (GFX_mapicon_naval_base frame 1, the plain blue anchor of a port with no ships in it, its "?" removed;
    frame 2, the anchor in a bubble, is for a port with ships), port_grey.png (the same without colour, for other
    countries' ports), text.png (0-9 and / in 8x13 cells, white on a dark outline, for the
    "repairing/level" text and the supply map mode's "demand/capacity") and convoy.png (the traderoute map arrow's
    ship shape, pointing along x: the supply map mode's sea routes). For the supply map mode's hub icons
    (mapicons.gui supply_node_map_icon, 36x36): hub.png and hub_grey.png (GFX_supply_hub_icon_strip frames 1 and 2,
    the orange and grey crates), hub_bubble.png and hub_hex.png (GFX_supply_hub_button_bg_strip frames 2 and 4:
    the bubble behind a hub's crates and the hexagon behind the capital's), hub_text_bg.png
    (GFX_on_map_supply_values_bg, the dark box behind the "demand/capacity" text), hammers.png (GFX_under_construction,
    over a hub, port or rail level being built), rail_badge.png and rail_block.png (GFX_railway_mapicon_bg frames 1 and 4: the dark disc
    behind a railway's level, and the roadblock at the end of a railway that leads nowhere) and text_orange.png (text.png in orange, for a rail level being built), hub_anchor.png (GFX_naval_supply_anchor_icon, laid over a port's crates) and
    hub_cut.png (GFX_supply_hub_disconnected, the red cross). Prototype: Tools/prototypes/ports/sea_supply.py."""
    from scipy import ndimage
    from PIL import ImageDraw, ImageFont, ImageFilter
    h, w = all_ids.shape
    by_state = {}
    for pid, sid in province_state.items():
        by_state.setdefault(sid, set()).add(pid)
    ports, far = {}, 0
    for line in read_text(hoi4 / "map" / "buildings.txt").splitlines():
        c = line.split(";")
        if len(c) < 7 or c[1] != "naval_base_spawn":
            continue
        try:
            sid, x, z, sea = int(c[0]), float(c[2]), float(c[4]), int(c[6])
        except ValueError:
            continue
        px, py = int(x), int(h - 1 - z)
        best = None
        for r in (0, 2, 4, 8, 16, 32):
            x0, x1, y0, y1 = max(0, px - r), min(w, px + r + 1), max(0, py - r), min(h, py + r + 1)
            win = land_ids[y0:y1, x0:x1]
            ys, xs = np.nonzero(win)
            for yy, xx in zip(ys.tolist(), xs.tolist()):
                pid = int(win[yy, xx])
                if pid in by_state.get(sid, ()) and pid not in ports:
                    d = (xx + x0 - px) ** 2 + (yy + y0 - py) ** 2
                    if best is None or (d, pid) < best:
                        best = (d, pid)
            if best is not None and best[0] <= r * r:
                break
        if best is None:
            far += 1
            continue
        ports[best[1]] = (round(x, 1), round(h - z, 1), sea)

    # every water province's visual centre: its pixel farthest from its own edge
    water = np.where(land_ids == 0, all_ids, 0)
    edge = np.zeros(water.shape, bool)
    edge[:, 1:] |= water[:, 1:] != water[:, :-1]
    edge[1:, :] |= water[1:, :] != water[:-1, :]
    depth = ndimage.distance_transform_edt(~edge)
    wids = np.unique(water)
    wids = wids[wids > 0]
    spots = ndimage.maximum_position(depth, water, wids)
    sea = {int(p): (int(xy[1]), int(xy[0])) for p, xy in zip(wids, spots)}

    text = ("// Generated by hoi4_convert.py from map/buildings.txt (naval_base_spawn) and the province map\n{\n"
            + "  ports: {" + ", ".join(f'"{p}": [{v[0]}, {v[1]}, {v[2]}]' for p, v in sorted(ports.items())) + "},\n"
            + "  sea: {" + ", ".join(f'"{p}": [{v[0]}, {v[1]}]' for p, v in sorted(sea.items())) + "}\n}\n")
    (out / "map" / "hoi4_ports.json5").write_text(text, encoding="utf-8")

    import hoi4_gui as gui
    dst = out / "gfx" / "map" / "ports"
    dst.mkdir(parents=True, exist_ok=True)
    frames = gui.sprite_frames(hoi4, gui.load_sprites(hoi4), "GFX_mapicon_naval_base")
    if frames:
        icon = frames[0].convert("RGBA")
        a = np.asarray(icon, np.float32)
        own = a.copy()
        own[:own.shape[0] // 2 - 1, own.shape[1] * 5 // 8:, 3] = 0  # the "?" in the corner (contents unknown) is for others' ports
        Image.fromarray(own.astype(np.uint8), "RGBA").save(dst / "port.png")
        grey = a[..., :3] @ np.array([0.30, 0.59, 0.11], np.float32)
        grey = np.clip(grey * 1.15 + 18, 0, 255)  # the blue is dark in luminance: lift it to a plain grey button
        Image.fromarray(np.dstack([grey, grey, grey, a[..., 3]]).astype(np.uint8), "RGBA").save(dst / "port_grey.png")
    else:
        print("  ports: no GFX_mapicon_naval_base")
    sup = hoi4 / "gfx" / "interface" / "mapicons" / "supply"
    crates = Image.open(sup / "supply_hub_icon_strip.dds").convert("RGBA")
    cell = crates.height
    crates.crop((0, 0, cell, cell)).save(dst / "hub.png")
    crates.crop((cell, 0, 2 * cell, cell)).save(dst / "hub_grey.png")
    Image.open(sup / "naval_supply_anchor_icon.dds").convert("RGBA").save(dst / "hub_anchor.png")
    bubbles = Image.open(sup / "supply_hub_button_bg_strip_small.dds").convert("RGBA")
    bubbles.crop((cell, 0, 2 * cell, cell)).save(dst / "hub_bubble.png")
    bubbles.crop((3 * cell, 0, 4 * cell, cell)).save(dst / "hub_hex.png")
    Image.open(sup.parent / "on_map_supply_values_bg.dds").convert("RGBA").save(dst / "hub_text_bg.png")
    Image.open(sup / "under_construction_overlay.dds").convert("RGBA").save(dst / "hammers.png")
    badge = Image.open(sup / "railway_mapicon_bg.dds").convert("RGBA")
    badge.crop((0, 0, badge.height, badge.height)).save(dst / "rail_badge.png")
    badge.crop((3 * badge.height, 0, 4 * badge.height, badge.height)).save(dst / "rail_block.png")
    Image.open(sup / "supply_hub_disconnected_small.dds").convert("RGBA").save(dst / "hub_cut.png")
    try:
        font = ImageFont.truetype("arialbd.ttf", 12)
    except OSError:
        font = ImageFont.load_default()
    cw, ch, chars = 8, 13, "0123456789/"
    glyphs = Image.new("L", (cw * len(chars), ch), 0)
    d = ImageDraw.Draw(glyphs)
    for i, c in enumerate(chars):
        d.text((i * cw + cw / 2, ch / 2), c, font=font, fill=255, anchor="mm")
    g = np.asarray(glyphs, np.float32) / 255
    halo = np.clip(np.asarray(glyphs.filter(ImageFilter.MaxFilter(3)), np.float32) / 255, 0, 1)
    rgba = np.dstack([g * 255, g * 255, g * 255, np.maximum(g, halo * 0.85) * 255]).astype(np.uint8)
    Image.fromarray(rgba, "RGBA").save(dst / "text.png")
    orange = rgba.copy()  # a rail level being built
    orange[..., 1] = (g * 150).astype(np.uint8)
    orange[..., 2] = (g * 40).astype(np.uint8)
    Image.fromarray(orange, "RGBA").save(dst / "text_orange.png")
    # the traderoute arrow: its first variant (the top half) is the ship shape; white, the mask's green as alpha
    src = hoi4 / "gfx" / "maparrows"
    pat = np.asarray(Image.open(src / "trade_line.dds").convert("RGBA"), np.uint8).copy()
    mask = np.asarray(Image.open(src / "trade_line_mask.dds").convert("RGBA"), np.float32)
    half = pat.shape[0] // 2
    pat[..., 3] = np.clip(mask[..., 3] * mask[..., 1] / 255, 0, 255).astype(np.uint8)
    Image.fromarray(pat[:half], "RGBA").save(dst / "convoy.png")
    print(f"Ports: {len(ports)} naval base spots ({far} without a land province nearby), {len(sea)} water province centres")


def convert_rivers(hoi4: Path, out: Path, gfx: Path, water_px=None):
    """map/rivers.png: river width level per pixel (R=G=B, 0 = no river, 1..9 narrow..wide),
    from HOI4 rivers.bmp (palette 3..11 = widths; 0/1/2 = source/join/split markers, which take
    their neighbours' width). Plus gfx/map/rivers/river.png, a strip texture baked from HOI4's
    RiverSurface textures: U along the river, V across; water in the middle half, banks outside.
    River pixels on sea/lake provinces are dropped: HOI4 draws its water surface over river mouths,
    our river meshes are drawn on top of everything, so they would show in the water."""
    a = np.asarray(Image.open(hoi4 / "map" / "rivers.bmp")).astype(np.int16)
    level = np.where((a >= 3) & (a <= 11), a - 2, 0).astype(np.uint8)
    markers = np.argwhere((a <= 2) & (level == 0))
    H, W = a.shape
    for _ in range(3):
        for y, x in markers:
            if level[y, x]:
                continue
            nb = level[max(y - 1, 0):y + 2, max(x - 1, 0):x + 2]
            if nb.max():
                level[y, x] = nb.max()
    level[(a <= 2) & (level == 0)] = 1
    dropped = 0
    if water_px is not None and water_px.shape == level.shape:
        dropped = int(((level > 0) & water_px).sum())
        level[water_px] = 0
    Image.fromarray(np.repeat(level[..., None], 3, axis=2), "RGB").save(out / "map" / "rivers.png", compress_level=1)

    # Water color: HOI4 colormap_water averaged under river pixels, at WATER_COLOR_LIGHTNESS-ish brightness
    cw = Image.open(hoi4 / "map" / "terrain" / "colormap_water_0.dds").convert("RGB").resize((W, H), Image.BILINEAR)
    water = np.asarray(cw).astype(np.float32)[level > 0].mean(axis=0) / 255.0
    water = np.clip(water * 0.9 + 0.08, 0, 1)

    diffuse = np.asarray(Image.open(hoi4 / "map" / "terrain" / "RiverSurface_diffuse_0.dds").convert("RGB")).astype(np.float32) / 255.0
    masks = np.asarray(Image.open(hoi4 / "map" / "terrain" / "RiverSurface_masks.dds").convert("RGBA")).astype(np.float32) / 255.0
    dh, dw = diffuse.shape[:2]
    mh = masks.shape[0]
    TW, TH = dw, 64
    tex = np.zeros((TH, TW, 4), np.float32)
    for row in range(TH):
        v = (row + 0.5) / TH
        t = abs(v - 0.5) * 2.0                    # 0 center .. 1 edge
        if t <= 0.5:
            tex[row, :, :3] = water
            tex[row, :, 3] = 1.0
            continue
        sv = (t - 0.5) * 2.0                       # 0 inner bank .. 1 edge (HOI4 v*4-3 on the folded strip)
        mrow = masks[min(int(sv * mh), mh - 1)].mean(axis=0)
        bank = mrow[2]                             # b: water -> bank
        alpha = mrow[0]                            # r: fades out at the very edge
        drow = diffuse[min(int((1.0 - sv) * dh), dh - 1)]
        tex[row, :, :3] = water * (1 - bank) + drow * bank
        tex[row, :, 3] = alpha
    rivers_gfx = gfx / "rivers"
    rivers_gfx.mkdir(parents=True, exist_ok=True)
    Image.fromarray((np.clip(tex, 0, 1) * 255).astype(np.uint8), "RGBA").save(rivers_gfx / "river.png")
    print(f"Rivers: {int((level > 0).sum())} river pixels ({dropped} on water dropped), water color {np.round(water, 3).tolist()}")


def read_dds_cubemap(path: Path):
    """Faces (+X, -X, +Y, -Y, +Z, -Z) of an uncompressed 32-bit DDS cubemap, each HxWx3 RGB float.
    Pillow only reads the first face, so this walks the file: header, then per face the full mip chain."""
    b = path.read_bytes()
    h, w = struct.unpack_from("<II", b, 12)
    mips = max(struct.unpack_from("<I", b, 28)[0], 1)
    bits = struct.unpack_from("<I", b, 88)[0]
    rmask = struct.unpack_from("<I", b, 92)[0]
    if bits != 32 or not (struct.unpack_from("<I", b, 112)[0] & 0x200):
        sys.exit(f"{path.name}: expected an uncompressed 32-bit cubemap")
    order = [2, 1, 0] if rmask == 0xFF0000 else [0, 1, 2]  # BGRA or RGBA
    faces, off = [], 128
    for _ in range(6):
        px = np.frombuffer(b, np.uint8, w * h * 4, off).reshape(h, w, 4)
        faces.append(px[..., order].astype(np.float32) / 255.0)
        off += sum(max(w >> m, 1) * max(h >> m, 1) * 4 for m in range(mips))
    return faces


def cubemap_to_latlong(faces, width=512):
    """Bake a D3D cubemap to a lat-long image (row 0 = straight up, u = 0.5 looking north (+z),
    u increasing towards east (+x)). Same axes as the map: x east, y up, z north."""
    height = width // 2
    lon = ((np.arange(width) + 0.5) / width - 0.5) * 2 * np.pi
    lat = (0.5 - (np.arange(height) + 0.5) / height) * np.pi
    lon, lat = np.meshgrid(lon, lat)
    d = np.stack([np.cos(lat) * np.sin(lon), np.sin(lat), np.cos(lat) * np.cos(lon)], axis=-1)
    ax = np.abs(d)
    major = np.argmax(ax, axis=-1)
    x, y, z = d[..., 0], d[..., 1], d[..., 2]
    face = np.where(major == 0, np.where(x > 0, 0, 1), np.where(major == 1, np.where(y > 0, 2, 3), np.where(z > 0, 4, 5)))
    # D3D face coordinates (sc, tc) / |major axis|, t pointing down
    sc = np.choose(face, [-z, z, x, x, x, -x])
    tc = np.choose(face, [-y, -y, z, -z, -y, -y])
    ma = np.choose(major, [ax[..., 0], ax[..., 1], ax[..., 2]])
    size = faces[0].shape[0]
    u = np.clip(((sc / ma + 1) * 0.5 * size).astype(int), 0, size - 1)
    v = np.clip(((tc / ma + 1) * 0.5 * size).astype(int), 0, size - 1)
    out = np.zeros((height, width, 3), np.float32)
    for f in range(6):
        m = face == f
        out[m] = faces[f][v[m], u[m]]
    return out


def convert_water(hoi4: Path, gfx: Path):
    """HOI4 pdxwater inputs: LEAN wave maps (lean1/lean2, data), the per-map wave mask
    (fow_rgb_waterspec_a alpha: 0 = calm/sheltered, higher = open sea), and the sky reflection
    cubemap baked to lat-long (water_sky.png) because the visual style only loads 2D textures."""
    t = hoi4 / "map" / "terrain"
    water = gfx / "water"
    water.mkdir(parents=True, exist_ok=True)
    for n in ("lean1", "lean2"):
        Image.open(t / f"{n}.dds").convert("RGBA").save(water / f"{n}.png")
    spec = np.asarray(Image.open(t / "fow_rgb_waterspec_a.dds").convert("RGBA"))[..., 3]
    Image.fromarray(np.repeat(spec[..., None], 3, axis=2), "RGB").save(water / "water_spec.png", compress_level=1)
    sky = cubemap_to_latlong(read_dds_cubemap(t / "reflection.dds"))
    Image.fromarray((np.clip(sky, 0, 1) * 255).astype(np.uint8), "RGB").save(water / "water_sky.png")
    print("Water: LEAN waves, wave mask, sky reflection")


COAST_BAND = 2            # map px from the province coast where the heightmap decides the coast
COAST_HEIGHT_MIN = 8.5    # coast height field range (HOI4 height units, sea level 9.5)
COAST_HEIGHT_RANGE = 2.0


def coast_channels(hoi4: Path, index):
    """HOI4 has no coastline geometry: its water plane fades out where the 9-tap blurred
    heightmap reaches sea level, which gives a smooth coast instead of province pixel steps.
    Returns (nearest land tile per pixel, coast height field) for the terrain index G/B channels.
    The field is the blurred heightmap mapped to COAST_HEIGHT_MIN..+RANGE, forced to full land
    or water more than COAST_BAND px from the province coast (so inland depressions below sea
    level stay land). Nearest land tile lets the smooth coast draw land on sea-province pixels."""
    from scipy import ndimage
    water = index == WATER_SLOT
    hm = np.asarray(Image.open(hoi4 / "map" / "heightmap.bmp").convert("L")).astype(np.float32) * 0.1
    if hm.shape != index.shape:
        sys.exit(f"heightmap {hm.shape} != terrain {index.shape}")
    hm = ndimage.convolve(hm, np.array([[1, 2, 1], [2, 4, 2], [1, 2, 1]], np.float32) / 16, mode="nearest")
    field = np.clip((hm - COAST_HEIGHT_MIN) / COAST_HEIGHT_RANGE, 0, 1)
    field[~water & (ndimage.distance_transform_edt(~water) > COAST_BAND)] = 1
    field[water & (ndimage.distance_transform_edt(water) > COAST_BAND)] = 0
    iy, ix = ndimage.distance_transform_edt(water, return_distances=False, return_indices=True)
    nearest = index[iy, ix]
    return nearest.astype(np.uint8), (field * 255 + 0.5).astype(np.uint8)


COAST_DISTANCE_SCALE = 16  # terrain index A: water distance from the smooth coast, 1/16 map px per step (up to ~16 px)


def coast_distance(coast):
    """Distance of each water pixel from the smooth coast (the shore isoline of the coast height field, where the
    GAME shader's land coverage crosses 0.5), in map px, measured at twice the resolution so it has no province
    pixel steps. For effects that hug the coast (sea ice). Returns uint8: distance * COAST_DISTANCE_SCALE, land 0."""
    from scipy import ndimage
    field = coast.astype(np.float32) / 255
    up = ndimage.zoom(field, 2, order=1, mode="nearest", grid_mode=True)
    land = (((8.5 + up * 2.0) / 9.57 - 0.954) * 25.0) > 0.5   # Hoi4ShoreAlpha > 0.5
    del up
    dist = ndimage.distance_transform_edt(~land).astype(np.float32) / 2.0
    del land
    h, w = coast.shape
    dist = dist.reshape(h, 2, w, 2).mean(axis=(1, 3))
    return np.clip(dist * COAST_DISTANCE_SCALE + 0.5, 0, 255).astype(np.uint8)


OOB_START = "1936"


def collect_oob_names(items, out, dlc_here=False, dlc_outside=False):
    """set_oob / oob at the top level of a country history file or inside if/else blocks (not
    date blocks). Appends (name, is_in_a_has_dlc_branch) pairs. Keywords may be upper case (IF,
    ELSE_IF); an else/else_if nested inside an if block is that if's alternative, so it takes
    the DLC status from outside the if (the no-DLC branch of `if has_dlc ... else`)."""
    for k, _, v in items:
        key = k.lower()
        if key in ("oob", "set_oob") and isinstance(v, str):
            out.append((v, dlc_here))
        elif key in ("if", "else_if", "else") and isinstance(v, list):
            limit = get(v, "limit")
            dlc = isinstance(limit, list) and any(kk.lower() == "has_dlc" for kk, _, _ in limit)
            if key == "if":
                collect_oob_names(v, out, dlc_here or dlc, dlc_here)
            else:
                collect_oob_names(v, out, dlc_outside or dlc, dlc_outside)


def active_oob_names(items, out, chain=None, keys=("oob", "set_oob")):
    """The set_oob / oob a country history file runs at the start with the DLC we count as owned (hoi4_dlc), in
    order: top level and if / else_if / else blocks (not date blocks). An if whose limit can't hold with our DLC
    (has_dlc of a missing one, NOT = { has_dlc = <owned> }) is skipped and its alternative runs: the next else_if /
    else beside it, or one nested inside it (`if = { limit = ... set_oob = A else = { set_oob = B } }`). A limit
    that doesn't depend on DLC alone counts as true. Ethiopia with By Blood Alone runs ETH_1936_bba (21 divisions,
    irregulars), not the base ETH_1936 (13)."""
    import hoi4_dlc

    def run(block, unconditional):
        ok = unconditional or hoi4_dlc.evaluate(get(block, "limit") or []) is not False
        body = [e for e in block if not (isinstance(e[0], str) and e[0].lower() == "limit")]
        if ok:
            active_oob_names([e for e in body if e[0].lower() not in ("else", "else_if")], out, keys=keys)
        else:  # its alternatives nested inside it
            active_oob_names([e for e in body if e[0].lower() in ("else", "else_if")], out, chain=False, keys=keys)
        return ok

    for k, _, v in items:
        key = k.lower() if isinstance(k, str) else ""
        if key in keys and isinstance(v, str):
            out.append(v)
            chain = None
        elif key == "if" and isinstance(v, list):
            chain = run(v, False)
        elif key in ("else_if", "else") and isinstance(v, list):
            if chain is False:
                chain = run(v, key == "else")
        else:
            chain = None


def ordinal_en(n):
    return f"{n}{'th' if 10 <= n % 100 <= 20 else {1: 'st', 2: 'nd', 3: 'rd'}.get(n % 10, 'th')}"


def format_division_name(fmt, n):
    """HOI4 name formats: %d / %s = the number; %dth = English ordinal; other letters after %d
    (de, ya, e, ...) are language endings and stay as written."""
    fmt = fmt.replace("%dth", ordinal_en(n))
    return fmt.replace("%d", str(n)).replace("%s", str(n))


def load_division_name_groups(hoi4: Path):
    """common/units/names_divisions: group -> (fallback format, {number: format})."""
    groups = {}
    for f in sorted((hoi4 / "common" / "units" / "names_divisions").glob("*.txt")):
        for key, _, body in parse_pdx(read_text(f)):
            if not isinstance(body, list):
                continue
            ordered = {}
            for num, _, names in (get(body, "ordered") or []):
                if isinstance(names, list) and names and num.isdigit():
                    first = names[0][0] if isinstance(names[0], tuple) else names[0]
                    ordered[int(num)] = first
            groups[key] = (get(body, "fallback_name"), ordered)
    return groups


COMBAT_STATS = ("soft_attack", "hard_attack", "defense", "breakthrough", "hardness", "armor_value", "ap_attack",
                "air_attack", "reliability")


def load_equipment_combat(hoi4: Path, year=1936, every=False):
    """{archetype: combat stats} of the newest equipment design available in YEAR (the oldest
    designs carry no stats of their own and inherit from `parent`, then from the archetype).
    every: {equipment: its combat stats} for every equipment instead."""
    entries = {}
    for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
        for _, _, block in parse_pdx(read_text(f)):
            for name, _, eq in (block if isinstance(block, list) else []):
                if not isinstance(eq, list):
                    continue
                stats = {}
                for k in COMBAT_STATS:
                    v = get(eq, k)
                    try:
                        stats[k] = float(v)
                    except (TypeError, ValueError):
                        pass
                y = get(eq, "year")
                entries[name] = {"stats": stats, "archetype": get(eq, "archetype"), "parent": get(eq, "parent"),
                                 "year": int(y) if y and str(y).isdigit() else 0,
                                 "is_archetype": get(eq, "is_archetype") == "yes"}

    def resolve(name, depth=0):
        e = entries.get(name)
        if e is None or depth > 8:
            return {}
        out = {}
        for link in (e["archetype"], e["parent"]):
            if link and link != name:
                out.update(resolve(link, depth + 1))
        out.update(e["stats"])
        return out

    if every:
        return {name: resolve(name) for name in entries}
    best = {}
    for name, e in entries.items():
        arch = name if e["is_archetype"] else e["archetype"]
        if not arch or e["year"] > year:
            continue
        if arch not in best or e["year"] >= entries[best[arch]]["year"]:
            best[arch] = name
    return {arch: resolve(name) for arch, name in best.items()}


EQUIPMENT_FACTOR_STATS = ("soft_attack", "hard_attack", "defense", "breakthrough", "air_attack", "armor_value", "ap_attack")


def load_sub_units(hoi4: Path):
    """common/units sub_units, with speed (km/h) from their equipment: per archetype the slowest
    variant (the oldest design, fitting 1936; tank chassis archetypes only carry a base 4) or the
    archetype's own speed; per sub-unit the fastest of its equipment (motorized needs rifles at
    4 km/h and trucks at 12, and moves at truck speed)."""
    archetype_speed = {}
    variant_speeds = {}
    for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
        for _, _, block in parse_pdx(read_text(f)):
            for name, _, eq in (block if isinstance(block, list) else []):
                if not isinstance(eq, list) or not get(eq, "maximum_speed"):
                    continue
                if get(eq, "is_archetype") == "yes":
                    archetype_speed[name] = float(get(eq, "maximum_speed"))
                elif get(eq, "archetype"):
                    variant_speeds.setdefault(get(eq, "archetype"), []).append(float(get(eq, "maximum_speed")))
    for name, speeds in variant_speeds.items():
        archetype_speed[name] = min(speeds)
    combat_eq = load_equipment_combat(hoi4)
    subs = {}
    for f in sorted((hoi4 / "common" / "units").glob("*.txt")):
        for key, _, block in parse_pdx(read_text(f)):
            if key != "sub_units" or not isinstance(block, list):
                continue
            for name, _, u in block:
                if not isinstance(u, list):
                    continue
                needs = [k for k, _, _ in (get(u, "need") or [])]
                speeds = [archetype_speed[n] for n in needs if n in archetype_speed]

                def num(k, d=0.0):
                    v = get(u, k, d)
                    try:
                        return float(v)
                    except (TypeError, ValueError):
                        return d
                need = {}
                for k, _, v in (get(u, "need") or []):
                    try:
                        need[k] = int(float(v))
                    except (TypeError, ValueError):
                        pass
                eq = [combat_eq.get(n, {}) for n in needs]
                stat = lambda k: sum(e.get(k, 0.0) for e in eq) * (1 + num(k))
                rel = [e["reliability"] for e in eq if "reliability" in e]
                subs[name] = {
                    "abbreviation": get(u, "abbreviation", name[:3].upper()),
                    "group": get(u, "group", "infantry"),
                    "icon": get(u, "map_icon_category", "infantry"),
                    "priority": int(num("priority")),
                    "combat_width": num("combat_width"),
                    "max_strength": num("max_strength"),
                    "max_organisation": num("max_organisation"),
                    "manpower": int(num("manpower")),
                    "training_time": int(num("training_time")),  # days; a division trains as long as its slowest
                    "speed": max(speeds) if speeds else 4.0,
                    "soft_attack": round(stat("soft_attack"), 2),
                    "hard_attack": round(stat("hard_attack"), 2),
                    "defense": round(stat("defense"), 2),
                    "breakthrough": round(stat("breakthrough"), 2),
                    "hardness": round(max((e.get("hardness", 0.0) for e in eq), default=0.0), 3),
                    # its own factor applies to armour and piercing too (recon armoured cars -60% armour)
                    "armor": round(max((e.get("armor_value", 0.0) for e in eq), default=0.0) * (1 + num("armor_value")), 2),
                    "piercing": round(max((e.get("ap_attack", 0.0) for e in eq), default=0.0) * (1 + num("ap_attack")), 2),
                    "air_attack": round(stat("air_attack"), 2),
                    # its own factors on its equipment's attack and defence (the stats above are equipment x (1 +
                    # factor) for the 1936 designs; the game recomputes them from the equipment versions a division
                    # holds)
                    "factors": {k: num(k) for k in EQUIPMENT_FACTOR_STATS if num(k)},
                    # its unit categories (category_all_infantry...): technologies give bonuses to them as well as to
                    # the sub-unit by name
                    "categories": [x if x else y for x, _, y in (get(u, "categories") or []) if (x or y)],
                    # its unit types (infantry, armor, motorized, artillery, support...): modifiers named army_<type>_*
                    # (a commander's Panzer Leader: army_armor_attack_factor) apply to sub-units of the type
                    "types": [x if x else y for x, _, y in (get(u, "type") or []) if (x or y)]
                             if isinstance(get(u, "type"), list) else [get(u, "type")] if get(u, "type") else [],
                    # division designer: base stats of the sub-unit itself
                    "recovery": num("default_morale"),        # HOI4 recovery rate
                    "recon": num("recon"),
                    "suppression": num("suppression"),
                    "weight": num("weight"),
                    "supply_use": num("supply_consumption"),
                    "entrenchment": num("entrenchment"),
                    "initiative": num("initiative"),
                    "reliability": round(sum(rel) / len(rel), 3) if rel else 0.0,  # average of its equipment's
                    "sprite": get(u, "sprite", name),         # GFX_unit_<sprite>_icon_medium
                    "active": get(u, "active", "yes") != "no",  # usable without a technology
                    "land": get(u, "group") is not None,         # ships, planes and missiles have no group
                    # where a support company goes: the divisional support column (divisional = no keeps it out) and/or
                    # under a brigade as regimental support (regimental = no keeps it out) of the battalion groups in
                    # allowed_battalion_groups; affects_speed = no leaves it out of the division's max speed
                    "divisional": get(u, "group") == "support" and get(u, "divisional") != "no",
                    "regimental": get(u, "group") == "support" and get(u, "regimental") != "no"
                                  and isinstance(get(u, "allowed_battalion_groups"), list),
                    "battalion_groups": [v for _, _, v in get(u, "allowed_battalion_groups")]
                                        if isinstance(get(u, "allowed_battalion_groups"), list) else [],
                    "affects_speed": get(u, "affects_speed") != "no",
                    # terrain modifiers: `forest = { attack movement }`, `urban = { defence }`... and river (attacks
                    # across one) and amphibious (over a strait or from the sea); only the non-zero ones
                    "terrain": terrain_modifiers(u),
                    "need": need,  # equipment archetype -> amount (HOI4 `need`)
                }
    return subs


TERRAIN_MODIFIER_STATS = ("attack", "defence", "movement")


def terrain_modifiers(unit_items):
    """{terrain: {attack, defence, movement}} of a sub-unit's terrain blocks (any block holding only those stats:
    forest, hills, mountain, jungle, marsh, plains, urban, desert, river, amphibious, fort)."""
    mods = {}
    for k, _, v in unit_items:
        if not isinstance(v, list) or not v or any(kk not in TERRAIN_MODIFIER_STATS for kk, _, _ in v):
            continue
        stats = {}
        for kk, _, vv in v:
            try:
                f = float(vv)
            except (TypeError, ValueError):
                continue
            if f:
                stats[kk] = f
        if stats:
            mods[k] = stats
    return mods


def load_equipment_info(hoi4: Path):
    """{equipment name: {"archetype", "cost", "resources"}} for every equipment in common/units/equipment: its
    archetype (itself for an archetype), build_cost_ic and resources ({"steel": 2}: what each factory building it
    uses), inherited from `parent`, then the archetype, when it has none."""
    entries = {}
    for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
        for _, _, block in parse_pdx(read_text(f)):
            for name, _, eq in (block if isinstance(block, list) else []):
                if not isinstance(eq, list):
                    continue
                try:
                    cost = float(get(eq, "build_cost_ic"))
                except (TypeError, ValueError):
                    cost = None
                try:
                    year = int(float(get(eq, "year", 0) or 0))
                except (TypeError, ValueError):
                    year = 0
                entries[name] = {"archetype": name if get(eq, "is_archetype") == "yes" else get(eq, "archetype"),
                                 "parent": get(eq, "parent"), "cost": cost, "year": year, "picture": get(eq, "picture"),
                                 "resources": resources_of(get(eq, "resources")),
                                 "buildable": get(eq, "is_buildable") != "no" and get(eq, "is_archetype") != "yes"}

    def inherited_resources(name, depth=0):
        e = entries.get(name)
        if e is None or depth > 8:
            return None
        if e["resources"] is not None:
            return e["resources"]
        for link in (e["parent"], e["archetype"]):
            if link and link != name:
                r = inherited_resources(link, depth + 1)
                if r is not None:
                    return r
        return None

    def cost_of(name, depth=0):
        e = entries.get(name)
        if e is None or depth > 8:
            return None
        if e["cost"] is not None:
            return e["cost"]
        for link in (e["parent"], e["archetype"]):
            if link and link != name:
                c = cost_of(link, depth + 1)
                if c is not None:
                    return c
        return None

    def picture_of(name, depth=0):
        e = entries.get(name)
        if e is None or depth > 8:
            return None
        if e["picture"]:
            return e["picture"]
        for link in (e["parent"], e["archetype"]):
            if link and link != name:
                pic = picture_of(link, depth + 1)
                if pic:
                    return pic
        return None

    return {n: {"archetype": e["archetype"], "cost": cost_of(n), "year": e["year"], "buildable": e["buildable"],
                "picture": picture_of(n), "resources": inherited_resources(n) or {}}
            for n, e in entries.items() if e["archetype"]}


def resources_of(block):
    """A `resources = { steel = 2 }` block as {"steel": 2}; None when the equipment has no such block."""
    if not isinstance(block, list):
        return None
    out = {}
    for k, _, v in block:
        try:
            out[k] = int(float(v))
        except (TypeError, ValueError):
            pass
    return out


def write_equipment_catalog(hoi4: Path, out: Path, tags, equipment, tech_equipment, loc, sprite_names, land_archetypes,
                            designs=None, describe_design=None, tanks=None):
    """common/hoi4_equipment.json5, what research can unlock for production:
    - equipment: every buildable land equipment (tanks: the designs, light_tank_equipment_N, not the chassis) with
      its archetype, parent, year, build cost, combat stats (inherited from parent and archetype), generic name
      ("Infantry Equipment II"), archetype name and picture;
    - unlocks: technology -> the equipment it makes buildable (a tank design comes with its chassis technology);
    - names / sprites: per country only where it has its own (FRA infantry_equipment_1 "MAS-36"); short_names: the
      country's short name where it differs (GER gw_armored_car_equipment "Sdkfz 222": a new variant's name);
    - upgrades: what a variant can upgrade (load_variant_upgrades); an equipment's own `upgrades` lists its ones
      (armoured cars, mechanized: the rest have none). Tanks are designs and have none here.
    - an equipment's `types` (its `type` block, from parent or archetype: artillery_equipment is artillery and
      infantry, a tank chassis armor) and `groups` (common/equipment_groups: mio_cat_eq_all_light_tank -> the
      archetypes and types it covers): what an equipment bonus (`equipment_bonus = { artillery = {...} }`) names,
      besides an archetype.
    The game adds a finished technology's equipment to the country's buildable list when it is newer (year, cost)
    than what the country builds of that archetype.
    Tanks are designs (No Step Back): every country's history and default designs (hoi4_tanks.Designs, id
    "TAG:name") with their chassis type, family, parent chassis, modules and upgrades; the fixed tank designs
    (light_tank_equipment_N) stay only as `legacy` (names and pictures of AI designs), unlocked by nothing."""
    stats = load_equipment_combat(hoi4, every=True)
    types = load_equipment_types(hoi4)
    parents = load_parent(hoi4)
    projects = load_project_equipment(hoi4)
    own_upgrades, speeds = load_equipment_upgrades(hoi4)
    cat = {}
    for name, info in sorted(equipment.items()):
        arch = info["archetype"]
        if arch not in land_archetypes or not info["buildable"] or not info["cost"] or "chassis" in name \
                or name in projects:  # facility research (special projects), not technologies
            continue
        b = {"equipment": name}
        describe_equipment("", {arch: b}, equipment, tech_equipment, loc, sprite_names)
        cat[name] = {"archetype": arch, "parent": parents.get(name), "year": info["year"], "cost": info["cost"],
                     "general": b["general"], "archetype_name": b["archetype_name"], "sprite": b["sprite"],
                     "resources": b["resources"],
                     "stats": {k: round(v, 3) for k, v in sorted(stats.get(name, {}).items())}}
        if types.get(name):
            cat[name]["types"] = types[name]
        if tanks and arch in tanks.tank_archetypes:
            cat[name]["legacy"] = True
        else:  # what a variant of it can upgrade (the Create Variant window), and the speed those change
            if name in speeds:
                cat[name]["stats"]["maximum_speed"] = round(speeds[name], 3)
            if own_upgrades.get(name):
                cat[name]["upgrades"] = own_upgrades[name]
    for did, d in sorted((designs.all if designs else {}).items(), key=lambda x: x[1]["order"]):
        desc = describe_design(did)
        cat[did] = {"archetype": d["archetype"], "parent": None, "year": d["year"], "order": d["order"], "cost": d["cost"],
                    "general": desc["general"], "archetype_name": desc["archetype_name"], "sprite": desc["sprite"],
                    "resources": desc["resources"],
                    "stats": d["stats"], "design": {"type": d["type"], "modules": d["modules"], "upgrades": d["upgrades"]},
                    "chassis": d["type"], "family": d["family"], "chassis_parent": d["chassis_parent"],
                    "obsolete": d["obsolete"], "legacy_of": desc["legacy"]}
        t = types.get(d["type"]) or types.get(d["archetype"])
        if t:
            cat[did]["types"] = t
    unlocks = {}
    for tech, es in sorted(tech_equipment.items()):
        got = {e for e in es if e in cat and not cat[e].get("legacy") and "design" not in cat[e]}
        if not tanks:
            got |= {chassis_design(e, equipment) for e in es if "chassis" in e} & set(cat)
        if got:
            unlocks[tech] = sorted(got)
    names, sprites, short_names = {}, {}, {}
    for tag in tags:
        own_n, own_s, own_short = {}, {}, {}
        for name, c in cat.items():
            if "design" in c:
                continue
            b = {"equipment": name}
            describe_equipment(tag, {c["archetype"]: b}, equipment, tech_equipment, loc, sprite_names)
            if b["name"] != c["general"]:
                own_n[name] = b["name"]
            if b["sprite"] != c["sprite"]:
                own_s[name] = b["sprite"]
            short = loc.get(f"{tag}_{name}_short")
            if short and short != b["name"]:
                own_short[name] = short
        if own_n:
            names[tag] = own_n
        if own_s:
            sprites[tag] = own_s
        if own_short:
            short_names[tag] = own_short
    used = sorted({u for c in cat.values() for u in c.get("upgrades", [])})
    doc = {"equipment": cat, "unlocks": unlocks, "names": names, "sprites": sprites, "short_names": short_names,
           "upgrades": load_variant_upgrades(hoi4, used, loc), "groups": load_equipment_groups(hoi4)}
    (out / "common" / "hoi4_equipment.json5").write_text(
        "// Generated by hoi4_convert.py from common/units/equipment and common/technologies\n"
        + json.dumps(doc, ensure_ascii=False, indent=0) + "\n", encoding="utf-8")
    print(f"Equipment catalogue: {len(cat)} land equipment, {len(unlocks)} technologies unlock some, "
          f"{len(names)} countries with own names, {len(sprites)} with own pictures")


def load_equipment_types(hoi4: Path):
    """{equipment: [its types]} from common/units/equipment's `type` (a word or a block), inherited from `parent`,
    then the archetype, when the equipment has none of its own (artillery_equipment_1: artillery, infantry)."""
    raw = {}
    for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
        for _, _, block in parse_pdx(read_text(f)):
            for name, _, eq in (block if isinstance(block, list) else []):
                if not isinstance(eq, list):
                    continue
                t = get(eq, "type")
                own = values(t) if isinstance(t, list) else [t] if isinstance(t, str) else None
                raw[name] = (own, [get(eq, "parent"), get(eq, "archetype")])

    def of(name, depth=0):
        e = raw.get(name)
        if e is None or depth > 8:
            return None
        if e[0]:
            return e[0]
        for link in e[1]:
            if isinstance(link, str) and link != name:
                t = of(link, depth + 1)
                if t:
                    return t
        return None
    return {n: of(n) for n in raw if of(n)}


def load_equipment_groups(hoi4: Path):
    """{group: [the archetypes and types it covers]} from common/equipment_groups (mio_cat_eq_only_artillery ->
    artillery_equipment...): an equipment bonus may name a group."""
    groups = {}
    for f in sorted((hoi4 / "common" / "equipment_groups").glob("*.txt")):
        for name, _, block in parse_pdx(read_text(f)):
            members = get(block, "equipment_type") if isinstance(block, list) else None
            if isinstance(name, str) and isinstance(members, list):
                groups[name] = values(members)
    return groups


def load_equipment_upgrades(hoi4: Path):
    """({equipment: [the upgrades a variant of it can have]}, {equipment: maximum_speed}) from common/units/equipment,
    both inherited from `parent`, then the archetype, when the equipment has none of its own."""
    raw = {}
    for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
        for _, _, block in parse_pdx(read_text(f)):
            for name, _, eq in (block if isinstance(block, list) else []):
                if not isinstance(eq, list):
                    continue
                ups = get(eq, "upgrades")
                try:
                    speed = float(get(eq, "maximum_speed"))
                except (TypeError, ValueError):
                    speed = None
                raw[name] = {"upgrades": values(ups) if isinstance(ups, list) else None, "speed": speed,
                             "links": [get(eq, "parent"), get(eq, "archetype")]}

    def inherited(name, key, depth=0):
        e = raw.get(name)
        if e is None or depth > 8:
            return None
        if e[key] is not None:
            return e[key]
        for link in e["links"]:
            if isinstance(link, str) and link != name:
                v = inherited(link, key, depth + 1)
                if v is not None:
                    return v
        return None

    upgrades, speeds = {}, {}
    for name in raw:
        u, v = inherited(name, "upgrades"), inherited(name, "speed")
        if u:
            upgrades[name] = u
        if v is not None:
            speeds[name] = v
    return upgrades, speeds


VARIANT_STATS = COMBAT_STATS + ("maximum_speed", "build_cost_ic")
VARIANT_LINES = {"GFX_unit_details_line_topleft": "tl", "GFX_unit_details_line_bottomleft": "bl",
                 "GFX_unit_details_line_topright": "tr", "GFX_unit_details_line_bottomright": "br"}


def load_variant_upgrades(hoi4: Path, names, loc):
    """{upgrade: {"name", "max", "stats", "slot", "line"}} for the Create Variant window (the legacy upgrades of
    common/units/equipment/upgrades/land_upgrades.txt): its label ("Main Gun"), max_level, what a level changes
    (stats: a share of the equipment's own value, so reliability -0.05 is 80% -> 76%) and where
    equipmentupgradedesignerwindow.gui draws it in land_equipment_designer_view: `slot` [x, y] of its container and
    `line` [tl/bl/tr/br, x, y], the line from it to the picture (inside the container)."""
    import hoi4_gui as gui
    bodies = {}
    for top, _, block in parse_pdx(read_text(hoi4 / "common" / "units" / "equipment" / "upgrades" / "land_upgrades.txt")):
        for name, _, body in (block if isinstance(block, list) else []):
            if isinstance(body, list):
                bodies[name] = body
    view = gui.window(hoi4, "equipmentupgradedesignerwindow.gui", "land_equipment_designer_view")
    slots = {}
    for k, _, v in view:
        if k != "containerWindowType" or not isinstance(v, list):
            continue
        pos = gui.kv(v, "position")
        slot = {"slot": [int(gui.num(gui.kv(pos, "x"))), int(gui.num(gui.kv(pos, "y")))]}
        for k2, _, icon in v:
            if k2 == "iconType" and gui.kv(icon, "spriteType") in VARIANT_LINES:
                ipos = gui.kv(icon, "position")
                slot["line"] = [VARIANT_LINES[gui.kv(icon, "spriteType")], int(gui.num(gui.kv(ipos, "x"))),
                                int(gui.num(gui.kv(ipos, "y")))]
        slots[gui.kv(v, "name")] = slot
    out = {}
    for u in names:
        body = bodies.get(u)
        if body is None or u not in slots:
            print(f"  variant upgrades: {u} has no definition or no place in the window, left out")
            continue
        stats = {}
        for k in VARIANT_STATS:
            try:
                stats[k] = float(get(body, k))
            except (TypeError, ValueError):
                pass
        try:
            max_level = int(float(get(body, "max_level")))
        except (TypeError, ValueError):
            max_level = 5
        out[u] = {"name": loc.get(u) or u, "max": max_level, "stats": stats, **slots[u]}
    return out


def write_tank_designs(hoi4: Path, out: Path, tanks, designs, equipment, loc):
    """common/hoi4_tank_designs.json5, what the game's tank designer needs (Hoi4TankDesigns): every chassis type
    (archetype, year, base stats, module boost, roles, parent, family), each archetype's slots in order and default
    modules, the modules (category, stats, what they widen, forbid and allow), the upgrades (stats per level, the
    technologies levels need), the technologies' modules, and the AI design groups (common/ai_equipment).
    For the designer screen (Hoi4TankDesigner; prototype Tools/prototypes/tanks/render_designer.py): the names of
    the types, archetypes, modules, module categories, slots and upgrades, what a module or an upgrade level costs
    in army experience (xp; a module without one costs the defines' add / replace / convert), a type's resources,
    and where tank_designer_view.gui puts each slot's button (slot_positions, in the chassis' slot order).
    Prototype: Tools/prototypes/tanks/tank_designs.py."""
    import hoi4_tanks
    import hoi4_gui as gui
    types = {t: hoi4_tanks.type_info(tanks, t) for t in sorted(tanks.eq) if tanks.archetype(t) in tanks.tank_archetypes
             and t not in tanks.tank_archetypes and "_chassis" in t}
    for t, info in types.items():  # the fixed design of the chassis: names and pictures of the AI's designs
        info["legacy"] = chassis_design(t, equipment) or chassis_design(info["family"], equipment)
        info["name"] = loc.get(info["family"]) or loc.get(t) or t  # "Improved Light Tank"
        res = get(tanks.eq.get(t, []), "resources") or get(tanks.eq.get(info["archetype"], []), "resources")
        info["resources"] = {k: int(float(v)) for k, _, v in (res or [])}
    modules = {m: hoi4_tanks.module_info(tanks, m) for m in sorted(tanks.modules)}
    for m, info in modules.items():
        info["name"] = loc.get(m) or m
    upgrades = {u: hoi4_tanks.upgrade_info(tanks, u, pdx_json) for u in sorted(tanks.upgrades)}
    for u, info in upgrades.items():
        name = loc.get(u) or u
        info["name"] = loc.get(name.strip("$")) or name  # "$tank_engine_upgrade$"
    slot_names, cats = {}, {}
    for a in tanks.tank_archetypes:
        for slot, (_, slot_cats) in tanks.slots(a).items():
            name = loc.get(f"EQ_MOD_SLOT_{slot}_TITLE") or slot
            slot_names[slot] = loc.get(name.strip("$")) or name
            for c in slot_cats:
                cats[c] = loc.get(f"EQ_MOD_CAT_{c}_TITLE") or c
    for info in modules.values():
        if info["category"]:
            cats.setdefault(info["category"], loc.get(f"EQ_MOD_CAT_{info['category']}_TITLE") or info["category"])
    # pos_custom_module_slot_window_N: the place of the chassis' Nth slot in the equipment_modules container
    positions = {}
    win = gui.window(hoi4, "tank_designer_view.gui", "tank_designer_view")
    for k, _, v in win:
        if k == "containerWindowType" and gui.kv(v, "name") == "equipment_modules":
            consts = {c: x for c, _, x in v if isinstance(c, str) and c.startswith("@")}  # the container's own @constants
            for k2, _, p in v:
                name = gui.kv(p, "name") if isinstance(p, list) else None
                if k2 == "positionType" and name and name.startswith("pos_custom_module_slot_window_"):
                    pos = gui.kv(p, "position")
                    x, y = (consts.get(gui.kv(pos, a), gui.kv(pos, a)) for a in ("x", "y"))
                    positions[int(name.rsplit("_", 1)[1])] = [int(gui.num(x)), int(gui.num(y))]
    doc = {"types": types,
           "archetypes": {a: hoi4_tanks.archetype_info(tanks, a) for a in sorted(tanks.tank_archetypes)},
           "archetype_names": {a: loc.get(a) or a for a in sorted(tanks.tank_archetypes)},
           "modules": modules,
           "categories": dict(sorted(cats.items())), "slot_names": dict(sorted(slot_names.items())),
           "slot_positions": [positions[i] for i in sorted(positions)],
           "upgrades": upgrades,
           "tech_modules": {t: sorted(set(ms)) for t, ms in sorted(tanks.tech_modules.items())
                            if any(m in tanks.modules for m in ms)},
           "ai": hoi4_tanks.ai_groups(tanks, pdx_json, tech_ai)}
    (out / "common" / "hoi4_tank_designs.json5").write_text(
        "// Generated by hoi4_convert.py from common/units/equipment (tank chassis, modules, upgrades), "
        "common/technologies and common/ai_equipment\n" + json.dumps(doc, ensure_ascii=False, indent=0) + "\n",
        encoding="utf-8")
    print(f"Tank designs: {len(types)} chassis types, {len(doc['modules'])} modules, {len(doc['ai'])} AI design groups, "
          f"{len(designs.all)} country designs ({sum(1 for d in designs.all.values() if d['name'] == d['type'])} default)")


def write_navy(hoi4: Path, out: Path, existing_tags, loc):
    """The navy (Man the Guns), from Tools/hoi4_ships.py (rules and their uncertainties in its docstring; prototype
    Tools/prototypes/navy/ship_designs.py):
    - common/hoi4_ship_designs.json5: the hulls (archetype, year, base stats, resources, naval dominance, slots,
      default modules), the modules (category, add / multiply / average stats, add_equipment_type), the ship
      sub-units (hull archetype, types, armour modules, priority, organisation, supply) and every country's
      designs (history variants and the default designs their ships use: hull, ship type, modules, stats); the
      technologies' hulls and modules, the modules only special projects unlock, the ship name groups and
      common/ai_equipment's naval design groups (the AI designer's, Hoi4ShipDesigns);
    - common/hoi4_navy.json5: each country's 1936 fleets from the naval OOB its history runs with our DLC
      (set_naval_oob): fleet (name, home naval base), task forces (name, location), ships (name, ship type: the
      OOB's definition, design, experience factor, pride of the fleet); and its convoys (set_convoys, the last one
      that counts at the start), and its ships under construction (add_equipment_production of a ship hull: design,
      dockyards requested, progress of the first ship, amount).
    - The convoy (common/units/equipment/convoys.txt, the one model): written as the design "convoy" of the ship type
      "convoy" (no sub-unit: its organisation is the equipment's max_organisation), so a raid's convoys fight in
      naval battles like ships. Its weapons are left out (offensive_weapons = no: they never fire).
    Returns the number of ships."""
    import hoi4_ships as hs
    data = hs.ShipData(hoi4)
    designs = hs.Designs(data)
    names = hs.load_name_groups(hoi4)
    roots = {}
    for f in sorted((hoi4 / "history" / "countries").glob("*.txt")):
        roots[f.name[:3]] = parse_pdx(read_text(f))
        designs.history(f.name[:3], roots[f.name[:3]])
    navy = {}
    for tag, root in roots.items():
        if tag not in existing_tags:
            continue
        oob = hs.naval_oob_name(root)
        path = hoi4 / "history" / "units" / f"{oob}.txt" if oob else None
        if path is None or not path.exists():
            continue
        oob_root = parse_pdx(read_text(path))
        fl = hs.fleets(data, designs, names, tag, oob_root)
        lines = hs.naval_lines(data, designs, tag, oob_root)
        for f in fl:
            for tf in f["task_forces"]:
                for sh in tf["ships"]:
                    sh["type"] = sh.pop("definition") or designs.all[sh["design"]]["ship_type"]
                    del sh["hull"]
                    if not sh["experience"]:
                        del sh["experience"]
                    if not sh["pride"]:
                        del sh["pride"]
        if any(tf["ships"] for f in fl for tf in f["task_forces"]) or lines:
            navy[tag] = {"oob": oob, "fleets": fl}
        if lines:
            navy[tag]["lines"] = lines
    for tag, root in sorted(roots.items()):
        if tag not in existing_tags:
            continue
        convoys = [v for v in history_values(root, "set_convoys", []) if str(v).isdigit()]
        if convoys and int(convoys[-1]) > 0:
            navy.setdefault(tag, {"oob": None, "fleets": []})["convoys"] = int(convoys[-1])
    hulls = {}
    for t in sorted(data.eq):
        if t in data.archetypes:
            continue
        hulls[t] = {"archetype": data.archetype(t), "year": data.year(t), "name": loc.get(t) or t,
                    "stats": {k: round(v, 4) for k, v in sorted(data.base_stats(t).items())},
                    "resources": data.resources(t), "dominance": data.dominance(t), "types": data.hull_type(t),
                    "slots": [[slot, req, cats] for slot, (req, cats) in data.slots(t).items()],
                    "default": data.default_modules(t), "parent": get(data.eq[t], "parent")}
    modules = {}
    for m, body in sorted(data.modules.items()):
        modules[m] = {"category": get(body, "category"), "name": loc.get(m) or m,
                      "add": hs.stats_of(get(body, "add_stats")), "mult": hs.stats_of(get(body, "multiply_stats")),
                      "average": hs.stats_of(get(body, "add_average_stats")),
                      "types": [v for k, _, v in body if k == "add_equipment_type"]}
    sub_units = {n: dict(s, name=loc.get(n) or n) for n, s in sorted(data.sub_units.items())}
    convoy = {}
    for top, _, block in parse_pdx(read_text(hoi4 / "common" / "units" / "equipment" / "convoys.txt")):
        if top == "equipments" and isinstance(block, list):
            convoy = next((b for n, _, b in block if n == "convoy" and isinstance(b, list)), convoy)
    weapons = {"lg_attack", "hg_attack", "torpedo_attack", "sub_attack", "anti_air_attack"}
    convoy_stats = {k: float(v) for k, _, v in convoy if k not in weapons and k != "year"
                    and isinstance(v, str) and re.fullmatch(r"-?\d+(\.\d+)?", v)}
    sub_units["convoy"] = {"hull": None, "types": ["convoy"], "modules": [], "priority": 0,
                           "organisation": convoy_stats.pop("max_organisation", 30.0), "supply": 0.0,
                           "hit_profile_mult": 1.0, "name": loc.get("convoy") or "Convoy"}
    used = {sh["design"] for c in navy.values() for f in c["fleets"] for tf in f["task_forces"] for sh in tf["ships"]}
    used |= {l["design"] for c in navy.values() for l in c.get("lines", [])}
    doc = {"hulls": hulls, "modules": modules, "ship_types": sub_units,
           "archetype_names": {a: loc.get(a) or a for a in sorted(data.archetypes)},
           "designs": dict({d: v for d, v in sorted(designs.all.items()) if v["tag"] in existing_tags or d in used},
                           convoy={"tag": None, "name": loc.get("convoy") or "Convoy", "hull": None, "archetype": "convoy",
                                   "ship_type": "convoy", "year": 1910, "stats": convoy_stats, "modules": {}}),
           "project_modules": sorted(data.project_modules),
           "name_groups": {n: {"ordered": [[k, v] for k, v in sorted(g["ordered"].items())], "fallback": g["fallback"],
                               "types": g["types"], "countries": g["countries"]}
                           for n, g in sorted(names.items()) if not g["countries"] or set(g["countries"]) & set(existing_tags)},
           "ai": hs.ai_groups(data, pdx_json, tech_ai),
           "tech_hulls": {t: sorted(set(v)) for t, v in sorted(data.tech_equipment.items()) if v},
           "tech_modules": {t: sorted(set(v)) for t, v in sorted(data.tech_modules.items()) if v}}
    (out / "common" / "hoi4_ship_designs.json5").write_text(
        "// Generated by hoi4_convert.py (Tools/hoi4_ships.py) from common/units (ship hulls, modules, sub-units), "
        "common/technologies and the countries' create_equipment_variant\n" + json.dumps(doc, ensure_ascii=False, indent=0) + "\n",
        encoding="utf-8")
    (out / "common" / "hoi4_navy.json5").write_text(
        "// Generated by hoi4_convert.py (Tools/hoi4_ships.py) from history/units' naval OOBs (set_naval_oob)\n"
        + json.dumps(navy, ensure_ascii=False, indent=0) + "\n", encoding="utf-8")
    ships = sum(len(tf["ships"]) for c in navy.values() for f in c["fleets"] for tf in f["task_forces"])
    print(f"Navy: {len(hulls)} hulls, {len(modules)} modules, {len(doc['designs'])} ship designs; "
          f"{len(navy)} countries with {ships} ships")
    return ships


def chassis_design(chassis, equipment):
    """The tank design a chassis technology makes buildable: the chassis' derived_variant_name (light_tank_chassis_1
    -> light_tank_equipment_1), else the same name with _equipment_ (light_tank_destroyer_chassis_1 ->
    light_tank_destroyer_equipment_1); when neither is defined (light_tank_chassis_0, "also great war tank"), the
    newest design of its archetype no newer than the chassis (gw_tank_equipment). None for no design."""
    derived = load_derived(None).get(chassis)
    if derived in equipment:
        return derived
    named = chassis.replace("_chassis_", "_equipment_")  # tank destroyer, artillery and AA chassis have no derived name
    if named != chassis and named in equipment:
        return named
    c = equipment.get(chassis)
    if not c or not derived:
        return None
    fits = [(e["year"], n) for n, e in equipment.items()
            if e["archetype"] == c["archetype"] and "chassis" not in n and e["buildable"] and e["year"] <= c["year"]]
    return max(fits)[1] if fits else None


_derived = {}


def load_derived(hoi4):
    """{chassis: derived_variant_name} from common/units/equipment (cached; the first call needs the HOI4 path)."""
    if not _derived and hoi4 is not None:
        for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
            for _, _, block in parse_pdx(read_text(f)):
                for name, _, eq in (block if isinstance(block, list) else []):
                    if isinstance(eq, list) and isinstance(get(eq, "derived_variant_name"), str):
                        _derived[name] = get(eq, "derived_variant_name")
    return _derived


_project_equipment = {}


def load_project_equipment(hoi4):
    """{equipment: special project} for every equipment a special project names (common/special_projects/projects:
    project_output enable_equipments, add_equipment_production and the like). HOI4 researches these in facilities
    (Gotterdammerung), not through technologies. Cached; the first call needs the HOI4 path."""
    if not _project_equipment and hoi4 is not None:
        names = set(load_parent(hoi4))

        def scan(items, project):
            for k, _, v in (items if isinstance(items, list) else []):
                for tok in (k, v):
                    if isinstance(tok, str) and tok in names:
                        _project_equipment.setdefault(tok, project)
                if isinstance(v, list):
                    scan(v, project)
        for f in sorted((hoi4 / "common" / "special_projects" / "projects").glob("*.txt")):
            for project, _, body in parse_pdx(read_text(f)):
                if isinstance(body, list):
                    scan(body, project)
    return _project_equipment


_parents = {}


def load_parent(hoi4: Path):
    """{equipment: parent} from common/units/equipment (cached)."""
    if not _parents:
        for f in sorted((hoi4 / "common" / "units" / "equipment").glob("*.txt")):
            for _, _, block in parse_pdx(read_text(f)):
                for name, _, eq in (block if isinstance(block, list) else []):
                    if isinstance(eq, list):
                        _parents[name] = get(eq, "parent")
    return _parents


def describe_equipment(tag, buildable, equipment, tech_equipment, loc, sprite_names):
    """Adds what the production screen shows to each of a country's buildable equipment (in place): `name` (the
    country's design name, FRA_infantry_equipment_1 "MAS-36", else the generic one), `general` (infantry_equipment_1
    "Infantry Equipment I"), `archetype_name`, `resources` (what a factory building it uses) and `sprite`, the
    picture HOI4 uses: the technology that unlocks it
    (GFX_FRA_infantry_weapons1_medium, then GFX_infantry_weapons1_medium), then the equipment, then its `picture`."""
    tech_of = {}
    for tech, es in sorted(tech_equipment.items()):
        for e in es:
            tech_of.setdefault(e, tech)
    for arch, b in buildable.items():
        eq = b["equipment"]
        general = loc.get(eq) or loc.get(arch) or eq
        b["name"] = loc.get(f"{tag}_{eq}") or general
        b["general"] = general
        b["archetype_name"] = loc.get(arch) or arch
        b["resources"] = dict((equipment.get(eq) or {}).get("resources") or {})
        techs = [tech_of.get(eq), tech_of.get(eq.replace("_equipment_", "_chassis_"))]
        names = []
        for tech in [x for x in techs if x]:
            for v in (tech, tech.replace("_chassis", "")):
                names += [f"GFX_{tag}_{v}_medium", f"GFX_{v}_medium"]
        names += [f"GFX_{tag}_{eq}_medium", f"GFX_{eq}_medium"]
        pic = (equipment.get(eq) or {}).get("picture")
        if pic:
            names += [f"GFX_{tag}_{pic}_medium", f"GFX_{pic}_medium"]
        names.append(f"GFX_archetype_{arch}_medium")
        b["sprite"] = next((n for n in names if n in sprite_names), None)


def load_tech_equipment(hoi4: Path):
    """{technology: [equipment it enables]} from common/technologies (enable_equipments)."""
    techs = {}
    for f in sorted((hoi4 / "common" / "technologies").glob("*.txt")):
        for key, _, block in parse_pdx(read_text(f)):
            if key != "technologies" or not isinstance(block, list):
                continue
            for name, _, t in block:
                if isinstance(t, list):
                    en = get(t, "enable_equipments")
                    if isinstance(en, list):
                        techs[name] = values(en)
    return techs


def load_tech_subunits(hoi4: Path):
    """{technology: [sub-units it enables]} from common/technologies (enable_subunits; DLC-limited ones too)."""
    techs = {}
    for f in sorted((hoi4 / "common" / "technologies").glob("*.txt")):
        for key, _, block in parse_pdx(read_text(f)):
            if key != "technologies" or not isinstance(block, list):
                continue
            for name, _, t in block:
                if not isinstance(t, list):
                    continue
                for k, _, en in t:
                    if k == "enable_subunits" and isinstance(en, list):
                        techs.setdefault(name, []).extend(v for kk, _, v in en if kk is None or kk not in ("limit",))
                        techs[name].extend(kk for kk, _, v in en if kk not in (None, "limit") and v is None)
    for name, subs in techs.items():
        techs[name] = sorted({s for s in subs if isinstance(s, str)})
    return techs


# sub-units the division designer never offers (army HQs, intelligence decoys)
DESIGNER_EXCLUDED = ("fake_intel_unit",)


def designer_sub_units(subs):
    """Land sub-units a division template can use: battalions and support companies, not HQs."""
    return {n for n, s in subs.items() if s["land"] and not n.startswith("hq_") and n not in DESIGNER_EXCLUDED}


def known_technologies(country_root):
    """Technologies a country's history sets at the start."""
    known = set()
    for block in collect_blocks(country_root, "set_technology", []):
        for k, _, v in block:
            if isinstance(k, str) and str(v) != "0":
                known.add(k)
    return known


def available_equipment(country_root, equipment, tech_equipment, land_archetypes):
    """What a country can build at the start, per land archetype: the newest buildable equipment that its history's
    set_technology unlocks. Special project equipment (load_project_equipment: helicopters, land cruisers, super-heavy
    artillery, researched in facilities) is not buildable. {archetype: {"equipment", "cost"}}.
    Tanks: a bare chassis is not buildable here (the 1936 lines build designs, which cost the modules too), and a
    design (light_tank_equipment_N) needs the technology of its chassis (light_tank_chassis_N)."""
    known = known_technologies(country_root)
    unlocked = {e for t in known for e in tech_equipment.get(t, [])}
    unlocked |= {chassis_design(e, equipment) for e in unlocked if "chassis" in e} - {None}
    best = {}
    for name, info in sorted(equipment.items()):
        arch = info["archetype"]
        if arch not in land_archetypes or not info["buildable"] or not info["cost"]:
            continue
        if "chassis" in name or name in load_project_equipment(None) or name not in unlocked:
            continue  # a tank design comes with its chassis technology (chassis_design)
        rank = (info["year"], info["cost"])
        if arch not in best or rank > best[arch][0]:
            best[arch] = (rank, {"equipment": name, "cost": info["cost"]})
    return {a: b for a, (_, b) in best.items()}


def live_items(items, alternative=False):
    """The (key, value) lines of a history block that count at the 1936 start. Of an if / else_if / else chain only
    the if branch counts: HOI4 runs one of them, and the history files repeat the same lines in each (DLC variants).
    A branch that cannot run with the DLC we count as owned (hoi4_dlc: `limit = { NOT = { has_dlc = <owned> } }` or
    `limit = { has_dlc = <not owned> }`) is skipped and its alternative (the next else_if / else, beside it or
    nested in it) counts instead. Date blocks after the start (1939.1.1 = { ... }, the later bookmark) are skipped."""
    for k, _, v in (items if isinstance(items, list) else []):
        key = k.lower() if isinstance(k, str) else ""
        if key == "if" and isinstance(v, list):
            alternative = has_not_dlc(get(v, "limit"))
            if alternative:  # an else nested in the if is its alternative too
                nested = [x for x in v if isinstance(x[0], str) and x[0].lower() in ("else", "else_if")]
                for pair in live_items(nested, True):
                    yield pair
                    alternative = False  # a nested one ran: not the ones beside the if
            else:
                yield k, v
            continue
        if key in ("else", "else_if"):
            if not alternative or not isinstance(v, list):
                continue
            if key == "else_if" and has_not_dlc(get(v, "limit")):
                continue  # still looking for the branch that runs
            alternative = False
            yield k, v
            continue
        alternative = False
        if isinstance(k, str) and re.fullmatch(r"\d+\.\d+\.\d+", k) and \
                tuple(int(x) for x in k.split(".")) > (int(OOB_START), 1, 1):
            continue
        yield k, v


def collect_blocks(items, key, out):
    """Every block called KEY at any depth (inside if blocks and the like), of the lines that count at the start
    (live_items: one branch of an if chain, by the DLC we count as owned; no later date blocks)."""
    for k, v in live_items(items):
        if k == key and isinstance(v, list):
            out.append(v)
        elif isinstance(v, list):
            collect_blocks(v, key, out)
    return out


def starting_equipment(hoi4: Path, oob_root, country_root, equipment, land_archetypes, tank_design=None):
    """A country's 1936 production lines (add_equipment_production in its OOB's instant_effect) and starting stockpile
    (add_equipment_to_stockpile in its history), land equipment only. Lines: equipment, archetype, factories,
    efficiency (0..1), cost. Stockpile: archetype -> amount; the history often lists the same stock twice, in a DLC
    and a no-DLC branch, so per archetype the largest amount counts rather than the sum.
    Tanks (TANK_DESIGN(type, version_name, creator) -> (design id, archetype, cost)): a line builds a design (the
    No Step Back OOB's `type = light_tank_chassis_2 version_name = "Panzer II"`)."""
    lines = []
    for p in collect_blocks(oob_root, "add_equipment_production", []):
        eq = get(p, "equipment")
        kind = get(eq, "type") if isinstance(eq, list) else None
        tank = tank_design(kind, get(eq, "version_name"), get(eq, "creator")) if tank_design and kind else None
        info = {"archetype": tank[1], "cost": tank[2]} if tank else equipment.get(kind or "")
        if tank:
            kind = tank[0]
        if not info or info["archetype"] not in land_archetypes or not info["cost"]:
            continue
        try:
            factories = int(float(get(p, "requested_factories", 1)))
            efficiency = float(get(p, "efficiency", 10)) / 100
        except (TypeError, ValueError):
            continue
        lines.append({"equipment": kind, "archetype": info["archetype"], "factories": factories,
                      "efficiency": efficiency, "cost": info["cost"]})
    stock = {}
    for s in collect_blocks(country_root, "add_equipment_to_stockpile", []):
        info = equipment.get(get(s, "type") or "")
        if not info or info["archetype"] not in land_archetypes:
            continue
        try:
            amount = int(float(get(s, "amount", 0)))
        except (TypeError, ValueError):
            continue
        stock[info["archetype"]] = max(stock.get(info["archetype"], 0), amount)
    return lines, stock


def convert_oob(hoi4: Path, out: Path, existing_tags, ruling_party):
    """HOI4 1936 land orders of battle -> history/units/oob_1936.json5 (GAME data: templates,
    divisions with resolved names, regiment stats) plus one engine unit type per division main
    regiment type (units/<type>.json5, the format the StarterKit unit system loads).

    Uses the land OOB each country's history runs with the DLC we count as owned (active_oob_names:
    Ethiopia's By Blood Alone OOB has 21 divisions with irregulars, the base one 13); tank designs come
    from the No Step Back OOB. Naval and air OOBs are not converted. Countries that own no land
    at the start (releasables) are skipped."""
    names = load_division_name_groups(hoi4)
    subs = load_sub_units(hoi4)
    import hoi4_gui as gui
    equipment = load_equipment_info(hoi4)
    projects = load_project_equipment(hoi4)  # facility equipment: never buildable from technologies
    load_derived(hoi4)  # chassis -> tank design (chassis_design)
    print(f"Special projects: {len(projects)} equipment researched in facilities")
    tech_equipment = load_tech_equipment(hoi4)
    tech_subunits = load_tech_subunits(hoi4)
    tech_gated = {s for v in tech_subunits.values() for s in v}
    designer_subs = designer_sub_units(subs)
    loc = load_localisation(hoi4 / "localisation" / "english")
    def has_texture(s):
        return gui.find_image(hoi4, s.get("texture"), s.get("root")) is not None
    sprite_names = {n for n, s in gui.load_sprites(hoi4).items() if has_texture(s)}  # pictures that exist
    land_archetypes = {a for n in designer_subs for a in subs[n]["need"]}
    import hoi4_tanks
    tanks = hoi4_tanks.TankData(hoi4)
    designs = hoi4_tanks.Designs(tanks)
    for f in sorted((hoi4 / "history" / "countries").glob("*.txt")):  # first every country's history designs: a
        if f.name[:3] in existing_tags:                                  # line may build another country's (creator)
            designs.history(f.name[:3], parse_pdx(read_text(f)))
    described = {}

    def describe_design(did):
        """What the production screen shows of a tank design: its name, the generic name and picture of the legacy
        design of its chassis (light_tank_chassis_2 -> light_tank_equipment_2: "Light Tank II", the creator's own
        picture), its history icon when it has one."""
        if did in described:
            return described[did]
        d = designs.all[did]
        legacy = chassis_design(d["type"], equipment) or chassis_design(hoi4_tanks.type_info(tanks, d["type"])["family"], equipment)
        b = {"equipment": legacy or d["archetype"]}
        describe_equipment(d["tag"], {d["archetype"]: b}, equipment, tech_equipment, loc, sprite_names)
        name = b["general"] if d["name"] == d["type"] else d["name"]
        sprite = d["icon"] if d.get("icon") in sprite_names else b["sprite"]
        # resources: the chassis's own (what the modules add is not counted)
        described[did] = {"name": name, "general": name, "archetype_name": b["archetype_name"], "sprite": sprite,
                          "resources": dict((equipment.get(d["type"]) or {}).get("resources") or {}), "legacy": legacy}
        return described[did]

    countries = {}
    used_subs = set()
    main_types = set()
    for f in sorted((hoi4 / "history" / "countries").glob("*.txt")):
        tag = f.name[:3]
        if tag not in existing_tags:
            continue
        found = []
        country_root = parse_pdx(read_text(f))
        collect_oob_names(country_root, found)
        # the OOB HOI4 runs with the DLC we own (Ethiopia's By Blood Alone OOB, Shanxi's, the Raj's...); then the
        # base one
        active = []
        active_oob_names(country_root, active)
        base = [o for o in active if o.startswith(f"{tag}_{OOB_START}")]
        base += [o for o, dlc in found if not dlc and o.startswith(f"{tag}_{OOB_START}")]
        base += [o for o, _ in found if o == f"{tag}_{OOB_START}"]  # fallback: plain TAG_1936
        path = hoi4 / "history" / "units" / f"{base[0]}.txt" if base else None
        if path is None or not path.exists():
            continue
        root = parse_pdx(read_text(path))

        templates = {}
        def slots(block):
            """[(sub-unit, x, y)] of a template's regiments / support block, in file order."""
            out = []
            for k, _, v in (block or []):
                if k in subs:
                    out.append((k, int(float(get(v, "x", 0) or 0)), int(float(get(v, "y", 0) or 0))))
            return out

        for t in get_all(root, "division_template"):
            reg_slots = slots(get(t, "regiments"))
            sup_slots = slots(get(t, "support"))
            rs_slots = slots(get(t, "regimental_support"))  # one company under a brigade: x is its column
            regs = [k for k, _, _ in reg_slots]
            sups = [k for k, _, _ in sup_slots]
            rsups = [k for k, _, _ in rs_slots]
            if not regs:
                continue
            # HOI4 shows a division by its highest-priority regiment
            main = max(regs, key=lambda r: subs[r]["priority"])
            # priority: reinforcement priority of the template, 0 reserve, 1 normal (default), 2 elite
            templates[get(t, "name")] = {"regiments": regs, "support": sups, "main": main,
                                         # division designer grid: [column, row] per regiment, row per support
                                         "grid": [[x, y] for _, x, y in reg_slots],
                                         "support_grid": [y for _, _, y in sup_slots],
                                         "regimental_support": rsups, "regimental_grid": [x for _, x, _ in rs_slots],
                                         "priority": int(get(t, "priority", 1) or 0),
                                         "names_group": get(t, "division_names_group")}

        # new divisions are named from the template's names group: its fallback format, numbered after the
        # highest number the 1936 divisions of the template use
        for t in templates.values():
            fallback, _ = names.get(t["names_group"], (None, {}))
            t["name_format"] = fallback
            t["next_number"] = 1

        divisions = []
        counters = {}
        for units in get_all(root, "units"):
            for d in get_all(units, "division"):
                tname = get(d, "division_template")
                t = templates.get(tname)
                if t is None:
                    continue
                name = get(d, "name")
                dn = get(d, "division_name")
                if not name and isinstance(dn, list):
                    n = int(get(dn, "name_order", 0) or 0)
                    fallback, ordered = names.get(t["names_group"], (None, {}))
                    fmt = ordered.get(n) or fallback
                    name = format_division_name(fmt, n) if fmt and n else None
                    t["next_number"] = max(t["next_number"], n + 1)
                if not name:
                    counters[tname] = counters.get(tname, 0) + 1
                    name = f"{tname} {counters[tname]}"
                divisions.append({
                    "name": name,
                    "template": tname,
                    "location": int(get(d, "location", 0)),
                    "experience": float(get(d, "start_experience_factor", 0) or 0),
                    "equipment": float(get(d, "start_equipment_factor", 1) or 1),
                })
                used_subs.update(t["regiments"] + t["support"] + t["regimental_support"])
                main_types.add(t["main"])
        if divisions:
            # tanks are designs (No Step Back, every DLC owned): the No Step Back OOB names them (its lines'
            # version_name, its divisions' force_equipment_variants); it differs from the base OOB only there and
            # in officers
            nsb = [o for o, dlc in found if dlc and "_nsb" in o and o.startswith(f"{tag}_{OOB_START}")]
            nsb_path = next((hoi4 / "history" / "units" / f"{o}.txt" for o in sorted(nsb, key=len)
                             if (hoi4 / "history" / "units" / f"{o}.txt").exists()), None)
            tank_root = parse_pdx(read_text(nsb_path)) if nsb_path else root
            known = known_technologies(country_root)
            tank_types, _ = tanks.unlocked(known)

            def tank_design(kind, version=None, creator=None):
                """(design id, archetype, cost) of a tank a line builds or a division holds: the named design, else
                the country's newest of the archetype, else a default design of the type (or its newest unlocked
                tier); None for no tank. A legacy design (light_tank_equipment_2, the base OOB) counts as its
                archetype."""
                arch = tanks.archetype(kind) if kind in tanks.eq else None
                t = kind if arch in tanks.tank_archetypes else None
                if t is None:
                    arch = (equipment.get(kind) or {}).get("archetype")
                    if arch not in tanks.tank_archetypes:
                        return None
                did = f"{creator or tag}:{version}" if version else None
                if did not in designs.all:
                    did = designs.best(tag, arch, tank_types | ({t} if t else set()))
                if did is None:
                    t = t or designs.newest_type(arch, tank_types)
                    did = designs.default(tag, t) if t else None
                return (did, arch, designs.all[did]["cost"]) if did else None

            lines_, stock = starting_equipment(hoi4, tank_root, country_root, equipment, land_archetypes, tank_design)
            buildable = available_equipment(country_root, equipment, tech_equipment, land_archetypes)
            buildable = {a: b for a, b in buildable.items() if a not in tanks.tank_archetypes}  # no legacy designs
            # per tank archetype its newest design it may build; a default design where it needs the archetype
            # (its templates, stockpile or lines) and has none
            needed = {a for t in templates.values() for u in t["regiments"] + t["support"] + t["regimental_support"]
                      for a in subs[u]["need"]} | set(stock)
            held_only = {}  # archetypes it holds but can't build (Finland's 34 light tanks, no chassis technology)
            for arch in sorted(tanks.tank_archetypes):
                did = designs.best(tag, arch, tank_types)
                if did is None and arch in needed:
                    t = designs.newest_type(arch, tank_types)
                    if t:
                        did = designs.default(tag, t)
                    elif designs.oldest_type(arch):
                        held_only[arch] = designs.default(tag, designs.oldest_type(arch))
                if did:
                    buildable[arch] = {"equipment": did, "cost": designs.all[did]["cost"]}
            # the design its divisions hold (force_equipment_variants), the most common per archetype
            forced = {}
            for units in get_all(tank_root, "units"):
                for dv in get_all(units, "division"):
                    for k, _, v in (get(dv, "force_equipment_variants") or []):
                        r = tank_design(k, get(v, "version_name"), get(v, "owner")) if isinstance(v, list) else None
                        if r:
                            forced.setdefault(r[1], {}).setdefault(r[0], 0)
                            forced[r[1]][r[0]] += 1
            start_versions = {a: max(c.items(), key=lambda x: (x[1], x[0]))[0] for a, c in sorted(forced.items())}
            for a, did in held_only.items():
                start_versions.setdefault(a, did)

            def rank(e):
                d = designs.all.get(e)
                return (d["year"], d["order"]) if d else ((equipment.get(e) or {}).get("year") or 0,
                                                          (equipment.get(e) or {}).get("cost") or 0)
            for p in lines_:  # what a 1936 line builds is buildable, whatever the technology check says, unless
                # the technologies give something newer (SOV builds light tank I, knows light tank II): then the
                # line can switch to it
                now = buildable.get(p["archetype"])
                if now is None or rank(p["equipment"]) >= rank(now["equipment"]):
                    buildable[p["archetype"]] = {"equipment": p["equipment"], "cost": p["cost"]}
            plain = {a: b for a, b in buildable.items() if b["equipment"] not in designs.all}
            describe_equipment(tag, plain, equipment, tech_equipment, loc, sprite_names)
            for a, b in buildable.items():
                if b["equipment"] in designs.all:
                    b.update(describe_design(b["equipment"]))
            unlocked = {s for tech in known for s in tech_subunits.get(tech, [])}
            # a technology unlocks it, or no technology gates it and it is active (active alone doesn't do:
            # mechanized is active and still needs its technology)
            # and it has its equipment: every archetype it needs is buildable or in the stockpile (rocket artillery
            # and anti-air are active and ungated, their equipment is not)
            has_equipment = set(buildable) | set(stock)
            usable = sorted(n for n in designer_subs
                            if (n in unlocked or (subs[n]["active"] and n not in tech_gated))
                            and all(a in has_equipment for a in subs[n]["need"]))
            countries[tag] = {"ideology": ruling_party.get(tag) or "neutrality",
                              "sub_units": usable,  # what its division designer offers at the start
                              "equipment": buildable,
                              "templates": {k: {kk: vv for kk, vv in v.items() if kk != "names_group"}
                                            for k, v in templates.items()},
                              "divisions": divisions, "production": lines_, "stockpile": stock,
                              "start_versions": start_versions}

    # Only land equipment (sub-units also cover ships and planes): what the designer's sub-units use
    land_archetypes = {a for name in designer_subs for a in subs[name]["need"]}
    for c in countries.values():
        c["production"] = [p for p in c["production"] if p["archetype"] in land_archetypes]
        c["stockpile"] = {a: n for a, n in c["stockpile"].items() if a in land_archetypes}
        c["equipment"] = {a: e for a, e in sorted(c["equipment"].items()) if a in land_archetypes}

    def j(v):
        return json.dumps(v, ensure_ascii=False)

    lines = ["{", f"  // Generated from HOI4 history/units ({OOB_START} land OOBs) and common/units",
             f'  date: "{OOB_START}.1.1",', "  sub_units: {"]
    for name in sorted(used_subs | designer_subs):
        subs[name]["name"] = loc.get(name) or name.replace("_", " ").capitalize()  # display name (localisation)
        lines.append(f"    {name}: {j(subs[name])},")
    lines += ["  },"]
    # sub-unit groups (the division designer's battalion categories): group -> name (group_<g>_title)
    groups = sorted({subs[n]["group"] for n in used_subs | designer_subs})
    lines.append(f"  sub_unit_groups: {j({g: loc.get(f'group_{g}_title') or g.replace('_', ' ').title() for g in groups})},")
    # per land archetype the stats of its newest 1936 design: a division's equipment stats when it holds no version
    # the equipment catalogue knows (special project equipment)
    combat = load_equipment_combat(hoi4)
    lines.append(f"  archetype_stats: {j({a: combat[a] for a in sorted(land_archetypes) if a in combat})},")
    lines += ["  countries: {"]
    for tag, c in sorted(countries.items()):
        lines.append(f"    {tag}: {{")
        lines.append(f"      ideology: {j(c['ideology'])},")
        lines.append(f"      sub_units: {j(c['sub_units'])},")
        lines.append("      templates: {")
        for tname, t in c["templates"].items():
            lines.append(f"        {j(tname)}: {j(t)},")
        lines.append("      },")
        lines.append("      divisions: [")
        for d in c["divisions"]:
            lines.append(f"        {j(d)},")
        lines.append("      ],")
        # 1936 production lines (land equipment) and starting stockpile, archetype -> amount
        lines.append("      production: [")
        for p in c["production"]:
            lines.append(f"        {j(p)},")
        lines.append("      ],")
        lines.append(f"      stockpile: {j(c['stockpile'])},")
        # what it can build at the start: archetype -> newest unlocked equipment and its build cost
        lines.append(f"      equipment: {j(c['equipment'])},")
        # tanks: the design its divisions hold per archetype (force_equipment_variants), where the OOB names one
        lines.append(f"      start_versions: {j(c['start_versions'])},")
        lines.append("    },")
    lines += ["  }", "}", ""]
    (out / "history" / "units").mkdir(parents=True, exist_ok=True)
    (out / "history" / "units" / f"oob_{OOB_START}.json5").write_text("\n".join(lines), encoding="utf-8")
    write_equipment_catalog(hoi4, out, sorted(countries), equipment, tech_equipment, loc, sprite_names, land_archetypes,
                            designs, describe_design, tanks)
    write_tank_designs(hoi4, out, tanks, designs, equipment, loc)

    # Engine unit types (StarterKit format), one per division main type. speed = days per province. Every battalion
    # type counts: a template made in the division designer can have any of them as its main type.
    main_types |= {n for n in designer_subs if subs[n]["group"] != "support"}
    (out / "units").mkdir(parents=True, exist_ok=True)
    for f in (out / "units").glob("*.json5"):
        f.unlink()
    for name in sorted(main_types):
        u = subs[name]
        days = max(1, round(12.0 / max(u["speed"], 1.0)))
        text = (
            "{\n  // Generated from HOI4 common/units: a division's main regiment type\n"
            f'  id: "{name}",\n  name: {j(name.replace("_", " ").title())},\n  category: "land",\n  version: 1,\n'
            "  cost: { gold: 20 },\n  maintenance: { gold: 1 },\n"
            f"  stats: {{ speed: {days} }},\n"
            '  visual: { type: "billboard", icon: "Icons/Infantry", color_source: "country" },\n'
            f"  hoi4: {{ icon: {j(u['icon'])}, group: {j(u['group'])}, abbreviation: {j(u['abbreviation'])} }}\n}}\n")
        (out / "units" / f"{name}.json5").write_text(text, encoding="utf-8")
    total = sum(len(c["divisions"]) for c in countries.values())
    print(f"Equipment: {sum(len(c['production']) for c in countries.values())} land production lines, "
          f"{sum(1 for c in countries.values() if c['stockpile'])} countries with a starting stockpile, "
          f"archetypes needed {sorted(land_archetypes)}")
    print(f"Armies {OOB_START}: {total} divisions in {len(countries)} countries, "
          f"{sum(len(c['templates']) for c in countries.values())} templates, unit types {sorted(main_types)}")
    return countries, main_types, {n: subs[n] for n in used_subs | designer_subs}


COUNTER_IDEOLOGIES = ["democratic", "communism", "fascism", "neutrality"]  # frame order of the ideology sprite


def convert_front_line(hoi4: Path, out: Path):
    """The battle plan front line (gfx/maparrows arrowType defence_line): mask and pattern as PNGs
    (front_mask.png / front_pattern.png). The band is the top row (own side), the teeth point at the enemy."""
    src = hoi4 / "gfx" / "maparrows"
    dst = out / "gfx" / "maparrows"
    dst.mkdir(parents=True, exist_ok=True)
    Image.open(src / "defensive_line_mask.dds").convert("RGBA").save(dst / "front_mask.png")
    Image.open(src / "defensive_line.dds").convert("RGBA").save(dst / "front_pattern.png")
    # defence_line's alternative mask: the line of a front nobody holds (separate teeth, no band)
    Image.open(src / "defensive_line_unassigned_mask.dds").convert("RGBA").save(dst / "front_unassigned_mask.png")
    # Unconfirmed line while drawing (arrowType magnet_line): the green dashes
    Image.open(src / "stripe_mask.dds").convert("RGBA").save(dst / "preview_mask.png")
    Image.open(src / "stripe_pattern.dds").convert("RGBA").save(dst / "preview_pattern.png")
    # Offensive plan objective line (arrowType offence_line): band in the bottom rows, a tooth pointing up
    Image.open(src / "offensive_line_mask.dds").convert("RGBA").save(dst / "offence_mask.png")
    Image.open(src / "offensive_line.dds").convert("RGBA").save(dst / "offence_pattern.png")
    # offence_line's alternative mask: an offensive nobody is assigned to (hollow teeth)
    Image.open(src / "offensive_line_unassigned_mask.dds").convert("RGBA").save(dst / "offence_unassigned_mask.png")
    # Dragging an offensive: the dotted line through the picked provinces (arrowType virtual_line)
    Image.open(src / "dot_mask.dds").convert("RGBA").save(dst / "dot_mask.png")
    Image.open(src / "dot_pattern.dds").convert("RGBA").save(dst / "dot_pattern.png")
    # Fallback line (arrowType fallback_line): one X per tile; the alternative mask (broken X) when nobody holds it
    Image.open(src / "fall_back_line_mask.dds").convert("RGBA").save(dst / "fallback_mask.png")
    Image.open(src / "fall_back_line.dds").convert("RGBA").save(dst / "fallback_pattern.png")
    Image.open(src / "fall_back_line_unassigned_mask.dds").convert("RGBA").save(dst / "fallback_unassigned_mask.png")
    print("Front line textures")


def convert_move_arrow(hoi4: Path, out: Path, arrow_name="move_thick"):
    """HOI4's unit move arrow (gfx/maparrows/maparrows.txt arrowType move_thick): mask and pattern
    textures as PNGs under gfx/maparrows/ plus its shape parameters in move_arrow.json5.
    Texture layout: left half = body (tiles along the arrow, uses the middle body_uv_scale of the
    height), right half = head; mask rgb*a = coverage, pattern = grayscale colour detail."""
    src = hoi4 / "gfx" / "maparrows"
    root = parse_pdx(read_text(src / "maparrows.txt"))
    arrow = next((a for a in get_all(root, "arrowType") if get(a, "name") == arrow_name), None)
    if arrow is None:
        print(f"  map arrow {arrow_name} not found")
        return
    dst = out / "gfx" / "maparrows"
    dst.mkdir(parents=True, exist_ok=True)
    mask = values(get(arrow, "texture_masks"))[0]
    pattern = values(get(arrow, "texture_patterns"))[0]
    Image.open(hoi4 / mask).convert("RGBA").save(dst / "move_mask.png")
    masks = values(get(arrow, "texture_masks"))
    if len(masks) > 1:  # the alternative mask: an offensive arrow nobody is assigned to (hollow, striped)
        Image.open(hoi4 / masks[1]).convert("RGBA").save(dst / "move_unassigned_mask.png")
    Image.open(hoi4 / pattern).convert("RGBA").save(dst / "move_pattern.png")

    def num(key, default):
        try:
            return float(get(arrow, key, default))
        except (TypeError, ValueError):
            return default
    body = [float(v) for v in values(get(arrow, "body_width"))] or [20.5, 6.0]
    params = {
        "body_width": body,                         # map pixels at the root and at the head
        "head_length": num("head_length", 19.5),    # map pixels
        "body_uv_scale": num("body_uv_scale", 0.4),
        "fade_in": num("fade_in", 0.2),             # fraction of the length
        "global_scale_min_size": num("global_scale_min_size", 0.1),
        "global_scale_max_points": num("global_scale_max_points", 40),
        "texture_anim_speed": num("texture_anim_speed", 0.1),
    }
    (dst / "move_arrow.json5").write_text(
        f"// Generated from HOI4 gfx/maparrows/maparrows.txt arrowType {arrow_name}\n{json.dumps(params, indent=2)}\n",
        encoding="utf-8")
    print(f"Move arrow: {arrow_name} {params['body_width']} head {params['head_length']}")


# Idea slots a country fills by choice like a law slot, but may leave empty and has none of at the start unless its
# history adds one (Research & Production's industrial concern: Krupp, Siemens...). Hoi4Laws treats them as laws with
# "optional"; the manufacturers are military industrial organisations, not ideas to pick.
CHOSEN_IDEA_SLOTS = ("industrial_concern",)


def spirit_slots(hoi4: Path):
    """{slot: (experience, cost)} of the Officer Corps' spirit slots (common/idea_tags: the idea categories of type
    army_spirit, navy_spirit and air_spirit, academy_spirit 20 army experience...). Their ideas are chosen like an
    industrial concern, but paid with that experience and never removed, only replaced (removal_cost = -1)."""
    slots = {}
    for f in sorted((hoi4 / "common" / "idea_tags").glob("*.txt")):
        cats = get(parse_pdx(read_text(f)), "idea_categories", [])
        for cat, _, body in cats if isinstance(cats, list) else []:
            kind = get(body, "type") if isinstance(body, list) else None
            if kind in ("army_spirit", "navy_spirit", "air_spirit"):
                slots[cat] = (kind.split("_")[0], _number(get(body, "cost")) or 0.0)
    return slots


# Modifiers the economy uses (consumer goods and construction speed), from ideas (`modifier = {}`) and technologies
def load_idea_modifiers(hoi4: Path):
    """{idea: {"category", "law", "default", "mods"}} from common/ideas (every numeric modifier in mods)."""
    ideas = {}
    spirits = spirit_slots(hoi4)
    chosen = set(CHOSEN_IDEA_SLOTS) | set(spirits)
    for f in sorted((hoi4 / "common" / "ideas").glob("*.txt")):
        root = get(parse_pdx(read_text(f)), "ideas", [])
        for cat, _, body in root if isinstance(root, list) else []:
            if not isinstance(body, list):
                continue
            law = get(body, "law") == "yes" or cat in chosen
            list_view = get(body, "use_list_view") == "yes"
            for name, _, idea in body:
                if not isinstance(idea, list) or name is None:
                    continue
                mods = {}
                custom = []
                m = get(idea, "modifier")
                for k, _, v in (m if isinstance(m, list) else []):
                    if k == "custom_modifier_tooltip":
                        custom.append(v)
                    elif isinstance(k, str):
                        try:
                            mods[k] = mods.get(k, 0.0) + float(v)
                        except (TypeError, ValueError):
                            pass
                # its own equipment_bonus blocks (a spirit's; one block an equipment)
                own_equipment = [
                    (ek, [(sk, float(sv)) for sk, _, sv in ev if isinstance(sk, str) and sk != "instant"
                          and _number(sv) is not None], get(ev, "instant") == "yes")
                    for bk, _, eb in idea if bk == "equipment_bonus" and isinstance(eb, list)
                    for ek, _, ev in eb if isinstance(ek, str) and isinstance(ev, list)]
                avail = get(idea, "available")
                rule = get(idea, "rule")
                rb = get(idea, "research_bonus")
                traits = get(idea, "traits")
                ideas[name] = {"category": cat, "law": law, "default": get(idea, "default") == "yes", "mods": mods,
                               "optional": cat in chosen, "list_view": list_view,
                               # a spirit: the experience it is paid with (its slot's cost when it has none)
                               "xp": spirits[cat][0] if cat in spirits else None,
                               "slot_cost": spirits[cat][1] if cat in spirits else None,
                               "custom": custom, "equipment": own_equipment,
                               # research_bonus = { industry = 0.15 }: research speed on the category's technologies
                               "research": {k: float(v) for k, _, v in (rb if isinstance(rb, list) else [])
                                            if isinstance(k, str) and _number(v) is not None},
                               # traits = { industrial_concern }: their names and modifiers (common/country_leader)
                               "traits": [v for k, _, v in (traits if isinstance(traits, list) else [])
                                          if k is None and isinstance(v, str)],
                               "picture": get(idea, "picture"), "name": get(idea, "name"),
                               # available = { always = no }: a bookmark's stand-in ("fake" national spirits that
                               # show a dynamic modifier on the country selection screen); HOI4 drops it at the start
                               "never": isinstance(avail, list) and len(avail) == 1 and avail[0][0] == "always"
                                        and avail[0][2] == "no",
                               "rules": [(k, v == "yes") for k, _, v in (rule if isinstance(rule, list) else [])
                                         if isinstance(k, str) and v in ("yes", "no")],
                               "on_add": get(idea, "on_add"), "on_remove": get(idea, "on_remove"),
                               # a law's political power cost and its place in the slot's list (level: highest first)
                               "cost": _number(get(idea, "cost")), "level": _number(get(idea, "level")),
                               "order": len(ideas),   # its place in HOI4's files: the slot's list order
                               # the triggers and AI weight of choosing it (laws: Hoi4Laws, law_fields)
                               **{k: get(idea, k) for k in ("allowed", "visible", "available", "ai_will_do")}}
    return ideas


def _number(v):
    try:
        return float(v) if v is not None else None
    except (TypeError, ValueError):
        return None


def history_values(items, key, out):
    """Every value of KEY (a single value or a block's values) at any depth, of the lines that count at the start
    like collect_blocks (live_items: a branch for a DLC state that is not ours would add a no-DLC idea beside its
    DLC twin)."""
    for k, v in live_items(items):
        if k == key:
            out.extend(values(v) if isinstance(v, list) else [v])
        elif isinstance(v, list):
            history_values(v, key, out)
    return out


def numeric_modifiers(block):
    """{key: value} of a modifier block's numeric entries."""
    mods = {}
    for k, _, v in (block if isinstance(block, list) else []):
        if isinstance(k, str):
            try:
                mods[k] = mods.get(k, 0.0) + float(v)
            except (TypeError, ValueError):
                pass
    return mods


# HOI4's dynamic tags kept for civil wars (each civil war going on takes one; a finished one frees it)
DYNAMIC_TAGS = 20

STATIC_MODIFIERS = ("stability_good_modifier", "stability_bad_modifier", "war_support_good_modifier",
                    "war_support_bad_modifier", "war_support_during_war")
# a dynamic modifier's fields that are not modifier keys
DYNAMIC_FIELDS = {"enable", "remove_trigger", "icon", "custom_modifier_tooltip", "attacker_modifier",
                  "valid_relation_trigger", "relation_trigger"}


# Formats read off HOI4's tooltips where the documentation's guess is wrong (the law window's, checked against HOI4
# screenshots): a share without a sign, costs where less is better, two decimals
MODIFIER_FORMAT_SEEN = {
    "consumer_goods_expected_value": "H%1",
    "conversion_cost_civ_to_mil_factor": "-=%2", "conversion_cost_mil_to_civ_factor": "-=%2",
    "production_speed_arms_factory_factor": "+=%2", "production_speed_industrial_complex_factor": "+=%2",
    "cic_construction_boost": "+=%1", "cic_construction_boost_factor": "+=%1",
}


def write_modifier_text(hoi4: Path, out: Path, loc):
    """common/hoi4_modifier_text.json5: how HOI4 shows each modifier (documentation/modifiers_documentation.md lists
    them with their decimals): its name (MODIFIER_<KEY>, modifier_<key>) and its number format in HOI4's
    $VALUE|format$ flags. The format is HOI4's own where a <key>_tt text writes one ($RIGHT|-=%%1$: positive is
    bad, a % sign without x100, one decimal); otherwise a guess: _factor keys and the like as percentages, positive
    good, the documented decimals."""
    doc = (hoi4 / "documentation" / "modifiers_documentation.md").read_text(encoding="utf-8")
    out_mods = {}
    exact = 0
    # documented keys with their decimals; a templated one (production_speed_<Building>_factor) stands for every
    # key of its shape that the localisation names
    names = {k.lower()[len("modifier_"):]: k for k in loc if k.lower().startswith("modifier_")}
    keys, templated = [], []
    # the old heading form (## production_speed_<Building>_factor), and the anchored one with a description
    # (##  <span id="_acceptance"></span><Ideology>_acceptance): of the anchored, only <Ideology> templates (the
    # four ideologies); the others (<ModifierStat>_factor) would claim every key of their shape
    for m in re.finditer(r"^##\s+(<span[^>]*></span>)?([\w<>]+)\s*\n\s*\n(?:\* \*\*Description\*\*:[^\n]*\n)?"
                         r"\* Number with (\d+) decimal", doc, re.M):
        anchored, head, decimals = m.group(1), m.group(2), m.group(3)
        if anchored:
            if head.startswith("<Ideology>"):
                templated += [(i + head[len("<Ideology>"):], decimals) for i in IDEOLOGIES]
        elif "<" in head:
            shape = re.compile(re.sub(r"<\w+>", r"\\w+", head) + "$")
            templated += [(k, decimals) for k in sorted(set(names) | {k[:-3] for k in loc if k.endswith("_tt")})
                          if shape.match(k)]
        else:
            keys.append((head, decimals))
    keys += templated     # a key documented on its own keeps its own decimals
    # and the ones only the localisation names (production_speed_arms_factory_factor is not documented)
    documented = {k for k, _ in keys}
    keys += [(k, "1") for k in sorted(names) if k not in documented and re.fullmatch(r"[a-z0-9_]+", k)]
    for key, decimals in keys:
        if key in out_mods:
            continue
        tt_text = loc.get(key + "_tt", "")
        ref = re.search(r"\$(MODIFIER_\w+|modifier_\w+)\$", tt_text)
        name = (loc.get("MODIFIER_" + key.upper()) or loc.get("modifier_" + key) or (loc.get(ref.group(1)) if ref else None)
                or (loc[names[key]] if key in names else None) or loc.get(key))
        tt = re.search(r"\$RIGHT\|([^$]*)\$", tt_text)
        if tt:
            # the _tt text's colour and sign; the decimals are the documentation's, as HOI4's idea tooltips show
            # them ("Factory Output: -30.00%" where the _tt writes %1), and a neutral (yellow) value has no sign
            # ("Recruitable Population: 20.00%")
            fmt = tt.group(1)
            fmt = re.sub(r"\d", decimals, fmt) if re.search(r"\d", fmt) else fmt + decimals
            if "Y" in fmt or "H" in fmt:
                fmt = fmt.replace("=", "")
            exact += 1
        else:
            percent = re.search(r"_factor|_speed|_chance|_efficiency|_bonus|_mult|_reduction|_modifier$", key)
            # a cost is better lower (unit_light_armor_design_cost_factor, army_leader_cost_factor)
            fmt = ("-=" if "_cost" in key else "+=") + ("%" if percent else "") + decimals
        out_mods[key] = {"name": loc_refs(name, loc) if name else key.replace("_", " ").capitalize(), "format": fmt}
    for key, fmt in MODIFIER_FORMAT_SEEN.items():
        if key in out_mods:
            out_mods[key]["format"] = fmt
    (out / "common" / "hoi4_modifier_text.json5").write_text(
        "// Generated by hoi4_convert.py from documentation/modifiers_documentation.md and localisation: name and $VALUE|format$\n"
        + json.dumps(out_mods, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Modifier texts: {len(out_mods)} ({exact} with HOI4's own format)")


def write_dynamic_modifiers(hoi4: Path, out: Path, loc=None):
    """common/hoi4_dynamic_modifiers.json5: every dynamic modifier (common/dynamic_modifiers) by name, its modifier
    keys with a number or the name of the variable holding the value (HOI4 reads it from the scope that has the
    modifier: GER_mefo_bills_modifier's consumer_goods_factor = GER_industrial_consumer_goods_factor). Hoi4Script
    applies a country's through Hoi4Modifiers with its variables' values. Not yet: enable and remove_trigger (most
    are always = yes), and the relation modifiers (targeted ones)."""
    import hoi4_gui as gui
    loc = loc if loc is not None else load_localisation(hoi4 / "localisation" / "english")
    sprites = gui.load_sprites(hoi4)
    pic_dir = out / "gfx" / "interface" / "ideas"
    pic_dir.mkdir(parents=True, exist_ok=True)
    mods, icons = {}, 0
    for f in sorted((hoi4 / "common" / "dynamic_modifiers").glob("*.txt")):
        for name, _, body in parse_pdx(read_text(f)):
            if not isinstance(name, str) or not isinstance(body, list):
                continue
            values = {}
            for k, _, v in body:
                if not isinstance(k, str) or k in DYNAMIC_FIELDS or not isinstance(v, str):
                    continue
                try:
                    values[k] = float(v)
                except ValueError:
                    values[k] = v       # a variable's name
            e = {"modifiers": values}
            # one with an icon is shown among the national spirits (GFX_idea_ger_mefo_bills: ideas/ger_mefo_bills.png)
            icon = get(body, "icon")
            if isinstance(icon, str):
                stem = re.sub(r"^GFX_(idea_)?", "", icon)
                png = pic_dir / f"{stem}.png"
                if not png.exists():
                    frames = gui.sprite_frames(hoi4, sprites, icon)
                    if frames:
                        frames[0].save(png)
                if png.exists():
                    e["picture"] = stem
                    icons += 1
            if name in loc:
                e["name"] = loc_refs(loc[name], loc)
            if name + "_desc" in loc:
                e["desc"] = loc_refs(loc[name + "_desc"], loc)
            mods[name] = e
    (out / "common" / "hoi4_dynamic_modifiers.json5").write_text(
        "// Generated by hoi4_convert.py from common/dynamic_modifiers: modifiers (key -> number, or the variable\n"
        "// holding it), picture (under gfx/interface/ideas), name and desc\n"
        + json.dumps(dict(sorted(mods.items())), indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Dynamic modifiers: {len(mods)} ({icons} with an icon)")


def write_stability(hoi4: Path, out: Path, loc=None):
    """common/hoi4_static_modifiers.json5: the static modifiers stability scales (common/modifiers
    00_static_modifiers: stability_good_modifier above 50%, stability_bad_modifier below), every numeric key.
    common/hoi4_landmarks.json5: the 1936 landmarks (history/states province buildings named in
    common/buildings/01_landmark_buildings, every DLC assumed owned): province, building, the controllers their
    country modifiers go to (enable_for_controllers; empty: any controller) and those modifiers (Germany's
    Reichstag: +5% stability, which its set_stability leaves out)."""
    root = parse_pdx(read_text(hoi4 / "common" / "modifiers" / "00_static_modifiers.txt"))
    static = {n: numeric_modifiers(get(root, n, [])) for n in STATIC_MODIFIERS}
    (out / "common" / "hoi4_static_modifiers.json5").write_text(
        "// Generated by hoi4_convert.py from common/modifiers/00_static_modifiers.txt\n"
        + json.dumps(static, indent=1) + "\n", encoding="utf-8")

    defs = {}
    for f in sorted((hoi4 / "common" / "buildings").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "buildings", []) or []:
            cm = get(body, "country_modifiers") if isinstance(body, list) else None
            if not isinstance(name, str) or not name.startswith("landmark_") or not isinstance(cm, list):
                continue
            ctrl = get(cm, "enable_for_controllers", [])
            defs[name] = {"controllers": sorted(values(ctrl)) if isinstance(ctrl, list) else [],
                          "modifiers": numeric_modifiers(get(cm, "modifiers", []))}
    landmarks = []
    for f in sorted((hoi4 / "history" / "states").glob("*.txt")):
        st = get(parse_pdx(read_text(f)), "state")
        hist = get(st, "history", []) if isinstance(st, list) else []
        b = get(hist, "buildings", []) if isinstance(hist, list) else []
        for prov, _, pb in (b if isinstance(b, list) else []):
            if not (isinstance(prov, str) and prov.isdigit() and isinstance(pb, list)):
                continue
            for name, _, lb in pb:
                if name in defs and defs[name]["modifiers"]:
                    landmarks.append({"building": name, "name": (loc or {}).get(name, name), "province": int(prov),
                                      **defs[name]})
    (out / "common" / "hoi4_landmarks.json5").write_text(
        "// Generated by hoi4_convert.py from history/states and common/buildings (landmarks)\n"
        + json.dumps(sorted(landmarks, key=lambda x: (x["province"], x["building"])), indent=1) + "\n",
        encoding="utf-8")
    print(f"Stability: {len(static)} static modifiers, {len(landmarks)} landmarks with country modifiers")


IDEOLOGIES = ("democratic", "communism", "fascism", "neutrality")


def flag_ideologies(hoi4: Path, tag, size_dir=""):
    """The ideologies a country has a flag of its own for (gfx/flags[/size_dir]/TAG_ideology.tga): each is written
    as <tag>_<ideology>.png beside <tag>.png (the start's ruling party), and the game shows the one of the country's
    ruling party (Hoi4Flags)."""
    base = hoi4 / "gfx" / "flags" / size_dir if size_dir else hoi4 / "gfx" / "flags"
    return [i for i in IDEOLOGIES if (base / f"{tag}_{i}.tga").exists()]


def load_ideologies(hoi4: Path, flags=None):
    """common/ideologies: ({sub-ideology: group}, {group: [r, g, b]}), the groups in file order. With a `flags` dict,
    also each group's can_host_government_in_exile and can_collaborate (flags[group] = {"exiles", "collaborate"})."""
    sub, colour = {}, {}
    for f in sorted((hoi4 / "common" / "ideologies").glob("*.txt")):
        for group, _, body in get(parse_pdx(read_text(f)), "ideologies", []) or []:
            if not isinstance(body, list):
                continue
            colour[group] = [int(float(v)) for v in values(get(body, "color", []))][:3]
            if flags is not None:
                flags[group] = {"exiles": get(body, "can_host_government_in_exile") == "yes",
                                "collaborate": get(body, "can_collaborate") == "yes"}
            for t, _, _ in get(body, "types", []) or []:
                sub[t] = group
    return sub, colour


def character_block(body):
    """A character's definition for the DLC we own: a character may come in several `instance = { allowed = { ... } }`
    blocks (Hungary's Horthy with and without Gotterdammerung); the first whose allowed holds (hoi4_dlc, unknown
    triggers counted as holding) is the character. One without instances is its own block."""
    import hoi4_dlc
    if not isinstance(body, list):
        return None
    instances = [v for k, _, v in body if k == "instance" and isinstance(v, list)]
    if not instances:
        return body
    for inst in instances:
        if hoi4_dlc.evaluate(get(inst, "allowed", [])) is not False:
            return inst
    return None


def write_commanders(hoi4: Path, out: Path, tags, loc):
    """common/hoi4_commanders.json5: per country its land commanders at the 1936 start, the characters its history
    recruits (recruit_character, common/characters, character_block for the DLC) with a field_marshal or
    corps_commander role: {id, name, rank ("field_marshal" | "general"), skill, attack, defense, planning, logistics,
    traits, advisor, visible}. visible: the role has a visible trigger (August von Mackensen: only while the country
    is neutral), written as Lua to common/hoi4_commanders.lua (commander { tag, id, visible = function(c) }).
    advisor is the character's advisor role if it has one ({slot, ledger}: "theorist", "army"; the
    commander picker shows its icon instead of the Officer Corps button). The traits' icons (GFX_trait_<name>) are
    written to gfx/interface/traits/<name>.png. Their army portrait (portraits.army.large) is written to gfx/leaders/army/<id>.png; one without shows
    HOI4's unknown leader, gfx/leaders/army/unknown.png and unknown_marshal.png (GFX_leader_unknown,
    GFX_leader_marshal_unknown)."""
    import hoi4_gui as gui
    sprites = gui.load_sprites(hoi4)
    characters = {}
    for f in sorted((hoi4 / "common" / "characters").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "characters", []) or []:
            if isinstance(body, list):
                characters[name] = body
    dst = out / "gfx" / "leaders" / "army"
    dst.mkdir(parents=True, exist_ok=True)
    for name, spr in (("unknown", "GFX_leader_unknown"), ("unknown_marshal", "GFX_leader_marshal_unknown")):
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if frames:
            frames[0].save(dst / f"{name}.png")
    import hoi4_focus as hf
    result, portraits, count, traits = {}, 0, 0, set()
    stats = hf.new_stats()
    lua = ["-- Generated by Tools/hoi4_convert.py from common/characters: the land commanders' visible triggers.", ""]
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if not files:
            continue
        root = parse_pdx(read_text(files[0]))  # top level only: the 1936 start
        commanders = []
        for c in history_values(root, "recruit_character", []):
            body = character_block(characters.get(c))
            if body is None:
                continue
            for key, rank in (("field_marshal", "field_marshal"), ("corps_commander", "general")):
                role = get(body, key)
                if not isinstance(role, list):
                    continue
                name = get(body, "name") or c
                e = {"id": c, "name": re.sub(r"\$(\w+)\$", lambda m: loc.get(m.group(1), m.group(1)), loc.get(name, name)),
                     "rank": rank, "traits": [t[2] for t in (get(role, "traits") or [])
                                              if isinstance(t, tuple) and t[0] is None and isinstance(t[2], str)]}
                for advisor in get_all(body, "advisor"):
                    if isinstance(advisor, list) and get(advisor, "slot"):
                        e["advisor"] = {"slot": get(advisor, "slot"), "ledger": get(advisor, "ledger") or ""}
                        break
                traits.update(e["traits"])
                # the role's visible trigger (Mackensen: only while the country is neutral), as Lua
                visible = get(role, "visible")
                if isinstance(visible, list) and visible:
                    lua.append("commander {")
                    lua.append(f"  tag = {hf.quote(tag)},")
                    lua.append(f"  id = {hf.quote(c)},")
                    lua += hf.trigger_field("visible", visible, stats, "  ")
                    lua.append("}")
                    e["visible"] = True
                for k in ("skill", "attack_skill", "defense_skill", "planning_skill", "logistics_skill"):
                    try:
                        e[k.replace("_skill", "")] = int(float(get(role, k, 1) or 1))
                    except (TypeError, ValueError):
                        e[k.replace("_skill", "")] = 1
                # the large army portrait, from any of its army blocks (HOI4 splits small and large); else the
                # civilian one (August von Mackensen has only that)
                large = None
                for kind in ("army", "civilian"):
                    for block in get_all(get(body, "portraits", []) or [], kind):
                        if isinstance(block, list) and isinstance(get(block, "large"), str):
                            large = large or get(block, "large")
                frames = gui.sprite_frames(hoi4, sprites, large) if large else []
                if frames:
                    frames[0].save(dst / f"{c}.png")
                    e["portrait"] = True
                    portraits += 1
                commanders.append(e)
                count += 1
                break
        if commanders:
            result[tag] = commanders
    tdst = out / "gfx" / "interface" / "traits"
    tdst.mkdir(parents=True, exist_ok=True)
    for t in sorted(traits | {"recently_promoted"}):   # recently_promoted: a promotion's status trait
        frames = gui.sprite_frames(hoi4, sprites, f"GFX_trait_{t}")
        if frames:
            frames[0].save(tdst / f"{t}.png")
    (out / "common" / "hoi4_commanders.lua").write_text("\n".join(lua) + "\n", encoding="utf-8", newline="\n")
    (out / "common" / "hoi4_commanders.json5").write_text(
        "// Generated by hoi4_convert.py from history/countries (recruit_character) and common/characters: land commanders\n"
        + json.dumps(result, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"Commanders: {count} in {len(result)} countries, {portraits} portraits")


LEADER_SKILLS = ("attack", "defense", "planning", "logistics")


def write_leader_traits(hoi4: Path, out: Path, loc):
    """common/hoi4_leader_traits.json5: what land commanders' skills and traits do (Hoi4LeaderTraits).
    - levels: the experience a general or field marshal needs at each skill level to reach the next
      (common/unit_leader/00_skills.txt corps_commander costs: 100, 300, 500, 1000...).
    - skills: per skill, the modifier one level gives (00_<skill>_skills.txt level 1 for corps_commander: attack
      offence 0.025, defense defence 0.025, planning planning_speed 0.05 and max_planning 0.02, logistics
      supply_consumption_factor -0.025; every level adds the same, checked when writing).
    - traits: every land trait (type land, corps_commander or field_marshal) by name: kind (its type), personality
      (trait_type personality_trait: passed down from a field marshal at full strength), skills (attack_skill...:
      added to the commander's own; HOI4 shows Gerd von Rundstedt's 4/3/4/2 as 5/3/5/2 with Brilliant
      Strategist), weights (attack_skill_factor...: skews which skills a level-up raises), modifier (numbers, and
      terrain blocks as {terrain: {attack, defence, movement}}), field_marshal (field_marshal_modifier: only while
      leading an army group), corps (corps_commander_modifier), own (non_shared_modifier: the commander alone,
      e.g. experience_gain_factor), name."""
    folder = hoi4 / "common" / "unit_leader"

    def numbers(block):
        nums, terrain = {}, {}
        for k, _, v in block or []:
            if isinstance(v, list):
                t = {kk: float(vv) for kk, _, vv in v if kk in ("attack", "defence", "movement") and isinstance(vv, str)}
                if t:
                    terrain[k] = t
                continue
            try:
                nums[k] = float(v)
            except (TypeError, ValueError):
                pass
        if terrain:
            nums["terrain"] = terrain
        return nums

    levels, skills = [], {}
    for k, _, v in parse_pdx(read_text(folder / "00_skills.txt")):
        for lvl, _, b in v if isinstance(v, list) else []:
            if isinstance(b, list) and get(b, "type") == "corps_commander":
                levels.append((int(lvl), int(float(get(b, "cost", 0)))))
    levels = [c for _, c in sorted(levels)]
    for s in LEADER_SKILLS:
        per = {}
        for k, _, v in parse_pdx(read_text(folder / f"00_{s}_skills.txt")):
            for lvl, _, b in v if isinstance(v, list) else []:
                if isinstance(b, list) and get(b, "type") == "corps_commander":
                    per[int(lvl)] = numbers(get(b, "modifier"))
        one = per.get(1, {})
        for lvl, mods in per.items():  # linear in the level: the game multiplies level 1's
            for key, val in mods.items():
                if abs(val - one.get(key, 0) * lvl) > 1e-6:
                    print(f"  leader skill {s} level {lvl}: {key} {val} is not {lvl} x level 1")
        skills[s] = one

    traits = {}
    for f in sorted(folder.glob("*traits*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if k != "leader_traits" or not isinstance(v, list):
                continue
            for name, _, b in v:
                if not isinstance(b, list) or name in traits:
                    continue
                kind = get(b, "type")
                kinds = [x[2] for x in kind if x[0] is None] if isinstance(kind, list) else [kind]
                land = [x for x in kinds if x in ("land", "corps_commander", "field_marshal")]
                if not land:
                    continue
                t = {"kind": land[0], "name": loc.get(name, name)}
                if get(b, "trait_type") == "personality_trait":
                    t["personality"] = True
                sk = {s: int(float(get(b, f"{s}_skill"))) for s in LEADER_SKILLS if get(b, f"{s}_skill") is not None}
                wt = {s: float(get(b, f"{s}_skill_factor")) for s in LEADER_SKILLS if get(b, f"{s}_skill_factor") is not None}
                if sk:
                    t["skills"] = sk
                if wt:
                    t["weights"] = wt
                for key, field in (("modifier", "modifier"), ("field_marshal_modifier", "field_marshal"),
                                   ("corps_commander_modifier", "corps"), ("non_shared_modifier", "own")):
                    n = numbers(get(b, key))
                    if n:
                        t[field] = n
                traits[name] = t
    (out / "common" / "hoi4_leader_traits.json5").write_text(
        "// Generated by hoi4_convert.py from common/unit_leader: land commanders' skill levels and traits\n"
        + json.dumps({"levels": levels, "skills": skills, "traits": dict(sorted(traits.items()))},
                     ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"Leader traits: {len(traits)} land traits, {len(levels)} skill levels")


COSMETIC = {}       # tag -> the cosmetic tag history starts it with (main fills it: RAJ -> RAJ_UK)
COSMETIC_ALL = set()   # every cosmetic tag history or a script sets
BASE_COLORS = {}    # tag -> its own colour, for a country whose start cosmetic tag has another


def cosmetic_tags(hoi4: Path):
    """Every cosmetic tag history, focuses, events or decisions set (set_cosmetic_tag = X)."""
    found = set()
    for d in ("common", "events", "history"):
        for f in (hoi4 / d).rglob("*.txt"):
            found |= set(re.findall(r"set_cosmetic_tag\s*=\s*([A-Za-z0-9_]+)", read_text(f)))
    return found


def cosmetic_flags(hoi4: Path, size_dir=""):
    """(cosmetic tag, ideology or None) for every flag a cosmetic tag has: COS.tga (None) and COS_ideology.tga.
    The flag writers save them as COS.png and COS_ideology.png beside the countries' own (Hoi4Flags)."""
    base = hoi4 / "gfx" / "flags" / size_dir if size_dir else hoi4 / "gfx" / "flags"
    for cos in sorted(COSMETIC_ALL | set(COSMETIC.values())):
        if (base / f"{cos}.tga").exists():
            yield cos, None
        for i in IDEOLOGIES:
            if (base / f"{cos}_{i}.tga").exists():
                yield cos, i


def write_cosmetic(hoi4: Path, out: Path, loc):
    """common/hoi4_cosmetic.json5: the cosmetic tags (set_cosmetic_tag) a country can wear: per tag its names (plain,
    def, adj and per ideology; only its own keys, a country falls back to its own names) and its map colour
    (common/countries/cosmetic.txt); which countries start with one (start); and the own colour of those whose start
    cosmetic tag recolours them (base_colors: the engine's country colour is the cosmetic one). Hoi4Cosmetic."""
    colors = {}
    f = hoi4 / "common" / "countries" / "cosmetic.txt"
    if f.exists():
        colors = {k: parse_color(get(v, "color")) for k, _, v in parse_pdx(read_text(f)) if isinstance(v, list)}

    def text(k):
        return re.sub(r"\$(\w+)\$", lambda m: loc.get(m.group(1), m.group(1)), loc[k]) if k in loc else None
    entries = {}
    for cos in sorted(COSMETIC_ALL | set(COSMETIC.values())):
        names = {}
        for k, key in (("", cos), ("def", f"{cos}_DEF"), ("adj", f"{cos}_ADJ")):
            if text(key) is not None:
                names[k] = text(key)
        for i in IDEOLOGIES:
            for k, key in ((i, f"{cos}_{i}"), (f"{i}_def", f"{cos}_{i}_DEF"), (f"{i}_adj", f"{cos}_{i}_ADJ")):
                if text(key) is not None:
                    names[k] = text(key)
        e = {"names": names}
        if colors.get(cos):
            e["color"] = list(colors[cos])
        entries[cos] = e
    # a subject's names under its overlord and autonomy level (TAG_OVERLORD_ideology_autonomy_level, _DEF, _ADJ):
    # HOI4 looks them up first, so Japan's puppet MAN is "Manchukuo", its own MAN_fascism "Qing China" only once free
    subject_key = re.compile(r"^[A-Z][A-Z0-9]{2}_[A-Z][A-Z0-9]{2}_(?:" + "|".join(IDEOLOGIES) + r")_autonomy_\w+$")
    subjects = {k: text(k) for k in sorted(loc) if subject_key.match(k)}
    doc = {"start": dict(sorted(COSMETIC.items())),
           "base_colors": {t: list(c) for t, c in sorted(BASE_COLORS.items()) if c},
           "tags": entries,
           "subjects": subjects}
    (out / "common" / "hoi4_cosmetic.json5").write_text(
        "// Generated by hoi4_convert.py from history/countries, set_cosmetic_tag in scripts, common/countries/cosmetic.txt\n"
        "// and the localisation\n" + json.dumps(doc, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"Subject names: {len(subjects)}")
    print(f"Cosmetic tags: {len(entries)} written, {sum(1 for e in entries.values() if e['names'])} with names, "
          f"{sum(1 for e in entries.values() if 'color' in e)} with colours")


def start_cosmetic_tags(hoi4: Path):
    """The cosmetic tags countries start 1936 with: a top-level set_cosmetic_tag in history/countries (RAJ_UK: the
    British Raj; JOR_emirate, PAL_mandate...). Blocks under dates or conditions (later bookmarks, DLC) are left out.
    HOI4 looks a country's name (COS_ideology, COS), adjective, flag (COS_ideology.tga, COS.tga) and map colour
    (common/countries/cosmetic.txt) up under it before its own tag."""
    out = {}
    for f in sorted((hoi4 / "history" / "countries").glob("*.txt")):
        v = get(parse_pdx(read_text(f)), "set_cosmetic_tag")
        if isinstance(v, str):
            out[f.name[:3]] = v
    return out


def country_names(loc, tag, cos=None):
    """A country's names for the political screen: plain ("": TAG), definite (def: TAG_DEF), adjective (adj: TAG_ADJ)
    and each ideology's own (ideology, ideology_def, ideology_adj: TAG_ideology...). With a start cosmetic tag that
    has names, its keys replace the tag's, as in HOI4: COS_ideology, else COS (RAJ_UK_democratic "British Raj";
    JOR_emirate "Emirate of Transjordan" under every ideology). Adjectives fall back to the tag's."""
    def first(*keys):
        for k in keys:
            if k and k in loc:   # a name may be another key's text ("$URG$")
                return re.sub(r"\$(\w+)\$", lambda m: loc.get(m.group(1), m.group(1)), loc[k])
        return None
    if cos and not any(k in loc for k in [cos] + [f"{cos}_{i}" for i in IDEOLOGIES]):
        cos = None
    p = cos or tag
    plain = first(p, *[f"{p}_{i}" for i in ("neutrality", "democratic", "fascism", "communism")]) or tag
    names = {"": plain, "def": first(f"{p}_DEF") or plain,
             "adj": first(f"{p}_ADJ", f"{tag}_ADJ") or plain}
    for i in IDEOLOGIES:
        n = first(f"{p}_{i}") or (cos and first(cos))
        if n is not None:
            names[i] = n
        d = first(f"{p}_{i}_DEF") or (cos and first(f"{cos}_DEF"))
        if d is not None:
            names[f"{i}_def"] = d
        a = first(f"{p}_{i}_ADJ")
        if a is not None:
            names[f"{i}_adj"] = a
    return names


def write_politics(hoi4: Path, out: Path, tags, loc=None):
    """common/hoi4_politics.json5: per country its ruling ideology (set_politics ruling_party) and each ideology's
    popularity as a share (set_popularities, percent in HOI4), at the 1936 start. A country without them is fully
    non-aligned, as in HOI4. For the political screen it also has:
    - parties: each ideology's party name (TAG_ideology_party, else the ideology's own name);
    - names: the country's name, under each ideology where it has its own (TAG_ideology: "Sultanate of Muscat and
      Oman") and plain ("" key: TAG); likewise its definite name (def, ideology_def: TAG_DEF, "the Sultanate...")
      and adjective (adj, ideology_adj: TAG_ADJ, "Omani");
    - leaders: per ideology the name of the country's leader under it, the first recruited character
      (recruit_character, common/characters; of a character with instances the one our DLC allows,
      character_block) with a country_leader role of that ideology group; the portrait (large civilian) is written
      to gfx/leaders/TAG_ideology.png. A country without one (most releasables) shows HOI4's unknown leader;
    - faction: the name of the faction it starts in (create_faction_from_template of the leader, add_to_faction);
    - elections: {"allowed", "last" [y, m, d], "frequency" (months)} of set_politics.
    The file's "ideologies" entry lists the ideology groups: name, colour, and whether a country of it hosts
    governments in exile (can_host_government_in_exile: the political screen's Exiled Governments button, else
    Collaborations) and can set up collaboration governments (can_collaborate), from common/ideologies.
    Prototype: Tools/prototypes/politics/render_politics.py"""
    import hoi4_gui as gui
    loc = loc if loc is not None else load_localisation(hoi4 / "localisation" / "english")
    flags = {}
    sub, colours = load_ideologies(hoi4, flags)
    sprites = gui.load_sprites(hoi4)
    characters = {}
    for f in sorted((hoi4 / "common" / "characters").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "characters", []) or []:
            if isinstance(body, list):
                characters[name] = body
    templates = {}
    for f in sorted((hoi4 / "common" / "factions" / "templates").glob("*.txt")):
        for name, _, body in parse_pdx(read_text(f)):
            if isinstance(body, list) and get(body, "name"):
                templates[name] = loc.get(get(body, "name"), get(body, "name"))
    roots = {}
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if files:
            roots[tag] = parse_pdx(read_text(files[0]))  # top level only: the 1936 start, not the later bookmarks' blocks
    faction_of = {}
    for tag, root in roots.items():
        name = templates.get(get(root, "create_faction_from_template")) or get(root, "create_faction")
        if isinstance(name, str):
            faction_of[tag] = loc.get(name, name)
            for member in history_values(root, "add_to_faction", []):
                faction_of[member] = faction_of[tag]

    leader_dir = out / "gfx" / "leaders"
    leader_dir.mkdir(parents=True, exist_ok=True)
    groups = {i: {"name": loc.get(i, i), "color": colours.get(i, [124, 124, 124]),
                  **flags.get(i, {"exiles": False, "collaborate": False})} for i in IDEOLOGIES}
    lines = ["// Generated by hoi4_convert.py from history/countries (set_politics, set_popularities, recruit_character,",
             "// factions), common/characters, common/ideologies and the localisation", "{",
             f"  ideologies: {json.dumps(groups)},"]
    portraits = 0
    for tag, root in roots.items():
        pol = get(root, "set_politics", [])
        ruling = get(pol, "ruling_party") or "neutrality"
        pop = get(root, "set_popularities", [])
        shares = {}
        for i in IDEOLOGIES:
            try:
                shares[i] = float(get(pop, i, 0) or 0)
            except (TypeError, ValueError):
                shares[i] = 0.0
        total = sum(shares.values())
        shares = {i: round(v / total, 4) for i, v in shares.items()} if total > 0 else {i: float(i == "neutrality") for i in IDEOLOGIES}
        e = {"ruling": ruling if ruling in IDEOLOGIES else "neutrality", "popularity": shares,
             "parties": {i: loc.get(f"{tag}_{i}_party") or loc.get(i, i) for i in IDEOLOGIES},
             "names": country_names(loc, tag)}   # its own: a cosmetic tag's are in hoi4_cosmetic.json5
        leaders = {}
        for c in history_values(root, "recruit_character", []):
            body = character_block(characters.get(c))
            for role in get_all(body, "country_leader") if body else []:
                group = sub.get(get(role, "ideology")) if isinstance(role, list) else None
                if group not in IDEOLOGIES or group in leaders:
                    continue
                key = get(body, "name") or c
                # a name may be another key's text ("$earl_browder$")
                leaders[group] = re.sub(r"\$(\w+)\$", lambda m: loc.get(m.group(1), m.group(1)), loc.get(key, key))
                civilian = get(get(body, "portraits", []) or [], "civilian", [])
                frames = gui.sprite_frames(hoi4, sprites, get(civilian, "large")) if isinstance(civilian, list) else []
                if frames:
                    frames[0].save(leader_dir / f"{tag}_{group}.png")
                    portraits += 1
        if leaders:
            e["leaders"] = leaders
        if tag in faction_of:
            e["faction"] = faction_of[tag]
        last = re.match(r"(\d+)\.(\d+)\.(\d+)", str(get(pol, "last_election") or ""))
        if last:
            e["elections"] = {"allowed": get(pol, "elections_allowed") == "yes", "last": [int(x) for x in last.groups()],
                              "frequency": int(float(get(pol, "election_frequency", 48) or 48))}
        lines.append(f"  {tag}: {json.dumps(e, ensure_ascii=False)},")
    lines.append("}")
    (out / "common" / "hoi4_politics.json5").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"Politics: {len(roots)} countries, {portraits} leader portraits")


# The political screen's categories (common/idea_tags idea_categories with slots, shown in the politics tab), in
# HOI4's order. An empty slot's picture is GFX_idea_slot_<slot>, the four manufacturers' the organisations' roster
# buttons; a character slot wears a badge, a frame of GFX_chief_and_theorist_strip.
POLITICS_SLOT_SPRITES = {"tank_manufacturer": "GFX_tank_mio_roster", "naval_manufacturer": "GFX_ship_mio_roster",
                         "aircraft_manufacturer": "GFX_aircraft_mio_roster",
                         "materiel_manufacturer": "GFX_material_mio_roster"}
POLITICS_BADGE_FRAMES = {"high_command": 0, "navy_chief": 1, "army_chief": 2, "air_chief": 3, "theorist": 4,
                         "political_advisor": 5}
POLITICS_CATEGORY_FRAMES = {"government": 1, "research_production": 3, "military_staff": 4}  # GFX_idea_categories
POLITICS_IDEOLOGY_FRAMES = {"fascism": 0, "communism": 1, "democratic": 2, "neutrality": 3}   # GFX_pol_factions_strip
# file name -> GFX sprite (frames as name_N.png). Two backgrounds: view_bg_faction has the faction's name box (a
# country in a faction), view_bg has none (the Create Faction button sits there).
POLITICS_SPRITES = {
    "plain_bg": "GFX_tiled_plain_bg", "header_bg": "GFX_header_bg", "close": "GFX_closebutton",
    "rules": "GFX_rules_sum_icon", "view_bg": "GFX_pol_view_bg", "view_bg_faction": "GFX_pol_view_bg_no_dlc", "leader_unknown": "GFX_leader_unknown",
    "leader_frame": "GFX_pol_leader_frame", "goal_bg": "GFX_pol_goal_bg", "goal_button": "GFX_add_national_goal_button",
    "goal_unknown": "GFX_goal_unknown", "goal_progress_frame": "GFX_pol_goal_progress_frame",
    "goal_glow": "GFX_ongoing_focus_goal_polview", "goal_cancel": "GFX_nf_close_button",
    "dismantle_faction": "GFX_dismantle_faction_button", "pie_overlay": "GFX_pol_piechart_overlay_63x63",
    "party_leading_bg": "GFX_leading_pol_party_bg", "party_colour_bg": "GFX_pol_party_colour_bg",
    "bottom": "GFX_main_screens_bottom", "government_button": "GFX_government_button",
    "icon_occupied": "GFX_icon_occupied_territories", "icon_collaboration": "GFX_icon_collaboration",
    "icon_exiles": "GFX_icon_exiled_governments",
    "icon_subjects": "GFX_icon_manage_subjects", "ideas_bg": "GFX_tiled_window_1b_border",
    "category_header": "GFX_category_header",
    "party_colour": "GFX_pol_party_colour",              # grey in a dark rim: tinted by the ideology's colour
    "faction_button": "GFX_factions_button",             # frame 2: the grey Create Faction button
    "create_faction_icon": "GFX_tension_war_list_major",
    # the law window (political_ideas_window, Hoi4LawWindow): a row (frame 1 the current law), the list's frame,
    # the cost's icons and the slots' stat icons (POLITICS_IDEA_STAT_*)
    "law_entry": "GFX_idea_entry_bg_3", "laws_bg": "GFX_tiled_window2_1b_border",
    "pol_power": "GFX_pol_power", "trigger_no": "GFX_trigger_no",
    "stat_conscription": "GFX_manpower_icon", "stat_min_export": "GFX_resources_to_market_icon",
    "stat_factory_energy_consumption": "GFX_energy_consumption_texticon",
    "stat_consumer_goods_expected_value": "GFX_consumer_goods_texticon",
    # the advisor window (command_character_view.gui, Hoi4AdvisorWindow): an entry (frame 1 the hired one), the
    # header strip (frames: army, navy, air, political) and a filter's button and paper (frame 1 on, 0 off)
    "advisor_entry": "GFX_idea_entry_bg_2", "advisor_header": "GFX_overview_top_strip_small",
    "filter_bg": "GFX_FOCUS_FILTER_ICON_BG", "filter_paper": "GFX_advisor_category_filter_button",
}
POLITICS_BARS = {"goal_progress": "gfx/interface/pol_goal_progress.dds",
                 "goal_progress_bg": "gfx/interface/pol_goal_progress_bg.dds"}


def write_idea_categories(hoi4: Path, out: Path, loc):
    """common/hoi4_idea_categories.json5 for the political screen (Hoi4PoliticsPanel) from common/idea_tags:
    "categories", the ones with slots shown in the politics tab (government, research_production, military_staff):
    id, name and slots in order, each {"slot", "character" (an advisor's slot, else an idea's: a law, a
    manufacturer)}; "spirits", the idea categories whose ideas are national spirits (type = national_spirit).
    An idea's category in hoi4_ideas.json5 is its slot."""
    cats, spirits = [], []
    for f in sorted((hoi4 / "common" / "idea_tags").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "idea_categories", []) or []:
            if not isinstance(body, list):
                continue
            if get(body, "type") == "national_spirit":
                spirits.append(name)
            slots = [{"slot": v, "character": k == "character_slot"} for k, _, v in body if k in ("slot", "character_slot")]
            if slots and get(body, "type") is None and get(body, "politics_tab") != "no" and get(body, "hidden") != "yes":
                cats.append({"id": name, "name": loc.get(name, name), "slots": slots})
    (out / "common" / "hoi4_idea_categories.json5").write_text(
        "// Generated by hoi4_convert.py from common/idea_tags\n"
        + json.dumps({"categories": cats, "spirits": spirits}, indent=1) + "\n", encoding="utf-8")
    print(f"Idea categories: {len(cats)} in the political screen, spirits in {spirits}")
    return cats, spirits


def convert_politics_gfx(hoi4: Path, out: Path, categories):
    """Sprites of the political screen (interface/countrypoliticsview.gui) under gfx/interface/politics/ for
    Hoi4PoliticsPanel: the window's own (POLITICS_SPRITES), ideology_<ideology>.png (the ruling ideology's emblem),
    category_<id>.png, slot_<slot>.png (an empty slot) and badge_<slot>.png (a character slot's badge).
    Prototype: Tools/prototypes/politics/render_politics.py"""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "politics"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in POLITICS_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  politics: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            if name in GAMMA_ALPHA_SPRITES:
                fr = gamma_alpha(fr)
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    for name, rel in POLITICS_BARS.items():
        img = gui.load_image(hoi4, rel)
        if img is not None:
            img.save(dst / f"{name}.png")

    def strip(sprite, frames_of, prefix):
        frames = gui.sprite_frames(hoi4, sprites, sprite)
        for key, i in frames_of.items():
            if i < len(frames):
                frames[i].save(dst / f"{prefix}_{key}.png")

    strip("GFX_pol_factions_strip", POLITICS_IDEOLOGY_FRAMES, "ideology")
    strip("GFX_idea_categories", POLITICS_CATEGORY_FRAMES, "category")
    strip("GFX_chief_and_theorist_strip", POLITICS_BADGE_FRAMES, "badge")
    # an advisor trait's category (its sprite, 1-based): trait_<n>.png
    for i, fr in enumerate(gui.sprite_frames(hoi4, sprites, "GFX_idea_traits_strip")):
        fr.save(dst / f"trait_{i + 1}.png")
    write_advisor_portraits(hoi4, out, gui, sprites)
    for cat in categories:
        for s in cat["slots"]:
            frames = gui.sprite_frames(hoi4, sprites, POLITICS_SLOT_SPRITES.get(s["slot"], f"GFX_idea_slot_{s['slot']}"))
            if frames:
                frames[0].save(dst / f"slot_{s['slot']}.png")
    print("Politics sprites written")


def write_advisor_portraits(hoi4: Path, out: Path, gui, sprites):
    """gfx/leaders/advisors/<character>.png: the small portrait of every character with an advisor role
    (portraits.army.small, else civilian.small, as HOI4's advisor window shows them; 65 x 67, the paper for the
    category badge drawn in). The political screen's slots and the advisor window (Hoi4AdvisorWindow)."""
    dst = out / "gfx" / "leaders" / "advisors"
    dst.mkdir(parents=True, exist_ok=True)
    n = 0
    for f in sorted((hoi4 / "common" / "characters").glob("*.txt")):
        for cid, _, raw in get(parse_pdx(read_text(f)), "characters", []) or []:
            body = character_block(raw) if isinstance(raw, list) else None
            if body is None or not any(k == "advisor" for k, _, _ in body):
                continue
            p = get(body, "portraits") or []
            small = next((get(get(p, kind), "small") for kind in ("army", "civilian")
                          if isinstance(get(p, kind), list) and get(get(p, kind), "small")), None)
            frames = gui.sprite_frames(hoi4, sprites, small) if small else None
            if frames:
                frames[0].save(dst / f"{cid}.png")
                n += 1
    print(f"Advisor portraits: {n}")


def write_focus_trees(hoi4: Path, out: Path):
    """common/focus/*.lua: HOI4's focus trees (common/national_focus) as Lua scripts for the game's script engine
    (Tools/hoi4_focus.py has the translation rules). Returns the Lua source of every file, joined."""
    import hoi4_focus
    stats = hoi4_focus.new_stats()
    written = hoi4_focus.write_all(hoi4, out / "common" / "focus", stats=stats)
    print(f"Focus trees: {len(written)} files, {stats['trees']} trees, {stats['focuses']} focuses")
    return "\n".join(written.values())


def resolved_texts(hoi4, keys, loc):
    """{key: text} of the keys the localisation has, scripted localisation resolved like the focus names (an
    {ideology: text} where it differs; tokens for ROOT and FROM: resolve_loc)."""
    scripted = load_scripted_loc(hoi4)
    texts = {}
    for k in sorted(keys):
        raw = loc.get(k)
        if raw is None:
            continue
        if "[" in raw or "$" in raw:
            per = {i: resolve_loc(raw, loc, scripted, i) for i in IDEOLOGIES}
            texts[k] = per[IDEOLOGIES[0]] if len(set(per.values())) == 1 else per
        else:
            texts[k] = raw
    return texts


DECISION_SPRITES = {
    "window_bg": "GFX_tiled_window2_1b_border", "header_bg": "GFX_header_bg", "close": "GFX_closebutton",
    "category_header": "GFX_category_header_bg", "category_generic": "GFX_decision_category_generic",
    "category_notify": "GFX_checkbox_small5", "collapse": "GFX_conveyor_collapse_btn",
    "desc_bg": "GFX_tiled_decisions_bg_small", "event_header": "GFX_event_header_bg", "popup_check": "GFX_generic_checkbox3",
    "event_item": "GFX_event_item_bg", "event_type": "GFX_event_type_strip", "item": "GFX_decision_item_bg",
    "unknown": "GFX_decision_unknown", "notify": "GFX_checkbox_small4", "select": "GFX_decision_select_icon_strip",
    "timer": "GFX_decision_timer_icon_strip", "pol_power": "GFX_pol_power", "topbar_button": "GFX_topbar_decisionview_button",
    "alert_bg": "GFX_topbar_alert_bg", "flag_frame": "GFX_small_flag_frame_thin2",
}


def write_game_rules(hoi4: Path, out: Path, loc: dict):
    """common/hoi4_game_rules.json5: HOI4's game rules (common/game_rules) for has_game_rule and the settings screen
    (Docs/ai-settings.md step 3). Each rule: its default option, its options in file order (each with its text,
    description and required DLC), its group(s), name and description, and `uses`: how often the converted Lua
    (focus, events, decisions, on_actions, ideas...) asks it, so rules with nothing behind them can be hidden.
    Texts are localised (the key itself when there is no text). Rule names compare case-insensitively: content asks
    both SWE_ai_behavior and SWE_AI_BEHAVIOR."""
    lua = "\n".join(f.read_text(encoding="utf-8") for f in sorted((out / "common").rglob("*.lua")))
    asked = {}
    for m in re.finditer(r'has_game_rule\("([^"]+)"', lua):
        asked[m.group(1).lower()] = asked.get(m.group(1).lower(), 0) + 1

    def text(key):
        return loc.get(key, key) if isinstance(key, str) else None

    def option(v):
        o = {"name": get(v, "name"), "text": text(get(v, "text")), "desc": text(get(v, "desc"))}
        if isinstance(get(v, "required_dlc"), str):
            o["dlc"] = get(v, "required_dlc")
        return o

    rules = {}
    for f in sorted((hoi4 / "common" / "game_rules").glob("*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if not k or not isinstance(v, list):
                continue
            options, default = [], None
            for key, _, ov in v:
                if key in ("option", "default") and isinstance(ov, list) and isinstance(get(ov, "name"), str):
                    options.append(option(ov))
                    if key == "default":
                        default = get(ov, "name")
            if not options:
                continue
            rule = {"default": default or options[0]["name"], "options": options,
                    "name": text(get(v, "name")), "desc": text(get(v, "desc")),
                    "groups": [text(g) for g in get_all(v, "group") if isinstance(g, str)],
                    "uses": asked.get(k.lower(), 0)}
            if isinstance(get(v, "required_dlc"), str):
                rule["dlc"] = get(v, "required_dlc")
            rules[k] = rule
    # HOI4's "historical focus" checkbox of the game setup screen is not a game rule there; here it is one, so it is
    # chosen, saved and shown the same way. is_historical_focus_on answers it.
    rules["historical_focus"] = {
        "default": "ON",
        "options": [{"name": "ON", "text": "Historical",
                     "desc": "The AI follows the historical national focuses (HOI4's Historical Focus setting)."},
                    {"name": "OFF", "text": "Non-historical",
                     "desc": "The AI chooses its national focuses freely by their weights."}],
        "name": "Historical AI focus", "desc": "HOI4's game setup option: whether the AI plays historically.",
        "groups": ["Game setup"], "uses": lua.count("is_historical_focus_on(")}
    (out / "common" / "hoi4_game_rules.json5").write_text(
        "// Generated by hoi4_convert.py from common/game_rules: each rule's default, options, texts and how often\n"
        "// the converted scripts ask it (uses)\n"
        + json.dumps({"rules": rules}, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Game rules: {len(rules)}, {sum(1 for r in rules.values() if r['uses'])} asked by the scripts")


def write_decisions(hoi4: Path, out: Path, loc):
    """common/decisions/*.lua: HOI4's decisions and their categories (common/decisions) as Lua scripts
    (Tools/hoi4_decisions.py has the rules). common/hoi4_decision_texts.json5: the names and descriptions of the
    decisions and categories and their custom cost texts, resolved like the event texts (resolved_texts).
    gfx/interface/decisions/: the events and decisions panel's sprites (DECISION_SPRITES: a sheet's frames as
    <name>_<i>.png), the progress bars (progress_good, progress_bad, progress_bg) and icons/<GFX>.png, every decision
    icon, category icon and category picture the scripts name. Prototype: Tools/prototypes/decisions/
    render_decisions.py. Returns the Lua source, joined."""
    import hoi4_decisions
    import hoi4_gui as gui
    stats = hoi4_decisions.new_stats()
    keys = set()
    written = hoi4_decisions.write_all(hoi4, out / "common" / "decisions", stats=stats, keys=keys)
    texts = resolved_texts(hoi4, keys, loc)
    (out / "common" / "hoi4_decision_texts.json5").write_text(
        "// Generated by hoi4_convert.py from common/decisions and the localisation: the texts decisions show\n"
        + json.dumps({"texts": texts}, indent=0, ensure_ascii=False) + "\n", encoding="utf-8")

    dst = out / "gfx" / "interface" / "decisions"
    (dst / "icons").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in DECISION_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  decisions: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    # the categories' custom icons: GFX_flag_small (masked, shaded) of each tag they name, every ideology's
    (dst / "flags").mkdir(exist_ok=True)
    icon_tags = set(re.findall(r'tag = "([A-Z0-9]{3})"', written.get("categories", "")))
    for tag in sorted(icon_tags):
        img = gui.masked_flag(hoi4, sprites, "GFX_flag_small", tag, "neutrality")
        if img is not None:
            img.save(dst / "flags" / f"{tag}.png")
        for ideology in flag_ideologies(hoi4, tag):
            img = gui.masked_flag(hoi4, sprites, "GFX_flag_small", tag, ideology)
            if img is not None:
                img.save(dst / "flags" / f"{tag}_{ideology}.png")
    for bar in ("good", "bad", "bg"):
        # the bar is 10 high: HOI4 shows the texture's middle (rows 14 to 30), not its pale top squeezed in
        img = gui.load_image(hoi4, f"gfx/interface/decisionview/decision_progress_{bar}.dds")
        if img is not None:
            img.crop((0, 14, img.width, 30)).save(dst / f"progress_{bar}.png")
    lua = "\n".join(written.values())
    icons = set(re.findall(r'(?:icon|picture) = "(GFX_[A-Za-z0-9_]+)"', lua))
    have = 0
    for icon in sorted(icons):
        target = dst / "icons" / f"{icon}.png"
        if not target.exists():
            frames = gui.sprite_frames(hoi4, sprites, icon)
            if not frames:
                continue
            frames[0].save(target)
        have += 1
    print(f"Decisions: {len(written)} files, {stats['categories']} categories, {stats['decisions']} decisions, "
          f"{len(texts)} texts, {have}/{len(icons)} icons and pictures")
    return lua


EVENT_SPRITES = {
    "top": "GFX_event_report_top_win", "mid": "GFX_event_report_tileable_midsection",
    "bottom": "GFX_event_report_bottom_win", "clip": "GFX_event_pic_clip", "minimize": "GFX_event_button_minimize",
    "option": "GFX_event_option_entry",
}


def write_events(hoi4: Path, out: Path, loc):
    """common/events/*.lua: HOI4's events (events/*.txt) as Lua scripts (Tools/hoi4_events.py has the rules).
    common/hoi4_event_texts.json5: the texts the events show (titles, descriptions, option names) by key, with
    scripted localisation resolved like the focus names (an {ideology: text} where it differs) and the tokens of
    the event's country and sender ({ROOT_NAME}, {FROM_DEF}...: resolve_loc); their custom tooltips go to
    hoi4_texts.json5 with the focus ones (convert_focus_gfx).
    gfx/interface/events/: the event window's sprites (EVENT_SPRITES) and pictures/<GFX_report_event_...>.png, every
    picture an event shows. Prototype: Tools/prototypes/events/render_event.py. Returns the Lua source, joined."""
    import hoi4_events
    import hoi4_gui as gui
    stats = hoi4_events.new_stats()
    keys = set()
    written = hoi4_events.write_all(hoi4, out / "common" / "events", stats=stats, keys=keys)
    texts = resolved_texts(hoi4, keys, loc)
    (out / "common" / "hoi4_event_texts.json5").write_text(
        "// Generated by hoi4_convert.py from events/ and the localisation: the texts events show\n"
        + json.dumps({"texts": texts}, indent=0, ensure_ascii=False) + "\n", encoding="utf-8")

    dst = out / "gfx" / "interface" / "events"
    (dst / "pictures").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in EVENT_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if frames:
            frames[0].save(dst / f"{name}.png")
        else:
            print(f"  events: no sprite {spr}")
    pictures = set(re.findall(r'picture = "(GFX_[A-Za-z0-9_]+)"', "\n".join(written.values())))
    pictures.add("GFX_report_event_001")
    have = 0
    for pic in sorted(pictures):
        target = dst / "pictures" / f"{pic}.png"
        if not target.exists():
            frames = gui.sprite_frames(hoi4, sprites, pic)
            if not frames:
                continue
            frames[0].save(target)
        have += 1
    print(f"Events: {len(written)} files, {stats['events']} events ({dict(stats['kinds'])}), {len(texts)} texts, "
          f"{have}/{len(pictures)} pictures")
    return "\n".join(written.values())


def write_country_economy(hoi4: Path, out: Path, tags, focus_lua="", loc=None, spirit_categories=("country",)):
    """common/hoi4_country_economy.json5: per country its research slots (set_research_slots, else
    BASE_RESEARCH_SLOTS), its laws and its starting ideas (laws it doesn't set take the category's default law).
    common/hoi4_ideas.json5: those ideas, every law and every idea a focus script names (focus_lua), with their
    category (the block they are written in: a law's or manufacturer's slot, "country" for a national spirit), name
    (English) and modifiers (every numeric key). A country's ideas are in the order its history adds them, which is
    the order the political screen shows its national spirits in. The laws' and national spirits' pictures
    (GFX_idea_<picture or name>) are written to gfx/interface/ideas/<picture>.png, the idea's "picture".
    The game adds the ideas' and the known technologies' modifiers to the engine's modifier system (Hoi4Modifiers)
    and reads consumer goods, construction and research speed from it."""
    ideas = load_idea_modifiers(hoi4)
    defaults = {}
    for name, i in sorted(ideas.items()):
        # the generic default law of each law category, not a country's own law (ETH_chitet_law)
        if i["law"] and i["default"] and not re.match(r"[A-Z]{3}_", name):
            defaults.setdefault(i["category"], name)
    lines = ["// Generated by hoi4_convert.py from history/countries and common/ideas", "{"]
    used = set()
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if not files:
            continue
        root = parse_pdx(read_text(files[0]))
        # the bookmark's stand-ins are left out: HOI4 drops them when the game starts (the dynamic modifiers they
        # show are the real national spirits)
        own = [i for i in history_values(root, "add_ideas", []) if isinstance(i, str) and i in ideas
               and not ideas[i]["never"]]
        cats = {ideas[i]["category"] for i in own if ideas[i]["law"]}
        own += [law for cat, law in defaults.items() if cat not in cats]
        # research slots: the start's set_research_slots, else NCountry BASE_RESEARCH_SLOTS (2)
        slots = [v for v in history_values(root, "set_research_slots", []) if str(v).isdigit()]
        e = {"research_slots": int(slots[-1]) if slots else BASE_RESEARCH_SLOTS,
             "laws": sorted(i for i in own if ideas[i]["law"]),
             "ideas": list(dict.fromkeys(own))}
        used.update(own)
        lines.append(f"  {tag}: {json.dumps(e)},")
    lines.append("}")
    (out / "common" / "hoi4_country_economy.json5").write_text("\n".join(lines) + "\n", encoding="utf-8")
    # the ideas countries start with, every law (a country may change law), and the ideas the focus scripts name
    # (a string in the Lua that is an idea's name: add_idea, swap_ideas, has_idea...)
    scripted = set(re.findall(r'"([A-Za-z0-9_.-]+)"', focus_lua)) & set(ideas)
    import hoi4_gui as gui
    loc = loc if loc is not None else load_localisation(hoi4 / "localisation" / "english")
    sprites = gui.load_sprites(hoi4)
    pic_dir = out / "gfx" / "interface" / "ideas"
    pic_dir.mkdir(parents=True, exist_ok=True)
    written = {}

    def picture(n, i):
        """The idea's picture file (without .png), written once; None when HOI4 has none."""
        if not (i["law"] or i["category"] in spirit_categories):
            return None
        stem = i["picture"] or n
        if stem not in written:
            frames = gui.sprite_frames(hoi4, sprites, f"GFX_idea_{stem}")
            if frames:
                frames[0].save(pic_dir / f"{stem}.png")
            written[stem] = bool(frames)
        return stem if written[stem] else None

    trait_info = None

    def stat_name(stat):
        """An equipment stat's name as HOI4's tooltips write it (STAT_COMMON_BUILD_COST_IC "£production_cost
        Production Cost: "), else the key."""
        for k in (f"STAT_COMMON_{stat.upper()}", f"STAT_ARMY_{stat.upper()}", f"STAT_NAVY_{stat.upper()}",
                  f"STAT_AIR_{stat.upper()}"):
            if k in loc:
                return loc[k].strip()
        return stat

    def entry(n, i):
        nonlocal trait_info
        mods = dict(i["mods"])
        e = {"category": i["category"], "law": i["law"], "name": loc_refs(loc.get(i["name"] or n) or loc.get(n, n), loc),
             "picture": picture(n, i)}
        if i["custom"]:
            # custom_modifier_tooltip: lines of text after the modifiers ("Officers: 50% chance of +1 Attack...")
            e["custom"] = [loc_refs(loc.get(k, k), loc) for k in i["custom"]]
        equipment = []
        bonus = {}
        for ek, st, instant in i["equipment"]:
            equipment.append([loc.get(ek, ek), [[stat_name(sk), sv] for sk, sv in st]])
            b = bonus.setdefault((ek, instant), {})
            for sk, sv in st:
                b[sk] = round(b.get(sk, 0.0) + sv, 6)
        if i["traits"]:
            # an idea's traits (an industrial concern's "Refining Concern") add their modifiers to its own, and
            # their equipment bonuses: [equipment name, [[stat name, value]...]] (shown), and by key for the game (equipment_bonus: Hoi4EquipmentBonuses)
            if trait_info is None:
                from hoi4_characters import load_traits, read_with_vars
                trait_info = {"mods": {k: t["modifiers"] for k, t in load_traits(hoi4).items()}, "equipment": {}}
                for f in sorted((hoi4 / "common" / "country_leader").glob("*.txt")):
                    for k, _, block in read_with_vars(f):
                        if k == "leader_traits" and isinstance(block, list):
                            for tn, _, t in block:
                                eb = get(t, "equipment_bonus") if isinstance(t, list) else None
                                if isinstance(eb, list):
                                    trait_info["equipment"][tn] = [
                                        (ek, [(sk, float(sv)) for sk, _, sv in ev if isinstance(sk, str)
                                              and sk != "instant" and _number(sv) is not None],
                                         get(ev, "instant") == "yes")
                                        for ek, _, ev in eb if isinstance(ek, str) and isinstance(ev, list)]
            e["traits"] = [loc_refs(loc.get(t, t), loc) for t in i["traits"]]
            for t in i["traits"]:
                for mk, mv in trait_info["mods"].get(t, {}).items():
                    mods[mk] = mods.get(mk, 0.0) + mv
                for ek, st, instant in trait_info["equipment"].get(t, []):
                    equipment.append([loc.get(ek, ek), [[stat_name(sk), sv] for sk, sv in st]])
                    b = bonus.setdefault((ek, instant), {})
                    for sk, sv in st:
                        b[sk] = round(b.get(sk, 0.0) + sv, 6)
        if equipment:
            e["equipment"] = equipment            # shown: [equipment name, [[stat name, value]...]]
            # applied: [[archetype, type or group, instant, {stat: + share}]]; not instant: only equipment made
            # after it gets it (Hoi4EquipmentBonuses)
            e["equipment_bonus"] = [[k, inst, st] for (k, inst), st in bonus.items()]
        # in the file's order: the order the tooltip lists them in
        e["modifiers"] = {k: round(v, 6) for k, v in mods.items()}
        if i["research"]:
            # {category: bonus} and its line's name ("Industrial Research Speed": <category>_research)
            e["research"] = {k: round(v, 6) for k, v in i["research"].items()}
            e["research_names"] = {k: loc.get(f"{k}_research", loc.get(k, k)) for k in i["research"]}
        if i["law"]:
            e["cost"] = i["cost"] if i["cost"] is not None else i["slot_cost"] if i["slot_cost"] is not None else LAW_COST
            if i["xp"]:
                e["xp"] = i["xp"]         # paid with army, navy or air experience; replaced, never removed
            e["order"] = i["order"]   # the political screen lists a slot's laws in HOI4's file order
            if i["optional"]:
                e["optional"] = True      # the slot may stay empty, and the idea be removed (an industrial concern)
            if not i["list_view"]:
                e["grid"] = True          # HOI4's two-column view (box_grid), not a law's rows (use_list_view)
            if i["level"] is not None:
                e["level"] = int(i["level"])
        desc = loc.get(n + "_desc")
        if desc:
            e["desc"] = loc_refs(desc, loc)   # bracketed code ([GER.GetNameDefCap]) is filled when shown
        if i["rules"]:
            e["rules"] = {loc.get(k.upper(), k): v for k, v in i["rules"]}   # "Can Create Factions": true
        return e

    kept = {n: entry(n, i) for n, i in sorted(ideas.items()) if n in used or i["law"] or n in scripted}
    write_idea_scripts(out, {n: ideas[n] for n in kept if n in ideas})
    # advisors: HOI4 hires a character's advisor role as an idea (its idea_token, in the advisor's slot), named after
    # the character; scripts name them (show_ideas_tooltip = hjalmar_schacht). Their traits come with the characters.
    advisors = 0
    from hoi4_characters import load_traits    # common/country_leader, its @variables filled in
    trait_mods = {n: t["modifiers"] for n, t in load_traits(hoi4).items()}   # an advisor's idea grants its traits'
    for f in sorted((hoi4 / "common" / "characters").glob("*.txt")):
        for k, _, block in parse_pdx(read_text(f)):
            if k != "characters" or not isinstance(block, list):
                continue
            for cid, _, ch in block:
                if not isinstance(ch, list):
                    continue
                name = get(ch, "name") or cid
                for rk, _, role in ch:
                    token = get(role, "idea_token") if rk == "advisor" and isinstance(role, list) else None
                    if isinstance(token, str) and token not in kept:
                        mods = {}
                        traits = get(role, "traits")
                        for tr in (traits if isinstance(traits, list) else []):
                            if tr[0] is None and isinstance(tr[2], str):
                                for mk, mv in trait_mods.get(tr[2], {}).items():
                                    mods[mk] = round(mods.get(mk, 0.0) + mv, 6)
                        kept[token] = {"category": get(role, "slot") or "advisor", "law": False,
                                       "name": loc_refs(loc.get(name, name), loc), "picture": None,
                                       "modifiers": mods}   # the traits' order, as HOI4's tooltip lists them
                        advisors += 1
    (out / "common" / "hoi4_ideas.json5").write_text(
        "// Generated by hoi4_convert.py from common/ideas: the ideas countries start with, every law, and the ideas focus scripts name\n"
        + json.dumps(kept, indent=1) + "\n", encoding="utf-8")
    print(f"Country economy: {len(lines) - 3} countries, {len(kept) - advisors} ideas and laws, {advisors} advisors")


AI_WAR_STRATEGIES = ("conquer", "declare_war", "antagonize")


def write_ai_strategies(hoi4: Path, out: Path):
    """common/ai_strategies.lua: the AI strategies (common/ai_strategy) that steer war (conquer, declare_war,
    antagonize: who the AI justifies war goals on and declares war on), for Hoi4WarAI. One ai_strategy call each:
    the tags its allowed names (original_tag / tag, so other countries skip it without running Lua), its allowed,
    enable and abort triggers, abort_when_not_enabled, and its plans as { type, target tag, value }."""
    import hoi4_focus as hf
    stats = hf.new_stats()
    lua = ["-- Generated by Tools/hoi4_convert.py from common/ai_strategy: rerun the converter to change it.", ""]
    n = 0
    for f in sorted((hoi4 / "common" / "ai_strategy").glob("*.txt")):
        for name, _, s in parse_pdx(read_text(f)):
            if not isinstance(s, list) or not isinstance(name, str):
                continue
            plans = []
            for k, _, v in s:
                if k != "ai_strategy" or not isinstance(v, list) or get(v, "type") not in AI_WAR_STRATEGIES:
                    continue
                target = get(v, "id")
                try:
                    value = float(get(v, "value", 0))
                except (TypeError, ValueError):
                    continue
                if isinstance(target, str) and re.fullmatch(r"[A-Z][A-Z0-9]{2}", target):
                    plans.append(f"{{ {hf.quote(get(v, 'type'))}, {hf.quote(target)}, {value:g} }}")
            if not plans:
                continue
            allowed = get(s, "allowed") or []
            tags = sorted({v for k, _, v in allowed if k in ("original_tag", "tag") and isinstance(v, str)})
            lua.append(f"ai_strategy({hf.quote(name)}, {{")
            if tags:
                lua.append(f"  tags = {{ {', '.join(hf.quote(t) for t in tags)} }},")
            if str(get(s, "abort_when_not_enabled", "no")).lower() == "yes":
                lua.append("  abort_when_not_enabled = true,")
            for field in ("allowed", "enable", "abort"):
                block = get(s, field)
                if isinstance(block, list) and block:
                    lua += hf.trigger_field(field, block, stats, "  ")
            lua.append(f"  plans = {{ {', '.join(plans)} }},")
            lua += ["})", ""]
            n += 1
    (out / "common" / "ai_strategies.lua").write_text("\n".join(lua), encoding="utf-8", newline="\n")
    print(f"AI war strategies: {n}")


def write_ai_strategy_plans(hoi4: Path, out: Path):
    """common/ai_strategy_plans.lua: HOI4's AI strategy plans (common/ai_strategy_plans), the course an AI country
    follows (historical, or the alternative its AI behaviour game rule or a random start pick chose), for
    Hoi4StrategyPlans. One ai_strategy_plan call each: the tags its allowed names (original_tag / tag at the top, so
    other countries skip it without running Lua), its allowed, enable and abort triggers, its weight (a number, or a
    function: factor then the modifiers), and its lists: focuses (ai_national_focuses, in order), focus_factors,
    research, ideas and traits (key = factor), and strategies, its ai_strategy blocks of the war types as
    { type, target tag, value }."""
    import hoi4_focus as hf
    stats = hf.new_stats()
    lua = ["-- Generated by Tools/hoi4_convert.py from common/ai_strategy_plans: rerun the converter to change it.", ""]

    def factors(block):
        pairs = []
        for k, _, v in block if isinstance(block, list) else []:
            if not isinstance(k, str) or not isinstance(v, str):
                continue
            try:
                pairs.append(f"[{hf.quote(k)}] = {float(v):g}")
            except ValueError:
                continue
        return pairs

    n = with_focuses = 0
    for f in sorted((hoi4 / "common" / "ai_strategy_plans").glob("*.txt")):
        for name, _, s in parse_pdx(read_text(f)):
            if not isinstance(s, list) or not isinstance(name, str):
                continue
            listed = get(s, "ai_national_focuses")
            focuses = [v for k, _, v in listed if k is None and isinstance(v, str)] if isinstance(listed, list) else []
            strategies = []
            for k, _, v in s:
                if k != "ai_strategy" or not isinstance(v, list) or get(v, "type") not in AI_WAR_STRATEGIES:
                    continue
                target = get(v, "id")
                try:
                    value = float(get(v, "value", 0))
                except (TypeError, ValueError):
                    continue
                if isinstance(target, str) and re.fullmatch(r"[A-Z][A-Z0-9]{2}", target):
                    strategies.append(f"{{ {hf.quote(get(v, 'type'))}, {hf.quote(target)}, {value:g} }}")
            allowed = get(s, "allowed") or []
            tags = sorted({v for k, _, v in allowed if k in ("original_tag", "tag") and isinstance(v, str)})
            if not allowed and focuses:
                # no allowed at all (Turkey's alternatives): every country would ask its enable each week; a plan
                # named for a country (TUR_communist_plan) whose focuses are that country's (TUR_..., besides shared
                # ones such as SSB_) only that country can follow
                tag = name.split("_")[0]
                if re.fullmatch(r"[A-Z][A-Z0-9]{2}", tag) and any(x.startswith(tag + "_") for x in focuses):
                    tags = [tag]
            lua.append(f"ai_strategy_plan({hf.quote(name)}, {{")
            if tags:
                lua.append(f"  tags = {{ {', '.join(hf.quote(t) for t in tags)} }},")
            for field in ("allowed", "enable", "abort"):
                block = get(s, field)
                if isinstance(block, list) and block:
                    lua += hf.trigger_field(field, block, stats, "  ")
            weight = get(s, "weight")
            if isinstance(weight, list) and weight:
                # most plans' weight is a constant (factor = 1 with an unconditional modifier): a number, no Lua call
                try:
                    w = float(get(weight, "factor", get(weight, "base", "1")))
                    for k, _, m in weight:
                        if k == "modifier":
                            if not isinstance(m, list) or any(mk != "factor" for mk, _, _ in m):
                                raise ValueError
                            w *= float(get(m, "factor"))
                        elif k not in ("factor", "base"):
                            raise ValueError
                    lua.append(f"  weight = {w:g},")
                except (TypeError, ValueError):
                    lua += hf.weight_field("weight", weight, stats, "  ")
            if focuses:
                lua.append("  focuses = {")
                for i in range(0, len(focuses), 4):
                    lua.append("    " + ", ".join(hf.quote(x) for x in focuses[i:i + 4]) + ",")
                lua.append("  },")
                with_focuses += 1
            for field in ("focus_factors", "research", "ideas", "traits"):
                pairs = factors(get(s, field))
                if pairs:
                    lua.append(f"  {field} = {{")
                    lua += [f"    {p}," for p in pairs]
                    lua.append("  },")
            if strategies:
                lua.append(f"  strategies = {{ {', '.join(strategies)} }},")
            lua += ["})", ""]
            n += 1
    (out / "common" / "ai_strategy_plans.lua").write_text("\n".join(lua), encoding="utf-8", newline="\n")
    print(f"AI strategy plans: {n}, {with_focuses} with focus lists")


def write_tech_sharing(hoi4: Path, out: Path, tags, loc):
    """common/hoi4_tech_sharing.json5: the research sharing groups (common/technology_sharing): name, bonus per
    member that knows a tech (research_sharing_per_country_bonus), the tech categories it covers (none: all), and the
    groups each country starts in (history add_to_tech_sharing_group: the Commonwealth). common/tech_sharing.lua: each
    group's available trigger, checked on the country that would get the bonus (Hoi4TechSharing)."""
    import hoi4_focus as hf
    stats = hf.new_stats()
    groups, lua = {}, ["-- Generated by Tools/hoi4_convert.py from common/technology_sharing: rerun the converter to change it.", ""]
    for f in sorted((hoi4 / "common" / "technology_sharing").glob("*.txt")):
        for k, _, g in parse_pdx(read_text(f)):
            if k != "technology_sharing_group" or not isinstance(g, list):
                continue
            gid = get(g, "id")
            if not isinstance(gid, str):
                continue
            cats = get(g, "categories")
            name = get(g, "name")
            try:
                bonus = float(get(g, "research_sharing_per_country_bonus"))
            except (TypeError, ValueError):
                bonus = 0.0
            groups[gid] = {"name": loc_refs(loc.get(name, name) if isinstance(name, str) else gid, loc), "bonus": bonus,
                           "categories": values(cats) if isinstance(cats, list) else []}
            avail = get(g, "available")
            if isinstance(avail, list) and avail and not (len(avail) == 1 and avail[0][0] == "always" and avail[0][2] == "yes"):
                lua += [f"tech_sharing_group({hf.quote(gid)}, {{"] + hf.trigger_field("available", avail, stats, "  ") + ["})", ""]
    start = {}
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if files:
            joined = [v for v in history_values(parse_pdx(read_text(files[0])), "add_to_tech_sharing_group", [])
                      if isinstance(v, str) and v in groups]
            if joined:
                start[tag] = sorted(set(joined))
    (out / "common" / "hoi4_tech_sharing.json5").write_text(
        "// Generated by hoi4_convert.py from common/technology_sharing and history/countries\n"
        + json.dumps({"groups": dict(sorted(groups.items())), "start": start}, indent=1, ensure_ascii=False) + "\n",
        encoding="utf-8")
    (out / "common" / "tech_sharing.lua").write_text("\n".join(lua), encoding="utf-8", newline="\n")
    print(f"Tech sharing: {len(groups)} groups, {len(start)} countries start in one")


def write_rename_texts(out: Path, loc):
    """localisation/english/names_l_english.yml: the localisation keys the converted scripts rename states and
    provinces to (set_state_name("8_lux_name"), set_province_name { name = "6583_german_unification_lux_name" }), so
    the game's localisation has them (Hoi4Names). A name that is no key is the name itself and needs nothing."""
    keys = set()
    for f in sorted((out / "common").rglob("*.lua")):
        text = f.read_text(encoding="utf-8")
        keys.update(re.findall(r'set_state_name\(\s*"([^"]+)"', text))
        keys.update(re.findall(r'set_province_name\s*\{[^}]*?name\s*=\s*"([^"]+)"', text))
    found = sorted(k for k in keys if k in loc)
    lines = ["\ufeffl_english:"] + [f' {k}:0 "{yml_escape(loc_refs(loc[k], loc))}"' for k in found]
    (out / "localisation" / "english" / "names_l_english.yml").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"Rename texts: {len(found)} of {len(keys)} names are localisation keys")


def write_idea_scripts(out: Path, ideas):
    """common/ideas.lua: the ideas' on_add and on_remove effect blocks, one idea_scripts call per idea that has one
    (GER_mefo_bills_ended's on_remove crashes consumer goods when the payments end). Hoi4Script runs on_add when a
    script gives the idea and on_remove when one takes it or its days run out; not for the ideas a history starts
    with. A law also gets what choosing it needs (Hoi4Laws, law_fields)."""
    import hoi4_focus as hf
    stats = hf.new_stats()
    lines = ["-- Generated by Tools/hoi4_convert.py from common/ideas: rerun the converter to change it.", ""]
    n = 0
    for name, i in sorted(ideas.items()):
        fields = law_fields(i, stats, "  ") if i["law"] else []
        for key in ("on_add", "on_remove"):
            if isinstance(i[key], list) and i[key]:
                fields += hf.function_field(key, hf.effects(i[key], hf.Ctx(stats), "    "), "  ")
        if fields:
            lines += [f"idea_scripts({hf.quote(name)}, {{"] + fields + ["})", ""]
            n += 1
    (out / "common" / "ideas.lua").write_text("\n".join(lines), encoding="utf-8", newline="\n")
    print(f"Idea scripts: {n} ideas with scripts (on_add, on_remove, a law's triggers)")


LAW_COST = 150.0   # a law without its own cost: common/idea_tags government's cost
# trigger lines a gate (hoi4_decisions.gate) checks fully: a trigger made of only these is its gate
GATE_ONLY = ("tag", "original_tag", "has_completed_focus", "has_country_flag")


def law_fields(block, stats, ind):
    """The Lua fields of choosing a law or hiring an advisor (Hoi4Laws, Hoi4Advisors): allowed (asked once per
    country: whether it has the choice at all), visible and available (function(c)), each with its C# gate
    (allowed_gate...: hoi4_decisions.gate) and its tree (allowed_tree...: hoi4_focus.data_tree_field), available_tt (its lines for the tooltip, Hoi4TriggerText), and ai
    (ai_will_do: a number or function(c)). A trigger that is empty or always = yes is left out: it holds."""
    import hoi4_focus as hf
    from hoi4_decisions import gate_field
    out = []
    for key in ("allowed", "visible", "available"):
        v = block.get(key)
        if not isinstance(v, list) or not v or (len(v) == 1 and v[0][0] == "always" and v[0][2] == "yes"):
            continue
        out += gate_field(key, v, ind)
        # a trigger the gate says all of (original_tag = GER, as most advisors' allowed) needs no Lua
        if not all(op == "=" and isinstance(x, str) and k in GATE_ONLY
                   and ("tag" not in k or (len(x) == 3 and x.isupper())) for k, op, x in v):
            out += hf.trigger_field(key, v, stats, ind, shown=key == "available")
            out += hf.data_tree_field(key, v, stats, ind)    # as data: C# answers first (Hoi4Trigger)
        if key == "available":
            out += hf.tree_field(key, v, stats, ind)
    ai = block.get("ai_will_do")
    if isinstance(ai, list) and ai:
        out += hf.weight_field("ai", ai, stats, ind)
    return out


# Keys of a technology block that are not modifiers (scalars) or unit bonuses (blocks)
TECH_STRUCTURE = {
    "research_cost", "start_year", "folder", "path", "categories", "ai_will_do", "allow", "allow_branch",
    "enable_equipments", "enable_equipment_modules", "enable_subunits", "enable_building", "on_research_complete",
    "sub_technologies", "dependencies", "xor", "xp_research_type", "xp_unlock_cost", "xp_boost_cost",
    "xp_research_bonus", "doctrine", "doctrine_name", "show_effect_as_desc", "desc", "force_use_small_tech_layout",
    "is_special_project_tech", "special_project_specialization", "ai_research_weights", "show_equipment_icon",
    "enable_tactic", "on_research_complete_limit", "sub_technology", "potential", "visible",
}


def loc_refs(text, loc):
    """Localisation text with its $key$ references resolved ("$gw_armored_car_equipment$" -> "Armored Car I")."""
    return re.sub(r"\$(\w+)\$", lambda m: loc.get(m.group(1), m.group(1)), text or "")


def has_not_dlc(block):
    """Whether a trigger block cannot be true with the DLC we count as owned (hoi4_dlc: everything up to Expansion
    Pass 1): it asks for an owned DLC to be missing (NOT = { has_dlc = ... }) or for one we lack."""
    import hoi4_dlc
    return hoi4_dlc.excluded(block)


def write_dlc(out: Path):
    """common/hoi4_dlc.json5: the DLC the game's own has_dlc (scripts, AI weights) answers no to."""
    import hoi4_dlc
    (out / "common").mkdir(parents=True, exist_ok=True)
    (out / "common" / "hoi4_dlc.json5").write_text(
        "// Generated by hoi4_convert.py from Tools/hoi4_dlc.py: every other DLC counts as owned\n"
        + json.dumps({"missing": sorted(hoi4_dlc.MISSING_DLC)}, indent=1) + "\n", encoding="utf-8")


def pdx_json(items):
    """A parsed trigger block as JSON: [[key, op, value or nested list], ...] (keys lower case)."""
    out = []
    for k, op, v in items if isinstance(items, list) else []:
        if isinstance(v, tuple):
            continue
        out.append([k.lower() if isinstance(k, str) else None, op, pdx_json(v) if isinstance(v, list) else v])
    return out


def tech_ai(block):
    """A technology's ai_will_do: base (base or factor, 1 when missing) and the modifiers, each a factor or an add
    with its trigger (the modifier's other lines, ANDed). The GAME evaluates the triggers it knows."""
    if not isinstance(block, list):
        return None
    ai = {"base": 1.0, "modifiers": []}
    for k, _, v in block:
        if k in ("base", "factor") and not isinstance(v, list):
            try:
                ai["base"] = float(v)
            except ValueError:
                pass
        elif k == "modifier" and isinstance(v, list):
            m = {}
            for kk, _, vv in v:
                if kk in ("factor", "add") and not isinstance(vv, list):
                    try:
                        m[kk] = float(vv)
                    except ValueError:
                        pass
            if m:
                m["if"] = pdx_json([x for x in v if x[0] not in ("factor", "add")])
                ai["modifiers"].append(m)
    return ai


def research_strategies(hoi4: Path):
    """AI strategies (common/ai_strategy) that weight technologies: name, allowed / enable / abort triggers, the
    research_weight_factor per tech (value 100 = +100%) and research_tech (research it as soon as possible)."""
    out = []
    for f in sorted((hoi4 / "common" / "ai_strategy").glob("*.txt")):
        for name, _, s in parse_pdx(read_text(f)):
            if not isinstance(s, list):
                continue
            weights, force = {}, []
            for k, _, v in s:
                if k == "ai_strategy" and isinstance(v, list):
                    kind, tech = get(v, "type"), get(v, "id")
                    try:
                        value = float(get(v, "value", 0))
                    except ValueError:
                        continue
                    if kind == "research_weight_factor" and tech:
                        weights[tech] = value
                    elif kind == "research_tech" and tech and value > 0:
                        force.append(tech)
            if weights or force:
                out.append({"name": name, "allowed": pdx_json(get(s, "allowed") or []),
                            "enable": pdx_json(get(s, "enable") or []), "abort": pdx_json(get(s, "abort") or []),
                            "weights": weights, "force": force})
    return out


def write_technologies(hoi4: Path, out: Path, tags, loc):
    """common/hoi4_technologies.json5 for the GAME's research (Hoi4Research): every researchable technology of the
    tech tree folders (doctrines are their own system, common/doctrines, not here) and each country's 1936 ones.
    Assumes every DLC up to Expansion Pass 1 is owned and none after (hoi4_dlc): folders and branches only shown without a DLC are left out
    (armour_folder for nsb_armour_folder, naval_folder for the Man the Guns ones, air_techs_folder for By Blood Alone).
    Per technology: name (English), cost (research_cost; x BASE_TECH_COST 110 = research points), year (start_year,
    the ahead-of-time penalty counts from 1 January of it), folder and x/y (grid position), leads_to ([tech, cost
    coefficient]), requires (dependencies: every one needed), xor (excludes), categories, what it enables (equipment,
    sub-units, buildings with the level), modifiers (country-wide, e.g. research_speed_factor), bonuses (per sub-unit
    or category stat blocks), focus_only (allow = { always = no }: only a focus or event gives it) and ai (ai_will_do:
    base and modifiers with their triggers). ai_strategies: the AI strategies weighting technologies.
    Prototype: Tools/prototypes/research/research_cost.py (cost and speed checked against a real game)."""
    folders = {}
    tags_file = hoi4 / "common" / "technology_tags" / "00_technology.txt"
    for key, _, block in parse_pdx(read_text(tags_file)):
        if key != "technology_folders" or not isinstance(block, list):
            continue
        for name, _, f in block:
            if not isinstance(f, list) or str(get(f, "doctrine", "no")).lower() == "yes":
                continue
            if has_not_dlc(get(f, "available") or []):
                continue
            folders[name] = {"ledger": get(f, "ledger") or ""}

    techs = {}
    raw_parents = {}   # every path in the files, the techs left out included
    for f in sorted((hoi4 / "common" / "technologies").glob("*.txt")):
        for key, _, block in parse_pdx(read_text(f)):
            if key != "technologies" or not isinstance(block, list):
                continue
            consts = {k: v for k, _, v in block if isinstance(k, str) and k.startswith("@")}

            def num(v, default=0.0):
                v = consts.get(v, v) if isinstance(v, str) else v
                try:
                    return float(v)
                except (TypeError, ValueError):
                    return default
            for name, _, t in block:
                if not isinstance(t, list) or not isinstance(name, str) or name.startswith("@"):
                    continue
                for k, _, pth in t:
                    if k == "path" and isinstance(pth, list) and get(pth, "leads_to_tech"):
                        raw_parents.setdefault(get(pth, "leads_to_tech"), set()).add(name)
                # a tech may sit in several folders (motorised_infantry: infantry and support); the first one we
                # keep is its folder, every one we keep goes in places [[folder, x, y], ...]
                places = []
                for k, _, f in t:
                    if k == "folder" and isinstance(f, list) and get(f, "name") in folders:
                        pos = get(f, "position")
                        places.append([get(f, "name"), num(get(pos, "x")) if isinstance(pos, list) else 0.0,
                                       num(get(pos, "y")) if isinstance(pos, list) else 0.0])
                if not places or has_not_dlc(get(t, "allow_branch") or []):
                    continue
                tech = {"name": loc.get(name) or name, "cost": num(get(t, "research_cost")),
                        "year": int(num(get(t, "start_year"))), "folder": places[0][0],
                        "x": places[0][1], "y": places[0][2], "places": places,
                        "leads_to": [], "requires": [], "xor": [], "categories": [], "equipment": [], "subunits": [],
                        "buildings": {}, "modifiers": {}, "bonuses": {}}
                for k, _, v in t:
                    k = k.lower() if isinstance(k, str) else k   # the files write XOR and xor
                    if k == "path" and isinstance(v, list) and get(v, "leads_to_tech"):
                        tech["leads_to"].append([get(v, "leads_to_tech"), num(get(v, "research_cost_coeff"), 1.0)])
                    elif k == "dependencies" and isinstance(v, list):
                        tech["requires"] += [kk for kk, _, _ in v if isinstance(kk, str)]
                    elif k == "xor" and isinstance(v, list):
                        tech["xor"] += values(v)
                    elif k == "categories" and isinstance(v, list):
                        tech["categories"] += values(v)
                    elif k == "enable_equipments" and isinstance(v, list):
                        tech["equipment"] += values(v)
                    elif k == "enable_subunits" and isinstance(v, list):
                        tech["subunits"] += [x for x in values(v)]
                    elif k == "enable_building" and isinstance(v, list) and get(v, "building"):
                        tech["buildings"][get(v, "building")] = int(num(get(v, "level"), 1))
                    elif k == "ai_will_do":
                        tech["ai"] = tech_ai(v)
                    elif k == "allow" and isinstance(v, list) and str(get(v, "always", "")).lower() == "no":
                        tech["focus_only"] = True
                    elif isinstance(k, str) and k not in TECH_STRUCTURE:
                        if isinstance(v, list):
                            stats = {kk: num(vv) for kk, _, vv in v if isinstance(kk, str) and not isinstance(vv, list)}
                            terrain = terrain_modifiers(v)  # mountain = { attack = 0.05 }...
                            if terrain:
                                stats["terrain"] = terrain
                            if stats:
                                tech["bonuses"][k] = stats
                        else:
                            n = num(v, None)
                            if n is not None:
                                tech["modifiers"][k] = n
                # a tech that enables equipment or a sub-unit has no name of its own: HOI4 shows the equipment's
                if tech["name"] == name:
                    tech["name"] = next((loc[e] for e in tech["equipment"] + tech["subunits"] if e in loc), name)
                tech["name"] = loc_refs(tech["name"], loc)
                # the large tech-tree card shows the equipment's design name: the country's own (GER_infantry_equipment_0
                # "Gewehr 98") where it has one, else the generic one
                if tech["equipment"]:
                    e = tech["equipment"][0]

                    def short(key):   # the card shows the short name (GER_motorized_equipment_0_short "ALZ 13")
                        return loc.get(f"{key}_short") or loc.get(key)
                    tech["equipment_name"] = loc_refs(short(e) or tech["name"], loc)
                    own = {tag: loc_refs(short(f"{tag}_{e}"), loc) for tag in tags if short(f"{tag}_{e}")}
                    if own:
                        tech["equipment_names"] = own
                techs[name] = {k: v for k, v in tech.items() if v or k in ("cost", "year", "x", "y")}

    # a branch reached only through techs left out is hidden too (tech_special_forces, no-DLC only, is the one way to
    # advanced_special_forces and what follows it)
    while True:
        orphans = [n for n in techs if raw_parents.get(n) and not any(p in techs for p in raw_parents[n])]
        if not orphans:
            break
        for n in orphans:
            del techs[n]
    # paths into branches left out (the no-DLC variants) go nowhere here
    for t in techs.values():
        for k in ("leads_to", "requires", "xor"):
            if k in t:
                t[k] = [x for x in t[k] if (x[0] if isinstance(x, list) else x) in techs]
                if not t[k]:
                    del t[k]
    countries = {}
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if files:
            countries[tag] = sorted(t for t in known_technologies(parse_pdx(read_text(files[0]))) if t in techs)
    strategies = [s for s in research_strategies(hoi4)
                  if any(t in techs for t in list(s["weights"]) + s["force"])]
    doc = {"folders": folders, "technologies": techs, "countries": countries, "ai_strategies": strategies}
    (out / "common" / "hoi4_technologies.json5").write_text(
        "// Generated by hoi4_convert.py from common/technologies, common/technology_tags and history/countries\n"
        + json.dumps(doc, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Technologies: {len(techs)} in {len(folders)} folders, {len(countries)} countries, "
          f"{len(strategies)} AI research strategies")


def write_country_stats(out: Path, tags, country_stats, owner_manpower, ruling_party=None):
    """common/hoi4_country_stats.json5: per country starting stability, war support (0..1),
    population of its owned core states and of its owned non-core states (sums of the states' `manpower`),
    and conscription (mobilisation law factor), for the GAME top bar and manpower pool. HOI4 recruitable
    manpower = (population + non-core population * LOCAL_MANPOWER_ACCESSIBLE_NON_CORE_FACTOR) * conscription.
    `ideology` is the ruling party's ideology group at the start (peace conference cost modifiers)."""
    lines = ["// Generated from HOI4 history/countries (set_stability, set_war_support, mobilisation law)",
             "// and history/states (state manpower = population, summed per owner; core states apart from non-core)", "{"]
    for tag in tags:
        st = country_stats.get(tag, {})
        lines.append(f"  {tag}: {{ stability: {st.get('stability', 0.5)}, war_support: {st.get('war_support', 0.5)}, "
                     f"population: {owner_manpower.get((tag, True), 0)}, "
                     f"noncore_population: {owner_manpower.get((tag, False), 0)}, "
                     f"conscription: {st.get('conscription', 0.015)}, "
                     f"ideology: \"{(ruling_party or {}).get(tag) or 'neutrality'}\" }},")
    lines.append("}")
    (out / "common" / "hoi4_country_stats.json5").write_text("\n".join(lines) + "\n", encoding="utf-8")


# Top bar elements we show (names from interface/topbar.gui); the rest needs systems we don't have.
TOPBAR_KEEP = [
    "background", "armyoverview_buttons_bg", "player_flag",
    "pol_power_value_bg", "pol_power_icon", "pol_power",
    "sability_value_bg", "stability_icon", "stability",
    "war_support_value_bg", "war_support_icon", "war_support",
    "manpower_value_bg", "manpower_icon", "manpower",
    "pause_button_date", "button_speeddown", "button_speedup",
    "button_speedstep1", "button_speedstep2", "button_speedstep3", "button_speedstep4", "button_speedstep5",
    "DateText", "menu_button", "help_button", "threat_button", "threat_value",
    "production_button", "production_button_glow", "construction_button", "deployment_button", "technology_button",
    "officer_corp_button",
    # command power and army / navy / air experience, each in a box of GFX_tiled_generic_bg_1 (tiled_generic_bg_1.png)
    "command_power_icon", "command_power_value", "experience_icon", "experience_value",
    "navy_experience_icon", "navy_experience_value", "air_experience_icon", "air_experience_value",
]
# Sprite overrides: the extended background has room for DLC menu buttons we don't show
TOPBAR_SPRITE = {"background": "GFX_topbar_background"}


def convert_topbar(hoi4: Path, out: Path, tag_ideology):
    """HOI4 top bar (interface/topbar.gui) for the GAME UI: the sprites as PNGs and the layout
    resolved to screen edges, under gfx/interface/topbar/ (topbar.json5), plus the shield flag
    (GFX_shield_medium) per country in flags/. Prototype: Tools/prototypes/topbar."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "topbar"
    (dst / "flags").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    win = gui.window(hoi4, "topbar.gui", "topbar")
    # Lay out at two widths: elements that move with the width hang off the right screen edge
    a = gui.layout_window(win, 1920, 1080)
    b = gui.layout_window(win, 2560, 1080)

    def save(img, name):
        img.save(dst / name)
        return name, img.width, img.height

    elements = []
    for name in TOPBAR_KEEP:
        if name not in a:
            print(f"  topbar: {name} not in topbar.gui")
            continue
        kind, x, y, block = a[name]
        right = abs(b[name][1] - x) > 0.5
        e = {"name": name, "edge": "right" if right else "left",
             "x": round(x - 1920 if right else x, 1), "y": round(y, 1)}
        if kind in ("instantTextBoxType", "textBoxType"):
            e.update(kind="text", w=float(gui.kv(block, "maxWidth") or 0) or 60.0, h=float(gui.kv(block, "maxHeight") or 0),
                     format=(gui.kv(block, "format") or "left").lower(), font=gui.kv(block, "font") or "")
        else:
            spr = TOPBAR_SPRITE.get(name) or gui.kv(block, "spriteType") or gui.kv(block, "quadTextureSprite")
            e["kind"] = "button" if kind == "buttonType" else "image"
            if name == "player_flag":
                e.update(image="flags/{tag}.png", sprite=spr)
                w = h = 0
                for tag, ideology in tag_ideology.items():
                    img = gui.masked_flag(hoi4, sprites, spr, tag, ideology)
                    if img is not None:
                        img.save(dst / "flags" / f"{tag}.png")
                        w, h = img.size
                    for other in flag_ideologies(hoi4, tag):     # every ideology's, for a change of government
                        img = gui.masked_flag(hoi4, sprites, spr, tag, other)
                        if img is not None:
                            img.save(dst / "flags" / f"{tag}_{other}.png")
                for cos, ideology in cosmetic_flags(hoi4):     # cosmetic tags' (set_cosmetic_tag: Hoi4Flags)
                    img = gui.masked_flag(hoi4, sprites, spr, cos, ideology or "")
                    if img is not None:
                        img.save(dst / "flags" / (f"{cos}_{ideology}.png" if ideology else f"{cos}.png"))
                e.update(w=w, h=h)
            else:
                frames = gui.sprite_frames(hoi4, sprites, spr)
                if not frames:
                    print(f"  topbar: no sprite {spr} for {name}")
                    continue
                base = name.rstrip("12345") if name.startswith("button_speedstep") else name
                names = []
                for i, fr in enumerate(frames):
                    fn = f"{base}.png" if len(frames) == 1 else f"{base}_{i}.png"
                    if not (dst / fn).exists() or base == name:
                        fr.save(dst / fn)
                    names.append(fn)
                e.update(image=names[0], frames=names, w=frames[0].width, h=frames[0].height)
        elements.append(e)

    # The boxes of command power and the experiences: their containers' rectangles (cp, land, navy, air) and the
    # 9-sliced background they tile (GFX_tiled_generic_bg_1, border 14)
    tile = gui.sprite_frames(hoi4, sprites, "GFX_tiled_generic_bg_1")
    if tile:
        tile[0].save(dst / "tiled_generic_bg_1.png")
    for box in ("cp", "land", "navy", "air"):
        if box in a:
            _, x, y, block = a[box]
            size = gui.kv(block, "size") or []
            w = float(gui.kv(size, "width") or 0) if isinstance(size, list) else 0.0
            h = float(gui.kv(size, "height") or 0) if isinstance(size, list) else 0.0
            elements.append({"name": box, "edge": "left", "x": round(x, 1), "y": round(y, 1), "kind": "box",
                             "image": "tiled_generic_bg_1.png", "slice": 14, "w": w, "h": h})

    # Paused date pill: frame 1 of GFX_date_pause_button (striped, pause symbol)
    paused = gui.sprite_frames(hoi4, sprites, "GFX_date_pause_button")
    extra = {}
    if len(paused) > 1:
        paused[1].save(dst / "pause_button_date_paused.png")
        extra["paused_image"] = "pause_button_date_paused.png"

    # World tension glow (threat_icon_glow, GFX_WT_anim_strip): 33 frames at 22 fps, played once when tension rises.
    # One PNG per frame (threat_glow_NN.png), 78x78, drawn at x -111, y 5 from the top right corner.
    glow = gui.sprite_frames(hoi4, sprites, "GFX_WT_anim_strip")
    if not glow:
        strip = gui.load_image(hoi4, "gfx/interface/WT_anim_strip.dds")
        glow = [strip.crop((i * strip.width // 33, 0, (i + 1) * strip.width // 33, strip.height)) for i in range(33)] if strip else []
    for i, fr in enumerate(glow):
        fr.save(dst / f"threat_glow_{i:02d}.png")
    extra["threat_glow"] = {"frames": len(glow), "fps": 22}

    doc = {"reference_width": 1920, "elements": elements, **extra}
    (dst / "topbar.json5").write_text("// Generated from HOI4 interface/topbar.gui by hoi4_convert.py\n"
                                     + json.dumps(doc, indent=1) + "\n", encoding="utf-8")
    print(f"Top bar: {len(elements)} elements, {len(list((dst / 'flags').glob('*.png')))} flags")


# Unit list panel (interface/unitview.gui army_division_list_view) sprites: name -> GFX sprite.
UNITPANEL_SPRITES = {
    "header": "GFX_unit_list_header", "btn_delete": "GFX_NV_btn_delete", "btn_close": "GFX_NV_btn_close",
    "btn_unassign": "GFX_UV_btn_unassign", "consolidate": "GFX_consolidate", "select_half": "GFX_select_half",
    "hold": "GFX_hold", "mini_bg": "GFX_generic_mini_bg", "convoys": "GFX_topbar_convoys",
    "entry_bg": "GFX_UV_unit_entry_bg", "unassigned_bg": "GFX_unitlist_unassigned_bg",
    "unitinfo": "GFX_unitlist_unitinfo_button", "level": "GFX_unit_level", "sort": "GFX_tiling_sort_button_thin",
    "column": "GFX_division_list_column_button", "close_small": "GFX_NV_btn_close",
    "dig_in": "GFX_unitlist_dig_in_icon",
    # strategic redeployment: the header's rail button (frame 0 off, 1 on) and the row's movement icon in place of
    # dig_in (frame 0 moving, 1 attacking, 2 by rail)
    "redeploy": "GFX_redeployment_type_icon", "movement": "GFX_unitlist_movement_icon",
    # disband confirmation (interface/popupwindow.gui default_confirmation_popup)
    "popup_bg": "GFX_tiled_window_pol_goal", "button_148": "GFX_button_148x34",
}


def unit_icon(hoi4: Path, sprites, sub_unit, sprite=None, suffix="_icon_medium"):
    """Frame 0 of a sub-unit's pictogram (GFX_unit_<sub_unit><suffix>, else GFX_unit_<sprite><suffix>), None when
    neither exists. HOI4 names most sub-units' own icon even when their `sprite` is a generic one."""
    import hoi4_gui as gui
    for cand in (sub_unit, sprite):
        if cand and f"GFX_unit_{cand}{suffix}" in sprites:
            frames = gui.sprite_frames(hoi4, sprites, f"GFX_unit_{cand}{suffix}")
            if frames:
                return frames[0]
    return None


def grey_icon(img):
    """A unit icon in light grey: its brightness, lifted, with its alpha."""
    from PIL import Image
    rgba = img.convert("RGBA")
    grey = rgba.convert("L").point(lambda v: min(255, int(v * 1.25 + 20)))
    return Image.merge("RGBA", (grey, grey, grey, rgba.getchannel("A")))


def convert_unit_panel(hoi4: Path, out: Path, main_types):
    """Sprites of HOI4's selected-units list (gui layout is hardcoded in Hoi4DivisionPanel.cs) as PNGs
    under gfx/interface/unitpanel/: the window frame tile, buttons, entry background frames, bars
    and a medium pictogram per division main type (icons/)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "unitpanel"
    (dst / "icons").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    sizes = {}
    for name, spr in UNITPANEL_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  unit panel: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
        sizes[name] = [frames[0].width, frames[0].height, len(frames)]
    # window frame: 192x192 tile, 64 px borders (GFX_tiled_window_1b_thin_border)
    tile = gui.load_image(hoi4, "gfx/interface/tiles/tiled_window_1b_thin_border.dds")
    tile.save(dst / "window.png")
    sizes["window"] = [tile.width, tile.height, 1]
    # progress bars: fill (textureFile1) and background (textureFile2)
    for name, spr in (("bar_org", "GFX_navieslist_bar_org"), ("bar_str", "GFX_navieslist_bar_str"),
                      ("bar_prepare", "GFX_unitlist_bar_prepare")):
        s = sprites.get(spr)
        for part, rel in (("", s and s["overlay"]), ("_bg", s and s["mask"])):
            img = gui.load_image(hoi4, rel)
            if img is not None:
                img.save(dst / f"{name}{part}.png")
                sizes[name + part] = [img.width, img.height, 1]
                # upright, as the division list and the army header draw them (rotation = 1.5708), filling upwards
                img.rotate(90, expand=True).save(dst / f"{name}{part}_v.png")
    # the army header's bars: their track (army_badge_bar_bg) and the frame around both (GFX_tiled_header_1)
    img = gui.load_image(hoi4, "gfx/interface/army_badge_bar_bg.dds")
    if img is not None:
        img.rotate(90, expand=True).save(dst / "badge_bar_bg_v.png")
    frames = gui.sprite_frames(hoi4, sprites, "GFX_tiled_header_1")
    if frames:
        frames[0].save(dst / "badge_bars_frame.png")
    for t in sorted(main_types):
        img = unit_icon(hoi4, sprites, t) or unit_icon(hoi4, sprites, "infantry")
        if img is None:
            print(f"  unit panel icon missing for {t}")
            continue
        img.save(dst / "icons" / f"{t}.png")
        sizes["icon_" + t] = [img.width, img.height, 1]
        # grey, for the army header's division types not (all) selected (unitview.gui divisions_summary)
        (dst / "icons_grey").mkdir(exist_ok=True)
        grey_icon(img).save(dst / "icons_grey" / f"{t}.png")
    (dst / "unitpanel.json5").write_text(
        "// Generated from HOI4 interface/unitview.gui sprites: [w, h, frames]" + chr(10)
        + json.dumps({"window_border": 64, "sprites": sizes}, indent=1) + chr(10), encoding="utf-8")
    print(f"Unit panel: {len(sizes)} sprites")


# the advisor role's icon on the commander picker: GFX_idea_traits_strip's frame by slot (and the ledger of
# high command and army chiefs: helmet, anchor, plane), as HOI4 draws them
ADVISOR_ICON_FRAMES = {"theorist": 13, "political_advisor": 12, "army": 4, "navy": 2, "air": 0,
                       "army_chief": 4, "navy_chief": 2, "air_chief": 0}


def convert_leader_select(hoi4: Path, out: Path):
    """gfx/interface/leaderselect/: HOI4's commander picker (armyleaderwindow in interface/unitleaderwindow.gui):
    the window, its entry backgrounds (entry, active: assigned, unavailable, unavailable_active), the paper clip,
    the advisor paper and icons (advisor_<frame>.png from GFX_idea_traits_strip), the Officer Corps button, the
    Details / Promote button, the sort buttons, the checkbox, the bottom buttons and the close button.
    Prototype: Tools/prototypes/armies/render_leader_select.py"""
    import hoi4_gui as gui
    sprites = gui.load_sprites(hoi4)
    dst = out / "gfx" / "interface" / "leaderselect"
    dst.mkdir(parents=True, exist_ok=True)
    n = 0
    for name, spr in (("window", "GFX_leader_selection_bg"), ("entry", "GFX_leader_selection_entry_bg"),
                      ("entry_active", "GFX_leader_selection_active_entry_bg"),
                      ("entry_unavailable", "GFX_leader_selection_unavailable_entry_bg"),
                      ("entry_unavailable_active", "GFX_leader_selection_unavailable_active_entry_bg"),
                      ("clip", "GFX_clip"), ("paper", "GFX_empty_paper"), ("officer_corps", "GFX_give_role_leader_strip"),
                      ("button", "GFX_leader_selection_button"), ("sort_text", "GFX_sort_up_down_button_83x29"),
                      ("sort_skill", "GFX_sort_skill"), ("sort_advisor", "GFX_sort_adviser"),
                      ("sort_attack", "GFX_sort_attack_trait"), ("sort_defense", "GFX_sort_defense_trait"),
                      ("sort_planning", "GFX_sort_planning_trait"), ("sort_logistics", "GFX_sort_supply_trait"),
                      ("checkbox", "GFX_generic_checkbox"), ("unassign", "GFX_button_221x34"),
                      ("field_officers", "GFX_button_261x34"), ("close", "GFX_closebutton")):
        for i, fr in enumerate(gui.sprite_frames(hoi4, sprites, spr) or []):
            fr.save(dst / f"{name}_{i}.png")
            n += 1
    strip = gui.sprite_frames(hoi4, sprites, "GFX_idea_traits_strip") or []
    for frame in set(ADVISOR_ICON_FRAMES.values()):
        if frame < len(strip):
            strip[frame].save(dst / f"advisor_{frame}.png")
            n += 1
    print(f"Leader select: {n} sprites")


def convert_army_cards(hoi4: Path, out: Path):
    """Sprites of the army cards at the bottom of the screen (interface/leadergroups.gui) as PNGs under
    gfx/interface/armies/: the card frame states, the 'new army' plus button (and a grey copy for when
    nothing is selected), the unknown-leader portrait, the disband button and the battle plan execute / stop
    buttons above the card."""
    import hoi4_gui as gui
    from PIL import Image
    dst = out / "gfx" / "interface" / "armies"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    sizes = {}

    def save(name, img):
        img.save(dst / f"{name}.png")
        sizes[name] = [img.width, img.height]

    frames = gui.sprite_frames(hoi4, sprites, "GFX_LG_group_frame") or []
    for i, fr in enumerate(frames):
        save(f"frame_{i}", fr)
    add = gui.sprite_frames(hoi4, sprites, "GFX_LG_select_group_btn")
    if add:
        save("add", add[0])
        rgba = add[0].convert("RGBA")
        r, g, b, a = rgba.split()
        grey = Image.merge("RGB", (r, g, b)).convert("L").point(lambda v: int(v * 0.8))
        save("add_grey", Image.merge("RGBA", (grey, grey, grey, a)))
    # army groups (Tools/prototypes/armies/render_army_bar.py): the field marshal's laurel frame (0 / 1: plain /
    # selected), the add-army-group card, the army colour marker (white: tinted) and the boxes above the cards
    for name, spr in (("group_frame", "GFX_LG_army_group_frame"), ("add_group", "GFX_LG_select_group_marshal_btn"),
                      ("bg_group", "GFX_LG_army_group_bg"), ("bg_mid", "GFX_LG_army_mid_bg"), ("bg_end", "GFX_LG_army_end_bg")):
        for i, fr in enumerate(gui.sprite_frames(hoi4, sprites, spr)):
            save(f"{name}_{i}", fr)
    add_group = gui.sprite_frames(hoi4, sprites, "GFX_LG_select_group_marshal_btn")
    if add_group:
        r, g, b, a = add_group[0].convert("RGBA").split()
        grey = Image.merge("RGB", (r, g, b)).convert("L").point(lambda v: int(v * 0.8))
        save("add_group_grey", Image.merge("RGBA", (grey, grey, grey, a)))
    # the army header over the selected divisions (unitview.gui army_badge_view; prototype
    # Tools/prototypes/armies/render_army_badge.py): backgrounds, shields (grey: tinted), count boxes, close button,
    # leader frames, skill badge and the four skill icons
    for name, spr in (("badge_army_bg", "GFX_army_bg"), ("badge_group_bg", "GFX_army_group_bg"),
                      ("shield", "GFX_theatre_army_shield"), ("group_shield", "GFX_theatre_army_group_shield"),
                      ("badge_count", "GFX_div_count_bg"), ("badge_group_count", "GFX_group_div_count_bg"),
                      ("badge_close", "GFX_NV_btn_close"), ("badge_frame", "GFX_unit_leader_portrait_frame_badge"),
                      ("badge_group_frame", "GFX_group_leader_portrait_frame_badge"),
                      ("skill_bg", "GFX_land_battle_leader_skill_bg"), ("stat_attack", "GFX_trait_attack"),
                      ("stat_defense", "GFX_trait_defense"), ("stat_planning", "GFX_trait_planning"),
                      ("stat_logistics", "GFX_trait_logistics"), ("colour_tab", "GFX_group_marker3"),
                      ("group_marker", "GFX_group_marker4"),
                      ("type_selected", "GFX_army_badge_division_summary_item_selected")):
        fr = gui.sprite_frames(hoi4, sprites, spr)
        if fr:
            save(name, fr[0])
    for name, spr in (("portrait", "GFX_leader_unknown"), ("disband", "GFX_LG_disband_group_btn"),
                      ("exec_bg", "GFX_execute_stop_small_bg"), ("add_group_bg", "GFX_group_add_marshal_bg"),
                      ("marker", "GFX_group_marker2")):
        fr = gui.sprite_frames(hoi4, sprites, spr)
        if fr:
            save(name, fr[0])
    # Battle plan execute / stop buttons above the card (4 frames each) and the scrolling chevrons over the
    # execute button while the plan runs (12 frames, 24 fps)
    for name, spr in (("exec_play", "GFX_execute_button_play_small"), ("exec_stop", "GFX_execute_button_stop_small"),
                      ("exec_anim", "GFX_active_battleplan_anim"),
                      # an army on exercise: the turning cog (20 frames, 7 fps) and the stop-when-trained mark
                      ("exercise", "GFX_exercise_icon_anim_strip"), ("exercise_stop_at_max", "GFX_exercise_stop_at_max"),
                      ("plan_value", "GFX_plan_value_strip"),    # plan grade over the play button: -, !, :, tick
                      ("expand", "GFX_LG_expand_group_btn")):    # army group card: expand (0, >) / collapse (1, <)
        for i, fr in enumerate(gui.sprite_frames(hoi4, sprites, spr)):
            save(f"{name}_{i}", fr)
    (dst / "armies.json5").write_text(
        "// Generated from HOI4 interface/leadergroups.gui sprites: [w, h]" + chr(10)
        + json.dumps(sizes, indent=1) + chr(10), encoding="utf-8")
    print(f"Army cards: {len(sizes)} sprites")


def convert_battleplan_gfx(hoi4: Path, out: Path):
    """Sprites of the Battle Plans window (interface/battleplantools.gui) under gfx/interface/battleplans/:
    the window background and the draw offence / draw defence / draw fallback / assign / unassign / delete buttons (2 frames each:
    idle, pressed)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "battleplans"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in (("bg", "GFX_BPT_bg"), ("offence", "GFX_BPT_order_draw_offence_btn"),
                      ("defence", "GFX_BPT_order_draw_defence_btn"), ("fallback", "GFX_BPT_order_draw_fallback_btn"),
                      # area defence: its button, the Defense window and its guard toggles (frame 0 off, 1 on)
                      ("area", "GFX_BPT_order_area_defense_btn"), ("areadef_bg", "GFX_BPT_areadef_conf_bg"),
                      ("garr_vp", "GFX_garr_vp"), ("garr_port", "GFX_garr_port"), ("garr_coastline", "GFX_garr_coastline"),
                      ("garr_airbase", "GFX_garr_airbase"), ("garr_borders", "GFX_garr_borders"), ("garr_fort", "GFX_garr_fort"),
                      ("garr_rail", "GFX_garr_rail"), ("garr_facility", "GFX_garr_facility"),
                      # the exercise button: the rifles on their cog, the cog turning while the divisions
                      # exercise (20 frames, 7 fps), the stop-when-trained mark
                      ("exercise_icon", "GFX_exercise_icon"), ("exercise_anim", "GFX_exercise_icon_anim_strip_big"),
                      ("exercise_stop_at_max", "GFX_exercise_stop_at_max"),
                      ("delete", "GFX_BPT_order_delete_btn"),
                      ("assign", "GFX_BPT_order_assign_units_btn"), ("unassign", "GFX_BPT_order_unassign_units_btn")):
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  battle plans: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    print("Battle plan sprites written")


# Peace conference (interface/peaceconferencewindow.gui) sprites: file name -> GFX sprite. Tiled ones are 9-sliced
# in USS with their borderSize.
PEACE_SPRITES = {
    "upper_bar": "GFX_tiled_peace_upper_bar", "top_art": "GFX_top_art_winning_conference",
    "button_261": "GFX_button_261x34", "button_148": "GFX_button_148x34", "plain_bg": "GFX_tiled_plain_bg",
    "window_small_small": "GFX_tiled_window_small_small", "window_thin_border": "GFX_tiled_window_thin_border2",
    "window_small": "GFX_tiled_window_small", "window_border": "GFX_tiled_window2_1b_border",
    "overlay": "GFX_tiled_generic_overlay_bg1_small", "icon_button": "GFX_icon_button_46x46",
    "take_state": "GFX_icon_occupied_territories", "action_header": "GFX_conference_action_header",
    "action_bottom": "GFX_peace_action_bottom", "turn_bg": "GFX_peace_turn_bg",
    "country_entry": "GFX_load_save_entry2", "flag_frame": "GFX_small_flag_frame_thin2",
    "entry": "GFX_conference_action_entry_bg", "victory_entry": "GFX_peace_conference_victory_entry",
    "tab": "GFX_sort_button_140x29", "lobby_button": "GFX_main_lobby_button", "icons": "GFX_peace_conf_icons",
    "player": "GFX_players_icon", "score": "GFX_victory_points", "participation": "GFX_war_score",
    "expand": "GFX_peace_drop_down_icon",
}


def convert_peace_gfx(hoi4: Path, out: Path):
    """Sprites of the peace conference screen (interface/peaceconferencewindow.gui) under gfx/interface/peace/
    for Hoi4PeaceConferencePanel: PEACE_SPRITES, multi-frame ones as name_0.png, name_1.png..."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "peace"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in PEACE_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  peace conference: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    print("Peace conference sprites written")


# Production screen (interface/countryproductionlineview.gui) sprites: file name -> GFX sprite. Multi-frame ones are
# written as name_0.png, name_1.png...; tiled ones (corneredTileSpriteType) are 9-sliced in USS with their borderSize.
PRODUCTION_SPRITES = {
    "plain_bg": "GFX_tiled_plain_bg", "header_bg": "GFX_header_bg", "close": "GFX_closebutton",
    "win_top": "GFX_production_win_top", "lines_border": "GFX_tiled_window2_1b_border",
    "item": "GFX_production_item", "item_selected": "GFX_production_line_selected",
    "priority_frame": "GFX_conveyor_group_btn_frame", "efficiency_frame": "GFX_efficiency_progressbar_frame",
    "efficiency_icon": "GFX_efficiency_icon", "equipment_bg": "GFX_prod_land_equipment_item_large",
    "line_glow": "GFX_prod_line_glow", "btn_x10": "GFX_btn_x10", "btn_x5": "GFX_btn_x5", "delete": "GFX_NV_btn_delete",
    "need_strip": "GFX_prod_line_target_strip", "factory": "GFX_factory_item", "factory_bg": "GFX_factory_bg",
    "sub_1": "GFX_subtract_one", "sub_5": "GFX_subtract_5", "sub_10": "GFX_subtract_10",
    "add_1": "GFX_add_one", "add_5": "GFX_add_5", "add_10": "GFX_add_10",
    "arrow_up": "GFX_arrow_up_small", "arrow_down": "GFX_arrow_down_small",
    "add_inf_art": "GFX_add_prod_inf_art_line", "add_armour": "GFX_add_prod_armour_line",
    "add_aircraft": "GFX_add_prod_aircraft_line", "new_equipment_glow": "GFX_prod_new_equipment_glow",
    "military_factory_icon": "GFX_military_factory_icon", "output_icon": "GFX_production_output_icon",
    "efficiency_cap_icon": "GFX_efficiency_cap_icon", "efficiency_loss_icon": "GFX_production_efficiency_loss_icon",
    "show_inf_art": "GFX_inf_art_checkbox", "show_armour": "GFX_armour_checkbox", "show_air": "GFX_air_checkbox",
    "show_stockpiling": "GFX_stockpiling_checkbox", "show_reinforcing": "GFX_reinforcing_checkbox",
    "show_capital_ships": "GFX_capital_ships_checkbox", "show_screen_ships": "GFX_screen_ships_checkbox",
    "show_other_ships": "GFX_other_ships_checkbox", "show_refitting": "GFX_refit_ships_checkbox",
    "show_resources": "GFX_resources_checkbox", "show_outdated": "GFX_outdated_checkbox",
    "show_upgrading": "GFX_upgrading_checkbox",
    "picker_item": "GFX_equipment_item_large_02", "picker_glow": "GFX_new_equipment_glow_large",
    "resource_item": "resource_item_background",
    # collapsed lines (production_military_line_entry_collapsed) and the expand / collapse arrow (frames 2 and 8)
    "item_collapsed": "GFX_production_item_collapsed", "equipment_collapsed": "GFX_equipment_item_collapsed",
    "column_button": "GFX_division_list_column_button",
    # the equipment window's top (production_equipment_window_military) and its entries' buttons
    "checkbox": "GFX_generic_checkbox", "text_bg_203": "GFX_generic_text_bg_203", "generic_bg2": "GFX_generic_bg2",
    "mini_bg": "GFX_mini_bg", "mio_icon": "GFX_industrial_manufacturer_icon", "list_bg": "GFX_tiled_bg_1_scrollbar",
    "variants_button": "GFX_create_variants_button", "obsolete_button": "GFX_toggle_obsolete_button",
    "role_icon": "GFX_land_equipment_role_icons", "cost_icon": "GFX_production_cost",
    # outdated equipment: over a line's equipment (full and collapsed) and over an equipment window entry
    "outdated_overlay": "GFX_outdated_equipment_overlay",
    "outdated_overlay_collapsed": "GFX_outdated_equipment_overlay_collapsed",
    "picker_outdated_overlay": "GFX_outdated_naval_equipment_overlay",
    # a resource the lines use more of than the country has (frames in GFX_resources_strip's order)
    "missing_resource": "GFX_missing_resources_strip",
    # the Create Variant window (interface/equipmentupgradedesignerwindow.gui)
    "variant_bg": "GFX_equipment_upgrade_designer_bg", "variant_entry_bg": "GFX_variant_entry_bg",
    "variant_line_tl": "GFX_unit_details_line_topleft", "variant_line_bl": "GFX_unit_details_line_bottomleft",
    "variant_line_tr": "GFX_unit_details_line_topright", "variant_line_br": "GFX_unit_details_line_bottomright",
    "variant_dec": "GFX_naval_decrease_amount", "variant_inc": "GFX_naval_increase_amount",
    "variant_xp_box": "GFX_generic_box_smallest", "button_123": "GFX_button_123x34",
    "variant_mio": "GFX_idea_slot_materiel_manufacturer", "variant_mio_upgrade": "GFX_designer_button_upgrade_strip",
    "army_xp": "GFX_army_experience",
}
# Progress bars (progressbartype): file name -> texture under the HOI4 install (fill, background), or (texture,
# rows): the fill textures stack three rows (empty, the fill, the shader's edge gradient) and only the fill row is
# written, so that nothing of the other rows shows at the bar's edges when the UI is scaled.
PRODUCTION_BARS = {
    "efficiency_bar": ("gfx/interface/efficiency_progressbar.dds", 3),
    "efficiency_bar_max": "gfx/interface/efficiency_progressbar_bg_max.dds",
    "efficiency_bar_bg": "gfx/interface/efficiency_progressbar_bg.dds",
    "progress_bar": ("gfx/interface/prod_progress_bar2.dds", 3),
    "progress_bar_yellow": ("gfx/interface/prod_progress_bar2_yellow.dds", 3),  # the line lacks a resource
    "progress_bar_red": ("gfx/interface/prod_progress_bar2_red.dds", 3),        # ... badly (penalty over 80%)
    "progress_bar_bg": "gfx/interface/prod_progress_bar2_bg.dds",
}


def bleed_alpha(img):
    """The image with every fully transparent pixel given the colour of the nearest visible one (its alpha stays
    0). HOI4's textures often have white there, which the GPU's bilinear filter mixes into the edge of a sprite
    drawn scaled: a pale fringe."""
    from scipy import ndimage
    a = np.array(img.convert("RGBA"))
    clear = a[..., 3] == 0
    if not clear.any() or clear.all():
        return img
    idx = ndimage.distance_transform_edt(clear, return_distances=False, return_indices=True)
    a[..., :3] = a[idx[0], idx[1], :3]
    return Image.fromarray(a, "RGBA")


def grey_sprite(img):
    """The image without colour (its luminance, alpha kept): how HOI4 draws a disabled button."""
    img = img.convert("RGBA")
    grey = img.convert("L")
    return Image.merge("RGBA", (grey, grey, grey, img.getchannel("A")))


# Construction screen (interface/countryconstructionsview.gui) sprites: file name -> GFX sprite (frames as name_N.png).
# The building buttons use the state view's building strip (gfx/interface/stateview/buildings_N.png).
CONSTRUCTION_SPRITES = {
    "window_bg": "GFX_tiled_window_thin_border", "plain_bg": "GFX_tiled_plain_bg",
    "column_border": "GFX_tiled_window2_1b_border", "top_bg": "GFX_construction_screen_top_bg",
    "header_bg": "GFX_construction_header_bg", "close": "GFX_closebutton", "minimize": "GFX_production_line_arrow_left",
    "civ_factory_icon": "GFX_non_available_factory_icon", "civ_output_icon": "GFX_civ_factory_output_icon",
    "speed_icon": "GFX_construction_speed_icon", "section_bg": "GFX_diplo_details_header",
    "state_constructions": "GFX_state_constructions", "shared_constructions": "GFX_shared_constructions",
    "province_constructions": "GFX_province_constructions", "facility_constructions": "GFX_facility_constructions",
    "special_entry_bg": "GFX_construction_special_entry_bg", "entry_bg": "GFX_construction_entry_bg",
    "consumer_goods_icon": "GFX_consumer_goods_icon", "button_glow": "GFX_construction_glow_overlay",
    "count_bg": "GFX_generic_box_80", "factory_wrench": "GFX_factory_icon_with_wrench",
    "sub_1": "GFX_subtract_one", "add_1": "GFX_add_one", "button_94": "GFX_button_94x31",
    "lines_overlay": "GFX_tiled_generic_overlay_bg1_small",
    # queue entries (production_building_line_entry)
    "ongoing": "GFX_ongoing_contruction_anim", "amount_add": "GFX_zoom_in", "amount_sub": "GFX_zoom_out",
    "arrow_up": "GFX_arrow_up_small", "arrow_down": "GFX_arrow_down_small", "delete": "GFX_closebutton_small",
    "line_glow": "GFX_construction_line_glow",
    # state boxes on the map while placing (mapicons.gui construction_info_mapicon)
    "map_box": "GFX_construction_province_background", "infra_texticon": "GFX_infrastructure_texticon",
    "backhoe": "GFX_backhoe_icon_small",
}
# Progress bar textures (progressbartype GFX_construction_progressbar): file name -> texture under the HOI4 install
CONSTRUCTION_BARS = {
    "progress_bar": "gfx/interface/construction_progressbar.dds",
    "progress_bar_bg": "gfx/interface/construction_progressbar_bg.dds",
}


def convert_construction_gfx(hoi4: Path, out: Path):
    """Sprites of the construction screen under gfx/interface/construction/ for Hoi4ConstructionPanel."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "construction"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in CONSTRUCTION_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  construction: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    for name, rel in CONSTRUCTION_BARS.items():
        img = gui.load_image(hoi4, rel)
        if img is None:
            print(f"  construction: no texture {rel}")
            continue
        img.save(dst / f"{name}.png")
    print("Construction sprites written")


# Recruit & deploy screen (interface/countrydeploymentview.gui): file name -> HOI4 sprite
DEPLOYMENT_SPRITES = {
    # main window
    "window_bg": "GFX_tiled_window", "header_bg": "GFX_header_bg", "binding": "GFX_deployment_binding",
    "column_border": "GFX_tiled_window2_1b_border", "lines_overlay": "GFX_tiled_generic_overlay_bg1",
    "close": "GFX_closebutton",
    # equipment priority rows (deploy_entry)
    "entry_reinforcements": "GFX_deploy_reinforcements_entry", "entry_upgrades": "GFX_deploy_upgrades_entry",
    "entry_supply": "GFX_deploy_supply_entry", "entry_operations": "GFX_deploy_operations_entry",
    "entry_garrisons": "GFX_deploy_garrisons_entry", "icon_bg": "GFX_deploy_icon_tiled_bg",
    "icon_reinforcements": "GFX_reinforcements_icon", "icon_upgrades": "GFX_upgrades_icon",
    "icon_supply": "GFX_deploy_supply_icon", "icon_operations": "GFX_operations_deploy_icon",
    "icon_garrisons": "GFX_garrison_deploy_icon", "icon_raids": "GFX_deploy_raids_icon",
    "title_bg": "GFX_deploy_priority_title_bg", "meter_bg": "GFX_deploy_priority_equipment_meter_bg",
    "equipment_icon": "GFX_equipment_icon", "priority": "GFX_deploy_priority",
    # orders (military_deployment_conveyor_view) and their summary and lines
    "order_bg": "GFX_military_deployment_conveyor_view_bg", "template_icon_bg": "GFX_technology_medium",
    "priority_strip": "GFX_div_deploy_priority_icon_strip", "location": "GFX_conveyor_location_btn",
    "decrease": "GFX_naval_decrease_amount", "increase": "GFX_naval_increase_amount",
    "add_line": "GFX_military_deployment_add_line_btn", "deploy_order": "GFX_deploy_conveyor_button",
    "cancel_order": "GFX_cancel_conveyor_button",
    "summary_bg": "GFX_military_deployment_end_line_view_bg", "collapse": "GFX_conveyor_collapse_btn",
    "order_arrows": "GFX_change_conveyor_order_btn", "equipment_state_icon": "GFX_equipment_state_icon",
    "end_line": "GFX_military_deployment_end_line", "line_bg": "GFX_military_deployment_line_view_bg",
    "name_dropdown": "GFX_collapse_or_close", "unit_level": "GFX_unit_level", "deploy_line": "GFX_deploy_line_button",
    "cancel_line": "GFX_closebutton_small",
    # templates window
    "templates_bg": "GFX_tiled_window_1b_thin_border", "templates_header_bg": "GFX_subview_header_bg_375x101",
    "special_forces_icon": "GFX_special_forces_icon", "plain_bg": "GFX_tiled_plain_bg_small",
    "checkbox": "GFX_generic_checkbox", "designer_button": "GFX_division_designer_button",
    "foreign_templates": "GFX_foreign_templates_dropdown_button", "template_bg": "GFX_deployment_named_division_bg",
    "small_button": "GFX_small_button_71x26", "delete_template": "GFX_delete_template_button",
    "obsolete_toggle": "GFX_toggle_obsolete_button",
    # a division's template priority in the division list (unitview.gui army_division_view unitlist_priority_icon)
    "unit_priority": "GFX_unitlist_priority_icon_strip",
    "infinity": "GFX_infinity_icon",  # an order that keeps training (INFINITY = "£infinity_icon!")
}
# Progress bars (progressbartype): file name -> texture
DEPLOYMENT_BARS = {
    "entry_bar": "gfx/interface/deployment_entry_progressbar.dds",
    "entry_bar_stalled": "gfx/interface/deployment_entry_stalled_progressbar.dds",
    "entry_bar_bg": "gfx/interface/deployment_entry_progressbar_bg.dds",
    "priority_bar": "gfx/interface/deployment_progressbar.dds",
    "priority_bar_bg": "gfx/interface/deployment_progressbar_bg.dds",
}


# Division designer (interface/divisiondesignerview.gui) sprites: file name -> GFX sprite; multi-frame ones as name_N.png
DESIGNER_SPRITES = {
    "popup_bg": "GFX_division_designer_popup_bg", "regiment_bg": "GFX_div_unit_item_bg_wide",
    "support_bg": "GFX_div_subunit_item_bg", "locked": "GFX_locked_icon", "blocked": "GFX_blocked_icon", "unlocked": "GFX_unlocked_icon",
    "icon_bg": "GFX_division_icon_bg", "priority_bg": "GFX_division_priority_bg", "priority": "GFX_div_priority_strip",
    "priority_icon": "GFX_division_priority_icon_strip", "composition_icon": "GFX_army_composition_icon",
    "hardness_icon": "GFX_armor_softness_icon", "org_icon": "GFX_organization_texticon",
    "strength_icon": "GFX_strenght_texticon", "speed_icon": "GFX_MODIFIER_ARMY_SPEED_FACTOR",
    "value_bg": "GFX_value_bg", "mini_tooltip": "GFX_mini_tooltip", "button_123": "GFX_button_123x34",
    "button_123_alt": "GFX_button_123x34_alt", "button_reset": "GFX_button_reset_123x34",
    "button_221": "GFX_button_221x34", "close": "GFX_closebutton", "cost_bg": "GFX_generic_background",
    "nametag": "GFX_division_nametag_icon", "army_xp": "GFX_army_experience",
    "new_slot": "GFX_new_regiment_slot", "replace_slot": "GFX_replace_regiment_slot", "remove": "GFX_remove_icon",
    "template_icon": "GFX_division_template_icon", "softness_frame": "GFX_softness_ratio_frame",
    "picker_bg": "GFX_tiled_window_1b_border",
}


def convert_designer_gfx(hoi4: Path, out: Path, land_subs):
    """Sprites of the division designer under gfx/interface/designer/ (DESIGNER_SPRITES), plus a medium
    pictogram per land sub-unit (icons/<sub-unit>.png: unit_icon, its own GFX_unit_<name>_icon_medium first)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "designer"
    (dst / "icons").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in DESIGNER_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  designer: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    missing = []
    for name, s in sorted(land_subs.items()):
        img = unit_icon(hoi4, sprites, name, s.get("sprite"))
        if img is None:
            missing.append(name)
            continue
        img.save(dst / "icons" / f"{name}.png")
    if missing:
        print(f"  designer: no icon for {missing}")
    print(f"Division designer sprites written ({len(land_subs) - len(missing)} sub-unit icons)")


# Tank designer (interface/tank_designer_view.gui) sprites: file name -> GFX sprite; multi-frame ones as name_N.png.
# It also uses the production screen's close, buttons, experience icon and stat arrows and the division designer's
# mini_tooltip, picker_bg and button_reset.
TANK_DESIGNER_SPRITES = {
    "bg": "GFX_tank_designer_popup_bg", "name_bg": "GFX_generic_background",
    "icon_bg": "GFX_equipment_designer_equipment_icon_bg", "design_icon": "GFX_tank_design_icon",
    "role": "GFX_land_equipment_role_icons", "expand": "GFX_expand_button", "role_forbidden": "GFX_role_forbidden",
    "module_bg": "GFX_equipment_module_bg", "slot_empty": "GFX_EMSI_empty", "requirements": "GFX_module_requirements",
    "blueprint_bg": "GFX_generic_tank_blueprint_background", "view_bg": "GFX_division_3d_bg",
    "role_icon_bg": "GFX_role_icon_bg", "niche": "GFX_niche_icon_strip", "preset_save": "GFX_preset_button_save",
    "preset_open": "GFX_preset_button_open", "mio_slot": "GFX_idea_slot_tank_manufacturer",
    "duplicate": "GFX_designer_button_duplicate_strip", "auto": "GFX_designer_button_auto_strip",
    "upgrade": "GFX_designer_button_upgrade_strip", "checkbox": "GFX_generic_checkbox3",
    "resources_bg": "GFX_resources_bg", "overview": "GFX_equip_overview_button",
    "remove": "GFX_remove_icon",   # the module list's Remove entry (an optional slot's module)
}


def convert_tank_designer_gfx(hoi4: Path, out: Path):
    """Sprites of the tank designer under gfx/interface/tankdesigner/ (TANK_DESIGNER_SPRITES), plus:
    - modules/<module or category>.png: the module icons (GFX_EMI_<name>);
    - blueprints/<role chassis>[_tag].png: the chassis' blueprint (GFX_TC_<chassis>[_tag], the majors have their
      own), and blueprints/<role chassis>_<slot>[_tag].png: the slot's part of it, lit while the pointer is on the
      slot (GFX_TM_...)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "tankdesigner"
    (dst / "modules").mkdir(parents=True, exist_ok=True)
    (dst / "blueprints").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in TANK_DESIGNER_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  tank designer: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            bleed_alpha(fr).save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    doc_file = out / "common" / "hoi4_tank_designs.json5"
    icons = 0
    if doc_file.exists():
        doc = json.loads(doc_file.read_text(encoding="utf-8").split(chr(10), 1)[1])
        for name in list(doc["modules"]) + list(doc["categories"]):
            frames = gui.sprite_frames(hoi4, sprites, f"GFX_EMI_{name}")
            if frames:
                bleed_alpha(frames[0]).save(dst / "modules" / f"{name}.png")
                icons += 1
    blueprints = 0
    for spr in sorted(sprites):
        if not (spr.startswith("GFX_TC_") or spr.startswith("GFX_TM_")) or "tank" not in spr or spr.endswith("_eng"):
            continue
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if frames:
            frames[0].save(dst / "blueprints" / f"{spr[7:].lower()}.png")
            blueprints += 1
    print(f"Tank designer sprites written ({icons} module icons, {blueprints} blueprints)")


# In-game (escape) menu (interface/ingamemenu.gui): file name -> HOI4 sprite
MENU_SPRITES = {
    "window_bg": "GFX_tiled_window", "button": "GFX_main_lobby_button",
    # the Save Game and Load Game windows (ingamemenu_save, ingamemenu_load) and their rows (savegame_item)
    "files_top": "GFX_load_save_top_screen", "files_bottom": "GFX_load_save_bottom",
    "files_bottom_save": "GFX_load_save_bottom_screen", "files_tab": "GFX_save_load_file_btn",
    "files_bg": "GFX_no_frame_special_bg", "file_entry": "GFX_load_save_entry2",
    "flag_frame": "GFX_small_flag_frame_thin2", "delete": "GFX_NV_btn_delete", "button_148": "GFX_button_148x34",
}


def convert_menu_gfx(hoi4: Path, out: Path):
    """Sprites of the in-game menu under gfx/interface/menu/ for Hoi4GameMenu (multi-frame ones as name_N.png)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "menu"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in MENU_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  menu: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    print("Menu sprites written")


def convert_deployment_gfx(hoi4: Path, out: Path):
    """Sprites of the recruit & deploy screen under gfx/interface/deployment/ for Hoi4DeploymentPanel."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "deployment"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in DEPLOYMENT_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  deployment: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    for name, rel in DEPLOYMENT_BARS.items():
        img = gui.load_image(hoi4, rel)
        if img is None:
            print(f"  deployment: no texture {rel}")
            continue
        img.save(dst / f"{name}.png")
    print("Deployment sprites written")


def convert_production_gfx(hoi4: Path, out: Path, oob_countries):
    """Sprites of the production screen under gfx/interface/production/ for Hoi4ProductionPanel: PRODUCTION_SPRITES,
    PRODUCTION_BARS, and every equipment picture a country can build (equipment/<GFX name>.png, named by the
    `sprite` describe_equipment put in the OOB's equipment block)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "production"
    (dst / "equipment").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in PRODUCTION_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  production: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            bleed_alpha(fr).save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    for name, rel in PRODUCTION_BARS.items():
        rel, rows = rel if isinstance(rel, tuple) else (rel, 1)
        img = gui.load_image(hoi4, rel)
        if img is None:
            print(f"  production: no texture {rel}")
            continue
        if rows == 3:  # the fill row
            img = img.crop((0, img.height // 3, img.width, 2 * img.height // 3))
        bleed_alpha(img).save(dst / f"{name}.png")
    # a button that cannot be used: HOI4's button shader draws it without colour (the Create Variant window's Save)
    for name in ("button_123", "army_xp"):
        if (dst / f"{name}.png").exists():
            grey_sprite(Image.open(dst / f"{name}.png")).save(dst / f"{name}_disabled.png")
    # the Create Variant window's stat arrows: up or down, green (better) or red (worse). Drawn here: HOI4's are
    # glyphs of its fonts
    from PIL import ImageDraw
    for name, up, colour in (("stat_up_good", True, (95, 190, 110)), ("stat_down_good", False, (95, 190, 110)),
                             ("stat_up_bad", True, (190, 60, 50)), ("stat_down_bad", False, (190, 60, 50))):
        big = Image.new("RGBA", (48, 44), (0, 0, 0, 0))
        pts = [(24, 2), (46, 42), (2, 42)] if up else [(2, 2), (46, 2), (24, 42)]
        ImageDraw.Draw(big).polygon(pts, fill=colour + (255,), outline=(40, 30, 20, 255))
        bleed_alpha(big.resize((12, 11), Image.LANCZOS)).save(dst / f"{name}.png")
    pictures = {b["sprite"] for c in oob_countries.values() for b in c.get("equipment", {}).values() if b.get("sprite")}
    cat_file = out / "common" / "hoi4_equipment.json5"  # what research can unlock (write_equipment_catalog)
    if cat_file.exists():
        cat = json.loads(cat_file.read_text(encoding="utf-8").split(chr(10), 1)[1])
        pictures |= {e["sprite"] for e in cat["equipment"].values() if e.get("sprite")}
        pictures |= {s for own in cat["sprites"].values() for s in own.values() if s}
    for spr in sorted(pictures):
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if frames:
            frames[0].save(dst / "equipment" / f"{spr}.png")
        else:
            print(f"  production: no picture {spr}")
    print(f"Production sprites written ({len(pictures)} equipment pictures)")


# Research screen (interface/countrytechnologyview.gui) sprites: file name -> GFX sprite (frames as name_N.png)
RESEARCH_SPRITES = {
    "plain_bg": "GFX_tiled_plain_bg", "header_bg": "GFX_header_bg", "close": "GFX_closebutton", "tab": "GFX_tab_large",
    "slots_border": "GFX_tiled_window2_1b_border", "overlay_bg": "GFX_tiled_generic_overlay_bg1",
    "top_win": "GFX_research_top_win", "focus_bonuses_icon": "GFX_focus_bonuses_icon",
    "speed_icon": "GFX_research_speed_icon", "line_bg": "GFX_research_line_bg",
    "empty_glow": "GFX_empty_research_slot_glow", "progress_frame": "GFX_research_progressbar_frame",
    "win_bottom": "GFX_production_win_bottom",
}
# Gfx_research_progressbar (progressbartype, 377 x 4): file name -> texture (fill, background)
RESEARCH_BARS = {
    "progress_bar": "gfx/interface/research_progressbar.dds",
    "progress_bar_bg": "gfx/interface/research_progressbar_bg.dds",
}
BASE_RESEARCH_SLOTS = 2  # defines NCountry BASE_RESEARCH_SLOTS


def convert_research_gfx(hoi4: Path, out: Path):
    """Sprites of the research screen under gfx/interface/research/ for Hoi4ResearchPanel.
    Prototype: Tools/prototypes/research/render_research.py"""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "research"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in RESEARCH_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  research: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    for name, rel in RESEARCH_BARS.items():
        img = gui.load_image(hoi4, rel)
        if img is None:
            print(f"  research: no texture {rel}")
            continue
        img.save(dst / f"{name}.png")
    print("Research sprites written")


SCROLLBAR_SPRITES = {"vertical_bg": "GFX_scrollbar_vertical_bg", "horizontal_bg": "GFX_scrollbar_horisontal_bg",
                     "drager": "GFX_scroll_drager", "track": "GFX_scroll_track",
                     "track_horizontal": "GFX_scroll_track_horisontal", "up": "GFX_scroll_up", "down": "GFX_scroll_down",
                     "left": "GFX_scroll_left", "right": "GFX_scroll_right"}


# Loading screen (interface/load_screen.gui): file name -> texture under the HOI4 install
LOADING_TEXTURES = {
    "status_bg": "gfx/interface/Loadingscreen_loadingstatus.dds",   # 1400 x 92, the phase text and the bar
    "tip_bg": "gfx/interface/Loadingscreen_loadingtip.dds",         # 1400 x 148, the quote
    "bar_empty": "gfx/interface/LoadingScreen_Progress_1.dds",      # GFX_loadingstatus_progress: 934 x 35 of 40
    "bar_fill": "gfx/interface/LoadingScreen_Progress_2.dds",
}


def convert_loading_gfx(hoi4: Path, out: Path, loc):
    """The loading screen under gfx/interface/loading/ for Hoi4LoadingScreen: its frame textures (LOADING_TEXTURES),
    the pictures gfx/loadingscreens/load_N.dds as pictures/load_N.jpg (1920 x 1440; JPEG decodes much faster than
    PNG, so changing pictures while loading doesn't hitch), and tips.json5, the LOADING_TIP_N quotes in order."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "loading"
    (dst / "pictures").mkdir(parents=True, exist_ok=True)
    for name, rel in LOADING_TEXTURES.items():
        img = gui.load_image(hoi4, rel)
        if img is None:
            print(f"  loading: no texture {rel}")
            continue
        img.save(dst / f"{name}.png")
    pictures = 0
    for p in sorted((hoi4 / "gfx" / "loadingscreens").glob("load_*.dds")):
        if p.stem.endswith("_small"):
            continue
        img = gui.load_image(hoi4, f"gfx/loadingscreens/{p.name}")
        if img is None:
            continue
        img.convert("RGB").save(dst / "pictures" / f"{p.stem}.jpg", quality=90)
        pictures += 1
    keys = sorted((k for k in loc if re.fullmatch(r"LOADING_TIP_\d+", k)), key=lambda k: int(k.rsplit("_", 1)[1]))
    tips = [loc[k].replace("\\n", "\n") for k in keys]       # the localisation's \n: a line break
    (dst / "tips.json5").write_text("// LOADING_TIP_N from the localisation, in order (Tools/hoi4_convert.py)\n"
                                    + json.dumps({"tips": tips}, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"Loading screen: {pictures} pictures, {len(tips)} tips")


# HOI4's tooltip (Hoi4Tooltips): the box (the ToolTip text sprite) and the text icons its texts name (£pol_power,
# £trigger_yes): every sprite of interface/texticons.gfx, and the others HOI4's texts in our tooltips name. The text
# stays in the UI font (Oswald): HOI4's is a bitmap font, which Unity's text system can't draw
TOOLTIP_EXTRA_ICONS = ("GFX_manpower_icon",)


def convert_tooltip_gfx(hoi4: Path, out: Path):
    """The tooltip's look for Hoi4Tooltips: gfx/interface/tooltip/box.png (tiles_dialog, 9-sliced) and
    gfx/texticons/<name>.png, a text icon £name£ by its sprite GFX_name (frame 0), and <name>@<n>.png its frame n
    (1-based, as HOI4's £name|n names it) for a sprite of several frames (£daynight|2, the moon).
    Prototype: Tools/prototypes/politics/render_law_tooltip.py"""
    import re
    import hoi4_gui as gui
    box = gui.load_image(hoi4, "gfx/interface/tiles/tiles_dialog.tga")
    if box is not None:
        (out / "gfx" / "interface" / "tooltip").mkdir(parents=True, exist_ok=True)
        box.save(out / "gfx" / "interface" / "tooltip" / "box.png")
    icons = out / "gfx" / "texticons"
    icons.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    names = re.findall(r'name\s*=\s*"(GFX_\w+)"', read_text(hoi4 / "interface" / "texticons.gfx"))
    n = 0
    for name in list(dict.fromkeys(names)) + list(TOOLTIP_EXTRA_ICONS):
        frames = gui.sprite_frames(hoi4, sprites, name)
        if frames:
            frames[0].save(icons / f"{name[4:]}.png")
            for i, frame in enumerate(frames[1:], 2):
                frame.save(icons / f"{name[4:]}@{i}.png")
            n += 1
    print(f"Tooltip: {n} text icons")


def convert_scrollbar_gfx(hoi4: Path, out: Path):
    """HOI4's scrollbars (interface/core.gui right_vertical_slider, bottom_horizontal_slider) for the Hoi4Theme
    hoi4-scroll class: gfx/interface/scrollbar/<part>.png (frame 0 of each)."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "scrollbar"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in SCROLLBAR_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if frames:
            frames[0].save(dst / f"{name}.png")


TECHTREE_STATES = ("unavailable", "available", "researched", "currently_researching", "branch")
TECHTREE_LINE_SPRITES = {"line_up": "GFX_techtree_line_up_states", "line_down": "GFX_techtree_line_down_states",
                         "line_left": "GFX_techtree_line_left_states", "line_right": "GFX_techtree_line_right_states",
                         "line_center": "GFX_techline_center_all_states"}
# The centre piece of a link's joint by shape (techtree/techline_center_<shape>_researched.dds, 4 frames like the lines:
# 0 none, 1 grey, 2 tan, 3 green), named by its open sides: all = the four-way crossing; up, down, left, right = a T
# open that way and to both sides (up: arms up, left and right); top_left, top_right, bottom_left, bottom_right = a
# corner closed at that outer corner (top_left: arms down and right). Not all have a sprite, so read from the textures.
TECHTREE_LINE_CENTRES = ("all", "up", "down", "left", "right", "top_left", "top_right", "bottom_left", "bottom_right")
TECHTREE_SPRITES = {"window_bg": "GFX_tiled_plain_bg2", "folder_bg": "GFX_tiled_window_2b_border",
                    "close": "GFX_closebutton"}


# The national focus screen (interface/nationalfocusview.gui): file name -> GFX sprite (frames as name_N.png)
FOCUS_SPRITES = {
    "window_bg": "GFX_tiled_plain_bg2", "tree_bg": "GFX_tiled_bg", "tree_frame": "GFX_tiled_focus_bg",
    "close": "GFX_closebutton", "unavailable": "GFX_focus_unavailable", "can_start": "GFX_focus_can_start",
    "completed": "GFX_focus_completed",
    # the focus completed popup (focus_finished_popup_window in popupwindow.gui); its window is tree_bg
    "popup_bg": "GFX_focus_popup_bg", "popup_header": "GFX_diplo_popup_header_bg", "popup_bottom": "GFX_diplo_popup_bottom",
    "popup_button": "GFX_button_123x34",
    # link tiles (16 px, 4 frames each): runs, corners, T junctions and the cross
    **{f"link_{t}": f"GFX_focus_link_{t}" for t in (
        "up_down", "left_right", "down_left", "down_right", "up_left", "up_right", "down_left_right",
        "up_down_left", "up_down_right", "up_left_right", "up_down_left_right")},
    "exclusive": "GFX_focus_link_exclusive", "exclusive_line": "GFX_focus_exclusive_line1", "ongoing": "GFX_ongoing_focus_goal", "highlight": "GFX_highlight_focus_goal",
    "filter_bg": "GFX_FOCUS_FILTER_ICON_BG", "zoom_in": "GFX_focus_zoom_in", "zoom_out": "GFX_focus_zoom_out",
    "find_bg": "GFX_FOCUS_FILTER_FIND_BG", "clear_search": "GFX_focus_clear_text", "goal_unknown": "GFX_goal_unknown",
    # the focus completed popup (focus_finished_popup_window in popupwindow.gui); its window is tree_bg
    "popup_bg": "GFX_focus_popup_bg", "popup_header": "GFX_diplo_popup_header_bg",
    "popup_bottom": "GFX_diplo_popup_bottom", "popup_button": "GFX_button_123x34",
    # the detail window (national_focus_detail_view)
    "detail_bg": "GFX_tiled_window_thin_border2", "detail_top": "GFX_tech_info_top_win",
    "prereq_bg": "GFX_generic_bg_307x113", "paper_bg": "GFX_tiled_paper_bg2", "effect_header": "GFX_unit_list_header",
    "button": "GFX_button_123x34", "progress_frame": "GFX_production_progressbar_frame2",
}

# Soft glows drawn over dark UI. The game renders in linear colour space, where a half-transparent pixel blends
# much brighter than in HOI4's gamma-space blending (a pixel of alpha a over black shows at about a ** 0.45 of its
# colour instead of a). Their alpha is raised to the power 2.2 so they look as faint as in HOI4.
GAMMA_ALPHA_SPRITES = {"goal_glow"}


def gamma_alpha(img, power=2.2):
    """img with its alpha as alpha ** power (0..1): HOI4's gamma-space blend of a glow, for linear-space UI."""
    import numpy as np
    from PIL import Image
    a = np.array(img.convert("RGBA")).astype(np.float32)
    a[..., 3] = 255.0 * (a[..., 3] / 255.0) ** power
    return Image.fromarray(a.round().clip(0, 255).astype(np.uint8), "RGBA")


# HOI4 texts the game shows outside the engine's localisation (common/hoi4_texts.json5): the focus screens' labels and
# the effect templates the describe mode fills (Hoi4EffectText)
HOI4_TEXT_KEYS = (
    # the in-game (escape) menu (Hoi4GameMenu, interface/ingamemenu.gui)
    "MENU_BAR_LOAD_GAME", "MENU_BAR_SAVE_GAME", "MENU_BAR_GAME_OPTIONS", "MENU_BAR_PLAYTHROUGH_STATS",
    "MENU_BAR_GAME_WIKI", "MENU_BAR_GAME_RESIGN", "MENU_BAR_QUIT", "CLOSE",
    # its Save Game and Load Game windows, Delete file
    "MENU_BAR_LOCALGAMES", "MENU_BAR_CLOUDGAMES", "MENU_BAR_LOAD", "MENU_BAR_SAVE", "MENU_BAR_SAVE_GAME_FILENAME",
    "BACK", "CONFIRMDELETETITLE",
    "EFFECT_UNLOCK_DECISION", "EFFECT_UNLOCK_DECISION_CATEGORY",
    # the top bar's stability and war support tooltips (Hoi4TopBar)
    "STABILITY", "STABILITY_DESC", "STABILITY_EFFECT_HEADER", "STABILITY_EFFECT_TITLE", "STABILITY_POPULARITY_FACTOR",
    "STABILITY_WAR_FACTOR", "STABILITY_RESISTANCE_PENALTY", "STABILITY_WEEKLY_TOTAL_CHANGE", "BASE_CONTRIBUTION",
    "WAR_SUPPORT", "WAR_SUPPORT_DESC", "WAR_SUPPORT_EFFECT_HEADER", "WAR_SUPPORT_EFFECT_TITLE",
    "WAR_SUPPORT_AT_OFFENSIVE_WAR", "WAR_SUPPORT_AT_DEFENSIVE_WAR", "WAR_SUPPORT_TENSION",
    "WAR_SUPPORT_AT_WAR_CURRENTLY_TITLE", "WAR_SUPPORT_WEEKLY_TOTAL_CHANGE",
    "TIMED_IDEA_DATE", "SEPARATION_LINE",
    # the map's province tooltip (Hoi4ProvinceTooltip)
    "PROV_TOOLTIP_LOCATION_HEADER", "PROV_TOOLTIP_LOCATION_STATE", "PROV_TOOLTIP_LOCATION_OWNER",
    "PROV_TOOLTIP_LOCATION_CONTROLLER", "PROVINCE_WEATHER_HEADER", "PROV_TOOLTIP_TEMPERATURE", "PROV_TOOLTIP_LOCAL_TIME",
    "PROVINCE_VP_TOOLTIP", "PROVINCE_CLICK_VIEW", "weather_none", "weather_mud", "weather_rain_light",
    "weather_rain_heavy", "weather_snow", "weather_blizzard", "weather_sandstorm", "weather_ground_snow_medium",
    "weather_ground_snow_high",
    # the law window (Hoi4LawWindow): the slots' names, its subtitle, the tooltip's cost and rules
    "mobilization_laws", "trade_laws", "economy", "industrial_concern", "IDEA_WINDOW_SWITCH", "POLITICS_IDEA_COST", "EFFECT_SET_RULE",
    "POLITICS_IDEA_COST_COMPACT", "POLITICS_IDEA_STAT_TRADE", "POLITICS_IDEA_STAT_ENERGY_CONSUMPTION",
    "POLITICS_IDEA_STAT_CONSUMER_GOODS", "POLITICS_IDEA_STAT_RECRUITABLE",
    # the advisor window (Hoi4AdvisorWindow): its subtitle, the filters' names and actions, the cost to remove
    "HAS_GRAND_DOCTRINE", "HAS_NOT_GRAND_DOCTRINE", "HAS_SUBDOCTRINE", "HAS_NOT_SUBDOCTRINE",
    "POLITICS_REPLACE_IDEA_TILE", "POLITICS_REPLACE_IDEA_ARMY_XP_DESC", "POLITICS_REPLACE_IDEA_NAVY_XP_DESC",
    "POLITICS_REPLACE_IDEA_AIR_XP_DESC",
    "OFFICERS_SELECT_CUSTOM", "SPIRIT_ADD_IDEA", "IDEA_COST_ARMY_XP", "IDEA_COST_NAVY_XP", "IDEA_COST_AIR_XP",
    "academy_spirit", "army_spirit", "division_command_spirit", "naval_academy_spirit", "navy_spirit",
    "naval_command_spirit", "air_force_academy_spirit", "air_force_spirit", "air_force_command_spirit", "FILTER_ACTION_ENABLE", "FILTER_ACTION_DISABLE", "FILTER_ACTION_SOLO",
    "FILTER_ACTION_ENABLE_ALL", "FILTER_ACTION_DISABLE_ALL", "POLITICS_IDEA_REMOVE_COST", "POLITICS_IDEA_NO_REMOVE", "SHORTCUT",
    *(f"ADVISOR_CATEGORY_{i}" for i in range(1, 19)),
    "EFFECT_ADD_COUNTRY_TO_TECH_SHARING_GROUP", "EFFECT_REMOVE_COUNTRY_FROM_TECH_SHARING_GROUP", "EFFECT_START_CIVIL_WAR", "EFFECT_TRANSFER_UNITS", "EFFECT_TRANSFER_NAVY",
    "EFFECT_ADD_EQUIPMENT_PRODUCTION", "EFFECT_CREATE_SHIP",
    "EFFECT_SET_STATE_NAME", "EFFECT_RESET_STATE_NAME", "EFFECT_SET_PROVINCE_NAME", "EFFECT_RESET_PROVINCE_NAME",
    # resource names and the collection resource triggers count over (Hoi4TriggerText)
    "PRODUCTION_MATERIALS_OIL", "PRODUCTION_MATERIALS_ALUMINIUM", "PRODUCTION_MATERIALS_RUBBER",
    "PRODUCTION_MATERIALS_CHROMIUM", "PRODUCTION_MATERIALS_STEEL", "PRODUCTION_MATERIALS_TUNGSTEN",
    "PRODUCTION_MATERIALS_COAL", "COLLECTION_COUNTRY_AND_ALL_SUBJECTS",
    "DECISION_SELECT_HEADER", "DECISION_REMOVE_HEADER", "DECISION_ACTIVE_FOR_AMOUNT_DAYS", "DECISION_WILL_BE_CANCELLED_IF",
    "DECISION_COST_DESC", "DECISION_COST_NOT_ENOUGH", "DECISION_PREREQUISITES_HEADER", "DECISION_WILL_BE_REMOVED_IF",
    "TIMED_DECISION_ABORT_HEADER",
    "TIMED_DECISION_TIMEOUT_EFFECT_HEADER_GOOD", "TIMED_DECISION_TIMEOUT_EFFECT_HEADER_BAD",
    "TIMED_DECISION_TIMEOUT_EFFECT_HEADER_SELECTABLE", "TIMED_DECISION_COMPLETE_EFFECT_HEADER_GOOD",
    "TIMED_DECISION_COMPLETE_EFFECT_HEADER_BAD", "TIMED_DECISION_COMPLETE_EFFECT_HEADER_SELECTABLE",
    "TIMED_DECISION_PREREQUISITES_HEADER_GOOD", "TIMED_DECISION_PREREQUISITES_HEADER_BAD",
    "TIMED_DECISION_PREREQUISITES_HEADER_SELECTABLE",
    "EFFECT_SHOW_IDEA_TOOLTIP_DETAILED", "EFFECT_ADD_IDEA_DETAILED", "EFFECT_ADD_IDEA_NATIONAL_SPIRIT_TOOLTIP_DETAILED",
    "EFFECT_RETIRE_CHARACTER", "EFFECT_ADD_TIMED_IDEA", "FREQUENCY_DAY",
    "EFFECT_ADD_STATE_CLAIM", "EFFECT_REMOVE_STATE_CLAIM", "EFFECT_ADD_STATE_CORE", "EFFECT_REMOVE_STATE_CORE",
    "EFFECT_TRANSFER_STATE", "EFFECT_TRANSFER_STATE_TO", "EFFECT_ADD_CLAIM_BY", "EFFECT_REMOVE_CLAIM_BY",
    "EFFECT_ADD_CORE_OF", "EFFECT_REMOVE_CORE_OF",
    "EFFECT_RECRUIT_CHARACTER", "EFFECT_PROMOTE_CHARACTER", "EFFECT_KILL_COUNTRY_LEADER", "EFFECT_RETIRE_COUNTRY_LEADER",
    "EFFECT_ADD_COUNTRY_LEADER_ROLE", "EFFECT_ADD_COUNTRY_LEADER_ROLE_PROMOTE", "EFFECT_REMOVE_COUNTRY_LEADER_ROLE",
    "EFFECT_ADD_COUNTRY_LEADER_TRAIT", "EFFECT_REMOVE_COUNTRY_LEADER_TRAIT", "EFFECT_ADD_TRAIT", "EFFECT_REMOVE_TRAIT",
    "EFFECT_SWAP_RULER_TRAITS_REPLACE", "EFFECT_ASSIGN_ADVISOR", "EFFECT_DEACTIVATE_ADVISOR", "EFFECT_ADD_ADVISOR_ROLE",
    "EFFECT_ADD_ADVISOR_ROLE_APPOINT", "EFFECT_REMOVE_ADVISOR_ROLE", "EFFECT_SET_LEADER_NATIONALITY", "EFFECT_PROMOTE_LEADER",
    "EFFECT_CREATE_UNIT", "EFFECT_CREATE_UNIT_LOCATION", "EFFECT_CREATE_UNIT_WITH_COUNT", "EFFECT_CREATE_UNIT_LOCATION_WITH_COUNT",
    "EFFECT_DELETE_UNIT_TEMPLATE_AND_UNITS", "EFFECT_DISBAND_UNIT_TEMPLATE_AND_UNITS", "EFFECT_ADD_COMMAND_POWER", "COMMAND_POWER",
    "START_FOCUS", "FOCUS_REWARD", "FOCUS_MESSAGE_UNLOCKED_TITLE", "BUTTON_DETAILS", "BUTTON_OK",
    "RESEARCH_MESSAGE_UNLOCKED_TITLE",  # the research finished popup (research_finished_popup_window)
    "CLICK_TO_ASSIGN", "rank3", "rank4", "ARMY_GROUP_NAME_GENERIC",
    "ARMY_LIST_CLICK_SELECT_DIVISION", "ARMY_LIST_RIGHT_CLICK_PAN", "ARMY_LIST_DOUBLE_CLICK_TEMPLATE",
    "ARMY_LIST_SHIFT_CLICK_RANGE", "ARMY_LIST_CTRL_CLICK_TOGGLE",
    "ASSIGN_LEADER_TITLE", "SHOW_ACTIVE", "UNIT_LEADER_NAME_SORT", "UNIT_LEADER_CAPACITY_SORT", "UNIT_LEADER_SEARCH",
    "UNIT_LEADER_NEW_LEADER_DIVC", "UNASSIGN", "UNIT_LEADER_TRAITS", "UNIT_LEADER_PROMOTE",
    "UNIT_LEADER_PROMOTE_POPUP_TITLE", "UNIT_LEADER_PROMOTE_POPUP_DESC", "UNIT_LEADER_PROMOTE_POPUP_DESC_COST",
    "UNIT_LEADER_PROMOTE_WITH_COST", "UNIT_LEADER_PROMOTE_NEED_CP", "UNIT_LEADER_PROMOTE_BLOCKED",
    "COMMAND_POWER_DESC", "CURRENT_COMMAND_POWER_TOPBAR", "MAX_COMMAND_POWER_TEXT", "COMMAND_POWER_GAIN", "COMMAND_POWER_BASE",
    "ARMY_EXPERIENCE", "NAVY_EXPERIENCE", "AIR_EXPERIENCE", "ARMY_EXPERIENCE_DESC", "NAVY_EXPERIENCE_DESC", "AIR_EXPERIENCE_DESC",
    "CURRENT_EXPERIENCE_TOPBAR", "MAX_EXPERIENCE_TEXT", "EXPERIENCE_DAILY_GAIN_TOPBAR", "MODIFIER_XP_GAIN_ARMY",
    "MODIFIER_XP_GAIN_NAVY", "MODIFIER_XP_GAIN_AIR", "ARMY_EXPERIENCE_GAIN_TRAINING", "ARMY_EXPERIENCE_GAIN_COMBAT",
    "EFFECT_MANPOWER_ADD_COUNTRY", "EFFECT_MANPOWER_ADD_STATE", "EFFECT_ADD_EQUIPMENT_TO_STOCKPILE", "POLITICS_PARTY_NAME_CHANGE",
    "EFFECT_BUILD_RAILWAY", "EFFECT_ADD_RESOURCE", "EFFECT_REMOVE_BUILDING", "TRIGGER_STRENGTH_RATIO_MORE_THAN",
    "RANDOM_LIST_EFFECT", "RANDOM_EFFECT",
    "TRIGGER_STRENGTH_RATIO_LESS_THAN", "state_resource_oil", "state_resource_aluminium", "state_resource_rubber",
    "state_resource_tungsten", "state_resource_steel", "state_resource_chromium", "state_resource_coal",
    "EFFECT_ADD_DOCTRINE_COST_REDUCTION", "land_doctrine", "naval_doctrine", "air_doctrine", "special_forces_doctrine", "EFFECT_ADD_UNIT_LEADER_TRAIT_WITH_DURATION",
    "recently_promoted", "FOCUS_MESSAGE_UNLOCKED_TITLE", "BUTTON_DETAILS", "BUTTON_OK", "FOCUS_STATUS_COST", "FOCUS_STATUS_IN_PROGRESS", "FOCUS_STATUS_COMPLETED",
    "FOCUS_NO_PREREQ", "FOCUS_SINGLE_PREREQ", "FOCUS_SINGLE_PREREQ_HAS", "FOCUS_AND_PREREQ_HEADER", "FOCUS_AND_PREREQ",
    "FOCUS_AND_PREREQ_HAS", "FOCUS_SINGLE_OR_PREREQ_HEADER", "FOCUS_SINGLE_OR_PREREQ", "FOCUS_SINGLE_OR_PREREQ_HAS",
    "FOCUS_MIX_PREREQ_HEADER", "FOCUS_MIX_AND_PREREQ", "FOCUS_MIX_AND_PREREQ_HAS", "FOCUS_MIX_OR_PREREQ_HEADER",
    "FOCUS_MIX_OR_PREREQ_HEADER_HAS", "FOCUS_MIX_OR_PREREQ", "FOCUS_MIX_OR_PREREQ_HAS",
    "NATIONAL_FOCUS_EXCLUSIVE_INFO_DESC", "FOCUS_CANNOT_START", "FOCUS_IN_PROGRESS", "FOCUS_ALREADY_COMPLETE",
    "FOCUS_OTHER_IN_PROGRESS", "FOCUS_CANCEL_BUTTON_DESC", "FOCUS_CANNOT_BE_CANCELLED_MANUALLY",
    "EFFECT_ADD_BUILDING_CONSTRUCTION_INSTANT", "EFFECT_ADD_EXTRA_STATE_SHARED_BUILDING_SLOTS",
    "EFFECT_REMOVE_EXTRA_STATE_SHARED_BUILDING_SLOTS", "EFFECT_ADD_STABILITY", "EFFECT_ADD_WAR_SUPPORT",
    "POLITICS_ADD_POLITICAL_POWER", "EFFECT_TECH_BONUS_USES", "EFFECT_ADD_TECH_BONUS_AHEAD_ONLY",
    "EFFECT_ADD_TECH_BONUS_BONUS_ONLY", "EFFECT_ADD_TECH_BONUS", "EFFECT_ADD_RESEARCH_SLOT", "EFFECT_ADD_THREAT",
    "EFFECT_ADD_IDEA", "EFFECT_REMOVE_IDEA", "EFFECT_SWAP_IDEAS_REPLACE", "EFFECT_SET_POLITICS",
    "EFFECT_SET_POLITICS_RULING_PARTY", "EFFECT_COUNTRY_EVENT",
    # diplomacy effects (Hoi4EffectText, Docs/diplomacy.md)
    "EFFECT_DECLARE_WAR", "EFFECT_CREATE_WARGOAL", "EFFECT_REMOVE_WARGOAL", "EFFECT_ADD_TO_WAR", "EFFECT_WHITE_PEACE_WITH",
    "EFFECT_CREATE_FACTION", "EFFECT_DISMANTLE_FACTION", "EFFECT_ADD_TO_FACTION", "EFFECT_ADD_TO_FACTION_NAME",
    "EFFECT_REMOVE_FROM_FACTION", "EFFECT_REMOVE_FROM_FACTION_NAME", "EFFECT_SET_FACTION_LEADER", "EFFECT_SET_FACTION_NAME",
    "EFFECT_MAKE_PUPPET", "EFFECT_SET_AUTONOMY", "EFFECT_END_PUPPET", "EFFECT_ANNEX_COUNTRY", "EFFECT_GIVE_GUARANTEE",
    "EFFECT_GIVE_MILITARY_ACCESS", "EFFECT_ADD_OPINION", "EFFECT_REVERSE_ADD_OPINION", "EFFECT_REMOVE_OPINION",
    "EFFECT_SET_COSMETIC_TAG",
    "DECISIONVIEW_TITLE", "DECISIONSVIEW_EVENT_HEADER", "POPUP_MINOR_EVENTS", "POPUP_EVENTS", "POPUP_NEWS",
    # the Officer Corps screen (Hoi4OfficerCorpsPanel)
    "OFFICER_CORPS_LABEL", "OFFICER_CORP_ARMY_DOCTRINE", "OFFICER_CORP_NAVY_DOCTRINE", "OFFICER_CORP_AIR_DOCTRINE",
    "OFFICER_CORP_SPECIAL_FORCES_DOCTRINE", "COMMANDER_ROSTER_ARMY_BUTTON", "COMMANDER_ROSTER_NAVY_BUTTON",
    "COMMANDER_ROSTER_DIVISION_BUTTON", "COMMANDER_ROSTER_ARMY_TOOLTIP", "COMMANDER_ROSTER_ARMY_TOOLTIP_DELAYED",
    "COMMANDER_ROSTER_NAVY_TOOLTIP", "COMMANDER_ROSTER_NAVY_TOOLTIP_DELAYED", "COMMANDER_ROSTER_DIVISION_TOOLTIP",
    "COMMANDER_ROSTER_DIVISION_TOOLTIP_DELAYED", "OFFICER_CORP_PREFERRED_TACTICS_SELECTION",
    "OFFICER_CORP_NO_PREFERRED_TACTIC", "GRAND_DOCTRINE_TITLE", "OPEN_DOCTRINE_VIEW_PROMPT", "SELECT_GRAND_DOCTRINE_PROMPT",
    "DOCTRINE_TRACK_INACTIVE", "DOCTRINE_TRACK_NUM_REWARDS", "DOCTRINE_TRACK_COMPLETED",
    # the doctrine view (Hoi4DoctrinePanel)
    "NO_GRAND_DOCTRINE_ASSIGNED", "NO_GRAND_DOCTRINE_PROMPT", "GRAND_DOCTRINE_BENEFIT_DESCRIPTION",
    "GRAND_DOCTRINE_SELECTION_TITLE", "SUB_DOCTRINE_SELECTION_TITLE", "GRAND_DOCTRINE_DESCRIPTION",
    "SUBDOCTRINE_DESCRIPTION", "SUBDOCTRINE_BENEFIT_DESCRIPTION", "UNLOCK_DOCTRINE_TEXT", "SELECT_SUB_DOCTRINE_PROMPT",
    "ASSIGN_DOCTRINE_PROMPT", "CANNOT_ASSIGN_DOCTRINE", "SWITCH_GRAND_DOCTRINE_MASTERY_RESET",
    # its tooltips (Hoi4DoctrineText)
    "DOCTRINE_UNLOCK_REWARD_TITLE", "DOCTRINE_UNLOCK_DOCTRINE_TITLE", "DOCTRINE_REWARD_ACTIVE", "DOCTRINE_ENABLE_TACTIC",
    "DOCTRINE_MILESTONE_TITLE", "MILESTONE_UNLOCK_EXPLANATION", "DOCTRINE_ARMY_XP_INSUFFICIENT",
    "DOCTRINE_AIR_XP_INSUFFICIENT", "DOCTRINE_NAVY_XP_INSUFFICIENT", "ADVISOR_DOCTRINE_FAVOR",
    "ADVISOR_MASTERY_GAIN_ACTIVE", "ADVISOR_MASTERY_GAIN_POTENTIAL", "DOCTRINE_CURRENT_MASTERY",
    "DOCTRINE_CURRENT_BANKED_MASTERY", "DOCTRINE_MONTHLY_MASTERY_GAIN", "DOCTRINE_MONTHLY_MASTERY_BANK",
    "MASTERY_BANK_EXPLANATION_FULL", "MASTERY_BANK_EXPLANATION_EMPTY", "DOCTRINE_REWARD_ACTIVE_PREVIEW",
    "MASTERY_GAIN_CONDITION_HEADER", "MASTERY_GAIN_EXPLANATION", "SUBDOCTRINE_COST_REDUCTION",
    "DOCTRINE_COST_REDUCTION_DUE_TO", "DOCTRINE_TEMPORARY_COST_REDUCTION", "DOCTRINE_REWARD_MASTERY_REQUIREMENT",
    "REWARD_SUMMARY_HEADER", "REWARD_SUMMARY_HIDDEN", "MILESTONE_SUMMARY_HEADER", "MILESTONE_SUMMARY_HIDDEN",
    "DOCTRINE_DETAILS_BUTTON_ENABLE", "DOCTRINE_DETAILS_BUTTON_DISABLE", "DOCTRINE_DETAILS_BUTTON_PROMPT",
    "MODIFIER_BASE_VALUE", "MODIFIER_BASE_VALUE_PERCENTAGE", "MOD_HOUR",
)


# the localisation keys scripts show as tooltips: custom_effect_tooltip / custom_trigger_tooltip, localization_key, and
# a block's own tooltip (a variable change's, custom_override_tooltip's, an iterator's)
TOOLTIP_KEY_RE = re.compile(r"(?:custom_effect_tooltip|custom_trigger_tooltip|localization_key|\btooltip)\s*=\s*\"?([A-Za-z0-9_.]+)")
# set_party_name = { ideology = communism long_name = GER_x_long name = GER_x }: the party's names, shown in play
PARTY_NAME_RE = re.compile(r"set_party_name\s*=\s*\{([^}]*)\}")
PARTY_NAME_KEY_RE = re.compile(r"\b(?:long_)?name\s*=\s*\"?([A-Za-z0-9_.]+)")


def tooltip_keys_in(text):
    """The text keys a script shows: tooltips, custom tooltips, and the party names set_party_name gives."""
    keys = TOOLTIP_KEY_RE.findall(text)
    for block in PARTY_NAME_RE.findall(text):
        keys += PARTY_NAME_KEY_RE.findall(block)
    return keys


def load_scripted_loc(hoi4: Path):
    """common/scripted_localisation: {name: [(trigger block or None, localization key)]} of every defined_text."""
    out = {}
    for f in sorted((hoi4 / "common" / "scripted_localisation").glob("*.txt")):
        for k, _, v in parse_pdx(read_text(f)):
            if k != "defined_text" or not isinstance(v, list) or not get(v, "name"):
                continue
            texts = []
            for tk, _, t in v:
                if tk == "text" and isinstance(t, list) and get(t, "localization_key"):
                    texts.append((get(t, "trigger"), get(t, "localization_key")))
            out[get(v, "name")] = texts
    return out


def _decidable(trigger):
    """Whether _holds_for can settle the trigger alone: only has_government, has_dlc and and/or/not of them."""
    if trigger is None:
        return True
    for k, _, v in trigger if isinstance(trigger, list) else []:
        key = k.lower() if isinstance(k, str) else ""
        if key in ("has_government", "has_dlc"):
            continue
        if key in ("not", "or", "and") and isinstance(v, list) and _decidable(v):
            continue
        return False
    return True


def _holds_for(trigger, ideology):
    """A scripted localisation trigger for a country of `ideology`: has_government and has_dlc are known; any other
    trigger counts as not holding (the text that has no trigger, or the last, is then used)."""
    import hoi4_dlc
    if trigger is None:
        return True

    def ev(items, any_of=False):
        results = []
        for k, _, v in items if isinstance(items, list) else []:
            key = k.lower() if isinstance(k, str) else ""
            if key == "has_government":
                results.append(v == ideology)
            elif key == "has_dlc":
                results.append(hoi4_dlc.owned(v))
            elif key == "not" and isinstance(v, list):
                results.append(not ev(v, any_of=True))
            elif key == "or" and isinstance(v, list):
                results.append(ev(v, any_of=True))
            elif key == "and" and isinstance(v, list):
                results.append(ev(v))
            else:
                results.append(False)
        return any(results) if any_of else bool(results) and all(results)
    return ev(trigger)


def resolve_loc(text, loc, scripted, ideology, depth=0):
    """A localisation text with its $KEY$ references and [GetX] / [Root.GetX] scripted texts filled in, for a
    country of `ideology`: of a defined_text, the first text whose trigger holds (_holds_for), else the last.
    A named country's [TAG.GetName], GetNameDef, GetNameDefCap, GetNonIdeologyName, GetAdjective and a state's
    [123.GetName] are filled from the localisation (TAG, TAG_DEF, TAG_ADJ, STATE_123). The focus tree's own
    country ([ROOT.GetName], Root., THIS.) becomes a token the game fills: {ROOT_NAME} (its name under its ideology),
    {ROOT_PLAIN} (GetNonIdeologyName), {ROOT_DEF}, {ROOT_ADJ}; an event's sender (FROM.) the same as {FROM_NAME}...
    A defined_text whose triggers ask about more than the country's ideology and DLC (_decidable), and other
    bracketed code (leaders, capitals, variables), is left for the game (Hoi4Loc, scripted_loc.lua)."""
    if depth > 4 or not text:
        return text

    def dollar(m):
        k = m.group(1)
        return resolve_loc(loc[k], loc, scripted, ideology, depth + 1) if k in loc else m.group(0)

    def bracket(m):
        texts = scripted.get(m.group(1))
        if not texts or not all(_decidable(t) for t, _ in texts):
            return m.group(0)       # asks about the game (flags, other countries): Hoi4Loc runs it (scripted_loc.lua)
        key = next((k for t, k in texts if _holds_for(t, ideology)), texts[-1][1])
        return resolve_loc(loc.get(key, key), loc, scripted, ideology, depth + 1)
    root_tokens = {"GetName": "{ROOT_NAME}", "GetNonIdeologyName": "{ROOT_PLAIN}", "GetNameDef": "{ROOT_DEF}",
                   "GetNameDefCap": "{ROOT_DEF}", "GetAdjective": "{ROOT_ADJ}"}

    def scope(m):
        who, what = m.group(1), m.group(2)
        if who.upper() in ("ROOT", "THIS"):
            return root_tokens.get(what, m.group(0))
        if who.upper() == "FROM":
            t = root_tokens.get(what)
            return t.replace("ROOT", "FROM") if t else m.group(0)
        if who.isdigit():
            return loc.get(f"STATE_{who}", m.group(0)) if what == "GetName" else m.group(0)
        if not re.fullmatch(r"[A-Z][A-Z0-9]{2}", who):
            return m.group(0)
        value = {"GetName": loc.get(who), "GetNonIdeologyName": loc.get(who),
                 "GetNameDef": loc.get(f"{who}_DEF") or loc.get(who), "GetAdjective": loc.get(f"{who}_ADJ")}.get(what)
        if what == "GetNameDefCap":
            d = loc.get(f"{who}_DEF") or loc.get(who)
            value = d[:1].upper() + d[1:] if d else None
        return value if value else m.group(0)
    text = re.sub(r"\$([A-Za-z0-9_.]+)\$", dollar, text)
    text = re.sub(r"\[(?:Root\.|ROOT\.)?(Get[A-Za-z0-9_]+)\]", bracket, text)
    return re.sub(r"\[([A-Za-z0-9]+)\.(Get[A-Za-z]+)\]", scope, text)


def convert_focus_gfx(hoi4: Path, out: Path, loc):
    """The national focus screen (Hoi4FocusPanel), under gfx/interface/focus/: the window's sprites (FOCUS_SPRITES),
    filter_<FILTER>.png (a search filter's icon, GFX_<FILTER>) and goals/<GFX_goal_...>.png, the icon of every focus.
    common/hoi4_focus_view.json5: "names", each focus's name (its `text` key's localisation, else its id's) by id,
    with scripted localisation resolved (resolve_loc): a string, or {ideology: name} when it differs by ideology;
    "descs", each focus's description (<id>_desc) the same way;
    "filters", every search filter with its priority (search_filter_prios: higher first on the screen, 0 when
    unlisted) and name; "icons", for a focus whose icon is chosen by triggers (icon = { GFX_a = { trigger }
    GFX_b = yes }, or blocks of trigger and value), the one shown: the unconditional one, else the last. The tree's
    layout comes from the focus Lua (Hoi4Focus).
    common/hoi4_texts.json5: HOI4_TEXT_KEYS, the technology categories' names, building names and every tooltip key
    the focus scripts show (custom_effect_tooltip, localization_key), kept with HOI4's colour codes (§Y...§!) and
    $FIELD|format$ fields, scripted localisation resolved like the names.
    Prototypes: Tools/prototypes/focus/render_focus.py, render_focus_detail.py"""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "focus"
    (dst / "goals").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in FOCUS_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  focus: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))

    names, descs, icons, prios, filters, chosen = {}, {}, set(), {}, set(), {}
    tooltip_keys = set()
    scripted = load_scripted_loc(hoi4)

    def resolved(raw):
        """A text with its scripted localisation resolved: a string, or {ideology: text} when it differs."""
        if "[" in raw or "$" in raw:
            per = {i: resolve_loc(raw, loc, scripted, i) for i in IDEOLOGIES}
            return per[IDEOLOGIES[0]] if len(set(per.values())) == 1 else per
        return raw
    for f in sorted((hoi4 / "common" / "decisions").glob("*.txt")):
        tooltip_keys.update(tooltip_keys_in(read_text(f)))
    for f in sorted((hoi4 / "events").glob("*.txt")):
        tooltip_keys.update(tooltip_keys_in(read_text(f)))
    # what the scripts call or the hooks run shows its tooltips too (ger_stop_rearmament's "After MEFO Bills...")
    for folder in ("scripted_effects", "scripted_triggers", "on_actions"):
        for f in sorted((hoi4 / "common" / folder).glob("*.txt")):
            tooltip_keys.update(tooltip_keys_in(read_text(f)))
    for f in sorted((hoi4 / "common" / "national_focus").glob("*.txt")):
        text = read_text(f)
        root = parse_pdx(text)
        tooltip_keys.update(tooltip_keys_in(text))

        def focuses(items):
            for k, _, v in items:
                if k in ("focus", "shared_focus", "joint_focus") and isinstance(v, list):
                    yield v
                elif k == "focus_tree" and isinstance(v, list):
                    yield from focuses(v)
        for k, _, v in root:
            if k == "search_filter_prios" and isinstance(v, list):
                for name, _, prio in v:
                    try:
                        prios[name] = max(prios.get(name, 0.0), float(prio))
                    except (TypeError, ValueError):
                        pass
        for b in focuses(root):
            fid = get(b, "id")
            if not fid:
                continue
            key = get(b, "text") or fid
            names[fid] = resolved(loc.get(key) or loc.get(fid) or fid)
            desc = loc.get(f"{key}_desc") or loc.get(f"{fid}_desc")
            if desc:
                descs[fid] = resolved(desc)
            icon = get(b, "icon")
            if isinstance(icon, str):
                icons.add(icon)
            options = []  # (gfx, unconditional) of every icon of the focus, in order
            for k, _, v in b:
                if k != "icon" or not isinstance(v, list):
                    continue
                if get(v, "value"):  # icon = { trigger = { ... } value = GFX }
                    options.append((get(v, "value"), get(v, "trigger") is None))
                else:                # icon = { GFX_a = { trigger } GFX_b = yes }
                    options += [(ik, iv == "yes") for ik, _, iv in v if isinstance(ik, str) and ik.startswith("GFX")]
            if options:
                icons.update(o for o, _ in options)
                chosen[fid] = next((o for o, plain in options if plain), options[-1][0])
            filters.update(values(get(b, "search_filters", []) or []))
    written = 0
    for icon in sorted(icons):
        target = dst / "goals" / f"{icon}.png"
        if target.exists():
            written += 1
            continue
        frames = gui.sprite_frames(hoi4, sprites, icon)
        if frames:
            frames[0].save(target)
            written += 1
    shown = {}
    for flt in sorted(filters | set(prios)):
        frames = gui.sprite_frames(hoi4, sprites, "GFX_" + flt)
        if not frames:
            continue
        frames[0].save(dst / f"filter_{flt}.png")
        shown[flt] = {"priority": prios.get(flt, 0.0), "name": loc.get(flt, flt)}
    (out / "common" / "hoi4_focus_view.json5").write_text(
        "// Generated by hoi4_convert.py from common/national_focus and the localisation\n"
        + json.dumps({"names": dict(sorted(names.items())), "descs": dict(sorted(descs.items())), "filters": shown,
                      "icons": dict(sorted(chosen.items()))}, indent=1, ensure_ascii=False) + "\n",
        encoding="utf-8")
    # the progress bar of the detail window (a progressbartype: its fill texture)
    bar = gui.load_image(hoi4, "gfx/interface/prod_progress_bar3.dds")
    if bar is not None:
        bar.save(dst / "progress_bar.png")

    texts = {k: loc[k] for k in HOI4_TEXT_KEYS if k in loc}
    # the trigger texts (Hoi4TriggerText words a shown trigger with them: TRIGGER_HAS_COMPLETED_FOCUS...)
    texts.update({k: v for k, v in loc.items() if k.startswith("TRIGGER_")})
    # strategic regions' names (STRATEGICREGION_<id>): the navy's sea regions (Hoi4Navy)
    texts.update({k: v for k, v in loc.items() if k.startswith("STRATEGICREGION_")})
    for k in ("STABILITY_TRIGGER", "WAR_SUPPORT_TRIGGER", "EQUALS", "LESS_THAN", "GREATER_THAN", "WORLD_TENSION_NAME"):
        if k in loc:
            texts[k] = loc[k]
    # what triggers name: dynamic modifiers, opinion modifiers (has_opinion_modifier's $OPINION$) and flags, shown
    # by their text where they have one
    for folder in ("dynamic_modifiers", "opinion_modifiers"):
        for f in sorted((hoi4 / "common" / folder).glob("*.txt")):
            root = parse_pdx(read_text(f))
            if folder == "opinion_modifiers":
                root = get(root, "opinion_modifiers", []) or []
            tooltip_keys.update(n for n, _, b in root if isinstance(n, str) and isinstance(b, list))
    # characters too: an advisor's available trigger (GER_reinstated_nazi_leadership "Reinstated Nazi Leadership")
    for folder in ("common/national_focus", "common/decisions", "events", "common/scripted_triggers", "common/characters"):
        for f in sorted((hoi4 / folder).glob("*.txt")):
            tooltip_keys.update(re.findall(r"has_(?:country|state|global)_flag\s*=\s*\{?\s*(?:flag\s*=\s*)?([A-Za-z0-9_.]+)",
                                           read_text(f)))
    for tags in (hoi4 / "common" / "technology_tags").glob("*.txt"):
        for k, _, v in parse_pdx(read_text(tags)):
            if k == "technology_categories" and isinstance(v, list):
                texts.update({c: loc[c] for c in values(v) if c in loc})
    for b in ("industrial_complex", "arms_factory", "dockyard", "infrastructure", "air_base", "naval_base",
              "anti_air_building", "radar_station", "synthetic_refinery", "fuel_silo", "rocket_site", "nuclear_reactor",
              "bunker", "coastal_bunker", "supply_node", "rail_way", "land_facility", "air_facility", "naval_facility",
              "nuclear_facility", "mega_gun_emplacement", "stronghold_network", "landmark"):
        if b in loc:
            texts[b] = loc[b]
    tooltips = {k: resolved(loc[k]) for k in sorted(tooltip_keys) if k in loc}
    (out / "common" / "hoi4_texts.json5").write_text(
        "// Generated by hoi4_convert.py from the localisation: HOI4 texts the game shows (colour codes kept)\n"
        + json.dumps({"texts": texts, "tooltips": tooltips}, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Focus screen: {len(names)} focus names, {len(descs)} descriptions, {written}/{len(icons)} icons, "
          f"{len(shown)} filters, {len(texts)} texts, {len(tooltips)} tooltips")


def convert_techtree_gfx(hoi4: Path, out: Path, loc):
    """The tech tree screen (interface/countrytechtreeview.gui) for Hoi4TechTreePanel, under gfx/interface/techtree/:
    techtree.json5 with, per folder we research in (hoi4_technologies.json5), its tab, its content size, backgrounds,
    labels (years, subtitles; positions in the folder's content) and gridboxes (root tech, position, slot size, format:
    LEFT puts a tech's y across and its x down, the others x across and y down), and per folder the small and large
    item templates (size, offset, icon and name places); the sprites: tabs (frame 1 open), item backgrounds per folder,
    size and state (the folder's own, else the generic; the researching one a 9-frame strip), the link line pieces
    (4 frames: researched, available, unavailable, researching... see the prototype), and every tech's picture
    (icons/<tech>.png, country versions icons/<TAG>_<tech>.png).
    Prototype: Tools/prototypes/research/render_techtree.py"""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "techtree"
    (dst / "icons").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    techdoc = json.loads((out / "common" / "hoi4_technologies.json5").read_text(encoding="utf-8").split("\n", 1)[1])
    techs, folders = techdoc["technologies"], techdoc["folders"]

    def save(spr, name):
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            return None
        names = []
        for i, fr in enumerate(frames):
            fn = f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"
            fr.save(dst / fn)
            names.append(fn)
        return {"image": names[0], "frames": names, "w": frames[0].width, "h": frames[0].height,
                "border": list(sprites[spr]["border"]) if sprites[spr].get("border") else None}

    root = gui.load_gui(hoi4, "countrytechtreeview.gui")
    types = {gui.kv(v, "name"): v for k, _, v in gui.kv(root, "guiTypes") or [] if isinstance(v, list)}
    win = types["countrytechtreeview"]
    doc = {"window": {k: save(s, k) for k, s in TECHTREE_SPRITES.items()}, "folders": {}, "items": {}}
    tabs = next(v for k, _, v in win if isinstance(v, list) and gui.kv(v, "name") == "folder_tabs")
    tab_pos = {}
    for k, _, b in tabs:
        if isinstance(b, list) and k == "buttonType":
            pos = gui.kv(b, "position")
            tab_pos[gui.kv(b, "name")] = (float(gui.kv(pos, "x") or 0), float(gui.kv(pos, "y") or 0),
                                          gui.kv(b, "quadTextureSprite") or gui.kv(b, "spriteType"))

    for k, _, f in win:
        name = gui.kv(f, "name") if isinstance(f, list) else None
        if k != "containerWindowType" or name not in folders:
            continue
        margin = gui.kv(f, "margin") or []
        folder = {"margin": {s: float(gui.kv(margin, s) or 0) for s in ("top", "left", "bottom", "right")},
                  "images": [], "labels": [], "grids": [], "width": 0, "height": 0}
        tx, ty, tspr = tab_pos.get(f"{name}_tab", (0, 0, None))
        folder["tab"] = {"x": tx, "y": ty, **(save(tspr, f"tab_{name}") or {})} if tspr else None
        # the content container (techtree_stripes, size_filler) is its size or the visible folder, whichever is
        # larger (min = 100%%); what it holds may anchor to its centre or right edge (artillery_subtitles center_up,
        # artillery_year_right upper_right). Laid out at two widths, ax is how far an element moves per pixel of
        # extra width (0 left, 0.5 centre, 1 right): x on screen = x + ax * (content width - width).
        def stretchable(block):
            sz = gui.kv(block, "size") if isinstance(block, list) else None
            return isinstance(sz, list) and gui.kv(sz, "min") is not None

        def laid_out(extra):
            fb = copy.deepcopy(f)
            for k, _, v in fb:
                if k == "containerWindowType" and stretchable(v):
                    sz = gui.kv(v, "size")
                    for j, (kk, op, vv) in enumerate(sz):
                        if kk == "width":
                            sz[j] = (kk, op, str(gui.num(vv) + extra))
            out = []
            gui.layout(fb, (0, 0, 1920, 1080), out)
            return out
        laid, wide = laid_out(0), laid_out(1000)
        for (kind, el, x, y, block), (_, _, x2, _, _) in zip(laid, wide):
            kind = kind.lower()
            ax = round((x2 - x) / 1000, 3)
            if kind == "containerwindowtype" and stretchable(block) and not folder["width"]:
                sz = gui.kv(block, "size") or []
                folder["width"] = gui.num(gui.kv(sz, "width"))
                folder["height"] = gui.num(gui.kv(sz, "height"))
            elif kind == "icontype":
                spr = gui.kv(block, "spriteType")
                if spr and not str(el).startswith("highlight") and str(gui.kv(block, "hide") or "no") != "yes":
                    img = save(spr, f"bg_{name}_{el}")
                    if img:
                        folder["images"].append({"x": x, "y": y, "ax": ax, **img})
            elif kind == "instanttextboxtype":
                text = gui.kv(block, "text") or ""
                folder["labels"].append({"x": x, "y": y, "ax": ax, "text": loc_refs(loc.get(text, text), loc),
                                         "w": float(gui.kv(block, "maxWidth") or 0),
                                         "h": float(gui.kv(block, "maxHeight") or 0),
                                         "font": gui.kv(block, "font") or "",
                                         "header": "36header" in (gui.kv(block, "font") or "")})
            elif kind == "gridboxtype":
                ss = gui.kv(block, "slotsize") or []
                # the gridbox's own width in pixels (None when it is a share, "80%"): an UP gridbox centres column 0
                gsz = gui.kv(block, "size") or []
                gw = str(gui.kv(gsz, "width") or "")
                folder["grids"].append({"root": str(el)[:-5] if str(el).endswith("_tree") else el, "x": x, "y": y,
                                        "gw": float(gw) if re.fullmatch(r"\d+(\.\d+)?", gw) else None,
                                        "w": float(gui.kv(ss, "width") or 70), "h": float(gui.kv(ss, "height") or 70),
                                        "format": (gui.kv(block, "format") or "UPPER_LEFT").strip('"').upper()})
        doc["folders"][name] = folder

        # item templates: the large card (techtree_<folder>_item) and the small icon (techtree_<folder>_small_item)
        items = {}
        for size, tname in (("large", f"techtree_{name}_item"), ("small", f"techtree_{name}_small_item")):
            t = types.get(tname)
            if t is None:
                continue
            pos, sz = gui.kv(t, "position") or [], gui.kv(t, "size") or []
            item = {"x": float(gui.kv(pos, "x") or 0), "y": float(gui.kv(pos, "y") or 0),
                    "w": float(gui.kv(sz, "width") or 0), "h": float(gui.kv(sz, "height") or 0), "bg": {}}
            for kk, _, e in t:
                if not isinstance(e, list):
                    continue
                en, ep = gui.kv(e, "name"), gui.kv(e, "position") or []
                if kk == "iconType" and en == "Icon":
                    item["icon"] = {"x": float(gui.kv(ep, "x") or 0), "y": float(gui.kv(ep, "y") or 0),
                                    "center": str(gui.kv(e, "centerposition") or "no") == "yes"}
                elif kk.lower() == "instanttextboxtype" and en == "Name":
                    item["name"] = {"x": float(gui.kv(ep, "x") or 0), "y": float(gui.kv(ep, "y") or 0),
                                    "w": float(gui.kv(e, "maxWidth") or 0), "h": float(gui.kv(e, "maxHeight") or 0)}
            prefix = "small_" if size == "small" else ""
            for state in TECHTREE_STATES:
                for spr in (f"GFX_technology_{name}_{prefix}{state}_item_bg", f"GFX_technology_{prefix}{state}_item_bg",
                            f"GFX_technology_{state}_item_bg"):
                    if spr in sprites:
                        img = save(spr, f"item_{name}_{size}_{state}")
                        if img:
                            item["bg"][state] = img
                            break
            items[size] = item
        doc["items"][name] = items

    doc["lines"] = {k: save(s, k) for k, s in TECHTREE_LINE_SPRITES.items()}
    for shape in TECHTREE_LINE_CENTRES:
        img = gui.load_image(hoi4, f"gfx/interface/techtree/techline_center_{shape}_researched.dds")
        if img is None:
            print(f"  techtree: no centre piece {shape}")
            continue
        fw = img.width // 4
        names = []
        for i in range(4):
            fn = f"line_center_{shape}_{i}.png"
            img.crop((i * fw, 0, (i + 1) * fw, img.height)).save(dst / fn)
            names.append(fn)
        doc["lines"][f"line_center_{shape}"] = {"image": names[0], "frames": names, "w": fw, "h": img.height, "border": None}
    n_country = 0
    for tech in techs:
        frames = gui.sprite_frames(hoi4, sprites, f"GFX_{tech}_medium")
        if frames:
            frames[0].save(dst / "icons" / f"{tech}.png")
    for spr in sprites:
        m = re.fullmatch(r"GFX_([A-Z]{3})_(\w+)_medium", spr)
        if m and m.group(2) in techs:
            frames = gui.sprite_frames(hoi4, sprites, spr)
            if frames:
                frames[0].save(dst / "icons" / f"{m.group(1)}_{m.group(2)}.png")
                n_country += 1
    (dst / "techtree.json5").write_text("// Generated from HOI4 interface/countrytechtreeview.gui by hoi4_convert.py\n"
                                        + json.dumps(doc, indent=1) + "\n", encoding="utf-8")
    print(f"Tech tree: {len(doc['folders'])} folders, {len(techs)} tech pictures, {n_country} country versions")


# State view (interface/countrystateview.gui) sprites: name -> GFX sprite
STATEVIEW_SPRITES = {
    "bg": "GFX_ww_stateview_bg", "slot_bg": "GFX_build_slot_bg", "no_building": "GFX_no_building",
    "status_overlay": "GFX_building_status_overlay", "entry_bg": "GFX_ww_building_standing_entry_stateview",
    "text_bg": "GFX_generic_text_bg_48", "population": "GFX_population_icon",
    "vp_bg": "GFX_victorypoint_stateview_bg", "close": "GFX_closebutton_small",
    "buildings": "GFX_buildings_strip", "resources": "GFX_resources_strip",
    "flag_frame": "GFX_diplo_countrylist_flag_frame", "flag_frame_thin": "GFX_small_flag_frame_thin",
}


def write_province_centres(out: Path, land_ids):
    """map/hoi4_province_centres.csv: every land province's centre (mean pixel, map px, y down, rounded), for the
    GAME's movement times (km between centres x MAP_SCALE_PIXEL_TO_KM)."""
    flat = land_ids.ravel()
    n = int(flat.max()) + 1
    ys, xs = np.divmod(np.arange(flat.size, dtype=np.int64), land_ids.shape[1])
    cnt = np.bincount(flat, minlength=n)
    sx = np.bincount(flat, xs, minlength=n)
    sy = np.bincount(flat, ys, minlength=n)
    rows = ["id;x;y"]
    for pid in range(1, n):
        if cnt[pid]:
            rows.append(f"{pid};{int(round(sx[pid] / cnt[pid]))};{int(round(sy[pid] / cnt[pid]))}")
    (out / "map" / "hoi4_province_centres.csv").write_text("\n".join(rows) + "\n", encoding="utf-8")
    print(f"Province centres: {len(rows) - 1}")


def write_impassable_borders(out: Path, land_ids, impassable):
    """map/hoi4_impassable_borders.csv: for every impassable province (in an impassable state), the length of its
    border (pixel edges) with each land neighbour, passable or impassable (an impassable neighbour counts for whoever
    controls it; the GAME skips neighbours in the same state). HOI4 gives impassable land to whoever controls most
    of its border (the GAME's Hoi4ImpassableControl)."""
    imp = np.zeros(int(land_ids.max()) + 1, dtype=bool)
    for pid in impassable:
        if pid < len(imp):
            imp[pid] = True
    lengths = {}
    for a, b in ((land_ids[:, :-1], land_ids[:, 1:]), (land_ids[:-1, :], land_ids[1:, :])):
        m = (a != b) & (a > 0) & (b > 0) & (imp[a] | imp[b])
        x, y = a[m].astype(np.int64), b[m].astype(np.int64)
        # each impassable side gets the edge (both, when both are impassable)
        i = np.concatenate([x[imp[x]], y[imp[y]]])
        n = np.concatenate([y[imp[x]], x[imp[y]]])
        pairs, counts = np.unique(i << 16 | n, return_counts=True)
        for pr, c in zip(pairs.tolist(), counts.tolist()):
            lengths[pr] = lengths.get(pr, 0) + c
    rows = ["impassable;neighbour;length"]
    for pr in sorted(lengths):
        rows.append(f"{pr >> 16};{pr & 0xFFFF};{lengths[pr]}")
    (out / "map" / "hoi4_impassable_borders.csv").write_text("\n".join(rows) + "\n", encoding="utf-8")
    print(f"Impassable borders: {len(rows) - 1} edges around {len({pr >> 16 for pr in lengths})} provinces")


def convert_adjacencies(hmap: Path, out: Path, provinces):
    """HOI4 map/adjacencies.csv -> Archon map/adjacencies.csv (the engine's adjacency overrides,
    From;To;Type;Through;Comment): the land crossings over water ("sea" between two land provinces, through the
    sea province, e.g. the Danish straits), the impassable borders, and the canals: "sea" between two sea provinces
    through a land one (Suez, Kiel, Panama), written as type "canal" (ships sail through; who may is not ruled yet).
    The other sea-to-sea rows (Gibraltar, the Danish belts, the Bosphorus...: no type) are passage rules on seas that
    already touch, left out."""
    land = {pid for pid, _, _, _, ptype, _ in provinces if ptype == "land"}
    water = {pid for pid, _, _, _, ptype, _ in provinces if ptype in ("sea", "lake")}
    rows = ["From;To;Type;Through;Comment"]
    kept = {"sea": 0, "impassable": 0, "canal": 0}
    for line in read_text(hmap / "adjacencies.csv").splitlines()[1:]:
        f = line.split(";")
        if len(f) < 4:
            continue
        try:
            a, b, through = int(f[0]), int(f[1]), int(f[3])
        except ValueError:
            continue
        kind = f[2].strip()
        if kind == "sea" and a in water and b in water and through in land:
            kind = "canal"
        elif kind not in kept or a not in land or b not in land:
            continue
        comment = f[9].strip() if len(f) > 9 else ""
        rows.append(f"{a};{b};{kind};{through if through > 0 else -1};{comment}")
        kept[kind] += 1
    (out / "map" / "adjacencies.csv").write_text("\n".join(rows) + "\n", encoding="utf-8")
    print(f"Adjacencies: {kept['sea']} crossings, {kept['impassable']} impassable borders, {kept['canal']} canals")


def convert_state_view(hoi4: Path, out: Path, state_centers=None, tag_ideology=None):
    """HOI4 state view data and sprites for the GAME state panel (Hoi4StatePanel.cs):
    map/hoi4_state_data.json5 (building definitions, state categories, per-state owner, cores,
    manpower, resources, victory points, buildings at the 1936 start, demilitarized zones) and gfx/interface/stateview/.
    Each state also gets its HOI4 state value at the start (`value`: 10 + 1 per 100,000 people + base resources
    + 4 per building slot of its category + the `value` of its state buildings; provincial ones don't count, checked
    against a live peace conference) and its centre on the map (`center`, map px) for the peace conference."""
    import hoi4_gui as gui
    dst = out / "gfx" / "interface" / "stateview"
    (dst / "terrain").mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    for name, spr in STATEVIEW_SPRITES.items():
        frames = gui.sprite_frames(hoi4, sprites, spr)
        if not frames:
            print(f"  state view: no sprite {spr}")
            continue
        for i, fr in enumerate(frames):
            fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))
    tdir = hoi4 / "gfx" / "interface" / "terrains"
    for f in sorted(tdir.glob("terrain_*.dds")):
        n = f.stem[len("terrain_"):]
        if any(s in n for s in ("night", "rain", "snow", "storm", "winter")):
            continue
        img = gui.load_image(hoi4, f"gfx/interface/terrains/{f.name}")
        if img is not None:
            img.save(dst / "terrain" / f"{n.replace('_day', '')}.png")

    # building definitions
    defs = {}
    broot = get(parse_pdx(read_text(hoi4 / "common" / "buildings" / "00_buildings.txt")), "buildings", [])
    for name, _, body in broot:
        if not isinstance(body, list) or name is None:
            continue
        cap = get(body, "level_cap", [])
        d = {"frame": int(get(body, "icon_frame", 0) or 0), "coastal": get(body, "only_costal") == "yes"}
        if get(body, "value") is not None:
            d["value"] = float(get(body, "value"))  # peace conference / state value points per level
        # construction: cost of a level (base_cost + per_level_extra_cost x current level) and whether the state's
        # infrastructure speeds it up
        try:
            if get(body, "base_cost") is not None:
                d["cost"] = float(get(body, "base_cost"))
            if get(body, "per_level_extra_cost") is not None:
                d["cost_per_level"] = float(get(body, "per_level_extra_cost"))
        except (TypeError, ValueError):
            pass
        d["infra_speed"] = get(body, "infrastructure_construction_effect") == "yes"
        # construction screen section (countryconstructionsview possible_*_constructions), in file order:
        # facility (special project buildings), province, shared, state; none for what the screen never offers
        # (not buildable, hidden until a tech we don't model, built through naval base modules)
        special = get(body, "special_icon") or ""
        if get(body, "is_buildable") == "no" or get(body, "hide_if_missing_tech") == "yes" or get(body, "modules") is not None:
            section = ""
        elif special.startswith("GFX_specialization_"):
            section = "facility"
        elif isinstance(cap, list) and get(cap, "province_max") is not None:
            section = "province"
        elif isinstance(cap, list) and get(cap, "shares_slots") == "yes":
            section = "shared"
        else:
            section = "state"
        if section:
            d["section"] = section
        if isinstance(cap, list):
            d["shared"] = get(cap, "shares_slots") == "yes"
            if get(cap, "state_max") is not None:
                d["state_max"] = int(float(get(cap, "state_max")))
            if get(cap, "province_max") is not None:
                d["province_max"] = int(float(get(cap, "province_max")))
        defs[name] = d

    categories, category_caps = {}, {}
    for f in sorted((hoi4 / "common" / "state_category").glob("*.txt")):
        for cat, _, body in get(parse_pdx(read_text(f)), "state_categories", []):
            if isinstance(body, list):
                categories[cat] = int(float(get(body, "local_building_slots", 0) or 0))
                # islands cap some buildings below the building's own state_max (air_base 6/4/2, naval_base 8/6/3)
                caps = get(body, "buildings_max_level")
                if isinstance(caps, list):
                    category_caps[cat] = {k: int(float(v)) for k, _, v in caps if k and isinstance(v, str)}

    def start_ok(key):
        try:
            y, m, d = (int(x) for x in key.split("."))
            return (y, m, d) <= (1936, 1, 1)
        except ValueError:
            return False

    def read_buildings(bl, state_b, prov_b):
        for k, _, v in bl:
            if k is None:
                continue
            if isinstance(v, list):
                if k.isdigit():
                    for bk, _, bv in v:
                        lvl = get(bv, "level") if isinstance(bv, list) else bv
                        if bk in defs and lvl is not None:
                            prov_b.setdefault(int(k), {})[bk] = int(float(lvl))
                elif k in defs:
                    lvl = get(v, "level")
                    if lvl is not None:
                        state_b[k] = int(float(lvl))
            elif k in defs:
                try:
                    state_b[k] = int(float(v))
                except ValueError:
                    pass

    # coastal provinces (map/definition.csv: id;r;g;b;type;coastal;terrain;continent), for dockyards and naval bases
    coastal = set()
    # and each land province's continent (the column is an index into map/continent.txt, from 1)
    continent_names = values(get(parse_pdx(read_text(hoi4 / "map" / "continent.txt")), "continents", []))
    continent_of = {}
    for line in read_text(hoi4 / "map" / "definition.csv").splitlines():
        cols = line.split(";")
        if len(cols) > 5 and cols[0].isdigit() and cols[4] == "land" and cols[5] == "true":
            coastal.add(int(cols[0]))
        if len(cols) > 7 and cols[0].isdigit() and cols[7].strip().isdigit() and 0 < int(cols[7]) <= len(continent_names):
            continent_of[int(cols[0])] = continent_names[int(cols[7]) - 1]

    states = {}
    for f in sorted((hoi4 / "history" / "states").glob("*.txt")):
        st = get(parse_pdx(read_text(f)), "state")
        if not isinstance(st, list):
            continue
        sid = int(get(st, "id", 0))
        hist = get(st, "history", [])
        if not isinstance(hist, list):
            continue
        e = {"category": get(st, "state_category", "") or "", "manpower": int(float(get(st, "manpower", 0) or 0)),
             "owner": get(hist, "owner") or "", "cores": [c for c in get_all(hist, "add_core_of") if isinstance(c, str)]}
        provs = get(st, "provinces", [])
        if any(int(v) in coastal for v in (values(provs) if isinstance(provs, list) else []) if str(v).isdigit()):
            e["coastal"] = True  # a coastal province: dockyards and other only_costal buildings allowed
        # the state's continent (is_on_continent): its provinces' most common one
        conts = [continent_of[int(v)] for v in (values(provs) if isinstance(provs, list) else [])
                 if str(v).isdigit() and int(v) in continent_of]
        if conts:
            e["continent"] = max(sorted(set(conts)), key=conts.count)
        res = get(st, "resources", [])
        if isinstance(res, list):
            e["resources"] = {k: int(float(v)) for k, _, v in res if k and isinstance(v, str)}
        vps = {}
        for vp in get_all(hist, "victory_points"):
            vals = values(vp) if isinstance(vp, list) else []
            if len(vals) >= 2:
                vps[int(vals[0])] = int(float(vals[1]))
        if vps:
            e["vps"] = vps
        local = float(get(st, "local_supplies", 0) or 0)
        if local:
            e["local_supplies"] = local  # HOI4 state base supply (x SUPPLY_BASE_MULT in the state's supply pool)
        extra = 0
        for v in get_all(hist, "add_extra_state_shared_building_slots"):
            try:
                extra += int(float(v))
            except (TypeError, ValueError):
                pass
        if extra:
            e["extra_slots"] = extra  # shared slots on top of the category's (Belgium +2)
        dmz = get(hist, "set_demilitarized_zone") == "yes"
        for k, _, v in hist:
            if k and k[0].isdigit() and "." in k and start_ok(k) and isinstance(v, list) and get(v, "set_demilitarized_zone"):
                dmz = get(v, "set_demilitarized_zone") == "yes"
        if dmz:
            e["demilitarized"] = True  # a demilitarized zone at the start (the Rhineland)
        sb, pb = {}, {}
        for b in get_all(hist, "buildings"):
            if isinstance(b, list):
                read_buildings(b, sb, pb)
        for k, _, v in hist:
            if k and k[0].isdigit() and "." in k and start_ok(k) and isinstance(v, list):
                if isinstance(get(v, "owner"), str):
                    e["owner"] = get(v, "owner")
                for b in get_all(v, "buildings"):
                    if isinstance(b, list):
                        read_buildings(b, sb, pb)
        if sb:
            e["buildings"] = sb
        if pb:
            e["provincial"] = {str(p): b for p, b in pb.items()}
        e["value"] = round(10 + e["manpower"] / 100000 + sum(e.get("resources", {}).values())
                           + 4 * categories.get(e["category"], 0)
                           + sum(defs.get(k, {}).get("value", 0) * n for k, n in sb.items()), 2)
        if state_centers and int(sid) in state_centers:
            e["center"] = state_centers[int(sid)]
        states[sid] = e

    # small shield flags (GFX_flag_small2) for owners and cores: the start's ruling party's, and every ideology's
    (dst / "flags").mkdir(exist_ok=True)
    tags = {e["owner"] for e in states.values()} | {c for e in states.values() for c in e["cores"]}
    tags |= set(tag_ideology or {})
    nflags = 0
    for tag in sorted(t for t in tags if t):
        img = gui.masked_flag(hoi4, sprites, "GFX_flag_small2", tag, (tag_ideology or {}).get(tag, "neutrality"))
        if img is not None:
            img.save(dst / "flags" / f"{tag}.png")
            nflags += 1
        for ideology in flag_ideologies(hoi4, tag):
            img = gui.masked_flag(hoi4, sprites, "GFX_flag_small2", tag, ideology)
            if img is not None:
                img.save(dst / "flags" / f"{tag}_{ideology}.png")
    for cos, ideology in cosmetic_flags(hoi4):     # cosmetic tags' (set_cosmetic_tag: Hoi4Flags)
        img = gui.masked_flag(hoi4, sprites, "GFX_flag_small2", cos, ideology or "")
        if img is not None:
            img.save(dst / "flags" / (f"{cos}_{ideology}.png" if ideology else f"{cos}.png"))
    print(f"  state view flags: {nflags}")

    doc = {"buildings": defs, "categories": categories, "category_caps": category_caps, "states": states}
    (out / "map" / "hoi4_state_data.json5").write_text(
        "// Generated by hoi4_convert.py from history/states, common/buildings, common/state_category" + chr(10)
        + json.dumps(doc, indent=0) + chr(10), encoding="utf-8")
    print(f"State view: {len(states)} states, {len(defs)} building types")


def convert_supply_strip(hoi4: Path, out: Path):
    """GFX_unitcounter_supply_status_strip (unitcontrol/supply_strip.dds, 3 frames: yellow, orange, red crates) as
    gfx/counters/supply_1..3.png: the low supply mark on a division counter (mapicons.gui low_supply)."""
    dst = out / "gfx" / "counters"
    dst.mkdir(parents=True, exist_ok=True)
    strip = Image.open(hoi4 / "gfx" / "interface" / "unitcontrol" / "supply_strip.dds").convert("RGBA")
    w = strip.width // 3
    for i in range(3):
        strip.crop((i * w, 0, (i + 1) * w, strip.height)).save(dst / f"supply_{i + 1}.png")


def convert_supply_rails(hoi4: Path, out: Path):
    """The supply map mode's railways: HOI4's railway_map_arrow (gfx/maparrows) in its three widths, as
    gfx/map/rails/supply_<thin|medium|thick>.png: the pattern's colours (white rails and ties, dark outline) with the
    mask's shape as alpha (mask alpha x green, mask_outer { 0 1 0 }). Rails along x, like rail_<level>.png.
    Prototype: Tools/prototypes/supply/supply_mapmode.py."""
    src = hoi4 / "gfx" / "maparrows"
    dst = out / "gfx" / "map" / "rails"
    dst.mkdir(parents=True, exist_ok=True)
    for name, suffix in (("thin", "_thin"), ("medium", ""), ("thick", "_thick")):
        mask = np.asarray(Image.open(src / f"railway_mask{suffix}.dds").convert("RGBA"), np.float32)
        pat = np.asarray(Image.open(src / f"railway_pattern{suffix}.dds").convert("RGBA"), np.uint8).copy()
        pat[..., 3] = np.clip(mask[..., 3] * mask[..., 1] / 255, 0, 255).astype(np.uint8)
        Image.fromarray(pat, "RGBA").save(dst / f"supply_{name}.png")


def convert_counter_gfx(hoi4: Path, out: Path, tag_ideology, main_types):
    """On-map division counter sprites (interface/mapicons.gui unit_counter) as PNGs under
    gfx/counters/: plate, ideology corner frames, org/strength bars, a type icon per division main
    type (GFX_unit_<type>_icon_medium_white, pictogram frame), the small flag per country for its
    ruling ideology, and a digit strip for the stack count."""
    from PIL import ImageDraw, ImageFont
    dst = out / "gfx" / "counters"
    (dst / "icons").mkdir(parents=True, exist_ok=True)
    (dst / "flags").mkdir(parents=True, exist_ok=True)
    gi = hoi4 / "gfx" / "interface"

    def frame(im, i, n):
        w = im.width // n
        return im.crop((i * w, 0, (i + 1) * w, im.height))

    Image.open(gi / "onmap_unit_counter.dds").convert("RGBA").save(dst / "plate.png")       # 3 frames
    Image.open(gi / "onmap_unit_counter_selected.dds").convert("RGBA").save(dst / "selected.png")
    Image.open(gi / "onmap_unit_counter_ideology.dds").convert("RGBA").save(dst / "ideology.png")  # 4 frames
    act = Image.open(gi / "onmap_action_icon.dds").convert("RGBA")  # 14 frames
    for name, i in (("defend", 2), ("move", 4), ("attack", 5), ("rail", 6)):
        frame(act, i, 14).save(dst / f"action_{name}.png")
    # GFX_mapicon_unit_no_orders: the red exclamation mark left of a division without orders
    Image.open(gi / "mapicons" / "mapicon_unit_no_orders.dds").convert("RGBA").save(dst / "no_orders.png")
    # GFX_unit_attrition: the skull of a division suffering attrition (white; the map counter tints it red)
    Image.open(gi / "onmap_attrition.dds").convert("RGBA").save(dst / "attrition.png")
    # GFX_onmap_training_icon: the yellow cog of a division on exercise
    Image.open(gi / "onmap_in_training_icon.dds").convert("RGBA").save(dst / "training.png")
    convert_supply_strip(hoi4, out)
    for kind in ("org", "str"):
        bar = Image.open(gi / "mapicons" / f"mapicon_bar_{kind}_sprite.dds").convert("RGBA")
        bar.rotate(90, expand=True).save(dst / f"bar_{kind}.png")  # 17x3, full end on the left

    import hoi4_gui as gui
    sprites = gui.load_sprites(hoi4)
    for t in sorted(main_types):
        img = unit_icon(hoi4, sprites, t, suffix="_icon_medium_white") or \
            unit_icon(hoi4, sprites, "infantry", suffix="_icon_medium_white")
        if img is not None:
            img.save(dst / "icons" / f"{t}.png")
        else:
            print(f"  counter icon missing for {t}")

    flags = hoi4 / "gfx" / "flags" / "small"
    for tag, ideology in sorted(tag_ideology.items()):
        for cand in (f"{tag}_{ideology}.tga", f"{tag}.tga", f"{tag}_neutrality.tga"):
            if (flags / cand).exists():
                Image.open(flags / cand).convert("RGBA").save(dst / "flags" / f"{tag}.png")
                break
        for other in flag_ideologies(hoi4, tag, "small"):      # every ideology's, for a change of government
            Image.open(flags / f"{tag}_{other}.tga").convert("RGBA").save(dst / "flags" / f"{tag}_{other}.png")
    for cos, ideology in cosmetic_flags(hoi4, "small"):     # cosmetic tags' (set_cosmetic_tag: Hoi4Flags)
        name = f"{cos}_{ideology}" if ideology else cos
        Image.open(flags / f"{name}.tga").convert("RGBA").save(dst / "flags" / f"{name}.png")

    # Digits 0-9 in fixed 9x14 cells (white, alpha = glyph), drawn by the game in the count box
    try:
        font = ImageFont.truetype("arialbd.ttf", 13)
    except OSError:
        font = ImageFont.load_default()
    cw, ch = 9, 14
    digits = Image.new("RGBA", (cw * 10, ch), (0, 0, 0, 0))
    d = ImageDraw.Draw(digits)
    for i in range(10):
        d.text((i * cw + cw / 2, ch / 2), str(i), font=font, fill=(255, 255, 255, 255), anchor="mm")
    digits.save(dst / "digits.png")
    countries_j = ", ".join(f"{t}: {json.dumps(i)}" for t, i in sorted(tag_ideology.items()))
    (dst / "counters.json5").write_text(
        "{\n  // Generated: HOI4 division counter sprites (layout from interface/mapicons.gui)\n"
        f"  ideology_frames: {json.dumps(COUNTER_IDEOLOGIES)},\n"
        f"  digit_cell: [{cw}, {ch}],\n"
        f"  countries: {{ {countries_j} }}\n}}\n",
        encoding="utf-8")
    print(f"Counters: {len(list((dst / 'icons').glob('*.png')))} icons, {len(list((dst / 'flags').glob('*.png')))} flags")


BORDER_TEXTURES = ["country", "state", "province", "sea", "sea_region", "impassable"]


def load_terrain_combat(hoi4: Path):
    """Land combat fields per terrain category from common/terrain/00_terrain.txt: combat_width,
    combat_support_width (added per extra attack direction) and units.attack (the attacker's penalty)."""
    root = parse_pdx(read_text(hoi4 / "common" / "terrain" / "00_terrain.txt"))
    result = {}
    for block in get_all(root, "categories"):
        if not isinstance(block, list):
            continue
        for key, _, entry in block:
            if not isinstance(entry, list) or get(entry, "is_water") == "yes":
                continue
            fields = {}
            for f in ("combat_width", "combat_support_width"):
                v = get(entry, f)
                if v is not None:
                    fields[f] = float(v)
            units = get(entry, "units")
            if isinstance(units, list) and get(units, "attack") is not None:
                fields["attack"] = float(get(units, "attack"))
            # added to the hub supply lost per province step into this terrain (urban: negative, it loses less)
            if get(entry, "supply_flow_penalty_factor") is not None:
                fields["supply_flow_penalty_factor"] = float(get(entry, "supply_flow_penalty_factor"))
            result[key] = fields
    print("Terrain combat: " + ", ".join(f"{k} {v}" for k, v in result.items()))
    return result


RIVER_CROSSING_MIN_PIXELS = 4  # Tools/prototypes/rivers/river_crossings.py


def write_river_crossings(hoi4: Path, out: Path, land):
    """map/hoi4_river_crossings.json5: pairs of neighbouring land provinces with a river between them,
    [a, b, size] with size 1 small, 2 large (HOI4 RIVER_CROSSING_PENALTY / _LARGE). HOI4 draws rivers along
    province borders: a river pixel whose 3x3 window holds land of both provinces counts for the pair, and
    a pair needs RIVER_CROSSING_MIN_PIXELS of them (a river flowing through a border touches it at one or two).
    rivers.bmp palette 0..11 is river (3..6 small, 7..11 large: defines RIVER_SMALL_STOP_INDEX = 6,
    RIVER_LARGE_STOP_INDEX = 11); large when most of the pair's river pixels are. land: province id per
    pixel, 0 for water and unknown. Prototype: Tools/prototypes/rivers/river_crossings.py."""
    a = np.asarray(Image.open(hoi4 / "map" / "rivers.bmp")).astype(np.int16)
    if a.shape != land.shape:
        print(f"WARNING: rivers.bmp {a.shape} != provinces {land.shape}; no river crossings")
        return
    H, W = land.shape
    ys, xs = np.nonzero((a >= 0) & (a <= 11))
    big = a[ys, xs] >= 7
    win = np.stack([land[np.clip(ys + dy, 0, H - 1), np.clip(xs + dx, 0, W - 1)]
                    for dy in (-1, 0, 1) for dx in (-1, 0, 1)], axis=1)
    counts, large = {}, {}
    for row, lg in zip(win, big):
        u = np.unique(row[row > 0])
        for i in range(len(u)):
            for j in range(i + 1, len(u)):
                k = (int(u[i]), int(u[j]))
                counts[k] = counts.get(k, 0) + 1
                large[k] = large.get(k, 0) + int(lg)
    pairs = sorted((k[0], k[1], 2 if large[k] * 2 > n else 1)
                   for k, n in counts.items() if n >= RIVER_CROSSING_MIN_PIXELS)
    lines = ["// Generated by Tools/hoi4_convert.py: neighbouring land provinces with a river between them,",
             "// [a, b, size], size 1 small river, 2 large river.", "{", "  crossings: ["]
    lines += [f"    [{x}, {y}, {z}]," for x, y, z in pairs]
    lines += ["  ]", "}"]
    (out / "map" / "hoi4_river_crossings.json5").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"River crossings: {len(pairs)} ({sum(1 for p in pairs if p[2] == 2)} large)")


def graphical_terrain_slots(hoi4: Path):
    """terrain.bmp palette index -> atlas tile (0-15) from common/terrain/00_terrain.txt 'terrain' block."""
    root = parse_pdx(read_text(hoi4 / "common" / "terrain" / "00_terrain.txt"))
    slots = {}
    for block in get_all(root, "terrain"):
        if not isinstance(block, list):
            continue
        for _, _, entry in block:
            if not isinstance(entry, list):
                continue
            col, tex = get(entry, "color"), get(entry, "texture")
            if not isinstance(col, list) or tex is None:
                continue
            for c in values(col):
                slots[int(c)] = int(tex)
    return slots


def convert_gfx(hoi4: Path, out: Path, water_px):
    gfx = out / "gfx" / "map"
    gfx.mkdir(parents=True, exist_ok=True)

    # Terrain index: R = atlas tile per map pixel, WATER_SLOT for sea/lake provinces;
    # G = nearest land tile, B = coast height field (see coast_channels)
    slots = graphical_terrain_slots(hoi4)
    lut = np.zeros(256, dtype=np.uint8)
    for pal, tex in slots.items():
        if 0 <= pal < 256:
            lut[pal] = tex if tex < 16 else WATER_SLOT
    terrain_bmp = Image.open(hoi4 / "map" / "terrain.bmp")
    if terrain_bmp.mode != "P":
        sys.exit(f"terrain.bmp expected palette mode, got {terrain_bmp.mode}")
    index = lut[np.asarray(terrain_bmp, dtype=np.uint8)]
    if index.shape == water_px.shape:
        index[water_px] = WATER_SLOT
    nearest_land, coast = coast_channels(hoi4, index)
    Image.fromarray(np.dstack([index, nearest_land, coast, coast_distance(coast)]), "RGBA").save(gfx / "terrain_index.png", compress_level=1)
    print(f"Terrain index: {len(slots)} graphical terrains")

    for src, dst in GFX_TEXTURES:
        Image.open(hoi4 / "map" / "terrain" / src).convert("RGBA").save(gfx / dst, compress_level=1)

    # World normal at native (half) resolution; sampled bilinearly by the shader
    Image.open(hoi4 / "map" / "world_normal.bmp").convert("RGB").save(gfx / "world_normal.png", compress_level=1)

    convert_rivers(hoi4, out, gfx, water_px)
    convert_water(hoi4, gfx)

    # Border strip textures (U along the border, V across). Only the full-size _0 version:
    # _1/_2 are the same profile at lower resolution, which mipmapping already covers.
    borders = gfx / "borders"
    borders.mkdir(parents=True, exist_ok=True)
    for kind in BORDER_TEXTURES:
        Image.open(hoi4 / "map" / "terrain" / f"border_{kind}_0.dds").convert("RGBA").save(borders / f"{kind}.png")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--out", default=str(DEFAULT_OUT))
    ap.add_argument("--only", help=f"comma-separated stages to write over the existing output: {', '.join(STAGES)}")
    a = ap.parse_args()
    convert(Path(a.hoi4), Path(a.out), [x.strip() for x in a.only.split(",") if x.strip()] if a.only else None)
