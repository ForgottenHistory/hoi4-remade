"""HOI4 diplomacy data for the game: common/hoi4_diplomacy.json5. Used by Tools/hoi4_convert.py.

    python Tools/hoi4_diplomacy.py [--hoi4 "<HOI4 install>"] [--out Hoi4Data] [--check RECORDING]

The file has the rules and the 1936 start (Docs/diplomacy.md):
- defines: the NDiplomacy numbers the game uses (justification, tension, guarantees, pacts, factions).
- ideologies: per ideology group its rules (can_declare_war_on_same_ideology, can_guarantee_other_ideologies...),
  war_impact_on_world_tension, faction_impact_on_world_tension, the tension thresholds of its `modifiers` block
  (generate_wargoal_tension, join_faction_tension, guarantee_tension...) and its generic faction names.
- wargoals: per war goal type (common/wargoals) its justification cost (base, per_state), expire (months), threat,
  whether only scripts give it (`allowed = { always = no }`) and what it takes (states, puppet, annex...).
- autonomy: the autonomy levels (common/autonomous_states): is_puppet, min_freedom_level, default.
- opinion: the opinion modifier types (common/opinion_modifiers): value, decay (a month), days (timed), trade.
- faction_templates: template -> its localised name; faction_names: the names scripts give factions (create_faction,
  set_faction_name, a template's name), localised. War goal types and opinion modifiers carry their names too.
- start: what history/countries sets up at the start (the lines that count at the 1936 start: live_items, our DLC):
  factions (template, name, leader, members), subjects (overlord, subject, autonomy, freedom), guarantees,
  non-aggression pacts and military access (each [a, b]: a guarantees / pacts with / gives access to b), wars
  (attacker, defender, goal), war goals held (holder, target, type), opinion modifiers (from, to, modifier: from's
  opinion of to), and countries with set_rule changes (can_create_factions, can_join_factions...).
  Subjects are not listed as faction members unless the history adds them: the game puts a subject in its
  overlord's faction at load, as HOI4 does (the British colonies are in the Allies that way).
  A `TAG = { ... }` block inside a country's history runs its lines as that country.
--check prints the start beside the `start` rows of a reference recording's diplomacy.tsv
(D:/Stuff/Coding/hoi4/hoi4-recorder/recordings/<name>).
"""
import argparse
import json
import re
from pathlib import Path

from hoi4_convert import (DEFAULT_HOI4, DEFAULT_OUT, IDEOLOGIES, get, get_all, live_items, load_localisation,
                          parse_pdx, read_text, values)

# NDefines.NDiplomacy (and the AI's) keys the game reads, by their names in common/defines/00_defines.lua
DEFINES = [
    "BASE_GENERATE_WARGOAL_DAILY_PP", "WARGOAL_VERSUS_MAJOR_AT_WAR_REDUCTION", "WARGOAL_WORLD_TENSION_REDUCTION",
    "MIN_WARGOAL_JUSTIFY_COST", "WARGOAL_PER_JUSTIFY_AND_WAR_COST_FACTOR", "WARGOAL_THREAT_MAX_TIME_RATIO",
    "WARGOAL_JUSTIFY_TENSION_FROM_PRODUCTION",
    "TENSION_NO_CB_WAR", "TENSION_CB_WAR", "TENSION_FACTION_JOIN", "TENSION_JOIN_ATTACKER", "TENSION_GUARANTEE",
    "TENSION_ANNEX_NO_CLAIM", "TENSION_ANNEX_CLAIM", "TENSION_ANNEX_CORE", "TENSION_SIZE_FACTOR",
    "GUARANTEE_COST", "REVOKE_GUARANTEE_COST", "NAP_EXPIRY_MONTHS", "NAP_UNBREAKABLE_MONTHS", "NAP_FORCE_BALANCE_RULE_MONTHS",
    "NAP_BREAK_FORCE_BALANCE_1", "NAP_BREAK_FORCE_BALANCE_2", "NAP_BREAK_FORCE_BALANCE_3",
    "JOINING_NAP_WAR_PENALTY", "BREAKING_GUARANTEE_PENALTY",
    "TRUCE_PERIOD_AFTER_KICKING_FROM_FACTION", "NUM_DAYS_TO_ENABLE_KICKING_NEW_MEMBERS_OF_FACTION",
    "NUM_DAYS_TO_ENABLE_REINVITE_KICKED_NATIONS", "BASE_NEGATIVE_OPINION_AFTER_BEING_KICKED",
    "IDEOLOGY_JOIN_FACTION_MIN_LEVEL", "JOIN_FACTION_LIMIT_CHANGE_AT_WAR", "MAX_OPINION_VALUE", "MIN_OPINION_VALUE",
    "BASE_IMPROVE_RELATION_COST", "AUTONOMY_FREEDOM_FROM_CAPITULATE",
    "DIPLOMACY_CREATE_FACTION_FACTOR", "DIPLOMACY_FACTION_WRONG_IDEOLOGY_PENALTY", "DIPLOMACY_FACTION_SAME_IDEOLOGY_MAJOR",
    "DIPLOMACY_FACTION_NEUTRALITY_PENALTY", "DIPLOMACY_FACTION_GLOBAL_TENSION_FACTOR", "DIPLOMACY_FACTION_WAR_RELUCTANCE",
    "DIPLOMACY_FACTION_PLAYER_JOIN",
]

