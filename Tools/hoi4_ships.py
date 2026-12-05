"""HOI4 ships (Man the Guns): hulls, modules, a design's stats and ship type, each country's history designs and its
1936 fleets, from the game files. Shared by Tools/hoi4_convert.py (common/hoi4_ship_designs.json5 and
common/hoi4_navy.json5) and the prototype Tools/prototypes/navy/ship_designs.py (checks there).

A design is a hull type (ship_hull_light_2) with a module in each slot. Its slots are the type's module_slots
(`module_slots = inherit`: its parent's, else its archetype's; one slot `= inherit` takes the parent's slot of that
name, `= other_slot` an earlier slot's). Its modules: the type's default_modules (archetype, then each parent, then
the type: later overrides), then the variant's own (`empty` clears a slot): create_equipment_variant inherits every
slot it doesn't name from its parent version, version 0 being the default variant.

Stats (HOI4 doesn't document the sums; approximately right is the goal, as for tanks):
  stat = (hull's + sum of the modules' add_stats) x (1 + sum of their multiply_stats)
  an add_average_stats stat (piercing; armour's HP) adds the mean of the modules giving it, not their sum (the
  hulls' own piercing is 0).
A design's ship type (its sub-unit: destroyer, light_cruiser, heavy_cruiser, battle_cruiser, battleship, carrier,
submarine...) is the highest-priority sub-unit that needs its hull's archetype (and, for battleships and
battlecruisers, one of the armour modules need_equipment_modules lists) and whose type is among the design's types:
the hull's `type`, plus every module's add_equipment_type (a heavy battery makes a cruiser hull a capital ship: a
heavy cruiser).
"""
from pathlib import Path

from hoi4_convert import parse_pdx, read_text, get, collect_blocks, active_oob_names

DEFAULT_HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")

STATS = ("max_strength", "max_organisation", "reliability", "naval_speed", "naval_range", "armor_value",
         "lg_attack", "lg_armor_piercing", "hg_attack", "hg_armor_piercing", "torpedo_attack", "sub_attack",
         "anti_air_attack", "surface_visibility", "sub_visibility", "surface_detection", "sub_detection",
         "carrier_size", "submarine_carrier_size", "fuel_consumption", "build_cost_ic", "manpower",
         "mines_planting", "mines_sweeping", "naval_weather_penalty_factor",
         "naval_light_gun_hit_chance_factor", "naval_heavy_gun_hit_chance_factor", "naval_torpedo_hit_chance_factor",
         "naval_torpedo_damage_reduction_factor", "naval_torpedo_enemy_critical_chance_factor",
         "carrier_surface_detection", "carrier_sub_detection", "convoy_raiding_coordination")


