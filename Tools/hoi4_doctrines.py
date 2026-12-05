"""HOI4 doctrines (common/doctrines) for the game: folders, grand doctrines, tracks and subdoctrines with what each
gives, and the doctrines every country starts with (history/countries).

    python Tools/hoi4_doctrines.py [--hoi4 PATH] [--out Hoi4Data]

Writes
- common/hoi4_doctrines.json5: the data the game's Hoi4Doctrines reads:
  folders {id: {name, ledger, color}} (color: the folder's frame, from 1, of the doctrine view's coloured sprites); tracks {id: {name, multiplier, categories, sub_units, equipment}};
  grand {id: {folder, name, desc, xp_cost, xp_type, tracks, gives, milestones: [gives per track]}};
  sub {id: {tracks, multi, name, desc, xp_cost, xp_type, gives, rewards: [{key, name, mastery, gives}], xor, mastery}};
  start {TAG: {grand: [...], sub: [...], mastery: {sub: amount}}}.
  "gives" is what activating it does (HOI4's activation effects): modifiers {key: value}, units {sub-unit or category:
  {stat: value, terrain: {...}}} (the technologies' unit blocks, Hoi4UnitBonuses), tactics [...], equipment
  {archetype: {stat: value}}, battalion {sub-unit: {category, stats}} (battalion_mult: listed in the tooltips, not
  applied by the game yet), and "lua" naming a function in common/doctrines.lua for an effect block.
  texts {tactics, units, equipment, stats, terrain: {id: name}}: the names the tooltips word all that with.
- common/doctrines.lua: the scripted parts, translated like the focus trees (Tools/hoi4_focus.py):
  doctrine_scripts(id, { available = function(c) ..., available_tt = {its lines for the tooltip}, visible = ...,
  ai = ..., effect = ..., milestone_N = ...,
  reward_KEY = ... }).

- gfx/interface/doctrines/*.png (write_gfx, the converter's gfx stage): the doctrine view's sprites (SPRITES; one with
  several frames as <name>_<frame from 0>.png), sub_frame_grey.png (a previewed grand doctrine's subdoctrine buttons),
  tab_<folder>_<0 open | 1>.png, icon_<grand doctrine or subdoctrine>.png, and a track's track_<id>_bg.png,
  track_<id>_icon_<0 complete | 1>.png and track_<id>_decor_<0 | 1 grey>.png.
  Prototype: Tools/prototypes/doctrines/render_doctrines.py

A doctrine whose `visible` can't hold with the DLC we count as owned (hoi4_dlc) is left out: HOI4 keeps a no-DLC twin
of some (armored_spearhead_no_lar).
"""
import argparse
import json
from pathlib import Path

from hoi4_convert import parse_pdx, read_text, get, values, terrain_modifiers, has_not_dlc, load_localisation, \
    live_items, loc_refs, DEFAULT_HOI4, DEFAULT_OUT
import hoi4_focus as hf

# keys of a doctrine block that are not activation effects
STRUCTURE = {"folder", "name", "description", "icon", "available", "visible", "xp_cost", "xp_type", "ai_will_do",
             "tracks", "max_track_rows", "max_track_columns", "milestones", "rewards", "track",
             "allow_in_multiple_tracks", "reward_gfx", "xor", "mastery", "effect", "enable_tactic", "equipment_bonus",
             "modifiers"}


