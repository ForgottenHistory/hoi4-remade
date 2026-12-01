"""Prototype: where an outmatched country should hold (Docs/ai-layers.md, "Defensive stance").

    python Tools/prototypes/defence/lines.py --country ETH --attacker ITA [REC] [--date "1936-01-01"]

Ported from hoi4-custom-ai's hoi4ai/defence.py and defend.py (tested once there, Poland in 1939) onto our Hoi4Data.

A line is the edge of the land we keep. Holding a province costs divisions for every side the attacker can come
from, fewer behind a river, in rough ground or on forts (the attack the attacker keeps: terrain attack, river
crossing, forts); giving a province up costs its worth (its victory points, its share of its state's factories,
a little for the land). For a price on land from cheap to dear the cheapest split is a minimum cut, so lines bend
along rivers and mountains by themselves, from a last stand around the capital out to the whole border. A depth
sweep (everything beyond a depth of the attacker's reach is kept whatever it costs) adds lines a single price
misses. Candidates nothing beats on victory points, factories and divisions needed are kept.

Choice: the main line keeps the most victory points our divisions can hold, still above the surrender limit with
a buffer after losing its most valuable front province; if none can be held, the one we come closest to holding.
The fallback is the next line inward that keeps the surrender limit for the fewest divisions per value kept.

Placement (defend.py): a reserve share (the rest go on the line) and per front province its need, smoothed by the
enemy divisions that can attack it next; a city whose loss leaves no buffer gets a full stack.

Control and divisions from REC (default the newest recording) at --date (default its start).
Renders lines_<TAG>_<date>.png next to this file.
"""
import argparse, csv, heapq, math, sys
from collections import Counter, defaultdict
from pathlib import Path

import networkx as nx
import numpy as np
from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "ai_armies"))
from theatres import DATA, ROOT, json5, load_map, rows, state_at, tick_of  # noqa: E402

DIVISION_WIDTH = 18
SURRENDER_LIMIT = 0.8           # BASE_SURRENDER_LIMIT
RIVER = {0: 0.0, 1: -0.3, 2: -0.6}  # RIVER_CROSSING_PENALTY, _LARGE
FORT = -0.15                    # per fort level (BASE_FORT_PENALTY)
VP_SLACK = 0.03                 # no line holds: within this of the most victory points kept, the cheapest
DUG_IN = 1.1                    # a held line is dug in: +2% defence per level, 5 levels (DIG_IN_FACTOR, UNIT_DIGIN_CAP)


class Settings:
    hold = 2.0            # the cut's price of holding a plains province from one side, in divisions
    defender_edge = 1.0   # attackers one defender holds off (no army stats yet: division for division)
    reserve = 1.5         # a province uses up to this many times the divisions its combat width takes at once
    buffer = 0.15         # victory points to keep beyond the surrender limit (share of all)
    min_attack = 0.1      # floor on an attack multiplier
    rotation = 0.3        # divisions in reserve per division fighting, to swap in as they tire (with army stats)
    critical_share = 0.1  # a line province with this share of our victory points (or the capital) is critical
    edge_share = 0.6      # in the cut, each direction a province is attacked from costs this share of its need
    factory_worth = 0.5   # all factories are worth this share of all victory points
    land_worth = 0.2      # all land is worth this share of all victory points
    prices, price_min, price_max = 24, 1.0, 2000.0
    depths = 12           # depths tried (quantiles of the attacker's reach)
    # placement (defend.py)
    reserve_share = 0.2
    max_stack = 6
    threat_floor = 0.5


S = Settings()


