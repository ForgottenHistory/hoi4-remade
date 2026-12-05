"""Prototype: the naval AI (Docs/navy.md, phase 9): how a country groups its ships into task forces and where its
missions go, checked against what HOI4's own AI did in a recorded vanilla game (the reference workspace's
hoi4-recorder naval.tsv: every task force's ships, mission and regions, for every country, as they changed).

What the real AI does (vanilla_ger_1936, 1936-1941; meme_ger and real_ETH agree):
  - Peace: training (low risk) while its ships are green, then hold in port; new ships wait in a reserve fleet.
  - War: submarines raid convoys (99% of the raiders' ships; medium risk, one region); destroyers and light
    cruisers patrol (do not engage, about three regions); the heavy ships with many screens make a strike force
    (median 45 ships, engage always); destroyers escort (medium risk); about eleven ships support invasions (high).
  - Regions belong to the fleet; the AI makes a fleet per sea area, mixing missions in it (strike force and
    patrol over the same three regions), raiders and escorts in fleets of their own.
  - Task forces are regrouped by kind now and then (the UK and Italy on 2 February 1936): submarines in twelves,
    screens in twelves, the heavy ships together with about four screens each.

Our rules (after NAI's NAVAL_MISSION_* defines; the weights not in the defines are ours):
  - Regroup by port: heavy ships (battleships, battlecruisers, carriers, heavy cruisers) in one main task force
    with up to SCREENS_PER_HEAVY screens each; the other screens and the submarines in near-equal groups of at most
    SCREEN_TASKFORCE_MAX_SHIP_COUNT 12 (SUB_TASKFORCE_MAX_SHIP_COUNT is 16; the real AI made twelves).
  - A sea region (a strategic region a quarter or more water: they hold islands) is hostile when its coast is
    the front's: enemy land, or land within FRONT_STEPS 3 provinces of it (Ethiopia has no coast; Eritrea's is
    the front). Seas connect through water and straits (Suez).
  - Its scores, in reach of the mission's ships (sailing distance from the country's nearest naval base to the
    region's middle against their range), times DISTANCE_BASE / (DISTANCE_BASE + km by sea from where its main
    ships are: the task force with the most heavy ships):
      patrol: NEAR_OWNED 500 by its own coast (wherever), OWN_BASE 40 a level of its naval bases there, ENEMY
        1000 / (1 + regions away) within ENEMY_HOPS 2 of a hostile region, half its own routes' weight.
      strike force: only within ENEMY_HOPS: the enemy term, ENEMY_BASE 20 a level of enemy naval base on it and
        its neighbours (where their fleets are), its own bases and coast as patrol.
      raid: the enemy's sea routes through it and ENEMY_PORT 200 a level of enemy naval base on it.
      escort: its own sea routes through it (what each carries x the regions it crosses: convoys needed grow
        with the way's length), where an enemy's ships reach, and ESCORT_NEAR_OWNED 300.
  - The fight area: the best strike region and its neighbours scoring (patrol + strike) at least half of it, up
    to three.

Result (vanilla_ger_1936; how much of the real AI's region choices our eight best cover, four for strike):
  UK against Germany and Italy (1939-41): patrol 64%, strike 44% (its fight area the Channel, the North Sea and the
  Western Approaches; the real one fought in the Mediterranean as much); raid 14% and escort 11%, as HOI4's raiders
  and escorts follow trade, which we don't have (theirs: the Norwegian coast, the Atlantic gaps, the African coast).
  Italy against Ethiopia (1936-37): patrol and strike 100% (the central and eastern Mediterranean, the Red Sea).
  Japan against China (1937-38): patrol 70%, strike, raid and escort 100%.
  Measured from the nearest base instead of the fleet, the UK's patrol and strike were 79% and 55%, but the fleet
  went where it couldn't easily get to (Italy's sailed round Africa for the Red Sea: our seas have no Suez yet).
  The regrouping makes the same kinds of task forces in about the same numbers as the UK's and Italy's.

  python Tools/prototypes/navy/naval_ai.py [--rec vanilla_ger_1936]
"""
import argparse
import csv
import glob
import heapq
import math
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "supply"))
sys.path.insert(0, str(HERE.parent / "ports"))
import supply_flow  # noqa: E402
from rail_network import load_json5  # noqa: E402
from sea_supply import connect, sea_route  # noqa: E402

RECS = Path(r"D:\Stuff\Coding\hoi4\hoi4-recorder\recordings")

HEAVY = {"battleship", "battle_cruiser", "carrier", "heavy_cruiser"}
SCREEN = {"destroyer", "light_cruiser"}
SCREENS_PER_HEAVY = 4
GROUP_MAX = 12

