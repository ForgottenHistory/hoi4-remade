"""Naval production and the AI's ship designs, checked against real HOI4.

    python Tools/prototypes/navy/naval_production.py [TAG ...] [--days N] [--ref RECORDING]

Production (NDefines.NProduction; the real game's daily country blocks, reference workspace recording meme_ger):
  - a country's dockyards are the dockyard buildings of the states it owns;
  - lines take dockyards in order, each up to its requested number, at most DEFAULT_MAX_NAV_FACTORIES_PER_LINE 10
    (convoys 15, capital ships 5: battleships, battlecruisers and carriers here);
  - each dockyard gives POWERED_FACTORY_SPEED_NAV 2.5 IC a day x (1 + industrial_capacity_dockyard). Naval lines have
    no production efficiency: the real game's naval lines show 100% in every slot from the first day (its military
    lines start lower), so a dockyard always gives its full output;
  - a ship comes out when the line's progress reaches the design's build_cost_ic; the rest carries over; a line of
    `amount` ships ends after the last. The 1936 lines (the naval OOB's add_equipment_production) start with their
    `progress` (a fraction of one ship): Germany's first Type II line at 0.75 x 440 shows 332.935 after one day.
  Checked: day one's output per dockyard and every line's progress after it, against the recording.

AI designs (common/ai_equipment's naval groups, like the tank AI of Hoi4TankDesigns):
  - per role, the enabled design of the highest priority (group priority x design priority, their modifiers'
    triggers) it can build, then match value;
  - the target's hull must be unlocked; each slot's spec picks a module: a module itself (when unlocked, else the
    newest of its category), a category's newest unlocked module, "empty", any_of's first that fits; "> m" a
    module of m's category newer than m, "< m" older; the required modules must be in; then the empty slots take
    the allowed modules in their order;
  - "newest" is the year of the technology that unlocks a module (modules no technology unlocks: year 0), then
    its number.
  Checked: the designs the real AI made in the reference recordings (equipment_designs.tsv), with the country's
  1936 technologies plus the one that unlocks the design's hull.
"""
import csv
import sys
from collections import Counter, defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT))
import hoi4_ships as hs  # noqa: E402
from hoi4_convert import parse_pdx, read_text, pdx_json, tech_ai  # noqa: E402
from hoi4_modifiers import country_modifiers  # noqa: E402
from manpower_pools import json5  # noqa: E402

DATA = ROOT.parent / "Hoi4Data"
REF = Path(r"D:\Stuff\Coding\hoi4\hoi4-recorder\recordings")
MAJORS = {"GER", "ENG", "FRA", "ITA", "JAP", "USA", "SOV"}
SPEED_NAV = 2.5
CAP_DEFAULT, CAP_CONVOY, CAP_CAPITAL = 10, 15, 5
CAPITAL_TYPES = {"battleship", "battle_cruiser", "carrier"}
FILL = "--fill" in sys.argv          # fill the slots the target leaves out from allowed_modules (tested: worse)
AT_LEAST = "--at-least" in sys.argv  # a named module as "it or newer" (tested: 141 against 155 exact)
MODDED = {"kaiserredux1"}            # recordings of a mod: its tags and designs aren't vanilla's


# ---- production ---------------------------------------------------------------------------------------------------

def dockyards_by_owner():
    states = json5(DATA / "map" / "hoi4_state_data.json5")["states"]
    out = Counter()
    for s in states.values():
        out[s.get("owner")] += s.get("buildings", {}).get("dockyard", 0)
    return out


def line_cap(design):
    if design.get("ship_type") == "convoy":
        return CAP_CONVOY
    return CAP_CAPITAL if design.get("ship_type") in CAPITAL_TYPES else CAP_DEFAULT


def simulate(lines, designs, dockyards, per_dockyard, days):
    """Each day the lines take dockyards in order; returns [(day, design)] of finished ships and the lines' progress
    (IC) after each day."""
    lines = [dict(l, ic=l["progress"] * designs[l["design"]]["stats"]["build_cost_ic"]) for l in lines]
    done, after = [], []
    for day in range(1, days + 1):
        free = dockyards
        for l in lines:
            if l["amount"] <= 0:
                continue
            d = designs[l["design"]]
            n = min(l["requested"], line_cap(d), free)
            free -= n
            l["ic"] += n * per_dockyard
            cost = d["stats"]["build_cost_ic"]
            while l["amount"] > 0 and l["ic"] >= cost:
                l["ic"] -= cost
                l["amount"] -= 1
                done.append((day, l["design"]))
            if l["amount"] <= 0:
                l["ic"] = 0
        after.append([round(l["ic"], 3) for l in lines])
    return done, after


