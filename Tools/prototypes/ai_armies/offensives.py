"""Prototype: AI offensive targets and their freshness (Docs/war-ai.md, "Strategic layer"), after HOI4's AI force concentration
(AIFC, the NAI.AIFC_* defines in common/defines/00_defines.lua; the LSM AI mod's values with --mod).

    python Tools/prototypes/ai_armies/offensives.py [REC] --country GER [--date "1937-04-20"] [--days 60] [--mod]
                                                    [--render "1937-05-10"] [--verbose]

Replays a session recording day by day (control, divisions, supply, the AI lines' wars) and, for the country:
- theatres: theatres.plan (the country layer's prototype);
- per theatre, a cheapest-path search from its front provinces into enemy land, up to AIFC_PATH_MAX_COST. A step
  a -> b costs adj(a, b) x terrain(b) x forts(b) x hub(b) x naval base(b) x rail(a, b):
    adj: normal 1, small river 2, large river 3, strait 4;  terrain: AIFC_PATH_COST_TRN_*;
    forts: 1 + 0.3 x bunker level;  entering a supply hub 0.5, a naval base 0.5;  a railway between them 0.75;
- targets in reach: supply hub 20, naval base 10 + 1 x level, victory points x 1 when >= 10, capital +5 (summed);
  a path of 3 provinces or fewer (start included) loses AIFC_TARGET_SHORT_PATH_PENALTY_FACTOR of its score.
  The theatre takes the best score (ties: cheaper path). HOI4 doesn't say how score and path cost combine; within
  the max cost the score decides here, which is what the short-path penalty suggests (it pushes targets deeper);
- at most AIFC_MAX_NR_FRONTS theatres (best target scores) run an offensive;
- freshness: starts at 45, loses REFRESH_NEED_PER_DAY + REFRESH_NEED_SUPPLY_FACTOR_PER_DAY x the theatre's average
  supply ratio each day, gains FRESHNESS_ADD_ON_PROGRESS for each province the path to the target got shorter (best
  so far). At 0 the target is given up and not picked again by that theatre for RETRY_DAYS (our rule). Taking the
  target ends the offensive (reached);
- activation (reported, not acted on): the theatre's divisions' average organisation >= ACTIVATE_AVG_ORG and the
  share of them standing on its front provinces, not marching, >= ACTIVATE_IN_POSITION; off only after
  DEACTIVATION_DAYS days failing.
Also prints what the current C# rule (victory points of the enemy's main body only) would aim at, for comparison.

Renders offensives_<TAG>_<date>.png at --render (default the last day): our land, enemy land, front provinces per
theatre, targets (square hub, triangle naval base, circle VP) and each offensive's path.
"""
import argparse, csv, heapq, sys
from bisect import bisect_right
from collections import defaultdict
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from theatres import DATA, json5, load_map, plan, rows, tick_of  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")

VANILLA = dict(
    PATH_MAX_COST=7.0, ADJ_NORMAL=1.0, ADJ_STRAIT=4.0, ADJ_RIVER=2.0, ADJ_RIVER_LARGE=3.0,
    TRN=dict(mountain=3.0, forest=1.2, desert=1.2, hills=1.2, jungle=3.0, plains=0.8, urban=1.0, marsh=3.0),
    PER_FORT_LEVEL=0.3, HAS_SUPPLY_HUB=0.5, HAS_NAVAL_BASE=0.5, RAILWAY=0.75,
    VP_THRESHOLD=10, SUPPLY_HUB=20.0, NAVAL_BASE=10.0, NAVAL_PER_LEVEL=1.0, VP_FACTOR=1.0, CAPITAL=5.0,
    SHORT_PATH_PENALTY=0.1, MAX_FRONTS=4,
    FRESH_BASE=45.0, REFRESH_PER_DAY=1.0, REFRESH_SUPPLY_PER_DAY=0.8, FRESH_ON_PROGRESS=25.0,
    ACTIVATE_AVG_ORG=0.2, ACTIVATE_IN_POSITION=0.3, DEACTIVATION_DAYS=5,
)
MOD = dict(VANILLA, TRN=dict(VANILLA["TRN"], mountain=4.0, plains=1.5, forest=1.5, urban=0.5),
           ADJ_RIVER=1.5, ADJ_RIVER_LARGE=3.25, RAILWAY=0.8, SUPPLY_HUB=30.0, NAVAL_BASE=15.0, NAVAL_PER_LEVEL=2.0,
           SHORT_PATH_PENALTY=0.0, REFRESH_PER_DAY=2.0, REFRESH_SUPPLY_PER_DAY=1.1, FRESH_ON_PROGRESS=22.0,
           ACTIVATE_AVG_ORG=0.4)