class World:
    def __init__(self):
        self.ids, self.adj, self.water, self.impassable, self.owner0 = load_map()
        self.terrain, self.state_of = {}, {}
        for f in (ROOT / "Hoi4Data" / "history" / "provinces").glob("*.json5"):
            pid = int(f.name.split("-", 1)[0])
            t = f.read_text(encoding="utf-8")
            i = t.find('terrain: "')
            if i >= 0:
                self.terrain[pid] = t[i + 10:t.index('"', i + 10)]
        cats = json5(DATA / "terrain.json5")["categories"]
        self.attack = {k: v.get("attack", 0.0) for k, v in cats.items()}
        self.width = {k: (v["combat_width"], v["combat_support_width"]) for k, v in cats.items() if "combat_width" in v}
        self.river = {}
        for a, b, size in json5(DATA / "hoi4_river_crossings.json5")["crossings"]:
            self.river[(min(a, b), max(a, b))] = size
        self.states = json5(DATA / "hoi4_state_data.json5")["states"]
        reg = json5(DATA / "hoi4_regions.json5")
        self.capitals = reg["capitals"]
        for s, ps in reg["states"].items():
            for p in ps:
                self.state_of[p] = int(s)
        self.vps, self.forts, self.factories = {}, {}, {}
        for s, info in self.states.items():
            for p, v in info.get("vps", {}).items():
                self.vps[int(p)] = float(v)
            for p, b in (info.get("provincial") or {}).items():
                if b.get("bunker"):
                    self.forts[int(p)] = b["bunker"]
            b = info.get("buildings", {})
            self.factories[int(s)] = b.get("industrial_complex", 0) + b.get("arms_factory", 0)

    def land(self, p):
        return p not in self.water and p not in self.impassable and p in self.adj

    def nb(self, p):
        return [q for q in self.adj[p] if self.land(q)]

    def attack_mult(self, src, dst):
        """How much of its attack an attacker keeps going from SRC into DST (terrain, river, forts)."""
        f = (1 + self.attack.get(self.terrain.get(dst, "plains"), 0.0))
        f *= 1 + RIVER[self.river.get((min(src, dst), max(src, dst)), 0)]
        f *= 1 + FORT * self.forts.get(dst, 0)
        return max(S.min_attack, f)

    def battle_width(self, p, directions):
        w, extra = self.width.get(self.terrain.get(p, "plains"), (70.0, 35.0))
        return w + extra * max(0, directions - 1)


class Line:
    def __init__(self, t, keep, approaches, vp, factories, need):
        self.t, self.keep, self.approaches = t, keep, approaches
        self.front = frozenset(approaches)
        self.vp, self.factories, self.need = vp, factories, need
        self.front_vp = 0.0


def reach(w, ctrl, attackers, own):
    """The attacker's cost to reach each province of OWN (1 / attack kept per step)."""
    dist = {}
    for p in own:
        for q in w.nb(p):
            if ctrl.get(q) in attackers:
                dist[p] = min(dist.get(p, math.inf), 1.0 / w.attack_mult(q, p))
    heap = [(c, p) for p, c in dist.items()]
    heapq.heapify(heap)
    while heap:
        c, p = heapq.heappop(heap)
        if c > dist.get(p, math.inf):
            continue
        for n in w.nb(p):
            if n in own:
                nc = c + 1.0 / w.attack_mult(p, n)
                if nc < dist.get(n, math.inf):
                    dist[n] = nc
                    heapq.heappush(heap, (nc, n))
    return {p: dist.get(p, math.inf) for p in own}


FORCES = None  # (ours, theirs): {"soft_attack", "defense", "breakthrough"} per width of a division, "width", "n"


def need(w, p, sources, foes_here=None):
    """Divisions P needs when attacked from SOURCES by FOES_HERE divisions (None: as many as the battle takes).
    With both armies' stats (FORCES, from the templates and how full the divisions are): the fewest of ours whose
    fighting takes no more damage per division than it deals, the attack cut by terrain, river and forts; then a
    rotation reserve on top. At most what our battle and its reserve take."""
    mult = max(w.attack_mult(q, p) for q in sources)
    width = w.battle_width(p, len(sources))
    us_w = FORCES[0]["width"] if FORCES else DIVISION_WIDTH
    foe_w = FORCES[1]["width"] if FORCES else DIVISION_WIDTH
    fit = S.reserve * width / foe_w
    attackers = fit if foes_here is None else min(fit, foes_here)
    cap = S.reserve * width / us_w
    if not FORCES:
        return min(attackers * mult / S.defender_edge, cap)
    us, them = FORCES
    wa = min(width, attackers * foe_w)  # attacker width fighting
    if wa <= 0:
        return 0.0

    def hits(attack, defence):  # attacks beyond the defence (or breakthrough) land four times as often
        return 0.1 * min(attack, defence) + 0.4 * max(0.0, attack - defence)
    n = 0.0
    while n < cap:
        n += 0.5
        wd = min(width, n * us_w)
        taken = hits(them["soft_attack"] * wa * mult, us["defense"] * DUG_IN * wd) / wd
        dealt = hits(us["soft_attack"] * wd, them["breakthrough"] * wa) / wa
        if taken <= dealt * S.defender_edge:
            return min(cap, n * (1 + S.rotation))
    return cap


