"""HOI4's characters for the game's character system (Hoi4Characters on the engine's CharacterSystem).

Writes common/hoi4_characters.json5:

- "characters": every character of common/characters (the DLC instance we own, character_block), by id:
  {"name", "roles": [...]} with each role
    {"role": "country_leader", "ideology" (sub-ideology), "group" (its ideology group), "traits", "id"? (HOI4's
     leader id, has_country_leader = { id = 500 })},
    {"role": "advisor", "slot", "token" (idea_token), "cost", "traits", "ledger"?, "fire": false when it can't be
     fired},
    {"role": "corps_commander" | "field_marshal" | "navy_leader", "traits"} (skills stay in hoi4_commanders.json5);
  history characters made with create_country_leader (old style, no common/characters entry) are added as
  "<TAG>_history_leader_<n>".
- "ideologies": each sub-ideology's group (nazism: fascism);
- "ideology_names", "slots": the names of sub-ideologies and advisor slots (effect texts);
- "traits": country leader and advisor traits (common/country_leader) with their name, numeric modifiers and
  "sprite" (an advisor trait's category: its frame in GFX_idea_traits_strip, 1-based, named by ADVISOR_CATEGORY_<n>;
  the advisor window's filters and badges); @variables of the trait files are filled in.
- "start": per country its characters at the 1936 start: "recruited" (recruit_character, in order) and "leader",
  the ruling party's leader (the first recruited with a country leader role of the ruling ideology group: the
  political screen's choice, hoi4_convert.write_politics), and "advisors", those hired by history
  (activate_advisor, or the advisor's idea token in add_ideas).

    python Tools/hoi4_characters.py [--hoi4 DIR] [--out Hoi4Data] [--stats]
"""
import argparse
import json
import re
from pathlib import Path

from hoi4_convert import (DEFAULT_HOI4, DEFAULT_OUT, IDEOLOGIES, get, get_all, history_values, load_ideologies,
                          load_localisation, parse_pdx, read_text, values, character_block, loc_refs)

ROLE_KEYS = {"country_leader", "advisor", "corps_commander", "field_marshal", "navy_leader"}


def read_with_vars(path):
    """A Paradox file parsed with its @name = value variables filled in."""
    text = read_text(path)
    variables = dict(re.findall(r"^\s*(@\w+)\s*=\s*(-?[\d.]+)", text, re.M))
    text = re.sub(r"^\s*@\w+\s*=.*$", "", text, flags=re.M)
    if variables:
        text = re.sub(r"@\w+", lambda m: variables.get(m.group(0), m.group(0)), text)
    return parse_pdx(text)


def numeric(block):
    """A trait's numeric modifiers: its own scalar keys and its modifier block's."""
    mods = {}
    for k, _, v in (block if isinstance(block, list) else []):
        body = v if k == "modifier" and isinstance(v, list) else [(k, None, v)]
        for bk, _, bv in body:
            if isinstance(bk, str) and bk not in ("sprite", "random", "cost", "type") and isinstance(bv, str):
                try:
                    mods[bk] = round(mods.get(bk, 0.0) + float(bv), 6)
                except ValueError:
                    pass
    return mods


def load_traits(hoi4: Path):
    traits = {}
    for f in sorted((hoi4 / "common" / "country_leader").glob("*.txt")):
        for k, _, block in read_with_vars(f):
            if k != "leader_traits" or not isinstance(block, list):
                continue
            for name, _, t in block:
                if isinstance(t, list):
                    traits[name] = {"modifiers": numeric(t)}   # file order: tooltips list them so
                    try:
                        if get(t, "sprite"):
                            traits[name]["sprite"] = int(get(t, "sprite"))
                    except ValueError:
                        pass
    return traits


def trait_list(role):
    t = get(role, "traits")
    return [v for v in values(t)] if isinstance(t, list) else ([t] if isinstance(t, str) else [])


def role_entry(kind, role, sub):
    if not isinstance(role, list):
        return None
    e = {"role": kind}
    if kind == "country_leader":
        ideology = get(role, "ideology") or ""
        e["ideology"] = ideology
        e["group"] = sub.get(ideology, ideology if ideology in IDEOLOGIES else "neutrality")
        lid = get(role, "id")
        if lid not in (None, "-1"):
            try:
                e["id"] = int(float(lid))
            except ValueError:
                pass
    elif kind == "advisor":
        e["slot"] = get(role, "slot") or ""
        e["token"] = get(role, "idea_token") or ""
        try:
            e["cost"] = float(get(role, "cost", 150) or 150)
        except ValueError:
            e["cost"] = 150.0
        if get(role, "ledger"):
            e["ledger"] = get(role, "ledger")
        if get(role, "can_be_fired") == "no":
            e["fire"] = False
    e["traits"] = trait_list(role)
    return e


def load_characters(hoi4: Path, loc, sub):
    chars = {}
    for f in sorted((hoi4 / "common" / "characters").glob("*.txt")):
        for cid, _, raw in get(parse_pdx(read_text(f)), "characters", []) or []:
            body = character_block(raw) if isinstance(raw, list) else None
            if body is None:
                continue
            name = get(body, "name") or cid
            roles = []
            for k, _, v in body:
                if k in ROLE_KEYS:
                    e = role_entry(k, v, sub)
                    if e:
                        roles.append(e)
            chars[cid] = {"name": loc_refs(loc.get(name, name), loc), "roles": roles}
    return chars