RETRY_DAYS = 60
KEEP_REACH = 1.5   # a running offensive keeps its target up to this times PATH_MAX_COST (our rule: no flip-flop as the front re-forms)
TERRAIN_ALIAS = {"mountains": "mountain", "hill": "hills", "ocean": None, "lakes": None}


def province_terrain():
    out = {}
    for line in (HOI4 / "map" / "definition.csv").read_text(encoding="latin-1").splitlines():
        c = line.split(";")
        if len(c) > 6 and c[0].isdigit():
            out[int(c[0])] = TERRAIN_ALIAS.get(c[6], c[6])
    return out


def load_objects():
    """Supply hubs, naval bases, forts, victory points, capitals, rail links, river crossings, straits."""
    rail = json5(DATA / "hoi4_railways.json5")
    hubs = {int(p) for p in rail["hubs"]}
    links = {(min(a, b), max(a, b)) for a, b, _ in rail["links"]}
    sd = json5(DATA / "hoi4_state_data.json5")["states"]
    naval, forts, vps = {}, {}, {}
    for s in sd.values():
        for p, b in s.get("provincial", {}).items():
            if b.get("naval_base"): naval[int(p)] = b["naval_base"]
            if b.get("bunker"): forts[int(p)] = b["bunker"]
        for p, v in s.get("vps", {}).items():
            vps[int(p)] = v
    reg = json5(DATA / "hoi4_regions.json5")
    capitals = {p: tag for tag, p in reg["capitals"].items()}
    rivers = {(min(a, b), max(a, b)): size for a, b, size in json5(DATA / "hoi4_river_crossings.json5")["crossings"]}
    straits = set()
    for r in csv.reader(open(DATA / "adjacencies.csv", encoding="utf-8"), delimiter=";"):
        if r and r[0].isdigit() and r[1].isdigit() and r[2].strip() == "sea":
            a, b = int(r[0]), int(r[1]); straits.add((min(a, b), max(a, b)))
    return dict(hubs=hubs, links=links, naval=naval, forts=forts, vps=vps, capitals=capitals, rivers=rivers,
                straits=straits, capital_of=reg["capitals"])


class Replay:
    """Steps a recording forward in time: control, divisions (tag, province, state, org), supply ratios, wars."""

    def __init__(self, rec, owner0):
        self.ctrl = dict(owner0)
        self.divs, self.supply, self.removed, self.last_plan = {}, {}, {}, {}
        self.streams = []
        for name, fn in (("control.tsv", self._control), ("divisions.tsv", self._division),
                         ("division_supply.tsv", self._supply), ("notes.tsv", self._note), ("plans.tsv", self._plan)):
            path = rec / name
            if path.exists():
                self.streams.append([iter(rows(path)), None, fn])

    def _control(self, r): self.ctrl[int(r["province"])] = r["to"]

    def _division(self, r):
        if r.get("why") == "gone": self.divs.pop(r["id"], None); return
        self.divs[r["id"]] = (r["tag"], int(r["province"]), r.get("state", ""), float(r.get("org") or 100) / 100)

    def _supply(self, r): self.supply[r["unit"]] = float(r["ratio"])

    def _note(self, r):
        if r.get("system") == "plans" and r.get("kind") == "removed":
            self.removed[r["text"].split(",")[0].split()[-1]] = int(r["tick"])

    def _plan(self, r):
        if r.get("ai") == "1": self.last_plan[r["plan"]] = r

    def advance(self, tick):
        for s in self.streams:
            while True:
                if s[1] is None:
                    s[1] = next(s[0], False)
                if s[1] is False or int(s[1]["tick"]) > tick: break
                s[2](s[1]); s[1] = None

    def wars(self):
        w = defaultdict(set)
        for pid, r in self.last_plan.items():
            if pid not in self.removed or self.removed[pid] < int(r["tick"]):
                w[r["owner"]].add(r["country"])
        return w