def num(v, d=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return d


def stats_of(items):
    return {k: num(v) for k, _, v in (items or []) if isinstance(k, str) and k in STATS and not isinstance(v, list)
            and num(v, None) is not None}


def tokens(items):
    if not isinstance(items, list):
        return [items] if items else []
    return [k if k else v for k, _, v in items if (k or v)]


class ShipData:
    def __init__(self, hoi4=DEFAULT_HOI4):
        self.hoi4 = hoi4
        units = hoi4 / "common" / "units"
        self.eq = {}
        for f in sorted((units / "equipment").glob("ship_hull_*.txt")):
            for top, _, block in parse_pdx(read_text(f)):
                if top == "equipments" and isinstance(block, list):
                    for name, _, body in block:
                        if isinstance(body, list):
                            self.eq[name] = body
        self.archetypes = {n for n, b in self.eq.items() if get(b, "is_archetype") == "yes"}
        self.modules = {}
        for top, _, block in parse_pdx(read_text(units / "equipment" / "modules" / "00_ship_modules.txt")):
            if top == "equipment_modules" and isinstance(block, list):
                for name, _, body in block:
                    if isinstance(body, list):
                        self.modules[name] = body
        # ship sub-units: what each needs (hull archetype, armour modules), its type, priority, organisation
        self.sub_units = {}
        for f in sorted(units.glob("*.txt")):
            for top, _, block in parse_pdx(read_text(f)):
                if top != "sub_units" or not isinstance(block, list):
                    continue
                for name, _, body in block:
                    if not isinstance(body, list):
                        continue
                    need = get(body, "need") or get(body, "need_equipment")
                    hulls = [k for k, _, _ in (need or [])] if isinstance(need, list) else []
                    if not any(h in self.archetypes for h in hulls):
                        continue
                    mods = get(body, "need_equipment_modules")
                    any_of = [k for k, _, _ in (get(mods, "any") or [])] if isinstance(mods, list) else []
                    self.sub_units[name] = {"hull": next(h for h in hulls if h in self.archetypes),
                                            "types": tokens(get(body, "type")), "modules": any_of,
                                            "priority": int(num(get(body, "priority"))),
                                            "organisation": num(get(body, "max_organisation")),
                                            "supply": num(get(body, "supply_consumption")),
                                            "hit_profile_mult": num(get(body, "hit_profile_mult"), 1.0)}
        self.tech_equipment, self.tech_modules = {}, {}
        for f in sorted((hoi4 / "common" / "technologies").glob("*.txt")):
            for top, _, block in parse_pdx(read_text(f)):
                for tech, _, body in (block if isinstance(block, list) else []):
                    if not isinstance(body, list):
                        continue
                    for k, _, v in body:
                        if k == "enable_equipments" and isinstance(v, list):
                            self.tech_equipment.setdefault(tech, []).extend(e for e in tokens(v) if e in self.eq)
                        elif k == "enable_equipment_modules" and isinstance(v, list):
                            self.tech_modules.setdefault(tech, []).extend(m for m in tokens(v) if m in self.modules)
        # modules a special project unlocks (ship_radar_1): never from a technology, and not there by default
        self.project_modules = set()
        for f in sorted((hoi4 / "common" / "special_projects").rglob("*.txt")):
            def scan(items):
                for k, _, v in items if isinstance(items, list) else []:
                    if k == "enable_equipment_modules" and isinstance(v, list):
                        self.project_modules.update(m for m in tokens(v) if m in self.modules)
                    elif isinstance(v, list):
                        scan(v)
            scan(parse_pdx(read_text(f)))

    # ---- types ------------------------------------------------------------------------------------------------

    def archetype(self, t):
        return t if t in self.archetypes else get(self.eq.get(t, []), "archetype")

    def chain(self, t):
        """The type's ancestry, oldest first: archetype, parents, the type."""
        out, seen = [], set()
        while t and t not in seen and t in self.eq:
            seen.add(t)
            out.append(t)
            t = get(self.eq[t], "parent")
        arch = self.archetype(out[0]) if out else None
        if arch and arch not in out:
            out.append(arch)
        return out[::-1]

    def slots(self, t):
        """{slot: (required, [categories])} of the type."""
        def own(x):
            ms = get(self.eq.get(x, []), "module_slots")
            return ms
        def resolve(x):
            ms = own(x)
            if ms == "inherit" or ms is None:
                p = get(self.eq.get(x, []), "parent") or (self.archetype(x) if x != self.archetype(x) else None)
                return resolve(p) if p else {}
            parent = None
            out = {}
            for slot, _, body in ms:
                if body == "inherit":
                    if parent is None:
                        p = get(self.eq.get(x, []), "parent") or self.archetype(x)
                        parent = resolve(p) if p and p != x else {}
                    if slot in parent:
                        out[slot] = parent[slot]
                elif isinstance(body, str):
                    if body in out:
                        out[slot] = out[body]
                elif isinstance(body, list):
                    out[slot] = (get(body, "required") == "yes", tokens(get(body, "allowed_module_categories")))
            return out
        return resolve(t)

    def default_modules(self, t):
        out = {}
        for x in self.chain(t):
            for k, _, v in (get(self.eq[x], "default_modules") or []):
                out[k] = v
        return {k: v for k, v in out.items() if v != "empty"}

    def base_stats(self, t):
        st = {}
        for x in self.chain(t):
            st.update(stats_of(self.eq[x]))
        return st

    def hull_type(self, t):
        """The hull's own ship types (the nearest in its ancestry that says)."""
        for x in reversed(self.chain(t)):
            ty = get(self.eq[x], "type")
            if ty:
                return tokens(ty)
        return []

    def resources(self, t):
        for x in reversed(self.chain(t)):
            r = get(self.eq[x], "resources")
            if isinstance(r, list):
                return {k: num(v) for k, _, v in r}
        return {}

    def year(self, t):
        return int(num(get(self.eq.get(t, []), "year")))

    def dominance(self, t):
        for x in reversed(self.chain(t)):
            d = get(self.eq[x], "naval_dominance_factor")
            if d is not None:
                return num(d)
        return 0.0

    # ---- one design -------------------------------------------------------------------------------------------

    def design_modules(self, t, own):
        mods = self.default_modules(t)
        for k, v in (own or {}).items():
            if v == "empty":
                mods.pop(k, None)
            else:
                mods[k] = v
        slots = self.slots(t)
        return {k: v for k, v in mods.items() if k in slots and v in self.modules}

    def stats(self, t, modules):
        st = self.base_stats(t)
        mult, avg = {}, {}
        for m in modules.values():
            body = self.modules.get(m, [])
            for k, v in stats_of(get(body, "add_stats")).items():
                st[k] = st.get(k, 0) + v
            for k, v in stats_of(get(body, "multiply_stats")).items():
                mult[k] = mult.get(k, 0) + v
            for k, v in stats_of(get(body, "add_average_stats")).items():
                avg.setdefault(k, []).append(v)
            if get(body, "manpower") is not None:
                st["manpower"] = st.get("manpower", 0) + num(get(body, "manpower"))
        for k, vs in avg.items():  # added to the hull's own value (0 for piercing; armour adds HP this way)
            st[k] = st.get(k, 0) + sum(vs) / len(vs)
        return {k: v * (1 + mult.get(k, 0)) for k, v in st.items()}

    def types(self, t, modules):
        out = set(self.hull_type(t))
        for m in modules.values():
            for k, _, v in self.modules.get(m, []):
                if k == "add_equipment_type":
                    out.add(v)
        return out

    def ship_type(self, t, modules):
        """The design's sub-unit (see the module docstring); None when no sub-unit takes it."""
        arch, types, mods = self.archetype(t), self.types(t, modules), set(modules.values())
        best = None
        for name, s in self.sub_units.items():
            if s["hull"] != arch or not (set(s["types"]) & types):
                continue
            if s["modules"] and not (set(s["modules"]) & mods):
                continue
            if best is None or s["priority"] > self.sub_units[best]["priority"]:
                best = name
        return best

    def unlocked(self, known):
        types = {e for t in known for e in self.tech_equipment.get(t, [])}
        modules = {m for t in known for m in self.tech_modules.get(t, [])}
        return types, modules


# ---- designs ------------------------------------------------------------------------------------------------------

KEEP = ("max_strength", "reliability", "naval_speed", "naval_range", "armor_value", "lg_attack", "lg_armor_piercing",
        "hg_attack", "hg_armor_piercing", "torpedo_attack", "sub_attack", "anti_air_attack", "surface_visibility",
        "sub_visibility", "surface_detection", "sub_detection", "carrier_size", "fuel_consumption", "build_cost_ic",
        "manpower", "mines_planting", "mines_sweeping", "naval_weather_penalty_factor",
        "naval_light_gun_hit_chance_factor", "naval_heavy_gun_hit_chance_factor", "naval_torpedo_hit_chance_factor",
        "naval_torpedo_damage_reduction_factor", "naval_torpedo_enemy_critical_chance_factor")


class Designs:
    """Every country's ship designs: its history variants (id "TAG:name") and, for a hull a ship uses without
    a version name, the hull's default design ("TAG:hull")."""

    def __init__(self, data):
        self.data = data
        self.all = {}

    def add(self, tag, name, t, own_modules, obsolete=False, name_group=None):
        did = f"{tag}:{name}"
        if did in self.all:
            return did
        mods = self.data.design_modules(t, own_modules)
        st = self.data.stats(t, mods)
        kind = self.data.ship_type(t, mods)
        sub = self.data.sub_units.get(kind, {})
        self.all[did] = {"tag": tag, "name": name, "hull": t, "archetype": self.data.archetype(t),
                         "year": self.data.year(t), "ship_type": kind, "obsolete": obsolete, "name_group": name_group,
                         "modules": mods, "dominance": self.data.dominance(t),
                         "resources": self.data.resources(t),
                         "organisation": sub.get("organisation", 0), "supply": sub.get("supply", 0),
                         "stats": {k: round(st[k], 4) for k in KEEP if st.get(k)}}
        return did

    def default(self, tag, t):
        return self.add(tag, t, t, {})

    def history(self, tag, root):
        out = []
        for v in collect_blocks(root, "create_equipment_variant", []):
            t = get(v, "type")
            if self.data.archetype(t) not in self.data.archetypes or not get(v, "name"):
                continue
            own = {k: m for k, _, m in (get(v, "modules") or [])}
            out.append(self.add(tag, get(v, "name"), t, own, get(v, "obsolete") == "yes", get(v, "name_group")))
        return out


def load_name_groups(hoi4):
    """Ship name groups: {group: {"ordered": {n: name}, "fallback": "Z %d"}} (common/units/names_ships)."""
    out = {}
    for f in sorted((hoi4 / "common" / "units" / "names_ships").glob("*.txt")):
        for name, _, body in parse_pdx(read_text(f)):
            if not isinstance(body, list):
                continue
            ordered = {}
            for n, _, v in (get(body, "ordered") or []):
                first = tokens(v)
                if first:
                    ordered[int(num(n))] = first[0]
            out[name] = {"ordered": ordered, "fallback": get(body, "fallback_name"),
                         "unique": tokens(get(body, "unique")), "types": tokens(get(body, "ship_types")),
                         "countries": tokens(get(body, "for_countries"))}
    return out


def naval_oob_name(country_root):
    """The naval OOB the country's history runs with the DLC we count as owned (set_naval_oob)."""
    found = []
    active_oob_names(country_root, found, keys=("set_naval_oob", "naval_oob"))
    return found[-1] if found else None


def fleets(data, designs, names, tag, root):
    """The OOB's fleets: [{name, base, task_forces: [{name, location, ships: [...]}]}]. A ship: name, ship type
    (`definition`), design id, hull, experience factor, pride of the fleet. A ship's design is its owner's variant of
    that version name, else its hull's default design of the owner."""
    out = []
    for fleet in collect_blocks(root, "fleet", []):
        tfs = []
        for tf in [v for k, _, v in fleet if k == "task_force" and isinstance(v, list)]:
            ships = []
            for s in [v for k, _, v in tf if k == "ship" and isinstance(v, list)]:
                eq = get(s, "equipment") or []
                if not eq:
                    continue
                hull, _, spec = eq[0]
                if hull not in data.eq:
                    continue
                owner = get(spec, "owner") or tag
                version = get(spec, "version_name")
                did = f"{owner}:{version}" if version and f"{owner}:{version}" in designs.all else designs.default(owner, hull)
                name = get(s, "name")
                if name is None and get(s, "ordered_name") is not None:
                    group = names.get(designs.all[did].get("name_group") or "", {})
                    n = int(num(get(s, "ordered_name")))
                    name = group.get("ordered", {}).get(n) or ((group.get("fallback") or "%d").replace("%d", str(n)))
                ships.append({"name": name or "", "definition": get(s, "definition"), "design": did, "hull": hull,
                              "experience": num(get(s, "start_experience_factor")),
                              "pride": get(s, "pride_of_the_fleet") == "yes"})
            tfs.append({"name": get(tf, "name"), "location": int(num(get(tf, "location") or get(tf, "base"))),
                        "ships": ships})
        out.append({"name": get(fleet, "name"), "base": int(num(get(fleet, "naval_base"))), "task_forces": tfs})
    return out


# ---- production -------------------------------------------------------------------------------------------------

def naval_lines(data, designs, tag, root):
    """The naval OOB's ships under construction (add_equipment_production of a ship hull): [{design, requested,
    progress (0..1 of one ship), amount}]. The line builds the creator's variant of that version name, else the
    hull's default design of the creator."""
    out = []
    for p in collect_blocks(root, "add_equipment_production", []):
        eq = get(p, "equipment")
        hull = get(eq, "type") if isinstance(eq, list) else None
        if hull not in data.eq or data.archetype(hull) not in data.archetypes:
            continue
        creator = (get(eq, "creator") or tag).strip('"')
        version = get(eq, "version_name")
        did = f"{creator}:{version}" if version and f"{creator}:{version}" in designs.all else designs.default(creator, hull)
        out.append({"design": did, "requested": int(num(get(p, "requested_factories"), 1)),
                    "progress": num(get(p, "progress")), "amount": int(num(get(p, "amount"), 1))})
    return out


def ai_groups(data, pdx_json, priority_json):
    """common/ai_equipment's naval design groups (category = naval): roles, who may use them, priority, and each
    design's priority, enable, target (hull, per-slot module specs, match value), required modules and allowed
    modules. A slot spec is [slot, op, want]: want a module, a module category, "empty" or {"any_of": [...]};
    op "=", or ">" / "<" (a module of that category newer / older than want)."""
    out = []
    for f in sorted((data.hoi4 / "common" / "ai_equipment").glob("*.txt")):
        for group, _, body in parse_pdx(read_text(f)):
            if not isinstance(body, list) or get(body, "category") != "naval":
                continue
            designs = []
            for name, _, spec in body:
                if not isinstance(spec, list) or get(spec, "target_variant") is None:
                    continue
                tv = get(spec, "target_variant")
                if data.archetype(get(tv, "type")) not in data.archetypes:
                    continue
                mods = []
                for slot, op, want in (get(tv, "modules") or []):
                    if isinstance(want, list):
                        any_of = tokens(get(want, "any_of")) if get(want, "any_of") else None
                        mod = next(((o, v) for k, o, v in want if k == "module"), None)
                        mods.append([slot, op, {"any_of": any_of} if any_of else {"module": mod[1]} if mod else {}])
                    else:
                        mods.append([slot, op, want])
                needs = [v for k, _, v in (get(spec, "requirements") or []) if k == "module"]
                designs.append({"name": name, "priority": priority_json(get(spec, "priority")),
                                "enable": pdx_json(get(spec, "enable")) if get(spec, "enable") is not None else None,
                                "type": get(tv, "type"), "match": num(get(tv, "match_value")), "modules": mods,
                                "requires": needs, "allowed": tokens(get(spec, "allowed_modules"))})
            if designs:
                out.append({"group": group, "roles": tokens(get(body, "roles")), "blocked": tokens(get(body, "blocked_for")),
                            "available": tokens(get(body, "available_for")), "priority": priority_json(get(body, "priority")),
                            "designs": designs})
    return out


def name_groups_for(groups, tags):
    """The ship name groups a country can use: its own (for_countries) and the generic ones (no for_countries)."""
    return {n: g for n, g in groups.items() if not g["countries"] or set(g["countries"]) & set(tags)}