def template_stats(t, subs):
    """A template's soft attack, defence, breakthrough and combat width (the designer's sums; sub-unit stats
    include their equipment)."""
    units = [subs[n] for n in t["regiments"] + t["support"] + t.get("regimental_support", []) if n in subs]
    sm = lambda k: sum(u.get(k, 0.0) for u in units)
    return {"soft_attack": sm("soft_attack"), "defense": sm("defense"), "breakthrough": sm("breakthrough"),
            "width": sum(subs[r]["combat_width"] for r in t["regiments"] if r in subs)}


def forces(tag, provinces, fill):
    """Average stats per width of TAG's divisions starting in PROVINCES (the oob), times FILL (their mean strength
    share now: attack and defence scale with the equipment and men a division has)."""
    oob = json5(ROOT / "Hoi4Data" / "history" / "units" / "oob_1936.json5")
    c = oob["countries"].get(tag) or {}
    tot, n = Counter(), 0
    for d in c.get("divisions", []):
        if d.get("location") in provinces and d.get("template") in c.get("templates", {}):
            st = template_stats(c["templates"][d["template"]], oob["sub_units"])
            tot.update(st); n += 1
    if not n or not tot["width"]:
        return None
    return {"soft_attack": tot["soft_attack"] / tot["width"] * fill, "defense": tot["defense"] / tot["width"] * fill,
            "breakthrough": tot["breakthrough"] / tot["width"] * fill, "width": tot["width"] / n, "n": n}


def main_piece(w, keep, worth):
    best, best_w, done = frozenset(), -1.0, set()
    for p in keep:
        if p in done:
            continue
        piece, stack = {p}, [p]
        while stack:
            for n in w.nb(stack.pop()):
                if n in keep and n not in piece:
                    piece.add(n); stack.append(n)
        done |= piece
        v = sum(worth.get(q, 0) for q in piece)
        if v > best_w:
            best, best_w = frozenset(piece), v
    return best