def search(starts, walk, adj, terrain, obj, P):
    """Cheapest paths from our front provinces into enemy land (Dijkstra, ties by province id)."""
    cost, parent, hops, heap = {}, {}, {}, []
    for s in sorted(starts):
        cost[s], hops[s] = 0.0, 1
        heapq.heappush(heap, (0.0, s))
    while heap:
        c, p = heapq.heappop(heap)
        if c > cost[p]: continue
        for n in sorted(adj[p]):
            if n not in walk: continue
            k = (min(p, n), max(p, n))
            if k in obj["straits"]: a = P["ADJ_STRAIT"]
            elif obj["rivers"].get(k) == 2: a = P["ADJ_RIVER_LARGE"]
            elif k in obj["rivers"]: a = P["ADJ_RIVER"]
            else: a = P["ADJ_NORMAL"]
            step = a * P["TRN"].get(terrain.get(n), 1.0)
            if obj["forts"].get(n): step *= 1 + P["PER_FORT_LEVEL"] * obj["forts"][n]
            if n in obj["hubs"]: step *= P["HAS_SUPPLY_HUB"]
            if n in obj["naval"]: step *= P["HAS_NAVAL_BASE"]
            if k in obj["links"]: step *= P["RAILWAY"]
            nc = c + step
            if nc <= P["PATH_MAX_COST"] * KEEP_REACH and nc < cost.get(n, 1e18):
                cost[n], parent[n], hops[n] = nc, p, hops[p] + 1
                heapq.heappush(heap, (nc, n))
    return cost, parent, hops


def target_score(p, obj, P, enemies, ctrl):
    s, what = 0.0, []
    if p in obj["hubs"]: s += P["SUPPLY_HUB"]; what.append("hub")
    if p in obj["naval"]: s += P["NAVAL_BASE"] + P["NAVAL_PER_LEVEL"] * obj["naval"][p]; what.append(f"port{obj['naval'][p]}")
    vp = obj["vps"].get(p, 0)
    if vp >= P["VP_THRESHOLD"]: s += P["VP_FACTOR"] * vp; what.append(f"vp{vp}")
    if obj["capitals"].get(p) in enemies: s += P["CAPITAL"]; what.append("capital")
    return s, what


