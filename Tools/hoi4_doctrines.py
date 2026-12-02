"""HOI4 doctrines (common/doctrines) for the game: folders, grand doctrines, tracks and subdoctrines with what each
gives, and the doctrines every country starts with (history/countries).

    python Tools/hoi4_doctrines.py [--hoi4 PATH] [--out Hoi4Data]

Writes
- common/hoi4_doctrines.json5: the data the game's Hoi4Doctrines reads:
  folders {id: {name, ledger}}; tracks {id: {name, multiplier, categories, sub_units, equipment}};
  grand {id: {folder, name, desc, xp_cost, xp_type, tracks, gives, milestones: [gives per track]}};
  sub {id: {tracks, multi, name, desc, xp_cost, xp_type, gives, rewards: [{key, name, mastery, gives}], xor, mastery}};
  start {TAG: {grand: [...], sub: [...], mastery: {sub: amount}}}.
  "gives" is what activating it does (HOI4's activation effects): modifiers {key: value}, units {sub-unit or category:
  {stat: value, terrain: {...}}} (the technologies' unit blocks, Hoi4UnitBonuses), tactics [...], equipment
  {archetype: {stat: value}}, and "lua" naming a function in common/doctrines.lua for an effect block.
- common/doctrines.lua: the scripted parts, translated like the focus trees (Tools/hoi4_focus.py):
  doctrine_scripts(id, { available = function(c) ..., visible = ..., ai = ..., effect = ..., milestone_N = ...,
  reward_KEY = ... }).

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
    out = {"modifiers": {}, "units": {}, "tactics": [], "equipment": {}}
    for k, _, v in block if isinstance(block, list) else []:
        if not isinstance(k, str):
            continue
        if k == "modifiers" and isinstance(v, list):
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
        data["folders"][fid] = {"name": name_of(get(b, "name"), loc), "ledger": get(b, "ledger") or ""}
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


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--out", default=DEFAULT_OUT)
    a = ap.parse_args()
    hoi4, out = Path(a.hoi4), Path(a.out)
    loc = load_localisation(hoi4 / "localisation" / "english")
    tags = sorted({f.name.split(" - ")[0] for f in (hoi4 / "history" / "countries").glob("* - *.txt")})
    write_doctrines(hoi4, out, tags, loc)


if __name__ == "__main__":
    main()