def ref_lines(rec, date):
    """A recording's naval lines on a day (country/DATE.txt.gz): [(produced, cost, active, speed, amount)]."""
    import gzip
    path = REF / rec / "country" / f"{date}.txt.gz"
    if not path.exists():
        return []
    out, cur = [], None
    for line in gzip.open(path, "rt", encoding="utf-8", errors="replace"):
        s = line.strip()
        if s == "naval_lines={":
            cur = {}
        elif cur is not None and "=" in s and not s.endswith("{"):
            k, v = s.split("=", 1)
            if k in ("produced", "cost", "active_factories", "speed", "amount"):
                cur[k] = float(v)
            if k == "requested_factories":
                out.append(cur)
                cur = None
    return out


# ---- AI designs ---------------------------------------------------------------------------------------------------

class Unlocks:
    def __init__(self, ship_designs, techs, project_modules):
        self.techs = techs
        self.project = project_modules
        self.hull_tech, self.module_tech = {}, {}
        for t, hulls in ship_designs["tech_hulls"].items():
            for h in hulls:
                self.hull_tech.setdefault(h, t)
        for t, mods in ship_designs["tech_modules"].items():
            for m in mods:
                self.module_tech.setdefault(m, t)

    def year(self, module):
        t = self.module_tech.get(module)
        return self.techs.get(t, {}).get("year", 0) if t else 0

    def have(self, known, hulls, modules):
        hs_ = {h for h in hulls if h not in self.hull_tech or self.hull_tech[h] in known}
        ms = {m for m in modules if (m not in self.module_tech and m not in self.project) or self.module_tech.get(m) in known}
        return hs_, ms


def number(name):
    tail = name.rsplit("_", 1)[-1]
    return int(tail) if tail.isdigit() else -1


class Designer:
    def __init__(self, sd, unlocks):
        self.sd, self.u = sd, unlocks
        self.hulls, self.modules = sd["hulls"], sd["modules"]

    def newer(self, a, b):
        return (self.u.year(a), number(a), a) > (self.u.year(b), number(b), b)

    def fits(self, hull, slot, module):
        cats = dict((s, c) for s, _, c in self.hulls[hull]["slots"]).get(slot)
        return cats is not None and self.modules[module]["category"] in cats

    def best_of(self, category, hull, slot, have, keep=lambda m: True):
        best = None
        for m, body in self.modules.items():
            if body["category"] == category and m in have and self.fits(hull, slot, m) and keep(m):
                if best is None or self.newer(m, best):
                    best = m
        return best

    def build(self, spec, have_hulls, have_mods):
        hull = spec["type"]
        if hull not in have_hulls or hull not in self.hulls:
            return None
        slots = self.hulls[hull]["slots"]
        wants = {s: (op, w) for s, op, w in spec["modules"]}
        chosen = {}
        for slot, required, _ in slots:
            if slot not in wants:
                continue
            op, want = wants[slot]
            if want == "empty" and op == "=":
                chosen[slot] = None
                continue
            options = want["any_of"] if isinstance(want, dict) and "any_of" in want else \
                [want["module"]] if isinstance(want, dict) and "module" in want else [want]
            pick = None
            for o in options:
                if o in self.modules:
                    cat = self.modules[o]["category"]
                    if op == ">":
                        pick = self.best_of(cat, hull, slot, have_mods, lambda m: self.newer(m, o))
                    elif op == "<":
                        pick = self.best_of(cat, hull, slot, have_mods, lambda m: self.newer(o, m))
                    elif AT_LEAST:  # a module named: it or a newer one of its category
                        pick = self.best_of(cat, hull, slot, have_mods, lambda m: not self.newer(o, m)) or self.best_of(cat, hull, slot, have_mods)
                    elif o in have_mods and self.fits(hull, slot, o):
                        pick = o
                    else:
                        pick = self.best_of(cat, hull, slot, have_mods)
                else:  # a category
                    pick = self.best_of(o, hull, slot, have_mods)
                if pick:
                    break
            if pick is None:
                if required:
                    return None
                continue
            chosen[slot] = pick
        for m in (spec["allowed"] if FILL else []):  # what's left, in the list's order (a category: its newest)
            for slot, _, _ in slots:
                if slot in chosen:
                    continue
                pick = m if m in self.modules and m in have_mods and self.fits(hull, slot, m) else \
                    None if m in self.modules else self.best_of(m, hull, slot, have_mods)
                if pick:
                    chosen[slot] = pick
                    break
        for slot, required, _ in slots:
            if required and not chosen.get(slot):
                return None
        mods = {s: m for s, m in chosen.items() if m}
        for need in spec["requires"]:
            if need not in mods.values():
                return None
        return hull, mods