def write_characters(hoi4: Path, out: Path, tags, loc, ruling=None):
    sub, _ = load_ideologies(hoi4)
    traits = load_traits(hoi4)
    chars = load_characters(hoi4, loc, sub)
    tokens = {}                 # advisor idea token -> character
    for cid, c in chars.items():
        for r in c["roles"]:
            if r["role"] == "advisor" and r["token"]:
                tokens.setdefault(r["token"], cid)
    start = {}
    made = 0
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if not files:
            continue
        root = parse_pdx(read_text(files[0]))
        recruited = [c for c in history_values(root, "recruit_character", []) if isinstance(c, str) and c in chars]
        # old style leaders, written in the history file itself
        for i, block in enumerate(x for x in history_values_blocks(root, "create_country_leader")):
            cid = f"{tag}_history_leader_{i + 1}"
            name = get(block, "name") or cid
            ideology = get(block, "ideology") or ""
            chars[cid] = {"name": loc_refs(loc.get(name, name), loc),
                          "roles": [{"role": "country_leader", "ideology": ideology,
                                     "group": sub.get(ideology, "neutrality"), "traits": trait_list(block)}]}
            recruited.append(cid)
            made += 1
        party = get(get(root, "set_politics", []) or [], "ruling_party") or (ruling or {}).get(tag) or "neutrality"
        leader = next((c for c in recruited for r in chars[c]["roles"]
                       if r["role"] == "country_leader" and r["group"] == party), None)
        advisors = [c for c in history_values(root, "activate_advisor", []) if c in chars]
        for idea in history_values(root, "add_ideas", []):
            if isinstance(idea, str) and idea in tokens and tokens[idea] not in advisors:
                advisors.append(tokens[idea])
        e = {"recruited": list(dict.fromkeys(recruited))}
        if leader:
            e["leader"] = leader
        if advisors:
            e["advisors"] = advisors
        start[tag] = e
    for name, t in traits.items():
        t["name"] = loc_refs(loc.get(name, name), loc)
    slots = sorted({r["slot"] for c in chars.values() for r in c["roles"] if r["role"] == "advisor" and r["slot"]})
    data = {"ideologies": dict(sorted(sub.items())),
            "ideology_names": {s: loc_refs(loc.get(s, s), loc) for s in sorted(sub)},
            "slots": {s: loc_refs(loc.get(s, s), loc) for s in slots},
            "traits": dict(sorted(traits.items())), "characters": dict(sorted(chars.items())), "start": start}
    (out / "common" / "hoi4_characters.json5").write_text(
        "// Generated by hoi4_characters.py from common/characters, common/country_leader and history/countries\n"
        + json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace('},"', '},\n"') + "\n", encoding="utf-8")
    write_advisor_scripts(hoi4, out)
    roles = sum(len(c["roles"]) for c in chars.values())
    print(f"Characters: {len(chars)} ({made} from history), {roles} roles, {len(traits)} leader and advisor traits, "
          f"{sum(1 for s in start.values() if 'leader' in s)} countries with a leader")
    return data


def write_advisor_scripts(hoi4: Path, out: Path):
    """common/advisors.lua: what hiring each advisor needs (Hoi4Advisors), one advisor(token, { ... }) call per
    advisor role (by its idea_token) with any: allowed (asked once per country), visible, available, their C# gates,
    available_tt and ai (ai_will_do), written like a law's (hoi4_convert.law_fields)."""
    import hoi4_focus as hf
    from hoi4_convert import law_fields
    stats = hf.new_stats()
    lines = ["-- Generated by Tools/hoi4_characters.py from common/characters: rerun the converter to change it.", ""]
    n = 0
    seen = set()
    for f in sorted((hoi4 / "common" / "characters").glob("*.txt")):
        for cid, _, raw in get(parse_pdx(read_text(f)), "characters", []) or []:
            body = character_block(raw) if isinstance(raw, list) else None
            for k, _, role in body or []:
                if k != "advisor" or not isinstance(role, list):
                    continue
                token = get(role, "idea_token")
                if not isinstance(token, str) or token in seen:
                    continue
                seen.add(token)
                fields = law_fields({key: get(role, key) for key in ("allowed", "visible", "available", "ai_will_do")},
                                    stats, "  ")
                if fields:
                    lines += [f"advisor({hf.quote(token)}, {{"] + fields + ["})", ""]
                    n += 1
    (out / "common" / "advisors.lua").write_text("\n".join(lines), encoding="utf-8", newline="\n")
    print(f"Advisor scripts: {n} of {len(seen)} advisors with triggers or an AI weight")


def history_values_blocks(items, key):
    """Blocks of KEY among the lines that count at the start (history_values flattens blocks)."""
    from hoi4_convert import live_items
    for k, v in live_items(items):
        if k == key and isinstance(v, list):
            yield v
        elif isinstance(v, list) and k not in ("if", "else", "else_if") and not re.fullmatch(r"\d+\.\d+\.\d+", str(k)):
            yield from history_values_blocks(v, key)


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--out", default=DEFAULT_OUT)
    a = ap.parse_args()
    hoi4 = Path(a.hoi4)
    tags = sorted(p.name.split(" - ")[0] for p in (hoi4 / "history" / "countries").glob("* - *.txt"))
    write_characters(hoi4, Path(a.out), tags, load_localisation(hoi4 / "localisation" / "english"))