def path_to(t, parent):
    out = [t]
    while out[-1] in parent: out.append(parent[out[-1]])
    return out[::-1]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rec", nargs="?")
    ap.add_argument("--country", required=True)
    ap.add_argument("--date")
    ap.add_argument("--days", type=int, default=60)
    ap.add_argument("--mod", action="store_true", help="the LSM AI mod's AIFC values instead of vanilla's")
    ap.add_argument("--render", help="date to render (default: the last day)")
    ap.add_argument("--verbose", action="store_true")
    a = ap.parse_args()
    import _engine  # noqa: F401
    import rec as recmod
    rec = Path(recmod.find(a.rec))
    P = MOD if a.mod else VANILLA
    ids, adj, water, impassable, owner0 = load_map()
    terrain, obj = province_terrain(), load_objects()
    capital = obj["capital_of"].get(a.country, 0)
    tick0 = tick_of(rec, a.date) if a.date else 0
    render_tick = tick_of(rec, a.render) if a.render else None
    rp = Replay(rec, owner0)

    offs = {}          # theatre key (its lowest front province's army id or first province) -> offensive state
    blocked = {}   # target -> tick it may be picked again (given up as stale)
    log = []
    stats = defaultdict(int)
    reach_days, same_as_vp = [], [0, 0]
    rendered = False
    for day in range(a.days + 1):
        tick = tick0 + day * 24
        rp.advance(tick)
        wars = rp.wars()
        enemies = wars.get(a.country, set())
        ctrl = rp.ctrl
        date = f"day {day} (tick {tick})"
        if not enemies:
            if offs: log.append((tick, "-", "peace: offensives end")); offs.clear()
            continue
        divs = {k: (v[0], v[1]) for k, v in rp.divs.items()}
        theatres, _, _, _ = plan(a.country, ctrl, divs, wars, adj, water, impassable, capital)
        # paths cross enemy land and land our side took from them (countries at war with one of our enemies)
        allies = {c for c, es in wars.items() if es & enemies and c not in enemies and c != a.country}
        walk = {p for p, c in ctrl.items() if (c in enemies or c in allies) and p not in water and p not in impassable and p in adj}
        ours = [(k, v) for k, v in rp.divs.items() if v[0] == a.country]

        cand = []
        for th in theatres:
            if th["pocket"] or not th["provinces"]: continue
            key = th["ids"][0] if th.get("ids") else min(th["provinces"])
            front = set(th["provinces"])
            cost, parent, hops = search(front, walk, adj, terrain, obj, P)
            best = None
            for p in sorted(cost):
                if p in front: continue
                if ctrl.get(p) not in enemies: continue
                s, what = target_score(p, obj, P, enemies, ctrl)
                if s <= 0 or blocked.get(p, -1) > tick or cost[p] > P["PATH_MAX_COST"]: continue
                if hops[p] <= 3: s *= 1 - P["SHORT_PATH_PENALTY"]
                if best is None or (s, -cost[p]) > (best[0], -best[1]):
                    best = (s, cost[p], p, what)
            # what the current C# rule aims at: the cheapest victory point (any size) in reach
            vps = [(cost[p], p) for p in cost if obj["vps"].get(p) and p not in front and ctrl.get(p) in enemies]
            vp_best = min(vps) if vps else None
            near = [v for _, v in ours if v[1] in front]
            alldiv = [v for _, v in ours if v[1] in front or any(n in front for n in adj[v[1]])]
            org = sum(v[3] for v in alldiv) / len(alldiv) if alldiv else 0.0
            inpos = sum(1 for v in near if v[2] != "march") / len(alldiv) if alldiv else 0.0
            sup = [rp.supply[k] for k, v in ours if v[1] in front and k in rp.supply]
            supply = sum(sup) / len(sup) if sup else 1.0
            cand.append(dict(key=key, th=th, front=front, cost=cost, parent=parent, hops=hops, best=best,
                             vp_best=vp_best, org=org, inpos=inpos, supply=supply, n=len(alldiv)))

        # A running offensive belongs to its target, not to a theatre (theatres re-form as the front moves): each day
        # it is run by the theatre that reaches the target cheapest, one offensive per theatre, oldest first.
        old, offs, taken = offs, {}, set()
        for k, o in sorted(old.items(), key=lambda kv: (kv[1]["day"], kv[1]["target"])):
            t = o["target"]
            if ctrl.get(t) != a.country and ctrl.get(t) not in enemies:
                who = "ally" if ctrl.get(t) in allies else "peace/other"
                stats[f"taken_{who}"] += 1
                log.append((tick, k, f"{t} taken by {ctrl.get(t)} ({who}): offensive ends")); continue
            if ctrl.get(t) == a.country:
                stats["reached"] += 1; reach_days.append(day - o["day"])
                log.append((tick, k, f"REACHED {t} ({'/'.join(o['what'])}) after {day - o['day']}d")); continue
            runners = [c for c in cand if c["key"] not in taken and t in c["cost"]]
            if not runners:
                stats["out_of_reach"] += 1
                log.append((tick, k, f"{t} out of reach (cost > {P['PATH_MAX_COST'] * KEEP_REACH}), freshness {o['fresh']:.0f}")); continue
            c = min(runners, key=lambda c: (c["cost"][t], c["key"]))
            taken.add(c["key"]); offs[c["key"]] = o
        for c in cand:
            o = offs.get(c["key"])
            if o is None: continue
            t = o["target"]
            h = c["hops"][t]
            if h < o["best_hops"]:
                o["fresh"] += P["FRESH_ON_PROGRESS"] * (o["best_hops"] - h); o["best_hops"] = h
                log.append((tick, c["key"], f"progress on {t}: {h} provinces to go, freshness {o['fresh']:.0f}"))
            o["fresh"] -= P["REFRESH_PER_DAY"] + P["REFRESH_SUPPLY_PER_DAY"] * c["supply"]
            ok = c["org"] >= P["ACTIVATE_AVG_ORG"] and c["inpos"] >= P["ACTIVATE_IN_POSITION"]
            o["fail"] = 0 if ok else o["fail"] + 1
            if ok and not o["active"]: o["active"] = True; log.append((tick, c["key"], f"activate (org {c['org']:.2f}, in position {c['inpos']:.2f})"))
            if not ok and o["active"] and o["fail"] >= P["DEACTIVATION_DAYS"]:
                o["active"] = False; log.append((tick, c["key"], f"deactivate (org {c['org']:.2f}, in position {c['inpos']:.2f})"))
            o["active_days"] += o["active"]
            if o["fresh"] <= 0:
                stats["stale"] += 1
                blocked[t] = tick + RETRY_DAYS * 24
                log.append((tick, c["key"], f"STALE: gives up {t} ({'/'.join(o['what'])}) after {day - o['day']}d"))
                del offs[c["key"]]

        # new offensives: the best-scoring theatres without one, up to MAX_FRONTS
        running = {o["target"] for o in offs.values()}
        free = sorted((c for c in cand if c["key"] not in offs and c["best"] and c["best"][2] not in running
                       and blocked.get(c["best"][2], -1) <= tick), key=lambda c: (-c["best"][0], c["key"]))
        for c in free:
            if len(offs) >= P["MAX_FRONTS"]: break
            s, cst, t, what = c["best"]
            offs[c["key"]] = dict(target=t, what=what, score=s, day=day, fresh=P["FRESH_BASE"], best_hops=c["hops"][t],
                                  active=False, fail=0, active_days=0)
            stats["picked"] += 1
            if c["vp_best"]:
                same_as_vp[1] += 1; same_as_vp[0] += c["vp_best"][1] == t
            log.append((tick, c["key"], f"PICK {t} ({'/'.join(what)}, score {s:.0f}, path cost {cst:.1f}, "
                        f"{c['hops'][t]} provinces) from {len(c['front'])}-province front; "
                        f"C# VP rule would take {c['vp_best'][1] if c['vp_best'] else '-'}"))

        if a.verbose and day % 7 == 0:
            for c in cand:
                o = offs.get(c["key"])
                print(f"  {date} T{c['key']}: {len(c['front'])}p, {c['n']} div, org {c['org']:.2f}, in pos {c['inpos']:.2f}, "
                      f"supply {c['supply']:.2f}" + (f", offensive on {o['target']} fresh {o['fresh']:.0f}"
                                                      f"{' ACTIVE' if o['active'] else ''}" if o else ""))
        if (render_tick is not None and tick >= render_tick and not rendered) or (render_tick is None and day == a.days):
            rendered = True
            date_s = next((r["date"] for r in rows(rec / "divisions.tsv") if int(r["tick"]) >= tick), "?")
            render(f"offensives_{a.country}_{date_s[:10]}{'_mod' if a.mod else ''}.png", a.country, ids, ctrl, enemies,
                   water, cand, offs, obj, P, f"{a.country} {date_s} ({'LSM mod' if a.mod else 'vanilla'} AIFC values)")

    dates = {}
    for r in rows(rec / "divisions.tsv"):
        t = int(r["tick"])
        if t >= tick0 + (a.days + 1) * 24: break
        dates.setdefault(t // 24, r["date"][:10])
    for t, k, text in log:
        print(f"{dates.get(t // 24, t)} T{k}: {text}")
    print(f"\n== {a.country}, {a.days} days ({'mod' if a.mod else 'vanilla'}): picked {stats['picked']}, reached {stats['reached']}"
          f" (median {sorted(reach_days)[len(reach_days) // 2] if reach_days else '-'} days), stale {stats['stale']}, "
          f"out of reach {stats['out_of_reach']}, taken by an ally {stats['taken_ally']}, ended by peace {stats['taken_peace/other']}, still running {len(offs)}; "
          f"same target as the C# VP rule {same_as_vp[0]}/{same_as_vp[1]}")


def render(name, country, ids, ctrl, enemies, water, cand, offs, obj, P, title):
    maxid = int(ids.max()) + 1
    col = np.zeros((maxid, 3), np.uint8); col[:] = (225, 225, 220)
    for p in water:
        if p < maxid: col[p] = (170, 190, 215)
    for p, c in ctrl.items():
        if p >= maxid or p in water: continue
        if c == country: col[p] = (120, 150, 210)
        elif c in enemies: col[p] = (215, 140, 130)
    for c in cand:
        for p in c["front"]:
            if p < maxid: col[p] = (40, 70, 160)
        for p, v in c["cost"].items():  # reach, shaded by path cost
            if p < maxid and p not in c["front"] and v <= P["PATH_MAX_COST"]:
                k = v / P["PATH_MAX_COST"]
                col[p] = (int(235 - 60 * (1 - k)), int(170 - 90 * (1 - k)), int(150 - 90 * (1 - k)))
    img = col[ids]
    xy = {int(r["id"]): (int(r["x"]), int(r["y"])) for r in csv.DictReader(open(DATA / "hoi4_province_centres.csv"), delimiter=";")}
    pts = [xy[p] for c in cand for p in list(c["front"]) + list(c["cost"]) if p in xy] or [(0, 0)]
    x0, x1 = max(0, min(x for x, _ in pts) - 120), min(ids.shape[1], max(x for x, _ in pts) + 120)
    y0, y1 = max(0, min(y for _, y in pts) - 120), min(ids.shape[0], max(y for _, y in pts) + 120)
    scale = max(1, int(1600 / max(1, x1 - x0)))
    im = Image.fromarray(img[y0:y1, x0:x1]).resize(((x1 - x0) * scale, (y1 - y0) * scale), Image.NEAREST)
    d = ImageDraw.Draw(im)
    def at(p): x, y = xy.get(p, (0, 0)); return ((x - x0) * scale, (y - y0) * scale)
    for c in cand:
        for p in c["cost"]:
            if ctrl.get(p) not in enemies: continue
            s, what = target_score(p, obj, P, enemies, ctrl)
            if s <= 0: continue
            x, y = at(p); r = 3 + scale
            if p in obj["hubs"]: d.rectangle([x - r, y - r, x + r, y + r], outline=(0, 0, 0), fill=(255, 220, 60))
            elif p in obj["naval"]: d.polygon([(x, y - r), (x - r, y + r), (x + r, y + r)], outline=(0, 0, 0), fill=(80, 200, 220))
            else: d.ellipse([x - r, y - r, x + r, y + r], outline=(0, 0, 0), fill=(255, 255, 255))
            d.text((x + r + 1, y - r), f"{s:.0f}", fill=(0, 0, 0))
    for c in cand:
        o = offs.get(c["key"])
        if not o or o["target"] not in c["cost"]: continue
        line = [at(p) for p in path_to(o["target"], c["parent"])]
        d.line(line, fill=(0, 0, 0) if o["active"] else (90, 90, 90), width=2 + scale)
        x, y = line[-1]
        d.text((x + 6, y + 4), f"T{c['key']} fresh {o['fresh']:.0f}", fill=(0, 0, 0))
    d.text((6, 6), title + ": blue ours (dark: front), red enemy (shaded: in reach), square hub, triangle port, circle VP; "
           "line = offensive path (black active)", fill=(0, 0, 0))
    im.save(HERE / name)
    print(f"  -> {HERE / name}")


if __name__ == "__main__":
    main()