def evaluate(trig, ctx):
    """A trigger block's truth for the context (tag, techs, major, war, dockyards). Unknown keys: false."""
    for k, op, v in trig or []:
        if k == "and" and not evaluate(v, ctx):
            return False
        if k == "or" and not any(evaluate([x], ctx) for x in v):
            return False
        if k == "not" and evaluate(v, ctx):
            return False
        if k in ("tag", "original_tag") and ctx["tag"] != v:
            return False
        if k == "has_tech" and v not in ctx["techs"]:
            return False
        if k == "is_major" and (ctx["tag"] in MAJORS) != (v == "yes"):
            return False
        if k == "has_war" and v != "no":
            return False
        if k == "has_war_with":
            return False
        if k == "num_of_naval_factories":
            n, x = ctx["dockyards"], float(v)
            if not {"<": n < x, ">": n > x, "=": n == x}.get(op, n == x):
                return False
        if k == "has_dlc" or k == "always":
            continue
    return True


def weight(block, ctx):
    if not block:
        return 1.0
    w = block.get("base", 1.0)
    for m in block.get("modifiers", []):
        if evaluate(m.get("if"), ctx):
            w *= m.get("factor", 1.0)
            w += m.get("add", 0.0)
    return w


def ai_designs(groups, designer, ctx, have_hulls, have_mods):
    best = {}
    for g in groups:
        if ctx["tag"] in g["blocked"] or (g["available"] and ctx["tag"] not in g["available"]):
            continue
        gp = weight(g["priority"], ctx)
        if gp <= 0:
            continue
        for spec in g["designs"]:
            if spec["enable"] is not None and not evaluate(spec["enable"], ctx):
                continue
            p = gp * weight(spec["priority"], ctx)
            if p <= 0:
                continue
            d = designer.build(spec, have_hulls, have_mods)
            if d is None:
                continue
            for role in g["roles"]:
                b = best.get(role)
                if b is None or p > b[0] or (p == b[0] and spec["match"] > b[1]):
                    best[role] = (p, spec["match"], d, f"{g['group']}.{spec['name']}")
    return best


def real_ai_designs():
    """[(recording, date, tag, name, hull, Counter(modules))] of ship designs made in recorded games."""
    out = []
    for f in sorted(REF.glob("*/equipment_designs.tsv")):
        if f.parent.name in MODDED or "1936" not in open(f, encoding="utf-8").readlines()[1]:
            continue  # a mod's, or a game started in 1939 (its technologies aren't the 1936 ones)
        for r in csv.DictReader(open(f, encoding="utf-8"), delimiter="\t"):
            if r["change"] == "new" and r["type"].startswith("ship_hull") and r["name"] and len(r["owner"]) == 3 \
                    and not r["owner"].startswith("D0"):
                out.append((f.parent.name, r["date"], r["owner"], r["name"], r["type"],
                            Counter(m for m in r["modules"].split(",") if m)))
    return out


MONTHS = {m: i for i, m in enumerate(["January", "February", "March", "April", "May", "June", "July", "August",
                                      "September", "October", "November", "December"], 1)}


def when(date):
    """"20:00, 5 January, 1936" -> (1936, 1, 5, 20)."""
    try:
        hm, dm, y = [x.strip() for x in date.split(",")]
        d, m = dm.split()
        return int(y), MONTHS[m], int(d), int(hm.split(":")[0])
    except (ValueError, KeyError):
        return (9999, 0, 0, 0)