NEAR_OWNED, NEAR_CONTROLLED, ESCORT_NEAR_OWNED = 500, 140, 300     # NAI.NAVAL_MISSION_*
DISTANCE_BASE = 3500                                                # NAI.NAVAL_MISSION_DISTANCE_BASE
ENEMY, ENEMY_HOPS, ENEMY_PORT = 1000, 2, 200                        # ours
FRONT_STEPS = 3          # land provinces from the enemy's that make a coast the front's (ours)
OWN_BASE, ENEMY_BASE = 40, 20   # a level of naval base on the region's coast: ours, the enemy's (ours)
ROUTE_FIGHT = 0.5        # a fight region's own route weight, against escort's 1 (ours)
RANGE_TO_PX = 0.12                                                  # NAVAL_RANGE_TO_INGAME_DISTANCE
KM_PER_PX = 7.114                                                   # MAP_SCALE_PIXEL_TO_KM

# the wars to check: the country, its enemies, the years of the recording to read
WARS = [("ENG", ["GER", "ITA"], "1939", "1941"), ("ITA", ["ETH"], "1936", "1937"), ("JAP", ["CHI"], "1937", "1938")]


def balanced(n, cap):
    k = -(-n // cap)
    return [n // k + (1 if i < n % k else 0) for i in range(k)] if n else []


def regroup(ships):
    """ships: [type] at one port -> [Counter(type)] task forces."""
    heavy = [s for s in ships if s in HEAVY]
    screens = sorted((s for s in ships if s in SCREEN), key=lambda s: s != "light_cruiser")
    subs = [s for s in ships if s == "submarine"]
    out = []
    if heavy:
        take = min(len(screens), SCREENS_PER_HEAVY * len(heavy))
        out.append(Counter(heavy + screens[:take]))
        screens = screens[take:]
    for pool in (screens, subs):
        i = 0
        for n in balanced(len(pool), GROUP_MAX):
            out.append(Counter(pool[i:i + n]))
            i += n
    return out


def real_groups(rec, tag, date):
    out = []
    for r in csv.DictReader(open(rec / "naval.tsv", encoding="utf-8"), delimiter="\t"):
        if r["country"] == tag and r["change"] == "new" and date in r["date"]:
            out.append(Counter({k: int(v) for k, v in (p.split(":") for p in r["ships"].split(",") if ":" in p)}))
    return out


def kind(c):
    if any(t in HEAVY for t in c):
        return "main"
    return "subs" if "submarine" in c else "screens"


def describe(groups):
    by = defaultdict(list)
    for g in groups:
        by[kind(g)].append(sum(g.values()))
    return "; ".join(f"{k} {len(v)} x {sorted(v, reverse=True)}" for k, v in sorted(by.items()))


def region_names(hoi4):
    names = {}
    for f in glob.glob(str(hoi4 / "localisation" / "english" / "*.yml")):
        for line in open(f, encoding="utf-8-sig"):
            m = re.match(r'\s*STRATEGICREGION_(\d+):\d*\s*"(.*)"', line)
            if m:
                names[int(m.group(1))] = m.group(2)
    return names


def real_regions(rec, tag, y0, y1):
    out = defaultdict(Counter)
    for r in csv.DictReader(open(rec / "naval.tsv", encoding="utf-8"), delimiter="\t"):
        if r["country"] != tag or r["change"] not in ("new", "changed"):
            continue
        y = re.search(r"(\d{4})$", r["date"]).group(1)
        if y0 <= y <= y1:
            for x in r["regions"].split(","):
                if x:
                    out[r["mission"]][int(x)] += 1
    return out


def multi_dijkstra(sources, sea_adj, centre):
    dist, heap = {}, []
    for s in sources:
        dist[s] = 0.0
        heap.append((0.0, s))
    heapq.heapify(heap)
    while heap:
        d, u = heapq.heappop(heap)
        if d > dist[u]:
            continue
        for v in sea_adj[u]:
            nd = d + math.dist(centre[u], centre[v])
            if nd < dist.get(v, 1e18):
                dist[v] = nd
                heapq.heappush(heap, (nd, v))
    return dist


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hoi4", default=supply_flow.DEFAULT_HOI4)
    ap.add_argument("--data", default="Hoi4Data")
    ap.add_argument("--rec", default="vanilla_ger_1936")
    args = ap.parse_args()
    hoi4, data, rec = Path(args.hoi4), Path(args.data), RECS / args.rec

    # --- regrouping ------------------------------------------------------------------------------------
    navy = load_json5(data / "common" / "hoi4_navy.json5")
    print("Regrouping by port (ours) against the real AI's regroup of 2 February 1936")
    for tag in ("ENG", "ITA"):
        at = defaultdict(list)
        for f in navy[tag]["fleets"]:
            for tf in f["task_forces"]:
                at[tf["location"]] += [s["type"] for s in tf["ships"]]
        ours = [g for ships in at.values() for g in regroup(ships)]
        real = real_groups(rec, tag, "2 February, 1936")
        print(f"  {tag} ours: {describe(ours)}")
        print(f"  {tag} real: {describe(real)}  (new task forces that day; the rest kept theirs)")

    # --- geography -------------------------------------------------------------------------------------
    m = supply_flow.compute(hoi4, data)
    pj = load_json5(data / "map" / "hoi4_ports.json5")
    ports = {int(p): (v[0], v[1], int(v[2])) for p, v in pj["ports"].items()}
    centre = {int(p): tuple(v) for p, v in pj["sea"].items()}
    levels = {}
    for s in m.sdata.values():
        for p, b in s.get("provincial", {}).items():
            if b.get("naval_base", 0) > 0:
                levels[int(p)] = b["naval_base"]
    sea_adj = defaultdict(set)
    land_by_sea = defaultdict(set)
    for a, b in m.pairs:
        if a in centre and b in centre:
            sea_adj[a].add(b)
            sea_adj[b].add(a)
        elif a in centre:
            land_by_sea[a].add(b)
        elif b in centre:
            land_by_sea[b].add(a)
    for a, b in m.straits:  # canals and straits between seas (Suez)
        if a in centre and b in centre:
            sea_adj[a].add(b)
            sea_adj[b].add(a)
    region_of, sea_regions = {}, {}
    for rid, provs in m.regions["strategic_regions"].items():
        water = [p for p in provs if p in centre]
        if water and len(water) * 4 >= len(provs):  # sea regions hold islands (Malta, the Aegean's)
            sea_regions[int(rid)] = water
            for p in water:
                region_of[p] = int(rid)
    spot = {}
    for r, water in sea_regions.items():
        mx = sum(centre[p][0] for p in water) / len(water)
        my = sum(centre[p][1] for p in water) / len(water)
        spot[r] = min(water, key=lambda p: (centre[p][0] - mx) ** 2 + (centre[p][1] - my) ** 2)
    land_adj = defaultdict(set)
    for a, b in m.pairs:
        if a not in centre and b not in centre:
            land_adj[a].add(b)
            land_adj[b].add(a)
    reg_adj = defaultdict(set)
    for a, nb in sea_adj.items():
        for b in nb:
            ra, rb = region_of.get(a), region_of.get(b)
            if ra and rb and ra != rb:
                reg_adj[ra].add(rb)
    coast = {r: set().union(*(land_by_sea[p] for p in water)) for r, water in sea_regions.items()}
    names = region_names(hoi4)
    designs = load_json5(data / "common" / "hoi4_ship_designs.json5")["designs"]

    def ranges(tag):
        by = defaultdict(list)
        for f in navy.get(tag, {}).get("fleets", []):
            for tf in f["task_forces"]:
                for s in tf["ships"]:
                    d = designs.get(s["design"], {})
                    rng = (d.get("stats") or {}).get("naval_range", 0) * RANGE_TO_PX
                    k = "subs" if s["type"] == "submarine" else "main" if s["type"] in HEAVY else "screens"
                    by[k].append(rng)
        return {k: sorted(v)[len(v) // 2] for k, v in by.items()}

    def base_dist(tag):
        srcs = [ports[p][2] for p, l in levels.items() if m.prov_owner.get(p) == tag and p in ports]
        return multi_dijkstra(srcs, sea_adj, centre) if srcs else {}

    def routes(tag):
        """Regions crossed by the country's sea supply routes, weighted by what each carries."""
        res = connect(tag, m, ports, levels, sea_adj, centre)
        out = Counter()
        for p, (c, _, how, src) in res.items():
            if how != "sea":
                continue
            path = sea_route(ports[src][2], ports[p][2], sea_adj, centre) or []
            crossed = {region_of[w] for w in path if w in region_of}
            for r in crossed:
                out[r] += c * len(crossed)   # convoys needed grow with the way's length
        return out

    # --- missions' regions in three wars -----------------------------------------------------------------
    for tag, enemies, y0, y1 in WARS:
        rng = ranges(tag)
        own_d = base_dist(tag)
        enemy_d = {}
        for e in enemies:
            for p, d in base_dist(e).items():
                enemy_d[p] = min(d, enemy_d.get(p, 1e18))
        enemy_rng = max((ranges(e).get(k, 0) for e in enemies for k in ("subs", "screens", "main")), default=0)
        # the front: enemy land and land within FRONT_STEPS of it; a region on its coast is hostile
        front = {p for p, o in m.prov_owner.items() if o in enemies}
        edge = set(front)
        for _ in range(FRONT_STEPS):
            edge = {q for p in edge for q in land_adj[p]} - front
            front |= edge
        enemy_coast = {r for r, land in coast.items() if land & front}
        hops = {r: 0 for r in enemy_coast}
        frontier = list(enemy_coast)
        while frontier:
            nxt = []
            for r in frontier:
                for q in reg_adj[r]:
                    if q not in hops:
                        hops[q] = hops[r] + 1
                        nxt.append(q)
            frontier = nxt
        own_routes, enemy_routes = routes(tag), Counter()
        for e in enemies:
            enemy_routes.update(routes(e))

        # the way there is measured from where its main ships are: the task force with the most heavy ships
        tfs = [tf for f in navy[tag]["fleets"] for tf in f["task_forces"]]
        lead = max(tfs, key=lambda tf: (sum(s["type"] in HEAVY for s in tf["ships"]), len(tf["ships"])))
        loc = lead["location"]
        from_fleet = multi_dijkstra([ports[loc][2] if loc in ports else loc], sea_adj, centre)

        def reach(r, k):
            d = own_d.get(spot[r])
            far = from_fleet.get(spot[r])
            ok = d is not None and far is not None and d <= rng.get(k, rng.get("screens", 0))
            return ok, (far or 0) * KM_PER_PX

        patrol, strike, raid, escort = {}, {}, {}, {}
        for r in sea_regions:
            owned = any(m.prov_owner.get(p) == tag for p in coast[r])
            own_lv = sum(levels.get(p, 0) for p in coast[r] if m.prov_owner.get(p) == tag)
            near = ENEMY / (1 + hops[r]) if hops.get(r, 99) <= ENEMY_HOPS else 0
            ok, d = reach(r, "screens")
            factor = DISTANCE_BASE / (DISTANCE_BASE + d)
            # patrol: its own coast (wherever it is) and the waters by the enemy
            if ok and (owned or near):
                patrol[r] = (NEAR_OWNED * owned + OWN_BASE * own_lv + near + ROUTE_FIGHT * own_routes[r]) * factor
            # strike force: by the enemy, where its fleets are based
            ok, d = reach(r, "main")
            if ok and near:
                foe_lv = sum(levels.get(p, 0) for q in {r} | reg_adj[r] for p in coast[q] if m.prov_owner.get(p) in enemies)
                strike[r] = (near + ENEMY_BASE * foe_lv + OWN_BASE * own_lv + NEAR_OWNED * owned) * DISTANCE_BASE / (DISTANCE_BASE + d)
            ok, d = reach(r, "subs")
            ports_lv = sum(levels.get(p, 0) for p in coast[r] if m.prov_owner.get(p) in enemies)
            if ok and (enemy_routes[r] or ports_lv):
                raid[r] = (enemy_routes[r] + ENEMY_PORT * ports_lv) * DISTANCE_BASE / (DISTANCE_BASE + d)
            ok, d = reach(r, "screens")
            if ok and own_routes[r] and enemy_d.get(spot[r], 1e18) <= enemy_rng:
                escort[r] = own_routes[r] + ESCORT_NEAR_OWNED * owned
        fight = {r: strike.get(r, 0) + patrol.get(r, 0) for r in set(strike) | set(patrol)}
        best = max(strike, key=strike.get) if strike else None
        area = [best] if best else []
        for q in sorted(reg_adj[best] if best else [], key=lambda q: -fight.get(q, 0)):
            if len(area) < 3 and fight.get(q, 0) >= fight[best] / 2:
                area.append(q)

        real = real_regions(rec, tag, y0, y1)
        print(f"\n{tag} at war with {', '.join(enemies)} (real: {y0}-{y1}); ranges px {rng}")

        def show(label, scores, missions, k=8):
            top = sorted(scores, key=lambda r: -scores[r])[:k]
            want = Counter()
            for mi in missions:
                want.update(real.get(mi, {}))
            hit = sum(want[r] for r in top)
            total = sum(want.values()) or 1
            print(f"  {label}: ours " + ", ".join(f"{names.get(r, r)} {scores[r]:.0f}" for r in top))
            print(f"  {' ' * len(label)}  real " + ", ".join(f"{names.get(r, r)} {n}" for r, n in want.most_common(k)) +
                  f"  -> ours cover {100 * hit // total}% of the real mentions")

        show("patrol", patrol, ("patrol",))
        show("strike", strike, ("strike_force",), 4)
        print(f"  fight area: {', '.join(names.get(r, str(r)) for r in area)}")
        show("raid", raid, ("convoy_raiding",))
        show("escort", escort, ("convoy_escort",))


if __name__ == "__main__":
    main()