def lines(w, me, ctrl, owner, attackers, foes):
    own = {p for p, c in ctrl.items() if c == me and w.land(p)}
    owned = [p for p, o in owner.items() if o == me and w.land(p)]
    total_vp = sum(w.vps.get(p, 0) for p in owned) or 1.0
    state_size = Counter(w.state_of.get(p) for p in owned)
    total_fac = sum(w.factories.get(s, 0) for s in state_size) or 1.0
    rc = reach(w, ctrl, attackers, own)

    def fac(p):
        s = w.state_of.get(p)
        return w.factories.get(s, 0) / state_size[s] if owner.get(p) == me and state_size[s] else 0.0

    worth = {p: (w.vps.get(p, 0) / total_vp if owner.get(p) == me else 0.0) + S.factory_worth * fac(p) / total_fac
             + S.land_worth / max(1, len(own)) for p in own}
    g = nx.DiGraph()
    for p in own:
        bw = w.battle_width(p, 1) / 70.0
        for q in w.nb(p):
            c = S.hold * w.attack_mult(q, p) * bw * S.edge_share
            if ctrl.get(q) in attackers:
                g.add_edge(p, "T", capacity=g.get_edge_data(p, "T", {}).get("capacity", 0) + c)
            elif q in own:
                g.add_edge(p, q, capacity=c)
    out, seen = [], set()
    if "T" not in g:
        return out, rc
    finite = sorted(c for c in rc.values() if c < math.inf)
    depths = [math.inf] + [finite[int(len(finite) * k / S.depths)] for k in range(S.depths)]
    cuts = 0
    for depth in depths:
        for i in range(S.prices):
            price = S.price_min * (S.price_max / S.price_min) ** (i / (S.prices - 1))
            for p, v in worth.items():
                g.add_edge("S", p, capacity=1e9 if rc[p] >= depth else price * v)
            _, (side, _) = nx.minimum_cut(g, "S", "T")
            cuts += 1
            keep = main_piece(w, side - {"S"}, worth)
            if not keep or keep in seen:
                continue
            seen.add(keep)
            approaches = {}
            for p in keep:
                src = [q for q in w.nb(p) if q not in keep and (ctrl.get(q) in attackers or q in own)]
                if src:
                    approaches[p] = src
            if not approaches:
                continue
            vp = sum(w.vps.get(p, 0) for p in keep if owner.get(p) == me) / total_vp
            fk = sum(fac(p) for p in keep) / total_fac
            per = None if foes is None else foes / len(approaches)
            # every front province takes a division at least: a line longer than our army is not held
            nd = max(sum(need(w, p, src, per) for p, src in approaches.items()), float(len(approaches)))
            line = Line(depth, frozenset(keep), approaches, vp, fk, nd)
            line.front_vp = max((w.vps.get(p, 0) for p in approaches if owner.get(p) == me), default=0) / total_vp
            out.append(line)
    print(f"  {cuts} minimum cuts on {len(own)} provinces, {len(out)} distinct lines")
    out = [l for l in out if not any(o.vp >= l.vp and o.factories >= l.factories and o.need <= l.need
                                     and (o.vp, o.factories, o.need) != (l.vp, l.factories, l.need) for o in out)]
    out.sort(key=lambda l: -len(l.keep))
    return out, rc


def choose(lines_, divisions):
    if not lines_:
        return None, None
    floor = 1 - SURRENDER_LIMIT
    safe = [l for l in lines_ if l.vp - l.front_vp >= floor + S.buffer] or \
        [l for l in lines_ if l.vp - l.front_vp > floor] or [l for l in lines_ if l.vp > floor] or lines_
    held = [l for l in safe if l.need <= divisions]
    if held:
        main = max(held, key=lambda l: (l.vp, l.factories))
    else:
        # no line holds: land given up is victory points handed over without a fight (in play, Ethiopia fell back
        # line after line and surrendered a month sooner than holding the border). The most victory points among
        # the lines with a division for each front province; within VP_SLACK of that, the cheapest
        covered = [l for l in safe if len(l.front) <= divisions]
        if covered:
            top = max(l.vp for l in covered)
            main = min((l for l in covered if l.vp >= top - VP_SLACK), key=lambda l: (l.need, -l.vp))
        else:
            main = min(safe, key=lambda l: l.need)
    inner = [l for l in lines_ if l.keep < main.keep and l.vp > floor and l.need < main.need]
    fallback = max(inner, key=lambda l: (l.vp + l.factories) / max(1.0, l.need)) if inner else None
    return main, fallback