def researched():
    """{(recording, tag): [(when, tech)]} of the technologies finished in recorded games (research.tsv)."""
    out = defaultdict(list)
    for f in sorted(REF.glob("*/research.tsv")):
        for r in csv.DictReader(open(f, encoding="utf-8"), delimiter="\t"):
            if r["change"] == "done" and r["tech"]:
                out[(f.parent.name, r["country"])].append((when(r["date"]), r["tech"]))
    return out


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    days = int(sys.argv[sys.argv.index("--days") + 1]) if "--days" in sys.argv else 730
    tags = [a for a in args if len(a) == 3] or ["GER", "ENG", "ITA", "JAP", "USA", "FRA"]
    sd = json5(DATA / "common" / "hoi4_ship_designs.json5")
    designs = sd["designs"]
    data = hs.ShipData(hs.DEFAULT_HOI4)
    hdesigns = hs.Designs(data)
    roots = {}
    for f in sorted((hs.DEFAULT_HOI4 / "history" / "countries").glob("*.txt")):
        roots[f.name[:3]] = parse_pdx(read_text(f))
        hdesigns.history(f.name[:3], roots[f.name[:3]])
    docks = dockyards_by_owner()

    print("## Production: the 1936 naval lines")
    for tag in tags:
        oob = hs.naval_oob_name(roots[tag])
        lines = hs.naval_lines(data, hdesigns, tag, parse_pdx(read_text(hs.DEFAULT_HOI4 / "history" / "units" / f"{oob}.txt"))) if oob else []
        for l in lines:  # designs the converter didn't write yet: from the rules directly
            if l["design"] not in designs:
                designs[l["design"]] = hdesigns.all[l["design"]]
        mod = country_modifiers(tag).sum("industrial_capacity_dockyard")
        per = SPEED_NAV * (1 + mod)
        asked = sum(min(l["requested"], line_cap(designs[l["design"]])) for l in lines)
        print(f"{tag}: {docks[tag]} dockyards x {per:.3f} IC (dockyard output {mod:+.0%}); {len(lines)} lines asking "
              f"{asked}, {sum(l['amount'] for l in lines)} ships")
        done, after = simulate(lines, designs, docks[tag], per, days)
        by = defaultdict(list)
        for day, did in done:
            by[did].append(day)
        for did, ds in by.items():
            d = designs[did]
            print(f"    {d['name']:<28} {d['ship_type']:<15} {d['stats']['build_cost_ic']:>7.0f} IC: days {ds}")
        left = sum(l["amount"] for l in lines) - len(done)
        if left:
            print(f"    {left} ships still building after {days} days")
        if tag == "GER":
            for date, day in (("1936-01-01", 1),):  # later days: that game's player had rearranged the lines
                real = ref_lines("meme_ger", date)
                if not real:
                    continue
                print(f"  against meme_ger {date} (day {day}): real speed per dockyard "
                      f"{real[0]['speed'] / max(real[0]['active_factories'], 1):.3f}")
                for i, r in enumerate(real[:len(lines)]):
                    ours = after[day - 1][i] if i < len(after[day - 1]) else None
                    print(f"    line {i + 1}: real {r['produced']:.1f}/{r['cost']:.0f} (amount {r['amount']:.0f}), ours {ours}")

    print()
    print("## AI designs against the real AI's")
    techs = json5(DATA / "common" / "hoi4_technologies.json5")
    groups = hs.ai_groups(data, pdx_json, tech_ai)
    print(f"{len(groups)} naval design groups, {sum(len(g['designs']) for g in groups)} designs")
    unlocks = Unlocks(sd, techs["technologies"], data.project_modules)
    done_techs = researched()
    designer = Designer(sd, unlocks)
    match = total = cats = skipped = 0
    seen = set()
    for rec, date, tag, name, hull, real in real_ai_designs():
        if (tag, hull, tuple(sorted(real.items()))) in seen or tag not in techs["countries"]:
            continue
        seen.add((tag, hull, tuple(sorted(real.items()))))
        known = set(techs["countries"][tag]) | {t for d, t in done_techs.get((rec, tag), []) if d <= when(date)}
        ctx = {"tag": tag, "techs": known, "dockyards": docks[tag]}
        have_h, have_m = unlocks.have(known, sd["hulls"], sd["modules"])
        if hull not in have_h:
            skipped += 1  # not the AI designer's: a design that came with ships (a hull it hasn't researched)
            continue
        best = ai_designs(groups, designer, ctx, have_h, have_m)
        cands = [(role, b) for role, b in best.items() if b[2][0] == hull]
        if not cands:
            print(f"  {tag} {name} ({hull}, {date[-16:]}): no design of ours on that hull; roles {sorted(best)}")
            total += 1
            continue
        role, b = min(cands, key=lambda rb: sum(((Counter(rb[1][2][1].values()) - real) + (real - Counter(rb[1][2][1].values()))).values()))
        ours = Counter(b[2][1].values())
        diff = (ours - real) + (real - ours)
        total += 1
        match += not diff
        cat = lambda c: Counter({sd["modules"][m]["category"]: n for m, n in c.items()})
        cats += cat(ours) == cat(real)
        status = "same" if not diff else f"ours +{dict(ours - real)} real +{dict(real - ours)}"
        print(f"  {tag} {name} ({hull}): {role} {b[3]}: {status}")
    print(f"{match}/{total} real AI designs matched module for module, {cats}/{total} by module categories "
          f"({skipped} on hulls the country hadn't researched left out)")


if __name__ == "__main__":
    main()