def num(v, default=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return default


def gives(block, stats, fn_name, scripts):
    """What activating a doctrine, milestone or reward does: its modifiers, unit stat blocks, tactics, equipment
    bonuses, and its effect block (as a Lua function in `scripts`, named fn_name)."""
    out = {"modifiers": {}, "units": {}, "tactics": [], "equipment": {}, "battalion": {}}
    for k, _, v in block if isinstance(block, list) else []:
        if not isinstance(k, str):
            continue
        if k in ("modifiers", "modifier") and isinstance(v, list):
            for mk, _, mv in v:
                if isinstance(mk, str) and not isinstance(mv, list):
                    out["modifiers"][mk] = out["modifiers"].get(mk, 0.0) + num(mv)
        elif k == "enable_tactic" and isinstance(v, str):
            out["tactics"].append(v)
        elif k == "equipment_bonus" and isinstance(v, list):
            for ek, _, ev in v:
                if isinstance(ek, str) and isinstance(ev, list):
                    out["equipment"][ek] = {sk: num(sv) for sk, _, sv in ev if isinstance(sk, str) and sk != "instant"
                                            and not isinstance(sv, list)}
                    if get(ev, "instant") == "yes":   # else only equipment made after it gets it
                        out["equipment"][ek]["instant"] = True
        elif k == "effect" and isinstance(v, list):
            ctx = hf.Ctx(stats)
            scripts[fn_name] = hf.effects(v, ctx, "    ")
            out["lua"] = fn_name
        elif k in STRUCTURE:
            continue
        elif isinstance(v, list):
            unit = {uk: num(uv) for uk, _, uv in v if isinstance(uk, str) and not isinstance(uv, list)}
            terrain = terrain_modifiers(v)
            if terrain:
                unit["terrain"] = terrain
            # battalion_mult: the stats this sub-unit gives the division's battalions of a category. Listed in the
            # tooltips only so far ("battalion", beside "units"): the game does not apply it yet
            bm = get(v, "battalion_mult")
            if isinstance(bm, list):
                out["battalion"][k] = {"category": get(bm, "category") or "",
                                       "stats": {sk: num(sv) for sk, _, sv in bm if isinstance(sk, str)
                                                 and sk not in ("category", "add") and not isinstance(sv, list)}}
            if unit:
                out["units"][k] = unit
        else:
            n = num(v, None)
            if n is not None:
                out["modifiers"][k] = out["modifiers"].get(k, 0.0) + n
    return {k: v for k, v in out.items() if v}


def blocks_of(path_glob):
    for f in sorted(path_glob):
        for k, _, v in parse_pdx(read_text(f)):
            if isinstance(k, str) and isinstance(v, list):
                yield k, v


def name_of(key, loc):
    return loc_refs(loc.get(key, key), loc) if isinstance(key, str) else ""


# a unit or equipment stat -> the key of its name, where it is not STAT_<ARMY|COMMON|AIR|NAVY>_<STAT>
STAT_KEYS = {
    "max_organisation": "STAT_COMMON_MAX_ORG", "railway_gun_hours_between_redistribution": "STAT_RAILWAY_GUN_HOURS_TO_REDISTRIBUTE",
    "defense": "STAT_ARMY_DEFENSE", "air_defence": "STAT_AIR_DEFENCE", "naval_speed": "STAT_NAVY_MAXIMUM_SPEED",
}


def stat_name(stat, loc):
    up = stat.upper()
    for key in (STAT_KEYS.get(stat), f"STAT_ARMY_{up}", f"STAT_COMMON_{up}", f"STAT_AIR_{up}", f"STAT_NAVY_{up}",
                f"STAT_{up}", f"MODIFIER_{up}", stat):
        if key and key in loc:
            name = loc_refs(loc[key], loc).strip().rstrip(":").strip()
            if name and "$" not in name:
                return name
    return stat.replace("_", " ").capitalize()


def texts(data, loc):
    """The names the doctrine tooltips word what a doctrine gives with: tactics, sub-units and categories (the
    tracks' too: "Gain Mastery from"), equipment, stats and terrain."""
    t = {"tactics": {}, "units": {}, "equipment": {}, "stats": {}, "terrain": {}}

    def add(g):
        for tac in g.get("tactics", []):
            t["tactics"][tac] = name_of(tac, loc)
        for unit, stats in list(g.get("units", {}).items()) + [(u, b["stats"]) for u, b in g.get("battalion", {}).items()]:
            t["units"][unit] = name_of(unit, loc)
            for st, v in stats.items():
                if st == "terrain":
                    for ter in v:
                        t["terrain"][ter] = name_of(ter, loc)
                else:
                    t["stats"][st] = stat_name(st, loc)
        for b in g.get("battalion", {}).values():
            t["units"][b["category"]] = name_of(b["category"], loc)
        for eq, stats in g.get("equipment", {}).items():
            t["equipment"][eq] = name_of(eq, loc)
            for st in stats:
                if st != "instant":
                    t["stats"][st] = stat_name(st, loc)

    for g in data["grand"].values():
        add(g["gives"])
        for m in g["milestones"]:
            add(m)
    for sd in data["sub"].values():
        add(sd["gives"])
        for r in sd["rewards"]:
            add(r["gives"])
    for m in list(data["tracks"].values()) + [sd["mastery"] for sd in data["sub"].values() if "mastery" in sd]:
        for u in m["categories"] + m["sub_units"]:
            t["units"][u] = name_of(u, loc)
        for e in m["equipment"]:
            t["equipment"][e] = name_of(e, loc)
    return t


def triggers(did, block, stats, scripts):
    """available, visible (less its DLC checks, decided here) and ai_will_do as Lua functions."""
    for key in ("available", "visible"):
        v = get(block, key)
        if isinstance(v, list) and v and not (len(v) == 1 and v[0][0] == "always"):
            rest = [t for t in v if not (isinstance(t[0], str) and t[0].lower() == "has_dlc")]
            if rest:
                scripts[f"{did}.{key}"] = ("trigger", rest)
    ai = get(block, "ai_will_do")
    if isinstance(ai, list) and ai:
        scripts[f"{did}.ai"] = ("weight", ai)


def write_doctrines(hoi4: Path, out: Path, tags, loc):
    root = Path(hoi4) / "common" / "doctrines"
    stats = hf.new_stats()
    hf.load_characters(hoi4)
    scripts = {}    # "id.what" -> effect lines, or ("trigger" | "weight", items)
    data = {"folders": {}, "tracks": {}, "grand": {}, "sub": {}, "start": {}}

    for fid, b in blocks_of((root / "folders").glob("*.txt")):
        data["folders"][fid] = {"name": name_of(get(b, "name"), loc), "ledger": get(b, "ledger") or "",
                                "color": int(num(get(b, "color_frame"), 1))}
    for tid, b in blocks_of((root / "tracks").glob("*.txt")):
        m = get(b, "mastery") or []
        data["tracks"][tid] = {"name": name_of(get(b, "name"), loc), "multiplier": num(get(m, "multiplier"), 1.0),
                               "categories": values(get(m, "categories") or []),
                               "sub_units": values(get(m, "sub_units") or []),
                               "equipment": values(get(m, "equipment") or [])}
    skipped = 0
    for gid, b in blocks_of((root / "grand_doctrines").glob("*.txt")):
        if has_not_dlc(get(b, "visible")) or has_not_dlc(get(b, "available")):
            skipped += 1
            continue
        g = {"folder": get(b, "folder"), "name": name_of(get(b, "name"), loc), "desc": name_of(get(b, "description"), loc),
             "xp_cost": num(get(b, "xp_cost"), 100), "xp_type": get(b, "xp_type") or "army",
             "tracks": values(get(b, "tracks") or []), "gives": gives(b, stats, f"{gid}.effect", scripts),
             "milestones": [gives(m, stats, f"{gid}.milestone_{i + 1}", scripts)
                            for i, (_, _, m) in enumerate(x for x in (get(b, "milestones") or []) if isinstance(x[2], list))]}
        triggers(gid, b, stats, scripts)
        data["grand"][gid] = g
    for sid, b in blocks_of((root / "subdoctrines").rglob("*.txt")):
        if has_not_dlc(get(b, "visible")) or has_not_dlc(get(b, "available")):
            skipped += 1
            continue
        track = get(b, "track")
        tracks = values(track) if isinstance(track, list) else [track] if isinstance(track, str) else []
        rewards = []
        for i, (rk, _, rv) in enumerate(x for x in (get(b, "rewards") or []) if isinstance(x[2], list)):
            key = rk if isinstance(rk, str) else str(i + 1)
            rewards.append({"key": key, "name": name_of(f"{sid}_{key}", loc), "mastery": num(get(rv, "mastery"), 100.0),
                            "gives": gives(rv, stats, f"{sid}.reward_{i + 1}", scripts)})
        s = {"tracks": tracks, "name": name_of(get(b, "name"), loc), "desc": name_of(get(b, "description"), loc),
             "xp_cost": num(get(b, "xp_cost"), 100), "xp_type": get(b, "xp_type") or "army",
             "gives": gives(b, stats, f"{sid}.effect", scripts), "rewards": rewards}
        if get(b, "allow_in_multiple_tracks") == "yes":
            s["multi"] = True
        xor = get(b, "xor")
        if isinstance(xor, list):
            s["xor"] = values(xor)
        m = get(b, "mastery")
        if isinstance(m, list):
            s["mastery"] = {"multiplier": num(get(m, "multiplier"), 1.0), "categories": values(get(m, "categories") or []),
                            "sub_units": values(get(m, "sub_units") or []), "equipment": values(get(m, "equipment") or [])}
        triggers(sid, b, stats, scripts)
        data["sub"][sid] = {k: v for k, v in s.items() if v or k in ("rewards", "gives")}

    # the doctrines each country starts 1936 with (the start's lines only: live_items, at any depth)
    def walk(items, entry):
        for k, v in live_items(items):
            key = k.lower() if isinstance(k, str) else ""
            if key == "set_grand_doctrine" and isinstance(v, str) and v in data["grand"]:
                entry.setdefault("grand", []).append(v)
            elif key == "set_sub_doctrine" and isinstance(v, str) and v in data["sub"]:
                entry.setdefault("sub", []).append(v)
            elif key == "add_mastery" and isinstance(v, list) and get(v, "sub_doctrine") in data["sub"]:
                entry.setdefault("mastery", {})[get(v, "sub_doctrine")] = num(get(v, "amount"))
            elif isinstance(v, list) and key in ("if", "else", "else_if"):
                walk(v, entry)
    for tag in sorted(tags):
        files = sorted((Path(hoi4) / "history" / "countries").glob(f"{tag} - *.txt"))
        if not files:
            continue
        entry = {}
        walk(parse_pdx(read_text(files[0])), entry)
        if entry:
            data["start"][tag] = entry

    data["texts"] = texts(data, loc)
    (out / "common").mkdir(parents=True, exist_ok=True)
    (out / "common" / "hoi4_doctrines.json5").write_text(
        "// Generated by Tools/hoi4_doctrines.py from common/doctrines and history/countries\n"
        + json.dumps(data, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")

    # the scripted parts, one doctrine_scripts call per doctrine
    by_doctrine = {}
    for key, v in scripts.items():
        did, what = key.split(".", 1)
        by_doctrine.setdefault(did, []).append((what, v))
    lines = ["-- Generated by Tools/hoi4_doctrines.py from common/doctrines: rerun the converter to change it.", ""]
    for did in sorted(by_doctrine):
        lines.append(f"doctrine_scripts({hf.quote(did)}, {{")
        for what, v in by_doctrine[did]:
            if isinstance(v, tuple) and v[0] == "trigger":
                lines += hf.trigger_field(what, v[1], stats, "  ")
                if what == "available":     # its lines for the tooltip (Hoi4TriggerText)
                    lines += hf.tree_field(what, v[1], stats, "  ")
            elif isinstance(v, tuple) and v[0] == "weight":
                lines += hf.weight_field(what, v[1], stats, "  ")
            else:
                lines += hf.function_field(what, v, "  ")
        lines += ["})", ""]
    (out / "common" / "doctrines.lua").write_text("\n".join(lines), encoding="utf-8", newline="\n")
    print(f"Doctrines: {len(data['folders'])} folders, {len(data['grand'])} grand doctrines, {len(data['tracks'])} tracks, "
          f"{len(data['sub'])} subdoctrines ({skipped} DLC twins left out), {len(data['start'])} countries start with some, "
          f"{len(by_doctrine)} with scripts")
    return data


# the doctrine view's sprites (interface/doctrines/doctrines_view.gui): file name -> sprite
SPRITES = {
    "bg": "GFX_tiled_bg", "overlay": "GFX_tiled_generic_overlay_bg1", "dark": "GFX_opacity_layer_dark",
    "close": "GFX_closebutton", "grand_frame": "GFX_grand_doctrine_frame",
    "sub_frame": "GFX_subdoctrine_button_and_text_frame", "track_frame": "GFX_track_frame",
    "amount": "GFX_mastery_amount_frame", "amount_big": "GFX_mastery_amount_frame_big",
    "level": "GFX_mastery_reward_level", "reward_frame": "GFX_mastery_reward_frame",
    "reward_icon": "GFX_mastery_reward_icons", "bar_bg": "GFX_mastery_progress_bar_bg",
    "bonus": "GFX_tech_bonus", "glow": "GFX_ongoing_generic_glow_yellow", "lock": "GFX_locked",
    "window": "GFX_tiled_window_w_close", "paper": "GFX_tiled_paper_bg", "entry": "GFX_tiled_decisions_bg_small",
    "entry_selected": "GFX_tiled_research_bg", "unlock": "GFX_button_123x34",
    "details_bg": "GFX_FOCUS_FILTER_ICON_BG", "details_icon": "GFX_FOCUS_FILTER_HISTORICAL",
}


def write_gfx(hoi4: Path, out: Path):
    """The doctrine view's sprites (see the module's docstring)."""
    import hoi4_gui as gui
    from PIL import ImageEnhance
    dst = out / "gfx" / "interface" / "doctrines"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)
    missing = set()

    def frames_of(sprite):
        fr = gui.sprite_frames(hoi4, sprites, sprite) if sprite else []
        if not fr:
            missing.add(str(sprite))
        return fr

    def save(name, sprite, always_numbered=False, first_only=False):
        fr = frames_of(sprite)
        if first_only:
            fr = fr[:1]
        for i, f in enumerate(fr):
            f.save(dst / (f"{name}.png" if len(fr) == 1 and not always_numbered else f"{name}_{i}.png"))
        return fr

    for name, sprite in SPRITES.items():
        save(name, sprite)
    fr = frames_of("GFX_subdoctrine_button_and_text_frame")
    if fr:
        a = fr[0].getchannel("A")
        g = ImageEnhance.Brightness(fr[0].convert("L")).enhance(0.8).convert("RGBA")
        g.putalpha(a)
        g.save(dst / "sub_frame_grey.png")
    root = Path(hoi4) / "common" / "doctrines"
    icons = 0
    for fid, b in blocks_of((root / "folders").glob("*.txt")):
        save(f"tab_{fid}", get(b, "tab_gfx"), always_numbered=True)
        # the mastery bar's fill: the folder's animated strip, its first frame
        strip = {"land": "land", "naval": "naval", "air": "air"}.get(fid, fid)
        save(f"bar_{fid}", f"GFX_mastery_progress_bar_animated_{strip}", first_only=True)
    for tid, b in blocks_of((root / "tracks").glob("*.txt")):
        save(f"track_{tid}_bg", get(b, "background"))
        save(f"track_{tid}_icon", get(b, "icon"), always_numbered=True)
        save(f"track_{tid}_decor", get(b, "icon_frame"), always_numbered=True)
    for did, b in list(blocks_of((root / "grand_doctrines").glob("*.txt"))) + list(blocks_of((root / "subdoctrines").rglob("*.txt"))):
        if save(f"icon_{did}", get(b, "icon"), first_only=True):
            icons += 1
    print(f"Doctrine view: {len(SPRITES)} sprites, {icons} doctrine pictures"
          + (f"; no sprite {', '.join(sorted(missing))}" if missing else ""))


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--out", default=DEFAULT_OUT)
    a = ap.parse_args()
    hoi4, out = Path(a.hoi4), Path(a.out)
    loc = load_localisation(hoi4 / "localisation" / "english")
    tags = sorted({f.name.split(" - ")[0] for f in (hoi4 / "history" / "countries").glob("* - *.txt")})
    write_doctrines(hoi4, out, tags, loc)
    write_gfx(hoi4, out)


if __name__ == "__main__":
    main()