def allocate(w, me, line, ctrl, owner, n_mine, foe_at):
    """Divisions per front province (defend.py): need smoothed by the enemy that can attack it next, critical
    cities a full stack, the reserve share held back."""
    front = sorted(p for p in line.front if ctrl.get(p) == me)
    keep = line.keep
    per = sum(foe_at.values()) / max(1, len(front))
    reach_ = defaultdict(set)
    for p in front:
        for q in line.approaches[p]:
            for f in [q] + w.nb(q):
                if f in foe_at and f not in keep:
                    reach_[f].add(p)
    threat = Counter()
    for f, ps in reach_.items():
        for p in ps:
            threat[p] += foe_at[f] / len(ps)
    nd = {p: need(w, p, line.approaches[p], max(threat[p], S.threat_floor * per)) for p in front}
    vps_owned = {p: v for p, v in w.vps.items() if owner.get(p) == me}
    total = sum(vps_owned.values()) or 1.0
    held = sum(v for p, v in vps_owned.items() if ctrl.get(p) == me) / total
    floor = 1 - SURRENDER_LIMIT
    cap = w.capitals.get(me)
    critical = {p for p in front if vps_owned.get(p) and (held - vps_owned[p] / total < floor + S.buffer
                                                          or vps_owned[p] / total >= S.critical_share or p == cap)}
    n_res = int(round(n_mine * S.reserve_share))
    n_line = n_mine - n_res
    rest = [p for p in front if p not in critical]
    n_rest = max(len(rest), n_line - S.max_stack * len(critical))
    tot = sum(nd[p] for p in rest) or 1.0
    raw = {p: n_rest * nd[p] / tot for p in rest}
    # a critical city: a full stack (what its battle and reserve take), the critical ones at most half the line
    crit_each = min(S.max_stack, max(nd[p] for p in critical) if critical else 0,
                    n_line / 2 / max(1, len(critical)))
    raw.update({p: max(float(crit_each), nd[p]) for p in critical})
    alloc = {p: max(1, min(S.max_stack, int(raw[p]))) for p in front}
    spare = n_line - sum(alloc.values())
    for p in sorted(front, key=lambda p: -(raw[p] - int(raw[p]))):
        if spare <= 0:
            break
        if alloc[p] < S.max_stack:
            alloc[p] += 1; spare -= 1
    return alloc, nd, threat, critical, n_res


# ---------------------------------------------------------------- render

TERRAIN_RGB = {"plains": (196, 200, 160), "grasslands": (196, 200, 160), "desert": (222, 206, 160),
               "forest": (150, 170, 120), "jungle": (120, 150, 100), "hills": (176, 160, 120),
               "mountain": (140, 120, 100), "marsh": (150, 170, 160), "urban": (170, 170, 170)}