# ideology rules the game reads (common/ideologies rules = { ... })
RULES = ["can_declare_war_on_same_ideology", "can_only_justify_war_on_threat_country", "can_guarantee_other_ideologies",
         "can_puppet", "can_send_volunteers", "can_force_government", "can_lower_tension"]
# the tension thresholds and other diplomacy keys of an ideology's modifiers block
TENSION_KEYS = ["generate_wargoal_tension", "join_faction_tension", "guarantee_tension", "lend_lease_tension",
                "send_volunteers_tension"]


def read_defines(hoi4: Path):
    text = read_text(hoi4 / "common" / "defines" / "00_defines.lua")
    out = {}
    for key in DEFINES:
        m = re.search(r"^\s*" + key + r"\s*=\s*(-?[0-9.]+)", text, re.M)
        if m:
            out[key] = float(m.group(1))
    return out


def number(v, default=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return default


def read_ideologies(hoi4: Path, loc):
    out = {}
    for f in sorted((hoi4 / "common" / "ideologies").glob("*.txt")):
        for group, _, body in get(parse_pdx(read_text(f)), "ideologies", []) or []:
            if group not in IDEOLOGIES or not isinstance(body, list):
                continue
            rules = get(body, "rules", []) or []
            mods = get(body, "modifiers", []) or []
            names = [loc.get(n, n) for n in values(get(body, "dynamic_faction_names", []) or [])]
            out[group] = {
                "rules": {r: get(rules, r) == "yes" for r in RULES if get(rules, r) is not None},
                "war_impact": number(get(body, "war_impact_on_world_tension"), 1.0),
                "faction_impact": number(get(body, "faction_impact_on_world_tension"), 1.0),
                "modifiers": {k: number(get(mods, k)) for k in TENSION_KEYS if get(mods, k) is not None},
                "faction_names": names,
            }
    return out


def read_wargoals(hoi4: Path, loc):
    out = {}
    for f in sorted((hoi4 / "common" / "wargoals").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "wargoal_types", []) or []:
            if not isinstance(body, list):
                continue
            allowed = get(body, "allowed", []) or []
            takes = [k for k in ("take_states", "puppet", "annex", "force_government", "liberate", "release_puppet")
                     if get(body, k) is not None]
            out[name] = {"name": loc.get(name, name), "base": number(get(body, "generate_base_cost")),
                         "per_state": number(get(body, "generate_per_state_cost")),
                         "expire": number(get(body, "expire")), "threat": number(get(body, "threat")),
                         "script_only": get(allowed, "always") == "no", "takes": takes}
    return out


def read_autonomy(hoi4: Path):
    out = {}
    for f in sorted((hoi4 / "common" / "autonomous_states").glob("*.txt")):
        for key, _, body in parse_pdx(read_text(f)):
            if key != "autonomy_state" or not isinstance(body, list) or not get(body, "id"):
                continue
            out[get(body, "id")] = {"puppet": get(body, "is_puppet") == "yes",
                                    "min_freedom": number(get(body, "min_freedom_level")),
                                    "default": get(body, "default") == "yes"}
    return out


def read_opinion(hoi4: Path, loc):
    out = {}
    for f in sorted((hoi4 / "common" / "opinion_modifiers").glob("*.txt")):
        for name, _, body in get(parse_pdx(read_text(f)), "opinion_modifiers", []) or []:
            if not isinstance(body, list) or name is None:
                continue
            e = {"value": number(get(body, "value"))}
            if name in loc:
                e["name"] = loc[name]
            if get(body, "decay") is not None:
                e["decay"] = number(get(body, "decay"))
            days = number(get(body, "days")) + 30 * number(get(body, "months")) + 365 * number(get(body, "years"))
            if days > 0:
                e["days"] = days
            if get(body, "trade") == "yes":
                e["trade"] = True
            for k in ("min_trust", "max_trust"):
                if get(body, k) is not None:
                    e[k] = number(get(body, k))
            out[name] = e
    return out


def read_templates(hoi4: Path, loc):
    out = {}
    for f in sorted((hoi4 / "common" / "factions" / "templates").glob("*.txt")):
        for name, _, body in parse_pdx(read_text(f)):
            if isinstance(body, list) and get(body, "name"):
                out[name] = loc.get(get(body, "name"), get(body, "name"))
    return out


class Start:
    """What the history files set up, in the order they run."""

    def __init__(self, tags, templates, loc):
        self.tags = tags
        self.templates = templates
        self.loc = loc
        self.factions = {}          # leader -> {"template", "name", "leader", "members"}
        self.subjects = {}          # subject -> {"overlord", "subject", "autonomy", "freedom"}
        self.guarantees = set()     # (guarantor, guaranteed)
        self.pacts = set()          # (a, b), a < b
        self.access = set()         # (granter, recipient)
        self.wars = []
        self.wargoals = []
        self.opinion = []
        self.rules = {}             # tag -> {rule: bool}

    def tag(self, v, scope):
        if not isinstance(v, str):
            return None
        v = v.strip('"')
        if v in ("ROOT", "THIS"):
            return scope
        return v if v in self.tags else None

    def run(self, items, scope):
        for k, v in live_items(items):
            if not isinstance(k, str):
                continue
            if k in self.tags and isinstance(v, list):   # TAG = { ... }: its lines as that country
                self.run(v, k)
                continue
            if k.lower() in ("if", "else", "else_if") or re.fullmatch(r"\d+\.\d+\.\d+", k):
                self.run([x for x in v if x[0] != "limit"] if isinstance(v, list) else [], scope)
                continue
            self.effect(k, v, scope)

    def faction_of(self, tag):
        for f in self.factions.values():
            if tag in f["members"]:
                return f
        return None

    def effect(self, k, v, scope):
        if k == "create_faction_from_template" and isinstance(v, str):
            self.factions[scope] = {"template": v, "name": self.templates.get(v, v), "leader": scope, "members": [scope]}
        elif k == "create_faction" and isinstance(v, str):
            self.factions[scope] = {"template": None, "name": self.loc.get(v, v), "leader": scope, "members": [scope]}
        elif k == "add_to_faction":
            other = self.tag(v, scope)
            f = self.factions.get(scope)
            if other and f and other not in f["members"]:
                old = self.faction_of(other)
                if old:
                    old["members"].remove(other)
                f["members"].append(other)
        elif k == "puppet":
            other = self.tag(v if isinstance(v, str) else get(v, "target"), scope)
            if other:
                self.subjects[other] = {"overlord": scope, "subject": other, "autonomy": "autonomy_puppet"}
        elif k == "set_autonomy" and isinstance(v, list):
            other = self.tag(get(v, "target"), scope)
            if other:
                e = {"overlord": scope, "subject": other, "autonomy": get(v, "autonomous_state") or "autonomy_puppet"}
                if get(v, "freedom_level") is not None:
                    e["freedom"] = number(get(v, "freedom_level"))
                self.subjects[other] = e
        elif k == "release" or k == "end_puppet":
            other = self.tag(v, scope)
            if other in self.subjects and self.subjects[other]["overlord"] == scope:
                del self.subjects[other]
        elif k == "give_guarantee":
            other = self.tag(v, scope)
            if other:
                self.guarantees.add((scope, other))
        elif k == "give_military_access":
            other = self.tag(v, scope)
            if other:
                self.access.add((scope, other))
        elif k == "diplomatic_relation" and isinstance(v, list):
            other = self.tag(get(v, "country"), scope)
            relation = (get(v, "relation") or "").lower()
            active = get(v, "active", "yes") != "no"
            if not other:
                return
            pair = {"non_aggression_pact": (min(scope, other), max(scope, other)), "guarantee": (scope, other),
                    "military_access": (scope, other)}.get(relation)
            target = {"non_aggression_pact": self.pacts, "guarantee": self.guarantees,
                      "military_access": self.access}.get(relation)
            if target is None:
                return
            (target.add if active else target.discard)(pair)
        elif k == "declare_war_on" and isinstance(v, list):
            other = self.tag(get(v, "target"), scope)
            if other:
                self.wars.append({"attacker": scope, "defender": other, "goal": get(v, "type") or "annex_everything"})
                self.wargoals.append({"holder": scope, "target": other, "type": get(v, "type") or "annex_everything"})
        elif k == "create_wargoal" and isinstance(v, list):
            other = self.tag(get(v, "target"), scope)
            if other:
                self.wargoals.append({"holder": scope, "target": other, "type": get(v, "type") or "take_state"})
        elif k in ("add_opinion_modifier", "reverse_add_opinion_modifier") and isinstance(v, list):
            other = self.tag(get(v, "target"), scope)
            if other and get(v, "modifier"):
                a, b = (scope, other) if k == "add_opinion_modifier" else (other, scope)
                self.opinion.append({"from": a, "to": b, "modifier": get(v, "modifier")})
        elif k == "set_rule" and isinstance(v, list):
            for rule, _, value in v:
                if isinstance(rule, str) and value in ("yes", "no"):
                    self.rules.setdefault(scope, {})[rule] = value == "yes"

    def json(self):
        factions = sorted(self.factions.values(), key=lambda f: f["leader"])
        for f in factions:
            f["members"] = [f["leader"]] + sorted(m for m in f["members"] if m != f["leader"])
        return {"factions": factions,
                "subjects": [self.subjects[s] for s in sorted(self.subjects)],
                "guarantees": sorted(list(p) for p in self.guarantees),
                "pacts": sorted(list(p) for p in self.pacts),
                "access": sorted(list(p) for p in self.access),
                "wars": self.wars, "wargoals": self.wargoals,
                "opinion": self.opinion,
                "rules": {t: self.rules[t] for t in sorted(self.rules)}}


def read_start(hoi4: Path, tags, templates, loc):
    start = Start(set(tags), templates, loc)
    for tag in sorted(tags):
        files = sorted((hoi4 / "history" / "countries").glob(f"{tag} - *.txt"))
        if files:
            start.run(parse_pdx(read_text(files[0])), tag)
    return start.json()


def read_faction_names(hoi4: Path, loc):
    """The names scripts give factions (create_faction = KEY, set_faction_name = KEY, a template's name = KEY in
    create_faction_from_template) across history, focuses, events and decisions: {key: localised name}."""
    keys = set()
    dirs = [hoi4 / "history" / "countries", hoi4 / "common" / "national_focus", hoi4 / "events", hoi4 / "common" / "decisions",
            hoi4 / "common" / "scripted_effects"]
    for d in dirs:
        for f in sorted(d.rglob("*.txt")):
            text = read_text(f)
            keys.update(re.findall(r'\b(?:create_faction|set_faction_name)\s*=\s*"?([A-Za-z0-9_]+)', text))
            for block in re.findall(r'create_faction_from_template\s*=\s*\{([^}]*)\}', text):
                m = re.search(r'\bname\s*=\s*"?([A-Za-z0-9_]+)', block)
                if m:
                    keys.add(m.group(1))
    return {k: loc[k] for k in sorted(keys) if k in loc}


def write_diplomacy(hoi4: Path, out: Path, tags, loc=None):
    loc = loc if loc is not None else load_localisation(hoi4 / "localisation" / "english")
    templates = read_templates(hoi4, loc)
    data = {"defines": read_defines(hoi4), "ideologies": read_ideologies(hoi4, loc), "wargoals": read_wargoals(hoi4, loc),
            "autonomy": read_autonomy(hoi4), "opinion": read_opinion(hoi4, loc), "faction_templates": templates,
            "faction_names": read_faction_names(hoi4, loc),
            "start": read_start(hoi4, tags, templates, loc)}
    (out / "common").mkdir(parents=True, exist_ok=True)
    lines = ["// Generated by hoi4_diplomacy.py (hoi4_convert.py) from common/defines, ideologies, wargoals,",
             "// autonomous_states, opinion_modifiers, factions/templates and history/countries. See Docs/diplomacy.md", "{"]
    for k, v in data.items():
        if k == "start":
            lines.append("  start: {")
            for sk, sv in v.items():
                lines.append(f"    {sk}: {json.dumps(sv, ensure_ascii=False)},")
            lines.append("  },")
        else:
            lines.append(f"  {k}: {json.dumps(v, ensure_ascii=False)},")
    lines.append("}")
    (out / "common" / "hoi4_diplomacy.json5").write_text("\n".join(lines) + "\n", encoding="utf-8")
    s = data["start"]
    print(f"Diplomacy: {len(s['factions'])} factions, {len(s['subjects'])} subjects, {len(s['guarantees'])} guarantees, "
          f"{len(s['pacts'])} pacts, {len(s['access'])} access, {len(s['wars'])} wars, {len(data['wargoals'])} war goal types, "
          f"{len(data['opinion'])} opinion modifiers")
    return data


def check(data, recording: Path):
    """Our start beside the reference recording's start rows (factions, puppets, guarantees, wars, war goals)."""
    rows = [l.rstrip("\n").split("\t") for l in open(recording / "diplomacy.tsv", encoding="utf-8")][1:]
    ref = {"faction": set(), "puppet": set(), "guarantee": set(), "military_access": set(), "war_relation": set(),
           "wargoal": set()}
    for r in rows:
        if len(r) < 7 or r[1] != "start":
            continue
        country, kind, partner, key, value = r[2], r[3], r[4], r[5], r[6]
        if kind == "faction":
            ref["faction"].add((country, partner))
        elif kind == "wargoal":
            ref["wargoal"].add((country, partner, key))
        elif kind == "pact" and key in ref:
            a, b = value.split(" ")[0].split(">")
            ref[key].add((a, b, value.split(" ")[-1]) if key == "puppet" else (a, b))
    s = data["start"]
    # a subject is in its overlord's faction (the game does this at load, as HOI4 does)
    member = {m: f["leader"] for f in s["factions"] for m in f["members"]}
    for e in s["subjects"]:
        if e["overlord"] in member:
            member.setdefault(e["subject"], member[e["overlord"]])
    ours = {"faction": set(member.items()),
            "puppet": {(e["overlord"], e["subject"], e["autonomy"]) for e in s["subjects"]},
            "guarantee": {tuple(p) for p in s["guarantees"]},
            "military_access": {tuple(p) for p in s["access"]},
            "war_relation": {(w["attacker"], w["defender"]) for w in s["wars"]},
            "wargoal": {(w["holder"], w["target"], w["type"]) for w in s["wargoals"]}}
    for k in ref:
        missing, extra = sorted(ref[k] - ours[k]), sorted(ours[k] - ref[k])
        print(f"{k}: reference {len(ref[k])}, ours {len(ours[k])}"
              + (f"\n  missing {missing}" if missing else "") + (f"\n  extra {extra}" if extra else ""))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--out", default=str(DEFAULT_OUT))
    ap.add_argument("--check", help="a reference recording directory with diplomacy.tsv")
    a = ap.parse_args()
    hoi4 = Path(a.hoi4)
    tags = []
    for line in read_text(hoi4 / "common" / "country_tags" / "00_countries.txt").splitlines():
        m = re.match(r'^\s*([A-Z0-9]{3})\s*=\s*"([^"]+)"', line)
        if m:
            tags.append(m.group(1))
    data = write_diplomacy(hoi4, Path(a.out), tags)
    if a.check:
        check(data, Path(a.check))


if __name__ == "__main__":
    main()