def render(w, me, attackers, ctrl, lines_, main, fallback, rc, alloc, critical, foe_at, mine_at, out, title):
    ids = w.ids
    ours = {p for p, c in ctrl.items() if c == me}
    mask = np.isin(ids, np.fromiter(ours, dtype=np.int32))
    ys, xs = np.nonzero(mask)
    pad = 60
    y0, y1 = max(0, ys.min() - pad), min(ids.shape[0], ys.max() + pad)
    x0, x1 = max(0, xs.min() - pad), min(ids.shape[1], xs.max() + pad)
    sub = ids[y0:y1, x0:x1]
    present = np.unique(sub)
    lut = np.zeros((int(present.max()) + 1, 3), dtype=np.float32)
    finite = [c for c in rc.values() if c < math.inf]
    cmax = max(finite) if finite else 1
    for p in present:
        p = int(p)
        if p in w.water or p == 0:
            col = (60, 90, 140)
        elif p in w.impassable:
            col = (90, 90, 90)
        else:
            col = np.array(TERRAIN_RGB.get(w.terrain.get(p, "plains"), (190, 190, 170)), dtype=np.float32)
            c = ctrl.get(p)
            if c in attackers:
                col = col * 0.55 + np.array([200, 60, 60]) * 0.45
            elif c != me:
                col = col * 0.6 + np.array([120, 120, 120]) * 0.4
            elif main and p not in main.keep:
                col = col * 0.7 + np.array([230, 180, 120]) * 0.3   # given up
        lut[p] = col
    img = lut[sub]
    # province borders
    edge = np.zeros(sub.shape, bool)
    edge[:, 1:] |= sub[:, 1:] != sub[:, :-1]
    edge[1:, :] |= sub[1:, :] != sub[:-1, :]
    img[edge] *= 0.8
    # rivers
    try:
        riv = np.asarray(Image.open(DATA / "rivers.png").convert("RGB"))[y0:y1, x0:x1].astype(np.int32)
        r_mask = (riv[..., 2] > 150) & (riv[..., 0] < 100)
        img[r_mask] = (40, 90, 220)
    except Exception:
        pass

    def outline(keep, rgb, thick):
        m = np.isin(sub, np.fromiter(keep, dtype=np.int32))
        b = np.zeros(sub.shape, bool)
        b[:, 1:] |= m[:, 1:] != m[:, :-1]
        b[1:, :] |= m[1:, :] != m[:-1, :]
        if thick > 1:
            b2 = b.copy()
            for d in range(1, thick):
                b2[d:, :] |= b[:-d, :]; b2[:, d:] |= b[:, :-d]
            b = b2
        img[b] = rgb

    for l in lines_:
        if l is not main and l is not fallback:
            outline(l.keep, (90, 90, 90), 1)
    if fallback:
        outline(fallback.keep, (40, 120, 230), 3)
    if main:
        outline(main.keep, (230, 40, 30), 4)
    scale = 2
    im = Image.fromarray(np.clip(img, 0, 255).astype(np.uint8)).resize(((x1 - x0) * scale, (y1 - y0) * scale),
                                                                       Image.NEAREST)
    dr = ImageDraw.Draw(im)
    xy = {}
    for r in csv.DictReader(open(DATA / "hoi4_province_centres.csv"), delimiter=";"):
        xy[int(r["id"])] = ((int(r["x"]) - x0) * scale, (int(r["y"]) - y0) * scale)
    cap = w.capitals.get(me)
    for p, v in w.vps.items():
        if p in xy and 0 <= xy[p][0] < im.width and 0 <= xy[p][1] < im.height and ctrl.get(p) == me:
            x, y = xy[p]
            rr = 3 + min(6, v)
            dr.ellipse((x - rr, y - rr, x + rr, y + rr), outline=(0, 0, 0), fill=(255, 220, 0) if p != cap else (255, 255, 255))
    for p, n in alloc.items():
        if p in xy:
            x, y = xy[p]
            dr.rectangle((x - 9, y + 6, x + 9, y + 22), fill=(230, 40, 30) if p in critical else (30, 30, 30))
            dr.text((x - 4, y + 8), str(n), fill=(255, 255, 255))
    for p, n in foe_at.items():
        if p in xy and 0 <= xy[p][0] < im.width and 0 <= xy[p][1] < im.height:
            x, y = xy[p]
            dr.rectangle((x - 8, y - 8, x + 8, y + 6), fill=(150, 20, 20))
            dr.text((x - 4, y - 7), str(n), fill=(255, 255, 255))
    for p, n in mine_at.items():
        if p in xy:
            x, y = xy[p]
            dr.rectangle((x - 8, y - 24, x + 8, y - 10), fill=(20, 90, 20))
            dr.text((x - 4, y - 23), str(n), fill=(255, 255, 255))
    dr.rectangle((0, 0, im.width, 58), fill=(0, 0, 0))
    dr.text((8, 4), title, fill=(255, 255, 255))
    dr.text((8, 22), "red: main line  blue: fallback  grey: other candidates  shaded orange: given up  "
                     "red-tinted: attacker", fill=(220, 220, 220))
    dr.text((8, 38), "black/red box: divisions per line province (red: critical city)  green: our divisions now  "
                     "dark red: attacker divisions", fill=(220, 220, 220))
    im.save(out)
    print(f"  -> {out}")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rec", nargs="?")
    ap.add_argument("--country", required=True)
    ap.add_argument("--attacker", required=True, help="comma-separated tags")
    ap.add_argument("--date")
    ap.add_argument("--no-stats", action="store_true", help="division for division, no army stats")
    ap.add_argument("--foe-hops", type=int, default=12, help="enemy divisions this many land hops from our land count")
    a = ap.parse_args()
    me, attackers = a.country, set(a.attacker.split(","))
    w = World()
    owner = dict(w.owner0)
    sys.path.insert(0, str(ROOT / "Tools" / "recorder"))
    import _engine  # noqa: F401
    import rec as recmod
    rec = Path(recmod.find(a.rec))
    tick = tick_of(rec, a.date) if a.date else 0
    ctrl, divs, _ = state_at(rec, tick, w.owner0)
    strength = {}
    for r in rows(rec / "divisions.tsv"):
        if int(r["tick"]) > tick:
            break
        try:
            strength[r["id"]] = float(r["str"]) / 100.0
        except ValueError:
            pass
    date = a.date or "start"
    at = defaultdict(Counter)
    for tag, p in divs.values():
        at[tag][p] += 1
    own = {p for p, c in ctrl.items() if c == me and w.land(p)}
    # attacker divisions within foe_hops land hops of our land
    hop = {p: 0 for p in own}
    frontier = list(own)
    for h in range(1, a.foe_hops + 1):
        nxt = []
        for p in frontier:
            for q in w.nb(p):
                if q not in hop:
                    hop[q] = h; nxt.append(q)
        frontier = nxt
    foe_at = Counter()
    for t in attackers:
        for p, n in at[t].items():
            if p in hop and p not in own:
                foe_at[p] += n
    mine_at = Counter({p: n for p, n in at[me].items() if p in own})
    n_mine, n_foes = sum(mine_at.values()), sum(foe_at.values())
    global FORCES
    fill = {}
    for did, (tag, p) in divs.items():
        if (tag == me and p in own) or (tag in attackers and p in foe_at):
            fill.setdefault(tag, []).append(strength.get(did, 1.0))
    us = forces(me, own | set(w.owner0) if False else {p for p, o in w.owner0.items() if o == me}, 
                sum(fill.get(me, [1])) / max(1, len(fill.get(me, []))))
    them_fill = [x for t in attackers for x in fill.get(t, [])]
    them = None
    for t in attackers:
        them = forces(t, set(hop) - own, sum(them_fill) / max(1, len(them_fill)))
        if them: break
    if us and them and not a.no_stats:
        FORCES = (us, them)
        print(f"  forces per width: {me} soft {us['soft_attack']:.2f} def {us['defense']:.2f} brk {us['breakthrough']:.2f} "
              f"width {us['width']:.0f} ({us['n']} oob divisions); {','.join(sorted(attackers))} soft {them['soft_attack']:.2f} "
              f"def {them['defense']:.2f} brk {them['breakthrough']:.2f} width {them['width']:.0f} ({them['n']})")
    print(f"== {me} against {','.join(sorted(attackers))} at {date}: {len(own)} provinces, {n_mine} divisions, "
          f"{n_foes} enemy divisions within {a.foe_hops} hops")
    ls, rc = lines(w, me, ctrl, owner, attackers, n_foes)
    main_, fb = choose(ls, n_mine)
    print(f"  {'provs':>5} {'front':>5} {'vp':>5} {'fac':>5} {'need':>6} {'frontvp':>7}")
    for l in ls:
        tag = " MAIN" if l is main_ else " fallback" if l is fb else ""
        print(f"  {len(l.keep):5d} {len(l.front):5d} {l.vp:5.2f} {l.factories:5.2f} {l.need:6.1f} {l.front_vp:7.2f}{tag}")
    alloc, nd, threat, critical, n_res = ({}, {}, {}, set(), 0)
    if main_:
        alloc, nd, threat, critical, n_res = allocate(w, me, main_, ctrl, owner, n_mine, foe_at)
        print(f"  main line: {len(main_.front)} front provinces, need {main_.need:.1f}, {n_mine - n_res} on the line, "
              f"{n_res} in reserve, critical {sorted(critical)}")
        for p in sorted(alloc, key=lambda p: -nd[p]):
            print(f"    {p:6d} {w.terrain.get(p, '?'):9s} need {nd[p]:4.1f} threat {threat[p]:4.1f} -> {alloc[p]}"
                  f"{'  CRITICAL' if p in critical else ''}  from {sorted(main_.approaches[p])}")
    out = HERE / f"lines_{me}_{date.replace(' ', '_').replace(':', '')}.png"
    render(w, me, attackers, ctrl, ls, main_, fb, rc, alloc, critical, foe_at, mine_at, out,
           f"{me} vs {','.join(sorted(attackers))} {date}: {n_mine} divisions against {n_foes}; "
           f"main line keeps {main_.vp:.0%} VP for need {main_.need:.1f}" if main_ else f"{me}: no line")


if __name__ == "__main__":
    main()
